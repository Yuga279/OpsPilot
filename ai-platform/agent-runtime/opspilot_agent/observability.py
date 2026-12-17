"""JSON logging with secret redaction, OTLP log export, and the HTTP request-duration middleware.

Redaction happens when the log record is created (a record factory), so every
handler sees the masked text, including exception tracebacks. The masked values
are the configured secrets (every SecretStr setting) plus `Bearer <token>`
strings and API-key header or query patterns.
"""

import json
import logging
import re
import sys
import time
import traceback
from collections.abc import Iterable
from contextvars import ContextVar
from datetime import UTC, datetime
from typing import Any

from fastapi import FastAPI, Request
from fastapi.routing import APIRoute
from opentelemetry import trace
from opentelemetry.logs import Logger, SeverityNumber
from prometheus_client import Histogram
from pydantic import SecretStr
from starlette.routing import Match

REDACTED = "[REDACTED]"
_MIN_SECRET_LENGTH = 4

correlation_id_var: ContextVar[str | None] = ContextVar("correlation_id", default=None)

_secret_values: set[str] = set()
_BEARER = re.compile(r"(?i)\b(bearer)(\s+)[A-Za-z0-9._~+/=\-]+")
_KEY_FIELD = re.compile(
    r"(?i)((?:api[-_]?key|x-goog-api-key|authorization)[\"']?\s*[:=]\s*[\"']?)(?!bearer\b)[^\s\"',;&}]+"
)
_KEY_QUERY = re.compile(r"(?i)([?&](?:key|api_key|apikey)=)[^&\s\"']+")


def secret_values(settings: Any) -> list[str]:
    """The value of every SecretStr field of a settings object."""
    values: list[str] = []
    for name in type(settings).model_fields:
        value = getattr(settings, name, None)
        if isinstance(value, SecretStr):
            text = value.get_secret_value()
            if len(text) >= _MIN_SECRET_LENGTH:
                values.append(text)
    return values


def register_secrets(values: Iterable[str]) -> None:
    _secret_values.update(value for value in values if len(value) >= _MIN_SECRET_LENGTH)


def redact(text: str) -> str:
    for secret in sorted(_secret_values, key=len, reverse=True):
        if secret in text:
            text = text.replace(secret, REDACTED)
    text = _BEARER.sub(rf"\1\2{REDACTED}", text)
    text = _KEY_FIELD.sub(rf"\1{REDACTED}", text)
    return _KEY_QUERY.sub(rf"\1{REDACTED}", text)


_factory_installed = False


def _install_redacting_record_factory() -> None:
    global _factory_installed
    if _factory_installed:
        return
    previous = logging.getLogRecordFactory()

    def factory(*args: Any, **kwargs: Any) -> logging.LogRecord:
        record = previous(*args, **kwargs)
        try:
            message = record.getMessage()
        except Exception:  # a malformed log call must not break the caller
            message = str(record.msg)
        record.msg = redact(message)
        record.args = ()
        if record.exc_info and record.exc_info[0] is not None:
            record.exc_text = redact("".join(traceback.format_exception(*record.exc_info)).rstrip())
        return record

    logging.setLogRecordFactory(factory)
    _factory_installed = True


class JsonFormatter(logging.Formatter):
    def format(self, record: logging.LogRecord) -> str:
        payload: dict[str, Any] = {
            "ts": datetime.fromtimestamp(record.created, UTC).isoformat(timespec="milliseconds"),
            "level": record.levelname,
            "logger": record.name,
            "message": redact(record.getMessage()),
        }
        span_context = trace.get_current_span().get_span_context()
        if span_context.is_valid:
            payload["trace_id"] = f"{span_context.trace_id:032x}"
        correlation_id = correlation_id_var.get()
        if correlation_id:
            payload["correlation_id"] = correlation_id
        if record.exc_info and record.exc_info[0] is not None:
            if not record.exc_text:
                record.exc_text = redact("".join(traceback.format_exception(*record.exc_info)).rstrip())
        if record.exc_text:
            payload["exception"] = redact(record.exc_text)
        return json.dumps(payload, ensure_ascii=False)


