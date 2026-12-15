"""Config-driven fault injection for provider clients (ADR 0015).

`FAULT_INJECTION` is a list of `target=kind[:count]` entries separated by `;`,
for example `embedding=status_429:1;pinecone=unavailable:3`. Entries for the same
target are consumed in order, each fault once per count (`*` means every
call). The plan is applied by an httpx transport that wraps the provider
client's real transport, so the provider SDK sees the same errors it would see
from a real outage. Settings validation refuses a plan in production.

Kinds: `timeout`, `connect_error` (alias `unavailable`), `status_<code>` and
`status_5xx` (HTTP 503).
"""

import re
import threading
from dataclasses import dataclass
from typing import Any

import httpx

_ENTRY = re.compile(r"^(?P<target>[a-z_]+)=(?P<kind>[a-z0-9_]+)(?::(?P<count>\*|\d+))?$")
_STATUS = re.compile(r"^status_(\d{3})$")


@dataclass(frozen=True)
class Fault:
    kind: str  # timeout | connect_error | status
    status_code: int | None = None


class FaultPlanError(ValueError):
    pass


def _parse_kind(kind: str) -> Fault:
    if kind == "timeout":
        return Fault("timeout")
    if kind in ("connect_error", "unavailable"):
        return Fault("connect_error")
    if kind == "status_5xx":
        return Fault("status", 503)
    match = _STATUS.match(kind)
    if match and 400 <= int(match.group(1)) <= 599:
        return Fault("status", int(match.group(1)))
    raise FaultPlanError(f"Unknown fault kind '{kind}'.")


class FaultPlan:
    def __init__(self, entries: list[tuple[str, Fault, int | None]] | None = None) -> None:
        self._lock = threading.Lock()
        self._entries: list[list[Any]] = [[target, fault, count] for target, fault, count in entries or []]

    @classmethod
    def parse(cls, spec: str | None, allowed_targets: frozenset[str]) -> "FaultPlan":
        entries: list[tuple[str, Fault, int | None]] = []
        for raw in (spec or "").split(";"):
            raw = raw.strip()
            if not raw:
                continue
            match = _ENTRY.match(raw)
            if match is None:
                raise FaultPlanError("FAULT_INJECTION entries must look like target=kind[:count].")
            target = match.group("target")
            if target not in allowed_targets:
                raise FaultPlanError(
                    f"Unknown fault target '{target}'; expected one of {sorted(allowed_targets)}."
                )
            count_text = match.group("count")
            count = None if count_text == "*" else int(count_text) if count_text else 1
            entries.append((target, _parse_kind(match.group("kind")), count))
        return cls(entries)

    def has(self, target: str) -> bool:
        with self._lock:
            return any(entry[0] == target for entry in self._entries)

    def take(self, target: str) -> Fault | None:
        """The next fault for the target, consuming one use of it."""
        with self._lock:
            for entry in self._entries:
                if entry[0] != target:
                    continue
                if entry[2] is None:
                    return entry[1]
                if entry[2] > 0:
                    entry[2] -= 1
                    return entry[1]
            return None

    def __bool__(self) -> bool:
        with self._lock:
            return bool(self._entries)


class FaultTransport(httpx.BaseTransport, httpx.AsyncBaseTransport):
    """Fails requests per the plan, otherwise forwards them to the real transport."""

    def __init__(self, target: str, plan: FaultPlan, inner: Any | None = None) -> None:
        self._target = target
        self._plan = plan
        self._inner_sync: Any = inner
        self._inner_async: Any = inner

    def _apply(self, fault: Fault, request: httpx.Request) -> httpx.Response:
        if fault.kind == "timeout":
            raise httpx.ReadTimeout("Injected fault: timeout.", request=request)
        if fault.kind == "connect_error":
            raise httpx.ConnectError("Injected fault: connection refused.", request=request)
        assert fault.status_code is not None
        return httpx.Response(
            fault.status_code,
            json={"error": {"code": fault.status_code, "message": "Injected fault."}},
            request=request,
        )

    def handle_request(self, request: httpx.Request) -> httpx.Response:
        fault = self._plan.take(self._target)
        if fault is not None:
            return self._apply(fault, request)
        if self._inner_sync is None:
            self._inner_sync = httpx.HTTPTransport()
        return self._inner_sync.handle_request(request)

    async def handle_async_request(self, request: httpx.Request) -> httpx.Response:
        fault = self._plan.take(self._target)
        if fault is not None:
            return self._apply(fault, request)
        if self._inner_async is None:
            self._inner_async = httpx.AsyncHTTPTransport()
        return await self._inner_async.handle_async_request(request)

    def close(self) -> None:
        if self._inner_sync is not None and hasattr(self._inner_sync, "close"):
            self._inner_sync.close()

    async def aclose(self) -> None:
        if self._inner_async is not None and hasattr(self._inner_async, "aclose"):
            await self._inner_async.aclose()
