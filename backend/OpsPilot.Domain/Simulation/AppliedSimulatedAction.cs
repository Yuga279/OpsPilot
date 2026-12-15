namespace OpsPilot.Domain.Simulation;

/// <summary>
/// The simulator's record of an applied action (ADR 0026). The idempotency key is unique per tenant, so a repeated
/// key returns this recorded outcome instead of applying the effect again, and reconciliation can look it up.
/// </summary>
public sealed class AppliedSimulatedAction
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string ActionType { get; set; } = string.Empty;
    public string ServiceKey { get; set; } = string.Empty;
    public string OutcomeJson { get; set; } = "{}";
    public DateTimeOffset AppliedAtUtc { get; set; }
}
