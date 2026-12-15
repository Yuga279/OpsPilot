# Phase 1.1 — Architecture Hardening

## Goal

Resolve the foundation-level architectural risks identified in the architecture
review before Phase 2 RAG and Phase 3 incident workflows add persistent data,
cross-service calls, or tenant-facing endpoints. Keep OpsPilot as five
independently deployable applications and a .NET modular monolith.

Phase 1.1 hardens boundaries and developer workflow; it does not implement the
RAG ingestion, incident, investigation, approval, or remediation workflows.

## Decisions and implementation rules

1. **One embedding identity per Pinecone index.** Each index is bound to one
   provider, model, dimension, and configuration version. Embedding failures
   fail or retry the indexing job; they never switch provider/model. Rebuilds
   use a new index/configuration before traffic changes.
2. **Preserve typed model output across fallback.** Apply provider fallback
   after applying the same structured-output or tool binding to both models.
   Authentication, invalid-request, safety, and schema errors do not trigger
   provider fallback.
3. **Keep the .NET backend a modular monolith.** Organize features by business
   module inside the existing projects; do not create a service or project for
   each domain. Infrastructure owns persistence/runtime adapters;
   Integrations owns outbound service/provider clients.
4. **End the investigation graph at a proposal.** The Agent Runtime returns a
   typed proposal. The .NET API/worker own policy evaluation, approval state,
   simulated execution, verification, and audit. After the outcome, .NET may
   request a separate short report-generation run.
5. **Simulation and simulated evidence share a .NET owner.** The simulator
   exposes deterministic evidence reads and simulated actions against the
   same state. Python receives only allowlisted read-only evidence contracts.
6. **Authenticate service-to-service traffic.** Each internal caller uses a
   dedicated bearer token held only in its own server-side environment and
   the receiving service's environment. Health endpoints remain unauthenticated;
   tenant identity is accepted only from authenticated .NET context.
7. **Database schema changes are owned by the .NET API.** The worker never
   runs migrations; local database initialization and production migration
   artifacts use the same explicit database/server configuration.

## Work packages

### A. Architecture records and contracts

- Record decisions 1–7 as numbered ADRs with consequences and validation
  status.
- Clarify Domain, Application, Infrastructure, and Integrations project
  charters and introduce business-module folders when their first code lands.
- Move shared contract ownership to the repository root; keep human-readable
  integration guidance in `docs/api-contracts`.
- Update Phases 2, 4, and 5 so embedding identity, proposal/approval
  ownership, simulation, and evidence ownership agree.
- Move the original build prompt under `docs/requirements/`; explicitly note
  that the agreed React frontend supersedes its Vue starter references.

### B. Python service boundaries

- Give the RAG and Agent Runtime distinct import package names.
- Put each service's settings in an independently testable settings module;
  load local dotenv files relative to the service, use `SecretStr`, and expose
  cached settings accessors.
- Make RAG readiness validate only the explicitly selected embedding provider
  and its active model/key, plus Pinecone configuration. Readiness does not
  claim remote connectivity.
- Add unit tests for active-provider validation, auth rejection/acceptance,
  model fallback status handling, and structured/tool-bound model fallback.
- Lock the Python workspace and make launchers sync only when the lock or
  environment is out of date.

### C. .NET and browser foundations

- Use tagged ASP.NET Core health checks for liveness and SQL readiness.
- Add consistent ProblemDetails/exception handling and explicit frontend CORS.
- Remove HTTP-to-HTTPS redirection from the HTTP-only local profile; production
  HTTPS remains a hosting configuration decision.
- Keep user authentication/authorization and URL/API versioning gated on the
  Phase 1.2 identity and API-convention decisions; do not ship a fake
  production identity scheme in this foundation change.
- Enable strict TypeScript and keep browser configuration typed and public-only.
- Add focused tests for health/configuration boundaries rather than placeholder
  tests.

### D. Reproducible repository workflow

- Pin the .NET SDK; centralize build properties and NuGet package versions.
- Remove the Worker user-secrets identifier so its configuration has one
  documented local/deployment mechanism.
- Establish CI for .NET build/tests, frontend lint/build, Python lock sync/tests,
  and secret-free documentation checks.
- Centralize local service ports and use them from launch and verification
  scripts.
- Define root `contracts/`, `infrastructure/`, and `datasets/` ownership
  without adding unused runtime infrastructure or fabricated evaluation data.
- Record the API as schema migration owner and parameterize local SQL
  initialization.
- Remove confirmed unused placeholders and stray template assets/lockfiles;
  retain any dependency required transitively by SqlClient only when verified.

## Finding-to-work mapping

