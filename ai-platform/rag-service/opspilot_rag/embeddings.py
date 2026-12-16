"""Embedding clients for the single active embedding identity (ADR 0004).

There is no provider fallback: a provider failure is retried by the caller
or fails the request; it never switches to another model.
"""

import asyncio
import hashlib
import math
import re
from collections.abc import Sequence
from typing import Any, Literal, Protocol

import httpx

from opspilot_rag.errors import (
    dimension_mismatch,
    provider_rate_limited,
    provider_rejected,
    provider_unavailable,
)
from opspilot_rag.faults import FaultTransport
from opspilot_rag.settings import Settings

InputType = Literal["query", "document"]

_GEMINI_BASE_URL = "https://generativelanguage.googleapis.com/v1beta/models"
_GEMINI_TASK_TYPES: dict[InputType, str] = {
    "query": "RETRIEVAL_QUERY",
    "document": "RETRIEVAL_DOCUMENT",
}


class EmbeddingError(RuntimeError):
    pass


class Embedder(Protocol):
    @property
    def identity(self) -> str: ...

    async def embed(self, texts: Sequence[str], *, input_type: InputType) -> list[list[float]]: ...


def _check_configuration(configuration: Settings) -> None:
    if configuration.embedding_dimension is None or configuration.active_embedding_model is None:
        raise EmbeddingError("Embedding model and output dimension must be configured.")
    if configuration.active_embedding_identity != configuration.pinecone_index_embedding_identity:
        raise EmbeddingError("Active embedding identity does not match the configured Pinecone index.")
    api_key = configuration.active_embedding_api_key
    if api_key is None or not api_key.get_secret_value().strip():
        raise EmbeddingError("The selected embedding provider API key is not configured.")


def _validate_vector(values: Any, dimension: int) -> list[float]:
    if not isinstance(values, list) or len(values) != dimension:
        actual_dimension = len(values) if isinstance(values, list) else None
        raise EmbeddingError(
            f"Embedding dimension mismatch: expected {dimension}, received {actual_dimension}."
        )
    if any(
        isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value)
        for value in values
    ):
        raise EmbeddingError("Embedding response contains a non-finite or non-numeric value.")
    return [float(value) for value in values]


async def embed_text(
    text: str,
    configuration: Settings,
    client: httpx.AsyncClient,
) -> list[float]:
    """Embed one query text. Raises EmbeddingError on configuration or response problems."""
    if not text.strip():
        raise ValueError("Text to embed must not be empty.")
    _check_configuration(configuration)
    payloads = await _request_embeddings([text], "query", configuration, client)
    return _validate_vector(payloads[0] if payloads else None, configuration.embedding_dimension or 0)


async def _request_embeddings(
    texts: Sequence[str],
    input_type: InputType,
    configuration: Settings,
    client: httpx.AsyncClient,
) -> list[Any]:
    api_key = configuration.active_embedding_api_key
    assert api_key is not None
    model = configuration.active_embedding_model
    if configuration.embedding_provider == "gemini":
        if len(texts) == 1:
            response = await client.post(
                f"{_GEMINI_BASE_URL}/{model}:embedContent",
                headers={"x-goog-api-key": api_key.get_secret_value()},
                json={
                    "content": {"parts": [{"text": texts[0]}]},
                    "taskType": _GEMINI_TASK_TYPES[input_type],
                    "outputDimensionality": configuration.embedding_dimension,
                },
            )
            response.raise_for_status()
            payload: Any = response.json()
            embedding = payload.get("embedding") if isinstance(payload, dict) else None
            return [embedding.get("values") if isinstance(embedding, dict) else None]

        response = await client.post(
            f"{_GEMINI_BASE_URL}/{model}:batchEmbedContents",
            headers={"x-goog-api-key": api_key.get_secret_value()},
            json={
                "requests": [
                    {
                        "model": f"models/{model}",
                        "content": {"parts": [{"text": text}]},
                        "taskType": _GEMINI_TASK_TYPES[input_type],
                        "outputDimensionality": configuration.embedding_dimension,
                    }
                    for text in texts
                ]
            },
        )
        response.raise_for_status()
        payload = response.json()
        embeddings = payload.get("embeddings") if isinstance(payload, dict) else None
        if not isinstance(embeddings, list):
            return []
        return [item.get("values") if isinstance(item, dict) else None for item in embeddings]

    response = await client.post(
        f"{configuration.openrouter_base_url.rstrip('/')}/embeddings",
        headers={"Authorization": f"Bearer {api_key.get_secret_value()}"},
        json={
            "model": model,
            "input": texts[0] if len(texts) == 1 else list(texts),
            "dimensions": configuration.embedding_dimension,
        },
    )
    response.raise_for_status()
    payload = response.json()
    data = payload.get("data") if isinstance(payload, dict) else None
    if not isinstance(data, list):
        return []
    ordered = sorted(
        (item for item in data if isinstance(item, dict)),
        key=lambda item: item.get("index", 0) if isinstance(item.get("index"), int) else 0,
    )
    return [item.get("embedding") for item in ordered]


