import asyncio

import httpx
import pytest
from fastapi.testclient import TestClient
from pydantic import SecretStr

from opspilot_rag.embeddings import EmbeddingError, embed_text
from opspilot_rag.main import create_app
from opspilot_rag.settings import Settings


def make_settings(**overrides: object) -> Settings:
    values: dict[str, object] = {
        "_env_file": None,
        "embedding_provider": "gemini",
        "embedding_dimension": 1024,
        "embedding_config_version": "v1",
        "gemini_api_key": SecretStr("gemini-key"),
        "gemini_embedding_model": "gemini-embedding-model",
        "pinecone_api_key": SecretStr("pinecone-key"),
        "pinecone_index_name": "tenant-shared-index",
        "pinecone_index_embedding_identity": "gemini/gemini-embedding-model/1024/v1",
        "agent_runtime_to_rag_token": SecretStr("agent-to-rag"),
        "dotnet_worker_to_rag_token": SecretStr("worker-to-rag"),
        "dotnet_api_to_rag_token": SecretStr("api-to-rag"),
    }
    values.update(overrides)
    return Settings(**values)


def make_pinecone_client_factory(
    *,
    dimension: int = 1024,
    ready: bool = True,
    index_name: str = "tenant-shared-index",
):
    def handle_request(request: httpx.Request) -> httpx.Response:
        assert request.headers["Api-Key"] == "pinecone-key"
        assert request.headers["X-Pinecone-Api-Version"] == "2026-07"
        assert request.url.path == f"/indexes/{index_name}"
        return httpx.Response(
            200,
            json={
                "name": index_name,
                "host": f"{index_name}-abc123.svc.pinecone.io",
                "status": {"ready": ready},
                "schema": {
                    "fields": {
                        "embedding": {
                            "type": "dense_vector",
                            "dimension": dimension,
                            "metric": "cosine",
                        }
                    }
                },
            },
        )

    return lambda: httpx.AsyncClient(transport=httpx.MockTransport(handle_request))


def test_readiness_checks_the_selected_embedding_provider_and_pinecone_schema() -> None:
    client = TestClient(
        create_app(
            lambda: make_settings(),
            make_pinecone_client_factory(),
        )
    )

    response = client.get("/health/ready")

    assert response.status_code == 200
    assert response.json()["embedding_provider"] == "gemini"
    assert response.json()["embedding_model"] == "gemini-embedding-model"
    assert response.json()["embedding_dimension"] == "1024"
    assert response.json()["embedding_identity"] == "gemini/gemini-embedding-model/1024/v1"
    assert response.json()["external_connectivity"] == "checked"


def test_openrouter_can_be_selected_without_gemini_credentials() -> None:
    client = TestClient(
        create_app(
            lambda: make_settings(
                embedding_provider="openrouter",
                openrouter_api_key=SecretStr("openrouter-key"),
                openrouter_embedding_model="openrouter-embedding-model",
                gemini_api_key=None,
                gemini_embedding_model=None,
                pinecone_index_embedding_identity="openrouter/openrouter-embedding-model/1024/v1",
            ),
            make_pinecone_client_factory(),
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


def test_readiness_rejects_an_embedding_identity_mismatch() -> None:
    client = TestClient(
        create_app(
            lambda: make_settings(
                pinecone_index_embedding_identity="gemini/gemini-embedding-model/3072/v1"
            )
        )
    )

    response = client.get("/health/ready")

    assert response.status_code == 503
    assert response.json()["detail"]["embedding_identity_mismatch"] == {
        "active": "gemini/gemini-embedding-model/1024/v1",
        "pinecone_index": "gemini/gemini-embedding-model/3072/v1",
    }


def test_readiness_rejects_a_pinecone_dimension_mismatch() -> None:
    client = TestClient(
        create_app(
            lambda: make_settings(),
            make_pinecone_client_factory(dimension=768),
        )
    )

    response = client.get("/health/ready")

    assert response.status_code == 503
    assert response.json()["detail"]["index_validation"] == (
        "Pinecone dense-vector schema differs from the configured embedding dimension or metric."
    )


def test_gemini_embedding_requests_and_verifies_configured_dimension() -> None:
    def handle_request(request: httpx.Request) -> httpx.Response:
        assert request.headers["x-goog-api-key"] == "gemini-key"
        assert request.url.path.endswith("/gemini-embedding-model:embedContent")
        assert request.read()
        import json

        assert json.loads(request.content)["outputDimensionality"] == 3
        return httpx.Response(200, json={"embedding": {"values": [0.1, 0.2, 0.3]}})

    async def run() -> list[float]:
        async with httpx.AsyncClient(transport=httpx.MockTransport(handle_request)) as client:
            return await embed_text(
                "query",
                make_settings(
                    embedding_dimension=3,
                    pinecone_index_embedding_identity="gemini/gemini-embedding-model/3/v1",
                ),
                client,
            )

    assert asyncio.run(run()) == [0.1, 0.2, 0.3]


def test_embedding_rejects_provider_dimension_mismatch() -> None:
    async def run() -> None:
        async with httpx.AsyncClient(
            transport=httpx.MockTransport(
                lambda request: httpx.Response(200, json={"embedding": {"values": [0.1]}})
            )
        ) as client:
            await embed_text(
                "query",
                make_settings(
                    embedding_dimension=3,
                    pinecone_index_embedding_identity="gemini/gemini-embedding-model/3/v1",
                ),
                client,
            )

    with pytest.raises(EmbeddingError, match="expected 3, received 1"):
        asyncio.run(run())


def test_embedding_fails_closed_when_index_identity_differs() -> None:
    async def run() -> None:
        async with httpx.AsyncClient(
            transport=httpx.MockTransport(
                lambda request: pytest.fail("Provider must not be called for a mismatched identity")
            )
        ) as client:
            await embed_text(
                "query",
                make_settings(
                    embedding_dimension=3,
                    pinecone_index_embedding_identity="gemini/gemini-embedding-model/768/v1",
                ),
                client,
            )

    with pytest.raises(EmbeddingError, match="does not match"):
        asyncio.run(run())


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
    body = response.json()
    assert body["correlation_id"] == "correlation-123"
    assert body["request_id"] == "request-456"
    assert body["tenant_id"] == "tenant-789"
    assert body["idempotency_key"] == "message-123"
    trace_id, span_id = body["traceparent"].split("-")[1:3]
    assert trace_id == context["traceparent"].split("-")[1]
    assert span_id != context["traceparent"].split("-")[2]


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
