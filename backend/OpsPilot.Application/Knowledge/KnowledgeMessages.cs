using System.Diagnostics;
using System.Text.Json;
using OpsPilot.Domain.Messaging;

namespace OpsPilot.Application.Knowledge;

public static class KnowledgeMessageTypes
{
    public const string IndexDocument = "Knowledge.IndexDocument";
    public const string ReindexDocument = "Knowledge.ReindexDocument";
    public const string DeleteDocumentVectors = "Knowledge.DeleteDocumentVectors";
}

public sealed record IndexDocumentPayload(Guid DocumentId, int Version);

/// <param name="VectorIds">Exact vector IDs to delete; <c>null</c> deletes the whole document.</param>
public sealed record DeleteDocumentVectorsPayload(Guid DocumentId, IReadOnlyList<string>? VectorIds);

public static class KnowledgeOutbox
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static OutboxMessage Create(Guid tenantId, string type, object payload, string correlationId)
    {
        return new OutboxMessage
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Type = type,
            PayloadJson = JsonSerializer.Serialize(payload, JsonOptions),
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
