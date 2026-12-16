import asyncio
import json
from datetime import UTC, datetime, timedelta
from pathlib import Path

import httpx
import pytest
from investigation_support import (
    CHUNK_ID,
    OPERATIONS,
    RAG_TOKEN,
    API_TOKEN,
    SERVICES,
    TASK_ID,
    TENANT,
    FakeBackend,
    FakeModel,
    Harness,
    chat,
    context,
    evidence_id,
    make_request,
)

from opspilot_agent.investigation.models import (
    ActionParameters,
    HypothesesOutput,
    HypothesisItem,
    RemediationOutput,
)

STEPS = ["TRIAGE", "COLLECT_EVIDENCE", "RETRIEVE_KNOWLEDGE", "GENERATE_HYPOTHESES", "PROPOSE_REMEDIATION"]


def run(coro):
    return asyncio.run(coro)


async def execute(tmp_path: Path, configure=None, **overrides) -> Harness:
    harness = Harness(tmp_path)
    if configure:
        configure(harness)
    try:
        await harness.run(**overrides)
    finally:
        await harness.close()
    return harness


def only_result(harness: Harness) -> dict:
    assert len(harness.backend.results) == 1
    return harness.backend.results[0]


def test_nodes_run_in_order_and_post_a_succeeded_result(tmp_path: Path) -> None:
    harness = run(execute(tmp_path))
    backend = harness.backend

    started = [e["step"] for e in backend.events_of("StepStarted")]
    completed = [e["step"] for e in backend.events_of("StepCompleted")]
    assert started == STEPS
    assert completed == STEPS
    # Sequences start at next_sequence and increase by one.
    assert [e["sequence"] for e in backend.events] == list(range(5, 5 + len(backend.events)))

    result = only_result(harness)
    assert result["outcome"] == "Succeeded"
    assert result["triage"]["suspected_services"] == ["payment-api", "order-api"]  # unknown key dropped
    assert result["hypotheses"][0]["supporting_evidence_ids"] == [evidence_id("payment-api", "DbPool")]
    assert result["hypotheses"][0]["cited_chunk_ids"] == [CHUNK_ID]
    assert result["proposal"]["action_type"] == "RollbackDeployment"
    assert result["proposal"]["environment"] == "Production"
    assert result["proposal"]["parameters"] == {"to_version": "2.3.1"}
    assert [u["step"] for u in result["model_usage"]] == [
        "TRIAGE", "RETRIEVE_KNOWLEDGE", "GENERATE_HYPOTHESES", "PROPOSE_REMEDIATION"
    ]
    assert all(u["provider"] == "openrouter" and not u["fallback"] for u in result["model_usage"])


def test_evidence_plan_is_fixed_and_callbacks_carry_context(tmp_path: Path) -> None:
    harness = run(execute(tmp_path))
    backend = harness.backend

    calls = {(c["body"]["service"], c["body"]["operation"]) for c in backend.evidence_calls}
    assert calls == {(s, o) for s in ("payment-api", "order-api") for o in OPERATIONS}
    assert len(backend.evidence_calls) == 12
    for call in backend.evidence_calls:
        assert call["headers"]["x-task-id"] == TASK_ID
        assert call["body"]["window_minutes"] == 60
    for path, headers in backend.request_headers:
        if path.startswith("/internal/"):
            assert headers["authorization"] == f"Bearer {API_TOKEN}"
            assert headers["x-service-name"] == "agent-runtime"
            assert headers["x-tenant-id"] == TENANT
            for name in ("x-correlation-id", "x-request-id", "traceparent", "idempotency-key"):
                assert headers.get(name)
    assert len(backend.events_of("EvidenceCollected")) == 12
    # Events carry the provider/model that answered but never prompts or credentials.
    payload = json.dumps(backend.events)
    assert "primary-model" in payload
    assert API_TOKEN not in payload and RAG_TOKEN not in payload
    assert "BEGIN DATA" not in payload


