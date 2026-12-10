"""Evidence-linked output validation (ADR 0024).

Pure functions. The model's citations are never trusted: evidence IDs must have
been issued to this run, chunk IDs must have been returned by this run's RAG
searches, and the action must be on the allowlist.
"""

import logging
from dataclasses import dataclass, field
from typing import Any

from opspilot_agent.investigation.errors import OutputValidationError
from opspilot_agent.investigation.models import (
    ACTION_ALLOWLIST,
    HypothesesOutput,
    RemediationOutput,
)

logger = logging.getLogger(__name__)

MAX_HYPOTHESES = 5
MIN_REPLICAS, MAX_REPLICAS = 1, 20


@dataclass
class Removals:
    evidence_ids: list[str] = field(default_factory=list)
    chunk_ids: list[str] = field(default_factory=list)

    def __bool__(self) -> bool:
        return bool(self.evidence_ids or self.chunk_ids)


def validate_hypotheses_shape(output: HypothesesOutput) -> HypothesesOutput:
    if not output.hypotheses:
        raise OutputValidationError("hypotheses must contain at least one item")
    for item in output.hypotheses:
        if not item.title.strip() or not item.statement.strip():
            raise OutputValidationError("every hypothesis needs a title and a statement")
    return output


def sanitize_hypotheses(
    hypotheses: list[dict[str, Any]],
    issued_evidence_ids: set[str],
    issued_chunk_ids: set[str],
) -> tuple[list[dict[str, Any]], Removals]:
    """Drop invented IDs; keep every hypothesis (those without evidence are Unverified downstream)."""
    removals = Removals()
    cleaned: list[dict[str, Any]] = []
    for rank, item in enumerate(hypotheses[:MAX_HYPOTHESES], start=1):
        evidence = _dedupe(str(value) for value in item.get("supporting_evidence_ids", []))
        chunks = _dedupe(str(value) for value in item.get("cited_chunk_ids", []))
        removals.evidence_ids += [value for value in evidence if value not in issued_evidence_ids]
        removals.chunk_ids += [value for value in chunks if value not in issued_chunk_ids]
        try:
            confidence = float(item.get("confidence", 0.0))
        except (TypeError, ValueError):
            confidence = 0.0
        cleaned.append(
            {
                "rank": rank,
                "title": str(item.get("title", "")).strip()[:200],
                "statement": str(item.get("statement", "")).strip()[:4000],
                "confidence": min(1.0, max(0.0, confidence)),
                "supporting_evidence_ids": [v for v in evidence if v in issued_evidence_ids],
                "cited_chunk_ids": [v for v in chunks if v in issued_chunk_ids],
            }
        )
    if removals:
        logger.warning(
            "Removed %d invented evidence IDs and %d invented chunk IDs from model output.",
            len(removals.evidence_ids),
            len(removals.chunk_ids),
        )
    return cleaned, removals


def is_unverified(hypothesis: dict[str, Any]) -> bool:
    return not hypothesis.get("supporting_evidence_ids")


def validate_remediation_shape(output: RemediationOutput, ranks: set[int]) -> RemediationOutput:
    """Format-level checks; failures are retried once, then fail the node."""
    if output.addresses_hypothesis_rank not in ranks:
        raise OutputValidationError(
            f"addresses_hypothesis_rank must be one of {sorted(ranks)}"
        )
    if not output.rationale.strip():
        raise OutputValidationError("rationale must not be empty")
    return output


def build_proposal(
    output: RemediationOutput,
    *,
    service_keys: list[str],
    environment: str,
) -> tuple[dict[str, Any] | None, str | None]:
    """Return (proposal, rejection_reason). A rejected proposal is dropped, not retried."""
    if output.action_type not in ACTION_ALLOWLIST:
        return None, "The proposed action type is not on the allowlist."
    if output.target_service not in service_keys:
        return None, "The proposed target service is not a known service."
    parameters: dict[str, Any] = {}
    if output.action_type == "RollbackDeployment":
        version = (output.parameters.to_version or "").strip()
        if not version or len(version) > 100:
            return None, "RollbackDeployment needs a valid to_version."
        parameters["to_version"] = version
    elif output.action_type == "ScaleDeployment":
        replicas = output.parameters.replicas
        if replicas is None or not MIN_REPLICAS <= replicas <= MAX_REPLICAS:
            return None, f"ScaleDeployment needs replicas between {MIN_REPLICAS} and {MAX_REPLICAS}."
        parameters["replicas"] = replicas
    return (
        {
            "action_type": output.action_type,
            "target_service": output.target_service,
            # The environment is trusted incident data, not model output.
            "environment": environment,
            "parameters": parameters,
            "rationale": output.rationale.strip()[:2000],
            "addresses_hypothesis_rank": output.addresses_hypothesis_rank,
        },
        None,
    )


def _dedupe(values: Any) -> list[str]:
    seen: dict[str, None] = {}
    for value in values:
        seen.setdefault(value, None)
    return list(seen)
