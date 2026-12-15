# Security and threat-model plan

Create and maintain a threat model before exposing the MVP beyond a trusted
local development environment. The model must cover all five deployables,
PostgreSQL (formerly SQL Server), OpenRouter, Pinecone, uploaded knowledge, and the boundaries
between them.

## Assets and trust boundaries

- Tenant-owned incidents, documents, evidence, hypotheses, approvals, and
  audit history.
- Provider credentials, database connection strings, traces, and model state.
- Browser-to-.NET public API boundary.
- .NET/worker-to-Python internal service boundary.
- Python-to-OpenRouter/Pinecone external HTTPS boundaries.
- Uploaded documents, incident descriptions, logs, and retrieved passages
  are untrusted input.

## Planned controls and verification

- Tenant isolation plus role- and resource-level authorization in .NET.
- Server-side validation of every external request and restricted document
  types/sizes.
- Per-application secrets configuration; no credentials in frontend bundles,
  committed files, logs, or Agent state.
- Per-caller bearer authentication on internal service routes; unauthenticated
  callers cannot supply trusted tenant context.
- Pinecone tenant-specific namespaces derived from trusted `TenantId`,
  tenant/permission metadata filters, and tests against cross-tenant
  retrieval.
- Treat prompt injection as untrusted content; never let retrieved text alter
  tool permissions or policy.
- Deterministic action allowlists, policy checks, approval binding, and
  simulation-only execution under .NET ownership.
- Audit every approval/action attempt and test rejected/changed actions.
- Redact sensitive values; carry correlation IDs without logging secrets.

Security tests and remaining risks are part of Phase 6. This plan is not a
claim that the security controls are implemented or that the system is ready
for production.
