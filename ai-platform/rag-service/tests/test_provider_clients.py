"""Wire-format tests for the Pinecone data plane and the batched embedding client."""

import asyncio
import json

import httpx
import pytest
from pydantic import SecretStr

from opspilot_rag.embeddings import HashingEmbedder, ProviderEmbedder
from opspilot_rag.errors import RagServiceError
from opspilot_rag.settings import Settings
from opspilot_rag.vector_store import PineconeVectorStore, VectorRecord, tenant_filter

NAMESPACE = "tenant-11111111-1111-1111-1111-111111111111"


def make_store(handler) -> tuple[PineconeVectorStore, list[httpx.Request]]:
    requests: list[httpx.Request] = []

    def record(request: httpx.Request) -> httpx.Response:
        requests.append(request)
        return handler(request)

    async def host() -> str:
        return "index-abc.svc.pinecone.io"

    store = PineconeVectorStore(
        "pinecone-key", host, lambda: httpx.AsyncClient(transport=httpx.MockTransport(record))
    )
    return store, requests


def test_upsert_sends_documents_with_the_vector_field_and_metadata() -> None:
    store, requests = make_store(lambda request: httpx.Response(202, json={"upserted_count": 1}))

    asyncio.run(store.upsert(NAMESPACE, [VectorRecord("d:1:0", [0.1, 0.2], {"tenant_id": "t", "page": 2})]))

    (request,) = requests
    assert str(request.url) == f"https://index-abc.svc.pinecone.io/namespaces/{NAMESPACE}/documents/upsert"
    assert request.headers["Api-Key"] == "pinecone-key"
    assert request.headers["X-Pinecone-Api-Version"] == "2026-07"
    assert json.loads(request.content) == {
        "documents": [{"_id": "d:1:0", "embedding": [0.1, 0.2], "tenant_id": "t", "page": 2}]
    }


def test_upsert_batches_large_requests() -> None:
    store, requests = make_store(lambda request: httpx.Response(202, json={"upserted_count": 1}))
    records = [VectorRecord(f"d:1:{n}", [0.123456789012345] * 768, {"text": "x" * 4000}) for n in range(200)]

    asyncio.run(store.upsert(NAMESPACE, records))

    assert len(requests) > 1
    assert all(len(request.content) < 2_000_000 for request in requests)
    assert sum(len(json.loads(request.content)["documents"]) for request in requests) == 200


def test_search_sends_a_dense_vector_query_with_the_tenant_filter_and_parses_matches() -> None:
    def handler(request: httpx.Request) -> httpx.Response:
        return httpx.Response(
            200,
            json={
                "matches": [
                    {"_id": "d:1:0", "_score": 0.91, "tenant_id": "t", "text": "passage", "embedding": [1]},
                    {"_id": "d:1:1", "_score": None, "tenant_id": "t"},
                ],
                "namespace": NAMESPACE,
                "usage": {"read_units": 1},
            },
        )

    store, requests = make_store(handler)

    matches = asyncio.run(store.query(NAMESPACE, [0.1, 0.2], 20, tenant_filter("t", ["d"])))

    body = json.loads(requests[0].content)
    assert requests[0].url.path == f"/namespaces/{NAMESPACE}/documents/search"
    assert body == {
        "top_k": 20,
        "score_by": [{"type": "dense_vector", "fields": ["embedding"], "values": [0.1, 0.2]}],
        "filter": {"$and": [{"tenant_id": {"$eq": "t"}}, {"document_id": {"$in": ["d"]}}]},
        "include_fields": ["*"],
    }
    assert [(match.id, match.score) for match in matches] == [("d:1:0", 0.91), ("d:1:1", None)]
    assert matches[0].metadata == {"tenant_id": "t", "text": "passage"}


def test_delete_sends_exact_ids_in_batches_of_1000() -> None:
    store, requests = make_store(lambda request: httpx.Response(202, json={}))

    asyncio.run(store.delete(NAMESPACE, [f"d:1:{n}" for n in range(1500)]))

    assert [len(json.loads(request.content)["ids"]) for request in requests] == [1000, 500]
    assert requests[0].url.path == f"/namespaces/{NAMESPACE}/documents/delete"


