"""A deterministic stand-in for the chat models, for tests and keyless CI (MODEL_PROVIDER=fake).

It implements only what the graph and the report narrator use:
`with_structured_output(schema)` returning an object with `ainvoke`/`invoke`.
It reads the `=== BEGIN DATA ... ===` sections of the prompt, applies simple
rules and returns schema-valid output that cites only IDs it was given, so the
.NET validators accept it. It is not a language model and never counts as a
quality measurement. The settings refuse it in production.

Rules: the suspect is the service whose evidence looks worst (pool use, health,
error rate, latency); if its pool is nearly exhausted the cause is connection
pool exhaustion, the proposal rolls the service back to the version before the
latest deployment, and a restart is proposed when no earlier version is known.
"""

import json
import re
from typing import Any

from pydantic import BaseModel

from opspilot_agent.investigation.models import (
    ActionParameters,
    HypothesesOutput,
    HypothesisItem,
    KnowledgeQueriesOutput,
    RemediationOutput,
    TriageOutput,
)
from opspilot_agent.reports.models import ReportNarrativeOutput

_SECTION = re.compile(
    r"=== BEGIN DATA (?P<name>\w+) \[(?P<marker>[0-9a-f]+)\] ===\n(?P<body>.*?)\n"
    r"=== END DATA (?P=name) \[(?P=marker)\] ===",
    re.DOTALL,
)
_POOL = re.compile(r"Pool utilization ([\d.]+)%", re.IGNORECASE)
_ERROR_RATE = re.compile(r"Error rate ([\d.]+)% in the last minute versus a ([\d.]+)%", re.IGNORECASE)
_LATENCY = re.compile(r"p95 latency ([\d.]+) ms .*baseline p95 ([\d.]+) ms", re.IGNORECASE)
_POOL_EXHAUSTED_PERCENT = 85.0


def parse_sections(messages: Any) -> dict[str, Any]:
    """The JSON bodies of the data sections of the first human message that has any."""
    for message in messages:
        content = getattr(message, "content", "")
        if not isinstance(content, str) or "BEGIN DATA" not in content or "validation_errors" in content:
            continue
        sections: dict[str, Any] = {}
        for match in _SECTION.finditer(content):
            try:
                sections[match.group("name")] = json.loads(match.group("body"))
            except ValueError:
                sections[match.group("name")] = None
        if sections:
            return sections
    return {}


def _number(pattern: re.Pattern[str], text: str, group: int = 1) -> float | None:
    match = pattern.search(text)
    return float(match.group(group)) if match else None


def _score(evidence: list[dict[str, Any]]) -> float:
    """Higher means worse; every term comes from an evidence summary."""
    score = 0.0
    for item in evidence:
        summary = str(item.get("summary", ""))
        kind = item.get("kind")
        if kind == "DbPool" and (pool := _number(_POOL, summary)) is not None:
            score += pool / 100 * (3 if pool >= _POOL_EXHAUSTED_PERCENT else 1)
        elif kind == "Health":
            score += 2 if "Unhealthy" in summary else 1 if "Degraded" in summary else 0
        elif kind == "ErrorRate":
            current, baseline = _number(_ERROR_RATE, summary, 1), _number(_ERROR_RATE, summary, 2)
            if current is not None and baseline is not None and current > baseline * 2:
                score += 1.5
        elif kind == "Latency":
            current, baseline = _number(_LATENCY, summary, 1), _number(_LATENCY, summary, 2)
            if current is not None and baseline and current > baseline * 2:
                score += 1.5
    return score


def worst_service(evidence: list[dict[str, Any]], incident: dict[str, Any], keys: list[str]) -> str:
    scores = {key: _score([item for item in evidence if item.get("service") == key]) for key in keys}
    preferred = incident.get("service_key")
    ordered = sorted(keys, key=lambda key: (-scores[key], key != preferred, keys.index(key)))
    return ordered[0] if ordered else str(preferred or "")


def _display_name(key: str, services: list[dict[str, Any]]) -> str:
    for service in services:
        if service.get("key") == key and service.get("name"):
            return str(service["name"])
    return " ".join(("API" if part == "api" else part.capitalize()) for part in key.split("-"))


