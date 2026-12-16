"""The bounded investigation graph.

START -> TRIAGE -> COLLECT_EVIDENCE -> RETRIEVE_KNOWLEDGE -> GENERATE_HYPOTHESES
      -> PROPOSE_REMEDIATION -> END, with at most one conditional loop from
GENERATE_HYPOTHESES back to COLLECT_EVIDENCE. The model never chooses tools:
the evidence plan is fixed. A run object is created per request (it carries
clients, limits and the trusted request context) and compiled against the
shared checkpointer; the checkpointed state holds only IDs, typed summaries and
evidence references.
"""

import asyncio
import json
import logging
from collections.abc import Awaitable, Callable
from datetime import datetime
from typing import Any

import httpx
from langchain_core.exceptions import OutputParserException
from langgraph.graph import END, START, StateGraph
from pydantic import BaseModel, ValidationError

from opspilot_agent.investigation.clients import DotnetClient, RagClient
from opspilot_agent.investigation.errors import (
    CallbackRejected,
    CallbackUnavailable,
    InvestigationFailed,
    OutputValidationError,
    RunCancelled,
    RunStopped,
    TaskInactive,
)
from opspilot_agent.investigation.models import (
    EVIDENCE_OPERATIONS,
    GraphState,
    HypothesesOutput,
    InvestigationRequest,
    KnowledgeQueriesOutput,
    RemediationOutput,
    TriageOutput,
)
from opspilot_agent.investigation.prompts import PromptSet, build_messages, describe_validation_error
from opspilot_agent.investigation.validation import (
    build_proposal,
    sanitize_hypotheses,
    validate_hypotheses_shape,
    validate_remediation_shape,
)
from opspilot_agent.metrics import AgentMetrics
from opspilot_agent.model_provider import CURRENT_STEP, ModelUsage

logger = logging.getLogger(__name__)

MAX_CONSECUTIVE_EVENT_FAILURES = 3
EVIDENCE_CONCURRENCY = 6
FIRST_WINDOW_MINUTES = 60
SECOND_WINDOW_MINUTES = 120
MAX_QUERIES = 3
SEARCH_TOP_K = 5
MAX_KNOWLEDGE_CHUNKS = 10
STRUCTURED_OUTPUT_METHOD = "function_calling"
# Worst-case silence between two events must stay well under the .NET watchdog's
# 120 s: the longest gap is StepStarted -> LLM node (<= 60 s) -> first RAG
# query (<= RAG_QUERY_BUDGET_SECONDS); evidence waves are bounded by the
# per-call cap (evidence timeout + 1 s) times ceil(calls / concurrency).
RAG_QUERY_BUDGET_SECONDS = 15

_INVALID_OUTPUT_ERRORS = (ValidationError, OutputParserException, OutputValidationError, json.JSONDecodeError)

Clock = Callable[[], datetime]


