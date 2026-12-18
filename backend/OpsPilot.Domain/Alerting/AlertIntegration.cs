using OpsPilot.Domain.Incidents;

namespace OpsPilot.Domain.Alerting;

public enum AlertIntegrationFormat
{
    Alertmanager,
    Generic
}

/// <summary>
/// A sender that may open incidents for one tenant (ADR 0035). The key itself is never stored: only its SHA-256
/// hash and a short prefix used to find the row.
/// </summary>
public sealed class AlertIntegration
{
    public const int MaxNameLength = 100;
    public const int MaxServiceLabelLength = 100;
    public const string DefaultServiceLabel = "service";

    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Name { get; set; } = string.Empty;
    public AlertIntegrationFormat Format { get; set; }
    public string KeyPrefix { get; set; } = string.Empty;
    public byte[] KeyHash { get; set; } = [];
    public IncidentSeverity DefaultSeverity { get; set; } = IncidentSeverity.Medium;
    public IncidentEnvironment DefaultEnvironment { get; set; } = IncidentEnvironment.Production;
    public string ServiceLabel { get; set; } = DefaultServiceLabel;
    public bool Active { get; set; } = true;
    public Guid CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? LastUsedAtUtc { get; set; }
    public DateTimeOffset? RevokedAtUtc { get; set; }
    public uint RowVersion { get; set; }

    public bool IsRevoked => RevokedAtUtc is not null;

    /// <summary>The actor ID written to incident events and audit records for this integration.</summary>
    public static string ActorIdFor(Guid integrationId) => $"alert-integration:{integrationId}";
}
