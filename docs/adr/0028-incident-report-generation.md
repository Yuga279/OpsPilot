# ADR 0028: Incident report generation

- Status: accepted
- Date: 2026-12-10
- Related: [ADR 0006](./0006-approval-outside-agent-graph.md)
- Plan: [Phase 5 — Approval and remediation](../plans/phase-5-approval-remediation.md)

## Context

The prompt's incident report combines facts (timeline, actions, approvals,
verification) with judgement (summary, risks, follow-ups). ADR 0006 allows a
short report-generation run after the outcome is known. Facts must not depend
on model output.

## Options considered

- **The model writes the whole report.** Facts could be misstated.
- **.NET writes the whole report from templates.** No useful narrative.
- **Facts from SQL and narrative from the model, kept separate (chosen).**

## Decision

- A report is generated after verification, or after a manual resolution, by
  a short Agent Runtime report run.
- .NET renders the fact sections from SQL: incident summary, timeline
  (incident events, task events, approvals, actions), hypotheses with their
  evidence, runbook references, remediation attempted, approval details, and
  verification outcome.
- The model writes only the labelled narrative sections: summary prose,
  outstanding risks, and follow-up recommendations. They are validated against
  the facts and may not refer to evidence, actions, or approvals that do not
  exist.
- Reports are stored as versioned `IncidentReports`, with the provider and
  model used. `GET /api/incidents/{id}/report` returns the latest report, or
  202 while one is being generated.

## Consequences

- If the report run fails, the facts are still available.
- Readers can always tell model-written text from recorded facts.

## Validation

Not yet implemented. Verified by the Phase 5 report tests: facts match SQL,
and narrative cannot introduce records that do not exist.

Phase 5 (2026-12-11): implemented as `ReportFactsBuilder` (facts read from
SQL), the Agent Runtime route `POST /v1/reports` (narrative only), and
`ReportNarrativeValidator` and `ReportMarkdownRenderer` in .NET.

- The acceptance test compares the report facts with the stored plan,
  approval, action and verification.
- A narrative fails validation when it cites IDs that do not exist, or
  mentions a restart, scale, rollback or approval that is not on record. The
  report is then `Failed`, and its facts and Markdown are kept.
- When the runtime is unreachable the worker retries, and after the final
  attempt it fails the report.
- The Markdown has a "Facts" section and a "Narrative (model-written)"
  section that names the provider and model. Untrusted text is escaped.
- The Agent Runtime has its own report tests in
  `ai-platform/agent-runtime/tests/test_report_api.py`.
