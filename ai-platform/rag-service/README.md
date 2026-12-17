# RAG API

Parses, chunks, embeds, indexes, and searches knowledge documents for one
active embedding identity (Phase 2). Its independent
configuration lives in this directory's `.env`; do not share the Agent
Runtime's environment file.

```powershell
.\run.ps1
```

Create a local `.env` with one selected embedding provider, Pinecone
configuration, and per-caller service tokens before running the script.
`EMBEDDING_PROVIDER` selects either Gemini or OpenRouter; the service never
switches between embedding models. The launcher syncs this app's isolated
Python 3.12 environment from `ai-platform/uv.lock`.

`/health/live` verifies process liveness. `/health/ready` validates the
selected provider's key/model, configured output dimension, Pinecone index
identity, and internal-service tokens. It returns 503 unless the active
`provider/model/dimension/version` identity exactly matches
`PINECONE_INDEX_EMBEDDING_IDENTITY`. Configure the index identity from its
actual Pinecone schema; dimension equality alone is not sufficient. Readiness
describes the configured Pinecone index and verifies that it is ready and has
the expected dense-vector dimension and cosine metric. It does not make an
embedding-provider request, so live provider/model validation remains an
external acceptance check.

The sample configuration binds Gemini Embedding 2 at 768 dimensions to a
separate dense-vector index. Run `scripts/Provision-PineconeEmbeddingIndex.ps1`
to create or verify that index; it never alters the existing integrated
`opspilot` index. `scripts/Test-Pinecone.ps1` verifies Gemini's actual output
dimension and performs a temporary vector upsert/delete round trip.

## Internal API

The routes, callers, request and response shapes, and typed errors are in
[`docs/api-contracts/knowledge-rag-v1.md`](../../docs/api-contracts/knowledge-rag-v1.md);
the OpenAPI snapshot is `contracts/internal/opspilot-rag.v1.json`.

| Route | Callers |
|---|---|
| `POST /v1/index` | `dotnet-worker` |
| `POST /v1/search` | `dotnet-api`, `agent-runtime` |
| `POST /v1/vectors/delete` | `dotnet-worker` |
| `GET /v1/embedding-identity` | `dotnet-worker`, `dotnet-api` |

The service stores no files: document bytes arrive in each indexing request.
The namespace is `tenant-{tenantId}` from the trusted `X-Tenant-Id` header,
and every vector also carries `tenant_id` metadata that every query filters
on. Indexing and search compare the index with the identity first (cached
for `INDEX_VALIDATION_CACHE_SECONDS`) and refuse with 409 `dimension_mismatch`
on a mismatch.

Configurable caps and defaults (environment variable, default):

| Setting | Default | Source |
|---|---|---|
| `MAX_DOCUMENT_BYTES` | 10485760 | ADR 0019 |
| `MAX_PDF_PAGES` | 500 | ADR 0019 |
| `MAX_EXTRACTED_CHARACTERS` | 2000000 | ADR 0019 |
| `CHUNK_TARGET_TOKENS` / `CHUNK_OVERLAP_TOKENS` | 800 / 100 | ADR 0020 (tokens estimated as 4 characters) |
| `SEARCH_DEFAULT_TOP_K` / `SEARCH_MAX_TOP_K` | 5 / 20 | ADR 0020 |
| `SEARCH_OVERFETCH_FACTOR` / `SEARCH_MAX_CHUNKS_PER_DOCUMENT` | 4 / 3 | ADR 0020 |
| `EMBEDDING_BATCH_SIZE` / `EMBEDDING_BATCH_DELAY_SECONDS` | 16 / 0 | Provider rate limits |

PDFs are parsed with pypdf (BSD); encrypted PDFs are rejected.

## Tests and contract snapshot

```powershell
# from ai-platform/
uv run --package opspilot-rag-service python -m pytest rag-service/tests
uv run --package opspilot-rag-service python rag-service/scripts/export_openapi.py   # regenerate the snapshot
```

`tests/test_live_providers.py` runs only with `OPSPILOT_LIVE_RAG_TESTS=1` and
real credentials in `.env`: it indexes a canary into a fresh tenant, checks
another tenant cannot retrieve it, deletes it, and checks that a dimension
mismatch is refused before any write. It spends provider quota.

Set `OTEL_EXPORTER_OTLP_ENDPOINT` in the API, worker, RAG service and Agent
Runtime environments (here, in `.env`) to export their correlated W3C traces
and their logs to the same OTLP collector; locally that is Alloy at
`http://localhost:4317`, which stores logs in Loki and traces in Tempo
([ADR 0034](../../docs/adr/0034-local-logs-and-traces.md)).
In Development, spans are written to the console when no OTLP endpoint is
configured. In other environments they are propagated but not exported unless
an endpoint is set.
