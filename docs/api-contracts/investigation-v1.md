# Investigation contract v1 (Phase 4)

Status: build contract for [Phase 4](../plans/phase-4-incident-investigation.md).
Decisions: ADR 0005, 0006, 0007, 0016, 0023, 0024. This file fixes the
identifiers, routes, payloads and tables that the .NET API and worker, the
Agent Runtime and the React UI share. Change it before changing code.

JSON on internal routes is `snake_case`; JSON on public routes is
`camelCase` (ASP.NET defaults). Enums travel as strings. Times are ISO 8601
UTC.

## 1. Shared identifiers

| Name | Value |
|---|---|
| Outbox message type | `Investigation.Start`, payload `{ "taskId": "<guid>" }` |
| Task kinds | `Investigate` (Phase 5 adds `Report`) |
| Task statuses | `Queued`, `Dispatched`, `Running`, `Succeeded`, `Failed`, `Cancelled`, `TimedOut`. Active = `Queued`, `Dispatched`, `Running`. |
| Graph steps (order) | `TRIAGE`, `COLLECT_EVIDENCE`, `RETRIEVE_KNOWLEDGE`, `GENERATE_HYPOTHESES`, `PROPOSE_REMEDIATION` |
| .NET-owned steps (UI shows pending until Phase 5) | `EVALUATE_POLICY`, `AWAIT_APPROVAL`, `EXECUTE_ACTION`, `VERIFY_RECOVERY`, `GENERATE_REPORT` |
| Evidence operations / kinds | `Health`, `Latency`, `ErrorRate`, `DbPool`, `Deployments`, `Logs`; .NET adds `KnowledgeReference` |
| Action allowlist | `RestartService`, `ScaleDeployment`, `RollbackDeployment` |
| Hypothesis statuses | `Supported`, `Unverified` |
| Event types | `StepStarted`, `StepCompleted`, `StepFailed`, `EvidenceCollected`, `KnowledgeRetrieved`, `ModelFallback`, `OutputRejected`, `CancellationObserved` |
| Error codes | `agent_unreachable`, `agent_rejected`, `model_unavailable`, `invalid_model_output`, `limit_exceeded`, `deadline_exceeded`, `evidence_unavailable`, `knowledge_unavailable`, `result_rejected`, `watchdog_timeout`, `internal_error` |
| Simulation scenario | `payment-db-pool-exhaustion` |
| Service keys | `payment-api`, `order-api`, `inventory-api`, `notification-api` |

## 2. Caller tokens and configuration (ADR 0016)

| Caller → callee | `X-Service-Name` | Token setting (both sides use this name) |
|---|---|---|
| .NET worker → Agent Runtime | `dotnet-worker` | `DOTNET_WORKER_TO_AGENT_TOKEN` (exists) |
| Agent Runtime → RAG API | `agent-runtime` | `AGENT_RUNTIME_TO_RAG_TOKEN` (exists) |
| Agent Runtime → .NET API | `agent-runtime` | `AGENT_RUNTIME_TO_API_TOKEN` (new) |

New settings:

- .NET API: `AGENT_RUNTIME_TO_API_TOKEN` (also `ServiceTokens:AgentRuntimeToApi`).
  `/internal/*` is refused (401) when it is not configured.
- .NET worker: `AGENT_RUNTIME_URL` (exists), `DOTNET_WORKER_TO_AGENT_TOKEN`
  (exists), `Investigations:WatchdogSilenceSeconds` (default 120),
  `Investigations:RunDeadlineMinutes` (default 10).
- Agent Runtime: `DOTNET_API_URL` (default `http://localhost:5270`),
  `AGENT_RUNTIME_TO_API_TOKEN`, `CHECKPOINT_DB_PATH` (default
  `<service root>/.data/checkpoints.sqlite`, git-ignored),
  `LLM_NODE_TIMEOUT_SECONDS` (default 60).

Every internal request carries `Authorization: Bearer <token>`,
`X-Service-Name`, `X-Tenant-Id`, `X-Correlation-Id`, `X-Request-Id`, and
on POST `Idempotency-Key`. `traceparent` is sent on every request; the
Agent Runtime requires it, the .NET internal routes accept it when present.
Missing context → 400. A tenant header that does not own the task → 404.

## 3. Worker → Agent Runtime

### `POST /v1/investigations` (caller `dotnet-worker`)

