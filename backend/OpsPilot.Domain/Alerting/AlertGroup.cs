namespace OpsPilot.Domain.Alerting;

/// <summary>
/// A sender's alert group (Alertmanager's <c>groupKey</c>) and the incident it currently feeds (ADR 0035 decision 4).
/// While that incident is not Resolved, further notifications for the group attach to it.
/// </summary>
public sealed class AlertGroup
{
    public const int MaxGroupKeyLength = 1000;

    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IntegrationId { get; set; }
    /// <summary>Lowercase hex SHA-256 of the full group key; the group key itself may be cut for display.</summary>
    public string GroupKeyHash { get; set; } = string.Empty;
    public string GroupKey { get; set; } = string.Empty;
    public string GroupLabelsJson { get; set; } = "{}";
    public Guid? CurrentIncidentId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
