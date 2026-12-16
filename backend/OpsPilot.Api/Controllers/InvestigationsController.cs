using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Application.Investigations;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Investigations;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

/// <summary>Incident-scoped investigation routes (contract section 5).</summary>
[ApiController]
[Route("api/incidents/{id:guid}")]
[Authorize]
public sealed class InvestigationsController(
    OpsPilotDbContext db,
    IAuditWriter audit,
    TimeProvider timeProvider,
    IConfiguration configuration,
    ILogger<InvestigationsController> logger) : ControllerBase
{
    public const string StartRateLimitPolicy = "investigation-start";
    private const int MaxIdempotencyKeyLength = 100;

    public sealed record TaskListResponse(IReadOnlyList<TaskResponse> Items);
    public sealed record EvidenceListResponse(IReadOnlyList<EvidenceResponse> Items);
    public sealed record HypothesisListResponse(Guid? TaskId, IReadOnlyList<HypothesisResponse> Items);

    [HttpPost("investigations")]
    [Authorize(Policy = AuthorizationPolicies.Engineer)]
    [EnableRateLimiting(StartRateLimitPolicy)]
    [ProducesResponseType<TaskResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Start(Guid id, CancellationToken cancellationToken)
    {
        if (TenantId() is not Guid tenantId || UserId() is not Guid userId)
            return Unauthorized();
        var key = Request.Headers["Idempotency-Key"].ToString().Trim();
        if (key.Length == 0 || key.Length > MaxIdempotencyKeyLength)
            return Problem(statusCode: 400, title: $"An Idempotency-Key header of 1 to {MaxIdempotencyKeyLength} characters is required.",
                type: InvestigationHttp.ProblemType("idempotency-key-required"));

        var incident = await db.Incidents.SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (incident is null)
            return NotFound();

        var replay = await db.InvestigationTasks.AsNoTracking()
            .SingleOrDefaultAsync(x => x.IncidentId == id && x.IdempotencyKey == key, cancellationToken);
        if (replay is not null)
            return AcceptedTask(replay);

        if (await db.InvestigationTasks.AnyAsync(x => x.IncidentId == id && x.Status <= InvestigationTaskStatus.Running, cancellationToken))
            return Conflict409("investigation-active", "An investigation is already active for this incident.");
        if (!incident.CanSystemTransition(IncidentStatus.Investigating))
            return Conflict409("invalid-transition", $"An investigation cannot start while the incident is {incident.Status}.");

        var now = timeProvider.GetUtcNow();
        var deadlineMinutes = Math.Max(1, configuration.GetValue("Investigations:RunDeadlineMinutes", 10));
        var correlationId = InvestigationHttp.CorrelationId(HttpContext);
        var task = new InvestigationTask
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            IncidentId = id,
            Kind = InvestigationTaskKind.Investigate,
            Status = InvestigationTaskStatus.Queued,
            Attempt = 1,
            IdempotencyKey = key,
            CreatedByUserId = userId,
            DeadlineAtUtc = now.AddMinutes(deadlineMinutes),
        };
        var from = incident.Status;
        var statusEvent = InvestigationLifecycle.ApplyStart(incident, userId.ToString());

        // The task, its outbox message, the incident change, the incident event and the audit row commit together.
        db.InvestigationTasks.Add(task);
        db.OutboxMessages.Add(InvestigationOutbox.CreateStart(tenantId, task.Id, correlationId));
        if (statusEvent is not null)
            db.IncidentEvents.Add(statusEvent);
        audit.Write(tenantId, AuditActorType.User, userId.ToString(), "investigation.start",
            "InvestigationTask", task.Id.ToString(), correlationId,
            new { incidentId = id, incidentNumber = incident.Number, previousStatus = from.ToString() });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (InvestigationHttp.IsUniqueViolation(exception))
        {
            // The filtered unique index (one active task per incident) or the idempotency index fired.
            db.ChangeTracker.Clear();
            var raced = await db.InvestigationTasks.AsNoTracking()
                .SingleOrDefaultAsync(x => x.IncidentId == id && x.IdempotencyKey == key, cancellationToken);
            if (raced is not null)
                return AcceptedTask(raced);
            logger.LogInformation("Investigation start for incident {IncidentId} lost the race for the active slot.", id);
            return Conflict409("investigation-active", "An investigation is already active for this incident.");
        }

        return AcceptedTask(task);
    }

    [HttpGet("investigations")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<TaskListResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> List(Guid id, CancellationToken cancellationToken)
    {
        if (!await db.Incidents.AnyAsync(x => x.Id == id, cancellationToken))
            return NotFound();
        var tasks = await db.InvestigationTasks.AsNoTracking().Where(x => x.IncidentId == id)
            .OrderByDescending(x => x.CreatedAtUtc).ThenByDescending(x => x.Id).ToListAsync(cancellationToken);
        return Ok(new TaskListResponse(tasks.Select(InvestigationMapper.ToResponse).ToList()));
    }

    [HttpGet("evidence")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<EvidenceListResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Evidence(Guid id, [FromQuery] Guid? taskId, CancellationToken cancellationToken)
    {
        if (!await db.Incidents.AnyAsync(x => x.Id == id, cancellationToken))
            return NotFound();
        var resolved = taskId ?? await LatestTaskIdAsync(id, withResultOnly: false, cancellationToken);
        if (resolved is null)
            return Ok(new EvidenceListResponse([]));
        if (!await db.InvestigationTasks.AnyAsync(x => x.Id == resolved && x.IncidentId == id, cancellationToken))
            return NotFound();
        var items = await db.IncidentEvidenceItems.AsNoTracking()
            .Where(x => x.IncidentId == id && x.TaskId == resolved && x.Kind <= EvidenceKind.KnowledgeReference)
            .OrderBy(x => x.CapturedAtUtc).ThenBy(x => x.Id).ToListAsync(cancellationToken);
        return Ok(new EvidenceListResponse(items.Select(InvestigationMapper.ToResponse).ToList()));
    }

    [HttpGet("hypotheses")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<HypothesisListResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Hypotheses(Guid id, [FromQuery] Guid? taskId, CancellationToken cancellationToken)
    {
        if (!await db.Incidents.AnyAsync(x => x.Id == id, cancellationToken))
            return NotFound();
        var resolved = taskId ?? await LatestTaskIdAsync(id, withResultOnly: true, cancellationToken);
        if (resolved is null)
            return Ok(new HypothesisListResponse(null, []));
        if (!await db.InvestigationTasks.AnyAsync(x => x.Id == resolved && x.IncidentId == id, cancellationToken))
            return NotFound();

        var rows = await db.RootCauseHypotheses.AsNoTracking()
            .Where(x => x.IncidentId == id && x.TaskId == resolved).OrderBy(x => x.Rank).ToListAsync(cancellationToken);
        var chunkIds = rows.SelectMany(row => ReadList<string>(row.CitedChunkIdsJson)).Distinct().ToList();
        var chunks = chunkIds.Count == 0
            ? []
            : await db.KnowledgeChunks.AsNoTracking().Where(c => chunkIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancellationToken);
        var documentIds = chunks.Values.Select(c => c.DocumentId).Distinct().ToList();
        var titles = documentIds.Count == 0
            ? []
            : await db.KnowledgeDocuments.AsNoTracking().Where(d => documentIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Title, cancellationToken);

        var items = rows.Select(row => new HypothesisResponse(
            row.Id, row.Rank, row.Title, row.Statement, row.Confidence, row.Status.ToString(),
            ReadList<Guid>(row.SupportingEvidenceIdsJson),
            ReadList<string>(row.CitedChunkIdsJson)
                .Where(chunks.ContainsKey)
                .Select(chunkId => new CitationResponse(
                    chunkId, chunks[chunkId].DocumentId, titles.GetValueOrDefault(chunks[chunkId].DocumentId, "Knowledge document"),
                    chunks[chunkId].HeadingPath, chunks[chunkId].Text))
                .ToList())).ToList();
        return Ok(new HypothesisListResponse(resolved, items));
    }

    private async Task<Guid?> LatestTaskIdAsync(Guid incidentId, bool withResultOnly, CancellationToken cancellationToken)
    {
        var query = db.InvestigationTasks.AsNoTracking().Where(t => t.IncidentId == incidentId);
        if (withResultOnly)
            query = query.Where(t => db.RootCauseHypotheses.Any(h => h.TaskId == t.Id));
        return await query.OrderByDescending(t => t.CreatedAtUtc).ThenByDescending(t => t.Id)
            .Select(t => (Guid?)t.Id).FirstOrDefaultAsync(cancellationToken);
    }

    private IActionResult AcceptedTask(InvestigationTask task)
    {
        var location = $"/api/tasks/{task.Id}";
        return Accepted(location, InvestigationMapper.ToResponse(task));
    }

    private ObjectResult Conflict409(string code, string detail) =>
        Problem(statusCode: 409, title: "Investigation rejected", detail: detail, type: InvestigationHttp.ProblemType(code));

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

    private Guid? TenantId() => Guid.TryParse(User.FindFirstValue("tenant_id"), out var id) ? id : null;
    private Guid? UserId() => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
}
