from functools import lru_cache
from pathlib import Path
from typing import Literal

from pydantic import Field, SecretStr
from pydantic_settings import BaseSettings, SettingsConfigDict

_SERVICE_ROOT = Path(__file__).resolve().parents[1]


class Settings(BaseSettings):
    model_config = SettingsConfigDict(
        env_file=_SERVICE_ROOT / ".env",
        env_file_encoding="utf-8",
        env_ignore_empty=True,
    )

    embedding_provider: Literal["gemini", "openrouter"] = "gemini"
    embedding_dimension: int | None = Field(default=None, gt=0)
    embedding_config_version: str = "v1"
    openrouter_base_url: str = "https://openrouter.ai/api/v1"
    openrouter_api_key: SecretStr | None = None
    openrouter_embedding_model: str | None = None
    gemini_api_key: SecretStr | None = None
    gemini_embedding_model: str | None = None
    pinecone_api_key: SecretStr | None = None
    pinecone_index_name: str | None = None
    pinecone_index_embedding_identity: str | None = None
    agent_runtime_to_rag_token: SecretStr | None = None
    dotnet_worker_to_rag_token: SecretStr | None = None
    dotnet_api_to_rag_token: SecretStr | None = None

    # Upload policy caps (ADR 0019). The 10 MB file limit matches the .NET API.
    max_document_bytes: int = Field(default=10 * 1024 * 1024, gt=0)
    max_pdf_pages: int = Field(default=500, gt=0)
    max_extracted_characters: int = Field(default=2_000_000, gt=0)

    # Chunking and retrieval defaults (ADR 0020).
    chunk_target_tokens: int = Field(default=800, ge=50)
    chunk_overlap_tokens: int = Field(default=100, ge=0)
    search_default_top_k: int = Field(default=5, ge=1, le=20)
    search_max_top_k: int = Field(default=20, ge=1, le=100)
    search_overfetch_factor: int = Field(default=4, ge=1, le=20)
    search_max_chunks_per_document: int = Field(default=3, ge=1)

    # Provider batching, kept within the recorded rate limits.
    embedding_batch_size: int = Field(default=16, ge=1, le=100)
    embedding_batch_delay_seconds: float = Field(default=0.0, ge=0.0)
    embedding_timeout_seconds: float = Field(default=30.0, gt=0.0)
    pinecone_timeout_seconds: float = Field(default=30.0, gt=0.0)
    index_validation_cache_seconds: float = Field(default=300.0, ge=0.0)

    @property
    def active_embedding_model(self) -> str | None:
        if self.embedding_provider == "gemini":
            return self.gemini_embedding_model
        return self.openrouter_embedding_model

    @property
    def active_embedding_api_key(self) -> SecretStr | None:
        if self.embedding_provider == "gemini":
            return self.gemini_api_key
        return self.openrouter_api_key

    @property
    def active_embedding_identity(self) -> str | None:
        if self.active_embedding_model is None or self.embedding_dimension is None:
            return None
        return (
            f"{self.embedding_provider}/{self.active_embedding_model}/"
            f"{self.embedding_dimension}/{self.embedding_config_version}"
        )

    def caller_tokens(self) -> dict[str, SecretStr | None]:
        return {
            "agent-runtime": self.agent_runtime_to_rag_token,
            "dotnet-worker": self.dotnet_worker_to_rag_token,
            "dotnet-api": self.dotnet_api_to_rag_token,
        }


@lru_cache
def get_settings() -> Settings:
    return Settings()
