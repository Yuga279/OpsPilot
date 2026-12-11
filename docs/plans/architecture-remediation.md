# Architecture Remediation

## Goal

Fix the defects and design gaps found in the 2026-12-11 architecture review
of the backend, both Python services, the frontend, and CI. Keep the
five-application topology, the .NET modular monolith, and every accepted ADR
unless this plan names a superseding ADR.

The review found that the project-level structure is sound: Domain depends on
nothing, Application depends only on Domain, and the Python services already
expose `Embedder` and `VectorStore` ports with fakes. The problems are inside
the projects. Use cases live in controllers and worker handlers, a few
classes have grown past one responsibility, provider selection is spread
across `if`/`else` branches, and shared Python code is copied and has already
drifted.

This plan changes structure, not features. Every work package must keep
public behaviour, API contracts, and test results unchanged, except where a
work package exists to fix a bug.

## Entry criteria and sequencing

- The production-deployment work in the working tree (Dockerfiles, OIDC,
  antiforgery, R2 document store, `OpsPilot.Migrations`) is not yet
  committed. Work package A touches the same files: land A together with
  that work, or immediately after it.
- Work package A comes first. It fixes bugs and restores CI, which every
  later package depends on for its gate.
- After A, the backend (B, C, D), Python (E, F, G), and frontend (H)
  streams are independent and may run in parallel. I (contracts and docs)
  runs last.

| Package | Stream | Depends on | Size |
|---|---|---|---|
| A. Bugs and CI | All | None | S |
| B. Incident aggregate and use cases | .NET | A | M |
| C. Outbox and worker | .NET | A | M |
| D. .NET cross-cutting | .NET | A | S |
| E. Shared Python package | Python | A | S |
| F. RAG service | Python | E | M |
| G. Agent Runtime | Python | E | L |
| H. Frontend | Frontend | A | L |
| I. Contracts, ADRs, docs | All | B, F, G, H | S |

## Decisions

These decisions are **proposed** until the owner accepts them. Record each
one as an ADR (or an ADR amendment) in the same change as the code.

1. **No new .NET projects.** Phase 1.1 decision 3 stands. Use cases go into
   `OpsPilot.Application/<Module>/` and outbox storage moves into
   `OpsPilot.Infrastructure/Messaging/`, both of which already exist as
   charter owners.
2. **Application command handlers for writes, not a general repository
   layer.** Application defines narrow ports such as `IOutboxWriter`,
   `IOutboxStore`, and `IIncidentStore` where a use case needs them. Read-only
   queries may keep using EF directly. Do not wrap every table in a
   repository.
3. **The `Incident` aggregate owns its state changes.** Use private setters
   and intention-revealing methods. Do not introduce State-pattern classes;
   the transition tables are small enough to stay as `switch` expressions
   inside the aggregate.
4. **Validation returns results; exceptions are for faults.** Expected
   validation failures return a typed result that maps to ProblemDetails.
   Exceptions remain for unexpected faults and concurrency or uniqueness
   conflicts, which a single exception handler maps.
5. **One shared Python workspace package, `opspilot-common`.** It holds only
   cross-cutting code: internal-caller authentication, context-header checks,
   trusted-tenant dependency, settings helpers, and OpenTelemetry setup. It
   holds no business logic. Each service still builds and deploys on its own;
   each Dockerfile copies the package in.
6. **Provider choice is a Strategy, selected once at startup.** This applies
   to embedding providers in the RAG service and to the chat-model fallback
   chain in the Agent Runtime.
7. **Errors carry codes.** Python service errors are selected by a typed
   `code` field, never by matching message text.
8. **ADR 0014 is amended, not fully implemented.** Adopt TanStack Query
   (the review found the same loading, error, and abort code in five pages).
   Keep the existing hash router and plain CSS, split into per-feature files,
   and record why in a superseding ADR. Moving to React Router and Tailwind is
   not justified by any defect found.
9. **Frontend types are generated from the public OpenAPI snapshot.** Use
   `openapi-typescript`, with a CI check that the generated file is current.

## Work packages

### A. Bugs and CI

These are defects, not refactors. Fix them first.

- **CI never runs on `main`.** `.github/workflows/ci.yml:5` and `:8` set
  `branches: -main`, which YAML parses as the string `"-main"`. Change both
  to `branches: [main]`. Add an `actionlint` step so the workflow file is
  itself checked.
