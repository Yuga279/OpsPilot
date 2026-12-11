# Agent Runtime

Foundation service for the supervisor-controlled LangGraph workflow. Its
independent configuration lives in this directory's `.env`; do not share
the RAG service's environment file.

```powershell
Copy-Item .env.example .env
.\run.ps1
```

The run script syncs this app's isolated Python 3.12 environment from
`ai-platform/uv.lock`. Configure this service's OpenRouter primary, Gemini
fallback, RAG endpoint, and per-caller service tokens in its `.env`. The example selects
`gemini-3.1-flash-lite` as a free-tier candidate; check current account
availability and limits before relying on it. The fallback is attempted only
for transient OpenRouter connection, timeout, rate-limit, and server errors.
Authentication and invalid-request failures are surfaced without switching
providers.

`/health/live` verifies process liveness. `/health/ready` validates required
configuration but does not contact OpenRouter, Gemini, or RAG. Internal
routes require an authenticated caller; health routes remain public. The
service logs a provider switch without logging credentials or prompts.

## Incident report narrative

`POST /v1/reports` (caller `dotnet-worker`, same token and context headers as
`/v1/investigations`) is synchronous. The .NET worker sends the SQL-derived
facts of a resolved or failed incident; the model writes only the summary,
outstanding risks and follow-up recommendations (prompt files under
`prompts/report/v1/`). One structured model call, one retry on invalid output,
bounded by `limits.llm_timeout_seconds`. The runtime rejects output whose
`referenced_ids` are not IDs from the request or whose text contains a GUID
that is not one; lists longer than 5 items are truncated to 5. Errors: 502
`invalid_model_output` or `model_unavailable` (model output is never echoed),
503 when the model is not configured. See `docs/api-contracts/remediation-v1.md`
section 4 and ADR 0028.
