namespace OpsPilot.Domain.Knowledge;

public enum KnowledgeDocumentStatus
{
    Pending,
    Indexing,
    Indexed,
    Failed,
    Deleting,
    Deleted
}

public sealed class KnowledgeDocument
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string? Source { get; set; }
    public int Version { get; set; } = 1;
    public KnowledgeDocumentStatus Status { get; set; } = KnowledgeDocumentStatus.Pending;
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }
    public int ChunkCount { get; set; }
    public string? EmbeddingIdentity { get; set; }
    public string StorageKey { get; set; } = string.Empty;
    public Guid UploadedByUserId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? IndexedAtUtc { get; set; }
    public byte[] RowVersion { get; set; } = [];

    // The in-flight statuses (Pending, Indexing, Deleting) are included so a document whose message
    // was lost or dead-lettered after a crash is never stuck. A run that is still in flight detects
    // the change through the row version when it saves: after a delete it queues its new vectors
    // for deletion, and after a re-index it retries. Deleting again queues another idempotent delete.
    public bool CanDelete => Status is KnowledgeDocumentStatus.Pending
        or KnowledgeDocumentStatus.Indexing
        or KnowledgeDocumentStatus.Indexed
        or KnowledgeDocumentStatus.Failed
        or KnowledgeDocumentStatus.Deleting;

    public bool CanReindex => Status is KnowledgeDocumentStatus.Pending
        or KnowledgeDocumentStatus.Indexing
        or KnowledgeDocumentStatus.Indexed
        or KnowledgeDocumentStatus.Failed;

    public void MarkPendingForReindex()
    {
        if (!CanReindex)
            throw new InvalidOperationException($"A {Status} document cannot be re-indexed.");
        Status = KnowledgeDocumentStatus.Pending;
        FailureCode = null;
        FailureMessage = null;
    }

    public void MarkDeleting()
    {
        if (!CanDelete)
            throw new InvalidOperationException($"A {Status} document cannot be deleted.");
        Status = KnowledgeDocumentStatus.Deleting;
        FailureCode = null;
        FailureMessage = null;
    }

    public void MarkIndexed(int chunkCount, string embeddingIdentity, DateTimeOffset indexedAtUtc)
    {
        Status = KnowledgeDocumentStatus.Indexed;
        ChunkCount = chunkCount;
        EmbeddingIdentity = embeddingIdentity;
        IndexedAtUtc = indexedAtUtc;
        FailureCode = null;
        FailureMessage = null;
    }

    public void MarkFailed(string code, string message)
    {
        Status = KnowledgeDocumentStatus.Failed;
        FailureCode = Truncate(code, 100);
        FailureMessage = Truncate(message, 2000);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}

public sealed class KnowledgeChunk
{
    /// <summary>The vector ID: <c>{documentId}:{version}:{chunkIndex}</c>.</summary>
    public string Id { get; set; } = string.Empty;
    public Guid TenantId { get; set; }
    public Guid DocumentId { get; set; }
    public int Version { get; set; }
    public int ChunkIndex { get; set; }
    public string? HeadingPath { get; set; }
    public int? Page { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string EmbeddingIdentity { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }

    public static string VectorId(Guid documentId, int version, int chunkIndex) =>
        $"{documentId:D}:{version}:{chunkIndex}";
}
