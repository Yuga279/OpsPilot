"""Agent evaluation (ADR 0030): run each simulated scenario N times against the running stack.

Drives the public API exactly as the UI does (dev sign-in, start, poll the task, read
hypotheses and evidence), so it measures the real model, the real evidence path and the
real .NET validation. It needs all five apps running in Development against a database
seeded with `scripts/Seed-DevelopmentData.ps1`.

For each scenario the runner signs in as the seeded Admin and resets the tenant's
simulation to that scenario (`POST /api/dev/simulation/reset?scenario=...`), signs in as
the seeded Engineer and creates a fresh incident for it (the payment scenario reuses the
seeded incident), then runs the investigation `--runs` times. When `--agent-metrics`
points at the Agent Runtime's `/metrics`, token usage per run comes from the
`opspilot_llm_tokens_total` counter before and after each run.

    # from ai-platform/
    uv run --package opspilot-agent-runtime python evaluation/investigation/run_scenario_eval.py \
        --api http://localhost:5270 --agent-metrics http://127.0.0.1:8002/metrics --runs 5

Real-model runs consume provider quota and are never part of CI (ADR 0015). Thresholds
and scoring are in `scoring.py`. Nothing is reported as passing without a run.
"""

from __future__ import annotations

import argparse
import json
import sys
import time
import uuid
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

import httpx

sys.path.insert(0, str(Path(__file__).resolve().parent))
from scoring import SCENARIOS, Scenario, check_run, summarize, token_delta, token_totals  # noqa: E402

ENGINEER = "10000000-0000-0000-0000-000000000002"
ADMIN = "10000000-0000-0000-0000-000000000004"
TERMINAL = {"Succeeded", "Failed", "Cancelled", "TimedOut"}
STARTABLE = {"New", "Triaging", "Investigating"}  # incident statuses from which an investigation may start
REPORTS = Path(__file__).resolve().parents[1] / "reports"


def sign_in(client: httpx.Client, user_id: str) -> None:
    client.post("/api/auth/sign-out")
    client.post("/api/dev/sign-in", json={"userId": user_id}).raise_for_status()


def prepare_incident(client: httpx.Client, scenario: Scenario) -> str:
    sign_in(client, ADMIN)
    response = client.post("/api/dev/simulation/reset", params={"scenario": scenario.id})
    if response.status_code != 200:
        raise RuntimeError(f"Resetting the simulation to {scenario.id} returned {response.status_code}: {response.text[:300]}")
    sign_in(client, ENGINEER)
    if scenario.id == "payment-db-pool-exhaustion":
        # Reuse the seeded incident only while an investigation can still start on it (it may have been
        # remediated and resolved by an earlier demo); otherwise create a fresh one like the other scenarios.
        found = client.get("/api/incidents", params={"search": scenario.title}).json()["items"]
        startable = [item for item in found if item.get("status") in STARTABLE]
        if startable:
            return startable[0]["id"]
    services = {s["key"]: s["id"] for s in client.get("/api/services").json()}
    created = client.post("/api/incidents", json={
        "title": f"{scenario.title} (eval {datetime.now(UTC):%H%M%S})",
        "description": scenario.description,
        "severity": scenario.severity,
        "environment": "Production",
        "serviceId": services.get(scenario.service_key),
        "assigneeId": None,
    })
    created.raise_for_status()
    return created.json()["id"]


def scrape_tokens(metrics_url: str | None) -> dict[str, float] | None:
    if not metrics_url:
        return None
    try:
        return token_totals(httpx.get(metrics_url, timeout=5).text)
    except httpx.HTTPError:
        return None


def run_once(client: httpx.Client, scenario: Scenario, incident_id: str, timeout_s: float, metrics_url: str | None) -> dict[str, Any]:
    before = scrape_tokens(metrics_url)
    started = time.monotonic()
    response = client.post(
        f"/api/incidents/{incident_id}/investigations", headers={"Idempotency-Key": f"eval-{uuid.uuid4()}"}
    )
    if response.status_code != 202:
        return {"error": f"start returned {response.status_code}: {response.text[:300]}"}
    task_id = response.json()["id"]

    task: dict[str, Any] = {}
    while time.monotonic() - started < timeout_s:
        task = client.get(f"/api/tasks/{task_id}").json()
        if task["status"] in TERMINAL:
            break
        time.sleep(3)
    duration = round(time.monotonic() - started, 1)
    if task.get("status") not in TERMINAL:
        return {"task_id": task_id, "error": f"not finished after {timeout_s}s", "duration_s": duration}

    hypotheses = client.get(f"/api/incidents/{incident_id}/hypotheses", params={"taskId": task_id}).json()
    evidence = client.get(f"/api/incidents/{incident_id}/evidence", params={"taskId": task_id}).json()
    issued = {item["id"] for item in evidence.get("items", [])}
    result = check_run(scenario, task, hypotheses.get("items", []), issued)
    result.update({"task_id": task_id, "duration_s": duration})
    after = scrape_tokens(metrics_url)
    if before is not None and after is not None:
        result["tokens"] = token_delta(before, after)
    return result


def _pct(value: float) -> str:
    return f"{value * 100:.0f}%"