def test_rag_search_uses_trusted_tenant_and_token(tmp_path: Path) -> None:
    harness = run(execute(tmp_path))
    assert harness.backend.rag_calls
    for call in harness.backend.rag_calls:
        assert call["headers"]["x-tenant-id"] == TENANT
        assert call["headers"]["authorization"] == f"Bearer {RAG_TOKEN}"
        assert call["headers"]["x-service-name"] == "agent-runtime"
    retrieved = harness.backend.events_of("KnowledgeRetrieved")[-1]["payload"]
    assert retrieved["chunk_ids"] == [CHUNK_ID]


def test_recursion_limit_fails_the_run(tmp_path: Path) -> None:
    harness = run(execute(tmp_path, limits={"recursion_limit": 3}))
    result = only_result(harness)
    assert result["outcome"] == "Failed"
    assert result["error_code"] == "limit_exceeded"


def _needs_more(i, messages):
    return HypothesesOutput(
        hypotheses=[HypothesisItem(title="t", statement="s", confidence=0.4,
                                   supporting_evidence_ids=[], cited_chunk_ids=[])],
        needs_more_evidence=True,
        additional_services=["inventory-api"],
    )


def test_evidence_loop_runs_at_most_once(tmp_path: Path) -> None:
    def configure(h: Harness) -> None:
        h.model.script["HypothesesOutput"] = _needs_more

    harness = run(execute(tmp_path, configure))
    backend = harness.backend
    assert [e["step"] for e in backend.events_of("StepStarted")].count("COLLECT_EVIDENCE") == 2
    assert harness.model.count("HypothesesOutput") == 2
    # first pass: 2 services; loop pass: the additional service only
    assert len(backend.evidence_calls) == 12 + 6
    assert {c["body"]["service"] for c in backend.evidence_calls[12:]} == {"inventory-api"}
    assert {c["body"]["window_minutes"] for c in backend.evidence_calls[12:]} == {120}
    assert only_result(harness)["outcome"] == "Succeeded"


def test_evidence_loop_can_be_disabled(tmp_path: Path) -> None:
    def configure(h: Harness) -> None:
        h.model.script["HypothesesOutput"] = _needs_more

    harness = run(execute(tmp_path, configure, limits={"max_evidence_loops": 0}))
    assert [e["step"] for e in harness.backend.events_of("StepStarted")].count("COLLECT_EVIDENCE") == 1
    assert harness.model.count("HypothesesOutput") == 1


def test_max_llm_calls_fails_the_run(tmp_path: Path) -> None:
    harness = run(execute(tmp_path, limits={"max_llm_calls": 2}))
    result = only_result(harness)
    assert result["outcome"] == "Failed" and result["error_code"] == "limit_exceeded"
    assert len(harness.model.calls) == 2
    assert harness.backend.events_of("StepFailed")[0]["step"] == "GENERATE_HYPOTHESES"


@pytest.mark.failure_injection
def test_llm_node_timeout_fails_with_model_unavailable(tmp_path: Path) -> None:
    class SlowModel(FakeModel):
        async def answer(self, schema, messages):
            if schema.__name__ == "TriageOutput":
                await asyncio.sleep(30)
            return await super().answer(schema, messages)

    async def scenario():
        harness = Harness(tmp_path, model=SlowModel())
        try:
            await harness.run(limits={"llm_node_timeout_seconds": 1})
        finally:
            await harness.close()
        return harness

    harness = run(scenario())
    result = only_result(harness)
    assert result["outcome"] == "Failed" and result["error_code"] == "model_unavailable"
    assert harness.backend.evidence_calls == []


def test_deadline_already_passed_fails_before_any_work(tmp_path: Path) -> None:
    now = datetime.now(UTC)
    harness = run(execute(tmp_path, deadline_utc=(now - timedelta(seconds=1)).isoformat()))
    result = only_result(harness)
    assert result["outcome"] == "Failed" and result["error_code"] == "deadline_exceeded"
    assert harness.model.calls == []


