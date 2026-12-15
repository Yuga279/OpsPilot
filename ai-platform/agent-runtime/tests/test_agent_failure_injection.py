"""Failure-injection tests (ADR 0015): provider faults come from the real client stack.

OpenRouter faults are injected below the SDK by the FAULT_INJECTION transport, so
the real SDK and langchain code raise the errors they would raise in an outage.
Gemini is replaced by a stand-in (no network, no keys).
"""

import asyncio
from pathlib import Path
from unittest.mock import patch

import pytest
from investigation_support import FakeBackend, Harness, make_request, make_settings
from openrouter.errors import OpenRouterError
from prometheus_client import generate_latest
from pydantic import BaseModel

from opspilot_agent.fake_model import FakeChatModel
from opspilot_agent.metrics import AgentMetrics
from opspilot_agent.model_provider import CURRENT_STEP, attach_observer, create_chat_model

pytestmark = pytest.mark.failure_injection


class Answer(BaseModel):
    answer: str


class GeminiStandIn:
    """Stands in for ChatGoogleGenerativeAI; counts calls and answers with a fixed value."""

    def __init__(self) -> None:
        self.calls = 0

    def with_structured_output(self, schema, **_):
        outer = self

        class Structured:
            async def ainvoke(self, messages, config=None, **__):
                outer.calls += 1
                return schema(answer="from gemini")

        return Structured()


def build_model(tmp_path: Path, spec: str, gemini, metrics: AgentMetrics):
    settings = make_settings(tmp_path, environment="test", fault_injection=spec)
    with patch("opspilot_agent.model_provider.ChatGoogleGenerativeAI", return_value=gemini):
        model = create_chat_model(settings)
    attach_observer(model, metrics)
    return model


def metrics_text(metrics: AgentMetrics) -> str:
    return generate_latest(metrics.registry).decode()


@pytest.mark.parametrize(
    ("fault", "reason"),
    [
        ("timeout", "timeout"),
        ("status_429", "rate_limited"),
        ("status_500", "unavailable"),
        ("status_503", "unavailable"),
        ("connect_error", "unavailable"),
    ],
)
def test_transient_openrouter_faults_use_the_gemini_fallback(tmp_path: Path, fault: str, reason: str) -> None:
    metrics, gemini = AgentMetrics(), GeminiStandIn()
    model = build_model(tmp_path, f"openrouter={fault}:1", gemini, metrics)
    structured = model.with_structured_output(Answer, method="function_calling")

    async def call():
        CURRENT_STEP.set("TRIAGE")
        return await structured.ainvoke_tracked("hello")

    result, usage = asyncio.run(call())

    assert result.answer == "from gemini" and gemini.calls == 1
    assert usage.fallback and usage.provider == "gemini" and usage.primary_error is not None
    text = metrics_text(metrics)
    assert f'opspilot_llm_fallback_total{{reason="{reason}",step="TRIAGE"}} 1.0' in text
    assert 'opspilot_llm_request_duration_seconds_count{model="primary-model",outcome="' + reason in text
    assert 'provider="gemini"' in text and 'outcome="succeeded"' in text


def test_a_rejected_openrouter_key_is_not_hidden_by_the_fallback(tmp_path: Path) -> None:
    metrics, gemini = AgentMetrics(), GeminiStandIn()
    model = build_model(tmp_path, "openrouter=status_401:1", gemini, metrics)
    structured = model.with_structured_output(Answer, method="function_calling")

    with pytest.raises(OpenRouterError) as raised:
        asyncio.run(structured.ainvoke_tracked("hello"))

    assert raised.value.status_code == 401
    assert gemini.calls == 0
    text = metrics_text(metrics)
    assert 'outcome="rejected"' in text
    assert "opspilot_llm_fallback_total{" not in text


def test_faults_are_consumed_once_each(tmp_path: Path) -> None:
    settings = make_settings(tmp_path, environment="test", fault_injection="openrouter=status_503:2;gemini=timeout:1")
    plan = settings.fault_plan
    assert [plan.take("openrouter") is not None for _ in range(3)] == [True, True, False]
    assert plan.take("gemini") is not None and plan.take("gemini") is None


