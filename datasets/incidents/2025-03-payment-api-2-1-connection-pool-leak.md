# INC-2025-031: Payment API connection-pool leak in version 2.1.3

## Summary

On a weekday afternoon, the Payment API became slow and then failed a large share of payment authorizations. The cause was a connection leak in release 2.1.3, which exhausted the database connection pool. The incident lasted 47 minutes. About 1,900 payments failed and were retried later by customers.

## Timeline

- 13:05 UTC: Payment API 2.1.3 is deployed to production.
- 13:30 UTC: Pool utilization begins to rise on all instances.
- 13:41 UTC: The p95 latency alert fires at 1,100 ms.
- 13:44 UTC: The on-call engineer sees the pool at 100% and restarts one instance. Service improves for about 10 minutes.
- 13:58 UTC: The pool is full again on the restarted instance, which shows that the cause is not one stuck instance.
- 14:06 UTC: The engineer finds idle-in-transaction sessions from the Payment API account and links the start of the leak to the 2.1.3 deployment.
- 14:12 UTC: Rollback to 2.1.2 starts.
- 14:22 UTC: Rollback completes; pool utilization falls to 35%.
- 14:30 UTC: Service is verified and the incident is closed.

## Root cause

Release 2.1.3 added a retry wrapper around the payment ledger write. On the retry path, the original database connection was not disposed when the second attempt succeeded. Each retried write therefore leaked one connection. Retries were rare in testing, so the leak was not found before release.

## Resolution

The release was rolled back to 2.1.2. A fixed build, 2.1.4, disposed the connection in a finally block and was released two days later, after a regression test was added.

## Follow-ups

- Add an integration test that fails if the pool in-use count does not return to its starting value after a retry.
- Add an alert for pool utilization above 80% for 5 minutes, in addition to the latency alert.
- Update the pool exhaustion runbook to say that a restart is only a stopgap when a recent release is the cause.
- Review all retry wrappers in the Payment API for the same pattern.