_SEVERITIES = (
    (logging.CRITICAL, SeverityNumber.FATAL),
    (logging.ERROR, SeverityNumber.ERROR),
    (logging.WARNING, SeverityNumber.WARN),
    (logging.INFO, SeverityNumber.INFO),
)


def _severity(levelno: int) -> SeverityNumber:
    for threshold, number in _SEVERITIES:
        if levelno >= threshold:
            return number
    return SeverityNumber.DEBUG


class OtlpLogHandler(logging.Handler):
    """Hands each record to an OpenTelemetry logger, for export over OTLP (ADR 0034).

    Sends the same redacted text the JSON lines carry: the record factory has already masked the message, and the
    traceback goes as redacted text rather than the exception object, which the SDK would format unredacted. The
    current span links the record to its trace.
    """

    def __init__(self, otel_logger: Logger) -> None:
        super().__init__()
        self._otel_logger = otel_logger

    def emit(self, record: logging.LogRecord) -> None:
        if record.name.startswith("opentelemetry"):
            return  # the exporter's own failures would otherwise feed back into it
        try:
            attributes: dict[str, str] = {"logger": record.name}
            correlation_id = correlation_id_var.get()
            if correlation_id:
                attributes["correlation_id"] = correlation_id
            if record.exc_info and record.exc_info[0] is not None:
                attributes["exception.type"] = record.exc_info[0].__name__
                if not record.exc_text:
                    record.exc_text = redact("".join(traceback.format_exception(*record.exc_info)).rstrip())
            if record.exc_text:
                attributes["exception.stacktrace"] = redact(record.exc_text)
            self._otel_logger.emit(
                timestamp=int(record.created * 1_000_000_000),
                severity_number=_severity(record.levelno),
                severity_text=record.levelname,
                body=redact(record.getMessage()),
                attributes=attributes,
            )
        except Exception:
            self.handleError(record)


class _StdoutHandler(logging.StreamHandler):
    """Writes to whatever sys.stdout is at emit time (so captured output works)."""

    def __init__(self) -> None:
        super().__init__(sys.stdout)

    @property  # type: ignore[override]
    def stream(self) -> Any:
        return sys.stdout

    @stream.setter
    def stream(self, value: Any) -> None:
        pass


def configure_logging(secrets: Iterable[str]) -> None:
    """JSON lines on stdout at INFO. Safe to call again: it replaces its own handler."""
    _install_redacting_record_factory()
    register_secrets(secrets)
    root = logging.getLogger()
    for handler in list(root.handlers):
        if getattr(handler, "_opspilot", False):
            root.removeHandler(handler)
    handler = _StdoutHandler()
    handler._opspilot = True  # type: ignore[attr-defined]
    handler.setFormatter(JsonFormatter())
    root.addHandler(handler)
    root.setLevel(logging.INFO)
    # Their INFO lines carry full request URLs (tenant namespaces, task IDs); keep them out.
    for noisy in ("httpx", "httpcore"):
        logging.getLogger(noisy).setLevel(logging.WARNING)


def route_template(app: FastAPI, request: Request) -> str:
    """The route template for the request; a fixed value when no route matches."""
    route = request.scope.get("route")
    if isinstance(route, APIRoute):
        return route.path
    for candidate in app.routes:
        if isinstance(candidate, APIRoute) and candidate.matches(request.scope)[0] == Match.FULL:
            return candidate.path
    return "unmatched"


def install_http_middleware(app: FastAPI, histogram: Histogram) -> None:
    """Add last so it is the outermost middleware and also sees authentication failures."""

    @app.middleware("http")
    async def record_http_request(request: Request, call_next):
        correlation_id = request.headers.get("x-correlation-id")
        correlation_id_var.set(correlation_id[:100] if correlation_id else None)
        if request.url.path == "/metrics":
            return await call_next(request)
        started = time.perf_counter()
        status = 500
        try:
            response = await call_next(request)
            status = response.status_code
            return response
        finally:
            histogram.labels(
                http_request_method=request.method,
                http_route=route_template(app, request),
                http_response_status_code=str(status),
            ).observe(time.perf_counter() - started)
