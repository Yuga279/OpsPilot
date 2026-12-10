"""Opt-in tests against the real embedding provider and Pinecone (ADR 0015).

They spend provider quota, so they run only when OPSPILOT_LIVE_RAG_TESTS=1 and
the service's .env holds real credentials. Each run uses fresh tenant UUIDs, so
its namespaces never collide with real tenants, and deletes what it wrote.
"""

import base64
import hashlib
import os
import time
import uuid

import pytest
from fastapi.testclient import TestClient

from opspilot_rag.main import create_app
from opspilot_rag.settings import Settings

pytestmark = pytest.mark.skipif(
    os.getenv("OPSPILOT_LIVE_RAG_TESTS") != "1",
    reason="Set OPSPILOT_LIVE_RAG_TESTS=1 to run tests against the real providers.",
)

CANARY = b"""# Live isolation canary

## Procedure

The zebra-sapphire-7341 failover drill restarts the canary payment pool.
"""


def _headers(settings: Settings, caller: str, tenant: str) -> dict[str, str]:
    token = settings.caller_tokens()[caller]
    assert token is not None, f"The {caller} token must be configured for live tests."
    return {
        "X-Service-Name": caller,
        "Authorization": f"Bearer {token.get_secret_value()}",
        "X-Correlation-Id": "live-test",
        "X-Request-Id": str(uuid.uuid4()),
        "X-Tenant-Id": tenant,
        "traceparent": "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
        "Idempotency-Key": str(uuid.uuid4()),
    }


def _search_until(client: TestClient, settings: Settings, tenant: str, query: str, expect_results: bool) -> list:
    # Pinecone makes upserts searchable within about a minute.
    deadline = time.monotonic() + 90
    while True:
        response = client.post(
            "/v1/search", headers=_headers(settings, "dotnet-api", tenant), json={"query": query, "top_k": 5}
        )
        assert response.status_code == 200, response.text
        results = response.json()["results"]
        if bool(results) == expect_results or time.monotonic() > deadline:
            return results
        time.sleep(5)


def test_live_index_search_isolation_and_cleanup() -> None:
    settings = Settings()
    client = TestClient(create_app(lambda: settings))
    tenant_a, tenant_b = str(uuid.uuid4()), str(uuid.uuid4())
    document_id = str(uuid.uuid4())
    chunk_ids: list[str] = []
    try:
        response = client.post(
            "/v1/index",
            headers=_headers(settings, "dotnet-worker", tenant_a),
            json={
                "document_id": document_id,
                "version": 1,
                "title": "Live isolation canary",
                "file_name": "canary.md",
                "content_type": "text/markdown",
                "sha256": hashlib.sha256(CANARY).hexdigest(),
                "content_base64": base64.b64encode(CANARY).decode(),
            },
        )
        assert response.status_code == 200, response.text
        chunk_ids = [chunk["chunk_id"] for chunk in response.json()["chunks"]]

        own = _search_until(client, settings, tenant_a, "zebra-sapphire-7341 failover drill", True)
        assert own and own[0]["document_id"] == document_id
        assert own[0]["chunk_id"] in chunk_ids

        other = _search_until(client, settings, tenant_b, "zebra-sapphire-7341 failover drill", False)
        assert other == []
    finally:
        if chunk_ids:
            client.post(
                "/v1/vectors/delete",
                headers=_headers(settings, "dotnet-worker", tenant_a),
                json={"vector_ids": chunk_ids},
            )


def test_live_dimension_mismatch_is_refused_before_any_write() -> None:
    real = Settings()
    assert real.embedding_dimension is not None
    wrong_dimension = real.embedding_dimension + 1
    settings = real.model_copy(
        update={
            "embedding_dimension": wrong_dimension,
            "pinecone_index_embedding_identity": (
                f"{real.embedding_provider}/{real.active_embedding_model}/{wrong_dimension}/"
                f"{real.embedding_config_version}"
            ),
        }
    )
    client = TestClient(create_app(lambda: settings))

    response = client.post(
        "/v1/index",
        headers=_headers(settings, "dotnet-worker", str(uuid.uuid4())),
        json={
            "document_id": str(uuid.uuid4()),
            "version": 1,
            "title": "Mismatch",
            "file_name": "mismatch.md",
            "content_type": "text/markdown",
            "sha256": hashlib.sha256(CANARY).hexdigest(),
            "content_base64": base64.b64encode(CANARY).decode(),
        },
    )

    assert response.status_code == 409, response.text
    assert response.json()["error"]["code"] == "dimension_mismatch"
