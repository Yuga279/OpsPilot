"""MODEL_PROVIDER=fake: the deterministic test model that lets CI run without provider keys."""

import asyncio
import json
from pathlib import Path
from typing import Any

import httpx
import pytest
from fastapi.testclient import TestClient
from investigation_support import CHUNK_ID, FakeBackend, Harness, evidence_id, make_request, make_settings
from test_report_api import body as report_body
from test_report_api import headers as report_headers

from opspilot_agent.main import create_app
from opspilot_agent.model_provider import create_chat_model
from opspilot_agent.reports.models import ReportNarrativeOutput, ReportRequest
from opspilot_agent.reports.service import validate_narrative

SERVICES = [
    {"key": "payment-api", "name": "Payment API"},
    {"key": "order-api", "name": "Order API"},
    {"key": "inventory-api", "name": "Inventory API"},
    {"key": "notification-api", "name": "Notification API"},
]


class PaymentScenarioBackend(FakeBackend):
    """Evidence shaped like the seeded scenario: Payment API's pool is exhausted after 2.4.0."""

    def _handle(self, request: httpx.Request) -> httpx.Response:
        if request.url.path == "/internal/v1/simulation/evidence":
            body = json.loads(request.content)
            service, operation = body["service"], body["operation"]
            broken = service == "payment-api"
            summaries = {
                "Health": f"{service} is {'Degraded' if broken else 'Healthy'}: 2 of 2 replicas ready",
                "Latency": f"p95 latency {2400 if broken else 90} ms (p50 1 ms, p99 3 ms) in the last minute; baseline p95 90 ms",
                "ErrorRate": f"Error rate {18 if broken else 0.2}% in the last minute versus a 0.2% baseline",
                "DbPool": f"Pool utilization {100 if broken else 25}% (max 100%), {37 if broken else 0} waiting requests",
                "Deployments": "2 deployment(s) in the last 7 days; latest 2.4.0",
                "Logs": "5 log lines in the window",
            }
            result: dict[str, Any] = {"unit": "ms", "series": []}
            if operation == "Deployments":
                result = {
                    "deployments": [
                        {"version": "2.4.0", "deployedAtUtc": "2026-12-10T10:00:00Z", "changeSummary": "pool refactor"},
                        {"version": "2.3.1", "deployedAtUtc": "2026-12-01T10:00:00Z", "changeSummary": "fixes"},
                    ]
                }
            self.evidence_calls.append({"body": body, "headers": request.headers})
            return httpx.Response(
                200,
                json={
                    "evidence_id": evidence_id(service, operation),
                    "kind": operation,
                    "service": service,
                    "summary": summaries[operation],
                    "result": result,
                },
            )
        return super()._handle(request)


def test_the_fake_model_refuses_production(tmp_path: Path) -> None:
    development = make_settings(tmp_path, environment="development", model_provider="fake")
    assert create_chat_model(development).with_structured_output is not None
    production = make_settings(tmp_path, environment="development", model_provider="fake")
    object.__setattr__(production, "environment", "production")  # bypass the settings guard
    with pytest.raises(ValueError, match="production"):
        create_chat_model(production)


def test_a_fake_investigation_names_pool_exhaustion_and_proposes_the_rollback(tmp_path: Path) -> None:
    settings = make_settings(tmp_path, environment="test", model_provider="fake")
    model = create_chat_model(settings)
    backend = PaymentScenarioBackend()

    async def scenario():
        harness = Harness(tmp_path, backend=backend, model=model, environment="test")
        try:
            await harness.run(services=SERVICES)
        finally:
            await harness.close()

    asyncio.run(scenario())

    result = backend.results[0]
    assert result["outcome"] == "Succeeded", result
    assert result["triage"]["suspected_services"][0] == "payment-api"
    top = result["hypotheses"][0]
    assert top["title"] == "Database connection pool exhaustion in Payment API"
    assert evidence_id("payment-api", "DbPool") in top["supporting_evidence_ids"]
    assert evidence_id("payment-api", "Deployments") in top["supporting_evidence_ids"]
    assert top["cited_chunk_ids"] == [CHUNK_ID]
    proposal = result["proposal"]
    assert (proposal["action_type"], proposal["target_service"]) == ("RollbackDeployment", "payment-api")
    assert proposal["parameters"] == {"to_version": "2.3.1"}
    assert not result["proposal_rejected"]
    assert backend.events_of("OutputRejected") == []  # every ID it cited was issued to the run
    assert {u["provider"] for u in result["model_usage"]} == {"fake"}


def test_the_app_with_the_fake_model_needs_no_provider_keys(tmp_path: Path) -> None:
    settings = make_settings(
        tmp_path, environment="test", model_provider="fake", openrouter_api_key=None, openrouter_model=None,
        gemini_api_key=None, gemini_model=None,
    )
    backend = PaymentScenarioBackend()
    from investigation_support import NO_DELAYS
    from test_investigation_api import headers, wait_for

    app = create_app(lambda: settings, outbound_transport=backend.transport, retry_delays=NO_DELAYS)
    with TestClient(app) as client:
        ready = client.get("/health/ready")
        assert ready.status_code == 200 and ready.json()["primary_provider"] == "fake"
        payload = make_request(services=SERVICES).model_dump(mode="json")
        assert client.post("/v1/investigations", json=payload, headers=headers()).status_code == 202
        wait_for(lambda: backend.results)

        report = client.post("/v1/reports", json=report_body(), headers=report_headers())
        assert report.status_code == 200, report.text
        narrative = report.json()
        assert narrative["model_usage"]["provider"] == "fake"
        # The narrator already validated it; check it again against the request to be explicit.
        validate_narrative(
            ReportNarrativeOutput(**narrative["narrative"]), ReportRequest.model_validate(report_body())
        )

    assert backend.results[0]["outcome"] == "Succeeded"
    assert backend.results[0]["hypotheses"][0]["title"].startswith("Database connection pool exhaustion")
