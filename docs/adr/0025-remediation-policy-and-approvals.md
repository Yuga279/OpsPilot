# ADR 0025: Remediation policy and approvals

- Status: accepted
- Date: 2026-12-10
- Related: [ADR 0006](./0006-approval-outside-agent-graph.md)
- Plan: [Phase 5 — Approval and remediation](../plans/phase-5-approval-remediation.md)

## Context

The prompt defines risk levels R0–R4, requires approval for simulated
production mutations, forbids model-controlled approval, and requires that an
approval bind to the exact action, target, parameters, and incident.

## Options considered

- **Approval for production mutations only** (the prompt's minimum), or **for
  every simulated mutation (chosen)**, which is simpler to reason about and
  safer for a demo.
- **Any approver**, or **an approver who is not the requester (chosen).**
- **Binding by plan ID**, or **by a hash of the exact action (chosen)**, so
  any change is detected.

## Decision

Risk levels:

| Action | Non-production | Production |
|---|---|---|
| Read-only investigation | R0 | R0 |
| Internal investigation note | R1 | R1 |
| Restart service (simulated) | R2 | R3 |
| Scale deployment (simulated) | R2 | R3 |
| Roll back deployment (simulated) | R4 | R4 |

- R0 and R1 need no approval. R2–R4 need one approval from an Approver who is
  not the requester, and R4 approvals also need a justification note.
- A deterministic policy engine checks the action type against the allowlist,
  the target (a service in the tenant and its environment), the parameters
  (typed and bounded; a rollback target must appear in the deployment
  history), the risk level, and the approval requirement. Model output never
  sets risk or approval.
- Each approval stores an action hash: SHA-256 over canonical JSON (RFC 8785)
  of incident, action type, target, parameters, and plan version. Execution
  recomputes the hash, and any difference invalidates the approval.
- Editing a plan creates a new version and supersedes any open approval.
- The decision request carries the hash the approver reviewed; a mismatch
  returns 409. A repeated identical decision returns the recorded result; a
  conflicting decision returns 409.
- A pending approval expires 30 minutes after it is requested. A granted
  approval authorizes exactly one execution.

## Consequences

- Demos need two users: an Engineer to request and an Approver to approve.
- Expired requests must be made again.
- This is stricter than the prompt, which requires approval for production
  mutations only.

## Validation

Not yet implemented. Verified by the Phase 5 policy-matrix and
approval-binding tests and the Phase 6 approval suite.
