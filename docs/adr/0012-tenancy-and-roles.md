# ADR 0012: Single-tenant users and four roles

- Status: accepted
- Date: 2026-12-10
- Plan: [Phase 1.2 — Platform core](../plans/phase-1.2-platform-core.md)

## Context

The prompt requires tenant isolation, role-based authorization, and
resource-level authorization, with `TenantId` on every tenant-owned entity.
Phase 5 needs approvals by someone other than the requester.

## Options considered

- **Users in several tenants with a role per tenant.** Flexible, but adds
  tenant switching and membership management that the MVP does not need.
- **Fine-grained permission lists per user.** Flexible, but harder to test
  exhaustively.
- **One tenant and one role per user (chosen).**

## Decision

- Each user belongs to exactly one tenant and has exactly one role.
- The tenant comes only from the signed-in principal; client-supplied tenant
  IDs are ignored. In the MVP, tenants are created only by the development
  seed.
- Roles and capabilities:

| Capability | Viewer | Engineer | Approver | Admin |
|---|:-:|:-:|:-:|:-:|
| Read incidents, knowledge, investigations, evidence, hypotheses, and reports | ✓ | ✓ | ✓ | ✓ |
| Create and update incidents, upload documents, start and cancel investigations, request remediation, view audit history | | ✓ | ✓ | ✓ |
| Approve or reject remediation requested by someone else | | | ✓ | |
| Manage users and roles, delete and re-index documents, reset the simulation (Development only) | | | | ✓ |

- Authorization is secure by default: a fallback policy requires a signed-in
  user, and anonymous endpoints (health, sign-in) opt out explicitly.
- A tenant-owned resource outside the caller's tenant returns 404, not 403,
  so its existence is not revealed.
- Every tenant-owned entity has a global tenant query filter; an
  architecture test fails if one is missing.

## Consequences

- Every new endpoint maps to one row of the matrix and gets role and
  isolation tests.
- Admins cannot approve remediation; approval stays with Approvers.
- Multi-tenant users or custom roles need a superseding ADR.

## Validation

Not yet implemented. Verified by the Phase 1.2 role and isolation tests and
the Phase 6 security suites.
