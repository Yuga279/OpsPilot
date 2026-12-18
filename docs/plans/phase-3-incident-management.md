# Phase 3 — Incident management

## Goal

Let a signed-in engineer create and manage incidents through the React
frontend and .NET API, with enforced status rules, event history, audit, and
tenant isolation.

## Entry criteria

- Phase 1.2 accepted: tenancy, users, sign-in, roles, audit, API
  conventions, and the frontend shell are in place.
- The decisions below are recorded as accepted ADRs (2026-12-10).

Phase 3 needs no external AI provider and does not depend on Phase 2, so it
can start while Phase 1's provider validation is finished.

## Decisions

All rows were accepted on 2026-12-10 and are recorded in the linked ADRs.
Change one only through a new ADR that supersedes it, and update this table in
the same change.

| Decision | Choice | ADR |
|---|---|---|
| Severity values | Critical, High, Medium, Low. | [ADR 0021](../adr/0021-incident-model.md) |
| Environment values | Production, Staging, Development. Phase 5's risk levels depend on Production versus the others. | [ADR 0021](../adr/0021-incident-model.md) |
| Source values | Manual, Seed, and Alert (reserved). | [ADR 0021](../adr/0021-incident-model.md) |
| Incident number | Per-tenant sequence formatted `INC-000123`, allocated from a per-tenant counter row inside the create transaction; unique per tenant. | [ADR 0021](../adr/0021-incident-model.md) |
| Status rules | The transition table below. Users make only manual transitions; the system makes the rest. | [ADR 0022](../adr/0022-incident-status-model.md) |
| Update format | `PATCH` with JSON Merge Patch over an allowlisted set of fields; `If-Match` required. | [ADR 0021](../adr/0021-incident-model.md) |
| Alert ingestion | Deferred beyond the MVP by ADR 0021; since 2026-12-18 superseded by ADR 0035: Alertmanager, Grafana and generic webhooks open incidents with source `Alert` ([alert ingestion plan](./alert-ingestion.md)). | [ADR 0021](../adr/0021-incident-model.md), [ADR 0035](../adr/0035-alert-ingestion.md) |

### Status transitions

Recorded in [ADR 0022](../adr/0022-incident-status-model.md). Phase 3 builds
the whole table into the incident's domain model but exposes only the manual
transitions. Phases 4 and 5 call the system transitions.

| From | To | By | Trigger |
|---|---|---|---|
| New | Triaging | Engineer | Manual. |
| New, Triaging, Investigating¹, Failed | Resolved | Engineer | Manual close with a required resolution note. Recorded as manually resolved, never as verified recovery. |
| Investigating¹, Failed | Triaging | Engineer | Manual. |
| Resolved | Triaging | Engineer | Reopen with a required reason. |
| New, Triaging, Failed | Investigating | System | An investigation starts (Phase 4). Re-running from Investigating¹ keeps the status. |
| Investigating | Triaging | System | The investigation is cancelled (Phase 4). |
| Investigating | Failed | System | The investigation fails or times out (Phase 4). |
| Investigating | AwaitingApproval | System | Remediation is requested (Phase 5). |
| AwaitingApproval | Triaging | System | The approval is rejected or expires (Phase 5). |
| AwaitingApproval | Remediating | System | The approval is granted (Phase 5). |
| Remediating | Verifying | System | Execution finishes (Phase 5). |
| Remediating | Failed | System | Execution fails (Phase 5). |
| Verifying | Resolved | System | Verification outcome `Recovered` (Phase 5). |
| Verifying | Failed | System | Any other verification outcome (Phase 5). |

¹ Only when no investigation task is active.

## Work items

### Domain and persistence