class InvestigationRun:
    """Everything one run needs; nodes are closures over this object."""

    def __init__(
        self,
        *,
        request: InvestigationRequest,
        dotnet: DotnetClient,
        rag: RagClient,
        model: Any,
        prompts: PromptSet,
        clock: Clock,
        llm_node_timeout_seconds: float,
        sleep: Callable[[float], Awaitable[None]] = asyncio.sleep,
        metrics: AgentMetrics | None = None,
    ) -> None:
        self.metrics = metrics or AgentMetrics()
        self.request = request
        self.dotnet = dotnet
        self.rag = rag
        self.model = model
        self.prompts = prompts
        self.clock = clock
        self.node_timeout = min(request.limits.llm_node_timeout_seconds, llm_node_timeout_seconds)
        self.evidence_timeout = request.limits.evidence_call_timeout_seconds
        self.cancel_requested = False
        self._next_sequence = request.next_sequence
        self._event_failures = 0
        self._sequence_lock = asyncio.Lock()
        self._current_step = ""
        self.tenant_id = ""

    # ----- events -----------------------------------------------------------

    async def emit(self, event_type: str, step: str | None, payload: dict[str, Any] | None = None) -> None:
        """Post one progress event. Individual failures are tolerated; repeated ones stop the run."""
        async with self._sequence_lock:
            sequence = self._next_sequence
            self._next_sequence += 1
            try:
                ack = await self.dotnet.post_event(
                    sequence, event_type, step, self.clock().isoformat(), payload or {}
                )
            except (CallbackUnavailable, CallbackRejected) as error:
                self._event_failures += 1
                logger.warning("Event %s (sequence %d) was not delivered: %s", event_type, sequence, error)
                if self._event_failures >= MAX_CONSECUTIVE_EVENT_FAILURES:
                    raise CallbackUnavailable("progress events keep failing") from error
                return
            self._event_failures = 0
            if ack.cancellation_requested:
                self.cancel_requested = True

    async def boundary(self, step: str) -> None:
        """Checked before every node: cancellation first, then the overall deadline."""
        if self.cancel_requested:
            await self.emit("CancellationObserved", step, {"message": "Cancellation observed at a node boundary."})
            raise RunCancelled()
        self.check_deadline()

    def check_deadline(self) -> None:
        if self.clock() >= self.request.deadline_utc:
            raise InvestigationFailed("deadline_exceeded", "The investigation deadline passed.")

    # ----- LLM --------------------------------------------------------------

    async def llm(
        self,
        step: str,
        prompt: str,
        schema: type[BaseModel],
        sections: dict[str, Any],
        *,
        calls: int,
        validate: Callable[[Any], Any] | None = None,
    ) -> tuple[Any, ModelUsage, int]:
        """One structured call with a single retry on invalid output.

        The 60 s node budget covers both attempts and the provider fallback.
        Returns (value, usage, llm_calls_after).
        """
        loop = asyncio.get_running_loop()
        started = loop.time()
        correction: list[dict[str, str]] | None = None
        for attempt in (1, 2):
            if calls >= self.request.limits.max_llm_calls:
                raise InvestigationFailed("limit_exceeded", "The maximum number of model calls was reached.")
            remaining = self.node_timeout - (loop.time() - started)
            if remaining <= 0:
                raise InvestigationFailed("model_unavailable", "The model node timed out.")
            calls += 1
            messages = build_messages(self.prompts, prompt, sections, correction=correction)
            CURRENT_STEP.set(step)  # the metric label; copied into the wait_for task below
            try:
                raw, usage = await asyncio.wait_for(self._invoke(schema, messages), remaining)
            except TimeoutError as error:
                raise InvestigationFailed("model_unavailable", "The model node timed out.") from error
            except _INVALID_OUTPUT_ERRORS as error:
                correction = describe_validation_error(error)
                logger.warning("Step %s: model output rejected (%s), attempt %d", step, type(error).__name__, attempt)
                continue
            except RunStopped:
                raise
            except Exception as error:
                logger.warning("Step %s: model call failed with %s", step, type(error).__name__)
                raise InvestigationFailed(
                    "model_unavailable", f"No configured model answered ({type(error).__name__})."
                ) from error
            if usage.fallback:
                await self.emit(
                    "ModelFallback",
                    step,
                    {
                        "provider": usage.provider,
                        "model": usage.model,
                        "reason": usage.primary_error,
                        "message": "The primary model had a transient failure; the fallback model answered.",
                    },
                )
            try:
                if raw is None:
                    raise OutputValidationError("the model returned no structured output")
                value = raw if isinstance(raw, schema) else schema.model_validate(raw)
                if validate is not None:
                    value = validate(value)
            except _INVALID_OUTPUT_ERRORS as error:
                correction = describe_validation_error(error)
                logger.warning("Step %s: output failed validation (%s), attempt %d", step, type(error).__name__, attempt)
                continue
            return value, usage, calls
        raise InvestigationFailed("invalid_model_output", "The model output was invalid after one retry.")

    async def _invoke(self, schema: type[BaseModel], messages: list[Any]) -> tuple[Any, ModelUsage]:
        # Tool calling, not json_schema: with json_schema, openai/gpt-4o-mini on OpenRouter often
        # wrapped its answer in a copy of the schema ({"title": ..., "properties": {...}}), which
        # failed parsing in 7 of 8 live knowledge-query calls; strict json_schema is refused by
        # the provider. Tool calling parsed 6 of 6 (2026-12-10).
        structured = self.model.with_structured_output(schema, method=STRUCTURED_OUTPUT_METHOD)
        tracked = getattr(structured, "ainvoke_tracked", None)
        if tracked is not None:
            return await tracked(messages)
        return await structured.ainvoke(messages), ModelUsage("unknown", "unknown")

    # ----- node wrapper -----------------------------------------------------

    def node(
        self, step: str, body: Callable[[GraphState], Awaitable[tuple[dict[str, Any], dict[str, Any]]]]
    ) -> Callable[[GraphState], Awaitable[dict[str, Any]]]:
        async def run(state: GraphState) -> dict[str, Any]:
            await self.boundary(step)
            await self.emit("StepStarted", step, {})
            try:
                update, payload = await body(state)
            except InvestigationFailed as error:
                await self._emit_failed(step, error.code, error.message)
                raise
            except RunStopped:
                raise
            except Exception as error:
                logger.exception("Step %s failed unexpectedly", step)
                await self._emit_failed(step, "internal_error", f"Unexpected {type(error).__name__}.")
                raise InvestigationFailed("internal_error", f"Unexpected {type(error).__name__} in {step}.") from error
            await self.emit("StepCompleted", step, payload)
            return update

        return run

    async def _emit_failed(self, step: str, code: str, message: str) -> None:
        try:
            await self.emit("StepFailed", step, {"error_code": code, "message": message})
        except RunStopped:
            pass  # the original failure is what matters

    # ----- nodes ------------------------------------------------------------

    async def triage(self, state: GraphState) -> tuple[dict[str, Any], dict[str, Any]]:
        incident = self.request.incident
        output, usage, calls = await self.llm(
            "TRIAGE",
            "triage",
            TriageOutput,
            {
                "incident": incident.model_dump(),
                "services": [service.model_dump() for service in self.request.services],
            },
            calls=state.get("llm_calls", 0),
        )
        keys = self.request.service_keys
        suspected = [key for key in dict.fromkeys(output.suspected_services) if key in keys][:4]
        if not suspected:
            suspected = [incident.service_key if incident.service_key in keys else keys[0]]
        triage = {
            "category": output.category.strip()[:100] or "unknown",
            "suspected_services": suspected,
            "severity_assessment": output.severity_assessment,
            "summary": output.summary.strip()[:2000],
        }
        return (
            {"triage": triage, "llm_calls": calls, "model_usage": _usage(state, "TRIAGE", usage)},
            {**_provider_payload(usage), "message": f"Category {triage['category']}; suspected {', '.join(suspected)}."},
        )

    async def collect_evidence(self, state: GraphState) -> tuple[dict[str, Any], dict[str, Any]]:
        loops = state.get("evidence_loops", 0)
        triage = state["triage"]
        if loops == 0:
            targets, window = list(triage["suspected_services"]), FIRST_WINDOW_MINUTES
        else:
            targets = list(state.get("extra_services") or triage["suspected_services"])
            window = SECOND_WINDOW_MINUTES
        semaphore = asyncio.Semaphore(EVIDENCE_CONCURRENCY)

        async def one(service: str, operation: str) -> tuple[str, str, Any]:
            async with semaphore:
                try:
                    data = await asyncio.wait_for(
                        self.dotnet.get_evidence(service, operation, window, self.evidence_timeout),
                        self.evidence_timeout + 1,
                    )
                    self.metrics.count_tool("evidence", "succeeded")
                    return service, operation, data
                except TaskInactive as error:
                    self.metrics.count_tool("evidence", "task_inactive")
                    return service, operation, error
                except Exception as error:
                    self.metrics.count_tool("evidence", _tool_outcome(error))
                    logger.warning("Evidence %s/%s failed: %s", service, operation, type(error).__name__)
                    return service, operation, f"{type(error).__name__}"

        outcomes = await asyncio.gather(*(one(s, o) for s in targets for o in EVIDENCE_OPERATIONS))
        for _, _, outcome in outcomes:
            if isinstance(outcome, TaskInactive):
                raise outcome

        evidence = list(state.get("evidence", []))
        known = {item["evidence_id"] for item in evidence}
        failed: list[str] = []
        collected = 0
        for service, operation, outcome in outcomes:
            record = _evidence_record(outcome)
            if record is None:
                failed.append(f"{service}/{operation}")
                continue
            collected += 1
            if record["evidence_id"] in known:
                continue
            known.add(record["evidence_id"])
            evidence.append(record)
            await self.emit(
                "EvidenceCollected",
                "COLLECT_EVIDENCE",
                {
                    "evidence_id": record["evidence_id"],
                    "kind": record["kind"],
                    "service": record["service"],
                    "summary": record["summary"][:300],
                },
            )
        if collected == 0 and not evidence:
            raise InvestigationFailed("evidence_unavailable", "No evidence could be collected.")
        message = f"Collected {collected} evidence items for {', '.join(targets)}."
        if failed:
            message += f" {len(failed)} operations failed."
        return (
            {"evidence": evidence, "extra_services": [], "loop_back": False},
            {"collected": collected, "failed_operations": failed[:24], "message": message},
        )

    async def retrieve_knowledge(self, state: GraphState) -> tuple[dict[str, Any], dict[str, Any]]:
        if state.get("evidence_loops", 0) > 0 and state.get("knowledge") is not None:
            return {}, {"message": "Reused the knowledge retrieved in the first pass."}
        output, usage, calls = await self.llm(
            "RETRIEVE_KNOWLEDGE",
            "knowledge_queries",
            KnowledgeQueriesOutput,
            {
                "incident": self.request.incident.model_dump(),
                "triage": state["triage"],
                "evidence": [_prompt_evidence(item, brief=True) for item in state.get("evidence", [])],
            },
            calls=state.get("llm_calls", 0),
        )
        queries = list(
            dict.fromkeys(q.strip()[:500] for q in output.queries if isinstance(q, str) and q.strip())
        )[:MAX_QUERIES]
        if not queries:
            queries = [self.request.incident.title[:500]]
        chunks: dict[str, dict[str, Any]] = {}
        failures = 0
        for index, query in enumerate(queries, start=1):
            found = 0
            try:
                results = await asyncio.wait_for(
                    self.rag.search(query, SEARCH_TOP_K, min(self.evidence_timeout, RAG_QUERY_BUDGET_SECONDS)),
                    RAG_QUERY_BUDGET_SECONDS,
                )
            except TaskInactive:
                self.metrics.count_tool("knowledge_search", "task_inactive")
                raise
            except Exception as error:
                self.metrics.count_tool("knowledge_search", _tool_outcome(error))
                failures += 1
                logger.warning("Knowledge search failed: %s", type(error).__name__)
                results = []
                await self.emit(
                    "KnowledgeRetrieved",
                    "RETRIEVE_KNOWLEDGE",
                    {"query_index": index, "queries_total": len(queries), "result_count": 0, "failed": True},
                )
                continue
            self.metrics.count_tool("knowledge_search", "succeeded")
            for result in results:
                chunk_id = result.get("chunk_id")
                if isinstance(chunk_id, str) and chunk_id not in chunks:
                    found += 1
                    chunks[chunk_id] = {
                        "chunk_id": chunk_id,
                        "document_id": str(result.get("document_id", "")),
                        "heading_path": result.get("heading_path"),
                        "score": result.get("score"),
                        "text": str(result.get("text", ""))[:1000],
                    }
            await self.emit(
                "KnowledgeRetrieved",
                "RETRIEVE_KNOWLEDGE",
                {"query_index": index, "queries_total": len(queries), "result_count": len(results)},
            )
        if failures == len(queries):
            raise InvestigationFailed("knowledge_unavailable", "The knowledge search failed for every query.")
        ranked = sorted(chunks.values(), key=lambda c: -(c["score"] or 0))[:MAX_KNOWLEDGE_CHUNKS]
        await self.emit(
            "KnowledgeRetrieved",
            "RETRIEVE_KNOWLEDGE",
            {
                "summary": True,
                "queries": queries,
                "chunk_count": len(ranked),
                "chunk_ids": [c["chunk_id"] for c in ranked][:30],
                **_provider_payload(usage),
            },
        )
        return (
            {
                "knowledge": ranked,
                "queries": queries,
                "llm_calls": calls,
                "model_usage": _usage(state, "RETRIEVE_KNOWLEDGE", usage),
            },
            {**_provider_payload(usage), "message": f"{len(queries)} queries returned {len(ranked)} passages."},
        )

    async def generate_hypotheses(self, state: GraphState) -> tuple[dict[str, Any], dict[str, Any]]:
        loops = state.get("evidence_loops", 0)
        loop_cap = min(self.request.limits.max_evidence_loops, 1)
        loop_available = loops < loop_cap
        output, usage, calls = await self.llm(
            "GENERATE_HYPOTHESES",
            "hypotheses",
            HypothesesOutput,
            {
                "incident": self.request.incident.model_dump(),
                "services": [service.model_dump() for service in self.request.services],
                "triage": state["triage"],
                "evidence": [_prompt_evidence(item) for item in state.get("evidence", [])],
                "knowledge": [_prompt_chunk(item) for item in state.get("knowledge", [])],
                "run_info": {"evidence_loop_available": loop_available},
            },
            calls=state.get("llm_calls", 0),
            validate=validate_hypotheses_shape,
        )
        issued_evidence = {item["evidence_id"] for item in state.get("evidence", [])}
        issued_chunks = {item["chunk_id"] for item in state.get("knowledge", [])}
        hypotheses, removals = sanitize_hypotheses(
            [item.model_dump() for item in output.hypotheses], issued_evidence, issued_chunks
        )
        if removals:
            await self.emit(
                "OutputRejected",
                "GENERATE_HYPOTHESES",
                {
                    "reason": "invented_references",
                    "removed_evidence_ids": removals.evidence_ids[:20],
                    "removed_chunk_ids": removals.chunk_ids[:20],
                    "message": "References that were not issued to this run were removed.",
                },
            )
        loop_back = bool(output.needs_more_evidence and loop_available)
        collected = {item["service"] for item in state.get("evidence", [])}
        extras = [
            key
            for key in dict.fromkeys(output.additional_services)
            if key in self.request.service_keys and key not in collected
        ]
        unverified = sum(1 for h in hypotheses if not h["supporting_evidence_ids"])
        return (
            {
                "hypotheses": hypotheses,
                "loop_back": loop_back,
                "evidence_loops": loops + (1 if loop_back else 0),
                "extra_services": extras if loop_back else [],
                "llm_calls": calls,
                "model_usage": _usage(state, "GENERATE_HYPOTHESES", usage),
            },
            {
                **_provider_payload(usage),
                "hypothesis_count": len(hypotheses),
                "unverified_count": unverified,
                "needs_more_evidence": loop_back,
                "message": f"{len(hypotheses)} hypotheses ranked.",
            },
        )

    async def propose_remediation(self, state: GraphState) -> tuple[dict[str, Any], dict[str, Any]]:
        hypotheses = state.get("hypotheses", [])
        ranks = {h["rank"] for h in hypotheses}
        output, usage, calls = await self.llm(
            "PROPOSE_REMEDIATION",
            "remediation",
            RemediationOutput,
            {
                "incident": self.request.incident.model_dump(),
                "services": [service.model_dump() for service in self.request.services],
                "triage": state["triage"],
                "hypotheses": [
                    {k: h[k] for k in ("rank", "title", "statement", "confidence")} for h in hypotheses
                ],
                "evidence": [_prompt_evidence(item) for item in state.get("evidence", [])],
            },
            calls=state.get("llm_calls", 0),
            validate=lambda value: validate_remediation_shape(value, ranks),
        )
        proposal, rejection = build_proposal(
            output, service_keys=self.request.service_keys, environment=self.request.incident.environment or ""
        )
        if rejection:
            logger.warning("Remediation proposal rejected: %s", rejection)
            await self.emit(
                "OutputRejected",
                "PROPOSE_REMEDIATION",
                {"reason": "proposal_rejected", "message": f"The proposal was rejected: {rejection}."},
            )
        return (
            {
                "proposal": proposal,
                "proposal_rejected": proposal is None,
                "proposal_rejection_reason": rejection,
                "llm_calls": calls,
                "model_usage": _usage(state, "PROPOSE_REMEDIATION", usage),
            },
            {
                **_provider_payload(usage),
                "message": (
                    f"Proposed {proposal['action_type']} for {proposal['target_service']}."
                    if proposal
                    else "No valid proposal."
                ),
            },
        )


