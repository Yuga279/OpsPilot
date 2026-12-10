# Evaluation

- [`rag/`](./rag/README.md): the Phase 2 RAG evaluation runner. It indexes the
  synthetic datasets in `datasets/` into a fresh evaluation tenant and reports
  recall@5, MRR@5, citation validity, and cross-tenant leakage against the
  ADR 0030 thresholds.
- `reports/`: dated reports. Only `live` runs measure retrieval quality;
  `offline` runs are pipeline checks and do not count toward the thresholds.

Agent evaluation arrives with Phase 4. No result is claimed without a run.
