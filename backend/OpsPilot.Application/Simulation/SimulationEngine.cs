using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Simulation;

namespace OpsPilot.Application.Simulation;

public sealed record SimulationRequest(Guid TenantId, string ServiceKey, EvidenceKind Operation, int WindowMinutes, string? Query);

public sealed record SimulationEvidenceResult(
    EvidenceKind Kind,
    string ServiceKey,
    DateTimeOffset WindowStartUtc,
    DateTimeOffset WindowEndUtc,
    string Summary,
    object Result)
{
    public string ResultJson => JsonSerializer.Serialize(Result, SimulationEngine.ResultJsonOptions);
}

public sealed record HealthCheckEntry(string Name, string Status);
public sealed record HealthResult(string Status, int Replicas, int ReadyReplicas, string DeployedVersion, IReadOnlyList<HealthCheckEntry> Checks);
public sealed record LatencyPoint(DateTimeOffset T, int P95);
public sealed record LatencyResult(
    string Unit,
    [property: JsonPropertyName("p50")] int P50,
    [property: JsonPropertyName("p95")] int P95,
    [property: JsonPropertyName("p99")] int P99,
    IReadOnlyList<LatencyPoint> Series);
public sealed record ValuePoint(DateTimeOffset T, double Value);
public sealed record TopError(string Code, int Count);
public sealed record ErrorRateResult(string Unit, double Current, double Baseline, IReadOnlyList<ValuePoint> Series, IReadOnlyList<TopError> TopErrors);
public sealed record PoolPoint(DateTimeOffset T, double UtilizationPercent, int Waiting);
public sealed record DbPoolResult(int MaxConnections, int InUse, double UtilizationPercent, int WaitingRequests, IReadOnlyList<PoolPoint> Series);
public sealed record DeploymentResult(string Version, DateTimeOffset DeployedAtUtc, string DeployedBy, string ChangeSummary);
public sealed record DeploymentsResult(IReadOnlyList<DeploymentResult> Deployments);
public sealed record LogEntryResult(DateTimeOffset T, string Level, string Message);
public sealed record LogsResult(string? Query, int TotalMatches, IReadOnlyList<LogEntryResult> Entries);

/// <summary>
/// Pure, deterministic simulation of service telemetry (ADR 0007). Output depends only on the scenario,
/// the service state rows, the tenant, the clock value and the request; jitter comes from a stable hash.
/// </summary>
public sealed class SimulationEngine(ScenarioDefinition scenario)
{
    public const int MaxLogEntries = 50;

    public static readonly JsonSerializerOptions ResultJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public ScenarioDefinition Scenario => scenario;

    public SimulationEvidenceResult Run(SimulationRequest request, DateTimeOffset now, IReadOnlyDictionary<string, ServiceState> states)
    {
        var service = scenario.Find(request.ServiceKey)
            ?? throw new ArgumentException($"Unknown service '{request.ServiceKey}'.", nameof(request));
        if (!states.TryGetValue(service.Key, out var state))
            throw new ArgumentException($"No simulation state for '{request.ServiceKey}'.", nameof(states));

        var end = FloorToMinute(now);
        var minutes = Math.Clamp(request.WindowMinutes, 1, 240);
        var start = end.AddMinutes(-(minutes - 1));
        var points = Enumerable.Range(0, minutes).Select(i => start.AddMinutes(i)).ToList();
        var context = new Context(request.TenantId, service, state, states, now);

        return request.Operation switch
        {
            EvidenceKind.Health => Wrap(request, start, end, Health(context, end)),
            EvidenceKind.Latency => Wrap(request, start, end, Latency(context, points)),
            EvidenceKind.ErrorRate => Wrap(request, start, end, ErrorRate(context, points)),
            EvidenceKind.DbPool => Wrap(request, start, end, DbPool(context, points)),
            EvidenceKind.Deployments => Wrap(request, start, end, Deployments(context, now)),
            EvidenceKind.Logs => Wrap(request, start, end, Logs(context, points, request.Query)),
            _ => throw new ArgumentException($"Unsupported operation '{request.Operation}'.", nameof(request)),
        };
    }

    private static SimulationEvidenceResult Wrap(SimulationRequest request, DateTimeOffset start, DateTimeOffset end, (string Summary, object Result) value) =>
        new(request.Operation, request.ServiceKey, start, end, value.Summary, value.Result);

