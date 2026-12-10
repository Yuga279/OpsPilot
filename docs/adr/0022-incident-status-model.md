# ADR 0022: Incident status model

- Status: accepted
- Date: 2026-12-10
- Plans: [Phase 3](../plans/phase-3-incident-management.md),
  [Phase 4](../plans/phase-4-incident-investigation.md),
  [Phase 5](../plans/phase-5-approval-remediation.md)

## Context

The prompt lists eight statuses but no rules between them. Without rules, a
user could mark an incident Resolved in the middle of remediation, or appear
to confirm a recovery that was never verified.

## Options considered

- **Free status edits by users.** Simple, but allows unverified "recovery"
  and conflicts with running workflows.
- **Only system-driven status.** Users could not triage, close false alarms,
  or reopen incidents.
- **Separate manual and system transitions (chosen).**

## Decision

Users make only manual transitions; the investigation and remediation
workflows make the system transitions.

| From | To | By | Trigger |
|---|---|---|---|
| New | Triaging | Engineer | Manual. |
| New, Triaging, Investigating¹, Failed | Resolved | Engineer | Manual close with a required resolution note. Recorded as manually resolved, never as verified recovery. |
| Investigating¹, Failed | Triaging | Engineer | Manual. |
| Resolved | Triaging | Engineer | Reopen with a required reason. |
| New, Triaging, Failed | Investigating | System | An investigation starts. Re-running from Investigating¹ keeps the status. |
| Investigating | Triaging | System | The investigation is cancelled. |
| Investigating | Failed | System | The investigation fails or times out. |
| Investigating | AwaitingApproval | System | Remediation is requested. |
| AwaitingApproval | Triaging | System | The approval is rejected or expires. |
| AwaitingApproval | Remediating | System | The approval is granted. |
| Remediating | Verifying | System | Execution finishes. |
| Remediating | Failed | System | Execution fails. |
| Verifying | Resolved | System | Verification outcome `Recovered`. |
| Verifying | Failed | System | Any other verification outcome. |

¹ Only when no investigation task is active.

## Consequences

- Phase 3 implements the whole table in the incident's domain model but
  exposes only the manual transitions; Phases 4 and 5 call the system ones.
- A resolved incident always shows whether it was closed manually or
  recovered after verification.
- Any transition not in the table is refused with 409.

## Validation

Verified by Phase 3 unit tests covering every manual and system transition,
allowed and denied, and API integration tests for invalid manual transitions.
