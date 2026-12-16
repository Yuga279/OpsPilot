# Failure-injection suite

Phase 6 evidence for the failure-injection table in
[the plan](../plans/phase-6-reliability-evaluation.md) and
[ADR 0015](../adr/0015-test-strategy-and-failure-injection.md).

## Running it

```powershell
pwsh scripts/Test-FailureInjection.ps1            # Windows PowerShell 5.1 and pwsh on Linux both work
pwsh scripts/Test-FailureInjection.ps1 -NoBuild
```

The script runs three selections and exits nonzero if any part fails or runs no tests:

| Part | Selection |
|---|---|
| .NET | `dotnet test backend/OpsPilot.Tests --filter Category=FailureInjection` (`[Trait("Category","FailureInjection")]`) |
| Agent Runtime | `uv run pytest agent-runtime/tests -m failure_injection` |
| RAG API | `uv run pytest rag-service/tests -m failure_injection` |

Console output and the .NET `failure-injection.trx` go to `.e2e/failure-injection/` (git-ignored). Tests that need
PostgreSQL (`[PostgresFact]`, including the `*SqlSchemaTests`) are skipped unless `OPSPILOT_TEST_DB_CONNECTION` is set;
the CI job `failure-injection` sets it against a PostgreSQL service container, so nothing is skipped there.

## Local result (2026-12-15, on SQL Server before the PostgreSQL move; not yet re-run on PostgreSQL)

| Part | With SQL Server Express (`OPSPILOT_TEST_SQL_CONNECTION` set) | Without SQL |
|---|---|---|
| .NET | 92 passed, 0 failed, 0 skipped | 85 passed, 0 failed, 7 skipped (SQL-only) |
| Agent Runtime | 23 passed (83 deselected) | same |
| RAG API | 31 passed (113 total, 82 deselected) | same |

Total with SQL: 146 passed, 0 failed. No provider key, network access or real model was used; Python and .NET
faults come from the in-repo fault hooks and doubles.

## Table row to tests

`Pass` means the test passed in the run above. .NET names are `Class.Method` under `backend/OpsPilot.Tests`;
Python names are under `ai-platform/<service>/tests`. "SQL" marks tests that only run with a database connection (PostgreSQL since ADR 0032).

### 1. Database unavailable

Expected: readiness 503, ProblemDetails failures, no partial writes, outbox resumes after recovery.

| Injection | Test | Result |
|---|---|---|
| Connection string points at a closed port | `Reliability/SqlOutageTests.Readiness_is_503_when_sql_is_unreachable_and_discloses_no_connection_details` (new) | Pass |
| Same; a request that needs the database | `Reliability/SqlOutageTests.A_request_that_needs_the_database_fails_as_problem_details_without_leaking_the_connection` (new) | Pass |
| No connection string | `DatabaseHealthCheckTests.Missing_connection_string_returns_unhealthy_without_network_access` | Pass |
| Outbox worker with an unreachable database, then restarted after recovery | `PostgresOutboxStoreTests.A_pending_message_survives_a_worker_outage_and_is_delivered_after_a_restart` (new, SQL) | Pass |
| No partial writes (atomic commit of state, outbox and audit) | `DiagnosticsOutboxTests.Ping_persists_audit_and_outbox_with_the_same_context`, `InvestigationApiTests.Start_commits_task_outbox_incident_change_event_and_audit_together` | Pass |

### 2. RAG API down during indexing

Expected: retries with backoff, succeeds after restart, dead-letters after the maximum attempts with a visible document failure.

| Test | Result |
|---|---|
| `Knowledge/KnowledgeWorkerHandlerTests.A_transient_failure_retries_and_keeps_the_document_indexing` | Pass |
| `...A_transient_failure_on_the_last_attempt_fails_the_document_with_its_reason` | Pass |
| `...A_terminal_failure_fails_the_document_at_once`, `...A_missing_file_fails_the_document` | Pass |
| `...An_unexpected_exception_propagates_before_the_last_attempt_so_the_worker_retries` and the last-attempt variant | Pass |
| `...Delete_retries_transient_failures_and_records_the_final_one`, `...Invalid_payloads_are_dead_lettered` | Pass |
| `Knowledge/RagClientTests.Network_failures_and_timeouts_are_retryable`, `...Errors_are_classified_from_the_typed_body_or_the_status` | Pass |
| `PostgresOutboxStoreTests.Retry_attempts_are_bounded_and_final_failure_is_dead_lettered`, `...Retry_delay_prevents_reclaim_until_the_message_is_available` (SQL) | Pass |

### 3. RAG API down during investigation

Expected (plan): the knowledge step fails or degrades visibly; hypotheses without citations are `Unverified`; nothing is invented.

Actual behaviour: the run **fails** with `knowledge_unavailable`; it does not degrade. This satisfies "fails visibly
and nothing is invented" but not the degrade-to-`Unverified` alternative, which is not implemented.

