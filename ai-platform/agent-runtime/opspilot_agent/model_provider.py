import logging
import time
from collections.abc import Sequence
from contextvars import ContextVar
from dataclasses import dataclass
from typing import Any, Protocol

import httpx
import openrouter
from langchain_core.callbacks import BaseCallbackHandler
from langchain_core.exceptions import OutputParserException
from langchain_core.runnables import Runnable, RunnableConfig
from langchain_google_genai import ChatGoogleGenerativeAI
from langchain_openrouter import ChatOpenRouter
from openrouter.errors import NoResponseError, OpenRouterError
from openrouter.utils import RetryConfig
from pydantic import ValidationError

from opspilot_agent.faults import FaultTransport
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


# The graph step (or "narrative" for reports) the current model call belongs to; metric label only.
CURRENT_STEP: ContextVar[str] = ContextVar("llm_step", default="unknown")


class ModelObserver(Protocol):
    def observe_llm_request(self, provider: str, model: str, step: str, outcome: str, seconds: float) -> None: ...

    def add_llm_tokens(self, provider: str, model: str, input_tokens: int, output_tokens: int) -> None: ...

    def count_llm_fallback(self, step: str, reason: str) -> None: ...


class ModelHooks:
    """Shared by a model and the runnables derived from it, so an observer can be attached later."""

    def __init__(self) -> None:
        self.observer: ModelObserver | None = None

    def request(self, provider: str, model: str, step: str, outcome: str, seconds: float) -> None:
        if self.observer is not None:
            self.observer.observe_llm_request(provider, model, step, outcome, seconds)

    def tokens(self, provider: str, model: str, usage: "_UsageCollector") -> None:
        if self.observer is not None and (usage.input_tokens or usage.output_tokens):
            self.observer.add_llm_tokens(provider, model, usage.input_tokens, usage.output_tokens)

    def fallback(self, step: str, reason: str) -> None:
        if self.observer is not None:
            self.observer.count_llm_fallback(step, reason)


def attach_observer(model: Any, observer: ModelObserver) -> None:
    """Start reporting model metrics to the observer (a no-op for other kinds of model)."""
    if isinstance(model, _FallbackRunnable):
        model.hooks.observer = observer


class _UsageCollector(BaseCallbackHandler):
    """Adds up the token usage that LangChain chat models report with each response."""

    def __init__(self) -> None:
        self.input_tokens = 0
        self.output_tokens = 0

    def on_llm_end(self, response: Any, **kwargs: Any) -> None:
        found = False
        for generations in getattr(response, "generations", []) or []:
            for generation in generations:
                usage = getattr(getattr(generation, "message", None), "usage_metadata", None)
                if isinstance(usage, dict):
                    self.input_tokens += int(usage.get("input_tokens") or 0)
                    self.output_tokens += int(usage.get("output_tokens") or 0)
                    found = True
        if not found:
            usage = (getattr(response, "llm_output", None) or {}).get("token_usage")
            if isinstance(usage, dict):
                self.input_tokens += int(usage.get("prompt_tokens") or usage.get("input_tokens") or 0)
                self.output_tokens += int(usage.get("completion_tokens") or usage.get("output_tokens") or 0)


def _with_usage_callback(config: RunnableConfig | None, collector: _UsageCollector) -> RunnableConfig:
    merged: dict[str, Any] = dict(config or {})
    existing = merged.get("callbacks")
    if existing is None:
        merged["callbacks"] = [collector]
    elif isinstance(existing, list):
        merged["callbacks"] = [*existing, collector]
    else:  # a callback manager
        manager = existing.copy()
        manager.add_handler(collector, inherit=True)
        merged["callbacks"] = manager
    return merged  # type: ignore[return-value]


def _status_of(error: Exception) -> int | None:
    for name in ("status_code", "code"):
        value = getattr(error, name, None)
        if isinstance(value, int) and 100 <= value <= 599:
            return value
    response = getattr(error, "response", None)
    value = getattr(response, "status_code", None)
    return value if isinstance(value, int) else None


