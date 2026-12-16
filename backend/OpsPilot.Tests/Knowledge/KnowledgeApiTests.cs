extern alias ApiAssembly;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpsPilot.Application.Knowledge;
using OpsPilot.Domain.Knowledge;
using OpsPilot.Domain.Messaging;
using OpsPilot.Domain.Tenancy;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Tests.Knowledge;

public sealed class KnowledgeApiFactory : WebApplicationFactory<ApiAssembly::Program>
{
    public static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid ViewerA = Guid.Parse("10000000-0000-0000-0000-000000000001");
    public static readonly Guid EngineerA = Guid.Parse("10000000-0000-0000-0000-000000000002");
    public static readonly Guid AdminA = Guid.Parse("10000000-0000-0000-0000-000000000004");
    public static readonly Guid EngineerB = Guid.Parse("20000000-0000-0000-0000-000000000001");
    public static readonly Guid AdminB = Guid.Parse("20000000-0000-0000-0000-000000000004");

    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly TemporaryDirectory _storage = new();

    public FakeRagClient Rag { get; } = new();
    public int SearchPermitsPerMinute { get; init; } = 100;
    public int UploadPermitsPerMinute { get; init; } = 100;
    public string StorageRoot => _storage.Path;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:Default", "Server=unused.invalid;Database=unused");
        builder.UseSetting("Frontend:Origin", "http://localhost:5173");
        builder.UseSetting("DevAuth:Enabled", "true");
        builder.UseSetting("DocumentStorage:Root", _storage.Path);
        builder.UseSetting("KnowledgeSearch:PermitsPerMinute", SearchPermitsPerMinute.ToString());
        builder.UseSetting("KnowledgeUpload:PermitsPerMinute", UploadPermitsPerMinute.ToString());
        builder.ConfigureTestServices(services =>
        {
            var options = new DbContextOptionsBuilder<OpsPilotDbContext>().UseInMemoryDatabase(_databaseName).Options;
            services.RemoveAll<DbContextOptions<OpsPilotDbContext>>();
            services.AddScoped(_ => options);
            services.RemoveAll<IRagClient>();
            services.AddSingleton<IRagClient>(Rag);
        });
    }

    public async Task SeedAsync()
    {
        await using var db = NewContext();
        db.Tenants.AddRange(new Tenant { Id = TenantA, Name = "A" }, new Tenant { Id = TenantB, Name = "B" });
        db.Users.AddRange(
            NewUser(ViewerA, TenantA, Role.Viewer),
            NewUser(EngineerA, TenantA, Role.Engineer),
            NewUser(AdminA, TenantA, Role.Admin),
            NewUser(EngineerB, TenantB, Role.Engineer),
            NewUser(AdminB, TenantB, Role.Admin));
        await db.SaveChangesAsync();
    }

    public OpsPilotDbContext NewContext(Guid? tenantId = null) =>
        new(new DbContextOptionsBuilder<OpsPilotDbContext>().UseInMemoryDatabase(_databaseName).Options, tenantId);

    public async Task<HttpClient> SignedInClientAsync(Guid userId)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var response = await client.PostAsJsonAsync("/api/dev/sign-in", new { userId });
        response.EnsureSuccessStatusCode();
        return client;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            _storage.Dispose();
    }

    private static User NewUser(Guid id, Guid tenantId, Role role) => new()
    {
        Id = id,
        TenantId = tenantId,
        DisplayName = $"{role} {tenantId.ToString()[..1]}",
        Email = $"{id}@example.test",
        Role = role,
        Active = true
    };
}

