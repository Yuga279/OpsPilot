using System.Diagnostics;
using System.Text.Json;
using OpsPilot.Domain.Messaging;

namespace OpsPilot.Application.Investigations;

public static class InvestigationMessageTypes
{
    public const string Start = "Investigation.Start";
}

public sealed record StartInvestigationPayload(Guid TaskId);

public static class InvestigationOutbox
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static OutboxMessage CreateStart(Guid tenantId, Guid taskId, string correlationId)
    {
        return new OutboxMessage
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Type = InvestigationMessageTypes.Start,
            PayloadJson = JsonSerializer.Serialize(new StartInvestigationPayload(taskId), JsonOptions),
            CorrelationId = correlationId,
            TraceParent = Activity.Current?.Id ?? CreateTraceParent(),
            Status = OutboxStatus.Pending
        };
    }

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

    private static string CreateTraceParent()
    {
        var traceId = ActivityTraceId.CreateRandom().ToHexString();
        var spanId = ActivitySpanId.CreateRandom().ToHexString();
        return $"00-{traceId}-{spanId}-01";
    }
}
