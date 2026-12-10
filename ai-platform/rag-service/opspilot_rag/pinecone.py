from urllib.parse import quote

import httpx

from opspilot_rag.settings import Settings


class PineconeIndexValidationError(RuntimeError):
    pass


async def validate_pinecone_index(
    configuration: Settings,
    client: httpx.AsyncClient,
) -> None:
    if configuration.pinecone_api_key is None or configuration.pinecone_index_name is None:
        raise PineconeIndexValidationError("Pinecone credentials and index name must be configured.")

    try:
        response = await client.get(
            f"https://api.pinecone.io/indexes/{quote(configuration.pinecone_index_name, safe='')}",
            headers={
                "Api-Key": configuration.pinecone_api_key.get_secret_value(),
                "X-Pinecone-Api-Version": "2026-07",
            },
        )
        response.raise_for_status()
    except httpx.HTTPStatusError as error:
        raise PineconeIndexValidationError(
            f"Pinecone describe returned HTTP {error.response.status_code}."
        ) from error
    except httpx.RequestError as error:
        raise PineconeIndexValidationError("Pinecone index could not be reached.") from error

    try:
        index = response.json()
    except ValueError as error:
        raise PineconeIndexValidationError("Pinecone returned an invalid index description.") from error

    if not isinstance(index, dict) or index.get("name") != configuration.pinecone_index_name:
        raise PineconeIndexValidationError("Pinecone returned a different index than configured.")
    status = index.get("status")
    if not isinstance(status, dict) or not status.get("ready", False):
        raise PineconeIndexValidationError("Configured Pinecone index is not ready.")

    schema = index.get("schema")
    fields = schema.get("fields") if isinstance(schema, dict) else None
    embedding_field = fields.get("embedding") if isinstance(fields, dict) else None
    if not isinstance(embedding_field, dict):
        raise PineconeIndexValidationError("Configured index does not expose a dense embedding field.")
    if (
        embedding_field.get("type") != "dense_vector"
        or embedding_field.get("dimension") != configuration.embedding_dimension
        or embedding_field.get("metric") != "cosine"
    ):
        raise PineconeIndexValidationError(
            "Pinecone dense-vector schema differs from the configured embedding dimension or metric."
        )