- **OIDC mutations miss the antiforgery header.** `Program.cs` now applies
  `CookieAntiforgeryFilter` globally, but only `src/api/client.ts` sends
  `X-OpsPilot-Antiforgery`. `knowledge/api.ts:34`, `investigation/api.ts:19`,
  `IncidentDetailPage.tsx:90`, and the sign-in call in `App.tsx:79` use raw
  `fetch`. Route all four through `api/client.ts`. Package H later replaces
  that file with the final HTTP client.
- **Migrations project not committed.** `backend/OpsPilot.Migrations/` is
  untracked, but the modified `OpsPilot.sln` and
  `scripts/Initialize-LocalDatabase.ps1` reference it. Commit it in the same
  change as those two files.
- **Duplicate migration number.** `002-incidents.sql` and
  `002-knowledge.sql` share a prefix. Rename them now, before the
  checksum-based runner records any filename as a migration ID. Keep the
  current apply order: `002-incidents.sql`, `003-knowledge.sql`,
  `004-investigations.sql`. Add a test that fails when two migration files
  share a numeric prefix.

Tests: a frontend test that every mutating helper sends the antiforgery
header in OIDC mode; the migration-prefix test; a CI run triggered by a PR
to `main`.

### B. Incident aggregate and use cases (.NET)

Trigger: `Incident.Status` has a public setter (`Incident.cs:15`), and
`IncidentsController.cs:249-270` mutates status, resolution, and reopen
fields directly. The PATCH handler is a `switch` on field name
(`IncidentsController.cs:197-296`), and the controller is 456 lines.

- Make `Incident` setters private. Add `Create(...)`, `Rename(...)`,
  `ChangeSeverity(...)`, `Assign(...)`, `TransitionManually(status, note,
  actor, now)`, and `TransitionBySystem(...)`. Each records its
  `IncidentEvent` and enforces its own invariants.
- Fold `TryGetManualTransition`, `CanSystemTransition`, and
  `ApplySystemTransition` into those two transition methods, so transition
  rules exist in exactly one place.
- Replace the static `ValidateText` that throws with a `Result` returned
  from the aggregate methods (decision 4).
- Add `OpsPilot.Application/Incidents/`: `CreateIncident`, `UpdateIncident`,
  and `ChangeIncidentStatus` handlers. `UpdateIncident` takes a typed patch
  and applies one aggregate method per present field. This removes the
  field-name `switch`.
- Move per-tenant number generation and its `Serializable` transaction into
  the `CreateIncident` handler behind an `IIncidentStore` port, implemented in
  Infrastructure.
- Use `TimeProvider` everywhere; remove direct `DateTimeOffset.UtcNow` from
  controllers.
- The controller then maps HTTP to the handler and the handler's result to a
  response, and nothing else.

Apply the same split to `KnowledgeController` (395 lines) and
`InternalTasksController` (299 lines) once the Incidents version is
reviewed. Each gets handlers in `Application/Knowledge/` and
`Application/Investigations/`.

Tests: aggregate unit tests for every allowed and rejected transition,
written before the refactor; existing `IncidentApiTests` and
`InternalApiTests` must pass unchanged.

### C. Outbox and worker (.NET)

Trigger: five controllers call `db.OutboxMessages.Add(...)` directly
(`InvestigationsController.cs:80`, `KnowledgeController.cs:140, 220, 327`,
`DiagnosticsController.cs:33`). `SqlOutboxStore` lives in the Worker and is
created with `new` on each batch (`Worker.cs:47`). `Worker.cs:85`
special-cases `"Diagnostics.Ping"` outside the handler registry.

- Add `IOutboxWriter` in Application. It enqueues a message on the caller's
  unit of work, so state change, outbox row, and audit row commit in one
  `SaveChanges`. Use-case handlers from package B call it; controllers no
  longer touch `OutboxMessages`.
- Add `IOutboxStore` (claim, complete, retry, dead-letter) in Application,
  and move `SqlOutboxStore` to `OpsPilot.Infrastructure/Messaging/`,
  registered through DI.
- Turn Diagnostics.Ping into an `IOutboxMessageHandler` and delete the
  special case.
- Build the handler map once at startup (`IReadOnlyDictionary<string,
  IOutboxMessageHandler>`), failing at startup on a duplicate or unknown
  message type.
- Split `Worker.cs` (226 lines) into the polling loop, an
  `OutboxDispatcher` (claim, dispatch, record outcome), and an
  `OutboxRetryPolicy` (backoff and dead-letter decision).
- Move `MaxAttempts`, poll delay, batch size, and lease duration into
  `OutboxOptions` (package D).
