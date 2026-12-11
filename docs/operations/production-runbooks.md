# Production Operations, Observability, and Runbooks

This document satisfies Section 7 of the [production deployment plan](../plans/production-deployment.md) for staging and production operations.

## 1. Environments and Topology

- **Environments:** Separate accounts/projects, DNS names, secrets, SQL databases, R2 buckets, and Pinecone indexes for `development`, `staging`, and `production`.
- **Public surface:**
  - `app.<domain>` (Cloudflare static frontend, `VITE_AUTH_MODE=oidc`)
  - `api.<domain>` (Render public `web` service, TLS terminated at proxy, `UseForwardedHeaders` enabled)
- **Private services (Render `pserv`, no public ingress):**
  - `opspilot-worker`
  - `opspilot-rag`
  - `opspilot-agent-runtime` (single instance `numInstances: 1` with persistent disk at `/var/data/checkpoints.sqlite`)

## 2. Observability, Dashboards, and Alerts

All services emit OpenTelemetry traces when `OTEL_EXPORTER_OTLP_ENDPOINT` is configured. Cross-service correlation uses `X-Correlation-Id`, `X-Request-Id`, `X-Tenant-Id`, and W3C `traceparent` propagated across API -> SQL Outbox -> Worker -> RAG / Agent Runtime -> API internal callbacks.

### Recommended Dashboard Panels

1. **API Health & Latency:** HTTP 2xx/4xx/5xx rates, p50/p95/p99 latency on `/api/incidents`, `/api/knowledge/*`, `/api/tasks/*/events` (SSE), and `/health/ready`.
2. **Authentication & Security:** OIDC login errors, `401` spikes, `400 antiforgery_validation_failed` spikes, `403` role denials, and `/internal/v1/*` token rejection counts.
3. **Database & Outbox:** SQL connection pool utilization, query duration, `messaging.OutboxMessages` pending age (`Status = 0`), active leases (`Status = 1`), and dead-letter count (`Status = 3`).
4. **AI & Storage Dependencies:** Pinecone query/upsert error rate & latency, R2 `PutObject`/`GetObject`/`DeleteObject` failures, OpenRouter/Gemini request counts, token usage, fallback activations, and `429`/timeout errors.
5. **Investigations & Checkpoints:** Active `InvestigationTasks`, watchdog requeues (`investigation.requeued`), `watchdog_timeout` events, and Agent Runtime checkpoint open/cleanup failures.

### Alert Thresholds (Route to On-Call Owner)

| Signal | Condition | Severity | Action |
|---|---|---|---|
| `/health/ready` non-200 on any service | > 1 minute | Critical | Inspect Render logs, SQL/Pinecone/R2 connectivity, or env configuration |
| API 5xx error rate | > 2% over 5 min | Critical | Check trace IDs in OTLP collector; initiate rollback if regression |
| Outbox dead-letter count (`Status = 3`) | Increases by >= 1 | High | Run *Failed Outbox Messages* runbook |
| Outbox oldest pending message age | > 120 seconds | High | Verify `opspilot-worker` health and downstream RAG/Agent availability |
| Investigation `watchdog_timeout` rate | >= 2 in 15 min | High | Check Agent Runtime health, checkpoints disk space, and LLM provider status |
| OpenRouter / Gemini error or spend spike | > 10% errors or > 80% daily budget | High | Run *Provider Outage / Spend Spike* runbook |
| `/api/dev/sign-in` returns non-404 outside Dev | Any occurrence | Critical | Immediately take API offline; verify `ASPNETCORE_ENVIRONMENT=Production` and `DevAuth__Enabled=false` |

## 3. Operational Runbooks

### 3.1 Failed Outbox Messages (`messaging.OutboxMessages`)

1. Query dead-lettered or stuck rows in SQL Server:
   ```sql
   SELECT TOP 50 Id, TenantId, Type, Attempts, Status, LastError, CreatedAtUtc, AvailableAtUtc, LeaseExpiresAtUtc
   FROM messaging.OutboxMessages
   WHERE Status = 3 OR (Status = 1 AND LeaseExpiresAtUtc < SYSUTCDATETIME())
   ORDER BY CreatedAtUtc DESC;
   ```
