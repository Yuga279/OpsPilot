# OpsPilot metrics

This is the contract between the services that export metrics, the Prometheus
configuration in `infrastructure/prometheus/`, and the Grafana dashboard in
`infrastructure/grafana/` ([ADR 0029](../adr/0029-local-observability-stack.md)).
Change a name or label here and in the dashboard in the same change.

## Rules

- Every backend service serves Prometheus text format at `GET /metrics`.
  The endpoint is enabled by default in Development and test, and outside them
  only when it is switched on explicitly (`Metrics__Enabled=true` for .NET,
  `METRICS_ENABLED=true` for Python). It is anonymous, so it must never be
  reachable from the public internet.
- Metrics describe OpsPilot itself. Numbers from the simulated system under
  investigation (latency, error rate and pool use of `payment-api` and the
  other simulated services) are never exported as metrics.
- Labels have bounded values. Never use tenant IDs, incident IDs, task IDs,
  user IDs, raw paths, queries, prompts or error messages as label values.
  `outcome` is a short code such as `succeeded`, `failed`, `timeout`,
  `rate_limited` or `unavailable`.
- Prometheus distinguishes the services by its `job` label: `opspilot-api`,
  `opspilot-worker`, `opspilot-rag`, `opspilot-agent`.

## HTTP (every service)

| Metric | Type | Labels |
|---|---|---|
| `http_server_request_duration_seconds` | histogram | `http_request_method`, `http_route` (the route template, never the raw path), `http_response_status_code` |

.NET produces this from the ASP.NET Core instrumentation. Python services
produce the same name and labels from a middleware, so one dashboard query
covers all four. Request count and error rate come from its `_count` series.

## .NET API and worker

| Metric | Type | Labels | Recorded when |
|---|---|---|---|
| `opspilot_investigation_duration_seconds` | histogram | `outcome` (`succeeded`, `failed`, `cancelled`, `timed_out`) | An investigation task reaches a terminal status; measured from creation. |
| `opspilot_approval_wait_seconds` | histogram | `decision` (`approved`, `rejected`, `expired`) | An approval is decided or expires; measured from the request. |
| `opspilot_remediation_actions_total` | counter | `action_type`, `outcome` (`succeeded`, `failed`, `unknown`) | The simulated executor finishes an attempt. |
| `opspilot_remediation_verifications_total` | counter | `outcome` (`recovered`, `partially_recovered`, `not_recovered`, `verification_unavailable`) | Recovery verification records an outcome. Remediation success rate is `recovered` over all outcomes. |
| `opspilot_outbox_messages` | gauge | `status` (`pending`, `processing`, `dead_lettered`) | Read from `messaging.OutboxMessages` by the worker on each scrape (cached for a few seconds). |
| `opspilot_outbox_deliveries_total` | counter | `message_type`, `result` (`succeeded`, `retry`, `dead_lettered`) | The worker finishes handling one delivery. |
| `opspilot_evidence_requests_total` | counter | `operation`, `outcome` (`created`, `replayed`, `rejected`) | The internal evidence route answers the Agent Runtime. |
| `opspilot_alert_notifications_total` | counter | `format` (`alertmanager`, `generic`), `outcome` (`accepted`, `invalid`, `too_large`, `failed`) | `/ingest/v1/alerts/*` answers an authenticated sender (ADR 0035). Refused keys (401) and rate-limited calls (429) are not counted here; see the HTTP metrics. |
| `opspilot_alert_incidents_created_total` | counter | `format` | An alert notification opens a new incident. |

## Agent Runtime

| Metric | Type | Labels | Recorded when |
|---|---|---|---|
| `opspilot_agent_investigation_duration_seconds` | histogram | `outcome` (`succeeded`, `failed`, `cancelled`, `timed_out`) | A run finishes in this process. |
| `opspilot_llm_request_duration_seconds` | histogram | `provider`, `model`, `step`, `outcome` | One model call returns or fails (primary and fallback are separate observations). |
| `opspilot_llm_tokens_total` | counter | `provider`, `model`, `kind` (`input`, `output`) | A model response reports usage. |
| `opspilot_llm_fallback_total` | counter | `step`, `reason` (`timeout`, `rate_limited`, `unavailable`) | The Gemini fallback is used. |
| `opspilot_agent_tool_invocations_total` | counter | `tool` (`evidence`, `knowledge_search`), `outcome` | The graph calls the .NET evidence route or the RAG search. |

## RAG API

| Metric | Type | Labels | Recorded when |
|---|---|---|---|
| `opspilot_rag_operation_duration_seconds` | histogram | `operation` (`index`, `search`, `delete`), `outcome` | A RAG operation finishes. |
| `opspilot_embedding_request_duration_seconds` | histogram | `provider`, `outcome` | One embedding call returns or fails. |
| `opspilot_vector_store_request_duration_seconds` | histogram | `operation` (`upsert`, `query`, `delete`, `describe`), `outcome` | One Pinecone call returns or fails. |

## Verification (2026-12-16)

Checked on the end-to-end stack without Prometheus, by reading each
service's `/metrics` directly after the Playwright demo flow (an
investigation, an approval, a rollback and a verified recovery) plus one
document upload and search:

- All four services answered `/metrics` and export
  `http_server_request_duration_seconds` with route templates.
- All 16 metrics above are exported. 14 have samples from the run. Two are
  declared with no samples, as expected: `opspilot_llm_tokens_total` (the test
  model reports no usage) and `opspilot_llm_fallback_total` (no fallback
  happened).
- Every metric queried by the committed Grafana dashboard (21 names across 28
  queries) exists in the scrapes.
- No label carries a tenant, incident, action or document ID, and no
  simulated-system number is exported. The only UUID is OpenTelemetry's
  per-process `service_instance_id` on `target_info`.

### Through Prometheus and Grafana (2026-12-17)

Repeated with the Docker monitoring stack
([ADR 0033](../adr/0033-docker-monitoring-stack.md)) scraping the end-to-end
stack, after the same Playwright demo flow (no document upload this time):

- All four scrape targets were `up`.
- 22 of the dashboard's 28 queries returned series. The six empty queries have
  no events to show: the two 5xx queries, `opspilot_llm_tokens_total`,
  `opspilot_llm_fallback_total`, and the two provider-error queries.
- Grafana's data source health check passed and the dashboard was provisioned
  from the committed JSON.