```json
{
  "task_id": "guid",
  "attempt": 1,
  "next_sequence": 1,
  "deadline_utc": "2026-12-10T12:10:00Z",
  "incident": {
    "id": "string (the incident GUID)", "number": "INC-000001", "title": "…", "description": "…",
    "severity": "High", "environment": "Production",
    "service_key": "payment-api", "created_at_utc": "…"
  },
  "services": [{ "key": "payment-api", "name": "Payment API" }],
  "limits": {
    "recursion_limit": 25, "max_evidence_loops": 1, "llm_node_timeout_seconds": 60,
    "evidence_call_timeout_seconds": 10, "max_llm_calls": 8
  }
}
```

Responses: `202 { "task_id", "state": "accepted" | "running" | "completed" }`.
Idempotent by `task_id`: a run of the same `attempt` already in this
process → `running`; a higher `attempt` cancels that run and resumes from
the checkpoint (`accepted`); a stored checkpoint that has not finished →
resume from it (`accepted`); a finished checkpoint whose result was never
acknowledged → re-post the stored result callback (`completed`); a task whose
result .NET acknowledged → `completed` with no re-post (the checkpoint is
deleted after the acknowledgement and a tombstone row is kept; a different
tenant → 409). `next_sequence` is the first event sequence the runtime may
use (one more than the highest sequence .NET stored). Only incident `id`
and `title` are required; the other incident fields may be `null`. 400
invalid body (with `invalid_fields`, not FastAPI's 422), 401/403 caller,
409 tenant mismatch, 503 not configured.

## 4. Agent Runtime → .NET internal API (caller `agent-runtime`)

All three routes check that the task exists for `X-Tenant-Id` and is active
(`Dispatched` or `Running`); otherwise 409 `{ "error": { "code": "task_not_active" } }`
(the runtime stops the run when it sees this).

### `POST /internal/v1/simulation/evidence` (header `X-Task-Id`)

```json
{ "service": "payment-api", "operation": "DbPool", "window_minutes": 60, "query": null }
```

`window_minutes` 5–240 (default 60). `query` is only for `Logs` (≤ 200 chars,
case-insensitive substring). Response 200:

```json
{
  "evidence_id": "guid", "kind": "DbPool", "service": "payment-api",
  "window_start_utc": "…", "window_end_utc": "…", "captured_at_utc": "…",
  "summary": "Pool utilization 100% (max 100%), 42 waiting requests",
  "result": { … operation-specific, see section 6 … }
}
```

Idempotent: the same task, operation, service, window and query return the
same evidence row and ID. Unknown service → 404; unknown operation → 400.
Read-only: never changes simulation state.

### `POST /internal/v1/tasks/{taskId}/events`

```json
{
  "sequence": 3, "type": "StepCompleted", "step": "TRIAGE",
  "occurred_at_utc": "…",
  "payload": { "provider": "openrouter", "model": "openai/gpt-4o-mini", "message": "…" }
}
```

`payload` ≤ 16 KB, no prompts, model input, or credentials. Response 200
`{ "stored": true|false, "cancellation_requested": true|false }` (`stored`
is false for a sequence already stored). The first event moves the task
from `Dispatched` to `Running`. Every event sets `LastEventAtUtc`, and
`StepStarted` sets `CurrentStep`.

### `POST /internal/v1/tasks/{taskId}/result`

```json
{
  "outcome": "Succeeded" | "Failed" | "Cancelled",
  "error_code": null, "error_message": null,
  "triage": { "category": "…", "suspected_services": ["payment-api"], "severity_assessment": "High", "summary": "…" },
  "hypotheses": [{
    "rank": 1, "title": "…", "statement": "…", "confidence": 0.82,
    "supporting_evidence_ids": ["guid"], "cited_chunk_ids": ["docId:1:3"]
  }],
  "proposal": {
    "action_type": "RollbackDeployment", "target_service": "payment-api",
    "environment": "Production", "parameters": { "to_version": "2.3.1" },
    "rationale": "…", "addresses_hypothesis_rank": 1
  },
  "proposal_rejected": false,
  "proposal_rejection_reason": null,
  "model_usage": [{ "step": "TRIAGE", "provider": "openrouter", "model": "…", "fallback": false }]
}
```

When the runtime itself drops a proposal (action not allowlisted, unknown
target, invalid parameters) it sends `proposal: null`,
`proposal_rejected: true` and a short `proposal_rejection_reason` (no model
text). A hypothesis whose supporting evidence was all removed is sent with
`supporting_evidence_ids: []`; .NET stores it `Unverified`.

Incident `description` and `service_key` in `POST /v1/investigations` may be
`null`.

409 bodies on internal routes carry `error.code`: `task_not_active` means
stop the run; `concurrency_conflict` means retry the same request (.NET
retries internally first, so this is rare).

.NET validates again (ADR 0024): evidence IDs not issued for this task and
chunk IDs not in `KnowledgeChunks` for the tenant are removed and logged; a
hypothesis left with no supporting evidence is stored `Unverified`; a
proposal whose `action_type` is not allowlisted, or whose target service is
unknown, is dropped and the task's `ErrorCode` is not changed (the result is
still stored, with `proposalRejected: true`; the runtime's own
`proposal_rejected` also sets it). For each valid cited chunk .NET
stores one `KnowledgeReference` evidence row. Response 200
`{ "status": "Succeeded" }`. A second result for a finished task → 200 with
the stored status and no change.

