# Evaluation

- [`rag/`](./rag/README.md): the Phase 2 RAG evaluation runner. It indexes the
  synthetic datasets in `datasets/` into a fresh evaluation tenant and reports
  recall@5, MRR@5, citation validity, and cross-tenant leakage against the
  ADR 0030 thresholds.
- [`investigation/run_scenario_eval.py`](./investigation/run_scenario_eval.py):
  the agent evaluation (ADR 0030). For each simulated scenario (Payment API
  pool exhaustion, Inventory API database CPU spike, Notification API
  third-party outage) it resets the demo tenant's simulation to that scenario,
  runs the investigation N times (default 5) through the public API, and
  reports top-1 accuracy, schema, evidence, citation and allowlist validity,
  mean duration, and LLM calls and tokens per run. Scoring and thresholds are
  in [`investigation/scoring.py`](./investigation/scoring.py). It needs all
  five apps running in Development and `scripts/Seed-DevelopmentData.ps1`
  applied; from `ai-platform/`:
  `uv run --package opspilot-agent-runtime python evaluation/investigation/run_scenario_eval.py --api http://localhost:5270 --agent-metrics http://127.0.0.1:8002/metrics`.
  Options: `--runs`, `--scenario` (repeatable), `--timeout`. A run where
  only the test model (`MODEL_PROVIDER=fake`) answered is written as
  `agent-<date>-offline` and never passes. Tests:
  `uv run --package opspilot-agent-runtime python -m pytest evaluation/investigation/tests -q`.
- `reports/`: dated reports. Only `live` runs measure retrieval or model
  quality; `offline` runs are pipeline checks and do not count toward the
  thresholds.

No result is claimed without a run.
