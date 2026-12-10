# ADR 0007: Own simulated actions and evidence in .NET

- Status: accepted
- Date: 2026-12-10

## Context

Recovery verification compares evidence before and after a simulated action.
If the evidence source and simulated mutation are separate, the verification
can report a result unrelated to the action that ran.

## Decision

The .NET backend owns deterministic simulated service state, simulated
mutations, and read-only evidence queries over that same state. Agent Runtime
may request only the versioned, allowlisted evidence contract; it cannot
mutate simulation state.

## Consequences

- Phase 4 defines typed evidence requests/results and deterministic fixtures.
- Phase 5 applies policy and approval before any simulated mutation.
- Verification measures the same simulation state changed by the action.
- No production monitoring system or infrastructure is connected by this ADR.
