"""Fakes shared by the investigation tests: no network, no real providers."""

import asyncio
import json
import uuid
from collections.abc import Callable
from datetime import UTC, datetime, timedelta
from pathlib import Path
from typing import Any

import httpx
from pydantic import BaseModel, SecretStr

from opspilot_agent.investigation.clients import RequestContext
from opspilot_agent.investigation.models import (
    ActionParameters,
    HypothesesOutput,
    HypothesisItem,
    InvestigationRequest,
    KnowledgeQueriesOutput,
    RemediationOutput,
    TriageOutput,
)
from opspilot_agent.investigation.runner import InvestigationRunner
from opspilot_agent.model_provider import _FallbackRunnable
from opspilot_agent.settings import Settings

TASK_ID = "11111111-1111-1111-1111-111111111111"
TENANT = "22222222-2222-2222-2222-222222222222"
CHUNK_ID = "doc-1:1:3"
API_TOKEN = "agent-to-api-secret"
RAG_TOKEN = "agent-to-rag-secret"
SERVICES = ["payment-api", "order-api", "inventory-api", "notification-api"]
OPERATIONS = ("Health", "Latency", "ErrorRate", "DbPool", "Deployments", "Logs")
NO_DELAYS = {"event": (0, 0), "evidence": (0, 0), "result": (0, 0, 0, 0), "rag": (0, 0)}


def evidence_id(service: str, operation: str) -> str:
    return str(uuid.uuid5(uuid.NAMESPACE_URL, f"{service}/{operation}"))


def context() -> RequestContext:
    return RequestContext(tenant_id=TENANT, correlation_id="corr-1", traceparent="00-" + "a" * 32 + "-" + "b" * 16 + "-01")


def make_settings(tmp_path: Path, **overrides: Any) -> Settings:
    values: dict[str, Any] = dict(
        _env_file=None,
        openrouter_api_key=SecretStr("openrouter-test-key"),
        openrouter_model="primary-model",
        gemini_api_key=SecretStr("gemini-test-key"),
        gemini_model="fallback-model",
        agent_runtime_to_rag_token=SecretStr(RAG_TOKEN),
        agent_runtime_to_api_token=SecretStr(API_TOKEN),
        dotnet_worker_to_agent_token=SecretStr("worker-to-agent"),
        dotnet_api_url="http://dotnet.test",
        rag_service_url="http://rag.test",
        checkpoint_db_path=tmp_path / "checkpoints.sqlite",
    )
    values.update(overrides)
    return Settings(**values)


def make_request(clock: Callable[[], datetime] | None = None, **overrides: Any) -> InvestigationRequest:
    now = (clock or (lambda: datetime.now(UTC)))()
    body: dict[str, Any] = {
        "task_id": TASK_ID,
        "attempt": 1,
        "next_sequence": 5,
        "deadline_utc": (now + timedelta(minutes=10)).isoformat(),
        "incident": {
            "id": "33333333-3333-3333-3333-333333333333",
            "number": "INC-000001",
            "title": "Payment API checkout failures and high latency",
            "description": "Customers see failed checkouts since the 2.4.0 deploy.",
            "severity": "High",
            "environment": "Production",
            "service_key": "payment-api",
            "created_at_utc": now.isoformat(),
        },
        "services": [{"key": key, "name": key.title()} for key in SERVICES],
        "limits": {
            "recursion_limit": 25,
            "max_evidence_loops": 1,
            "llm_node_timeout_seconds": 60,
            "evidence_call_timeout_seconds": 10,
            "max_llm_calls": 8,
        },
    }
    for key, value in overrides.items():
        if key == "limits":
            body["limits"].update(value)
        else:
            body[key] = value
    return InvestigationRequest.model_validate(body)


