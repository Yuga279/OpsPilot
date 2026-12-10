# Database host disk space exhaustion

Applies to the hosts that run the shared relational database for the OpsPilot demo services. When a data or log volume is full, the database stops accepting writes and may shut down, which affects every service that uses it.

## Symptoms

- The disk usage alert fires at 85% (warning) or 95% (critical) on the data or log volume.
- Writes fail with "could not extend file" or "transaction log is full".
- Services report write failures while reads still work.
- Backup jobs fail because they cannot create their temporary files.

## Diagnosis

### Find which volume is full

Check the data volume, the transaction log volume, and the temporary volume separately. Each has a different fix. The log volume is the most common culprit in an incident.

### Find the largest consumers

List the largest tables and indexes, and the size of the log files. Check the size of the backup and export folders on the host. A single large table that grew more than 10% in a day suggests a runaway writer or a failed purge job.

### Check why the log does not truncate

If the transaction log is full, check the log reuse wait reason. A long open transaction, a stuck replica, or a failed log backup stops the log from truncating.

## Mitigation

### Free space safely

Delete old exported files and expired backups from the host, only from the folders listed in the retention policy. Never delete database files or active log files by hand.

### Run the log backup

Run a transaction log backup to let the log truncate. Confirm that the backup completed before expecting space to be released.

### Extend the volume

If space is still short, ask the platform team to extend the volume by 20%. Cloud disk extension takes about 10 minutes and needs no downtime.

## Rollback

Do not roll back application deployments to fix disk space unless the growth began with a release that introduced runaway writes. If it did, use the deployment rollback runbook and then purge the unwanted rows in batches.

## Verification

- Disk usage is below 80% on every volume.
- Writes succeed and the services report no write errors for 15 minutes.
- The next log backup and full backup complete.

## Escalation

Page the database on-call engineer for any critical alert. If the database has shut down because of a full volume, do not restart it until the engineer has confirmed that enough space is free.