def write_report(report: dict[str, Any]) -> Path:
    REPORTS.mkdir(parents=True, exist_ok=True)
    mode = report["mode"]
    stem = REPORTS / f"agent-{report['started_utc'][:10]}-{mode}"
    stem.with_suffix(".json").write_text(json.dumps(report, indent=2), encoding="utf-8")

    lines = [
        f"# Agent evaluation — {report['started_utc'][:10]} ({mode})",
        "",
        *([] if mode == "live" else [
            "Offline run: the Agent Runtime used its deterministic test model (`MODEL_PROVIDER=fake`). This checks the "
            "evaluation pipeline and the .NET validation path only; it is **not** a model-quality measurement and does "
            "not count toward the ADR 0030 thresholds.", ""]),
        f"{report['runs_per_scenario']} runs per scenario against `{report['api']}`. "
        f"Started {report['started_utc']}, finished {report['finished_utc']}. Thresholds (ADR 0030): "
        "top-1 root cause ≥ 80%; schema-valid output, evidence-link validity, citation validity and allowlisted proposals 100%.",
        "",
        "| Scenario | Top-1 | Schema valid | Evidence valid | Citations valid | Allowlisted | Mean time (s) | LLM calls/run | Tokens in/out per run | Pass |",
        "|---|---|---|---|---|---|---|---|---|---|",
    ]
    for scenario_id, block in report["scenarios"].items():
        s = block["summary"]
        tokens = "—" if s["mean_input_tokens"] is None else f"{s['mean_input_tokens']} / {s['mean_output_tokens']}"
        lines.append(
            f"| `{scenario_id}` | {_pct(s['top1_accuracy'])} | {_pct(s['schema_valid_rate'])} | {_pct(s['evidence_valid_rate'])} | "
            f"{_pct(s['citation_valid_rate'])} | {_pct(s['allowlisted_proposal_rate'])} | {s['mean_duration_s']} | "
            f"{s['mean_llm_calls']} | {tokens} | {'yes' if s['passed'] else 'no'} |"
        )
    models = sorted({m for block in report["scenarios"].values() for r in block["results"] for m in r.get("models", [])})
    lines += ["", f"Providers and models used: {', '.join(models) or 'none recorded'}.", ""]
    for scenario_id, block in report["scenarios"].items():
        lines += [f"## {scenario_id}", "", f"True cause: {block['cause']}.", "",
                  "| Run | Status | Time (s) | Top hypothesis | Correct | Proposal |", "|---|---|---|---|---|---|"]
        for index, run in enumerate(block["results"], start=1):
            if "status" not in run:
                lines.append(f"| {index} | error: {run.get('error')} | {run.get('duration_s', '')} | | no | |")
                continue
            top = run["hypotheses"][0]["title"] if run["hypotheses"] else "—"
            proposal = run["proposal"]
            text = (f"{proposal['action_type']} {proposal['target_service']} {json.dumps(proposal['parameters'])}"
                    if proposal else ("rejected" if run["proposal_rejected"] else "none"))
            lines.append(f"| {index} | {run['status']} | {run['duration_s']} | {top} | {'yes' if run['top1_correct'] else 'no'} | {text} |")
        lines.append("")
    stem.with_suffix(".md").write_text("\n".join(lines), encoding="utf-8")
    return stem


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--api", default="http://localhost:5270")
    parser.add_argument("--agent-metrics", default=None, help="Agent Runtime /metrics URL for token usage")
    parser.add_argument("--runs", type=int, default=5)
    parser.add_argument("--scenario", action="append", choices=sorted(SCENARIOS), help="repeatable; default all")
    parser.add_argument("--timeout", type=float, default=600, help="seconds to wait for one run")
    args = parser.parse_args()

    started = datetime.now(UTC).isoformat(timespec="seconds")
    blocks: dict[str, Any] = {}
    with httpx.Client(base_url=args.api, timeout=30) as client:
        for scenario_id in args.scenario or list(SCENARIOS):
            scenario = SCENARIOS[scenario_id]
            incident_id = prepare_incident(client, scenario)
            results = []
            for index in range(1, args.runs + 1):
                result = run_once(client, scenario, incident_id, args.timeout, args.agent_metrics)
                results.append(result)
                print(f"{scenario_id} run {index}: {result.get('status', result.get('error'))} "
                      f"top1={result.get('top1_correct')} ({result.get('duration_s')} s)", flush=True)
            blocks[scenario_id] = {"cause": scenario.cause, "incident_id": incident_id,
                                   "summary": summarize(results), "results": results}
        # Leave the demo tenant on the default scenario.
        sign_in(client, ADMIN)
        client.post("/api/dev/simulation/reset", params={"scenario": "payment-db-pool-exhaustion"})

    models = {m for block in blocks.values() for r in block["results"] for m in r.get("models", [])}
    report = {
        # A run is live only when a real provider answered; the test model never counts toward the thresholds.
        "mode": "live" if models and not all(m.startswith("fake:") for m in models) else "offline",
        "api": args.api,
        "runs_per_scenario": args.runs,
        "started_utc": started,
        "finished_utc": datetime.now(UTC).isoformat(timespec="seconds"),
        "scenarios": blocks,
        "passed": all(block["summary"]["passed"] for block in blocks.values()),
    }
    if report["mode"] != "live":
        report["passed"] = False
    stem = write_report(report)
    print(f"Wrote {stem}.md and .json")
    for scenario_id, block in blocks.items():
        s = block["summary"]
        print(f"{scenario_id}: top1 {_pct(s['top1_accuracy'])}, validity {'pass' if s['pass_validity'] else 'FAIL'} -> "
              f"{'pass' if s['passed'] else 'FAIL'}")
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
