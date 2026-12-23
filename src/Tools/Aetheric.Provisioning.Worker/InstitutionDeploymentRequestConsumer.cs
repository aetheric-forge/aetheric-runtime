using Aetheric.Provisioning.Application;
using System.Collections.Immutable;
using Aetheric.Provisioning.Definitions;
using Aetheric.Provisioning.Engine;
using Aetheric.Provisioning.Keycloak;
using Aetheric.Provisioning.MongoDb;
using Aetheric.Provisioning.RabbitMq;
using Aetheric.Provisioning.S3;
using Aetheric.Provisioning.Workbench;
using Aetheric.Provisioning.Workbench.Redis;
using AethericForge.Runtime.Abstractions.Interfaces.Post;
using AethericForge.Runtime.Abstractions.Interfaces.Post.Consumers;
using AethericForge.Runtime.Abstractions.Interfaces.Post.Primitives;
using AethericForge.Runtime.Abstractions.Interfaces.Post.Providers;
using AethericForge.Runtime.Models.Post;
using StackExchange.Redis;

namespace Aetheric.Provisioning.Worker;

/// <summary>
/// A root institution (e.g. University) has no parent - none of its own resources declare a
/// "dependencies" contract, so its plan never generates a CheckParent step that would call this.
/// Also used, deliberately, as a safe fallback for a non-root institution whose request is
/// missing the Keycloak credential its real resolver would need: rather than crash, this reports
/// every contract as unavailable, which is honest ("cannot verify" -> "unavailable"), not silent
/// success.
/// </summary>
public sealed class NoParentCapabilityResolver : IParentCapabilityResolver
{
    public Task<bool> IsAvailableAsync(ParentContext parent, string contract, string source, CancellationToken ct) =>
        Task.FromResult(false);
}

/// <summary>The outcome of running one institution through DeployOneAsync.</summary>
public readonly record struct DeploymentOutcome(bool Succeeded, string[] Issues);

