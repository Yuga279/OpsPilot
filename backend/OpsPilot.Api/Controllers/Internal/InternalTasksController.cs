using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Application.Investigations;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Investigations;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers.Internal;

/// <summary>Event and result callbacks from the Agent Runtime (contract section 4, ADR 0023, ADR 0024).</summary>
[ApiController]
[Route("internal/v1/tasks")]
[Authorize(AuthenticationSchemes = ServiceTokenDefaults.Scheme)]
[InternalContextHeaders]
public sealed class InternalTasksController(
    OpsPilotDbContext db,
    IAuditWriter audit,
    TimeProvider timeProvider,
    ILogger<InternalTasksController> logger) : ControllerBase
{
    public const int MaxPayloadBytes = 16 * 1024;
    private const string ServiceActor = ServiceTokenDefaults.AgentRuntimeServiceName;

    // Defence in depth: the runtime must not send these, so drop them if it does.
    private static readonly string[] ForbiddenPayloadKeys =
        ["prompt", "prompts", "messages", "input", "model_input", "api_key", "apikey", "token", "authorization", "secret", "password"];

    public sealed record EventRequestBody(int Sequence, string? Type, string? Step, DateTimeOffset? OccurredAtUtc, JsonElement? Payload);

    public sealed record EventResponseBody(bool Stored, bool CancellationRequested);

    public sealed record ResultResponseBody(string Status);

    private const int MaxSaveAttempts = 3;

    [HttpPost("{taskId:guid}/events")]
    [InternalRequestBody(typeof(EventRequestBody))]
    [ProducesResponseType<EventResponseBody>(StatusCodes.Status200OK)]
    [ProducesResponseType<InternalErrorBody>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<InternalErrorBody>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<InternalErrorBody>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Events(Guid taskId, CancellationToken cancellationToken)
    {
        var body = await InvestigationHttp.ReadSnakeBodyAsync<EventRequestBody>(Request, cancellationToken);
        if (body is null || body.Sequence < 1)
            return InvestigationHttp.InternalError(400, "invalid_event", "A positive sequence is required.");
        if (body.Type is null || !InvestigationVocabulary.EventTypes.Contains(body.Type, StringComparer.Ordinal))
            return InvestigationHttp.InternalError(400, "invalid_event", "Unknown event type.");
        if (body.Step is not null && !InvestigationVocabulary.GraphSteps.Contains(body.Step, StringComparer.Ordinal))
            return InvestigationHttp.InternalError(400, "invalid_event", "Unknown step.");
        if (!TryBuildPayload(body.Payload, out var payloadJson))
            return InvestigationHttp.InternalError(400, "invalid_event", $"payload must be a JSON object of at most {MaxPayloadBytes} bytes.");

        // A concurrent change to the task row (a user's cancel, the watchdog) is retried against fresh state;
        // 409 task_not_active is answered only when the task is genuinely not active.
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var task = await db.InvestigationTasks.SingleOrDefaultAsync(x => x.Id == taskId, cancellationToken);
            if (task is null)
                return InvestigationHttp.InternalError(404, "task_not_found", "The task was not found.");
            if (task.Status is not (InvestigationTaskStatus.Dispatched or InvestigationTaskStatus.Running))
                return InvestigationHttp.InternalError(409, "task_not_active", "The task is not active.");

            var now = timeProvider.GetUtcNow();
            var duplicate = await db.InvestigationEvents.AnyAsync(x => x.TaskId == taskId && x.Sequence == body.Sequence, cancellationToken);
            if (!duplicate)
            {
                db.InvestigationEvents.Add(new InvestigationEvent
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = task.TenantId,
                    TaskId = task.Id,
                    Sequence = body.Sequence,
                    Type = body.Type,
                    Step = body.Step,
                    PayloadJson = payloadJson,
                    // Stored as UTC whatever offset the runtime sent (ADR 0032 row 7); the instant is unchanged.
                    OccurredAtUtc = (body.OccurredAtUtc ?? now).ToUniversalTime(),
                });
                task.MarkRunning(now);
                if (body.Type == "StepStarted" && body.Step is not null)
                    task.CurrentStep = body.Step;
            }
            // A repeated sequence still proves the runtime is alive.
            task.LastEventAtUtc = now;

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return InvestigationHttp.SnakeJson(new EventResponseBody(!duplicate, task.CancellationRequested));
            }
            catch (DbUpdateException exception) when (InvestigationHttp.IsUniqueViolation(exception))
            {
                db.ChangeTracker.Clear();
                var current = await db.InvestigationTasks.AsNoTracking().SingleAsync(x => x.Id == taskId, cancellationToken);
                return InvestigationHttp.SnakeJson(new EventResponseBody(false, current.CancellationRequested));
            }
            catch (DbUpdateConcurrencyException)
            {
                if (attempt >= MaxSaveAttempts)
                {
                    db.ChangeTracker.Clear();
                    return InvestigationHttp.InternalError(409, "concurrency_conflict", "The task changed; retry the event.");
                }
            }
        }
    }

    [HttpPost("{taskId:guid}/result")]
    [InternalRequestBody(typeof(AgentResultRequest))]
    [ProducesResponseType<ResultResponseBody>(StatusCodes.Status200OK)]
    [ProducesResponseType<InternalErrorBody>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<InternalErrorBody>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<InternalErrorBody>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Result(Guid taskId, CancellationToken cancellationToken)
    {
        var result = await InvestigationHttp.ReadSnakeBodyAsync<AgentResultRequest>(Request, cancellationToken);
        for (var attempt = 1; ; attempt++)
        {
            var response = await TryApplyResultAsync(taskId, result, cancellationToken);
            if (response is not null)
                return response;
            // The task row changed while we saved (for example a user's cancel set CancellationRequested):
            // reload and apply the finished result again so it is not dropped.
            if (attempt >= MaxSaveAttempts)
                return InvestigationHttp.InternalError(409, "concurrency_conflict", "The task changed; retry the result.");
        }
    }

    /// <returns>The response, or null when the save lost a race and the task is still active.</returns>
    private async Task<IActionResult?> TryApplyResultAsync(Guid taskId, AgentResultRequest? result, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var task = await db.InvestigationTasks.SingleOrDefaultAsync(x => x.Id == taskId, cancellationToken);
        if (task is null)
            return InvestigationHttp.InternalError(404, "task_not_found", "The task was not found.");
        // A repeated result for a finished task changes nothing.
        if (task.IsTerminal)
            return InvestigationHttp.SnakeJson(new ResultResponseBody(task.Status.ToString()));
        if (task.Status is not (InvestigationTaskStatus.Dispatched or InvestigationTaskStatus.Running))
            return InvestigationHttp.InternalError(409, "task_not_active", "The task is not active.");

        if (result is null || result.Outcome is not ("Succeeded" or "Failed" or "Cancelled"))
            return InvestigationHttp.InternalError(400, "invalid_result", "outcome must be Succeeded, Failed or Cancelled.");

        var incident = await db.Incidents.SingleOrDefaultAsync(x => x.Id == task.IncidentId, cancellationToken);
        if (incident is null)
            return InvestigationHttp.InternalError(404, "task_not_found", "The task was not found.");

        var now = timeProvider.GetUtcNow();
        var correlationId = InvestigationHttp.CorrelationId(HttpContext);
        InvestigationTaskStatus terminal;
        string? errorCode = null;
        string? errorMessage = null;
        ValidatedResult? validated = null;
        Dictionary<string, OpsPilot.Domain.Knowledge.KnowledgeChunk> chunks = [];

        if (result.Outcome == "Succeeded")
        {
            var cited = (result.Hypotheses ?? []).SelectMany(h => h.CitedChunkIds ?? []).Where(id => !string.IsNullOrEmpty(id)).Distinct().Take(200).ToList();
            chunks = cited.Count == 0
                ? []
                : await db.KnowledgeChunks.AsNoTracking().Where(c => cited.Contains(c.Id)).ToDictionaryAsync(c => c.Id, StringComparer.Ordinal, cancellationToken);
            var evidenceIds = (await db.IncidentEvidenceItems.AsNoTracking()
                .Where(x => x.TaskId == task.Id && x.Kind < EvidenceKind.KnowledgeReference)
                .Select(x => x.Id).ToListAsync(cancellationToken)).ToHashSet();
            var serviceKeys = (await db.IncidentServices.AsNoTracking().Select(x => x.Key).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
            validated = InvestigationResultValidator.Validate(result, evidenceIds, chunks.Keys.ToHashSet(StringComparer.Ordinal), serviceKeys);
            foreach (var note in validated.Notes)
                logger.LogWarning("Task {TaskId} result validation: {Note}", task.Id, note);

            if (validated.Triage is null && validated.Hypotheses.Count == 0)
            {
                terminal = InvestigationTaskStatus.Failed;
                errorCode = "result_rejected";
                errorMessage = "The result contained no usable triage or hypotheses.";
            }
            else
            {
                terminal = InvestigationTaskStatus.Succeeded;
            }
        }
        else if (result.Outcome == "Failed")
        {
            terminal = InvestigationTaskStatus.Failed;
            errorCode = result.ErrorCode is { } code && InvestigationVocabulary.ErrorCodes.Contains(code, StringComparer.Ordinal) ? code : "internal_error";
            errorMessage = result.ErrorMessage;
        }
        else
        {
            terminal = InvestigationTaskStatus.Cancelled;
        }

        task.Complete(terminal, now, errorCode, errorMessage);
        if (validated is not null)
        {
            task.ModelUsageJson = JsonSerializer.Serialize(validated.ModelUsage, InvestigationMapper.WebJson);
            if (terminal == InvestigationTaskStatus.Succeeded)
                await StoreResultAsync(task, validated, chunks, now, cancellationToken);
        }

        var statusEvent = InvestigationLifecycle.ApplyOutcome(incident, terminal);
        if (statusEvent is not null)
            db.IncidentEvents.Add(statusEvent);
        audit.Write(task.TenantId, AuditActorType.Service, ServiceActor, $"investigation.{terminal.ToString().ToLowerInvariant()}",
            "InvestigationTask", task.Id.ToString(), correlationId,
            new { task.IncidentId, task.Attempt, status = terminal.ToString(), task.ErrorCode, task.ProposalRejected, proposalRejectionReason = validated?.ProposalRejectionReason });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The watchdog, a cancel request or a duplicate result won the race.
            db.ChangeTracker.Clear();
            var current = await db.InvestigationTasks.AsNoTracking().SingleAsync(x => x.Id == taskId, cancellationToken);
            if (current.IsTerminal)
                return InvestigationHttp.SnakeJson(new ResultResponseBody(current.Status.ToString()));
            if (current.Status is not (InvestigationTaskStatus.Dispatched or InvestigationTaskStatus.Running))
                return InvestigationHttp.InternalError(409, "task_not_active", "The task is not active.");
            return null;
        }
        return InvestigationHttp.SnakeJson(new ResultResponseBody(task.Status.ToString()));
    }

    private async Task StoreResultAsync(
        InvestigationTask task,
        ValidatedResult validated,
        Dictionary<string, OpsPilot.Domain.Knowledge.KnowledgeChunk> chunks,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        task.TriageJson = validated.Triage is null ? null : JsonSerializer.Serialize(validated.Triage, InvestigationMapper.WebJson);
        task.ProposalJson = validated.Proposal is null ? null : JsonSerializer.Serialize(validated.Proposal, InvestigationMapper.WebJson);
        task.ProposalRejected = validated.ProposalRejected;

        foreach (var hypothesis in validated.Hypotheses)
        {
            db.RootCauseHypotheses.Add(new RootCauseHypothesis
            {
                Id = Guid.CreateVersion7(),
                TenantId = task.TenantId,
                IncidentId = task.IncidentId,
                TaskId = task.Id,
                Rank = hypothesis.Rank,
                Title = hypothesis.Title,
                Statement = hypothesis.Statement,
                Confidence = hypothesis.Confidence,
                SupportingEvidenceIdsJson = JsonSerializer.Serialize(hypothesis.SupportingEvidenceIds),
                CitedChunkIdsJson = JsonSerializer.Serialize(hypothesis.CitedChunkIds),
                Status = hypothesis.Status,
            });
        }

        var citedIds = validated.Hypotheses.SelectMany(h => h.CitedChunkIds).Distinct(StringComparer.Ordinal).ToList();
        if (citedIds.Count == 0)
            return;
        var documentIds = citedIds.Select(id => chunks[id].DocumentId).Distinct().ToList();
        var titles = await db.KnowledgeDocuments.AsNoTracking().Where(d => documentIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, d => d.Title, cancellationToken);
        foreach (var chunkId in citedIds)
        {
            var chunk = chunks[chunkId];
            var title = titles.GetValueOrDefault(chunk.DocumentId, "Knowledge document");
            var summary = chunk.HeadingPath is { Length: > 0 } heading ? $"{title} / {heading}" : title;
            db.IncidentEvidenceItems.Add(new IncidentEvidence
            {
                Id = Guid.CreateVersion7(),
                TenantId = task.TenantId,
                IncidentId = task.IncidentId,
                TaskId = task.Id,
                Kind = EvidenceKind.KnowledgeReference,
                RequestKey = $"knowledge|{chunkId}",
                Summary = summary.Length <= 1000 ? summary : summary[..1000],
                ResultJson = JsonSerializer.Serialize(new
                {
                    chunk_id = chunk.Id,
                    document_id = chunk.DocumentId,
                    document_title = title,
                    heading_path = chunk.HeadingPath,
                    version = chunk.Version,
                }),
                CapturedAtUtc = now,
            });
        }
    }

    private static bool TryBuildPayload(JsonElement? payload, out string json)
    {
        json = "{}";
        if (payload is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return true;
        if (element.ValueKind != JsonValueKind.Object)
            return false;
        var raw = element.GetRawText();
        if (System.Text.Encoding.UTF8.GetByteCount(raw) > MaxPayloadBytes)
            return false;
        if (!element.EnumerateObject().Any(p => ForbiddenPayloadKeys.Contains(p.Name, StringComparer.OrdinalIgnoreCase)))
        {
            json = raw;
            return true;
        }
        var kept = element.EnumerateObject()
            .Where(p => !ForbiddenPayloadKeys.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(p => p.Name, p => p.Value);
        json = JsonSerializer.Serialize(kept);
        return true;
    }
}
