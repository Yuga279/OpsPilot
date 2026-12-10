"""Unit tests for metrics and dataset validation. Must not import opspilot_rag."""

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import dataset  # noqa: E402
import metrics  # noqa: E402

PATHS = {"d1": "runbooks/a.md", "d2": "runbooks/b.md"}


def res(doc, heading, chunk="c"):
    return {"document_id": doc, "heading_path": heading, "chunk_id": chunk}


def test_heading_matches_is_exact_trimmed_case_insensitive():
    assert metrics.heading_matches("Title > Mitigation", "mitigation")
    assert metrics.heading_matches("Title > A > Mitigation ", " Mitigation")
    assert not metrics.heading_matches("Title > Mitigation steps", "Mitigation")
    assert not metrics.heading_matches(None, "Mitigation")


def test_first_hit_rank_and_misses():
    results = [res("d2", "T > X"), res("d1", "T > Other"), res("d1", "T > Fix"), res("d1", "T > Fix")]
    assert metrics.first_hit_rank(results, "runbooks/a.md", "Fix", PATHS) == 3
    assert metrics.first_hit_rank(results, "runbooks/a.md", "Fix", PATHS, k=2) is None
    assert metrics.first_hit_rank(results, "runbooks/b.md", "Fix", PATHS) is None
    assert metrics.first_hit_rank([], "runbooks/a.md", "Fix", PATHS) is None


def test_recall_and_mrr():
    ranks = [1, 2, None, 5]
    assert metrics.recall_at_k(ranks) == 0.75
    assert abs(metrics.mrr_at_k(ranks) - (1 + 0.5 + 0 + 0.2) / 4) < 1e-9
    assert metrics.recall_at_k([]) == 0.0 and metrics.mrr_at_k([]) == 0.0


def test_citation_validity():
    results = [res("d1", "x", "a"), res("d1", "x", "b"), res("d1", "x", "zzz")]
    assert abs(metrics.citation_validity(results, ["a", "b"]) - 2 / 3) < 1e-9
    assert metrics.citation_validity(results[:2], {"a", "b"}) == 1.0
    assert metrics.citation_validity([], ["a"]) is None


def test_count_leakage():
    results = [res("d1", "x"), res("other", "x"), res("other", "y")]
    assert metrics.count_leakage(results, ["other"]) == 2
    assert metrics.count_leakage(results, []) == 0


def test_threshold_evaluation():
    good = {"recall_at_5": 0.8, "mrr_at_5": 0.6, "citation_validity": 1.0, "cross_tenant_leakage": 0}
    assert all(r["passed"] for r in metrics.evaluate_thresholds(good).values())
    bad = {"recall_at_5": 0.79, "mrr_at_5": 0.59, "citation_validity": 0.99, "cross_tenant_leakage": 1}
    assert not any(r["passed"] for r in metrics.evaluate_thresholds(bad).values())
    undefined = dict(good, citation_validity=None)
    assert not metrics.evaluate_thresholds(undefined)["citation_validity"]["passed"]


def test_markdown_headings_ignores_code_fences():
    text = "# T\n```\n# not a heading\n```\n## Real\n### Sub ###\n"
    assert dataset.markdown_headings(text) == [(1, "T"), (2, "Real"), (3, "Sub")]


DATASETS = dataset.default_datasets_dir()


def test_dataset_is_valid():
    assert dataset.validate_dataset(DATASETS) == []


def test_dataset_counts():
    assert len(dataset.load_questions(DATASETS)) >= 30
    assert len(list((DATASETS / "runbooks").glob("*.md"))) >= 8
    assert 3 <= len(list((DATASETS / "incidents").glob("*.md"))) <= 5


def test_required_runbooks_exist():
    for name in (
        "payment-api-db-connection-pool-exhaustion.md",
        "sql-timeout-troubleshooting.md",
        "deployment-rollback.md",
    ):
        assert (DATASETS / "runbooks" / name).is_file()


def test_runbook_structure_and_length():
    for path in (DATASETS / "runbooks").glob("*.md"):
        text = path.read_text(encoding="utf-8")
        headings = dataset.markdown_headings(text)
        assert sum(1 for level, _ in headings if level == 1) == 1, path.name
        assert sum(1 for level, _ in headings if level >= 2) >= 4, path.name
        assert 400 <= len(text.split()) <= 1200, (path.name, len(text.split()))


def test_questions_cover_every_document_kind():
    docs = {q["expected_document"] for q in dataset.load_questions(DATASETS)}
    for path in (DATASETS / "runbooks").glob("*.md"):
        assert f"runbooks/{path.name}" in docs
    assert len({d for d in docs if d.startswith("incidents/")}) >= 2


def test_validation_reports_problems(tmp_path):
    (tmp_path / "runbooks").mkdir()
    (tmp_path / "incidents").mkdir()
    (tmp_path / "eval").mkdir()
    (tmp_path / "runbooks" / "a.md").write_text("# A\n\n## Real\n", encoding="utf-8")
    (tmp_path / "eval" / "rag-questions.jsonl").write_text(
        '{"id": "q1", "question": "x", "expected_document": "runbooks/a.md", "expected_heading": "Nope"}\n'
        '{"id": "q2", "question": "x", "expected_document": "runbooks/missing.md", "expected_heading": "A"}\n',
        encoding="utf-8",
    )
    problems = "\n".join(dataset.validate_dataset(tmp_path))
    assert "not found in runbooks/a.md" in problems
    assert "does not exist" in problems
    assert "at least 8 runbooks" in problems
    assert "at least 30 questions" in problems
