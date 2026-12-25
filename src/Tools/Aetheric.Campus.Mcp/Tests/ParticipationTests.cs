using Aetheric.Campus.Admin;
using AethericForge.Runtime.Institutions.Campus.Participation;
using Xunit;
using static AethericForge.Runtime.Abstractions.Interfaces.Identity.Lifecycle.IdentityState;
using static AethericForge.Runtime.Institutions.Campus.Participation.ResolutionStatus;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

public sealed class ParticipationTests : IDisposable
{
    readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    readonly Guid human = Guid.NewGuid(), sponsor = Guid.NewGuid(), agent = Guid.NewGuid(), member = Guid.NewGuid();
    readonly ExternalIdentity identity = new("test", "subject");
    string PathName => Path.Combine(directory.FullName, "participation.json");
    Task<int> Apply(int revision, params Change[] changes) =>
        Administration.ApplyAsync(directory.FullName, revision, changes, default);
    Task<Resolution> Lookup(string? institution = null, ExternalIdentity? binding = null) =>
        new CampusIdentity(PathName).ResolveAsync(new(binding ?? identity, "client", "session", "trace"), institution, default);

    Task<int> Seed() => Apply(0,
        new RegisterPrincipal(human, PrincipalKind.Human),
        new Admit(sponsor, human, "one", "Human", "", null, null),
        new RegisterPrincipal(agent, PrincipalKind.Agentic),
        new BindIdentity(agent, identity),
        new Admit(member, agent, "one", "Agent", "example", sponsor, sponsor));

    [Fact]
    public async Task InstitutionalOperationsRequireActiveHumanOrAgentAtTarget()
    {
        var service = Guid.NewGuid();
        var revision = await Seed();
        revision = await Apply(revision, new BindIdentity(human, new("test", "human")),
            new RegisterPrincipal(service, PrincipalKind.Service), new BindIdentity(service, new("test", "service")),
            new Admit(Guid.NewGuid(), service, "one", "Service", "", null, null));
        var campus = new CampusIdentity(PathName);
        Task<ParticipationContext?> Actor(string subject, string institution = "one") =>
            campus.ResolveParticipantAsync(new(new("test", subject), "client", null, "trace"), institution, default);
        Assert.Equal(human, (await Actor("human"))!.Principal.Id);
        Assert.Equal(agent, (await Actor("subject"))!.Principal.Id);
        Assert.Null(await Actor("service"));
        Assert.Null(await Actor("missing"));
        Assert.Null(await Actor("subject", ""));
        Assert.Null(await Actor("subject", "two"));
        await Apply(revision, new ChangePrincipal(agent, Suspended), new ChangeParticipant(sponsor, Suspended));
        Assert.Null(await Actor("subject"));
        Assert.Null(await Actor("human"));
    }

    [Fact]
    public async Task SponsoredAdmissionLinksSyncedSubjectWithoutReplacingMcp()
    {
        var revision = await Seed();
        var target = Guid.NewGuid();
        var synced = new ExternalIdentity("https://issuer.example/realms/test", "directory-subject");
        var request = new Administration.AgentAdmission(agent, Guid.NewGuid(), "external-relations",
            "Agent", target, null, synced);
        Task<int> Run(Administration.AgentAdmission input) =>
            Administration.AdmitAgentAsync(directory.FullName, revision, input, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(request with { Sponsor = sponsor }));
        Assert.Equal(UnknownPrincipal, (await Lookup("external-relations", synced)).Status);
        revision = await Apply(revision, new Admit(target, human, "external-relations", "Sponsor", "", null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(request with { PrincipalId = human }));
        revision = await Run(request);
        Assert.Equal(agent, (await Lookup("external-relations", synced)).Context!.Principal.Id);
        Assert.Equal(request.ParticipantId, (await Lookup("external-relations")).Context!.Participant.Id);
        Assert.Equal(member, (await Lookup("one")).Context!.Participant.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(request));
    }

    [Fact]
    public async Task BindingsAreExactUniqueAndAtomic()
    {
        await Seed();
        var before = await File.ReadAllBytesAsync(PathName);
        foreach (var id in new[] { agent, human })
            await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(5,
                new RegisterPrincipal(Guid.NewGuid(), PrincipalKind.Service), new BindIdentity(id, identity)));
        Assert.Equal(UnknownPrincipal, (await Lookup(binding: new("other", "subject"))).Status);
        Assert.Equal(UnknownPrincipal, (await Lookup(binding: new("test", "subject "))).Status);
        Assert.Equal(before, await File.ReadAllBytesAsync(PathName));
        var second = new ExternalIdentity("other", "subject");
        await Apply(5, new BindIdentity(agent, second));
        Assert.Equal(member, (await Lookup(binding: second)).Context!.Participant.Id);
    }

