# Deployment boundaries

OpsPilot has five independently runnable applications. Each has its own
environment template, local `.env`, launch command, and deployable runtime.
Production hosting follows [ADR 0031](../adr/0031-production-hosting-and-data-plane.md)
(Cloudflare static frontend and R2 storage, Render public API and private
worker/RAG/Agent Runtime services, Pinecone), with the PostgreSQL database of
[ADR 0032](../adr/0032-postgresql-data-plane.md) (Render managed PostgreSQL by
default, on Render's private network).

| Deployable | Responsibilities | Configuration belongs to |
|---|---|---|
| React + TypeScript + Vite | Incident and knowledge UI, investigation progress, approvals, reports. Calls only the .NET API. | Public API origin only; never secrets in `VITE_*`. |
| ASP.NET Core .NET API | Authentication/authorization, tenant/user and incident lifecycle, document metadata and file storage, synchronous knowledge search through the RAG API, investigation tasks, internal evidence and callback routes for the Agent Runtime, policy, approvals, action/audit records, public contracts, and SSE. | SQL connection, API host settings, document storage root, RAG API URL and `DOTNET_API_TO_RAG_TOKEN`, and the accepted `AGENT_RUNTIME_TO_API_TOKEN`. |
| Python FastAPI RAG API | Parsing, normalization, chunking, embeddings, Pinecone indexing, tenant-filtered retrieval, source references, and RAG evaluation. Stores no files; document bytes arrive in each indexing request. | Its own embedding/provider and Pinecone configuration, and the accepted caller tokens (`DOTNET_WORKER_TO_RAG_TOKEN`, `DOTNET_API_TO_RAG_TOKEN`, `AGENT_RUNTIME_TO_RAG_TOKEN`). |
| Python FastAPI/LangGraph Agent Runtime | Supervisor-controlled investigation workflow, evidence coordination, RAG invocation, hypotheses, remediation proposals, report narrative, checkpoints, and typed model output. Reads simulated evidence from .NET and reports progress and results to .NET. | Its own reasoning model settings, the RAG endpoint and `AGENT_RUNTIME_TO_RAG_TOKEN`, the .NET internal endpoint and `AGENT_RUNTIME_TO_API_TOKEN`, and the accepted `DOTNET_WORKER_TO_AGENT_TOKEN`. |
| .NET background worker | Durable outbox job dispatch, scheduling, retry/timeout handling, internal service calls to RAG/Agent Runtime, in-process execution of approved simulated actions, and the investigation watchdog. | SQL/outbox connection, document storage root, internal service URLs, `DOTNET_WORKER_TO_RAG_TOKEN`, and `DOTNET_WORKER_TO_AGENT_TOKEN`. |

The .NET API remains authoritative for business data and all policy and
approval decisions. It also owns simulated actions and the simulated evidence
source that measures those actions. The Agent Runtime graph ends at a typed
proposal; it cannot approve or execute it. The worker reads durable work from
the PostgreSQL transactional outbox; no message broker is introduced for the
local MVP. The worker runs approved simulated actions by invoking the same
.NET Simulation module
([ADR 0026](../adr/0026-remediation-execution.md)). It does not perform LLM
reasoning, approve requests, or execute infrastructure commands.

## Pinecone tenant provisioning

The MVP uses one shared Pinecone index for each compatible embedding model
and vector dimension, with a namespace per tenant. The shared index is
provisioned idempotently after the embedding dimensions and index settings
are validated. The tenant namespace is derived from the trusted `TenantId`
provided across the internal contract; it is never selected by the browser,
uploaded content, or model output. Indexing and querying must both use that
namespace and apply any required tenant/permission metadata filters.

Every shared index has one embedding provider/model/dimension identity. A
provider failure retries or fails indexing; it never falls back to another
embedding model. Re-indexing to a new identity uses a separate index before
traffic is switched.

Creating one physical Pinecone index per tenant is not the MVP default.
Consider it only if a validated isolation, residency, or vector-dimension
requirement justifies its additional operational and cost overhead.

Index naming, namespaces, provisioning, and identity changes are recorded in
[ADR 0017](../adr/0017-pinecone-index-configuration.md).

## Request and trust flow

1. The browser sends public API requests and receives progress through .NET
   server-sent events; it never calls Python, OpenRouter, or Pinecone
   directly.
2. The API records business state and an outbox message in one transaction.
   Interactive knowledge search is the one synchronous exception: the API
   calls the RAG API directly, with a 10-second timeout.
3. The worker dispatches outbox work to the internal Python APIs (indexing to
   the RAG API; investigation and report runs to the Agent Runtime) and runs
   approved simulated actions in-process.
4. During a run, the Agent Runtime searches knowledge through the RAG API,
   reads simulated evidence from .NET internal routes, and posts progress
   events and results back to .NET. .NET validates them and persists the
   authoritative task, evidence, indexing, and audit state.
5. Every internal call authenticates with its caller's own token
   ([ADR 0008](../adr/0008-internal-service-authentication.md),
   [ADR 0016](../adr/0016-internal-call-paths-and-caller-tokens.md)) and
   carries correlation ID, tenant ID, request ID, and trace context. On Agent
   Runtime calls to .NET, the tenant must match the task's tenant.
6. Machine-readable contracts are committed under
   [`contracts/`](../../contracts/README.md)
   ([ADR 0013](../adr/0013-api-conventions-and-contract-snapshots.md));
   behaviour notes live in [`docs/api-contracts/`](../api-contracts/README.md).

Each deployed app receives only its own secrets/settings. Local `.env` files
are development conveniences and are ignored by Git; deployments should use
the platform's environment/secret mechanism. See
[`docs/plans/`](../plans/README.md) for phase gates and
[`docs/adr/`](../adr/README.md) for accepted and open decisions.
