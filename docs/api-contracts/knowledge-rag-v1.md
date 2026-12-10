# Knowledge and RAG contracts (Phase 2, v1)

Behaviour notes for the Phase 2 knowledge APIs. Machine-readable snapshots
live in [`contracts/`](../../contracts/README.md). Decisions come from
ADRs [0016](../adr/0016-internal-call-paths-and-caller-tokens.md)–[0020](../adr/0020-chunking-and-retrieval-defaults.md)
and [0004](../adr/0004-single-embedding-identity.md).

## Shared identifiers

| Identifier | Value |
|---|---|
| Vector / chunk ID | `{documentId}:{version}:{chunkIndex}` — document ID as a lowercase hyphenated UUID, version ≥ 1, chunk index ≥ 0 |
| Pinecone namespace | `tenant-{tenantId}` — lowercase hyphenated UUID from the trusted `X-Tenant-Id` header |
| Heading path | Heading texts from the outermost to the innermost, joined with `" > "`; `null` when the chunk has no heading |
| Embedding identity | `{provider}/{model}/{dimension}/{configVersion}` |
| Outbox types | `Knowledge.IndexDocument`, `Knowledge.ReindexDocument`, `Knowledge.DeleteDocumentVectors` |
| Document statuses | `Pending`, `Indexing`, `Indexed`, `Failed`, `Deleting`, `Deleted` (stored as 0–5) |

## Internal RAG API

All routes are under `/v1/`. Every request carries `X-Service-Name`, a
bearer token for that caller, `X-Correlation-Id`, `X-Request-Id`,
`X-Tenant-Id`, and `traceparent`. `POST` requests also carry
`Idempotency-Key`. A missing header returns 400; a wrong or missing token
returns 401; a caller that is not allowed on the route returns 403.

| Route | Allowed callers (`X-Service-Name`) |
|---|---|
| `POST /v1/index` | `dotnet-worker` |
| `POST /v1/search` | `dotnet-api`, `agent-runtime` |
| `POST /v1/vectors/delete` | `dotnet-worker` |
| `GET /v1/embedding-identity` | `dotnet-worker`, `dotnet-api` |

Caller tokens: `DOTNET_WORKER_TO_RAG_TOKEN`, `DOTNET_API_TO_RAG_TOKEN`,
`AGENT_RUNTIME_TO_RAG_TOKEN`.

### Errors

Every non-2xx response from a `/v1/` route has this body:

```json
{ "error": { "code": "encrypted_pdf", "message": "The PDF is encrypted.", "retryable": false } }
```

| HTTP | Code | Retryable |
|---|---|---|
| 400 | `validation_error`, `sha256_mismatch`, `invalid_tenant` | no |
| 403 | `caller_not_allowed` | no |
| 409 | `dimension_mismatch` (index schema or provider dimension/metric differs from the identity) | no |
| 413 | `file_too_large`, `too_many_pages`, `text_too_large` | no |
| 415 | `unsupported_content_type`, `invalid_content` (bad PDF signature or invalid UTF-8) | no |
| 422 | `encrypted_pdf`, `malformed_pdf`, `no_text_extracted` | no |
| 429 | `provider_rate_limited` | yes |
| 502 | `provider_rejected` (the provider refused the request, for example a bad key), `vector_store_rejected` (including a permanent index-describe failure: bad key, missing index) | no |
| 503 | `provider_unavailable`, `vector_store_unavailable`, `index_unavailable` | yes |

Two middleware responses come before routing and use the shared internal
shape instead: 401 for a missing or wrong bearer token and 400
`{"detail": "missing_headers"}` for missing context headers.

Callers follow the body's `retryable` flag. When a response has no typed
error body (for example a proxy error or the middleware responses above),
they retry timeouts, network failures, 408, 429, and 5xx except
502. A non-retryable failure fails the document at once, with the error
`code` as the failure code.

### `POST /v1/index`

Synchronous and idempotent: the same document and version always produce
the same vector IDs, so a retry overwrites instead of duplicating.

Request:

```json
{
  "document_id": "0198c3a0-1111-7000-8000-000000000001",
  "version": 1,
  "title": "Payment API connection-pool exhaustion",
  "file_name": "payment-api-db-connection-pool-exhaustion.md",
  "content_type": "text/markdown",
  "sha256": "<64 lowercase hex characters of the raw bytes>",
  "content_base64": "<base64 of the raw file bytes>"
}
```

