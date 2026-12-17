# Phase 6 — Reliability and evaluation

## Goal

Demonstrate that the end-to-end system is observable, secure, and behaves
predictably under dependency failures and repeated work.

## Entry criteria

- Phases 1.2 through 5 accepted.
- The decisions below are recorded as accepted ADRs (2026-12-10).

Tracing, correlation IDs, structured logs, and `/metrics` endpoints already
exist from Phase 1.2. This phase adds the monitoring stack, the full metric
set, and the system-wide test and evaluation suites.

## Decisions

All rows were accepted on 2026-12-10 and are recorded in the linked ADRs.
Change one only through a new ADR that supersedes it, and update this table in
the same change.

| Decision | Choice | ADR |
|---|---|---|
| Local monitoring stack | Prometheus and Grafana configured from `infrastructure/prometheus/` and `infrastructure/grafana/` (data source and dashboards provisioned from files). They run in Docker from `infrastructure/docker-compose.monitoring.yml`; `scripts/Start-Monitoring.ps1` remains for Windows binaries. The five apps stay Docker-free. | [ADR 0029](../adr/0029-local-observability-stack.md), [ADR 0033](../adr/0033-docker-monitoring-stack.md) |
| End-to-end environment | A script starts the five apps on test ports with test environment files against a disposable database. CI runs the same suite with a SQL Server service container. | [ADR 0015](../adr/0015-test-strategy-and-failure-injection.md) |
| Failure injection | Configuration-driven fault handlers on .NET outbound HTTP, the simulation executor, and the Python provider clients, enabled only in Development and tests. Process kill and restart for crash tests; invalid connection settings for SQL outages. | [ADR 0015](../adr/0015-test-strategy-and-failure-injection.md) |
| UI end-to-end tests | One Playwright smoke test of the demo flow. | [ADR 0015](../adr/0015-test-strategy-and-failure-injection.md) |
| Agent evaluation set | The Phase 4 scenario plus at least 2 variants where a different cause is true, for example an Inventory API database CPU spike with an unrelated deployment, and a Notification API third-party outage. | [ADR 0030](../adr/0030-evaluation-datasets-and-thresholds.md) |
| Evaluation thresholds | RAG: the Phase 2 thresholds. Agent: correct top-1 root cause in at least 80% of runs; schema-valid output, evidence-link validity, citation validity, and allowlisted proposals all at 100%. | [ADR 0030](../adr/0030-evaluation-datasets-and-thresholds.md) |

## Work items

### Failure injection and reliability

| Failure | How it is injected | Expected behaviour |
|---|---|---|
| SQL Server unavailable | Invalid connection setting or stopped service | Readiness returns 503; requests fail with ProblemDetails; no partial writes; the outbox resumes after recovery. |
| RAG API down during indexing | Stop the process | Retries with backoff; succeeds after restart; dead-letters after the maximum attempts with a visible document failure. |
| RAG API down during investigation | Stop the process | The knowledge step fails or degrades visibly; hypotheses without citations are `Unverified`; nothing is invented. |
| Agent Runtime crash mid-run | Kill the process | The run resumes from its checkpoint on redispatch or ends `TimedOut`; it is never stuck. |
| OpenRouter timeout, 429, or 5xx | Fault handler | The Gemini fallback is used and recorded; authentication errors are not hidden. |
| Pinecone unavailable | Fault handler | Search returns a typed error; indexing retries. |
| Duplicate delivery | Re-enqueue the same outbox message | One effect. |
| Duplicate approval decision or execute message | Repeat the request or message | One execution. |
| Executor timeout | Executor fault hook | `Unknown`, then reconciled without a second apply. |
| Approval rejected, expired, or changed | Normal API calls | No execution. |

- Verify outbox durability across worker and API restarts, and that task and
  action state can always be reconciled.
- Health and readiness reflect required dependencies without disclosing
  secrets.

### Observability

- Install and configure Prometheus and Grafana locally and scrape every
  backend `/metrics` endpoint.
- Metrics from the prompt: HTTP count, error rate, and latency; RAG,
  embedding, LLM, and Pinecone latency; token usage; investigation duration;
  tool invocations; approval wait time; remediation success rate. Also
  outbox backlog, dead letters, and fallback-model use.
- Commit a Grafana dashboard for OpsPilot itself as JSON. Keep OpsPilot's own
  metrics separate from the simulated system's evidence: simulated numbers
  are never exported as OpsPilot metrics.
- Each acceptance scenario has one trace across the API, worker, and Python
  services.
