-- 003: knowledge documents and chunk manifests (Phase 2; ADR 0018, ADR 0019).
-- PostgreSQL; see 001 for conventions.

CREATE SCHEMA IF NOT EXISTS knowledge;

CREATE TABLE IF NOT EXISTS knowledge.knowledge_documents (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    title varchar(300) NOT NULL,
    file_name varchar(260) NOT NULL,
    content_type varchar(100) NOT NULL,
    size_bytes bigint NOT NULL,
    sha256 character(64) NOT NULL,
    source varchar(200) NULL,
    version integer NOT NULL DEFAULT 1,
    -- 0 Pending, 1 Indexing, 2 Indexed, 3 Failed, 4 Deleting, 5 Deleted
    status integer NOT NULL DEFAULT 0,
    failure_code varchar(100) NULL,
    failure_message varchar(2000) NULL,
    chunk_count integer NOT NULL DEFAULT 0,
    embedding_identity varchar(300) NULL,
    storage_key varchar(500) NOT NULL,
    uploaded_by_user_id uuid NOT NULL,
    created_at_utc timestamptz NOT NULL,
    updated_at_utc timestamptz NOT NULL,
    indexed_at_utc timestamptz NULL,
    CONSTRAINT pk_knowledge_documents PRIMARY KEY (id),
    CONSTRAINT fk_knowledge_documents_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT ux_knowledge_documents_tenant_id UNIQUE (tenant_id, id),
    CONSTRAINT ck_knowledge_documents_status CHECK (status BETWEEN 0 AND 5),
    CONSTRAINT ck_knowledge_documents_version CHECK (version >= 1),
    CONSTRAINT ck_knowledge_documents_size CHECK (size_bytes > 0 AND size_bytes <= 10485760)
);

-- Tenant plus SHA-256 is unique among non-deleted documents.
CREATE UNIQUE INDEX IF NOT EXISTS ux_knowledge_documents_tenant_sha256_active
    ON knowledge.knowledge_documents (tenant_id, sha256)
    WHERE status <> 5;

CREATE INDEX IF NOT EXISTS ix_knowledge_documents_tenant_status_created
    ON knowledge.knowledge_documents (tenant_id, status, created_at_utc);

CREATE TABLE IF NOT EXISTS knowledge.knowledge_chunks (
    -- The vector ID: {documentId}:{version}:{chunkIndex}
    id varchar(100) NOT NULL,
    tenant_id uuid NOT NULL,
    document_id uuid NOT NULL,
    version integer NOT NULL,
    chunk_index integer NOT NULL,
    heading_path varchar(1000) NULL,
    page integer NULL,
    content_hash character(64) NOT NULL,
    text text NOT NULL,
    embedding_identity varchar(300) NOT NULL,
    created_at_utc timestamptz NOT NULL,
    CONSTRAINT pk_knowledge_chunks PRIMARY KEY (id),
    CONSTRAINT fk_knowledge_chunks_knowledge_documents_tenant FOREIGN KEY (tenant_id, document_id)
        REFERENCES knowledge.knowledge_documents (tenant_id, id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS ix_knowledge_chunks_tenant_document
    ON knowledge.knowledge_chunks (tenant_id, document_id);
