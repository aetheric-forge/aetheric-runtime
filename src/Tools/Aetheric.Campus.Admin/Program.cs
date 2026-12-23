using System.Text.Json;
using Aetheric.Provisioning.Persistence;
using AethericForge.Runtime.Institutions.Campus.Participation;

namespace Aetheric.Campus.Admin;

public static class Administration
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2 || !int.TryParse(args[1], out var revision))
        {
            Console.Error.WriteLine("Usage: Aetheric.Campus.Admin DIRECTORY EXPECTED_REVISION < changes.json");
            return 2;
        }
        try
        {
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
