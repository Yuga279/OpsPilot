namespace OpsPilot.Domain.Incidents;

public enum IncidentEventType
{
    Created,
    FieldChanged,
    StatusChanged,
    Assigned,
    Reopened,
    // ADR 0035: an alert of the incident's group fired, or the last firing alert cleared. Neither changes the status.
    AlertFired,
    AlertResolved
}

public sealed class IncidentEvent
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IncidentId { get; set; }
    public IncidentEventType Type { get; set; }
    public string ActorId { get; set; } = string.Empty;
    public DateTimeOffset OccurredAtUtc { get; set; }
    public string? FieldName { get; set; }
    public string? FromValue { get; set; }
    public string? ToValue { get; set; }
}
