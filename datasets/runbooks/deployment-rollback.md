# Deployment rollback

Applies to all OpsPilot demo services deployed through the standard pipeline: Payment API, Order API, Inventory API, and Notification API. A rollback returns a service to the previous known-good version. It is the first choice when a problem started right after a release.

## When to roll back

### Decision criteria

Roll back when all of the following hold: the problem started within one hour of a deployment, the error rate or latency is clearly worse than the baseline, and a quick fix is not obvious. Do not wait for a root cause before rolling back if customers are affected.

### When not to roll back

Do not roll back if the release included a database migration that has no safe down-migration, or if the release carried a security fix that must stay in place. In those cases ask the service owner for a forward fix, and keep the incident commander informed.

## Pre-checks

Confirm the previous version is still available in the artifact registry and that its configuration is compatible with the current configuration. Check that no schema change was applied together with the release. Announce the rollback in the incident channel with the service name, the current version, and the target version.

## Procedure

### Roll back with the pipeline

Open the deployment pipeline for the service and choose the "Redeploy previous release" action. Select the last version that passed health checks. The pipeline performs a rolling update, replacing one instance at a time, and waits for the readiness probe before moving on. A typical rollback takes 6 to 10 minutes.

### Roll back by hand

If the pipeline is unavailable, the service owner may set the image tag on the deployment to the previous version using the platform command line. Record the command used in the incident channel. After a manual rollback, the pipeline must be reconciled so that the next run does not reinstate the faulty version.

### Pause automatic deployments

Pause the auto-deploy trigger for the service so that a queued release does not overwrite the rollback.

## Verification

- All instances report the target version in the health endpoint.
- Error rate and p95 latency return to baseline within 15 minutes.
- Dependency dashboards, such as the Order API for a Payment API rollback, return to normal.
- Smoke tests for the main user journey pass.

## Post-rollback actions

Open a ticket for the failed release with the symptoms and the time window. Tag the faulty version as blocked in the registry. Schedule a review of the change and require a regression test before it is released again.

## Escalation

Page the service owner if the rollback does not start within 10 minutes or if the target version fails readiness checks. Page the platform on-call engineer if the pipeline itself is failing.
