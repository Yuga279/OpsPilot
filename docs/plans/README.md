# OpsPilot implementation roadmap

## Objective

Deliver the local OpsPilot MVP as five independently runnable applications:

1. React + TypeScript + Vite frontend.
2. ASP.NET Core .NET 10 business API.
3. Python 3.12 FastAPI RAG API.
4. Python 3.12 FastAPI/LangGraph Agent Runtime.
5. .NET background worker for durable job dispatch.

The business backend remains a modular monolith. The worker dispatches
durable work from the SQL Server transactional outbox to the RAG API or Agent
Runtime, and runs approved simulated actions by invoking the .NET Simulation
module ([ADR 0026](../adr/0026-remediation-execution.md)). It does not own
business policy, LLM reasoning, approvals, or execution rules. The frontend
calls only the .NET API.

## Phase sequence and gates

| Phase | Outcome | Depends on | Exit gate |
|---|---|---|---|
| [1. Foundation](./phase-1-foundation.md) | Five independently runnable app shells, local SQL, environment validation, external integration prerequisites, and health checks. | None | Each app starts independently; SQL and external dependencies are explicitly checked; no credentials are committed. |
| [1.1 Architecture hardening](./phase-1.1-architecture-hardening.md) | Resolve boundary, configuration, typed-fallback, service-auth, build, and developer-workflow risks before feature work. | Phase 1 local foundation | Architecture decisions and foundations pass the Phase 1.1 checks; external provider/account validation remains separately tracked. |
| [1.2 Platform core](./phase-1.2-platform-core.md) | Shared capabilities every feature needs: persistence baseline, tenancy, development sign-in and roles, audit, outbox dispatch, request context and telemetry, API and contract conventions, test infrastructure, and the frontend shell. | Phase 1.1 | A signed-in user resolves to a tenant and role; cross-tenant access returns 404; an audited change's outbox message is delivered once to an authenticated Python endpoint under one trace; CI passes. |
| [2. RAG MVP](./phase-2-rag-mvp.md) | Tenant-isolated document ingestion, indexing, retrieval, citations, knowledge screens, and measured evaluation. | Phase 1.2; Phase 1 external provider validation | Upload a runbook and retrieve the expected passage with a citation that resolves to a stored chunk; evaluation meets the agreed thresholds. |
| [3. Incident management](./phase-3-incident-management.md) | Incident lifecycle with status rules, event history, audit, and React incident screens. | Phase 1.2 | Create, view, assign, and update incidents through the frontend; stale updates, invalid transitions, and cross-tenant access are rejected. |
| [4. Incident investigation](./phase-4-incident-investigation.md) | Simulated evidence and a bounded LangGraph investigation that ends in evidence-backed hypotheses and a typed proposal, with SSE progress. | Phases 2 and 3 | Investigate the simulated Payment API incident with valid evidence and citations; cancellation and agent restarts never leave a stuck task. |
| [5. Approval and remediation](./phase-5-approval-remediation.md) | .NET-owned policy, approval binding, idempotent simulated execution, deterministic verification, and the incident report. | Phase 4 | An Approver approves a simulated rollback bound to an exact action; it executes once and recovery is verified from measured simulated evidence. |
| [6. Reliability and evaluation](./phase-6-reliability-evaluation.md) | Monitoring stack, failure injection, end-to-end and security suites, and RAG and agent evaluation. | Phases 1.2–5 | Safe, auditable outcomes for failed dependencies, timeouts, duplicate requests, rejected approvals, and ambiguous actions, shown with test output, traces, and metrics. |

Do not start a phase until its dependencies and their acceptance gates are
satisfied.

### Why Phase 1.2 exists and how Phases 2 and 3 are ordered

The earlier plan had Phase 2 (RAG) depend on tenancy, sign-in, persistence,
and an outbox that only Phase 3 built, or that no phase built. Phase 1.2
builds these shared pieces once, before any feature work.

After Phase 1.2, Phases 2 and 3 are independent and may run in either order
or in parallel. Phase 3 needs no external AI provider, so it can start while
Phase 1's provider validation is finished; Phase 2 cannot start until that
validation is done. Phase 4 needs both. Phase numbers stay aligned with the
master build prompt.

## How each phase file is organized

Each phase file has the same sections: goal, entry criteria, decisions, work
items with endpoints and data, tests, an acceptance gate with a checklist,
exit artifacts, and out of scope.

Each row of a decision table links to the ADR in
[`docs/adr/`](../adr/README.md) that records it. The decisions for Phases
1.2–6 were accepted on 2026-12-10 as ADRs 0011–0030. The one open row, the
Phase 2 embedding identity, is recorded as an ADR 0004 follow-up once Phase
1's live validation selects it. Change an accepted decision only through a
new ADR that supersedes it, and update the phase table in the same change.
When a phase verifies a decision, add the evidence to that ADR's Validation
section.

## Requirements coverage

