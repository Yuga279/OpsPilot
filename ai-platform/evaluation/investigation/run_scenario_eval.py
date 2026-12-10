"""Phase 4 scenario evaluation (ADR 0030): run the seeded Payment API investigation N times.

Drives the running stack through the public API exactly as the UI does (dev sign-in,
start, poll the task, read hypotheses and evidence), so it measures the real model,
the real evidence path and the real .NET validation. It needs all five apps running
against a database seeded with `scripts/Seed-DevelopmentData.ps1`.

    # from ai-platform/
    uv run --package opspilot-agent-runtime python evaluation/investigation/run_scenario_eval.py \
        --api http://localhost:5270 --runs 5

Pass criteria (Phase 4 plan): the top hypothesis names the Payment API's database
connection-pool exhaustion in at least 4 of 5 runs, and every hypothesis in every run
cites only evidence issued to its task. A hypothesis that cites no evidence passes only
if .NET stored it as Unverified (ADR 0024); a failed run counts against both criteria.
"""

from __future__ import annotations

import argparse
import json
import re
import sys
import time
import uuid
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

import httpx

ENGINEER = "10000000-0000-0000-0000-000000000002"
SCENARIO_TITLE = "Payment API checkout failures and high latency"
TERMINAL = {"Succeeded", "Failed", "Cancelled", "TimedOut"}
REPORTS = Path(__file__).resolve().parents[1] / "reports"

# The top hypothesis must name pool exhaustion (or an equivalent wording) for the Payment API.
_POOL = re.compile(r"\b(connection[- ]?pool|db pool|database pool|pool)\b", re.IGNORECASE)
_EXHAUSTION = re.compile(r"exhaust|saturat|leak|starv|100\s?%|depleted|no (free|available) connections", re.IGNORECASE)
_PAYMENT = re.compile(r"payment", re.IGNORECASE)


def names_pool_exhaustion(hypothesis: dict[str, Any]) -> bool:
    text = f"{hypothesis.get('title', '')} {hypothesis.get('statement', '')}"
    return bool(_POOL.search(text) and _EXHAUSTION.search(text) and _PAYMENT.search(text))


def run_once(client: httpx.Client, incident_id: str, timeout_s: float) -> dict[str, Any]:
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
    items = sorted(hypotheses.get("items", []), key=lambda item: item["rank"])

    checked = []
    for item in items:
        evidence_ids = item.get("supportingEvidenceIds", [])
        checked.append({
            "rank": item["rank"],
            "status": item["status"],
            "confidence": item["confidence"],
            "title": item["title"],
            "statement": item["statement"],
            "evidence_count": len(evidence_ids),
            # Every cited ID must resolve to evidence issued to this task. A hypothesis with no
            # evidence is acceptable only when .NET stored it as Unverified (ADR 0024).
            "evidence_valid": all(eid in issued for eid in evidence_ids)
            and (bool(evidence_ids) or item["status"] == "Unverified"),
            "citations": [
                {"chunk_id": c["chunkId"], "document": c["documentTitle"], "heading": c.get("headingPath")}
                for c in item.get("citations", [])
            ],
        })

    top = items[0] if items else None
    proposal = task.get("proposal")
    return {
        "task_id": task_id,
        "status": task["status"],
        "attempt": task.get("attempt"),
        "error_code": task.get("errorCode"),
        "duration_s": duration,
        "fallback_used": task.get("fallbackUsed"),
        "models": sorted({f"{u['provider']}:{u['model']}" for u in task.get("modelUsage", [])}),
        "top_names_pool_exhaustion": bool(top and names_pool_exhaustion(top)),
        "all_hypotheses_cite_valid_evidence": bool(checked) and all(h["evidence_valid"] for h in checked),
        "runbook_citations": sum(len(h["citations"]) for h in checked),
        "proposal": None if not proposal else {
            "action_type": proposal["actionType"],
            "target_service": proposal["targetService"],
            "parameters": proposal["parameters"],
        },
        "proposal_rejected": task.get("proposalRejected"),
        "hypotheses": checked,
    }


