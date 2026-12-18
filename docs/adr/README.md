# Architecture decision records

Record a decision when it changes ownership, contracts, operational cost, or
the ability to deploy an application independently. Each ADR captures
context, options considered, decision, consequences, validation evidence,
and status (`proposed`, `accepted`, or `superseded`).

Change an accepted ADR only through a new ADR that supersedes it, and update
the phase plans that link to it in the same change. When a phase verifies a
decision, add the evidence to that ADR's Validation section.

Numbering starts at 0004; ADRs 0001–0003 were never written.

## Index

| ADR | Decision | Status | Phase plans |
|---|---|---|---|
| [0004](./0004-single-embedding-identity.md) | One embedding identity per index | Accepted | 1.1, 2 |
| [0005](./0005-typed-agent-model-fallback.md) | Preserve typed behavior across Agent Runtime model fallback | Accepted | 1.1 |
| [0006](./0006-approval-outside-agent-graph.md) | Keep approval and execution outside the Agent Runtime graph | Accepted | 1.1 |
| [0007](./0007-dotnet-simulation-evidence.md) | Own simulated actions and evidence in .NET | Accepted | 1.1 |
| [0008](./0008-internal-service-authentication.md) | Authenticate internal service requests | Accepted | 1.1 |
| [0009](./0009-backend-project-charters.md) | Keep a modular monolith with explicit project charters | Accepted | 1.1 |
| [0010](./0010-api-owns-schema-migrations.md) | The API owns database schema migrations | Accepted | 1.1 |
| [0011](./0011-development-authentication.md) | Cookie-based development sign-in | Accepted | 1.2 |
| [0012](./0012-tenancy-and-roles.md) | Single-tenant users and four roles | Accepted | 1.2 |
| [0013](./0013-api-conventions-and-contract-snapshots.md) | API conventions and contract snapshots | Accepted | 1.2 |
| [0014](./0014-frontend-libraries.md) | Frontend libraries | Accepted | 1.2 |
| [0015](./0015-test-strategy-and-failure-injection.md) | Test strategy and failure injection | Accepted | 1.2, 6 |
| [0016](./0016-internal-call-paths-and-caller-tokens.md) | Internal call paths and caller tokens | Accepted | 2, 4 |
| [0017](./0017-pinecone-index-configuration.md) | Pinecone index configuration | Accepted | 2 |
| [0018](./0018-document-storage-and-indexing.md) | Document storage and indexing pipeline | Accepted | 2 |
| [0019](./0019-document-upload-policy.md) | Document upload policy | Accepted | 2 |
| [0020](./0020-chunking-and-retrieval-defaults.md) | Chunking and retrieval defaults | Accepted | 2 |
| [0021](./0021-incident-model.md) | Incident model | Accepted | 3 |
| [0022](./0022-incident-status-model.md) | Incident status model | Accepted | 3 |
| [0023](./0023-agent-run-model.md) | Agent run model | Accepted | 4 |
| [0024](./0024-evidence-linked-output-validation.md) | Evidence-linked output validation | Accepted | 4 |
| [0025](./0025-remediation-policy-and-approvals.md) | Remediation policy and approvals | Accepted | 5 |
| [0026](./0026-remediation-execution.md) | Simulated remediation execution | Accepted | 5 |
| [0027](./0027-recovery-verification.md) | Recovery verification | Accepted | 5 |
| [0028](./0028-incident-report-generation.md) | Incident report generation | Accepted | 5 |
| [0029](./0029-local-observability-stack.md) | Local observability stack | Accepted; runtime superseded by 0033 | 6 |
| [0030](./0030-evaluation-datasets-and-thresholds.md) | Evaluation datasets and thresholds | Accepted | 2, 6 |
| [0031](./0031-production-hosting-and-data-plane.md) | Production hosting, data plane, and security boundary | Accepted; database path superseded by 0032 | Production deployment |
| [0032](./0032-postgresql-data-plane.md) | Move the relational database from SQL Server to PostgreSQL, provider-neutral with Render by default | Accepted; implemented (acceptance gate in progress) | PostgreSQL migration |
| [0033](./0033-docker-monitoring-stack.md) | Run the local monitoring stack (Prometheus and Grafana) in Docker | Accepted; verified | 6 |
| [0034](./0034-local-logs-and-traces.md) | Store local logs and traces with Loki, Tempo and Alloy (OTLP from every service) | Accepted; verified | 6 |
| [0035](./0035-alert-ingestion.md) | Open incidents from monitoring alerts (Alertmanager and Grafana webhooks, per-tenant ingestion keys) | Proposed | [Alert ingestion](../plans/alert-ingestion.md) |

"Phase plans" names the plans whose decision tables link to the ADR.

## Decisions recorded before numbered ADRs

These were settled before ADR numbering began and have no ADR file:

- The frontend is React + TypeScript + Vite, per the user's clarification;
  Vue-specific Pinia/Router items in the original prompt do not apply.
- Keep five independently runnable applications: frontend, .NET API, RAG API,
  Agent Runtime, and a separate background worker.
- The worker is a .NET Worker Service using the .NET-owned transactional
  outbox (PostgreSQL since [ADR 0032](./0032-postgresql-data-plane.md)) for local dispatch; do not add a broker for the local
  MVP without a new decision.
- Local development is Windows-hosted without Docker; the five applications
  still run on the host, and only the monitoring stack runs in Docker
  ([ADR 0033](./0033-docker-monitoring-stack.md), with logs and traces in
  [ADR 0034](./0034-local-logs-and-traces.md)). Production hosting was
  originally undecided and is now recorded in
  [ADR 0031](./0031-production-hosting-and-data-plane.md).

The shared Pinecone index with a namespace per tenant, listed here before, is
now part of [ADR 0017](./0017-pinecone-index-configuration.md).

## Decisions still open

- **Embedding identity.** The RAG embedding provider, model, dimension,
  metric, and configuration version, chosen by Phase 1's live validation of
  availability, price, and Pinecone compatibility. Record it as an ADR 0004
  follow-up before Phase 2 starts. ADR 0004's rule of one identity per index,
  with no fallback to another embedding model, is already accepted.
- **Agent model availability.** Before Phase 4, confirm that the configured
  OpenRouter model, and the Gemini fallback if enabled, are available, fit the
  account limits, and support schema-constrained structured output
  (ADR 0005).
- **Shared checkpointer.** ADR 0023's SQLite checkpointer supports one Agent
  Runtime instance. Running more than one instance needs a shared
  checkpointer.
- **Production service identity.** mTLS or workload identity, and the exact
  cross-service transport. Local bearer tokens are accepted (ADRs 0008 and
  0016).
- **Production hosting.** Decided in [ADR 0031](./0031-production-hosting-and-data-plane.md)
  (Render application services, Cloudflare static frontend and private R2
  storage, and OIDC per [ADR 0011](./0011-development-authentication.md)); its
  database path is superseded by [ADR 0032](./0032-postgresql-data-plane.md)
  (PostgreSQL, Render by default).

Do not treat a sample environment value as proof of provider access, model
availability, cost, or Pinecone compatibility.
