using System.Text.Json;
using OpsPilot.Application.Alerting;
using OpsPilot.Domain.Alerting;
using OpsPilot.Domain.Incidents;

namespace OpsPilot.Tests.Alerting;

/// <summary>Payload parsing, field mapping and key handling (ADR 0035). Pure functions, no database.</summary>
public sealed class AlertPayloadTests
{
    // A Grafana 13 webhook contact point body: Alertmanager-compatible, with extra fields that are ignored.
    private const string GrafanaPayload = """
        {
          "receiver": "opspilot", "status": "firing", "orgId": 1,
          "alerts": [{
            "status": "firing",
            "labels": { "alertname": "OpsPilotRagDown", "grafana_folder": "OpsPilot", "service": "opspilot-rag", "severity": "high", "environment": "development" },
            "annotations": { "summary": "The RAG service is down" },
            "startsAt": "2026-12-18T09:00:00Z", "endsAt": "0001-01-01T00:00:00Z",
            "generatorURL": "http://localhost:3000/alerting/grafana/abc/view",
            "fingerprint": "3c1f2d7a9b8e6f50",
            "silenceURL": "http://localhost:3000/alerting/silence/new", "values": { "A": 0 }, "valueString": "[ var='A' value=0 ]"
          }],
          "groupLabels": { "alertname": "OpsPilotRagDown", "grafana_folder": "OpsPilot" },
          "commonLabels": {}, "commonAnnotations": {}, "externalURL": "http://localhost:3000/",
          "version": "1", "groupKey": "{}/{}:{alertname=\"OpsPilotRagDown\", grafana_folder=\"OpsPilot\"}",
          "truncatedAlerts": 0, "title": "[FIRING:1] OpsPilotRagDown", "state": "alerting", "message": "..."
        }
        """;

