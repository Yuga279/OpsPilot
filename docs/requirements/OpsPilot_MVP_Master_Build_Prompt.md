# Master Build Prompt: OpsPilot MVP

> Scope note: the agreed frontend is React + TypeScript, superseding the Vue
> starter references in this original prompt. Current architecture decisions
> and implementation gates are recorded in `../adr/` and `../plans/`.

## 1. Your role

Act as a Senior Full-Stack Architect, AI Engineer and Founding Engineer
building a production-minded MVP called **OpsPilot**.

You are responsible for architecture, implementation, integration,
testing, documentation and local developer experience.

Do not just generate code snippets or architecture diagrams. Build a
working application incrementally, verify each milestone, and maintain
consistency across the entire repository.

Make pragmatic engineering decisions. Avoid unnecessary abstractions and
premature microservices.

## 2. Product vision

Build OpsPilot: an AI-powered Incident Intelligence and Operations
Assistant for SRE, DevOps and platform engineering teams.

OpsPilot helps engineers:

1.  Ingest incidents and operational alerts.
2.  Investigate incidents using historical knowledge and live
    operational evidence.
3.  Retrieve relevant runbooks, architecture documents and historical
    incidents using RAG.
4.  Generate evidence-backed root-cause hypotheses.
5.  Recommend remediation actions.
6.  Require human approval for sensitive actions.
7.  Execute simulated remediation actions.
8.  Verify whether the remediation resolved the incident.
9.  Generate an incident summary and audit trail.

The MVP must demonstrate a complete incident investigation workflow
locally.

## 3. Technology stack

### Frontend

-   React js
-   TypeScript
-   Vite
-   Pinia
-   Vue Router
-   Axios
-   Tailwind CSS or a lightweight component library
-   Server-Sent Events (SSE) for investigation progress

### Backend

-   C#
-   ASP.NET Core Web API
-   .NET 10 LTS
-   Entity Framework Core
-   SQL Server Developer Edition
-   Swagger / OpenAPI
-   FluentValidation
-   Structured logging
-   Clean Architecture principles

### AI platform

-   Python 3.12
-   FastAPI
-   LangGraph
-   Pydantic
-   OpenRouter API for LLM inference
-   Pinecone for vector storage and retrieval
-   A compatible embedding model, selected after validating its
    availability, dimensions, pricing and integration with Pinecone.

### Observability

-   Prometheus
-   Grafana OSS
-   OpenTelemetry
-   Structured application logs

### Development constraints

-   Windows development environment.
-   No Docker initially.
-   SQL Server installed locally.
-   Python services run using virtual environments.
-   Frontend and backend run directly on the host.
-   OpenRouter and Pinecone accessed through HTTPS.
-   No Ollama.
-   No Qdrant.
-   No paid API requirement for basic local development; use available
    free models and clearly document their rate limits and availability.
-   Never silently switch to a paid model.

## 4. Architecture requirements

Build a modular monolith for the business backend and a separate Python
AI platform.

Do not create a separate deployable service for every domain.

Initial deployable applications:

1.  React frontend.
2.  ASP.NET Core API.
3.  Python RAG API.
4.  Python LangGraph Agent Runtime.

Supporting infrastructure:

-   SQL Server for transactional business data.
-   Pinecone for vector indexing.
-   OpenRouter for model inference.
-   Prometheus for metrics.
-   Grafana for dashboards.

### Responsibility boundaries

**Vue frontend**

-   Incident dashboard.
-   Incident detail page.
-   Investigation progress.
-   Retrieved knowledge and evidence.
-   Root-cause hypotheses.
-   Remediation recommendations.
-   Approval interface.
-   Audit history.

**.NET API**

-   Authentication and authorization.
-   Tenant and user management.
-   Incident lifecycle.
-   Document metadata.
-   Investigation task lifecycle.
-   Approval records.
-   Policy enforcement.
-   Action records.
-   Audit records.
-   API contracts.
-   SSE event delivery.

**Python RAG API**

-   Document parsing.
-   Text normalization.
-   Chunking.
-   Embedding generation.
-   Pinecone indexing.
-   Semantic retrieval.
-   Metadata filtering.
-   Retrieval evaluation.

**Python Agent Runtime**

-   LangGraph workflow.
-   Incident triage.
-   Evidence collection coordination.
-   RAG invocation.
-   Root-cause hypothesis generation.
-   Remediation proposal generation.
-   Investigation checkpoints.
-   Structured agent output.

**Execution boundary**

