using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpsPilot.Application.Knowledge;
using OpsPilot.Domain.Knowledge;
using OpsPilot.Infrastructure.Knowledge;
using OpsPilot.Infrastructure.Persistence;
using OpsPilot.Worker;
using OpsPilot.Worker.Knowledge;

namespace OpsPilot.Tests.Knowledge;

public sealed class KnowledgeWorkerHandlerTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly OutboxHandlingContext Context = new(MaxAttempts: 5);

    private readonly DbContextOptions<OpsPilotDbContext> _options =
        new DbContextOptionsBuilder<OpsPilotDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private readonly TemporaryDirectory _storage = new();
    private readonly FakeRagClient _rag = new();
    private readonly LocalDiskDocumentStore _store;
    private readonly TenantDbContextFactory _contexts;

    public KnowledgeWorkerHandlerTests()
    {
        _store = new LocalDiskDocumentStore(_storage.Path);
        _contexts = new TenantDbContextFactory(_options, TimeProvider.System);
    }

    public void Dispose() => _storage.Dispose();

    [Fact]
    public async Task Indexing_stores_the_manifest_and_marks_the_document_indexed()
    {
        var document = await SeedDocumentAsync();

        var result = await IndexHandler().HandleAsync(Message(document), Context, CancellationToken.None);

        Assert.IsType<OutboxHandlerResult.SucceededResult>(result);
        var (context, request) = Assert.Single(_rag.IndexCalls);
        Assert.Equal(Tenant, context.TenantId);
        Assert.Equal("Runbook body"u8.ToArray(), request.Content);
        Assert.Equal(document.Sha256, request.Sha256);
        await using var db = _contexts.Create(Tenant);
        var stored = await db.KnowledgeDocuments.SingleAsync();
        Assert.Equal(KnowledgeDocumentStatus.Indexed, stored.Status);
        Assert.Equal(2, stored.ChunkCount);
        Assert.Equal("test/model/8/v1", stored.EmbeddingIdentity);
        Assert.NotNull(stored.IndexedAtUtc);
        var chunks = await db.KnowledgeChunks.OrderBy(x => x.ChunkIndex).ToListAsync();
        Assert.Equal([$"{document.Id:D}:1:0", $"{document.Id:D}:1:1"], chunks.Select(x => x.Id));
        Assert.All(chunks, chunk => Assert.Equal(Tenant, chunk.TenantId));
        Assert.Contains(await db.AuditEvents.ToListAsync(), x => x.Action == "knowledge.document.indexed");
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_transient_failure_retries_and_keeps_the_document_indexing()
    {
        var document = await SeedDocumentAsync();
        _rag.IndexException = new RagServiceException("provider_rate_limited", "rate limited", retryable: true, 429);

        var result = await IndexHandler().HandleAsync(Message(document, attempts: 1), Context, CancellationToken.None);

        Assert.Equal(OutboxHandlerResult.Retry("provider_rate_limited"), result);
        Assert.Equal(KnowledgeDocumentStatus.Indexing, (await ReadAsync(document.Id)).Status);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_transient_failure_on_the_last_attempt_fails_the_document_with_its_reason()
    {
        var document = await SeedDocumentAsync();
        _rag.IndexException = new RagServiceException("provider_unavailable", "Provider down.", retryable: true, 503);

        var result = await IndexHandler().HandleAsync(Message(document, attempts: 5), Context, CancellationToken.None);

        Assert.Equal(OutboxHandlerResult.DeadLetter("provider_unavailable"), result);
        var stored = await ReadAsync(document.Id);
        Assert.Equal(KnowledgeDocumentStatus.Failed, stored.Status);
        Assert.Equal("provider_unavailable", stored.FailureCode);
        Assert.Equal("Indexing failed after 5 attempts: Provider down.", stored.FailureMessage);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_terminal_failure_fails_the_document_at_once()
    {
        var document = await SeedDocumentAsync();
        _rag.IndexException = new RagServiceException("encrypted_pdf", "Encrypted PDFs are not supported.", retryable: false, 422);

        var result = await IndexHandler().HandleAsync(Message(document, attempts: 1), Context, CancellationToken.None);

        Assert.IsType<OutboxHandlerResult.SucceededResult>(result);
        var stored = await ReadAsync(document.Id);
        Assert.Equal(KnowledgeDocumentStatus.Failed, stored.Status);
        Assert.Equal("encrypted_pdf", stored.FailureCode);
        Assert.Equal("Encrypted PDFs are not supported.", stored.FailureMessage);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task A_missing_file_fails_the_document()
    {
        var document = await SeedDocumentAsync();
        await _store.DeleteAsync(document.StorageKey, CancellationToken.None);

        await IndexHandler().HandleAsync(Message(document), Context, CancellationToken.None);

        Assert.Equal("file_missing", (await ReadAsync(document.Id)).FailureCode);
        Assert.Empty(_rag.IndexCalls);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Redelivery_after_success_does_not_index_again()
    {
        var document = await SeedDocumentAsync();
        var handler = IndexHandler();
        await handler.HandleAsync(Message(document), Context, CancellationToken.None);

        var second = await handler.HandleAsync(Message(document), Context, CancellationToken.None);

        Assert.IsType<OutboxHandlerResult.SucceededResult>(second);
        Assert.Single(_rag.IndexCalls);
    }

    [Trait("Category", "FailureInjection")]
    [Theory]
    [InlineData(KnowledgeDocumentStatus.Deleting)]
    [InlineData(KnowledgeDocumentStatus.Deleted)]
    [InlineData(KnowledgeDocumentStatus.Failed)]
    public async Task Indexing_skips_documents_that_are_no_longer_pending(KnowledgeDocumentStatus status)
    {
        var document = await SeedDocumentAsync(status);

        var result = await IndexHandler().HandleAsync(Message(document), Context, CancellationToken.None);

        Assert.IsType<OutboxHandlerResult.SucceededResult>(result);
        Assert.Empty(_rag.IndexCalls);
    }

    [Fact]
    public async Task Indexing_never_reads_another_tenants_document()
    {
        var document = await SeedDocumentAsync();
        var foreign = Message(document) with { TenantId = Guid.NewGuid() };

        var result = await IndexHandler().HandleAsync(foreign, Context, CancellationToken.None);

        Assert.IsType<OutboxHandlerResult.SucceededResult>(result);
        Assert.Empty(_rag.IndexCalls);
        Assert.Equal(KnowledgeDocumentStatus.Pending, (await ReadAsync(document.Id)).Status);
    }

    [Fact]
    public async Task Reindex_deletes_vectors_the_new_manifest_no_longer_contains()
    {
        var document = await SeedDocumentAsync();
        await IndexHandler().HandleAsync(Message(document), Context, CancellationToken.None);
        await using (var db = _contexts.Create(Tenant))
        {
            (await db.KnowledgeDocuments.SingleAsync()).Status = KnowledgeDocumentStatus.Pending;
            await db.SaveChangesAsync();
        }
        _rag.OnIndex = request => FakeRagClient.Manifest(request, 1);

        var result = await new ReindexDocumentHandler(_contexts, _store, _rag, TimeProvider.System, NullLogger<ReindexDocumentHandler>.Instance)
            .HandleAsync(Message(document, type: KnowledgeMessageTypes.ReindexDocument), Context, CancellationToken.None);

        Assert.IsType<OutboxHandlerResult.SucceededResult>(result);
        var (_, ids) = Assert.Single(_rag.DeleteCalls);
        Assert.Equal([$"{document.Id:D}:1:1"], ids);
        await using var check = _contexts.Create(Tenant);
        Assert.Equal([$"{document.Id:D}:1:0"], await check.KnowledgeChunks.Select(x => x.Id).ToListAsync());
        Assert.Equal(1, (await check.KnowledgeDocuments.SingleAsync()).ChunkCount);
    }

    [Fact]
    public async Task Delete_removes_vectors_by_exact_id_then_chunks_and_file()
    {
        var document = await SeedDocumentAsync();
        await IndexHandler().HandleAsync(Message(document), Context, CancellationToken.None);
        await SetStatusAsync(document.Id, KnowledgeDocumentStatus.Deleting);

        var result = await DeleteHandler().HandleAsync(DeleteMessage(document.Id, null), Context, CancellationToken.None);

        Assert.IsType<OutboxHandlerResult.SucceededResult>(result);
        var (context, ids) = Assert.Single(_rag.DeleteCalls);
        Assert.Equal(Tenant, context.TenantId);
        Assert.Equal([$"{document.Id:D}:1:0", $"{document.Id:D}:1:1"], ids.Order());
        await using var db = _contexts.Create(Tenant);
        Assert.Empty(await db.KnowledgeChunks.ToListAsync());
        var stored = await db.KnowledgeDocuments.SingleAsync();
        Assert.Equal(KnowledgeDocumentStatus.Deleted, stored.Status);
        Assert.False(File.Exists(Path.Combine(_storage.Path, stored.StorageKey)));
        Assert.Contains(await db.AuditEvents.ToListAsync(), x => x.Action == "knowledge.document.deleted");
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Delete_retries_transient_failures_and_records_the_final_one()
    {
        var document = await SeedDocumentAsync();
        await IndexHandler().HandleAsync(Message(document), Context, CancellationToken.None);
        await SetStatusAsync(document.Id, KnowledgeDocumentStatus.Deleting);
        _rag.DeleteException = new RagServiceException("vector_store_unavailable", "down", retryable: true, 503);

        var retry = await DeleteHandler().HandleAsync(DeleteMessage(document.Id, null, attempts: 1), Context, CancellationToken.None);
        var final = await DeleteHandler().HandleAsync(DeleteMessage(document.Id, null, attempts: 5), Context, CancellationToken.None);

        Assert.Equal(OutboxHandlerResult.Retry("vector_store_unavailable"), retry);
        Assert.Equal(OutboxHandlerResult.DeadLetter("vector_store_unavailable"), final);
        var stored = await ReadAsync(document.Id);
        Assert.Equal(KnowledgeDocumentStatus.Failed, stored.Status);
        Assert.Equal("vector_delete_failed", stored.FailureCode);
        await using var db = _contexts.Create(Tenant);
        Assert.Equal(2, await db.KnowledgeChunks.CountAsync());
    }

    [Fact]
    public async Task Orphan_cleanup_deletes_only_the_given_documents_vector_ids()
    {
        var documentId = Guid.NewGuid();
        var ids = new[] { $"{documentId:D}:1:0", $"{Guid.NewGuid():D}:1:0" };

        var result = await DeleteHandler().HandleAsync(DeleteMessage(documentId, ids), Context, CancellationToken.None);

        Assert.IsType<OutboxHandlerResult.SucceededResult>(result);
        Assert.Equal([ids[0]], Assert.Single(_rag.DeleteCalls).Ids);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task An_unexpected_exception_propagates_before_the_last_attempt_so_the_worker_retries()
    {
        var document = await SeedDocumentAsync();
        _rag.IndexException = new InvalidOperationException("boom");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            IndexHandler().HandleAsync(Message(document, attempts: 4), Context, CancellationToken.None));

        Assert.Equal(KnowledgeDocumentStatus.Indexing, (await ReadAsync(document.Id)).Status);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task An_unexpected_exception_on_the_last_attempt_fails_the_document_instead_of_leaving_it_indexing()
    {
        var document = await SeedDocumentAsync();
        _rag.IndexException = new InvalidOperationException("boom");

        var result = await IndexHandler().HandleAsync(Message(document, attempts: 5), Context, CancellationToken.None);

        Assert.Equal(OutboxHandlerResult.DeadLetter("unexpected_error"), result);
        var stored = await ReadAsync(document.Id);
        Assert.Equal(KnowledgeDocumentStatus.Failed, stored.Status);
        Assert.Equal("unexpected_error", stored.FailureCode);
    }

    [Fact]
    public async Task An_unexpected_exception_on_the_last_delete_attempt_fails_the_document_so_it_can_be_deleted_again()
    {
        var document = await SeedDocumentAsync();
        await IndexHandler().HandleAsync(Message(document), Context, CancellationToken.None);
        await SetStatusAsync(document.Id, KnowledgeDocumentStatus.Deleting);
        _rag.DeleteException = new InvalidOperationException("boom");

        var result = await DeleteHandler().HandleAsync(DeleteMessage(document.Id, null, attempts: 5), Context, CancellationToken.None);

        Assert.Equal(OutboxHandlerResult.DeadLetter("unexpected_error"), result);
        var stored = await ReadAsync(document.Id);
        Assert.Equal(KnowledgeDocumentStatus.Failed, stored.Status);
        Assert.True(stored.CanDelete);
    }

    [Trait("Category", "FailureInjection")]
    [Fact]
    public async Task Invalid_payloads_are_dead_lettered()
    {
        var message = new OutboxDispatchMessage(Guid.NewGuid(), Tenant, KnowledgeMessageTypes.IndexDocument, "not json", "c", "t", 1);

        Assert.IsType<OutboxHandlerResult.DeadLetterResult>(await IndexHandler().HandleAsync(message, Context, CancellationToken.None));
        Assert.IsType<OutboxHandlerResult.DeadLetterResult>(await DeleteHandler().HandleAsync(message, Context, CancellationToken.None));
    }

    private IndexDocumentHandler IndexHandler() =>
        new(_contexts, _store, _rag, TimeProvider.System, NullLogger<IndexDocumentHandler>.Instance);

    private DeleteDocumentVectorsHandler DeleteHandler() =>
        new(_contexts, _store, _rag, NullLogger<DeleteDocumentVectorsHandler>.Instance);

    private async Task<KnowledgeDocument> SeedDocumentAsync(KnowledgeDocumentStatus status = KnowledgeDocumentStatus.Pending)
    {
        var content = "Runbook body"u8.ToArray();
        var document = new KnowledgeDocument
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            Title = "Runbook",
            FileName = "runbook.md",
            ContentType = "text/markdown",
            SizeBytes = content.Length,
            Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content)),
            Version = 1,
            Status = status,
            UploadedByUserId = Guid.NewGuid(),
        };
        document.StorageKey = await _store.SaveAsync(Tenant, document.Id, 1, ".md", content, CancellationToken.None);
        await using var db = _contexts.Create(Tenant);
        db.KnowledgeDocuments.Add(document);
        await db.SaveChangesAsync();
        return document;
    }

    private async Task<KnowledgeDocument> ReadAsync(Guid id)
    {
        await using var db = _contexts.Create(Tenant);
        return await db.KnowledgeDocuments.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    private async Task SetStatusAsync(Guid id, KnowledgeDocumentStatus status)
    {
        await using var db = _contexts.Create(Tenant);
        (await db.KnowledgeDocuments.SingleAsync(x => x.Id == id)).Status = status;
        await db.SaveChangesAsync();
    }

    private static OutboxDispatchMessage Message(KnowledgeDocument document, int attempts = 1, string type = KnowledgeMessageTypes.IndexDocument) =>
        new(Guid.NewGuid(), Tenant, type,
            System.Text.Json.JsonSerializer.Serialize(new IndexDocumentPayload(document.Id, document.Version), KnowledgeOutbox.JsonOptions),
            "correlation", "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01", attempts);

    private static OutboxDispatchMessage DeleteMessage(Guid documentId, IReadOnlyList<string>? ids, int attempts = 1) =>
        new(Guid.NewGuid(), Tenant, KnowledgeMessageTypes.DeleteDocumentVectors,
            System.Text.Json.JsonSerializer.Serialize(new DeleteDocumentVectorsPayload(documentId, ids), KnowledgeOutbox.JsonOptions),
            "correlation", "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01", attempts);
}
