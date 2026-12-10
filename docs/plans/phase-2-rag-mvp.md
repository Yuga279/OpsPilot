# Phase 2 — RAG MVP

## Goal

Ingest operational knowledge and retrieve relevant, tenant-isolated source
passages with citations that resolve to stored records.

## Entry criteria

- Phase 1.2 accepted: tenancy, sign-in, persistence, outbox, internal calls,
  and the frontend shell are in place.
- Phase 1 external validation complete: the embedding model is chosen and its
  dimension confirmed by a live call; the Pinecone index exists with that
  dimension and metric; provider rate limits and free-tier constraints are
  recorded.
- The decisions below are recorded as accepted ADRs, including the ADR 0004
  follow-up for the selected embedding identity.

Phase 2 does not depend on Phase 3; the two may run in either order or in
parallel.

## Decisions

All rows except the embedding identity were accepted on 2026-12-10 and are
recorded in the linked ADRs. The embedding identity is recorded as an ADR 0004
follow-up once Phase 1's live validation selects it. Change an accepted row
only through a new ADR that supersedes it, and update this table in the same
change.

| Decision | Choice | ADR |
|---|---|---|
| Embedding identity | `gemini/gemini-embedding-2/768/v1`, cosine, index `opspilot-gemini-embedding-2-768-v1`; validated live on 2026-12-10. | [ADR 0004](../adr/0004-single-embedding-identity.md) follow-up |
| Index and namespaces | One index per embedding identity, named after it. Namespace `tenant-{tenantId}` from the trusted tenant, plus a `tenant_id` metadata filter as a second guard. | [ADR 0017](../adr/0017-pinecone-index-configuration.md) |
| File storage | .NET stores file bytes on local disk behind a document-store interface, under a configured root outside any web root. The RAG API stores no files. | [ADR 0018](../adr/0018-document-storage-and-indexing.md) |
| Indexing call | The worker sends the bytes and metadata to `POST /v1/index`. The call is synchronous and idempotent: vector IDs are deterministic (`{documentId}:{version}:{chunkIndex}`), so a retry overwrites instead of duplicating. The worker owns timeouts and retries. | [ADR 0018](../adr/0018-document-storage-and-indexing.md) |
| Retries | Timeouts, 429, and 5xx are retried up to 5 attempts with backoff. Unsupported content, validation errors, and dimension mismatch fail at once with a reason code. | [ADR 0018](../adr/0018-document-storage-and-indexing.md) |
| Interactive search | The API calls `POST /v1/search` directly (10-second timeout) with a new `DOTNET_API_TO_RAG_TOKEN`. Only indexing goes through the outbox. | [ADR 0016](../adr/0016-internal-call-paths-and-caller-tokens.md) |
| Upload policy | `.md`, `.txt`, and `.pdf` only; 10 MB maximum; content checked (PDF signature, valid UTF-8 text); encrypted PDFs rejected; page and extracted-text caps. | [ADR 0019](../adr/0019-document-upload-policy.md) |
| PDF library | pypdf (BSD licence). PyMuPDF is AGPL and needs a licence decision first. | [ADR 0019](../adr/0019-document-upload-policy.md) |
| Duplicates and versions | Same tenant and SHA-256 as an active document returns 409 with the existing document ID. Version is stored and starts at 1; replacing content is out of MVP scope (delete and re-upload). | [ADR 0019](../adr/0019-document-upload-policy.md) |
| Chunking | Markdown by heading (heading path kept), then by paragraph; text by paragraph; PDF by page, then by paragraph (page number kept). About 800 tokens per chunk with about 100 tokens of overlap, tuned with the evaluation set. | [ADR 0020](../adr/0020-chunking-and-retrieval-defaults.md) |
| Search defaults | top-k 5 (maximum 20). Over-fetch, drop duplicate content hashes, and keep at most 3 chunks per document. Return scores as the index gives them. | [ADR 0020](../adr/0020-chunking-and-retrieval-defaults.md) |
| Permissions | Tenant-wide visibility for the MVP. A `visibility` metadata field is reserved for document-level access control later. | [ADR 0020](../adr/0020-chunking-and-retrieval-defaults.md) |
| Evaluation thresholds | Recall@5 ≥ 0.8 and MRR@5 ≥ 0.6; citation validity 100%; cross-tenant leakage 0. | [ADR 0030](../adr/0030-evaluation-datasets-and-thresholds.md) |

