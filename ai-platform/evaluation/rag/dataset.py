"""Dataset loading and validation. No service imports."""

from __future__ import annotations

import json
import re
from pathlib import Path
from typing import Any

HEADING_RE = re.compile(r"^(#{1,6})\s+(.+?)(?:\s+#+)?\s*$")
MIN_QUESTIONS = 30
MIN_RUNBOOKS = 8
MIN_INCIDENTS = 3
MAX_INCIDENTS = 5


def default_datasets_dir() -> Path:
    # <repo>/ai-platform/evaluation/rag/dataset.py -> <repo>/datasets
    return Path(__file__).resolve().parents[3] / "datasets"


def markdown_headings(text: str) -> list[tuple[int, str]]:
    """(level, text) for each ATX heading, ignoring fenced code blocks."""
    headings: list[tuple[int, str]] = []
    in_fence = False
    for line in text.splitlines():
        if line.lstrip().startswith(("```", "~~~")):
            in_fence = not in_fence
            continue
        if in_fence:
            continue
        match = HEADING_RE.match(line)
        if match:
            headings.append((len(match.group(1)), match.group(2).strip()))
    return headings


def list_documents(datasets_dir: Path) -> list[Path]:
    """Runbooks then incidents, sorted, as paths under datasets_dir."""
    docs: list[Path] = []
    for folder in ("runbooks", "incidents"):
        docs.extend(sorted((datasets_dir / folder).glob("*.md")))
    return docs


def relative_path(datasets_dir: Path, path: Path) -> str:
    return path.relative_to(datasets_dir).as_posix()


def load_questions(datasets_dir: Path) -> list[dict[str, Any]]:
    questions: list[dict[str, Any]] = []
    path = datasets_dir / "eval" / "rag-questions.jsonl"
    for number, line in enumerate(path.read_text(encoding="utf-8").splitlines(), start=1):
        if not line.strip():
            continue
        try:
            questions.append(json.loads(line))
        except json.JSONDecodeError as exc:
            raise ValueError(f"{path}:{number}: invalid JSON: {exc}") from exc
    return questions


def validate_dataset(datasets_dir: Path) -> list[str]:
    """Return a list of problems; empty means the dataset is valid."""
    problems: list[str] = []
    runbooks = sorted((datasets_dir / "runbooks").glob("*.md"))
    incidents = sorted((datasets_dir / "incidents").glob("*.md"))
    if len(runbooks) < MIN_RUNBOOKS:
        problems.append(f"need at least {MIN_RUNBOOKS} runbooks, found {len(runbooks)}")
    if not MIN_INCIDENTS <= len(incidents) <= MAX_INCIDENTS:
        problems.append(
            f"need {MIN_INCIDENTS}-{MAX_INCIDENTS} incidents, found {len(incidents)}"
        )
    try:
        questions = load_questions(datasets_dir)
    except (ValueError, OSError) as exc:
        return problems + [str(exc)]
    if len(questions) < MIN_QUESTIONS:
        problems.append(f"need at least {MIN_QUESTIONS} questions, found {len(questions)}")

    seen: set[str] = set()
    for question in questions:
        qid = question.get("id")
        for key in ("id", "question", "expected_document", "expected_heading"):
            if not isinstance(question.get(key), str) or not question[key].strip():
                problems.append(f"{qid}: missing or empty {key}")
        if qid in seen:
            problems.append(f"{qid}: duplicate id")
        seen.add(qid)
        document = question.get("expected_document")
        heading = question.get("expected_heading")
        if not isinstance(document, str) or not isinstance(heading, str):
            continue
        file = datasets_dir / document
        if not file.is_file():
            problems.append(f"{qid}: expected_document {document} does not exist")
            continue
        texts = [text for _, text in markdown_headings(file.read_text(encoding="utf-8"))]
        if heading not in texts:
            problems.append(f"{qid}: heading {heading!r} not found in {document}")
    return problems
