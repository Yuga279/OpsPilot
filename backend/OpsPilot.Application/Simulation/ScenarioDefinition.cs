using System.Text.Json;
using OpsPilot.Domain.Simulation;

namespace OpsPilot.Application.Simulation;

public sealed class ScenarioDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    /// <summary>The seed and the dev reset set the scenario start T to now minus this many minutes.</summary>
    public int StartedMinutesBeforeSeed { get; set; } = 5;
    public int RampMinutesBeforeStart { get; set; } = 25;
    public int LogStartMinutesBeforeStart { get; set; } = 10;
    public int RequestsPerMinute { get; set; } = 600;
    /// <summary>After a simulated restart the leak ramp restarts at this fraction of its incident level (ADR 0026).</summary>
    public double RestartResidualProgress { get; set; } = 0.4;
    public JitterSettings Jitter { get; set; } = new();
    public LatencyRatios LatencyRatios { get; set; } = new();
    public List<ScenarioService> Services { get; set; } = [];

    public ScenarioService? Find(string serviceKey) =>
        Services.FirstOrDefault(x => string.Equals(x.Key, serviceKey, StringComparison.Ordinal));

    /// <summary>Scenario state rows for a tenant, anchored at <paramref name="now"/> minus the configured offset.</summary>
    public IReadOnlyList<ServiceState> CreateInitialStates(Guid tenantId, DateTimeOffset now)
    {
        var states = new List<ServiceState>();
        foreach (var service in Services)
        {
            var state = new ServiceState { Id = Guid.CreateVersion7(), TenantId = tenantId, ServiceKey = service.Key };
            ApplyInitialState(state, service, now);
            states.Add(state);
        }
        return states;
    }

    /// <summary>Resets an existing row to the scenario's starting state.</summary>
    public void ApplyInitialState(ServiceState state, ScenarioService service, DateTimeOffset now)
    {
        var started = now.AddMinutes(-StartedMinutesBeforeSeed);
        var initial = service.InitialState;
        state.DeployedVersion = initial.DeployedVersion;
        state.PreviousVersion = initial.PreviousVersion;
        state.Replicas = initial.Replicas;
        state.Health = Enum.Parse<ServiceHealth>(initial.Health, ignoreCase: true);
        state.ActiveScenario = initial.ScenarioDriver ? Id : null;
        state.ScenarioStartedAtUtc = initial.ScenarioDriver ? started : null;
        state.LastDeployedAtUtc = started.AddMinutes(-initial.LastDeployedMinutesBeforeStart);
    }
}

public sealed class JitterSettings
{
    public double LatencyFraction { get; set; } = 0.03;
    public double ErrorFraction { get; set; } = 0.05;
    public double PoolPoints { get; set; } = 1.5;
    public double WaitingFraction { get; set; } = 0.07;
}

public sealed class LatencyRatios
{
    public double P50 { get; set; } = 0.35;
    public double P99 { get; set; } = 1.6;
}

public sealed class ScenarioService
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ScenarioInitialState InitialState { get; set; } = new();
    /// <summary>The service whose scenario start drives this service's curves, or null when it stays at baseline.</summary>
    public string? DrivenBy { get; set; }
    /// <summary>The version that carries the fault; rolling the driver back to any other version removes it.</summary>
    public string? FaultyVersion { get; set; }
    public ScenarioLevels Baseline { get; set; } = new();
    public ScenarioLevels Incident { get; set; } = new();
    public int PoolMaxConnections { get; set; } = 100;
    public List<ErrorShare> ErrorCodes { get; set; } = [];
    public List<ErrorShare> BaselineErrorCodes { get; set; } = [];
    public List<HealthCheckDefinition> HealthChecks { get; set; } = [];
    public List<DeploymentDefinition> Deployments { get; set; } = [];
    public List<LogTemplate> Logs { get; set; } = [];
}

public sealed class ScenarioInitialState
{
    public string DeployedVersion { get; set; } = string.Empty;
    public string? PreviousVersion { get; set; }
    public int Replicas { get; set; } = 1;
    public string Health { get; set; } = "Healthy";
    public bool ScenarioDriver { get; set; }
    public int LastDeployedMinutesBeforeStart { get; set; }
}

public sealed class ScenarioLevels
{
    public double P95Ms { get; set; }
    public double ErrorPercent { get; set; }
    public double PoolPercent { get; set; }
    public int Waiting { get; set; }
}

public sealed class ErrorShare
{
    public string Code { get; set; } = string.Empty;
    public double Share { get; set; }
}

public sealed class HealthCheckDefinition
{
    public string Name { get; set; } = string.Empty;
    public string Healthy { get; set; } = "Healthy";
    public string Incident { get; set; } = "Healthy";
}

public sealed class DeploymentDefinition
{
    public string Version { get; set; } = string.Empty;
    public int MinutesBeforeStart { get; set; }
    public string DeployedBy { get; set; } = string.Empty;
    public string ChangeSummary { get; set; } = string.Empty;
}

public sealed class LogTemplate
{
    public string Level { get; set; } = "Info";
    public string MessageTemplate { get; set; } = string.Empty;
    public double PerMinute { get; set; }
    /// <summary><c>always</c> or <c>logStart</c> (only from the scenario's log start).</summary>
    public string From { get; set; } = "always";
    /// <summary><c>constant</c>, <c>progress</c> or <c>inverseProgress</c>.</summary>
    public string Scale { get; set; } = "constant";
}

public static class ScenarioCatalog
{
    public const string PaymentDbPoolExhaustion = "payment-db-pool-exhaustion";
    public const string InventoryDbCpuSpike = "inventory-db-cpu-spike";
    public const string NotificationThirdPartyOutage = "notification-third-party-outage";

    /// <summary>Every embedded scenario, in a stable order; the first is the default demo scenario.</summary>
    public static readonly IReadOnlyList<string> Ids = [PaymentDbPoolExhaustion, InventoryDbCpuSpike, NotificationThirdPartyOutage];

    private static readonly Lazy<IReadOnlyDictionary<string, ScenarioDefinition>> Scenarios = new(() =>
        Ids.ToDictionary(id => id, id => LoadEmbedded(id + ".json"), StringComparer.Ordinal));

    public static ScenarioDefinition Default => Scenarios.Value[PaymentDbPoolExhaustion];

    public static IReadOnlyCollection<ScenarioDefinition> All => Ids.Select(id => Scenarios.Value[id]).ToList();

    public static ScenarioDefinition? Find(string? id) =>
        id is not null && Scenarios.Value.TryGetValue(id, out var scenario) ? scenario : null;

    public static ScenarioDefinition Parse(string json) =>
        JsonSerializer.Deserialize<ScenarioDefinition>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        ?? throw new InvalidOperationException("The scenario file is empty.");

    private static ScenarioDefinition LoadEmbedded(string resourceName)
    {
        using var stream = typeof(ScenarioCatalog).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"The embedded scenario '{resourceName}' was not found.");
        using var reader = new StreamReader(stream);
        var scenario = Parse(reader.ReadToEnd());
        if (!string.Equals(scenario.Id, Path.GetFileNameWithoutExtension(resourceName), StringComparison.Ordinal))
            throw new InvalidOperationException($"The scenario in '{resourceName}' has id '{scenario.Id}'.");
        return scenario;
    }
}
