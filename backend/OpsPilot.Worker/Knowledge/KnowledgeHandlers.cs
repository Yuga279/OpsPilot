using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using OpsPilot.Application.Knowledge;
using OpsPilot.Domain.Audit;
using OpsPilot.Domain.Knowledge;
using OpsPilot.Infrastructure.Persistence;

namespace OpsPilot.Worker.Knowledge;

/// <summary>Creates a context scoped to one message's tenant, so query filters stay on.</summary>
public interface ITenantDbContextFactory
{
    OpsPilotDbContext Create(Guid tenantId);
}

public sealed class TenantDbContextFactory(DbContextOptions<OpsPilotDbContext> options, TimeProvider timeProvider) : ITenantDbContextFactory
{
    public OpsPilotDbContext Create(Guid tenantId) => new(options, tenantId, timeProvider);
}

/// <summary>
/// <c>Knowledge.IndexDocument</c> and <c>Knowledge.ReindexDocument</c>: send the stored bytes to the
/// RAG API, store the chunk manifest, and set the status (ADR 0018).
/// </summary>
public abstract class IndexDocumentHandlerBase(
    ITenantDbContextFactory contextFactory,
    IDocumentStore documentStore,
    IRagClient ragClient,
    TimeProvider timeProvider,
    ILogger logger) : IOutboxMessageHandler
{
    private const string ServiceActor = "dotnet-worker";

    public abstract string MessageType { get; }

    public async Task<OutboxHandlerResult> HandleAsync(OutboxDispatchMessage message, OutboxHandlingContext context, CancellationToken cancellationToken)
    {
        var payload = KnowledgeOutbox.Read<IndexDocumentPayload>(message.Payload);
        if (payload is null || payload.DocumentId == Guid.Empty || payload.Version < 1)
            return OutboxHandlerResult.DeadLetter("Invalid indexing payload");

        try
        {
            return await HandleCoreAsync(payload, message, context, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && context.IsFinalAttempt(message))
        {
            // Without this the message is dead-lettered and the document stays Pending or Indexing.
            logger.LogError(exception, "Indexing document {DocumentId} failed unexpectedly on the final attempt.", payload.DocumentId);
            return await KnowledgeFailures.FailUnexpectedAsync(contextFactory, message, payload.DocumentId,
                document => document.Version == payload.Version
                    && document.Status is KnowledgeDocumentStatus.Pending or KnowledgeDocumentStatus.Indexing,
                logger, cancellationToken);
        }
    }

    private async Task<OutboxHandlerResult> HandleCoreAsync(
        IndexDocumentPayload payload,
        OutboxDispatchMessage message,
        OutboxHandlingContext context,
        CancellationToken cancellationToken)
    {
        await using var db = contextFactory.Create(message.TenantId);
        var document = await db.KnowledgeDocuments.SingleOrDefaultAsync(x => x.Id == payload.DocumentId, cancellationToken);
        if (document is null || document.Version != payload.Version
            || document.Status is not (KnowledgeDocumentStatus.Pending or KnowledgeDocumentStatus.Indexing))
        {
            // Deleted, replaced, already indexed by an earlier delivery, or failed terminally.
            logger.LogInformation("Skipping {Type} for document {DocumentId}: nothing to index.", MessageType, payload.DocumentId);
            return OutboxHandlerResult.Succeeded;
        }

        if (document.Status != KnowledgeDocumentStatus.Indexing)
        {
            document.Status = KnowledgeDocumentStatus.Indexing;
            if (!await TrySaveAsync(db, cancellationToken))
                return OutboxHandlerResult.Retry("Document changed concurrently");
        }

        byte[] content;
        try
        {
            content = await documentStore.ReadAsync(document.StorageKey, cancellationToken);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return await FailAsync(db, document, message, "file_missing", "The stored document file is missing.", cancellationToken);
        }

        var ragContext = new RagRequestContext(message.TenantId, message.CorrelationId, message.Id.ToString(),
            message.Id.ToString(), Activity.Current?.Id ?? message.TraceParent);
        RagIndexResult result;
        try
        {
            result = await ragClient.IndexAsync(ragContext,
                new RagIndexRequest(document.Id, document.Version, document.Title, document.FileName,
                    document.ContentType, document.Sha256, content),
                cancellationToken);
        }
        catch (RagServiceException exception)
        {
            return await HandleRagFailureAsync(db, document, message, context, exception, cancellationToken);
        }

        var newIds = result.Chunks.Select(chunk => chunk.ChunkId).ToHashSet(StringComparer.Ordinal);
        var existing = await db.KnowledgeChunks.Where(chunk => chunk.DocumentId == document.Id).ToListAsync(cancellationToken);
        var stale = existing.Where(chunk => !newIds.Contains(chunk.Id)).Select(chunk => chunk.Id).ToList();
        if (stale.Count > 0)
        {
            try
            {
                await ragClient.DeleteVectorsAsync(ragContext with { IdempotencyKey = $"{message.Id}:stale" }, stale, cancellationToken);
            }
            catch (RagServiceException exception)
            {
                return await HandleRagFailureAsync(db, document, message, context, exception, cancellationToken);
            }
        }

        db.KnowledgeChunks.RemoveRange(existing);
        db.KnowledgeChunks.AddRange(result.Chunks.Select(chunk => new KnowledgeChunk
        {
            Id = chunk.ChunkId,
            TenantId = message.TenantId,
            DocumentId = document.Id,
            Version = document.Version,
            ChunkIndex = chunk.ChunkIndex,
            HeadingPath = chunk.HeadingPath is { Length: > 1000 } heading ? heading[..1000] : chunk.HeadingPath,
            Page = chunk.Page,
            ContentHash = chunk.ContentHash,
            Text = chunk.Text,
            EmbeddingIdentity = result.EmbeddingIdentity,
        }));
        document.MarkIndexed(result.ChunkCount, result.EmbeddingIdentity, timeProvider.GetUtcNow());
        new AuditWriter(db).Write(message.TenantId, AuditActorType.Service, ServiceActor, "knowledge.document.indexed",
            "KnowledgeDocument", document.Id.ToString(), message.CorrelationId,
            new { document.Version, result.ChunkCount, result.EmbeddingIdentity, result.IndexName });

        if (await TrySaveAsync(db, cancellationToken))
            return OutboxHandlerResult.Succeeded;

        // The document changed while indexing ran (for example, an Admin deleted it).
        db.ChangeTracker.Clear();
        var current = await db.KnowledgeDocuments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == document.Id, cancellationToken);
        if (current is null || current.Status is KnowledgeDocumentStatus.Deleting or KnowledgeDocumentStatus.Deleted)
        {
            // The new vectors are not in KnowledgeChunks, so queue their exact IDs for deletion.
            db.OutboxMessages.Add(KnowledgeOutbox.Create(message.TenantId, KnowledgeMessageTypes.DeleteDocumentVectors,
                new DeleteDocumentVectorsPayload(document.Id, newIds.ToList()), message.CorrelationId));
            await db.SaveChangesAsync(cancellationToken);
            return OutboxHandlerResult.Succeeded;
        }
        return OutboxHandlerResult.Retry("Document changed concurrently");
    }

    private async Task<OutboxHandlerResult> HandleRagFailureAsync(
        OpsPilotDbContext db,
        KnowledgeDocument document,
        OutboxDispatchMessage message,
        OutboxHandlingContext context,
        RagServiceException exception,
        CancellationToken cancellationToken)
    {
        logger.LogWarning("Indexing document {DocumentId} failed with {Code} (retryable: {Retryable}, attempt {Attempt}).",
            document.Id, exception.Code, exception.Retryable, message.Attempts);
        if (!exception.Retryable)
            return await FailAsync(db, document, message, exception.Code, exception.Message, cancellationToken);
        if (context.IsFinalAttempt(message))
        {
            await FailAsync(db, document, message, exception.Code,
                $"Indexing failed after {message.Attempts} attempts: {exception.Message}", cancellationToken);
            return OutboxHandlerResult.DeadLetter(exception.Code);
        }
        return OutboxHandlerResult.Retry(exception.Code);
    }

    /// <summary>Records a terminal failure; the message itself is handled.</summary>
    private static async Task<OutboxHandlerResult> FailAsync(
        OpsPilotDbContext db,
        KnowledgeDocument document,
        OutboxDispatchMessage message,
        string code,
        string reason,
        CancellationToken cancellationToken)
    {
        document.MarkFailed(code, reason);
        new AuditWriter(db).Write(message.TenantId, AuditActorType.Service, ServiceActor, "knowledge.document.failed",
            "KnowledgeDocument", document.Id.ToString(), message.CorrelationId, new { code, document.Version });
        return await TrySaveAsync(db, cancellationToken)
            ? OutboxHandlerResult.Succeeded
            : OutboxHandlerResult.Retry("Document changed concurrently");
    }

    internal static async Task<bool> TrySaveAsync(OpsPilotDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }
}

