# Payment API database connection-pool exhaustion

Owner: Payments on-call team, OpsPilot demo. Applies to the Payment API in production and staging. This runbook covers the case where Payment API instances run out of database connections because connections are checked out and never returned, or because demand outgrows the pool.

## Symptoms

- The Payment API p95 latency climbs from its normal level of about 180 ms to more than 2,000 ms within minutes.
- The error rate rises from the usual 0.3% to double digits, mostly HTTP 500 and 504 responses on payment authorization.
- Pool utilization (`payment_db_pool_in_use` divided by `payment_db_pool_max`) sits at 100% and does not fall when traffic falls.
- The `payment_db_pool_waiting` gauge shows requests queued for a connection.
- Application logs contain "Timeout expired while waiting for a connection from the pool" and failed payment records with the reason `db_pool_timeout`.
- The Order API reports dependent errors when it calls Payment API. Treat these as a downstream effect, not as a separate fault.

## Diagnosis

### Check pool metrics

Open the Payment API dashboard and look at pool in-use, pool waiting, and pool wait time for each instance. A pool that is exhausted on every instance points to a leak or a code regression. A pool that is exhausted on one instance only points to a stuck instance.

Compare the in-use count with the number of requests in flight. If in-use stays at the maximum while in-flight requests are low, connections are being held without work.

### Look for leaked connections

Query the database for sessions opened by the Payment API service account that are idle in transaction for more than 60 seconds. A growing count of idle sessions that belong to the service, with no running statement, is the signature of a connection leak. Typical causes are a code path that returns early without disposing the connection, or an exception handler that skips the cleanup block.

### Correlate with recent deployments

Check the deployment history for the Payment API. A leak that begins within an hour of a release is almost always caused by that release. Compare the time the pool utilization started to climb with the deployment timestamp. Version 2.4.0, for example, introduced a refund lookup that did not release its connection on the not-found path.

## Mitigation

### Restart the affected instances

Restart the Payment API instances one at a time so that capacity is never below two healthy instances. A restart drops all held connections and restores service for a short time. Expect the leak to return within 15 to 30 minutes if the cause is a code regression, so a restart is a stopgap and not a fix.

### Raise the pool limit temporarily

If the database has headroom, raise `payment_db_pool_max` from 50 to 80 through the configuration service. Check that total connections across all instances stay below 70% of the database connection limit. Do not raise the limit when the database is already above 80% of its connection limit, because that moves the failure to the database.

## Rollback

If the leak started after a release, roll back to the previous Payment API version by following the deployment rollback runbook. Rollback is the preferred fix for a leak introduced by a release, because it removes the cause instead of hiding it. Keep the faulty version out of the pipeline until a fix with a regression test is merged.

## Verification

- Pool utilization drops below 60% within 10 minutes of the mitigation.
- The waiting gauge returns to zero.
- p95 latency returns to about 180 ms and the error rate to about 0.3%.
- No new `db_pool_timeout` log entries appear for 15 minutes.
- The count of idle-in-transaction sessions for the service account stays flat.

## Escalation

Page the Payments engineering lead if utilization stays at 100% after a restart and rollback, or if failed payments exceed 500 in 10 minutes. Page the database on-call engineer if the database connection count is above 90% of its limit. Notify the incident commander when customer-visible payment failures last more than 15 minutes.
