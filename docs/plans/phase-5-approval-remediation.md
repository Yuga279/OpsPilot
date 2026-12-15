# Phase 5 — Approval and remediation

## Goal

Safely request, approve, simulate, and verify remediation, and produce the
incident report, while policy, approval, execution, and verification
authority stays in the .NET backend (ADRs 0006 and 0007).

## Entry criteria

- Phase 4 accepted: investigations store allowlisted, typed remediation
  proposals.
- The decisions below are recorded as accepted ADRs (2026-12-10).

## Decisions

All rows were accepted on 2026-12-10 and are recorded in the linked ADRs.
Change one only through a new ADR that supersedes it, and update this table in
the same change.

| Decision | Choice | ADR |
|---|---|---|
| Risk matrix | The table below. | [ADR 0025](../adr/0025-remediation-policy-and-approvals.md) |
| Approval requirement | Every simulated mutation (R2–R4) needs one approval from an Approver who is not the requester; R4 approvals also need a justification note. This is stricter than the prompt, which requires approval for production mutations only. | [ADR 0025](../adr/0025-remediation-policy-and-approvals.md) |
| Approval binding | The approval stores an action hash: SHA-256 over canonical JSON of incident, action type, target, parameters, and plan version. Execution recomputes it, and any difference invalidates the approval. Editing a plan creates a new version and supersedes open approvals. The decision request carries the hash the approver reviewed; a mismatch returns 409. | [ADR 0025](../adr/0025-remediation-policy-and-approvals.md) |
| Expiry | A pending approval expires 30 minutes after it is requested. A granted approval authorizes exactly one execution. | [ADR 0025](../adr/0025-remediation-policy-and-approvals.md) |
| Execution path | An approval writes an `ExecuteAction` outbox message, and the worker runs the simulated executor in-process. The idempotency key is derived from the approval ID and is unique per tenant. | [ADR 0026](../adr/0026-remediation-execution.md) |
| Timeout handling | An executor timeout sets the action to `Unknown`. Before any retry, the worker asks the simulator for the recorded outcome of that idempotency key. | [ADR 0026](../adr/0026-remediation-execution.md) |
| Simulated effects | Rolling back the Payment API to its previous version removes the leak and recovers. A restart resets the pool, but the leak returns (partial recovery). Scaling adds capacity, but the leak continues (partial or no recovery). | [ADR 0026](../adr/0026-remediation-execution.md) |
| Verification | Capture a baseline before execution; wait a settle period (default 30 s, configurable; zero with a fake clock in tests). `Recovered`: error rate ≤ 1%, p95 ≤ 1.2 × the pre-incident healthy p95, and pool utilization ≤ 80%. `PartiallyRecovered`: not recovered, but at least one metric moved at least halfway back to healthy. `NotRecovered`: otherwise. `VerificationUnavailable`: any metric could not be collected. | [ADR 0027](../adr/0027-recovery-verification.md) |
| After an unsuccessful outcome | Any outcome other than `Recovered` sets the incident to Failed; an Engineer may investigate again. At most 3 remediation attempts per incident. | [ADR 0027](../adr/0027-recovery-verification.md) |
| Report | Generated after verification, or after a manual resolution, by a short Agent Runtime report run. .NET renders the fact sections from SQL; the model writes only labelled narrative sections. Stored as versioned `IncidentReports`. | [ADR 0028](../adr/0028-incident-report-generation.md) |

### Risk matrix

Recorded in [ADR 0025](../adr/0025-remediation-policy-and-approvals.md).

| Action | Non-production | Production |
|---|---|---|
| Read-only investigation | R0 | R0 |
| Internal investigation note | R1 | R1 |
| Restart service (simulated) | R2 | R3 |
| Scale deployment (simulated) | R2 | R3 |
| Roll back deployment (simulated) | R4 | R4 |

R0 and R1 need no approval; R2–R4 follow the approval requirement above.

## Work items

### Policy and approval

- A deterministic policy engine checks the action type against the
  allowlist, the target (a service in the tenant, plus its environment), the
  parameters (typed and bounded, for example 1–10 replicas; a rollback target
  must appear in the deployment history), the risk level, and the approval
  requirement. Model output never sets risk or approval.
