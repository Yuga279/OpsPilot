from functools import lru_cache
from pathlib import Path
from typing import Literal

from pydantic import Field, PrivateAttr, SecretStr, model_validator
from pydantic_settings import BaseSettings, SettingsConfigDict

from opspilot_rag.faults import FaultPlan

_SERVICE_ROOT = Path(__file__).resolve().parents[1]
FAULT_TARGETS = frozenset({"embedding", "pinecone"})
FAKE_EMBEDDING_DIMENSION = 768


class Settings(BaseSettings):
    model_config = SettingsConfigDict(
        env_file=_SERVICE_ROOT / ".env",
        env_file_encoding="utf-8",
        env_ignore_empty=True,
    )

    # Anything but development or test is treated as production: test-only features refuse to start.
    environment: Literal["development", "test", "production"] = "production"
    metrics_enabled: bool | None = None  # default: on in development and test, off otherwise
    # Traces and logs go to this OTLP gRPC endpoint when set, e.g. http://localhost:4317 for local Alloy (ADR 0034).
    otel_exporter_otlp_endpoint: str | None = None
    fault_injection: str | None = None  # ADR 0015, e.g. "embedding=status_429:1;pinecone=unavailable:3"
    # "fake" uses the offline hashing embedder, "memory" a process-local vector store (tests, keyless CI).
    vector_store: Literal["pinecone", "memory"] = "pinecone"

    embedding_provider: Literal["gemini", "openrouter", "fake"] = "gemini"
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

    _fault_plan: FaultPlan | None = PrivateAttr(default=None)

    @model_validator(mode="after")
    def _refuse_test_only_features_in_production(self) -> "Settings":
        plan = FaultPlan.parse(self.fault_injection, FAULT_TARGETS)  # also rejects a malformed value
        if self.environment == "production":
            if plan:
                raise ValueError("FAULT_INJECTION must not be set when ENVIRONMENT is production.")
            if self.embedding_provider == "fake":
                raise ValueError("EMBEDDING_PROVIDER=fake must not be used when ENVIRONMENT is production.")
            if self.vector_store == "memory":
                raise ValueError("VECTOR_STORE=memory must not be used when ENVIRONMENT is production.")
        if self.embedding_provider == "fake":
            # The fake embedder needs no model or key; give it a dimension and identity of its own.
            self.embedding_dimension = self.embedding_dimension or FAKE_EMBEDDING_DIMENSION
            self.pinecone_index_embedding_identity = self.pinecone_index_embedding_identity or (
                self.active_embedding_identity
            )
        if self.vector_store == "memory":
            self.pinecone_index_name = self.pinecone_index_name or "memory"
        return self

    @property
    def fault_plan(self) -> FaultPlan:
        """One plan per settings object, so each injected fault is consumed once."""
        if self._fault_plan is None:
            self._fault_plan = FaultPlan.parse(self.fault_injection, FAULT_TARGETS)
        return self._fault_plan

    @property
    def metrics_active(self) -> bool:
        if self.metrics_enabled is not None:
            return self.metrics_enabled
        return self.environment in ("development", "test")

    @property
    def active_embedding_model(self) -> str | None:
        if self.embedding_provider == "fake":
            return "hashing"
        if self.embedding_provider == "gemini":
            return self.gemini_embedding_model
        return self.openrouter_embedding_model

    @property
    def active_embedding_api_key(self) -> SecretStr | None:
        if self.embedding_provider == "fake":
            return None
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
