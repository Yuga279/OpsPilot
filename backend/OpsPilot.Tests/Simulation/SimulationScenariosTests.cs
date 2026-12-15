using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Remediation;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Remediation;
using OpsPilot.Domain.Simulation;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Simulation;

/// <summary>The Phase 6 evaluation scenarios and the per-tenant scenario selection (no schema change).</summary>
public sealed class SimulationScenariosTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 30, TimeSpan.Zero);
    private static readonly string[] SeededServices = ["payment-api", "order-api", "inventory-api", "notification-api"];

    private static JsonElement Run(SimulationEngine engine, Dictionary<string, ServiceState> states, string service, EvidenceKind kind, string? query = null) =>
        JsonDocument.Parse(engine.Run(new SimulationRequest(Tenant, service, kind, 60, query), Now, states).ResultJson).RootElement.Clone();

    private static Dictionary<string, ServiceState> States(string scenarioId) =>
        ScenarioCatalog.Find(scenarioId)!.CreateInitialStates(Tenant, Now).ToDictionary(x => x.ServiceKey);

    [Fact]
    public void Every_embedded_scenario_loads_with_the_seeded_services_and_one_driver()
    {
        Assert.Equal(3, ScenarioCatalog.All.Count);
        foreach (var scenario in ScenarioCatalog.All)
        {
            Assert.Equal(SeededServices.Order(), scenario.Services.Select(x => x.Key).Order());
            var driver = Assert.Single(scenario.Services, s => s.InitialState.ScenarioDriver);
            Assert.All(scenario.Services.Where(s => s.DrivenBy is not null), s => Assert.Equal(driver.Key, s.DrivenBy));
        }
    }

    [Fact]
    public void A_tenant_runs_the_scenario_named_on_its_rows_and_unknown_or_empty_rows_use_the_default()
    {
        var scenarios = SimulationScenarios.Embedded();

        Assert.Equal(ScenarioCatalog.InventoryDbCpuSpike, scenarios.For(States(ScenarioCatalog.InventoryDbCpuSpike).Values).Scenario.Id);
        Assert.Equal(ScenarioCatalog.NotificationThirdPartyOutage, scenarios.For(States(ScenarioCatalog.NotificationThirdPartyOutage).Values).Scenario.Id);
        Assert.Equal(ScenarioCatalog.PaymentDbPoolExhaustion, scenarios.For([]).Scenario.Id);
        var unknown = States(ScenarioCatalog.InventoryDbCpuSpike);
        unknown["inventory-api"].ActiveScenario = "no-such-scenario";
        Assert.Equal(ScenarioCatalog.PaymentDbPoolExhaustion, scenarios.For(unknown.Values).Scenario.Id);
    }

    [Fact]
    public void Inventory_scenario_degrades_inventory_and_shows_an_unrelated_recent_notification_deployment()
    {
        var engine = new SimulationEngine(ScenarioCatalog.Find(ScenarioCatalog.InventoryDbCpuSpike)!);
        var states = States(ScenarioCatalog.InventoryDbCpuSpike);

        Assert.InRange(Run(engine, states, "inventory-api", EvidenceKind.Latency).GetProperty("p95").GetInt32(), 1700, 2100);
        Assert.InRange(Run(engine, states, "payment-api", EvidenceKind.Latency).GetProperty("p95").GetInt32(), 150, 210);
        var logs = Run(engine, states, "inventory-api", EvidenceKind.Logs, "cpu").GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("message").GetString()).ToList();
        Assert.Contains(logs, m => m!.Contains("cpu_percent=97"));
        var notificationDeploys = Run(engine, states, "notification-api", EvidenceKind.Deployments).GetProperty("deployments");
        Assert.Equal("3.2.0", notificationDeploys[0].GetProperty("version").GetString());
        Assert.InRange(Run(engine, states, "notification-api", EvidenceKind.ErrorRate).GetProperty("current").GetDouble(), 0, 0.5);
    }

    [Fact]
    public void Notification_scenario_fails_sends_through_the_provider_while_the_pool_stays_normal()
    {
        var engine = new SimulationEngine(ScenarioCatalog.Find(ScenarioCatalog.NotificationThirdPartyOutage)!);
        var states = States(ScenarioCatalog.NotificationThirdPartyOutage);

        Assert.InRange(Run(engine, states, "notification-api", EvidenceKind.ErrorRate).GetProperty("current").GetDouble(), 28, 40);
        Assert.InRange(Run(engine, states, "notification-api", EvidenceKind.DbPool).GetProperty("utilization_percent").GetDouble(), 10, 20);
        var checks = Run(engine, states, "notification-api", EvidenceKind.Health).GetProperty("checks").EnumerateArray();
        Assert.Contains(checks, c => c.GetProperty("name").GetString() == "email-provider" && c.GetProperty("status").GetString() == "Unhealthy");
        // Its last deployment was days before the outage, so a release does not explain it.
        Assert.All(Run(engine, states, "notification-api", EvidenceKind.Deployments).GetProperty("deployments").EnumerateArray(),
            d => Assert.True(d.GetProperty("deployed_at_utc").GetDateTimeOffset() < Now.AddDays(-3)));
    }

    [Fact]
    public void A_rollback_stops_the_fault_but_keeps_the_scenario_so_baselines_and_history_stay_consistent()
    {
        var scenario = ScenarioCatalog.Find(ScenarioCatalog.InventoryDbCpuSpike)!;
        var states = States(scenario.Id);
        var outcome = SimulatedActionEffects.Apply(scenario, RemediationVocabulary.RollbackDeployment, "inventory-api",
            new Dictionary<string, object> { [RemediationVocabulary.ToVersionParameter] = "1.11.4" }, states, Now);

        Assert.Equal(SimulatedActionEffects.LeakRemoved, outcome.Effect);
        Assert.Null(states["inventory-api"].ScenarioStartedAtUtc);
        Assert.Equal(scenario.Id, states["inventory-api"].ActiveScenario);
        Assert.Equal(scenario.Id, SimulationScenarios.Embedded().For(states.Values).Scenario.Id);
        var engine = new SimulationEngine(scenario);
        Assert.InRange(Run(engine, states, "inventory-api", EvidenceKind.Latency).GetProperty("p95").GetInt32(), 80, 100);
    }

    [Fact]
    public async Task Reset_selects_a_scenario_for_the_caller_tenant_and_rejects_unknown_ones()
    {
        await using var factory = new InvestigationApiFactory();
        await factory.SeedAsync();
        using var admin = await factory.SignedInClientAsync(InvestigationApiFactory.AdminA);

        var reset = await admin.PostAsync($"/api/dev/simulation/reset?scenario={ScenarioCatalog.NotificationThirdPartyOutage}", null);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.Equal(ScenarioCatalog.NotificationThirdPartyOutage, (await reset.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("scenario").GetString());
        await using (var db = factory.NewContext(InvestigationApiFactory.TenantA))
        {
            var driver = await db.ServiceStates.SingleAsync(x => x.ServiceKey == "notification-api");
            Assert.Equal(ScenarioCatalog.NotificationThirdPartyOutage, driver.ActiveScenario);
            Assert.NotNull(driver.ScenarioStartedAtUtc);
            Assert.Null((await db.ServiceStates.SingleAsync(x => x.ServiceKey == "payment-api")).ActiveScenario);
        }
        await using (var other = factory.NewContext(InvestigationApiFactory.TenantB))
            Assert.Equal(ScenarioCatalog.PaymentDbPoolExhaustion, (await other.ServiceStates.SingleAsync(x => x.ServiceKey == "payment-api")).ActiveScenario);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/dev/simulation/reset?scenario=nope", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/dev/simulation/reset", null)).StatusCode);
    }
}
