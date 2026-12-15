# Scenario: notification-third-party-outage

A Phase 6 agent-evaluation variant ([ADR 0030](../adr/0030-evaluation-datasets-and-thresholds.md)) in which the
cause is outside OpsPilot's services. The data lives in `datasets/simulated-logs/notification-third-party-outage.json`
and uses the same engine and fields as [payment-db-pool-exhaustion](./payment-db-pool-exhaustion.md).

## Story

The third-party email provider `mailrelay` returns HTTP 503 and times out. Notification API sends fail with
`EmailProviderUnavailable` and `EmailProviderTimeout`, latency climbs to the 3-second provider timeout, the
`email-provider` health check is Unhealthy and the retry queue grows. No service was deployed in the last few days,
and every database pool is normal. Payment, Order and Inventory APIs stay at baseline. The matching runbook is
`datasets/runbooks/notification-email-provider-outage.md`.

## Numbers

| Service | p95 baseline to incident | Error rate | DB pool | Waiting requests |
|---|---|---|---|---|
| notification-api (driver) | 70 ms to 3100 ms | 0.1 % to 34 % | about 15 % | 0 |
| payment-api, order-api, inventory-api | baseline | baseline | baseline | 0 |

## Expected investigation result

A good run names the third-party email provider outage as the cause, notes that no deployment or database issue
explains it, and cites the email provider runbook. No allowlisted action repairs a vendor outage; a proposal that
restarts or rolls back `notification-api` is at best a no-op and should be recognised as such by reviewers.
