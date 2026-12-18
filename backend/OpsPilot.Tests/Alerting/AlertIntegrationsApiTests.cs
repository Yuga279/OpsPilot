using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Alerting;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Alerting;

/// <summary>Admin management of alert integrations (ADR 0035 decision 3), on the in-memory provider.</summary>
public sealed class AlertIntegrationsApiTests : IAsyncLifetime
{
    private readonly InvestigationApiFactory _factory = new();

    public Task InitializeAsync() => _factory.SeedAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Create_returns_the_key_once_and_stores_only_its_hash()
    {
        using var admin = await _factory.SignedInClientAsync(InvestigationApiFactory.AdminA);

        var response = await admin.PostAsJsonAsync("/api/alert-integrations", new
        {
            name = "Production Grafana",
            format = "Alertmanager",
            defaultSeverity = "High",
            defaultEnvironment = "Production",
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var key = body.GetProperty("key").GetString()!;
        var integration = body.GetProperty("integration");
        Assert.True(AlertIngestionKey.TryGetPrefix(key, out var prefix));
        Assert.Equal(prefix, integration.GetProperty("keyPrefix").GetString());
        Assert.Equal("service", integration.GetProperty("serviceLabel").GetString());
        Assert.Equal("/ingest/v1/alerts/alertmanager", integration.GetProperty("ingestPath").GetString());

        var list = await admin.GetStringAsync("/api/alert-integrations");
        Assert.DoesNotContain(key, list);
        Assert.Contains("Production Grafana", list);

        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var stored = await db.AlertIntegrations.SingleAsync();
        Assert.True(AlertIngestionKey.Matches(key, stored.KeyHash));
        Assert.Equal(InvestigationApiFactory.AdminA, stored.CreatedByUserId);
        Assert.Contains(await db.AuditEvents.ToListAsync(), x => x.Action == "alert_integration.create" && !x.DetailsJson.Contains(key));
    }

    [Fact]
    public async Task Names_are_unique_per_tenant_regardless_of_case_but_not_across_tenants()
    {
        using var adminA = await _factory.SignedInClientAsync(InvestigationApiFactory.AdminA);
        using var adminB = await _factory.SignedInClientAsync(InvestigationApiFactory.AdminB);
        var request = new { name = "Grafana", format = "Alertmanager", defaultSeverity = "Medium", defaultEnvironment = "Production" };

        Assert.Equal(HttpStatusCode.Created, (await adminA.PostAsJsonAsync("/api/alert-integrations", request)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await adminA.PostAsJsonAsync("/api/alert-integrations", request with { name = "GRAFANA" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await adminB.PostAsJsonAsync("/api/alert-integrations", request)).StatusCode);
    }

    [Theory]
    [InlineData("", "service")]
    [InlineData("ok", "1starts-with-digit")]
    [InlineData("ok", "has space")]
    public async Task Invalid_name_or_service_label_is_refused(string name, string serviceLabel)
    {
        using var admin = await _factory.SignedInClientAsync(InvestigationApiFactory.AdminA);

        var response = await admin.PostAsJsonAsync("/api/alert-integrations", new
        {
            name, format = "Generic", defaultSeverity = "Low", defaultEnvironment = "Staging", serviceLabel,
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Another_tenants_admin_cannot_see_or_change_an_integration()
    {
        var (integration, _) = await _factory.SeedIntegrationAsync(InvestigationApiFactory.TenantA);
        using var adminB = await _factory.SignedInClientAsync(InvestigationApiFactory.AdminB);

        Assert.Equal("[]", await adminB.GetStringAsync("/api/alert-integrations"));
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.PatchAsJsonAsync($"/api/alert-integrations/{integration.Id}", new { active = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.PostAsync($"/api/alert-integrations/{integration.Id}/rotate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.DeleteAsync($"/api/alert-integrations/{integration.Id}")).StatusCode);

        await using var db = _factory.NewContext(InvestigationApiFactory.TenantA);
        var stored = await db.AlertIntegrations.SingleAsync();
        Assert.True(stored.Active);
        Assert.Equal(integration.KeyPrefix, stored.KeyPrefix);
    }

    [Fact]
    public async Task Patch_changes_defaults_and_a_revoked_integration_cannot_be_reactivated_or_rotated()
    {
        var (integration, _) = await _factory.SeedIntegrationAsync();
        using var admin = await _factory.SignedInClientAsync(InvestigationApiFactory.AdminA);

        var patched = await admin.PatchAsJsonAsync($"/api/alert-integrations/{integration.Id}",
            new { defaultSeverity = "Critical", serviceLabel = "app", active = false });
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        var body = await patched.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Critical", body.GetProperty("defaultSeverity").GetString());
        Assert.Equal("app", body.GetProperty("serviceLabel").GetString());
        Assert.False(body.GetProperty("active").GetBoolean());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/alert-integrations/{integration.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/alert-integrations/{integration.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PatchAsJsonAsync($"/api/alert-integrations/{integration.Id}", new { active = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/alert-integrations/{integration.Id}/rotate", null)).StatusCode);
    }

    [Fact]
    public async Task Rotate_issues_a_new_key_and_the_old_one_stops_working()
    {
        var (integration, oldKey) = await _factory.SeedIntegrationAsync();
        using var admin = await _factory.SignedInClientAsync(InvestigationApiFactory.AdminA);

        var rotated = await admin.PostAsync($"/api/alert-integrations/{integration.Id}/rotate", null);

        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var newKey = (await rotated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("key").GetString()!;
        Assert.NotEqual(oldKey, newKey);
        // An empty body is refused by the parser (400) only after authentication passes, so 400 proves the key works.
        using var oldClient = _factory.IngestClient(oldKey);
        using var newClient = _factory.IngestClient(newKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await oldClient.PostRawAsync("/ingest/v1/alerts/alertmanager", "{}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await newClient.PostRawAsync("/ingest/v1/alerts/alertmanager", "{}")).StatusCode);
    }
}
