using System.Text.Json;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Simulation;

namespace OpsPilot.Tests.Simulation;

public sealed class SimulationEngineTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 30, TimeSpan.Zero);

    private readonly ScenarioDefinition _scenario = ScenarioCatalog.Default;
    private readonly SimulationEngine _engine = new(ScenarioCatalog.Default);

    private Dictionary<string, ServiceState> States(DateTimeOffset? now = null) =>
        _scenario.CreateInitialStates(Tenant, now ?? Now).ToDictionary(x => x.ServiceKey);

    private JsonElement Run(string service, EvidenceKind kind, int window = 60, string? query = null, DateTimeOffset? now = null,
        Dictionary<string, ServiceState>? states = null, Guid? tenant = null)
    {
        var at = now ?? Now;
        var result = _engine.Run(new SimulationRequest(tenant ?? Tenant, service, kind, window, query), at, states ?? States(at));
        return JsonDocument.Parse(result.ResultJson).RootElement.Clone();
    }

    [Fact]
    public void The_embedded_scenario_loads_with_the_four_services()
    {
        Assert.Equal("payment-db-pool-exhaustion", _scenario.Id);
        Assert.Equal(["payment-api", "order-api", "inventory-api", "notification-api"], _scenario.Services.Select(x => x.Key));
    }

    [Fact]
    public void Payment_shows_the_incident_numbers_after_the_scenario_start()
    {
        var latency = Run("payment-api", EvidenceKind.Latency);
        var errors = Run("payment-api", EvidenceKind.ErrorRate);
        var pool = Run("payment-api", EvidenceKind.DbPool);

        Assert.InRange(latency.GetProperty("p95").GetInt32(), 2300, 2500);
        Assert.Equal("ms", latency.GetProperty("unit").GetString());
        Assert.InRange(errors.GetProperty("current").GetDouble(), 16, 20);
        Assert.Equal(0.3, errors.GetProperty("baseline").GetDouble());
        Assert.Equal(100, pool.GetProperty("utilization_percent").GetDouble());
        Assert.InRange(pool.GetProperty("waiting_requests").GetInt32(), 38, 42);
        Assert.Equal(100, pool.GetProperty("max_connections").GetInt32());
        Assert.Equal(60, pool.GetProperty("series").GetArrayLength());
    }

    [Fact]
    public void Payment_is_at_baseline_before_the_ramp_and_rises_between_t_minus_25_and_t()
    {
        var series = Run("payment-api", EvidenceKind.Latency, window: 120).GetProperty("series").EnumerateArray().ToList();
        var started = _scenario.CreateInitialStates(Tenant, Now).Single(x => x.ServiceKey == "payment-api").ScenarioStartedAtUtc!.Value;

        var before = series.Where(p => p.GetProperty("t").GetDateTimeOffset() < started.AddMinutes(-26)).ToList();
        var ramp = series.Where(p => p.GetProperty("t").GetDateTimeOffset() >= started.AddMinutes(-25)
            && p.GetProperty("t").GetDateTimeOffset() <= started).Select(p => p.GetProperty("p95").GetInt32()).ToList();

        Assert.NotEmpty(before);
        Assert.All(before, point => Assert.InRange(point.GetProperty("p95").GetInt32(), 170, 190));
        Assert.True(ramp[^1] > ramp[0] * 5);
        Assert.True(ramp[ramp.Count / 2] > 180 && ramp[ramp.Count / 2] < 2400);
    }

    [Fact]
    public void Order_api_is_the_red_herring_with_a_normal_pool()
    {
        var errors = Run("order-api", EvidenceKind.ErrorRate);
        var pool = Run("order-api", EvidenceKind.DbPool);
        var logs = Run("order-api", EvidenceKind.Logs, query: "PaymentGatewayTimeout");

        Assert.InRange(errors.GetProperty("current").GetDouble(), 5, 7);
        Assert.Equal("PaymentGatewayTimeout", errors.GetProperty("top_errors")[0].GetProperty("code").GetString());
        Assert.InRange(pool.GetProperty("utilization_percent").GetDouble(), 25, 35);
        Assert.Equal(0, pool.GetProperty("waiting_requests").GetInt32());
        Assert.True(logs.GetProperty("total_matches").GetInt32() > 0);
    }

    [Theory]
    [InlineData("inventory-api")]
    [InlineData("notification-api")]
    public void Inventory_and_notification_stay_healthy(string service)
    {
        var health = Run(service, EvidenceKind.Health);
        var errors = Run(service, EvidenceKind.ErrorRate);
        var latency = Run(service, EvidenceKind.Latency);

        Assert.Equal("Healthy", health.GetProperty("status").GetString());
        Assert.Equal(health.GetProperty("replicas").GetInt32(), health.GetProperty("ready_replicas").GetInt32());
        Assert.InRange(errors.GetProperty("current").GetDouble(), 0, 0.5);
        Assert.InRange(latency.GetProperty("p95").GetInt32(), 50, 120);
    }

    [Fact]
    public void Payment_health_is_unhealthy_with_a_failing_database_check()
    {
        var health = Run("payment-api", EvidenceKind.Health);

        Assert.Equal("Unhealthy", health.GetProperty("status").GetString());
        Assert.Equal("2.4.0", health.GetProperty("deployed_version").GetString());
        Assert.Contains(health.GetProperty("checks").EnumerateArray(),
            check => check.GetProperty("name").GetString() == "database" && check.GetProperty("status").GetString() == "Unhealthy");
    }

    [Fact]
    public void The_same_clock_and_state_give_identical_results()
    {
        foreach (var kind in new[] { EvidenceKind.Health, EvidenceKind.Latency, EvidenceKind.ErrorRate, EvidenceKind.DbPool, EvidenceKind.Deployments, EvidenceKind.Logs })
        {
            var first = _engine.Run(new SimulationRequest(Tenant, "payment-api", kind, 60, null), Now, States());
            var second = new SimulationEngine(ScenarioCatalog.Parse(File.ReadAllText(ScenarioPath()))).Run(
                new SimulationRequest(Tenant, "payment-api", kind, 60, null), Now, States());
            Assert.Equal(first.ResultJson, second.ResultJson);
            Assert.Equal(first.Summary, second.Summary);
        }
    }

    [Fact]
    public void Jitter_depends_on_the_tenant()
    {
        var a = _engine.Run(new SimulationRequest(Tenant, "payment-api", EvidenceKind.Latency, 60, null), Now, States());
        var other = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var b = _engine.Run(new SimulationRequest(other, "payment-api", EvidenceKind.Latency, 60, null), Now, States());

        Assert.NotEqual(a.ResultJson, b.ResultJson);
    }

    [Fact]
    public void The_stable_hash_has_a_fixed_known_value()
    {
        // string.GetHashCode is randomized per process; this value must never change between runs.
        Assert.Equal(SimulationEngine.StableHash("a|b|c|1"), SimulationEngine.StableHash("a|b|c|1"));
        Assert.Equal(14184849862661965477UL, SimulationEngine.StableHash("opspilot"));
    }

    [Fact]
    public void Deployments_list_the_last_seven_days_newest_first()
    {
        var deployments = Run("payment-api", EvidenceKind.Deployments).GetProperty("deployments").EnumerateArray().ToList();

        Assert.Equal(["2.4.0", "2.3.1"], deployments.Select(d => d.GetProperty("version").GetString()));
        Assert.Equal("ci-pipeline", deployments[0].GetProperty("deployed_by").GetString());
        Assert.Contains("connection", deployments[0].GetProperty("change_summary").GetString());
    }

    [Fact]
    public void A_state_row_that_differs_from_the_history_adds_a_deployment()
    {
        var states = States();
        states["payment-api"].DeployedVersion = "2.3.1";
        states["payment-api"].LastDeployedAtUtc = Now.AddMinutes(-1);

        var deployments = Run("payment-api", EvidenceKind.Deployments, states: states).GetProperty("deployments").EnumerateArray().ToList();

        Assert.Equal("2.3.1", deployments[0].GetProperty("version").GetString());
        Assert.Equal("opspilot-action", deployments[0].GetProperty("deployed_by").GetString());
    }

    [Fact]
    public void Logs_show_the_pool_errors_and_the_query_filters_them_case_insensitively()
    {
        var all = Run("payment-api", EvidenceKind.Logs);
        var filtered = Run("payment-api", EvidenceKind.Logs, query: "waiting for a connection from the POOL");
        var none = Run("payment-api", EvidenceKind.Logs, query: "no-such-text-anywhere");

        Assert.Equal(JsonValueKind.Null, all.GetProperty("query").ValueKind);
        Assert.True(all.GetProperty("entries").GetArrayLength() <= 50);
        Assert.True(filtered.GetProperty("total_matches").GetInt32() > 0);
        Assert.All(filtered.GetProperty("entries").EnumerateArray(),
            entry => Assert.Contains("waiting for a connection from the pool", entry.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase));
        Assert.Equal("waiting for a connection from the POOL", filtered.GetProperty("query").GetString());
        Assert.Equal(0, none.GetProperty("total_matches").GetInt32());
        Assert.Equal(0, none.GetProperty("entries").GetArrayLength());

        var times = filtered.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("t").GetDateTimeOffset()).ToList();
        Assert.Equal(times.OrderByDescending(t => t), times);
        var levels = all.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("level").GetString()).Distinct().ToList();
        Assert.Contains("Error", levels);
    }

    [Fact]
    public void Healthy_services_have_no_error_logs()
    {
        var logs = Run("inventory-api", EvidenceKind.Logs, query: "Timeout");

        Assert.Equal(0, logs.GetProperty("total_matches").GetInt32());
    }

    [Fact]
    public void Everything_is_baseline_when_the_scenario_is_cleared()
    {
        var states = States();
        states["payment-api"].ActiveScenario = null;

        var latency = Run("payment-api", EvidenceKind.Latency, states: states);
        var pool = Run("payment-api", EvidenceKind.DbPool, states: states);
        var order = Run("order-api", EvidenceKind.ErrorRate, states: states);

        Assert.InRange(latency.GetProperty("p95").GetInt32(), 170, 190);
        Assert.InRange(pool.GetProperty("utilization_percent").GetDouble(), 30, 40);
        Assert.InRange(order.GetProperty("current").GetDouble(), 0.3, 0.5);
    }

    [Fact]
    public void The_window_sets_the_number_of_one_minute_points_and_the_summary_reflects_the_pool()
    {
        var result = _engine.Run(new SimulationRequest(Tenant, "payment-api", EvidenceKind.DbPool, 5, null), Now, States());

        Assert.Equal(5, JsonDocument.Parse(result.ResultJson).RootElement.GetProperty("series").GetArrayLength());
        Assert.Equal(TimeSpan.FromMinutes(4), result.WindowEndUtc - result.WindowStartUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero), result.WindowEndUtc);
        Assert.StartsWith("Pool utilization 100% (max 100%), ", result.Summary);
        Assert.EndsWith(" waiting requests", result.Summary);
    }

    [Fact]
    public void Unknown_services_are_rejected()
    {
        Assert.Throws<ArgumentException>(() =>
            _engine.Run(new SimulationRequest(Tenant, "nope-api", EvidenceKind.Health, 60, null), Now, States()));
    }

    private static string ScenarioPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "datasets", "simulated-logs", "payment-db-pool-exhaustion.json")))
            directory = directory.Parent;
        return Path.Combine(directory!.FullName, "datasets", "simulated-logs", "payment-db-pool-exhaustion.json");
    }
}
