using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Application.Investigations;
using OpsPilot.Application.Remediation;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Remediation;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

/// <summary>The approvals inbox, approval detail and decisions (ADR 0025; contract section 3).</summary>
[ApiController]
[Route("api/approvals")]
[Authorize]
public sealed class ApprovalsController(
    OpsPilotDbContext db,
    IAuditWriter audit,
    TimeProvider timeProvider,
    ILogger<ApprovalsController> logger) : ControllerBase
{
    private const int MaxIdempotencyKeyLength = 100;
    private const int MaxCommentLength = 2000;

    public sealed record ApprovalListResponse(IReadOnlyList<ApprovalResponse> Items);

    [HttpGet]
    [Authorize(Policy = AuthorizationPolicies.Approver)]
    [ProducesResponseType<ApprovalListResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Inbox(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var pending = await db.Approvals.AsNoTracking()
            .Where(x => x.Status == ApprovalStatus.Pending && x.ExpiresAtUtc > now)
            .OrderBy(x => x.ExpiresAtUtc).ThenBy(x => x.Id).Take(200).ToListAsync(cancellationToken);
        var planIds = pending.Select(x => x.PlanId).ToList();
        var incidentIds = pending.Select(x => x.IncidentId).Distinct().ToList();
        var plans = await db.RemediationPlans.AsNoTracking().Where(x => planIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var incidents = await db.Incidents.AsNoTracking().Where(x => incidentIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var names = await RemediationHttp.NamesAsync(db, cancellationToken);
        var userId = RemediationHttp.UserId(User);
        var isApprover = RemediationHttp.IsApprover(User);
        return Ok(new ApprovalListResponse(pending
            .Where(x => plans.ContainsKey(x.PlanId) && incidents.ContainsKey(x.IncidentId))
            .Select(x => RemediationMapper.ToResponse(x, plans[x.PlanId], incidents[x.IncidentId], names, userId, isApprover, now))
            .ToList()));
    }

    [HttpGet("{approvalId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<ApprovalDetailResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Detail(Guid approvalId, CancellationToken cancellationToken)
    {
        var approval = await db.Approvals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == approvalId, cancellationToken);
        if (approval is null)
            return NotFound();
        return Ok(await DetailAsync(approval, cancellationToken));
    }

    [HttpPost("{approvalId:guid}/decision")]
    [Authorize(Policy = AuthorizationPolicies.Approver)]
    [ProducesResponseType<DecisionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Decide(Guid approvalId, [FromBody] DecisionRequestBody? body, CancellationToken cancellationToken)
    {
        if (RemediationHttp.TenantId(User) is not Guid tenantId || RemediationHttp.UserId(User) is not Guid userId)
            return Unauthorized();
        var key = Request.Headers["Idempotency-Key"].ToString().Trim();
        if (key.Length == 0 || key.Length > MaxIdempotencyKeyLength)
            return RemediationHttp.Problem(this, 400, "idempotency-key-required", $"An Idempotency-Key header of 1 to {MaxIdempotencyKeyLength} characters is required.");
        var approve = string.Equals(body?.Decision, "Approve", StringComparison.Ordinal);
        if (body is null || (!approve && !string.Equals(body.Decision, "Reject", StringComparison.Ordinal)))
            return RemediationHttp.Problem(this, 400, "validation", "The decision must be Approve or Reject.");
        var reviewedHash = body.ActionHash?.Trim().ToLowerInvariant() ?? string.Empty;
        if (reviewedHash.Length != 64 || !reviewedHash.All(char.IsAsciiHexDigit))
            return RemediationHttp.Problem(this, 400, "validation", "The reviewed action hash (64 hexadecimal characters) is required.");
        var comment = string.IsNullOrWhiteSpace(body.Comment) ? null : body.Comment.Trim();
        if (comment?.Length > MaxCommentLength)
            return RemediationHttp.Problem(this, 400, "validation", $"The comment cannot exceed {MaxCommentLength} characters.");

        var approval = await db.Approvals.SingleOrDefaultAsync(x => x.Id == approvalId, cancellationToken);
        if (approval is null)
            return NotFound();
        var plan = await db.RemediationPlans.SingleAsync(x => x.Id == approval.PlanId, cancellationToken);
        var incident = await db.Incidents.SingleAsync(x => x.Id == approval.IncidentId, cancellationToken);
        var target = approve ? ApprovalStatus.Approved : ApprovalStatus.Rejected;

        // A repeated identical decision returns the recorded result; a conflicting one is refused (ADR 0025).
        if (approval.Status is ApprovalStatus.Approved or ApprovalStatus.Rejected)
        {
            if (approval.Status == target && approval.DecidedByUserId == userId)
                return Ok(await DecisionResponseAsync(approval, plan, incident, cancellationToken));
            return RemediationHttp.Problem(this, 409, "approval-decided", $"This approval was already {approval.Status}.");
        }
        if (approval.RequestedByUserId == userId)
            return RemediationHttp.Problem(this, 403, "requester-cannot-decide", "You requested this action; another approver must decide.");
        if (approval.Status == ApprovalStatus.Invalidated)
            return RemediationHttp.Problem(this, 409, "approval-invalidated", "This approval was invalidated because the plan changed.");

        var now = timeProvider.GetUtcNow();
        var correlationId = InvestigationHttp.CorrelationId(HttpContext);
        if (approval.Status == ApprovalStatus.Expired || approval.IsExpiredAt(now))
        {
            if (approval.Status == ApprovalStatus.Pending)
            {
                if (RemediationLifecycle.Expire(approval, plan, incident) is { } expiredEvent)
                    db.IncidentEvents.Add(expiredEvent);
                audit.Write(tenantId, AuditActorType.System, RemediationLifecycle.SystemActor, "approval.expire", "Approval", approval.Id.ToString(),
                    correlationId, new { approval.IncidentId, approval.PlanVersion, approval.ExpiresAtUtc });
                await TrySaveAsync(cancellationToken);
            }
            return RemediationHttp.Problem(this, 409, "approval-expired", "This approval expired; request the remediation again.");
        }
        if (!string.Equals(reviewedHash, approval.ActionHash, StringComparison.Ordinal))
            return RemediationHttp.Problem(this, 409, "hash-mismatch", "The action you reviewed is not the action awaiting approval; reload and review it again.");

        // The plan must still be exactly the action the approval was requested for.
        var recomputed = ActionHash.Compute(plan.IncidentId, plan.ActionType, plan.TargetService, plan.Environment,
            ActionParameters.FromJson(plan.ParametersJson), plan.Version);
        if (!string.Equals(recomputed, approval.ActionHash, StringComparison.Ordinal) || plan.Version != approval.PlanVersion || !plan.IsOpen)
        {
            approval.Status = ApprovalStatus.Invalidated;
            audit.Write(tenantId, AuditActorType.System, RemediationLifecycle.SystemActor, "approval.invalidate", "Approval", approval.Id.ToString(),
                correlationId, new { approval.IncidentId, approval.PlanVersion, reason = "The plan no longer matches the approved action hash." });
            await TrySaveAsync(cancellationToken);
            return RemediationHttp.Problem(this, 409, "approval-invalidated", "The plan changed after the approval was requested; the approval is invalid.");
        }
        if (approve && approval.JustificationRequired && comment is null)
            return RemediationHttp.Problem(this, 422, "justification-required", $"Approving a {approval.RiskLevel} action needs a justification comment.");
        if (approve && !incident.CanSystemTransition(IncidentStatus.Remediating))
            return RemediationHttp.Problem(this, 409, "invalid-transition", $"The incident is {incident.Status}, not awaiting approval.");

        approval.Status = target;
        approval.DecidedByUserId = userId;
        approval.DecidedAtUtc = now;
        approval.Comment = comment;
        approval.DecisionIdempotencyKey = key;
        AgentAction? action = null;
        if (approve)
        {
            plan.Status = RemediationPlanStatus.Approved;
            action = new AgentAction
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                IncidentId = incident.Id,
                PlanId = plan.Id,
                ApprovalId = approval.Id,
                IdempotencyKey = AgentAction.KeyFor(approval.Id),
                ActionType = plan.ActionType,
                TargetService = plan.TargetService,
                ParametersJson = plan.ParametersJson,
                Status = AgentActionStatus.Pending,
                Attempt = 0,
            };
            db.AgentActions.Add(action);
            db.OutboxMessages.Add(RemediationOutbox.Create(tenantId, RemediationMessageTypes.ExecuteAction, new ActionMessagePayload(action.Id), correlationId));
            if (RemediationLifecycle.TryTransition(incident, IncidentStatus.Remediating, userId.ToString()) is { } statusEvent)
                db.IncidentEvents.Add(statusEvent);
        }
        else
        {
            plan.Status = RemediationPlanStatus.Rejected;
            if (RemediationLifecycle.TryTransition(incident, IncidentStatus.Triaging, userId.ToString()) is { } statusEvent)
                db.IncidentEvents.Add(statusEvent);
        }
        audit.Write(tenantId, AuditActorType.User, userId.ToString(), approve ? "approval.approve" : "approval.reject", "Approval",
            approval.Id.ToString(), correlationId,
            new
            {
                approval.IncidentId, approval.PlanId, approval.PlanVersion, approval.ActionHash, riskLevel = approval.RiskLevel.ToString(),
                comment, actionId = action?.Id,
            });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception is DbUpdateConcurrencyException || InvestigationHttp.IsUniqueViolation(exception))
        {
            // Another decision on the same approval was saved first; answer with what was recorded.
            logger.LogInformation("Decision on approval {ApprovalId} lost a race.", approvalId);
            db.ChangeTracker.Clear();
            var recorded = await db.Approvals.AsNoTracking().SingleAsync(x => x.Id == approvalId, cancellationToken);
            if (recorded.Status == target && recorded.DecidedByUserId == userId)
            {
                // Answer with the recorded state, not the in-memory plan and incident of the lost attempt.
                var recordedPlan = await db.RemediationPlans.AsNoTracking().SingleAsync(x => x.Id == recorded.PlanId, cancellationToken);
                var recordedIncident = await db.Incidents.AsNoTracking().SingleAsync(x => x.Id == recorded.IncidentId, cancellationToken);
                return Ok(await DecisionResponseAsync(recorded, recordedPlan, recordedIncident, cancellationToken));
            }
            return recorded.Status switch
            {
                ApprovalStatus.Invalidated => RemediationHttp.Problem(this, 409, "approval-invalidated", "This approval was invalidated because the plan changed."),
                ApprovalStatus.Expired => RemediationHttp.Problem(this, 409, "approval-expired", "This approval expired; request the remediation again."),
                ApprovalStatus.Pending => RemediationHttp.Problem(this, 409, "concurrency-conflict", "The approval changed while your decision was saved; reload and try again."),
                _ => RemediationHttp.Problem(this, 409, "approval-decided", $"This approval was already {recorded.Status}."),
            };
        }

        return Ok(await DecisionResponseAsync(approval, plan, incident, cancellationToken));
    }

    private async Task<bool> TrySaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task<DecisionResponse> DecisionResponseAsync(Approval approval, RemediationPlan plan, Incident incident, CancellationToken cancellationToken)
    {
        var names = await RemediationHttp.NamesAsync(db, cancellationToken);
        var action = await db.AgentActions.AsNoTracking().SingleOrDefaultAsync(x => x.ApprovalId == approval.Id, cancellationToken);
        var verification = action is null ? null : await db.RecoveryVerifications.AsNoTracking().SingleOrDefaultAsync(x => x.ActionId == action.Id, cancellationToken);
        return new DecisionResponse(
            RemediationMapper.ToResponse(approval, plan, incident, names, RemediationHttp.UserId(User), RemediationHttp.IsApprover(User), timeProvider.GetUtcNow()),
            action is null ? null : RemediationMapper.ToResponse(action, verification));
    }

    private async Task<ApprovalDetailResponse> DetailAsync(Approval approval, CancellationToken cancellationToken)
    {
        var plan = await db.RemediationPlans.AsNoTracking().SingleAsync(x => x.Id == approval.PlanId, cancellationToken);
        var incident = await db.Incidents.AsNoTracking().SingleAsync(x => x.Id == approval.IncidentId, cancellationToken);
        var names = await RemediationHttp.NamesAsync(db, cancellationToken);
        var action = await db.AgentActions.AsNoTracking().SingleOrDefaultAsync(x => x.ApprovalId == approval.Id, cancellationToken);
        var verification = action is null ? null : await db.RecoveryVerifications.AsNoTracking().SingleOrDefaultAsync(x => x.ActionId == action.Id, cancellationToken);

        HypothesisResponse? hypothesis = null;
        var evidence = new List<EvidenceResponse>();
        var row = plan.HypothesisRank is { } rank
            ? await db.RootCauseHypotheses.AsNoTracking().SingleOrDefaultAsync(x => x.TaskId == plan.SourceTaskId && x.Rank == rank, cancellationToken)
            : null;
        if (row is not null)
        {
            var evidenceIds = ReadList<Guid>(row.SupportingEvidenceIdsJson);
            var chunkIds = ReadList<string>(row.CitedChunkIdsJson);
            var chunks = chunkIds.Count == 0
                ? []
                : await db.KnowledgeChunks.AsNoTracking().Where(c => chunkIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken);
            var documentIds = chunks.Values.Select(c => c.DocumentId).Distinct().ToList();
            var titles = documentIds.Count == 0
                ? []
                : await db.KnowledgeDocuments.AsNoTracking().Where(d => documentIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Title, cancellationToken);
            hypothesis = new HypothesisResponse(row.Id, row.Rank, row.Title, row.Statement, row.Confidence, row.Status.ToString(), evidenceIds,
                chunkIds.Where(chunks.ContainsKey).Select(chunkId => new CitationResponse(chunkId, chunks[chunkId].DocumentId,
                    titles.GetValueOrDefault(chunks[chunkId].DocumentId, "Knowledge document"), chunks[chunkId].HeadingPath, chunks[chunkId].Text)).ToList());
            if (evidenceIds.Count > 0)
            {
                var items = await db.IncidentEvidenceItems.AsNoTracking().Where(x => evidenceIds.Contains(x.Id))
                    .OrderBy(x => x.CapturedAtUtc).ThenBy(x => x.Id).ToListAsync(cancellationToken);
                evidence.AddRange(items.Select(InvestigationMapper.ToResponse));
            }
        }

        var now = timeProvider.GetUtcNow();
        return new ApprovalDetailResponse(
            RemediationMapper.ToResponse(approval, plan, incident, names, RemediationHttp.UserId(User), RemediationHttp.IsApprover(User), now),
            RemediationMapper.ToResponse(plan, names, approval, now),
            new ApprovalIncidentResponse(incident.Id, incident.Number, incident.Title, incident.Status.ToString(), incident.Environment.ToString()),
            hypothesis, evidence,
            action is null ? null : RemediationMapper.ToResponse(action, verification));
    }

    private static List<T> ReadList<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<T>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary><c>GET /api/actions/{actionId}</c>: status, attempts, result and verification.</summary>
[ApiController]
[Route("api/actions")]
[Authorize]
public sealed class ActionsController(OpsPilotDbContext db) : ControllerBase
{
    [HttpGet("{actionId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<ActionResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid actionId, CancellationToken cancellationToken)
    {
        var action = await db.AgentActions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == actionId, cancellationToken);
        if (action is null)
            return NotFound();
        var verification = await db.RecoveryVerifications.AsNoTracking().SingleOrDefaultAsync(x => x.ActionId == actionId, cancellationToken);
        return Ok(RemediationMapper.ToResponse(action, verification));
    }
}
