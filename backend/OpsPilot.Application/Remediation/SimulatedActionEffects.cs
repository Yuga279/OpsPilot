using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Remediation;
using OpsPilot.Domain.Simulation;

namespace OpsPilot.Application.Remediation;

public sealed record ServiceSnapshot(string DeployedVersion, string? PreviousVersion, int Replicas, string Health, bool FaultActive);

/// <summary>The recorded outcome of one applied simulated action.</summary>
public sealed record SimulatedActionOutcome(string ActionType, string ServiceKey, string Effect, ServiceSnapshot Before, ServiceSnapshot After);

/// <summary>
/// The simulated effects of the three allowlisted actions on the service state rows (ADR 0026). Pure: it only
/// changes the rows it is given. No shell, Kubernetes or production call exists anywhere in this path.
/// </summary>
public static class SimulatedActionEffects
{
    public const string LeakRemoved = "leak_removed";
    public const string PoolResetLeakReturns = "pool_reset_leak_returns";
    public const string CapacityAddedLeakContinues = "capacity_added_leak_continues";
    public const string StateChangedOnly = "state_changed_only";

    public static SimulatedActionOutcome Apply(
        ScenarioDefinition scenario,
        string actionType,
        string serviceKey,
        IReadOnlyDictionary<string, object> parameters,
        IReadOnlyDictionary<string, ServiceState> states,
        DateTimeOffset now)
    {
        if (!states.TryGetValue(serviceKey, out var state))
            throw new ArgumentException($"No simulation state for '{serviceKey}'.", nameof(serviceKey));
        var service = scenario.Find(serviceKey);
        var before = Snapshot(state, scenario);
        var faultActive = state.ActiveScenario == scenario.Id && state.ScenarioStartedAtUtc is not null;
        string effect;

        switch (actionType)
        {
            case RemediationVocabulary.RollbackDeployment:
            {
                var target = (string)parameters[RemediationVocabulary.ToVersionParameter];
                state.PreviousVersion = state.DeployedVersion;
                state.DeployedVersion = target;
                state.LastDeployedAtUtc = now;
                var faulty = service?.FaultyVersion;
                if (faultActive && (faulty is null || !string.Equals(target, faulty, StringComparison.Ordinal)))
                {
                    // Clearing the start time stops the fault; the scenario name stays so the tenant keeps its
                    // scenario's services and deployment history (SimulationScenarios).
                    state.ScenarioStartedAtUtc = null;
                    ClearHealthFloor(scenario, serviceKey, states);
                    effect = LeakRemoved;
                }
                else
                {
                    effect = StateChangedOnly;
                }
                break;
            }
            case RemediationVocabulary.RestartService:
            {
                if (faultActive)
                {
                    // Re-anchor the leak ramp so it sits at the residual fraction now and climbs back to the
                    // incident level: progress(now) = (now - (start - ramp)) / ramp = residual.
                    var ramp = TimeSpan.FromMinutes(scenario.RampMinutesBeforeStart);
                    var residual = Math.Clamp(scenario.RestartResidualProgress, 0, 1);
                    state.ScenarioStartedAtUtc = now + (ramp * (1 - residual));
                    ClearHealthFloor(scenario, serviceKey, states);
                    effect = PoolResetLeakReturns;
                }
                else
                {
                    effect = StateChangedOnly;
                }
                break;
            }
            case RemediationVocabulary.ScaleDeployment:
            {
                state.Replicas = Convert.ToInt32(parameters[RemediationVocabulary.ReplicasParameter]);
                effect = faultActive ? CapacityAddedLeakContinues : StateChangedOnly;
                break;
            }
            default:
                throw new ArgumentException($"The action '{actionType}' cannot be executed.", nameof(actionType));
        }

        state.UpdatedAtUtc = now;
        return new SimulatedActionOutcome(actionType, serviceKey, effect, before, Snapshot(state, scenario));
    }

    /// <summary>The fault no longer pins the driver and its dependants to the seeded health; telemetry decides.</summary>
    private static void ClearHealthFloor(ScenarioDefinition scenario, string driverKey, IReadOnlyDictionary<string, ServiceState> states)
    {
        foreach (var service in scenario.Services.Where(s => s.Key == driverKey || s.DrivenBy == driverKey))
        {
            if (states.TryGetValue(service.Key, out var row))
                row.Health = ServiceHealth.Healthy;
        }
    }

    private static ServiceSnapshot Snapshot(ServiceState state, ScenarioDefinition scenario) =>
        new(state.DeployedVersion, state.PreviousVersion, state.Replicas, state.Health.ToString(),
            state.ActiveScenario == scenario.Id && state.ScenarioStartedAtUtc is not null);

    /// <summary>Versions the policy engine accepts as rollback targets: the scenario history plus the state row's versions.</summary>
    public static IReadOnlyCollection<string> DeploymentHistory(ScenarioDefinition scenario, string serviceKey, ServiceState? state)
    {
        var versions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var deployment in scenario.Find(serviceKey)?.Deployments ?? [])
            versions.Add(deployment.Version);
        if (state is not null)
        {
            versions.Add(state.DeployedVersion);
            if (!string.IsNullOrEmpty(state.PreviousVersion))
                versions.Add(state.PreviousVersion);
        }
        return versions;
    }
}