def build_graph(run: InvestigationRun, checkpointer: Any) -> Any:
    graph = StateGraph(GraphState)
    graph.add_node("TRIAGE", run.node("TRIAGE", run.triage))
    graph.add_node("COLLECT_EVIDENCE", run.node("COLLECT_EVIDENCE", run.collect_evidence))
    graph.add_node("RETRIEVE_KNOWLEDGE", run.node("RETRIEVE_KNOWLEDGE", run.retrieve_knowledge))
    graph.add_node("GENERATE_HYPOTHESES", run.node("GENERATE_HYPOTHESES", run.generate_hypotheses))
    graph.add_node("PROPOSE_REMEDIATION", run.node("PROPOSE_REMEDIATION", run.propose_remediation))
    graph.add_edge(START, "TRIAGE")
    graph.add_edge("TRIAGE", "COLLECT_EVIDENCE")
    graph.add_edge("COLLECT_EVIDENCE", "RETRIEVE_KNOWLEDGE")
    graph.add_edge("RETRIEVE_KNOWLEDGE", "GENERATE_HYPOTHESES")
    graph.add_conditional_edges(
        "GENERATE_HYPOTHESES",
        lambda state: "COLLECT_EVIDENCE" if state.get("loop_back") else "PROPOSE_REMEDIATION",
        {"COLLECT_EVIDENCE": "COLLECT_EVIDENCE", "PROPOSE_REMEDIATION": "PROPOSE_REMEDIATION"},
    )
    graph.add_edge("PROPOSE_REMEDIATION", END)
    return graph.compile(checkpointer=checkpointer)


