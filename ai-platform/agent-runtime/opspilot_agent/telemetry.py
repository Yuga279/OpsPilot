"""OpenTelemetry tracing for the Agent Runtime (mirrors the RAG service).

The FastAPI instrumentation extracts the inbound `traceparent`; outbound calls
inject the current span's context (see investigation/clients.py), so the .NET
API and the RAG service continue the same trace. Spans are exported over OTLP
only when OTEL_EXPORTER_OTLP_ENDPOINT is set.
"""

import os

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

SERVICE_NAME = "opspilot-agent-runtime"
_configured_provider: TracerProvider | None = None


def instrument_fastapi(app: FastAPI, environment: str = "production") -> None:
    global _configured_provider

    propagate.set_global_textmap(TraceContextTextMapPropagator())
    if _configured_provider is None:
        provider = trace.get_tracer_provider()
        if not isinstance(provider, TracerProvider):
            provider = TracerProvider(resource=Resource.create({"service.name": SERVICE_NAME}))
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
        instrumentor.instrument()  # outbound .NET, RAG and provider calls become child spans
