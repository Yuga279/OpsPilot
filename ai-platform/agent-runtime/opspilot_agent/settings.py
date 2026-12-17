from functools import lru_cache
from pathlib import Path
from typing import Literal

from pydantic import PrivateAttr, SecretStr, model_validator
from pydantic_settings import BaseSettings, SettingsConfigDict

from opspilot_agent.faults import FaultPlan

_SERVICE_ROOT = Path(__file__).resolve().parents[1]
FAULT_TARGETS = frozenset({"openrouter", "gemini"})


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
    fault_injection: str | None = None  # ADR 0015, e.g. "openrouter=timeout:2;gemini=status_503:1"
    model_provider: Literal["openrouter", "fake"] = "openrouter"  # "fake" is a deterministic test model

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

    _fault_plan: FaultPlan | None = PrivateAttr(default=None)

    @model_validator(mode="after")
    def _refuse_test_only_features_in_production(self) -> "Settings":
        plan = FaultPlan.parse(self.fault_injection, FAULT_TARGETS)  # also rejects a malformed value
        if self.environment == "production":
            if plan:
                raise ValueError("FAULT_INJECTION must not be set when ENVIRONMENT is production.")
            if self.model_provider == "fake":
                raise ValueError("MODEL_PROVIDER=fake must not be used when ENVIRONMENT is production.")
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


@lru_cache
def get_settings() -> Settings:
    return Settings()
