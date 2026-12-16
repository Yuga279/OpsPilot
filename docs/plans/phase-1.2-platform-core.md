# Phase 1.2 — Platform core

## Goal

Build, once, the shared capabilities that every feature phase depends on:
persistence conventions, tenancy, development sign-in and roles, audit,
outbox dispatch, request context and telemetry, API and contract conventions,
test infrastructure, and the frontend shell.

Without this phase, Phase 2 (RAG) would need tenancy, sign-in, persistence,
and an outbox that the earlier plan built only in Phase 3 or not at all, and
each feature phase would invent its own version of these pieces. Phase 1.1
already delivered health checks, ProblemDetails, CORS, internal bearer
tokens, Python boundaries, pinned builds, and CI; this phase builds on them.

## Entry criteria

- Phase 1.1 accepted, including its CI gate.
- The decisions below are recorded as accepted ADRs (2026-12-10).
- Phase 1's external provider validation is not required here; it gates
  Phase 2.

## Decisions

All rows were accepted on 2026-12-10 and are recorded in the linked ADRs.
Change one only through a new ADR that supersedes it, and update this table in
the same change.

| Decision | Choice | ADR |
|---|---|---|
| Development sign-in | Cookie sign-in with a seeded-user picker, registered only in Development when `DevAuth__Enabled=true`; startup fails if it is enabled in any other environment. Cookies also work for browser SSE, which cannot send an `Authorization` header. OIDC replaces it for deployed environments. | [ADR 0011](../adr/0011-development-authentication.md) |
| Identity claims | User ID, tenant ID, and role. A later OIDC provider must supply the same claims. | [ADR 0011](../adr/0011-development-authentication.md) |
| Browser access | Keep Phase 1.1's explicit CORS origin and allow credentials for that origin only. State-changing requests carry an antiforgery token header. | [ADR 0011](../adr/0011-development-authentication.md) |
| Tenancy | Each user belongs to one tenant. The tenant comes only from the signed-in principal. Tenants are created by the development seed only. | [ADR 0012](../adr/0012-tenancy-and-roles.md) |
| Roles | Viewer, Engineer, Approver, Admin; one role per user (matrix below). | [ADR 0012](../adr/0012-tenancy-and-roles.md) |
| Public API versioning | Keep the prompt's `/api/...` paths as version 1 and publish the OpenAPI document as `v1`. A breaking change adds `/api/v2/...` for the affected routes. Python internal routes use a `/v1/` prefix. | [ADR 0013](../adr/0013-api-conventions-and-contract-snapshots.md) |
| Contract generation | Producers generate OpenAPI; snapshots are committed under `contracts/`; consumers generate .NET clients and TypeScript types from them; CI fails when a snapshot is stale. | [ADR 0013](../adr/0013-api-conventions-and-contract-snapshots.md) |
| Frontend libraries | React Router, TanStack Query for server state, Tailwind CSS with a small shared component set, Vitest with React Testing Library. Closes the pending ADR item. | [ADR 0014](../adr/0014-frontend-libraries.md) |
| Integration-test database | A disposable database per test run on the configured SQL Server, created, migrated, and dropped by the test fixture. CI uses a SQL Server service container; local development stays Docker-free. | [ADR 0015](../adr/0015-test-strategy-and-failure-injection.md) |

### Role matrix

Recorded in [ADR 0012](../adr/0012-tenancy-and-roles.md).

| Capability | Viewer | Engineer | Approver | Admin |
|---|:-:|:-:|:-:|:-:|
| Read incidents, knowledge, investigations, evidence, hypotheses, and reports | ✓ | ✓ | ✓ | ✓ |
| Create and update incidents, upload documents, start and cancel investigations, request remediation, view audit history | | ✓ | ✓ | ✓ |
| Approve or reject remediation requested by someone else | | | ✓ | |
| Manage users and roles, delete and re-index documents, reset the simulation (Development only) | | | | ✓ |

Each later phase maps every new endpoint to one row of this matrix.

## Work items

### Persistence baseline

- One `OpsPilotDbContext` in Infrastructure with one SQL schema per module:
  `tenancy`, `audit`, and `messaging` now; `knowledge`, `incidents`,
  `investigations`, `simulation`, and `remediation` as phases add them.
  Entity configurations live in module folders (ADR 0009).
- The first EF Core migration and a local migration script, applied only by
  the API's tooling (ADR 0010).
