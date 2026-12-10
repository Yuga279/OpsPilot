"""Pure metric functions for the RAG evaluation (ADR 0030). No service imports."""

from __future__ import annotations

from collections.abc import Iterable, Mapping, Sequence
from typing import Any

HEADING_SEPARATOR = " > "

# ADR 0030 starting thresholds. Changing them needs a new ADR.
THRESHOLDS: dict[str, dict[str, Any]] = {
    "recall_at_5": {"op": ">=", "value": 0.8},
    "mrr_at_5": {"op": ">=", "value": 0.6},
    "citation_validity": {"op": "==", "value": 1.0},
    "cross_tenant_leakage": {"op": "==", "value": 0},
}


def _norm(text: str) -> str:
    return text.strip().casefold()


def heading_matches(heading_path: str | None, expected_heading: str) -> bool:
    """True when any heading in the `"A > B > C"` path equals the expected heading."""
    if not heading_path:
        return False
    wanted = _norm(expected_heading)
    return any(_norm(part) == wanted for part in heading_path.split(HEADING_SEPARATOR))


def is_hit(
    result: Mapping[str, Any],
    expected_document: str,
    expected_heading: str,
    document_paths: Mapping[str, str],
) -> bool:
    """A result is a hit when it comes from the expected document and heading."""
    path = document_paths.get(result.get("document_id", ""))
    if path != expected_document:
        return False
    return heading_matches(result.get("heading_path"), expected_heading)


def first_hit_rank(
    results: Sequence[Mapping[str, Any]],
    expected_document: str,
    expected_heading: str,
    document_paths: Mapping[str, str],
    k: int = 5,
) -> int | None:
    """1-based rank of the first hit within the top k results, or None."""
    for index, result in enumerate(results[:k], start=1):
        if is_hit(result, expected_document, expected_heading, document_paths):
            return index
    return None


def recall_at_k(ranks: Sequence[int | None]) -> float:
    """Share of questions with a hit in the top k (rank is not None)."""
    if not ranks:
        return 0.0
    return sum(1 for rank in ranks if rank is not None) / len(ranks)


def mrr_at_k(ranks: Sequence[int | None]) -> float:
    """Mean of 1/rank of the first hit; 0 for questions without a hit."""
    if not ranks:
        return 0.0
    return sum(1.0 / rank for rank in ranks if rank) / len(ranks)


def citation_validity(
    results: Iterable[Mapping[str, Any]], valid_chunk_ids: Iterable[str]
) -> float | None:
    """Fraction of results whose chunk_id is in the index manifests.

    Returns None when there are no results (the metric is undefined).
    """
    valid = set(valid_chunk_ids)
    total = 0
    good = 0
    for result in results:
        total += 1
        if result.get("chunk_id") in valid:
            good += 1
    if total == 0:
        return None
    return good / total


def count_leakage(
    results: Iterable[Mapping[str, Any]], foreign_document_ids: Iterable[str]
) -> int:
    """Number of results whose document_id belongs to another tenant."""
    foreign = set(foreign_document_ids)
    return sum(1 for result in results if result.get("document_id") in foreign)


def _passes(op: str, actual: float | int | None, wanted: float | int) -> bool:
    if actual is None:
        return False
    if op == ">=":
        return actual >= wanted
    if op == "==":
        return actual == wanted
    raise ValueError(f"unknown operator {op!r}")


def evaluate_thresholds(
    values: Mapping[str, float | int | None],
    thresholds: Mapping[str, Mapping[str, Any]] = THRESHOLDS,
) -> dict[str, dict[str, Any]]:
    """Pass/fail per metric. A missing or undefined value is a failure."""
    outcome: dict[str, dict[str, Any]] = {}
    for name, rule in thresholds.items():
        actual = values.get(name)
        outcome[name] = {
            "value": actual,
            "threshold": f"{rule['op']} {rule['value']}",
            "passed": _passes(rule["op"], actual, rule["value"]),
        }
    return outcome