## Work items

### Ingestion (.NET API and worker)

- `KnowledgeDocuments`: tenant, title, file name, content type, size,
  SHA-256, source, version, status (Pending, Indexing, Indexed, Failed,
  Deleting, Deleted), failure code and message, chunk count, embedding
  identity, internal storage key, uploader, timestamps, and `rowversion`.
  Tenant plus SHA-256 is unique among non-deleted documents.
- `KnowledgeChunks`: chunk ID (the vector ID), tenant, document, version,
  chunk index, heading path, page, content hash, text, embedding identity,
  and created time. Written from the RAG index response; the source of truth
  for citation checks and vector deletion.
- Upload validates the file, hashes it, stores the bytes, and commits the
  metadata, an `IndexDocument` outbox message, and an audit event together.
- Worker handlers: `IndexDocument` (send the bytes, store the chunk manifest,
  set the status), `DeleteDocumentVectors` (delete by the exact IDs in
  `KnowledgeChunks`), and `ReindexDocument`.
- Embedding identity change (ADR 0004): provision the new identity's index,
  re-index every document into it while search stays on the current index,
  then switch search and retire the old index.

### RAG API

- Keep the agreed index rules: one index per embedding identity, not one per
  tenant; the namespace is derived from the trusted `TenantId`, never from a
  client or model; the index is created by an explicit, idempotent
  provisioning command after dimension and metric are validated; dedicated
  per-tenant indexes are revisited only through an ADR.
- Parsers for Markdown, text, and PDF; text normalization; chunking per the
  decision.
- One embedding client for the active identity, batched within the recorded
  rate limits. If the model distinguishes query and document inputs, use the
  matching input type.
- At startup, compare the index's dimension and metric with the identity and
  refuse to index or search on a mismatch; readiness reports the result.
- Upsert with deterministic IDs and metadata: document, tenant, version,
  chunk index, heading, page, content hash, embedding identity, created
  time, and the chunk text within Pinecone's metadata size limit.
- Search embeds the query with the same identity, queries the tenant
  namespace with the tenant filter, deduplicates, ranks, and returns chunk
  and document IDs, headings, pages, scores, and text.
- Document text is untrusted. It never sets metadata such as tenant or
  document ID, and it cannot grant permissions or authorize actions.

Internal endpoints (per-caller bearer token and the Phase 1.2 context
headers):

| Endpoint | Callers | Purpose |
|---|---|---|
| `POST /v1/index` | Worker | Metadata and file in; chunk manifest and embedding identity out. Idempotent. |
| `POST /v1/search` | API, Agent Runtime (Phase 4) | Query, top-k, and an optional document filter; tenant from `X-Tenant-Id`. |
| `POST /v1/vectors/delete` | Worker | Delete the given vector IDs in the tenant namespace. |
| `GET /v1/embedding-identity` | Worker, API | Active identity and index compatibility. |

### Public API

| Method and path | Role | Notes |
|---|---|---|
| `POST /api/knowledge/documents` | Engineer | Multipart upload; 201 with status Pending; 409 duplicate; 413 too large; 415 wrong type. |
| `GET /api/knowledge/documents` | Viewer | Filter by status; paged. |
| `GET /api/knowledge/documents/{id}` | Viewer | Status, failure reason, chunk count, embedding identity. |
| `DELETE /api/knowledge/documents/{id}` | Admin | Marks the document Deleting; the worker removes its vectors. |
| `POST /api/knowledge/documents/{id}/reindex` | Admin | Retry a failed or stale document. |
| `POST /api/knowledge/reindex` | Admin | Re-index every document (embedding identity change). |
| `POST /api/knowledge/search` | Viewer | Synchronous; a per-user rate limit protects provider quotas. |

