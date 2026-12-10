# TLS certificate expiry

Applies to certificates on the public API gateway and on internal service-to-service endpoints in the OpsPilot demo environment. An expired certificate makes clients refuse the connection, so the outage is sudden and complete for affected callers.

## Symptoms

- Clients report "certificate has expired" or "unable to verify the first certificate".
- Health checks from the load balancer fail with a TLS handshake error.
- Traffic to one hostname drops to zero while other hostnames stay healthy.
- The certificate expiry monitor raised a warning 30 days, 14 days, or 3 days before expiry.

## Diagnosis

### Check the served certificate

Connect to the hostname with a TLS client and print the certificate dates. Compare the "not after" date with the current time. Check the certificate chain too, because an expired intermediate certificate causes the same symptom with a valid leaf.

### Find where the certificate is stored

Certificates live in the secrets vault and are mounted into the gateway. Check whether the vault holds a newer certificate than the one the gateway serves. A newer certificate that was not loaded means the reload step failed.

### Check automatic renewal

Look at the renewal job log. Failures usually come from a changed DNS validation record, an expired renewal credential, or the certificate authority rate limit.

## Mitigation

### Renew the certificate

Run the renewal job manually. When it succeeds, the new certificate is written to the vault. If automatic validation fails, ask the platform team to issue the certificate by the manual process.

### Reload the gateway

Restart or reload the gateway instances one at a time so that the new certificate is picked up. Reload is not needed for services that watch the mounted secret.

### Temporary fallback

If renewal will take hours, the platform team may install the standby certificate that is kept in the vault for the gateway hostname. Remove it after the proper renewal.

## Rollback

A rollback of the deployment does not fix an expired certificate. Only roll back if a recent release replaced the certificate by mistake, using the deployment rollback runbook.

## Verification

- The TLS client shows a "not after" date at least 60 days away.
- The load balancer health checks pass on all instances.
- Traffic to the hostname returns to its normal rate.
- The expiry monitor clears its warning.

## Escalation

Page the platform on-call engineer immediately for an expired public certificate. Notify the security team if the private key may have been exposed.
