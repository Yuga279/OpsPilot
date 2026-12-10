# ADR 0023: Agent run model

- Status: accepted
- Date: 2026-12-10
- Related: [ADR 0006](./0006-approval-outside-agent-graph.md),
  [ADR 0016](./0016-internal-call-paths-and-caller-tokens.md)
- Plan: [Phase 4 — Incident investigation](../plans/phase-4-incident-investigation.md)

## Context

An investigation run makes several LLM calls and can take minutes. The prompt
requires progress events, checkpointing, retries, timeouts, cancellation, and
iteration limits, and says evidence collection should be deterministic.
ADR 0006 ends the graph at a proposal, so a run never waits for a human.

## Options considered

- **The worker holds one long HTTP request per run.** The worker is blocked
  for minutes, and a dropped connection loses the run.
- **A durable job store inside the Agent Runtime.** Duplicates the task state
  that .NET already owns.
- **Accept the run, execute it in the background, and report through
  callbacks (chosen).**
- **Model-chosen tools, or a fixed evidence plan (chosen).** A fixed plan is
  deterministic and cannot be steered by injected text.

## Decision

- `COLLECT_EVIDENCE` runs a fixed plan: all six evidence operations for each
  service that triage identified. The model does not choose tools.
- The worker dispatches `POST /v1/investigations`; the Agent Runtime answers
  `202 Accepted`, runs the graph in the background, and posts progress events
  and the final result to .NET callbacks. Dispatching the same task again
  resumes it from its checkpoint.
- Checkpoints use LangGraph's SQLite checkpointer. The thread ID is the task
  ID. State holds IDs, typed summaries, and evidence references, never
  credentials.
- Each progress event carries a per-task sequence number and is stored once.
  The API streams stored events over SSE: it reads new events every second,
  replays from `Last-Event-ID`, and sends a heartbeat every 15 seconds.
- `POST /api/tasks/{taskId}/cancel` records the request. The Agent Runtime
  learns of it from the response to its next event callback and stops at the
  next node boundary.
- Limits: recursion limit 25; at most one extra evidence loop; 60 seconds per
  LLM node, including fallback; 10 seconds per evidence call; 10 minutes per
  run; at most 8 LLM calls per run. A worker watchdog marks a task `TimedOut`
  after 2 minutes without events or when the run deadline passes.
- One active investigation per incident; a second start returns 409. Start is
  allowed from New, Triaging, Failed, and Investigating with no active task.

## Consequences

- .NET's task record stays the source of truth; the checkpoint only speeds up
  resumption.
- The SQLite checkpointer suits a single Agent Runtime instance. Running more
  than one instance needs a shared checkpointer, which is a production gap.
- Cancellation can take up to one node timeout to take effect.

## Validation

Not yet implemented. Verified by the Phase 4 graph tests (limits, timeouts,
cancellation, resume after restart) and the .NET integration tests (events
stored once, SSE replay, watchdog).

Phase 4 (2026-12-10): implemented and covered by the graph and .NET
integration tests named above. Live checks against the running stack:

- Cancellation requested during RETRIEVE_KNOWLEDGE stopped the run at the
  next node boundary; the task ended `Cancelled` and the incident returned to
  Triaging.
- Stopping the Agent Runtime mid-run: the watchdog requeued the task after
  2 minutes of silence, and attempt 2 resumed from the SQLite checkpoint at
  the interrupted node and succeeded.
- The first end-to-end run exposed a dispatch race (the first event callback
  arrived before the worker saved `Dispatched`, so it got 409). The worker
  now saves `Dispatched` before calling the runtime.
- Additions made during review: a dispatch with a higher `attempt` cancels a
  stale in-process run; the checkpoint is deleted once .NET acknowledges the
  result, with a tombstone so a later dispatch answers `completed`; RAG
  queries emit one event each and are capped at 15 s so no node stays silent
  near the 2-minute watchdog limit; SSE streams are capped per user.
