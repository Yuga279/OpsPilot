"""Tenant namespaces in Pinecone URLs never reach trace storage (threat model, residual risks)."""

import asyncio

import httpx
from opentelemetry.instrumentation.httpx import HTTPXClientInstrumentor
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import SimpleSpanProcessor
from opentelemetry.sdk.trace.export.in_memory_span_exporter import InMemorySpanExporter

from opspilot_rag import telemetry

TENANT = "11111111-1111-1111-1111-111111111111"
URL = f"https://opspilot-abc.svc.pinecone.io/namespaces/{TENANT}/documents/search?top_k=5"


def test_redact_url_keeps_the_route_shape_only() -> None:
    assert telemetry.redact_url(URL) == "https://opspilot-abc.svc.pinecone.io/namespaces/{namespace}/documents/search?top_k=5"
    assert telemetry.redact_url("https://example.test/v1/embed") == "https://example.test/v1/embed"


def test_an_instrumented_pinecone_call_records_no_namespace() -> None:
    exporter = InMemorySpanExporter()
    provider = TracerProvider()
    provider.add_span_processor(SimpleSpanProcessor(exporter))
    client = httpx.Client(transport=httpx.MockTransport(lambda request: httpx.Response(200, json={})))
    HTTPXClientInstrumentor.instrument_client(
        client, tracer_provider=provider, request_hook=telemetry._redact_request_span
    )
    try:
        client.post(URL, json={})
    finally:
        HTTPXClientInstrumentor.uninstrument_client(client)
        client.close()

    spans = exporter.get_finished_spans()
    assert spans, "the instrumented call produced no span"
    for span in spans:
        values = [str(v) for v in (span.attributes or {}).values()] + [span.name]
        assert all(TENANT not in value for value in values), dict(span.attributes or {})
    assert any("{namespace}" in str(v) for span in spans for v in (span.attributes or {}).values())


def test_the_async_hook_redacts_too() -> None:
    asyncio.run(_async_call_is_redacted())


async def _async_call_is_redacted() -> None:
    exporter = InMemorySpanExporter()
    provider = TracerProvider()
    provider.add_span_processor(SimpleSpanProcessor(exporter))
    client = httpx.AsyncClient(transport=httpx.MockTransport(lambda request: httpx.Response(200, json={})))
    HTTPXClientInstrumentor.instrument_client(
        client, tracer_provider=provider, request_hook=telemetry._async_redact_request_span
    )
    try:
        await client.post(URL, json={})
    finally:
        HTTPXClientInstrumentor.uninstrument_client(client)
        await client.aclose()

    spans = exporter.get_finished_spans()
    assert spans
    assert all(TENANT not in str(v) for span in spans for v in (span.attributes or {}).values())
