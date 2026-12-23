using System.Text.Json.Serialization;
using AethericForge.Runtime.Abstractions.Interfaces.Identity.Lifecycle;
using static AethericForge.Runtime.Abstractions.Interfaces.Identity.Lifecycle.IdentityState;

namespace AethericForge.Runtime.Institutions.Campus.Participation;

public enum PrincipalKind { Human, Agentic, Service }
public sealed record ExternalIdentity(string Issuer, string Subject);
public sealed record Principal(Guid Id, PrincipalKind Kind, IdentityState State, DateTimeOffset Registered);
public sealed record Participant(Guid Id, Guid PrincipalId, string Institution, PrincipalKind Classification,
    string DisplayName, string Description, Guid? Sponsor, Guid? Operator, IdentityState State, DateTimeOffset Registered);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "action")]
[JsonDerivedType(typeof(RegisterPrincipal), "principal")]
[JsonDerivedType(typeof(BindIdentity), "bind")]
[JsonDerivedType(typeof(Admit), "admit")]
[JsonDerivedType(typeof(Assign), "assign")]
[JsonDerivedType(typeof(ChangePrincipal), "principalState")]
[JsonDerivedType(typeof(ChangeParticipant), "participantState")]
public abstract record Change;
public sealed record RegisterPrincipal(Guid Id, PrincipalKind Kind) : Change;
public sealed record BindIdentity(Guid PrincipalId, ExternalIdentity Identity) : Change;
public sealed record Admit(Guid Id, Guid PrincipalId, string Institution, string DisplayName,
    string Description, Guid? Sponsor, Guid? Operator) : Change;
public sealed record Assign(Guid Id, Guid? Sponsor, Guid? Operator) : Change;
public sealed record ChangePrincipal(Guid Id, IdentityState State) : Change;
public sealed record ChangeParticipant(Guid Id, IdentityState State) : Change;
public sealed record Entry(string Administrator, DateTimeOffset At, Change Change);

public sealed class ParticipationRegister
{
    private readonly Dictionary<Guid, Principal> principals = [];
    private readonly Dictionary<ExternalIdentity, Guid> bindings = [];
    private readonly Dictionary<Guid, Participant> participants = [];

    public Principal? FindPrincipal(Guid id) => principals.GetValueOrDefault(id);
    public Principal? Resolve(ExternalIdentity identity) =>
        bindings.TryGetValue(identity, out var id) ? principals[id] : null;
    public Participant? FindParticipant(Guid id) => participants.GetValueOrDefault(id);
    public IEnumerable<Participant> ForPrincipal(Guid id) => participants.Values.Where(p => p.PrincipalId == id);
    public Participant? FindParticipation(Guid id, string institution) =>
        ForPrincipal(id).SingleOrDefault(p => p.Institution == institution);

    public static ParticipationRegister Replay(IEnumerable<Entry> entries)
    {
        var register = new ParticipationRegister();
        foreach (var entry in entries)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(entry.Administrator);
            register.Apply(entry.Change, entry.At);
        }
        return register;
    }

    private void Apply(Change change, DateTimeOffset at)
    {
        switch (change)
        {
            case RegisterPrincipal c:
                if (c.Id == Guid.Empty || !Enum.IsDefined(c.Kind) ||
                    !principals.TryAdd(c.Id, new(c.Id, c.Kind, Active, at)))
                    throw new InvalidOperationException("Invalid or duplicate principal.");
                break;
            case BindIdentity c:
                ArgumentException.ThrowIfNullOrWhiteSpace(c.Identity?.Issuer);
                ArgumentException.ThrowIfNullOrWhiteSpace(c.Identity.Subject);
                if (FindPrincipal(c.PrincipalId)?.State != Active || !bindings.TryAdd(c.Identity, c.PrincipalId))
                    throw new InvalidOperationException("Inactive or unknown principal, or identity already bound.");
                break;
            case Admit c:
                ArgumentException.ThrowIfNullOrWhiteSpace(c.Institution);
                ArgumentException.ThrowIfNullOrWhiteSpace(c.DisplayName);
                ArgumentNullException.ThrowIfNull(c.Description);
                if (FindPrincipal(c.PrincipalId) is not { State: Active } owner ||
                    c.Id == Guid.Empty || FindParticipation(c.PrincipalId, c.Institution) != null)
                    throw new InvalidOperationException("Invalid admission or duplicate affiliation.");
                var member = new Participant(c.Id, owner.Id, c.Institution, owner.Kind, c.DisplayName,
                    c.Description, c.Sponsor, c.Operator, Active, at);
                ValidateRelationships(member);
                if (!participants.TryAdd(member.Id, member))
                    throw new InvalidOperationException("Duplicate participant.");
                break;
            case Assign c:
                var updated = participants[c.Id] with { Sponsor = c.Sponsor, Operator = c.Operator };
                if (updated.State == Retired) throw new InvalidOperationException("Retired participant.");
                ValidateRelationships(updated);
                participants[c.Id] = updated;
                break;
            case ChangePrincipal c:
                var principal = principals[c.Id];
                principals[c.Id] = principal with { State = Transition(principal.State, c.State) };
                break;
            case ChangeParticipant c:
                var participant = participants[c.Id];
                participants[c.Id] = participant with { State = Transition(participant.State, c.State) };
                break;
            default:
                throw new InvalidDataException("Unknown participation change.");
        }
    }

    private void ValidateRelationships(Participant participant)
    {
        if (participant.Classification == PrincipalKind.Agentic && participant.Sponsor == null)
            throw new InvalidOperationException("An agent requires a sponsor.");
        if (participant.Classification != PrincipalKind.Agentic && participant.Operator != null)
            throw new InvalidOperationException("Only agents have operators.");
        foreach (var id in new[] { participant.Sponsor, participant.Operator }.OfType<Guid>())
            if (id == participant.Id || FindParticipant(id) is not { State: Active } other ||
                other.Institution != participant.Institution || principals[other.PrincipalId].State != Active)
                throw new InvalidOperationException("Expected another active participant in this institution.");
    }

    private static IdentityState Transition(IdentityState from, IdentityState to) =>
        (from, to) switch
        {
            (Active, Suspended or Retired) or (Suspended, Active or Retired) => to,
            _ => throw new InvalidOperationException("Invalid lifecycle transition.")
        };
}
