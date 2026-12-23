using System.Collections.Immutable;
using Aetheric.Provisioning.Engine;
using Aetheric.Provisioning.Persistence;
using Aetheric.Provisioning.Worker;
using Xunit;

namespace Aetheric.Provisioning.Tests;

public sealed class CatalogAdoptionTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
    private readonly CatalogAdoptionRequested preview = new(Guid.NewGuid(), new("", ""), new("", ""),
        new Dictionary<string, RootCredentialPayload>(), null);

    private InstitutionDeploymentAttempt Record(string name)
    {
        var source = InlineSourceDocuments.Build(name, preview.University).Definition.Provenance;
        return new(InstitutionDeploymentAttempt.Identity(source.Repository, name, "production"), Guid.NewGuid(),
            name, name, "", "1", "production", null, source, source, name + "-plan",
            InstitutionDeploymentStatus.Succeeded, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            ImmutableDictionary<string, ProvisionedResource>.Empty, [], []);
    }

    [Fact]
    public async Task Preview_is_read_only_and_approval_is_bound_to_verified_inputs_and_single_use()
    {
        var store = new FileInstitutionDeploymentStore(directory);
        var review = new AdoptionReview();
        var root = Record("university");
        var campus = Record("campus");
        var request = preview with { ApprovedPreviewId = preview.RequestId, RequestId = Guid.NewGuid() };
        await Assert.ThrowsAsync<AdoptionBlocked>(() => review.ApplyAsync(request, store, [root, campus], default));
        var entries = await review.ApplyAsync(preview, store, [root, campus], default);
        Assert.All(entries, x => Assert.Equal(AdoptionStatus.Ready, x.Status));
        await Assert.ThrowsAsync<AdoptionBlocked>(() => review.ApplyAsync(request, store,
            [root, campus with { PlanId = "changed" }], default));
        Assert.Empty(await store.ListAsync(null, null, default));
        var restored = await review.ApplyAsync(request, store, [root, campus], default);
        Assert.All(restored, x => Assert.Equal(AdoptionStatus.Restored, x.Status));
        Assert.Equal(2, (await store.ListAsync(null, null, default)).Count);
        await Assert.ThrowsAsync<AdoptionBlocked>(() => review.ApplyAsync(request, store, [root, campus], default));
        var repeated = await review.ApplyAsync(preview, store, [root, campus], default);
        Assert.All(repeated, x => Assert.Equal(AdoptionStatus.AlreadyRecorded, x.Status));
    }

    [Fact]
    public async Task Conflicting_child_blocks_both_writes()
    {
        var store = new FileInstitutionDeploymentStore(directory);
        var root = Record("university");
        var campus = Record("campus");
        await store.SaveAttemptAsync(campus with { PlanId = "other" }, default);
        await Assert.ThrowsAsync<AdoptionBlocked>(() => new AdoptionReview().ApplyAsync(preview, store, [root, campus], default));
        Assert.Null(await store.ReadAsync(root.DeploymentId, default));
        Assert.Equal("other", (await store.ReadAsync(campus.DeploymentId, default))!.Provisioned!.PlanId);
    }

    [Fact]
    public void Checkpoint_must_match_plan_steps_status_and_credential_count()
    {
        var record = Record("university");
        const string id = "owned:registry";
        var done = new StepOutcome(id, OutcomeStatus.AlreadySatisfied, "state.completed", [new("ref")]);
        RunState State(StepOutcome step) => new(record.PlanId, ImmutableDictionary<string, StepOutcome>.Empty.Add(id, step));
        foreach (var bad in new RunState?[] { null, State(done) with { PlanId = "different" },
            State(done with { Status = OutcomeStatus.Failed }), State(done with { Secrets = [] }),
            State(done with { StepId = "unexpected" }) })
            Assert.Throws<AdoptionBlocked>(() => CatalogAdoptionConsumer.Complete(record, bad, [id]));
        var accepted = CatalogAdoptionConsumer.Complete(record, State(done), [id]);
        Assert.Equal("catalog.adopted", Assert.Single(accepted.Outcomes).Code);
    }

    public void Dispose() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
}