/// <summary>
/// Runs the plan/execute pipeline for a requested institution deployment and reports the outcome
/// back. Providers are built fresh per message from that message's own RootCredentials, not
/// shared across requests - ProviderContext carries no credentials of its own (matching
/// Workbench's pattern: the host builds each provider's connection, EnsureAsync itself stays
/// credential-agnostic), and credentials only exist for the lifetime of one request here. The
/// parent-capability resolver is built fresh per message too, for the same reason - it needs
/// live infrastructure access of its own when the deploying institution has a real parent
/// (message.Parent is non-null).
///
/// All five message-driven resources now have real providers ("rabbitmq", "mongodb", "keycloak",
/// "s3", "redis"/Workbench). Workbench needed one more piece than the other four:
/// WorkbenchProvider(string target, IWorkbenchBackend) takes a *fixed* target identity, designed
/// for a single long-lived host (e.g. aetheric-admin/aetheric-web's own AddForgeCampus wiring),
/// not per-message construction the way the other four providers work. This Worker supplies its
/// own fixed target (workbenchTarget, constructor-injected from configuration) so a plan against
/// the whole campus (all five resources, including Workbench) can actually succeed when driven
/// through this Worker, as long as the deploying bindings' own "target" setting matches.
///
/// Takes the review pipeline's stateless pieces via constructor injection - not built
/// per-message - so a test can substitute a fake IDefinitionSource instead of requiring live
/// GitHub access to exercise this consumer's logic.
///
/// DeployOneAsync/BuildProviders/BuildResolver are also reused by
/// InstitutionBootstrapRequestConsumer, which deploys four institutions inline (no
/// IDefinitionSource involved) through the identical configure/review/approve/execute sequence -
/// factored out here rather than duplicated so a fix to one (like the ParentContext.Capabilities
/// bug PR #29 found) can't silently apply to only one of the two consumers.
/// </summary>
public sealed class InstitutionDeploymentRequestConsumer(
    IPostProvider postProvider,
    IDefinitionSource source,
    InstitutionYamlReader reader,
    IRunStateStore runStateStore,
    ISecretStore secretStore,
    string workbenchTarget,
    IInstitutionDeploymentStore? deploymentStore = null,
    ParallelYouConsumerProvisioner? parallelYouConsumer = null,
    WebModuleConsumerProvisioner? webModuleConsumer = null)
    : MessageConsumerBase<InstitutionDeploymentRequested>
{
    public override IPostContract Contract => ProvisioningPost.RequestReference().Contract;

    public override async Task ConsumeAsync(InstitutionDeploymentRequested message, IPostContext context, CancellationToken ct = default)
    {
        ParentIdentity? parent;
        try { parent = await ProvisionedParentResolver.ResolveAsync(deploymentStore, message.Parent, ct); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or ArgumentException)
        {
            await postProvider.PublishAsync(new PostEnvelope<InstitutionDeploymentCompleted>(ProvisioningPost.ResultReference(),
                new(message.RequestId, false, ["parent.catalog_unavailable"], DateTimeOffset.UtcNow),
                new PostMetadata(correlationId: message.RequestId.ToString("D"))), ct);
            return;
        }
        var providers = BuildProviders(message.RootCredentials, workbenchTarget);
        var resolver = BuildResolver(parent, message.RootCredentials);
        try
        {
            var planner = new ProvisioningPlanner(providers);
            var engine = new ProvisioningEngine(providers, resolver, runStateStore, secretStore);
            var review = new ProvisioningReview(source, reader, planner, engine);

            await review.LoadAsync(
                new DefinitionSourceRequest(message.Repository, message.Revision, message.DefinitionPath, message.BindingsPath),
                ct);

            await using var lease = await AcquireDeploymentAsync(deploymentStore, review.Loaded, ct);

            var outcome = await DeployOneAsync(review, parent, ct, deploymentStore,
                message.RequestId, message.RequestedAtUtc, message.RootCredentials);

            if (outcome.Succeeded && (review.Loaded?.Requirements.Id == "parallel-you" || WebModuleConsumerProvisioner.Supports(review.Loaded?.Requirements.Id ?? "")) && deploymentStore is not null)
            {
                var deploymentId = InstitutionDeploymentAttempt.Identity(review.Loaded.Source.Definition.Provenance.Repository,
                    review.Loaded.Requirements.Id, review.Bindings!.Environment);
                var record = (await deploymentStore.ReadAsync(deploymentId, ct))!.Provisioned!;
                try
                {
                    ConsumerDelivery delivery;
                    if (record.InstitutionId == "parallel-you")
                    {
                        if (parallelYouConsumer is null) throw new ConsumerProvisioningException("consumer.public_origin_required");
                        delivery = await parallelYouConsumer.ProvisionAsync(record, message.RootCredentials, ct);
                    }
                    else
                    {
                        if (webModuleConsumer is null) throw new ConsumerProvisioningException("consumer.module_delivery_unconfigured");
                        delivery = await webModuleConsumer.ProvisionAsync(record, message.RootCredentials, ct, message.DecisionsConsumer);
                    }
                    await deploymentStore.SaveAttemptAsync(record with { Consumer = delivery }, ct);
                }
                catch (Exception exception) when (!ct.IsCancellationRequested)
                {
                    var code = exception is ConsumerProvisioningException consumerError ? consumerError.Code : "consumer.delivery_failed";
                    await deploymentStore.SaveAttemptAsync(record with
                    {
                        Consumer = new ConsumerDelivery(ConsumerDeliveryStatus.Failed, record.InstitutionId, record.PlanId,
                            ImmutableDictionary<string, SecretReference>.Empty, [code])
                    }, CancellationToken.None);
                    outcome = new DeploymentOutcome(false, [code]);
                }
            }

            var completed = new InstitutionDeploymentCompleted(message.RequestId, outcome.Succeeded, outcome.Issues, DateTimeOffset.UtcNow);
            var envelope = new PostEnvelope<InstitutionDeploymentCompleted>(
                ProvisioningPost.ResultReference(),
                completed,
                new PostMetadata(correlationId: message.RequestId.ToString()));

            await postProvider.PublishAsync(envelope, ct);
        }
        finally
        {
            foreach (var provider in providers) (provider as IDisposable)?.Dispose();
            (resolver as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// The shared configure -> review -> approve -> execute sequence every institution deployment
    /// runs, regardless of whether it was loaded via IDefinitionSource (this consumer) or
    /// LoadBundle (InstitutionBootstrapRequestConsumer) - the caller is responsible for loading
    /// review beforehand; this only runs once review.Loaded reflects whatever was loaded.
    /// </summary>
    // ProvisioningPlanner.Plan requires a non-empty parent identity even for a root institution
    // with no actual parent-contract dependencies (ParentContext defaults to ("", ""), which
    // always fails context.missing) - LoadAsync/LoadBundle alone never call Configure, so this is
    // required for ANY plan to become valid, not just this one. parent carries the deploying
    // institution's *real* parent identity when it has one (e.g. Campus's University); for a root
    // institution (parent is null), the just-loaded definition's own provenance doubles as a
    // synthetic identity instead - "this deployment's context is the commit it was loaded from,"
    // true regardless of what institution it is, and never actually consulted since a root plan
    // has no CheckParent step to consult it.
    //
    // Capabilities is the deploying operator's own declared catalog - "I assert these contracts
    // resolve at these sources" - and ProvisioningReview.Review() (and a raw ProvisioningPlanner
    // .Plan() call, used by InstitutionBootstrapRequestConsumer's preflight pass) both require it
    // to already match Bindings.ParentSources before a plan can even be produced (see
    // ReviewTests.cs's own established pattern: `Capabilities = bindings.ParentSources`). This is
    // not the live trust boundary - IParentCapabilityResolver.IsAvailableAsync, called during
    // ExecuteApprovedAsync, is what actually verifies the assertion against live infrastructure.
    // Skipping this leaves Review() rejecting every parent-dependent plan with "parent.unresolved"
    // before the resolver is ever reached at all.
    //
    // Extracted as its own pure helper - rather than left inline in DeployOneAsync - specifically
    // so the bootstrap preflight pass (a raw Plan() call with no ProvisioningReview/Engine
    // involved) can build the identical ParentContext a real execution would use, instead of
    // reimplementing this logic a second time and risking the two silently drifting apart.
    internal static ParentContext ResolveParentContext(LoadedInstitution loaded, ParentIdentity? parent)
    {
        var self = loaded.Source.Definition.Provenance;
        var parentContext = parent is { } p
            ? new ParentContext(p.Repository, p.Revision)
            : new ParentContext(self.Repository, self.Commit);
        return parentContext with { Capabilities = loaded.Bindings.ParentSources };
    }

    internal static async Task<DeploymentOutcome> DeployOneAsync(ProvisioningReview review, ParentIdentity? parent, CancellationToken ct,
        IInstitutionDeploymentStore? deployments = null, Guid requestId = default, DateTimeOffset requestedAtUtc = default,
        IReadOnlyDictionary<string, RootCredentialPayload>? credentials = null, DeploymentParent? containmentParent = null)
    {
        // Review() clears load diagnostics. Return the original codes before planning,
        // without sending source text, validation targets or provider messages.
        if (review.Loaded is null && !review.Issues.IsDefaultOrEmpty)
            return new DeploymentOutcome(false, review.Issues.Select(issue => issue.Code).Distinct().ToArray());

        if (review.Loaded?.Requirements.Id is "external-relations" or "federation-faculty" &&
            (deployments is null || parent?.DeploymentId is null ||
             review.Loaded.Source.Definition.Provenance.Repository != ModuleConsumerConfigurationStore.Repository("external-relations")))
            return new DeploymentOutcome(false, ["parent.catalog_unavailable"]);

        if (review.Loaded is not null)
            review.Configure(review.Bindings!, ResolveParentContext(review.Loaded, parent));

        var result = review.Review();
        if (!result.IsValid)
            return new DeploymentOutcome(false, review.Issues.Select(issue => $"{issue.Code}: {issue.Target} - {issue.Message}").ToArray());

        // Review() only plans - EnsureAsync is never called until the plan is approved and
        // executed. Auto-approve: this message *is* the operator's approval, there's no separate
        // review step for a machine-to-machine deployment request.
        review.Approve(result.Plan!.Id);
        InstitutionDeploymentAttempt? attempt = null;
        if (deployments is not null)
        {
            var lineage = containmentParent ?? (parent is null ? null : new DeploymentParent(parent.Repository, parent.Revision,
                parent.DeploymentId, parent.ResourceLocations.ToImmutableDictionary()));
            attempt = InstitutionDeploymentRecorder.Begin(review.Loaded!, result.Plan, requestId, requestedAtUtc, lineage);
            if (credentials is not null) attempt = AddConnections(attempt, credentials);
            var prior = await deployments.ReadAsync(attempt.DeploymentId, ct);
            if (prior is not null && prior.LatestAttempt.RequestedAtUtc > attempt.RequestedAtUtc)
                return new DeploymentOutcome(false, ["deployment.superseded"]);
            if (parent?.DeploymentId is { } parentId)
            {
                var parentRevision = (await deployments.ReadAsync(parentId, ct))?.Provisioned;
                var requiredOwner = attempt.InstitutionId switch
                {
                    "external-relations" => "federation-faculty",
                    "federation-faculty" => "campus",
                    _ => null
                };
                if (requiredOwner is not null &&
                    (parentRevision?.InstitutionId != requiredOwner ||
                     prior?.Provisioned is { } existing && existing.Parent?.DeploymentId != parentId))
                    return new DeploymentOutcome(false, ["parent.owner_mismatch"]);
                if (parentRevision is null || parentRevision.Environment != attempt.Environment)
                    return new DeploymentOutcome(false, ["parent.environment_mismatch"]);
            }
            if (prior?.LatestAttempt.PlanId == attempt.PlanId && attempt.Resources.Any(pair =>
                prior.LatestAttempt.Resources.TryGetValue(pair.Key, out var previous) && previous.Connection.Count > 0
                && !previous.Connection.OrderBy(x => x.Key, StringComparer.Ordinal).SequenceEqual(pair.Value.Connection.OrderBy(x => x.Key, StringComparer.Ordinal))))
                return new DeploymentOutcome(false, ["deployment.connection_changed"]);
            await deployments.SaveAttemptAsync(attempt, ct);
        }
        ReviewExecutionResult execution;
        try { execution = await review.ExecuteApprovedAsync(ct: ct); }
        catch
        {
            if (attempt is not null)
                await deployments!.SaveAttemptAsync(attempt with
                {
                    Status = ct.IsCancellationRequested ? InstitutionDeploymentStatus.Cancelled : InstitutionDeploymentStatus.Failed,
                    CompletedAtUtc = DateTimeOffset.UtcNow, Issues = ["deployment.execution_interrupted"]
                }, CancellationToken.None);
            throw;
        }
        if (attempt is not null && execution.Run is { } recordedRun)
            await deployments!.SaveAttemptAsync(InstitutionDeploymentRecorder.Complete(attempt, recordedRun), CancellationToken.None);
        var succeeded = execution.Run?.Succeeded ?? false;
        var issues = execution.Run is { } run
            ? run.Outcomes.Where(o => !o.IsSuccessful).Select(o => $"{o.StepId}: {o.Status} ({o.Code})").ToArray()
            : execution.Issues.Select(issue => $"{issue.Code}: {issue.Target} - {issue.Message}").ToArray();
        return new DeploymentOutcome(succeeded, issues);
    }

    internal static async Task<IAsyncDisposable?> AcquireDeploymentAsync(IInstitutionDeploymentStore? store,
        LoadedInstitution? loaded, CancellationToken ct) => store is IInstitutionDeploymentLock locking && loaded is not null
        ? await locking.AcquireAsync(InstitutionDeploymentAttempt.Identity(loaded.Source.Definition.Provenance.Repository,
            loaded.Requirements.Id, loaded.Bindings.Environment), ct) : null;

    internal static InstitutionDeploymentAttempt AddConnections(InstitutionDeploymentAttempt attempt,
        IReadOnlyDictionary<string, RootCredentialPayload> credentials) => attempt with
    {
        Resources = attempt.Resources.ToImmutableDictionary(pair => pair.Key, pair =>
        {
            var resource = pair.Value;
            var system = resource.Provider switch { "mongodb" => "mongo", "workbench" => "redis", _ => resource.Provider };
            if (!credentials.TryGetValue(system, out var root)) return resource;
            if (Uri.CheckHostName(root.Host.Trim('[', ']')) == UriHostNameType.Unknown)
                throw new InvalidOperationException("A provisioning endpoint must be a host without embedded credentials.");
            var settings = new Dictionary<string, string> { ["Host"] = root.Host, ["Port"] = root.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) };
            if (system is "mongo" or "rabbitmq")
            {
                settings["Username"] = attempt.InstitutionId + "-" + resource.Id;
                if (system == "mongo") settings["AuthenticationDatabase"] = "admin"; // The provider creates every scoped user in admin.
            }
            if (system == "redis")
            {
                settings["Ssl"] = (root.Scheme == "rediss").ToString();
                settings["Database"] = root.Database ?? "0";
            }
            if (system == "keycloak")
                settings["Authority"] = new UriBuilder(root.Scheme ?? "https", root.Host, root.Port, root.BasePath ?? "/").Uri.AbsoluteUri.TrimEnd('/');
            return resource with { Connection = settings.ToImmutableDictionary() };
        })
    };

    internal static IReadOnlyList<IResourceProvider> BuildProviders(IReadOnlyDictionary<string, RootCredentialPayload> credentials, string workbenchTarget)
    {
        var providers = new List<IResourceProvider>();
        if (credentials.TryGetValue("rabbitmq", out var rabbitMq))
        {
            providers.Add(new RabbitMqResourceProvider(new RootCredential(rabbitMq.Host, rabbitMq.Port, rabbitMq.Username, rabbitMq.Password)
            {
                RabbitMq = new RabbitMqRootOptions(rabbitMq.Scheme ?? "http", rabbitMq.BasePath ?? "/")
            }));
        }
        if (credentials.TryGetValue("mongo", out var mongo))
        {
            providers.Add(new MongoDbResourceProvider(new RootCredential(mongo.Host, mongo.Port, mongo.Username, mongo.Password)
            {
                Mongo = new MongoRootOptions(mongo.AuthDatabase ?? "admin")
            }));
        }
        if (credentials.TryGetValue("keycloak", out var keycloak))
        {
            providers.Add(new KeycloakResourceProvider(new RootCredential(keycloak.Host, keycloak.Port, keycloak.Username, keycloak.Password)
            {
                Keycloak = new KeycloakRootOptions(keycloak.Scheme ?? "https", keycloak.BasePath ?? "/", keycloak.Realm ?? "master")
            }));
        }
        if (credentials.TryGetValue("s3", out var s3))
        {
            providers.Add(new S3ResourceProvider(new RootCredential(s3.Host, s3.Port, s3.Username, s3.Password)
            {
                S3 = new S3RootOptions(s3.Scheme ?? "https")
            }));
        }
        if (credentials.TryGetValue("redis", out var redis))
        {
            // Opened fresh per message, matching the other four - RedisWorkbenchBackend itself
            // takes a host-injected IDatabase and never owns/disposes the connection behind it
            // (that's correct for AddForgeCampus's single long-lived connection), so this Worker
            // owns and disposes the multiplexer itself via the IDisposable wrapper below.
            if (redis.Scheme is not (null or "redis" or "rediss") || !int.TryParse(redis.Database ?? "0", out var redisDatabase) || redisDatabase < 0)
                throw new ArgumentException("Invalid Redis transport or database.");
            var options = new ConfigurationOptions { User = redis.Username, Password = redis.Password,
                Ssl = redis.Scheme == "rediss", DefaultDatabase = redisDatabase, AbortOnConnectFail = true };
            options.EndPoints.Add(redis.Host, redis.Port);
            var connection = ConnectionMultiplexer.Connect(options);
            var backend = new RedisWorkbenchBackend(connection.GetDatabase());
            providers.Add(new DisposableWorkbenchProvider(new WorkbenchProvider(workbenchTarget, backend), connection));
        }
        return providers;
    }

    // WorkbenchProvider itself never owns a connection (by design - see the class doc comment
    // above), so this Worker-only wrapper is what lets the existing
    // "foreach (provider as IDisposable)?.Dispose()" cleanup in ConsumeAsync/ExecuteAsync also
    // close the per-message Redis connection built above, without changing WorkbenchProvider's
    // own shape for its other (host-injected, long-lived-connection) callers.
    private sealed class DisposableWorkbenchProvider(WorkbenchProvider inner, IConnectionMultiplexer connection) : IResourceProvider, IDisposable
    {
        public string Key => inner.Key;
        public System.Collections.Immutable.ImmutableArray<ValidationIssue> Validate(ResourceRequirement resource, ResourceBinding binding) =>
            inner.Validate(resource, binding);
        public Task<ProviderResult> EnsureAsync(ProviderContext context, CancellationToken cancellationToken) =>
            inner.EnsureAsync(context, cancellationToken);
        public void Dispose() => connection.Dispose();
    }

    // parent is only non-null for a non-root institution (e.g. Campus). Builds one sub-resolver
    // per contract this deployment actually declared a location for - each needs both a root
    // credential for its system and a ParentIdentity.ResourceLocations entry; missing either
    // means that one contract just isn't recognized by the composite, which already means
    // "unavailable" (the correct fallback - "cannot verify" is not silent success). Falls back to
    // NoParentCapabilityResolver entirely only when parent itself is null (root institution) or
    // no sub-resolver could be built at all.
    internal static IParentCapabilityResolver BuildResolver(ParentIdentity? parent, IReadOnlyDictionary<string, RootCredentialPayload> credentials)
    {
        if (parent is not { } p) return new NoParentCapabilityResolver();

        var resolvers = new List<IParentCapabilityResolver>();
        if (p.ResourceLocations.TryGetValue("IRegistrar", out var realm) && credentials.TryGetValue("keycloak", out var keycloak))
        {
            resolvers.Add(new KeycloakRealmParentCapabilityResolver(new RootCredential(keycloak.Host, keycloak.Port, keycloak.Username, keycloak.Password)
            {
                Keycloak = new KeycloakRootOptions(keycloak.Scheme ?? "https", keycloak.BasePath ?? "/", keycloak.Realm ?? "master")
            }, realm));
        }
        if (p.ResourceLocations.TryGetValue("IPostOffice", out var vhost) && credentials.TryGetValue("rabbitmq", out var rabbitMq))
        {
            resolvers.Add(new RabbitMqVhostParentCapabilityResolver(new RootCredential(rabbitMq.Host, rabbitMq.Port, rabbitMq.Username, rabbitMq.Password)
            {
                RabbitMq = new RabbitMqRootOptions(rabbitMq.Scheme ?? "http", rabbitMq.BasePath ?? "/")
            }, vhost));
        }
        if (p.ResourceLocations.TryGetValue("IArchive", out var bucket) && credentials.TryGetValue("s3", out var s3))
        {
            resolvers.Add(new S3BucketParentCapabilityResolver(new RootCredential(s3.Host, s3.Port, s3.Username, s3.Password)
            {
                S3 = new S3RootOptions(s3.Scheme ?? "https")
            }, bucket));
        }
        if (p.ResourceLocations.TryGetValue("ILibrary", out var owningInstitutionId) && credentials.TryGetValue("mongo", out var mongo))
        {
            resolvers.Add(new MongoDbLibraryParentCapabilityResolver(new RootCredential(mongo.Host, mongo.Port, mongo.Username, mongo.Password)
            {
                Mongo = new MongoRootOptions(mongo.AuthDatabase ?? "admin")
            }, owningInstitutionId));
        }

        if (p.ResourceLocations.TryGetValue("IWorkbench", out var workspace)
            && credentials.TryGetValue("redis", out var redis)
            && WorkbenchParentLocation.TryParse(workspace, out var location)
            && redis.Scheme is null or "redis" or "rediss"
            && !string.IsNullOrWhiteSpace(redis.Host) && redis.Port is > 0 and <= 65535
            && int.TryParse(redis.Database ?? "0", out var database) && database >= 0)
        {
            var options = new ConfigurationOptions
            {
                User = redis.Username, Password = redis.Password, Ssl = redis.Scheme == "rediss",
                DefaultDatabase = database, AbortOnConnectFail = true, ConnectRetry = 0,
                ConnectTimeout = 3000, AsyncTimeout = 3000
            };
            options.EndPoints.Add(redis.Host, redis.Port);
            resolvers.Add(new RedisWorkbenchParentCapabilityResolver(options, location!));
        }

        return resolvers.Count == 0 ? new NoParentCapabilityResolver() : new CompositeParentCapabilityResolver(resolvers);
    }
}
