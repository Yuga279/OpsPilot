from functools import lru_cache
from pathlib import Path
from typing import Literal

from pydantic import SecretStr
from pydantic_settings import BaseSettings, SettingsConfigDict

_SERVICE_ROOT = Path(__file__).resolve().parents[1]


class Settings(BaseSettings):
    model_config = SettingsConfigDict(
        env_file=_SERVICE_ROOT / ".env",
        env_file_encoding="utf-8",
        env_ignore_empty=True,
    )

    embedding_provider: Literal["gemini", "openrouter"] = "gemini"
    openrouter_base_url: str = "https://openrouter.ai/api/v1"
    openrouter_api_key: SecretStr | None = None
    openrouter_embedding_model: str | None = None
    gemini_api_key: SecretStr | None = None
    gemini_embedding_model: str | None = None
    pinecone_api_key: SecretStr | None = None
    pinecone_index_name: str | None = None
    agent_runtime_to_rag_token: SecretStr | None = None
    dotnet_worker_to_rag_token: SecretStr | None = None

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


@lru_cache
def get_settings() -> Settings:
    return Settings()
