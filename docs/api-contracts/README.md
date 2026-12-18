# Internal and public API contract plan

## Contract ownership

- Public browser contract: React frontend to versioned .NET API only.
- Internal contracts: .NET API/worker to RAG API and Agent Runtime, Agent
  Runtime to RAG API, and Agent Runtime to .NET internal routes (evidence
  reads, progress events, and results).
- Pinecone and OpenRouter are accessed only by the owning Python service.
- Do not expose LangGraph internal state as an API response.

## Required envelope/context

Every internal cross-service request carries correlation ID, tenant ID,
request ID, and distributed trace context. Validate tenant context at the
trusted .NET boundary; do not accept a model-generated tenant identity.

## Planned contract sets

1. **Foundation:** health and configuration/readiness behavior.
2. **RAG:** indexing request carrying the document bytes and returning the
   chunk manifest, vector deletion, search request, ranked source result, and
   typed service error
   ([ADR 0018](../adr/0018-document-storage-and-indexing.md)). Defined in
   [`knowledge-rag-v1.md`](./knowledge-rag-v1.md).
3. **Investigation:** run start (`202 Accepted`; dispatching again resumes),
   simulated evidence reads, progress events with a per-task sequence number,
   cancellation returned in the event-callback response, the structured
   result, and SSE replay with `Last-Event-ID`
   ([ADR 0023](../adr/0023-agent-run-model.md)).
4. **Remediation and report:** versioned proposal, approval decision bound to
   the action hash ([ADR 0025](../adr/0025-remediation-policy-and-approvals.md)),
   action and verification outcomes, and the report run with labelled
   narrative sections ([ADR 0028](../adr/0028-incident-report-generation.md)).
   All execution remains .NET-controlled and simulated. Defined in
   [`remediation-v1.md`](./remediation-v1.md).
5. **Alert ingestion:** webhook routes for Alertmanager, Grafana and a generic
   format, authenticated by per-tenant ingestion keys, plus the Admin routes
   that manage those keys ([ADR 0035](../adr/0035-alert-ingestion.md)). Defined
   in [`alert-ingestion-v1.md`](./alert-ingestion-v1.md).

Define schemas before implementation of each integration. Producers generate
OpenAPI, and the snapshots are committed under
[`contracts/`](../../contracts/README.md)
([ADR 0013](../adr/0013-api-conventions-and-contract-snapshots.md)); this
directory keeps the behaviour notes. Include authentication, timeout, retry,
cancellation, error, idempotency, and compatibility behavior with each
contract. Add contract tests at both producer and consumer boundaries.

Internal service routes require per-caller bearer authentication as defined in
[`ADR 0008`](../adr/0008-internal-service-authentication.md). The caller pairs
and their tokens are listed in
[ADR 0016](../adr/0016-internal-call-paths-and-caller-tokens.md). The exact
transport serialization is finalized with each versioned integration
contract.