2. Inspect `CorrelationId` in the OTLP trace backend and worker logs to identify root cause (transient downstream outage, malformed payload, missing R2 object, or Pinecone identity mismatch).
3. Fix the underlying dependency issue first.
4. To safely replay a dead-lettered message once the dependency is healthy, reset `Status = 0`, `Attempts = 0`, `LockOwner = NULL`, `LeaseExpiresAtUtc = NULL`, and `AvailableAtUtc = SYSUTCDATETIME()` for the specific `Id`. Never bulk-requeue without verifying idempotency.

### 3.2 LLM / Embedding Provider Outage or Unexpected Spend

1. **Outage:**
   - Check OpenRouter and Gemini status pages and Render service logs for `opspilot-rag` and `opspilot-agent-runtime`.
   - If OpenRouter is degraded and `GEMINI_FALLBACK_ENABLED=true`, Agent Runtime automatically falls back to `GEMINI_MODEL` while preserving typed output schemas (ADR 0005).
   - For embeddings (`opspilot-rag`), **never** switch embedding provider/model on an existing index (ADR 0004). Failed indexing jobs stay retryable via outbox/re-index once the embedding provider recovers.
2. **Unexpected model spend / abuse:**
   - Lower API rate limits (`KnowledgeSearch__PermitsPerMinute`, `KnowledgeUpload__PermitsPerMinute`, `InvestigationStart__PermitsPerMinute`) and gateway/Cloudflare WAF limits.
   - Rotate compromised provider API keys at the provider console and in Render secrets, or temporarily disable `GEMINI_FALLBACK_ENABLED` / pause `opspilot-worker` while investigating abuse.

### 3.3 Cloudflare R2 Restore & Verification

1. Enable R2 bucket versioning and lifecycle retention in Cloudflare R2 for staging and production buckets (never make buckets public).
2. Restore a deleted or corrupted object version in R2 using the storage key recorded in `knowledge.KnowledgeDocuments.StorageKey` (`{Prefix}/{TenantId}/{DocumentId}/v{Version}{Extension}`).
3. Verify byte integrity against `knowledge.KnowledgeDocuments.Sha256`.
4. Trigger document re-indexing via `POST /api/knowledge/documents/{id}/reindex` (Admin role) so Pinecone vectors match the restored content.

### 3.4 Managed SQL Server Backup & Restore

1. Automated daily full backups and point-in-time recovery (PITR) transaction log backups must be active on the managed SQL Server instance (minimum 7-day retention in staging, 30-day in production).
2. **Restore procedure:**
   - Pause `opspilot-worker` first so no outbox jobs are dispatched against partial state.
   - Restore to a new point-in-time database instance/name in the managed SQL console.
   - Run `OpsPilot.Migrations --verify` against the restored database to verify `dbo.OpsPilotSchemaMigrations` matches the running release.
   - Point `ConnectionStrings__Default` on `opspilot-api` and `opspilot-worker` to the restored database, verify `/health/ready`, then resume `opspilot-worker`.
3. Reconcile any documents uploaded after the PITR timestamp by checking R2 objects vs `knowledge.KnowledgeDocuments`, and re-run `POST /api/knowledge/reindex` if needed.

### 3.5 Pinecone Re-Index

1. Provision or validate the target index using `scripts/Provision-PineconeEmbeddingIndex.ps1` (or equivalent controlled script) before switching `opspilot-rag` configuration.
2. Never reuse an index across different `PINECONE_INDEX_EMBEDDING_IDENTITY` values (ADR 0004).
3. Verify `GET /health/ready` on `opspilot-rag` reports `"status": "configured"` and `"external_connectivity": "checked"`.
4. Trigger `POST /api/knowledge/reindex` as an Admin to re-enqueue all active tenant documents through the outbox and worker.

### 3.6 Zero-Downtime Secret & Service-Token Rotation