def build_result(state: GraphState, outcome: str = "Succeeded") -> dict[str, Any]:
    """The result callback body for a finished (or partially finished) state."""
    triage = state.get("triage")
    return {
        "outcome": outcome,
        "error_code": None,
        "error_message": None,
        "triage": triage,
        "hypotheses": [
            {k: h[k] for k in ("rank", "title", "statement", "confidence", "supporting_evidence_ids", "cited_chunk_ids")}
            for h in state.get("hypotheses", [])
        ],
        "proposal": state.get("proposal"),
        "proposal_rejected": bool(state.get("proposal_rejected")),
        "proposal_rejection_reason": state.get("proposal_rejection_reason"),
        "model_usage": list(state.get("model_usage", [])),
    }


# ----- helpers ---------------------------------------------------------------


def _usage(state: GraphState, step: str, usage: ModelUsage) -> list[dict[str, Any]]:
    entries = [e for e in state.get("model_usage", []) if e["step"] != step]
    entries.append({"step": step, "provider": usage.provider, "model": usage.model, "fallback": usage.fallback})
    return entries


def _provider_payload(usage: ModelUsage) -> dict[str, Any]:
    return {"provider": usage.provider, "model": usage.model}


def _tool_outcome(error: Exception) -> str:
    """A bounded outcome code for a failed evidence or knowledge call."""
    if isinstance(error, (TimeoutError, httpx.TimeoutException)):
        return "timeout"
    if isinstance(error, CallbackUnavailable):
        return "unavailable"
    if isinstance(error, CallbackRejected):
        return "rejected"
    return "failed"


