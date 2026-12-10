# ADR 0011: Cookie-based development sign-in

- Status: accepted
- Date: 2026-12-10
- Plan: [Phase 1.2 — Platform core](../plans/phase-1.2-platform-core.md)

## Context

Feature work needs signed-in users with a tenant and a role, but production
identity (OIDC) and hosting are undecided. The prompt asks for a secure
development authentication approach with a documented path to OIDC.
Investigation progress reaches the browser over server-sent events, and the
browser `EventSource` API cannot send an `Authorization` header. Phase 1.1
already limits CORS to the configured frontend origin.

## Options considered

- **Development-issued bearer tokens (JWT).** Simple for API clients, but SSE
  would need the token in the query string, where it leaks into logs and
  browser history.
- **A trusted "current user" header.** Trivial, but easy to leave enabled and
  unlike any production flow.
- **Cookie sign-in with a seeded-user picker (chosen).** Works with SSE and
  matches the cookie session an OIDC integration would also use.

## Decision

- `POST /api/dev/sign-in` signs in a seeded user chosen from a picker and
  issues an HttpOnly, SameSite=Strict authentication cookie, marked Secure
  whenever it is served over HTTPS. `POST /api/auth/sign-out` ends the
  session.
- Development sign-in is registered only when the environment is Development
  and `DevAuth__Enabled=true`. Startup fails if the setting is enabled in any
  other environment.
- The principal carries exactly three claims that the rest of the system
  relies on: user ID, tenant ID, and role. A later OIDC provider must supply
  the same claims.
- Browser requests send credentials only to the single configured CORS
  origin, and every state-changing request carries an antiforgery token
  header.

## Consequences

- API calls and SSE share one authentication mechanism.
- Moving to OIDC replaces only the authentication handler; the claims
  contract and authorization policies stay.
- Development sign-in is not a production identity system.
- The frontend HTTP client must send credentials and the antiforgery header.

## Validation

Not yet implemented. Phase 1.2 verifies it: sign-in is unavailable outside
Development and startup fails if it is enabled there; the role and isolation
tests pass; a seeded user signs in through the frontend.