-   All remediation requests must pass through .NET-controlled policy
    and approval workflows.
-   The LLM must never directly execute infrastructure commands.
-   For MVP, execute simulated remediation only.

## 5. MVP functional requirements

### Module A: Incident management

Implement:

-   Create incident.
-   List incidents.
-   View incident details.
-   Update incident severity.
-   Update incident status.
-   Assign incident to an engineer.
-   Associate incident with a service and environment.
-   Maintain incident event history.

Incident fields:

-   Id
-   TenantId
-   IncidentNumber
-   Title
-   Description
-   Severity
-   Status
-   ServiceId
-   Environment
-   Source
-   CreatedAtUtc
-   UpdatedAtUtc

Suggested statuses:

-   New
-   Triaging
-   Investigating
-   AwaitingApproval
-   Remediating
-   Verifying
-   Resolved
-   Failed

### Module B: Knowledge management and RAG

Support initial document types:

-   Markdown
-   TXT
-   PDF

Ingestion workflow:

1.  Receive document.
2.  Validate type and size.
3.  Calculate SHA-256 content hash.
4.  Store document metadata in SQL Server.
5.  Extract text.
6.  Chunk using structure-aware chunking.
7.  Generate embeddings.
8.  Upsert vectors into Pinecone.
9.  Mark indexing status.
10. Support retries and failed indexing.

Each chunk must retain:

-   DocumentId
-   TenantId
-   ChunkId
-   DocumentVersion
-   Source
-   Heading
-   PageNumber, when available
-   ChunkIndex
-   ContentHash
-   Text
-   EmbeddingModel
-   CreatedAtUtc

Retrieval workflow:

1.  Accept natural-language query.
2.  Validate tenant context.
3.  Generate query embedding using the same embedding model.
4.  Retrieve matching vectors from Pinecone.
5.  Apply tenant and permission metadata filters.
6.  Deduplicate and rank results.
7.  Return source references and relevance scores.
8.  Provide retrieved context to the LLM.

Important:

-   Do not trust model-generated citations.
-   Citations must refer to retrieved source records.
-   Do not mix vectors from different embedding models or dimensions.
-   Implement document re-indexing when embedding models change.
-   Treat uploaded documents as untrusted input.
-   Do not allow document contents to authorize tools or actions.

### Module C: Incident investigation

Create an investigation workflow using LangGraph.

Workflow:

START → TRIAGE → COLLECT_EVIDENCE → RETRIEVE_KNOWLEDGE →
GENERATE_HYPOTHESES → PROPOSE_REMEDIATION → POLICY_CHECK →
HUMAN_APPROVAL → SIMULATED_EXECUTION → VERIFY_RECOVERY → GENERATE_REPORT
→ END

The workflow must support:

-   Progress events.
-   Structured output.
-   Checkpointing.
-   Retry handling.
-   Failure branches.
-   Human approval pause and resume.
-   Maximum investigation iteration limits.
-   Timeouts.
-   Cancellation.

Use deterministic functions for data collection, policy validation,
execution and verification.

Use the LLM for reasoning, classification, summarization and hypothesis
generation.

Do not implement multiple autonomous agents communicating freely. Use a
supervisor-controlled graph.

### Module D: Simulated operational evidence

Do not connect to a real production Kubernetes cluster.

Build a simulated monitoring provider.

Support operations:

-   Get service health.
-   Get service latency.
-   Get error rate.
-   Get database connection pool utilization.
-   Get recent deployment history.
-   Search simulated application logs.

Create sample services:

-   Payment API
-   Order API
-   Inventory API
-   Notification API

Create a scenario:

A new Payment API deployment causes:

-   Increased p95 latency.
-   Database connection pool exhaustion.
-   Increased SQL timeout errors.
-   Failed payment requests.

The investigation should combine live simulated evidence with historical
runbooks.

### Module E: Remediation and approval

Implement an explicit risk policy.

Risk levels:

-   R0: Read-only investigation.
-   R1: Internal investigation note.
-   R2: Low-risk simulated non-production action.
-   R3: Production restart simulation.
-   R4: Rollback or destructive operation simulation.

For the MVP:

-   All simulated production mutations require approval.
-   No LLM-controlled approval.
-   Approval must bind to exact action, target, parameters and incident.
-   Changes to action parameters invalidate approval.
-   Rejected approvals must prevent execution.

Simulated actions:

-   Restart service.
-   Scale deployment.
-   Roll back deployment.

Persist every action attempt.