def _clip(text: str, limit: int) -> str:
    return text if len(text) <= limit else text[:limit] + "..."


def _evidence_record(outcome: Any) -> dict[str, Any] | None:
    if not isinstance(outcome, dict) or not isinstance(outcome.get("evidence_id"), str):
        return None
    result = outcome.get("result")
    return {
        "evidence_id": outcome["evidence_id"],
        "kind": str(outcome.get("kind", "")),
        "service": str(outcome.get("service", "")),
        "summary": str(outcome.get("summary", ""))[:1000],
        "digest": _digest(result),
    }


def _digest(result: Any, limit: int = 1200) -> str:
    if not isinstance(result, dict):
        return ""
    compact: dict[str, Any] = {}
    for key, value in result.items():
        if key == "series":
            continue
        if key in ("entries", "deployments") and isinstance(value, list):
            value = value[:8]
        compact[key] = value
    return json.dumps(compact, ensure_ascii=False, default=str)[:limit]


def _prompt_evidence(item: dict[str, Any], *, brief: bool = False) -> dict[str, Any]:
    entry = {k: item[k] for k in ("evidence_id", "kind", "service", "summary")}
    if not brief:
        entry["details"] = item.get("digest", "")
    return entry


def _prompt_chunk(item: dict[str, Any]) -> dict[str, Any]:
    return {k: item.get(k) for k in ("chunk_id", "heading_path", "text")}