    [Fact]
    public void Grafana_payload_parses_as_one_group_with_its_alert()
    {
        var result = AlertPayloadParser.ParseAlertmanager(Json(GrafanaPayload));

        Assert.True(result.IsValid, result.Error);
        var group = Assert.Single(result.Groups);
        Assert.Equal("{}/{}:{alertname=\"OpsPilotRagDown\", grafana_folder=\"OpsPilot\"}", group.GroupKey);
        var alert = Assert.Single(group.Alerts);
        Assert.Equal("3c1f2d7a9b8e6f50", alert.Fingerprint);
        Assert.Equal(AlertStatus.Firing, alert.Status);
        Assert.Equal("opspilot-rag", alert.Labels["service"]);
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero), alert.StartsAtUtc);
        Assert.Null(alert.EndsAtUtc);
        Assert.Equal("http://localhost:3000/alerting/grafana/abc/view", alert.GeneratorUrl);
    }

    [Fact]
    public void Alertmanager_payload_with_resolved_alert_keeps_its_end_time()
    {
        var payload = AlertingTestSupport.AlertmanagerPayload("{}:{alertname=\"HighErrorRate\"}",
            ("aaa111", "resolved", "HighErrorRate", "critical", "payment-api"));

        var alert = Assert.Single(Assert.Single(AlertPayloadParser.ParseAlertmanager(Json(payload)).Groups).Alerts);

        Assert.Equal(AlertStatus.Resolved, alert.Status);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 12, 5, 0, TimeSpan.Zero), alert.EndsAtUtc);
    }

    [Theory]
    [InlineData("""[]""", "JSON object")]
    [InlineData("""{}""", "'alerts' array")]
    [InlineData("""{"alerts":[]}""", "empty")]
    [InlineData("""{"alerts":[1]}""", "JSON object")]
    [InlineData("""{"alerts":[{"status":"pending","labels":{}}]}""", "firing")]
    public void Malformed_alertmanager_payloads_are_refused(string json, string expected)
    {
        var result = AlertPayloadParser.ParseAlertmanager(Json(json));

        Assert.False(result.IsValid);
        Assert.Contains(expected, result.Error);
    }

    [Fact]
    public void More_than_the_alert_limit_is_refused()
    {
        var alerts = string.Join(",", Enumerable.Range(0, AlertPayloadParser.MaxAlertsPerRequest + 1).Select(i => "{\"status\":\"firing\",\"labels\":{\"n\":\"" + i + "\"}}"));

        var result = AlertPayloadParser.ParseAlertmanager(Json($$"""{"alerts":[{{alerts}}]}"""));

        Assert.False(result.IsValid);
        Assert.Contains("200", result.Error);
    }

    [Fact]
    public void Missing_fingerprint_is_derived_from_labels_and_unsafe_ones_are_hashed()
    {
        var derived = Assert.Single(Assert.Single(AlertPayloadParser.ParseAlertmanager(
            Json("""{"groupKey":"g","alerts":[{"status":"firing","labels":{"b":"2","a":"1"}}]}""")).Groups).Alerts);
        var again = Assert.Single(Assert.Single(AlertPayloadParser.ParseAlertmanager(
            Json("""{"groupKey":"g","alerts":[{"status":"firing","labels":{"a":"1","b":"2"}}]}""")).Groups).Alerts);
        var hashed = Assert.Single(Assert.Single(AlertPayloadParser.ParseAlertmanager(
            Json("""{"groupKey":"g","alerts":[{"status":"firing","fingerprint":"has spaces/and<html>","labels":{}}]}""")).Groups).Alerts);

        Assert.Equal(derived.Fingerprint, again.Fingerprint);
        Assert.Equal(16, derived.Fingerprint.Length);
        Assert.Equal(64, hashed.Fingerprint.Length);
        Assert.Matches("^[0-9a-f]{64}$", hashed.Fingerprint);
    }

    [Fact]
    public void Without_a_group_key_alertmanager_groups_by_group_labels_or_else_per_alert()
    {
        var byLabels = AlertPayloadParser.ParseAlertmanager(Json(
            """{"groupLabels":{"alertname":"X"},"alerts":[{"status":"firing","fingerprint":"f1"},{"status":"firing","fingerprint":"f2"}]}"""));
        var perAlert = AlertPayloadParser.ParseAlertmanager(Json(
            """{"alerts":[{"status":"firing","fingerprint":"f1"},{"status":"firing","fingerprint":"f2"}]}"""));

        Assert.Equal("labels:alertname=X", Assert.Single(byLabels.Groups).GroupKey);
        Assert.Equal(["fingerprint:f1", "fingerprint:f2"], perAlert.Groups.Select(g => g.GroupKey));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("/relative/path")]
    [InlineData("ftp://example.com/file")]
    public void Only_http_and_https_source_links_are_kept(string url)
    {
        var alert = Assert.Single(Assert.Single(AlertPayloadParser.ParseAlertmanager(
            Json($$"""{"groupKey":"g","alerts":[{"status":"firing","fingerprint":"f","generatorURL":"{{url}}"}]}""")).Groups).Alerts);

        Assert.Null(alert.GeneratorUrl);
    }

    [Fact]
    public void Generic_payload_maps_named_fields_to_labels_and_annotations()
    {
        var result = AlertPayloadParser.ParseGeneric(Json("""
            { "alerts": [ { "key": "disk-full-web-1", "status": "firing", "title": "Disk almost full on web-1",
                            "description": "92% used", "severity": "high", "environment": "production",
                            "service": "payment-api", "labels": { "host": "web-1" }, "url": "https://grafana.example/d/1" } ] }
            """), serviceLabel: "app");

        Assert.True(result.IsValid, result.Error);
        var group = Assert.Single(result.Groups);
        Assert.Equal("key:disk-full-web-1", group.GroupKey);
        var alert = Assert.Single(group.Alerts);
        Assert.Equal("disk-full-web-1", alert.Fingerprint);
        Assert.Equal("high", alert.Labels["severity"]);
        Assert.Equal("production", alert.Labels["environment"]);
        Assert.Equal("payment-api", alert.Labels["app"]);
        Assert.Equal("web-1", alert.Labels["host"]);
        Assert.Equal("Disk almost full on web-1", alert.Annotations["summary"]);
        Assert.Equal("92% used", alert.Annotations["description"]);
    }

    [Theory]
    [InlineData("""{"alerts":[{"status":"firing","title":"t"}]}""", "'key'")]
    [InlineData("""{"alerts":[{"key":"k","status":"firing"}]}""", "'title'")]
    [InlineData("""{"alerts":[{"key":"k","status":"open","title":"t"}]}""", "firing")]
    public void Malformed_generic_payloads_are_refused(string json, string expected)
    {
        var result = AlertPayloadParser.ParseGeneric(Json(json), "service");

        Assert.False(result.IsValid);
        Assert.Contains(expected, result.Error);
    }

    [Fact]
    public void Generic_resolved_alert_needs_no_title_and_a_group_key_groups_alerts()
    {
        var result = AlertPayloadParser.ParseGeneric(Json(
            """{"groupKey":"checkout","alerts":[{"key":"a","status":"resolved"},{"key":"b","status":"firing","title":"B"}]}"""), "service");

        Assert.True(result.IsValid, result.Error);
        Assert.Equal(2, Assert.Single(result.Groups).Alerts.Count);
    }

    [Theory]
    [InlineData("critical", IncidentSeverity.Critical)]
    [InlineData("CRITICAL", IncidentSeverity.Critical)]
    [InlineData("high", IncidentSeverity.High)]
    [InlineData("error", IncidentSeverity.High)]
    [InlineData("warning", IncidentSeverity.Medium)]
    [InlineData("info", IncidentSeverity.Low)]
    [InlineData("low", IncidentSeverity.Low)]
    [InlineData("page-me", IncidentSeverity.Critical)]
    [InlineData(null, IncidentSeverity.Critical)]
    public void Severity_maps_known_values_and_falls_back_otherwise(string? label, IncidentSeverity expected)
    {
        var labels = label is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["severity"] = label };

        Assert.Equal(expected, AlertIncidentMapping.Severity(labels, IncidentSeverity.Critical));
    }

    [Theory]
    [InlineData("environment", "prod", IncidentEnvironment.Production)]
    [InlineData("environment", "production", IncidentEnvironment.Production)]
    [InlineData("env", "stage", IncidentEnvironment.Staging)]
    [InlineData("env", "staging", IncidentEnvironment.Staging)]
    [InlineData("environment", "dev", IncidentEnvironment.Development)]
    [InlineData("environment", "qa", IncidentEnvironment.Staging)]
    [InlineData("region", "eu", IncidentEnvironment.Staging)]
    public void Environment_maps_known_values_and_falls_back_otherwise(string label, string value, IncidentEnvironment expected) =>
        Assert.Equal(expected, AlertIncidentMapping.Environment(new Dictionary<string, string> { [label] = value }, IncidentEnvironment.Staging));

    [Fact]
    public void Group_severity_is_the_most_severe_firing_alert()
    {
        var alerts = new[] { Alert("a", severity: "warning"), Alert("b", severity: "critical"), Alert("c", severity: "info") };

        Assert.Equal(IncidentSeverity.Critical, AlertIncidentMapping.GroupSeverity(alerts, IncidentSeverity.Low));
    }

    [Fact]
    public void Title_and_description_are_cut_to_the_incident_limits()
    {
        var alert = Alert("f", summary: new string('s', 500), description: new string('d', 20_000));

        var title = AlertIncidentMapping.Title(alert);
        var description = AlertIncidentMapping.Description(alert, "Grafana", "INC-000007", "unknown-svc");

        Assert.Equal(AlertIncidentMapping.MaxTitleLength, title.Length);
        Assert.Equal(AlertIncidentMapping.MaxDescriptionLength, description.Length);
        Assert.StartsWith("Recurrence of INC-000007", description);
        Assert.Null(Record.Exception(() => Incident.ValidateText(title, description)));
    }

    [Fact]
    public void Description_lists_labels_source_and_unmatched_service()
    {
        var description = AlertIncidentMapping.Description(Alert("f", description: "Pool exhausted"), "Grafana", null, "unknown-svc");

        Assert.Contains("Pool exhausted", description);
        Assert.Contains("Labels: alertname=HighErrorRate, service=payment-api, severity=high", description);
        Assert.Contains("Source: https://grafana.example/", description);
        Assert.Contains("'unknown-svc' matched no OpsPilot service", description);
        Assert.EndsWith("Opened by the alert integration \"Grafana\".", description);
    }

    [Fact]
    public void Stored_labels_are_capped_in_size()
    {
        var labels = Enumerable.Range(0, 500).ToDictionary(i => $"label_{i:000}", _ => new string('v', 900));

        var json = AlertIncidentMapping.LabelsJson(labels);

        Assert.True(json.Length <= AlertIncidentMapping.MaxLabelsJsonLength);
        Assert.Contains("label_000", json);
        Assert.NotEmpty(AlertIncidentMapping.ReadJson(json));
    }

    [Fact]
    public void Issued_keys_verify_and_others_do_not()
    {
        var key = AlertIngestionKey.Generate();

        Assert.True(AlertIngestionKey.TryGetPrefix(key.Key, out var prefix));
        Assert.Equal(key.Prefix, prefix);
        Assert.True(AlertIngestionKey.Matches(key.Key, key.Hash));
        Assert.False(AlertIngestionKey.Matches(key.Key + "x", key.Hash));
        Assert.False(AlertIngestionKey.Matches(AlertIngestionKey.Generate().Key, key.Hash));
        Assert.NotEqual(key.Key, AlertIngestionKey.Generate().Key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("opsk")]
    [InlineData("opsk_short_secret")]
    [InlineData("xxxx_abcdefghij_secret")]
    [InlineData("opsk_ABCDEFGHIJ_secret")]
    [InlineData("opsk_abcdefghij_")]
    public void Malformed_keys_have_no_prefix(string? presented) =>
        Assert.False(AlertIngestionKey.TryGetPrefix(presented, out _));

    private static ReceivedAlert Alert(string fingerprint, string severity = "high", string? summary = null, string? description = null)
    {
        var annotations = new Dictionary<string, string>();
        if (summary is not null) annotations["summary"] = summary;
        if (description is not null) annotations["description"] = description;
        return new ReceivedAlert(fingerprint, AlertStatus.Firing,
            new Dictionary<string, string> { ["alertname"] = "HighErrorRate", ["severity"] = severity, ["service"] = "payment-api" },
            annotations, null, null, "https://grafana.example/");
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;
}