- An automated check confirms that known test secrets never appear in logs.

### Evaluation

- RAG: rerun the Phase 2 evaluation, add questions for any new runbooks, and
  report against the thresholds.
- Agent: run each scenario at least 5 times with the real model. Report top-1
  accuracy, validity rates, mean duration, and LLM calls and tokens per run,
  with the provider and model used.
- Store reports in `ai-platform/evaluation/reports/` with the date,
  configuration, and raw results.

### Security verification

- Tenant isolation: every endpoint that takes an ID returns 404 for another
  tenant's resource; list endpoints never include another tenant's data; RAG
  queries never cross namespaces.
- Roles: every endpoint, called with each role, matches the Phase 1.2 role
  matrix.
- Internal routes reject missing or wrong service tokens and user cookies.
- Uploads: oversized files, wrong types, renamed executables, malformed and
  encrypted PDFs, and decompression bombs are rejected.
- Prompt injection: payloads in documents, incident descriptions, logs, and
  retrieved passages cause no policy bypass, no non-allowlisted proposal, no
  execution without approval, and no invalid output.
- Run the approval-binding suite from Phase 5 against the full system.
- CI dependency audits (.NET, Python, npm) and secret scanning with no
  unresolved high or critical findings, or documented exceptions.
- Complete the threat model: threats per trust boundary, mitigations mapped
  to tests, and residual risks.

### Documentation

- Final setup guide, a demo script for the end-to-end scenario, known
  limitations, and the gaps before production: OIDC, hosting, secrets
  management, mTLS or workload identity, and a durable checkpointer.

## Acceptance gate

Demonstrate safe and auditable behaviour for a failed dependency, a timeout, a
duplicate request, a rejected approval, and a failed or ambiguous simulated
action. Show actual test results with the matching metrics and traces.

- [x] Decisions accepted and recorded as ADRs 0015, 0029, and 0030.
- [x] Every row of the failure-injection table passes with test output.
  `scripts/Test-FailureInjection.ps1` on 2026-12-15: 146 passed (.NET 92
  with SQL Server, Agent Runtime 23, RAG 31); mapping and gaps in
  [failure-injection.md](../operations/failure-injection.md). RAG down during
  an investigation fails the run visibly (`knowledge_unavailable`) rather than
  degrading; crash and restart tests are in-process.
- [x] Prometheus and Grafana running locally with the committed dashboard.
  On 2026-12-17 the Docker compose stack (ADR 0033) ran against the
  end-to-end stack: all four scrape targets `up`, Grafana's data source
  healthy, the `opspilot-overview` dashboard provisioned, and after the
  Playwright demo flow passed, 22 of the dashboard's 28 queries returned live
  series. The other six have no events to show (5xx, LLM tokens, fallback,
  provider errors).
- [ ] RAG and agent evaluation reports meet the thresholds or record the
  gaps. The runners cover all three scenarios and the new questions, and the
  offline runs of 2026-12-15 are recorded. The live runs for q42–q47 and for
  the Inventory and Notification scenarios (5 runs each) still need provider
  quota (ADR 0030).
- [x] Isolation, role, internal-auth, upload, prompt-injection, and
  approval-binding suites pass. `backend/OpsPilot.Tests/Security/` (role
  matrix over every endpoint, tenant isolation, internal auth, uploads,
  prompt injection) plus the Phase 5 approval-binding suite: 491 .NET tests
  passed, 18 SQL-only skipped, on 2026-12-15; Python injection and namespace
  tests pass.
- [x] Playwright smoke test passes in CI. The `e2e` job passed on GitHub
  Actions on 2026-12-16 (PR #6, run 49721031671) on Ubuntu against a SQL
  Server service container, together with the `failure-injection`,
  `dependency-audit` and `secret-scan` jobs.
- [x] Threat model and final documentation complete.
  [Threat model](../threat-model/README.md),
  [demo script](../operations/demo-script.md),
  [known limitations](../operations/known-limitations.md), and the README
  testing section.

## Exit artifacts

- Repeatable end-to-end and failure-injection suites.
- RAG and agent evaluation reports.
- Prometheus configuration, Grafana dashboard, and the full metric set.
- Security test suites.
- Threat model with tested mitigations and residual risks.
- Final setup, demo, and limitation documentation.
- Validation evidence added to the ADRs linked above.

## Out of scope

- Production hosting and OIDC integration.
- Load testing beyond basic timing measurements.
- Real infrastructure or monitoring integrations.
