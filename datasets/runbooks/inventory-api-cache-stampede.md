# Inventory API cache stampede

Applies to the Inventory API and its Redis-style cache of stock levels. A cache stampede happens when many cache entries expire together, or a hot key is evicted, and a burst of requests all go to the database to rebuild the same values.

## Symptoms

- The cache hit ratio falls from about 95% to below 40% within a minute.
- Inventory database CPU and read I/O spike at the same moment.
- Inventory API p95 latency rises sharply, then recovers, then spikes again in a repeating cycle.
- The Order API sees slow stock reservation calls.

## Diagnosis

### Confirm synchronized expiry

Plot the time-to-live of keys by creation time. If most keys were written during the same warm-up job and share one fixed TTL, they will expire together. Check for a recent cache flush, restart, or deployment, because each of these empties the cache.

### Identify the hot keys

Use the cache key statistics to list the top 20 keys by miss count. A small number of popular product keys causing most of the misses points to a hot-key stampede, not to a general cache failure.

### Check database read load

Check that the database is receiving many identical queries for the same product id. Identical concurrent queries confirm that the requests are not being coalesced.

## Mitigation

### Enable request coalescing

Turn on the `inventory.single-flight` setting. With single-flight enabled, only one request per key rebuilds the value while other requests wait for the result. This removes the burst on the database.

### Add jitter to expiry

Set the TTL jitter to 20% so that keys no longer expire at the same moment. The default TTL is 300 seconds, so entries then expire between 240 and 360 seconds.

### Warm the cache gradually

After a flush or restart, run the warm-up job with a rate limit of 200 keys per second rather than starting it at full speed.

## Rollback

If the stampede began with a deployment that changed key names or TTLs, roll back using the deployment rollback runbook. Do not flush the cache as part of a rollback unless required, because a flush causes a new stampede.

## Verification

- The cache hit ratio returns above 90%.
- Database CPU returns to its normal level of under 40%.
- Inventory API p95 latency stays below 250 ms for 15 minutes with no repeating spikes.

## Escalation

Page the Inventory engineering lead if the hit ratio stays below 60% for 20 minutes after mitigation. Page the cache platform on-call engineer if cache nodes are unreachable or memory is full.
