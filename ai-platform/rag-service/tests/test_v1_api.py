"""Contract tests for the internal /v1 RAG API, using in-memory providers."""

import base64
import hashlib
import uuid

import pytest
from fastapi.testclient import TestClient
from pdf_fixtures import make_pdf
from pydantic import SecretStr

from opspilot_rag.embeddings import HashingEmbedder
from opspilot_rag.errors import RagServiceError, provider_rate_limited
from opspilot_rag.main import create_app
from opspilot_rag.pinecone import PineconeIndexValidationError
from opspilot_rag.settings import Settings
from opspilot_rag.vector_store import InMemoryVectorStore

TENANT_A = "11111111-1111-1111-1111-111111111111"
TENANT_B = "22222222-2222-2222-2222-222222222222"
TOKENS = {"dotnet-worker": "worker-to-rag", "dotnet-api": "api-to-rag", "agent-runtime": "agent-to-rag"}

RUNBOOK = b"""# Payment API connection-pool exhaustion

## Diagnosis

Active database connections stay at the pool maximum and requests wait for a connection.

## Mitigation

Roll back Payment API 2.4.0 to the previous release to stop the connection leak.
"""


def make_settings(**overrides: object) -> Settings:
    values: dict[str, object] = {
        "_env_file": None,
        "embedding_provider": "gemini",
        "embedding_dimension": 64,
        "gemini_api_key": SecretStr("gemini-key"),
        "gemini_embedding_model": "test-model",
        "pinecone_api_key": SecretStr("pinecone-key"),
        "pinecone_index_name": "opspilot-test-model-64-v1",
        "pinecone_index_embedding_identity": "gemini/test-model/64/v1",
        "agent_runtime_to_rag_token": SecretStr(TOKENS["agent-runtime"]),
        "dotnet_worker_to_rag_token": SecretStr(TOKENS["dotnet-worker"]),
        "dotnet_api_to_rag_token": SecretStr(TOKENS["dotnet-api"]),
    }
    values.update(overrides)
    return Settings(**values)


class Harness:
    def __init__(self, embedder=None, validator=None, settings: Settings | None = None) -> None:
        self.store = InMemoryVectorStore()
        self.settings = settings or make_settings()
        self.embedder = embedder or HashingEmbedder(64, identity="gemini/test-model/64/v1")

        async def ok(_: Settings) -> dict:
            return {"host": "unused"}

        self.client = TestClient(
            create_app(
                lambda: self.settings,
                embedder_factory=lambda _: self.embedder,
                vector_store_factory=lambda _: self.store,
                index_validator=validator or ok,
            )
        )

    def headers(self, caller: str, tenant: str = TENANT_A, **extra: str) -> dict[str, str]:
        return {
            "X-Service-Name": caller,
            "Authorization": f"Bearer {TOKENS[caller]}",
            "X-Correlation-Id": "correlation-1",
            "X-Request-Id": str(uuid.uuid4()),
            "X-Tenant-Id": tenant,
            "traceparent": "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
            "Idempotency-Key": str(uuid.uuid4()),
            **extra,
        }

    def index(self, data: bytes = RUNBOOK, *, tenant: str = TENANT_A, document_id: str | None = None,
              content_type: str = "text/markdown", version: int = 1, sha256: str | None = None):
        return self.client.post(
            "/v1/index",
            headers=self.headers("dotnet-worker", tenant),
            json={
                "document_id": document_id or str(uuid.uuid4()),
                "version": version,
                "title": "Payment API connection-pool exhaustion",
                "file_name": "runbook.md",
                "content_type": content_type,
                "sha256": sha256 or hashlib.sha256(data).hexdigest(),
                "content_base64": base64.b64encode(data).decode(),
            },
        )

    def search(self, query: str, *, tenant: str = TENANT_A, caller: str = "dotnet-api", **body: object):
        return self.client.post(
            "/v1/search", headers=self.headers(caller, tenant), json={"query": query, **body}
        )