@pytest.mark.failure_injection
@pytest.mark.parametrize(
    ("status", "code", "retryable"),
    [(429, "vector_store_unavailable", True), (503, "vector_store_unavailable", True), (400, "vector_store_rejected", False)],
)
def test_pinecone_errors_map_to_typed_errors(status: int, code: str, retryable: bool) -> None:
    store, _ = make_store(lambda request: httpx.Response(status, json={}))

    with pytest.raises(RagServiceError) as raised:
        asyncio.run(store.delete(NAMESPACE, ["d:1:0"]))

    assert (raised.value.code, raised.value.retryable) == (code, retryable)


def gemini_settings(**overrides: object) -> Settings:
    values: dict[str, object] = {
        "_env_file": None,
        "embedding_dimension": 2,
        "gemini_api_key": SecretStr("gemini-key"),
        "gemini_embedding_model": "model",
        "pinecone_index_embedding_identity": "gemini/model/2/v1",
        "embedding_batch_size": 2,
    }
    values.update(overrides)
    return Settings(**values)


def test_document_embeddings_are_batched_with_the_document_task_type() -> None:
    requests: list[dict] = []

    def handler(request: httpx.Request) -> httpx.Response:
        body = json.loads(request.content)
        requests.append(body)
        if request.url.path.endswith("/model:batchEmbedContents"):
            return httpx.Response(200, json={"embeddings": [{"values": [0.1, 0.2]} for _ in body["requests"]]})
        assert request.url.path.endswith("/model:embedContent")
        return httpx.Response(200, json={"embedding": {"values": [0.1, 0.2]}})

    async def run() -> list[list[float]]:
        async with httpx.AsyncClient(transport=httpx.MockTransport(handler)) as client:
            return await ProviderEmbedder(gemini_settings(), client).embed(["a", "b", "c"], input_type="document")

    vectors = asyncio.run(run())

    assert vectors == [[0.1, 0.2]] * 3
    assert len(requests[0]["requests"]) == 2
    assert requests[1]["taskType"] == "RETRIEVAL_DOCUMENT"  # the third text goes as a single call
    assert requests[0]["requests"][0]["taskType"] == "RETRIEVAL_DOCUMENT"
    assert requests[0]["requests"][0]["outputDimensionality"] == 2


@pytest.mark.failure_injection
@pytest.mark.parametrize(
    ("status", "code", "retryable"),
    [(429, "provider_rate_limited", True), (500, "provider_unavailable", True), (403, "provider_rejected", False)],
)
def test_provider_http_errors_map_to_typed_errors(status: int, code: str, retryable: bool) -> None:
    async def run() -> None:
        transport = httpx.MockTransport(lambda request: httpx.Response(status, json={}))
        async with httpx.AsyncClient(transport=transport) as client:
            await ProviderEmbedder(gemini_settings(), client).embed(["a"], input_type="query")

    with pytest.raises(RagServiceError) as raised:
        asyncio.run(run())

    assert (raised.value.code, raised.value.retryable) == (code, retryable)


def test_provider_dimension_mismatch_is_terminal() -> None:
    async def run() -> None:
        transport = httpx.MockTransport(lambda request: httpx.Response(200, json={"embedding": {"values": [0.1]}}))
        async with httpx.AsyncClient(transport=transport) as client:
            await ProviderEmbedder(gemini_settings(), client).embed(["a"], input_type="query")

    with pytest.raises(RagServiceError) as raised:
        asyncio.run(run())

    assert raised.value.code == "dimension_mismatch"
    assert raised.value.status_code == 409


def test_hashing_embedder_is_deterministic_and_normalized() -> None:
    embedder = HashingEmbedder(32)

    first, second = asyncio.run(embedder.embed(["pool exhaustion", "pool exhaustion"], input_type="document"))

    assert first == second
    assert abs(sum(value * value for value in first) - 1.0) < 1e-9
