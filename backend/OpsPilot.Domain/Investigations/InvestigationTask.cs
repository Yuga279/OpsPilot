namespace OpsPilot.Domain.Investigations;

public enum InvestigationTaskKind
{
    Investigate
}

/// <summary>Active statuses are the first three values; the SQL filtered unique index relies on this order.</summary>
public enum InvestigationTaskStatus
{
    Queued,
    Dispatched,
    Running,
    Succeeded,
    Failed,
    Cancelled,
    TimedOut
}

public sealed class InvestigationTask
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IncidentId { get; set; }
    public InvestigationTaskKind Kind { get; set; } = InvestigationTaskKind.Investigate;
    public InvestigationTaskStatus Status { get; set; } = InvestigationTaskStatus.Queued;
    public string? CurrentStep { get; set; }
    public bool CancellationRequested { get; set; }
    public int Attempt { get; set; } = 1;
    public string IdempotencyKey { get; set; } = string.Empty;
    public Guid CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? DispatchedAtUtc { get; set; }
    public DateTimeOffset? StartedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public DateTimeOffset DeadlineAtUtc { get; set; }
    public DateTimeOffset? LastEventAtUtc { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? TriageJson { get; set; }
    public string? ProposalJson { get; set; }
    public string? ModelUsageJson { get; set; }
    public bool ProposalRejected { get; set; }
    public byte[] RowVersion { get; set; } = [];

    public bool IsActive => IsActiveStatus(Status);
    public bool IsTerminal => !IsActive;

    public static bool IsActiveStatus(InvestigationTaskStatus status) =>
        status is InvestigationTaskStatus.Queued or InvestigationTaskStatus.Dispatched or InvestigationTaskStatus.Running;

    public void MarkDispatched(DateTimeOffset now)
    {
        Status = InvestigationTaskStatus.Dispatched;
        DispatchedAtUtc = now;
    }

    /// <summary>The first event moves a dispatched task to running.</summary>
    public void MarkRunning(DateTimeOffset now)
    {
        if (Status != InvestigationTaskStatus.Dispatched)
            return;
        Status = InvestigationTaskStatus.Running;
        StartedAtUtc ??= now;
    }

    public void Complete(InvestigationTaskStatus terminal, DateTimeOffset now, string? errorCode = null, string? errorMessage = null)
    {
        if (IsActiveStatus(terminal))
            throw new ArgumentException("A completed task needs a terminal status.", nameof(terminal));
        Status = terminal;
        CompletedAtUtc = now;
        ErrorCode = Truncate(errorCode, 100);
        ErrorMessage = Truncate(errorMessage, 2000);
    }

    /// <summary>Puts the task back in the queue for another dispatch (watchdog requeue).</summary>
    public void Requeue()
    {
        Attempt++;
        Status = InvestigationTaskStatus.Queued;
        DispatchedAtUtc = null;
        LastEventAtUtc = null;
    }

    private static string? Truncate(string? value, int maxLength) =>
        value is null || value.Length <= maxLength ? value : value[..maxLength];
}

public sealed class InvestigationEvent
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid TaskId { get; set; }
    public int Sequence { get; set; }
    public string Type { get; set; } = string.Empty;
    public string? Step { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public DateTimeOffset OccurredAtUtc { get; set; }
}

public enum EvidenceKind
{
    Health,
    Latency,
    ErrorRate,
    DbPool,
    Deployments,
    Logs,
    KnowledgeReference,
    /// <summary>Phase 5: target metrics captured immediately before an action runs (ADR 0027).</summary>
    PreActionBaseline,
    /// <summary>Phase 5: the same metrics captured after the settle period.</summary>
    PostActionCheck
}

public sealed class IncidentEvidence
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IncidentId { get; set; }
    public Guid TaskId { get; set; }
    public EvidenceKind Kind { get; set; }
    public string? ServiceKey { get; set; }
    /// <summary>Normalized operation|service|window|query; unique per task so repeats return the same row.</summary>
    public string RequestKey { get; set; } = string.Empty;
    public string? Query { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string ResultJson { get; set; } = "{}";
    public DateTimeOffset? WindowStartUtc { get; set; }
    public DateTimeOffset? WindowEndUtc { get; set; }
    public DateTimeOffset CapturedAtUtc { get; set; }
}

public enum HypothesisStatus
{
    Supported,
    Unverified
}

public sealed class RootCauseHypothesis
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid IncidentId { get; set; }
    public Guid TaskId { get; set; }
    public int Rank { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Statement { get; set; } = string.Empty;
    public double Confidence { get; set; }
    public string SupportingEvidenceIdsJson { get; set; } = "[]";
    public string CitedChunkIdsJson { get; set; } = "[]";
    public HypothesisStatus Status { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}

/// <summary>Identifiers shared with the Agent Runtime and the UI (docs/api-contracts/investigation-v1.md section 1).</summary>
public static class InvestigationVocabulary
{
    public static readonly IReadOnlyList<string> GraphSteps =
        ["TRIAGE", "COLLECT_EVIDENCE", "RETRIEVE_KNOWLEDGE", "GENERATE_HYPOTHESES", "PROPOSE_REMEDIATION"];

    public static readonly IReadOnlyList<string> EventTypes =
    [
        "StepStarted", "StepCompleted", "StepFailed", "EvidenceCollected", "KnowledgeRetrieved",
        "ModelFallback", "OutputRejected", "CancellationObserved"
    ];

    public static readonly IReadOnlyList<string> ErrorCodes =
    [
        "agent_unreachable", "agent_rejected", "model_unavailable", "invalid_model_output", "limit_exceeded",
        "deadline_exceeded", "evidence_unavailable", "knowledge_unavailable", "result_rejected",
        "watchdog_timeout", "internal_error"
    ];

    public static readonly IReadOnlyList<string> ActionAllowlist = ["RestartService", "ScaleDeployment", "RollbackDeployment"];

    public const string ScenarioId = "payment-db-pool-exhaustion";
}
