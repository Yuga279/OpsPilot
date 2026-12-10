using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Investigations;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Investigations;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Worker.Investigations;

/// <summary>Terminal task changes made by the worker: the task, the incident, its event and an audit row in one save.</summary>
internal static class InvestigationTaskTransitions
{
    public const string ServiceActor = "dotnet-worker";

    /// <returns>False when the task changed concurrently and nothing was saved.</returns>
    public static async Task<bool> TryFinishAsync(
        OpsPilotDbContext db,
        InvestigationTask task,
        InvestigationTaskStatus terminal,
        string? errorCode,
        string? errorMessage,
        string correlationId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var incident = await db.Incidents.SingleOrDefaultAsync(x => x.Id == task.IncidentId, cancellationToken);
        task.Complete(terminal, now, errorCode, errorMessage);
        if (incident is not null && InvestigationLifecycle.ApplyOutcome(incident, terminal) is { } statusEvent)
            db.IncidentEvents.Add(statusEvent);
        new AuditWriter(db).Write(task.TenantId, AuditActorType.Service, ServiceActor,
            $"investigation.{ToActionSuffix(terminal)}", "InvestigationTask", task.Id.ToString(), correlationId,
            new { task.IncidentId, task.Attempt, status = terminal.ToString(), errorCode });
        return await TrySaveAsync(db, cancellationToken);
    }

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

    private static string ToActionSuffix(InvestigationTaskStatus status) => status switch
    {
        InvestigationTaskStatus.TimedOut => "timed_out",
        _ => status.ToString().ToLowerInvariant()
    };
}