- Inject `IAuditWriter` instead of `new AuditWriter(db)` in the worker
  handlers (`KnowledgeHandlers.cs`, `InvestigationTaskTransitions.cs`,
  `InvestigationWatchdog.cs`).

Tests: dispatcher unit tests against a fake `IOutboxStore`; the existing
`SqlOutboxStoreTests` move with the class and still run in the
`outbox-integration` CI job.

### D. .NET cross-cutting

- **Options with validation.** Bind `RagClientOptions`,
  `AgentRuntimeClientOptions`, `InvestigationWatchdogOptions`, and the new
  `OutboxOptions` with `AddOptions<T>().Bind(...).ValidateDataAnnotations()
  .ValidateOnStart()`. Resolve each configuration key once (no repeated
  `x ?? y` lookups in `Worker.cs` and `Program.cs`).
- **Resilience.** Add `AddStandardResilienceHandler()` to the RAG and Agent
  Runtime HTTP clients, with retry limited to idempotent calls or calls that
  carry an idempotency key. Keep the outbox retry as the outer policy.
- **One error mapper.** Map `DbUpdateConcurrencyException`, SQL
  duplicate-key errors (2601 and 2627, now checked in both
  `KnowledgeController.cs:362` and `InternalSupport.cs`), and validation
  results in a single `IExceptionHandler` or ProblemDetails helper. Remove
  the repeated `new ProblemDetails { Status = 400, ... }` blocks.
- **Tenant filter.** Apply the global tenant query filter by iterating over
  entity types that implement `ITenantOwned`, instead of repeating
  `HasQueryFilter` per entity in `OpsPilotDbContext.cs`. Add a test that
  fails when an entity with a `TenantId` has no filter.
- Replace the `"dotnet-worker"` literal (`KnowledgeHandlers.cs:294, 365`)
  with the existing `ServiceActor` constant.

### E. Shared Python package

Trigger: the auth middleware, `_is_valid_service_token`, `_is_configured`,
and context-header checks are copied between `rag-service/.../main.py:107-134,
278-295` and `agent-runtime/.../main.py:70-124, 208-223`. The copies have
drifted: only RAG rejects an empty expected token, and the two return
different error shapes.

- Create `ai-platform/common/` as workspace package `opspilot-common`, added
  to `ai-platform/pyproject.toml` workspace members.
- Move into it: `InternalAuthMiddleware(callers, context_headers)`, the
  token check with the stricter RAG behaviour, a `trusted_tenant` FastAPI
  dependency, `is_configured`, a `ServiceSettings` base class, and
  `setup_tracing(service_name)`.
- Use one error envelope for both services.
- Update both services, both Dockerfiles, and the CI `uv sync` steps.

Tests: move the auth tests into `common/tests`. Both services' existing tests
must pass.

### F. RAG service

- **Provider strategy.** Define `EmbeddingProvider` (request payload,
  response parsing, required settings, base URL) with `GeminiProvider` and
  `OpenRouterProvider` registered in a dictionary. Remove the three branches
  at `embeddings.py:90`, `main.py:219`, and `settings.py:55-61`.
  `ProviderEmbedder` keeps only batching and dimension validation.
- **Typed errors.** Give `EmbeddingError` a `code` field. Replace the
  message matching at `embeddings.py:166` (`"does not match" in str(error)`)
  and `:187` (`"dimension mismatch" in str(error)`) with code checks.
- **Retries.** Add bounded retry with jitter for 429 and 5xx on embedding and
  Pinecone calls, using one shared policy. Retry each embedding batch on its
  own, so a late batch failure does not redo the earlier ones.
- **HTTP clients.** Create one long-lived `httpx.AsyncClient` per upstream at
  startup and close it at shutdown. Remove the per-call client at
  `embeddings.py:174`.
- **Dependency injection.** Replace the closure cache keyed by
  `id(configuration)` (`main.py:64, 85`) with FastAPI lifespan state and
  `Depends`. Read the tenant through `trusted_tenant` instead of raw
  `request.headers["X-Tenant-Id"]`.
- Move the readiness logic out of the `/health/ready` route into a
  `ReadinessChecker` built from the provider strategy.
- Move content decoding and SHA-256 hashing into the same `to_thread` call
  as parsing.

### G. Agent Runtime

