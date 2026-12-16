using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Api.Authorization;
using OpsPilot.Application.Investigations;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Investigations;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Api.Controllers;

/// <summary>Investigation task routes: status, event stream, event list and cancel (contract section 5).</summary>
[ApiController]
[Route("api/tasks")]
[Authorize]
public sealed class TasksController(
    OpsPilotDbContext db,
    IAuditWriter audit,
    TimeProvider timeProvider,
    IConfiguration configuration,
    IServiceScopeFactory scopeFactory) : ControllerBase
{
    private const int EventBatchSize = 200;
    private const int MaxCancelAttempts = 3;
    private static readonly object StreamLock = new();
    private static readonly Dictionary<Guid, int> OpenStreams = new();

    public sealed record EventListResponse(IReadOnlyList<InvestigationEventResponse> Items);

    [HttpGet("{taskId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<TaskResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid taskId, CancellationToken cancellationToken)
    {
        var task = await db.InvestigationTasks.AsNoTracking().SingleOrDefaultAsync(x => x.Id == taskId, cancellationToken);
        return task is null ? NotFound() : Ok(InvestigationMapper.ToResponse(task));
    }

    [HttpGet("{taskId:guid}/events/list")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType<EventListResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ListEvents(Guid taskId, [FromQuery] int after = 0, CancellationToken cancellationToken = default)
    {
        if (!await db.InvestigationTasks.AnyAsync(x => x.Id == taskId, cancellationToken))
            return NotFound();
        var items = await db.InvestigationEvents.AsNoTracking()
            .Where(x => x.TaskId == taskId && x.Sequence > after)
            .OrderBy(x => x.Sequence).Take(1000).ToListAsync(cancellationToken);
        return Ok(new EventListResponse(items.Select(InvestigationMapper.ToResponse).ToList()));
    }

    /// <summary>
    /// Server-sent events. Replays stored events after <c>Last-Event-ID</c>, then polls the database every second
    /// with a fresh context, so any API instance can serve the stream. Ends with <c>event: end</c> once the task is
    /// terminal and every event has been sent.
    /// </summary>
    [HttpGet("{taskId:guid}/events")]
    [Authorize(Policy = AuthorizationPolicies.Viewer)]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK, "text/event-stream")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Events(Guid taskId, [FromQuery] long? lastEventId, CancellationToken cancellationToken)
    {
        if (!await db.InvestigationTasks.AnyAsync(x => x.Id == taskId, cancellationToken))
            return NotFound();

        var userId = UserId() ?? Guid.Empty;
        var maxStreams = Math.Max(1, configuration.GetValue("Investigations:MaxStreamsPerUser", 5));
        if (!TryAcquireStream(userId, maxStreams))
            return Problem(statusCode: 429, title: "Too many open event streams", detail: $"At most {maxStreams} event streams may be open per user.",
                type: InvestigationHttp.ProblemType("too-many-streams"));
        try
        {
            return await StreamEventsAsync(taskId, lastEventId, cancellationToken);
        }
        finally
        {
            ReleaseStream(userId);
        }
    }

    private static bool TryAcquireStream(Guid userId, int max)
    {
        lock (StreamLock)
        {
            var open = OpenStreams.GetValueOrDefault(userId);
            if (open >= max)
                return false;
            OpenStreams[userId] = open + 1;
            return true;
        }
    }

    private static void ReleaseStream(Guid userId)
    {
        lock (StreamLock)
        {
            var open = OpenStreams.GetValueOrDefault(userId) - 1;
            if (open <= 0)
                OpenStreams.Remove(userId);
            else
                OpenStreams[userId] = open;
        }
    }

    private async Task<IActionResult> StreamEventsAsync(Guid taskId, long? lastEventId, CancellationToken cancellationToken)
    {
        var last = ParseLastEventId(lastEventId);
        var pollInterval = TimeSpan.FromMilliseconds(Math.Max(10, configuration.GetValue("Investigations:SsePollMilliseconds", 1000)));
        var heartbeatInterval = TimeSpan.FromSeconds(Math.Max(1, configuration.GetValue("Investigations:SseHeartbeatSeconds", 15)));

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";
        HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await Response.StartAsync(cancellationToken);

        var sinceLastWrite = Stopwatch.StartNew();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // A new scope and context per poll: no stale tracking and no reliance on this instance's state.
                await using (var scope = scopeFactory.CreateAsyncScope())
                {
                    var pollDb = scope.ServiceProvider.GetRequiredService<OpsPilotDbContext>();
                    // Read the task first: terminal status is saved after the last event, so an empty event read
                    // after seeing a terminal task means the stream is complete.
                    var task = await pollDb.InvestigationTasks.AsNoTracking().SingleOrDefaultAsync(x => x.Id == taskId, cancellationToken);
                    if (task is null)
                        return new EmptyResult();
                    var events = await pollDb.InvestigationEvents.AsNoTracking()
                        .Where(x => x.TaskId == taskId && x.Sequence > last)
                        .OrderBy(x => x.Sequence).Take(EventBatchSize).ToListAsync(cancellationToken);

                    foreach (var item in events)
                    {
                        var data = JsonSerializer.Serialize(InvestigationMapper.ToResponse(item), InvestigationMapper.WebJson);
                        await WriteAsync($"id: {item.Sequence}\nevent: {item.Type}\ndata: {data}\n\n", cancellationToken);
                        last = item.Sequence;
                        sinceLastWrite.Restart();
                    }

                    if (events.Count == 0 && task.IsTerminal)
                    {
                        var data = JsonSerializer.Serialize(InvestigationMapper.ToResponse(task), InvestigationMapper.WebJson);
                        await WriteAsync($"event: end\ndata: {data}\n\n", cancellationToken);
                        return new EmptyResult();
                    }
                    if (events.Count == EventBatchSize)
                        continue;
                }

                if (sinceLastWrite.Elapsed >= heartbeatInterval)
                {
                    await WriteAsync(": hb\n\n", cancellationToken);
                    sinceLastWrite.Restart();
                }
                await Task.Delay(pollInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // The client disconnected.
        }
        return new EmptyResult();
    }

    [HttpPost("{taskId:guid}/cancel")]
    [Authorize(Policy = AuthorizationPolicies.Engineer)]
    [ProducesResponseType<TaskResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Cancel(Guid taskId, CancellationToken cancellationToken)
    {
        if (TenantId() is not Guid tenantId || UserId() is not Guid userId)
            return Unauthorized();

        // The runtime's callbacks update the same row, so a lost race is retried against fresh state.
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var task = await db.InvestigationTasks.SingleOrDefaultAsync(x => x.Id == taskId, cancellationToken);
            if (task is null)
                return NotFound();
            if (task.IsTerminal)
                return Problem(statusCode: 409, title: "Cancel rejected", detail: $"The task is already {task.Status}.",
                    type: InvestigationHttp.ProblemType("task-terminal"));

            var correlationId = InvestigationHttp.CorrelationId(HttpContext);
            if (task.Status == InvestigationTaskStatus.Queued)
            {
                // Nothing has been handed to the runtime yet, so cancel at once. The queued outbox message becomes a no-op.
                var incident = await db.Incidents.SingleAsync(x => x.Id == task.IncidentId, cancellationToken);
                task.Complete(InvestigationTaskStatus.Cancelled, timeProvider.GetUtcNow());
                var statusEvent = InvestigationLifecycle.ApplyOutcome(incident, InvestigationTaskStatus.Cancelled);
                if (statusEvent is not null)
                    db.IncidentEvents.Add(statusEvent);
                audit.Write(tenantId, AuditActorType.User, userId.ToString(), "investigation.cancelled",
                    "InvestigationTask", task.Id.ToString(), correlationId, new { task.IncidentId, immediate = true });
            }
            else if (!task.CancellationRequested)
            {
                task.CancellationRequested = true;
                audit.Write(tenantId, AuditActorType.User, userId.ToString(), "investigation.cancel_requested",
                    "InvestigationTask", task.Id.ToString(), correlationId, new { task.IncidentId, status = task.Status.ToString() });
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return Accepted($"/api/tasks/{task.Id}", InvestigationMapper.ToResponse(task));
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxCancelAttempts)
            {
            }
            catch (DbUpdateConcurrencyException)
            {
                return Problem(statusCode: 409, title: "Cancel rejected", detail: "The task changed; reload and try again.",
                    type: InvestigationHttp.ProblemType("concurrency-conflict"));
            }
        }
    }

    private long ParseLastEventId(long? fromQuery)
    {
        if (Request.Headers.TryGetValue("Last-Event-ID", out var header) && long.TryParse(header.ToString(), out var fromHeader))
            return Math.Max(0, fromHeader);
        return Math.Max(0, fromQuery ?? 0);
    }

    private async Task WriteAsync(string text, CancellationToken cancellationToken)
    {
        await Response.WriteAsync(text, cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
    }

    private Guid? TenantId() => Guid.TryParse(User.FindFirstValue("tenant_id"), out var id) ? id : null;
    private Guid? UserId() => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
}
