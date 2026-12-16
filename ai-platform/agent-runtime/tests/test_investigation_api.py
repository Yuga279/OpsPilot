import pytest
import time
from pathlib import Path

from fastapi.testclient import TestClient
from investigation_support import (
    FakeBackend,
    FakeModel,
    NO_DELAYS,
    TASK_ID,
    TENANT,
    chat,
    make_request,
    make_settings,
)

from opspilot_agent.main import create_app

WORKER_TOKEN = "worker-to-agent"


def headers(**overrides: str | None) -> dict[str, str]:
    values: dict[str, str | None] = {
        "Authorization": f"Bearer {WORKER_TOKEN}",
        "X-Service-Name": "dotnet-worker",
        "X-Tenant-Id": TENANT,
        "X-Correlation-Id": "corr-1",
        "X-Request-Id": "req-1",
        "traceparent": "00-" + "a" * 32 + "-" + "b" * 16 + "-01",
        "Idempotency-Key": "k-1",
    }
    values.update(overrides)
    return {name: value for name, value in values.items() if value is not None}


def body() -> dict:
    return make_request().model_dump(mode="json")


def build(tmp_path: Path, backend: FakeBackend | None = None, model: FakeModel | None = None, **settings):
    backend = backend or FakeBackend()
    model = model or FakeModel()
    configuration = make_settings(tmp_path, **settings)
    app = create_app(
        lambda: configuration,
        model_factory=lambda _: chat(model),
        outbound_transport=backend.transport,
        retry_delays=NO_DELAYS,
    )
    return app, backend, model


def wait_for(predicate, seconds: float = 10.0) -> None:
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(0.05)
    raise AssertionError("condition not reached")


@pytest.mark.failure_injection
def test_post_runs_the_graph_in_the_background_and_is_idempotent(tmp_path: Path) -> None:
    app, backend, model = build(tmp_path)
    with TestClient(app) as client:
        response = client.post("/v1/investigations", json=body(), headers=headers())
        assert response.status_code == 202
        assert response.json() == {"task_id": TASK_ID, "state": "accepted"}
        wait_for(lambda: backend.results)
        assert backend.results[0]["outcome"] == "Succeeded"
        # The run records itself as completed only after the result callback returns; until then a repeat
        # start correctly answers "running". Wait for the background task on the app's own loop.
        client.portal.call(app.state.runner.wait_idle)

        # a finished checkpoint re-posts the stored result
        again = client.post("/v1/investigations", json=body(), headers=headers())
        assert again.status_code == 202 and again.json()["state"] == "completed"
        time.sleep(0.2)
        assert len(backend.results) == 1  # acknowledged earlier: nothing is re-posted
    assert model.count("TriageOutput") == 1


def test_missing_or_wrong_credentials_are_rejected(tmp_path: Path) -> None:
    app, backend, _ = build(tmp_path)
    with TestClient(app) as client:
        assert client.post("/v1/investigations", json=body()).status_code == 401
        wrong_token = client.post("/v1/investigations", json=body(), headers=headers(Authorization="Bearer nope"))
        assert wrong_token.status_code == 401
        # the right token presented under another caller name is not the worker
        wrong_caller = client.post("/v1/investigations", json=body(), headers=headers(**{"X-Service-Name": "agent-runtime"}))
        assert wrong_caller.status_code == 401
        other_caller = client.post("/v1/investigations", json=body(), headers=headers(**{"X-Service-Name": "dotnet-api"}))
        assert other_caller.status_code == 401
    assert backend.results == [] and backend.events == []


def test_missing_context_headers_are_a_400(tmp_path: Path) -> None:
    app, _, _ = build(tmp_path)
    with TestClient(app) as client:
        for name in ("X-Tenant-Id", "X-Correlation-Id", "X-Request-Id", "traceparent", "Idempotency-Key"):
            response = client.post("/v1/investigations", json=body(), headers=headers(**{name: None}))
            assert response.status_code == 400, name
            assert response.json()["missing_headers"] == [name]


def test_invalid_body_is_a_400(tmp_path: Path) -> None:
    app, _, _ = build(tmp_path)
    with TestClient(app) as client:
        bad = body()
        del bad["incident"]
        assert client.post("/v1/investigations", json=bad, headers=headers()).status_code == 400
        bad = body()
        bad["task_id"] = "not-a-guid"
        assert client.post("/v1/investigations", json=bad, headers=headers()).status_code == 400
        bad = body()
        bad["services"] = []
        assert client.post("/v1/investigations", json=bad, headers=headers()).status_code == 400


def test_not_configured_is_a_503(tmp_path: Path) -> None:
    app, _, _ = build(tmp_path, agent_runtime_to_api_token=None)
    with TestClient(app) as client:
        response = client.post("/v1/investigations", json=body(), headers=headers())
        assert response.status_code == 503
        assert response.json()["detail"]["missing_configuration"] == ["AGENT_RUNTIME_TO_API_TOKEN"]


def test_ready_requires_the_api_token(tmp_path: Path) -> None:
    app, _, _ = build(tmp_path, agent_runtime_to_api_token=None)
    with TestClient(app) as client:
        response = client.get("/health/ready")
        assert response.status_code == 503
        assert "AGENT_RUNTIME_TO_API_TOKEN" in response.json()["detail"]["missing_configuration"]
    app, _, _ = build(tmp_path)
    with TestClient(app) as client:
        assert client.get("/health/ready").status_code == 200


def test_null_incident_description_and_service_key_are_accepted(tmp_path: Path) -> None:
    app, backend, model = build(tmp_path)
    payload = body()
    payload["incident"]["description"] = None
    payload["incident"]["service_key"] = None
    with TestClient(app) as client:
        response = client.post("/v1/investigations", json=payload, headers=headers())
        assert response.status_code == 202
        wait_for(lambda: backend.results)
    assert backend.results[0]["outcome"] == "Succeeded"
    assert model.count("TriageOutput") == 1
