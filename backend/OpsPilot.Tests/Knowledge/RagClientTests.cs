using System.Net;
using System.Text;
using System.Text.Json;
using OpsPilot.Application.Knowledge;
using OpsPilot.Integrations.Rag;

namespace OpsPilot.Tests.Knowledge;

public sealed class RagClientTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Document = Guid.Parse("0198c3a0-1111-7000-8000-000000000001");
    private static readonly RagRequestContext Context = new(Tenant, "correlation-1", "request-1", "idempotency-1",
        "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01");

    [Fact]
    public async Task Index_sends_the_contract_headers_and_snake_case_body_and_reads_the_manifest()
    {
        var handler = new StubHandler(_ => Json(200, new
        {
            document_id = Document.ToString(),
            version = 1,
            embedding_identity = "gemini/m/768/v1",
            index_name = "opspilot-m-768-v1",
            @namespace = $"tenant-{Tenant}",
            chunk_count = 1,
            chunking = new { target_tokens = 800, overlap_tokens = 100 },
            chunks = new[] { new { chunk_id = $"{Document}:1:0", chunk_index = 0, heading_path = "A > B", page = (int?)null, content_hash = "h", token_count = 3, text = "t" } }
        }));
        var client = Client(handler, "dotnet-worker", "worker-token");

        var result = await client.IndexAsync(Context,
            new RagIndexRequest(Document, 1, "Title", "a.md", "text/markdown", "abc", "hello"u8.ToArray()), CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://rag.test/v1/index", request.Uri);
        Assert.Equal("Bearer worker-token", request.Headers["Authorization"]);
        Assert.Equal("dotnet-worker", request.Headers["X-Service-Name"]);
        Assert.Equal(Tenant.ToString(), request.Headers["X-Tenant-Id"]);
        Assert.Equal("correlation-1", request.Headers["X-Correlation-Id"]);
        Assert.Equal("request-1", request.Headers["X-Request-Id"]);
        Assert.Equal("idempotency-1", request.Headers["Idempotency-Key"]);
        Assert.Equal(Context.TraceParent, request.Headers["traceparent"]);
        var body = JsonDocument.Parse(request.Body).RootElement;
        Assert.Equal(Document.ToString(), body.GetProperty("document_id").GetString());
        Assert.Equal("text/markdown", body.GetProperty("content_type").GetString());
        Assert.Equal(Convert.ToBase64String("hello"u8.ToArray()), body.GetProperty("content_base64").GetString());
        Assert.Equal("gemini/m/768/v1", result.EmbeddingIdentity);
        var chunk = Assert.Single(result.Chunks);
        Assert.Equal(($"{Document}:1:0", "A > B", (int?)null), (chunk.ChunkId, chunk.HeadingPath, chunk.Page));
    }

    [Fact]
    public async Task Index_rejects_a_manifest_that_does_not_match_the_request()
    {
        var handler = new StubHandler(_ => Json(200, new
        {
            document_id = Document.ToString(), version = 1, embedding_identity = "e", chunk_count = 1,
            chunks = new[] { new { chunk_id = $"{Guid.NewGuid()}:1:0", chunk_index = 0, content_hash = "h", token_count = 1, text = "t" } }
        }));

        var exception = await Assert.ThrowsAsync<RagServiceException>(() => Client(handler).IndexAsync(Context,
            new RagIndexRequest(Document, 1, "T", "a.md", "text/markdown", "abc", [1]), CancellationToken.None));

        Assert.Equal("invalid_rag_response", exception.Code);
        Assert.False(exception.Retryable);
    }

    [Trait("Category", "FailureInjection")]
    [Theory]
    [InlineData(422, """{"error":{"code":"encrypted_pdf","message":"Encrypted.","retryable":false}}""", "encrypted_pdf", false)]
    [InlineData(429, """{"error":{"code":"provider_rate_limited","message":"Slow down.","retryable":true}}""", "provider_rate_limited", true)]
    [InlineData(409, """{"error":{"code":"dimension_mismatch","message":"Mismatch.","retryable":false}}""", "dimension_mismatch", false)]
    [InlineData(503, "<html>proxy</html>", "rag_http_503", true)]
    [InlineData(502, "<html>bad gateway</html>", "rag_http_502", false)]
    [InlineData(401, """{"detail":"Internal service authentication required."}""", "rag_http_401", false)]
    public async Task Errors_are_classified_from_the_typed_body_or_the_status(int status, string body, string code, bool retryable)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

        var exception = await Assert.ThrowsAsync<RagServiceException>(() =>
            Client(handler).SearchAsync(Context, new RagSearchRequest("q", 5, null), CancellationToken.None));

        Assert.Equal((code, retryable, status), (exception.Code, exception.Retryable, exception.StatusCode));
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Network_failures_and_timeouts_are_retryable()
    {
        var unreachable = await Assert.ThrowsAsync<RagServiceException>(() =>
            Client(new StubHandler(_ => throw new HttpRequestException("refused"))).SearchAsync(Context, new RagSearchRequest("q", 5, null), CancellationToken.None));
        var timeout = await Assert.ThrowsAsync<RagServiceException>(() =>
            Client(new StubHandler(_ => throw new TaskCanceledException("timeout"))).SearchAsync(Context, new RagSearchRequest("q", 5, null), CancellationToken.None));

        Assert.Equal(("rag_unavailable", true, false), (unreachable.Code, unreachable.Retryable, unreachable.TimedOut));
        Assert.Equal(("rag_timeout", true, true), (timeout.Code, timeout.Retryable, timeout.TimedOut));
    }

    [Fact]
    public async Task Missing_configuration_fails_without_a_request()
    {
        var handler = new StubHandler(_ => Json(200, new { }));
        var client = new RagClient(new HttpClient(handler), new RagClientOptions { BaseUrl = "http://rag.test", ServiceName = "dotnet-api" });

        var exception = await Assert.ThrowsAsync<RagServiceException>(() =>
            client.SearchAsync(Context, new RagSearchRequest("q", 5, null), CancellationToken.None));

        Assert.Equal("rag_not_configured", exception.Code);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Search_and_delete_send_their_bodies()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/search")
            ? Json(200, new
            {
                embedding_identity = "e",
                results = new[] { new { chunk_id = $"{Document}:1:0", document_id = Document.ToString(), version = 1, chunk_index = 0, heading_path = (string?)null, page = 3, score = 0.5, content_hash = "h", text = "t" } }
            })
            : Json(200, new { @namespace = "tenant-x", requested = 1 }));
        var client = Client(handler);

        var search = await client.SearchAsync(Context, new RagSearchRequest("pool", 3, [Document]), CancellationToken.None);
        await client.DeleteVectorsAsync(Context, Enumerable.Range(0, 1500).Select(index => $"{Document}:1:{index}").ToList(), CancellationToken.None);

        var searchBody = JsonDocument.Parse(handler.Requests[0].Body).RootElement;
        Assert.Equal("pool", searchBody.GetProperty("query").GetString());
        Assert.Equal(3, searchBody.GetProperty("top_k").GetInt32());
        Assert.Equal(Document.ToString(), searchBody.GetProperty("document_ids")[0].GetString());
        Assert.Equal((3, 0.5), (search.Results[0].Page, search.Results[0].Score));
        Assert.Equal(1000, JsonDocument.Parse(handler.Requests[1].Body).RootElement.GetProperty("vector_ids").GetArrayLength());
        Assert.Equal(500, JsonDocument.Parse(handler.Requests[2].Body).RootElement.GetProperty("vector_ids").GetArrayLength());
        Assert.NotEqual(handler.Requests[1].Headers["Idempotency-Key"], handler.Requests[2].Headers["Idempotency-Key"]);
    }

    private static RagClient Client(StubHandler handler, string serviceName = "dotnet-api", string token = "api-token") =>
        new(new HttpClient(handler), new RagClientOptions { BaseUrl = "http://rag.test/", Token = token, ServiceName = serviceName });

    private static HttpResponseMessage Json(int status, object body) => new((HttpStatusCode)status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    private sealed record CapturedRequest(string Uri, Dictionary<string, string> Headers, string Body);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new CapturedRequest(request.RequestUri!.ToString(), headers, body));
            return respond(request);
        }
    }
}
