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

## Validation

Phase 4 (2026-12-10):

- The provider binds the same schema and method to both models before
  wrapping them; unit tests cover structured output through primary and
  fallback, and fallback only on transient errors.
- A Phase 1 defect was fixed: `langchain-openrouter` takes `timeout` in
  milliseconds, and with `max_retries=0` the SDK applied its default retry
  backoff for up to an hour. The provider now passes milliseconds and a
  no-retry SDK client.
- Method: with `json_schema`, OpenRouter `openai/gpt-4o-mini` often
  wrapped its answer in a copy of the schema, and strict `json_schema` is
  refused by the provider. Structured output therefore uses tool calling
  (`function_calling`) for both models.
- Live: the OpenRouter primary passes. The Gemini fallback
  (`gemini-3.1-flash-lite`) returned `503 UNAVAILABLE` (high demand) on every
  attempt on 2026-12-10, so its live structured output is not yet confirmed.
