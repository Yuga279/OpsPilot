"""Metrics, structured logging with redaction, the environment guard and the fake providers."""

import json
import logging

import pytest
from fastapi.testclient import TestClient
from opentelemetry.logs import SeverityNumber
from opentelemetry.sdk.logs import LoggerProvider
from opentelemetry.sdk.logs.export import InMemoryLogRecordExporter, SimpleLogRecordProcessor
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.instrumentation.httpx import HTTPXClientInstrumentor
from pydantic import SecretStr, ValidationError
from test_v1_api import RUNBOOK, TOKENS, Harness, make_settings

from opspilot_rag.main import create_app
from opspilot_rag.observability import OtlpLogHandler, configure_logging, correlation_id_var
from opspilot_rag.settings import Settings

SECRETS = {
    "gemini_api_key": "gem-LEAKCHECK-gemini-0001",
    "openrouter_api_key": "sk-or-LEAKCHECK-openrouter-0002",
    "pinecone_api_key": "pc-LEAKCHECK-pinecone-0003",
    "agent_runtime_to_rag_token": "agent-LEAKCHECK-token-0004",
    "dotnet_worker_to_rag_token": "worker-LEAKCHECK-token-0005",
    "dotnet_api_to_rag_token": "api-LEAKCHECK-token-0006",
}


# ----- environment guard -----------------------------------------------------------------


def test_fault_injection_and_the_fake_providers_refuse_to_start_in_production() -> None:
    with pytest.raises(ValidationError, match="FAULT_INJECTION"):
        Settings(_env_file=None, environment="production", fault_injection="pinecone=unavailable:1")
    with pytest.raises(ValidationError, match="EMBEDDING_PROVIDER=fake"):
        Settings(_env_file=None, embedding_provider="fake")  # the environment defaults to production
    with pytest.raises(ValidationError, match="VECTOR_STORE=memory"):
        Settings(_env_file=None, vector_store="memory")
    for environment in ("development", "test"):
        settings = Settings(
            _env_file=None,
            environment=environment,
            embedding_provider="fake",
            vector_store="memory",
            fault_injection="embedding=status_429:1",
        )
        assert settings.active_embedding_identity == "fake/hashing/768/v1"


