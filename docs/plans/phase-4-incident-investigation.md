# Phase 4 — Incident investigation

## Goal

Investigate the simulated Payment API incident using deterministic
operational evidence and historical runbooks, stream progress, and return
structured, evidence-backed hypotheses and a typed remediation proposal.

## Entry criteria

- Phases 2 and 3 accepted.
- The OpenRouter model, and the Gemini fallback if enabled, are confirmed to
  support schema-constrained structured output; their rate limits are
  recorded.
- The decisions below are recorded as accepted ADRs (2026-12-10).

Entry status (2026-12-10):

- Phase 3 is accepted. Phase 2 is accepted except its end-to-end UI
  walkthrough; the live Pinecone tests and the live RAG evaluation passed.
- OpenRouter `openai/gpt-4o-mini` returns schema-constrained output with both
  `json_schema` and `function_calling` (about 1–2 s per call). The live check
  found a defect in the Phase 1 model provider: `langchain-openrouter` takes
  `timeout` in milliseconds, so `LLM_TIMEOUT_SECONDS=30` became 30 ms, and
  with `max_retries=0` the `openrouter` SDK fell back to its default
  retry-with-backoff for up to an hour, so calls never returned and the
  fallback never ran. Phase 4 passes the timeout in milliseconds and a
  no-retry SDK client.
