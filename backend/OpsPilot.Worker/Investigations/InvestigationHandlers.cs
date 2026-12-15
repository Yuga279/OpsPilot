using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Investigations;
using OpsPilot.Domain.Investigations;
using OpsPilot.Worker.Knowledge;

namespace OpsPilot.Worker.Investigations;

/// <summary>
/// <c>Investigation.Start</c>: hand a queued task to the Agent Runtime and mark it dispatched (contract section 8).
/// Transient failures retry with the outbox backoff; a rejection or the final attempt fails the task and the incident.
/// </summary>
public sealed class StartInvestigationHandler(
    ITenantDbContextFactory contextFactory,
    IAgentRuntimeClient agentRuntime,
    TimeProvider timeProvider,
    ILogger<StartInvestigationHandler> logger) : IOutboxMessageHandler
{
    public string MessageType => InvestigationMessageTypes.Start;

    public async Task<OutboxHandlerResult> HandleAsync(OutboxDispatchMessage message, OutboxHandlingContext context, CancellationToken cancellationToken)
    {
        var payload = InvestigationOutbox.Read<StartInvestigationPayload>(message.Payload);
        if (payload is null || payload.TaskId == Guid.Empty)
            return OutboxHandlerResult.DeadLetter("Invalid investigation payload");

        try
        {
            return await HandleCoreAsync(payload, message, context, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && context.IsFinalAttempt(message))
        {
            // Without this the message is dead-lettered and the task stays Queued until its deadline.
            logger.LogError(exception, "Starting investigation {TaskId} failed unexpectedly on the final attempt.", payload.TaskId);
            await using var db = contextFactory.Create(message.TenantId);
            var task = await db.InvestigationTasks.SingleOrDefaultAsync(x => x.Id == payload.TaskId, cancellationToken);
            if (task is { Status: InvestigationTaskStatus.Queued })
                await InvestigationTaskTransitions.TryFinishAsync(db, task, InvestigationTaskStatus.Failed, "internal_error",
                    "The investigation could not be started.", message.CorrelationId, timeProvider.GetUtcNow(), cancellationToken);
            return OutboxHandlerResult.DeadLetter(exception.GetType().Name);
        }
    }

    private async Task<OutboxHandlerResult> HandleCoreAsync(
        StartInvestigationPayload payload,
        OutboxDispatchMessage message,
        OutboxHandlingContext context,
        CancellationToken cancellationToken)
    {
        await using var db = contextFactory.Create(message.TenantId);
        var task = await db.InvestigationTasks.SingleOrDefaultAsync(x => x.Id == payload.TaskId, cancellationToken);
        if (task is null || task.Status != InvestigationTaskStatus.Queued)
        {
            // Cancelled while queued, already dispatched by an earlier delivery, or finished.
            logger.LogInformation("Skipping {Type} for task {TaskId}: nothing to start.", MessageType, payload.TaskId);
            return OutboxHandlerResult.Succeeded;
        }

        // A late delivery (retry backoff, worker restart) must not start a run that can no longer finish in time.
        // Same outcome as the watchdog's deadline check, so whichever gets there first, the result matches.
        var now = timeProvider.GetUtcNow();
        if (task.DeadlineAtUtc <= now)
        {
            logger.LogWarning("Not starting investigation {TaskId}: its deadline has passed.", task.Id);
            var finished = await InvestigationTaskTransitions.TryFinishAsync(db, task, InvestigationTaskStatus.TimedOut,
                "deadline_exceeded", "The investigation did not finish before its deadline.", message.CorrelationId, now, cancellationToken);
            return finished ? OutboxHandlerResult.Succeeded : OutboxHandlerResult.Retry("Task changed concurrently");
        }

        var incident = await db.Incidents.Include(x => x.Service).SingleOrDefaultAsync(x => x.Id == task.IncidentId, cancellationToken);
        if (incident is null)
            return await FailAsync(db, task, message, "internal_error", "The incident was not found.", cancellationToken);
        var services = await db.IncidentServices.AsNoTracking().OrderBy(x => x.Key).ToListAsync(cancellationToken);
        var highest = await db.InvestigationEvents.Where(x => x.TaskId == task.Id).MaxAsync(x => (int?)x.Sequence, cancellationToken) ?? 0;

        var request = new StartInvestigationRequest(
            task.Id,
            task.Attempt,
            highest + 1,
            task.DeadlineAtUtc,
            new AgentIncident(incident.Id, incident.Number, incident.Title, incident.Description,
                incident.Severity.ToString(), incident.Environment.ToString(), incident.Service?.Key, incident.CreatedAtUtc),
            services.Select(service => new AgentService(service.Key, service.Name)).ToList(),
            AgentLimits.Default);
        var runtimeContext = new AgentRuntimeRequestContext(
            message.TenantId, message.CorrelationId, message.Id.ToString(), $"{task.Id:D}:{task.Attempt}",
            Activity.Current?.Id ?? message.TraceParent);

        // Mark the task dispatched before calling the runtime: the runtime starts posting events as soon as it
        // answers 202, and the internal API only accepts callbacks for a dispatched or running task. If the
        // worker stops between this save and the call, the watchdog requeues the silent task.
        task.MarkDispatched(timeProvider.GetUtcNow());
        // A concurrent cancel changes the row version; the next delivery then sees a non-queued task and stops.
        if (!await InvestigationTaskTransitions.TrySaveAsync(db, cancellationToken))
            return OutboxHandlerResult.Retry("Task changed concurrently");

        try
        {
            await agentRuntime.StartInvestigationAsync(runtimeContext, request, cancellationToken);
        }
        catch (AgentRuntimeException exception)
        {
            logger.LogWarning("Starting investigation {TaskId} failed with {Code} (retryable: {Retryable}, attempt {Attempt}).",
                task.Id, exception.Code, exception.Retryable, message.Attempts);
            if (!exception.Retryable)
                return await FailAsync(db, task, message, "agent_rejected", exception.Message, cancellationToken);
            if (context.IsFinalAttempt(message))
            {
                await FailAsync(db, task, message, "agent_unreachable",
                    $"The Agent Runtime was unreachable after {message.Attempts} attempts: {exception.Message}", cancellationToken);
                return OutboxHandlerResult.DeadLetter(exception.Code);
            }
            // Back to Queued so the next delivery dispatches again. If that save loses a race (a cancel, or the
            // runtime already reported), the next delivery sees a non-queued task and stops.
            task.Status = InvestigationTaskStatus.Queued;
            task.DispatchedAtUtc = null;
            await InvestigationTaskTransitions.TrySaveAsync(db, cancellationToken);
            return OutboxHandlerResult.Retry(exception.Code);
        }

        return OutboxHandlerResult.Succeeded;
    }

    private async Task<OutboxHandlerResult> FailAsync(
        Infrastructure.Persistence.OpsPilotDbContext db,
        InvestigationTask task,
        OutboxDispatchMessage message,
        string code,
        string reason,
        CancellationToken cancellationToken)
    {
        var saved = await InvestigationTaskTransitions.TryFinishAsync(
            db, task, InvestigationTaskStatus.Failed, code, reason, message.CorrelationId, timeProvider.GetUtcNow(), cancellationToken);
        return saved ? OutboxHandlerResult.Succeeded : OutboxHandlerResult.Retry("Task changed concurrently");
    }
}
