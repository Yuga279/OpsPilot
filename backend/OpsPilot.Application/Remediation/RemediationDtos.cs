using System.Text.Json;
using OpsPilot.Application.Investigations;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Remediation;

namespace OpsPilot.Application.Remediation;

// Public response shapes (camelCase on the wire); see docs/api-contracts/remediation-v1.md section 3.

public sealed record RemediationRequestBody(Guid? TaskId, Dictionary<string, JsonElement>? Parameters, string? Justification);

public sealed record DecisionRequestBody(string? Decision, string? Comment, string? ActionHash);

public sealed record PolicyResponse(bool Allowed, string? RiskLevel, bool RequiresApproval, bool JustificationRequired, IReadOnlyList<string> Violations);

public sealed record PlanResponse(
    Guid Id,
    Guid IncidentId,
    Guid SourceTaskId,
    int Version,
    string ActionType,
    string TargetService,
    string Environment,
    IReadOnlyDictionary<string, object> Parameters,
    IReadOnlyDictionary<string, object> ProposedParameters,
    string RiskLevel,
    bool RequiresApproval,
    string ActionHash,
    string Rationale,
    int? HypothesisRank,
    string? Justification,
    string Status,
    Guid RequestedByUserId,
    string? RequestedByName,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record ApprovalResponse(
    Guid Id,
    Guid PlanId,
    Guid IncidentId,
    string IncidentNumber,
    string IncidentTitle,
    int PlanVersion,
    string ActionHash,
    string ActionType,
    string TargetService,
    string Environment,
    IReadOnlyDictionary<string, object> Parameters,
    string RiskLevel,
    bool JustificationRequired,
    string Status,
    Guid RequestedByUserId,
    string? RequestedByName,
    Guid? DecidedByUserId,
    string? DecidedByName,
    string? Comment,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset? DecidedAtUtc,
    bool CanDecide);

public sealed record MetricSnapshotResponse(double? ErrorRatePercent, double? P95Ms, double? PoolUtilizationPercent, string? Health);

public sealed record CriterionResponse(string Metric, double? Before, double? After, double Healthy, double Threshold, bool Met, bool MovedHalfway);

public sealed record VerificationResponse(
    Guid Id,
    Guid ActionId,
    string Outcome,
    string Reason,
    MetricSnapshotResponse? Baseline,
    MetricSnapshotResponse? Post,
    MetricSnapshotResponse Healthy,
    IReadOnlyList<CriterionResponse> Criteria,
    IReadOnlyList<Guid> EvidenceIds,
    DateTimeOffset VerifiedAtUtc);

public sealed record ActionResponse(
    Guid Id,
    Guid PlanId,
    Guid ApprovalId,
    Guid IncidentId,
    string IdempotencyKey,
    string ActionType,
    string TargetService,
    IReadOnlyDictionary<string, object> Parameters,
    string Status,
    int Attempt,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    JsonElement? Result,
    string? ErrorCode,
    string? ErrorMessage,
    VerificationResponse? Verification);

public sealed record RemediationItemResponse(PlanResponse Plan, ApprovalResponse? Approval, ActionResponse? Action);

public sealed record ProposalPolicyResponse(Guid TaskId, ProposalResponse Proposal, PolicyResponse Policy);

public sealed record RemediationOverviewResponse(
    string IncidentStatus,
    int AttemptsUsed,
    int MaxAttempts,
    ProposalPolicyResponse? Proposal,
    IReadOnlyList<RemediationItemResponse> Items);

public sealed record RemediationRequestResponse(PlanResponse Plan, ApprovalResponse? Approval, PolicyResponse Policy);

public sealed record DecisionResponse(ApprovalResponse Approval, ActionResponse? Action);

public sealed record ApprovalIncidentResponse(Guid Id, string Number, string Title, string Status, string Environment);

public sealed record ApprovalDetailResponse(
    ApprovalResponse Approval,
    PlanResponse Plan,
    ApprovalIncidentResponse Incident,
    HypothesisResponse? Hypothesis,
    IReadOnlyList<EvidenceResponse> Evidence,
    ActionResponse? Action);

public sealed record AuditEntryResponse(
    Guid Id,
    string ActorType,
    string ActorId,
    string? ActorName,
    string Action,
    string ResourceType,
    string ResourceId,
    DateTimeOffset OccurredAtUtc,
    string CorrelationId,
    JsonElement Details);

/// <summary>Stored verification detail (<see cref="RecoveryVerification.CriteriaJson"/>).</summary>
public sealed record StoredVerification(
    MetricSnapshot? Baseline,
    MetricSnapshot? Post,
    MetricSnapshot Healthy,
    IReadOnlyList<CriterionResult> Criteria);

public static class RemediationMapper
{
    public static PolicyResponse ToResponse(PolicyDecision decision) =>
        new(decision.Allowed, decision.RiskLevel?.ToString(), decision.RequiresApproval, decision.JustificationRequired, decision.Violations);

    /// <param name="approval">When given with <paramref name="now"/>, a requested plan whose approval is past its
    /// expiry is reported as Expired, matching the approval, before the expiry job runs.</param>
    public static PlanResponse ToResponse(
        RemediationPlan plan, IReadOnlyDictionary<Guid, string> names, Approval? approval = null, DateTimeOffset? now = null) =>
        new(plan.Id, plan.IncidentId, plan.SourceTaskId, plan.Version, plan.ActionType, plan.TargetService,
            plan.Environment.ToString(), ActionParameters.FromJson(plan.ParametersJson),
            ActionParameters.FromJson(plan.ProposedParametersJson), plan.RiskLevel.ToString(), plan.RequiresApproval,
            plan.ActionHash, plan.Rationale, plan.HypothesisRank, plan.Justification,
            (plan.Status == RemediationPlanStatus.Requested && approval is not null && now is { } at && approval.IsExpiredAt(at)
                ? RemediationPlanStatus.Expired
                : plan.Status).ToString(),
            plan.RequestedByUserId, names.GetValueOrDefault(plan.RequestedByUserId), plan.CreatedAtUtc, plan.UpdatedAtUtc);

    /// <param name="now">Used to report a pending approval past its expiry as Expired before the worker job runs.</param>
    public static ApprovalResponse ToResponse(
        Approval approval,
        RemediationPlan plan,
        Incident incident,
        IReadOnlyDictionary<Guid, string> names,
        Guid? currentUserId,
        bool currentUserIsApprover,
        DateTimeOffset now)
    {
        var status = approval.IsExpiredAt(now) ? ApprovalStatus.Expired : approval.Status;
        var canDecide = status == ApprovalStatus.Pending && currentUserIsApprover
            && currentUserId is { } user && user != approval.RequestedByUserId;
        return new ApprovalResponse(
            approval.Id, approval.PlanId, approval.IncidentId, incident.Number, incident.Title, approval.PlanVersion,
            approval.ActionHash, plan.ActionType, plan.TargetService, plan.Environment.ToString(),
            ActionParameters.FromJson(plan.ParametersJson), approval.RiskLevel.ToString(), approval.JustificationRequired,
            status.ToString(), approval.RequestedByUserId, names.GetValueOrDefault(approval.RequestedByUserId),
            approval.DecidedByUserId, approval.DecidedByUserId is { } decider ? names.GetValueOrDefault(decider) : null,
            approval.Comment, approval.RequestedAtUtc, approval.ExpiresAtUtc, approval.DecidedAtUtc, canDecide);
    }

    public static ActionResponse ToResponse(AgentAction action, RecoveryVerification? verification) =>
        new(action.Id, action.PlanId, action.ApprovalId, action.IncidentId, action.IdempotencyKey, action.ActionType,
            action.TargetService, ActionParameters.FromJson(action.ParametersJson), action.Status.ToString(), action.Attempt,
            action.CreatedAtUtc, action.StartedAtUtc, action.CompletedAtUtc,
            action.ResultJson is null ? null : InvestigationMapper.ParsePayload(action.ResultJson),
            action.ErrorCode, action.ErrorMessage, verification is null ? null : ToResponse(verification));

    public static VerificationResponse ToResponse(RecoveryVerification verification)
    {
        var stored = InvestigationMapper.Deserialize<StoredVerification>(verification.CriteriaJson);
        var evidenceIds = InvestigationMapper.Deserialize<List<Guid>>(verification.EvidenceIdsJson) ?? [];
        return new VerificationResponse(
            verification.Id, verification.ActionId, verification.Outcome.ToString(), verification.Reason,
            ToResponse(stored?.Baseline), ToResponse(stored?.Post),
            ToResponse(stored?.Healthy) ?? new MetricSnapshotResponse(null, null, null, null),
            (stored?.Criteria ?? []).Select(ToResponse).ToList(), evidenceIds, verification.VerifiedAtUtc);
    }

    public static CriterionResponse ToResponse(CriterionResult c) =>
        new(c.Metric, c.Before, c.After, c.Healthy, c.Threshold, c.Met, c.MovedHalfway);

    public static MetricSnapshotResponse? ToResponse(MetricSnapshot? snapshot) =>
        snapshot is null ? null : new(snapshot.ErrorRatePercent, snapshot.P95Ms, snapshot.PoolUtilizationPercent, snapshot.Health);

    public static string SerializeVerification(VerificationResult result) =>
        JsonSerializer.Serialize(new StoredVerification(result.Baseline, result.Post, result.Healthy, result.Criteria), InvestigationMapper.WebJson);
}