public sealed class IndexDocumentHandler(
    ITenantDbContextFactory contextFactory,
    IDocumentStore documentStore,
    IRagClient ragClient,
    TimeProvider timeProvider,
    ILogger<IndexDocumentHandler> logger)
    : IndexDocumentHandlerBase(contextFactory, documentStore, ragClient, timeProvider, logger)
{
    public override string MessageType => KnowledgeMessageTypes.IndexDocument;
}

public sealed class ReindexDocumentHandler(
    ITenantDbContextFactory contextFactory,
    IDocumentStore documentStore,
    IRagClient ragClient,
    TimeProvider timeProvider,
    ILogger<ReindexDocumentHandler> logger)
    : IndexDocumentHandlerBase(contextFactory, documentStore, ragClient, timeProvider, logger)
{
    public override string MessageType => KnowledgeMessageTypes.ReindexDocument;
}

/// <summary>
/// <c>Knowledge.DeleteDocumentVectors</c>: delete vectors by the exact IDs in the payload, or else by the
/// document's <c>KnowledgeChunks</c>, then remove the rows and the file and set <c>Deleted</c>.
/// </summary>
public sealed class DeleteDocumentVectorsHandler(
    ITenantDbContextFactory contextFactory,
    IDocumentStore documentStore,
    IRagClient ragClient,
    ILogger<DeleteDocumentVectorsHandler> logger) : IOutboxMessageHandler
{
    public string MessageType => KnowledgeMessageTypes.DeleteDocumentVectors;

    public async Task<OutboxHandlerResult> HandleAsync(OutboxDispatchMessage message, OutboxHandlingContext context, CancellationToken cancellationToken)
    {
        var payload = KnowledgeOutbox.Read<DeleteDocumentVectorsPayload>(message.Payload);
        if (payload is null || payload.DocumentId == Guid.Empty)
            return OutboxHandlerResult.DeadLetter("Invalid deletion payload");

        try
        {
            return await HandleCoreAsync(payload, message, context, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && context.IsFinalAttempt(message))
        {
            // Failed documents can be deleted again by an Admin.
            logger.LogError(exception, "Deleting document {DocumentId} failed unexpectedly on the final attempt.", payload.DocumentId);
            return await KnowledgeFailures.FailUnexpectedAsync(contextFactory, message, payload.DocumentId,
                document => payload.VectorIds is null && document.Status == KnowledgeDocumentStatus.Deleting,
                logger, cancellationToken);
        }
    }

    private async Task<OutboxHandlerResult> HandleCoreAsync(
        DeleteDocumentVectorsPayload payload,
        OutboxDispatchMessage message,
        OutboxHandlingContext context,
        CancellationToken cancellationToken)
    {
        await using var db = contextFactory.Create(message.TenantId);
        var ragContext = new RagRequestContext(message.TenantId, message.CorrelationId, message.Id.ToString(),
            message.Id.ToString(), Activity.Current?.Id ?? message.TraceParent);

        if (payload.VectorIds is not null)
        {
            // Orphan cleanup for vectors written after the document was deleted.
            var ids = payload.VectorIds.Where(id => id.StartsWith($"{payload.DocumentId:D}:", StringComparison.Ordinal)).ToList();
            return ids.Count == 0 ? OutboxHandlerResult.Succeeded : await DeleteVectorsAsync(ragContext, ids, message, context, null, db, cancellationToken);
        }

        var document = await db.KnowledgeDocuments.SingleOrDefaultAsync(x => x.Id == payload.DocumentId, cancellationToken);
        if (document is null || document.Status != KnowledgeDocumentStatus.Deleting)
            return OutboxHandlerResult.Succeeded;

        var chunks = await db.KnowledgeChunks.Where(chunk => chunk.DocumentId == document.Id).ToListAsync(cancellationToken);
        if (chunks.Count > 0)
        {
            var result = await DeleteVectorsAsync(ragContext, chunks.Select(chunk => chunk.Id).ToList(), message, context, document, db, cancellationToken);
            if (result is not OutboxHandlerResult.SucceededResult)
                return result;
        }

        db.KnowledgeChunks.RemoveRange(chunks);
        document.Status = KnowledgeDocumentStatus.Deleted;
        document.ChunkCount = 0;
        new AuditWriter(db).Write(message.TenantId, AuditActorType.Service, "dotnet-worker", "knowledge.document.deleted",
            "KnowledgeDocument", document.Id.ToString(), message.CorrelationId, new { vectors = chunks.Count });
        if (!await IndexDocumentHandlerBase.TrySaveAsync(db, cancellationToken))
            return OutboxHandlerResult.Retry("Document changed concurrently");

        try
        {
            await documentStore.DeleteAsync(document.StorageKey, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "The stored file of deleted document {DocumentId} could not be removed.", document.Id);
        }
        return OutboxHandlerResult.Succeeded;
    }

    private async Task<OutboxHandlerResult> DeleteVectorsAsync(
        RagRequestContext ragContext,
        IReadOnlyList<string> ids,
        OutboxDispatchMessage message,
        OutboxHandlingContext context,
        KnowledgeDocument? document,
        OpsPilotDbContext db,
        CancellationToken cancellationToken)
    {
        try
        {
            await ragClient.DeleteVectorsAsync(ragContext, ids, cancellationToken);
            return OutboxHandlerResult.Succeeded;
        }
        catch (RagServiceException exception)
        {
            logger.LogWarning("Deleting vectors of document {DocumentId} failed with {Code} (attempt {Attempt}).",
                document?.Id, exception.Code, message.Attempts);
            if (exception.Retryable && !context.IsFinalAttempt(message))
                return OutboxHandlerResult.Retry(exception.Code);
            if (document is not null)
            {
                // Failed documents can be deleted again by an Admin.
                document.MarkFailed("vector_delete_failed", $"Vector deletion failed: {exception.Message}");
                await IndexDocumentHandlerBase.TrySaveAsync(db, cancellationToken);
            }
            return OutboxHandlerResult.DeadLetter(exception.Code);
        }
    }
}

internal static class KnowledgeFailures
{
    public const string UnexpectedErrorCode = "unexpected_error";

    /// <summary>
    /// Marks the document <c>Failed</c> after an unexpected exception on the final attempt, so it can
    /// be re-indexed or deleted, and dead-letters the message. Best effort: the database may be the
    /// failing dependency, in which case the Admin recovery path (delete or re-index) still applies.
    /// </summary>
    public static async Task<OutboxHandlerResult> FailUnexpectedAsync(
        ITenantDbContextFactory contextFactory,
        OutboxDispatchMessage message,
        Guid documentId,
        Func<KnowledgeDocument, bool> applies,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var db = contextFactory.Create(message.TenantId);
            var document = await db.KnowledgeDocuments.SingleOrDefaultAsync(x => x.Id == documentId, cancellationToken);
            if (document is not null && applies(document))
            {
                document.MarkFailed(UnexpectedErrorCode, "The worker failed unexpectedly; see the service logs.");
                new AuditWriter(db).Write(message.TenantId, AuditActorType.Service, "dotnet-worker", "knowledge.document.failed",
                    "KnowledgeDocument", document.Id.ToString(), message.CorrelationId, new { code = UnexpectedErrorCode, document.Version });
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Could not mark document {DocumentId} as failed.", documentId);
        }
        return OutboxHandlerResult.DeadLetter(UnexpectedErrorCode);
    }
}
