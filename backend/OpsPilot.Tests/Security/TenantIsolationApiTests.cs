using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Remediation;
using OpsPilot.Tests.Investigations;
using OpsPilot.Tests.Remediation;

namespace OpsPilot.Tests.Security;

/// <summary>
/// HTTP-level tenant isolation gaps (Phase 6): another tenant's resource is a 404 on every id route, and lists never
/// include another tenant's rows. Investigation, task and knowledge routes are also covered by
/// <c>InvestigationApiTests.Every_public_endpoint_is_tenant_isolated</c> and <c>KnowledgeApiTests</c>; this suite adds
/// incident, action, report, audit, approval decision, user and list endpoints.
/// </summary>
public sealed class TenantIsolationApiTests : IAsyncLifetime
{
    private const string MarkerA = "TENANT-A-ONLY-MARKER";
    private const string MarkerB = "TENANT-B-OWN-MARKER";
    private static readonly Guid TenantA = InvestigationApiFactory.TenantA;
    private static readonly Guid TenantB = InvestigationApiFactory.TenantB;

    private readonly RemediationHarness _h = new();
    private Guid _incidentA;
    private Guid _approvalA;
    private Guid _actionA;
    private Guid _documentA;
    private string _hashA = string.Empty;

    public async Task InitializeAsync()
    {
        await _h.Api.SeedAsync();
        var (incident, _) = await _h.SeedInvestigatedIncidentAsync();
        _incidentA = incident;
        await using (var db = _h.Api.NewContext(TenantA))
        {
            (await db.Incidents.SingleAsync(x => x.Id == incident)).Title = $"{MarkerA} checkout failures";
            await db.SaveChangesAsync();
        }

        // A pending approval first (for the decision test), then a second incident carried through to a report.
        var engineer = await _h.ClientAsync(InvestigationApiFactory.EngineerA);
        var requested = await RemediationHarness.RequestAsync(engineer, incident, new { justification = "Customers cannot check out." });
        requested.EnsureSuccessStatusCode();
        var approval = (await requested.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("approval");
        _approvalA = approval.GetProperty("id").GetGuid();
        _hashA = approval.GetProperty("actionHash").GetString()!;

        var (done, _) = await _h.SeedInvestigatedIncidentAsync();
        (_, _, _actionA) = await _h.RequestAndApproveAsync(done);
        await _h.RunWorkerAsync(_actionA);
        _reportIncidentA = done;

        _documentA = await _h.Api.SeedKnowledgeChunkAsync(TenantA);
        await _h.Api.SeedIncidentAsync(TenantB, title: $"{MarkerB} incident");
    }

    private Guid _reportIncidentA;

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task<HttpClient> TenantBAsync(Guid userId) => await _h.ClientAsync(userId);

    private static async Task AssertNotFound(HttpResponseMessage response, string what)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{what}: expected 404, got {(int)response.StatusCode}: {body}");
        Assert.DoesNotContain(MarkerA, body);
    }

    [Fact]
    public async Task Another_tenants_incident_is_a_404_for_read_events_patch_report_audit_and_remediation()
    {
        var engineerB = await TenantBAsync(InvestigationApiFactory.EngineerB);
        var before = await ReadIncidentTitleAsync(_incidentA);

        await AssertNotFound(await engineerB.GetAsync($"/api/incidents/{_incidentA}"), "GET incident");
        await AssertNotFound(await engineerB.GetAsync($"/api/incidents/{_incidentA}/events"), "GET incident events");
        await AssertNotFound(await engineerB.GetAsync($"/api/incidents/{_reportIncidentA}/report"), "GET incident report");
        await AssertNotFound(await engineerB.GetAsync($"/api/incidents/{_reportIncidentA}/audit"), "GET incident audit");
        await AssertNotFound(await engineerB.GetAsync($"/api/incidents/{_incidentA}/remediation"), "GET remediation overview");

        // PATCH: with a stale and with a wrong precondition. The tenant check must come first either way.
        foreach (var etag in new[] { "\"x\"", "\"AAAAAAAAAAA=\"" })
        {
            using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/incidents/{_incidentA}")
            {
                Content = new StringContent("""{"title":"hijacked","status":"Resolved"}""", Encoding.UTF8, "application/json"),
            };
            patch.Headers.Add("If-Match", etag);
            await AssertNotFound(await engineerB.SendAsync(patch), $"PATCH incident (If-Match {etag})");
        }

        Assert.Equal(before, await ReadIncidentTitleAsync(_incidentA));
    }

    [Fact]
    public async Task Another_tenants_action_is_a_404_and_the_own_tenant_still_reads_it()
    {
        var viewerB = await TenantBAsync(InvestigationApiFactory.EngineerB);
        var viewerA = await _h.ClientAsync(InvestigationApiFactory.ViewerA);

        await AssertNotFound(await viewerB.GetAsync($"/api/actions/{_actionA}"), "GET action");

        var own = await viewerA.GetAsync($"/api/actions/{_actionA}");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
    }

