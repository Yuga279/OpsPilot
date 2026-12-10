"""Indexing, search, and deletion for the active embedding identity."""

import asyncio
import base64
import binascii
import hashlib
import logging
import time
from collections.abc import Awaitable, Callable, Sequence
from datetime import UTC, datetime
from typing import Any
from uuid import UUID

from opspilot_rag.chunking import Chunk, chunk_sections
from opspilot_rag.embeddings import Embedder
from opspilot_rag.errors import RagServiceError, dimension_mismatch, validation_error
from opspilot_rag.models import (
    ChunkingSettings,
    ChunkManifestEntry,
    DeleteVectorsResponse,
    IndexRequest,
    IndexResponse,
    SearchRequest,
    SearchResponse,
    SearchResult,
)
from opspilot_rag.parsing import ParseLimits, parse_document
from opspilot_rag.pinecone import PineconeIndexValidationError
from opspilot_rag.settings import Settings
from opspilot_rag.vector_store import VectorRecord, VectorStore, tenant_filter

logger = logging.getLogger(__name__)

# Pinecone allows 40 KB of filterable metadata per record; keep the chunk text
# well inside it alongside the other fields.
MAX_METADATA_TEXT_BYTES = 30_000
_MAX_QUERY_FETCH = 100

IndexValidator = Callable[[], Awaitable[Any]]


def tenant_namespace(tenant_id: str) -> str:
    """Derive the namespace from a trusted tenant ID; never from client content."""
    try:
        canonical = str(UUID(tenant_id))
    except (ValueError, AttributeError, TypeError) as error:
        raise validation_error("X-Tenant-Id must be a UUID.", "invalid_tenant") from error
    return f"tenant-{canonical}"


def vector_id(document_id: str, version: int, chunk_index: int) -> str:
    return f"{document_id}:{version}:{chunk_index}"


class IndexCompatibility:
    """Caches the result of comparing the index with the active identity (ADR 0004/0017)."""

    def __init__(self, validator: IndexValidator, cache_seconds: float) -> None:
        self._validator = validator
        self._cache_seconds = cache_seconds
        self._checked_at: float | None = None
        self._description: Any = None
        self._lock = asyncio.Lock()

    async def ensure(self) -> Any:
        """Return the index description, or raise 409 (mismatch) / 503 (unavailable)."""
        async with self._lock:
            if self._checked_at is not None and time.monotonic() - self._checked_at < self._cache_seconds:
                return self._description
            try:
                description = await self._validator()
            except PineconeIndexValidationError as error:
                self._checked_at = None
                if error.transient:
                    raise RagServiceError(503, "index_unavailable", str(error), True) from error
                if error.code == "dimension_mismatch":
                    raise dimension_mismatch(str(error)) from error
                raise RagServiceError(502, "vector_store_rejected", str(error)) from error
            self._description = description
            self._checked_at = time.monotonic()
            return description

    async def status(self) -> tuple[bool, str | None]:
        try:
            await self.ensure()
        except RagServiceError as error:
            return False, error.message
        return True, None

    async def host(self) -> str:
        description = await self.ensure()
        host = description.get("host") if isinstance(description, dict) else None
        if not isinstance(host, str) or not host:
            raise RagServiceError(503, "index_unavailable", "The index has no data-plane host.", True)
        return host


