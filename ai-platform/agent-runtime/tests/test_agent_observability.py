"""Metrics, structured logging with redaction, the environment guard and tracing."""

import asyncio
import json
import logging
from pathlib import Path
from typing import Any

import pytest
from fastapi.testclient import TestClient
from opentelemetry.logs import SeverityNumber
from opentelemetry.sdk.logs import LoggerProvider
from opentelemetry.sdk.logs.export import InMemoryLogRecordExporter, SimpleLogRecordProcessor
from opentelemetry.sdk.trace import TracerProvider
from investigation_support import FakeBackend, FakeModel, chat, make_settings
from langchain_core.language_models.chat_models import BaseChatModel
from langchain_core.messages import AIMessage
from langchain_core.outputs import ChatGeneration, ChatResult
from langchain_core.runnables import RunnableLambda
from prometheus_client import generate_latest
from pydantic import BaseModel, SecretStr, ValidationError
from test_investigation_api import body, headers, wait_for

from opspilot_agent.investigation import graph as graph_module
from opspilot_agent.main import create_app
from opspilot_agent.observability import OtlpLogHandler, configure_logging, correlation_id_var
from opspilot_agent.metrics import AgentMetrics
from opspilot_agent.model_provider import CURRENT_STEP, _FallbackRunnable, attach_observer
from opspilot_agent.settings import Settings

SECRETS = {
    "openrouter_api_key": "sk-or-LEAKCHECK-openrouter-0001",
    "gemini_api_key": "gem-LEAKCHECK-gemini-0002",
    "agent_runtime_to_rag_token": "rag-LEAKCHECK-token-0003",
    "dotnet_worker_to_agent_token": "worker-LEAKCHECK-token-0004",
    "agent_runtime_to_api_token": "api-LEAKCHECK-token-0005",
}


def scrape(client: TestClient) -> str:
    response = client.get("/metrics")
    assert response.status_code == 200
    return response.text


def build(tmp_path: Path, backend: FakeBackend | None = None, model: Any = None, **settings: Any):
    backend = backend or FakeBackend()
    model = model or FakeModel()
    configuration = make_settings(tmp_path, **settings)
    from investigation_support import NO_DELAYS

    app = create_app(
        lambda: configuration,
        model_factory=lambda _: chat(model),
        outbound_transport=backend.transport,
        retry_delays=NO_DELAYS,
    )
    return app, backend, model


# ----- environment guard -----------------------------------------------------------------


def test_fault_injection_and_the_fake_model_refuse_to_start_in_production() -> None:
    with pytest.raises(ValidationError, match="FAULT_INJECTION"):
        Settings(_env_file=None, environment="production", fault_injection="openrouter=timeout:1")
    with pytest.raises(ValidationError, match="MODEL_PROVIDER=fake"):
        Settings(_env_file=None, model_provider="fake")  # the environment defaults to production
    for environment in ("development", "test"):
        settings = Settings(
            _env_file=None, environment=environment, fault_injection="gemini=status_503:1", model_provider="fake"
        )
        assert settings.fault_plan.has("gemini")


