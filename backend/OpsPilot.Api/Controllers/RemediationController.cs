using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Application.Investigations;
using OpsPilot.Application.Remediation;
using OpsPilot.Application.Reports;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Remediation;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

/// <summary>Incident-scoped remediation, report and audit routes (docs/api-contracts/remediation-v1.md section 3).</summary>
[ApiController]
[Route("api/incidents/{id:guid}")]
[Authorize]
public sealed class RemediationController(
    OpsPilotDbContext db,
    IAuditWriter audit,
    SimulationScenarios scenarios,
    TimeProvider timeProvider,
    IConfiguration configuration,
    ILogger<RemediationController> logger) : ControllerBase
{
    private const int MaxIdempotencyKeyLength = 100;
    private const int MaxNoteLength = 2000;

    public sealed record AuditListResponse(IReadOnlyList<AuditEntryResponse> Items);

    private int MaxAttempts => Math.Max(1, configuration.GetValue("Remediation:MaxAttemptsPerIncident", 3));
    private TimeSpan ApprovalLifetime => TimeSpan.FromMinutes(Math.Max(1, configuration.GetValue("Remediation:ApprovalExpiryMinutes", 30)));

    [HttpPost("remediation")]
    [Authorize(Policy = AuthorizationPolicies.Engineer)]
    [ProducesResponseType<RemediationRequestResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<RemediationRequestResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RequestRemediation(Guid id, [FromBody] RemediationRequestBody? body, CancellationToken cancellationToken)
    {
        if (RemediationHttp.TenantId(User) is not Guid tenantId || RemediationHttp.UserId(User) is not Guid userId)
            return Unauthorized();
        var key = Request.Headers["Idempotency-Key"].ToString().Trim();
        if (key.Length == 0 || key.Length > MaxIdempotencyKeyLength)
            return RemediationHttp.Problem(this, 400, "idempotency-key-required", $"An Idempotency-Key header of 1 to {MaxIdempotencyKeyLength} characters is required.");
        body ??= new RemediationRequestBody(null, null, null);
        var justification = string.IsNullOrWhiteSpace(body.Justification) ? null : body.Justification.Trim();
        if (justification?.Length > MaxNoteLength)
            return RemediationHttp.Problem(this, 400, "validation", $"The justification cannot exceed {MaxNoteLength} characters.");

        var incident = await db.Incidents.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (incident is null)
            return NotFound();

        var replay = await db.RemediationPlans.AsNoTracking().SingleOrDefaultAsync(x => x.IncidentId == id && x.IdempotencyKey == key, cancellationToken);
        if (replay is not null)
            return Ok(await RequestResponseAsync(replay, incident, userId, cancellationToken));

        var latestTask = await db.InvestigationTasks.AsNoTracking().Where(x => x.IncidentId == id)
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        if (latestTask is { IsActive: true })
            return RemediationHttp.Problem(this, 409, "investigation-active", "An investigation is still running for this incident.");
        if (body.TaskId is { } requestedTask && requestedTask != latestTask?.Id)
        {
            if (!await db.InvestigationTasks.AnyAsync(x => x.Id == requestedTask && x.IncidentId == id, cancellationToken))
                return NotFound();
            return RemediationHttp.Problem(this, 409, "no-proposal", "Only the incident's latest investigation proposal can be requested.");
        }
        var proposal = latestTask is { Status: InvestigationTaskStatus.Succeeded }
            ? InvestigationMapper.Deserialize<ProposalResponse>(latestTask.ProposalJson)
            : null;
        if (latestTask is null || proposal is null)
            return RemediationHttp.Problem(this, 409, "no-proposal", "The incident's latest investigation has no remediation proposal.");

        if (incident.Status is not (IncidentStatus.Investigating or IncidentStatus.Triaging or IncidentStatus.AwaitingApproval))
            return RemediationHttp.Problem(this, 409, "invalid-transition",
                incident.Status == IncidentStatus.Failed
                    ? "The incident is Failed; investigate again before requesting remediation."
                    : $"Remediation cannot be requested while the incident is {incident.Status}.");

        var attemptsUsed = await db.AgentActions.CountAsync(x => x.IncidentId == id, cancellationToken);
        if (attemptsUsed >= MaxAttempts)
            return RemediationHttp.Problem(this, 409, "attempts-exhausted", $"This incident already used its {MaxAttempts} remediation attempts.");

        var decision = await EvaluateAsync(incident, proposal, body.Parameters, cancellationToken);
        if (!decision.Allowed)
            return RemediationHttp.Problem(this, 422, "policy-violation", "The policy engine refused the action.",
                new Dictionary<string, object?> { ["violations"] = decision.Violations });

        var correlationId = InvestigationHttp.CorrelationId(HttpContext);
        var now = timeProvider.GetUtcNow();
        var version = (await db.RemediationPlans.Where(x => x.IncidentId == id).MaxAsync(x => (int?)x.Version, cancellationToken) ?? 0) + 1;
        var risk = decision.RiskLevel!.Value;
        var plan = new RemediationPlan
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            IncidentId = id,
            SourceTaskId = latestTask.Id,
            Version = version,
            ActionType = proposal.ActionType,
            TargetService = proposal.TargetService,
            Environment = incident.Environment,
            ParametersJson = ActionParameters.ToJson(decision.Parameters),
            ProposedParametersJson = ActionParameters.ToJson(ActionParameters.FromProposal(proposal.Parameters)),
            RiskLevel = risk,
            RequiresApproval = decision.RequiresApproval,
            ActionHash = ActionHash.Compute(id, proposal.ActionType, proposal.TargetService, incident.Environment, decision.Parameters, version),
            Rationale = Clip(proposal.Rationale, MaxNoteLength),
            HypothesisRank = proposal.AddressesHypothesisRank,
            Justification = justification,
            Status = RemediationPlanStatus.Requested,
            RequestedByUserId = userId,
            IdempotencyKey = key,
        };

        // A new version supersedes any open plan and invalidates its pending approval (ADR 0025).
        var openPlans = await db.RemediationPlans.Where(x => x.IncidentId == id
            && (x.Status == RemediationPlanStatus.Requested || x.Status == RemediationPlanStatus.Proposed)).ToListAsync(cancellationToken);
        foreach (var open in openPlans)
        {
            open.Status = RemediationPlanStatus.Superseded;
            audit.Write(tenantId, AuditActorType.User, userId.ToString(), "remediation.superseded", "RemediationPlan", open.Id.ToString(),
                correlationId, new { incidentId = id, open.Version, supersededBy = version });
            var pending = await db.Approvals.SingleOrDefaultAsync(x => x.PlanId == open.Id && x.Status == ApprovalStatus.Pending, cancellationToken);
            if (pending is not null)
            {
                pending.Status = ApprovalStatus.Invalidated;
                audit.Write(tenantId, AuditActorType.User, userId.ToString(), "approval.invalidate", "Approval", pending.Id.ToString(),
                    correlationId, new { incidentId = id, pending.PlanVersion, reason = $"Superseded by plan v{version}" });
            }
        }

        Approval? approval = null;
        if (decision.RequiresApproval)
        {
            approval = new Approval
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                IncidentId = id,
                PlanId = plan.Id,
                PlanVersion = version,
                ActionHash = plan.ActionHash,
                RiskLevel = risk,
                Status = ApprovalStatus.Pending,
                RequestedByUserId = userId,
                RequestedAtUtc = now,
                ExpiresAtUtc = now + ApprovalLifetime,
            };
            db.Approvals.Add(approval);
        }

        var from = incident.Status;
        if (RemediationLifecycle.TryTransition(incident, IncidentStatus.AwaitingApproval, userId.ToString()) is { } statusEvent)
            db.IncidentEvents.Add(statusEvent);
        db.IncidentEvents.Add(RemediationLifecycle.Note(incident, userId.ToString(), openPlans.Count == 0 ? null : $"Plan v{openPlans.Max(p => p.Version)}",
            $"Plan v{version} requested: {plan.ActionType} on {plan.TargetService} ({risk})"));
        db.RemediationPlans.Add(plan);
        audit.Write(tenantId, AuditActorType.User, userId.ToString(), "remediation.request", "RemediationPlan", plan.Id.ToString(), correlationId,
            new
            {
                incidentId = id, incidentNumber = incident.Number, plan.Version, plan.ActionType, plan.TargetService,
                environment = plan.Environment.ToString(), parameters = decision.Parameters, riskLevel = risk.ToString(),
                plan.ActionHash, approvalId = approval?.Id, previousStatus = from.ToString(), sourceTaskId = latestTask.Id,
            });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return RemediationHttp.Problem(this, 409, "concurrency-conflict", "The incident changed while the request was saved; try again.");
        }
        catch (DbUpdateException exception) when (InvestigationHttp.IsUniqueViolation(exception))
        {
            db.ChangeTracker.Clear();
            var raced = await db.RemediationPlans.AsNoTracking().SingleOrDefaultAsync(x => x.IncidentId == id && x.IdempotencyKey == key, cancellationToken);
            if (raced is not null)
                return Ok(await RequestResponseAsync(raced, incident, userId, cancellationToken));
            logger.LogInformation("Remediation request for incident {IncidentId} lost the race for plan version {Version}.", id, version);
            return RemediationHttp.Problem(this, 409, "concurrency-conflict", "Another remediation request was saved at the same time; reload and try again.");
        }

        return StatusCode(201, await RequestResponseAsync(plan, incident, userId, cancellationToken, decision));
    }

    [HttpGet("remediation")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<RemediationOverviewResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Overview(Guid id, CancellationToken cancellationToken)
    {
        var incident = await db.Incidents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (incident is null)
            return NotFound();
        var now = timeProvider.GetUtcNow();
        var userId = RemediationHttp.UserId(User);
        var isApprover = RemediationHttp.IsApprover(User);

        var plans = await db.RemediationPlans.AsNoTracking().Where(x => x.IncidentId == id).OrderByDescending(x => x.Version).ToListAsync(cancellationToken);
        var approvals = await db.Approvals.AsNoTracking().Where(x => x.IncidentId == id).ToDictionaryAsync(x => x.PlanId, cancellationToken);
        var actions = await db.AgentActions.AsNoTracking().Where(x => x.IncidentId == id).ToDictionaryAsync(x => x.PlanId, cancellationToken);
        var verifications = await db.RecoveryVerifications.AsNoTracking().Where(x => x.IncidentId == id).ToDictionaryAsync(x => x.ActionId, cancellationToken);
        var names = await RemediationHttp.NamesAsync(db, cancellationToken);

        var items = plans.Select(plan => new RemediationItemResponse(
            RemediationMapper.ToResponse(plan, names, approvals.GetValueOrDefault(plan.Id), now),
            approvals.TryGetValue(plan.Id, out var approval)
                ? RemediationMapper.ToResponse(approval, plan, incident, names, userId, isApprover, now)
                : null,
            actions.TryGetValue(plan.Id, out var action)
                ? RemediationMapper.ToResponse(action, verifications.GetValueOrDefault(action.Id))
                : null)).ToList();

        ProposalPolicyResponse? proposalResponse = null;
        var latestTask = await db.InvestigationTasks.AsNoTracking().Where(x => x.IncidentId == id)
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        if (latestTask is { Status: InvestigationTaskStatus.Succeeded }
            && InvestigationMapper.Deserialize<ProposalResponse>(latestTask.ProposalJson) is { } proposal)
        {
            var decision = await EvaluateAsync(incident, proposal, null, cancellationToken);
            proposalResponse = new ProposalPolicyResponse(latestTask.Id, proposal, RemediationMapper.ToResponse(decision));
        }

        return Ok(new RemediationOverviewResponse(incident.Status.ToString(), actions.Count, MaxAttempts, proposalResponse, items));
    }

    [HttpGet("report")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<ReportResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ReportResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Report(Guid id, CancellationToken cancellationToken)
    {
        if (!await db.Incidents.AnyAsync(x => x.Id == id, cancellationToken))
            return NotFound();
        var report = await db.IncidentReports.AsNoTracking().Where(x => x.IncidentId == id)
            .OrderByDescending(x => x.Version).FirstOrDefaultAsync(cancellationToken);
        if (report is null)
            return RemediationHttp.Problem(this, 404, "report-not-found", "No report has been generated for this incident yet.");
        var response = new ReportResponse(
            report.Id, report.IncidentId, report.Version, report.Status.ToString(), report.Trigger.ToString(),
            ReportJson.Deserialize<ReportFacts>(report.FactsJson), ReportJson.Deserialize<ReportNarrative>(report.NarrativeJson),
            report.Markdown, report.Provider, report.Model, report.ErrorMessage, report.CreatedAtUtc, report.GeneratedAtUtc);
        return report.Status == IncidentReportStatus.Generating ? StatusCode(202, response) : Ok(response);
    }

    [HttpGet("audit")]
    [Authorize(Policy = AuthorizationPolicies.Engineer)]
    [ProducesResponseType<AuditListResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Audit(Guid id, CancellationToken cancellationToken)
    {
        if (!await db.Incidents.AnyAsync(x => x.Id == id, cancellationToken))
            return NotFound();
        var resourceIds = new List<string> { id.ToString() };
        resourceIds.AddRange((await db.InvestigationTasks.AsNoTracking().Where(x => x.IncidentId == id).Select(x => x.Id).ToListAsync(cancellationToken)).Select(x => x.ToString()));
        resourceIds.AddRange((await db.RemediationPlans.AsNoTracking().Where(x => x.IncidentId == id).Select(x => x.Id).ToListAsync(cancellationToken)).Select(x => x.ToString()));
        resourceIds.AddRange((await db.Approvals.AsNoTracking().Where(x => x.IncidentId == id).Select(x => x.Id).ToListAsync(cancellationToken)).Select(x => x.ToString()));
        resourceIds.AddRange((await db.AgentActions.AsNoTracking().Where(x => x.IncidentId == id).Select(x => x.Id).ToListAsync(cancellationToken)).Select(x => x.ToString()));
        resourceIds.AddRange((await db.RecoveryVerifications.AsNoTracking().Where(x => x.IncidentId == id).Select(x => x.Id).ToListAsync(cancellationToken)).Select(x => x.ToString()));
        resourceIds.AddRange((await db.IncidentReports.AsNoTracking().Where(x => x.IncidentId == id).Select(x => x.Id).ToListAsync(cancellationToken)).Select(x => x.ToString()));

        var rows = await db.AuditEvents.AsNoTracking().Where(x => resourceIds.Contains(x.ResourceId))
            .OrderBy(x => x.OccurredAtUtc).ThenBy(x => x.Id).ToListAsync(cancellationToken);
        var names = await RemediationHttp.NamesAsync(db, cancellationToken);
        return Ok(new AuditListResponse(rows.Select(row => new AuditEntryResponse(
            row.Id, row.ActorType.ToString(), row.ActorId,
            Guid.TryParse(row.ActorId, out var actor) ? names.GetValueOrDefault(actor) : null,
            row.Action, row.ResourceType, row.ResourceId, row.OccurredAtUtc, row.CorrelationId,
            InvestigationMapper.ParsePayload(row.DetailsJson))).ToList()));
    }

    private async Task<PolicyDecision> EvaluateAsync(
        Incident incident, ProposalResponse proposal, Dictionary<string, JsonElement>? edits, CancellationToken cancellationToken)
    {
        var serviceExists = await db.IncidentServices.AnyAsync(x => x.Key == proposal.TargetService, cancellationToken);
        var state = serviceExists
            ? await db.ServiceStates.AsNoTracking().SingleOrDefaultAsync(x => x.ServiceKey == proposal.TargetService, cancellationToken)
            : null;
        var target = serviceExists
            ? new PolicyTarget(proposal.TargetService, state?.DeployedVersion,
                SimulatedActionEffects.DeploymentHistory(
                    scenarios.For(await db.ServiceStates.AsNoTracking().ToListAsync(cancellationToken)).Scenario, proposal.TargetService, state))
            : null;
        var parameters = edits ?? proposal.Parameters.ToDictionary(x => x.Key, x => x.Value);
        var productionName = IncidentEnvironment.Production.ToString();
        var wasEverProduction = incident.Environment == IncidentEnvironment.Production
            || await db.IncidentEvents.AnyAsync(
                x => x.IncidentId == incident.Id && x.Type == IncidentEventType.FieldChanged && x.FieldName == "Environment"
                     && (x.FromValue == productionName || x.ToValue == productionName),
                cancellationToken);
        return RemediationPolicy.Evaluate(new PolicyInput(
            proposal.ActionType, proposal.TargetService, incident.Environment, proposal.Environment, parameters, target, wasEverProduction));
    }

    private async Task<RemediationRequestResponse> RequestResponseAsync(
        RemediationPlan plan, Incident incident, Guid userId, CancellationToken cancellationToken, PolicyDecision? decision = null)
    {
        var names = await RemediationHttp.NamesAsync(db, cancellationToken);
        var approval = await db.Approvals.AsNoTracking().SingleOrDefaultAsync(x => x.PlanId == plan.Id, cancellationToken);
        var policy = decision is not null
            ? RemediationMapper.ToResponse(decision)
            : new PolicyResponse(true, plan.RiskLevel.ToString(), plan.RequiresApproval, RemediationPolicy.RequiresJustification(plan.RiskLevel), []);
        return new RemediationRequestResponse(
            RemediationMapper.ToResponse(plan, names),
            approval is null ? null : RemediationMapper.ToResponse(approval, plan, incident, names, userId, RemediationHttp.IsApprover(User), timeProvider.GetUtcNow()),
            policy);
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}

/// <summary>Helpers shared by the remediation controllers.</summary>
public static class RemediationHttp
{
    public static Guid? TenantId(ClaimsPrincipal user) => Guid.TryParse(user.FindFirstValue("tenant_id"), out var id) ? id : null;

    public static Guid? UserId(ClaimsPrincipal user) => Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static bool IsApprover(ClaimsPrincipal user) => user.IsInRole(nameof(Role.Approver));

    public static async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(OpsPilotDbContext db, CancellationToken cancellationToken) =>
        await db.Users.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.DisplayName, cancellationToken);

    public static ObjectResult Problem(ControllerBase controller, int status, string code, string detail, IDictionary<string, object?>? extensions = null)
    {
        var problem = new ProblemDetails
        {
            Status = status,
            Title = status switch
            {
                400 => "Invalid request",
                403 => "Not allowed",
                404 => "Not found",
                409 => "Conflict",
                422 => "Refused by policy",
                _ => "Request failed",
            },
            Detail = detail,
            Type = InvestigationHttp.ProblemType(code),
        };
        if (extensions is not null)
        {
            foreach (var (key, value) in extensions)
                problem.Extensions[key] = value;
        }
        return new ObjectResult(problem) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }
}