def test_environment_is_read_from_the_environment_variable(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("FAULT_INJECTION", "pinecone=unavailable:3")
    monkeypatch.setenv("ENVIRONMENT", "production")
    with pytest.raises(ValidationError):
        Settings(_env_file=None)
    monkeypatch.setenv("ENVIRONMENT", "development")
    assert Settings(_env_file=None).fault_plan.has("pinecone")


@pytest.mark.parametrize("spec", ["pinecone", "pinecone=bogus:1", "openrouter=timeout:1", "pinecone=status_200:1"])
def test_a_malformed_fault_plan_is_refused(spec: str) -> None:
    with pytest.raises(ValidationError):
        Settings(_env_file=None, environment="test", fault_injection=spec)


# ----- metrics ---------------------------------------------------------------------------


def test_metrics_endpoint_follows_the_environment_and_the_explicit_switch() -> None:
    def status(**settings: object) -> int:
        harness = Harness(settings=make_settings(**settings))
        return harness.client.get("/metrics").status_code  # anonymous: no credentials sent

    assert status() == 404  # production by default
    assert status(environment="test") == 200
    assert status(environment="development") == 200
    assert status(environment="production", metrics_enabled=True) == 200
    assert status(environment="test", metrics_enabled=False) == 404


def test_every_documented_rag_metric_appears_after_exercising_the_paths() -> None:
    harness = Harness(settings=make_settings(environment="test"))
    assert harness.index().status_code == 200
    assert harness.search("connection pool").status_code == 200
    assert harness.search("   ").status_code == 400
    vector_ids = [chunk["chunk_id"] for chunk in harness.index().json()["chunks"]]
    deleted = harness.client.post(
        "/v1/vectors/delete", headers=harness.headers("dotnet-worker"), json={"vector_ids": vector_ids}
    )
    assert deleted.status_code == 200
    assert harness.client.post("/v1/index", json={}).status_code == 401
    assert harness.client.get("/v1/not-a-route-0123", headers=harness.headers("dotnet-api")).status_code == 404
    text = harness.client.get("/metrics").text

    for operation in ("index", "search", "delete"):
        assert f'opspilot_rag_operation_duration_seconds_count{{operation="{operation}",outcome="succeeded"}}' in text
    assert 'opspilot_rag_operation_duration_seconds_count{operation="search",outcome="rejected"}' in text
    assert 'opspilot_embedding_request_duration_seconds_count{outcome="succeeded",provider="gemini"}' in text
    for operation in ("upsert", "query", "delete", "describe"):
        assert (
            f'opspilot_vector_store_request_duration_seconds_count{{operation="{operation}",outcome="succeeded"}}'
        ) in text
    assert (
        'http_server_request_duration_seconds_count{http_request_method="POST",'
        'http_response_status_code="200",http_route="/v1/index"}'
    ) in text
    assert 'http_response_status_code="401",http_route="/v1/index"' in text
    assert 'http_route="unmatched"' in text and "not-a-route-0123" not in text  # never the raw path
    assert 'http_route="/metrics"' not in text
    assert "tenant" not in text.replace("# HELP", "")  # no tenant IDs in labels


def test_failed_provider_calls_are_counted_with_a_bounded_outcome() -> None:
    settings = make_settings(environment="test", fault_injection="embedding=status_429:*")
    client = TestClient(create_app(lambda: settings, index_validator=_ok_validator))

    response = client.post(
        "/v1/search",
        headers={
            "X-Service-Name": "dotnet-api",
            "Authorization": f"Bearer {TOKENS['dotnet-api']}",
            "X-Correlation-Id": "c",
            "X-Request-Id": "r",
            "X-Tenant-Id": "11111111-1111-1111-1111-111111111111",
            "traceparent": "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
            "Idempotency-Key": "k",
        },
        json={"query": "pool"},
    )

    assert response.status_code == 429
    text = client.get("/metrics").text
    assert 'opspilot_embedding_request_duration_seconds_count{outcome="rate_limited",provider="gemini"} 1.0' in text
    assert 'opspilot_rag_operation_duration_seconds_count{operation="search",outcome="rate_limited"} 1.0' in text


async def _ok_validator(_):
    return {"host": "unused"}


def test_httpx_clients_are_instrumented_for_tracing() -> None:
    Harness()  # creating the app installs the instrumentation
    assert HTTPXClientInstrumentor().is_instrumented_by_opentelemetry


# ----- logging ---------------------------------------------------------------------------


def test_known_test_secrets_never_appear_in_logs(
    caplog: pytest.LogCaptureFixture, capsys: pytest.CaptureFixture[str]
) -> None:
    secret_values = {name: SecretStr(value) for name, value in SECRETS.items()}
    settings = make_settings(environment="test", fault_injection="embedding=status_401:*", **secret_values)

    async def leaky_validator(_):
        raise RuntimeError(
            f"describe failed for key {SECRETS['pinecone_api_key']} "
            f"(Authorization: Bearer {SECRETS['gemini_api_key']})"
        )

    with caplog.at_level(logging.INFO):
        # startup logs the unexpected validator failure with its traceback (lifespan)
        with TestClient(create_app(lambda: settings, index_validator=leaky_validator)) as client:
            client.post("/v1/search", json={"query": "x"})  # no credentials
            client.post(
                "/v1/search",
                headers={"X-Service-Name": "dotnet-api", "Authorization": f"Bearer {SECRETS['dotnet_worker_to_rag_token']}"},
                json={"query": "x"},
            )  # another caller's token
            client.post("/v1/search", headers={"X-Service-Name": "dotnet-api", "Authorization": "Bearer nope-123"}, json={})
        # a failing provider call (the embedding provider rejects the key), logged by a handler of ours
        with TestClient(create_app(lambda: settings, index_validator=_ok_validator)) as client:
            failed = client.post(
                "/v1/search",
                headers={
                    "X-Service-Name": "dotnet-api",
                    "Authorization": f"Bearer {SECRETS['dotnet_api_to_rag_token']}",
                    "X-Correlation-Id": "c",
                    "X-Request-Id": "r",
                    "X-Tenant-Id": "11111111-1111-1111-1111-111111111111",
                    "traceparent": "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
                    "Idempotency-Key": "k",
                },
                json={"query": "pool"},
            )
            assert failed.status_code == 502  # provider_rejected
        logging.getLogger("opspilot_rag.test").error(
            "provider call failed", exc_info=RuntimeError(f"HTTP 401 for key={SECRETS['openrouter_api_key']}")
        )
        logging.getLogger("opspilot_rag.test").warning(
            "headers were %s", {"Authorization": f"Bearer {SECRETS['agent_runtime_to_rag_token']}"}
        )

    stdout = capsys.readouterr().out
    everything = "\n".join(
        [stdout, caplog.text] + [record.getMessage() + (record.exc_text or "") for record in caplog.records]
    )
    for name, value in SECRETS.items():
        assert value not in everything, f"{name} leaked into the logs"
    assert "Bearer nope-123" not in everything
    assert "[REDACTED]" in stdout  # the redaction was exercised, not just absent
    lines = [json.loads(line) for line in stdout.splitlines() if line.startswith("{")]
    assert lines and all({"ts", "level", "logger", "message"} <= set(line) for line in lines)
    assert any("exception" in line and "[REDACTED]" in line["exception"] for line in lines)


# ----- fake providers --------------------------------------------------------------------


def test_the_fake_providers_serve_the_whole_flow_without_keys() -> None:
    settings = Settings(
        _env_file=None,
        environment="test",
        embedding_provider="fake",
        vector_store="memory",
        agent_runtime_to_rag_token=SecretStr(TOKENS["agent-runtime"]),
        dotnet_worker_to_rag_token=SecretStr(TOKENS["dotnet-worker"]),
        dotnet_api_to_rag_token=SecretStr(TOKENS["dotnet-api"]),
    )
    harness = Harness(settings=settings)
    app = create_app(lambda: settings)  # default wiring: no factories, no validator stub
    harness.client = TestClient(app)

    assert harness.client.get("/health/ready").json()["embedding_provider"] == "fake"
    indexed = harness.index()
    assert indexed.status_code == 200, indexed.text
    assert indexed.json()["embedding_identity"] == "fake/hashing/768/v1"

    found = harness.search("database connection pool exhaustion roll back", caller="agent-runtime")
    assert found.status_code == 200
    results = found.json()["results"]
    assert results and "connection" in results[0]["text"].lower()

    other_tenant = harness.search("connection pool", tenant="22222222-2222-2222-2222-222222222222")
    assert other_tenant.json()["results"] == []  # the memory store keeps the tenant namespaces apart

    identity = harness.client.get("/v1/embedding-identity", headers=harness.headers("dotnet-api")).json()
    assert identity["index_compatible"] is True and identity["provider"] == "fake"
    assert RUNBOOK  # the same runbook the other tests use


def test_log_records_reach_the_otlp_logger_redacted_and_linked_to_the_trace() -> None:
    """ADR 0034: what goes to Loki is the redacted text, with the trace ID, and never the exporter's own logs."""
    secret = "otlp-LEAKCHECK-secret-0042"
    exporter = InMemoryLogRecordExporter()
    provider = LoggerProvider()
    provider.add_log_record_processor(SimpleLogRecordProcessor(exporter))
    handler = OtlpLogHandler(provider.get_logger("test"))
    configure_logging([secret])
    logger = logging.getLogger("opspilot_rag.otlp_test")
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
    assert warning.attributes["logger"] == "opspilot_rag.otlp_test"
    assert warning.attributes["correlation_id"] == "corr-otlp-1"
    assert warning.trace_id == trace_id and failure.trace_id == trace_id
    assert failure.severity_number == SeverityNumber.ERROR
    assert failure.attributes["exception.type"] == "RuntimeError"
    assert "[REDACTED]" in failure.attributes["exception.stacktrace"]
    assert all(secret not in str(record.body) + str(dict(record.attributes)) for record in records)
