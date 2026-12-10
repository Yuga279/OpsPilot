# ADR 0014: Frontend libraries

- Status: accepted
- Date: 2026-12-10
- Plan: [Phase 1.2 — Platform core](../plans/phase-1.2-platform-core.md)

## Context

The frontend is React + TypeScript + Vite; the prompt's Vue-specific Pinia
and Vue Router do not apply. Routing, state handling, styling, and test
libraries were listed as pending decisions. The prompt suggests Tailwind CSS
or a lightweight component library.

## Options considered

- **State:** a global store (for example Redux Toolkit or Zustand), or a
  server-state cache (chosen). Almost all frontend state is server data.
- **Styling:** a full component library (for example MUI or Mantine), or
  Tailwind CSS with a small shared component set (chosen), which follows the
  prompt and keeps the bundle small.

## Decision

- React Router for routing.
- TanStack Query for server state. No global client-state store until a
  concrete need appears.
- Tailwind CSS with a small shared component set under `src/shared/`.
- Vitest with React Testing Library for unit and component tests; Playwright
  for the end-to-end smoke test (ADR 0015).

## Consequences

- Closes the pending frontend-library item in the ADR index.
- Adding a global store or a component library needs a new ADR.
- This ADR does not choose the HTTP client; Phase 1.2 builds one typed client
  wrapper.

## Validation

Not yet implemented. Verified when the Phase 1.2 frontend shell and its first
tests pass in CI.
