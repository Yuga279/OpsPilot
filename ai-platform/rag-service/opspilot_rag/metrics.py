"""Prometheus metrics of the RAG service (names and labels: docs/operations/metrics.md).

One registry per app. Label values are bounded; never put tenant or document
IDs, queries or error messages into a label.
"""

import time
from collections.abc import Iterator, Sequence
from contextlib import contextmanager

from prometheus_client import CollectorRegistry, Histogram

from opspilot_rag.errors import RagServiceError

_BUCKETS = (0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60)


def outcome_of(error: BaseException) -> str:
    """A short, bounded outcome code for a failure."""
    if isinstance(error, RagServiceError):
        if error.code == "provider_rate_limited" or error.status_code == 429:
            return "rate_limited"
        if "timed out" in error.message:
            return "timeout"
        if error.status_code == 503:
            return "unavailable"
        if error.status_code < 500:
            return "rejected"
        return "failed"
    return "failed"


class RagMetrics:
    def __init__(self, registry: CollectorRegistry | None = None) -> None:
        self.registry = registry or CollectorRegistry()
        self.http = Histogram(
            "http_server_request_duration_seconds",
            "Duration of inbound HTTP requests.",
            ["http_request_method", "http_route", "http_response_status_code"],
            registry=self.registry,
        )
        self.operation = Histogram(
            "opspilot_rag_operation_duration_seconds",
            "Duration of a RAG operation.",
            ["operation", "outcome"],
            buckets=_BUCKETS,
            registry=self.registry,
        )
        self.embedding = Histogram(
            "opspilot_embedding_request_duration_seconds",
            "Duration of one embedding provider call.",
            ["provider", "outcome"],
            buckets=_BUCKETS,
            registry=self.registry,
        )
        self.vector_store = Histogram(
            "opspilot_vector_store_request_duration_seconds",
            "Duration of one Pinecone call.",
            ["operation", "outcome"],
            buckets=_BUCKETS,
            registry=self.registry,
        )

    @contextmanager
    def time_operation(self, operation: str) -> Iterator[None]:
        with _timed(lambda outcome, seconds: self.operation.labels(operation=operation, outcome=outcome).observe(seconds)):
            yield

    @contextmanager
    def time_embedding(self, provider: str) -> Iterator[None]:
        with _timed(lambda outcome, seconds: self.embedding.labels(provider=provider, outcome=outcome).observe(seconds)):
            yield

    @contextmanager
    def time_vector_store(self, operation: str) -> Iterator[None]:
        with _timed(lambda outcome, seconds: self.vector_store.labels(operation=operation, outcome=outcome).observe(seconds)):
            yield


@contextmanager
def _timed(record) -> Iterator[None]:
    started = time.perf_counter()
    try:
        yield
    except BaseException as error:
        record(outcome_of(error), time.perf_counter() - started)
        raise
    record("succeeded", time.perf_counter() - started)


class MeteredEmbedder:
    """Records one embedding observation per embed call (a call may batch several requests)."""

    def __init__(self, inner, metrics: RagMetrics, provider: str) -> None:
        self._inner = inner
        self._metrics = metrics
        self._provider = provider

    @property
    def identity(self) -> str:
        return self._inner.identity

    async def embed(self, texts: Sequence[str], *, input_type):
        with self._metrics.time_embedding(self._provider):
            return await self._inner.embed(texts, input_type=input_type)


class MeteredVectorStore:
    def __init__(self, inner, metrics: RagMetrics) -> None:
        self._inner = inner
        self._metrics = metrics

    async def upsert(self, namespace, records):
        with self._metrics.time_vector_store("upsert"):
            return await self._inner.upsert(namespace, records)

    async def query(self, namespace, vector, top_k, filter):
        with self._metrics.time_vector_store("query"):
            return await self._inner.query(namespace, vector, top_k, filter)

    async def delete(self, namespace, ids):
        with self._metrics.time_vector_store("delete"):
            return await self._inner.delete(namespace, ids)