| Master build prompt section | Delivered in |
|---|---|
| §3–4 Stack, deployables, responsibility boundaries | Phases 1 and 1.1 |
| §5 Module A: Incident management | Phase 3 |
| §5 Module B: Knowledge management and RAG | Phase 2 |
| §5 Module C: Incident investigation | Phase 4 (graph to proposal); Phase 5 (policy, approval, execution, verification, and report steps, per ADR 0006) |
| §5 Module D: Simulated operational evidence | Phase 4; Phase 5 adds the state changes made by actions |
| §5 Modules E–G: Remediation, verification, report | Phase 5 |
| §6 Data model | Tenants, Users, AuditEvents, OutboxMessages: Phase 1.2. KnowledgeDocuments: Phase 2. Services, Incidents, IncidentEvents: Phase 3. InvestigationTasks, InvestigationEvents, IncidentEvidence, RootCauseHypotheses: Phase 4. RemediationPlans, Approvals, AgentActions: Phase 5. Supporting tables are listed in each phase. |
| §7 API contracts | Each phase lists its endpoints; conventions in Phase 1.2 |
| §8 Security | Phase 1.1 (service auth, secrets); Phase 1.2 (tenancy, roles); every phase (validation, isolation tests); Phase 6 (security suites, threat model) |
| §9 Observability | Phase 1.2 (OpenTelemetry, correlation, logs, `/metrics`); Phase 6 (Prometheus, Grafana, full metric set) |
| §10 Repository structure | Phase 1.1 |
| Product vision: alert ingestion | Not part of Module A; deferred beyond the MVP by [ADR 0021](../adr/0021-incident-model.md). Built in the [alert ingestion plan](./alert-ingestion.md) ([ADR 0035](../adr/0035-alert-ingestion.md), accepted 2026-12-18). |

## Cross-phase rules

- Keep all five applications independently startable and separately
  configurable. Use each application's own `.env.example` and local ignored
  `.env`; production deployments must inject that application's settings
  through the deployment platform.
- Keep secrets out of source, frontend bundles, logs, and LangGraph state.
- Keep the .NET API authoritative for tenant context, task lifecycle,
  policy, approvals, action records, and audit records.
- Commit machine-readable contract snapshots under
  [`contracts/`](../../contracts/README.md) and keep behaviour notes in
  [`docs/api-contracts/`](../api-contracts/README.md). Every internal request
  carries correlation, tenant, request, and trace context.
- Every new endpoint gets a role from the Phase 1.2 role matrix, a tenant
  isolation test, a role test, ProblemDetails errors, and an updated OpenAPI
  snapshot.
- Use deterministic functions for evidence collection, policy decisions,
  simulated action execution, and recovery verification. Use models for
  reasoning and language tasks only.
- Do not connect to production infrastructure or execute real remediation.
- Check provider, model, price, limits, dimensions, and compatibility before
  enabling integrations. Embeddings never fall back across provider/model
  identities; any Agent LLM fallback is explicit and schema-preserving.
- Merge only with CI green. A phase is complete only when every item in its
  acceptance checklist is ticked with evidence such as test output.
- Document decisions in [`docs/adr/`](../adr/README.md); keep unresolved
  choices visible until validated.

## Current checkpoint

The five application shells, separate environment templates, local launch
scripts, and SQL-backed API/worker health checks are present, and the
all-app launcher check has passed. The Pinecone embedding identity was
reconciled on 2026-12-10: `gemini/gemini-embedding-2/768/v1` with its own
768D cosine index, validated live (ADR 0004 follow-up). Provider cost and
exact quota limits remain open; Agent Runtime model rate limits are
recorded in ADR 0005 (2026-12-15). Phases 1.1, 1.2, 2, 3 and 5 are
**complete**; Phase 1.2's last item, the CI contract drift check, was closed
on 2026-12-15. Phase 4 has one open item: the browser walkthrough of its
acceptance gate with the real model (the Phase 6 Playwright smoke test covers
the same UI flow, but with the test model). Phase 6 is merged into `main`;
its monitoring item was closed on 2026-12-17 with Prometheus and Grafana in
Docker (ADR 0033), and its one open item, the live evaluation runs, is listed
in the [Phase 6 plan](./phase-6-reliability-evaluation.md). The decisions for Phases 1.2–6 are accepted as ADRs 0011–0030, and
the Phase 2 embedding identity is recorded as the ADR 0004 follow-up.

See the [Phase 1 plan](./phase-1-foundation.md) for the external validation
gates and the [Phase 1.1 plan](./phase-1.1-architecture-hardening.md) for
architecture hardening status.

## Production deployment planning

The [production deployment plan](./production-deployment.md) turns the
current local-first implementation into sequenced deployment work. It makes
the SQL Server-versus-D1 choice an explicit gate: retaining SQL Server
semantics is the recommended first-release path, while a D1 target is a
separate data-platform reimplementation rather than a configuration change.
That choice is superseded by [ADR 0032](../adr/0032-postgresql-data-plane.md):
the database is PostgreSQL.

## PostgreSQL migration

The [PostgreSQL migration plan](./postgresql-migration.md) replaces SQL Server
with PostgreSQL, following [ADR 0032](../adr/0032-postgresql-data-plane.md)
(accepted 2026-12-15). The database is provider-neutral: Render managed
PostgreSQL by default, any other PostgreSQL host by configuration. The code
is ported (2026-12-15); the acceptance gate's CI, staging, walkthrough and
second-provider checks remain. Hosts are described in the
[PostgreSQL provider guide](../operations/postgresql-providers.md).

## Architecture remediation

The [architecture remediation plan](./architecture-remediation.md) fixes the
defects and design gaps found in the 2026-12-11 architecture review: CI and
antiforgery bugs first, then use-case and aggregate boundaries in .NET, a
shared Python package, provider strategies, and a single frontend HTTP
client. It changes structure, not features.

## Alert ingestion

The [alert ingestion plan](./alert-ingestion.md) lets Prometheus Alertmanager
and Grafana alerts open incidents through a webhook with per-tenant ingestion
keys, one incident per alert group. It follows
[ADR 0035](../adr/0035-alert-ingestion.md), accepted on 2026-12-18, and was
built the same day; the PostgreSQL tests in CI and the live Grafana run remain.
Investigations still read simulated evidence; connecting them to real telemetry
is a separate plan.
