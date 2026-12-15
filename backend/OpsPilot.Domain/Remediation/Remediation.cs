using OpsPilot.Domain.Incidents;

namespace OpsPilot.Domain.Remediation;

/// <summary>Risk levels from ADR 0025. R0 and R1 need no approval; R2 to R4 need one approval.</summary>
public enum RiskLevel
{
    R0,
    R1,
    R2,
    R3,
    R4
}

public enum RemediationPlanStatus
{
    Proposed,
    Requested,
    Approved,
    Rejected,
    Expired,
    Superseded,
    Executing,
    Executed,
    Failed
}

public enum ApprovalStatus
{
    Pending,
    Approved,
    Rejected,
    Expired,
    Invalidated
}

public enum AgentActionStatus
{
    Pending,
    Executing,
    Succeeded,
    Failed,
    Unknown
}

public enum VerificationOutcome
{
    Recovered,
    PartiallyRecovered,
    NotRecovered,
    VerificationUnavailable
}

public enum IncidentReportStatus
{
    Generating,
    Ready,
    Failed
}

public enum ReportTrigger
{
    Verification,
    ManualResolution
}

/// <summary>One version of a remediation plan for an incident (contract section 5).</summary>
public sealed class RemediationPlan
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IncidentId { get; set; }
    public Guid SourceTaskId { get; set; }
    public int Version { get; set; }
    public string ActionType { get; set; } = string.Empty;
    public string TargetService { get; set; } = string.Empty;
    public IncidentEnvironment Environment { get; set; }
    /// <summary>The checked parameters as canonical JSON (string and integer values only).</summary>
    public string ParametersJson { get; set; } = "{}";
    /// <summary>The proposal's parameters, kept so the UI can show the edit as a diff.</summary>
    public string ProposedParametersJson { get; set; } = "{}";
    public RiskLevel RiskLevel { get; set; }
    public bool RequiresApproval { get; set; }
    public string ActionHash { get; set; } = string.Empty;
    public string Rationale { get; set; } = string.Empty;
    public int? HypothesisRank { get; set; }
    public string? Justification { get; set; }
    public RemediationPlanStatus Status { get; set; } = RemediationPlanStatus.Requested;
    public Guid RequestedByUserId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public byte[] RowVersion { get; set; } = [];

    public bool IsOpen => Status is RemediationPlanStatus.Requested or RemediationPlanStatus.Proposed;
}

public sealed class Approval
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IncidentId { get; set; }
    public Guid PlanId { get; set; }
    public int PlanVersion { get; set; }
    public string ActionHash { get; set; } = string.Empty;
    public RiskLevel RiskLevel { get; set; }
    public ApprovalStatus Status { get; set; } = ApprovalStatus.Pending;
    public Guid RequestedByUserId { get; set; }
    public Guid? DecidedByUserId { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset RequestedAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public DateTimeOffset? DecidedAtUtc { get; set; }
    public string? DecisionIdempotencyKey { get; set; }
    /// <summary>The action this approval authorized; a granted approval authorizes exactly one execution.</summary>
    public Guid? ConsumedByActionId { get; set; }
    public byte[] RowVersion { get; set; } = [];

    /// <summary>R4 approvals need a justification note (ADR 0025).</summary>
    public bool JustificationRequired => RiskLevel == RiskLevel.R4;

    public bool IsExpiredAt(DateTimeOffset now) => Status == ApprovalStatus.Pending && now >= ExpiresAtUtc;
}

public sealed class AgentAction
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IncidentId { get; set; }
    public Guid PlanId { get; set; }
    public Guid ApprovalId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string ActionType { get; set; } = string.Empty;
    public string TargetService { get; set; } = string.Empty;
    public string ParametersJson { get; set; } = "{}";
    public AgentActionStatus Status { get; set; } = AgentActionStatus.Pending;
    public int Attempt { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? StartedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public string? ResultJson { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public Guid? BaselineEvidenceId { get; set; }
    public byte[] RowVersion { get; set; } = [];

    public static string KeyFor(Guid approvalId) => $"approval:{approvalId:D}";

    public bool IsTerminal => Status is AgentActionStatus.Succeeded or AgentActionStatus.Failed;
}

public sealed class RecoveryVerification
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IncidentId { get; set; }
    public Guid ActionId { get; set; }
    public VerificationOutcome Outcome { get; set; }
    public string Reason { get; set; } = string.Empty;
    /// <summary>Baseline, post-check, healthy levels and per-metric criteria as JSON.</summary>
    public string CriteriaJson { get; set; } = "{}";
    public string EvidenceIdsJson { get; set; } = "[]";
    public DateTimeOffset VerifiedAtUtc { get; set; }
}

public sealed class IncidentReport
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IncidentId { get; set; }
    public int Version { get; set; }
    public IncidentReportStatus Status { get; set; } = IncidentReportStatus.Generating;
    public ReportTrigger Trigger { get; set; }
    public string? FactsJson { get; set; }
    public string? NarrativeJson { get; set; }
    public string? Markdown { get; set; }
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? GeneratedAtUtc { get; set; }
    public byte[] RowVersion { get; set; } = [];
}

/// <summary>Identifiers shared with the UI and the Agent Runtime (docs/api-contracts/remediation-v1.md section 1).</summary>
public static class RemediationVocabulary
{
    public const string RestartService = "RestartService";
    public const string ScaleDeployment = "ScaleDeployment";
    public const string RollbackDeployment = "RollbackDeployment";

    public const string ReplicasParameter = "replicas";
    public const string ToVersionParameter = "to_version";

    public const int MinReplicas = 1;
    public const int MaxReplicas = 10;
}
