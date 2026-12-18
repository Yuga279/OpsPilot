# ADR 0035: Open incidents from monitoring alerts

- Status: proposed (2026-12-18). Decisions 1–8 await owner acceptance.
- Date: 2026-12-18
- Plan: [Alert ingestion plan](../plans/alert-ingestion.md)
- Supersedes, once accepted: the "Alert ingestion is deferred beyond the MVP"
  line of [ADR 0021](./0021-incident-model.md). The rest of ADR 0021 stands.

## Context

OpsPilot does not watch any application. Every incident is created by a
person through `POST /api/incidents` (ADR 0021), and the source value `Alert`
is reserved but unused. Teams already detect problems with alerting tools:
Prometheus Alertmanager, and Grafana alerting, which this repository already
runs in Docker (ADR 0033). Those tools are good at deciding *when* something
is wrong. OpsPilot should take over once they have decided: open the
incident, then let people investigate and remediate as they do today.

ADR 0021 says alert ingestion needs its own ADR. Several questions have no
answer in the existing decisions:

- How a sender outside the browser authenticates, and how its tenant is known.
- What makes two notifications "the same problem", so a re-sent or repeated
  alert does not open a second incident.
- What happens to the incident when the alert clears, given that ADR 0022
  allows `Resolved` only by a manual close with a note or after verified
  recovery.
- How alert fields map onto severity, environment and service.

## Options considered

- **Detection inside OpsPilot** (OpsPilot polls metrics and evaluates rules).
  Duplicates what Prometheus and Grafana already do well, and adds rule
  storage, scheduling and evaluation. Rejected.
- **A webhook receiver for alerts that other tools send** (chosen).
- **Authentication:** reuse a user's session cookie (not available to a
  server-side sender); one shared global token (no tenant, cannot be revoked
  per sender); **a per-tenant ingestion key per integration** (chosen).
- **Payload format:** a separate adapter for every vendor; **the Alertmanager
  webhook format** (chosen first; Grafana's webhook contact point sends a
  compatible payload) plus **a small generic OpsPilot format** for other tools.
- **Grouping:** one incident per alert (an alert storm across 20 pods opens 20
  incidents); **one incident per alert group** (chosen); one incident per
  service (hides unrelated problems on the same service).
- **When the alert clears:** resolve the incident automatically (needs a new
  system transition and claims a recovery nobody checked); **record the
  clearance as an event and leave the status to people** (chosen).

## Decision

1. **Receiver, not detector.** OpsPilot accepts alert notifications and never
   evaluates alert rules itself.
2. **Routes.** `POST /ingest/v1/alerts/alertmanager` and
   `POST /ingest/v1/alerts/generic`. The `/ingest` prefix has its own
   authentication scheme, as `/internal` does (ADR 0016), so neither cookie
   users nor service tokens can call it, and an ingestion key cannot call any
   other route. Antiforgery does not apply, because the caller is not a cookie
   identity.
3. **Ingestion keys.** An Admin creates an *alert integration* for their
   tenant. The key is shown once, sent as `Authorization: Bearer <key>`, and
   stored only as a SHA-256 hash with a short lookup prefix. The tenant and
   integration come from the key, never from the payload. Admins can rotate
   and revoke keys; a revoked key gets 401.
4. **Grouping and duplicates.** An *alert group* is identified by the
   integration plus the sender's group key (`groupKey`). While a group's
   current incident is not `Resolved`, further notifications for that group
   attach to it and do not create a new incident. Each alert inside a group is
   tracked by its `fingerprint`, so a repeated notification for the same
   firing alert changes nothing except its last-seen time. Group rows are
   locked during processing, so two concurrent copies of one notification
   (for example from an Alertmanager HA pair) still open one incident.
5. **Clearing does not resolve.** When every alert in a group has cleared,
   OpsPilot adds an `AlertResolved` event to the incident and shows that the
   alert has cleared. It does not change the status: ADR 0022 is unchanged,
   and a resolved incident still says whether it was closed by a person or
   after verified recovery. If the group fires again after its incident is
   `Resolved`, a new incident is opened and its description links the
   previous one.
6. **Field mapping.** Title from the `summary` annotation, else the
   `alertname` label. Severity from the `severity` label (critical →
   Critical; high, error → High; warning → Medium; info, low → Low).
   Environment from the `environment` or `env` label (prod, production →
   Production; staging, stage → Staging; dev, development → Development).
   Service from the `service` label matched case-insensitively against
   service keys. Each integration sets the fallbacks used when a label is
   missing or not recognised. Unknown services are not created; the incident
   has no service and the event records the label value. Text is cut to the
   ADR 0021 limits.
7. **No automatic investigation.** An alert opens an incident with source
   `Alert` and status `New`. Investigations still start by hand. Starting
   them automatically spends model quota and needs its own decision.
8. **Bounded and audited.** Bodies over 1 MiB or with more than 200 alerts
   are refused with 413. Each integration is rate-limited (60 requests a
   minute by default; 429 when exceeded). Only labels and annotations are
   stored, each capped in size, never the raw body. Keys are never logged.
   Incidents an integration creates are audited with actor type `Service`
   and the integration's ID.

## Consequences

- `IncidentSource.Alert` comes into use. The public incident response does
  not change shape; `source` already exists.
- A new `alerting` schema holds integrations, alert groups and alerts.
- Incident creation (number allocation, validation, event and audit) moves
  out of `IncidentsController` into one application service, so manual and
  alert-created incidents cannot drift apart. This is also a step towards the
  aggregate boundary in the [architecture remediation plan](../plans/architecture-remediation.md).
- `IncidentEventType` gains `AlertFired` and `AlertResolved`.
- In production, `/ingest` must be reachable from the customer's alerting
  tool, so it is public behind the gateway and covered by the rate limit.
- The investigation still reads simulated evidence (ADR 0007). Alert-created
  incidents become useful for triage at once; investigating them against real
  telemetry needs a separate decision on evidence connectors.

## Validation

Not yet validated. The plan's acceptance gate lists the evidence required:
fixture tests for both formats, PostgreSQL integration tests for keys,
tenant isolation, duplicates and concurrency, and a live run in which a
Grafana alert rule in the local Docker stack opens an incident.