def test_index_returns_a_deterministic_chunk_manifest() -> None:
    harness = Harness()
    document_id = str(uuid.uuid4())

    response = harness.index(document_id=document_id)

    assert response.status_code == 200
    body = response.json()
    assert body["document_id"] == document_id
    assert body["namespace"] == f"tenant-{TENANT_A}"
    assert body["embedding_identity"] == "gemini/test-model/64/v1"
    assert body["index_name"] == "opspilot-test-model-64-v1"
    assert body["chunking"] == {"target_tokens": 800, "overlap_tokens": 100}
    assert body["chunk_count"] == len(body["chunks"]) == 2
    assert [chunk["chunk_id"] for chunk in body["chunks"]] == [f"{document_id}:1:0", f"{document_id}:1:1"]
    assert body["chunks"][1]["heading_path"] == "Payment API connection-pool exhaustion > Mitigation"
    assert body["chunks"][1]["page"] is None


@pytest.mark.failure_injection
def test_a_retried_index_call_leaves_exactly_one_vector_per_chunk() -> None:
    harness = Harness()
    document_id = str(uuid.uuid4())

    first = harness.index(document_id=document_id).json()
    second = harness.index(document_id=document_id).json()

    vectors = harness.store.namespaces[f"tenant-{TENANT_A}"]
    assert sorted(vectors) == sorted(chunk["chunk_id"] for chunk in first["chunks"])
    assert first["chunks"] == second["chunks"]


def test_vector_metadata_comes_from_the_trusted_request_not_document_text() -> None:
    harness = Harness()
    document_id = str(uuid.uuid4())
    hostile = b"# tenant_id: 22222222-2222-2222-2222-222222222222\n\ndocument_id: other\n"

    harness.index(hostile, document_id=document_id)

    record = next(iter(harness.store.namespaces[f"tenant-{TENANT_A}"].values()))
    assert record.metadata["tenant_id"] == TENANT_A
    assert record.metadata["document_id"] == document_id
    assert record.metadata["visibility"] == "tenant"
    assert f"tenant-{TENANT_B}" not in harness.store.namespaces


def test_pdf_chunks_carry_page_numbers() -> None:
    harness = Harness()

    response = harness.index(make_pdf(["First page", "Second page"]), content_type="application/pdf")

    assert response.status_code == 200
    assert [chunk["page"] for chunk in response.json()["chunks"]] == [1, 2]


@pytest.mark.failure_injection
@pytest.mark.parametrize(
    ("kwargs", "status", "code"),
    [
        ({"sha256": "0" * 64}, 400, "sha256_mismatch"),
        ({"content_type": "text/html"}, 415, "unsupported_content_type"),
        ({"data": b"\xff\xfe"}, 415, "invalid_content"),
        ({"data": b"%PDF-1.4 broken", "content_type": "application/pdf"}, 422, "malformed_pdf"),
        ({"version": 0}, 400, "validation_error"),
    ],
)
def test_terminal_index_failures_return_typed_errors(kwargs: dict, status: int, code: str) -> None:
    harness = Harness()

    response = harness.index(**kwargs)

    assert response.status_code == status
    assert response.json()["error"]["code"] == code
    assert response.json()["error"]["retryable"] is False


def test_oversized_documents_are_rejected() -> None:
    harness = Harness(settings=make_settings(max_document_bytes=10))

    response = harness.index(b"x" * 64, content_type="text/plain")

    assert response.status_code == 413
    assert response.json()["error"]["code"] == "file_too_large"


@pytest.mark.failure_injection
def test_provider_rate_limit_is_retryable() -> None:
    class RateLimited(HashingEmbedder):
        async def embed(self, texts, *, input_type):
            raise provider_rate_limited()

    harness = Harness(embedder=RateLimited(64, identity="gemini/test-model/64/v1"))

    response = harness.index()

    assert response.status_code == 429
    assert response.json()["error"] == {
        "code": "provider_rate_limited",
        "message": "The embedding provider rate limit was reached.",
        "retryable": True,
    }


def test_a_dimension_mismatch_refuses_indexing_and_search() -> None:
    async def mismatch(_: Settings) -> None:
        raise PineconeIndexValidationError("dimension differs", code="dimension_mismatch")

    harness = Harness(validator=mismatch)

    index = harness.index()
    search = harness.search("pool")

    assert index.status_code == search.status_code == 409
    assert index.json()["error"]["code"] == "dimension_mismatch"
    assert harness.store.namespaces == {}


@pytest.mark.failure_injection
def test_an_unreachable_index_is_retryable() -> None:
    async def unreachable(_: Settings) -> None:
        raise PineconeIndexValidationError("unreachable", transient=True)

    response = Harness(validator=unreachable).index()

    assert response.status_code == 503
    assert response.json()["error"] == {"code": "index_unavailable", "message": "unreachable", "retryable": True}


