using System.Text.Json;
using Aetheric.Provisioning.Persistence;
using AethericForge.Runtime.Institutions.Campus.Participation;

namespace Aetheric.Campus.Admin;

public static class Administration
{
    public static async Task<int> Main(string[] args)
    {
        var admit = args.Length == 3 && args[2] == "admit-agent";
        if ((!admit && args.Length != 2) || !int.TryParse(args[1], out var revision))
        {
            Console.Error.WriteLine("Usage: Aetheric.Campus.Admin DIRECTORY EXPECTED_REVISION [admit-agent] < changes.json");
            return 2;
        }
        try
        {
            if (admit)
            {
                var input = await JsonSerializer.DeserializeAsync<AgentAdmission>(Console.OpenStandardInput(), Journal.Format)
                    ?? throw new ArgumentException("Missing admission.");
                Console.WriteLine(await AdmitAgentAsync(args[0], revision, input, CancellationToken.None));
                return 0;
            }
            var changes = await JsonSerializer.DeserializeAsync<Change[]>(Console.OpenStandardInput(), Journal.Format);
            Console.WriteLine(await ApplyAsync(args[0], revision, changes ?? [], CancellationToken.None));
            return 0;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or KeyNotFoundException
            or ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Participation update failed. {error.Message}");
            return 1;
        }
    }

    public sealed record AgentAdmission(Guid PrincipalId, Guid ParticipantId, string Institution,
        string DisplayName, Guid Sponsor, Guid? Operator, ExternalIdentity? SyncedIdentity = null);

    public static async Task<int> AdmitAgentAsync(string directory, int revision, AgentAdmission input, CancellationToken ct)
    {
        var journal = await Journal.ReadAsync(Path.Combine(directory, "participation.json"), ct);
        if (journal.Entries.Length != revision) throw new InvalidOperationException("Stale journal revision.");
        var register = ParticipationRegister.Replay(journal.Entries);
        if (register.FindPrincipal(input.PrincipalId)?.Kind != PrincipalKind.Agentic)
            throw new InvalidOperationException("Expected a registered Campus agent.");
        var changes = new List<Change>();
        if (input.SyncedIdentity is { } identity)
        {
            if (!Uri.TryCreate(identity.Issuer, UriKind.Absolute, out var issuer) || issuer.Scheme != "https")
                throw new ArgumentException("Use the verified HTTPS Keycloak issuer.");
            if (register.Resolve(identity)?.Id != input.PrincipalId)
                changes.Add(new BindIdentity(input.PrincipalId, identity));
        }
        changes.Add(new Admit(input.ParticipantId, input.PrincipalId, input.Institution,
            input.DisplayName, "Campus agent", input.Sponsor, input.Operator));
        // ApplyAsync checks the same revision again under the writer lock.
        return await ApplyAsync(directory, revision, changes.ToArray(), ct);
    }

    public static async Task<int> ApplyAsync(string directory, int revision, Change[] changes, CancellationToken ct)
    {
        if (changes.Length == 0 || changes.Any(c => c is null)) throw new ArgumentException("Invalid batch.");
        var files = new FileStorage(directory);
        await using var lease = await FileStorage.LockAsync(files.PathFor("participation", ".lock"), ct);
        var path = Path.Combine(directory, "participation.json");
        Journal current;
        try { current = await Journal.ReadAsync(path, ct); }
        catch (FileNotFoundException) when (revision == 0) { current = new(1, []); }
        if (current.Entries.Length != revision) throw new InvalidOperationException("Stale journal revision.");

        var at = DateTimeOffset.UtcNow;
        var next = new Journal(1, [.. current.Entries, .. changes.Select(c => new Entry(Environment.UserName, at, c))]);
        ParticipationRegister.Replay(next.Entries);
        await FileStorage.WriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(next, Journal.Format), ct);
        return next.Entries.Length;
    }
}
