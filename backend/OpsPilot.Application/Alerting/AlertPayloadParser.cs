using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpsPilot.Domain.Alerting;

namespace OpsPilot.Application.Alerting;

/// <summary>
/// Turns the two accepted payload formats into <see cref="ReceivedAlertGroup"/>s (ADR 0035 decision 2):
/// the Alertmanager webhook payload, which Grafana's webhook contact point also sends, and the generic
/// OpsPilot format. Nothing here touches the database, so a malformed body is refused before any write.
/// </summary>
public static partial class AlertPayloadParser
{
    public const int MaxAlertsPerRequest = 200;
    public const int MaxBodyBytes = 1024 * 1024;

    public static AlertParseResult Parse(AlertIntegrationFormat format, JsonElement root, string serviceLabel) =>
        format switch
        {
            AlertIntegrationFormat.Alertmanager => ParseAlertmanager(root),
            AlertIntegrationFormat.Generic => ParseGeneric(root, serviceLabel),
            _ => AlertParseResult.Invalid("Unknown payload format."),
        };

    /// <summary>
    /// The Alertmanager webhook payload (<c>version</c> "4"); Grafana sends a compatible body with extra fields,
    /// which are ignored. One request carries one group.
    /// </summary>
    public static AlertParseResult ParseAlertmanager(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return AlertParseResult.Invalid("The body must be a JSON object.");
        if (!TryGetAlerts(root, out var alertsElement, out var error))
            return AlertParseResult.Invalid(error!);

        var rootStatus = GetString(root, "status");
        var alerts = new List<ReceivedAlert>();
        foreach (var item in alertsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                return AlertParseResult.Invalid("Each alert must be a JSON object.");
            var labels = ReadStringMap(item, "labels");
            if (!TryParseStatus(GetString(item, "status") ?? rootStatus, out var status))
                return AlertParseResult.Invalid("Each alert's status must be 'firing' or 'resolved'.");
            alerts.Add(new ReceivedAlert(
                NormalizeFingerprint(GetString(item, "fingerprint"), labels),
                status,
                labels,
                ReadStringMap(item, "annotations"),
                ParseTime(GetString(item, "startsAt")),
                status == AlertStatus.Resolved ? ParseTime(GetString(item, "endsAt")) : null,
                NormalizeUrl(GetString(item, "generatorURL"))));
        }

        var groupLabels = ReadStringMap(root, "groupLabels");
        var groupKey = GetString(root, "groupKey");
        if (string.IsNullOrWhiteSpace(groupKey))
        {
            // Without a group key, group by the group labels, or else treat each alert as its own group.
            if (groupLabels.Count == 0)
                return new AlertParseResult(alerts.Select(a => new ReceivedAlertGroup($"fingerprint:{a.Fingerprint}", groupLabels, [a])).ToList(), null);
            groupKey = "labels:" + CanonicalLabels(groupLabels);
        }

        return new AlertParseResult([new ReceivedAlertGroup(groupKey, groupLabels, alerts)], null);
    }

    /// <summary>
    /// The generic format: <c>{ "groupKey"?, "alerts": [ { "key", "status", "title", "description"?, "severity"?,
    /// "environment"?, "service"?, "labels"?, "startsAt"?, "url"? } ] }</c>. Without <c>groupKey</c>, each alert
    /// is its own group. The named fields become the labels and annotations the Alertmanager format would carry.
    /// </summary>
    public static AlertParseResult ParseGeneric(JsonElement root, string serviceLabel)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return AlertParseResult.Invalid("The body must be a JSON object.");
        if (!TryGetAlerts(root, out var alertsElement, out var error))
            return AlertParseResult.Invalid(error!);

