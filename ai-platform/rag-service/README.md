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

`/health/live` verifies process liveness. `/health/ready` validates only the
selected provider's key/model, Pinecone configuration, and internal-service
tokens. It does not contact Gemini, OpenRouter, or Pinecone. Actual embedding,
index-dimension validation, and Pinecone provisioning remain Phase 2 work.
