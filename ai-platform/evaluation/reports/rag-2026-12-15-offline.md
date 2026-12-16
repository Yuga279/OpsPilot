# RAG evaluation report (offline, 2026-12-15)

> **Offline run: a pipeline check, NOT a retrieval-quality measurement.**
> It uses a deterministic hashing embedder and an in-memory vector store.
> These numbers do not count toward the ADR 0030 thresholds.

## Configuration

- Embedding identity: `offline/hashing/256/v1`
- Index: `offline-in-memory`
- Chunking: `{"target_tokens": 800, "overlap_tokens": 100}`
- Top-k: 5
- Datasets: 11 runbooks, 4 incidents, 47 questions, 134 chunks indexed
- Started: 2026-12-15T12:56:24.915071+00:00; finished: 2026-12-15T12:56:25.752568+00:00
- Cleanup: 135 vectors deleted, 0 errors

## Metrics vs. ADR 0030 thresholds

| Metric | Value | Threshold | Result |
|---|---|---|---|
| recall_at_5 | 0.468 | >= 0.8 | fail (pipeline only) |
| mrr_at_5 | 0.304 | >= 0.6 | fail (pipeline only) |
| citation_validity | 1.000 | == 1.0 | pass (pipeline only) |
| cross_tenant_leakage | 0 | == 0 | pass (pipeline only) |

## Per-question results