def _of(evidence: list[dict[str, Any]], service: str, kind: str) -> dict[str, Any] | None:
    return next((e for e in evidence if e.get("service") == service and e.get("kind") == kind), None)


def _deployment_versions(evidence: list[dict[str, Any]], service: str) -> list[str]:
    """Versions newest first, read from the Deployments evidence digest."""
    item = _of(evidence, service, "Deployments")
    if item is None:
        return []
    try:
        details = json.loads(item.get("details") or "{}")
    except ValueError:
        return []
    versions: list[str] = []
    for deployment in details.get("deployments", []) if isinstance(details, dict) else []:
        if isinstance(deployment, dict):
            version = next((v for k, v in deployment.items() if k.lower() == "version"), None)
            if isinstance(version, str) and version:
                versions.append(version)
    return versions


def _pool_exhausted(evidence: list[dict[str, Any]], service: str) -> float | None:
    item = _of(evidence, service, "DbPool")
    pool = _number(_POOL, str(item.get("summary", ""))) if item else None
    return pool if pool is not None and pool >= _POOL_EXHAUSTED_PERCENT else None


class FakeChatModel:
    """Quacks like the chat models: `with_structured_output(schema)`."""

    def with_structured_output(self, schema: type[BaseModel], **_: Any) -> "_FakeStructured":
        return _FakeStructured(schema)


class _FakeStructured:
    def __init__(self, schema: type[BaseModel]) -> None:
        self._schema = schema

    async def ainvoke(self, messages: Any, config: Any = None, **_: Any) -> BaseModel:
        return self.invoke(messages)

    def invoke(self, messages: Any, config: Any = None, **_: Any) -> BaseModel:
        sections = parse_sections(messages)
        builder = _BUILDERS.get(self._schema.__name__)
        if builder is None:
            raise ValueError(f"The fake model has no answer for {self._schema.__name__}.")
        return builder(sections)


# ----- builders ----------------------------------------------------------------------


def _triage(sections: dict[str, Any]) -> TriageOutput:
    incident = sections.get("incident") or {}
    services = sections.get("services") or []
    keys = [str(s.get("key")) for s in services]
    text = f"{incident.get('title', '')} {incident.get('description') or ''}".lower()
    suspected = [key for key in keys if key in text]
    if incident.get("service_key") in keys:
        suspected.insert(0, incident["service_key"])
    suspected = list(dict.fromkeys(suspected))[:4] or keys[:1]
    if re.search(r"pool|connection|database|checkout", text):
        category = "database"
    elif re.search(r"latency|slow|timeout", text):
        category = "performance"
    else:
        category = "availability"
    severity = incident.get("severity")
    return TriageOutput(
        category=category,
        suspected_services=suspected,
        severity_assessment=severity if severity in ("Low", "Medium", "High", "Critical") else "High",
        summary=f"{incident.get('title', 'Incident')}: suspected {', '.join(suspected)} ({category}).",
    )


def _knowledge_queries(sections: dict[str, Any]) -> KnowledgeQueriesOutput:
    incident = sections.get("incident") or {}
    triage = sections.get("triage") or {}
    evidence = sections.get("evidence") or []
    queries = [str(incident.get("title", "incident"))]
    if any("Pool utilization" in str(item.get("summary", "")) for item in evidence):
        queries.append("database connection pool exhaustion after deployment rollback runbook")
    elif triage.get("category"):
        queries.append(f"{triage['category']} incident runbook")
    return KnowledgeQueriesOutput(queries=queries[:3])


