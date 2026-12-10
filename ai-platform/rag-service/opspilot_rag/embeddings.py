import math
from typing import Any

import httpx

from opspilot_rag.settings import Settings


class EmbeddingError(RuntimeError):
    pass


async def embed_text(
    text: str,
    configuration: Settings,
    client: httpx.AsyncClient,
) -> list[float]:
    if not text.strip():
        raise ValueError("Text to embed must not be empty.")
    if configuration.embedding_dimension is None or configuration.active_embedding_model is None:
        raise EmbeddingError("Embedding model and output dimension must be configured.")
    if configuration.active_embedding_identity != configuration.pinecone_index_embedding_identity:
        raise EmbeddingError("Active embedding identity does not match the configured Pinecone index.")
    api_key = configuration.active_embedding_api_key
    if api_key is None or not api_key.get_secret_value().strip():
        raise EmbeddingError("The selected embedding provider API key is not configured.")

    if configuration.embedding_provider == "gemini":
        url = (
            "https://generativelanguage.googleapis.com/v1beta/models/"
            f"{configuration.active_embedding_model}:embedContent"
        )
        response = await client.post(
            url,
            headers={"x-goog-api-key": api_key.get_secret_value()},
            json={
                "content": {"parts": [{"text": text}]},
                "taskType": "RETRIEVAL_QUERY",
                "outputDimensionality": configuration.embedding_dimension,
            },
        )
        response.raise_for_status()
        payload: Any = response.json()
        embedding = payload.get("embedding") if isinstance(payload, dict) else None
        values = embedding.get("values") if isinstance(embedding, dict) else None
    else:
        response = await client.post(
            f"{configuration.openrouter_base_url.rstrip('/')}/embeddings",
            headers={"Authorization": f"Bearer {api_key.get_secret_value()}"},
            json={
                "model": configuration.active_embedding_model,
                "input": text,
                "dimensions": configuration.embedding_dimension,
            },
        )
        response.raise_for_status()
        payload = response.json()
        data = payload.get("data") if isinstance(payload, dict) else None
        first_result = data[0] if isinstance(data, list) and data else None
        values = first_result.get("embedding") if isinstance(first_result, dict) else None

    if not isinstance(values, list) or len(values) != configuration.embedding_dimension:
        actual_dimension = len(values) if isinstance(values, list) else None
        raise EmbeddingError(
            f"Embedding dimension mismatch: expected {configuration.embedding_dimension}, "
            f"received {actual_dimension}."
        )
    if any(
        isinstance(value, bool)
        or not isinstance(value, (int, float))
        or not math.isfinite(value)
        for value in values
    ):
        raise EmbeddingError("Embedding response contains a non-finite or non-numeric value.")
    return [float(value) for value in values]