## 5. Public API (cookie auth)

| Method and path | Role | Response |
|---|---|---|
| `POST /api/incidents/{id}/investigations` | Engineer | `Idempotency-Key` header required (≤ 100 chars; missing → 400 `idempotency-key-required`). 202 `TaskResponse` + `Location: /api/tasks/{taskId}`. Same key → same task, 202. 409 `investigation-active` if a task is active; 409 `invalid-transition` from other incident statuses. Rate limit `investigation-start`: 10/min per user (429). |
| `GET /api/incidents/{id}/investigations` | Viewer | `{ items: TaskResponse[] }`, newest first. |
| `GET /api/tasks/{taskId}` | Viewer | `TaskResponse`. |
| `GET /api/tasks/{taskId}/events` | Viewer | `text/event-stream`. Replays stored events with sequence > `Last-Event-ID` header (or `?lastEventId=`), then polls the database every 1 s. Each event: `id: <sequence>`, `event: <type>`, `data: InvestigationEventResponse` JSON. Heartbeat comment `: hb` every 15 s. After the task is terminal and all events are sent, sends `event: end` with `data: TaskResponse` and closes. At most `Investigations:MaxStreamsPerUser` (default 5) open streams per user per API instance; beyond that 429 `too-many-streams`. |
| `GET /api/tasks/{taskId}/events/list` | Viewer | `{ items: InvestigationEventResponse[] }` (polling fallback, `?after=<sequence>`). |
| `POST /api/tasks/{taskId}/cancel` | Engineer | 202 `TaskResponse`. A `Queued` task is cancelled at once; otherwise `cancellationRequested` is set. 409 `task-terminal` if the task is terminal; 409 `concurrency-conflict` if the save still conflicts after 3 retries. |
| `GET /api/incidents/{id}/evidence` | Viewer | `{ items: EvidenceResponse[] }`; `?taskId=` filters, default latest task. 404 if `taskId` is not a task of this incident. |
| `GET /api/incidents/{id}/hypotheses` | Viewer | `{ taskId, items: HypothesisResponse[] }`; `?taskId=`, default latest task with a result. 404 if `taskId` is not a task of this incident. |
| `POST /api/dev/simulation/reset` | Admin, Development only | 200 `{ scenario, services: SimulationStateResponse[] }`. Restores the scenario state for the caller's tenant. 404 outside Development. |

```ts
type TaskStatus = 'Queued' | 'Dispatched' | 'Running' | 'Succeeded' | 'Failed' | 'Cancelled' | 'TimedOut'
interface TaskResponse {
  id: string; incidentId: string; kind: 'Investigate'; status: TaskStatus
  currentStep: string | null; cancellationRequested: boolean; attempt: number
  createdByUserId: string; createdAtUtc: string; startedAtUtc: string | null
  completedAtUtc: string | null; deadlineAtUtc: string; lastEventAtUtc: string | null
  errorCode: string | null; errorMessage: string | null
  triage: { category: string; suspectedServices: string[]; severityAssessment: string; summary: string } | null
  proposal: ProposalResponse | null; proposalRejected: boolean
  modelUsage: { step: string; provider: string; model: string; fallback: boolean }[]
  fallbackUsed: boolean
}
interface ProposalResponse {
  actionType: 'RestartService' | 'ScaleDeployment' | 'RollbackDeployment'
  targetService: string; environment: string; parameters: Record<string, unknown>
  rationale: string; addressesHypothesisRank: number
}
interface InvestigationEventResponse {
  taskId: string; sequence: number; type: string; step: string | null
  occurredAtUtc: string; payload: Record<string, unknown>
}
interface EvidenceResponse {
  id: string; taskId: string; kind: string; service: string | null
  query: string | null; summary: string; capturedAtUtc: string
  windowStartUtc: string | null; windowEndUtc: string | null
  result: Record<string, unknown>
}
interface HypothesisResponse {
  id: string; rank: number; title: string; statement: string; confidence: number
  status: 'Supported' | 'Unverified'
  supportingEvidenceIds: string[]
  citations: { chunkId: string; documentId: string; documentTitle: string; headingPath: string | null; text: string }[]
}
```