`content_type` is `text/markdown`, `text/plain`, or `application/pdf`. The
tenant comes only from `X-Tenant-Id`; document text never sets metadata.

Response 200:

```json
{
  "document_id": "0198c3a0-1111-7000-8000-000000000001",
  "version": 1,
  "embedding_identity": "gemini/gemini-embedding-2/768/v1",
  "index_name": "opspilot-gemini-embedding-2-768-v1",
  "namespace": "tenant-11111111-1111-1111-1111-111111111111",
  "chunk_count": 2,
  "chunking": { "target_tokens": 800, "overlap_tokens": 100 },
  "chunks": [
    {
      "chunk_id": "0198c3a0-1111-7000-8000-000000000001:1:0",
      "chunk_index": 0,
      "heading_path": "Payment API connection-pool exhaustion > Diagnosis",
      "page": null,
      "content_hash": "<sha256 hex of the chunk text>",
      "token_count": 412,
      "text": "Check the pool metrics…"
    }
  ]
}
```

### `POST /v1/search`

Request: `{ "query": "…", "top_k": 5, "document_ids": null }`. `query` is
1–2,000 characters; `top_k` is 1–20 (default 5); `document_ids` is an
optional list of up to 100 document IDs.

The service embeds the query with the active identity, queries the tenant
namespace with a `tenant_id` filter, over-fetches, drops duplicate content
hashes, keeps at most 3 chunks per document, and returns scores as the index
gives them.

Response 200:

```json
{
  "embedding_identity": "gemini/gemini-embedding-2/768/v1",
  "results": [
    {
      "chunk_id": "0198c3a0-1111-7000-8000-000000000001:1:0",
      "document_id": "0198c3a0-1111-7000-8000-000000000001",
      "version": 1,
      "chunk_index": 0,
      "heading_path": "Payment API connection-pool exhaustion > Diagnosis",
      "page": null,
      "score": 0.83,
      "content_hash": "…",
      "text": "Check the pool metrics…"
    }
  ]
}
```

### `POST /v1/vectors/delete`

Request: `{ "vector_ids": ["<documentId>:<version>:<chunkIndex>", …] }`, 1–1,000
IDs, each in the vector ID format. Deletes only inside the caller's tenant
namespace. Idempotent. Response 200: `{ "namespace": "tenant-…", "requested": 3 }`.

### `GET /v1/embedding-identity`

Response 200:

```json
{
  "embedding_identity": "gemini/gemini-embedding-2/768/v1",
  "provider": "gemini",
  "model": "gemini-embedding-2",
  "dimension": 768,
  "metric": "cosine",
  "config_version": "v1",
  "index_name": "opspilot-gemini-embedding-2-768-v1",
  "index_compatible": true,
  "detail": null
}
```

`index_compatible` is `false` with a `detail` when the index is missing, not
ready, or its dimension or metric differs. Indexing and search are refused
while it is `false`.

## Public API

Routes use the signed-in user's cookie. The tenant comes only from the
principal. A document in another tenant returns 404. Errors are
ProblemDetails. JSON uses camelCase.

| Method and path | Policy | Success | Errors |
|---|---|---|---|
| `POST /api/knowledge/documents` | Engineer | 201 `KnowledgeDocument` | 400, 409 (`existingDocumentId` extension), 413, 415, 422, 429 |
| `GET /api/knowledge/documents?status=&page=1&pageSize=25` | Viewer | 200 `KnowledgeDocumentPage` | 400 |
| `GET /api/knowledge/documents/{id}` | Viewer | 200 `KnowledgeDocument` | 404 |
| `DELETE /api/knowledge/documents/{id}` | Admin | 202 `KnowledgeDocument` (status `Deleting`) | 404, 409 |
| `POST /api/knowledge/documents/{id}/reindex` | Admin | 202 `KnowledgeDocument` (status `Pending`) | 404, 409 |
| `POST /api/knowledge/reindex` | Admin | 202 `{ "queued": 3 }` | |
| `POST /api/knowledge/search` | Viewer | 200 `KnowledgeSearchResponse` | 400, 429, 503, 504 |

`POST /api/knowledge/documents` is `multipart/form-data` with a `file` part
and optional `title` (≤ 300 characters; defaults to the file name without
its extension) and `source` (≤ 200 characters) parts. The content type is
taken from the extension (`.md`, `.txt`, `.pdf`), not from the client, and
the content is checked: PDFs must start with `%PDF-` and must not be
encrypted; text must be valid UTF-8 without NUL bytes; 10 MB maximum.

