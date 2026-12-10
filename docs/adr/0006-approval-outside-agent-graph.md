# ADR 0006: Keep approval and execution outside the Agent Runtime graph

- Status: accepted
- Date: 2026-12-10

## Context

Human approval can take hours or days. Pausing an agent graph across that
interval couples business workflow durability and authorization to an LLM
runtime and risks blurring the boundary between recommendation and execution.

## Decision

The Agent Runtime graph ends after returning a typed remediation proposal.
The .NET API and worker own policy evaluation, approval state transitions,
simulated execution, recovery verification, and audit. After the deterministic
outcome is known, .NET may request a separate short report-generation run.

## Consequences

- The graph does not wait for human approval and cannot execute remediation.
- Approval is bound to the exact action/target/parameters in .NET-owned state.
- Agent retries/checkpoints are scoped to a bounded graph run and contain no
  credentials.
- The proposal and report calls use versioned contracts.
