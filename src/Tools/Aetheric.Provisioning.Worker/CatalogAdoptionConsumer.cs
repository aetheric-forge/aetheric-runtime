using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Aetheric.Provisioning.Application;
using Aetheric.Provisioning.Definitions;
using Aetheric.Provisioning.Engine;
using Aetheric.Provisioning.Keycloak;
using Aetheric.Provisioning.MongoDb;
using Aetheric.Provisioning.Persistence;
using Aetheric.Provisioning.RabbitMq;
using Aetheric.Provisioning.S3;
using Aetheric.Provisioning.Workbench.Redis;
using AethericForge.Runtime.Abstractions.Interfaces.Post;
using AethericForge.Runtime.Abstractions.Interfaces.Post.Consumers;
using AethericForge.Runtime.Abstractions.Interfaces.Post.Primitives;
using AethericForge.Runtime.Abstractions.Interfaces.Post.Providers;
using AethericForge.Runtime.Models.Post;
using static Aetheric.Provisioning.Worker.InstitutionDeploymentRequestConsumer;

namespace Aetheric.Provisioning.Worker;

public sealed class CatalogAdoptionConsumer(IPostProvider post, InstitutionYamlReader reader,
    IRunStateStore runs, ISecretStore secrets, string target, IInstitutionDeploymentStore catalog)
    : MessageConsumerBase<CatalogAdoptionRequested>
{
    private readonly AdoptionReview review = new();
    public override IPostContract Contract => CatalogAdoptionPost.RequestReference().Contract;

    public override async Task ConsumeAsync(CatalogAdoptionRequested message, IPostContext context, CancellationToken ct = default)
    {
        CatalogAdoptionCompleted result;
        try
        {
            var providers = BuildProviders(message.RootCredentials, target);
            try
            {
                var steps = await RecoverAsync(message, providers, ct);
                result = new(message.RequestId, steps, null);
            }
            finally { foreach (var provider in providers) (provider as IDisposable)?.Dispose(); }
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            var reason = error is AdoptionBlocked blocked ? blocked.Message : "Verification or storage failed. Check service access and preview again.";
            result = new(message.RequestId, [], reason);
        }
        await post.PublishAsync(new PostEnvelope<CatalogAdoptionCompleted>(CatalogAdoptionPost.ResultReference(),
            result, BootstrapPostMetadata.CreateCompletion(context.Envelope.Metadata, completedAtUtc: DateTimeOffset.UtcNow)), ct);
    }

    private async Task<ImmutableArray<AdoptionEntry>> RecoverAsync(CatalogAdoptionRequested message,
        IReadOnlyList<IResourceProvider> providers, CancellationToken ct)
    {
        var university = Load("university", message.University);
        var campus = Load("campus", message.Campus);
        var parent = InstitutionBootstrapRequestConsumer.BuildParentIdentity(
            [new(university.Source.Definition.Provenance, university.Requirements, university.Bindings)], campus.Requirements)
            ?? throw new AdoptionBlocked("Missing University parent.");
        var planner = new ProvisioningPlanner(providers);
        if (university.Bindings.Resources.Count != 1 || campus.Bindings.Resources.Count != 4 ||
            university.Bindings.Resources["registry"].Provider != "keycloak" ||
            campus.Bindings.Resources["post-office"].Provider != "rabbitmq" ||
            campus.Bindings.Resources["archive"].Provider != "s3" ||
            campus.Bindings.Resources["library"].Provider != "mongodb" ||
            campus.Bindings.Resources["workbench"].Provider != "workbench")
            throw new AdoptionBlocked("Unsupported University or Campus topology.");
        var root = Plan(university, null);
        var child = Plan(campus, parent);
        var locks = (IInstitutionDeploymentLock)catalog;
        await using var first = await locks.AcquireAsync(root.DeploymentId, ct);
        await using var second = await locks.AcquireAsync(child.DeploymentId, ct);
        var runLocks = (IRunExecutionLock)runs;
        await using var rootRun = await runLocks.AcquireAsync(root.PlanId, ct);
        await using var childRun = await runLocks.AcquireAsync(child.PlanId, ct);
        root = Complete(root, await runs.ReadAsync(root.PlanId, ct), ["owned:registry"]);
        child = Complete(child, await runs.ReadAsync(child.PlanId, ct),
            ["parent:IRegistrar", "owned:library", "owned:archive", "owned:post-office", "owned:workbench"]);
        if (parent.DeploymentId != root.DeploymentId || campus.Bindings.ParentSources["IRegistrar"] != "university.registry")
            throw new AdoptionBlocked("Campus parent mismatch.");

        var registry = root.Resources["registry"].Settings["realm"];
        var vhost = child.Resources["post-office"].Settings["vhost"];
        var stage = child.Resources["workbench"].Settings["stage"];
        var location = JsonSerializer.Serialize(new WorkbenchParentLocation(1, child.Environment, "campus", "workbench", stage));
        var locations = ImmutableDictionary<string, string>.Empty.Add("IWorkbench", location);
        var resolver = BuildResolver(new ParentIdentity(parent.Repository, parent.Revision, locations), message.RootCredentials);
        using var disposable = resolver as IDisposable;
        await Check("Registry", async () => await providers.OfType<KeycloakResourceProvider>().Single()
            .VerifyClientAsync(registry, "university-registry", await Password(root, "registry", "keycloak", registry + "-university-registry"), ct));
        await Check("Library", async () => await providers.OfType<MongoDbResourceProvider>().Single()
            .VerifyUserAsync(child.Resources["library"].Settings["database"], "campus-library",
                await Password(child, "library", "mongodb", "campus-library"), ct));
        await Check("Post Office", async () =>
        {
            _ = await Password(child, "post-office", "rabbitmq", vhost + "-post-office");
            return await providers.OfType<RabbitMqResourceProvider>().Single().VerifyPermissionsAsync(vhost, "campus-post-office", ct);
        });
        await Check("Archive", () => providers.OfType<S3ResourceProvider>().Single()
            .BucketExistsAsync(child.Resources["archive"].Settings["bucket"], ct));
        await Check("Workbench", () => resolver.IsAvailableAsync(new ParentContext(parent.Repository, parent.Revision)
            { Capabilities = locations }, "IWorkbench", location, ct));

        return await review.ApplyAsync(message, catalog, [root, child], ct);

        async Task Check(string name, Func<Task<bool>> probe)
        {
            try { if (await probe()) return; }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            throw new AdoptionBlocked($"{name} could not be verified. Check the saved credentials and service configuration.");
        }

        async Task<string> Password(InstitutionDeploymentAttempt record, string resource, string scope, string name)
        {
            var reference = record.Resources[resource].Secrets.Single();
            if (reference != EncryptedFileSecretStore.ReferenceFor(scope, name)) throw new AdoptionBlocked("Credential reference mismatch.");
            return await secrets.ReadAsync(reference, ct);
        }

        LoadedInstitution Load(string id, InstitutionConfig config)
        {
            var loaded = reader.Read(InlineSourceDocuments.Build(id, config)).Institution;
            if (loaded?.Requirements.Id != id || loaded.Bindings.Environment != "production")
                throw new AdoptionBlocked("Invalid production definition.");
            return loaded;
        }

        InstitutionDeploymentAttempt Plan(LoadedInstitution loaded, ParentIdentity? owner)
        {
            var plan = planner.Plan(new(loaded.Requirements, loaded.Bindings, ResolveParentContext(loaded, owner),
                loaded.Source.Definition.Provenance, loaded.Source.Bindings.Provenance)).Plan
                ?? throw new AdoptionBlocked("Invalid plan. Check bindings and provider configuration.");
            var lineage = owner is null ? null : new DeploymentParent(owner.Repository, owner.Revision,
                owner.DeploymentId, owner.ResourceLocations.ToImmutableDictionary());
            return AddConnections(InstitutionDeploymentRecorder.Begin(loaded, plan, message.RequestId,
                DateTimeOffset.UtcNow, lineage), message.RootCredentials);
        }
    }

    internal static InstitutionDeploymentAttempt Complete(InstitutionDeploymentAttempt record, RunState? state, string[] expected)
    {
        if (state?.PlanId != record.PlanId || state.Outcomes.Count != expected.Length ||
            !expected.All(id => state.Outcomes.TryGetValue(id, out var outcome) && outcome.StepId == id &&
                outcome.IsSuccessful && outcome.Secrets.Length == (id is "owned:registry" or "owned:library" or "owned:post-office" ? 1 : 0)))
            throw new AdoptionBlocked($"No matching successful {record.Name} checkpoint. Check the original realm and Campus name.");
        return InstitutionDeploymentRecorder.Complete(record, new(record.PlanId,
            expected.Select(id => state.Outcomes[id] with { Code = "catalog.adopted" }).ToImmutableArray()));
    }
}