def _classify_error(error: Exception) -> str:
    """A short, bounded outcome code for a failed model call."""
    if isinstance(error, httpx.TimeoutException):
        return "timeout"
    status = _status_of(error)
    if status in (408, 504):
        return "timeout"
    if status == 429:
        return "rate_limited"
    if status is not None and status >= 500:
        return "unavailable"
    if isinstance(error, (httpx.TransportError, NoResponseError)):
        return "unavailable"
    if status is not None and 400 <= status < 500:
        return "rejected"
    if isinstance(error, (ValidationError, OutputParserException)):
        return "invalid_output"
    return "failed"


def _fallback_reason(error: Exception) -> str:
    outcome = _classify_error(error)
    return outcome if outcome in ("timeout", "rate_limited") else "unavailable"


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
        *,
        primary_provider: str = "openrouter",
        hooks: ModelHooks | None = None,
    ) -> None:
        self._primary = primary
        self._fallback = fallback
        self._primary_model = primary_model
        self._fallback_model = fallback_model
        self._primary_provider = primary_provider
        self.hooks = hooks or ModelHooks()

    async def _timed_call(
        self,
        runnable: Runnable[Any, Any],
        provider: str,
        model: str,
        value: Any,
        config: RunnableConfig | None,
        kwargs: dict[str, Any],
    ) -> Any:
        step = CURRENT_STEP.get()
        collector = _UsageCollector()
        started = time.perf_counter()
        try:
            result = await runnable.ainvoke(value, config=_with_usage_callback(config, collector), **kwargs)
        except Exception as error:
            self.hooks.request(provider, model, step, _classify_error(error), time.perf_counter() - started)
            raise
        self.hooks.request(provider, model, step, "succeeded", time.perf_counter() - started)
        self.hooks.tokens(provider, model, collector)
        return result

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
            result = await self._timed_call(
                self._primary, self._primary_provider, self._primary_model, value, config, kwargs
            )
            return result, ModelUsage(self._primary_provider, self._primary_model)
        except (*_PRIMARY_TRANSPORT_ERRORS, OpenRouterError) as error:
            if self._fallback is None or not _is_retryable_primary_error(error):
                raise
            self._log_fallback(error)
            self.hooks.fallback(CURRENT_STEP.get(), _fallback_reason(error))
            result = await self._timed_call(
                self._fallback, "gemini", self._fallback_model or "", value, config, kwargs
            )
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
            primary_provider=self._primary_provider,
            hooks=self.hooks,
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
    clients: dict[str, Any] = {}
    if configuration.fault_plan.has("openrouter"):  # test and development only (ADR 0015)
        transport = FaultTransport("openrouter", configuration.fault_plan)
        clients = {
            "client": httpx.Client(transport=transport),
            "async_client": httpx.AsyncClient(transport=transport),
        }
    return openrouter.OpenRouter(
        api_key=configuration.openrouter_api_key.get_secret_value(),
        server_url=configuration.openrouter_base_url,
        timeout_ms=configuration.llm_timeout_seconds * 1000,
        retry_config=RetryConfig("none", None, False),
        **clients,
    )


def create_chat_model(
    configuration: Settings | None = None,
) -> _FallbackRunnable:
    configuration = configuration or get_settings()
    if configuration.model_provider == "fake":
        if configuration.environment == "production":
            raise ValueError("MODEL_PROVIDER=fake must not be used when ENVIRONMENT is production.")
        from opspilot_agent.fake_model import FakeChatModel

        return _FallbackRunnable(FakeChatModel(), None, "fake-model", None, primary_provider="fake")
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

    gemini_options: dict[str, Any] = {}
    if configuration.fault_plan.has("gemini"):  # test and development only (ADR 0015)
        gemini_options["client_args"] = {"transport": FaultTransport("gemini", configuration.fault_plan)}
    fallback = ChatGoogleGenerativeAI(
        model=configuration.gemini_model,
        api_key=configuration.gemini_api_key.get_secret_value(),
        request_timeout=configuration.llm_timeout_seconds,
        retries=0,
        **gemini_options,
    )
    return _FallbackRunnable(
        primary, fallback, configuration.openrouter_model, configuration.gemini_model
    )
