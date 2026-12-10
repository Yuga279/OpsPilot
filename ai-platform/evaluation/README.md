# Evaluation

- [`rag/`](./rag/README.md): the Phase 2 RAG evaluation runner. It indexes the
  synthetic datasets in `datasets/` into a fresh evaluation tenant and reports
  recall@5, MRR@5, citation validity, and cross-tenant leakage against the
  ADR 0030 thresholds.
- [`investigation/run_scenario_eval.py`](./investigation/run_scenario_eval.py):
  the Phase 4 scenario evaluation. It runs the seeded Payment API investigation
  N times (default 5) through the public API against a running stack, then
  checks that the top hypothesis names the Payment API's connection-pool
  exhaustion in at least 4 runs and that every hypothesis cites only evidence
  issued to its task. Needs all five apps running and
  `scripts/Seed-DevelopmentData.ps1` applied; from `ai-platform/`:
  `uv run --package opspilot-agent-runtime python evaluation/investigation/run_scenario_eval.py --api http://localhost:5270`.
- `reports/`: dated reports. Only `live` runs measure retrieval or model
  quality; `offline` runs are pipeline checks and do not count toward the
  thresholds.

No result is claimed without a run.
