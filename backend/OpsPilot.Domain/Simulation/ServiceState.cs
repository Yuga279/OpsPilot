namespace OpsPilot.Domain.Simulation;

public enum ServiceHealth
{
    Healthy,
    Degraded,
    Unhealthy
}

/// <summary>Simulated runtime state of one service in one tenant (ADR 0007). Phase 5 actions change these rows.</summary>
public sealed class ServiceState
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string ServiceKey { get; set; } = string.Empty;
    public string DeployedVersion { get; set; } = string.Empty;
    public string? PreviousVersion { get; set; }
    public int Replicas { get; set; }
    public ServiceHealth Health { get; set; }
    public string? ActiveScenario { get; set; }
    public DateTimeOffset? ScenarioStartedAtUtc { get; set; }
    public DateTimeOffset LastDeployedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public byte[] RowVersion { get; set; } = [];
}
