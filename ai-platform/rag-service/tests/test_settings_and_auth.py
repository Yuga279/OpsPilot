from fastapi.testclient import TestClient
from pydantic import SecretStr

from opspilot_rag.main import create_app
from opspilot_rag.settings import Settings


def make_settings(**overrides: object) -> Settings:
    values: dict[str, object] = {
        "_env_file": None,
        "embedding_provider": "gemini",
        "gemini_api_key": SecretStr("gemini-key"),
        "gemini_embedding_model": "gemini-embedding-model",
        "pinecone_api_key": SecretStr("pinecone-key"),
        "pinecone_index_name": "tenant-shared-index",
        "agent_runtime_to_rag_token": SecretStr("agent-to-rag"),
        "dotnet_worker_to_rag_token": SecretStr("worker-to-rag"),
    }
    values.update(overrides)
    return Settings(**values)


def test_readiness_checks_only_the_selected_embedding_provider() -> None:
    client = TestClient(create_app(lambda: make_settings()))

    response = client.get("/health/ready")

    assert response.status_code == 200
    assert response.json()["embedding_provider"] == "gemini"
    assert response.json()["embedding_model"] == "gemini-embedding-model"
    assert response.json()["external_connectivity"] == "not_checked"


def test_openrouter_can_be_selected_without_gemini_credentials() -> None:
    client = TestClient(
        create_app(
            lambda: make_settings(
                embedding_provider="openrouter",
                openrouter_api_key=SecretStr("openrouter-key"),
                openrouter_embedding_model="openrouter-embedding-model",
                gemini_api_key=None,
                gemini_embedding_model=None,
            )
        )
    )

    response = client.get("/health/ready")

    assert response.status_code == 200
    assert response.json()["embedding_provider"] == "openrouter"


def test_readiness_does_not_report_ready_without_active_provider_settings() -> None:
    client = TestClient(
        create_app(
            lambda: make_settings(
                gemini_api_key=None,
                gemini_embedding_model=None,
            )
        )
    )

    response = client.get("/health/ready")

    assert response.status_code == 503
    assert response.json()["detail"]["missing_configuration"] == [
        "GEMINI_API_KEY",
        "GEMINI_EMBEDDING_MODEL",
    ]


def test_internal_route_requires_the_callers_specific_token() -> None:
    client = TestClient(create_app(lambda: make_settings()))

    missing = client.get("/internal/search")
    invalid = client.get(
        "/internal/search",
        headers={
            "X-Service-Name": "agent-runtime",
            "Authorization": "Bearer wrong-token",
        },
    )
    valid = client.get(
        "/internal/search",
        headers={
            "X-Service-Name": "agent-runtime",
            "Authorization": "Bearer agent-to-rag",
        },
    )

    assert missing.status_code == 401
    assert invalid.status_code == 401
    assert valid.status_code == 404


def test_diagnostic_endpoint_echoes_authenticated_request_context() -> None:
    client = TestClient(create_app(lambda: make_settings()))
    context = {
        "X-Service-Name": "dotnet-worker",
        "Authorization": "Bearer worker-to-rag",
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
    client = TestClient(create_app(lambda: make_settings()))

    response = client.post(
        "/internal/v1/diagnostics/ping",
        headers={
            "X-Service-Name": "dotnet-worker",
            "Authorization": "Bearer worker-to-rag",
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
