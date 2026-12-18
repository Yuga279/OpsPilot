using System.Diagnostics.Metrics;

namespace OpsPilot.Application.Observability;

/// <summary>
/// OpsPilot's own metrics (docs/operations/metrics.md, ADR 0029). The OpenTelemetry Prometheus exporter turns
/// <c>opspilot.approval.wait</c> with unit <c>s</c> into <c>opspilot_approval_wait_seconds</c> and counters into
/// <c>..._total</c>. Labels are short codes only; never tenant, incident, task or user IDs. Numbers of the simulated
/// system under investigation are never recorded here.
/// </summary>
public static class OpsPilotMetrics
{
    public const string MeterName = "OpsPilot";

    private static readonly Meter Meter = new(MeterName);

    // Seconds-scale buckets: investigations take tens of seconds, approvals minutes.
    private static readonly InstrumentAdvice<double> InvestigationBuckets = new()
    {
        HistogramBucketBoundaries = [1, 5, 10, 20, 30, 45, 60, 90, 120, 180, 300, 600, 900],
    };
    private static readonly InstrumentAdvice<double> ApprovalBuckets = new()
    {
        HistogramBucketBoundaries = [5, 15, 30, 60, 120, 300, 600, 900, 1200, 1800, 3600],
    };

    private static readonly Histogram<double> InvestigationDuration = Meter.CreateHistogram(
        "opspilot.investigation.duration", "s", "Time from creating an investigation task to its terminal status.", tags: null, advice: InvestigationBuckets);

    private static readonly Histogram<double> ApprovalWait = Meter.CreateHistogram(
        "opspilot.approval.wait", "s", "Time from requesting an approval to its decision or expiry.", tags: null, advice: ApprovalBuckets);

    private static readonly Counter<long> RemediationActions = Meter.CreateCounter<long>(
        "opspilot.remediation.actions", description: "Simulated remediation executions by outcome.");

    private static readonly Counter<long> RemediationVerifications = Meter.CreateCounter<long>(
        "opspilot.remediation.verifications", description: "Recovery verification outcomes.");

    private static readonly Counter<long> OutboxDeliveries = Meter.CreateCounter<long>(
        "opspilot.outbox.deliveries", description: "Outbox deliveries handled by the worker, by result.");

    private static readonly Counter<long> EvidenceRequests = Meter.CreateCounter<long>(
        "opspilot.evidence.requests", description: "Internal evidence requests from the Agent Runtime.");

    private static readonly Counter<long> AlertNotifications = Meter.CreateCounter<long>(
        "opspilot.alert.notifications", description: "Alert notifications received on /ingest, by payload format and outcome (ADR 0035).");

    private static readonly Counter<long> AlertIncidents = Meter.CreateCounter<long>(
        "opspilot.alert.incidents.created", description: "Incidents opened by alert notifications, by payload format (ADR 0035).");

    /// <summary>Outcomes: accepted, invalid, too_large, failed.</summary>
    public static void AlertNotificationHandled(string format, string outcome) =>
        AlertNotifications.Add(1, new KeyValuePair<string, object?>("format", format), new KeyValuePair<string, object?>("outcome", outcome));

    public static void AlertIncidentCreated(string format) =>
        AlertIncidents.Add(1, new KeyValuePair<string, object?>("format", format));

    public static void InvestigationFinished(string outcome, TimeSpan duration) =>
        InvestigationDuration.Record(Math.Max(0, duration.TotalSeconds), new KeyValuePair<string, object?>("outcome", outcome));

    public static void ApprovalDecided(string decision, TimeSpan wait) =>
        ApprovalWait.Record(Math.Max(0, wait.TotalSeconds), new KeyValuePair<string, object?>("decision", decision));

    public static void RemediationActionFinished(string actionType, string outcome) =>
        RemediationActions.Add(1, new KeyValuePair<string, object?>("action_type", actionType), new KeyValuePair<string, object?>("outcome", outcome));

    public static void VerificationRecorded(string outcome) =>
        RemediationVerifications.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void OutboxDelivered(string messageType, string result) =>
        OutboxDeliveries.Add(1, new KeyValuePair<string, object?>("message_type", messageType), new KeyValuePair<string, object?>("result", result));

    public static void EvidenceRequested(string operation, string outcome) =>
        EvidenceRequests.Add(1, new KeyValuePair<string, object?>("operation", operation), new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>Registers the outbox backlog gauge; <paramref name="read"/> returns cached counts per status.</summary>
    public static void ObserveOutboxBacklog(Func<IEnumerable<(string Status, long Count)>> read) =>
        Meter.CreateObservableGauge(
            "opspilot.outbox.messages",
            () => read().Select(x => new Measurement<long>(x.Count, new KeyValuePair<string, object?>("status", x.Status))),
            description: "Outbox messages by status: pending, processing, dead_lettered.");

    /// <summary>snake_case label value for an enum member, e.g. PartiallyRecovered becomes partially_recovered.</summary>
    public static string Label<T>(T value) where T : struct, Enum => System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());
}
