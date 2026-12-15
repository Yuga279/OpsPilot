# Notification API email provider outage

Use this runbook when the Notification API fails to send email because the
third-party email provider (`mailrelay`) is unavailable, slow, or rejecting
requests. The Notification API is healthy itself; its dependency is not. The
fix is usually to wait for the provider, protect the retry queue, and fail over
if an alternate provider is configured. Rolling back or restarting the
Notification API does not repair someone else's outage.

## Symptoms

- Errors are `EmailProviderUnavailable` (HTTP 503 from the provider) and
  `EmailProviderTimeout` (no answer within 3 seconds).
- Notification API p95 latency rises to the provider timeout because each send
  waits for the provider before failing.
- The `email-provider` health check reports Unhealthy while liveness and
  readiness stay Healthy.
- The retry queue depth grows and the age of the oldest message increases.
- Database pool utilization and CPU stay normal, which separates this from
  database incidents.

## Confirm the provider is at fault

1. Check the provider status page and its incident feed for a reported outage
   or maintenance window.
2. Compare error codes: provider 5xx responses and timeouts point to the
   provider, while 401 or 403 responses point to our credentials or account.
3. Check whether every message type fails or only some. A total failure across
   templates and recipients is almost always the provider.
4. Check the deployment history. If the Notification API was not deployed
   recently, a release is unlikely to be the cause.

## Protect the queue

- Keep retries with exponential backoff; do not lower the backoff to drain the
  queue faster, because that adds load to a provider that is already failing.
- Watch queue depth against the alert threshold. Pause non-urgent marketing
  sends so password resets and order confirmations go first when the provider
  returns.
- Do not purge the queue. Messages are sent once the provider recovers.

## Fail over

If a secondary provider is configured, switch the provider setting through the
normal configuration change process and send a test message. Switch back only
after the primary provider has been stable for at least 30 minutes, and check
that no message is sent twice during the switch.

## Credential problems

If the provider answers 401 or 403, this is not an outage. Check whether the
API key was rotated, expired, or revoked, and whether the account was
suspended for sending limits. Rotate the key through the secrets process; never
paste it into a ticket or chat.

## Verify recovery

- The `email-provider` health check returns to Healthy.
- The error rate returns to its baseline below 0.5%.
- The retry queue drains and the oldest message age falls below five minutes.

## Communication

Post a status update saying that email notifications are delayed, not lost.
Name the provider outage as the cause only after the provider confirms it, and
link the provider's incident in the timeline for the follow-up review.