def test_an_investigation_completes_on_the_fallback_when_openrouter_is_down(tmp_path: Path) -> None:
    metrics = AgentMetrics()
    # "*" keeps OpenRouter failing for every call, so nothing reaches the network.
    model = build_model(tmp_path, "openrouter=status_503:*", FakeChatModel(), metrics)

    async def scenario():
        harness = Harness(tmp_path, model=model, metrics=metrics, environment="test")
        try:
            await harness.run()
        finally:
            await harness.close()
        return harness

    harness = asyncio.run(scenario())

    result = harness.backend.results[0]
    assert result["outcome"] == "Succeeded"
    assert result["model_usage"] and all(item["fallback"] and item["provider"] == "gemini" for item in result["model_usage"])
    fallbacks = harness.backend.events_of("ModelFallback")
    assert len(fallbacks) == 4 and fallbacks[0]["payload"]["reason"] == "ServiceUnavailableResponseError"
    text = metrics_text(metrics)
    assert 'opspilot_llm_fallback_total{reason="unavailable",step="TRIAGE"} 1.0' in text
    assert 'opspilot_llm_fallback_total{reason="unavailable",step="PROPOSE_REMEDIATION"} 1.0' in text


def test_an_investigation_fails_visibly_when_openrouter_rejects_the_key(tmp_path: Path) -> None:
    metrics, gemini = AgentMetrics(), GeminiStandIn()
    model = build_model(tmp_path, "openrouter=status_401:*", gemini, metrics)

    async def scenario():
        harness = Harness(tmp_path, model=model, metrics=metrics, environment="test")
        try:
            await harness.run()
        finally:
            await harness.close()
        return harness

    harness = asyncio.run(scenario())

    result = harness.backend.results[0]
    assert result["outcome"] == "Failed" and result["error_code"] == "model_unavailable"
    assert harness.backend.events_of("ModelFallback") == [] and gemini.calls == 0
    assert 'opspilot_agent_investigation_duration_seconds_count{outcome="failed"} 1.0' in metrics_text(metrics)


def test_rag_being_down_fails_the_knowledge_step_visibly(tmp_path: Path) -> None:
    metrics = AgentMetrics()
    backend = FakeBackend()
    backend.rag_status = 503

    async def scenario():
        harness = Harness(tmp_path, backend=backend, metrics=metrics)
        try:
            await harness.run()
        finally:
            await harness.close()
        return harness

    asyncio.run(scenario())

    result = backend.results[0]
    assert result["outcome"] == "Failed" and result["error_code"] == "knowledge_unavailable"
    failed = [e for e in backend.events_of("StepFailed") if e["step"] == "RETRIEVE_KNOWLEDGE"]
    assert failed and failed[0]["payload"]["error_code"] == "knowledge_unavailable"
    assert 'opspilot_agent_tool_invocations_total{outcome="unavailable",tool="knowledge_search"}' in metrics_text(metrics)


def test_a_killed_agent_resumes_from_its_checkpoint_as_a_later_attempt(tmp_path: Path) -> None:
    async def scenario():
        backend = FakeBackend()
        first = Harness(tmp_path, backend=backend)
        first.model.blocked = asyncio.Event()  # the process is killed while generating hypotheses
        await first.runner.start(make_request(), _context())
        for _ in range(200):
            if first.model.count("HypothesesOutput"):
                break
            await asyncio.sleep(0.05)
        await first.close()  # no result is posted; the checkpoint stays
        assert backend.results == []

        second = Harness(tmp_path, backend=backend)  # a new process on the same checkpoint file
        state = await second.run(attempt=2, next_sequence=len(backend.events) + 5)
        await second.close()
        return backend, second, state

    backend, second, state = asyncio.run(scenario())

    assert state == "accepted"
    assert second.model.count("TriageOutput") == 0  # TRIAGE is not repeated
    assert [e["step"] for e in backend.events_of("StepStarted")].count("TRIAGE") == 1
    assert backend.results[0]["outcome"] == "Succeeded"


def _context():
    from investigation_support import context

    return context()
