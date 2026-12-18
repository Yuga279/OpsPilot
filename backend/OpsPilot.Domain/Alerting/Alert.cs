namespace OpsPilot.Domain.Alerting;

public enum AlertStatus
{
    Firing,
    Resolved
}

/// <summary>One alert of a group, tracked by the sender's fingerprint, for one incident.</summary>
public sealed class Alert
{
    public const int MaxFingerprintLength = 64;
    public const int MaxAlertNameLength = 200;
    public const int MaxGeneratorUrlLength = 2000;

    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid GroupId { get; set; }
    public Guid IncidentId { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
    public AlertStatus Status { get; set; }
    public string AlertName { get; set; } = string.Empty;
    public string LabelsJson { get; set; } = "{}";
    public string AnnotationsJson { get; set; } = "{}";
    public string? GeneratorUrl { get; set; }
    public DateTimeOffset StartsAtUtc { get; set; }
    public DateTimeOffset? EndsAtUtc { get; set; }
    public DateTimeOffset FirstSeenAtUtc { get; set; }
    public DateTimeOffset LastSeenAtUtc { get; set; }
}