| Test | Result |
|---|---|
| `agent-runtime/test_agent_failure_injection.test_rag_being_down_fails_the_knowledge_step_visibly` | Pass |
| `agent-runtime/test_investigation_graph.test_knowledge_search_failure_fails_the_run` | Pass |
| `agent-runtime/test_investigation_graph.test_evidence_failures_are_tolerated_until_none_is_collected` (evidence, not knowledge, degrades) | Pass |
| .NET: `Reliability/FaultInjectionTests.An_injected_rag_outage_reaches_the_search_caller_as_a_typed_retryable_error`, `Knowledge/KnowledgeApiTests.Search_maps_rag_failures` | Pass |

### 4. Agent Runtime crash mid-run

Expected: resumes from its checkpoint on redispatch, or ends `TimedOut`; never stuck.

| Test | Result |
|---|---|
| `agent-runtime/test_agent_failure_injection.test_a_killed_agent_resumes_from_its_checkpoint_as_a_later_attempt` | Pass |
| `agent-runtime/test_investigation_graph.test_resume_after_restart_continues_from_the_last_completed_node` | Pass |
| `agent-runtime/test_investigation_graph.test_undelivered_result_keeps_the_checkpoint_and_is_reposted` | Pass |
| `Investigations/InvestigationWorkerTests.A_silent_task_is_requeued_once_then_timed_out` | Pass |
| `...A_dispatched_task_that_never_reported_is_measured_from_its_dispatch_time`, `...A_task_past_its_deadline_is_timed_out_even_when_it_is_still_reporting`, `...A_queued_task_past_its_deadline_is_timed_out_but_a_fresh_queued_task_is_left_alone`, `...Finished_tasks_are_ignored_by_the_watchdog` | Pass |
| `...A_transient_runtime_failure_retries_and_leaves_the_task_queued`, `...A_transient_failure_on_the_final_attempt_fails_the_task_with_agent_unreachable` | Pass |

### 5. OpenRouter timeout, 429 or 5xx

Expected: the Gemini fallback is used and recorded; authentication errors are not hidden.

| Test | Result |
|---|---|
| `agent-runtime/test_agent_failure_injection.test_transient_openrouter_faults_use_the_gemini_fallback` (parametrised: timeout, 429, 5xx) | Pass |
| `...test_a_rejected_openrouter_key_is_not_hidden_by_the_fallback`, `...test_an_investigation_fails_visibly_when_openrouter_rejects_the_key` | Pass |
| `...test_an_investigation_completes_on_the_fallback_when_openrouter_is_down`, `...test_faults_are_consumed_once_each` | Pass |
| `test_investigation_graph.test_fallback_answers_are_recorded_in_events_and_model_usage`, `...test_both_models_failing_is_model_unavailable`, `...test_llm_node_timeout_fails_with_model_unavailable` | Pass |
| `test_report_api.test_model_exception_is_model_unavailable_without_retry`, `...test_timeout_is_model_unavailable` | Pass |
| .NET fault handler: `Reliability/FaultInjectionTests` (consumed once, unknown rules rejected, refused outside Development and Test, API does not start in Production with a fault configured) | Pass |

### 6. Pinecone unavailable

Expected: search returns a typed error; indexing retries.

| Test | Result |
|---|---|
| `rag-service/test_rag_failure_injection.test_pinecone_outages_are_typed_retryable_503s`, `...test_an_unreachable_index_description_is_index_unavailable`, `...test_pinecone_rejecting_the_key_is_not_retryable`, `...test_the_service_does_not_retry_by_itself` | Pass |
| `rag-service/test_v1_api.test_an_unreachable_index_is_retryable`, `...test_provider_rate_limit_is_retryable`, `...test_a_failed_upsert_removes_the_vectors_already_written`, `...test_terminal_index_failures_return_typed_errors` | Pass |
| `rag-service/test_provider_clients.test_pinecone_errors_map_to_typed_errors`, `...test_provider_http_errors_map_to_typed_errors` | Pass |
| `rag-service/test_rag_failure_injection.test_embedding_faults_are_typed_errors`, `...test_each_embedding_fault_is_consumed_once_and_the_service_recovers` | Pass |
| Indexing retry on the .NET side: see row 2 | Pass |

### 7. Duplicate delivery

Expected: one effect.

