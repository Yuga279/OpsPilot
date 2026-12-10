# ADR 0018: Document storage and indexing pipeline

- Status: accepted
- Date: 2026-12-10
- Plan: [Phase 2 — RAG MVP](../plans/phase-2-rag-mvp.md)

## Context

Uploaded documents must reach the RAG API for parsing and embedding, and
Pinecone is not a file store. The prompt requires retries and a visible
failed-indexing state. The outbox and worker already provide durable,
retryable dispatch.

## Options considered

- **File bytes in SQL Server.** Transactional, but grows the database with
  binary content.
- **A shared folder that the RAG API reads directly.** Couples the RAG API to
  .NET's storage layout.
- **The RAG API fetches bytes from a .NET internal route.** Adds another
  callback path.
- **Local disk behind an interface, with the worker sending the bytes in the
  indexing request (chosen).**
- **Asynchronous indexing jobs inside the RAG API.** Needs durable job state
  in the RAG API; a synchronous, idempotent call (chosen) keeps it stateless.

## Decision

- .NET stores uploaded bytes on local disk behind a document-store interface,
  under a configured root outside any web root, keyed by tenant, document,
  and version. The RAG API stores no files.
- The worker's `IndexDocument` handler reads the bytes and sends them with
  their metadata to `POST /v1/index`. The call is synchronous and idempotent:
  vector IDs are `{documentId}:{version}:{chunkIndex}`, so a retry overwrites
  instead of duplicating.
- The RAG API returns the chunk manifest, and .NET stores it as
  `KnowledgeChunks`. That table is the source of truth for citation checks
  and for deleting vectors by exact ID.
- Timeouts, 429, and 5xx responses are retried up to 5 attempts with
  exponential backoff. Unsupported content, validation errors, and dimension
  mismatches fail immediately with a reason code on the document.

## Consequences

- Indexing time is bounded by the upload size limit (ADR 0019).
- The storage backend can later move to blob storage behind the same
  interface.
- Backups must include the document storage root as well as SQL Server.

## Validation

Phase 2 (2026-12-10), automated with fake providers:
`KnowledgeWorkerHandlerTests` covers transient retry, the final-attempt
failure, terminal failure, stale-vector cleanup on re-index, and deletion by
exact ID; `test_a_retried_index_call_leaves_exactly_one_vector_per_chunk`
covers idempotent indexing. Files are stored by `LocalDiskDocumentStore`
under `DocumentStorage__Root` (default `%LOCALAPPDATA%\OpsPilot\documents`),
which rejects keys that resolve outside the root. Not yet run against the
real providers.
