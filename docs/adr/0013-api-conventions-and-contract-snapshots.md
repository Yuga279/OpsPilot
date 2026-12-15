# ADR 0013: API conventions and contract snapshots

- Status: accepted
- Date: 2026-12-10
- Plan: [Phase 1.2 — Platform core](../plans/phase-1.2-platform-core.md)

## Context

The prompt requires versioned JSON contracts between .NET and Python and
consistent error responses. Phase 1.1 added ProblemDetails handling and moved
machine-readable contracts to `contracts/`, but left versioning, paging,
concurrency, idempotency, and contract generation open.

## Options considered

- **Versioning:** a `/v1/` segment on every public route from the start;
  header or media-type versioning; or the prompt's paths as an implicit
  version 1 (chosen), which keeps the documented endpoints unchanged.
- **Contracts:** hand-written schemas first; hand-written types on both sides
  with no shared artifact; or producer-generated OpenAPI with committed
  snapshots (chosen).

## Decision

- **Versioning.** Public routes keep the prompt's `/api/...` paths as version
  1, and the OpenAPI document is published as `v1`. A breaking change adds
  `/api/v2/...` for the affected routes only. Python internal routes use a
  `/v1/` prefix, and .NET internal routes use `/internal/v1/`.
- **Errors.** ProblemDetails (RFC 9457) everywhere, with a catalogue of
  stable `type` values and field-level validation errors.
- **Paging.** `page` and `pageSize` (default 25, maximum 100) with a total
  count.
- **Concurrency.** `ETag` comes from `rowversion`. `PATCH` requires
  `If-Match`; a mismatch returns 412 and a missing header returns 428.
- **Idempotency.** Side-effecting `POST`s named in the phase plans accept
  `Idempotency-Key`, enforced by a unique constraint on the owning table.
- **Contract snapshots.** Each producer generates its OpenAPI document.
  Snapshots are committed as `contracts/public/opspilot-api.v1.json` and one
  file per internal API under `contracts/internal/`: the RAG API, the Agent
  Runtime, and the .NET internal routes. Clients and frontend TypeScript types
  are generated from the snapshots. CI regenerates
  the snapshots and fails when they differ from the committed files.

## Consequences

- Every endpoint change updates its snapshot in the same change.
- Consumers do not hand-write types for another service's contract.
- Behaviour notes (authentication, timeouts, retries, idempotency) stay in
  `docs/api-contracts/`.
- The generator tools are chosen during Phase 1.2 and named in
  `contracts/README.md`.

## Validation

Verified on 2026-12-15 by the contract drift check: `ContractSnapshotTests`
(run by `dotnet test` in CI) generates the public and internal OpenAPI
documents from the .NET API and fails when `contracts/public/opspilot-api.v1.json`
or `contracts/internal/opspilot-api-internal.v1.json` differs, and each Python
service's `scripts/export_openapi.py --check` (CI python job) does the same for
`opspilot-rag.v1.json` and `opspilot-agent-runtime.v1.json`. Generating clients
and frontend types from the snapshots is not implemented yet. The Phase 3
concurrency tests cover 412 and 428.