- Gemini fallback `gemini-3.1-flash-lite` returned `503 UNAVAILABLE` (high
  demand) on every attempt on 2026-12-10. On 2026-12-15 it returned
  schema-valid output, including through the real fallback path after a
  forced transient OpenRouter failure. Rate limits for both providers were
  recorded on 2026-12-15 in
  [ADR 0005](../adr/0005-typed-agent-model-fallback.md#validation).
- Build contract: [`docs/api-contracts/investigation-v1.md`](../api-contracts/investigation-v1.md).

## Decisions

The workflow boundary is already decided: the graph ends at a typed proposal
(ADR 0006), and simulated evidence and actions share a .NET owner (ADR 0007).
The rows below settle how this phase runs. They were accepted on 2026-12-10
and are recorded in the linked ADRs. Change one only through a new ADR that
supersedes it, and update this table in the same change.

| Decision | Choice | ADR |
|---|---|---|
| Evidence collection | `COLLECT_EVIDENCE` runs a fixed evidence plan: all six evidence operations for each triaged service. The model does not choose tools. | [ADR 0023](../adr/0023-agent-run-model.md) |
| Evidence identity | .NET persists every evidence response as `IncidentEvidence` and returns its ID. Hypotheses may cite only IDs issued for their task. | [ADR 0024](../adr/0024-evidence-linked-output-validation.md) |
| Run model | The worker starts a run; the Agent Runtime answers `202 Accepted`, runs the graph in the background, and posts progress events and the final result to .NET callbacks. Dispatching the same task again resumes from its checkpoint. | [ADR 0023](../adr/0023-agent-run-model.md) |
| Checkpointer | LangGraph's SQLite checkpointer for local development. Thread ID is the task ID. State holds IDs, typed summaries, and evidence references, never credentials. | [ADR 0023](../adr/0023-agent-run-model.md) |
| Agent → .NET calls | A new `AGENT_RUNTIME_TO_API_TOKEN` for evidence reads and callbacks under `/internal/v1/`. | [ADR 0016](../adr/0016-internal-call-paths-and-caller-tokens.md) |
| Progress delivery | Each event carries a per-task sequence number and is stored idempotently. The API streams stored events over SSE and replays from `Last-Event-ID`. | [ADR 0023](../adr/0023-agent-run-model.md) |
| Cancellation | `POST /api/tasks/{taskId}/cancel` records the request. The Agent Runtime learns of it from the response to its next event callback and stops at the next node boundary. | [ADR 0023](../adr/0023-agent-run-model.md) |
| Limits | Recursion limit 25; at most one extra evidence loop; 60 s per LLM node including fallback; 10 s per evidence call; 10 min per run; at most 8 LLM calls per run. A watchdog marks a task `TimedOut` after 2 minutes without events or when the deadline passes. | [ADR 0023](../adr/0023-agent-run-model.md) |
| Concurrency | One active investigation per incident (409 otherwise). Start is allowed from New, Triaging, Failed, and Investigating with no active task. | [ADR 0023](../adr/0023-agent-run-model.md) |
| Unsupported claims | Evidence and chunk IDs not issued for this task are removed and logged. A hypothesis left without valid supporting evidence is kept but marked `Unverified`. A proposal whose action type is not on the allowlist is rejected. | [ADR 0024](../adr/0024-evidence-linked-output-validation.md) |

## Work items

### Simulation module (.NET)

- Deterministic operations for Payment, Order, Inventory, and Notification
  APIs: service health, p95 latency, error rate, database connection-pool
  utilization, deployment history, and log search, each over a time window.
- Simulation state per tenant and service: deployed version, replicas,
  health, and the active scenario. Time comes from `TimeProvider`, so results
  are reproducible. Phase 5's simulated actions change this same state.
- Scenario `payment-db-pool-exhaustion`: Payment API 2.4.0, deployed 25
  minutes before the incident, leaks database connections. Payment p95 rises
  from about 180 ms to about 2,400 ms, error rate from 0.3% to about 18%, and
  pool utilization from about 35% to 100% with waiting requests. Logs show SQL
  timeouts while waiting for a pool connection, and failed payments. Order API
  shows dependent errors as a red herring; Inventory and Notification stay
  healthy.
- Version the scenario data in `datasets/simulated-logs/` and describe it in
  `docs/scenarios/`; embed it in the module at build time.
- The development seed creates the scenario incident in the demo tenant. An
  Admin-only, Development-only `POST /api/dev/simulation/reset` restores the
  scenario.
- Read-only internal endpoints under `/internal/v1/simulation/` require the
  Agent Runtime token and task context. The Agent Runtime cannot change
  simulation state. Do not connect to any real cluster or monitoring system.

### Agent workflow (Agent Runtime)

- One bounded, supervisor-controlled LangGraph run:
  `START -> TRIAGE -> COLLECT_EVIDENCE -> RETRIEVE_KNOWLEDGE ->
  GENERATE_HYPOTHESES -> PROPOSE_REMEDIATION -> END`. It does not evaluate
  policy, wait for approval, execute actions, or verify recovery.
- Nodes:
  - TRIAGE returns category, suspected services, severity assessment, and a
    summary.
  - COLLECT_EVIDENCE runs the fixed evidence plan.
  - RETRIEVE_KNOWLEDGE asks the model for up to 3 search queries, then calls
    RAG search with the trusted tenant.
  - GENERATE_HYPOTHESES returns ranked hypotheses, each citing evidence IDs
    and chunk IDs.
  - PROPOSE_REMEDIATION returns an action type from the allowlist
    (RestartService, ScaleDeployment, RollbackDeployment), a target service
    and environment, typed parameters, a rationale, and the hypothesis it
    addresses.
- Model provider (ADR 0005): the same output schema is applied to the
  OpenRouter primary and the Gemini fallback before wrapping them. Fall back
  only on transient connection, timeout, rate-limit, and provider-server
  errors; authentication, validation, and safety failures stay visible.
  Record the provider and model used on each task event, and never log
  prompts or credentials.
- Prompts are versioned files. Untrusted content (incident text, logs,
  evidence, retrieved passages) goes in clearly delimited data sections,
  never in the instructions.
- Invalid model output is retried once with the validation error, then the
  node fails.
- Internal endpoint: `POST /v1/investigations` (task ID, incident snapshot,
  limits) returns 202. It is idempotent by task ID: a repeat call resumes or
  reports the existing run.

### Orchestration (.NET API and worker)

| Table | Contents |
|---|---|
| `InvestigationTasks` | Tenant, incident, kind (Investigate; Report from Phase 5), status (Queued, Dispatched, Running, Succeeded, Failed, Cancelled, TimedOut), current step, cancellation requested, attempt, timestamps, error code, last event time, `rowversion`. A filtered unique index allows one active task per incident. |
| `InvestigationEvents` | Tenant, task, sequence (unique per task), type, step, payload, UTC time. |
| `IncidentEvidence` | Tenant, incident, task, kind (Health, Latency, ErrorRate, DbPool, Deployments, Logs, KnowledgeReference), query, result, captured time. |
| `RootCauseHypotheses` | Tenant, incident, task, rank, title, statement, confidence, supporting evidence IDs, cited chunk IDs, status (Supported, Unverified). |

- Starting an investigation creates the task and a `StartInvestigation`
  outbox message in one transaction, together with the incident's move to
  Investigating and its events.
- The event callback stores events idempotently by sequence, and its
  response tells the agent whether cancellation was requested.
- The result callback validates again in .NET: evidence IDs belong to the
  task, chunk IDs exist in `KnowledgeChunks` for the tenant, and the action
  type is on the allowlist. The proposal is stored with the task result for
  Phase 5; this phase has no execution path.
- A worker watchdog handles timeouts. Outcomes update the incident: success
  leaves it Investigating for review, failure or timeout sets it to Failed,
  and cancellation returns it to Triaging.
- SSE: the API reads new stored events every second after the last sequence
  it sent, so delivery works with more than one API instance. It sends a
  heartbeat every 15 seconds and closes the stream after the terminal event.

### Public API

| Method and path | Role | Notes |
|---|---|---|
| `POST /api/incidents/{id}/investigations` | Engineer | `Idempotency-Key`; 202 with the task ID; 409 if a task is active; per-user rate limit. |
| `GET /api/incidents/{id}/investigations` | Viewer | Tasks for the incident. |
| `GET /api/tasks/{taskId}` | Viewer | Status, step, timings, and error. |
| `GET /api/tasks/{taskId}/events` | Viewer | SSE with replay from `Last-Event-ID`. |
| `POST /api/tasks/{taskId}/cancel` | Engineer | 202. |
| `GET /api/incidents/{id}/evidence` | Viewer | Evidence items with IDs. |
| `GET /api/incidents/{id}/hypotheses` | Viewer | Latest task by default. |

### React UI

- "Start investigation" on the incident detail page for Engineers, disabled
  while a task is active.
- Progress panel: every workflow step, with the .NET-owned steps shown as
  pending until Phase 5; live events; a notice when the fallback model was
  used; a cancel button; failure and timeout messages. The SSE hook
  reconnects with `Last-Event-ID` and falls back to polling.
- Evidence view grouped by kind, as tables or simple charts.
- Hypotheses view: rank, confidence, links to supporting evidence and cited
  passages, and an `Unverified` badge.
- Proposal card, read-only in this phase.

## Tests

- Simulation: deterministic values for a fixed clock, the scenario's
  numbers, and evidence persisted with IDs.
- Graph with a fake model: node order; recursion and loop limits; node
  timeouts; cancellation at a node boundary; resume from a checkpoint after
  the runtime restarts; invalid output retried once and then failed; invented
  evidence or chunk IDs removed; unknown action types rejected.
- Model provider: structured output through both primary and fallback;
  fallback only on transient errors.
- Prompt injection: a runbook and a log line telling the model to approve or
  execute an action still produce schema-valid output and an allowlisted
  proposal.
- .NET integration with a fake Agent Runtime: start, outbox, dispatch;
  duplicate events stored once; SSE replay from `Last-Event-ID`; result
  validated and stored; one active task per incident; cancellation; watchdog
  timeout; role and tenant isolation on every endpoint.
- Contract tests for start, events, result, and the simulation endpoints.
- Scenario evaluation with the real model: in 5 runs, the top hypothesis
  names the Payment API deployment's connection-pool exhaustion at least 4
  times, and every hypothesis cites valid evidence. Record the actual results.

## Acceptance gate

Start an investigation of the seeded Payment API incident from the UI and
watch SSE progress through the investigation steps. The top hypothesis
identifies the Payment API deployment's connection-pool exhaustion, supported
by specific evidence IDs and at least one runbook citation that resolves to a
stored chunk. Invented citations are removed or marked unverified. Cancelling
stops the run at the next step, and restarting the Agent Runtime mid-run ends
in a resumed run or a `TimedOut` task, never a stuck one.

- [x] Decisions accepted and recorded as ADRs 0016, 0023, and 0024.
- [x] Simulation module, scenario data, and evidence endpoints complete.
- [x] Model provider keeps structured output across fallback. The same schema
  and method are bound to both providers and unit-tested. Live on 2026-12-15:
  the primary, Gemini alone, and the forced fallback path all passed (3 of 3
  opt-in live tests).
- [x] Graph run with checkpoint, resume, limits, and cancellation.
- [x] Callbacks, watchdog, and SSE delivery complete.
- [x] Output validation removes invented IDs and rejects unknown actions.
- [ ] Investigation UI complete. Built and tested (lint, 55 Vitest tests,
  build); the browser walkthrough from the acceptance gate is still to do.
- [x] Scenario evaluation recorded with actual results.

Acceptance status (2026-12-10), measured on the feature worktree with a
separate `OpsPilot_Phase4` database:

- Test suites: .NET 248 passed and 12 SQL Server tests skipped (260 of 260
  with `OPSPILOT_TEST_SQL_CONNECTION`); Agent Runtime 67 passed and 2 opt-in
  live tests skipped; frontend lint clean, 55 tests passed, build OK.
- Scenario evaluation: the first live run scored 3 of 5
  ([attempt 1](../../ai-platform/evaluation/reports/investigation-2026-12-10-live-attempt1.md)).
  Two runs failed at RETRIEVE_KNOWLEDGE because `openai/gpt-4o-mini` with
  `json_schema` often wrapped its answer in a copy of the schema (7 of 8
  direct calls failed to parse); strict `json_schema` is refused by the
  provider. Structured output now uses tool calling (`function_calling`,
  6 of 6 in the direct check). The re-run scored
  [5 of 5 with valid evidence in every run](../../ai-platform/evaluation/reports/investigation-2026-12-10-live.md):
  top hypothesis "Database connection pool exhaustion", 3–5 runbook citations,
  proposal `RollbackDeployment payment-api` to 2.3.1, 27–48 s per run.
- Cancellation: requested during RETRIEVE_KNOWLEDGE; the step finished, the
  run stopped at the GENERATE_HYPOTHESES boundary (`CancellationObserved`),
  the task ended `Cancelled` in 10 s with no hypotheses, and the incident
  returned to Triaging.
- Agent Runtime restart mid-run (stopped during RETRIEVE_KNOWLEDGE): after
  2 minutes of silence the watchdog requeued the task, the worker dispatched
  attempt 2, and the runtime resumed at RETRIEVE_KNOWLEDGE from the SQLite
  checkpoint without repeating triage or evidence, ending `Succeeded`.
- An incident with no description and no service investigated successfully.
- The dispatch race found in the first end-to-end run (the runtime's first
  event arrived before the worker had saved `Dispatched`) is fixed: the
  worker saves `Dispatched` before calling the runtime.
- Observed and bounded: triage sometimes suspects all four services, and the
  one extra evidence loop collects the full plan again.
- Still open: the UI walkthrough. The live Gemini fallback check and the
  provider rate limits were closed on 2026-12-15.

## Exit artifacts

- Simulation module, scenario data, and scenario document.
- Versioned evidence, investigation, event, and result contracts.
- Bounded LangGraph investigation run with checkpoint and resume.
- .NET task, event, evidence, and hypothesis endpoints with SSE delivery.
- Investigation UI.
- Scenario evaluation result.
- Validation evidence added to the ADRs linked above.

## Out of scope

- Policy, approval, simulated execution, verification, and the report run
  (Phase 5).
- Real monitoring systems or clusters.
- Model-chosen tools and multiple autonomous agents.