public sealed class KnowledgeApiTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Runbook = "# Payment API\n\n## Diagnosis\n\nCheck the pool.\n";
    private readonly KnowledgeApiFactory _factory = new();

    public Task InitializeAsync() => _factory.SeedAsync();

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Upload_commits_metadata_outbox_and_audit_together_and_stores_the_bytes()
    {
        var client = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);

        var response = await UploadAsync(client, "payment.md", Runbook, title: "Payment runbook", source: "runbooks");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal("Pending", body.GetProperty("status").GetString());
        Assert.Equal("text/markdown", body.GetProperty("contentType").GetString());
        Assert.Equal("Payment runbook", body.GetProperty("title").GetString());
        Assert.Equal(1, body.GetProperty("version").GetInt32());
        var id = body.GetProperty("id").GetGuid();
        Assert.Equal($"/api/knowledge/documents/{id}", response.Headers.Location?.ToString());

        await using var db = _factory.NewContext(KnowledgeApiFactory.TenantA);
        var document = await db.KnowledgeDocuments.SingleAsync();
        var message = await db.OutboxMessages.SingleAsync();
        var audit = await db.AuditEvents.SingleAsync(x => x.Action == "knowledge.document.upload");
        Assert.Equal(KnowledgeApiFactory.TenantA, document.TenantId);
        Assert.Equal(KnowledgeApiFactory.EngineerA, document.UploadedByUserId);
        Assert.Equal(KnowledgeMessageTypes.IndexDocument, message.Type);
        Assert.Equal(OutboxStatus.Pending, message.Status);
        Assert.Equal(new IndexDocumentPayload(id, 1), KnowledgeOutbox.Read<IndexDocumentPayload>(message.PayloadJson));
        Assert.Equal(id.ToString(), audit.ResourceId);
        Assert.Equal(message.CorrelationId, audit.CorrelationId);
        var stored = Path.Combine(_factory.StorageRoot, document.StorageKey);
        Assert.Equal(Runbook, await File.ReadAllTextAsync(stored));
        Assert.StartsWith(_factory.StorageRoot, Path.GetFullPath(stored));
    }

    [Theory]
    [InlineData("notes.html", "<p>hi</p>", HttpStatusCode.UnsupportedMediaType, "unsupported_content_type")]
    [InlineData("fake.pdf", "not a pdf", HttpStatusCode.UnsupportedMediaType, "invalid_content")]
    [InlineData("locked.pdf", "%PDF-1.4\ntrailer << /Encrypt 5 0 R >>", HttpStatusCode.UnprocessableEntity, "encrypted_pdf")]
    public async Task Upload_rejects_wrong_types_and_content(string fileName, string content, HttpStatusCode status, string code)
    {
        var client = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);

        var response = await UploadAsync(client, fileName, content);

        Assert.Equal(status, response.StatusCode);
        Assert.EndsWith(code, await ProblemTypeAsync(response));
        await using var db = _factory.NewContext(KnowledgeApiFactory.TenantA);
        Assert.Empty(await db.KnowledgeDocuments.ToListAsync());
        Assert.Empty(await db.OutboxMessages.ToListAsync());
    }

    [Fact]
    public async Task Upload_rejects_invalid_utf8_text()
    {
        var client = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);

        var response = await UploadBytesAsync(client, "bad.txt", [0xff, 0xfe, 0x41]);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.EndsWith("invalid_content", await ProblemTypeAsync(response));
    }

    [Fact]
    public async Task Upload_rejects_files_over_10_mb()
    {
        var client = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var bytes = Encoding.UTF8.GetBytes(new string('a', (int)DocumentUploadPolicy.MaxBytes + 1));

        var response = await UploadBytesAsync(client, "big.txt", bytes);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Duplicate_upload_returns_409_with_the_existing_document_id_until_it_is_deleted()
    {
        var client = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var first = await (await UploadAsync(client, "a.md", Runbook)).Content.ReadFromJsonAsync<JsonElement>(Json);

        var duplicate = await UploadAsync(client, "renamed.md", Runbook);

        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var problem = await duplicate.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal(first.GetProperty("id").GetGuid(), problem.GetProperty("existingDocumentId").GetGuid());

        // Another tenant may upload the same bytes.
        var otherTenant = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerB);
        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(otherTenant, "a.md", Runbook)).StatusCode);

        await using (var db = _factory.NewContext(KnowledgeApiFactory.TenantA))
        {
            (await db.KnowledgeDocuments.SingleAsync()).Status = KnowledgeDocumentStatus.Deleted;
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(client, "a.md", Runbook)).StatusCode);
    }

    [Fact]
    public async Task Roles_follow_the_matrix()
    {
        var viewer = await _factory.SignedInClientAsync(KnowledgeApiFactory.ViewerA);
        var engineer = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var id = await UploadIdAsync(engineer, "a.md", Runbook);

        Assert.Equal(HttpStatusCode.Forbidden, (await UploadAsync(viewer, "b.md", "# B\n\ntext")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/knowledge/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/api/knowledge/documents/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.PostAsJsonAsync("/api/knowledge/search", new { query = "pool" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await engineer.DeleteAsync($"/api/knowledge/documents/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await engineer.PostAsync($"/api/knowledge/documents/{id}/reindex", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await engineer.PostAsync("/api/knowledge/reindex", null)).StatusCode);

        var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/knowledge/documents")).StatusCode);
    }

    [Fact]
    public async Task List_detail_delete_and_reindex_are_tenant_isolated()
    {
        var engineerA = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var adminB = await _factory.SignedInClientAsync(KnowledgeApiFactory.AdminB);
        var id = await UploadIdAsync(engineerA, "a.md", Runbook);
        await SetStatusAsync(id, KnowledgeDocumentStatus.Indexed);

        var listB = await adminB.GetFromJsonAsync<JsonElement>("/api/knowledge/documents", Json);
        Assert.Equal(0, listB.GetProperty("totalCount").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.GetAsync($"/api/knowledge/documents/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.DeleteAsync($"/api/knowledge/documents/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.PostAsync($"/api/knowledge/documents/{id}/reindex", null)).StatusCode);
        var reindexAllB = await (await adminB.PostAsync("/api/knowledge/reindex", null)).Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal(0, reindexAllB.GetProperty("queued").GetInt32());

        await using var db = _factory.NewContext(KnowledgeApiFactory.TenantA);
        Assert.Equal(KnowledgeDocumentStatus.Indexed, (await db.KnowledgeDocuments.SingleAsync()).Status);
    }

    [Fact]
    public async Task List_filters_by_status_pages_and_hides_deleted_documents()
    {
        var engineer = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var ids = new List<Guid>();
        for (var index = 0; index < 3; index++)
            ids.Add(await UploadIdAsync(engineer, $"doc{index}.md", $"# Doc {index}\n\ntext {index}"));
        await SetStatusAsync(ids[0], KnowledgeDocumentStatus.Failed);
        await SetStatusAsync(ids[1], KnowledgeDocumentStatus.Deleted);

        var all = await engineer.GetFromJsonAsync<JsonElement>("/api/knowledge/documents?pageSize=1&page=2", Json);
        var failed = await engineer.GetFromJsonAsync<JsonElement>("/api/knowledge/documents?status=failed", Json);
        var badStatus = await engineer.GetAsync("/api/knowledge/documents?status=Unknown");
        var badPage = await engineer.GetAsync("/api/knowledge/documents?pageSize=101");

        Assert.Equal(2, all.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, all.GetProperty("items").GetArrayLength());
        Assert.Equal(2, all.GetProperty("page").GetInt32());
        Assert.Equal(ids[0], failed.GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.BadRequest, badStatus.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badPage.StatusCode);
    }

    [Fact]
    public async Task Admin_delete_marks_deleting_and_queues_vector_deletion()
    {
        var engineer = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var admin = await _factory.SignedInClientAsync(KnowledgeApiFactory.AdminA);
        var id = await UploadIdAsync(engineer, "a.md", Runbook);
        await SetStatusAsync(id, KnowledgeDocumentStatus.Indexed);

        var response = await admin.DeleteAsync($"/api/knowledge/documents/{id}");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Deleting", (await response.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("status").GetString());
        await using var db = _factory.NewContext(KnowledgeApiFactory.TenantA);
        var message = await db.OutboxMessages.SingleAsync(x => x.Type == KnowledgeMessageTypes.DeleteDocumentVectors);
        Assert.Equal(new DeleteDocumentVectorsPayload(id, null).DocumentId,
            KnowledgeOutbox.Read<DeleteDocumentVectorsPayload>(message.PayloadJson)!.DocumentId);
        Assert.Null(KnowledgeOutbox.Read<DeleteDocumentVectorsPayload>(message.PayloadJson)!.VectorIds);
        Assert.Contains(await db.AuditEvents.ToListAsync(), x => x.Action == "knowledge.document.delete");
    }

    [Fact]
    public async Task Reindex_is_refused_while_deleting_and_clears_the_failure()
    {
        var engineer = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var admin = await _factory.SignedInClientAsync(KnowledgeApiFactory.AdminA);
        var id = await UploadIdAsync(engineer, "a.md", Runbook);

        await SetStatusAsync(id, KnowledgeDocumentStatus.Deleting);
        var whileDeleting = await admin.PostAsync($"/api/knowledge/documents/{id}/reindex", null);
        await SetStatusAsync(id, KnowledgeDocumentStatus.Failed, "provider_unavailable");
        var afterFailure = await admin.PostAsync($"/api/knowledge/documents/{id}/reindex", null);

        Assert.Equal(HttpStatusCode.Conflict, whileDeleting.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, afterFailure.StatusCode);
        var body = await afterFailure.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal("Pending", body.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("failureCode").ValueKind);
        await using var db = _factory.NewContext(KnowledgeApiFactory.TenantA);
        Assert.Single(await db.OutboxMessages.Where(x => x.Type == KnowledgeMessageTypes.ReindexDocument).ToListAsync());
    }

    [Fact]
    public async Task A_document_stuck_in_flight_can_be_reindexed_or_deleted_by_an_admin()
    {
        var engineer = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var admin = await _factory.SignedInClientAsync(KnowledgeApiFactory.AdminA);
        var id = await UploadIdAsync(engineer, "a.md", Runbook);

        // Pending: the upload's message was lost or dead-lettered.
        var reindexPending = await admin.PostAsync($"/api/knowledge/documents/{id}/reindex", null);
        await SetStatusAsync(id, KnowledgeDocumentStatus.Indexing);
        var reindexIndexing = await admin.PostAsync($"/api/knowledge/documents/{id}/reindex", null);
        await SetStatusAsync(id, KnowledgeDocumentStatus.Indexing);
        var delete = await admin.DeleteAsync($"/api/knowledge/documents/{id}");
        // Deleting: the delete message was dead-lettered; deleting again queues another one.
        var deleteAgain = await admin.DeleteAsync($"/api/knowledge/documents/{id}");
        await SetStatusAsync(id, KnowledgeDocumentStatus.Deleted);
        var deleteDeleted = await admin.DeleteAsync($"/api/knowledge/documents/{id}");

        Assert.Equal(HttpStatusCode.Accepted, reindexPending.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, reindexIndexing.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, delete.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, deleteAgain.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, deleteDeleted.StatusCode);
        await using var db = _factory.NewContext(KnowledgeApiFactory.TenantA);
        Assert.Equal(2, await db.OutboxMessages.CountAsync(x => x.Type == KnowledgeMessageTypes.DeleteDocumentVectors));
    }

    [Fact]
    public async Task Failure_messages_are_fixed_text_chosen_by_code_never_the_stored_detail()
    {
        var engineer = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var id = await UploadIdAsync(engineer, "a.md", Runbook);
        await using (var db = _factory.NewContext())
        {
            var document = await db.KnowledgeDocuments.IgnoreQueryFilters().SingleAsync(x => x.Id == id);
            document.MarkFailed("provider_rejected", "Gemini returned HTTP 403 for key AIza-secret-detail.");
            await db.SaveChangesAsync();
        }

        var body = await engineer.GetFromJsonAsync<JsonElement>($"/api/knowledge/documents/{id}", Json);

        Assert.Equal("provider_rejected", body.GetProperty("failureCode").GetString());
        var message = body.GetProperty("failureMessage").GetString();
        Assert.Equal(KnowledgeFailureMessages.For("provider_rejected"), message);
        Assert.DoesNotContain("403", message);
        Assert.Equal(KnowledgeFailureMessages.For("some_new_code"), KnowledgeFailureMessages.For("another_code"));
    }

    [Fact]
    public async Task Uploads_are_rate_limited_per_tenant()
    {
        await using var factory = new KnowledgeApiFactory { UploadPermitsPerMinute = 1 };
        await factory.SeedAsync();
        var engineer = await factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var engineerB = await factory.SignedInClientAsync(KnowledgeApiFactory.EngineerB);

        var first = await UploadAsync(engineer, "a.md", "# A\n\ntext a");
        var second = await UploadAsync(engineer, "b.md", "# B\n\ntext b");
        var otherTenant = await UploadAsync(engineerB, "c.md", "# C\n\ntext c");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal((HttpStatusCode)429, second.StatusCode);
        Assert.Equal(HttpStatusCode.Created, otherTenant.StatusCode);
    }

    [Fact]
    public async Task An_unsafe_correlation_header_is_replaced_by_the_trace_identifier()
    {
        var engineer = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        engineer.DefaultRequestHeaders.Add("X-Correlation-Id", new string('x', 300));

        var response = await UploadAsync(engineer, "a.md", Runbook);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await using var db = _factory.NewContext(KnowledgeApiFactory.TenantA);
        var message = await db.OutboxMessages.SingleAsync(x => x.Type == KnowledgeMessageTypes.IndexDocument);
        Assert.NotEqual(new string('x', 300), message.CorrelationId);
        Assert.True(message.CorrelationId.Length <= 100);
    }

    [Fact]
    public async Task Reindex_all_queues_every_indexed_and_failed_document()
    {
        var engineer = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var admin = await _factory.SignedInClientAsync(KnowledgeApiFactory.AdminA);
        var indexed = await UploadIdAsync(engineer, "a.md", "# A\n\ntext a");
        var failed = await UploadIdAsync(engineer, "b.md", "# B\n\ntext b");
        await UploadIdAsync(engineer, "c.md", "# C\n\ntext c");
        await SetStatusAsync(indexed, KnowledgeDocumentStatus.Indexed);
        await SetStatusAsync(failed, KnowledgeDocumentStatus.Failed);

        var response = await admin.PostAsync("/api/knowledge/reindex", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(2, (await response.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("queued").GetInt32());
    }

    [Fact]
    public async Task Search_returns_only_citations_that_resolve_to_stored_chunks_of_indexed_documents()
    {
        var engineer = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var indexed = await UploadIdAsync(engineer, "a.md", Runbook);
        var deleting = await UploadIdAsync(engineer, "b.md", "# B\n\nother");
        await AddChunkAsync(KnowledgeApiFactory.TenantA, indexed, 0, "Stored passage text", KnowledgeDocumentStatus.Indexed);
        await AddChunkAsync(KnowledgeApiFactory.TenantA, deleting, 0, "Deleting passage", KnowledgeDocumentStatus.Deleting);
        _factory.Rag.OnSearch = _ => new RagSearchResult("test/model/8/v1",
        [
            Hit(indexed, 0, 0.9, "pinecone copy"),
            Hit(indexed, 7, 0.8, "unknown chunk"),
            Hit(deleting, 0, 0.7, "deleting"),
            Hit(Guid.NewGuid(), 0, 0.6, "never stored"),
        ]);

        var response = await engineer.PostAsJsonAsync("/api/knowledge/search", new { query = "  pool  ", topK = 3 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json);
        var result = Assert.Single(body.GetProperty("results").EnumerateArray());
        Assert.Equal($"{indexed:D}:1:0", result.GetProperty("chunkId").GetString());
        Assert.Equal("a", result.GetProperty("documentTitle").GetString());
        Assert.Equal("Stored passage text", result.GetProperty("text").GetString());
        Assert.Equal("Runbook > Diagnosis", result.GetProperty("headingPath").GetString());
        Assert.Equal(0.9, result.GetProperty("score").GetDouble());
        var (context, request) = Assert.Single(_factory.Rag.SearchCalls);
        Assert.Equal(KnowledgeApiFactory.TenantA, context.TenantId);
        Assert.Equal("pool", request.Query);
        Assert.Equal(3, request.TopK);
    }

    [Fact]
    public async Task Search_never_returns_another_tenants_chunk_even_if_the_rag_api_did()
    {
        var engineerA = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);
        var engineerB = await _factory.SignedInClientAsync(KnowledgeApiFactory.EngineerB);
        var documentA = await UploadIdAsync(engineerA, "a.md", Runbook);
        await AddChunkAsync(KnowledgeApiFactory.TenantA, documentA, 0, "Tenant A secret", KnowledgeDocumentStatus.Indexed);
        _factory.Rag.OnSearch = _ => new RagSearchResult("test/model/8/v1", [Hit(documentA, 0, 0.99, "leaked")]);

        var body = await (await engineerB.PostAsJsonAsync("/api/knowledge/search", new { query = "secret" }))
            .Content.ReadFromJsonAsync<JsonElement>(Json);

        Assert.Empty(body.GetProperty("results").EnumerateArray());
        Assert.Equal(KnowledgeApiFactory.TenantB, Assert.Single(_factory.Rag.SearchCalls).Context.TenantId);
    }

    [Trait("Category", "FailureInjection")]
    [Theory]
    [InlineData(true, false, HttpStatusCode.GatewayTimeout)]
    [InlineData(false, true, HttpStatusCode.ServiceUnavailable)]
    [InlineData(false, false, HttpStatusCode.ServiceUnavailable)]
    public async Task Search_maps_rag_failures(bool timedOut, bool retryable, HttpStatusCode expected)
    {
        var viewer = await _factory.SignedInClientAsync(KnowledgeApiFactory.ViewerA);
        _factory.Rag.SearchException = new RagServiceException("x", "failed", retryable, 503, timedOut);

        var response = await viewer.PostAsJsonAsync("/api/knowledge/search", new { query = "pool" });

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Search_validates_the_query(string query)
    {
        var viewer = await _factory.SignedInClientAsync(KnowledgeApiFactory.ViewerA);

        var blank = await viewer.PostAsJsonAsync("/api/knowledge/search", new { query });
        var tooMany = await viewer.PostAsJsonAsync("/api/knowledge/search", new { query = "x", topK = 21 });

        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.Empty(_factory.Rag.SearchCalls);
    }

    [Fact]
    public async Task Search_is_rate_limited_per_user()
    {
        await using var factory = new KnowledgeApiFactory { SearchPermitsPerMinute = 2 };
        await factory.SeedAsync();
        var viewer = await factory.SignedInClientAsync(KnowledgeApiFactory.ViewerA);
        var engineer = await factory.SignedInClientAsync(KnowledgeApiFactory.EngineerA);

        var statuses = new List<HttpStatusCode>();
        for (var attempt = 0; attempt < 3; attempt++)
            statuses.Add((await viewer.PostAsJsonAsync("/api/knowledge/search", new { query = "pool" })).StatusCode);
        var otherUser = await engineer.PostAsJsonAsync("/api/knowledge/search", new { query = "pool" });

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests], statuses);
        Assert.Equal(HttpStatusCode.OK, otherUser.StatusCode);
    }

    private static RagSearchHit Hit(Guid documentId, int chunkIndex, double score, string text) =>
        new($"{documentId:D}:1:{chunkIndex}", documentId, 1, chunkIndex, "from rag", null, score, "hash", text);

    private async Task AddChunkAsync(Guid tenantId, Guid documentId, int chunkIndex, string text, KnowledgeDocumentStatus status)
    {
        await using var db = _factory.NewContext(tenantId);
        var document = await db.KnowledgeDocuments.SingleAsync(x => x.Id == documentId);
        document.Status = status;
        db.KnowledgeChunks.Add(new KnowledgeChunk
        {
            Id = KnowledgeChunk.VectorId(documentId, 1, chunkIndex),
            TenantId = tenantId,
            DocumentId = documentId,
            Version = 1,
            ChunkIndex = chunkIndex,
            HeadingPath = "Runbook > Diagnosis",
            ContentHash = new string('a', 64),
            Text = text,
            EmbeddingIdentity = "test/model/8/v1"
        });
        await db.SaveChangesAsync();
    }

    private async Task SetStatusAsync(Guid id, KnowledgeDocumentStatus status, string? failureCode = null)
    {
        await using var db = _factory.NewContext();
        var document = await db.KnowledgeDocuments.IgnoreQueryFilters().SingleAsync(x => x.Id == id);
        document.Status = status;
        document.FailureCode = failureCode;
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> UploadIdAsync(HttpClient client, string fileName, string content)
    {
        var response = await UploadAsync(client, fileName, content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("id").GetGuid();
    }

    private static Task<HttpResponseMessage> UploadAsync(HttpClient client, string fileName, string content, string? title = null, string? source = null) =>
        UploadBytesAsync(client, fileName, Encoding.UTF8.GetBytes(content), title, source);

    private static async Task<HttpResponseMessage> UploadBytesAsync(HttpClient client, string fileName, byte[] content, string? title = null, string? source = null)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", fileName);
        if (title is not null)
            form.Add(new StringContent(title), "title");
        if (source is not null)
            form.Add(new StringContent(source), "source");
        return await client.PostAsync("/api/knowledge/documents", form);
    }

    private static async Task<string> ProblemTypeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("type").GetString() ?? string.Empty;
}