- Conventions: UUID keys from EF Core's SQL Server sequential GUID
  generation; UTC timestamps set by a save interceptor that uses
  `TimeProvider`; `rowversion` concurrency tokens on mutable aggregates;
  `TenantId` on every tenant-owned entity.
- A global tenant query filter on every tenant-owned entity, driven by the
  current principal. An architecture test fails when a tenant-owned entity
  lacks the filter.
- A development seed command that never runs on normal startup: a demo tenant
  with one user per role, and an isolation-test tenant with its own Engineer
  and Viewer.

### Tenancy, sign-in, and authorization

- `Tenants` and `Users` (tenant, display name, email, role, active flag).
- Development sign-in per the decision: `POST /api/dev/sign-in` (seeded-user
  picker) and `POST /api/auth/sign-out`, using an HttpOnly, SameSite=Strict
  cookie.
- Secure by default: a fallback authorization policy requires a signed-in
  user; health and sign-in endpoints opt out explicitly. Named policies follow
  the role matrix.
- Tenant-owned resources outside the caller's tenant return 404, not 403, so
  their existence is not revealed. The API ignores any client-supplied
  tenant ID.
- Endpoints: `GET /api/me`; `GET /api/users` (assignee and approver pickers);
  Admin-only `POST /api/users` and `PATCH /api/users/{id}` (role, active
  flag).
- Document the OIDC replacement boundary: only the authentication handler
  changes; the claims contract and policies stay.

### Audit

- `AuditEvents`, append-only: tenant, actor type (User, System, Service),
  actor ID, action, resource type and ID, UTC time, correlation ID, and
  redacted details.
- An audit writer that joins the business transaction. No update or delete
  path exists, and a test enforces this.
- Record sign-in, sign-out, user and role changes, and denied authorization
  attempts now; feature phases add their own actions.
- Business timelines such as `IncidentEvents` (Phase 3) stay separate from
  audit; one change can write both.

### Transactional outbox and worker dispatch

- `OutboxMessages`: type, tenant, payload, correlation ID, `traceparent`,
  created and available times, attempts, lock owner, lease expiry, status
  (Pending, Processing, Succeeded, DeadLettered), and a redacted last error.
- The business change and its outbox row commit in one transaction.
- The worker claims batches atomically using row locks that skip rows held by
  other workers. Leases expire, so a crashed worker's messages are retried.
- Exponential backoff with jitter; dead-letter after 5 attempts;
  unknown message types dead-letter immediately.
- Delivery is at-least-once: handlers are idempotent and pass the message ID
  downstream as `Idempotency-Key`.
- Metrics for pending, processing, and dead-lettered counts and for dispatch
  latency.
- A `Diagnostics.Ping` message type, enabled only in Development and tests,
  proves the path end to end.

### Internal service calls and request context

- Every internal request carries `X-Correlation-Id`, `X-Request-Id`,
  `X-Tenant-Id`, W3C `traceparent`, the caller's bearer token (ADR 0008), and
  `Idempotency-Key` for mutations. Python services reject internal requests
  that lack them.
- .NET: typed `HttpClient`s in Integrations with the standard resilience
  handler (timeouts, transient retries, circuit breaker) and a delegating
  handler that adds the context headers.
- .NET internal routes live under `/internal/v1/` with a separate
  service-token authentication scheme that rejects user cookies. Each phase
  that introduces a new caller adds its token pair: API → RAG in Phase 2,
  Agent Runtime → API in Phase 4.
- A Development/test-only diagnostic endpoint on each Python service echoes
  the received context so propagation can be tested.

### Observability baseline (moved forward from Phase 6)

- OpenTelemetry tracing and metrics in .NET (ASP.NET Core, HttpClient, SQL
  client) and Python (FastAPI, httpx). Trace context travels from the API
  through the outbox row and the worker to Python and back through callbacks.
- Structured logs with correlation, tenant, and trace IDs. Never log secrets,
  prompts, document text, or raw evidence.
- A Prometheus-compatible `/metrics` endpoint on each backend service. Use
  the console exporter in Development; the OTLP endpoint is configurable.
- Phase 6 adds Prometheus, Grafana, dashboards, and the full metric set.

### API conventions

- A catalogue of ProblemDetails `type` values (Phase 1.1 added the handler);
  validation errors list fields (FluentValidation).
- Paging: `page` and `pageSize` (default 25, maximum 100) with a total count.
- Concurrency: `ETag` from `rowversion`; `PATCH` requires `If-Match`; 412 on a
  mismatch and 428 when it is missing.
