using System.Diagnostics;
using System.Text.Json;
using OpsPilot.Domain.Incidents;
using OpsPilot.Domain.Messaging;
using OpsPilot.Domain.Remediation;

namespace OpsPilot.Application.Remediation;

public static class RemediationMessageTypes
{
    public const string ExecuteAction = "Remediation.ExecuteAction";
    public const string VerifyAction = "Remediation.VerifyAction";
    public const string GenerateReport = "Report.Generate";
}

public sealed record ActionMessagePayload(Guid ActionId);

public sealed record ReportMessagePayload(Guid ReportId);

public static class RemediationOutbox
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static OutboxMessage Create(Guid tenantId, string type, object payload, string correlationId, DateTimeOffset? availableAtUtc = null) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        Type = type,
        PayloadJson = JsonSerializer.Serialize(payload, JsonOptions),
        CorrelationId = correlationId,
        TraceParent = Activity.Current?.Id ?? NewTraceParent(),
        Status = OutboxStatus.Pending,
        AvailableAtUtc = availableAtUtc ?? default,
    };

    public static T? Read<T>(string payloadJson)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(payloadJson, JsonOptions);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string NewTraceParent() =>
        $"00-{ActivityTraceId.CreateRandom().ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-01";
}

/// <summary>Incident-side effects of the remediation flow (contract section 2).</summary>
public static class RemediationLifecycle
{
    public const string SystemActor = "system:remediation";

    /// <summary>A system transition with its status-change event, or null when the incident is already there.</summary>
    public static IncidentEvent? Transition(Incident incident, IncidentStatus target, string actorId)
    {
        if (incident.Status == target)
            return null;
        var from = incident.Status;
        incident.ApplySystemTransition(target);
        return new IncidentEvent
        {
            Id = Guid.CreateVersion7(),
            TenantId = incident.TenantId,
            IncidentId = incident.Id,
            Type = IncidentEventType.StatusChanged,
            ActorId = actorId,
            FromValue = from.ToString(),
            ToValue = target.ToString(),
        };
    }

    /// <summary>Like <see cref="Transition"/>, but does nothing when the table does not allow the change.</summary>
    public static IncidentEvent? TryTransition(Incident incident, IncidentStatus target, string actorId) =>
        incident.Status != target && incident.CanSystemTransition(target) ? Transition(incident, target, actorId) : null;

    /// <summary>A field-style note on the incident timeline (for example "Remediation: plan v2 requested").</summary>
    public static IncidentEvent Note(Incident incident, string actorId, string? from, string to) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = incident.TenantId,
        IncidentId = incident.Id,
        Type = IncidentEventType.FieldChanged,
        ActorId = actorId,
        FieldName = "Remediation",
        FromValue = from,
        ToValue = to,
    };

    /// <summary>Resolves the incident after a <c>Recovered</c> verification (not a manual resolution).</summary>
    public static IncidentEvent? ResolveAfterRecovery(Incident incident, string reason, DateTimeOffset now)
    {
        var statusEvent = TryTransition(incident, IncidentStatus.Resolved, SystemActor);
        if (statusEvent is null)
            return null;
        incident.ManualResolution = false;
        incident.ResolvedAtUtc = now;
        incident.ResolutionNote = reason.Length <= 10_000 ? reason : reason[..10_000];
        return statusEvent;
    }

    /// <summary>
    /// Expires a pending approval (ADR 0025: 30 minutes after it was requested). The plan expires with it and the
    /// incident returns to Triaging when this request is what it is waiting on.
    /// </summary>
    public static IncidentEvent? Expire(Approval approval, RemediationPlan plan, Incident incident)
    {
        if (approval.Status != ApprovalStatus.Pending)
            return null;
        approval.Status = ApprovalStatus.Expired;
        if (plan.IsOpen)
            plan.Status = RemediationPlanStatus.Expired;
        return incident.Status == IncidentStatus.AwaitingApproval
            ? TryTransition(incident, IncidentStatus.Triaging, SystemActor)
            : null;
    }

    /// <summary>A new report row and its outbox message; the caller supplies the next version number.</summary>
    public static (IncidentReport Report, OutboxMessage Message) QueueReport(
        Guid tenantId, Guid incidentId, int version, ReportTrigger trigger, string correlationId)
    {
        var report = new IncidentReport
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            IncidentId = incidentId,
            Version = version,
            Status = IncidentReportStatus.Generating,
            Trigger = trigger,
        };
        return (report, RemediationOutbox.Create(tenantId, RemediationMessageTypes.GenerateReport,
            new ReportMessagePayload(report.Id), correlationId));
    }
}

/// <summary>Reads and writes the canonical parameter JSON stored on plans and actions.</summary>
public static class ActionParameters
{
    public static string ToJson(IReadOnlyDictionary<string, object> parameters) => ActionHash.Canonicalize(parameters);

    /// <summary>Parses stored parameters back to string and integer values.</summary>
    public static IReadOnlyDictionary<string, object> FromJson(string json)
    {
        var result = new SortedDictionary<string, object>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
            return result;
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            return result;
        foreach (var property in document.RootElement.EnumerateObject())
        {
            switch (property.Value.ValueKind)
            {
                case JsonValueKind.String:
                    result[property.Name] = property.Value.GetString()!;
                    break;
                case JsonValueKind.Number when property.Value.TryGetInt64(out var number):
                    result[property.Name] = number;
                    break;
            }
        }
        return result;
    }

    /// <summary>The proposal's raw parameters with nulls dropped and non-scalar values kept as text.</summary>
    public static IReadOnlyDictionary<string, object> FromProposal(IReadOnlyDictionary<string, JsonElement> parameters)
    {
        var result = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var (key, value) in parameters)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Null or JsonValueKind.Undefined:
                    break;
                case JsonValueKind.String:
                    result[key] = value.GetString()!;
                    break;
                case JsonValueKind.Number when value.TryGetInt64(out var number):
                    result[key] = number;
                    break;
                default:
                    result[key] = value.GetRawText();
                    break;
            }
        }
        return result;
    }
}
