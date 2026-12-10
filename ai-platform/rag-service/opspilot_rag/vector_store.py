"""Vector store adapters: Pinecone document indexes (API 2026-07) and an in-memory store.

Every call names the tenant namespace explicitly; callers derive it from the
trusted tenant ID (ADR 0017).
"""

import json
import math
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass, field
from typing import Any, Protocol
from urllib.parse import quote

import httpx

from opspilot_rag.errors import RagServiceError, vector_store_unavailable

PINECONE_API_VERSION = "2026-07"
VECTOR_FIELD = "embedding"
# Pinecone limits: 1,000 documents and 2 MB per upsert request; 1,000 IDs per delete.
_UPSERT_MAX_DOCUMENTS = 1000
_UPSERT_MAX_BYTES = 1_800_000
_DELETE_MAX_IDS = 1000

MetadataValue = str | int | float | bool | list[str]
Filter = dict[str, Any]


@dataclass(frozen=True)
class VectorRecord:
    id: str
    values: list[float]
    metadata: dict[str, MetadataValue] = field(default_factory=dict)


@dataclass(frozen=True)
class VectorMatch:
    id: str
    score: float | None
    metadata: dict[str, Any]


class VectorStore(Protocol):
    async def upsert(self, namespace: str, records: Sequence[VectorRecord]) -> None: ...

    async def query(
        self, namespace: str, vector: Sequence[float], top_k: int, filter: Filter
    ) -> list[VectorMatch]: ...

    async def delete(self, namespace: str, ids: Sequence[str]) -> None: ...


def tenant_filter(tenant_id: str, document_ids: Sequence[str] | None = None) -> Filter:
    clauses: list[Filter] = [{"tenant_id": {"$eq": tenant_id}}]
    if document_ids:
        clauses.append({"document_id": {"$in": list(document_ids)}})
    return clauses[0] if len(clauses) == 1 else {"$and": clauses}


class PineconeVectorStore:
    def __init__(
        self,
        api_key: str,
        host_provider: Callable[[], Awaitable[str]],
        client_factory: Callable[[], httpx.AsyncClient],
    ) -> None:
        self._api_key = api_key
        self._host_provider = host_provider
        self._client_factory = client_factory

    async def upsert(self, namespace: str, records: Sequence[VectorRecord]) -> None:
        for batch in _upsert_batches(records):
            documents = [
                {"_id": record.id, VECTOR_FIELD: record.values, **record.metadata} for record in batch
            ]
            await self._post(namespace, "upsert", {"documents": documents})

    async def query(
        self, namespace: str, vector: Sequence[float], top_k: int, filter: Filter
    ) -> list[VectorMatch]:
        payload = await self._post(
            namespace,
            "search",
            {
                "top_k": top_k,
                "score_by": [{"type": "dense_vector", "fields": [VECTOR_FIELD], "values": list(vector)}],
                "filter": filter,
                "include_fields": ["*"],
            },
        )
        matches = payload.get("matches") if isinstance(payload, dict) else None
        if not isinstance(matches, list):
            raise vector_store_unavailable("Pinecone returned an invalid search response.")
        results: list[VectorMatch] = []
        for match in matches:
            if not isinstance(match, dict) or not isinstance(match.get("_id"), str):
                continue
            score = match.get("_score")
            metadata = {
                key: value
                for key, value in match.items()
                if not key.startswith("_") and key != VECTOR_FIELD
            }
            results.append(
                VectorMatch(
                    id=match["_id"],
                    score=float(score) if isinstance(score, (int, float)) and math.isfinite(score) else None,
                    metadata=metadata,
                )
            )
        return results

    async def delete(self, namespace: str, ids: Sequence[str]) -> None:
        for start in range(0, len(ids), _DELETE_MAX_IDS):
            await self._post(namespace, "delete", {"ids": list(ids[start : start + _DELETE_MAX_IDS])})

    async def _post(self, namespace: str, operation: str, body: dict[str, Any]) -> Any:
        host = await self._host_provider()
        url = f"https://{host}/namespaces/{quote(namespace, safe='')}/documents/{operation}"
        try:
            async with self._client_factory() as client:
                response = await client.post(
                    url,
                    headers={
                        "Api-Key": self._api_key,
                        "X-Pinecone-Api-Version": PINECONE_API_VERSION,
                    },
                    json=body,
                )
        except httpx.TimeoutException as error:
            raise vector_store_unavailable("Pinecone timed out.") from error
        except httpx.RequestError as error:
            raise vector_store_unavailable("Pinecone could not be reached.") from error

        if response.status_code == 429:
            raise RagServiceError(503, "vector_store_unavailable", "Pinecone rate limit reached.", True)
        if response.status_code >= 500:
            raise vector_store_unavailable(f"Pinecone returned HTTP {response.status_code}.")
        if response.status_code >= 400:
            raise RagServiceError(
                502,
                "vector_store_rejected",
                f"Pinecone rejected the {operation} request (HTTP {response.status_code}).",
            )
        if not response.content:
            return {}
        try:
            return response.json()
        except ValueError as error:
            raise vector_store_unavailable("Pinecone returned invalid JSON.") from error


def _upsert_batches(records: Sequence[VectorRecord]) -> list[list[VectorRecord]]:
    batches: list[list[VectorRecord]] = []
    current: list[VectorRecord] = []
    current_bytes = 0
    for record in records:
        size = len(json.dumps({"_id": record.id, VECTOR_FIELD: record.values, **record.metadata}))
        if current and (
            len(current) >= _UPSERT_MAX_DOCUMENTS or current_bytes + size > _UPSERT_MAX_BYTES
        ):
            batches.append(current)
            current, current_bytes = [], 0
        current.append(record)
        current_bytes += size
    if current:
        batches.append(current)
    return batches


class InMemoryVectorStore:
    """Cosine-similarity store for tests and offline pipeline checks."""

    def __init__(self) -> None:
        self.namespaces: dict[str, dict[str, VectorRecord]] = {}
        self.upsert_calls = 0

    async def upsert(self, namespace: str, records: Sequence[VectorRecord]) -> None:
        self.upsert_calls += 1
        store = self.namespaces.setdefault(namespace, {})
        for record in records:
            store[record.id] = record

    async def query(
        self, namespace: str, vector: Sequence[float], top_k: int, filter: Filter
    ) -> list[VectorMatch]:
        store = self.namespaces.get(namespace, {})
        scored = [
            VectorMatch(id=record.id, score=_cosine(vector, record.values), metadata=dict(record.metadata))
            for record in store.values()
            if _matches(record.metadata, filter)
        ]
        scored.sort(key=lambda match: match.score or 0.0, reverse=True)
        return scored[:top_k]

    async def delete(self, namespace: str, ids: Sequence[str]) -> None:
        store = self.namespaces.get(namespace, {})
        for vector_id in ids:
            store.pop(vector_id, None)


def _cosine(left: Sequence[float], right: Sequence[float]) -> float:
    dot = sum(a * b for a, b in zip(left, right))
    norm = math.sqrt(sum(a * a for a in left)) * math.sqrt(sum(b * b for b in right))
    return dot / norm if norm else 0.0


def _matches(metadata: dict[str, Any], filter: Filter) -> bool:
    for key, condition in filter.items():
        if key == "$and":
            if not all(_matches(metadata, clause) for clause in condition):
                return False
            continue
        value = metadata.get(key)
        if isinstance(condition, dict):
            for operator, expected in condition.items():
                if operator == "$eq" and value != expected:
                    return False
                if operator == "$in" and value not in expected:
                    return False
        elif value != condition:
            return False
    return True