- `RemediationPlans`: tenant, incident, source task, version, action type,
  target, parameters, risk level, action hash, rationale, hypothesis, status
  (Proposed, Requested, Approved, Rejected, Expired, Superseded, Executing,
  Executed, Failed), requester, timestamps, and `rowversion`.
- `Approvals`: tenant, plan, plan version, action hash, status (Pending,
  Approved, Rejected, Expired, Invalidated), requester, decider, comment,
  expiry, decision time, and `rowversion`. A repeated identical decision
  returns the recorded result; a conflicting one returns 409.
- Requesting remediation moves the incident to AwaitingApproval. A rejection
  or expiry returns it to Triaging, and an approval moves it to Remediating.
- A worker job expires pending approvals.

### Simulated execution

- `AgentActions`: tenant, incident, plan, approval, idempotency key (unique
  per tenant), action type, target, parameters, status (Pending, Executing,
  Succeeded, Failed, Unknown), attempt, timestamps, result, and error.
- The executor in the Simulation module applies the action's simulated
  effect, records applied idempotency keys, returns the recorded outcome for
  a repeated key, and exposes an outcome lookup for reconciliation.
- Immediately before applying, the executor checks again that the approval
  is Approved, the hash matches, it has not expired, and it has not been
  used.
- Fault hooks in the executor (delay, timeout, failure) are enabled only in
  Development and tests, for Phase 6.
- No shell, Kubernetes, or production call exists anywhere in the code path.

### Recovery verification

- Capture the baseline before execution as `IncidentEvidence` of kind
  PreActionBaseline.
- After the settle period, collect the same metrics (kind PostActionCheck)
  and evaluate the criteria into `RecoveryVerifications`: tenant, action,
  outcome, criteria values, evidence IDs, and time.
- The model is never asked whether recovery happened.

### Incident report

- `IncidentReports`: tenant, incident, version, status (Generating, Ready,
  Failed), fact sections, narrative sections, rendered Markdown, generation
  time, and the provider and model used.
- Fact sections come from SQL: incident summary, timeline (incident events,
  task events, approvals, actions), hypotheses with their evidence, runbook
  references, remediation attempted, approval details, and verification
  outcome.
- Narrative sections come from the report run: summary prose, outstanding
  risks, and follow-up recommendations. They are validated against the facts
  and may not refer to evidence, actions, or approvals that do not exist.

### Audit

- Audit every remediation request, plan edit, approval decision, expiry,
  execution attempt, reconciliation, verification, and report generation.

### Public API

| Method and path | Role | Notes |
|---|---|---|
| `POST /api/incidents/{id}/remediation` | Engineer | Request remediation from a proposal, with optional parameter edits (a new plan version) and a justification. `Idempotency-Key`. Returns the plan, risk, and approval. |
| `GET /api/incidents/{id}/remediation` | Viewer | Plans, approvals, actions, and verification for the incident. |
| `GET /api/approvals` | Approver | Pending approvals (the inbox). |
| `GET /api/approvals/{approvalId}` | Viewer | Exact action, target, parameters, risk, hash, and expiry. |
| `POST /api/approvals/{approvalId}/decision` | Approver | Approve or reject with a comment and the reviewed action hash; never by the requester. `Idempotency-Key`. |
| `GET /api/actions/{actionId}` | Viewer | Status, attempts, result, and verification. |
| `GET /api/incidents/{id}/report` | Viewer | Latest report; 202 while it is generating. |
| `GET /api/incidents/{id}/audit` | Engineer | The incident's audit trail. |

### React UI

- Request remediation from the proposal card: show the risk level and
  whether approval is needed; allow parameter edits, shown as a diff against
  the proposal.
- Approvals inbox with an expiry countdown.
- Approval page: exact action, target, parameters, risk, rationale, the
  linked hypothesis and evidence, and the action-hash fingerprint. Approve or
  reject with a comment (justification required for R4); disabled for the
  requester.
- Action and verification panel: execution status, a before/after metric
  table, and the outcome with the criteria that decided it.
