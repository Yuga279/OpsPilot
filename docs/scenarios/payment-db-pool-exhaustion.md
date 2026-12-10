# Scenario: payment-db-pool-exhaustion

The simulated incident behind Phase 4 (see [ADR 0007](../adr/0007-dotnet-simulation-evidence.md) and the
[investigation contract](../api-contracts/investigation-v1.md), section 6). The data lives in
`datasets/simulated-logs/payment-db-pool-exhaustion.json`; the build embeds it into `OpsPilot.Application`, and
the pure engine in `OpsPilot.Application/Simulation` turns it into evidence.

## Story

Payment API 2.4.0 (previous 2.3.1) was deployed 25 minutes before the incident start T. It leaks database
connections. Payment values ramp linearly from T - 25 min to T and stay at the incident level afterwards. Order API
shows dependent `PaymentGatewayTimeout` errors, which is a red herring: its own database pool stays near 30 %.
Inventory API and Notification API stay healthy. The runbook that matches is
`datasets/runbooks/payment-api-db-connection-pool-exhaustion.md`; the earlier incident
`datasets/incidents/2025-03-payment-api-2-1-connection-pool-leak.md` is similar.

## Numbers

| Service | p95 baseline to incident | Error rate | DB pool | Waiting requests |
|---|---|---|---|---|
| payment-api | 180 ms to 2400 ms | 0.3 % to 18 % | 35 % to 100 % | 0 to 42 |
| order-api (red herring) | 220 ms to 1650 ms | 0.4 % to 6 % | about 30 % | 0 |
| inventory-api | about 90 ms | about 0.1 % | about 25 % | 0 |
| notification-api | about 70 ms | about 0.1 % | about 15 % | 0 |

- Payment logs from T - 10 min show `SqlException: Timeout expired ... waiting for a connection from the pool`,
  `PaymentFailed ... reason=db_timeout` and `PoolExhausted` warnings, increasing with the ramp.
- Order API logs show `PaymentGatewayTimeout calling payment-api`.
- Payment deployments in the last 7 days: 2.3.1 (3 days before T) and 2.4.0 (T - 25 min).
- p50 and p99 are fixed ratios of p95 (0.35 and 1.6).

## Determinism

Values carry jitter (latency +/- 3 %, error rate +/- 5 % relative, pool +/- 1.5 points, waiting up to 7 % lower).
The jitter is a stable hash (FNV-1a with a splitmix64 finalizer, not `string.GetHashCode`) of tenant, service,
metric and minute, so a fixed clock and fixed state rows always produce the same evidence. Once payment reaches the
incident level the pool is exactly 100 %.

## State

`simulation.ServiceStates` holds one row per tenant and service. `ScenarioStartedAtUtc` (T) and `ActiveScenario`
are set on the payment-api row only; the other services follow it through `drivenBy` in the JSON. If a Phase 5
action clears `ActiveScenario`, every curve returns to baseline.

Seed and reset:

- `scripts/Seed-DevelopmentData.ps1` creates or re-anchors the four rows with T = now - 5 minutes and creates the
  incident "Payment API checkout failures and high latency" (`Source = Seed`, service `payment-api`, severity High).
- `POST /api/dev/simulation/reset` (Admin, Development only) restores the rows for the caller's tenant with
  T = now - 5 minutes. It does not create the incident.

## Expected investigation result

A good run finds the connection pool as the cause, ties it to the 2.4.0 deployment, discounts Order API as a
downstream symptom, cites the payment pool runbook, and proposes `RollbackDeployment` of `payment-api` to 2.3.1.
