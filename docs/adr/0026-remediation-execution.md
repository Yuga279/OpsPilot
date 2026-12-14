# ADR 0026: Simulated remediation execution

- Status: accepted
- Date: 2026-12-10
- Related: [ADR 0007](./0007-dotnet-simulation-evidence.md),
  [ADR 0025](./0025-remediation-policy-and-approvals.md)
- Plan: [Phase 5 — Approval and remediation](../plans/phase-5-approval-remediation.md)

## Context

The prompt requires every action attempt to be persisted, idempotency keys,
and safe recovery from execution timeouts. ADR 0007 puts simulated actions
and evidence in one .NET simulator.

## Options considered

- **Execute inside the approval request.** A slow or failed execution would
  fail the user's request and lose the retry.
- **Call a separate execution service.** No such service exists, and adding
  one adds a deployable.
- **Durable dispatch through the outbox, executed in-process by the worker
  (chosen).**

## Decision

- Granting an approval writes an `ExecuteAction` outbox message. The worker
  runs the simulated executor in-process.
- The idempotency key is derived from the approval ID and is unique per
  tenant in `AgentActions`.
- Immediately before applying an action, the executor checks again that the
  approval is Approved, the hash matches, it has not expired, and it has not
  been used.
- The executor records applied keys, returns the recorded outcome for a
  repeated key, and offers an outcome lookup.
- An executor timeout sets the action to `Unknown`. Before any retry, the
  worker looks up the recorded outcome for that key.
- Simulated effects on the Payment API scenario: rolling back to the previous
  version removes the leak and recovers; a restart resets the pool but the
  leak returns (partial recovery); scaling adds capacity but the leak
  continues (partial or no recovery).
- Fault hooks in the executor (delay, timeout, failure) are enabled only in
  Development and tests.
- No shell, Kubernetes, or production call exists anywhere in the execution
  path.

## Consequences

- An action is applied at most once, even with duplicate messages or
  timeouts.
- Different actions produce different verification outcomes, so all four
  outcomes can be demonstrated.

## Validation

Not yet implemented. Verified by the Phase 5 idempotency and
timeout-reconciliation tests and the Phase 6 failure-injection suite.

Phase 5 (2026-12-11): implemented as the `Remediation.ExecuteAction` outbox
message, `ExecuteActionHandler` and `SimulatedActionExecutor`. The
idempotency key is `approval:{approvalId}`. It is unique for each tenant in
`remediation.AgentActions` and in `simulation.AppliedActions`. The tests
show:

- Duplicate requests, duplicate decisions and duplicate execute messages
  give one action and one applied effect.
- A timeout before the effect is applied gives `Unknown`. The retry then
  applies the effect once.
- A timeout after the effect is applied is reconciled from the applied
  record, and the effect is not applied again.
- A timeout on the final attempt with nothing applied fails the action with
  `executor_timeout`.
- An executor failure fails the action and the incident.
- A handler never reads or writes outside the tenant of its message.

The fault switches (`Remediation:Faults:*`) are bound only in Development.

Before applying, the worker also refuses an action when the incident is no
longer `Remediating`, or when more than `Remediation:ExecutionWindowMinutes`
(default 60) have passed since the decision. Both refusals are cases of
`An_action_that_is_no_longer_authorized_is_refused_before_applying`.