    private sealed record Context(
        Guid TenantId,
        ScenarioService Service,
        ServiceState State,
        IReadOnlyDictionary<string, ServiceState> States,
        DateTimeOffset Now);

    // ----- curves -----

    /// <summary>0 at baseline, rising linearly to 1 at the scenario start T, then staying at 1.</summary>
    private double Progress(Context context, DateTimeOffset minute)
    {
        var driverKey = context.Service.DrivenBy;
        if (driverKey is null || !context.States.TryGetValue(driverKey, out var driver))
            return 0;
        if (driver.ActiveScenario != scenario.Id || driver.ScenarioStartedAtUtc is not { } started)
            return 0;
        var rampStart = started.AddMinutes(-scenario.RampMinutesBeforeStart);
        return Math.Clamp((minute - rampStart).TotalMinutes / scenario.RampMinutesBeforeStart, 0, 1);
    }

    private static double Lerp(double from, double to, double progress) => from + ((to - from) * progress);

    private double P95(Context context, DateTimeOffset minute)
    {
        var service = context.Service;
        var value = Lerp(service.Baseline.P95Ms, service.Incident.P95Ms, Progress(context, minute));
        return value * (1 + (scenario.Jitter.LatencyFraction * Noise(context, "p95", minute)));
    }

    private double ErrorPercent(Context context, DateTimeOffset minute)
    {
        var service = context.Service;
        var value = Lerp(service.Baseline.ErrorPercent, service.Incident.ErrorPercent, Progress(context, minute));
        return Math.Max(0, value * (1 + (scenario.Jitter.ErrorFraction * Noise(context, "error", minute))));
    }

    private double PoolPercent(Context context, DateTimeOffset minute)
    {
        var service = context.Service;
        var progress = Progress(context, minute);
        if (progress >= 1 && service.Incident.PoolPercent >= 100)
            return 100;
        var value = Lerp(service.Baseline.PoolPercent, service.Incident.PoolPercent, progress);
        return Math.Clamp(value + (scenario.Jitter.PoolPoints * Noise(context, "pool", minute)), 0, 100);
    }

    private int Waiting(Context context, DateTimeOffset minute, double poolPercent)
    {
        var peak = context.Service.Incident.Waiting;
        if (peak <= 0)
            return 0;
        var saturation = Math.Clamp((poolPercent - 90) / 10, 0, 1);
        var damping = 1 - (scenario.Jitter.WaitingFraction * Math.Abs(Noise(context, "waiting", minute)));
        return (int)Math.Round(peak * saturation * damping);
    }

    // ----- operations -----

    private (string, object) Health(Context context, DateTimeOffset last)
    {
        var errorNow = ErrorPercent(context, last);
        var derived = errorNow >= 10 ? ServiceHealth.Unhealthy : errorNow >= 3 ? ServiceHealth.Degraded : ServiceHealth.Healthy;
        var status = (ServiceHealth)Math.Max((int)context.State.Health, (int)derived);
        var incidentLevel = Progress(context, last) >= 0.5;
        var checks = context.Service.HealthChecks
            .Select(check => new HealthCheckEntry(check.Name, incidentLevel ? check.Incident : check.Healthy))
            .ToList();
        var replicas = context.State.Replicas;
        var ready = status == ServiceHealth.Unhealthy ? Math.Max(0, replicas - 1) : replicas;
        var summary = $"{context.Service.Key} is {status}: {ready} of {replicas} replicas ready, version {context.State.DeployedVersion}"
            + (checks.FirstOrDefault(c => c.Status == "Unhealthy") is { } failing ? $" ({failing.Name} check Unhealthy)" : string.Empty);
        return (summary, new HealthResult(status.ToString(), replicas, ready, context.State.DeployedVersion, checks));
    }

    private (string, object) Latency(Context context, List<DateTimeOffset> points)
    {
        var series = points.Select(minute => new LatencyPoint(minute, (int)Math.Round(P95(context, minute)))).ToList();
        var p95 = series[^1].P95;
        var p50 = (int)Math.Round(p95 * scenario.LatencyRatios.P50);
        var p99 = (int)Math.Round(p95 * scenario.LatencyRatios.P99);
        var summary = $"p95 latency {p95} ms (p50 {p50} ms, p99 {p99} ms) in the last minute; baseline p95 {Format(context.Service.Baseline.P95Ms)} ms";
        return (summary, new LatencyResult("ms", p50, p95, p99, series));
    }

