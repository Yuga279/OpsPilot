namespace OpsPilot.Application.Knowledge;

/// <summary>Request context sent on every internal RAG call (ADR 0008, ADR 0016).</summary>
public sealed record RagRequestContext(
    Guid TenantId,
    string CorrelationId,
    string RequestId,
    string IdempotencyKey,
    string? TraceParent);

public sealed record RagIndexRequest(
    Guid DocumentId,
    int Version,
    string Title,
    string FileName,
    string ContentType,
    string Sha256,
    byte[] Content);

public sealed record RagChunk(
    string ChunkId,
    int ChunkIndex,
    string? HeadingPath,
    int? Page,
    string ContentHash,
    int TokenCount,
    string Text);

public sealed record RagIndexResult(
    Guid DocumentId,
    int Version,
    string EmbeddingIdentity,
    string IndexName,
    string Namespace,
    int ChunkCount,
    IReadOnlyList<RagChunk> Chunks);

public sealed record RagSearchRequest(string Query, int TopK, IReadOnlyList<Guid>? DocumentIds);

public sealed record RagSearchHit(
    string ChunkId,
    Guid DocumentId,
    int Version,
    int ChunkIndex,
    string? HeadingPath,
    int? Page,
    double? Score,
    string ContentHash,
    string Text);

public sealed record RagSearchResult(string EmbeddingIdentity, IReadOnlyList<RagSearchHit> Results);

/// <summary>Port for the internal RAG API; implemented in OpsPilot.Integrations.</summary>
public interface IRagClient
{
    Task<RagIndexResult> IndexAsync(RagRequestContext context, RagIndexRequest request, CancellationToken cancellationToken);
    Task<RagSearchResult> SearchAsync(RagRequestContext context, RagSearchRequest request, CancellationToken cancellationToken);
    Task DeleteVectorsAsync(RagRequestContext context, IReadOnlyList<string> vectorIds, CancellationToken cancellationToken);
}

/// <summary>A failed RAG call, classified as retryable or terminal.</summary>
public sealed class RagServiceException(
    string code,
    string message,
    bool retryable,
    int? statusCode = null,
    bool timedOut = false,
    Exception? innerException = null) : Exception(message, innerException)
{
    public string Code { get; } = code;
    public bool Retryable { get; } = retryable;
    public int? StatusCode { get; } = statusCode;
    public bool TimedOut { get; } = timedOut;
}
