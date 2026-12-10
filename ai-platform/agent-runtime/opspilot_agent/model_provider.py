import logging
from collections.abc import Sequence
from dataclasses import dataclass
from typing import Any

import httpx
import openrouter
from langchain_core.runnables import Runnable, RunnableConfig
from langchain_google_genai import ChatGoogleGenerativeAI
from langchain_openrouter import ChatOpenRouter
from openrouter.errors import NoResponseError, OpenRouterError
from openrouter.utils import RetryConfig

from opspilot_agent.settings import Settings, get_settings

logger = logging.getLogger(__name__)

_PRIMARY_TRANSPORT_ERRORS = (
    httpx.TimeoutException,
    httpx.TransportError,
    NoResponseError,
)


@dataclass(frozen=True)
class ModelUsage:
    """Which provider and model actually answered one call."""

    provider: str
    model: str
    fallback: bool = False
    primary_error: str | None = None


def _is_retryable_primary_error(error: Exception) -> bool:
    if isinstance(error, _PRIMARY_TRANSPORT_ERRORS):
        return True
    if isinstance(error, OpenRouterError):
        return error.status_code in (408, 429) or error.status_code >= 500
    return False


class _FallbackRunnable(Runnable[Any, Any]):
    """Primary with an optional fallback; records which model answered."""

    def __init__(
        self,
        primary: Runnable[Any, Any],
        fallback: Runnable[Any, Any] | None,
        primary_model: str,
        fallback_model: str | None,
    ) -> None:
        self._primary = primary
        self._fallback = fallback
        self._primary_model = primary_model
        self._fallback_model = fallback_model

    def invoke(
        self,
        value: Any,
        config: RunnableConfig | None = None,
        **kwargs: Any,
    ) -> Any:
        try:
            return self._primary.invoke(value, config=config, **kwargs)
        except (*_PRIMARY_TRANSPORT_ERRORS, OpenRouterError) as error:
            if self._fallback is None or not _is_retryable_primary_error(error):
                raise
            self._log_fallback(error)
            return self._fallback.invoke(value, config=config, **kwargs)

    async def ainvoke(
        self,
        value: Any,
        config: RunnableConfig | None = None,
        **kwargs: Any,
    ) -> Any:
        result, _ = await self.ainvoke_tracked(value, config, **kwargs)
        return result

    async def ainvoke_tracked(
        self,
        value: Any,
        config: RunnableConfig | None = None,
        **kwargs: Any,
    ) -> tuple[Any, ModelUsage]:
        """Like ainvoke, but also returns the provider and model that answered."""
        try:
            result = await self._primary.ainvoke(value, config=config, **kwargs)
            return result, ModelUsage("openrouter", self._primary_model)
        except (*_PRIMARY_TRANSPORT_ERRORS, OpenRouterError) as error:
            if self._fallback is None or not _is_retryable_primary_error(error):
                raise
            self._log_fallback(error)
            result = await self._fallback.ainvoke(value, config=config, **kwargs)
            return result, ModelUsage(
                "gemini",
                self._fallback_model or "",
                fallback=True,
                primary_error=type(error).__name__,
            )

    def with_structured_output(
        self,
        schema: Any,
        **kwargs: Any,
    ) -> "_FallbackRunnable":
        return self._bind_model_method("with_structured_output", schema, **kwargs)

    def bind_tools(
        self,
        tools: Sequence[Any],
        **kwargs: Any,
    ) -> "_FallbackRunnable":
        return self._bind_model_method("bind_tools", tools, **kwargs)

    def _bind_model_method(self, name: str, *args: Any, **kwargs: Any) -> "_FallbackRunnable":
        primary_method = getattr(self._primary, name, None)
        fallback_method = getattr(self._fallback, name, None) if self._fallback is not None else None
        if not callable(primary_method) or (self._fallback is not None and not callable(fallback_method)):
            raise TypeError(f"Both configured providers must support {name}.")
        return _FallbackRunnable(
            primary_method(*args, **kwargs),
            fallback_method(*args, **kwargs) if fallback_method is not None else None,
            self._primary_model,
            self._fallback_model,
        )

    def _log_fallback(self, error: Exception) -> None:
        logger.warning(
            "OpenRouter had a transient %s; using the configured Gemini fallback model %s.",
            type(error).__name__,
            self._fallback_model,
        )


def _build_openrouter_client(configuration: Settings) -> openrouter.OpenRouter:
    """Build the SDK client ourselves.

    langchain-openrouter treats `timeout` as milliseconds, and with
    `max_retries=0` it passes no retry config, so the SDK falls back to its
    default backoff that retries for up to an hour. An explicit no-retry
    config and a millisecond timeout keep every call bounded and let the
    Gemini fallback run.
    """
    assert configuration.openrouter_api_key is not None
    return openrouter.OpenRouter(
        api_key=configuration.openrouter_api_key.get_secret_value(),
        server_url=configuration.openrouter_base_url,
        timeout_ms=configuration.llm_timeout_seconds * 1000,
        retry_config=RetryConfig("none", None, False),
    )


def create_chat_model(
    configuration: Settings | None = None,
) -> _FallbackRunnable:
    configuration = configuration or get_settings()
    if not configuration.openrouter_api_key or not configuration.openrouter_model:
        raise ValueError("OPENROUTER_API_KEY and OPENROUTER_MODEL must be configured.")

    primary = ChatOpenRouter(
        model=configuration.openrouter_model,
        api_key=configuration.openrouter_api_key.get_secret_value(),
        base_url=configuration.openrouter_base_url,
        timeout=configuration.llm_timeout_seconds * 1000,  # milliseconds
        max_retries=0,
        client=_build_openrouter_client(configuration),
    )
    if not configuration.gemini_fallback_enabled:
        return _FallbackRunnable(primary, None, configuration.openrouter_model, None)

    if not configuration.gemini_api_key or not configuration.gemini_model:
        raise ValueError(
            "GEMINI_API_KEY and GEMINI_MODEL must be configured when Gemini fallback is enabled."
        )

    fallback = ChatGoogleGenerativeAI(
        model=configuration.gemini_model,
        api_key=configuration.gemini_api_key.get_secret_value(),
        request_timeout=configuration.llm_timeout_seconds,
        retries=0,
    )
    return _FallbackRunnable(
        primary, fallback, configuration.openrouter_model, configuration.gemini_model
    )