def test_environment_and_faults_are_read_from_the_environment(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("FAULT_INJECTION", "openrouter=timeout:1")
    monkeypatch.setenv("ENVIRONMENT", "production")
    with pytest.raises(ValidationError):
        Settings(_env_file=None)
    monkeypatch.setenv("ENVIRONMENT", "test")
    assert Settings(_env_file=None).environment == "test"


@pytest.mark.parametrize("spec", ["openrouter", "openrouter=bogus:1", "nobody=timeout:1", "openrouter=status_200:1"])
def test_a_malformed_fault_plan_is_refused(spec: str) -> None:
    with pytest.raises(ValidationError):
        Settings(_env_file=None, environment="test", fault_injection=spec)


# ----- metrics ---------------------------------------------------------------------------


def test_metrics_endpoint_follows_the_environment_and_the_explicit_switch(tmp_path: Path) -> None:
    def status(**settings: Any) -> int:
        app, _, _ = build(tmp_path, **settings)
        with TestClient(app) as client:
            return client.get("/metrics").status_code  # anonymous: no credentials sent

    assert status() == 404  # production by default
    assert status(environment="test") == 200
    assert status(environment="development") == 200
    assert status(environment="production", metrics_enabled=True) == 200
    assert status(environment="test", metrics_enabled=False) == 404


def test_every_documented_agent_metric_appears_after_a_run(tmp_path: Path) -> None:
    app, backend, _ = build(tmp_path, environment="test")
    with TestClient(app) as client:
        assert client.post("/v1/investigations", json=body(), headers=headers()).status_code == 202
        wait_for(lambda: backend.results)
        client.portal.call(app.state.runner.wait_idle)
        assert client.post("/v1/investigations", json=body(), headers={}).status_code == 401
        assert client.get("/v1/nothing-here-0123", headers=headers()).status_code == 404
        text = scrape(client)

    assert backend.results[0]["outcome"] == "Succeeded"
    assert (
        'http_server_request_duration_seconds_count{http_request_method="POST",'
        'http_response_status_code="202",http_route="/v1/investigations"} 1.0'
    ) in text
    assert 'http_response_status_code="401",http_route="/v1/investigations"' in text  # auth failures too
    assert 'http_route="unmatched"' in text and "nothing-here-0123" not in text  # never the raw path
    assert 'http_route="/metrics"' not in text
    assert 'opspilot_agent_investigation_duration_seconds_count{outcome="succeeded"} 1.0' in text
    for step in ("TRIAGE", "RETRIEVE_KNOWLEDGE", "GENERATE_HYPOTHESES", "PROPOSE_REMEDIATION"):
        assert (
            f'opspilot_llm_request_duration_seconds_count{{model="primary-model",outcome="succeeded",'
            f'provider="openrouter",step="{step}"}} 1.0'
        ) in text
    assert 'opspilot_agent_tool_invocations_total{outcome="succeeded",tool="evidence"} 12.0' in text
    assert 'opspilot_agent_tool_invocations_total{outcome="succeeded",tool="knowledge_search"} 1.0' in text
    assert "# TYPE opspilot_llm_fallback_total counter" in text  # declared, nothing fell back
    assert "opspilot_llm_tokens_total{" not in text  # the fake reports no usage, so nothing is recorded
    for tenant_or_task in ("11111111-1111", "22222222-2222"):
        assert tenant_or_task not in text  # no task or tenant IDs in labels


class _UsageChatModel(BaseChatModel):
    """A real LangChain chat model that reports token usage, without any network."""

    @property
    def _llm_type(self) -> str:
        return "usage-test"

    def _generate(self, messages, stop=None, run_manager=None, **kwargs) -> ChatResult:
        message = AIMessage(content="ok", usage_metadata={"input_tokens": 11, "output_tokens": 7, "total_tokens": 18})
        return ChatResult(generations=[ChatGeneration(message=message)])

    def with_structured_output(self, schema, **_):
        return self | RunnableLambda(lambda _message: schema(answer="ok"))


def test_token_usage_is_counted_when_the_provider_reports_it(tmp_path: Path) -> None:
    class Answer(BaseModel):
        answer: str

    metrics = AgentMetrics()
    model = _FallbackRunnable(_UsageChatModel(), None, "usage-model", None)
    attach_observer(model, metrics)

    async def call():
        CURRENT_STEP.set("TRIAGE")
        return await model.with_structured_output(Answer).ainvoke_tracked("hello")

    asyncio.run(call())

    text = generate_latest(metrics.registry).decode()
    assert 'opspilot_llm_tokens_total{kind="input",model="usage-model",provider="openrouter"} 11.0' in text
    assert 'opspilot_llm_tokens_total{kind="output",model="usage-model",provider="openrouter"} 7.0' in text


# ----- logging ---------------------------------------------------------------------------


def test_known_test_secrets_never_appear_in_logs(
    tmp_path: Path, caplog: pytest.LogCaptureFixture, capsys: pytest.CaptureFixture[str], monkeypatch: pytest.MonkeyPatch
) -> None:
    secret_settings = {name: SecretStr(value) for name, value in SECRETS.items()}
    api_token, worker_token = SECRETS["agent_runtime_to_api_token"], SECRETS["dotnet_worker_to_agent_token"]

    def leaky(*_: Any, **__: Any) -> Any:
        raise RuntimeError(f"upstream rejected key {SECRETS['openrouter_api_key']} (Authorization: Bearer {api_token})")

    monkeypatch.setattr(graph_module, "sanitize_hypotheses", leaky)  # fails a node with secrets in the text
    model = FakeModel()
    backend = FakeBackend()
    app, _, _ = build(tmp_path, backend=backend, model=model, environment="test", **secret_settings)

    with caplog.at_level(logging.INFO), TestClient(app) as client:
        # authentication failures: wrong, missing and malformed credentials
        client.post("/v1/investigations", json=body(), headers=headers(Authorization=f"Bearer {api_token}"))
        client.post("/v1/investigations", json=body(), headers=headers(Authorization="Basic abc"))
        client.get("/internal/resource", headers={"X-Service-Name": "dotnet-worker", "Authorization": "Bearer nope-123"})
        # a run whose model step fails with secrets in the exception text
        accepted = client.post(
            "/v1/investigations",
            json=body(),
            headers=headers(Authorization=f"Bearer {worker_token}", **{"X-Correlation-Id": "corr-log-1"}),
        )
        assert accepted.status_code == 202
        wait_for(lambda: backend.results)
        client.portal.call(app.state.runner.wait_idle)
        # failing provider calls through the logged error path
        logging.getLogger("opspilot_agent.test").error(
            "provider call failed", exc_info=RuntimeError(f"HTTP 401 for key={SECRETS['gemini_api_key']}")
        )
        logging.getLogger("opspilot_agent.test").warning(
            "headers were %s", {"Authorization": f"Bearer {SECRETS['agent_runtime_to_rag_token']}"}
        )

    stdout = capsys.readouterr().out
    everything = "\n".join(
        [stdout, caplog.text]
        + [record.getMessage() + (record.exc_text or "") for record in caplog.records]
    )
    for name, value in SECRETS.items():
        assert value not in everything, f"{name} leaked into the logs"
    assert "Bearer nope-123" not in everything
    assert "[REDACTED]" in stdout  # the redaction was exercised, not just absent

    lines = [json.loads(line) for line in stdout.splitlines() if line.startswith("{")]
    assert lines and all({"ts", "level", "logger", "message"} <= set(line) for line in lines)
    delivered = [line for line in lines if "delivered" in line["message"]]
    assert delivered and delivered[0]["correlation_id"] == "corr-log-1" and len(delivered[0]["trace_id"]) == 32
    assert any("exception" in line and "[REDACTED]" in line["exception"] for line in lines)


# ----- tracing ---------------------------------------------------------------------------


def test_outbound_calls_continue_the_inbound_trace_as_a_child(tmp_path: Path) -> None:
    app, backend, _ = build(tmp_path, environment="test")
    inbound_trace, inbound_parent = "a" * 32, "b" * 16
    with TestClient(app) as client:
        response = client.post(
            "/v1/investigations",
            json=body(),
            headers=headers(traceparent=f"00-{inbound_trace}-{inbound_parent}-01"),
        )
        assert response.status_code == 202
        wait_for(lambda: backend.results)
        client.portal.call(app.state.runner.wait_idle)

    outbound = [h["traceparent"] for path, h in backend.request_headers]
    assert len(outbound) > 10  # events, evidence, a RAG search and the result
    for value in outbound:
        version, trace_id, parent_id, flags = value.split("-")
        assert trace_id == inbound_trace
        assert parent_id != inbound_parent and len(parent_id) == 16


def test_log_records_reach_the_otlp_logger_redacted_and_linked_to_the_trace() -> None:
    """ADR 0034: what goes to Loki is the redacted text, with the trace ID, and never the exporter's own logs."""
    secret = "otlp-LEAKCHECK-secret-0042"
    exporter = InMemoryLogRecordExporter()
    provider = LoggerProvider()
    provider.add_log_record_processor(SimpleLogRecordProcessor(exporter))
    handler = OtlpLogHandler(provider.get_logger("test"))
    configure_logging([secret])
    logger = logging.getLogger("opspilot_agent.otlp_test")
    logger.addHandler(handler)
    token = correlation_id_var.set("corr-otlp-1")
    try:
        with TracerProvider().get_tracer("test").start_as_current_span("work") as span:
            trace_id = span.get_span_context().trace_id
            logger.warning("key %s was rejected", secret)
            try:
                raise RuntimeError(f"HTTP 401 for key={secret}")
            except RuntimeError:
                logger.exception("provider call failed")
        logging.getLogger("opentelemetry.exporter.otlp").addHandler(handler)
        logging.getLogger("opentelemetry.exporter.otlp").error("export failed")
    finally:
        correlation_id_var.reset(token)
        logger.removeHandler(handler)
        logging.getLogger("opentelemetry.exporter.otlp").removeHandler(handler)

    records = [finished.log_record for finished in exporter.get_finished_logs()]
    assert len(records) == 2  # the exporter's own record is dropped
    warning, failure = records
    assert warning.body == "key [REDACTED] was rejected"
    assert warning.severity_number == SeverityNumber.WARN and warning.severity_text == "WARNING"
    assert warning.attributes["logger"] == "opspilot_agent.otlp_test"
    assert warning.attributes["correlation_id"] == "corr-otlp-1"
    assert warning.trace_id == trace_id and failure.trace_id == trace_id
    assert failure.severity_number == SeverityNumber.ERROR
    assert failure.attributes["exception.type"] == "RuntimeError"
    assert "[REDACTED]" in failure.attributes["exception.stacktrace"]
    assert all(secret not in str(record.body) + str(dict(record.attributes)) for record in records)