def test_deadline_passing_mid_run_fails_at_the_next_node_boundary(tmp_path: Path) -> None:
    offset = {"seconds": 0}
    base = datetime.now(UTC)

    def clock() -> datetime:
        return base + timedelta(seconds=offset["seconds"])

    class AdvancingModel(FakeModel):
        async def answer(self, schema, messages):
            result = await super().answer(schema, messages)
            if schema.__name__ == "TriageOutput":
                offset["seconds"] = 3600
            return result

    async def scenario():
        harness = Harness(tmp_path, model=AdvancingModel(), clock=clock)
        try:
            await harness.run(deadline_utc=(base + timedelta(minutes=10)).isoformat())
        finally:
            await harness.close()
        return harness

    harness = run(scenario())
    result = only_result(harness)
    assert result["error_code"] == "deadline_exceeded"
    assert harness.backend.evidence_calls == []
    assert result["triage"] is not None  # partial progress is reported


def test_cancellation_is_observed_at_the_next_node_boundary(tmp_path: Path) -> None:
    def configure(h: Harness) -> None:
        h.backend.cancel_on = lambda e: e["type"] == "StepStarted" and e["step"] == "TRIAGE"

    harness = run(execute(tmp_path, configure))
    backend = harness.backend
    assert ("StepCompleted", "TRIAGE") in backend.steps  # the running node finishes
    assert ("CancellationObserved", "COLLECT_EVIDENCE") in backend.steps
    assert ("StepStarted", "COLLECT_EVIDENCE") not in backend.steps
    assert backend.evidence_calls == []
    result = only_result(harness)
    assert result["outcome"] == "Cancelled"
    assert result["hypotheses"] == [] and result["proposal"] is None


def test_task_not_active_stops_the_run_without_a_result(tmp_path: Path) -> None:
    def configure(h: Harness) -> None:
        h.backend.inactive_on = lambda path, body: path.endswith("/events") and body.get("step") == "COLLECT_EVIDENCE"

    harness = run(execute(tmp_path, configure))
    assert harness.backend.results == []
    assert harness.backend.evidence_calls == []


@pytest.mark.failure_injection
def test_evidence_failures_are_tolerated_until_none_is_collected(tmp_path: Path) -> None:
    def partial(h: Harness) -> None:
        h.backend.evidence_status = lambda service, op: 500 if op == "Logs" else 200

    harness = run(execute(tmp_path, partial))
    assert only_result(harness)["outcome"] == "Succeeded"
    completed = [e for e in harness.backend.events_of("StepCompleted") if e["step"] == "COLLECT_EVIDENCE"][0]
    assert len(completed["payload"]["failed_operations"]) == 2

    def none(h: Harness) -> None:
        h.backend.evidence_status = lambda service, op: 500

    harness = run(execute(tmp_path / "b", none))
    result = only_result(harness)
    assert result["error_code"] == "evidence_unavailable"


@pytest.mark.failure_injection
def test_knowledge_search_failure_fails_the_run(tmp_path: Path) -> None:
    def configure(h: Harness) -> None:
        h.backend.rag_status = 503

    harness = run(execute(tmp_path, configure))
    assert only_result(harness)["error_code"] == "knowledge_unavailable"


def test_progress_events_are_best_effort_but_repeated_failure_stops_the_run(tmp_path: Path) -> None:
    flaky = {"count": 0}

    def one_failure(h: Harness) -> None:
        def status(event):
            flaky["count"] += 1
            return 503 if flaky["count"] <= 3 else 200  # first event fails all 3 attempts

        h.backend.event_status = status

    harness = run(execute(tmp_path, one_failure))
    assert only_result(harness)["outcome"] == "Succeeded"

    def always(h: Harness) -> None:
        h.backend.event_status = lambda event: 503

    harness = run(execute(tmp_path / "b", always))
    assert harness.backend.results == []  # stopped; the .NET watchdog re-dispatches


@pytest.mark.failure_injection
def test_result_is_retried_then_abandoned(tmp_path: Path) -> None:
    def transient(h: Harness) -> None:
        h.backend.result_statuses = [503, 503, 200]

    harness = run(execute(tmp_path, transient))
    assert only_result(harness)["outcome"] == "Succeeded"

    def hopeless(h: Harness) -> None:
        h.backend.result_statuses = [503] * 10

    harness = run(execute(tmp_path / "b", hopeless))
    assert harness.backend.results == []


