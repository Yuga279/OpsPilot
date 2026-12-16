using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Investigations;
using OpsPilot.Application.Remediation;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Remediation;
using OpsPilot.Domain.Simulation;
using OpsPilot.Worker.Knowledge;

namespace OpsPilot.Worker.Remediation;

public sealed class RemediationOptions
{
    /// <summary>Wait between the action and the post-action check (ADR 0027); zero in tests with a fake clock.</summary>
    public TimeSpan SettlePeriod { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan ExecutorTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan ExpiryScanInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long after the decision an approved action may still start. A later delivery (the worker was down or the
    /// outbox was delayed) is refused, so an action never runs on a stale decision.
    /// </summary>
    public TimeSpan ExecutionWindow { get; set; } = TimeSpan.FromMinutes(60);
}

/// <summary>
/// Fault hooks for the simulated executor (ADR 0026), bound only in Development and set directly by tests. Each
/// count is consumed once per affected call, so a test can make the first attempt fail and the next succeed.
/// </summary>
public sealed class RemediationFaults
{
    public int DelayMilliseconds { get; set; }
    public int TimeoutBeforeApply { get; set; }
    public int TimeoutAfterApply { get; set; }
    public int Fail { get; set; }
    public int MetricsUnavailable { get; set; }

    internal bool Take(Func<RemediationFaults, int> read, Action<RemediationFaults, int> write)
    {
        lock (this)
        {
            var value = read(this);
            if (value <= 0)
                return false;
            write(this, value - 1);
            return true;
        }
    }
}

/// <summary>The executor reported a failure that is not a timeout (the action did not apply).</summary>
public sealed class SimulatedActionFailedException(string message) : Exception(message);

/// <summary>
/// The Simulation module's executor (ADR 0026). It applies an action's simulated effect and records the
/// idempotency key in the same save, returns the recorded outcome for a repeated key, and offers an outcome lookup
/// for reconciliation. It has no shell, Kubernetes or network access of any kind.
/// </summary>
public sealed class SimulatedActionExecutor(
    ITenantDbContextFactory contextFactory,
    SimulationScenarios scenarios,
    RemediationFaults faults,
    TimeProvider timeProvider)
{
    public async Task<SimulatedActionOutcome?> LookupAsync(Guid tenantId, string idempotencyKey, CancellationToken cancellationToken)
    {
        await using var db = contextFactory.Create(tenantId);
        var applied = await db.AppliedSimulatedActions.AsNoTracking()
            .SingleOrDefaultAsync(x => x.IdempotencyKey == idempotencyKey, cancellationToken);
        return applied is null ? null : Read(applied.OutcomeJson);
    }

    /// <exception cref="TimeoutException">The outcome is unknown; look it up before any retry.</exception>
    /// <exception cref="SimulatedActionFailedException">The action failed and was not applied.</exception>
    public async Task<SimulatedActionOutcome> ApplyAsync(
        Guid tenantId, string idempotencyKey, string actionType, string serviceKey,
        IReadOnlyDictionary<string, object> parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            return await ApplyCoreAsync(tenantId, idempotencyKey, actionType, serviceKey, parameters, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The simulated executor did not answer before its timeout.");
        }
    }

    private async Task<SimulatedActionOutcome> ApplyCoreAsync(
        Guid tenantId, string key, string actionType, string serviceKey,
        IReadOnlyDictionary<string, object> parameters, CancellationToken cancellationToken)
    {
        if (faults.DelayMilliseconds > 0)
            await Task.Delay(faults.DelayMilliseconds, cancellationToken);
        if (faults.Take(f => f.TimeoutBeforeApply, (f, v) => f.TimeoutBeforeApply = v))
            throw new TimeoutException("Injected executor timeout before the action applied.");
        if (faults.Take(f => f.Fail, (f, v) => f.Fail = v))
            throw new SimulatedActionFailedException("Injected executor failure.");

        await using var db = contextFactory.Create(tenantId);
        var recorded = await db.AppliedSimulatedActions.AsNoTracking().SingleOrDefaultAsync(x => x.IdempotencyKey == key, cancellationToken);
        if (recorded is not null)
            return Read(recorded.OutcomeJson);

        var states = await db.ServiceStates.ToDictionaryAsync(x => x.ServiceKey, StringComparer.Ordinal, cancellationToken);
        if (!states.ContainsKey(serviceKey))
            throw new SimulatedActionFailedException($"The simulator has no state for '{serviceKey}'.");
        SimulatedActionOutcome outcome;
        try
        {
            outcome = SimulatedActionEffects.Apply(scenarios.For(states.Values).Scenario, actionType, serviceKey, parameters, states, timeProvider.GetUtcNow());
        }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException or InvalidCastException)
        {
            throw new SimulatedActionFailedException($"The simulator refused the action: {exception.Message}");
        }

        // The state change and the applied key commit together, so a key is recorded exactly when its effect is.
        db.AppliedSimulatedActions.Add(new AppliedSimulatedAction
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            IdempotencyKey = key,
            ActionType = actionType,
            ServiceKey = serviceKey,
            OutcomeJson = JsonSerializer.Serialize(outcome, InvestigationMapper.WebJson),
        });
        try
        {
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException)
        {
            // A concurrent delivery applied the same key first (unique index) or changed the state row.
            var raced = await LookupAsync(tenantId, key, CancellationToken.None);
            if (raced is not null)
                return raced;
            throw;
        }

        if (faults.Take(f => f.TimeoutAfterApply, (f, v) => f.TimeoutAfterApply = v))
            throw new TimeoutException("Injected executor timeout after the action applied.");
        return outcome;
    }

    private static SimulatedActionOutcome Read(string json) =>
        JsonSerializer.Deserialize<SimulatedActionOutcome>(json, InvestigationMapper.WebJson)
        ?? throw new InvalidOperationException("The recorded outcome is unreadable.");

    // Every scenario uses the same healthy baselines per service, so the default scenario answers for all tenants.
    public MetricSnapshot Healthy(string serviceKey) => RecoveryMetrics.Healthy(scenarios.Default.Scenario, serviceKey);

    /// <summary>Verification metrics for the target, or null when they could not be collected.</summary>
    public async Task<(MetricSnapshot Snapshot, IReadOnlyDictionary<string, object> Raw)?> CollectMetricsAsync(
        Guid tenantId, string serviceKey, CancellationToken cancellationToken)
    {
        if (faults.Take(f => f.MetricsUnavailable, (f, v) => f.MetricsUnavailable = v))
            return null;
        await using var db = contextFactory.Create(tenantId);
        var states = await db.ServiceStates.AsNoTracking().ToDictionaryAsync(x => x.ServiceKey, StringComparer.Ordinal, cancellationToken);
        var engine = scenarios.For(states.Values);
        if (!states.ContainsKey(serviceKey) || engine.Scenario.Find(serviceKey) is null)
            return null;
        try
        {
            return RecoveryMetrics.Collect(engine, tenantId, serviceKey, states, timeProvider.GetUtcNow());
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
