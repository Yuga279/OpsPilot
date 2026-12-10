# RAG evaluation runner

Runs the RAG service in-process (FastAPI `TestClient`, no network server),
indexes `datasets/runbooks` and `datasets/incidents` into a fresh evaluation
tenant, asks the questions in `datasets/eval/rag-questions.jsonl`, and writes
`reports/rag-<date>-<mode>.md` and `.json`.

```powershell
# from ai-platform/
uv run --package opspilot-rag-service python evaluation/rag/run_rag_eval.py --mode offline
uv run --package opspilot-rag-service python evaluation/rag/run_rag_eval.py --mode live
```

Modes:

- `live` (default): real settings (`ai-platform/rag-service/.env`), real
  embedding provider and Pinecone. **Spends provider quota; opt-in only.**
  Uses a fresh evaluation tenant and a second leakage tenant holding a canary
  document. Every vector created is deleted afterwards (try/finally).
- `offline`: `HashingEmbedder`, `InMemoryVectorStore`, fake tokens. A pipeline
  check only, **not** a retrieval-quality measurement; it does not count
  toward the thresholds.

Options: `--top-k` (default 5), `--datasets`, `--reports`, `--delay` (seconds
between service calls).

Metrics (k = 5, ADR 0030): recall@5 >= 0.8, MRR@5 >= 0.6, citation validity
= 1.0, cross-tenant leakage = 0. A hit needs the expected document and a
heading in `heading_path` equal (trimmed, case-insensitive) to
`expected_heading`. Reports record gaps; nothing passes without a run.

Code: `metrics.py` (pure functions), `dataset.py` (loading and validation),
`run_rag_eval.py` (runner). Tests, which do not import `opspilot_rag`:

```powershell
uv run --package opspilot-rag-service python -m pytest evaluation/rag/tests -q
```