Incident outcomes: start moves the incident to `Investigating` (system
transition) in the same transaction as the task, the outbox message, the
incident event and the audit row. `Succeeded` leaves it `Investigating`;
`Failed` and `TimedOut` set `Failed`; `Cancelled` sets `Triaging`. The
existing manual-transition check passes `hasActiveInvestigation` from the
task table instead of `false`.

## 6. Simulation (ADR 0007)

State table `simulation.ServiceStates` (one row per tenant and service):
`DeployedVersion`, `PreviousVersion`, `Replicas`, `Health`
(`Healthy`, `Degraded`, `Unhealthy`), `ActiveScenario` (nullable),
`ScenarioStartedAtUtc` (nullable), `LastDeployedAtUtc`, `UpdatedAtUtc`,
`RowVersion`. Phase 5's simulated actions change these rows.

Scenario `payment-db-pool-exhaustion`, anchored at `ScenarioStartedAtUtc` = T
(the incident start). Payment API 2.4.0 (previous 2.3.1) deployed at
T − 25 min leaks connections. Payment values ramp linearly from T − 25 to T
and stay at the incident level afterwards: p95 180 → 2400 ms, error rate
0.3 → 18 %, pool utilization 35 → 100 % with up to 42 waiting requests. Logs
after T − 10 show `SqlException: Timeout expired … waiting for a connection
from the pool`, `PaymentFailed`, and `PoolExhausted` warnings. Order API p95
and errors rise (dependent `PaymentGatewayTimeout` errors, the red herring,
error rate 0.4 → 6 %); its own pool stays at about 30 %. Inventory and
Notification stay healthy. Values carry deterministic jitter (a hash of
tenant, service, metric and minute), so a fixed clock gives fixed results.

Result shapes (`result` field), one point per minute in the window:

- `Health`: `{ status, replicas, ready_replicas, deployed_version, checks: [{ name, status }] }`
- `Latency`: `{ unit: "ms", p50, p95, p99, series: [{ t, p95 }] }` (summary values are the last minute)
- `ErrorRate`: `{ unit: "percent", current, baseline, series: [{ t, value }], top_errors: [{ code, count }] }`
- `DbPool`: `{ max_connections, in_use, utilization_percent, waiting_requests, series: [{ t, utilization_percent, waiting }] }`
- `Deployments`: `{ deployments: [{ version, deployed_at_utc, deployed_by, change_summary }] }` (last 7 days)
- `Logs`: `{ query, total_matches, entries: [{ t, level, message }] }` (≤ 50 entries, newest first)

Scenario data lives in `datasets/simulated-logs/payment-db-pool-exhaustion.json`
(embedded in `OpsPilot.Application` at build time) and is described in
`docs/scenarios/payment-db-pool-exhaustion.md`. The seed and
`POST /api/dev/simulation/reset` set T to the current time minus 5 minutes
and create (seed only) the incident "Payment API checkout failures and high
latency" (`Source = Seed`, service `payment-api`, severity High).

## 7. Tables (`infrastructure/sql/003-investigations.sql`, idempotent)

Schemas `investigations` and `simulation`.

- `investigations.InvestigationTasks`: `Id` PK, `TenantId`, `IncidentId` FK,
  `Kind` int, `Status` int, `CurrentStep` nvarchar(50) null,
  `CancellationRequested` bit, `Attempt` int (the next event sequence is
  derived from the stored events), `IdempotencyKey` nvarchar(100), `CreatedByUserId`,
  `CreatedAtUtc`, `DispatchedAtUtc`, `StartedAtUtc`, `CompletedAtUtc`,
  `DeadlineAtUtc`, `LastEventAtUtc`, `ErrorCode` nvarchar(100),
  `ErrorMessage` nvarchar(2000), `TriageJson`, `ProposalJson`,
  `ModelUsageJson` nvarchar(max) null, `ProposalRejected` bit, `RowVersion`.
  Filtered unique index `UX_InvestigationTasks_ActivePerIncident` on
  (`TenantId`, `IncidentId`) where `Status` in (0, 1, 2); unique
  (`TenantId`, `IncidentId`, `IdempotencyKey`); index (`Status`, `LastEventAtUtc`).
