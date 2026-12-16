# Evaluation and simulation datasets

Version-controlled, **synthetic** data for the fictional company "OpsPilot demo".
Nothing here is real: no real people, companies, hostnames, customers, or
secrets. Do not add production data, credentials, or copied customer logs.

| Folder | Content |
|---|---|
| `runbooks/` | Operational runbooks (Markdown, one `#` title, `##`/`###` sections). Indexed by the Phase 2 RAG evaluation and retrieved by the Phase 4 agent. The Payment API connection-pool runbook matches the `payment-db-pool-exhaustion` scenario. |
| `incidents/` | Past incident write-ups: summary, timeline, root cause, resolution, follow-ups. Includes an earlier connection-pool incident (Payment API 2.1.3). |
| `eval/rag-questions.jsonl` | RAG evaluation questions, one JSON object per line. |

`simulated-logs/` holds the simulation scenarios (one JSON file each, embedded into `OpsPilot.Application`):

- `payment-db-pool-exhaustion.json`: the Phase 4 demo scenario.
- `inventory-db-cpu-spike.json` and `notification-third-party-outage.json`: Phase 6 agent-evaluation variants
  where a different cause is true (ADR 0030). See `docs/scenarios/`.

## `eval/rag-questions.jsonl` schema

```json
{"id": "q01", "question": "...", "expected_document": "runbooks/payment-api-db-connection-pool-exhaustion.md", "expected_heading": "Mitigation"}
```

- `id`: unique question id.
- `question`: natural-language question, paraphrased rather than copied from the heading.
- `expected_document`: path relative to `datasets/`.
- `expected_heading`: exact text of the innermost heading in that file under which the answer appears.

A retrieval result is a hit when its document is `expected_document` and its
heading path (`"A > B > C"`) contains `expected_heading`. The evaluation runner
is in `ai-platform/evaluation/rag/`.