Internal service tokens (`DOTNET_API_TO_RAG_TOKEN`, `DOTNET_WORKER_TO_RAG_TOKEN`, `DOTNET_WORKER_TO_AGENT_TOKEN`, `AGENT_RUNTIME_TO_RAG_TOKEN`, `AGENT_RUNTIME_TO_API_TOKEN`) and provider/R2/SQL credentials must be distinct per caller pair and environment:

1. **Service tokens:** Rotate during a low-traffic window by updating the receiving service and calling service in Render secret groups together (e.g., `opspilot-rag` and `opspilot-api` for `DOTNET_API_TO_RAG_TOKEN`), triggering a rolling restart. Verify `/health/ready` and run `scripts/Test-ProductionSmoke.ps1`.
2. **R2 keys:** Create a secondary R2 API token scoped to the single bucket -> update `DocumentStorage__R2__AccessKeyId` / `SecretAccessKey` on `opspilot-api` and `opspilot-worker` -> verify uploads/downloads -> revoke the old R2 token.
3. **OIDC client secret:** Create a secondary secret in the OIDC provider -> update `Auth__Oidc__ClientSecret` on `opspilot-api` -> verify browser OIDC sign-in -> revoke the old secret.

### 3.7 Agent Runtime Checkpoint Recovery

1. `opspilot-agent-runtime` stores LangGraph checkpoints and `completed_tasks` tombstones at `CHECKPOINT_DB_PATH` (`/var/data/checkpoints.sqlite`) on a Render persistent disk (`numInstances: 1`).
2. **Normal restart / deployment:** Render sends `SIGTERM`; Uvicorn waits up to `--timeout-graceful-shutdown 30` while `InvestigationRunner.close()` cancels active asyncio tasks without posting failure results, preserving checkpoints. When the instance restarts, `InvestigationWatchdog` re-dispatches silent tasks (`Attempt < MaxAttempts`) and LangGraph resumes from the last completed node.
3. **Corrupted checkpoint disk recovery:**
   - Replace/restore the Render disk snapshot or remove the corrupted `checkpoints.sqlite` file while `opspilot-agent-runtime` is stopped.
   - Any active `InvestigationTasks` in SQL Server will either be re-dispatched by the watchdog or transition to `TimedOut` (`watchdog_timeout`), allowing engineers to start a fresh investigation from the UI without leaving stuck tasks.

### 3.8 Release & Rollback Procedure

#### Schema Migration Rules (Expand / Contract)
- Never combine destructive schema drops/renames with code cutover in a single release.
- **Expand:** Add new nullable columns/tables in a new numbered `infrastructure/sql/00N-*.sql` script (no `GO` batches, idempotent guards).
- **Deploy:** Run `OpsPilot.Migrations` first, capture output + `--verify`, then update `Database__RequiredSchemaVersion` and roll out `opspilot-rag` / `opspilot-agent-runtime` -> `opspilot-api` -> `opspilot-worker` -> Cloudflare frontend.
- **Contract:** Remove deprecated columns only in a subsequent release after all running code no longer references them.

#### Component Rollback
1. **Pause worker first** if rolling back a change that alters outbox payload or investigation callback semantics.
2. **Stateless services (`api`, `worker`, `rag`, `agent-runtime`, `frontend`):** Roll back to the previous immutable container image digest in Render / previous deployment in Cloudflare Pages.
3. **Database schema:** Prefer forward-fix migrations; only roll back code when the current database schema remains backwards-compatible with the prior release's `Database__RequiredSchemaVersion`.

## 4. Recurring Governance Cadence

- **Monthly:** Provider spend & quota review (OpenRouter, Gemini, Pinecone, R2); dependency vulnerability scan (`dotnet list package --vulnerable`, `npm audit`, `uv lock` updates).
- **Quarterly:** Access & secret review (OIDC roles, R2 tokens, SQL logins, Render/Cloudflare/GitHub permissions); staging SQL PITR + R2 restore + rollback rehearsal.