class ProviderEmbedder:
    """Batched embedding client for the configured provider and model."""

    def __init__(self, configuration: Settings, client: httpx.AsyncClient | None = None) -> None:
        self._configuration = configuration
        self._client = client

    @property
    def identity(self) -> str:
        return self._configuration.active_embedding_identity or ""

    async def embed(self, texts: Sequence[str], *, input_type: InputType) -> list[list[float]]:
        if not texts:
            return []
        try:
            _check_configuration(self._configuration)
        except EmbeddingError as error:
            if "does not match" in str(error):
                raise dimension_mismatch(str(error)) from error
            # Missing configuration can be fixed without changing the request.
            raise provider_unavailable(str(error)) from error

        dimension = self._configuration.embedding_dimension or 0
        batch_size = self._configuration.embedding_batch_size
        vectors: list[list[float]] = []
        client = self._client or self._new_client()
        try:
            for start in range(0, len(texts), batch_size):
                if start and self._configuration.embedding_batch_delay_seconds:
                    await asyncio.sleep(self._configuration.embedding_batch_delay_seconds)
                batch = list(texts[start : start + batch_size])
                payloads = await self._call(batch, input_type, client)
                if len(payloads) != len(batch):
                    raise provider_unavailable("The embedding provider returned an incomplete batch.")
                for payload in payloads:
                    try:
                        vectors.append(_validate_vector(payload, dimension))
                    except EmbeddingError as error:
                        if "dimension mismatch" in str(error):
                            raise dimension_mismatch(str(error)) from error
                        raise provider_unavailable(str(error)) from error
        finally:
            if self._client is None:
                await client.aclose()
        return vectors

    def _new_client(self) -> httpx.AsyncClient:
        plan = self._configuration.fault_plan
        transport = FaultTransport("embedding", plan) if plan.has("embedding") else None  # ADR 0015
        return httpx.AsyncClient(timeout=self._configuration.embedding_timeout_seconds, transport=transport)

    async def _call(
        self, batch: list[str], input_type: InputType, client: httpx.AsyncClient
    ) -> list[Any]:
        try:
            return await _request_embeddings(batch, input_type, self._configuration, client)
        except httpx.HTTPStatusError as error:
            status = error.response.status_code
            if status == 429:
                raise provider_rate_limited() from error
            if status >= 500 or status == 408:
                raise provider_unavailable() from error
            raise provider_rejected(status) from error
        except httpx.TimeoutException as error:
            raise provider_unavailable("The embedding provider timed out.") from error
        except httpx.RequestError as error:
            raise provider_unavailable("The embedding provider could not be reached.") from error
        except ValueError as error:
            raise provider_unavailable("The embedding provider returned invalid JSON.") from error


_WORD = re.compile(r"[a-z0-9]+")


class HashingEmbedder:
    """Deterministic, offline bag-of-words embedder for tests and pipeline checks.

    It is not a semantic model: results from it never count as a retrieval
    quality measurement.
    """

    def __init__(self, dimension: int, identity: str | None = None) -> None:
        if dimension <= 0:
            raise ValueError("dimension must be positive.")
        self._dimension = dimension
        self._identity = identity or f"offline/hashing/{dimension}/v1"

    @property
    def identity(self) -> str:
        return self._identity

    async def embed(self, texts: Sequence[str], *, input_type: InputType) -> list[list[float]]:
        return [self._vector(text) for text in texts]

    def _vector(self, text: str) -> list[float]:
        values = [0.0] * self._dimension
        words = _WORD.findall(text.lower())
        features = words + [f"{a}_{b}" for a, b in zip(words, words[1:])]
        for feature in features:
            digest = hashlib.sha256(feature.encode("utf-8")).digest()
            position = int.from_bytes(digest[:4], "big") % self._dimension
            values[position] += 1.0 if digest[4] & 1 else -1.0
        norm = math.sqrt(sum(value * value for value in values))
        if norm == 0:
            values[0] = 1.0
            return values
        return [value / norm for value in values]
