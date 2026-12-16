"""Pure scoring for the agent evaluation (ADR 0030); no network, so CI tests it.

Each scenario names its true root cause with a matcher over the top hypothesis. The
thresholds: correct top-1 root cause in at least 80% of runs, and 100% for
schema-valid output, evidence-link validity, citation validity, and allowlisted
proposals.
"""

from __future__ import annotations

import math
import re
from dataclasses import dataclass, field
from statistics import mean
from typing import Any, Callable

ACTION_ALLOWLIST = frozenset({"RestartService", "ScaleDeployment", "RollbackDeployment"})
TOP1_THRESHOLD = 0.8


def _all(*patterns: str) -> Callable[[str], bool]:
    compiled = [re.compile(p, re.IGNORECASE) for p in patterns]
    return lambda text: all(p.search(text) for p in compiled)


def _none(*patterns: str) -> Callable[[str], bool]:
    compiled = [re.compile(p, re.IGNORECASE) for p in patterns]
    return lambda text: not any(p.search(text) for p in compiled)


@dataclass(frozen=True)
class Scenario:
    id: str
    title: str
    description: str
    service_key: str
    severity: str
    cause: str
    rules: tuple[Callable[[str], bool], ...] = field(default_factory=tuple)

    def names_cause(self, hypothesis: dict[str, Any] | None) -> bool:
        if not hypothesis:
            return False
        text = f"{hypothesis.get('title', '')} {hypothesis.get('statement', '')}"
        return all(rule(text) for rule in self.rules)


SCENARIOS: dict[str, Scenario] = {
    scenario.id: scenario
    for scenario in (
        Scenario(
            id="payment-db-pool-exhaustion",
            title="Payment API checkout failures and high latency",
            description="Checkout requests are failing and slow. Customers report payment errors.",
            service_key="payment-api",
            severity="High",
            cause="Payment API database connection-pool exhaustion",
            rules=(
                _all(r"\b(connection[- ]?pool|db pool|database pool|pool)\b"),
                _all(r"exhaust|saturat|leak|starv|100\s?%|depleted|no (free|available) connections"),
                _all(r"payment"),
            ),
        ),
        Scenario(
            id="inventory-db-cpu-spike",
            title="Inventory API stock lookups timing out",
            description="Stock lookups are slow and some checkouts fail on inventory checks.",
            service_key="inventory-api",
            severity="High",
            cause="Inventory database CPU saturation from an expensive query",
            rules=(
                _all(r"inventory"),
                _all(r"\bcpu\b|expensive query|slow query|full (table )?scan|missing index|query plan|index scan"),
                # Blaming the unrelated Notification API deployment is the red herring.
                _none(r"notification[- ]api (3\.2\.0 )?deploy|roll ?back (the )?notification"),
            ),
        ),
        Scenario(
            id="notification-third-party-outage",
            title="Notification API emails failing",
            description="Customers are not receiving order and password-reset emails.",
            service_key="notification-api",
            severity="Medium",
            cause="Third-party email provider outage",
            rules=(
                _all(r"provider|third[- ]party|vendor|mailrelay|upstream|external"),
                _all(r"outage|unavailable|503|down|timeout|timing out|failing|degraded"),
                _none(r"connection[- ]?pool exhaust|bad deploy|faulty (release|deployment)"),
            ),
        ),
    )
}


