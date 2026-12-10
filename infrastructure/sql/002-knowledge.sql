-- Phase 2: knowledge documents and chunk manifests (ADR 0018, ADR 0019).
-- Idempotent; applied by the API's migration tooling only (ADR 0010).

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'knowledge')
    EXEC('CREATE SCHEMA knowledge');

IF OBJECT_ID('knowledge.KnowledgeDocuments', 'U') IS NULL
CREATE TABLE knowledge.KnowledgeDocuments (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_KnowledgeDocuments PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    Title nvarchar(300) NOT NULL,
    FileName nvarchar(260) NOT NULL,
    ContentType nvarchar(100) NOT NULL,
    SizeBytes bigint NOT NULL,
    Sha256 char(64) NOT NULL,
    Source nvarchar(200) NULL,
    Version int NOT NULL CONSTRAINT DF_KnowledgeDocuments_Version DEFAULT(1),
    -- 0 Pending, 1 Indexing, 2 Indexed, 3 Failed, 4 Deleting, 5 Deleted
    Status int NOT NULL CONSTRAINT DF_KnowledgeDocuments_Status DEFAULT(0),
    FailureCode nvarchar(100) NULL,
    FailureMessage nvarchar(2000) NULL,
    ChunkCount int NOT NULL CONSTRAINT DF_KnowledgeDocuments_ChunkCount DEFAULT(0),
    EmbeddingIdentity nvarchar(300) NULL,
    StorageKey nvarchar(500) NOT NULL,
    UploadedByUserId uniqueidentifier NOT NULL,
    CreatedAtUtc datetimeoffset NOT NULL,
    UpdatedAtUtc datetimeoffset NOT NULL,
    IndexedAtUtc datetimeoffset NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT FK_KnowledgeDocuments_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT CK_KnowledgeDocuments_Status CHECK (Status BETWEEN 0 AND 5),
    CONSTRAINT CK_KnowledgeDocuments_Version CHECK (Version >= 1),
    CONSTRAINT CK_KnowledgeDocuments_Size CHECK (SizeBytes > 0 AND SizeBytes <= 10485760)
);

-- Tenant plus SHA-256 is unique among non-deleted documents.
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_KnowledgeDocuments_Tenant_Sha256_Active'
      AND object_id = OBJECT_ID('knowledge.KnowledgeDocuments'))
    CREATE UNIQUE INDEX UX_KnowledgeDocuments_Tenant_Sha256_Active
        ON knowledge.KnowledgeDocuments(TenantId, Sha256)
        WHERE Status <> 5;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_KnowledgeDocuments_Tenant_Status_Created'
      AND object_id = OBJECT_ID('knowledge.KnowledgeDocuments'))
    CREATE INDEX IX_KnowledgeDocuments_Tenant_Status_Created
        ON knowledge.KnowledgeDocuments(TenantId, Status, CreatedAtUtc);

IF OBJECT_ID('knowledge.KnowledgeChunks', 'U') IS NULL
CREATE TABLE knowledge.KnowledgeChunks (
    -- The vector ID: {documentId}:{version}:{chunkIndex}
    Id varchar(100) NOT NULL CONSTRAINT PK_KnowledgeChunks PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    DocumentId uniqueidentifier NOT NULL,
    Version int NOT NULL,
    ChunkIndex int NOT NULL,
    HeadingPath nvarchar(1000) NULL,
    Page int NULL,
    ContentHash char(64) NOT NULL,
    Text nvarchar(max) NOT NULL,
    EmbeddingIdentity nvarchar(300) NOT NULL,
    CreatedAtUtc datetimeoffset NOT NULL,
    CONSTRAINT FK_KnowledgeChunks_KnowledgeDocuments FOREIGN KEY (DocumentId)
        REFERENCES knowledge.KnowledgeDocuments(Id) ON DELETE CASCADE
);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_KnowledgeChunks_Tenant_Document'
      AND object_id = OBJECT_ID('knowledge.KnowledgeChunks'))
    CREATE INDEX IX_KnowledgeChunks_Tenant_Document
        ON knowledge.KnowledgeChunks(TenantId, DocumentId);
