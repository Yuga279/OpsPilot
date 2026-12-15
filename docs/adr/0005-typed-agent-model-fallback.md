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

Phase 4 follow-up (2026-12-15):

- Live: the Gemini fallback (`gemini-3.1-flash-lite`) returns schema-valid
  output with `function_calling`. A new opt-in live test forces the real
  fallback path: OpenRouter is pointed at a closed local port, the connection
  error counts as transient, and the wrapper answers from Gemini with the
  same schema and `fallback=True`. All three tests in
  `agent-runtime/tests/test_live_models.py` passed with
  `OPSPILOT_LIVE_AGENT_TESTS=1`.
- Rate limits, recorded 2026-12-15:
  - OpenRouter, `openai/gpt-4o-mini` (a paid model): OpenRouter sets no rate
    limit for paid models. Limits come from the upstream provider, and
    OpenRouter itself returns 429 only for very large bursts. The key has no
    credit limit (`limit: null`) and had used $0.063 in total. The `:free`
    model variants, which we do not use, are capped at 20 requests per minute
    and 50 per day for this account.
  - Gemini, `gemini-3.1-flash-lite`: Google does not publish free-tier limits,
    and the API does not report them. Third-party measurements for the free
    tier are 15 requests per minute, 250,000 input tokens per minute, and 500
    requests per day. These are not confirmed for this project; the project's
    quota page in Google AI Studio is authoritative.
  - Effect: a run makes at most 8 model calls. If every call falls back, the
    measured Gemini limits allow one run at a time and about 60 such runs a
    day. That is enough for a fallback in local development, but not as a
    primary model.