    [Fact]
    public async Task Another_tenants_approver_cannot_read_or_decide_an_approval()
    {
        var approverB = await TenantBAsync(InvestigationApiFactory.ApproverB);

        await AssertNotFound(await approverB.GetAsync($"/api/approvals/{_approvalA}"), "GET approval");
        await AssertNotFound(await RemediationHarness.DecideAsync(approverB, _approvalA, "Approve", _hashA, "cross-tenant"), "approve");
        await AssertNotFound(await RemediationHarness.DecideAsync(approverB, _approvalA, "Reject", _hashA, "cross-tenant"), "reject");

        await using var db = _h.Api.NewContext(TenantA);
        Assert.Equal(ApprovalStatus.Pending, (await db.Approvals.SingleAsync(x => x.Id == _approvalA)).Status);
        Assert.Single(await db.AgentActions.ToListAsync()); // only the legitimately approved one from set-up
    }

    [Fact]
    public async Task Another_tenants_user_cannot_be_changed_over_http()
    {
        var adminB = await TenantBAsync(InvestigationApiFactory.AdminB);
        using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/users/{InvestigationApiFactory.EngineerA}")
        {
            Content = JsonContent.Create(new { role = "Viewer", active = false }),
        };

        await AssertNotFound(await adminB.SendAsync(patch), "PATCH user");

        await using var db = _h.Api.NewContext(TenantA);
        var user = await db.Users.SingleAsync(x => x.Id == InvestigationApiFactory.EngineerA);
        Assert.True(user.Active);
        Assert.Equal(OpsPilot.Domain.Tenancy.Role.Engineer, user.Role);
    }

    [Fact]
    public async Task Another_tenants_knowledge_document_is_a_404_and_the_start_and_cancel_routes_stay_closed()
    {
        var adminB = await TenantBAsync(InvestigationApiFactory.AdminB);

        await AssertNotFound(await adminB.GetAsync($"/api/knowledge/documents/{_documentA}"), "GET document");
        await AssertNotFound(await adminB.DeleteAsync($"/api/knowledge/documents/{_documentA}"), "DELETE document");
        await AssertNotFound(await adminB.PostAsync($"/api/knowledge/documents/{_documentA}/reindex", null), "reindex document");
        await AssertNotFound(await RemediationHarness.RequestAsync(adminB, _incidentA), "request remediation");
        await AssertNotFound(await adminB.GetAsync($"/api/incidents/{_incidentA}/investigations"), "list investigations");

        await using var db = _h.Api.NewContext(TenantA);
        Assert.Equal(KnowledgeStatusIndexed, (await db.KnowledgeDocuments.SingleAsync(x => x.Id == _documentA)).Status);
    }

    private const OpsPilot.Domain.Knowledge.KnowledgeDocumentStatus KnowledgeStatusIndexed = OpsPilot.Domain.Knowledge.KnowledgeDocumentStatus.Indexed;

    [Fact]
    public async Task List_endpoints_never_include_the_other_tenants_data()
    {
        var approverB = await TenantBAsync(InvestigationApiFactory.ApproverB);
        var adminB = await TenantBAsync(InvestigationApiFactory.AdminB);

        var incidents = await adminB.GetStringAsync("/api/incidents?pageSize=100");
        var approvals = await approverB.GetStringAsync("/api/approvals");
        var users = await adminB.GetStringAsync("/api/users");
        var dashboard = await adminB.GetStringAsync("/api/dashboard/summary");
        var documents = await adminB.GetStringAsync("/api/knowledge/documents");
        var services = await adminB.GetStringAsync("/api/services");
        var search = await adminB.PostAsJsonAsync("/api/knowledge/search", new { query = "pool utilization" });

        // Tenant B sees its own incident (so the check is not vacuous) and nothing of A.
        Assert.Contains(MarkerB, incidents);
        Assert.DoesNotContain(MarkerA, incidents);
        Assert.DoesNotContain(_incidentA.ToString(), incidents);
        Assert.Equal(0, JsonDocument.Parse(approvals).RootElement.GetProperty("items").GetArrayLength());
        Assert.DoesNotContain(_approvalA.ToString(), approvals);
        Assert.Equal(0, JsonDocument.Parse(documents).RootElement.GetProperty("totalCount").GetInt32());
        Assert.DoesNotContain(_documentA.ToString(), documents);
        Assert.DoesNotContain(MarkerA, dashboard);
        Assert.DoesNotContain(_incidentA.ToString(), dashboard);
        Assert.DoesNotContain(MarkerA, await search.Content.ReadAsStringAsync());
        Assert.DoesNotContain(_documentA.ToString(), await search.Content.ReadAsStringAsync());

        var userIds = JsonDocument.Parse(users).RootElement.GetProperty("users").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(InvestigationApiFactory.AdminB, userIds);
        Assert.All(new[] { InvestigationApiFactory.ViewerA, InvestigationApiFactory.EngineerA, InvestigationApiFactory.AdminA, InvestigationApiFactory.ApproverA }, id => Assert.DoesNotContain(id, userIds));

        var serviceIds = JsonDocument.Parse(services).RootElement.EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToList();
        await using var db = _h.Api.NewContext();
        var tenantAServices = await db.IncidentServices.IgnoreQueryFilters().Where(x => x.TenantId == TenantA).Select(x => x.Id).ToListAsync();
        Assert.Empty(serviceIds.Intersect(tenantAServices));
    }

    private async Task<string> ReadIncidentTitleAsync(Guid id)
    {
        await using var db = _h.Api.NewContext(TenantA);
        return (await db.Incidents.AsNoTracking().SingleAsync(x => x.Id == id)).Title;
    }
}
