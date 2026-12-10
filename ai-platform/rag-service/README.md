# RAG API

Foundation service for document processing and retrieval. Its independent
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

Set `OTEL_EXPORTER_OTLP_ENDPOINT` in the API, worker, and RAG service
environments to export their correlated W3C traces to the same OTLP collector.
In Development, spans are written to the console when no OTLP endpoint is
configured. In other environments they are propagated but not exported unless
an endpoint is set.