        var alerts = new List<ReceivedAlert>();
        foreach (var item in alertsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                return AlertParseResult.Invalid("Each alert must be a JSON object.");
            var key = GetString(item, "key");
            if (string.IsNullOrWhiteSpace(key))
                return AlertParseResult.Invalid("Each alert needs a 'key' that identifies it across notifications.");
            if (!TryParseStatus(GetString(item, "status"), out var status))
                return AlertParseResult.Invalid("Each alert's status must be 'firing' or 'resolved'.");
            var title = GetString(item, "title");
            if (status == AlertStatus.Firing && string.IsNullOrWhiteSpace(title))
                return AlertParseResult.Invalid("A firing alert needs a 'title'.");

            var labels = new Dictionary<string, string>(ReadStringMap(item, "labels"), StringComparer.Ordinal);
            SetIfPresent(labels, "severity", GetString(item, "severity"));
            SetIfPresent(labels, "environment", GetString(item, "environment"));
            SetIfPresent(labels, serviceLabel, GetString(item, "service"));
            var annotations = new Dictionary<string, string>(StringComparer.Ordinal);
            SetIfPresent(annotations, "summary", title);
            SetIfPresent(annotations, "description", GetString(item, "description"));

            alerts.Add(new ReceivedAlert(
                NormalizeFingerprint(key, labels),
                status,
                labels,
                annotations,
                ParseTime(GetString(item, "startsAt")),
                status == AlertStatus.Resolved ? ParseTime(GetString(item, "endsAt")) : null,
                NormalizeUrl(GetString(item, "url"))));
        }

        var groupKey = GetString(root, "groupKey");
        var noLabels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(groupKey))
            return new AlertParseResult(alerts.Select(a => new ReceivedAlertGroup($"key:{a.Fingerprint}", noLabels, [a])).ToList(), null);
        return new AlertParseResult([new ReceivedAlertGroup(groupKey, noLabels, alerts)], null);
    }

    /// <summary>Lowercase hex SHA-256, used for group keys and for fingerprints that do not fit the column.</summary>
    public static string Sha256Hex(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool TryGetAlerts(JsonElement root, out JsonElement alerts, out string? error)
    {
        error = null;
        if (!root.TryGetProperty("alerts", out alerts) || alerts.ValueKind != JsonValueKind.Array)
        {
            error = "The body needs an 'alerts' array.";
            return false;
        }
        var count = alerts.GetArrayLength();
        if (count == 0)
        {
            error = "The 'alerts' array is empty.";
            return false;
        }
        if (count > MaxAlertsPerRequest)
        {
            error = $"At most {MaxAlertsPerRequest} alerts are accepted per request.";
            return false;
        }
        return true;
    }

    private static bool TryParseStatus(string? value, out AlertStatus status)
    {
        status = AlertStatus.Firing;
        switch (value?.Trim().ToLowerInvariant())
        {
            case "firing":
                return true;
            case "resolved":
                status = AlertStatus.Resolved;
                return true;
            default:
                return false;
        }
    }

    private static string NormalizeFingerprint(string? fingerprint, IReadOnlyDictionary<string, string> labels)
    {
        var value = fingerprint?.Trim();
        if (string.IsNullOrEmpty(value))
            return Sha256Hex(CanonicalLabels(labels))[..16];
        return FingerprintRegex().IsMatch(value) ? value : Sha256Hex(value);
    }

    /// <summary>Alertmanager sends the zero time for "not set".</summary>
    private static DateTimeOffset? ParseTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            || parsed.Year <= 1)
            return null;
        return parsed.ToUniversalTime();
    }

    /// <summary>Only absolute http and https links are kept; anything else could be a script URL in the UI.</summary>
    private static string? NormalizeUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > Alert.MaxGeneratorUrlLength)
            return null;
        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.ToString()
            : null;
    }

    private static string CanonicalLabels(IReadOnlyDictionary<string, string> labels) =>
        string.Join(",", labels.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}={x.Value}"));

    private static void SetIfPresent(Dictionary<string, string> map, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            map[key] = value.Trim();
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (!TryGetPropertyIgnoreCase(element, name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => null,
        };
    }

    private static Dictionary<string, string> ReadStringMap(JsonElement element, string name)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!TryGetPropertyIgnoreCase(element, name, out var value) || value.ValueKind != JsonValueKind.Object)
            return map;
        foreach (var property in value.EnumerateObject())
        {
            var text = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => property.Value.GetRawText(),
                _ => null,
            };
            if (text is not null && property.Name.Length > 0)
                map[property.Name] = text;
        }
        return map;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
            return true;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,64}$")]
    private static partial Regex FingerprintRegex();
}