### React UI

- Knowledge page: upload with client-side type and size checks; a document
  list with status badges that refresh while indexing; failure reasons.
- Document detail: metadata, chunk count, and embedding identity; Admin
  delete and re-index.
- Search page: a question box and results with document title, heading,
  page, score, and passage, linking to the document.

### Datasets and evaluation

- `datasets/runbooks/`: at least 8 synthetic runbooks, including Payment API
  database connection-pool exhaustion, SQL timeout troubleshooting, and
  deployment rollback. Phase 4 depends on these.
- `datasets/incidents/`: 3–5 synthetic past incident write-ups, including an
  earlier connection-pool incident.
- `datasets/eval/rag-questions.jsonl`: at least 30 questions, each with the
  expected document and heading.
- `ai-platform/evaluation/rag/`: a runner that indexes into an evaluation
  tenant, asks the questions, and writes a dated report with recall@5,
  MRR@5, citation validity, leakage, the embedding identity, and the
  chunking settings.

## Tests

- Parsers with fixtures, including malformed and encrypted PDFs; the chunker
  keeps headings and page numbers and bounds chunk sizes; namespace
  derivation; deduplication and ranking.
- Contract tests for index, search, delete, and identity.
- .NET integration: upload validation (type, size, content check,
  duplicates); metadata, outbox, and audit commit together; status after
  success, a transient retry, and a terminal failure; tenant isolation on
  list, detail, delete, and search.
- A retried indexing call leaves exactly one vector per chunk.
- Opt-in tests against the real providers and a test namespace: a dimension
  mismatch is refused, and another tenant's query returns nothing from this
  tenant's namespace.

## Acceptance gate

Upload a runbook through the frontend, see indexing complete, ask a
natural-language question, and retrieve the expected passage with a citation
that resolves to a stored chunk. Another tenant's search never returns it. A
transient RAG failure is retried, and a terminal failure shows its reason.
The evaluation report shows measured results against the agreed thresholds.

- [x] Decisions accepted and recorded as ADRs 0016–0020 and 0030.
- [x] Embedding identity recorded as an ADR 0004 follow-up.
- [x] Upload, list, detail, delete, and re-index work with tenant isolation
  and role checks.
- [x] Indexing retries transient failures and records terminal ones.
- [x] Search returns citations that resolve to `KnowledgeChunks` rows.
- [x] The cross-tenant retrieval test passes against Pinecone.
- [x] A dimension mismatch is refused (against the real index).
- [x] Knowledge UI complete.
- [x] Datasets committed; the evaluation report meets the thresholds or
  records the gaps. Live run 2026-12-10
  ([`rag-2026-12-10-live.md`](../../ai-platform/evaluation/reports/rag-2026-12-10-live.md)):
  recall@5 0.976, MRR@5 0.841, citation validity 1.0, leakage 0; 119 chunks
  indexed and all 120 vectors deleted afterwards. Run with `--delay 12`
  to stay under the Gemini rate limit.
- [x] End-to-end walkthrough in the UI with all five apps running.
  Run 2026-12-10 against live Gemini embeddings and Pinecone. Headless
  Chrome drove the real UI over the DevTools protocol, signed in as Engineer,
  and uploaded `datasets/runbooks/payment-api-db-connection-pool-exhaustion.md`.
  The document reached `Indexed` with 10 chunks. The question "How do I
  mitigate database connection pool exhaustion on the Payment API?" returned
  that runbook as the top three passages (scores 0.859, 0.851 and 0.835, with
  heading paths). The top result's link opened the stored document. The
  browser reported no console errors, exceptions or 5xx responses. Follow-ups
  that don't block this gate: search returns low-scoring passages from
  unrelated documents (there is no score floor), and very long PDF passages
  are shown in full.

