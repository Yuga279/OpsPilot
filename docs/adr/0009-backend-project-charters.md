# ADR 0009: Keep a modular monolith with explicit project charters

- Status: accepted
- Date: 2026-12-10

## Context

The backend is intentionally one deployable business API plus one worker.
Splitting every domain into a service or project would add local deployment and
transaction complexity before domain workflows exist.

## Decision

Keep the existing Domain, Application, Infrastructure, and Integrations
projects. Organize business code by module within those projects and enforce
the dependency direction. Infrastructure owns persistence and runtime
adapters; Integrations owns outbound clients to Python services/providers.

## Consequences

- No per-domain microservices are added for the MVP.
- Module folder boundaries and project responsibilities are documented.
- Add architecture tests when the first non-placeholder module code lands.
- Revisit separate projects only when team ownership or build boundaries
  justify the operational cost.