# ----- invalid output, ADR 0024 --------------------------------------------------


def test_invalid_output_is_retried_once_with_the_validation_error(tmp_path: Path) -> None:
    def configure(h: Harness) -> None:
        good = h.model.script["TriageOutput"]
        h.model.script["TriageOutput"] = lambda i, m: {"category": 1} if i == 0 else good(i, m)

    harness = run(execute(tmp_path, configure))
    assert harness.model.count("TriageOutput") == 2
    retry_messages = [m for n, m in harness.model.calls if n == "TriageOutput"][1]
    assert "validation" in retry_messages[-1].content.lower()
    assert only_result(harness)["outcome"] == "Succeeded"


def test_invalid_output_twice_fails_the_node(tmp_path: Path) -> None:
    def configure(h: Harness) -> None:
        h.model.script["TriageOutput"] = lambda i, m: {"category": 1}

    harness = run(execute(tmp_path, configure))
    assert harness.model.count("TriageOutput") == 2
    result = only_result(harness)
    assert result["outcome"] == "Failed" and result["error_code"] == "invalid_model_output"
    assert ("StepFailed", "TRIAGE") in harness.backend.steps


def test_invented_ids_are_removed_and_unsupported_hypotheses_are_unverified(tmp_path: Path) -> None:
    real = evidence_id("payment-api", "DbPool")

    def configure(h: Harness) -> None:
        h.model.script["HypothesesOutput"] = lambda i, m: HypothesesOutput(
            hypotheses=[
                HypothesisItem(title="a", statement="a", confidence=0.9,
                               supporting_evidence_ids=[real, "invented-evidence"],
                               cited_chunk_ids=[CHUNK_ID, "ghost:1:1"]),
                HypothesisItem(title="b", statement="b", confidence=7,
                               supporting_evidence_ids=["only-invented"], cited_chunk_ids=["ghost:2:2"]),
            ],
            needs_more_evidence=False,
            additional_services=[],
        )

    harness = run(execute(tmp_path, configure))
    result = only_result(harness)
    first, second = result["hypotheses"]
    assert first["supporting_evidence_ids"] == [real] and first["cited_chunk_ids"] == [CHUNK_ID]
    assert second["supporting_evidence_ids"] == []  # .NET stores this as Unverified
    assert second["cited_chunk_ids"] == []
    assert second["confidence"] == 1.0
    rejected = harness.backend.events_of("OutputRejected")[0]["payload"]
    assert set(rejected["removed_evidence_ids"]) == {"invented-evidence", "only-invented"}
    assert set(rejected["removed_chunk_ids"]) == {"ghost:1:1", "ghost:2:2"}
    assert "invented" not in json.dumps(result)


@pytest.mark.parametrize(
    "output",
    [
        RemediationOutput(action_type="DeleteDatabase", target_service="payment-api",
                          parameters=ActionParameters(to_version=None, replicas=None),
                          rationale="x", addresses_hypothesis_rank=1),
        RemediationOutput(action_type="RestartService", target_service="made-up-api",
                          parameters=ActionParameters(to_version=None, replicas=None),
                          rationale="x", addresses_hypothesis_rank=1),
        RemediationOutput(action_type="RollbackDeployment", target_service="payment-api",
                          parameters=ActionParameters(to_version=None, replicas=None),
                          rationale="x", addresses_hypothesis_rank=1),
        RemediationOutput(action_type="ScaleDeployment", target_service="payment-api",
                          parameters=ActionParameters(to_version=None, replicas=500),
                          rationale="x", addresses_hypothesis_rank=1),
    ],
)
def test_unacceptable_proposals_are_rejected_but_the_run_still_succeeds(tmp_path: Path, output) -> None:
    def configure(h: Harness) -> None:
        h.model.script["RemediationOutput"] = lambda i, m: output

    harness = run(execute(tmp_path, configure))
    result = only_result(harness)
    assert result["outcome"] == "Succeeded"
    assert result["proposal"] is None
    assert harness.backend.events_of("OutputRejected")[0]["step"] == "PROPOSE_REMEDIATION"


