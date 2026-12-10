from functools import lru_cache
from pathlib import Path

from pydantic import SecretStr
from pydantic_settings import BaseSettings, SettingsConfigDict

_SERVICE_ROOT = Path(__file__).resolve().parents[1]


class Settings(BaseSettings):
    model_config = SettingsConfigDict(
        env_file=_SERVICE_ROOT / ".env",
        env_file_encoding="utf-8",
        env_ignore_empty=True,
    )

    openrouter_base_url: str = "https://openrouter.ai/api/v1"
    openrouter_api_key: SecretStr | None = None
    openrouter_model: str | None = None
    gemini_fallback_enabled: bool = True
    gemini_api_key: SecretStr | None = None
    gemini_model: str | None = None
    llm_timeout_seconds: int = 30
    rag_service_url: str = "http://127.0.0.1:8001"
    agent_runtime_to_rag_token: SecretStr | None = None
    dotnet_worker_to_agent_token: SecretStr | None = None
    dotnet_api_url: str = "http://localhost:5270"
    agent_runtime_to_api_token: SecretStr | None = None
    checkpoint_db_path: Path = _SERVICE_ROOT / ".data" / "checkpoints.sqlite"
    llm_node_timeout_seconds: int = 60


@lru_cache
def get_settings() -> Settings:
    return Settings()