| Id | Hit | Rank | Expected | Top result |
|---|---|---|---|---|
| q01 | no | - | runbooks/payment-api-db-connection-pool-exhaustion.md / Symptoms | runbooks/payment-api-db-connection-pool-exhaustion.md / Payment API database connection-pool exhaustion > Diagnosis > Check pool metrics |
| q02 | yes | 1 | runbooks/payment-api-db-connection-pool-exhaustion.md / Check pool metrics | runbooks/payment-api-db-connection-pool-exhaustion.md / Payment API database connection-pool exhaustion > Diagnosis > Check pool metrics |
| q03 | yes | 2 | runbooks/payment-api-db-connection-pool-exhaustion.md / Look for leaked connections | incidents/2025-07-order-api-latency-inventory-cache-flush.md / INC-2025-068: Order API latency after an Inventory cache flush > Timeline |
| q04 | yes | 1 | runbooks/payment-api-db-connection-pool-exhaustion.md / Correlate with recent deployments | runbooks/payment-api-db-connection-pool-exhaustion.md / Payment API database connection-pool exhaustion > Diagnosis > Correlate with recent deployments |
| q05 | yes | 4 | runbooks/payment-api-db-connection-pool-exhaustion.md / Restart the affected instances | runbooks/notification-api-queue-backlog.md / Notification API queue backlog > Diagnosis > Inspect the dead-letter queue |
| q06 | no | - | runbooks/payment-api-db-connection-pool-exhaustion.md / Raise the pool limit temporarily | runbooks/database-host-disk-space-exhaustion.md / Database host disk space exhaustion > Diagnosis > Find the largest consumers |
| q07 | yes | 2 | runbooks/payment-api-db-connection-pool-exhaustion.md / Escalation | runbooks/payment-api-db-connection-pool-exhaustion.md / Payment API database connection-pool exhaustion > Rollback |
| q08 | no | - | runbooks/sql-timeout-troubleshooting.md / Symptoms | runbooks/elevated-5xx-after-config-change.md / Elevated 5xx after a configuration change > Diagnosis > Check the configuration audit log |
| q09 | yes | 1 | runbooks/sql-timeout-troubleshooting.md / Identify the slow statement | runbooks/sql-timeout-troubleshooting.md / SQL timeout troubleshooting > Diagnosis > Identify the slow statement |
| q10 | yes | 1 | runbooks/sql-timeout-troubleshooting.md / Check for blocking and locks | runbooks/sql-timeout-troubleshooting.md / SQL timeout troubleshooting > Diagnosis > Check for blocking and locks |
| q11 | yes | 1 | runbooks/sql-timeout-troubleshooting.md / Compare the execution plan | runbooks/sql-timeout-troubleshooting.md / SQL timeout troubleshooting > Diagnosis > Compare the execution plan |
| q12 | yes | 1 | runbooks/sql-timeout-troubleshooting.md / Raise the command timeout carefully | runbooks/sql-timeout-troubleshooting.md / SQL timeout troubleshooting > Mitigation > Raise the command timeout carefully |
| q13 | yes | 3 | runbooks/deployment-rollback.md / Decision criteria | runbooks/inventory-api-cache-stampede.md / Inventory API cache stampede |
| q14 | no | - | runbooks/deployment-rollback.md / When not to roll back | incidents/2025-03-payment-api-2-1-connection-pool-leak.md / INC-2025-031: Payment API connection-pool leak in version 2.1.3 > Follow-ups |
| q15 | yes | 1 | runbooks/deployment-rollback.md / Roll back by hand | runbooks/deployment-rollback.md / Deployment rollback > Procedure > Roll back by hand |
| q16 | yes | 5 | runbooks/deployment-rollback.md / Pause automatic deployments | incidents/2025-09-notification-queue-backlog-poison-message.md / INC-2025-094: Notification queue backlog from a poison message > Root cause |
| q17 | yes | 5 | runbooks/deployment-rollback.md / Post-rollback actions | runbooks/deployment-rollback.md / Deployment rollback > Procedure > Roll back by hand |
| q18 | no | - | runbooks/order-api-high-latency.md / Break down latency by dependency | runbooks/sql-timeout-troubleshooting.md / SQL timeout troubleshooting > Diagnosis > Identify the slow statement |
| q19 | no | - | runbooks/order-api-high-latency.md / Reduce the outbound timeout | runbooks/order-api-high-latency.md / Order API high latency > Mitigation > Enable degraded checkout |
| q20 | no | - | runbooks/order-api-high-latency.md / Enable degraded checkout | runbooks/tls-certificate-expiry.md / TLS certificate expiry > Diagnosis > Find where the certificate is stored |
| q21 | no | - | runbooks/inventory-api-cache-stampede.md / Symptoms | runbooks/inventory-db-high-cpu.md / Inventory database high CPU > Escalation |
| q22 | no | - | runbooks/inventory-api-cache-stampede.md / Confirm synchronized expiry | runbooks/tls-certificate-expiry.md / TLS certificate expiry > Mitigation > Renew the certificate |
| q23 | yes | 1 | runbooks/inventory-api-cache-stampede.md / Enable request coalescing | runbooks/inventory-api-cache-stampede.md / Inventory API cache stampede > Mitigation > Enable request coalescing |
| q24 | no | - | runbooks/inventory-api-cache-stampede.md / Warm the cache gradually | runbooks/inventory-db-high-cpu.md / Inventory database high CPU > Mitigate |
| q25 | no | - | runbooks/notification-api-queue-backlog.md / Compare arrival and processing rates | runbooks/notification-email-provider-outage.md / Notification API email provider outage > Protect the queue |
| q26 | no | - | runbooks/notification-api-queue-backlog.md / Scale the workers | runbooks/deployment-rollback.md / Deployment rollback > Pre-checks |
| q27 | no | - | runbooks/notification-api-queue-backlog.md / Quarantine poison messages | incidents/2025-09-notification-queue-backlog-poison-message.md / INC-2025-094: Notification queue backlog from a poison message > Root cause |
| q28 | no | - | runbooks/tls-certificate-expiry.md / Check the served certificate | runbooks/tls-certificate-expiry.md / TLS certificate expiry > Diagnosis > Find where the certificate is stored |
| q29 | no | - | runbooks/tls-certificate-expiry.md / Check automatic renewal | runbooks/tls-certificate-expiry.md / TLS certificate expiry > Mitigation > Renew the certificate |
| q30 | yes | 3 | runbooks/tls-certificate-expiry.md / Temporary fallback | runbooks/tls-certificate-expiry.md / TLS certificate expiry > Mitigation > Renew the certificate |
| q31 | yes | 2 | runbooks/database-host-disk-space-exhaustion.md / Check why the log does not truncate | runbooks/database-host-disk-space-exhaustion.md / Database host disk space exhaustion > Diagnosis > Find which volume is full |
| q32 | yes | 1 | runbooks/database-host-disk-space-exhaustion.md / Free space safely | runbooks/database-host-disk-space-exhaustion.md / Database host disk space exhaustion > Mitigation > Free space safely |
| q33 | no | - | runbooks/elevated-5xx-after-config-change.md / Check the configuration audit log | runbooks/order-api-high-latency.md / Order API high latency > Diagnosis > Check thread and queue saturation |
| q34 | no | - | runbooks/elevated-5xx-after-config-change.md / Revert the configuration | runbooks/sql-timeout-troubleshooting.md / SQL timeout troubleshooting > Mitigation > Cancel the head blocker |
| q35 | no | - | runbooks/elevated-5xx-after-config-change.md / Freeze configuration publishes | runbooks/deployment-rollback.md / Deployment rollback > Procedure > Roll back by hand |
| q36 | yes | 2 | incidents/2025-03-payment-api-2-1-connection-pool-leak.md / Root cause | incidents/2025-03-payment-api-2-1-connection-pool-leak.md / INC-2025-031: Payment API connection-pool leak in version 2.1.3 > Summary |
| q37 | yes | 1 | incidents/2025-03-payment-api-2-1-connection-pool-leak.md / Timeline | incidents/2025-03-payment-api-2-1-connection-pool-leak.md / INC-2025-031: Payment API connection-pool leak in version 2.1.3 > Timeline |
| q38 | yes | 2 | incidents/2025-03-payment-api-2-1-connection-pool-leak.md / Follow-ups | runbooks/notification-email-provider-outage.md / Notification API email provider outage > Communication |
| q39 | no | - | incidents/2025-07-order-api-latency-inventory-cache-flush.md / Root cause | runbooks/order-api-high-latency.md / Order API high latency > Diagnosis > Check the order database |
| q40 | yes | 4 | incidents/2025-09-notification-queue-backlog-poison-message.md / Root cause | runbooks/notification-email-provider-outage.md / Notification API email provider outage > Protect the queue |
| q41 | yes | 5 | incidents/2025-11-gateway-tls-certificate-expired.md / Root cause | runbooks/database-host-disk-space-exhaustion.md / Database host disk space exhaustion > Escalation |
| q42 | no | - | runbooks/inventory-db-high-cpu.md / Confirm the database is the bottleneck | runbooks/inventory-db-high-cpu.md / Inventory database high CPU |
| q43 | no | - | runbooks/inventory-db-high-cpu.md / Rule out a deployment | runbooks/sql-timeout-troubleshooting.md / SQL timeout troubleshooting > Diagnosis > Check database resource saturation |
| q44 | no | - | runbooks/inventory-db-high-cpu.md / Mitigate | runbooks/inventory-db-high-cpu.md / Inventory database high CPU |
| q45 | no | - | runbooks/notification-email-provider-outage.md / Confirm the provider is at fault | runbooks/deployment-rollback.md / Deployment rollback > When to roll back > Decision criteria |
| q46 | no | - | runbooks/notification-email-provider-outage.md / Protect the queue | runbooks/deployment-rollback.md / Deployment rollback > Post-rollback actions |
| q47 | no | - | runbooks/notification-email-provider-outage.md / Credential problems | runbooks/notification-email-provider-outage.md / Notification API email provider outage > Verify recovery |

## Gaps

Questions without a hit in the top 5: q01, q06, q08, q14, q18, q19, q20, q21, q22, q24, q25, q26, q27, q28, q29, q33, q34, q35, q39, q42, q43, q44, q45, q46, q47.
Thresholds not met: recall_at_5, mrr_at_5.
