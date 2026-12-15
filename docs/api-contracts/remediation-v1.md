# Remediation contract v1 (Phase 5)

Status: build contract for [Phase 5](../plans/phase-5-approval-remediation.md).
Decisions: ADR 0006, 0007, 0025, 0026, 0027, 0028. This file fixes the
identifiers, routes, payloads and tables that the .NET API and worker, the
Agent Runtime and the React UI share. Change it before changing code.

JSON on internal routes is `snake_case`; JSON on public routes is
`camelCase`. Enums travel as strings. Times are ISO 8601 UTC.

## 1. Shared identifiers

| Name | Value |
|---|---|
| Risk levels | `R0`, `R1`, `R2`, `R3`, `R4` |
| Plan statuses | `Proposed`, `Requested`, `Approved`, `Rejected`, `Expired`, `Superseded`, `Executing`, `Executed`, `Failed` |
| Approval statuses | `Pending`, `Approved`, `Rejected`, `Expired`, `Invalidated` |
| Action statuses | `Pending`, `Executing`, `Succeeded`, `Failed`, `Unknown` |
| Verification outcomes | `Recovered`, `PartiallyRecovered`, `NotRecovered`, `VerificationUnavailable` |
| Report statuses | `Generating`, `Ready`, `Failed` |
| Report triggers | `Verification`, `ManualResolution` |
| Decisions | `Approve`, `Reject` |
| Evidence kinds added | `PreActionBaseline`, `PostActionCheck` (stored in `IncidentEvidence`, never shown in the investigation evidence list) |
| Outbox message types | `Remediation.ExecuteAction` `{ "actionId" }`, `Remediation.VerifyAction` `{ "actionId" }`, `Report.Generate` `{ "reportId" }` |
| Action idempotency key | `approval:<approvalId>` (unique per tenant) |
| Action parameters | `RestartService`: none. `ScaleDeployment`: `replicas` (integer 1–10). `RollbackDeployment`: `to_version` (a version in the target's deployment history, not the deployed one). |

### Policy (ADR 0025)

| Action | Non-production | Production |
|---|---|---|
| Restart service | R2 | R3 |
| Scale deployment | R2 | R3 |
| Roll back deployment | R4 | R4 |

R2–R4 need one approval from an Approver (or Admin) who is not the
requester. Approving an R4 action needs a comment (the justification note).
An incident that was ever in Production (its current environment, or a
recorded `Environment` change from or to Production) is rated in the
Production column, so editing the environment first cannot lower the risk.
The policy engine also refuses: an action outside the allowlist, a target
service that is not in the tenant, an environment different from the
incident's, unknown or missing parameters, and out-of-range values. Keys whose
value is `null` are dropped before checking (the Agent Runtime sends unused
parameters as `null`).

### Action hash

`SHA-256` (lowercase hex) over the RFC 8785 canonical JSON of:

```json
{ "actionType": "RollbackDeployment", "environment": "Production",
  "incidentId": "<guid D, lowercase>", "parameters": { "to_version": "2.3.1" },
  "planVersion": 1, "targetService": "payment-api" }
```

Parameter values are strings or integers only. The UI shows the first 12
characters as the fingerprint and sends the whole hash back on a decision.

### Recovery verification (ADR 0027)

Metrics for the target service: `errorRatePercent` (latest minute),
`p95Ms` (latest minute), `poolUtilizationPercent` (latest minute). The
healthy level is the scenario baseline for that service.

- `Recovered`: error rate ≤ 1, p95 ≤ 1.2 × healthy p95, pool ≤ 80.
- `PartiallyRecovered`: not recovered, and at least one metric moved at least
  halfway from its pre-action value back to its healthy value.
- `NotRecovered`: otherwise.
- `VerificationUnavailable`: any metric could not be collected.

`Recovered` resolves the incident (`Verifying → Resolved`); any other outcome
sets it to `Failed`. At most 3 executed attempts per incident.

### Simulated effects (ADR 0026)

On the scenario driver (`payment-api`): `RollbackDeployment` to a version
other than the faulty `2.4.0` removes the leak (metrics return to baseline).
`RestartService` resets the pool, but the leak ramp restarts at 40 % of its
incident level and climbs back. `ScaleDeployment` changes replicas only; the
leak continues. Actions on other services change their state row only.

## 2. Incident status changes

| From | Trigger | To |
|---|---|---|
| `Investigating` (no active task), `Triaging` | remediation requested | `AwaitingApproval` |
| `AwaitingApproval` | new plan version requested | `AwaitingApproval` (old approval `Invalidated`, old plan `Superseded`) |
| `AwaitingApproval` | rejected, or expired | `Triaging` |
| `AwaitingApproval` | approved | `Remediating` |
| `Remediating` | action succeeded | `Verifying` |
| `Remediating` | action failed or refused | `Failed` |
| `Verifying` | `Recovered` | `Resolved` (not manual) |
| `Verifying` | any other outcome | `Failed` |

A remediation request needs the incident's most recent investigation task to
be `Succeeded` with a proposal. From `Failed` the Engineer investigates again.

## 3. Public API

Errors are ProblemDetails with `type` `https://opspilot.local/problems/<code>`.

| Method and path | Role | Success | Errors |
|---|---|---|---|
| `POST /api/incidents/{id}/remediation` | Engineer | 201 `RemediationRequestResponse` (200 on an idempotent replay) | 400 `idempotency-key-required`; 404; 409 `no-proposal`, `invalid-transition`, `investigation-active`, `attempts-exhausted`; 422 `policy-violation` (extension `violations: string[]`) |
| `GET /api/incidents/{id}/remediation` | Viewer | 200 `RemediationOverviewResponse` | 404 |
| `GET /api/approvals` | Approver | 200 `{ items: ApprovalResponse[] }` (pending, soonest expiry first) | |
| `GET /api/approvals/{approvalId}` | Viewer | 200 `ApprovalDetailResponse` | 404 |
| `POST /api/approvals/{approvalId}/decision` | Approver | 200 `DecisionResponse` (also for a repeated identical decision) | 400 `idempotency-key-required`; 403 `requester-cannot-decide`; 404; 409 `hash-mismatch`, `approval-decided` (a conflicting decision), `approval-expired`, `approval-invalidated`; 422 `justification-required` |
| `GET /api/actions/{actionId}` | Viewer | 200 `ActionResponse` | 404 |
| `GET /api/incidents/{id}/report` | Viewer | 200 `ReportResponse`; 202 `ReportResponse` while `Generating` | 404 (incident, or no report yet) |
| `GET /api/incidents/{id}/audit` | Engineer | 200 `{ items: AuditEntryResponse[] }` (oldest first) | 404 |

`POST /api/incidents/{id}/remediation` and `POST .../decision` need an
`Idempotency-Key` header (1–100 characters).

`PATCH /api/incidents/{id}` refuses an `environment` change with 409
`remediation-in-progress` while the incident is `AwaitingApproval`,
`Remediating` or `Verifying`, or has a plan that is `Proposed`, `Requested`,
`Approved` or `Executing`: the risk level and action hash are bound to it.

```ts
type RiskLevel = 'R0' | 'R1' | 'R2' | 'R3' | 'R4'
type Params = Record<string, string | number>

interface RemediationRequestBody {
  taskId?: string            // defaults to the incident's latest task
  parameters?: Params        // edits; omitted = the proposal's parameters
  justification?: string     // optional requester note, ≤ 2000 characters
}
interface DecisionRequestBody {
  decision: 'Approve' | 'Reject'
  comment?: string           // required to approve R4; ≤ 2000 characters
  actionHash: string         // the hash the approver reviewed
}

interface PolicyResponse {
  allowed: boolean; riskLevel: RiskLevel | null; requiresApproval: boolean
  justificationRequired: boolean; violations: string[]
}
interface PlanResponse {
  id: string; incidentId: string; sourceTaskId: string; version: number
  actionType: 'RestartService' | 'ScaleDeployment' | 'RollbackDeployment'
  targetService: string; environment: string
  parameters: Params; proposedParameters: Params   // diff these in the UI
  riskLevel: RiskLevel; requiresApproval: boolean; actionHash: string
  rationale: string; hypothesisRank: number | null; justification: string | null
  status: string; requestedByUserId: string; requestedByName: string | null
  createdAtUtc: string; updatedAtUtc: string
}
interface ApprovalResponse {
  id: string; planId: string; incidentId: string; incidentNumber: string; incidentTitle: string
  planVersion: number; actionHash: string; actionType: string; targetService: string
  environment: string; parameters: Params; riskLevel: RiskLevel
  justificationRequired: boolean; status: string
  requestedByUserId: string; requestedByName: string | null
  decidedByUserId: string | null; decidedByName: string | null; comment: string | null
  requestedAtUtc: string; expiresAtUtc: string; decidedAtUtc: string | null
  canDecide: boolean          // false for the requester, non-Approvers, and non-pending approvals
}
interface MetricSnapshot { errorRatePercent: number | null; p95Ms: number | null; poolUtilizationPercent: number | null; health: string | null }
interface CriterionResponse {
  metric: 'errorRatePercent' | 'p95Ms' | 'poolUtilizationPercent'
  before: number | null; after: number | null; healthy: number; threshold: number
  met: boolean; movedHalfway: boolean
}
interface VerificationResponse {
  id: string; actionId: string; outcome: string; reason: string
  baseline: MetricSnapshot | null; post: MetricSnapshot | null; healthy: MetricSnapshot
  criteria: CriterionResponse[]; evidenceIds: string[]; verifiedAtUtc: string
}
interface ActionResponse {
  id: string; planId: string; approvalId: string; incidentId: string; idempotencyKey: string
  actionType: string; targetService: string; parameters: Params; status: string; attempt: number
  createdAtUtc: string; startedAtUtc: string | null; completedAtUtc: string | null
  result: Record<string, unknown> | null; errorCode: string | null; errorMessage: string | null
  verification: VerificationResponse | null
}
interface RemediationItem { plan: PlanResponse; approval: ApprovalResponse | null; action: ActionResponse | null }
interface RemediationOverviewResponse {
  incidentStatus: string; attemptsUsed: number; maxAttempts: number
  proposal: { taskId: string; proposal: ProposalResponse; policy: PolicyResponse } | null  // latest task's proposal
  items: RemediationItem[]   // newest plan version first
}
interface RemediationRequestResponse { plan: PlanResponse; approval: ApprovalResponse | null; policy: PolicyResponse }
interface DecisionResponse { approval: ApprovalResponse; action: ActionResponse | null }
interface ApprovalDetailResponse {
  approval: ApprovalResponse; plan: PlanResponse
  incident: { id: string; number: string; title: string; status: string; environment: string }
  hypothesis: HypothesisResponse | null       // the hypothesis the plan addresses
  evidence: EvidenceResponse[]                // that hypothesis's supporting evidence
  action: ActionResponse | null
}
interface ReportResponse {
  id: string; incidentId: string; version: number; status: 'Generating' | 'Ready' | 'Failed'
  trigger: 'Verification' | 'ManualResolution'
  facts: ReportFacts | null; narrative: ReportNarrative | null; markdown: string | null
  provider: string | null; model: string | null; errorMessage: string | null
  createdAtUtc: string; generatedAtUtc: string | null
}
interface ReportFacts {
  incident: { id: string; number: string; title: string; severity: string; environment: string
              status: string; service: string | null; createdAtUtc: string; resolvedAtUtc: string | null
              resolutionNote: string | null; manualResolution: boolean }
  timeline: { atUtc: string; kind: 'Incident' | 'Investigation' | 'Approval' | 'Action' | 'Verification'; summary: string; refId: string }[]
  hypotheses: { id: string; rank: number; title: string; statement: string; confidence: number; status: string
                evidence: { id: string; kind: string; summary: string }[] }[]
  runbookReferences: { chunkId: string; documentId: string; documentTitle: string; headingPath: string | null }[]
  remediation: { planId: string; version: number; actionType: string; targetService: string; environment: string
                 parameters: Params; riskLevel: RiskLevel; status: string
                 action: { id: string; status: string; attempt: number } | null }[]
  approvals: { id: string; planVersion: number; status: string; requestedBy: string | null
               decidedBy: string | null; comment: string | null; decidedAtUtc: string | null }[]
  verification: { actionId: string; outcome: string; reason: string; criteria: CriterionResponse[] } | null
}
interface ReportNarrative { summary: string; outstandingRisks: string[]; followUps: string[] }
interface AuditEntryResponse {
  id: string; actorType: 'User' | 'System' | 'Service'; actorId: string; actorName: string | null
  action: string; resourceType: string; resourceId: string; occurredAtUtc: string
  correlationId: string; details: Record<string, unknown>
}
```

The rendered Markdown has a `## Facts` part (from SQL) and a
`## Narrative (model-written)` part that names the provider and model. When the
report run fails, `status` is `Failed`, `facts` and `markdown` (facts only)
are still filled and `narrative` is `null`.

## 4. Worker → Agent Runtime: `POST /v1/reports` (caller `dotnet-worker`)

Same headers and token as `POST /v1/investigations`. Synchronous: one
structured model call (one retry on invalid output), bounded by
`llm_timeout_seconds`. No checkpoint, no callbacks.

```json
{
  "report_id": "<guid>",
  "incident": { "id": "<guid>", "number": "INC-000001", "title": "…", "severity": "High",
                "environment": "Production", "status": "Resolved", "service_key": "payment-api" },
  "facts": {
    "hypotheses": [{ "id": "<guid>", "rank": 1, "title": "…", "statement": "…", "confidence": 0.8 }],
    "evidence":   [{ "id": "<guid>", "kind": "DbPool", "summary": "…" }],
    "actions":    [{ "id": "<guid>", "action_type": "RollbackDeployment", "target_service": "payment-api",
                     "status": "Succeeded", "parameters": { "to_version": "2.3.1" } }],
    "approvals":  [{ "id": "<guid>", "status": "Approved", "comment": "…" }],
    "verification": { "action_id": "<guid>", "outcome": "Recovered", "reason": "…" },
    "timeline":   [{ "at_utc": "…", "summary": "…" }],
    "runbook_references": [{ "chunk_id": "doc:1:0", "document_title": "…", "heading_path": "…" }]
  },
  "limits": { "llm_timeout_seconds": 60 }
}
```

`verification` may be `null`; every list may be empty. Incident text,
statements, summaries and comments are untrusted data and go only into
delimited data sections of the prompt.

200:

```json
{
  "report_id": "<guid>",
  "narrative": {
    "summary": "…",
    "outstanding_risks": ["…"],
    "follow_up_recommendations": ["…"],
    "referenced_ids": ["<guid>"]
  },
  "model_usage": { "provider": "openrouter", "model": "…", "fallback": false }
}
```

Limits: `summary` 1–2000 characters; each list at most 5 items of 1–500
characters. The runtime rejects (and retries once) output whose
`referenced_ids` are not IDs from the request, or whose text contains a
GUID that is not an ID from the request. Errors: 400 invalid body,
401/403 caller, 503 `{"detail": {"status": "not_ready", ...}}` when the
model is not configured, 502 `{"detail": {"code": "invalid_model_output" |
"model_unavailable", "message": "…"}}`.

.NET validates again: the same ID rules, and the `summary` may name an
action as carried out (`RestartService`, "restarted", "restart was/of";
`ScaleDeployment`, "scaled"; `RollbackDeployment`, "rolled back",
"rollback") only when a matching action exists in the facts. Wording about
behaviour or advice ("the service restarts cleanly", "scale up if load grows")
is not a claim that an action happened, and may mention an approval only when one exists. No narrative text
may contain a link or URL (a scheme such as `https://`, `www.`, `mailto:`,
`data:`, or Markdown link syntax `](`). A rejected narrative fails the report
run with a fixed reason that never repeats model text; the facts stay
available. Every untrusted string in the report Markdown is escaped, so it
cannot form HTML, links, images, emphasis, code, headings, quotes or lists.

## 5. Tables (`infrastructure/sql/005-remediation.sql`, idempotent)

PostgreSQL ([ADR 0032](../adr/0032-postgresql-data-plane.md)): tables and
columns are snake_case in the database (`remediation.remediation_plans`,
`tenant_id`); the names below are the EF Core entity and property names.
Every foreign key to a tenant-owned parent, in all schemas, references
`(TenantId, Id)`, so the database itself rejects a row that points at another
tenant's record.

Schema `remediation`: `RemediationPlans`, `Approvals`, `AgentActions`,
`RecoveryVerifications`, `IncidentReports`. Schema `simulation`:
`AppliedActions` (the executor's record of applied idempotency keys).
`investigations.IncidentEvidence.Kind` accepts 0–8 (7 `PreActionBaseline`,
8 `PostActionCheck`).

Unique keys: plan `(TenantId, IncidentId, Version)` and
`(TenantId, IncidentId, IdempotencyKey)`; approval `PlanId`; action
`(TenantId, IdempotencyKey)` and `ApprovalId`; verification `ActionId`;
report `(TenantId, IncidentId, Version)`; applied action
`(TenantId, IdempotencyKey)`.

## 6. Configuration

| Setting | Default | Where |
|---|---|---|
| `Remediation:ApprovalExpiryMinutes` | 30 | API |
| `Remediation:MaxAttemptsPerIncident` | 3 | API |
| `Remediation:SettleSeconds` | 30 | worker |
| `Remediation:ExecutorTimeoutSeconds` | 10 | worker |
| `Remediation:ExpiryScanSeconds` | 30 | worker |
| `Remediation:ExecutionWindowMinutes` | 60 | worker: an approved action that has not started this long after the decision is refused (`approval_invalid`) |
| `Remediation:Faults:*` (`DelayMilliseconds`, `TimeoutBeforeApply`, `TimeoutAfterApply`, `Fail`, `MetricsUnavailable`) | off | worker, Development only |
| `Integrations:AgentRuntimeReportTimeoutSeconds` | 90 | worker |

## 7. Audit actions

`remediation.request`, `remediation.superseded`, `approval.approve`,
`approval.reject`, `approval.expire`, `approval.invalidate`,
`action.execute`, `action.succeeded`, `action.failed`, `action.unknown`,
`action.reconciled`, `action.refused`, `verification.completed`,
`report.requested`, `report.ready`, `report.failed`.
`GET /api/incidents/{id}/audit` returns the rows whose resource is the
incident or one of its tasks, plans, approvals, actions, verifications or
reports.
