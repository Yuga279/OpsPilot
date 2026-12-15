# Threat model

Status: complete for the MVP as of 2026-12-15 (Phase 6). It covers the five
deployables, SQL Server, document storage, OpenRouter and Gemini, Pinecone,
and the boundaries between them. It describes the system as built and run
locally against a simulated environment. It does **not** claim the system is
ready for production; the gaps are listed under [Residual risks](#residual-risks)
and in [known limitations](../operations/known-limitations.md).

Test names below are in `backend/OpsPilot.Tests/` (.NET) or
`ai-platform/*/tests/` (Python). They all run in CI.

## Assets

- Tenant-owned data: incidents, documents and chunks, evidence, hypotheses,
  remediation plans, approvals, actions, reports, and the audit history.
- Credentials: SQL connection strings, internal service tokens, OpenRouter,
  Gemini and Pinecone keys, R2 keys in production.
- Control of remediation: the ability to execute an action, even a simulated
  one, is the most sensitive capability in the system.
- Traces, logs, metrics and LangGraph checkpoints, which can carry tenant
  data.

## Trust boundaries

```text
 Browser ──(1)── .NET API ──(2)── SQL Server ──(2)── .NET Worker
                    │                                   │
                    └────────────(3)──── RAG API ◄──(3)─┤
                                           │            │
                                           │      Agent Runtime ──(3)── .NET API /internal
                                           │            │
                                          (4)          (4)
                                        Pinecone    OpenRouter / Gemini
 Untrusted content (5): uploaded documents, incident text, logs, retrieved passages, model output
```

1. Browser to the public .NET API.
2. API and worker to SQL Server and document storage.
3. Internal service calls: API and worker to the RAG service and the Agent
   Runtime; Agent Runtime to the RAG service and back to the API's
   `/internal/v1` routes.
4. Python services to external providers over HTTPS.
5. Untrusted content crossing into prompts, storage and the UI.

## Threats, mitigations and tests

### 1. Browser to public API

| Threat | Mitigation | Tests |
|---|---|---|
| A user reaches another tenant's data by ID | Tenant comes only from the signed-in principal (ADR 0012); every query filters by tenant; another tenant's resource is 404 | `TenantIsolationTests`, `Security/TenantIsolationApiTests` (incidents, PATCH, actions, approvals, users, knowledge, reports, every list) |
| A user acts beyond their role | Role policies on every endpoint, mirroring the Phase 1.2 matrix; Admin cannot approve | `Security/EndpointRoleMatrixTests` (every endpoint × five roles; fails on an unlisted endpoint), `RoleAuthorizationTests`, `Remediation/AdminApprovalRoleTests` |
| One person requests and approves the same action | Separation of duties in the API and a SQL check constraint | `RemediationApiTests.Separation_of_duties_roles_justification_and_one_execution_per_approval`, `RemediationSqlSchemaTests` |
| Cross-site request forgery on cookie sessions | Antiforgery on cookie-authenticated writes in production; SameSite cookies | `Deployment/ProductionAuthAndAntiforgeryTests` |
| Development sign-in exposed in production | Development auth and `/api/dev/*` refused outside Development | `Deployment/ProductionAuthAndAntiforgeryTests` |
| Lost updates and replays | `If-Match` ETags; `Idempotency-Key` on starts and requests | `IncidentApiTests`, `RemediationApiTests.Request_validation_roles_isolation_and_idempotency` |

### 2. API and worker to SQL Server and storage

| Threat | Mitigation | Tests |
|---|---|---|
| SQL injection | EF Core and parameterized SQL only | Code review; no string-built SQL in the data layer |
| Audit tampering | Append-only audit table | `AuditAppendOnlyTests` |
| Partial writes or duplicate effects on failure | Transactional outbox; idempotent handlers; unique keys | `SqlOutboxStoreTests`, `DiagnosticsOutboxTests`, `RemediationWorkerTests`, see [failure injection](../operations/failure-injection.md) |
| Path traversal through upload names | Storage keys are tenant/document/version; file names are reduced to a safe name | `Security/UploadSecurityTests` |
| A worker message crosses tenants | Handlers load data with the message's tenant | `RemediationWorkerTests.Worker_handlers_stay_inside_the_message_tenant` |

### 3. Internal service calls

| Threat | Mitigation | Tests |
|---|---|---|
| A caller without a token, or with another caller's token, uses an internal route | Per-caller bearer tokens with the caller's name (ADR 0008, ADR 0016); user cookies are never accepted | `Security/InternalAuthTests` (17 refusal cases on every internal route, plus a check that pins the set of routes), `Investigations/InternalApiTests` |
| A caller supplies a forged tenant | Tenant context is trusted only from an authenticated service caller and is checked against the task | `Investigations/InternalApiTests`, `test_investigation_graph.py::test_rag_search_uses_trusted_tenant_and_token`, `test_a_checkpoint_of_another_tenant_is_refused` |
| Retrieval crosses tenants | Pinecone namespace per tenant plus a tenant metadata filter; mismatched matches dropped | `test_v1_api.py::test_another_tenant_never_retrieves_this_tenants_chunks`, `test_search_drops_matches_whose_tenant_metadata_differs_from_the_namespace` |
| Fault injection or the fake model reach production | Both refuse to start outside Development and Test | `Reliability/FaultInjectionTests`, `test_agent_observability.py`, `test_rag_observability.py` |

### 4. External providers

| Threat | Mitigation | Tests |
|---|---|---|
| Keys leak into logs, traces or state | Keys stay in each app's own configuration; logs redact; tokens never enter LangGraph state | `Observability/SecretLoggingTests`, Python observability tests |
| Provider outage hides an auth error | Fallback only on timeout, 429 and 5xx; authentication errors surface (ADR 0005) | Python model-provider tests (`failure_injection` marker) |
| Embedding identity drift corrupts the index | One embedding identity, no cross-provider fallback (ADR 0004) | RAG embedding tests |

### 5. Untrusted content

| Threat | Mitigation | Tests |
|---|---|---|
| Malicious uploads (executables, archives, bombs, encrypted or malformed PDFs, oversize) | Extension allowlist, content signature check, UTF-8 check, size limit in .NET; parsing limits in RAG (ADR 0019) | `Security/UploadSecurityTests`, `Knowledge/DocumentUploadPolicyTests`, `test_parsing_and_chunking.py` (malformed, encrypted, page cap) |
| Prompt injection in documents, logs, incident text or passages changes the agent's instructions | Untrusted text goes only into delimited data sections | `test_investigation_prompt_injection.py`, `test_report_api.py::test_prompt_injection_stays_in_a_data_section` |
| The model proposes a dangerous or unlisted action | .NET validates results: action allowlist, known targets in the tenant, parameter policy; invented fields ignored (ADR 0024, ADR 0025) | `Security/PromptInjectionTests`, `test_output_stays_schema_valid_and_allowlisted_despite_injection`, `test_a_model_that_obeys_the_injection_is_still_contained` |
| Execution without approval | Approval is bound to a hash of action, target, parameters and version; any change invalidates it; the worker rechecks before applying (ADR 0025, ADR 0026) | The approval-binding suite in `Remediation/` (`RemediationApiTests`, `RemediationUnitTests`, `RemediationWorkerTests`) |
| Invented evidence or citations | Hypotheses may cite only evidence issued to their task; unresolved citations removed or marked `Unverified` (ADR 0024) | `Investigations/InvestigationApiTests`, agent graph tests |
| Stored script in incident text | Text is stored verbatim and returned as JSON; React escapes output | `Security/PromptInjectionTests` |

## Supply chain

Dependency audits (npm, NuGet, Python) and secret scanning run in CI.
Findings and accepted exceptions are recorded in
[security-audits.md](../operations/security-audits.md).

## Residual risks

| Risk | Why it remains | Next step |
|---|---|---|
| Development sign-in in every non-production run | Production OIDC is implemented but not yet connected to a real identity provider | Connect and verify the provider (production plan step 4) |
| Static bearer tokens between services | No mTLS or workload identity locally | Private networking plus workload identity or mTLS |
| A proposal may target a service other than the incident's | The policy checks that the target exists in the tenant, not that it matches the incident; a human approver still sees the target | Decide whether the policy should require the incident's service |
| A PDF with a valid signature but a broken body passes .NET | .NET checks only the signature; the RAG parser then rejects it and the document shows as failed | Acceptable; recorded by a test |
| No explicit decompression-bomb case for a valid-signature PDF | The 10 MB size limit and the page cap bound the work | Add a RAG test |
| No `X-Content-Type-Options: nosniff` header | Responses are JSON and the UI does not render raw HTML | Add the header at the API or the edge |
| Tenant namespace visible in RAG trace URLs | httpx spans record the Pinecone URL | Scrub the path in span processing |
| Secrets in local `.env` files | Development convenience | Platform secret store in production |
| Creating an incident with hostile text is not tested over HTTP | It needs a real SQL Server (serializable transaction) | Add it to the SQL integration job |

Review this model whenever a trust boundary, an internal route, an external
provider or the remediation policy changes.