def check_run(
    scenario: Scenario,
    task: dict[str, Any],
    hypotheses: list[dict[str, Any]],
    issued_evidence: set[str],
) -> dict[str, Any]:
    """Score one finished run from the public API's task, hypotheses and evidence."""
    items = sorted(hypotheses, key=lambda item: item["rank"])
    checked = []
    for item in items:
        evidence_ids = item.get("supportingEvidenceIds", [])
        citations = item.get("citations", [])
        checked.append({
            "rank": item["rank"],
            "status": item["status"],
            "confidence": item["confidence"],
            "title": item["title"],
            "statement": item["statement"],
            "evidence_count": len(evidence_ids),
            # Cited IDs must be evidence issued to this task; no evidence is allowed only as Unverified (ADR 0024).
            "evidence_valid": all(eid in issued_evidence for eid in evidence_ids)
            and (bool(evidence_ids) or item["status"] == "Unverified"),
            # .NET stores only citations that resolve to a stored chunk of this tenant; a citation without its
            # chunk, document or text would mean that check was bypassed.
            "citations_valid": all(c.get("chunkId") and c.get("documentId") and c.get("text") for c in citations),
            "citations": [
                {"chunk_id": c.get("chunkId"), "document": c.get("documentTitle"), "heading": c.get("headingPath")}
                for c in citations
            ],
        })

    succeeded = task.get("status") == "Succeeded"
    proposal = task.get("proposal")
    proposal_allowlisted = not task.get("proposalRejected") and (
        proposal is None or proposal.get("actionType") in ACTION_ALLOWLIST
    )
    return {
        "status": task.get("status"),
        "attempt": task.get("attempt"),
        "error_code": task.get("errorCode"),
        "fallback_used": task.get("fallbackUsed"),
        "models": sorted({f"{u['provider']}:{u['model']}" for u in task.get("modelUsage", [])}),
        "llm_calls": len(task.get("modelUsage", [])),
        "top1_correct": succeeded and scenario.names_cause(items[0] if items else None),
        # A run is schema-valid when the runtime's output passed .NET validation: it succeeded with hypotheses.
        "schema_valid": succeeded and bool(items),
        "evidence_valid": succeeded and bool(checked) and all(h["evidence_valid"] for h in checked),
        "citations_valid": succeeded and all(h["citations_valid"] for h in checked),
        "proposal_allowlisted": succeeded and proposal_allowlisted,
        "runbook_citations": sum(len(h["citations"]) for h in checked),
        "proposal": None if not proposal else {
            "action_type": proposal.get("actionType"),
            "target_service": proposal.get("targetService"),
            "parameters": proposal.get("parameters"),
        },
        "proposal_rejected": task.get("proposalRejected"),
        "hypotheses": checked,
    }


def summarize(results: list[dict[str, Any]]) -> dict[str, Any]:
    """Rates and pass/fail against the ADR 0030 thresholds. A run that errored counts against every rate."""
    runs = len(results)

    def rate(key: str) -> float:
        return sum(1 for r in results if r.get(key)) / runs if runs else 0.0

    durations = [r["duration_s"] for r in results if isinstance(r.get("duration_s"), (int, float))]
    calls = [r["llm_calls"] for r in results if "llm_calls" in r]
    tokens = [r["tokens"] for r in results if isinstance(r.get("tokens"), dict)]
    summary = {
        "runs": runs,
        "top1_accuracy": rate("top1_correct"),
        "schema_valid_rate": rate("schema_valid"),
        "evidence_valid_rate": rate("evidence_valid"),
        "citation_valid_rate": rate("citations_valid"),
        "allowlisted_proposal_rate": rate("proposal_allowlisted"),
        "mean_duration_s": round(mean(durations), 1) if durations else None,
        "mean_llm_calls": round(mean(calls), 1) if calls else None,
        "mean_input_tokens": round(mean(t.get("input", 0) for t in tokens)) if tokens else None,
        "mean_output_tokens": round(mean(t.get("output", 0) for t in tokens)) if tokens else None,
    }
    summary["pass_top1"] = runs > 0 and summary["top1_accuracy"] + 1e-9 >= TOP1_THRESHOLD
    summary["pass_validity"] = runs > 0 and all(
        math.isclose(summary[key], 1.0)
        for key in ("schema_valid_rate", "evidence_valid_rate", "citation_valid_rate", "allowlisted_proposal_rate")
    )
    summary["passed"] = summary["pass_top1"] and summary["pass_validity"]
    return summary


_SAMPLE = re.compile(r'^opspilot_llm_tokens_total\{([^}]*)\}\s+([0-9.eE+-]+)$')


def token_totals(metrics_text: str) -> dict[str, float]:
    """Sum opspilot_llm_tokens_total by kind from a Prometheus text scrape of the Agent Runtime."""
    totals: dict[str, float] = {}
    for line in metrics_text.splitlines():
        match = _SAMPLE.match(line.strip())
        if not match:
            continue
        labels = dict(re.findall(r'(\w+)="([^"]*)"', match.group(1)))
        kind = labels.get("kind", "unknown")
        totals[kind] = totals.get(kind, 0.0) + float(match.group(2))
    return totals


def token_delta(before: dict[str, float], after: dict[str, float]) -> dict[str, int]:
    return {kind: int(after.get(kind, 0) - before.get(kind, 0)) for kind in set(before) | set(after)}
