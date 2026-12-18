using System.Net.Http.Headers;
using System.Text;
using OpsPilot.Application.Alerting;
using OpsPilot.Domain.Alerting;
using OpsPilot.Domain.Incidents;
using OpsPilot.Tests.Investigations;

namespace OpsPilot.Tests.Alerting;

internal static class AlertingTestSupport
{
    /// <summary>Seeds an integration straight into the database and returns it with its plain key.</summary>
    public static async Task<(AlertIntegration Integration, string Key)> SeedIntegrationAsync(
        this InvestigationApiFactory factory,
        Guid? tenantId = null,
        AlertIntegrationFormat format = AlertIntegrationFormat.Alertmanager,
        string name = "Grafana",
        bool active = true,
        bool revoked = false)
    {
        var tenant = tenantId ?? InvestigationApiFactory.TenantA;
        var key = AlertIngestionKey.Generate();
        var integration = new AlertIntegration
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            Name = name,
            Format = format,
            KeyPrefix = key.Prefix,
            KeyHash = key.Hash,
            DefaultSeverity = IncidentSeverity.Medium,
            DefaultEnvironment = IncidentEnvironment.Production,
            ServiceLabel = AlertIntegration.DefaultServiceLabel,
            Active = active,
            CreatedByUserId = tenant == InvestigationApiFactory.TenantA ? InvestigationApiFactory.AdminA : InvestigationApiFactory.AdminB,
            CreatedAtUtc = factory.Clock.GetUtcNow(),
            RevokedAtUtc = revoked ? factory.Clock.GetUtcNow() : null,
        };
        await using var db = factory.NewContext();
        db.AlertIntegrations.Add(integration);
        await db.SaveChangesAsync();
        return (integration, key.Key);
    }

    public static HttpClient IngestClient(this InvestigationApiFactory factory, string? key)
    {
        var client = factory.CreateClient(new() { HandleCookies = false });
        if (key is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    public static Task<HttpResponseMessage> PostRawAsync(this HttpClient client, string path, string json) =>
        client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));

    /// <summary>An Alertmanager webhook body (version 4) with one group and the given alerts.</summary>
    public static string AlertmanagerPayload(string groupKey, params (string Fingerprint, string Status, string AlertName, string Severity, string Service)[] alerts)
    {
        var items = alerts.Select(a => $$"""
            {
              "status": "{{a.Status}}",
              "labels": { "alertname": "{{a.AlertName}}", "severity": "{{a.Severity}}", "service": "{{a.Service}}", "environment": "staging", "instance": "web-1:8080" },
              "annotations": { "summary": "{{a.AlertName}} on {{a.Service}}", "description": "Error rate above 5% for 5 minutes." },
              "startsAt": "2026-12-10T11:55:00Z",
              "endsAt": "{{(a.Status == "resolved" ? "2026-12-10T12:05:00Z" : "0001-01-01T00:00:00Z")}}",
              "generatorURL": "http://prometheus.local/graph?g0.expr=up",
              "fingerprint": "{{a.Fingerprint}}"
            }
            """);
        return $$"""
            {
              "receiver": "opspilot",
              "status": "{{(alerts.Any(a => a.Status == "firing") ? "firing" : "resolved")}}",
              "alerts": [{{string.Join(",", items)}}],
              "groupLabels": { "alertname": "{{alerts[0].AlertName}}" },
              "commonLabels": { "alertname": "{{alerts[0].AlertName}}" },
              "commonAnnotations": {},
              "externalURL": "http://alertmanager.local",
              "version": "4",
              "groupKey": {{System.Text.Json.JsonSerializer.Serialize(groupKey)}},
              "truncatedAlerts": 0
            }
            """;
    }
}
