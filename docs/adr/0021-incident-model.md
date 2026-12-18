# ADR 0021: Incident model

- Status: accepted
- Date: 2026-12-10
- Plan: [Phase 3 — Incident management](../plans/phase-3-incident-management.md)

## Context

The prompt lists incident fields but not their allowed values, how incident
numbers are created, or how updates work. Its product vision mentions
ingesting operational alerts, but Module A only requires creating incidents.

## Options considered

- **Incident numbers:** a global SQL sequence, which is not per tenant; or a
  per-tenant counter row (chosen).
- **Updates:** a separate command endpoint per field; or JSON Merge Patch over
  an allowlisted set of fields (chosen), which matches the prompt's `PATCH`
  endpoint.
- **Alerts:** build alert ingestion now, or defer it (chosen).

## Decision

- Severity: Critical, High, Medium, Low.
- Environment: Production, Staging, Development. Phase 5 risk levels
  distinguish Production from the others.
- Source: Manual, Seed, and Alert (reserved).
- Incident numbers are per tenant, formatted `INC-000123`, and allocated from
  a per-tenant counter row inside the create transaction. They are unique per
  tenant.
- `PATCH /api/incidents/{id}` takes JSON Merge Patch over title, description,
  severity, status (manual transitions only, ADR 0022), assignee, service, and
  environment, and requires `If-Match` (ADR 0013).
- The title is required and at most 200 characters; the description is at
  most 10,000 characters. The assignee must be an active user in the same
  tenant with the Engineer role or above.
- Alert ingestion is deferred beyond the MVP.

## Consequences

- Concurrent creates cannot receive the same number.
- Adding alert ingestion later (for example `POST /api/alerts` with an
  ingestion API key) needs a new ADR. That ADR is
  [ADR 0035](./0035-alert-ingestion.md) (2026-12-18), which supersedes the
  deferral above; source `Alert` is now in use.

## Validation

Verified by the Phase 3 domain tests and API integration tests for creation,
cross-tenant isolation, validation, ETag concurrency, and persisted event/audit
records.
