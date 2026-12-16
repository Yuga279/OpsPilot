"""HTTP clients for the .NET internal API and the RAG service.

Bounded retries: transport errors, 408, 429 and 5xx are retried with a short
backoff; 409 means the task is no longer active (the run stops); any other 4xx
is not retried. Tokens are only ever placed in the Authorization header and
never logged.
"""

import asyncio
import logging
import uuid
from collections.abc import Awaitable, Callable
from dataclasses import dataclass
from typing import Any

import httpx
from opentelemetry import propagate

from opspilot_agent.investigation.errors import CallbackRejected, CallbackUnavailable, TaskInactive

logger = logging.getLogger(__name__)

Sleep = Callable[[float], Awaitable[None]]

EVENT_RETRY_DELAYS = (0.5, 1.0)
EVIDENCE_RETRY_DELAYS = (0.5, 1.0)
RESULT_RETRY_DELAYS = (1.0, 2.0, 4.0, 8.0)
RAG_RETRY_DELAYS = (0.5, 1.0)


@dataclass(frozen=True)
class RequestContext:
    """Trusted context taken from the dispatching request's headers."""

    tenant_id: str
    correlation_id: str
    traceparent: str


@dataclass(frozen=True)
class EventAck:
    stored: bool
    cancellation_requested: bool


def _is_transient(status_code: int) -> bool:
    return status_code in (408, 429) or status_code >= 500


def _error_code(response: httpx.Response) -> str | None:
    try:
        error = response.json().get("error")
        return error.get("code") if isinstance(error, dict) else None
    except (ValueError, AttributeError):
        return None


class _ServiceClient:
    def __init__(
        self,
        http: httpx.AsyncClient,
        base_url: str,
        token: str,
        context: RequestContext,
        sleep: Sleep,
    ) -> None:
        self._http = http
        self._base_url = base_url.rstrip("/")
        self._token = token
        self._context = context
        self._sleep = sleep

    def _headers(self, idempotency_key: str, extra: dict[str, str] | None = None) -> dict[str, str]:
        headers = {
            "Authorization": f"Bearer {self._token}",
            "X-Service-Name": "agent-runtime",
            "X-Tenant-Id": self._context.tenant_id,
            "X-Correlation-Id": self._context.correlation_id,
            "X-Request-Id": str(uuid.uuid4()),
            "traceparent": self._context.traceparent,  # the inbound value, only when no span is active
            "Idempotency-Key": idempotency_key,
        }
        # The current span's context makes the callee a child of this service's span in the same
        # trace; the verbatim inbound header would skip this service in the trace tree.
        propagate.inject(headers)
        if extra:
            headers.update(extra)
        return headers

    async def _post(
        self,
        path: str,
        body: dict[str, Any],
        *,
        idempotency_key: str,
        timeout: float,
        delays: tuple[float, ...],
        extra_headers: dict[str, str] | None = None,
    ) -> httpx.Response:
        last_problem = "no attempt"
        for attempt in range(len(delays) + 1):
            if attempt:
                await self._sleep(delays[attempt - 1])
            try:
                response = await self._http.post(
                    f"{self._base_url}{path}",
                    json=body,
                    headers=self._headers(idempotency_key, extra_headers),
                    timeout=timeout,
                )
            except httpx.TransportError as error:  # includes timeouts
                last_problem = type(error).__name__
                logger.warning("POST %s failed (%s), attempt %d", path, last_problem, attempt + 1)
                continue
            if response.status_code == 409:
                if _error_code(response) == "task_not_active":
                    raise TaskInactive(path)
                # any other 409 (for example concurrency_conflict) is retried
                last_problem = "HTTP 409"
                logger.warning("POST %s answered 409 (retryable), attempt %d", path, attempt + 1)
                continue
            if _is_transient(response.status_code):
                last_problem = f"HTTP {response.status_code}"
                logger.warning("POST %s answered %s, attempt %d", path, last_problem, attempt + 1)
                continue
            if response.status_code >= 400:
                raise CallbackRejected(response.status_code)
            return response
        raise CallbackUnavailable(f"{path}: {last_problem}")


class DotnetClient(_ServiceClient):
    """Agent Runtime to .NET internal API (caller `agent-runtime`)."""

    def __init__(
        self,
        http: httpx.AsyncClient,
        base_url: str,
        token: str,
        context: RequestContext,
        task_id: str,
        sleep: Sleep = asyncio.sleep,
        *,
        event_delays: tuple[float, ...] = EVENT_RETRY_DELAYS,
        evidence_delays: tuple[float, ...] = EVIDENCE_RETRY_DELAYS,
        result_delays: tuple[float, ...] = RESULT_RETRY_DELAYS,
    ) -> None:
        super().__init__(http, base_url, token, context, sleep)
        self._task_id = task_id
        self._event_delays = event_delays
        self._evidence_delays = evidence_delays
        self._result_delays = result_delays

    async def get_evidence(
        self, service: str, operation: str, window_minutes: int, timeout: float
    ) -> dict[str, Any]:
        response = await self._post(
            "/internal/v1/simulation/evidence",
            {"service": service, "operation": operation, "window_minutes": window_minutes, "query": None},
            idempotency_key=f"{self._task_id}:evidence:{service}:{operation}:{window_minutes}",
            timeout=timeout,
            delays=self._evidence_delays,
            extra_headers={"X-Task-Id": self._task_id},
        )
        return response.json()

    async def post_event(
        self,
        sequence: int,
        event_type: str,
        step: str | None,
        occurred_at_utc: str,
        payload: dict[str, Any],
    ) -> EventAck:
        response = await self._post(
            f"/internal/v1/tasks/{self._task_id}/events",
            {
                "sequence": sequence,
                "type": event_type,
                "step": step,
                "occurred_at_utc": occurred_at_utc,
                "payload": payload,
            },
            idempotency_key=f"{self._task_id}:event:{sequence}",
            timeout=10,
            delays=self._event_delays,
        )
        try:
            data = response.json()
        except ValueError:
            data = {}
        return EventAck(
            stored=bool(data.get("stored", True)),
            cancellation_requested=bool(data.get("cancellation_requested", False)),
        )

    async def post_result(self, body: dict[str, Any]) -> None:
        await self._post(
            f"/internal/v1/tasks/{self._task_id}/result",
            body,
            idempotency_key=f"{self._task_id}:result",
            timeout=30,
            delays=self._result_delays,
        )


class RagClient(_ServiceClient):
    """Agent Runtime to RAG API (caller `agent-runtime`); tenant is trusted context."""

    def __init__(
        self,
        http: httpx.AsyncClient,
        base_url: str,
        token: str,
        context: RequestContext,
        task_id: str,
        sleep: Sleep = asyncio.sleep,
        *,
        delays: tuple[float, ...] = RAG_RETRY_DELAYS,
    ) -> None:
        super().__init__(http, base_url, token, context, sleep)
        self._task_id = task_id
        self._delays = delays

    async def search(self, query: str, top_k: int, timeout: float) -> list[dict[str, Any]]:
        response = await self._post(
            "/v1/search",
            {"query": query, "top_k": top_k},
            idempotency_key=f"{self._task_id}:search:{uuid.uuid5(uuid.NAMESPACE_URL, query)}",
            timeout=timeout,
            delays=self._delays,
        )
        return list(response.json().get("results", []))