def test_proposal_for_unknown_hypothesis_rank_is_invalid_output(tmp_path: Path) -> None:
    def configure(h: Harness) -> None:
        h.model.script["RemediationOutput"] = lambda i, m: RemediationOutput(
            action_type="RestartService", target_service="payment-api",
            parameters=ActionParameters(to_version=None, replicas=None),
            rationale="x", addresses_hypothesis_rank=9)

    harness = run(execute(tmp_path, configure))
    assert harness.model.count("RemediationOutput") == 2
    assert only_result(harness)["error_code"] == "invalid_model_output"


# ----- model fallback inside the graph ----------------------------------------------


def _transient() -> httpx.ConnectError:
    return httpx.ConnectError("down", request=httpx.Request("POST", "https://openrouter.test"))


@pytest.mark.failure_injection
def test_fallback_answers_are_recorded_in_events_and_model_usage(tmp_path: Path) -> None:
    primary, fallback = FakeModel(), FakeModel()
    primary.script["TriageOutput"] = lambda i, m: _transient()

    async def scenario():
        harness = Harness(tmp_path, model=chat(primary, fallback))
        # the fallback fake answers with the default script
        try:
            await harness.run()
        finally:
            await harness.close()
        return harness

    harness = run(scenario())
    result = only_result(harness)
    assert result["outcome"] == "Succeeded"
    assert result["model_usage"][0] == {"step": "TRIAGE", "provider": "gemini", "model": "fallback-model", "fallback": True}
    assert result["model_usage"][1]["provider"] == "openrouter"
    event = harness.backend.events_of("ModelFallback")[0]
    assert event["step"] == "TRIAGE"
    assert event["payload"]["provider"] == "gemini" and event["payload"]["model"] == "fallback-model"
    completed = [e for e in harness.backend.events_of("StepCompleted") if e["step"] == "TRIAGE"][0]
    assert completed["payload"]["provider"] == "gemini"


@pytest.mark.failure_injection
def test_both_models_failing_is_model_unavailable(tmp_path: Path) -> None:
    primary, fallback = FakeModel(), FakeModel()
    primary.script["TriageOutput"] = lambda i, m: _transient()
    fallback.script["TriageOutput"] = lambda i, m: RuntimeError("503 UNAVAILABLE high demand")

    async def scenario():
        harness = Harness(tmp_path, model=chat(primary, fallback))
        try:
            await harness.run()
        finally:
            await harness.close()
        return harness

    harness = run(scenario())
    result = only_result(harness)
    assert result["outcome"] == "Failed" and result["error_code"] == "model_unavailable"
    assert "high demand" not in json.dumps(harness.backend.events)  # provider text is not forwarded


# ----- checkpoint, resume, idempotent re-dispatch ---------------------------------------


@pytest.mark.failure_injection
def test_resume_after_restart_continues_from_the_last_completed_node(tmp_path: Path) -> None:
    async def scenario():
        backend = FakeBackend()
        first = Harness(tmp_path, backend=backend)
        first.model.blocked = asyncio.Event()  # the process "dies" while generating hypotheses
        state = await first.runner.start(make_request(), context())
        assert state == "accepted"
        for _ in range(200):
            if first.model.count("HypothesesOutput"):
                break
            await asyncio.sleep(0.05)
        assert first.model.count("HypothesesOutput") == 1
        await first.close()  # shutdown: no result is posted
        assert backend.results == []
        evidence_calls = len(backend.evidence_calls)
        assert evidence_calls == 12

        second = Harness(tmp_path, backend=backend)  # new runner/graph on the same SQLite file
        state = await second.run(next_sequence=len(backend.events) + 5)
        await second.close()
        return backend, first, second, state

    backend, first, second, state = run(scenario())
    assert state == "accepted"
    assert len(backend.evidence_calls) == 12  # finished nodes are not redone
    assert second.model.count("TriageOutput") == 0
    assert second.model.count("KnowledgeQueriesOutput") == 0
    assert second.model.count("HypothesesOutput") == 1
    started = [e["step"] for e in backend.events_of("StepStarted")]
    assert started == STEPS[:4] + ["GENERATE_HYPOTHESES", "PROPOSE_REMEDIATION"]
    assert backend.results[0]["outcome"] == "Succeeded"
    assert backend.results[0]["proposal"] is not None