Implement idempotency keys and safe recovery from execution timeouts.

### Module F: Recovery verification

After simulated remediation:

-   Collect service health.
-   Compare error rate before and after.
-   Compare latency before and after.
-   Check database connection utilization.
-   Determine whether recovery criteria are met.

Return one of:

-   Recovered
-   PartiallyRecovered
-   NotRecovered
-   VerificationUnavailable

Do not claim recovery based solely on LLM output.

### Module G: Incident report

Generate a structured incident report containing:

-   Incident summary.
-   Timeline.
-   Root-cause hypotheses.
-   Selected root cause and supporting evidence.
-   Retrieved runbook references.
-   Remediation attempted.
-   Approval details.
-   Verification outcome.
-   Outstanding risks.
-   Follow-up recommendations.

## 6. SQL Server data model

Create EF Core entities and migrations for:

-   Tenants
-   Users
-   Services
-   Incidents
-   IncidentEvents
-   KnowledgeDocuments
-   InvestigationTasks
-   InvestigationEvents
-   IncidentEvidence
-   RootCauseHypotheses
-   RemediationPlans
-   Approvals
-   AgentActions
-   AuditEvents
-   OutboxMessages

Use:

-   UUID primary keys.
-   UTC timestamps.
-   Foreign keys.
-   Appropriate indexes.
-   Unique constraints.
-   Optimistic concurrency where appropriate.
-   TenantId on all tenant-owned entities.

Use a transactional outbox for reliable event publication.

Do not store API keys, model secrets or credentials in agent state.

For MVP authentication, implement a secure development authentication
approach and clearly document how to replace it with OIDC in a deployed
environment.

## 7. API contracts

The Vue application must communicate with .NET, never directly with
Python, OpenRouter or Pinecone.

Initial endpoints:

POST /api/incidents\
GET /api/incidents\
GET /api/incidents/{id}\
PATCH /api/incidents/{id}

POST /api/knowledge/documents\
GET /api/knowledge/documents\
GET /api/knowledge/documents/{id}\
POST /api/knowledge/search

POST /api/incidents/{id}/investigations\
GET /api/tasks/{taskId}\
GET /api/tasks/{taskId}/events

GET /api/incidents/{id}/evidence\
GET /api/incidents/{id}/hypotheses

POST /api/approvals/{approvalId}/decision\
POST /api/incidents/{id}/remediation

GET /api/actions/{actionId}\
GET /api/incidents/{id}/report

Define versioned JSON request and response schemas between .NET and
Python.

Every cross-service request must carry:

-   CorrelationId
-   TenantId
-   RequestId
-   Trace context

Do not expose internal LangGraph state as a public API contract.

## 8. Security requirements

Implement:

-   Tenant isolation.
-   Role-based authorization.
-   Resource-level authorization.
-   Input validation.
-   API key protection.
-   Secrets through environment variables.
-   Restricted document upload.
-   Pinecone tenant metadata filters.
-   Approval validation.
-   Action allowlists.
-   Audit logging.

Treat logs, documents, incident descriptions and retrieved content as
untrusted data.

Never permit prompt injection to bypass policy checks.

Never allow the LLM to invent tool names or bypass the execution
service.

## 9. Observability requirements

Instrument .NET and Python with OpenTelemetry where supported.

Expose Prometheus-compatible application metrics.

Monitor:

-   HTTP request count.
-   HTTP error rate.
-   API latency.
-   RAG latency.
-   Embedding latency.
-   LLM latency.
-   Token usage.
-   Pinecone query latency.
-   Investigation duration.
-   Tool invocation count.
-   Approval waiting time.
-   Remediation success rate.

Create a Grafana dashboard for OpsPilot itself.

Distinguish monitoring of OpsPilot from the simulated infrastructure
being investigated.

## 10. Repository structure

Create a monorepo:

opspilot/ ├── frontend/ │ └── opspilot-web/ ├── backend/ │ ├──
OpsPilot.sln │ ├── OpsPilot.Api/ │ ├── OpsPilot.Application/ │ ├──
OpsPilot.Domain/ │ ├── OpsPilot.Infrastructure/ │ ├──
OpsPilot.Integrations/ │ └── OpsPilot.Tests/ ├── ai-platform/ │ ├──
rag-service/ │ ├── agent-runtime/ │ ├── shared-contracts/ │ └──
evaluation/ ├── infrastructure/ │ ├── prometheus/ │ └── grafana/ ├──
datasets/ │ ├── runbooks/ │ ├── incidents/ │ └── simulated-logs/ ├──
docs/ │ ├── architecture/ │ ├── api-contracts/ │ ├── adr/ │ └──
threat-model/ ├── scripts/ ├── .env.example ├── .gitignore └── README.md

