using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using OpsPilot.Application.Observability;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Remediation;

namespace OpsPilot.Infrastructure.Persistence;

/// <summary>
/// Turns committed state changes into OpsPilot metrics. Every API and worker path that finishes an investigation,
/// decides or expires an approval, finishes an action or records a verification saves through the DbContext, so
/// observing the change tracker here covers them all once, and only after the save succeeds.
/// </summary>
internal static class MetricObservations
{
    public static List<Action> Collect(ChangeTracker tracker)
    {
        var pending = new List<Action>();
        foreach (var entry in tracker.Entries<InvestigationTask>())
        {
            if (!StatusChanged(entry, nameof(InvestigationTask.Status)) || !entry.Entity.IsTerminal)
                continue;
            var task = entry.Entity;
            var outcome = OpsPilotMetrics.Label(task.Status);
            var duration = (task.CompletedAtUtc ?? task.CreatedAtUtc) - task.CreatedAtUtc;
            pending.Add(() => OpsPilotMetrics.InvestigationFinished(outcome, duration));
        }
        foreach (var entry in tracker.Entries<Approval>())
        {
            var approval = entry.Entity;
            if (!StatusChanged(entry, nameof(Approval.Status)) || approval.Status is not (ApprovalStatus.Approved or ApprovalStatus.Rejected or ApprovalStatus.Expired))
                continue;
            var decision = OpsPilotMetrics.Label(approval.Status);
            var wait = (approval.DecidedAtUtc ?? (approval.Status == ApprovalStatus.Expired ? approval.ExpiresAtUtc : approval.RequestedAtUtc)) - approval.RequestedAtUtc;
            pending.Add(() => OpsPilotMetrics.ApprovalDecided(decision, wait));
        }
        foreach (var entry in tracker.Entries<AgentAction>())
        {
            var action = entry.Entity;
            if (!StatusChanged(entry, nameof(AgentAction.Status)) || action.Status is not (AgentActionStatus.Succeeded or AgentActionStatus.Failed or AgentActionStatus.Unknown))
                continue;
            var (actionType, outcome) = (action.ActionType, OpsPilotMetrics.Label(action.Status));
            pending.Add(() => OpsPilotMetrics.RemediationActionFinished(actionType, outcome));
        }
        foreach (var entry in tracker.Entries<RecoveryVerification>().Where(x => x.State == EntityState.Added))
        {
            var outcome = OpsPilotMetrics.Label(entry.Entity.Outcome);
            pending.Add(() => OpsPilotMetrics.VerificationRecorded(outcome));
        }
        return pending;
    }

    private static bool StatusChanged<T>(EntityEntry<T> entry, string property) where T : class =>
        entry.State == EntityState.Added
            ? false
            : entry.State == EntityState.Modified && entry.Property(property).IsModified
              && !Equals(entry.Property(property).OriginalValue, entry.Property(property).CurrentValue);
}