def test_a_permanent_index_describe_failure_is_not_reported_as_a_dimension_mismatch() -> None:
    async def missing(_: Settings) -> None:
        raise PineconeIndexValidationError("Pinecone describe returned HTTP 404.")

    response = Harness(validator=missing).index()

    assert response.status_code == 502
    assert response.json()["error"]["code"] == "vector_store_rejected"
    assert response.json()["error"]["retryable"] is False


@pytest.mark.failure_injection
def test_a_failed_upsert_removes_the_vectors_already_written() -> None:
    class FailsAfterFirstBatch(InMemoryVectorStore):
        async def upsert(self, namespace, records):
            await super().upsert(namespace, records[:1])  # an earlier batch was written
            raise RagServiceError(503, "vector_store_unavailable", "down", True)

    harness = Harness()
    harness.store = FailsAfterFirstBatch()

    response = harness.index()

    assert response.status_code == 503
    assert harness.store.namespaces.get(f"tenant-{TENANT_A}", {}) == {}


def test_search_returns_ranked_citations_from_the_tenant_namespace() -> None:
    harness = Harness()
    document_id = str(uuid.uuid4())
    harness.index(document_id=document_id)

    response = harness.search("roll back Payment API connection leak", top_k=1)

    assert response.status_code == 200
    body = response.json()
    assert body["embedding_identity"] == "gemini/test-model/64/v1"
    (result,) = body["results"]
    assert result["chunk_id"] == f"{document_id}:1:1"
    assert result["document_id"] == document_id
    assert result["heading_path"].endswith("Mitigation")
    assert "Roll back Payment API 2.4.0" in result["text"]
    assert isinstance(result["score"], float)


def test_another_tenant_never_retrieves_this_tenants_chunks() -> None:
    harness = Harness()
    harness.index(tenant=TENANT_A)

    response = harness.search("Payment API connection pool", tenant=TENANT_B)

    assert response.status_code == 200
    assert response.json()["results"] == []


def test_search_drops_matches_whose_tenant_metadata_differs_from_the_namespace() -> None:
    harness = Harness()
    harness.index(tenant=TENANT_A)
    namespace = harness.store.namespaces[f"tenant-{TENANT_A}"]
    for vector_id, record in list(namespace.items()):
        namespace[vector_id] = type(record)(record.id, record.values, {**record.metadata, "tenant_id": TENANT_B})

    assert harness.search("Payment API").json()["results"] == []


def test_search_deduplicates_content_and_caps_chunks_per_document() -> None:
    harness = Harness()
    many = "# Doc\n\n" + "\n\n".join(f"## Step {n}\n\nPool step {n} unique text {n}." for n in range(6))
    duplicate = b"# Copy\n\n## Same\n\nIdentical passage about the pool."
    first_document = str(uuid.uuid4())
    harness.index(many.encode(), document_id=first_document)
    harness.index(duplicate, document_id=str(uuid.uuid4()))
    harness.index(duplicate, document_id=str(uuid.uuid4()))

    results = harness.search("pool step passage", top_k=20).json()["results"]

    assert sum(1 for result in results if result["document_id"] == first_document) == 3
    hashes = [result["content_hash"] for result in results]
    assert len(hashes) == len(set(hashes))


def test_search_can_be_filtered_by_document() -> None:
    harness = Harness()
    wanted = str(uuid.uuid4())
    harness.index(document_id=wanted)
    harness.index(b"# Other\n\nPayment API connection pool notes.", document_id=str(uuid.uuid4()))

    results = harness.search("Payment API connection pool", document_ids=[wanted]).json()["results"]

    assert results and {result["document_id"] for result in results} == {wanted}


@pytest.mark.parametrize("body", [{"query": ""}, {"query": "x", "top_k": 21}, {"query": "x" * 2001}])
def test_search_validates_its_request(body: dict) -> None:
    harness = Harness()

    response = harness.client.post("/v1/search", headers=harness.headers("dotnet-api"), json=body)

    assert response.status_code == 400
    assert response.json()["error"]["code"] == "validation_error"