    [Fact]
    public async Task AffiliationsRequireExplicitSelectionAndLocalReferences()
    {
        await Seed();
        Assert.Equal(NoParticipation, (await Lookup("two")).Status);
        var second = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Apply(5, new Admit(second, agent, "two", "Agent", "", sponsor, null)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(5, new Assign(member, sponsor, member)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Apply(5, new Admit(second, agent, "one", "Agent", "", sponsor, null)));
        var other = Guid.NewGuid();
        await Apply(5, new Admit(other, human, "two", "Human", "", null, null),
            new Admit(second, agent, "two", "Agent", "", other, null), new Assign(member, sponsor, null));
        Assert.Equal(InstitutionRequired, (await Lookup()).Status);
        Assert.Null((await Lookup()).Context);
        Assert.Equal(other, (await Lookup("two")).Context!.Participant.Sponsor);
        Assert.Null((await Lookup("one")).Context!.Participant.Operator);
        var journal = await Journal.ReadAsync(PathName, default);
        Assert.Equal(sponsor, Assert.IsType<Admit>(journal.Entries[4].Change).Operator);
        Assert.All(journal.Entries, e => Assert.False(string.IsNullOrWhiteSpace(e.Administrator)));
    }

    [Fact]
    public async Task OnlyActivePairsEstablishContext()
    {
        await Seed();
        await Apply(5, new ChangePrincipal(agent, Suspended));
        Assert.Equal(InactivePrincipal, (await Lookup()).Status);
        Assert.Null((await Lookup()).Context);
        await Apply(6, new ChangePrincipal(agent, AethericForge.Runtime.Abstractions.Interfaces.Identity.Lifecycle.IdentityState.Active),
            new ChangeParticipant(member, Suspended));
        Assert.Equal(InactiveParticipant, (await Lookup()).Status);
        Assert.Null((await Lookup()).Context);
        await Apply(8, new ChangeParticipant(member, Retired));
        Assert.Null((await Lookup()).Context);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(9, new ChangeParticipant(member, Suspended)));
        await Apply(9, new ChangePrincipal(agent, Retired));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Apply(10, new ChangePrincipal(agent, Suspended)));
    }

    [Fact]
    public async Task MissingOrMalformedStateCannotEstablishContext()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => Lookup());
        await File.WriteAllTextAsync(PathName, """{"Version":2,"Entries":[]}""");
        await Assert.ThrowsAsync<InvalidDataException>(() => Lookup());
        await Assert.ThrowsAsync<InvalidDataException>(() => Seed());
    }

    [Fact]
    public async Task ServiceBindingAloneDoesNotGrantParticipation()
    {
        await Apply(0, new RegisterPrincipal(agent, PrincipalKind.Service), new BindIdentity(agent, identity));
        Assert.Equal(NoParticipation, (await Lookup()).Status);
        Assert.Null((await Lookup()).Context);
    }

    [Fact]
    public async Task ConcurrentWritersCannotLoseAnUpdate()
    {
        await Seed();
        async Task<bool> Attempt(Guid id)
        {
            try { await Apply(5, new BindIdentity(id, new("new", "sub"))); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var results = await Task.WhenAll(Attempt(agent), Attempt(human));
        Assert.Single(results, success => success);
        Assert.Equal(6, (await Journal.ReadAsync(PathName, default)).Entries.Length);
    }

    public void Dispose() => directory.Delete(true);
}
