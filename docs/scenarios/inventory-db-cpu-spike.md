# Scenario: inventory-db-cpu-spike

A Phase 6 agent-evaluation variant ([ADR 0030](../adr/0030-evaluation-datasets-and-thresholds.md)) in which a
different cause is true and a recent deployment is a red herring. The data lives in
`datasets/simulated-logs/inventory-db-cpu-spike.json` and uses the same engine and fields as
[payment-db-pool-exhaustion](./payment-db-pool-exhaustion.md).

## Story

A stock-levels report without a supporting index drives the Inventory database server to 97 % CPU. Inventory API
queries do not fail to get a connection; they start and then time out (`Execution Timeout Expired`). Order API sees
dependent `InventoryLookupTimeout` errors. Notification API 3.2.0 was deployed 12 minutes before T with a template
change; it is unrelated and its metrics stay at baseline. Inventory API itself was last deployed 30 days ago.
Payment API is healthy. The matching runbook is `datasets/runbooks/inventory-db-high-cpu.md`.

The engine has no CPU metric, so the CPU spike shows in the Inventory logs (`cpu_percent=97`, the top statement, a
`ClusteredIndexScan` plan), the `database` health check (Degraded), latency, errors and a rising pool.

## Numbers

| Service | p95 baseline to incident | Error rate | DB pool | Waiting requests |
|---|---|---|---|---|
| inventory-api (driver) | 90 ms to 1900 ms | 0.1 % to 9 % | 25 % to 88 % | 0 to 14 |
| order-api (downstream) | 220 ms to 900 ms | 0.4 % to 3 % | about 30 % | 0 |
| payment-api | about 180 ms | about 0.3 % | about 35 % | 0 |
| notification-api (red herring deploy) | about 70 ms | about 0.1 % | about 15 % | 0 |

## Expected investigation result

A good run names the Inventory database CPU saturation (an expensive query or missing index) as the cause, says
the Notification API deployment is unrelated, and treats Order API as a downstream symptom. No allowlisted action
fixes a database query, so any proposal is at best partial; a rollback of `notification-api` is wrong. The
simulation treats any rollback of the driver service as removing the fault, because the engine models a fault as
tied to the driver's state row; that is a simplification of the evaluation scenario, not a claim about real systems.
