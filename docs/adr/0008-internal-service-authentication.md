# ADR 0008: Authenticate internal service requests

- Status: accepted
- Date: 2026-12-10

## Context

Internal Python routes must not trust a caller-provided tenant identifier or
assume that network location establishes caller identity.

## Decision

Require a per-caller bearer token on internal service routes. Store the token
only in the caller's and receiver's server-side environments. Compare tokens
in constant time, reject missing/invalid tokens, and keep liveness/readiness
routes unauthenticated. Derive tenant context only after authenticating the
trusted .NET caller; never accept it from model output or uploaded content.

Use workload identity or mTLS for production when the deployment platform is
selected; local bearer tokens are not a production identity system.

## Consequences

- Each cross-service contract documents its caller identity and token setting.
- Tokens are not logged, included in prompts, or persisted in graph state.
- Tenant authorization and role/resource policy remain .NET responsibilities.
- Routes without an authentication dependency are not exposed as internal APIs.