def write_report(report: dict[str, Any]) -> Path:
    REPORTS.mkdir(parents=True, exist_ok=True)
    stem = REPORTS / f"investigation-{report['started_utc'][:10]}-live"
    stem.with_suffix(".json").write_text(json.dumps(report, indent=2), encoding="utf-8")

    lines = [
        f"# Investigation scenario evaluation — {report['started_utc'][:10]} (live)",
        "",
        f"Scenario `payment-db-pool-exhaustion`, incident \"{SCENARIO_TITLE}\", {report['runs']} runs "
        f"against `{report['api']}`. Started {report['started_utc']}, finished {report['finished_utc']}.",
        "",
        "| Criterion | Result | Required | Pass |",
        "|---|---|---|---|",
        f"| Top hypothesis names Payment API pool exhaustion | {report['top_hits']} of {report['runs']} | ≥ {report['required_hits']} | {'yes' if report['pass_top'] else 'no'} |",
        f"| Every hypothesis cites valid evidence | {report['valid_runs']} of {report['runs']} runs | all | {'yes' if report['pass_valid'] else 'no'} |",
        "",
        "| Run | Status | Time (s) | Models | Top hypothesis | Pool exhaustion | Evidence valid | Runbook citations | Proposal |",
        "|---|---|---|---|---|---|---|---|---|",
    ]
    for index, run in enumerate(report["results"], start=1):
        if "error" in run and "status" not in run:
            lines.append(f"| {index} | error: {run['error']} | | | | | | | |")
            continue
        top = run["hypotheses"][0]["title"] if run["hypotheses"] else "—"
        proposal = run["proposal"]
        proposal_text = f"{proposal['action_type']} {proposal['target_service']} {json.dumps(proposal['parameters'])}" if proposal else ("rejected" if run["proposal_rejected"] else "none")
        lines.append(
            f"| {index} | {run['status']} (attempt {run['attempt']}) | {run['duration_s']} | {', '.join(run['models'])} | {top} | "
            f"{'yes' if run['top_names_pool_exhaustion'] else 'no'} | {'yes' if run['all_hypotheses_cite_valid_evidence'] else 'no'} | "
            f"{run['runbook_citations']} | {proposal_text} |"
        )
    lines += ["", "## Top hypothesis per run", ""]
    for index, run in enumerate(report["results"], start=1):
        if run.get("hypotheses"):
            top = run["hypotheses"][0]
            lines.append(f"{index}. **{top['title']}** ({top['status']}, confidence {top['confidence']}): {top['statement']}")
    stem.with_suffix(".md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    return stem


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--api", default="http://localhost:5270")
    parser.add_argument("--runs", type=int, default=5)
    parser.add_argument("--required", type=int, default=4)
    parser.add_argument("--timeout", type=float, default=600, help="seconds to wait for one run")
    args = parser.parse_args()

    started = datetime.now(UTC).isoformat(timespec="seconds")
    results: list[dict[str, Any]] = []
    with httpx.Client(base_url=args.api, timeout=30) as client:
        client.post("/api/dev/sign-in", json={"userId": ENGINEER}).raise_for_status()
        incidents = client.get("/api/incidents", params={"search": SCENARIO_TITLE}).json()["items"]
        if not incidents:
            print("The seeded scenario incident was not found; run scripts/Seed-DevelopmentData.ps1.", file=sys.stderr)
            return 2
        incident_id = incidents[0]["id"]
        for index in range(1, args.runs + 1):
            result = run_once(client, incident_id, args.timeout)
            results.append(result)
            print(f"run {index}: {result.get('status', result.get('error'))} "
                  f"top_pool={result.get('top_names_pool_exhaustion')} valid={result.get('all_hypotheses_cite_valid_evidence')} "
                  f"({result.get('duration_s')} s)", flush=True)

    top_hits = sum(1 for r in results if r.get("top_names_pool_exhaustion"))
    valid_runs = sum(1 for r in results if r.get("all_hypotheses_cite_valid_evidence"))
    report = {
        "mode": "live",
        "api": args.api,
        "runs": args.runs,
        "required_hits": args.required,
        "started_utc": started,
        "finished_utc": datetime.now(UTC).isoformat(timespec="seconds"),
        "top_hits": top_hits,
        "valid_runs": valid_runs,
        "pass_top": top_hits >= args.required,
        "pass_valid": valid_runs == args.runs,
        "results": results,
    }
    stem = write_report(report)
    print(f"Wrote {stem}.md and .json")
    print(f"top hypothesis names pool exhaustion: {top_hits}/{args.runs} (>= {args.required}) -> {'pass' if report['pass_top'] else 'FAIL'}")
    print(f"every hypothesis cites valid evidence: {valid_runs}/{args.runs} -> {'pass' if report['pass_valid'] else 'FAIL'}")
    return 0 if report["pass_top"] and report["pass_valid"] else 1


if __name__ == "__main__":
    sys.exit(main())