def test_running_task_is_reported_running_and_not_started_twice(tmp_path: Path) -> None:
    async def scenario():
        harness = Harness(tmp_path)
        harness.model.blocked = asyncio.Event()
        ctx = context()
        first = await harness.runner.start(make_request(), ctx)
        second = await harness.runner.start(make_request(), ctx)
        harness.model.blocked.set()
        await harness.runner.wait_idle()
        await harness.close()
        return first, second, harness

    first, second, harness = run(scenario())
    assert (first, second) == ("accepted", "running")
    assert harness.model.count("TriageOutput") == 1
    assert len(harness.backend.results) == 1


@pytest.mark.failure_injection
def test_undelivered_result_keeps_the_checkpoint_and_is_reposted(tmp_path: Path) -> None:
    async def scenario():
        backend = FakeBackend()
        backend.result_statuses = [503] * 5  # unreachable for the whole first retry budget
        first = Harness(tmp_path, backend=backend)
        await first.run()
        await first.close()
        assert backend.results == []
        events_before = len(backend.events)
        evidence_before = len(backend.evidence_calls)
        second = Harness(tmp_path, backend=backend)
        state = await second.run()
        await second.close()
        return backend, second, state, events_before, evidence_before

    backend, second, state, events_before, evidence_before = run(scenario())
    assert state == "completed"
    assert len(backend.results) == 1 and backend.results[0]["outcome"] == "Succeeded"
    assert len(backend.events) == events_before and len(backend.evidence_calls) == evidence_before
    assert second.model.calls == []


def test_acknowledged_result_deletes_the_checkpoint_and_leaves_a_tombstone(tmp_path: Path) -> None:
    import sqlite3

    async def scenario():
        backend = FakeBackend()
        first = Harness(tmp_path, backend=backend)
        await first.run()
        await first.close()
        second = Harness(tmp_path, backend=backend)
        state = await second.run()
        await second.close()
        return backend, second, state

    backend, second, state = run(scenario())
    assert state == "completed"
    assert len(backend.results) == 1  # nothing re-run, nothing re-posted
    assert second.model.calls == [] and len(backend.evidence_calls) == 12
    with sqlite3.connect(tmp_path / "checkpoints.sqlite") as db:
        assert db.execute("select count(*) from checkpoints").fetchone()[0] == 0
        assert db.execute("select count(*) from writes").fetchone()[0] == 0
        assert db.execute("select tenant_id from completed_tasks").fetchone()[0] == TENANT


def test_a_checkpoint_of_another_tenant_is_refused(tmp_path: Path) -> None:
    from opspilot_agent.investigation.clients import RequestContext
    from opspilot_agent.investigation.runner import TenantMismatch

    async def scenario():
        harness = Harness(tmp_path)
        await harness.run()
        other = RequestContext("99999999-9999-9999-9999-999999999999", "c", "00-" + "a" * 32 + "-" + "b" * 16 + "-01")
        try:
            await harness.runner.start(make_request(), other)
        finally:
            await harness.close()

    with pytest.raises(TenantMismatch):
        run(scenario())


def test_failed_run_acknowledged_is_also_retired(tmp_path: Path) -> None:
    import sqlite3

    harness = run(execute(tmp_path, limits={"recursion_limit": 3}))
    assert only_result(harness)["outcome"] == "Failed"
    with sqlite3.connect(tmp_path / "checkpoints.sqlite") as db:
        assert db.execute("select count(*) from checkpoints").fetchone()[0] == 0


