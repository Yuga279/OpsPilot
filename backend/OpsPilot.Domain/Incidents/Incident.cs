using OpsPilot.Domain.Tenancy;

namespace OpsPilot.Domain.Incidents;

public sealed class Incident
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Number { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public IncidentSeverity Severity { get; set; } = IncidentSeverity.Medium;
    public IncidentEnvironment Environment { get; set; } = IncidentEnvironment.Production;
    public IncidentSource Source { get; set; } = IncidentSource.Manual;
    public IncidentStatus Status { get; set; } = IncidentStatus.New;
    public Guid? ServiceId { get; set; }
    public Service? Service { get; set; }
    public Guid? AssigneeId { get; set; }
    public User? Assignee { get; set; }
    public string? ResolutionNote { get; set; }
    public bool ManualResolution { get; set; }
    public DateTimeOffset? ResolvedAtUtc { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public byte[] RowVersion { get; set; } = [];
    public ICollection<IncidentEvent> Events { get; set; } = [];

    public static void ValidateText(string title, string? description)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new InvalidOperationException("Incident title is required.");
        if (title.Trim().Length > 200)
            throw new InvalidOperationException("Incident title cannot exceed 200 characters.");
        if (description?.Length > 10_000)
            throw new InvalidOperationException("Incident description cannot exceed 10,000 characters.");
    }

    public bool TryGetManualTransition(IncidentStatus target, bool hasActiveInvestigation, string? note, out string? reason)
    {
        reason = null;
        if (target == Status)
        {
            reason = "The incident is already in the requested status.";
            return false;
        }

        var allowed = (Status, target) switch
        {
            (IncidentStatus.New, IncidentStatus.Triaging) => true,
            (IncidentStatus.New, IncidentStatus.Resolved) => true,
            (IncidentStatus.Triaging, IncidentStatus.Resolved) => true,
            (IncidentStatus.Investigating, IncidentStatus.Resolved) => !hasActiveInvestigation,
            (IncidentStatus.Failed, IncidentStatus.Resolved) => true,
            (IncidentStatus.Investigating, IncidentStatus.Triaging) => !hasActiveInvestigation,
            (IncidentStatus.Failed, IncidentStatus.Triaging) => true,
            (IncidentStatus.Resolved, IncidentStatus.Triaging) => true,
            _ => false
        };

        if (!allowed)
        {
            reason = $"Manual transition from {Status} to {target} is not allowed.";
            return false;
        }

        if (target == IncidentStatus.Resolved && string.IsNullOrWhiteSpace(note))
        {
            reason = "A resolution note is required.";
            return false;
        }

        if (Status == IncidentStatus.Resolved && target == IncidentStatus.Triaging && string.IsNullOrWhiteSpace(note))
        {
            reason = "A reopen reason is required.";
            return false;
        }

        return true;
    }

    public bool CanSystemTransition(IncidentStatus target)
    {
        return (Status, target) switch
        {
            (IncidentStatus.New, IncidentStatus.Investigating) => true,
            (IncidentStatus.Triaging, IncidentStatus.Investigating) => true,
            (IncidentStatus.Failed, IncidentStatus.Investigating) => true,
            (IncidentStatus.Investigating, IncidentStatus.Investigating) => true,
            (IncidentStatus.Investigating, IncidentStatus.Triaging) => true,
            (IncidentStatus.Investigating, IncidentStatus.Failed) => true,
            (IncidentStatus.Investigating, IncidentStatus.AwaitingApproval) => true,
            // A rejected or expired request returns the incident to Triaging; the Engineer may request again.
            (IncidentStatus.Triaging, IncidentStatus.AwaitingApproval) => true,
            (IncidentStatus.AwaitingApproval, IncidentStatus.Triaging) => true,
            (IncidentStatus.AwaitingApproval, IncidentStatus.Remediating) => true,
            (IncidentStatus.Remediating, IncidentStatus.Verifying) => true,
            (IncidentStatus.Remediating, IncidentStatus.Failed) => true,
            (IncidentStatus.Verifying, IncidentStatus.Resolved) => true,
            (IncidentStatus.Verifying, IncidentStatus.Failed) => true,
            _ => false
        };
    }

    public void ApplySystemTransition(IncidentStatus target)
    {
        if (!CanSystemTransition(target))
            throw new InvalidOperationException($"System transition from {Status} to {target} is not allowed.");
        Status = target;
    }

    public bool IsValidNumber()
    {
        if (Number.Length != 10 || !Number.StartsWith("INC-", StringComparison.Ordinal))
            return false;
        foreach (var character in Number.AsSpan(4))
        {
            if (character is < '0' or > '9')
                return false;
        }
        return true;
    }
}
