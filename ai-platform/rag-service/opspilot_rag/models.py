"""Request and response models for the internal /v1 RAG API."""

import re
from typing import Literal
from uuid import UUID

from pydantic import BaseModel, ConfigDict, Field, field_validator

VECTOR_ID_PATTERN = re.compile(
    r"^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}:[1-9][0-9]{0,8}:(0|[1-9][0-9]{0,8})$"
)

ContentType = Literal["text/markdown", "text/plain", "application/pdf"]


class _Strict(BaseModel):
    model_config = ConfigDict(extra="forbid")


class IndexRequest(_Strict):
    document_id: UUID
    version: int = Field(ge=1, le=1_000_000)
    title: str = Field(min_length=1, max_length=300)
    file_name: str = Field(min_length=1, max_length=260)
    content_type: str = Field(min_length=1, max_length=100)
    sha256: str = Field(pattern=r"^[0-9a-fA-F]{64}$")
    content_base64: str = Field(min_length=1)

    @field_validator("sha256")
    @classmethod
    def _lowercase(cls, value: str) -> str:
        return value.lower()


class ChunkingSettings(BaseModel):
    target_tokens: int
    overlap_tokens: int


class ChunkManifestEntry(BaseModel):
    chunk_id: str
    chunk_index: int
    heading_path: str | None
    page: int | None
    content_hash: str
    token_count: int
    text: str


class IndexResponse(BaseModel):
    document_id: str
    version: int
    embedding_identity: str
    index_name: str
    namespace: str
    chunk_count: int
    chunking: ChunkingSettings
    chunks: list[ChunkManifestEntry]


class SearchRequest(_Strict):
    query: str = Field(min_length=1, max_length=2000)
    top_k: int | None = Field(default=None, ge=1, le=20)
    document_ids: list[UUID] | None = Field(default=None, max_length=100)


class SearchResult(BaseModel):
    chunk_id: str
    document_id: str
    version: int
    chunk_index: int
    heading_path: str | None
    page: int | None
    score: float | None
    content_hash: str
    text: str


class SearchResponse(BaseModel):
    embedding_identity: str
    results: list[SearchResult]


class DeleteVectorsRequest(_Strict):
    vector_ids: list[str] = Field(min_length=1, max_length=1000)

    @field_validator("vector_ids")
    @classmethod
    def _valid_ids(cls, values: list[str]) -> list[str]:
        invalid = [value for value in values if not VECTOR_ID_PATTERN.match(value)]
        if invalid:
            raise ValueError("Every vector ID must be '{documentId}:{version}:{chunkIndex}'.")
        return values


class DeleteVectorsResponse(BaseModel):
    namespace: str
    requested: int


class EmbeddingIdentityResponse(BaseModel):
    embedding_identity: str
    provider: str
    model: str
    dimension: int
    metric: Literal["cosine"] = "cosine"
    config_version: str
    index_name: str
    index_compatible: bool
    detail: str | None
