"""Failure-injection tests (ADR 0015) for the Pinecone and embedding provider clients.

The faults come from the FAULT_INJECTION transport below the real clients, so the
service code sees the same httpx errors and statuses it would see in an outage.
Retries are owned by the .NET worker: this service answers with a typed,
retryable error and does not retry itself.
"""

import base64
import hashlib
import uuid

import httpx
import pytest
from fastapi.testclient import TestClient
from test_v1_api import RUNBOOK, TENANT_A, TOKENS, Harness, make_settings

from opspilot_rag.embeddings import HashingEmbedder, ProviderEmbedder
from opspilot_rag.faults import FaultTransport
from opspilot_rag.main import create_app
from opspilot_rag.vector_store import InMemoryVectorStore

pytestmark = pytest.mark.failure_injection


async def _ok_validator(_):
    return {"host": "unused"}


def _headers(caller: str) -> dict[str, str]:
    return {
        "X-Service-Name": caller,
        "Authorization": f"Bearer {TOKENS[caller]}",
        "X-Correlation-Id": "correlation-1",
        "X-Request-Id": str(uuid.uuid4()),
        "X-Tenant-Id": TENANT_A,
        "traceparent": "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
        "Idempotency-Key": str(uuid.uuid4()),
    }


def _index_body() -> dict:
    return {
        "document_id": str(uuid.uuid4()),
        "version": 1,
        "title": "Runbook",
        "file_name": "runbook.md",
        "content_type": "text/markdown",
        "sha256": hashlib.sha256(RUNBOOK).hexdigest(),
        "content_base64": base64.b64encode(RUNBOOK).decode(),
    }


def pinecone_client(spec: str) -> TestClient:
    """Default Pinecone wiring from settings; the hashing embedder and a stub index check stay local."""
    settings = make_settings(environment="test", fault_injection=spec)
    return TestClient(
        create_app(
            lambda: settings,
            embedder_factory=lambda _: HashingEmbedder(64, identity="gemini/test-model/64/v1"),
            index_validator=_ok_validator,
        )
    )


def embedding_client(spec: str) -> TestClient:
    """Default embedding wiring from settings; a local in-memory store and a stub index check."""
    settings = make_settings(environment="test", fault_injection=spec)
    store = InMemoryVectorStore()
    return TestClient(
        create_app(lambda: settings, vector_store_factory=lambda _: store, index_validator=_ok_validator)
    )


def search(client: TestClient):
    return client.post("/v1/search", headers=_headers("dotnet-api"), json={"query": "pool exhaustion"})


def index(client: TestClient):
    return client.post("/v1/index", headers=_headers("dotnet-worker"), json=_index_body())


@pytest.mark.parametrize("fault", ["unavailable", "timeout", "status_429", "status_500", "status_503", "status_5xx"])
def test_pinecone_outages_are_typed_retryable_503s(fault: str) -> None:
    client = pinecone_client(f"pinecone={fault}:*")

    found = search(client)
    indexed = index(client)
    deleted = client.post("/v1/vectors/delete", headers=_headers("dotnet-worker"), json={"vector_ids": [f"{uuid.uuid4()}:1:0"]})

    for response in (found, indexed, deleted):
        assert response.status_code == 503, response.text
        error = response.json()["error"]
        assert error["code"] == "vector_store_unavailable" and error["retryable"] is True


def test_an_unreachable_index_description_is_index_unavailable() -> None:
    settings = make_settings(environment="test", fault_injection="pinecone=unavailable:*")
    client = TestClient(
        create_app(lambda: settings, embedder_factory=lambda _: HashingEmbedder(64, identity="gemini/test-model/64/v1"))
    )  # the real index check runs against the faulted Pinecone client

    for response in (search(client), index(client)):
        assert response.status_code == 503
        assert response.json()["error"] == {
            "code": "index_unavailable",
            "message": "Pinecone index could not be reached.",
            "retryable": True,
        }


def test_pinecone_rejecting_the_key_is_not_retryable() -> None:
    response = search(pinecone_client("pinecone=status_401:*"))

    assert response.status_code == 502
    assert response.json()["error"]["code"] == "vector_store_rejected"
    assert response.json()["error"]["retryable"] is False


@pytest.mark.parametrize(
    ("fault", "status", "code", "retryable"),
    [
        ("status_429", 429, "provider_rate_limited", True),
        ("status_500", 503, "provider_unavailable", True),
        ("status_5xx", 503, "provider_unavailable", True),
        ("timeout", 503, "provider_unavailable", True),
        ("unavailable", 503, "provider_unavailable", True),
        ("status_401", 502, "provider_rejected", False),
    ],
)
def test_embedding_faults_are_typed_errors(fault: str, status: int, code: str, retryable: bool) -> None:
    client = embedding_client(f"embedding={fault}:*")

    for response in (search(client), index(client)):
        assert response.status_code == status, response.text
        error = response.json()["error"]
        assert error["code"] == code and error["retryable"] is retryable


def test_each_embedding_fault_is_consumed_once_and_the_service_recovers() -> None:
    settings = make_settings(environment="test", fault_injection="embedding=status_429:1")

    def serve(request: httpx.Request) -> httpx.Response:
        return httpx.Response(200, json={"embedding": {"values": [0.1] * 64}})

    embedder = ProviderEmbedder(
        settings, client=httpx.AsyncClient(transport=FaultTransport("embedding", settings.fault_plan, inner=httpx.MockTransport(serve)))
    )
    client = TestClient(
        create_app(
            lambda: settings,
            embedder_factory=lambda _: embedder,
            vector_store_factory=lambda _: InMemoryVectorStore(),
            index_validator=_ok_validator,
        )
    )

    first, second = search(client), search(client)

    assert first.status_code == 429 and first.json()["error"]["code"] == "provider_rate_limited"
    assert second.status_code == 200  # the fault is spent; the stub provider answers


def test_the_service_does_not_retry_by_itself() -> None:
    calls = 0

    def serve(request: httpx.Request) -> httpx.Response:
        nonlocal calls
        calls += 1
        return httpx.Response(503, json={})

    settings = make_settings(environment="test")
    embedder = ProviderEmbedder(settings, client=httpx.AsyncClient(transport=httpx.MockTransport(serve)))
    harness = Harness(embedder=embedder)

    response = harness.search("anything")

    assert response.status_code == 503 and calls == 1  # retries belong to the .NET worker
