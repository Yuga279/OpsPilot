# Notification API queue backlog

Applies to the Notification API, which sends email and push messages by reading jobs from a message queue. A backlog means jobs arrive faster than workers process them, or workers have stopped processing.

## Symptoms

- The queue depth `notification_queue_depth` grows continuously and the age of the oldest message exceeds 5 minutes.
- Customers report late order confirmation emails.
- Worker throughput drops below the arrival rate.
- The dead-letter queue starts to fill.

## Diagnosis

### Compare arrival and processing rates

Read the enqueue rate and the dequeue rate from the dashboard. If the enqueue rate has jumped, look for a bulk campaign or a retry storm. If the dequeue rate has dropped, the workers are the problem.

### Inspect worker health

Check worker logs for repeated exceptions on one message type. A single malformed message that is retried again and again can block a worker. Check also that workers are not paused by an expired credential for the email provider.

### Inspect the dead-letter queue

Sample five messages from the dead-letter queue. A common error across them, such as a provider rejection or a template error, shows the cause. Do not replay dead-letter messages until the cause is fixed.

### Check the email provider status

Confirm that the email provider reports no outage and that the Notification API has not been throttled. Provider throttling shows as HTTP 429 responses in the worker logs. If throttled, reduce the worker count to the provider limit and let the queue drain slowly instead of retrying at full speed, because a retry storm extends the throttling period.

## Mitigation

### Scale the workers

Increase the worker count from 4 to 10. Watch the provider rate limit; the email provider accepts at most 50 messages per second, so more workers will not help beyond that.

### Pause the bulk sender

Pause the marketing campaign sender so that transactional messages, such as order confirmations, have priority. Resume it only when the queue age is under one minute.

### Quarantine poison messages

Move any message that failed more than 5 times to the dead-letter queue so it stops blocking workers.

## Rollback

If the backlog began after a Notification API release, follow the deployment rollback runbook. Replay the dead-letter queue after the rollback is complete and verified.

## Verification

- Queue depth falls steadily and the oldest message age is under one minute.
- The dead-letter queue stops growing.
- A test order confirmation email arrives within 30 seconds.

## Escalation

Page the Notification engineering lead if the oldest message age is still above 15 minutes after scaling. Contact the platform team if the message broker is unhealthy.
