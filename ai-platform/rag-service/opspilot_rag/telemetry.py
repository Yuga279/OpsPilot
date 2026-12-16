import os
import re
from typing import Any

from fastapi import FastAPI
from opentelemetry import propagate, trace
from opentelemetry.exporter.otlp.proto.grpc.trace_exporter import OTLPSpanExporter
from opentelemetry.instrumentation.fastapi import FastAPIInstrumentor
from opentelemetry.instrumentation.httpx import HTTPXClientInstrumentor
from opentelemetry.sdk.resources import Resource
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import (
    BatchSpanProcessor,
    ConsoleSpanExporter,
    SimpleSpanProcessor,
)
from opentelemetry.trace.propagation.tracecontext import TraceContextTextMapPropagator

_configured_provider: TracerProvider | None = None

# Pinecone data-plane paths carry the tenant namespace (`/namespaces/<tenant>/...`). Spans keep the route shape only,
# so trace storage never identifies a tenant (threat model, residual risks).
_NAMESPACE_SEGMENT = re.compile(r"(/namespaces/)[^/?#]+")
_URL_ATTRIBUTES = ("url.full", "http.url", "url.path", "http.target")


def redact_url(url: str) -> str:
    return _NAMESPACE_SEGMENT.sub(r"\1{namespace}", url)


def _redact_request_span(span: Any, request: Any) -> None:
    if span is None or not span.is_recording():
        return
    attributes = getattr(span, "attributes", None) or {}
    rewritten = False
    for name in _URL_ATTRIBUTES:
        value = attributes.get(name)
        if isinstance(value, str):
            span.set_attribute(name, redact_url(value))
            rewritten = True
    url = getattr(request, "url", None)
    if not rewritten and url is not None:
        span.set_attribute("url.full", redact_url(str(url)))


def instrument_fastapi(app: FastAPI, environment: str = "production") -> None:
    global _configured_provider

    propagate.set_global_textmap(TraceContextTextMapPropagator())
    if _configured_provider is None:
        provider = trace.get_tracer_provider()
        if not isinstance(provider, TracerProvider):
            provider = TracerProvider(
                resource=Resource.create({"service.name": "opspilot-rag-service"})
            )
            endpoint = os.getenv("OTEL_EXPORTER_OTLP_ENDPOINT")
            if endpoint:
                provider.add_span_processor(BatchSpanProcessor(OTLPSpanExporter(endpoint=endpoint)))
            elif environment == "development":
                provider.add_span_processor(SimpleSpanProcessor(ConsoleSpanExporter()))
            trace.set_tracer_provider(provider)
        _configured_provider = provider

    FastAPIInstrumentor.instrument_app(app)
    instrumentor = HTTPXClientInstrumentor()
    if not instrumentor.is_instrumented_by_opentelemetry:
        # Pinecone and embedding provider calls become child spans, with tenant namespaces removed from their URLs.
        instrumentor.instrument(request_hook=_redact_request_span, async_request_hook=_async_redact_request_span)


async def _async_redact_request_span(span: Any, request: Any) -> None:
    _redact_request_span(span, request)
