using System.Globalization;
using OpsPilot.Application.Simulation;
using OpsPilot.Domain.Investigations;
using OpsPilot.Domain.Remediation;
using OpsPilot.Domain.Simulation;

namespace OpsPilot.Application.Remediation;

public sealed record MetricSnapshot(double? ErrorRatePercent, double? P95Ms, double? PoolUtilizationPercent, string? Health)
{
    public bool IsComplete => ErrorRatePercent is not null && P95Ms is not null && PoolUtilizationPercent is not null;
}

public sealed record CriterionResult(
    string Metric,
    double? Before,
    double? After,
    double Healthy,
    double Threshold,
    bool Met,
    bool MovedHalfway);

public sealed record VerificationResult(
    VerificationOutcome Outcome,
    string Reason,
    MetricSnapshot? Baseline,
    MetricSnapshot? Post,
    MetricSnapshot Healthy,
    IReadOnlyList<CriterionResult> Criteria);

/// <summary>Collects the verification metrics from the simulator (ADR 0007, ADR 0027).</summary>
public static class RecoveryMetrics
{
    public const int WindowMinutes = 5;

    /// <summary>The healthy pre-incident levels: the scenario baseline for the service.</summary>
    public static MetricSnapshot Healthy(ScenarioDefinition scenario, string serviceKey)
    {
        var baseline = scenario.Find(serviceKey)?.Baseline
            ?? throw new ArgumentException($"Unknown service '{serviceKey}'.", nameof(serviceKey));
        return new MetricSnapshot(baseline.ErrorPercent, baseline.P95Ms, baseline.PoolPercent, nameof(ServiceHealth.Healthy));
    }

    /// <summary>Latest-minute error rate, p95 and pool utilization, plus the health status and the raw results.</summary>
    public static (MetricSnapshot Snapshot, IReadOnlyDictionary<string, object> Raw) Collect(
        SimulationEngine engine, Guid tenantId, string serviceKey, IReadOnlyDictionary<string, ServiceState> states, DateTimeOffset now)
    {
        SimulationEvidenceResult Run(EvidenceKind kind) =>
            engine.Run(new SimulationRequest(tenantId, serviceKey, kind, WindowMinutes, null), now, states);

        var error = Run(EvidenceKind.ErrorRate);
        var latency = Run(EvidenceKind.Latency);
        var pool = Run(EvidenceKind.DbPool);
        var health = Run(EvidenceKind.Health);
        var snapshot = new MetricSnapshot(
            ((ErrorRateResult)error.Result).Current,
            ((LatencyResult)latency.Result).P95,
            ((DbPoolResult)pool.Result).UtilizationPercent,
            ((HealthResult)health.Result).Status);
        var raw = new Dictionary<string, object>
        {
            ["error_rate"] = error.Summary,
            ["latency"] = latency.Summary,
            ["db_pool"] = pool.Summary,
            ["health"] = health.Summary,
        };
        return (snapshot, raw);
    }
}

/// <summary>
/// Deterministic recovery verification (ADR 0027). The model is never asked whether recovery happened.
/// </summary>
public static class RecoveryEvaluator
{
    public const double MaxErrorRatePercent = 1.0;
    public const double MaxP95Factor = 1.2;
    public const double MaxPoolUtilizationPercent = 80.0;

    public static VerificationResult Evaluate(MetricSnapshot? baseline, MetricSnapshot? post, MetricSnapshot healthy)
    {
        var healthyError = healthy.ErrorRatePercent ?? 0;
        var healthyP95 = healthy.P95Ms ?? 0;
        var healthyPool = healthy.PoolUtilizationPercent ?? 0;
        var criteria = new List<CriterionResult>
        {
            Criterion("errorRatePercent", baseline?.ErrorRatePercent, post?.ErrorRatePercent, healthyError, MaxErrorRatePercent),
            Criterion("p95Ms", baseline?.P95Ms, post?.P95Ms, healthyP95, MaxP95Factor * healthyP95),
            Criterion("poolUtilizationPercent", baseline?.PoolUtilizationPercent, post?.PoolUtilizationPercent, healthyPool, MaxPoolUtilizationPercent),
        };

        if (post is null || !post.IsComplete)
        {
            var missing = criteria.Where(c => c.After is null).Select(c => c.Metric).ToList();
            return new VerificationResult(VerificationOutcome.VerificationUnavailable,
                $"Verification unavailable: {(missing.Count == 0 ? "the post-action metrics" : string.Join(", ", missing))} could not be collected.",
                baseline, post, healthy, criteria);
        }

        if (criteria.All(c => c.Met))
            return new VerificationResult(VerificationOutcome.Recovered,
                "Recovered: " + string.Join("; ", criteria.Select(Describe)) + ".", baseline, post, healthy, criteria);

        if (criteria.Any(c => c.MovedHalfway))
            return new VerificationResult(VerificationOutcome.PartiallyRecovered,
                "Partially recovered: " + string.Join("; ", criteria.Select(Describe)) + ". At least one metric moved at least halfway back to healthy.",
                baseline, post, healthy, criteria);

        return new VerificationResult(VerificationOutcome.NotRecovered,
            "Not recovered: " + string.Join("; ", criteria.Select(Describe)) + ". No metric moved halfway back to healthy.",
            baseline, post, healthy, criteria);
    }

    private static CriterionResult Criterion(string metric, double? before, double? after, double healthy, double threshold)
    {
        var met = after is { } value && value <= threshold;
        // "At least halfway back": the remaining gap to healthy is at most half the gap before the action.
        var moved = before is { } b && after is { } a && b > healthy && (a - healthy) <= 0.5 * (b - healthy);
        return new CriterionResult(metric, before, after, healthy, threshold, met, moved);
    }

    private static string Describe(CriterionResult criterion)
    {
        var name = criterion.Metric switch
        {
            "errorRatePercent" => "error rate",
            "p95Ms" => "p95 latency",
            _ => "pool utilization",
        };
        var unit = criterion.Metric == "p95Ms" ? " ms" : "%";
        return $"{name} {Format(criterion.After)}{unit} {(criterion.Met ? "≤" : ">")} {Format(criterion.Threshold)}{unit}";
    }

    private static string Format(double? value) =>
        value is null ? "n/a" : value.Value.ToString("0.##", CultureInfo.InvariantCulture);
}