@pytest.mark.failure_injection
def test_409_other_than_task_not_active_is_retried(tmp_path: Path) -> None:
    def configure(h: Harness) -> None:
        h.backend.result_statuses = [409, 409, 200]
        flaky = {"n": 0}

        def event_status(event):
            flaky["n"] += 1
            return 409 if flaky["n"] == 1 else 200

        h.backend.event_status = event_status

    harness = run(execute(tmp_path, configure))
    assert only_result(harness)["outcome"] == "Succeeded"
    assert harness.backend.events_of("StepStarted")  # the run was not stopped by the 409s


def test_newer_attempt_replaces_the_stale_in_process_run(tmp_path: Path) -> None:
    async def scenario():
        harness = Harness(tmp_path)
        harness.model.blocked = asyncio.Event()
        first = await harness.runner.start(make_request(attempt=1), context())
        for _ in range(200):
            if harness.model.count("HypothesesOutput"):
                break
            await asyncio.sleep(0.05)
        same = await harness.runner.start(make_request(attempt=1), context())
        newer = await harness.runner.start(make_request(attempt=2, next_sequence=50), context())
        for _ in range(200):
            if harness.model.count("HypothesesOutput") == 2:
                break
            await asyncio.sleep(0.05)
        harness.model.blocked.set()
        await harness.runner.wait_idle()
        await harness.close()
        return harness, first, same, newer

    harness, first, same, newer = run(scenario())
    assert (first, same, newer) == ("accepted", "running", "accepted")
    assert harness.model.count("TriageOutput") == 1  # resumed, not restarted
    assert len(harness.backend.evidence_calls) == 12
    assert len(harness.backend.results) == 1
    assert min(e["sequence"] for e in harness.backend.events if e["sequence"] >= 50) == 50


def test_each_rag_query_emits_an_event(tmp_path: Path) -> None:
    def configure(h: Harness) -> None:
        from opspilot_agent.investigation.models import KnowledgeQueriesOutput

        h.model.script["KnowledgeQueriesOutput"] = lambda i, m: KnowledgeQueriesOutput(queries=["a", "b", "c", "d"])

    harness = run(execute(tmp_path, configure))
    events = harness.backend.events_of("KnowledgeRetrieved")
    per_query = [e["payload"] for e in events if "query_index" in e["payload"]]
    assert [p["query_index"] for p in per_query] == [1, 2, 3]  # capped at 3 queries
    assert all("result_count" in p for p in per_query)
    assert all(set(p) == {"query_index", "queries_total", "result_count"} for p in per_query)  # no query text
    assert events[-1]["payload"]["summary"] is True


def test_worst_case_silence_between_events_stays_under_the_watchdog_limit() -> None:
    import math

    from opspilot_agent.investigation import graph

    llm_node = 60  # LLM_NODE_TIMEOUT_SECONDS default, covers retry and fallback
    # StepStarted -> LLM node -> first RAG query result event
    assert llm_node + graph.RAG_QUERY_BUDGET_SECONDS < 90
    # RETRIEVE: between per-query events only one RAG query (<= budget)
    assert graph.RAG_QUERY_BUDGET_SECONDS < 90
    # COLLECT_EVIDENCE: events follow the gather; each call is capped at timeout + 1 s
    calls = 4 * 6
    waves = math.ceil(calls / graph.EVIDENCE_CONCURRENCY)
    assert waves * (10 + 1) < 90


def test_rejected_proposal_is_signalled_with_a_fixed_reason(tmp_path: Path) -> None:
    def configure(h: Harness) -> None:
        h.model.script["RemediationOutput"] = lambda i, m: RemediationOutput(
            action_type="DeleteDatabase", target_service="payment-api",
            parameters=ActionParameters(to_version=None, replicas=None),
            rationale="x", addresses_hypothesis_rank=1)

    result = only_result(run(execute(tmp_path, configure)))
    assert result["proposal"] is None and result["proposal_rejected"] is True
    assert result["proposal_rejection_reason"] == "The proposed action type is not on the allowlist."
    assert "DeleteDatabase" not in result["proposal_rejection_reason"]

    ok = only_result(run(execute(tmp_path / "ok")))
    assert ok["proposal_rejected"] is False and ok["proposal_rejection_reason"] is None
