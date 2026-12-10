# ADR 0005: Preserve typed behavior across Agent Runtime model fallback

- Status: accepted
- Date: 2026-12-10

## Context

Wrapping raw chat models in a generic lambda can hide model capabilities such
as structured output and tool binding. Investigation nodes require validated,
typed results and allowlisted tools.

## Decision

Apply the same structured-output schema or tool binding to both the primary
and fallback model before creating the fallback runnable. Use fallback only
for transient connection, timeout, rate-limit, and provider-server failures.
Do not hide authentication, invalid-request, safety, or schema failures.

## Consequences

- Both providers must support the requested schema/tool contract.
- Fallback outputs pass through the same parser/validator as primary outputs.
- Provider switches are logged without prompts, credentials, or model output.
- Tool execution remains allowlisted and deterministic; this decision does not
  authorize arbitrary tools or external remediation.