class FakeBackend:
    """Fake .NET internal API and RAG service behind one httpx MockTransport."""

    def __init__(self) -> None:
        self.events: list[dict[str, Any]] = []
        self.results: list[dict[str, Any]] = []
        self.evidence_calls: list[dict[str, Any]] = []
        self.rag_calls: list[dict[str, Any]] = []
        self.request_headers: list[tuple[str, httpx.Headers]] = []
        self.cancel_on: Callable[[dict[str, Any]], bool] = lambda event: False
        self.inactive_on: Callable[[str, dict[str, Any]], bool] = lambda path, body: False
        self.evidence_status: Callable[[str, str], int] = lambda service, operation: 200
        self.result_statuses: list[int] = []
        self.event_status: Callable[[dict[str, Any]], int] = lambda event: 200
        self.rag_status = 200
        self.passages: list[dict[str, Any]] = [
            {
                "chunk_id": CHUNK_ID,
                "document_id": "doc-1",
                "version": 1,
                "chunk_index": 3,
                "heading_path": "Runbook > DB pool exhaustion",
                "page": None,
                "score": 0.9,
                "content_hash": "h",
                "text": "If the pool is exhausted after a deployment, roll back the deployment.",
            }
        ]
        self.log_message = "SqlException: Timeout expired waiting for a connection from the pool"
        self.transport = httpx.MockTransport(self._handle)

    @property
    def steps(self) -> list[tuple[str, str | None]]:
        return [(e["type"], e["step"]) for e in self.events]

    def events_of(self, event_type: str) -> list[dict[str, Any]]:
        return [e for e in self.events if e["type"] == event_type]

    def _handle(self, request: httpx.Request) -> httpx.Response:
        path = request.url.path
        body = json.loads(request.content) if request.content else {}
        self.request_headers.append((path, request.headers))
        if request.url.host == "rag.test":
            self.rag_calls.append({"body": body, "headers": request.headers})
            if self.rag_status != 200:
                return httpx.Response(self.rag_status, json={"error": {"code": "unavailable"}})
            return httpx.Response(200, json={"embedding_identity": "x", "results": self.passages})
        if self.inactive_on(path, body):
            return httpx.Response(409, json={"error": {"code": "task_not_active"}})
        if path == "/internal/v1/simulation/evidence":
            self.evidence_calls.append({"body": body, "headers": request.headers})
            status = self.evidence_status(body["service"], body["operation"])
            if status != 200:
                return httpx.Response(status, json={"error": {"code": "x"}})
            return httpx.Response(
                200,
                json={
                    "evidence_id": evidence_id(body["service"], body["operation"]),
                    "kind": body["operation"],
                    "service": body["service"],
                    "summary": f"{body['operation']} summary for {body['service']}: {self.log_message}",
                    "result": {
                        "unit": "ms",
                        "series": [{"t": 1, "p95": 2}],
                        "entries": [{"t": "now", "level": "Error", "message": self.log_message}],
                    },
                },
            )
        if path.endswith("/events"):
            status = self.event_status(body)
            if status != 200:
                code = "concurrency_conflict" if status == 409 else "x"
                return httpx.Response(status, json={"error": {"code": code}})
            self.events.append(body)
            return httpx.Response(
                200, json={"stored": True, "cancellation_requested": self.cancel_on(body)}
            )
        if path.endswith("/result"):
            if self.result_statuses:
                status = self.result_statuses.pop(0)
                if status != 200:
                    code = "concurrency_conflict" if status == 409 else "x"
                    return httpx.Response(status, json={"error": {"code": code}})
            self.results.append(body)
            return httpx.Response(200, json={"status": body["outcome"]})
        return httpx.Response(404)


class _StructuredFake:
    def __init__(self, model: "FakeModel", schema: type[BaseModel]) -> None:
        self._model = model
        self._schema = schema

    async def ainvoke(self, messages: Any, config: Any = None, **_: Any) -> Any:
        return await self._model.answer(self._schema, messages)


class FakeModel:
    """Scripted chat model. `script[schema name]` is a callable(call_index, messages) -> output."""

    def __init__(self) -> None:
        self.calls: list[tuple[str, list[Any]]] = []
        self.script: dict[str, Callable[[int, list[Any]], Any]] = {
            "TriageOutput": lambda i, m: TriageOutput(
                category="database",
                suspected_services=["payment-api", "order-api", "not-a-service"],
                severity_assessment="High",
                summary="Checkout failures after a deploy.",
            ),
            "KnowledgeQueriesOutput": lambda i, m: KnowledgeQueriesOutput(queries=["db pool exhaustion"]),
            "HypothesesOutput": lambda i, m: HypothesesOutput(
                hypotheses=[
                    HypothesisItem(
                        title="Connection leak in 2.4.0",
                        statement="The pool is exhausted since the deploy.",
                        confidence=0.85,
                        supporting_evidence_ids=[evidence_id("payment-api", "DbPool")],
                        cited_chunk_ids=[CHUNK_ID],
                    )
                ],
                needs_more_evidence=False,
                additional_services=[],
            ),
            "RemediationOutput": lambda i, m: RemediationOutput(
                action_type="RollbackDeployment",
                target_service="payment-api",
                parameters=ActionParameters(to_version="2.3.1", replicas=None),
                rationale="Roll back the leaking release.",
                addresses_hypothesis_rank=1,
            ),
        }
        self.blocked: asyncio.Event | None = None

    def count(self, schema_name: str) -> int:
        return sum(1 for name, _ in self.calls if name == schema_name)

    async def answer(self, schema: type[BaseModel], messages: Any) -> Any:
        name = schema.__name__
        index = self.count(name)
        self.calls.append((name, list(messages)))
        if self.blocked is not None and name == "HypothesesOutput":
            await self.blocked.wait()
        result = self.script[name](index, messages)
        if isinstance(result, Exception):
            raise result
        return result

    def with_structured_output(self, schema: type[BaseModel], **_: Any) -> _StructuredFake:
        return _StructuredFake(self, schema)


def chat(model: Any, fallback: Any = None) -> _FallbackRunnable:
    return _FallbackRunnable(model, fallback, "primary-model", "fallback-model" if fallback else None)


class Harness:
    """One 'process': a runner on a SQLite checkpoint file with fake backends."""

    def __init__(
        self,
        tmp_path: Path,
        backend: FakeBackend | None = None,
        model: Any = None,
        *,
        clock: Callable[[], datetime] | None = None,
        metrics: Any = None,
        **settings: Any,
    ) -> None:
        self.backend = backend or FakeBackend()
        self.model = model or FakeModel()
        self.settings = make_settings(tmp_path, **settings)
        self.clock = clock or (lambda: datetime.now(UTC))
        chat_model = self.model if isinstance(self.model, _FallbackRunnable) else chat(self.model)
        self.runner = InvestigationRunner(
            lambda: self.settings,
            model_factory=lambda _: chat_model,
            transport=self.backend.transport,
            clock=self.clock,
            retry_delays=NO_DELAYS,
            metrics=metrics,
        )

    async def run(self, **overrides: Any) -> str:
        state = await self.runner.start(make_request(self.clock, **overrides), context())
        await self.runner.wait_idle()
        return state

    async def close(self) -> None:
        await self.runner.close()