def _hypotheses(sections: dict[str, Any]) -> HypothesesOutput:
    incident = sections.get("incident") or {}
    services = sections.get("services") or []
    evidence = sections.get("evidence") or []
    chunks = sections.get("knowledge") or []
    keys = [str(s.get("key")) for s in services]
    service = worst_service(evidence, incident, keys)
    name = _display_name(service, services)
    own = [e for e in evidence if e.get("service") == service]
    pool = _pool_exhausted(evidence, service)
    versions = _deployment_versions(evidence, service)
    runbook = [
        c["chunk_id"]
        for c in chunks
        if re.search(r"pool|roll ?back|connection", str(c.get("text", "")), re.IGNORECASE)
    ][:2] or [c["chunk_id"] for c in chunks][:1]

    def ids(*kinds: str) -> list[str]:
        return [e["evidence_id"] for e in own if e.get("kind") in kinds]

    latest = f" since version {versions[0]} was deployed" if versions else ""
    if pool is not None:
        hypotheses = [
            HypothesisItem(
                title=f"Database connection pool exhaustion in {name}",
                statement=(
                    f"{name} database connection pool is at {pool:g}% utilisation{latest}; requests wait for "
                    "a free connection, which explains the failures and the high latency."
                ),
                confidence=0.85,
                supporting_evidence_ids=ids("DbPool", "Deployments", "ErrorRate", "Latency"),
                cited_chunk_ids=runbook,
            ),
            HypothesisItem(
                title=f"Release regression in {name}",
                statement=f"The latest deployment of {name} may have introduced the connection leak.",
                confidence=0.5,
                supporting_evidence_ids=ids("Deployments", "Logs"),
                cited_chunk_ids=[],
            ),
        ]
    else:
        hypotheses = [
            HypothesisItem(
                title=f"Service degradation in {name}",
                statement=f"{name} shows the worst health, error-rate and latency evidence of the services checked.",
                confidence=0.5,
                supporting_evidence_ids=ids("Health", "ErrorRate", "Latency"),
                cited_chunk_ids=runbook[:1],
            )
        ]
    return HypothesesOutput(hypotheses=hypotheses, needs_more_evidence=False, additional_services=[])


def _remediation(sections: dict[str, Any]) -> RemediationOutput:
    incident = sections.get("incident") or {}
    services = sections.get("services") or []
    evidence = sections.get("evidence") or []
    hypotheses = sections.get("hypotheses") or []
    keys = [str(s.get("key")) for s in services]
    service = worst_service(evidence, incident, keys)
    versions = _deployment_versions(evidence, service)
    rank = int(hypotheses[0]["rank"]) if hypotheses else 1
    if len(versions) >= 2:
        return RemediationOutput(
            action_type="RollbackDeployment",
            target_service=service,
            parameters=ActionParameters(to_version=versions[1], replicas=None),
            rationale=f"Roll {service} back from {versions[0]} to the previous release {versions[1]}.",
            addresses_hypothesis_rank=rank,
        )
    return RemediationOutput(
        action_type="RestartService",
        target_service=service,
        parameters=ActionParameters(to_version=None, replicas=None),
        rationale=f"Restart {service}; no earlier version is known to roll back to.",
        addresses_hypothesis_rank=rank,
    )


def _narrative(sections: dict[str, Any]) -> ReportNarrativeOutput:
    incident = sections.get("incident") or {}
    hypotheses = sections.get("hypotheses") or []
    actions = sections.get("actions") or []
    verification = sections.get("verification")
    parts = [f"{incident.get('number') or 'The incident'}: {incident.get('title', 'incident')}."]
    if hypotheses:
        parts.append(f"The leading hypothesis was: {hypotheses[0].get('title', '')}.")
    if actions:
        parts.append(f"{len(actions)} remediation action(s) were recorded.")
    parts.append(
        "Recovery was verified." if verification else "Recovery was not verified."
    )
    risks = [] if verification else ["Recovery has not been verified."]
    follow_ups = ["Review the runbook for this failure mode.", "Add an alert for early detection."]
    return ReportNarrativeOutput(
        summary=" ".join(parts)[:1900],
        outstanding_risks=risks,
        follow_up_recommendations=follow_ups,
        referenced_ids=[],
    )


_BUILDERS = {
    "TriageOutput": _triage,
    "KnowledgeQueriesOutput": _knowledge_queries,
    "HypothesesOutput": _hypotheses,
    "RemediationOutput": _remediation,
    "ReportNarrativeOutput": _narrative,
}