Delete is allowed from `Pending`, `Indexing`, `Indexed`, `Failed`, or
`Deleting` (a `Deleted` document reads as 404; 409 means a concurrent
change). Re-index is allowed
from `Pending`, `Indexing`, `Indexed`, or `Failed` (409 otherwise). The
in-flight statuses are allowed so a document whose message was lost after a
worker crash is never stuck; a second delete or re-index is idempotent.
Re-index-all queues every `Indexed` and `Failed` document.

`failureMessage` is fixed user-facing text chosen by `failureCode`; the raw
message from the worker or RAG API is kept server-side and never returned,
because it can hold provider or configuration detail. Upload is rate limited
per tenant (`KnowledgeUpload:PermitsPerMinute`, default 20; 429).
`X-Correlation-Id` is used only when it is 1–100 characters of
`[A-Za-z0-9._:-]`; otherwise the request's trace identifier is used.

`KnowledgeDocument`:

```json
{
  "id": "0198c3a0-1111-7000-8000-000000000001",
  "title": "Payment API connection-pool exhaustion",
  "fileName": "payment-api-db-connection-pool-exhaustion.md",
  "contentType": "text/markdown",
  "sizeBytes": 5120,
  "sha256": "…",
  "source": "runbooks",
  "version": 1,
  "status": "Indexed",
  "failureCode": null,
  "failureMessage": null,
  "chunkCount": 7,
  "embeddingIdentity": "gemini/gemini-embedding-2/768/v1",
  "uploadedByUserId": "10000000-0000-0000-0000-000000000002",
  "createdAtUtc": "2026-12-10T09:00:00+00:00",
  "updatedAtUtc": "2026-12-10T09:00:04+00:00",
  "indexedAtUtc": "2026-12-10T09:00:04+00:00"
}
```

`KnowledgeDocumentPage`: `{ "items": [KnowledgeDocument], "page": 1, "pageSize": 25, "totalCount": 1 }`.
`pageSize` is 1–100.

`POST /api/knowledge/search` request: `{ "query": "…", "topK": 5, "documentIds": null }`.
Response:

```json
{
  "embeddingIdentity": "gemini/gemini-embedding-2/768/v1",
  "results": [
    {
      "chunkId": "0198c3a0-1111-7000-8000-000000000001:1:0",
      "documentId": "0198c3a0-1111-7000-8000-000000000001",
      "documentTitle": "Payment API connection-pool exhaustion",
      "version": 1,
      "chunkIndex": 0,
      "headingPath": "Payment API connection-pool exhaustion > Diagnosis",
      "page": null,
      "score": 0.83,
      "text": "Check the pool metrics…"
    }
  ]
}
```

Every result is a citation that resolves to a stored `KnowledgeChunks` row
of an `Indexed` document in the caller's tenant; the API drops any RAG result
that does not. The passage text comes from that row. Search calls the RAG
API directly with a 10-second timeout (504 on timeout, 503 when the RAG API
is unavailable). A per-user rate limit protects provider quotas (429).

## Worker behaviour

- `Knowledge.IndexDocument` and `Knowledge.ReindexDocument` payload:
  `{ "documentId": "…", "version": 1 }`. The handler sets `Indexing`, sends
  the stored bytes to `POST /v1/index`, deletes vectors from an earlier run
  that the new manifest no longer contains, replaces the document's
  `KnowledgeChunks`, and sets `Indexed`. A document deleted meanwhile has its
  new vectors queued for deletion instead.
- `Knowledge.DeleteDocumentVectors` payload:
  `{ "documentId": "…", "vectorIds": null }`. Deletes the exact vector IDs
  given, or else every `KnowledgeChunks` ID of the document, then removes the
  rows and the stored file and sets `Deleted`.
- Transient failures retry with the outbox's exponential backoff, up to 5
  attempts; the last failure sets `Failed` with the last error code. Terminal
  failures set `Failed` at once. Any other exception on the final attempt
  (database, file system, configuration) sets `Failed` with `unexpected_error`
  and dead-letters the message.
- When an upsert fails part-way, the RAG API deletes the vectors of that
  request (best effort) before returning the error, because no chunk rows
  exist for a failed run and a later document delete could not find them.
