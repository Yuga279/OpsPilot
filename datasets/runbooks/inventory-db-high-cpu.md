# Inventory database high CPU

Use this runbook when the Inventory API slows down or times out and the
Inventory database server (`inventory-db`) reports sustained high CPU. The
usual cause is one expensive statement, often a report or a batch job that
scans a large table because an index is missing or a plan regressed. More
replicas of the Inventory API do not help: they send more queries to the same
saturated database.

## Symptoms

- Inventory API p95 latency rises from under 100 ms to more than a second.
- Errors are `SqlCommandTimeout` or `Execution Timeout Expired`: the query
  started but did not finish in time. This differs from pool exhaustion, where
  the error says no connection could be obtained from the pool.
- The `database` health check reports Degraded while liveness stays Healthy.
- Pool utilization climbs because each slow query holds its connection longer,
  but the pool is a consequence, not the cause.
- Order API reports `InventoryLookupTimeout` errors because checkout waits on
  stock lookups.

## Confirm the database is the bottleneck

1. Check the database server CPU. Sustained values above 90% for more than five
   minutes confirm saturation.
2. List the top statements by CPU time over the last 15 minutes. One statement
   that accounts for most of the CPU is the strongest signal.
3. Look for slow-query log lines from the Inventory API that name the same
   statement and mention a scan (`ClusteredIndexScan`, `TableScan`).
4. Compare with the baseline. If CPU was normal yesterday at the same hour, look
   for what changed: a new report schedule, a statistics update, data growth, or
   a dropped index.

## Rule out a deployment

Inventory incidents are often blamed on the most recent deployment anywhere in
the platform. Check the deployment history of the Inventory API itself, not of
its neighbours. A deployment to another service that does not call the
Inventory database (for example a Notification API template change) is a
coincidence unless its own metrics also moved. Roll back only when the
Inventory API changed and the timing matches the start of the CPU rise.

## Mitigate

- Stop or reschedule the expensive job if it is a report or batch export. This
  is usually the fastest and safest step.
- Kill long-running sessions of the offending statement only if they are
  read-only and the owner agrees.
- Add the missing index or force the previous plan during a change window;
  both need database review.
- Restarting the Inventory API resets its connections but does not reduce
  database CPU, so expect at most a short partial recovery.
- Scaling the Inventory API adds load to the database and can make the
  incident worse.

## Verify recovery

- Database CPU returns below 60% and stays there for ten minutes.
- Inventory API p95 returns to its normal range and timeouts stop.
- Order API `InventoryLookupTimeout` errors return to zero.

## Escalation

Page the database on-call engineer if CPU stays above 90% for 15 minutes after
the expensive job is stopped, or if the top statement cannot be identified.
Record the statement, its plan, and the index change in the incident timeline
so the follow-up review can add a regression test for the query plan.