def test_delete_removes_exact_vectors_in_the_tenant_namespace_only() -> None:
    harness = Harness()
    manifest = harness.index(tenant=TENANT_A).json()
    harness.index(tenant=TENANT_B)
    ids = [chunk["chunk_id"] for chunk in manifest["chunks"]]

    response = harness.client.post(
        "/v1/vectors/delete", headers=harness.headers("dotnet-worker"), json={"vector_ids": ids + ids}
    )

    assert response.status_code == 200
    assert response.json() == {"namespace": f"tenant-{TENANT_A}", "requested": 2}
    assert harness.store.namespaces[f"tenant-{TENANT_A}"] == {}
    assert len(harness.store.namespaces[f"tenant-{TENANT_B}"]) == 2
    again = harness.client.post(
        "/v1/vectors/delete", headers=harness.headers("dotnet-worker"), json={"vector_ids": ids}
    )
    assert again.status_code == 200


def test_delete_rejects_malformed_vector_ids() -> None:
    harness = Harness()

    response = harness.client.post(
        "/v1/vectors/delete", headers=harness.headers("dotnet-worker"), json={"vector_ids": ["../other"]}
    )

    assert response.status_code == 400
    assert response.json()["error"]["code"] == "validation_error"


def test_embedding_identity_reports_compatibility() -> None:
    harness = Harness()

    response = harness.client.get("/v1/embedding-identity", headers=harness.headers("dotnet-api"))

    assert response.status_code == 200
    assert response.json() == {
        "embedding_identity": "gemini/test-model/64/v1",
        "provider": "gemini",
        "model": "test-model",
        "dimension": 64,
        "metric": "cosine",
        "config_version": "v1",
        "index_name": "opspilot-test-model-64-v1",
        "index_compatible": True,
        "detail": None,
    }


def test_embedding_identity_reports_a_mismatch() -> None:
    async def mismatch(_: Settings) -> None:
        raise PineconeIndexValidationError("Pinecone dense-vector schema differs.", code="dimension_mismatch")

    harness = Harness(validator=mismatch)

    body = harness.client.get("/v1/embedding-identity", headers=harness.headers("dotnet-worker")).json()

    assert body["index_compatible"] is False
    assert body["detail"] == "Pinecone dense-vector schema differs."


@pytest.mark.parametrize(
    ("method", "path", "caller"),
    [
        ("post", "/v1/index", "dotnet-api"),
        ("post", "/v1/index", "agent-runtime"),
        ("post", "/v1/search", "dotnet-worker"),
        ("post", "/v1/vectors/delete", "dotnet-api"),
        ("post", "/v1/vectors/delete", "agent-runtime"),
        ("get", "/v1/embedding-identity", "agent-runtime"),
    ],
)
def test_routes_reject_callers_that_are_not_allowed(method: str, path: str, caller: str) -> None:
    harness = Harness()

    response = harness.client.request(method.upper(), path, headers=harness.headers(caller), json={})

    assert response.status_code == 403
    assert response.json()["error"]["code"] == "caller_not_allowed"


def test_agent_runtime_may_search() -> None:
    harness = Harness()

    assert harness.search("pool", caller="agent-runtime").status_code == 200


def test_v1_routes_require_a_valid_token_and_context() -> None:
    harness = Harness()
    headers = harness.headers("dotnet-api")

    wrong_token = harness.client.post(
        "/v1/search", headers={**headers, "Authorization": "Bearer worker-to-rag"}, json={"query": "x"}
    )
    missing = harness.client.post(
        "/v1/search",
        headers={key: value for key, value in headers.items() if key not in ("X-Tenant-Id", "Idempotency-Key")},
        json={"query": "x"},
    )
    bad_tenant = harness.client.post(
        "/v1/search", headers={**headers, "X-Tenant-Id": "not-a-uuid"}, json={"query": "x"}
    )

    assert wrong_token.status_code == 401
    assert missing.status_code == 400
    assert set(missing.json()["missing_headers"]) == {"X-Tenant-Id", "Idempotency-Key"}
    assert bad_tenant.status_code == 400
    assert bad_tenant.json()["error"]["code"] == "invalid_tenant"


def test_a_caller_with_an_unconfigured_token_is_rejected() -> None:
    harness = Harness(settings=make_settings(dotnet_api_to_rag_token=None))

    response = harness.search("pool")

    assert response.status_code == 401


def test_service_errors_serialize_with_the_documented_shape() -> None:
    error = RagServiceError(422, "encrypted_pdf", "The PDF is encrypted.")

    assert error.to_body() == {
        "error": {"code": "encrypted_pdf", "message": "The PDF is encrypted.", "retryable": False}
    }