- `investigations.InvestigationEvents`: `Id` PK, `TenantId`, `TaskId` FK,
  `Sequence` int, `Type` nvarchar(50), `Step` nvarchar(50) null,
  `PayloadJson` nvarchar(max), `OccurredAtUtc`; unique (`TaskId`, `Sequence`).
- `investigations.IncidentEvidence`: `Id` PK, `TenantId`, `IncidentId`,
  `TaskId`, `Kind` int, `ServiceKey` nvarchar(100) null, `RequestKey`
  nvarchar(450) (normalized operation|service|window|query, for idempotency),
  `Query` nvarchar(200) null, `Summary` nvarchar(1000), `ResultJson`
  nvarchar(max), `WindowStartUtc`, `WindowEndUtc` null, `CapturedAtUtc`;
  unique (`TaskId`, `RequestKey`).
- `investigations.RootCauseHypotheses`: `Id` PK, `TenantId`, `IncidentId`,
  `TaskId`, `Rank` int, `Title` nvarchar(200), `Statement` nvarchar(4000),
  `Confidence` float, `SupportingEvidenceIdsJson`, `CitedChunkIdsJson`
  nvarchar(max), `Status` int, `CreatedAtUtc`; unique (`TaskId`, `Rank`).
- `simulation.ServiceStates`: as section 6, unique (`TenantId`, `ServiceKey`).

Every entity has a tenant query filter, like the existing ones.

## 8. Worker behaviour

- `Investigation.Start`: load the task for the message tenant. Not `Queued`
  → succeed (nothing to do). Call `POST /v1/investigations`; on 202 set
  `Dispatched` and `DispatchedAtUtc`. Transport errors, 408, 429 and 5xx →
  retry with the outbox backoff; 4xx → `Failed` with `agent_rejected`; final
  attempt → `Failed` with `agent_unreachable`. A failure sets the incident
  `Failed`.
- Watchdog (every 15 s, all tenants): an active task whose deadline passed →
  `TimedOut` (`deadline_exceeded`). A `Dispatched`/`Running` task silent for
  120 s (since `LastEventAtUtc`, else `DispatchedAtUtc`): if
  `CancellationRequested` → `Cancelled`; else if `Attempt` < 2 → `Attempt`+1,
  `Queued`, new `Investigation.Start` (the runtime resumes from its
  checkpoint); else `TimedOut` (`watchdog_timeout`). Incident outcomes as in
  section 5. Each change writes an audit row and an incident event.

## 9. File ownership

| Area | Owner | Files |
|---|---|---|
| Domain | backend | `backend/OpsPilot.Domain/Investigations/**`, `backend/OpsPilot.Domain/Simulation/**` |
| Application | backend | `backend/OpsPilot.Application/Investigations/**`, `backend/OpsPilot.Application/Simulation/**` (engine, scenario loader, embedded resource) |
| Persistence | backend | `OpsPilotDbContext.cs` (new sets and mappings only), `infrastructure/sql/003-investigations.sql`, `scripts/Seed-DevelopmentData.ps1` (scenario seed) |
| Integrations | backend | `backend/OpsPilot.Integrations/AgentRuntime/**` |
| API | backend | `Controllers/InvestigationsController.cs`, `Controllers/TasksController.cs`, `Controllers/Internal/**`, `Controllers/DevSimulationController.cs`, `Authorization/ServiceToken*.cs`, `Program.cs` (registration only), `IncidentsController.cs` (`hasActiveInvestigation` only) |
| Worker | backend | `backend/OpsPilot.Worker/Investigations/**`, `Program.cs` (registration only) |
| .NET tests | backend | `backend/OpsPilot.Tests/Investigations/**`, `backend/OpsPilot.Tests/Simulation/**` |
| Scenario data | backend | `datasets/simulated-logs/**`, `docs/scenarios/**` |
| Agent Runtime | agent | `ai-platform/agent-runtime/**` (new `opspilot_agent/investigation/**`, `prompts/**`; `main.py`, `settings.py`, `model_provider.py`, `pyproject.toml`, `.env.example`, tests), `ai-platform/uv.lock` |
| Frontend | frontend | `frontend/opspilot-web/src/investigation/**`; in `incidents/IncidentDetailPage.tsx` only the lines that render the investigation panel. Use `api/client.ts` (`api()`, `readProblem()`), `format.ts` and the shared `App.css` classes; do not edit `App.tsx`, `routing.ts`, `dashboard/**` or `App.css` (another session owns the dashboard work) |
| Contracts, ADR and plan updates | lead | `contracts/**`, `docs/adr/**`, `docs/plans/**`, this file |
