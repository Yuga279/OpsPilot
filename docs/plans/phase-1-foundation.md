# Phase 1 — Foundation

## Goal

Provide a verified local development foundation for all five independently
runnable apps without starting feature implementation prematurely.

## Scope and work items

### Repository and app bootstrap

- Maintain the monorepo layers for React, .NET API, .NET worker, RAG API, and
  Agent Runtime.
- Keep the .NET business backend modular; do not create one service per
  domain.
- Give each deployable its own `.env.example`, local `.env`, launch command,
  dependency manifest, and health checks where applicable.
- Keep the frontend limited to public settings such as the .NET API origin;
  never put provider credentials in `VITE_*` variables.
- Keep local startup host-based on Windows without Docker.

### Prerequisites and local SQL

- Verify .NET 10 SDK, Python 3.12, pinned frontend Node.js/npm, and SQL
  Server connectivity.
- Initialize the local `OpsPilot` database and verify the API and worker can
  connect using their own SQL connection settings.
- Record the local SQL edition. The current development host uses SQL Server
  Express 2019; production database edition and hosting remain undecided.

### External AI and vector configuration

- Validate the intended OpenRouter models and their availability, limits,
  and cost for local development.
- Validate the embedding model/provider, returned vector dimensions, pricing,
  and compatibility with the chosen Pinecone index configuration.
- Validate Pinecone index existence, dimensions, metric, and connectivity.
- Plan one shared vector index per embedding configuration with
  tenant-specific namespaces; the index name is infrastructure configuration,
  while namespace selection is derived from trusted tenant context.
- RAG now selects one active embedding provider explicitly (Gemini by default;
  OpenRouter is an alternative, not a fallback). The provider/model remains a
  candidate until availability, dimensions, cost, and Pinecone compatibility
  are validated.
- Align RAG readiness with the active provider so it neither requires
  credentials for an unused provider nor passes without the active model.
- Keep Agent Runtime's OpenRouter primary and Gemini fallback settings in its
  own environment. The fallback handles transient connection, timeout,
  rate-limit, and server failures; verify model availability, account limits,
  and cost before relying on it.
- Never switch embedding models for an existing index. Agent LLM fallback is
  a separate, explicit transient-failure policy and must preserve output
  schemas/tools; never silently switch to an incompatible or paid model.
- Do not place API keys in Git, browser configuration, logs, or agent state.

### Service readiness and developer workflow

- Keep `/health/live` separate from `/health/ready`.
- Make readiness report missing setting names without exposing secret values.
- Verify the five apps independently, then verify the local all-app launcher.
- Record exact versions, commands, ports, failures, and actual results in the
  root setup guide.

## Ownership

| Concern | Owner |
|---|---|
| Local incident database connection and API health | .NET API |
| Durable job-store connection and worker health | .NET worker |
| Active embedding provider and Pinecone settings | RAG API |
| OpenRouter primary, Gemini fallback, and RAG endpoint settings | Agent Runtime |
| Public backend origin only | React frontend |
| Local startup orchestration | Developer scripts only; each app must also start alone |

## Acceptance criteria

- [x] Each app starts on its own and reports liveness.
- [x] API and worker readiness can open the local SQL database.
- [x] RAG required provider/index settings are present and its local
  configuration-readiness check passes.
- [x] Agent Runtime model settings are present and its local
  configuration-readiness check passes.
- [x] Agent Runtime fallback is explicitly configured and switches only on
  transient OpenRouter failures; authentication and invalid-request failures
  remain visible.
- [x] Verify external provider connectivity separately; local readiness does
  not make network calls.
- [x] The chosen embedding model's dimensions are checked against the provider;
  the live Gemini embedding call returned 3072 dimensions. On 2026-12-10,
  calls requesting `outputDimensionality=768` returned 768 dimensions
  (ADR 0004 follow-up).
- [x] The chosen embedding model's dimensions are checked against Pinecone
  before indexing any vectors: `opspilot-gemini-embedding-2-768-v1` is ready
  with dimension 768 and metric cosine (2026-12-10).
- [x] The Pinecone index provisioning and data-plane round trip are tested once;
  the live `opspilot` index is Ready, document upsert and cleanup pass, and
  the Gemini 3072D output is incompatible with the current 1024D index identity.
  Tenant
  namespace selection is defined from trusted `TenantId` and is not supplied
  by the frontend or model.
- [x] The per-app local environment files are ignored by Git; committed
  examples contain no secrets.
- [x] The .NET build/tests, frontend build/lint, and Python dependency checks
  have passed.
- [x] The all-app local launcher is acceptance-tested; all five liveness
  checks, API/worker SQL readiness, and both AI configuration-readiness checks
  passed locally.
- [ ] External provider costs, free-tier constraints, and model availability
  are validated; configuration alone does not establish access or pricing.

## Current checkpoint

The app shells, per-app environment templates, local launchers, SQL database,
and basic health endpoints exist. Local build/test and service liveness checks
have passed. OpenRouter, Gemini, and Pinecone settings are now present in the
owning app configuration files, and both AI apps pass their local
configuration-readiness checks. The all-app launcher and local service
readiness checks have now passed. The Agent Runtime's Gemini fallback is
configured for transient OpenRouter failures, but no live provider
connectivity, model availability and limits, Pinecone compatibility, or
embedding dimension validation has been established; therefore Phase 1 is not
yet complete.

The outstanding external validation gates Phase 2 (RAG) only. It does not
block Phase 1.2 (platform core) or Phase 3 (incident management).

## Out of scope

- Tenancy, development sign-in, roles, and the outbox (Phase 1.2).
- RAG ingestion or retrieval features (Phase 2).
- Incident CRUD (Phase 3).
- Production identity integration (OIDC); Phase 6 documents it as a
  production gap.
- Real infrastructure access or real remediation.
- Choosing production hosting or adding Docker.
