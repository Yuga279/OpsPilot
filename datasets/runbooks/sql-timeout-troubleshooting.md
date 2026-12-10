# SQL timeout troubleshooting

Applies to any OpsPilot demo service that reports SQL command timeouts against the shared relational database. Use this runbook to find out whether a timeout comes from a slow query, a lock, a saturated database, or a client-side limit.

## Symptoms

- Logs contain "Execution Timeout Expired" or "command timeout" errors from the data access layer.
- Latency on endpoints that read or write the same tables rises, while unrelated endpoints stay healthy.
- Retries from clients increase request volume and make the timeouts worse.

Note that a timeout while waiting for a connection from the pool is a different failure. If the message mentions the pool, use the connection-pool runbook instead.

## Diagnosis

### Identify the slow statement

Read the timeout log entry for the statement name or query hash. Look up that hash in the query store and compare the current average duration with the last seven days. A statement that is ten times slower than normal usually lost its index or changed its plan.

### Check for blocking and locks

Run the blocking-sessions report on the database. If one session holds locks and many sessions wait on it, find the head blocker and its statement. Long transactions started by batch jobs or by a stuck migration are the usual head blockers. Record the session id, the login name, and how long the transaction has been open.

### Compare the execution plan

Open the actual execution plan for the slow statement. A table scan where an index seek used to occur, or a very large estimated-versus-actual row difference, suggests stale statistics. Update statistics on the affected table during a quiet window and test the statement again.

### Check database resource saturation

Look at CPU, data I/O, and log write wait on the database host. If CPU is above 90% for all queries, the problem is not one statement. Look for a runaway query or a sudden traffic increase. If disk space is low, follow the database host disk-space runbook.

## Mitigation

### Cancel the head blocker

If a single long transaction blocks others and the owner agrees, end that session. Never end a session that is performing a migration or a backup restore without approval from the database on-call engineer.

### Raise the command timeout carefully

Only raise the client command timeout as a short bridge while a fix is prepared. The default is 30 seconds; do not set it above 60 seconds, because longer timeouts hold connections and can lead to pool exhaustion.

### Add or restore a missing index

If the plan shows a scan on a filter column, create the index online and watch log growth. Review the change with the database on-call engineer first.

## Rollback

If the timeouts began after a schema change or a deployment, revert that change. For application releases follow the deployment rollback runbook. For a schema change, apply the paired down-migration only if the migration notes say it is safe.

## Verification

- The statement duration in the query store returns to within 20% of its seven-day average.
- No timeout entries appear in the logs for 15 minutes.
- The blocking report shows no session blocked for more than 5 seconds.

## Escalation

Page the database on-call engineer if the head blocker cannot be identified within 15 minutes, or if CPU stays above 90% after the heavy query is stopped.
