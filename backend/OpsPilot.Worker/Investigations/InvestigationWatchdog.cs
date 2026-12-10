using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Investigations;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Investigations;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Worker.Knowledge;

namespace OpsPilot.Worker.Investigations;

public sealed class InvestigationWatchdogOptions
{
    /// <summary>A Dispatched or Running task with no event for this long is considered silent.</summary>
    public TimeSpan Silence { get; set; } = TimeSpan.FromSeconds(120);

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>A silent task is requeued while its attempt is below this number, then timed out.</summary>
    public int MaxAttempts { get; set; } = 2;
}

/// <summary>
/// Times out stuck investigations across all tenants (contract section 8): deadline passed, or silent for too long.
/// A silent task is requeued once so the runtime can resume from its checkpoint.
/// </summary>
public sealed class InvestigationWatchdog(
    DbContextOptions<OpsPilotDbContext> dbOptions,
    ITenantDbContextFactory contextFactory,
    InvestigationWatchdogOptions options,
    TimeProvider timeProvider,
    ILogger<InvestigationWatchdog> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Interval, timeProvider);
        try
        {
            do
            {
                try
                {
                    await ScanOnceAsync(stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(exception, "The investigation watchdog scan failed; retrying at the next interval.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One pass over every tenant's active tasks. Public so tests can run it with a fake clock.</summary>
    public async Task<int> ScanOnceAsync(CancellationToken cancellationToken)
    {
        List<(Guid Id, Guid TenantId)> candidates;
        // The watchdog is the one place that must see every tenant's tasks, so this single query deliberately
        // bypasses the tenant filter. It reads only identifiers; every change below goes through a context scoped
        // to the task's own tenant, so the filter and the tenant stamping apply to the writes.
        await using (var scan = new OpsPilotDbContext(dbOptions, tenantId: null, timeProvider))
        {
            candidates = (await scan.InvestigationTasks.IgnoreQueryFilters().AsNoTracking()
                    .Where(x => x.Status <= InvestigationTaskStatus.Running)
                    .Select(x => new { x.Id, x.TenantId })
                    .ToListAsync(cancellationToken))
                .Select(x => (x.Id, x.TenantId)).ToList();
        }

        var changed = 0;
        foreach (var (id, tenantId) in candidates)
        {
            try
            {
                if (await EvaluateAsync(id, tenantId, cancellationToken))
                    changed++;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(exception, "The watchdog could not evaluate task {TaskId}.", id);
            }
        }
        return changed;
    }

    private async Task<bool> EvaluateAsync(Guid taskId, Guid tenantId, CancellationToken cancellationToken)
    {
        await using var db = contextFactory.Create(tenantId);
        var task = await db.InvestigationTasks.SingleOrDefaultAsync(x => x.Id == taskId, cancellationToken);
        if (task is null || !task.IsActive)
            return false;

        var now = timeProvider.GetUtcNow();
        var correlationId = $"watchdog-{task.Id:N}";

        if (task.DeadlineAtUtc <= now)
        {
            logger.LogWarning("Task {TaskId} passed its deadline and is timed out.", task.Id);
            return await InvestigationTaskTransitions.TryFinishAsync(db, task, InvestigationTaskStatus.TimedOut,
                "deadline_exceeded", "The investigation did not finish before its deadline.", correlationId, now, cancellationToken);
        }

        if (task.Status is not (InvestigationTaskStatus.Dispatched or InvestigationTaskStatus.Running))
            return false;
        var lastActivity = task.LastEventAtUtc ?? task.DispatchedAtUtc ?? task.CreatedAtUtc;
        if (now - lastActivity < options.Silence)
            return false;

        if (task.CancellationRequested)
        {
            return await InvestigationTaskTransitions.TryFinishAsync(db, task, InvestigationTaskStatus.Cancelled,
                null, null, correlationId, now, cancellationToken);
        }

        if (task.Attempt < options.MaxAttempts)
        {
            var from = task.Attempt;
            task.Requeue();
            db.OutboxMessages.Add(InvestigationOutbox.CreateStart(tenantId, task.Id, correlationId));
            var incident = await db.Incidents.SingleOrDefaultAsync(x => x.Id == task.IncidentId, cancellationToken);
            if (incident is not null)
                db.IncidentEvents.Add(InvestigationLifecycle.NoteEvent(incident, $"Attempt {from}", $"Attempt {task.Attempt} (requeued after silence)"));
            new AuditWriter(db).Write(tenantId, AuditActorType.Service, InvestigationTaskTransitions.ServiceActor,
                "investigation.requeued", "InvestigationTask", task.Id.ToString(), correlationId,
                new { task.IncidentId, attempt = task.Attempt, silentSeconds = (int)(now - lastActivity).TotalSeconds });
            logger.LogWarning("Task {TaskId} was silent for {Seconds} s and is requeued as attempt {Attempt}.",
                task.Id, (int)(now - lastActivity).TotalSeconds, task.Attempt);
            return await InvestigationTaskTransitions.TrySaveAsync(db, cancellationToken);
        }

        return await InvestigationTaskTransitions.TryFinishAsync(db, task, InvestigationTaskStatus.TimedOut,
            "watchdog_timeout", "The Agent Runtime stopped reporting progress.", correlationId, now, cancellationToken);
    }
}