### Implementation status (2026-12-10)

Built on branch `feature/phase-2-rag-mvp`; the contract is
[`docs/api-contracts/knowledge-rag-v1.md`](../api-contracts/knowledge-rag-v1.md).
The ticked items are verified by automated tests with fake providers:

- .NET: HTTP-level API tests (roles, upload validation, duplicates,
  metadata/outbox/audit in one save, tenant isolation on list, detail,
  delete, re-index, and search, citation resolution, rate limiting), worker
  handler tests (success, transient retry, final-attempt failure, terminal
  failure, unexpected exceptions on the final attempt, stale-vector cleanup,
  deletion), RAG client tests, and SQL Server
  tests that apply the migrations twice and check the filtered unique index
  and `rowversion` conflicts.
- RAG API: parser and chunker tests with PDF fixtures (including encrypted
  and malformed PDFs), contract tests for all four routes (callers, typed
  errors, one vector per chunk after a retried call, cross-tenant search,
  dimension mismatch), and Pinecone and embedding wire-format tests.
- Frontend: unit tests for upload checks, duplicates, role-gated actions,
  status polling, and search results.
- Datasets: 9 runbooks, 4 past incidents, and 41 questions, validated by
  tests. The offline evaluation run (hashing embedder, in-memory store)
  exercises the whole pipeline with citation validity 1.0 and leakage 0; it
  is not a retrieval-quality measurement.

Live validation on 2026-12-10: the embedding identity is recorded (ADR 0004
follow-up), `tests/test_live_providers.py` passed 2/2 against Pinecone, and
the live evaluation met every threshold.

Still open:

- Walk through the acceptance gate end to end with all five apps running.

Known limits: the identity cutover in ADR 0017 (search stays on the old
index while re-indexing into the new one) needs the RAG API configured with
two identities and is not built; re-index-all re-indexes into the RAG API's
configured identity. A message dead-lettered by lease expiry (a worker crash
on the final attempt) leaves its document `Pending`, `Indexing`, or
`Deleting`; an Admin can re-index or delete it from those states.

Review follow-ups not fixed in this phase:

- A worker crash after the RAG API upserted vectors but before the chunk rows
  were saved leaves vectors that a later delete cannot find (search never
  shows them, because the API drops results without a stored row). A
  per-document delete by metadata filter would close this.
- The outbox claims 10 messages under one 5-minute lease and handles them in
  order; with several worker instances a slow batch can be claimed twice.
  The handlers are idempotent, so this only wastes attempts.
- `/health/ready` on the RAG API is unauthenticated and reports configuration
  detail (missing variable names, identity, index validation). The service
  must stay on an internal network.
- The Pinecone data-plane host comes from the describe response and is not
  checked against an allowlist.
- The offline evaluation's citation validity checks returned IDs against the
  RAG API's own manifests, so it cannot fail; the API-level guarantee (only
  stored chunks of `Indexed` documents are cited) is covered by the .NET API
  tests instead.
- The knowledge use cases (upload, search citation check, indexing) live in
  the API controller and worker handlers, following the existing
  `UsersController` pattern, rather than in `OpsPilot.Application` as the
  project charters prefer.

## Exit artifacts

- Versioned internal RAG contracts and their snapshots.
- Document and chunk persistence and migration.
- RAG ingestion, search, deletion, and the provisioning command.
- Worker indexing, deletion, and retry handling.
- Knowledge UI.
- Datasets and the evaluation report with actual results.
- Validation evidence added to the ADRs linked above.

## Out of scope

- Document-level access control and content replacement.
- OCR for scanned PDFs and other file types.
- Hybrid keyword search and reranking models.
- Agent use of retrieval (Phase 4).
