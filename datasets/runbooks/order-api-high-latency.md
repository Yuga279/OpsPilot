# Order API high latency

Applies to the Order API in production and staging. The Order API accepts customer orders, calls the Inventory API to reserve stock, calls the Payment API to authorize payment, and then writes the order. High latency here is often caused by a dependency, so find the slow step before changing anything in the Order API itself.

## Symptoms

- Order API p95 latency is above 1,500 ms; the normal level is about 300 ms.
- Checkout requests time out in the web client, and the order-creation success rate falls.
- Traces show long spans on outbound calls rather than on Order API code.
- The error rate may rise slightly with HTTP 504 responses, caused by the gateway timeout of 10 seconds.

## Diagnosis

### Break down latency by dependency

Open a trace of a slow order and read the span durations. Compare the Inventory API call, the Payment API call, and the order database write. The slowest span owns the problem. If the Payment API span is slow, switch to the Payment API runbooks, because the Order API only shows a downstream effect and its own settings are not at fault.

### Check thread and queue saturation

Look at the Order API worker thread pool and the request queue length. A full request queue with idle CPU means threads are blocked waiting for dependencies. A full queue with high CPU means the service is short of compute.

### Check the order database

Review the order database write latency and lock waits. If the order table has grown past its expected size, look at the oldest rows and the archive job. A stalled archive job can double the table size over a week.

## Mitigation

### Reduce the outbound timeout

Lower the Order API outbound call timeout for the slow dependency from 8 seconds to 3 seconds so that threads are freed faster and the circuit breaker opens sooner. Callers will see fast errors in place of slow requests, which protects the rest of the system.

### Scale out the Order API

If CPU is above 75% and the dependencies are healthy, add replicas. Scale from the current count to a maximum of 12 replicas and watch the database connection count while doing so.

### Enable degraded checkout

Turn on the `order.degraded-checkout` flag, which skips the optional recommendation lookup. This removes one dependency call from each order.

## Rollback

If latency began after an Order API release, use the deployment rollback runbook. If it began after a configuration edit, use the elevated 5xx after a configuration change runbook, which also covers reverting settings.

## Verification

- Order API p95 latency is below 500 ms for 15 minutes.
- The checkout success rate is above 99%.
- The circuit breaker state for each dependency is closed.

## Escalation

Page the Orders engineering lead if latency stays above 1,500 ms after mitigation. Involve the owning team of the slow dependency as soon as the trace shows where the time is spent.
