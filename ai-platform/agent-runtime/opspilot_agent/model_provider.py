import logging
from collections.abc import Sequence
from typing import Any

import httpx
from langchain_core.runnables import Runnable, RunnableConfig
from langchain_google_genai import ChatGoogleGenerativeAI
from langchain_openrouter import ChatOpenRouter
from openrouter.errors import NoResponseError, OpenRouterError

from opspilot_agent.settings import Settings, get_settings

logger = logging.getLogger(__name__)

_PRIMARY_TRANSPORT_ERRORS = (
    httpx.TimeoutException,
    httpx.TransportError,
    NoResponseError,
)


def _is_retryable_primary_error(error: Exception) -> bool:
    if isinstance(error, _PRIMARY_TRANSPORT_ERRORS):
        return True
    if isinstance(error, OpenRouterError):
        return error.status_code in (408, 429) or error.status_code >= 500
    return False


class _FallbackRunnable(Runnable[Any, Any]):
    def __init__(
        self,
        primary: Runnable[Any, Any],
        fallback: Runnable[Any, Any],
        fallback_model: str,
    ) -> None:
        self._primary = primary
        self._fallback = fallback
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
            if not _is_retryable_primary_error(error):
                raise
            self._log_fallback(error)
            return self._fallback.invoke(value, config=config, **kwargs)

    async def ainvoke(
        self,
        value: Any,
        config: RunnableConfig | None = None,
        **kwargs: Any,
    ) -> Any:
        try:
            return await self._primary.ainvoke(value, config=config, **kwargs)
        except (*_PRIMARY_TRANSPORT_ERRORS, OpenRouterError) as error:
            if not _is_retryable_primary_error(error):
                raise
            self._log_fallback(error)
            return await self._fallback.ainvoke(value, config=config, **kwargs)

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
        fallback_method = getattr(self._fallback, name, None)
        if not callable(primary_method) or not callable(fallback_method):
            raise TypeError(f"Both configured providers must support {name}.")
        return _FallbackRunnable(
            primary_method(*args, **kwargs),
            fallback_method(*args, **kwargs),
            self._fallback_model,
        )

    def _log_fallback(self, error: Exception) -> None:
        logger.warning(
            "OpenRouter had a transient %s; using the configured Gemini fallback model %s.",
            type(error).__name__,
            self._fallback_model,
        )


def create_chat_model(
    configuration: Settings | None = None,
) -> ChatOpenRouter | _FallbackRunnable:
    configuration = configuration or get_settings()
    if not configuration.openrouter_api_key or not configuration.openrouter_model:
        raise ValueError("OPENROUTER_API_KEY and OPENROUTER_MODEL must be configured.")

    primary = ChatOpenRouter(
        model=configuration.openrouter_model,
        api_key=configuration.openrouter_api_key.get_secret_value(),
        base_url=configuration.openrouter_base_url,
        timeout=configuration.llm_timeout_seconds,
        max_retries=0,
    )
    if not configuration.gemini_fallback_enabled:
        return primary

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
    return _FallbackRunnable(primary, fallback, configuration.gemini_model)
