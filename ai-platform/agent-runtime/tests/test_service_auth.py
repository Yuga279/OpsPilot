from fastapi.testclient import TestClient
from pydantic import SecretStr

from opspilot_agent.main import create_app
from opspilot_agent.settings import Settings


def test_internal_route_rejects_missing_or_invalid_service_credentials() -> None:
    settings = Settings(
        _env_file=None,
        openrouter_api_key=SecretStr("primary-key"),
        openrouter_model="primary-model",
        gemini_api_key=SecretStr("fallback-key"),
        gemini_model="fallback-model",
        agent_runtime_to_rag_token=SecretStr("agent-to-rag"),
        dotnet_worker_to_agent_token=SecretStr("worker-to-agent"),
    )
    client = TestClient(create_app(lambda: settings))

    missing = client.get("/internal/resource")
    invalid = client.get(
        "/internal/resource",
        headers={
            "X-Service-Name": "dotnet-worker",
            "Authorization": "Bearer wrong-token",
        },
    )

    assert missing.status_code == 401
    assert invalid.status_code == 401


def test_internal_route_accepts_the_configured_caller_token() -> None:
    settings = Settings(
        _env_file=None,
        openrouter_api_key=SecretStr("primary-key"),
        openrouter_model="primary-model",
        gemini_api_key=SecretStr("fallback-key"),
        gemini_model="fallback-model",
        agent_runtime_to_rag_token=SecretStr("agent-to-rag"),
        dotnet_worker_to_agent_token=SecretStr("worker-to-agent"),
    )
    client = TestClient(create_app(lambda: settings))

    response = client.get(
        "/internal/resource",
        headers={
            "X-Service-Name": "dotnet-worker",
            "Authorization": "Bearer worker-to-agent",
        },
    )

    assert response.status_code == 404


def test_diagnostic_endpoint_echoes_authenticated_request_context() -> None:
    settings = Settings(
        _env_file=None,
        openrouter_api_key=SecretStr("primary-key"),
        openrouter_model="primary-model",
        gemini_api_key=SecretStr("fallback-key"),
        gemini_model="fallback-model",
        agent_runtime_to_rag_token=SecretStr("agent-to-rag"),
        dotnet_worker_to_agent_token=SecretStr("worker-to-agent"),
    )
    client = TestClient(create_app(lambda: settings))
    context = {
        "X-Service-Name": "dotnet-worker",
        "Authorization": "Bearer worker-to-agent",
        "X-Correlation-Id": "correlation-123",
        "X-Request-Id": "request-456",
        "X-Tenant-Id": "tenant-789",
        "traceparent": "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
        "Idempotency-Key": "message-123",
    }

    response = client.post("/internal/v1/diagnostics/ping", headers=context)

    assert response.status_code == 200
    assert response.json() == {
        "correlation_id": "correlation-123",
        "request_id": "request-456",
        "tenant_id": "tenant-789",
        "traceparent": context["traceparent"],
        "idempotency_key": "message-123",
    }


def test_diagnostic_endpoint_rejects_missing_request_context() -> None:
    settings = Settings(
        _env_file=None,
        openrouter_api_key=SecretStr("primary-key"),
        openrouter_model="primary-model",
        gemini_api_key=SecretStr("fallback-key"),
        gemini_model="fallback-model",
        agent_runtime_to_rag_token=SecretStr("agent-to-rag"),
        dotnet_worker_to_agent_token=SecretStr("worker-to-agent"),
    )
    client = TestClient(create_app(lambda: settings))

    response = client.post(
        "/internal/v1/diagnostics/ping",
        headers={
            "X-Service-Name": "dotnet-worker",
            "Authorization": "Bearer worker-to-agent",
        },
    )

    assert response.status_code == 400
    assert set(response.json()["missing_headers"]) == {
        "X-Correlation-Id",
        "X-Request-Id",
        "X-Tenant-Id",
        "traceparent",
        "Idempotency-Key",
    }


def test_health_endpoints_remain_public() -> None:
    client = TestClient(create_app(lambda: Settings(_env_file=None)))

    assert client.get("/health/live").status_code == 200