- Idempotency: side-effecting `POST`s named by later phases accept
  `Idempotency-Key`, enforced by a unique constraint on the owning table.
- Options are validated at startup.

### Contracts and test infrastructure

- Commit OpenAPI snapshots: `contracts/public/opspilot-api.v1.json` and one
  per Python service under `contracts/internal/`. Generate .NET clients and
  frontend types from them; CI fails on drift.
- Add an API integration-test project (WebApplicationFactory with the
  disposable test database) and architecture tests for layer and module
  rules (ADR 0009).

### Frontend shell

- Structure: `src/app` (router, providers, layout), `src/api` (HTTP client
  and generated types), `src/config` (the existing typed configuration),
  `src/features/*`, and `src/shared`.
- The HTTP client sends credentials and the antiforgery header and turns
  ProblemDetails into typed errors.
- App layout with navigation placeholders (Incidents, Knowledge, Approvals,
  Audit); a development user switcher showing user, tenant, and role; shared
  loading, empty, error, 401, 403, and 404 states. Route guards follow the
  role matrix for usability only; the server enforces access.
- Vitest and React Testing Library, with a first test for the shell.

## Suggested build order

1. Persistence baseline, tenancy, sign-in, and authorization.
2. Audit, API conventions, and the integration-test project.
3. Outbox and worker dispatch.
4. Internal calls, request context, and telemetry.
5. Contract snapshots and generation.
6. Frontend shell.

## Tests

- The tenant filter exists on every tenant-owned entity; a cross-tenant
  `PATCH /api/users/{id}` returns 404.
- Every endpoint, called with each role, returns the expected status.
- Development sign-in is unavailable outside Development, and startup fails
  if it is enabled there.
- Audit rows commit with the change and cannot be updated or deleted.
- Outbox: atomic write with the change; SQL Server integration tests exercise
  competing claims, lease recovery, retry attempt bounds, stale-owner fencing,
  and dead-letter behavior after the maximum attempts.
- Internal routes: a missing or wrong token returns 401; a user cookie is
  rejected; context headers propagate end to end.
- The contract drift check fails on a stale snapshot.

## Acceptance gate

A seeded Engineer signs in through the frontend and sees their user, tenant,
and role. A request for another tenant's resource returns 404, and a Viewer is
refused an Engineer action with 403. An audited change and a
`Diagnostics.Ping` outbox message commit together; the worker delivers the
message once to a Python service's authenticated diagnostic endpoint, and one
trace spans the API, worker, and Python service. Killing the worker
mid-dispatch leads to redelivery after the lease expires and exactly one
successful handling. CI passes.

- [x] Decisions accepted and recorded as ADRs 0011–0015.
- [x] First migration, tenant filter, and seed command in place.
- [x] Sign-in, role policies, and user endpoints pass the role and isolation
  tests.
- [x] Audit writer and its append-only test in place.
- [x] Outbox SQL integration tests cover concurrent claims, lease expiry,
  retry attempts, stale-owner fencing, and dead-letter behavior.
- [x] W3C trace-parent continuity is asserted at API-to-outbox, worker-to-RAG,
  and Python server-span boundaries; OTLP export is configurable.
- [x] Contract snapshots committed.
- [x] CI contract drift check active. Evidence (2026-12-15): `ContractSnapshotTests`
  compares the generated .NET public and internal documents with the committed
  snapshots in `dotnet test`; `export_openapi.py --check` does the same for the RAG API
  and the Agent Runtime in the CI python job.
- [ ] Follow-up, not done: generate .NET clients and frontend types from the
  snapshots. `frontend/opspilot-web/src/api/types.ts` is still hand-written, so
  frontend types can drift from the contract without CI noticing.
- [x] Frontend shell with sign-in, user switcher, and shared states.
- [x] Remote CI green with the SQL Server integration job (local suites green;
  [GitHub Actions run](https://github.com/Yuga279/OpsPilot/actions/runs/48528670932)).

## Exit artifacts

- Validation evidence added to the ADRs linked above.
- DbContext, first migration (tenancy, audit, messaging), and seed command.
- Sign-in, authorization policies, and user endpoints.
- Audit writer and outbox dispatcher.
- Context propagation and the .NET service-token scheme.
- Telemetry baseline.
- Contract snapshots, generated clients and types, and the drift check.
- Integration-test project and architecture tests.
- Frontend shell.

## Out of scope

- Knowledge, incident, investigation, and remediation features.
- Production OIDC, mTLS, and hosting.
- Prometheus, Grafana, and dashboards (Phase 6).
