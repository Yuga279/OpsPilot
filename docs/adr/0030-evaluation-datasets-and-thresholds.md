# ADR 0030: Evaluation datasets and thresholds

- Status: accepted
- Date: 2026-12-10
- Plans: [Phase 2](../plans/phase-2-rag-mvp.md),
  [Phase 4](../plans/phase-4-incident-investigation.md),
  [Phase 6](../plans/phase-6-reliability-evaluation.md)

## Context

The prompt requires RAG and agent evaluation and forbids claiming results
that were not measured. Acceptance gates need numbers to compare against.

## Options considered

- **Report metrics without thresholds.** Gates cannot pass or fail.
- **Fixed thresholds that never change.** Ignores what the first runs teach.
- **Explicit starting thresholds, with gaps recorded honestly (chosen).**

## Decision

- Datasets are synthetic and versioned under `datasets/`: at least 8
  runbooks, 3–5 past incident write-ups, and at least 30 RAG questions, each
  with the expected document and heading.
- RAG thresholds: recall@5 ≥ 0.8, MRR@5 ≥ 0.6, citation validity 100%, and
  cross-tenant leakage 0.
- Agent evaluation uses the Phase 4 scenario plus at least 2 variants where a
  different cause is true. Each scenario runs at least 5 times with the real
  model.
- Agent thresholds: correct top-1 root cause in at least 80% of runs, and
  100% for schema-valid output, evidence-link validity, citation validity,
  and allowlisted proposals. In Phase 4, this means at least 4 correct runs
  out of 5 on the main scenario.
- Reports are stored in `ai-platform/evaluation/reports/` with the date, the
  configuration (including provider, model, and embedding identity), and the
  raw results.
- If a threshold is missed, the report records the gap; nothing is reported
  as passing without a run.

## Consequences

- Changing a threshold needs a new ADR.
- Evaluation with real providers consumes quota, so these runs are opt-in and
  not part of every CI build (ADR 0015).

## Validation

Partly validated 2026-12-15.

- RAG: the live run of 2026-12-10 met the thresholds on 41 questions
  (`reports/rag-2026-12-10-live.md`). The two Phase 6 runbooks and questions
  q42–q47 have had only the offline pipeline check
  (`reports/rag-2026-12-15-offline.md`); a live rerun is still needed.
- Agent: the Payment API scenario passed 5 of 5 live runs on 2026-12-10
  (`reports/investigation-2026-12-10-live.md`). The Phase 6 runner covers all
  three scenarios; its offline run with the test model
  (`reports/agent-2026-12-15-offline.md`) confirmed the pipeline and the
  scoring, which correctly marks the test model's wrong causes as incorrect.
  The Inventory and Notification scenarios have **not** been run with a real
  model, so the agent thresholds are not yet shown for them.
