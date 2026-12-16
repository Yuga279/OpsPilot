using OpsPilot.Domain.Simulation;

namespace OpsPilot.Application.Simulation;

/// <summary>
/// One pure <see cref="SimulationEngine"/> per embedded scenario, and the rule that picks a tenant's scenario from its
/// state rows (ADR 0007, Phase 6). A tenant runs one scenario at a time: the one named by <c>ActiveScenario</c> on
/// its driver row. The name stays on that row after a remediation stops the fault (only the start time is cleared),
/// so a recovered tenant keeps its scenario's services, deployments and baselines. Rows with no known scenario fall
/// back to the default demo scenario. No schema change is needed.
/// </summary>
public sealed class SimulationScenarios
{
    private readonly IReadOnlyDictionary<string, SimulationEngine> _engines;

    public SimulationScenarios(IEnumerable<ScenarioDefinition> scenarios, string defaultScenarioId)
    {
        _engines = scenarios.ToDictionary(s => s.Id, s => new SimulationEngine(s), StringComparer.Ordinal);
        Default = _engines.TryGetValue(defaultScenarioId, out var engine)
            ? engine
            : throw new ArgumentException($"Unknown default scenario '{defaultScenarioId}'.", nameof(defaultScenarioId));
    }

    /// <summary>Every embedded scenario, with the payment scenario as the default.</summary>
    public static SimulationScenarios Embedded() => new(ScenarioCatalog.All, ScenarioCatalog.PaymentDbPoolExhaustion);

    public SimulationEngine Default { get; }

    public IReadOnlyCollection<string> Ids => _engines.Keys.ToList();

    public SimulationEngine? Find(string? scenarioId) =>
        scenarioId is not null && _engines.TryGetValue(scenarioId, out var engine) ? engine : null;

    /// <summary>The engine for a tenant, from that tenant's state rows.</summary>
    public SimulationEngine For(IEnumerable<ServiceState> states)
    {
        foreach (var state in states.OrderBy(s => s.ServiceKey, StringComparer.Ordinal))
        {
            if (Find(state.ActiveScenario) is { } engine)
                return engine;
        }
        return Default;
    }
}
