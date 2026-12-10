# INC-2025-094: Notification queue backlog from a poison message

## Summary

Order confirmation emails were delayed by up to 40 minutes. A single malformed message in the queue caused workers to fail and retry repeatedly, which blocked processing of other messages.

## Timeline

- 16:20 UTC: A new email template is enabled for refunds.
- 16:32 UTC: Queue depth begins to climb and the oldest message age passes 5 minutes.
- 16:41 UTC: The backlog alert fires. Customer support reports late confirmation emails.
- 16:50 UTC: The on-call engineer scales the workers from 4 to 10, but the backlog keeps growing.
- 17:02 UTC: Worker logs show one refund message failing on a null amount field, again and again.
- 17:06 UTC: The message is moved to the dead-letter queue and the template is disabled.
- 17:25 UTC: The queue is drained and delivery is back to normal.

## Root cause

The refund template assumed that the amount field was always present. A refund with a zero amount sent a null, and the template raised an exception. The worker retried the message without a retry limit, so each worker was repeatedly blocked.

## Resolution

The malformed message was quarantined and the template was fixed to handle a null amount. A retry limit of 5 attempts, followed by dead-lettering, was added.

## Follow-ups

- Add a template unit test for null and zero values.
- Alert when the same message id fails more than 3 times.
- Add scaling advice to the runbook: more workers do not help when one message blocks the queue.
