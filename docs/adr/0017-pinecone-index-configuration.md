# ADR 0017: Pinecone index configuration

- Status: accepted
- Date: 2026-12-10
- Related: [ADR 0004](./0004-single-embedding-identity.md)
- Plan: [Phase 2 — RAG MVP](../plans/phase-2-rag-mvp.md)

## Context

The MVP shares one Pinecone index across tenants, with a namespace per
tenant, and ADR 0004 binds each index to one embedding identity. Index
naming, namespace format, provisioning, and moving to a new identity were
still open.

## Options considered

- **One physical index per tenant.** Strong isolation, but higher cost and
  operational load; not the MVP default.
- **A shared index with tenant namespaces only.** One isolation control.
- **A shared index with tenant namespaces and a tenant metadata filter
  (chosen).** Two independent controls.

## Decision

- One index per embedding identity, named from that identity (for example
  `opspilot-<model>-<dimension>-v<version>`) within Pinecone's naming rules,
  so two identities can never share an index.
- Namespace `tenant-{tenantId}`, derived from the trusted tenant ID. Every
  vector also carries `tenant_id` metadata, and every query filters on it.
- An explicit, idempotent RAG provisioning command creates the index after
  the identity's dimension and metric are validated. Services never create
  indexes at runtime.
- At startup, the RAG service compares the index's dimension and metric with
  the configured identity and refuses to index or search on a mismatch.
- Identity change: provision the new identity's index, re-index every
  document into it while search stays on the current index, switch search,
  then retire the old index.

## Consequences

- During a cutover, the RAG service is briefly configured with both
  identities.
- Removing a tenant's vectors means deleting its namespace.
- Dedicated per-tenant indexes still need their own ADR.

## Validation

Not yet implemented. Verified by the Phase 2 dimension-mismatch and
cross-tenant retrieval tests.
