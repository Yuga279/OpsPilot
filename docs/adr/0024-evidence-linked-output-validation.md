# ADR 0024: Evidence-linked output validation

- Status: accepted
- Date: 2026-12-10
- Related: [ADR 0005](./0005-typed-agent-model-fallback.md),
  [ADR 0007](./0007-dotnet-simulation-evidence.md)
- Plan: [Phase 4 — Incident investigation](../plans/phase-4-incident-investigation.md)

## Context

The prompt says not to trust model-generated citations, and that the model
must not invent tool names or bypass the execution service. Hypotheses must
be supported by real evidence and real retrieved passages.

## Options considered

- **Trust model citations and check them only during evaluation.** Leaves
  invented citations in stored results.
- **Drop any hypothesis with an invalid citation.** Loses useful but
  unsupported ideas without telling the user.
- **Remove invalid references and mark unsupported hypotheses (chosen).**

## Decision

- .NET persists every evidence response it serves as `IncidentEvidence` and
  returns its ID. Hypotheses may cite only evidence IDs issued for their own
  task.
- Cited chunk IDs must exist in `KnowledgeChunks` for the same tenant.
- Invalid evidence or chunk IDs are removed and logged. A hypothesis left
  without valid supporting evidence is kept but marked `Unverified`.
- A proposal whose action type is not on the allowlist (RestartService,
  ScaleDeployment, RollbackDeployment) is rejected.
- Invalid model output is retried once with the validation error, and then
  the node fails.
- Validation runs in the Agent Runtime and again in .NET before results are
  stored.

## Consequences

- Stored hypotheses cite only records that exist for that task and tenant.
- The UI must show `Unverified` hypotheses clearly.
- Evaluations measure evidence-link and citation validity (ADR 0030).

## Validation

Not yet implemented. Verified by the Phase 4 tests for invented IDs and
unknown action types, and by the prompt-injection tests.

Phase 4 (2026-12-10): implemented in both the Agent Runtime and .NET and
covered by those tests. In live runs the runtime removed invented or altered
evidence IDs (`OutputRejected` events), and in the 5-run scenario evaluation
every cited evidence ID resolved to evidence issued for its task; one
hypothesis left without evidence was stored `Unverified`. Proposal rejections
carry fixed reason texts, never model text, and the retry correction sent to
the model carries only field location, type and message.
