using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using OpsPilot.Domain.Alerting;
using OpsPilot.Domain.Incidents;

namespace OpsPilot.Application.Alerting;

/// <summary>Maps alert labels and annotations onto incident fields (ADR 0035 decision 6). Pure functions.</summary>
public static class AlertIncidentMapping
{
    public const int MaxTitleLength = 200;
    public const int MaxDescriptionLength = 10_000;
    public const int MaxLabelsJsonLength = 8192;
    public const int MaxAnnotationsJsonLength = 16_384;
    private const int MaxEntries = 64;
    private const int MaxKeyLength = 100;
    private const int MaxLabelValueLength = 1000;
    private const int MaxAnnotationValueLength = 4000;

    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static IncidentSeverity Severity(IReadOnlyDictionary<string, string> labels, IncidentSeverity fallback) =>
        Label(labels, "severity")?.ToLowerInvariant() switch
        {
            "critical" => IncidentSeverity.Critical,
            "high" or "error" => IncidentSeverity.High,
            "warning" or "warn" or "medium" => IncidentSeverity.Medium,
            "info" or "information" or "low" => IncidentSeverity.Low,
            _ => fallback,
        };

    public static IncidentEnvironment Environment(IReadOnlyDictionary<string, string> labels, IncidentEnvironment fallback) =>
        (Label(labels, "environment") ?? Label(labels, "env"))?.ToLowerInvariant() switch
        {
            "prod" or "production" => IncidentEnvironment.Production,
            "staging" or "stage" => IncidentEnvironment.Staging,
            "dev" or "development" => IncidentEnvironment.Development,
            _ => fallback,
        };

    /// <summary>The service key to look up, lowercased as service keys are stored (ADR 0032 row 6).</summary>
    public static string? ServiceKey(IReadOnlyDictionary<string, string> labels, string serviceLabel) =>
        Label(labels, serviceLabel)?.ToLowerInvariant();

    public static string AlertName(ReceivedAlert alert) =>
        Cut(Label(alert.Labels, "alertname") ?? Label(alert.Annotations, "summary") ?? alert.Fingerprint, Alert.MaxAlertNameLength);

    public static string Title(ReceivedAlert alert) =>
        Cut(Label(alert.Annotations, "summary") ?? Label(alert.Labels, "alertname") ?? "Alert received", MaxTitleLength);

    /// <summary>The most severe value among the firing alerts, so one critical alert in a group is not hidden.</summary>
    public static IncidentSeverity GroupSeverity(IEnumerable<ReceivedAlert> firing, IncidentSeverity fallback) =>
        firing.Select(a => Severity(a.Labels, fallback)).DefaultIfEmpty(fallback).Min();

    public static string Description(
        ReceivedAlert alert,
        string integrationName,
        string? previousIncidentNumber,
        string? unmatchedServiceKey)
    {
        var text = new StringBuilder();
        if (previousIncidentNumber is not null)
            text.AppendLine($"Recurrence of {previousIncidentNumber}: the alert fired again after that incident was resolved.").AppendLine();
        if (Label(alert.Annotations, "description") is { } description)
            text.AppendLine(description).AppendLine();
        text.AppendLine($"Alert: {AlertName(alert)}");
        if (alert.Labels.Count > 0)
            text.AppendLine("Labels: " + string.Join(", ", alert.Labels.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}={x.Value}")));
        if (alert.GeneratorUrl is not null)
            text.AppendLine($"Source: {alert.GeneratorUrl}");
        if (unmatchedServiceKey is not null)
            text.AppendLine($"The service label '{unmatchedServiceKey}' matched no OpsPilot service.");
        text.Append($"Opened by the alert integration \"{integrationName}\".");
        return Cut(text.ToString(), MaxDescriptionLength);
    }

    public static string LabelsJson(IReadOnlyDictionary<string, string> labels) =>
        CappedJson(labels, MaxLabelValueLength, MaxLabelsJsonLength);

    public static string AnnotationsJson(IReadOnlyDictionary<string, string> annotations) =>
        CappedJson(annotations, MaxAnnotationValueLength, MaxAnnotationsJsonLength);

    /// <summary>
    /// Serializes a map in key order, cutting long keys and values and dropping entries once the size budget is
    /// spent, so a sender cannot make OpsPilot store an unbounded body (ADR 0035 decision 8).
    /// </summary>
    public static string CappedJson(IReadOnlyDictionary<string, string> map, int maxValueLength, int maxJsonLength)
    {
        var kept = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in map.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (kept.Count >= MaxEntries)
                break;
            kept[Cut(key, MaxKeyLength)] = Cut(value, maxValueLength);
            if (JsonSerializer.Serialize(kept, JsonOptions).Length > maxJsonLength)
            {
                kept.Remove(Cut(key, MaxKeyLength));
                break;
            }
        }
        return JsonSerializer.Serialize(kept, JsonOptions);
    }

    public static IReadOnlyDictionary<string, string> ReadJson(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];

    private static string? Label(IReadOnlyDictionary<string, string> map, string key) =>
        map.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    private static string Cut(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";
}