| Review finding | Phase 1.1 action |
|---|---|
| C1 | Decisions 1; provider-specific RAG config and readiness; Phase 2 contract |
| C2 | Decision 2; model wrapper supports structured output and tool binding |
| C3, H1 | Decision 3; project charters and module organization |
| C4 | Decision 4; update Phase 4/5 workflow boundaries and ADR |
| C5 | Decision 5; .NET Simulation/evidence ownership and ADR |
| C6 | Decision 6; authenticated internal-service boundary and tests |
| H2 | Tagged built-in ASP.NET health checks |
| H3 | ProblemDetails, exception handling, CORS; identity/versioning gated for Phase 3 |
| H4 | Remove local HTTP HTTPS-redirection warning |
| H5 | Replace empty test with focused health/config tests |
| H6 | Enable TypeScript strict mode and fix resulting errors |
| H7 | Unique Python packages, locked dependencies, no unconditional install |
| H8 | CI workflow for each independently buildable application |
| M1–M3 | Provider-aware, secret-safe, service-rooted cached settings |
| M4 | Shared port configuration and reduced launcher duplication |
| M5 | Root contract directory |
| M6 | `global.json`, `Directory.Build.props`, and `Directory.Packages.props` |
| M7 | Remove Worker UserSecrets configuration |
| M8 | Numbered ADRs |
| M9 | Requirements prompt under `docs/requirements` with React supersession note |
| M10 | Root infrastructure and datasets ownership/readme scaffolds |
| M11 | API-owned schema changes and configurable local SQL initialization |
| Low housekeeping | Remove only verified unused files; add repository formatting rules; type browser env |

## Acceptance criteria

- [x] Each Python service imports under a unique package name and loads its
  settings when started from outside its service directory.
- [x] RAG reports the active embedding provider/model without reporting a
  fallback between embedding spaces; missing active settings name only the
  missing variables.
- [x] Agent Runtime structured-output and tool-bound calls retain equivalent
  fallback behavior for transient OpenRouter failures; non-transient errors
  are surfaced.
- [x] Unauthenticated internal service calls are rejected; health endpoints
  stay available for local probes.
- [x] API and Worker expose shared liveness and SQL-readiness checks.
- [x] API errors use ProblemDetails, configured frontend origin passes CORS,
  and the local HTTP profile emits no HTTPS-redirection warning.
- [x] `dotnet test`, frontend strict build/lint, Python tests, and locked
  dependency checks pass locally and in CI. GitHub Actions run
  48571143378 on `main` at `0afb2537` (2026-12-10) passed the `dotnet`,
  `python`, `frontend` and `outbox-integration` jobs.
- [x] The all-app launcher and health verification continue to pass.
- [x] Local SQL initialization accepts an explicit server/database and the
  API is the documented migration owner.
- [x] No credential or actual `.env` file is added to Git.
- [x] External provider availability/pricing, actual Pinecone dimensions, and
  provider account connectivity remain explicitly unverified until separately
  validated.

## Deferred beyond Phase 1.1

- Tenant/user identity, role/resource authorization, audit, the outbox
  dispatcher, the first database migration, the OpenTelemetry baseline, and
  the frontend shell (Phase 1.2).
- Business endpoints (Phases 2–5).
- Real indexing/retrieval, Pinecone provisioning, namespace lifecycle, and
  embedding-dimension tests (Phase 2, after provider selection).
- Graph nodes, durable investigation state, SSE, approval execution, and
  recovery verification (Phases 4–5).
- Prometheus, Grafana, dashboards, and broad resilience evaluation
  (Phase 6). Production OIDC and mTLS remain post-MVP hosting decisions.

## Status

Complete. The combined CI gate passed on GitHub Actions on 2026-12-10 (run
48571143378, `main` at `0afb2537`): .NET build, tests and contract snapshots;
the locked Agent Runtime and RAG suites; the RAG evaluation and contract
check; frontend `npm ci`, lint, tests and build; and the SQL Server
integration tests.

Re-verified locally on 2026-12-15 on `feat/phase-5-approval-remediation`:
.NET 373 tests passed with SQL Server tests enabled; the locked Agent Runtime
sync and tests (78 passed, 3 opt-in skipped), the RAG tests (83 passed, 2
skipped), the RAG evaluation tests (13 passed) and the RAG contract check
passed; frontend lint, 72 tests and both the development and OIDC builds
passed on Node 26.14.0. The container build-and-probe job was not run
locally because Docker is not installed.

Known regression: `bf663021` changed the CI triggers on `main` to
`branches: -main`, which matches no branch, so CI has not run on `main`
since. `5c7f76af` restores `branches: [main]` but is not yet on `main`. Until
it is merged, CI runs only for pull requests whose own workflow file has the
fix.

External provider connectivity was verified separately (Phase 2 for
Pinecone and embeddings, Phase 4 for both Agent Runtime models).
