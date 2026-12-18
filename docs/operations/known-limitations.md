# Known limitations and gaps before production

OpsPilot is an MVP that runs locally against a simulated system. This page
lists what it does not do, and what must happen before it runs anywhere other
than a trusted developer machine. The [production deployment
plan](../plans/production-deployment.md) holds the sequenced work. The
[threat model](../threat-model/README.md) holds the residual security risks.

## Product scope

- **Simulation only.** Evidence comes from the simulated scenarios in
  `datasets/simulated-logs/`. Remediation changes simulated state only. There
  are no connectors to real monitoring, deployment or ticketing systems
  (ADR 0007, ADR 0026).
- **Three scenarios.** Payment API pool exhaustion, Inventory API database CPU
  spike, and Notification API third-party outage. One scenario is active per
  tenant at a time.
- **Alerts open incidents, but investigations stay simulated.** Alertmanager,
  Grafana and generic webhooks open incidents (ADR 0035,
  [alert-ingestion.md](./alert-ingestion.md)). An investigation of such an
  incident still reads the simulated evidence, not the alert's real metrics or
  logs, and nothing starts it automatically.
- **The Audit page is a placeholder.** Audit records are written and are
  append-only, but there is no UI to browse them.
- **The RAG service being down fails the investigation.** The knowledge step
  ends the run with `knowledge_unavailable` instead of carrying on without
  citations.

## Identity and access

- Local and test runs use the development user switcher (ADR 0011). The
  production OIDC path and antiforgery are implemented and tested
  (`Deployment/ProductionAuthAndAntiforgeryTests`), but no real identity
  provider has been connected and verified end to end.
- One role per user, and tenants are created only by the seed (ADR 0012).
  There is no tenant onboarding.

## Evaluation status (2026-12-15)

- **RAG:** the Phase 2 live run (2026-12-10) met the thresholds on 41
  questions: recall@5 0.976, MRR@5 0.841. The two new runbooks and questions
  q42–q47 have only had the offline pipeline check
  (`ai-platform/evaluation/reports/rag-2026-12-15-offline.md`). A live rerun
  is needed and spends provider quota.
- **Agent:** the Payment API scenario passed 5 of 5 live runs on 2026-12-10.
  The two new scenarios have **not** been run with a real model. See
  [ADR 0030](../adr/0030-evaluation-datasets-and-thresholds.md) and the
  reports in `ai-platform/evaluation/reports/`.

## Observability

- Prometheus and Grafana run in Docker (ADR 0033) and have been checked
  against the end-to-end stack with the test model only. The LLM token and
  fallback panels stay empty there, because the test model reports no usage
  and never falls back.
- The Docker scrape targets are the development ports. Watching the
  end-to-end stack (other ports) needs a temporary scrape configuration.
- The Python services default to `ENVIRONMENT=production`, so `/metrics` is
  off unless `ENVIRONMENT` or `METRICS_ENABLED` is set.
- Logs and traces reach Loki and Tempo (ADR 0034) only when each service's
  `.env` sets `OTEL_EXPORTER_OTLP_ENDPOINT`. Logs written in the last moments
  before a process is killed (not stopped) can be lost, because they are sent
  in batches.

## Gaps before production

| Gap | Today | Needed |
|---|---|---|
| Identity | OIDC code path implemented; development sign-in used everywhere. | Connect a real identity provider, map its claims to user, tenant and role, and disable development sign-in at the platform level. |
| Hosting | Render, Cloudflare Pages and R2 chosen (ADR 0031). Build definitions and release workflow exist. | Staging and production environments, health checks, restart policies and private networking (production plan steps 4 and 5). |
| Secrets management | Each app reads its own `.env` locally. Production expects injected environment variables. | Store SQL, R2, Pinecone, OpenRouter, Gemini and internal service tokens in the platform secret store, with rotation and least-privilege scopes. |
| Service-to-service trust | Per-caller bearer tokens on internal routes (ADR 0008, ADR 0016). | mTLS or workload identity, and private network access so the RAG service, Agent Runtime and worker are unreachable from the internet. |
| Durable checkpointer | SQLite LangGraph checkpointer on local disk, with a single writer. | A persistent disk with backups, or a server-backed checkpointer; test restart, redeploy and checkpoint failure (production plan step 2.2). |
| Data | PostgreSQL locally (ADR 0032). Migrations are versioned and verified at startup. | A managed PostgreSQL database, plus backup, restore and rollback exercised against staging data, and retention and deletion rules. |
| Load | Basic timings only. | Load-test SSE polling and the outbox claim query. |
| Gateway controls | Upload size and type checks and rate limits in the API. | Edge rate limits and size limits in front of the API. |
