using System.Text.Json;
using AethericForge.Runtime.Institutions.Abstractions.Models;

namespace AethericForge.Runtime.Institutions.Abstractions.Primitives;

/// <summary>Optional factory contract. The host binds declarations to the pinned institution.</summary>
public interface IInstitutionQueries
{
    IReadOnlyCollection<InstitutionQuery> Queries { get; }
    IReadOnlyCollection<InstitutionCommand> Commands => [];
}

public sealed record QueryActor(Guid PrincipalId, Guid ParticipantId, string Issuer, string Subject,
    string? Client, Guid Correlation);

public enum OperationKind { Query, Command }
public enum FieldType { String, Integer, Boolean, Number, Strings }
public sealed record ContractField(string Name, FieldType Type, bool Required = true);
public sealed record ResultContract(string Name, IReadOnlyList<ContractField> Fields, bool Many = false);

/// <summary>Discovery has no target. Invocation always carries a validated JSON object.</summary>
public sealed record CapabilityRequest(QueryActor Actor, string Institution, string Capability,
    OperationKind Kind, string Permission, JsonElement? Arguments);

public delegate Task<bool> CapabilityPolicy(IServiceProvider services, CapabilityRequest request, CancellationToken ct);
public delegate Task<object> CapabilityHandler(IServiceProvider services, CapabilityRequest request, CancellationToken ct);

public sealed record CapabilityContract(string Institution, CapabilityDefinition Definition,
    OperationKind Kind, IReadOnlyList<ContractField> Input, ResultContract Output,
    string Permission, string Scope, string Constraints, CapabilityPolicy AuthorizeAsync);

public sealed record InstitutionQuery(CapabilityContract Contract, CapabilityHandler ReadAsync);
public sealed record InstitutionCommand(CapabilityContract Contract, CapabilityHandler ExecuteAsync);

/// <summary>Only return public, institution-defined codes. Never include exception or resource data.</summary>
public sealed record ApplicationFailure(string Code, bool Conflict = false);
