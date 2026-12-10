# INC-2025-117: Public gateway TLS certificate expired

## Summary

The public API gateway served an expired TLS certificate for 35 minutes, and all browser and partner API clients failed to connect. Automatic renewal had been failing silently for three weeks.

## Timeline

- 06:00 UTC: The gateway certificate expires.
- 06:04 UTC: External uptime checks fail and the on-call engineer is paged.
- 06:10 UTC: The engineer confirms the expired certificate with a TLS client.
- 06:15 UTC: The renewal job log shows DNS validation failures since a DNS provider change three weeks earlier.
- 06:22 UTC: The platform team installs the standby certificate from the vault and reloads the gateway instances one at a time.
- 06:35 UTC: Traffic returns to its normal rate.
- 09:00 UTC: The proper certificate is issued after the validation record is fixed.

## Root cause

A change of DNS provider removed the validation record used by the automatic renewal. The renewal job failed but its failure did not raise an alert. The 30-day and 14-day expiry warnings were sent to a mailbox that nobody read.

## Resolution

The standby certificate restored service, and the validation record was recreated. The new certificate was issued and loaded.

## Follow-ups

- Route expiry warnings and renewal job failures to the on-call pager.
- Add the DNS validation record to the DNS provider migration checklist.
- Run a quarterly drill of the standby certificate procedure.