- **Split `graph.py` (614 lines).** Keep `build_graph` and the state type in
  `graph.py`. Move each of the five nodes to `investigation/nodes/`, the LLM
  call-and-correction loop to `investigation/llm_step.py`, and event
  sequencing to `investigation/events.py`. Pass `tenant_id` through the
  `InvestigationRun` constructor instead of setting it after construction
  (`runner.py:212`).
- **Split `runner.py` (334 lines).** Add a `CheckpointRepository` protocol
  (`saver`, `is_retired`, `retire`) with a SQLite implementation that holds
  the raw SQL now at `runner.py:90, 133, 323`, plus an in-memory fake.
  Move client construction into a factory. `InvestigationRunner` keeps the
  task registry and run orchestration.
- **Fallback chain.** Replace `_FallbackRunnable` with
  `FallbackChain(models: list[NamedModel], is_retryable)`, taking provider
  names from configuration instead of the literals `"openrouter"` and
  `"gemini"`. Remove the try/except duplicated between `invoke` and
  `ainvoke_tracked`.
- **Typed protocols.** Add `ChatModel` and `EvidenceSource` protocols and
  replace `model: Any`, `graph: Any`, `checkpointer: Any`, and the duck-typed
  `getattr(..., "ainvoke_tracked")`.
- **Tracing.** Adopt `setup_tracing` from package E, extract `traceparent`
  into spans, and add a logging configuration.
- **Settings.** Make required secrets non-optional, add `gt=0` to timeouts,
  and add a validator for "fallback enabled requires a Gemini key". Remove
  the identity check `model_factory is not create_chat_model` from
  `main.py`.
- Declare the direct dependencies `aiosqlite`, `pydantic`, and `openrouter`
  in `agent-runtime/pyproject.toml`, and re-lock.

Tests: node tests run against fake `ChatModel` and `EvidenceSource`; runner
tests use the in-memory `CheckpointRepository`. Existing graph and
cancellation tests must pass unchanged.

### H. Frontend

- **One HTTP client.** Replace `api/client.ts` with `api/http.ts`. It
  handles the antiforgery header, JSON and `FormData` bodies,
  `AbortSignal`, and ProblemDetails parsing into one `ApiError`, and it
  returns typed data or throws. Delete `ApiError` in `knowledge/api.ts` and
  `InvestigationApiError` in `investigation/api.ts`.
- **Feature API modules.** Add `incidents/api.ts` and `dashboard/api.ts`, and
  move the inline fetches out of `IncidentDetailPage`, `IncidentListPage`,
  `IncidentCreatePage`, `DashboardPage`, and `App.tsx`.
- **Server state.** Add TanStack Query with `useIncidents`, `useIncident`,
  `useDashboard`, and the knowledge and investigation query hooks. Remove
  the hand-rolled loading, error, abort, and refresh-token state.
  `useTaskEvents` (SSE) stays as it is and invalidates queries on terminal
  events.
- **Session.** Extract `useSession()` and the sign-in flow out of `App.tsx`.
- **Resilience.** Add a top-level `ErrorBoundary`, and use `React.lazy` for
  the dashboard (`TrendChart`) and the investigation panel.
- **Types.** Generate `api/schema.d.ts` from
  `contracts/public/opspilot-api.v1.json` with `openapi-typescript`. Replace
  the hand-written types in `api/types.ts`, `knowledge/types.ts`, and
  `investigation/types.ts`. Narrow `severity`, `environment`, and `source`
  to their enum unions.
- **CSS.** Split the 2,722-line `App.css` into one file per feature plus a
  shared base. No visual change.
- **Lint.** Enable `react-hooks/exhaustive-deps`, `jsx-a11y`, and
  `no-explicit-any` in `.oxlintrc.json`.

Tests: `http.ts` (antiforgery, error parsing, abort), `routing.ts`, and the
incident and dashboard pages.

### I. Contracts, ADRs, and docs

- **Contract drift checks in CI.** CI now only checks that three of the four
  snapshots are valid JSON.
  - Add a .NET test that fetches `/openapi/v1.json` from the test host and
    compares it with `contracts/public/opspilot-api.v1.json` and the internal
    snapshot.
  - Add `export_openapi.py --check` for the Agent Runtime, matching the RAG
    service's.
  - Add a frontend check that the regenerated `schema.d.ts` has no diff.
- **ADRs.**
  - Supersede ADR 0014 per decision 8.
  - Add ADRs for decisions 2–7.
  - Update `docs/architecture/backend-project-charters.md` so `Messaging/`
    is listed under Infrastructure and use-case handlers are listed under
    Application.

## Finding-to-work mapping

