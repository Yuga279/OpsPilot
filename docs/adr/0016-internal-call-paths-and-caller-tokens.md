# ADR 0016: Internal call paths and caller tokens

- Status: accepted
- Date: 2026-12-10
- Related: extends [ADR 0008](./0008-internal-service-authentication.md)
- Plans: [Phase 2](../plans/phase-2-rag-mvp.md),
  [Phase 4](../plans/phase-4-incident-investigation.md)

## Context

ADR 0008 requires a bearer token per internal caller. So far only worker →
Python and Agent Runtime → RAG calls existed. Two more paths are needed:
interactive knowledge search must answer within a user's request, and the
Agent Runtime must read simulated evidence owned by .NET (ADR 0007) and report
progress and results back to .NET.

## Options considered

- **Search through the outbox and worker.** Durable, but asynchronous for an
  interactive request.
- **A synchronous proxy in the worker.** Puts the worker on a user request
  path.
- **Direct API → RAG search (chosen).**
- **Progress through a long-running worker request, or by the worker polling
  the Agent Runtime.** Ties the worker to run duration, or needs durable job
  state inside the Agent Runtime.
- **Agent Runtime callbacks to .NET internal routes (chosen).**

## Decision

| Caller → receiver | Token setting | Used for |
|---|---|---|
| Worker → RAG API | `DOTNET_WORKER_TO_RAG_TOKEN` (existing) | Indexing and vector deletion |
| Worker → Agent Runtime | `DOTNET_WORKER_TO_AGENT_TOKEN` (existing) | Starting investigation and report runs |
| Agent Runtime → RAG API | `AGENT_RUNTIME_TO_RAG_TOKEN` (existing) | Knowledge search during investigations |
| API → RAG API | `DOTNET_API_TO_RAG_TOKEN` (new) | Synchronous knowledge search with a 10-second timeout |
| Agent Runtime → API | `AGENT_RUNTIME_TO_API_TOKEN` (new) | Read-only simulated evidence, progress events, and results |

- .NET internal routes live under `/internal/v1/` and use a service-token
  authentication scheme that rejects user cookies.
- Every internal request carries correlation ID, request ID, tenant ID, W3C
  trace context, and `Idempotency-Key` for mutations.
- On Agent Runtime → API calls, the tenant must match the tenant of the task
  being reported; a mismatch is rejected.

## Consequences

- The .NET API also receives internal calls, so its internal routes are part
  of the security test suites.
- Each new token is added to the caller's and receiver's `.env.example` in
  the phase that introduces the path: API → RAG in Phase 2, Agent Runtime →
  API in Phase 4.
- `docs/architecture/deployment-boundaries.md` lists these paths.

## Validation

Not yet implemented. Verified by the Phase 1.2 service-token tests, the
internal-call tests in Phase 2 (API → RAG) and Phase 4 (Agent Runtime → API),
and the Phase 6 internal-authentication suite.

Phase 2 (2026-12-10): API → RAG search is implemented with
`DOTNET_API_TO_RAG_TOKEN` (caller `dotnet-api`) and a 10-second timeout. The
RAG API restricts each `/v1/` route to its callers and returns 403 to any
other authenticated caller; `test_v1_api.py` covers every disallowed pair,
and `RagClientTests` covers the headers .NET sends.

Phase 4 (2026-12-10): Agent Runtime → API uses `AGENT_RUNTIME_TO_API_TOKEN`
(caller `agent-runtime`) on `/internal/v1/simulation/evidence` and
`/internal/v1/tasks/{id}/events|result`, with tenant, correlation and request
context headers checked against the task. Worker → Agent Runtime
`POST /v1/investigations` accepts only `dotnet-worker`. The internal API
tests cover wrong or missing tokens, wrong callers, and a tenant that does
not own the task. Contract: `contracts/internal/opspilot-api-internal.v1.json`.
