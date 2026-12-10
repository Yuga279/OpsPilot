from urllib.parse import quote

import httpx

from opspilot_rag.settings import Settings


class PineconeIndexValidationError(RuntimeError):
    """The configured index cannot be used.

    ``transient`` is true when the index may become usable without a
    configuration change (unreachable, rate limited, or not ready yet).
    ``code`` is the RAG error code for a permanent failure: ``dimension_mismatch``
    when the schema differs from the identity, else ``vector_store_rejected``
    (bad key, missing index, unusable description).
    """

    def __init__(
        self, message: str, *, transient: bool = False, code: str = "vector_store_rejected"
    ) -> None:
        super().__init__(message)
        self.transient = transient
        self.code = code


async def validate_pinecone_index(
    configuration: Settings,
    client: httpx.AsyncClient,
) -> dict:
    """Describe the configured index and verify it matches the active identity.

    Returns the index description (including its data-plane ``host``).
    """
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
        status_code = error.response.status_code
        raise PineconeIndexValidationError(
            f"Pinecone describe returned HTTP {status_code}.",
            transient=status_code == 429 or status_code >= 500,
        ) from error
    except httpx.RequestError as error:
        raise PineconeIndexValidationError(
            "Pinecone index could not be reached.", transient=True
        ) from error

    try:
        index = response.json()
    except ValueError as error:
        raise PineconeIndexValidationError(
            "Pinecone returned an invalid index description.", transient=True
        ) from error

    if not isinstance(index, dict) or index.get("name") != configuration.pinecone_index_name:
        raise PineconeIndexValidationError("Pinecone returned a different index than configured.")
    status = index.get("status")
    if not isinstance(status, dict) or not status.get("ready", False):
        raise PineconeIndexValidationError("Configured Pinecone index is not ready.", transient=True)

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
            "Pinecone dense-vector schema differs from the configured embedding dimension or metric.",
            code="dimension_mismatch",
        )
    host = index.get("host")
    if not isinstance(host, str) or not host.strip():
        raise PineconeIndexValidationError("Pinecone index description has no data-plane host.")
    return index