class RagService:
    def __init__(
        self,
        settings: Settings,
        embedder: Embedder,
        store: VectorStore,
        compatibility: IndexCompatibility,
    ) -> None:
        self._settings = settings
        self._embedder = embedder
        self._store = store
        self._compatibility = compatibility

    @property
    def compatibility(self) -> IndexCompatibility:
        return self._compatibility

    async def index(self, tenant_id: str, request: IndexRequest) -> IndexResponse:
        namespace = tenant_namespace(tenant_id)
        tenant = namespace.removeprefix("tenant-")
        data = self._decode(request)
        # Parsing and chunking are CPU-bound (pypdf in particular); run them off the event loop so
        # search and health requests keep being served while a large document is processed.
        chunks = await asyncio.to_thread(self._parse_and_chunk, request.content_type, data)
        if not chunks:
            raise RagServiceError(422, "no_text_extracted", "The document contains no extractable text.")

        await self._compatibility.ensure()
        document_id = str(request.document_id)
        vectors = await self._embedder.embed(
            [_embedding_input(request.title, chunk) for chunk in chunks], input_type="document"
        )
        identity = self._embedder.identity
        created_at = datetime.now(UTC).isoformat()
        records = [
            VectorRecord(
                id=vector_id(document_id, request.version, chunk.index),
                values=values,
                metadata=_metadata(tenant, document_id, request.version, chunk, identity, created_at),
            )
            for chunk, values in zip(chunks, vectors, strict=True)
        ]
        try:
            await self._store.upsert(namespace, records)
        except Exception:
            # Upserts go in batches, so earlier batches may have been written. The caller stores no
            # chunk rows for a failed run and could never delete them, so remove them now (best
            # effort; a retry upserts the same deterministic IDs again).
            await self._delete_quietly(namespace, [record.id for record in records])
            raise

        return IndexResponse(
            document_id=document_id,
            version=request.version,
            embedding_identity=identity,
            index_name=self._settings.pinecone_index_name or "",
            namespace=namespace,
            chunk_count=len(chunks),
            chunking=ChunkingSettings(
                target_tokens=self._settings.chunk_target_tokens,
                overlap_tokens=self._settings.chunk_overlap_tokens,
            ),
            chunks=[
                ChunkManifestEntry(
                    chunk_id=vector_id(document_id, request.version, chunk.index),
                    chunk_index=chunk.index,
                    heading_path=chunk.heading_path,
                    page=chunk.page,
                    content_hash=chunk.content_hash,
                    token_count=chunk.token_count,
                    text=chunk.text,
                )
                for chunk in chunks
            ],
        )

    def _parse_and_chunk(self, content_type: str, data: bytes) -> list[Chunk]:
        sections = parse_document(
            content_type,
            data,
            ParseLimits(
                max_pdf_pages=self._settings.max_pdf_pages,
                max_extracted_characters=self._settings.max_extracted_characters,
            ),
        )
        return chunk_sections(
            sections, self._settings.chunk_target_tokens, self._settings.chunk_overlap_tokens
        )

    async def _delete_quietly(self, namespace: str, ids: list[str]) -> None:
        try:
            await self._store.delete(namespace, ids)
        except Exception:  # noqa: BLE001 - cleanup must not mask the original failure
            logger.warning("Could not remove %d vectors after a failed upsert.", len(ids))

    async def search(self, tenant_id: str, request: SearchRequest) -> SearchResponse:
        namespace = tenant_namespace(tenant_id)
        tenant = namespace.removeprefix("tenant-")
        query = request.query.strip()
        if not query:
            raise validation_error("The query must not be blank.")
        top_k = request.top_k or self._settings.search_default_top_k
        if top_k > self._settings.search_max_top_k:
            raise validation_error(f"top_k must be at most {self._settings.search_max_top_k}.")

        await self._compatibility.ensure()
        vector = (await self._embedder.embed([query], input_type="query"))[0]
        document_ids = [str(value) for value in request.document_ids] if request.document_ids else None
        fetch = min(top_k * self._settings.search_overfetch_factor, _MAX_QUERY_FETCH)
        matches = await self._store.query(namespace, vector, fetch, tenant_filter(tenant, document_ids))

        results: list[SearchResult] = []
        seen_hashes: set[str] = set()
        per_document: dict[str, int] = {}
        for match in matches:
            metadata = match.metadata
            if metadata.get("tenant_id") != tenant:
                # Second guard behind the namespace (ADR 0017): never return another tenant's chunk.
                logger.warning("Dropped a search match whose tenant metadata did not match the namespace.")
                continue
            result = _to_result(match.id, match.score, metadata)
            if result is None:
                continue
            dedupe_key = result.content_hash or result.chunk_id
            if dedupe_key in seen_hashes:
                continue
            if per_document.get(result.document_id, 0) >= self._settings.search_max_chunks_per_document:
                continue
            seen_hashes.add(dedupe_key)
            per_document[result.document_id] = per_document.get(result.document_id, 0) + 1
            results.append(result)
            if len(results) >= top_k:
                break
        return SearchResponse(embedding_identity=self._embedder.identity, results=results)

    async def delete(self, tenant_id: str, vector_ids: Sequence[str]) -> DeleteVectorsResponse:
        namespace = tenant_namespace(tenant_id)
        unique_ids = list(dict.fromkeys(vector_ids))
        await self._store.delete(namespace, unique_ids)
        return DeleteVectorsResponse(namespace=namespace, requested=len(unique_ids))

    def _decode(self, request: IndexRequest) -> bytes:
        limit = self._settings.max_document_bytes
        if len(request.content_base64) > (limit * 4) // 3 + 8:
            raise RagServiceError(413, "file_too_large", f"The document exceeds {limit} bytes.")
        try:
            data = base64.b64decode(request.content_base64, validate=True)
        except (binascii.Error, ValueError) as error:
            raise validation_error("content_base64 is not valid base64.") from error
        if len(data) > limit:
            raise RagServiceError(413, "file_too_large", f"The document exceeds {limit} bytes.")
        if hashlib.sha256(data).hexdigest() != request.sha256:
            raise validation_error("The SHA-256 does not match the document bytes.", "sha256_mismatch")
        return data


def _embedding_input(title: str, chunk: Chunk) -> str:
    header = f"{title}\n{chunk.heading_path}" if chunk.heading_path else title
    return f"{header}\n\n{chunk.text}"


def _metadata(
    tenant: str,
    document_id: str,
    version: int,
    chunk: Chunk,
    identity: str,
    created_at: str,
) -> dict[str, Any]:
    metadata: dict[str, Any] = {
        "tenant_id": tenant,
        "document_id": document_id,
        "version": version,
        "chunk_index": chunk.index,
        "content_hash": chunk.content_hash,
        "embedding_identity": identity,
        "created_at": created_at,
        # Reserved for document-level access control (ADR 0020); tenant-wide in the MVP.
        "visibility": "tenant",
        "text": _truncate_utf8(chunk.text, MAX_METADATA_TEXT_BYTES),
    }
    if chunk.heading_path:
        metadata["heading"] = chunk.heading_path
    if chunk.page is not None:
        metadata["page"] = chunk.page
    return metadata


def _truncate_utf8(text: str, max_bytes: int) -> str:
    encoded = text.encode("utf-8")
    if len(encoded) <= max_bytes:
        return text
    return encoded[:max_bytes].decode("utf-8", errors="ignore")


def _to_result(match_id: str, score: float | None, metadata: dict[str, Any]) -> SearchResult | None:
    try:
        document_id, version, chunk_index = match_id.split(":")
        page = metadata.get("page")
        return SearchResult(
            chunk_id=match_id,
            document_id=document_id,
            version=int(version),
            chunk_index=int(chunk_index),
            heading_path=metadata.get("heading") or None,
            page=int(page) if isinstance(page, (int, float)) else None,
            score=score,
            content_hash=str(metadata.get("content_hash") or ""),
            text=str(metadata.get("text") or ""),
        )
    except (ValueError, TypeError):
        logger.warning("Dropped a search match with an unexpected ID or metadata.")
        return None
