using AethericForge.Runtime.Institutions.Abstractions.Models;

namespace AethericForge.Runtime.Institutions.Abstractions.Primitives;

/// <summary>Optional factory contract. The host supplies the pinned institution ID and verified actor.</summary>
public interface IInstitutionQueries
{
    IReadOnlyCollection<InstitutionQuery> Queries { get; }
}

public sealed record QueryActor(Guid PrincipalId, Guid ParticipantId, string Issuer, string Subject,
    string? Client, Guid Correlation);

/// <summary>Read-only, argument-free queries. Handlers remain responsible for resource visibility.</summary>
public sealed record InstitutionQuery(CapabilityDefinition Definition, string Output, string Permission,
    Func<IServiceProvider, QueryActor, CancellationToken, Task<object>> ReadAsync);
