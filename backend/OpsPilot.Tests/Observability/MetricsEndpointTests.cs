using System.Net;
using OpsPilot.Tests.Remediation;

namespace OpsPilot.Tests.Observability;

/// <summary>/metrics serves the names in docs/operations/metrics.md and never simulated-system numbers (ADR 0029).</summary>
public sealed class MetricsEndpointTests
{
    [Fact]
    public async Task Metrics_endpoint_is_anonymous_and_exports_the_contract_names_after_a_remediation()
    {
        await using var h = new RemediationHarness();
        await h.Api.SeedAsync();
        var (incident, _) = await h.SeedInvestigatedIncidentAsync();
        var (_, _, action) = await h.RequestAndApproveAsync(incident);
        await h.RunWorkerAsync(action);

        using var anonymous = h.Api.CreateClient();
        var response = await anonymous.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();

        foreach (var name in new[]
        {
            "http_server_request_duration_seconds_bucket",
            "opspilot_approval_wait_seconds_bucket",
            "opspilot_remediation_actions_total",
            "opspilot_remediation_verifications_total",
        })
            Assert.Contains(name, text);
        Assert.Contains("decision=\"approved\"", text);
        Assert.Contains("outcome=\"recovered\"", text);
        Assert.Contains("http_route=", text);

        // Labels are bounded: no tenant, incident or action IDs, and no simulated service numbers as metrics.
        Assert.DoesNotContain(InvestigationsTestIds.TenantA, text);
        Assert.DoesNotContain(incident.ToString(), text);
        Assert.DoesNotContain(action.ToString(), text);
        Assert.DoesNotContain("payment_api", text);
        Assert.DoesNotContain("pool_utilization", text);
    }

    [Fact]
    public async Task Metrics_can_be_switched_off()
    {
        await using var factory = new Investigations.InvestigationApiFactory { ExtraSettings = { ["Metrics:Enabled"] = "false" } };
        using var client = factory.CreateClient();
        // No scraping endpoint is mapped, so the request falls to the authenticated fallback: nothing is served.
        var response = await client.GetAsync("/metrics");
        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("http_server_request_duration", await response.Content.ReadAsStringAsync());
    }
}

internal static class InvestigationsTestIds
{
    public static readonly string TenantA = Investigations.InvestigationApiFactory.TenantA.ToString();
}
