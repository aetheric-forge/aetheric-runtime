using System.Text.Json;
using System.Text.Json.Serialization;
using AethericForge.Runtime.Abstractions.Interfaces.Identity.Lifecycle;

namespace AethericForge.Runtime.Institutions.Campus.Participation;

public sealed record Journal(int Version, Entry[] Entries)
{
    public static readonly JsonSerializerOptions Format = new()
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    public static async Task<Journal> ReadAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return await JsonSerializer.DeserializeAsync<Journal>(stream, Format, ct) is { Version: 1 } journal
            ? journal : throw new InvalidDataException("Unsupported participation journal.");
    }
}

// Only trusted authentication adapters construct this request. Never include credentials.
public sealed record Authentication(ExternalIdentity Identity, string? Client, string? Session, string Correlation);
public sealed record ParticipationContext(Authentication Authentication, Principal Principal, Participant Participant);
public enum ResolutionStatus
{
    InvalidIdentity, UnknownPrincipal, InactivePrincipal, NoParticipation,
    InstitutionRequired, InactiveParticipant, Active
}
public sealed record Resolution(ResolutionStatus Status, Principal? Principal = null,
    Participant? Participant = null, ParticipationContext? Context = null);

public interface ICampusIdentity
{
    Task<Resolution> ResolveAsync(Authentication authentication, string? institution, CancellationToken ct);
}

public sealed class CampusIdentity(string? journalPath) : ICampusIdentity
{
    public async Task<Resolution> ResolveAsync(Authentication authentication, string? institution, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(authentication.Identity.Issuer) ||
            string.IsNullOrWhiteSpace(authentication.Identity.Subject))
            return new(ResolutionStatus.InvalidIdentity);
        if (journalPath == null) return new(ResolutionStatus.UnknownPrincipal);
        var register = ParticipationRegister.Replay((await Journal.ReadAsync(journalPath, ct)).Entries);
        var principal = register.Resolve(authentication.Identity);
        if (principal == null) return new(ResolutionStatus.UnknownPrincipal);
        if (principal.State != IdentityState.Active) return new(ResolutionStatus.InactivePrincipal, principal);

        var matches = register.ForPrincipal(principal.Id)
            .Where(p => institution == null || p.Institution == institution).Take(2).ToArray();
        if (matches.Length == 0) return new(ResolutionStatus.NoParticipation, principal);
        if (matches.Length > 1) return new(ResolutionStatus.InstitutionRequired, principal);
        var participant = matches[0];
        if (participant.State != IdentityState.Active)
            return new(ResolutionStatus.InactiveParticipant, principal, participant);
        return new(ResolutionStatus.Active, principal, participant, new(authentication, principal, participant));
    }
}

/// <summary>Institutional participation only. Callers must also enforce operation permissions.</summary>
public static class InstitutionalParticipation
{
    public static async Task<ParticipationContext?> ResolveParticipantAsync(this ICampusIdentity campus,
        Authentication authentication, string institution, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(institution)) return null;
        var resolution = await campus.ResolveAsync(authentication, institution, ct);
        return resolution is { Status: ResolutionStatus.Active, Context: { } context }
            && context.Authentication == authentication
            && context.Principal is { State: IdentityState.Active, Kind: PrincipalKind.Human or PrincipalKind.Agentic }
            && context.Participant.State == IdentityState.Active
            && context.Participant.PrincipalId == context.Principal.Id
            && context.Participant.Classification == context.Principal.Kind
            && context.Participant.Institution == institution ? context : null;
    }
}
