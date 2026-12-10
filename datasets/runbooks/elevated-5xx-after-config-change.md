# Elevated 5xx after a configuration change

Applies to any OpsPilot demo service that reads settings from the configuration service. A bad setting, such as a wrong endpoint, a missing flag, or a timeout that is too low, can make a service return server errors right after the change, without any code release.

## Symptoms

- The HTTP 5xx rate rises from below 1% to above 5% within minutes of a configuration publish.
- No new deployment is recorded for the service, but the configuration audit log shows a recent change.
- Errors are the same on every instance, and logs show the same exception or missing-value message.
- Latency may also rise if a timeout or retry count was changed.

## Diagnosis

### Check the configuration audit log

Open the configuration audit log and list the changes made in the last two hours, with the author and the keys. Match the time of the first error with the publish time of a change.

### Compare with the last good version

Diff the current configuration against the previous version. Pay attention to connection strings, feature flags, rate limits, and timeout values. A value of 0, an empty string, or a unit mistake, such as seconds instead of milliseconds, is a common cause.

### Confirm the effect on one instance

Check one instance with the setting overridden locally in a staging copy. If the errors disappear, the configuration is confirmed as the cause.

## Mitigation

### Revert the configuration

Use the configuration service to restore the previous version of the changed keys. Services pick up the change in about 60 seconds without a restart. Revert only the keys that were changed in the bad publish, not the whole file, so that unrelated edits are not lost.

### Restart if the setting is read at start-up

Some settings are read only at start-up. If errors continue after 3 minutes, restart the instances one at a time.

### Freeze configuration publishes

Freeze configuration publishes for the service until the incident is closed, to prevent a second change from compounding the first.

## Rollback

If the configuration change was part of a release, follow the deployment rollback runbook instead, so that code and configuration return to a matching pair.

## Verification

- The 5xx rate is below 1% for 15 minutes.
- Logs no longer show the error message that appeared after the change.
- The configuration audit log shows the revert with the incident number.

## Escalation

Page the service owner if reverting does not lower the error rate. Ask the author of the change to join the incident channel, and require a peer review for future changes to the same keys.