internal sealed class AdoptionBlocked(string message) : Exception(message);

// One outstanding review per worker. A restart, a newer preview or changed inputs require another preview.
internal sealed class AdoptionReview
{
    private (Guid Id, string Fingerprint, DateTimeOffset Until)? pending;

    // Called under both deployment leases, always in University -> Campus order.
    internal async Task<ImmutableArray<AdoptionEntry>> ApplyAsync(CatalogAdoptionRequested request,
        IInstitutionDeploymentStore catalog, InstitutionDeploymentAttempt[] records, CancellationToken ct)
    {
        var missing = new List<InstitutionDeploymentAttempt>();
        foreach (var record in records)
        {
            var current = await catalog.ReadAsync(record.DeploymentId, ct);
            if (current is null) missing.Add(record);
            else if (current.Provisioned is not { } prior || current.LatestAttempt.RequestId != prior.RequestId ||
                current.LatestAttempt.Status != InstitutionDeploymentStatus.Succeeded ||
                prior.PlanId != record.PlanId || prior.DefinitionSource != record.DefinitionSource ||
                prior.BindingsSource != record.BindingsSource || prior.Parent?.DeploymentId != record.Parent?.DeploymentId ||
                prior.Parent?.Repository != record.Parent?.Repository || prior.Parent?.Revision != record.Parent?.Revision ||
                prior.Resources.Count != record.Resources.Count || record.Resources.Any(pair =>
                    !prior.Resources.TryGetValue(pair.Key, out var old) || old.Provider != pair.Value.Provider ||
                    !old.Connection.OrderBy(x => x.Key).SequenceEqual(pair.Value.Connection.OrderBy(x => x.Key)) ||
                    !old.Settings.OrderBy(x => x.Key).SequenceEqual(pair.Value.Settings.OrderBy(x => x.Key)) ||
                    !old.Secrets.SequenceEqual(pair.Value.Secrets)))
                throw new AdoptionBlocked($"Existing {record.Name} catalog entry conflicts. No records changed.");
        }
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Plans = records.Select(x => x.PlanId), Missing = missing.Select(x => x.DeploymentId),
            Credentials = request.RootCredentials.OrderBy(x => x.Key, StringComparer.Ordinal)
        })));
        if (request.ApprovedPreviewId is { } id)
        {
            if (pending is not { } preview || preview.Id != id || preview.Until <= DateTimeOffset.UtcNow ||
                preview.Fingerprint != fingerprint)
                throw new AdoptionBlocked("Preview expired or changed. Preview again.");
            pending = null;
            foreach (var record in missing) await catalog.SaveAttemptAsync(record, ct);
        }
        else pending = (request.RequestId, fingerprint, DateTimeOffset.UtcNow.AddMinutes(10));

        return records.Select(record => new AdoptionEntry(record.Name, record.DeploymentId,
            !missing.Contains(record) ? AdoptionStatus.AlreadyRecorded :
            request.ApprovedPreviewId is null ? AdoptionStatus.Ready : AdoptionStatus.Restored)).ToImmutableArray();
    }
}
