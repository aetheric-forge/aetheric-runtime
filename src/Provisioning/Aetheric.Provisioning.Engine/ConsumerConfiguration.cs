using System.Collections.Immutable;

namespace Aetheric.Provisioning.Engine;

// Private consumer artifact, delivered independently of the public institution catalog.
public sealed record ConsumerConfiguration(int Version, string Module, string DeploymentId,
    string InstitutionId, string InstitutionVersion, string Environment, string PlanId,
    ImmutableDictionary<string, string> Settings)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ProvisioningRequestId { get; init; }
    public string InstitutionName { get; init; } = "Parallel You";
    public string Description { get; init; } = "A private practice for preserving observations, reflection, and chosen direction.";
    public override string ToString() => $"ConsumerConfiguration {{ DeploymentId = {DeploymentId}, Settings = [redacted] }}";
}

public interface IConsumerConfigurationStore
{
    Task WriteAsync(ConsumerConfiguration configuration, CancellationToken cancellationToken);
}
