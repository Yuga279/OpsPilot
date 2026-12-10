using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpsPilot.Application.Knowledge;

namespace OpsPilot.Integrations.Rag;

public sealed class RagClientOptions
{
    /// <summary>RAG API base URL, for example <c>http://127.0.0.1:8001</c>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>This caller's bearer token (ADR 0016).</summary>
    public string? Token { get; set; }

    /// <summary>The caller name sent as <c>X-Service-Name</c>: <c>dotnet-api</c> or <c>dotnet-worker</c>.</summary>
    public string ServiceName { get; set; } = string.Empty;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(BaseUrl) && !string.IsNullOrWhiteSpace(Token);
}

/// <summary>Typed client for the internal RAG API (<c>docs/api-contracts/knowledge-rag-v1.md</c>).</summary>
public sealed class RagClient(HttpClient httpClient, RagClientOptions options) : IRagClient
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public async Task<RagIndexResult> IndexAsync(RagRequestContext context, RagIndexRequest request, CancellationToken cancellationToken)
    {
        var body = new IndexBody(
            request.DocumentId.ToString("D"),
            request.Version,
            request.Title,
            request.FileName,
            request.ContentType,
            request.Sha256,
            Convert.ToBase64String(request.Content));
        var response = await SendAsync<IndexResponseBody>(HttpMethod.Post, "v1/index", context, body, cancellationToken);
        var chunks = (response.Chunks ?? [])
            .Select(chunk => new RagChunk(
                chunk.ChunkId ?? string.Empty,
                chunk.ChunkIndex,
                chunk.HeadingPath,
                chunk.Page,
                chunk.ContentHash ?? string.Empty,
                chunk.TokenCount,
                chunk.Text ?? string.Empty))
            .ToList();
        if (!Guid.TryParse(response.DocumentId, out var documentId) || documentId != request.DocumentId
            || response.Version != request.Version || string.IsNullOrWhiteSpace(response.EmbeddingIdentity)
            || chunks.Count != response.ChunkCount
            || chunks.Any(chunk => chunk.ChunkId != $"{request.DocumentId:D}:{request.Version}:{chunk.ChunkIndex}"))
        {
            throw new RagServiceException("invalid_rag_response", "The RAG API returned a manifest that does not match the request.", retryable: false);
        }
        return new RagIndexResult(
            documentId,
            response.Version,
            response.EmbeddingIdentity,
            response.IndexName ?? string.Empty,
            response.Namespace ?? string.Empty,
            response.ChunkCount,
            chunks);
    }

    public async Task<RagSearchResult> SearchAsync(RagRequestContext context, RagSearchRequest request, CancellationToken cancellationToken)
    {
        var body = new SearchBody(
            request.Query,
            request.TopK,
            request.DocumentIds is { Count: > 0 } ids ? ids.Select(id => id.ToString("D")).ToList() : null);
        var response = await SendAsync<SearchResponseBody>(HttpMethod.Post, "v1/search", context, body, cancellationToken);
        var hits = new List<RagSearchHit>();
        foreach (var result in response.Results ?? [])
        {
            if (result.ChunkId is null || !Guid.TryParse(result.DocumentId, out var documentId))
                continue;
            hits.Add(new RagSearchHit(
                result.ChunkId,
                documentId,
                result.Version,
                result.ChunkIndex,
                result.HeadingPath,
                result.Page,
                result.Score,
                result.ContentHash ?? string.Empty,
                result.Text ?? string.Empty));
        }
        return new RagSearchResult(response.EmbeddingIdentity ?? string.Empty, hits);
    }

    public async Task DeleteVectorsAsync(RagRequestContext context, IReadOnlyList<string> vectorIds, CancellationToken cancellationToken)
    {
        const int batchSize = 1000;
        for (var start = 0; start < vectorIds.Count; start += batchSize)
        {
            var batch = vectorIds.Skip(start).Take(batchSize).ToList();
            var batchContext = start == 0 ? context : context with { IdempotencyKey = $"{context.IdempotencyKey}:{start / batchSize}" };
            await SendAsync<JsonElement>(HttpMethod.Post, "v1/vectors/delete", batchContext, new DeleteBody(batch), cancellationToken);
        }
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, RagRequestContext context, object? body, CancellationToken cancellationToken)
    {
        if (!options.IsConfigured)
            throw new RagServiceException("rag_not_configured", "The RAG API URL or caller token is not configured.", retryable: true);

        using var request = new HttpRequestMessage(method, new Uri(new Uri(options.BaseUrl!.TrimEnd('/') + "/"), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
        request.Headers.Add("X-Service-Name", options.ServiceName);
        request.Headers.Add("X-Correlation-Id", context.CorrelationId);
        request.Headers.Add("X-Request-Id", context.RequestId);
        request.Headers.Add("X-Tenant-Id", context.TenantId.ToString("D"));
        request.Headers.TryAddWithoutValidation("traceparent", context.TraceParent ?? NewTraceParent());
        if (method != HttpMethod.Get)
            request.Headers.Add("Idempotency-Key", context.IdempotencyKey);
        if (body is not null)
            request.Content = JsonContent.Create(body, body.GetType(), options: Json);

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, cancellationToken);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RagServiceException("rag_timeout", "The RAG API did not respond in time.", retryable: true, timedOut: true, innerException: exception);
        }
        catch (HttpRequestException exception)
        {
            throw new RagServiceException("rag_unavailable", "The RAG API could not be reached.", retryable: true, innerException: exception);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                try
                {
                    var value = await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken);
                    return value ?? throw new RagServiceException("invalid_rag_response", "The RAG API returned an empty response.", retryable: false);
                }
                catch (JsonException exception)
                {
                    throw new RagServiceException("invalid_rag_response", "The RAG API returned invalid JSON.", retryable: false, innerException: exception);
                }
            }
            throw await ToExceptionAsync(response, cancellationToken);
        }
    }

    private static async Task<RagServiceException> ToExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        ErrorDetail? error = null;
        try
        {
            error = (await response.Content.ReadFromJsonAsync<ErrorBody>(Json, cancellationToken))?.Error;
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException)
        {
            // Not a typed RAG error (for example a proxy error page or the auth middleware's detail body).
        }
        var transientStatus = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (status >= 500 && status != 502);
        var retryable = error?.Retryable ?? transientStatus;
        var code = string.IsNullOrWhiteSpace(error?.Code) ? $"rag_http_{status}" : error!.Code!;
        var message = string.IsNullOrWhiteSpace(error?.Message) ? $"The RAG API returned HTTP {status}." : error!.Message!;
        return new RagServiceException(code, message, retryable, status);
    }

    private static string NewTraceParent() =>
        $"00-{System.Diagnostics.ActivityTraceId.CreateRandom().ToHexString()}-{System.Diagnostics.ActivitySpanId.CreateRandom().ToHexString()}-01";

    private sealed record IndexBody(string DocumentId, int Version, string Title, string FileName, string ContentType, string Sha256, string ContentBase64);
    private sealed record SearchBody(string Query, int TopK, IReadOnlyList<string>? DocumentIds);
    private sealed record DeleteBody(IReadOnlyList<string> VectorIds);

    private sealed record ChunkBody(string? ChunkId, int ChunkIndex, string? HeadingPath, int? Page, string? ContentHash, int TokenCount, string? Text);
    private sealed record IndexResponseBody(string? DocumentId, int Version, string? EmbeddingIdentity, string? IndexName, string? Namespace, int ChunkCount, List<ChunkBody>? Chunks);
    private sealed record SearchResultBody(string? ChunkId, string? DocumentId, int Version, int ChunkIndex, string? HeadingPath, int? Page, double? Score, string? ContentHash, string? Text);
    private sealed record SearchResponseBody(string? EmbeddingIdentity, List<SearchResultBody>? Results);
    private sealed record ErrorDetail(string? Code, string? Message, bool? Retryable);
    private sealed record ErrorBody(ErrorDetail? Error);
}