| Table | Contents and constraints |
|---|---|
| `Services` | Tenant, key (unique per tenant), name, description. Seeded per tenant: Payment API, Order API, Inventory API, Notification API. Read-only in the MVP. |
| `Incidents` | The prompt's fields plus assignee, resolution note, manual-resolution flag, resolved time, and `rowversion`. Unique tenant and incident number; indexes on (tenant, status, created), (tenant, assignee), and (tenant, service). |
| `IncidentEvents` | Tenant, incident, type (Created, FieldChanged, StatusChanged, Assigned, Reopened), actor, UTC time, and from/to values. Append-only. |
| `TenantIncidentCounters` | Tenant and next incident number. |

- The incident aggregate owns the status machine and validation: title
  required, at most 200 characters; description at most 10,000 characters.
- The assignee must be an active user of the same tenant with the Engineer
  role or above.
- Every change writes `IncidentEvents` and `AuditEvents` in the same
  transaction as the change.
- Concurrent creates never receive the same incident number.
- The development seed adds the services and a few sample incidents to the
  demo tenant. The Phase 4 scenario incident is seeded in Phase 4.

### Public API

| Method and path | Role | Notes |
|---|---|---|
| `POST /api/incidents` | Engineer | 201 with `Location` and `ETag`; status starts at New. |
| `GET /api/incidents` | Viewer | Filters: status, severity, service, environment, assignee, and text in title or number. Sort by created, updated, or severity. Paged. |
| `GET /api/incidents/{id}` | Viewer | Includes `ETag` and the manual transitions the caller may make. |
| `PATCH /api/incidents/{id}` | Engineer | Merge patch over title, description, severity, status (manual transitions only), assignee, service, and environment. `If-Match` required. |
| `GET /api/incidents/{id}/events` | Viewer | Event history, newest first, paged. |
| `GET /api/services` | Viewer | For forms and filters. |

- Use cases are application commands and queries with FluentValidation;
  endpoints stay thin.
- Errors: validation 400; invalid transition 409 with its own problem type;
  stale `ETag` 412; missing `If-Match` 428; another tenant's incident 404;
  insufficient role 403.
- Update the public OpenAPI snapshot and regenerate the frontend types.

### React UI

- Incident list: filters, sorting, paging, severity and status badges, an
  empty state, and "New incident" for Engineers.
- Create form, with server validation errors shown on the matching fields.
- Detail page: number, title, severity, status, service, environment, and
  assignee; inline edits; status actions limited to the transitions the API
  allows; assign-to-me and an assignee picker; prompts for the resolution
  note and reopen reason; the event timeline.
- On 412, explain that someone else changed the incident and offer a reload.
- Viewers see a read-only view.

## Tests

- Domain: every row of the transition table, allowed and denied; manual
  versus system transitions; incident-number format.
- API integration on the disposable test database: create, read, update,
  filters, and paging; 412 and 428; invalid transitions return 409; Viewer
  writes return 403; cross-tenant get, patch, and events return 404; events
  and audit rows commit with the change; concurrent creates get unique
  numbers.
- Frontend: list filters, form validation, the conflict message, and the
  read-only view for Viewers.

## Acceptance gate

Create, view, assign, and update incidents from the React UI, then verify the
persisted values, event history, and audit records through the API and
database. Stale updates are rejected, invalid transitions are refused, Viewers
cannot change incidents, and another tenant's incidents return 404.

- [x] Decisions accepted and recorded as ADRs 0021 and 0022.
- [x] Migration for services, incidents, events, and counters.
- [x] Transition table implemented and fully unit-tested.
- [x] Endpoints pass role, isolation, concurrency, and validation tests.
- [x] Events and audit records written for every change.
- [x] List, create, and detail screens complete, including conflict handling.
- [x] Public contract snapshot and frontend types updated.

## Exit artifacts

- EF Core migration and data model.
- Versioned incident API contract.
- React incident list, create, and detail screens.
- Passing domain, API integration, and frontend tests.
- Validation evidence added to the ADRs linked above.

## Out of scope

- The system transitions' triggers (Phases 4 and 5).
- Alert ingestion, deferred by [ADR 0021](../adr/0021-incident-model.md) and later built under
  [ADR 0035](../adr/0035-alert-ingestion.md).
- Comments, notifications, SLA timers, and editing the service catalogue.