| Test | Result |
|---|---|
| `Knowledge/KnowledgeWorkerHandlerTests.Redelivery_after_success_does_not_index_again`, `...Indexing_skips_documents_that_are_no_longer_pending` | Pass |
| `Investigations/InvestigationWorkerTests.Redelivery_and_cancelled_or_missing_tasks_do_not_call_the_runtime`, `...A_response_for_another_task_is_retryable_because_redispatch_is_idempotent` | Pass |
| `Investigations/InternalApiTests.A_duplicate_sequence_is_stored_once`, `...A_repeated_result_for_a_finished_task_changes_nothing`, `...A_repeated_evidence_request_returns_the_same_id_and_a_different_request_a_new_one` | Pass |
| `Investigations/InvestigationApiTests.The_same_idempotency_key_returns_the_same_task_without_a_second_message`, `...A_second_start_while_a_task_is_active_is_a_409_investigation_active` | Pass |
| `PostgresOutboxStoreTests.Concurrent_claims_never_return_the_same_message`, `...Expired_lease_is_reclaimed_and_stale_owner_cannot_complete_it` (SQL) | Pass |
| `agent-runtime/test_investigation_api.test_post_runs_the_graph_in_the_background_and_is_idempotent` | Pass |
| `rag-service/test_v1_api.test_a_retried_index_call_leaves_exactly_one_vector_per_chunk` | Pass |

### 8. Duplicate approval decision or execute message

Expected: one execution.

| Test | Result |
|---|---|
| `Remediation/RemediationApiTests.Separation_of_duties_roles_justification_and_one_execution_per_approval` | Pass |
| `...A_decision_that_loses_a_race_answers_from_the_recorded_state`, `...Request_validation_roles_isolation_and_idempotency`, `...At_most_three_attempts_per_incident` | Pass |
| `Remediation/RemediationWorkerTests.Acceptance_a_rollback_executes_once_recovers_resolves_and_reports_facts_from_sql`, `...A_timeout_before_applying_is_retried_and_applies_once` | Pass |
| `Remediation/RemediationSqlSchemaTests.Unique_keys_and_the_separation_of_duties_check_hold_in_sql`, `...A_stale_approval_rowversion_is_rejected` (SQL) | Pass |

### 9. Executor timeout to Unknown to reconcile

Expected: `Unknown`, then reconciled without a second apply.

| Test | Result |
|---|---|
| `Remediation/RemediationWorkerTests.A_timeout_after_applying_is_reconciled_without_applying_twice` (asserts `Unknown`, one applied row, `action.unknown` and `action.reconciled` audit events, version applied once) | Pass |
| `...A_timeout_before_applying_is_retried_and_applies_once`, `...A_timeout_on_the_final_attempt_with_nothing_applied_fails_the_action`, `...An_executor_failure_fails_the_action_and_the_incident` | Pass |

### 10. Approval rejected, expired or changed

Expected: no execution.

| Test | Result |
|---|---|
| `Remediation/RemediationApiTests.A_rejection_returns_the_incident_to_triaging_and_nothing_executes` | Pass |
| `...Pending_approvals_expire_after_30_minutes` | Pass |
| `...A_plan_changed_after_the_request_invalidates_its_approval`, `...Parameter_edits_create_a_new_version_that_supersedes_the_open_approval`, `...The_environment_cannot_change_while_a_remediation_awaits_approval` | Pass |
| `Remediation/RemediationWorkerTests.An_action_that_is_no_longer_authorized_is_refused_before_applying` | Pass |

### 11. Outbox durability across restarts

| Test | Result |
|---|---|
| `PostgresOutboxStoreTests.A_pending_message_survives_a_worker_outage_and_is_delivered_after_a_restart` (SQL) | Pass |
| `PostgresOutboxStoreTests.Expired_lease_is_reclaimed_and_stale_owner_cannot_complete_it` (a crashed worker's lease; SQL) | Pass |
| `PostgresOutboxStoreTests.Retry_attempts_are_bounded_and_final_failure_is_dead_lettered`, `...Concurrent_claims_never_return_the_same_message` (SQL) | Pass |
| `Investigations/InvestigationWorkerTests.The_task_is_saved_as_dispatched_before_the_runtime_is_called` | Pass |

## Gaps and caveats

- **RAG down during investigation does not degrade.** The run fails with `knowledge_unavailable`. The plan allows
  "fails or degrades visibly", so the row is met, but the `Unverified`-hypothesis path is not implemented or tested.
- **Crash tests are in-process.** The Agent Runtime "kill" is a second graph instance reading the first one's
  checkpoint database, and the worker restart is a second `Worker` instance. No test kills and restarts a real OS
  process, and the Playwright suite does not cover failures. Process-level crash tests remain to be done.
- **No SQL outage in the middle of a transaction.** "No partial writes" rests on the atomic-commit tests and on
  EF Core transactions; nothing stops the database between two statements of one request.
- **The API SQL-outage tests use an unreachable host**, not a stopped service, as ADR 0015 specifies. The two are
  equivalent for the client (connection failure) but a service that dies mid-connection is not exercised.
- **Prometheus and Grafana evidence** (matching metrics and traces for the acceptance gate) is out of scope of this suite.
- **Python tests that need real providers** (`test_live_models.py`, `test_live_providers.py`) are opt-in, are not
  tagged, and were not run.
- The `failure-injection` CI job passed on GitHub Actions on 2026-12-16 (PR #6, run 49721031671), so the tagged
  set also passes on Linux with a SQL Server service container.
