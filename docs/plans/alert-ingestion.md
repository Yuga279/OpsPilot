# Alert ingestion

## Goal

Let the alerting tools a team already runs open OpsPilot incidents. When a
Prometheus Alertmanager or Grafana alert fires, the matching incident appears
in OpsPilot with source `Alert`, the right severity, environment and service,
and the alert details attached. Repeated notifications for the same problem
attach to the same incident, and an alert clearing is recorded on it.

OpsPilot stays a receiver: Prometheus and Grafana decide *when* something is
wrong. This plan does not connect investigations to real telemetry; they still
read simulated evidence (ADR 0007).

## Entry criteria

- [ADR 0035](../adr/0035-alert-ingestion.md) is accepted by the owner.
  Met on 2026-12-18.
- The PostgreSQL migration is merged (PR #5), so the new schema script is
  written once, in PostgreSQL.
- Phase 3's incident model and Phase 6's Docker monitoring stack (ADR 0033)
  are in place. Both are on `main`.

## Decisions

Accepted on 2026-12-18 in [ADR 0035](../adr/0035-alert-ingestion.md). Change
one only through a new ADR, and update this table and the Phase 3 decision
table in the same change.

| # | Decision | Proposal |
|---|---|---|
| 1 | Role | OpsPilot receives alerts. It never evaluates alert rules. |
| 2 | Routes | `POST /ingest/v1/alerts/alertmanager` and `POST /ingest/v1/alerts/generic`, under their own authentication scheme. |
| 3 | Authentication | A per-tenant ingestion key for each integration, sent as a bearer token, shown once, and stored as a SHA-256 hash. The tenant comes from the key, never from the payload. |
| 4 | Grouping | One incident per alert group (integration + `groupKey`) while that incident is not `Resolved`. Alerts are tracked by `fingerprint`. |
| 5 | Alert clears | An `AlertResolved` event is added; the status does not change (ADR 0022 is unchanged). If the group fires again after its incident is `Resolved`, a new incident links the previous one. |
| 6 | Field mapping | `summary` → title; `severity`, `environment`/`env` and `service` labels → incident fields, with fallbacks set for each integration. Unknown services are not created. |
| 7 | Investigation | Not started automatically. |
| 8 | Limits | 1 MiB and 200 alerts per request (413). 60 requests a minute per integration (429). Labels and annotations are stored with size caps; raw bodies and keys are never stored or logged. |

**Owner questions**, answered on 2026-12-18 by accepting the proposal:

- A cleared alert does not resolve the incident, even one nobody has touched
  (decision 5).
- No alert starts an investigation automatically (decision 7).
- The generic format ships in the first release.

## Work items

### 1. One incident creation path

- Move incident creation (per-tenant number allocation, the `Created` event
  and the audit record) from `IncidentsController.Create` into
  `IncidentCreator` in `OpsPilot.Infrastructure/Incidents`, next to
  `IAuditWriter`: it needs the DbContext, which Application cannot reference
  (ADR 0009). It runs inside the caller's transaction and takes the source and
  the actor (user, or service with an ID) as inputs.
- `IncidentsController.Create` calls it with source `Manual`. Its behaviour
  and response do not change.
- Alert ingestion retries a whole attempt, up to five times, on a counter
  conflict, a serialization failure, a deadlock or a first-incident counter
  race. The manual path keeps its serializable transaction and no retry, as
  before.

### 2. Domain and persistence

New schema `alerting` in `infrastructure/sql/006-alerting.sql`, idempotent
like 001–005. Bump `Database:RequiredSchemaVersion` and the migration runner's
version together.

| Table | Columns (main) | Keys and indexes |
|---|---|---|
| `alert_integrations` | id, tenant_id, name, format (0 Alertmanager, 1 Generic), key_prefix, key_hash, default_severity, default_environment, service_label (default `service`), active, created_by, created_at_utc, last_used_at_utc, revoked_at_utc, row_version | unique key_prefix; unique (tenant_id, name) |
| `alert_groups` | id, tenant_id, integration_id, group_key_hash, group_key (cut to 1,000 characters), group_labels_json, current_incident_id, created_at_utc, updated_at_utc | unique (integration_id, group_key_hash) |
| `alerts` | id, tenant_id, group_id, incident_id, fingerprint, status (0 Firing, 1 Resolved), alert_name, labels_json (8 KiB max), annotations_json (16 KiB max), generator_url, starts_at_utc, ends_at_utc, first_seen_at_utc, last_seen_at_utc | unique (incident_id, fingerprint); index (tenant_id, incident_id) |

- Every table has `tenant_id` and joins the tenant query filter in
  `OpsPilotDbContext`.
- `IncidentEventType` gains `AlertFired` and `AlertResolved`.
- Domain types `AlertIntegration`, `AlertGroup` and `Alert` in
  `OpsPilot.Domain/Alerting/`.

### 3. Ingestion endpoints

- Authentication scheme `AlertIngestionKey`, used only for `/ingest/*`,
  modelled on `ServiceTokenAuthenticationHandler`. Key format
  `opsk_<prefix>_<secret>`: look the integration up by prefix, then compare
  SHA-256 hashes in constant time. Revoked, inactive or unknown keys get 401
  with no detail about which check failed. The principal carries `tenant_id`
  and `alert_integration_id`.
- Body size limit of 1 MiB on these routes. Rate limit per integration
  (fixed window, 60 a minute, configurable).
- Two adapters turn each payload into one internal shape: group key, group
  labels, and a list of alerts (fingerprint, status, labels, annotations,
  starts/ends, URL).
  - **Alertmanager format:** the Alertmanager webhook payload (`version`
    `"4"`) and Grafana's webhook contact point payload. Record a real
    notification from each as a test fixture.
  - **Generic format:** `{ "groupKey"?, "alerts": [ { "key", "status",
    "title", "description"?, "severity"?, "environment"?, "service"?,
    "labels"?, "startsAt"?, "url"? } ] }`. `key` acts as the fingerprint;
    without `groupKey`, each alert is its own group.
- Processing, in one transaction:
  1. Insert the group row if it is new, then lock it (`SELECT … FOR UPDATE`),
     in a read-committed transaction (see ADR 0035 decision 4).
  2. If the group has no current incident, or that incident is `Resolved`,
     and at least one alert is firing, create an incident through work item 1
     (source `Alert`, actor = the integration) and make it current. If a
     previous incident exists, its number goes in the new description.
  3. For each alert: a new firing alert is inserted with an `AlertFired`
     event; a repeated firing alert only updates `last_seen_at_utc`; a
     resolved alert is marked resolved; a resolved alert that fires again is
     set to firing with a new `AlertFired` event.
  4. When the last firing alert of the current incident resolves, add one
     `AlertResolved` event. Never change the incident's status.
  5. Notifications whose alerts have all resolved, for a group with no open
     incident, change nothing.
- Response `200` with `{ "incidentId", "incidentNumber", "created" }` per
  group handled. Malformed bodies get 400 ProblemDetails, so the sender does
  not retry them.
- Update `last_used_at_utc` on the integration at most once a minute.

### 4. Management and incident API

| Method and route | Role | Purpose |
|---|---|---|
| `GET /api/alert-integrations` | Admin | List integrations (never the key). |
| `POST /api/alert-integrations` | Admin | Create; the response holds the key once. |
| `PATCH /api/alert-integrations/{id}` | Admin | Change name, fallbacks, service label, active. No `If-Match`, like `PATCH /api/users/{id}`. |
| `POST /api/alert-integrations/{id}/rotate` | Admin | Issue a new key; the old one stops working at once. |
| `DELETE /api/alert-integrations/{id}` | Admin | Revoke. |
| `GET /api/incidents/{id}/alerts` | Viewer | Alerts attached to an incident. |
| `GET /api/incidents?source=Alert` | Viewer | New `source` filter on the existing list. |

Each new route gets a role in the role matrix, a tenant isolation test, a
role test, ProblemDetails errors and an updated OpenAPI snapshot in
`contracts/`. Creating, rotating and revoking are audited as user actions.

### 5. Frontend

- **Alert integrations page** (Admin only): list with last-used time, a
  create dialog that shows the key once with a copy button, and copy-ready
  configuration for Alertmanager (`webhook_configs` with
  `http_config.authorization`) and Grafana (webhook contact point URL and
  `Authorization` header).
- **Incident detail:** an `Alert` source badge and an Alerts panel with alert
  name, firing or cleared, start and end times, labels and a link back to the
  source. A note says when every alert has cleared.
- **Incident list:** a source filter.
- Calls go through the existing API client in `src/api/`.

### 6. Local stack and demonstration

- Grafana provisioning under `infrastructure/grafana/provisioning/alerting-docker/`
  (Docker only, like `datasources-docker/`):
  a webhook contact point pointing at
  `http://host.docker.internal:5270/ingest/v1/alerts/alertmanager`, a
  notification policy, and a demo rule
  `up{job="opspilot-rag"} == 0` for 1 minute with labels
  `severity=high`, `environment=development`, `service=opspilot-rag`.
- The key reaches Grafana through an environment variable read with
  `$__env{OPSPILOT_ALERT_KEY}` from an ignored local `.env`. It is never
  committed.
- `scripts/New-LocalAlertIntegration.ps1` creates a development integration
  through the API and prints the key for that `.env`.
- Optional compose profile with an Alertmanager container, to run the
  Prometheus path end to end as well.

### 7. Observability and documentation

- Metrics in `OpsPilotMetrics`: `opspilot_alert_notifications_total{format,outcome}`
  and `opspilot_alert_incidents_created_total{format}`.
- Ingestion spans carry the integration ID and the incident ID, never the key.
- `docs/operations/alert-ingestion.md`: how to connect Alertmanager and
  Grafana, the label conventions, the generic format, rotating keys, and
  troubleshooting (401, 413, 429).
- Behaviour notes in `docs/api-contracts/`. Update
  `docs/operations/known-limitations.md` ("No alert ingestion") and the
  roadmap's requirements table.
- On acceptance: mark ADR 0035 accepted, and update ADR 0021's consequences
  and the Phase 3 decision table.

## Tests

| Level | What it proves |
|---|---|
| Unit | Field mapping for every severity and environment value and their fallbacks; title and description cut to the ADR 0021 limits; both adapters against recorded Alertmanager and Grafana fixtures; generic-format validation. |
| Integration (PostgreSQL) | A valid key opens an incident with source `Alert` in the key's tenant; a key from tenant A cannot touch tenant B's incidents or services; revoked, rotated-out and malformed keys get 401; a cookie session and a service token cannot call `/ingest`, and a key cannot call `/api`; a repeated notification opens no second incident; two concurrent copies of one notification open exactly one incident; clearing adds `AlertResolved` without changing the status; re-firing after `Resolved` opens a new incident that links the old one; 413 and 429 limits; manual incident creation is unchanged. |
| Contract | OpenAPI snapshot includes the new routes; the CI drift check passes. |
| Frontend (Vitest) | Integrations page role gating, key shown once, configuration snippets; Alerts panel states (firing, partly cleared, all cleared). |
| End to end | Playwright: create an integration, send a recorded Alertmanager payload, see the incident and its alert in the UI. |

## Acceptance gate

- [x] ADR 0035 is accepted, and the owner questions above are answered
      (2026-12-18).
- [ ] A Grafana alert rule in the local Docker stack fires (stop the RAG
      service) and the incident appears in OpsPilot within two minutes with
      source `Alert`, severity High and environment Development. Starting the
      service again adds `AlertResolved` to the same incident. **Not run yet:**
      the provisioning and `New-LocalAlertIntegration.ps1` are in place, but
      Docker was not available on 2026-12-18.
- [ ] Sending the same Alertmanager notification twice, and eight copies at
      the same time, gives one incident. Written as `AlertIngestionPostgresTests`;
      **waiting for a green CI run** (no local PostgreSQL on 2026-12-18).
- [x] Key revocation and rotation, and the `/ingest` versus `/api` and
      `/internal` scheme separation, pass `AlertIngestionAuthTests` and
      `AlertIntegrationsApiTests`. Tenant isolation passes for management;
      for ingestion it is in `AlertIngestionPostgresTests` (CI).
- [x] Manual incident creation behaves as before: the Phase 3 tests pass,
      and the only snapshot change on `/api/incidents` is the new optional
      `source` filter.
- [ ] Every new route has its role, tenant-isolation and role tests and an
      updated contract snapshot, and CI is green. Done locally (590 passed,
      0 failed); **CI pending**.
- [x] The [operations guide](../operations/alert-ingestion.md) explains how to
      connect Grafana, Alertmanager or any webhook sender.

## Exit artifacts

- ADR 0035 marked accepted, with validation evidence.
- `infrastructure/sql/006-alerting.sql` and the updated schema version.
- Updated OpenAPI snapshot in `contracts/`.
- Grafana alerting provisioning and the local integration script.
- `docs/operations/alert-ingestion.md`; updated known limitations and roadmap.

## Out of scope

- Evaluating alert rules inside OpsPilot.
- Starting investigations automatically (decision 7).
- Investigating against real metrics, logs or traces. The evidence connectors
  are a separate plan; investigations keep reading simulated evidence.
- Vendor-specific adapters beyond Alertmanager, Grafana and the generic
  format (PagerDuty, Datadog, CloudWatch and others).
- Silences, acknowledgements or any call back to the alerting tool.
- Creating services automatically from alert labels.

## Status

Built on 2026-12-18 on `feat/alert-ingestion`: backend, frontend, schema
script `006-alerting.sql`, Grafana provisioning, local script and
documentation. Open: the PostgreSQL tests in CI and the live Grafana run.
