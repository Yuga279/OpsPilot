using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Domain.Alerting;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Incidents;
using OpsPilot.Tests.Investigations;
using OpsPilot.Tests.Support;

namespace OpsPilot.Tests.Alerting;

/// <summary>
/// Alert notifications against the real schema (ADR 0035 decisions 4–6): grouping, duplicates, concurrency,
/// clearing, recurrence and tenant isolation. The group lock and upsert are PostgreSQL, so these need a server.
/// </summary>
public sealed class AlertIngestionPostgresTests : IAsyncLifetime
{
    private const string Path = "/ingest/v1/alerts/alertmanager";
    private const string GroupKey = "{}:{alertname=\"HighErrorRate\"}";

    private PostgresTestDatabase? _database;
    private InvestigationApiFactory? _factory;

    public async Task InitializeAsync()
    {
        _database = await PostgresTestDatabase.CreateAsync("alerts");
        if (_database is null)
            return;
        await _database.ApplySchemaScriptsAsync(passes: 1);
        _factory = new InvestigationApiFactory { DatabaseConnectionString = _database.ConnectionString };
        await _factory.SeedAsync();
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
            await _factory.DisposeAsync();
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private InvestigationApiFactory Factory => _factory!;

    [PostgresFact]
    public async Task A_firing_alert_opens_an_incident_with_mapped_fields_events_and_audit()
    {
        var (integration, key) = await Factory.SeedIntegrationAsync();
        using var client = Factory.IngestClient(key);

        var response = await client.PostRawAsync(Path, AlertingTestSupport.AlertmanagerPayload(GroupKey,
            ("fp-1", "firing", "HighErrorRate", "critical", "payment-api")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var group = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("groups")[0];
        Assert.True(group.GetProperty("created").GetBoolean());
        Assert.Equal("INC-000001", group.GetProperty("incidentNumber").GetString());

        await using var db = Factory.NewContext(InvestigationApiFactory.TenantA);
        var incident = await db.Incidents.Include(x => x.Service).SingleAsync();
        Assert.Equal(IncidentSource.Alert, incident.Source);
        Assert.Equal(IncidentStatus.New, incident.Status);
        Assert.Equal(IncidentSeverity.Critical, incident.Severity);
        Assert.Equal(IncidentEnvironment.Staging, incident.Environment);
        Assert.Equal("payment-api", incident.Service!.Key);
        Assert.Equal("HighErrorRate on payment-api", incident.Title);
        Assert.Contains("Error rate above 5% for 5 minutes.", incident.Description);
        Assert.Equal(
            [IncidentEventType.Created, IncidentEventType.AlertFired],
            (await db.IncidentEvents.OrderBy(x => x.Type).ToListAsync()).Select(x => x.Type));
        var audit = await db.AuditEvents.SingleAsync(x => x.Action == "incident.create");
        Assert.Equal(AuditActorType.Service, audit.ActorType);
        Assert.Equal(AlertIntegration.ActorIdFor(integration.Id), audit.ActorId);
        var stored = await db.AlertIntegrations.SingleAsync();
        Assert.NotNull(stored.LastUsedAtUtc);
    }

    [PostgresFact]
    public async Task The_same_notification_twice_attaches_to_one_incident()
    {
        var (_, key) = await Factory.SeedIntegrationAsync();
        using var client = Factory.IngestClient(key);
        var payload = AlertingTestSupport.AlertmanagerPayload(GroupKey, ("fp-1", "firing", "HighErrorRate", "high", "payment-api"));

        var first = await client.PostRawAsync(Path, payload);
        var second = await client.PostRawAsync(Path, payload);

        Assert.True((await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("groups")[0].GetProperty("created").GetBoolean());
        Assert.False((await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("groups")[0].GetProperty("created").GetBoolean());
        await using var db = Factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Single(await db.Incidents.ToListAsync());
        Assert.Single(await db.Alerts.ToListAsync());
        Assert.Single(await db.IncidentEvents.Where(x => x.Type == IncidentEventType.AlertFired).ToListAsync());
    }

    [PostgresFact]
    public async Task Concurrent_copies_of_one_notification_open_exactly_one_incident()
    {
        var (_, key) = await Factory.SeedIntegrationAsync();
        var payload = AlertingTestSupport.AlertmanagerPayload(GroupKey, ("fp-1", "firing", "HighErrorRate", "high", "payment-api"));

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var client = Factory.IngestClient(key);
            return await client.PostRawAsync(Path, payload);
        }));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var created = 0;
        foreach (var response in responses)
            created += (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("groups")[0].GetProperty("created").GetBoolean() ? 1 : 0;
        Assert.Equal(1, created);
        await using var db = Factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Single(await db.Incidents.ToListAsync());
        Assert.Single(await db.Alerts.ToListAsync());
    }

    [PostgresFact]
    public async Task A_second_alert_in_the_group_attaches_and_clearing_all_adds_one_event_without_changing_status()
    {
        var (_, key) = await Factory.SeedIntegrationAsync();
        using var client = Factory.IngestClient(key);

        await client.PostRawAsync(Path, AlertingTestSupport.AlertmanagerPayload(GroupKey, ("fp-1", "firing", "HighErrorRate", "high", "payment-api")));
        await client.PostRawAsync(Path, AlertingTestSupport.AlertmanagerPayload(GroupKey,
            ("fp-1", "firing", "HighErrorRate", "high", "payment-api"), ("fp-2", "firing", "HighErrorRate", "high", "payment-api")));
        await client.PostRawAsync(Path, AlertingTestSupport.AlertmanagerPayload(GroupKey,
            ("fp-1", "resolved", "HighErrorRate", "high", "payment-api"), ("fp-2", "firing", "HighErrorRate", "high", "payment-api")));
        await using (var db = Factory.NewContext(InvestigationApiFactory.TenantA))
            Assert.Empty(await db.IncidentEvents.Where(x => x.Type == IncidentEventType.AlertResolved).ToListAsync());

        await client.PostRawAsync(Path, AlertingTestSupport.AlertmanagerPayload(GroupKey,
            ("fp-1", "resolved", "HighErrorRate", "high", "payment-api"), ("fp-2", "resolved", "HighErrorRate", "high", "payment-api")));
        await client.PostRawAsync(Path, AlertingTestSupport.AlertmanagerPayload(GroupKey, ("fp-2", "resolved", "HighErrorRate", "high", "payment-api")));

        await using var after = Factory.NewContext(InvestigationApiFactory.TenantA);
        var incident = await after.Incidents.SingleAsync();
        Assert.Equal(IncidentStatus.New, incident.Status);
        Assert.Equal(2, await after.Alerts.CountAsync(x => x.Status == AlertStatus.Resolved));
        Assert.Equal(2, await after.IncidentEvents.CountAsync(x => x.Type == IncidentEventType.AlertFired));
        Assert.Equal(1, await after.IncidentEvents.CountAsync(x => x.Type == IncidentEventType.AlertResolved));

        using var viewer = await Factory.SignedInClientAsync(InvestigationApiFactory.ViewerA);
        var alerts = await viewer.GetFromJsonAsync<JsonElement>($"/api/incidents/{incident.Id}/alerts");
        Assert.True(alerts.GetProperty("allCleared").GetBoolean());
        Assert.Equal(2, alerts.GetProperty("items").GetArrayLength());
        Assert.Equal("payment-api", alerts.GetProperty("items")[0].GetProperty("labels").GetProperty("service").GetString());
    }

    [PostgresFact]
    public async Task Firing_again_after_the_incident_is_resolved_opens_a_new_incident_that_links_the_old_one()
    {
        var (_, key) = await Factory.SeedIntegrationAsync();
        using var client = Factory.IngestClient(key);
        var payload = AlertingTestSupport.AlertmanagerPayload(GroupKey, ("fp-1", "firing", "HighErrorRate", "high", "payment-api"));
        await client.PostRawAsync(Path, payload);
        await using (var db = Factory.NewContext(InvestigationApiFactory.TenantA))
        {
            var first = await db.Incidents.SingleAsync();
            first.Status = IncidentStatus.Resolved;
            first.ManualResolution = true;
            await db.SaveChangesAsync();
        }

        // Clearing alone, for a group whose incident is resolved, changes nothing.
        var cleared = await client.PostRawAsync(Path, AlertingTestSupport.AlertmanagerPayload(GroupKey, ("fp-1", "resolved", "HighErrorRate", "high", "payment-api")));
        Assert.Equal(JsonValueKind.Null, (await cleared.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("groups")[0].GetProperty("incidentId").ValueKind);
        await client.PostRawAsync(Path, payload);

        await using var after = Factory.NewContext(InvestigationApiFactory.TenantA);
        var incidents = await after.Incidents.OrderBy(x => x.Number).ToListAsync();
        Assert.Equal(["INC-000001", "INC-000002"], incidents.Select(x => x.Number));
        Assert.StartsWith("Recurrence of INC-000001", incidents[1].Description);
        Assert.Equal(IncidentStatus.New, incidents[1].Status);
        Assert.Equal(incidents[1].Id, (await after.AlertGroups.SingleAsync()).CurrentIncidentId);
    }

    [PostgresFact]
    public async Task A_tenants_key_opens_incidents_only_in_that_tenant_and_matches_only_its_services()
    {
        var (_, keyB) = await Factory.SeedIntegrationAsync(InvestigationApiFactory.TenantB);
        using var client = Factory.IngestClient(keyB);

        await client.PostRawAsync(Path, AlertingTestSupport.AlertmanagerPayload(GroupKey, ("fp-1", "firing", "HighErrorRate", "high", "payment-api")));

        await using var dbA = Factory.NewContext(InvestigationApiFactory.TenantA);
        Assert.Empty(await dbA.Incidents.ToListAsync());
        await using var dbB = Factory.NewContext(InvestigationApiFactory.TenantB);
        var incident = await dbB.Incidents.Include(x => x.Service).SingleAsync();
        Assert.Equal(InvestigationApiFactory.TenantB, incident.Service!.TenantId);

        using var engineerA = await Factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);
        Assert.Equal(HttpStatusCode.NotFound, (await engineerA.GetAsync($"/api/incidents/{incident.Id}/alerts")).StatusCode);
    }

    [PostgresFact]
    public async Task An_unknown_service_label_leaves_the_service_empty_and_says_so()
    {
        var (_, key) = await Factory.SeedIntegrationAsync();
        using var client = Factory.IngestClient(key);

        await client.PostRawAsync(Path, AlertingTestSupport.AlertmanagerPayload(GroupKey, ("fp-1", "firing", "HighErrorRate", "high", "Billing-API")));

        await using var db = Factory.NewContext(InvestigationApiFactory.TenantA);
        var incident = await db.Incidents.SingleAsync();
        Assert.Null(incident.ServiceId);
        Assert.Contains("'billing-api' matched no OpsPilot service", incident.Description);
        Assert.Empty(await db.IncidentServices.Where(x => x.Key == "billing-api").ToListAsync());
    }

    [PostgresFact]
    public async Task The_generic_format_without_a_group_key_opens_one_incident_per_alert_and_the_source_filter_finds_them()
    {
        var (_, key) = await Factory.SeedIntegrationAsync(format: AlertIntegrationFormat.Generic, name: "Uptime checks");
        using var client = Factory.IngestClient(key);

        var response = await client.PostRawAsync("/ingest/v1/alerts/generic", """
            { "alerts": [
                { "key": "checkout-down", "status": "firing", "title": "Checkout is down", "severity": "critical", "service": "order-api" },
                { "key": "search-slow", "status": "firing", "title": "Search is slow", "severity": "warning", "environment": "dev" } ] }
            """);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("groups").GetArrayLength());
        using var engineer = await Factory.SignedInClientAsync(InvestigationApiFactory.EngineerA);
        await engineer.PostAsJsonAsync("/api/incidents", new { title = "Manual one", severity = "Low", environment = "Production" });
        var alertOnly = await engineer.GetFromJsonAsync<JsonElement>("/api/incidents?source=Alert");
        Assert.Equal(2, alertOnly.GetProperty("total").GetInt32());
        var titles = alertOnly.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("title").GetString()!).Order().ToArray();
        Assert.Equal(["Checkout is down", "Search is slow"], titles);
    }
}