| Review finding | Package |
|---|---|
| CI branch filter is the string `"-main"` | A |
| Two of three frontend HTTP helpers omit the antiforgery header | A, H |
| `OpsPilot.Migrations` untracked but referenced | A |
| Two `002-` migrations | A |
| `Incident.Status` public setter; controller mutates state | B |
| PATCH `switch` on field name (OCP) | B |
| Fat controllers (456, 395, 299 lines) inject `DbContext` | B |
| Validation by thrown exception | B, D |
| Controllers write outbox rows directly | C |
| `SqlOutboxStore` in Worker, created with `new` | C |
| `Diagnostics.Ping` special case (OCP) | C |
| `Worker.cs` mixes polling, retry, dispatch, HTTP (SRP) | C |
| `new AuditWriter(db)` in handlers (DIP) | C |
| Options built by hand, not validated at startup | D |
| No HTTP resilience on outbound .NET clients | D |
| Duplicated ProblemDetails and duplicate-key handling | D |
| Tenant filter repeated per entity | D |
| Copied Python auth and settings code that has drifted | E |
| Embedding provider `if`/`else` in three places (OCP) | F |
| Errors selected by matching message text | F |
| No retries on RAG outbound calls | F |
| Per-call `AsyncClient`; cache keyed by `id()` | F |
| `InvestigationRun` god object; `runner.py` raw SQL (SRP) | G |
| Fallback hard-coded to two providers | G |
| `Any`-typed model, graph, checkpointer (DIP) | G |
| No tracing in Agent Runtime | E, G |
| Missing direct dependencies in Agent Runtime | G |
| Server state hand-rolled in five pages | H |
| Hand-written frontend types | H, I |
| No error boundary or code splitting | H |
| 2,722-line global CSS | H |
| Three of four contracts not checked against code | I |
| ADR 0014 does not match the code | I |

## Acceptance criteria

- [ ] A pull request to `main` triggers every CI job, and all jobs pass.
- [ ] In OIDC mode, every mutating request from the frontend carries the
  antiforgery header; a test proves it.
- [ ] A fresh clone builds the solution and initializes a database with
  `OpsPilot.Migrations`; no two migration files share a prefix.
- [ ] No code outside the `Incident` aggregate can change an incident's
  status; aggregate tests cover every allowed and rejected transition.
- [ ] No controller references `OutboxMessages` or constructs
  `ProblemDetails` for validation.
- [ ] The worker has no message-type special case, and the dispatcher is
  unit tested without SQL Server.
- [ ] The API and worker fail at startup when a required option is missing.
- [ ] RAG and Agent Runtime import authentication from `opspilot-common`;
  neither defines its own token check.
- [ ] Adding an embedding provider requires adding one class and one registry
  entry, and no change to `ProviderEmbedder`, readiness, or settings code.
- [ ] No Python error is selected by matching message text.
- [ ] No production file in `opspilot_agent` exceeds 300 lines, and no node
  or runner parameter is typed `Any`.
- [ ] One trace spans .NET, the worker, the Agent Runtime, and the RAG
  service for an investigation run.
- [ ] No frontend component calls `fetch` directly; the frontend's API types
  are generated, and CI fails when they are stale.
- [ ] All four contract snapshots are checked against running code in CI.
- [ ] Every existing test passes, and public API responses are unchanged.
- [ ] ADRs for decisions 2–9 are recorded, and the backend charters are
  updated.

## Out of scope

- New .NET projects, a message broker, or splitting any deployable.
- A repository for every entity, or State-pattern classes for incident
  status.
- Moving to React Router or Tailwind CSS (see decision 8).
- New features, endpoints, or contract changes beyond those needed to fix a
  listed defect.
- A shared LangGraph checkpointer for multiple Agent Runtime instances; it
  stays an open decision in the ADR index.

## Risks

- **Overlap with uncommitted deployment work.** Packages A and E change files
  that the deployment work also changes (`Program.cs`, `client.ts`,
  Dockerfiles). Land them in order, not in parallel branches.
- **Behaviour drift during refactoring.** B, C, and G move logic that is
  covered mainly by integration tests. Write the aggregate, dispatcher, and
  node unit tests first, against the current behaviour.
- **Retry duplication.** Adding HTTP retries (D, F) on top of outbox retries
  can multiply attempts. Retry only idempotent calls, and cap the total
  attempts per message.

## Status

Proposed on 2026-12-11. Not started. Decisions 1–9 await owner acceptance.