- Report page with fact and narrative sections visibly separated, and a
  Markdown download.
- Audit history view for the incident.

## Tests

- Policy: every action and environment pair gives the expected risk level
  and approval requirement; parameter bounds; non-allowlisted actions are
  rejected.
- Approval binding: a change to parameters or target invalidates the
  approval; a mismatched reviewed hash returns 409; rejected, expired,
  invalidated, and missing approvals never execute; the requester cannot
  approve; Viewers and Engineers cannot approve.
- Idempotency: duplicate requests, decisions, and execute messages cause one
  state change and one execution.
- Timeouts: an executor timeout gives `Unknown`, and reconciliation never
  applies the action twice.
- Verification: rollback gives `Recovered`, restart gives
  `PartiallyRecovered`, unavailable metrics give `VerificationUnavailable`,
  and each threshold is tested at its boundary.
- Report: facts match SQL, and narrative text cannot introduce actions or
  approvals that do not exist.
- Audit rows exist for every step and cannot be updated or deleted.

## Acceptance gate

An Engineer requests a simulated rollback from the investigation's proposal.
A different user with the Approver role approves it, bound to the exact
action. The system executes it once despite duplicate requests, verifies
recovery from measured simulated evidence, resolves the incident, and
produces a report whose facts match the records. A rejected approval prevents
execution, an action changed after approval is refused, and a restart gives
`PartiallyRecovered` and sets the incident to Failed.

- [x] Decisions accepted and recorded as ADRs 0025–0028.
- [x] Policy engine and risk matrix tests pass.
- [x] Approval binding, expiry, and separation of duties enforced.
- [x] Idempotent execution with timeout reconciliation.
- [x] Deterministic verification for all four outcomes.
- [x] Report run with facts from SQL and labelled narrative.
- [x] Audit trail complete for the whole flow.
- [x] Remediation, approval, verification, report, and audit screens
  complete.

### Evidence (2026-12-11)

- The build contract is
  [`remediation-v1.md`](../api-contracts/remediation-v1.md), and the schema
  is `infrastructure/sql/004-remediation.sql`.
- The acceptance gate is
  `Acceptance_a_rollback_executes_once_recovers_resolves_and_reports_facts_from_sql`
  in `backend/OpsPilot.Tests/Remediation/RemediationWorkerTests.cs`. In it an
  Engineer requests the rollback and a different Approver approves it.
  Duplicate execute and verify messages give one execution and one
  verification. The test checks that recovery is `Recovered` from measured
  evidence, the incident is Resolved, and the report facts match the stored
  records.
- `Request_validation_roles_isolation_and_idempotency` and
  `Separation_of_duties_roles_justification_and_one_execution_per_approval`
  in `RemediationApiTests.cs` show that duplicate requests and duplicate
  decisions do not create a second plan, approval or action.
- The rest of the gate is covered by these tests:
  - `A_rejection_returns_the_incident_to_triaging_and_nothing_executes`
  - `An_action_that_is_no_longer_authorized_is_refused_before_applying`
    (a theory over every refusal)
  - `A_restart_gives_partial_recovery_and_fails_the_incident`
- Test runs:
  - .NET: `dotnet test OpsPilot.sln` gives 358 passed, 0 failed, run
    against SQL Server with `OPSPILOT_TEST_SQL_CONNECTION` set, including
    `RemediationSqlSchemaTests`.
  - Agent Runtime: pytest gives 78 passed and 2 skipped.
  - Frontend: vitest gives 69 passed; lint and build pass.
- Validation evidence is recorded in ADRs 0025–0028.

## Exit artifacts

- Policy rules and the risk-level test matrix.
- Plan, approval, action, verification, and report persistence.
- Idempotency and timeout-recovery tests.
- Deterministic recovery verification rules.
- Versioned report contract and the report run.
- Remediation, approval, report, and audit UI.
- End-to-end approval scenario evidence.
- Validation evidence added to the ADRs linked above.

## Out of scope

- Real infrastructure, shell, or Kubernetes commands.
- Multiple approvers, approval delegation, and notifications.
- Scheduled or automatic remediation without approval.
