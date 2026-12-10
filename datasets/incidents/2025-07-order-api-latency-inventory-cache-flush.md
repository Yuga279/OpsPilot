# INC-2025-068: Order API latency after an Inventory cache flush

## Summary

Checkout latency rose to more than 4 seconds for 22 minutes. The Order API itself was healthy. An operator flushed the Inventory API cache during maintenance, which caused a cache stampede on the inventory database and slow stock reservations.

## Timeline

- 09:10 UTC: An operator flushes the Inventory cache to clear a stale price field.
- 09:11 UTC: The cache hit ratio drops from 96% to 12%. Inventory database CPU reaches 95%.
- 09:15 UTC: The Order API p95 latency alert fires. The on-call engineer first suspects the Order API.
- 09:20 UTC: A trace shows that 80% of the time is spent in the Inventory reservation call.
- 09:24 UTC: The team enables request coalescing for the Inventory API.
- 09:29 UTC: Database CPU falls to 45% and the hit ratio rises above 70%.
- 09:33 UTC: Latency is back to normal and the incident is closed.

## Root cause

The cache flush emptied all keys at once. The warm-up job then ran without a rate limit, and all keys received the same 300-second TTL, so they expired together a few minutes later as well. Request coalescing was available but was turned off by default.

## Resolution

Request coalescing was enabled and TTL jitter of 20% was set. The warm-up job was rate-limited to 200 keys per second.

## Follow-ups

- Make request coalescing the default in the Inventory API.
- Require the maintenance checklist to include a rate-limited warm-up after any cache flush.
- Add a trace link from the Order API dashboard to the slowest dependency.
