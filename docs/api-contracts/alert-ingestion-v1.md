# Alert ingestion contract, v1

Behaviour notes for the routes of [ADR 0035](../adr/0035-alert-ingestion.md). The
machine-readable schemas are in
[`contracts/public/opspilot-api.v1.json`](../../contracts/public/opspilot-api.v1.json).

## 1. Ingestion routes

| Route | Body |
|---|---|
| `POST /ingest/v1/alerts/alertmanager` | The Alertmanager webhook payload (`version` `"4"`). Grafana's webhook contact point sends a compatible body; its extra fields are ignored. |
| `POST /ingest/v1/alerts/generic` | `{ "groupKey"?, "alerts": [ { "key", "status", "title", "description"?, "severity"?, "environment"?, "service"?, "labels"?, "startsAt"?, "endsAt"?, "url"? } ] }` |

**Authentication.** `Authorization: Bearer opsk_<prefix>_<secret>`, the key of an
active, unrevoked alert integration. The tenant and integration come from the key,
never from the body. Only this scheme is accepted on `/ingest`: a session cookie or
a service token gets 401, and an ingestion key gets 401 on every `/api` and
`/internal` route. Every refused key gets the same 401, so a caller cannot tell
an unknown key from a revoked one.

**Responses.**

| Status | Meaning | Sender should |
|---|---|---|
| 200 | `{ "groups": [ { "incidentId", "incidentNumber", "created" } ] }`, one entry per group. `incidentId` is null when the group had only cleared alerts and no open incident. | Nothing |
| 400 | ProblemDetails: not JSON, no `alerts` array, more than 200 alerts, an unknown `status`, a generic alert without `key` (or a firing one without `title`), or a key sent to the other format's route. | Not retry; fix the payload or route |
| 401 | Missing, malformed, unknown, inactive or revoked key. | Not retry; fix the key |
| 413 | Body over 1 MiB. | Not retry; send fewer alerts |
| 415 | `Content-Type` is not `application/json`. | Not retry |
| 429 | More than `AlertIngestion:PermitsPerMinute` (default 60) requests from this integration in the current minute. | Retry later |
| 5xx | Processing failed. Nothing was committed. | Retry |

## 2. Processing rules

- **Group.** Alertmanager: `groupKey`; without it, the `groupLabels`; without
  those, each alert alone. Generic: `groupKey`; without it, each alert alone.
- **Alert identity.** Alertmanager: `fingerprint`; without it, a hash of the
  labels. Generic: `key`. Values outside `[A-Za-z0-9._:-]{1,64}` are replaced by
  their SHA-256.
- **One incident per open group.** While the group's current incident is not
  `Resolved`, notifications attach to it. A repeated firing alert only updates
  its last-seen time. A new alert, or one firing again after clearing, adds an
  `AlertFired` event (`fieldName` `alert`, `toValue` the alert name).
- **Clearing.** When the last firing alert of the incident clears, one
  `AlertResolved` event is added. The incident status never changes
  ([ADR 0022](../adr/0022-incident-status-model.md) is unchanged).
- **Recurrence.** A firing alert for a group whose incident is `Resolved` opens a
  new incident whose description starts `Recurrence of INC-…`. Cleared alerts
  alone for such a group change nothing.
- **Field mapping.** Title: `summary` annotation, else `alertname` label.
  Severity: the most severe `severity` label among the firing alerts (critical;
  high, error; warning, warn, medium; info, information, low), else the
  integration's default. Environment: `environment` or `env` label (prod,
  production; staging, stage; dev, development), else the default. Service: the
  integration's service label (default `service`), matched case-insensitively
  against the tenant's service keys; no match leaves it empty and the
  description says so. Source is `Alert`, status `New`, no assignee.
- **Concurrency.** The group row is locked (`SELECT … FOR UPDATE`) inside a
  read-committed transaction, so concurrent copies of a notification open one
  incident. Conflicts on the per-tenant incident counter are retried up to five
  times.
- **Storage limits.** Labels: at most 64 entries and 8 KiB of JSON. Annotations:
  at most 64 entries and 16 KiB. Long values are cut. Raw bodies and keys are
  never stored or logged.
- **Audit.** Incidents opened by an integration are audited as `incident.create`
  with actor type `Service` and actor `alert-integration:<id>`.

## 3. Management routes (Admin)

| Route | Notes |
|---|---|
| `GET /api/alert-integrations` | Never includes a key. |
| `POST /api/alert-integrations` | `{ name, format, defaultSeverity, defaultEnvironment, serviceLabel? }`. 201 with `{ integration, key }`; the key is shown only here. 409 when the name is taken (case-insensitive, per tenant). |
| `PATCH /api/alert-integrations/{id}` | Any of `name`, `defaultSeverity`, `defaultEnvironment`, `serviceLabel`, `active`. No `If-Match`, like `PATCH /api/users/{id}`. 409 when activating a revoked integration. |
| `POST /api/alert-integrations/{id}/rotate` | 200 with `{ integration, key }`; the old key stops working at once. 409 when revoked. |
| `DELETE /api/alert-integrations/{id}` | Revokes; 204, also when already revoked. Incidents and alerts are kept. |
| `GET /api/incidents/{id}/alerts` | Viewer and up. `{ items, allCleared }`; `allCleared` is true when there are alerts and none is firing. |
| `GET /api/incidents?source=Alert` | New optional filter on the incident list. |

Create, update, rotate and revoke are audited as `alert_integration.*` user
actions; the audit details carry the key prefix, never the key.