    private (string, object) ErrorRate(Context context, List<DateTimeOffset> points)
    {
        var series = new List<ValuePoint>(points.Count);
        var counts = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var minute in points)
        {
            var percent = ErrorPercent(context, minute);
            series.Add(new ValuePoint(minute, Math.Round(percent, 2)));
            var shares = Progress(context, minute) > 0 && context.Service.ErrorCodes.Count > 0
                ? context.Service.ErrorCodes
                : context.Service.BaselineErrorCodes;
            var errors = percent / 100 * scenario.RequestsPerMinute;
            foreach (var share in shares)
                counts[share.Code] = counts.GetValueOrDefault(share.Code) + (errors * share.Share);
        }
        var top = counts
            .Select(pair => new TopError(pair.Key, (int)Math.Round(pair.Value)))
            .Where(error => error.Count > 0)
            .OrderByDescending(error => error.Count).ThenBy(error => error.Code, StringComparer.Ordinal)
            .Take(5)
            .ToList();
        var current = series[^1].Value;
        var baseline = context.Service.Baseline.ErrorPercent;
        var summary = $"Error rate {Format(current)}% in the last minute versus a {Format(baseline)}% baseline"
            + (top.Count > 0 ? $"; top error {top[0].Code}" : string.Empty);
        return (summary, new ErrorRateResult("percent", current, baseline, series, top));
    }

    private (string, object) DbPool(Context context, List<DateTimeOffset> points)
    {
        var max = context.Service.PoolMaxConnections;
        var series = new List<PoolPoint>(points.Count);
        foreach (var minute in points)
        {
            var utilization = Math.Round(PoolPercent(context, minute), 1);
            series.Add(new PoolPoint(minute, utilization, Waiting(context, minute, utilization)));
        }
        var last = series[^1];
        var peak = series.Max(point => point.UtilizationPercent);
        var inUse = (int)Math.Round(last.UtilizationPercent / 100 * max);
        var summary = $"Pool utilization {Format(last.UtilizationPercent)}% (max {Format(peak)}%), {last.Waiting} waiting requests";
        return (summary, new DbPoolResult(max, inUse, last.UtilizationPercent, last.Waiting, series));
    }

    private (string, object) Deployments(Context context, DateTimeOffset now)
    {
        var anchor = context.States.Values.Select(s => s.ScenarioStartedAtUtc).FirstOrDefault(t => t is not null) ?? now;
        var cutoff = now.AddDays(-7);
        var list = context.Service.Deployments
            .Select(d => new DeploymentResult(d.Version, anchor.AddMinutes(-d.MinutesBeforeStart), d.DeployedBy, d.ChangeSummary))
            .ToList();
        // Phase 5 actions change the state row; show a deployment the history does not know about.
        var newest = list.OrderByDescending(d => d.DeployedAtUtc).FirstOrDefault();
        if (newest is null || newest.Version != context.State.DeployedVersion)
            list.Add(new DeploymentResult(context.State.DeployedVersion, context.State.LastDeployedAtUtc, "opspilot-action", "Deployed by an OpsPilot remediation action"));
        var recent = list.Where(d => d.DeployedAtUtc >= cutoff && d.DeployedAtUtc <= now)
            .OrderByDescending(d => d.DeployedAtUtc).ToList();
        var summary = recent.Count == 0
            ? "No deployments in the last 7 days"
            : $"{recent.Count} deployment(s) in the last 7 days; latest {recent[0].Version} at {recent[0].DeployedAtUtc:yyyy-MM-dd HH:mm}Z by {recent[0].DeployedBy}";
        return (summary, new DeploymentsResult(recent));
    }

    private (string, object) Logs(Context context, List<DateTimeOffset> points, string? query)
    {
        var all = new List<LogEntryResult>();
        var logStart = LogStart(context);
        foreach (var minute in points)
        {
            var progress = Progress(context, minute);
            var poolPercent = PoolPercent(context, minute);
            for (var index = 0; index < context.Service.Logs.Count; index++)
            {
                var template = context.Service.Logs[index];
                if (template.From == "logStart" && (logStart is null || minute < logStart.Value))
                    continue;
                var factor = template.Scale switch
                {
                    "progress" => progress,
                    "inverseProgress" => 1 - (0.7 * progress),
                    _ => 1d,
                };
                var expected = template.PerMinute * factor;
                var count = (int)Math.Floor(expected + Unit(context, $"logcount{index}", minute));
                for (var n = 0; n < count; n++)
                {
                    var key = $"log{index}.{n}";
                    var second = (int)(Unit(context, key + "s", minute) * 60);
                    var at = minute.AddSeconds(second);
                    if (at > context.Now)
                        continue;
                    all.Add(new LogEntryResult(at, template.Level, Render(context, template.MessageTemplate, key, minute, poolPercent)));
                }
            }
        }

        var matches = string.IsNullOrEmpty(query)
            ? all
            : all.Where(entry => entry.Message.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        var entries = matches.OrderByDescending(entry => entry.T).ThenBy(entry => entry.Message, StringComparer.Ordinal)
            .Take(MaxLogEntries).ToList();
        var summary = string.IsNullOrEmpty(query)
            ? $"{matches.Count} log lines in the window; showing the newest {entries.Count}"
            : $"{matches.Count} log lines matched \"{query}\"; showing the newest {entries.Count}";
        return (summary, new LogsResult(string.IsNullOrEmpty(query) ? null : query, matches.Count, entries));
    }

    private DateTimeOffset? LogStart(Context context)
    {
        var driverKey = context.Service.DrivenBy;
        if (driverKey is null || !context.States.TryGetValue(driverKey, out var driver)
            || driver.ActiveScenario != scenario.Id || driver.ScenarioStartedAtUtc is not { } started)
            return null;
        return FloorToMinute(started).AddMinutes(-scenario.LogStartMinutesBeforeStart);
    }

    private string Render(Context context, string template, string key, DateTimeOffset minute, double poolPercent)
    {
        var id = ((long)(Unit(context, key + "id", minute) * 0xFFFFFF)).ToString("x6", CultureInfo.InvariantCulture);
        var duration = (int)Math.Round(Math.Max(5, P95(context, minute) * (0.2 + (0.8 * Unit(context, key + "ms", minute)))));
        var amount = (10 + (Unit(context, key + "amt", minute) * 190)).ToString("0.00", CultureInfo.InvariantCulture);
        var waiting = Waiting(context, minute, Math.Round(poolPercent, 1));
        return template
            .Replace("{id}", id, StringComparison.Ordinal)
            .Replace("{ms}", duration.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{amount}", amount, StringComparison.Ordinal)
            .Replace("{waiting}", waiting.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    // ----- deterministic noise -----

    private static DateTimeOffset FloorToMinute(DateTimeOffset value) =>
        new(value.UtcDateTime.Ticks - (value.UtcDateTime.Ticks % TimeSpan.TicksPerMinute), TimeSpan.Zero);

    /// <summary>Stable value in [-1, 1] from tenant, service, metric and minute.</summary>
    private static double Noise(Context context, string metric, DateTimeOffset minute) => (Unit(context, metric, minute) * 2) - 1;

    /// <summary>Stable value in [0, 1).</summary>
    private static double Unit(Context context, string metric, DateTimeOffset minute)
    {
        var minuteIndex = minute.UtcDateTime.Ticks / TimeSpan.TicksPerMinute;
        var hash = StableHash($"{context.TenantId:N}|{context.Service.Key}|{metric}|{minuteIndex}");
        return (hash >> 11) * (1.0 / (1UL << 53));
    }

    /// <summary>FNV-1a 64-bit with a splitmix64 finalizer. Unlike <c>string.GetHashCode</c> it is identical in every process.</summary>
    public static ulong StableHash(string value)
    {
        var hash = 14695981039346656037UL;
        foreach (var character in value)
        {
            hash ^= character;
            hash *= 1099511628211UL;
        }
        hash += 0x9E3779B97F4A7C15UL;
        hash = (hash ^ (hash >> 30)) * 0xBF58476D1CE4E5B9UL;
        hash = (hash ^ (hash >> 27)) * 0x94D049BB133111EBUL;
        return hash ^ (hash >> 31);
    }

    private static string Format(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