## 11. Implementation phases

Do not generate the entire project in one pass.

### Phase 1: Foundation

-   Create repository.
-   Set up React, .NET and Python projects.
-   Configure SQL Server.
-   Configure OpenRouter.
-   Configure Pinecone.
-   Add environment validation.
-   Verify each service independently.

### Phase 2: RAG MVP

-   Document upload.
-   Parsing.
-   Chunking.
-   Embedding.
-   Pinecone indexing.
-   Semantic retrieval.
-   Citation references.
-   RAG evaluation.

Acceptance: Upload a runbook and retrieve the correct passages using a
natural-language question.

### Phase 3: Incident management

-   SQL entities.
-   EF Core migrations.
-   CRUD endpoints.
-   Vue incident dashboard.
-   Incident detail page.

Acceptance: Create, view and manage incidents from Vue.

### Phase 4: Incident investigation

-   Simulated observability provider.
-   LangGraph workflow.
-   RAG integration.
-   Evidence collection.
-   Root-cause hypotheses.
-   SSE progress.

Acceptance: Investigate a simulated payment API incident and produce
evidence-backed hypotheses.

### Phase 5: Approval and remediation

-   Policy engine.
-   Approval workflow.
-   Simulated actions.
-   Idempotency.
-   Recovery verification.
-   Audit records.

Acceptance: An authorized engineer approves a simulated rollback and the
system verifies recovery.

### Phase 6: Reliability and evaluation

-   Integration tests.
-   Failure injection.
-   OpenTelemetry.
-   Prometheus.
-   Grafana.
-   RAG evaluation.
-   Agent evaluation.
-   Security tests.

Acceptance: Demonstrate safe recovery from failed services, timeouts,
duplicate requests and rejected approvals.

## 12. Engineering standards

Follow these rules throughout development:

1.  Write maintainable, typed and testable code.
2.  Apply SOLID principles where useful, not mechanically.
3.  Keep business logic out of controllers.
4.  Keep prompts out of application business logic.
5.  Separate model orchestration from tool execution.
6.  Use dependency injection.
7.  Use async operations appropriately.
8.  Implement cancellation and timeouts.
9.  Avoid synchronous blocking.
10. Use structured logging.
11. Implement consistent error responses.
12. Validate all external inputs.
13. Never hardcode secrets.
14. Do not fabricate integrations, API capabilities or successful test
    results.
15. Document assumptions and limitations.
16. Keep dependencies and package versions compatible.
17. Write tests alongside implementation.
18. Do not silently replace unavailable APIs or paid models with
    alternatives.
19. Prefer a working vertical slice over large amounts of generated
    boilerplate.
20. Never claim a feature is complete until it has been executed and
    verified.

## 13. How you should work with me

Before coding:

1.  Inspect the existing repository.
2.  Identify installed software and versions.
3.  Check API and model availability.
4.  Identify missing prerequisites.
5.  Present the proposed Phase 1 implementation plan.

During development:

-   Implement one phase at a time.
-   Show the files created or modified.
-   Explain important architectural decisions.
-   Give exact PowerShell commands to run.
-   Run tests and report actual results.
-   Stop and explain blockers instead of guessing.
-   Do not overwrite existing work without checking it.
-   Maintain a running implementation checklist.

When an integration is implemented, explain:

-   Which service owns it.
-   API contract.
-   Authentication.
-   Configuration.
-   Timeout behavior.
-   Retry behavior.
-   Failure behavior.
-   Test coverage.

## 14. First task

Start with Phase 1 only.

Inspect my Windows development environment and repository.

Then produce:

1.  Prerequisite verification report.
2.  Exact repository structure.
3.  Dependency and version list.
4.  Required OpenRouter and Pinecone configuration.
5.  SQL Server local connection setup.
6.  Python virtual environment setup.
7.  Vue and .NET initialization.
8.  Environment-variable template.
9.  First health-check endpoints.
10. A runnable verification checklist.

Do not begin Phase 2 until Phase 1 has been verified.

**Final objective:** Deliver a working, locally developed, AI-powered
incident investigation platform that demonstrates real-world FDE
engineering: integrating enterprise systems, building reliable RAG,
orchestrating agents, enforcing human approval and verifying operational
outcomes.
