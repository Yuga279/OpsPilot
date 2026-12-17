"""OpenTelemetry tracing for the Agent Runtime (mirrors the RAG service).

The FastAPI instrumentation extracts the inbound `traceparent`; outbound calls
inject the current span's context (see investigation/clients.py), so the .NET
API and the RAG service continue the same trace. Spans, and log records, are
exported over OTLP only when an endpoint is configured (ADR 0034).
"""

import logging
import os

from fastapi import FastAPI
from opentelemetry import propagate, trace
from opentelemetry.exporter.otlp.proto.grpc.log_exporter import OTLPLogExporter
from opentelemetry.exporter.otlp.proto.grpc.trace_exporter import OTLPSpanExporter
from opentelemetry.instrumentation.fastapi import FastAPIInstrumentor
from opentelemetry.instrumentation.httpx import HTTPXClientInstrumentor
from opentelemetry.sdk.logs import LoggerProvider
from opentelemetry.sdk.logs.export import BatchLogRecordProcessor
from opentelemetry.sdk.resources import Resource
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import (
    BatchSpanProcessor,
    ConsoleSpanExporter,
    SimpleSpanProcessor,
)
from opentelemetry.trace.propagation.tracecontext import TraceContextTextMapPropagator

from opspilot_agent.observability import OtlpLogHandler

SERVICE_NAME = "opspilot-agent-runtime"
_configured_provider: TracerProvider | None = None
_log_handler: logging.Handler | None = None


def instrument_fastapi(
    app: FastAPI, environment: str = "production", otlp_endpoint: str | None = None
) -> None:
    """Traces, and logs when an OTLP endpoint is set (the setting, else OTEL_EXPORTER_OTLP_ENDPOINT)."""
    global _configured_provider

    propagate.set_global_textmap(TraceContextTextMapPropagator())
    if _configured_provider is None:
        endpoint = otlp_endpoint or os.getenv("OTEL_EXPORTER_OTLP_ENDPOINT")
        resource = Resource.create({"service.name": SERVICE_NAME})
        provider = trace.get_tracer_provider()
        if not isinstance(provider, TracerProvider):
            provider = TracerProvider(resource=resource)
            if endpoint:
                provider.add_span_processor(BatchSpanProcessor(OTLPSpanExporter(endpoint=endpoint)))
            elif environment == "development":
                provider.add_span_processor(SimpleSpanProcessor(ConsoleSpanExporter()))
            trace.set_tracer_provider(provider)
        _configured_provider = provider
        if endpoint:
            export_logs(endpoint, resource)

    FastAPIInstrumentor.instrument_app(app)
    instrumentor = HTTPXClientInstrumentor()
    if not instrumentor.is_instrumented_by_opentelemetry:
        instrumentor.instrument()  # outbound .NET, RAG and provider calls become child spans


def export_logs(endpoint: str, resource: Resource) -> None:
    """Also send log records over OTLP (ADR 0034); stdout JSON lines stay. Called once per process."""
    global _log_handler
    if _log_handler is not None:
        return
    provider = LoggerProvider(resource=resource)
    provider.add_log_record_processor(BatchLogRecordProcessor(OTLPLogExporter(endpoint=endpoint)))
    _log_handler = OtlpLogHandler(provider.get_logger(SERVICE_NAME))
    logging.getLogger().addHandler(_log_handler)
