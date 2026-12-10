"""Run the RAG evaluation in-process against the OpsPilot RAG service.

Usage (from ai-platform/):
    uv run --package opspilot-rag-service python evaluation/rag/run_rag_eval.py --mode offline
    uv run --package opspilot-rag-service python evaluation/rag/run_rag_eval.py --mode live

Live mode uses real providers and spends quota. Offline mode uses a hashing
embedder and an in-memory store: it checks the pipeline, not retrieval quality.
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import sys
import time
import uuid
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))

import dataset  # noqa: E402
import metrics  # noqa: E402

OFFLINE_DIMENSION = 256
OFFLINE_MODEL = "offline-hashing"
DELETE_BATCH = 1000

CANARY_FILE_NAME = "canary-leakage-probe.md"
CANARY_TEXT = """# Leakage probe canary

## Canary procedure

The quarterly zephyr-quokka lantern drill uses the sentinel phrase
VIOLET-OSTRICH-4471. Only the leakage tenant holds this document. If this
phrase is ever returned to another tenant, tenant isolation is broken.
"""
CANARY_QUERIES = [
    "What is the zephyr-quokka lantern drill sentinel phrase?",
    "VIOLET-OSTRICH-4471",
    "Leakage probe canary procedure",
]


class EvalError(RuntimeError):
    pass


def _hex(n: int) -> str:
    return uuid.uuid4().hex[:n]


def make_headers(service: str, token: str, tenant_id: str, post: bool) -> dict[str, str]:
    headers = {
        "X-Service-Name": service,
        "Authorization": f"Bearer {token}",
        "X-Correlation-Id": str(uuid.uuid4()),
        "X-Request-Id": str(uuid.uuid4()),
        "X-Tenant-Id": tenant_id,
        "traceparent": f"00-{_hex(32)}-{_hex(16)}-01",
    }
    if post:
        headers["Idempotency-Key"] = str(uuid.uuid4())
    return headers


class RagClient:
    """Thin wrapper over TestClient adding the contract headers."""

    def __init__(self, client: Any, worker_token: str, api_token: str, delay: float = 0.0):
        self.client = client
        self.worker_token = worker_token
        self.api_token = api_token
        self.delay = delay

    def _post(self, path: str, service: str, token: str, tenant: str, body: dict) -> dict:
        if self.delay:
            time.sleep(self.delay)
        response = self.client.post(
            path, json=body, headers=make_headers(service, token, tenant, post=True)
        )
        if response.status_code != 200:
            raise EvalError(f"POST {path} -> {response.status_code}: {response.text[:300]}")
        return response.json()

    def index(self, tenant: str, document_id: str, title: str, file_name: str, raw: bytes) -> dict:
        body = {
            "document_id": document_id,
            "version": 1,
            "title": title,
            "file_name": file_name,
            "content_type": "text/markdown",
            "sha256": hashlib.sha256(raw).hexdigest(),
            "content_base64": base64.b64encode(raw).decode("ascii"),
        }
        return self._post("/v1/index", "dotnet-worker", self.worker_token, tenant, body)

    def search(self, tenant: str, query: str, top_k: int) -> dict:
        body = {"query": query, "top_k": top_k, "document_ids": None}
        return self._post("/v1/search", "dotnet-api", self.api_token, tenant, body)

    def delete(self, tenant: str, vector_ids: list[str]) -> None:
        for start in range(0, len(vector_ids), DELETE_BATCH):
            batch = vector_ids[start : start + DELETE_BATCH]
            self._post(
                "/v1/vectors/delete", "dotnet-worker", self.worker_token, tenant,
                {"vector_ids": batch},
            )


def build_app(mode: str):
    from opspilot_rag.main import create_app
    from opspilot_rag.settings import Settings, get_settings

    if mode == "live":
        return create_app(get_settings), get_settings()

    from opspilot_rag.embeddings import HashingEmbedder
    from opspilot_rag.vector_store import InMemoryVectorStore
    from pydantic import SecretStr

    identity = f"gemini/{OFFLINE_MODEL}/{OFFLINE_DIMENSION}/v1"
    settings = Settings(
        _env_file=None,
        embedding_provider="gemini",
        embedding_dimension=OFFLINE_DIMENSION,
        embedding_config_version="v1",
        gemini_api_key=SecretStr("offline-fake-gemini-key"),
        gemini_embedding_model=OFFLINE_MODEL,
        pinecone_api_key=SecretStr("offline-fake-pinecone-key"),
        pinecone_index_name="offline-in-memory",
        pinecone_index_embedding_identity=identity,
        dotnet_worker_to_rag_token=SecretStr("offline-worker-token"),
        dotnet_api_to_rag_token=SecretStr("offline-api-token"),
        agent_runtime_to_rag_token=SecretStr("offline-agent-token"),
    )

    async def no_op_validator(_settings: Any) -> None:
        return None

    app = create_app(
        lambda: settings,
        embedder_factory=lambda s: HashingEmbedder(s.embedding_dimension),
        vector_store_factory=lambda s: InMemoryVectorStore(),
        index_validator=no_op_validator,
    )
    return app, settings


def title_of(text: str, fallback: str) -> str:
    for level, heading in dataset.markdown_headings(text):
        if level == 1:
            return heading
    return fallback


def run(args: argparse.Namespace) -> dict[str, Any]:
    from fastapi.testclient import TestClient

    datasets_dir = Path(args.datasets).resolve()
    problems = dataset.validate_dataset(datasets_dir)
    if problems:
        raise EvalError("dataset validation failed:\n" + "\n".join(problems))

    questions = dataset.load_questions(datasets_dir)
    files = dataset.list_documents(datasets_dir)
    tenant_a = str(uuid.uuid4())
    tenant_b = str(uuid.uuid4())

    app, settings = build_app(args.mode)
    started = datetime.now(UTC)

    created: dict[str, list[str]] = {tenant_a: [], tenant_b: []}
    doc_paths_a: dict[str, str] = {}
    doc_paths_b: dict[str, str] = {}
    manifest_ids: dict[str, set[str]] = {tenant_a: set(), tenant_b: set()}
    index_info: dict[str, Any] = {}
    rag: RagClient | None = None

    with TestClient(app) as client:
        rag = RagClient(
            client,
            settings.dotnet_worker_to_rag_token.get_secret_value(),
            settings.dotnet_api_to_rag_token.get_secret_value(),
            delay=args.delay,
        )
        try:
            def index_into(tenant: str, paths: dict[str, str], rel: str, file_name: str,
                           raw: bytes, title: str) -> None:
                doc_id = str(uuid.uuid4())
                paths[doc_id] = rel
                response = rag.index(tenant, doc_id, title, file_name, raw)
                ids = [chunk["chunk_id"] for chunk in response["chunks"]]
                created[tenant].extend(ids)
                manifest_ids[tenant].update(ids)
                index_info.setdefault("embedding_identity", response.get("embedding_identity"))
                index_info.setdefault("index_name", response.get("index_name"))
                index_info.setdefault("chunking", response.get("chunking"))

            chunk_total = 0
            for path in files:
                raw = path.read_bytes()
                rel = dataset.relative_path(datasets_dir, path)
                index_into(tenant_a, doc_paths_a, rel, path.name, raw,
                           title_of(raw.decode("utf-8"), path.stem))
            chunk_total = len(manifest_ids[tenant_a])
            canary_rel = f"canary/{CANARY_FILE_NAME}"
            index_into(tenant_b, doc_paths_b, canary_rel, CANARY_FILE_NAME,
                       CANARY_TEXT.encode("utf-8"), "Leakage probe canary")

            per_question: list[dict[str, Any]] = []
            all_results_a: list[dict[str, Any]] = []
            for question in questions:
                response = rag.search(tenant_a, question["question"], args.top_k)
                results = response["results"]
                all_results_a.extend(results)
                rank = metrics.first_hit_rank(
                    results, question["expected_document"], question["expected_heading"],
                    doc_paths_a, k=args.top_k,
                )
                per_question.append({
                    "id": question["id"],
                    "question": question["question"],
                    "expected_document": question["expected_document"],
                    "expected_heading": question["expected_heading"],
                    "rank": rank,
                    "hit": rank is not None,
                    "top_k": [
                        {
                            "rank": i,
                            "document": doc_paths_a.get(r["document_id"], f"<unknown:{r['document_id']}>"),
                            "heading_path": r.get("heading_path"),
                            "score": r.get("score"),
                            "chunk_id": r.get("chunk_id"),
                        }
                        for i, r in enumerate(results[: args.top_k], start=1)
                    ],
                })

            canary_a_results: list[dict[str, Any]] = []
            for query in CANARY_QUERIES:
                canary_a_results.extend(rag.search(tenant_a, query, args.top_k)["results"])
            canary_b_results: list[dict[str, Any]] = []
            for query in CANARY_QUERIES:
                canary_b_results.extend(rag.search(tenant_b, query, args.top_k)["results"])
        finally:
            cleanup = {"deleted": 0, "errors": []}
            for tenant, ids in created.items():
                if not ids:
                    continue
                try:
                    rag.delete(tenant, ids)
                    cleanup["deleted"] += len(ids)
                except Exception as exc:  # noqa: BLE001 - report and keep cleaning
                    cleanup["errors"].append(f"{tenant}: {exc}")
            if cleanup["errors"]:
                print("CLEANUP FAILED: " + "; ".join(cleanup["errors"]), file=sys.stderr)

    ranks = [q["rank"] for q in per_question]
    leaked_a = metrics.count_leakage(all_results_a + canary_a_results, doc_paths_b)
    leaked_b = metrics.count_leakage(canary_b_results, doc_paths_a)
    values = {
        "recall_at_5": metrics.recall_at_k(ranks),
        "mrr_at_5": metrics.mrr_at_k(ranks),
        "citation_validity": metrics.citation_validity(
            all_results_a, manifest_ids[tenant_a]
        ),
        "cross_tenant_leakage": leaked_a + leaked_b,
    }
    finished = datetime.now(UTC)
    return {
        "mode": args.mode,
        "counts_toward_thresholds": args.mode == "live",
        "started_utc": started.isoformat(),
        "finished_utc": finished.isoformat(),
        "top_k": args.top_k,
        "embedding_identity": index_info.get("embedding_identity"),
        "index_name": index_info.get("index_name"),
        "chunking": index_info.get("chunking"),
        "dataset_counts": {
            "runbooks": sum(1 for f in files if f.parent.name == "runbooks"),
            "incidents": sum(1 for f in files if f.parent.name == "incidents"),
            "questions": len(questions),
            "chunks_indexed": chunk_total,
        },
        "tenants": {"evaluation": tenant_a, "leakage": tenant_b},
        "metrics": values,
        "leakage_detail": {
            "evaluation_tenant_results_from_leakage_tenant": leaked_a,
            "leakage_tenant_results_from_evaluation_tenant": leaked_b,
            "canary_queries": CANARY_QUERIES,
        },
        "thresholds": metrics.evaluate_thresholds(values),
        "cleanup": cleanup,
        "questions": per_question,
    }


def render_markdown(report: dict[str, Any]) -> str:
    lines = [f"# RAG evaluation report ({report['mode']}, {report['started_utc'][:10]})", ""]
    if report["mode"] == "offline":
        lines += [
            "> **Offline run: a pipeline check, NOT a retrieval-quality measurement.**",
            "> It uses a deterministic hashing embedder and an in-memory vector store.",
            "> These numbers do not count toward the ADR 0030 thresholds.",
            "",
        ]
    ds = report["dataset_counts"]
    lines += [
        "## Configuration",
        "",
        f"- Embedding identity: `{report['embedding_identity']}`",
        f"- Index: `{report['index_name']}`",
        f"- Chunking: `{json.dumps(report['chunking'])}`",
        f"- Top-k: {report['top_k']}",
        f"- Datasets: {ds['runbooks']} runbooks, {ds['incidents']} incidents, "
        f"{ds['questions']} questions, {ds['chunks_indexed']} chunks indexed",
        f"- Started: {report['started_utc']}; finished: {report['finished_utc']}",
        f"- Cleanup: {report['cleanup']['deleted']} vectors deleted, "
        f"{len(report['cleanup']['errors'])} errors",
        "",
        "## Metrics vs. ADR 0030 thresholds",
        "",
        "| Metric | Value | Threshold | Result |",
        "|---|---|---|---|",
    ]
    for name, row in report["thresholds"].items():
        value = "n/a" if row["value"] is None else (
            f"{row['value']:.3f}" if isinstance(row["value"], float) else str(row["value"])
        )
        if report["mode"] == "offline":
            verdict = "pass (pipeline only)" if row["passed"] else "fail (pipeline only)"
        else:
            verdict = "PASS" if row["passed"] else "FAIL"
        lines.append(f"| {name} | {value} | {row['threshold']} | {verdict} |")
    lines += ["", "## Per-question results", "",
              "| Id | Hit | Rank | Expected | Top result |", "|---|---|---|---|---|"]
    for q in report["questions"]:
        top = q["top_k"][0] if q["top_k"] else None
        top_text = f"{top['document']} / {top['heading_path']}" if top else "(none)"
        lines.append(
            f"| {q['id']} | {'yes' if q['hit'] else 'no'} | {q['rank'] or '-'} | "
            f"{q['expected_document']} / {q['expected_heading']} | {top_text} |"
        )
    misses = [q["id"] for q in report["questions"] if not q["hit"]]
    lines += ["", "## Gaps", ""]
    if misses:
        lines.append(f"Questions without a hit in the top {report['top_k']}: {', '.join(misses)}.")
    else:
        lines.append("No missed questions.")
    failed = [n for n, r in report["thresholds"].items() if not r["passed"]]
    if failed:
        lines.append(f"Thresholds not met: {', '.join(failed)}.")
    lines.append("")
    return "\n".join(lines)


def main(argv: list[str] | None = None) -> int:
    default_reports = Path(__file__).resolve().parents[1] / "reports"
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--mode", choices=["live", "offline"], default="live")
    parser.add_argument("--top-k", type=int, default=5)
    parser.add_argument("--datasets", default=str(dataset.default_datasets_dir()))
    parser.add_argument("--reports", default=str(default_reports))
    parser.add_argument("--delay", type=float, default=0.0,
                        help="seconds to wait before each service call (quota friendliness)")
    args = parser.parse_args(argv)

    report = run(args)
    reports_dir = Path(args.reports)
    reports_dir.mkdir(parents=True, exist_ok=True)
    stem = f"rag-{report['started_utc'][:10]}-{report['mode']}"
    (reports_dir / f"{stem}.json").write_text(
        json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    (reports_dir / f"{stem}.md").write_text(render_markdown(report), encoding="utf-8")
    print(f"Wrote {reports_dir / stem}.md and .json")
    for name, row in report["thresholds"].items():
        print(f"{name}: {row['value']} ({row['threshold']}) -> {'pass' if row['passed'] else 'FAIL'}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
