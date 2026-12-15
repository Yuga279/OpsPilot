using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Investigations;
using OpsPilot.Application.Remediation;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Remediation;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Worker.Knowledge;

namespace OpsPilot.Worker.Remediation;

internal static class RemediationWorker
{
    public const string ServiceActor = "dotnet-worker";

    public static async Task<bool> TrySaveAsync(OpsPilotDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    public static void Audit(OpsPilotDbContext db, Guid tenantId, string action, string resourceType, Guid resourceId, string correlationId, object details) =>
        new AuditWriter(db).Write(tenantId, AuditActorType.Service, ServiceActor, action, resourceType, resourceId.ToString(), correlationId, details);

    public static IncidentEvidence Evidence(AgentAction action, Guid taskId, EvidenceKind kind, MetricSnapshot snapshot,
        IReadOnlyDictionary<string, object> raw, DateTimeOffset now)
    {
        var label = kind == EvidenceKind.PreActionBaseline ? "Before" : "After";
        return new IncidentEvidence
        {
            Id = Guid.CreateVersion7(),
            TenantId = action.TenantId,
            IncidentId = action.IncidentId,
            TaskId = taskId,
            Kind = kind,
            ServiceKey = action.TargetService,
            RequestKey = $"{kind}|{action.Id:D}",
            Summary = $"{label} {action.ActionType} on {action.TargetService}: error rate {snapshot.ErrorRatePercent:0.##}%, "
                + $"p95 {snapshot.P95Ms:0} ms, pool {snapshot.PoolUtilizationPercent:0.#}%, health {snapshot.Health}",
            ResultJson = JsonSerializer.Serialize(new { snapshot, raw }, InvestigationMapper.WebJson),
            WindowStartUtc = now.AddMinutes(-RecoveryMetrics.WindowMinutes),
            WindowEndUtc = now,
            CapturedAtUtc = now,
        };
    }

    public static MetricSnapshot? ReadSnapshot(IncidentEvidence? evidence)
    {
        if (evidence is null)
            return null;
        try
        {
            using var document = JsonDocument.Parse(evidence.ResultJson);
            return document.RootElement.TryGetProperty("snapshot", out var snapshot)
                ? snapshot.Deserialize<MetricSnapshot>(InvestigationMapper.WebJson)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// <c>Remediation.ExecuteAction</c> (ADR 0026): re-check the approval, capture the baseline, apply the simulated
/// action once, and schedule verification. A timeout makes the action <c>Unknown</c>; the next delivery looks up
/// the executor's recorded outcome for the idempotency key before trying again.
/// </summary>
public sealed class ExecuteActionHandler(
    ITenantDbContextFactory contextFactory,
    SimulatedActionExecutor executor,
    RemediationOptions options,
    TimeProvider timeProvider,
    ILogger<ExecuteActionHandler> logger) : IOutboxMessageHandler
{
    public string MessageType => RemediationMessageTypes.ExecuteAction;

    public async Task<OutboxHandlerResult> HandleAsync(OutboxDispatchMessage message, OutboxHandlingContext context, CancellationToken cancellationToken)
    {
        var payload = RemediationOutbox.Read<ActionMessagePayload>(message.Payload);
        if (payload is null || payload.ActionId == Guid.Empty)
            return OutboxHandlerResult.DeadLetter("Invalid action payload");

        await using var db = contextFactory.Create(message.TenantId);
        var action = await db.AgentActions.SingleOrDefaultAsync(x => x.Id == payload.ActionId, cancellationToken);
        if (action is null)
            return OutboxHandlerResult.DeadLetter("Action not found");
        if (action.IsTerminal)
        {
            logger.LogInformation("Skipping {Type} for action {ActionId}: already {Status}.", MessageType, action.Id, action.Status);
            return OutboxHandlerResult.Succeeded;
        }

        var plan = await db.RemediationPlans.SingleAsync(x => x.Id == action.PlanId, cancellationToken);
        var approval = await db.Approvals.SingleAsync(x => x.Id == action.ApprovalId, cancellationToken);
        var incident = await db.Incidents.SingleAsync(x => x.Id == action.IncidentId, cancellationToken);
        var correlationId = message.CorrelationId;

        if (action.Status is AgentActionStatus.Unknown or AgentActionStatus.Executing)
        {
            // Reconciliation: an earlier attempt may have applied the action before its outcome was lost.
            var recorded = await executor.LookupAsync(message.TenantId, action.IdempotencyKey, cancellationToken);
            RemediationWorker.Audit(db, action.TenantId, "action.reconciled", "AgentAction", action.Id, correlationId,
                new { action.IncidentId, action.IdempotencyKey, applied = recorded is not null, previousStatus = action.Status.ToString() });
            if (recorded is not null)
                return await SucceedAsync(db, action, plan, incident, recorded, correlationId, cancellationToken);
        }

        if (Refusal(action, plan, approval, incident, timeProvider.GetUtcNow(), options.ExecutionWindow) is { } refusal)
        {
            logger.LogWarning("Action {ActionId} was refused before applying: {Reason}", action.Id, refusal);
            return await FailAsync(db, action, plan, incident, "approval_invalid", refusal, "action.refused", correlationId, cancellationToken);
        }

        var now = timeProvider.GetUtcNow();
        if (action.BaselineEvidenceId is null && await executor.CollectMetricsAsync(message.TenantId, action.TargetService, cancellationToken) is { } baseline)
        {
            var evidence = RemediationWorker.Evidence(action, plan.SourceTaskId, EvidenceKind.PreActionBaseline, baseline.Snapshot, baseline.Raw, now);
            db.IncidentEvidenceItems.Add(evidence);
            action.BaselineEvidenceId = evidence.Id;
        }
        action.Status = AgentActionStatus.Executing;
        action.Attempt++;
        action.StartedAtUtc ??= now;
        plan.Status = RemediationPlanStatus.Executing;
        approval.ConsumedByActionId = action.Id;
        RemediationWorker.Audit(db, action.TenantId, "action.execute", "AgentAction", action.Id, correlationId,
            new { action.IncidentId, action.ActionType, action.TargetService, action.Attempt, action.IdempotencyKey });
        if (!await RemediationWorker.TrySaveAsync(db, cancellationToken))
            return OutboxHandlerResult.Retry("Action changed concurrently");

        try
        {
            var outcome = await executor.ApplyAsync(message.TenantId, action.IdempotencyKey, action.ActionType, action.TargetService,
                ActionParameters.FromJson(action.ParametersJson), options.ExecutorTimeout, cancellationToken);
            return await SucceedAsync(db, action, plan, incident, outcome, correlationId, cancellationToken);
        }
        catch (TimeoutException exception)
        {
            logger.LogWarning("Action {ActionId} timed out on attempt {Attempt}; its outcome is unknown.", action.Id, action.Attempt);
            if (context.IsFinalAttempt(message))
            {
                // No retry follows, so reconcile now instead of leaving the action Unknown.
                var recorded = await executor.LookupAsync(message.TenantId, action.IdempotencyKey, CancellationToken.None);
                return recorded is not null
                    ? await SucceedAsync(db, action, plan, incident, recorded, correlationId, cancellationToken)
                    : await FailAsync(db, action, plan, incident, "executor_timeout", exception.Message, "action.failed", correlationId, cancellationToken);
            }
            action.Status = AgentActionStatus.Unknown;
            action.ErrorCode = "executor_timeout";
            action.ErrorMessage = exception.Message;
            RemediationWorker.Audit(db, action.TenantId, "action.unknown", "AgentAction", action.Id, correlationId,
                new { action.IncidentId, action.Attempt, reason = "executor_timeout" });
            await RemediationWorker.TrySaveAsync(db, CancellationToken.None);
            return OutboxHandlerResult.Retry("executor_timeout");
        }
        catch (SimulatedActionFailedException exception)
        {
            return await FailAsync(db, action, plan, incident, "executor_failed", exception.Message, "action.failed", correlationId, cancellationToken);
        }
    }

    /// <summary>The checks made immediately before applying (ADR 0026); null when the action may run.</summary>
    internal static string? Refusal(
        AgentAction action, RemediationPlan plan, Approval approval, Incident incident, DateTimeOffset now, TimeSpan executionWindow)
    {
        // Approval moves the incident to Remediating; any other status means the approved situation no longer holds.
        if (incident.Status != IncidentStatus.Remediating)
            return $"The incident is {incident.Status}, not Remediating.";
        if (approval.Status != ApprovalStatus.Approved)
            return $"The approval is {approval.Status}, not Approved.";
        if (approval.DecidedAtUtc is not { } decided || decided > approval.ExpiresAtUtc)
            return "The approval was not granted before it expired.";
        if (now > decided + executionWindow)
            return $"The approval was granted more than {executionWindow.TotalMinutes:0} minutes ago; request the remediation again.";
        if (approval.DecidedByUserId is not { } decider || decider == approval.RequestedByUserId)
            return "The approval was not decided by a different user.";
        if (approval.ConsumedByActionId is { } consumed && consumed != action.Id)
            return "The approval has already authorized another execution.";
        if (approval.PlanId != plan.Id || approval.PlanVersion != plan.Version)
            return "The approval is for a different plan version.";
        if (!RemediationPolicy.ExecutableActions.Contains(plan.ActionType, StringComparer.Ordinal))
            return "The action is not allowlisted.";
        var parameters = ActionParameters.FromJson(plan.ParametersJson);
        var recomputed = ActionHash.Compute(plan.IncidentId, plan.ActionType, plan.TargetService, plan.Environment, parameters, plan.Version);
        if (!string.Equals(recomputed, approval.ActionHash, StringComparison.Ordinal) || !string.Equals(recomputed, plan.ActionHash, StringComparison.Ordinal))
            return "The action changed after it was approved (action hash mismatch).";
        if (!string.Equals(action.ActionType, plan.ActionType, StringComparison.Ordinal)
            || !string.Equals(action.TargetService, plan.TargetService, StringComparison.Ordinal)
            || !string.Equals(ActionParameters.ToJson(ActionParameters.FromJson(action.ParametersJson)), ActionParameters.ToJson(parameters), StringComparison.Ordinal))
            return "The action record does not match the approved plan.";
        return null;
    }

    private async Task<OutboxHandlerResult> SucceedAsync(
        OpsPilotDbContext db, AgentAction action, RemediationPlan plan, Incident incident, SimulatedActionOutcome outcome,
        string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        action.Status = AgentActionStatus.Succeeded;
        action.CompletedAtUtc = now;
        action.ResultJson = JsonSerializer.Serialize(outcome, InvestigationMapper.WebJson);
        action.ErrorCode = null;
        action.ErrorMessage = null;
        plan.Status = RemediationPlanStatus.Executed;
        if (RemediationLifecycle.TryTransition(incident, IncidentStatus.Verifying, RemediationLifecycle.SystemActor) is { } statusEvent)
            db.IncidentEvents.Add(statusEvent);
        db.OutboxMessages.Add(RemediationOutbox.Create(action.TenantId, RemediationMessageTypes.VerifyAction,
            new ActionMessagePayload(action.Id), correlationId, now + options.SettlePeriod));
        RemediationWorker.Audit(db, action.TenantId, "action.succeeded", "AgentAction", action.Id, correlationId,
            new { action.IncidentId, action.ActionType, action.TargetService, action.Attempt, outcome.Effect });
        return await RemediationWorker.TrySaveAsync(db, cancellationToken)
            ? OutboxHandlerResult.Succeeded
            : OutboxHandlerResult.Retry("Action changed concurrently");
    }

    private async Task<OutboxHandlerResult> FailAsync(
        OpsPilotDbContext db, AgentAction action, RemediationPlan plan, Incident incident, string code, string reason,
        string auditAction, string correlationId, CancellationToken cancellationToken)
    {
        action.Status = AgentActionStatus.Failed;
        action.CompletedAtUtc = timeProvider.GetUtcNow();
        action.ErrorCode = code;
        action.ErrorMessage = reason.Length <= 2000 ? reason : reason[..2000];
        plan.Status = RemediationPlanStatus.Failed;
        if (RemediationLifecycle.TryTransition(incident, IncidentStatus.Failed, RemediationLifecycle.SystemActor) is { } statusEvent)
            db.IncidentEvents.Add(statusEvent);
        RemediationWorker.Audit(db, action.TenantId, auditAction, "AgentAction", action.Id, correlationId,
            new { action.IncidentId, action.ActionType, action.Attempt, errorCode = code, reason });
        return await RemediationWorker.TrySaveAsync(db, cancellationToken)
            ? OutboxHandlerResult.Succeeded
            : OutboxHandlerResult.Retry("Action changed concurrently");
    }
}

/// <summary>
/// <c>Remediation.VerifyAction</c> (ADR 0027): after the settle period, collect the same metrics as the baseline and
/// evaluate the outcome deterministically. Recovered resolves the incident; anything else fails it. Queues the report.
/// </summary>
public sealed class VerifyActionHandler(
    ITenantDbContextFactory contextFactory,
    SimulatedActionExecutor executor,
    TimeProvider timeProvider,
    ILogger<VerifyActionHandler> logger) : IOutboxMessageHandler
{
    public string MessageType => RemediationMessageTypes.VerifyAction;

    public async Task<OutboxHandlerResult> HandleAsync(OutboxDispatchMessage message, OutboxHandlingContext context, CancellationToken cancellationToken)
    {
        var payload = RemediationOutbox.Read<ActionMessagePayload>(message.Payload);
        if (payload is null || payload.ActionId == Guid.Empty)
            return OutboxHandlerResult.DeadLetter("Invalid action payload");

        await using var db = contextFactory.Create(message.TenantId);
        var action = await db.AgentActions.SingleOrDefaultAsync(x => x.Id == payload.ActionId, cancellationToken);
        if (action is null)
            return OutboxHandlerResult.DeadLetter("Action not found");
        if (action.Status != AgentActionStatus.Succeeded
            || await db.RecoveryVerifications.AnyAsync(x => x.ActionId == action.Id, cancellationToken))
        {
            logger.LogInformation("Skipping {Type} for action {ActionId}: nothing to verify.", MessageType, action.Id);
            return OutboxHandlerResult.Succeeded;
        }

        var plan = await db.RemediationPlans.SingleAsync(x => x.Id == action.PlanId, cancellationToken);
        var incident = await db.Incidents.SingleAsync(x => x.Id == action.IncidentId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var baselineEvidence = action.BaselineEvidenceId is { } baselineId
            ? await db.IncidentEvidenceItems.AsNoTracking().SingleOrDefaultAsync(x => x.Id == baselineId, cancellationToken)
            : null;
        var baseline = RemediationWorker.ReadSnapshot(baselineEvidence);

        var evidenceIds = new List<Guid>();
        if (baselineEvidence is not null)
            evidenceIds.Add(baselineEvidence.Id);
        MetricSnapshot? post = null;
        if (await executor.CollectMetricsAsync(message.TenantId, action.TargetService, cancellationToken) is { } collected)
        {
            post = collected.Snapshot;
            var evidence = RemediationWorker.Evidence(action, plan.SourceTaskId, EvidenceKind.PostActionCheck, collected.Snapshot, collected.Raw, now);
            db.IncidentEvidenceItems.Add(evidence);
            evidenceIds.Add(evidence.Id);
        }

        var healthy = executor.Healthy(action.TargetService);
        var result = RecoveryEvaluator.Evaluate(baseline, post, healthy);
        var verification = new RecoveryVerification
        {
            Id = Guid.CreateVersion7(),
            TenantId = action.TenantId,
            IncidentId = action.IncidentId,
            ActionId = action.Id,
            Outcome = result.Outcome,
            Reason = result.Reason.Length <= 1000 ? result.Reason : result.Reason[..1000],
            CriteriaJson = RemediationMapper.SerializeVerification(result),
            EvidenceIdsJson = JsonSerializer.Serialize(evidenceIds),
        };
        db.RecoveryVerifications.Add(verification);

        var statusEvent = result.Outcome == VerificationOutcome.Recovered
            ? RemediationLifecycle.ResolveAfterRecovery(incident,
                $"Recovered after {action.ActionType} on {action.TargetService} (plan v{plan.Version}), verified by OpsPilot: {result.Reason}", now)
            : RemediationLifecycle.TryTransition(incident, IncidentStatus.Failed, RemediationLifecycle.SystemActor);
        if (statusEvent is not null)
            db.IncidentEvents.Add(statusEvent);
        RemediationWorker.Audit(db, action.TenantId, "verification.completed", "RecoveryVerification", verification.Id, message.CorrelationId,
            new { action.IncidentId, actionId = action.Id, outcome = result.Outcome.ToString(), evidenceIds });

        var version = (await db.IncidentReports.Where(x => x.IncidentId == incident.Id).MaxAsync(x => (int?)x.Version, cancellationToken) ?? 0) + 1;
        var (report, reportMessage) = RemediationLifecycle.QueueReport(action.TenantId, incident.Id, version, ReportTrigger.Verification, message.CorrelationId);
        db.IncidentReports.Add(report);
        db.OutboxMessages.Add(reportMessage);
        RemediationWorker.Audit(db, action.TenantId, "report.requested", "IncidentReport", report.Id, message.CorrelationId,
            new { incidentId = incident.Id, report.Version, trigger = report.Trigger.ToString() });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception)
        {
            // A concurrent delivery verified the same action (unique index) or changed the incident.
            logger.LogInformation(exception, "Verification of action {ActionId} lost a race; retrying.", action.Id);
            return OutboxHandlerResult.Retry("Verification changed concurrently");
        }
        return OutboxHandlerResult.Succeeded;
    }
}
