"""Owns the background investigation tasks, the checkpointer and idempotency.

Choices that the .NET side relies on (see also the module docstring in clients):

* Progress events are best effort: a failed event is logged and skipped, and
  three consecutive failures stop the run without a result (checkpoint kept).
* The final result is retried 5 times with backoff. If .NET stays unreachable
  the runtime gives up and keeps the checkpoint; the .NET watchdog then
  re-dispatches the task and a finished checkpoint re-posts the result.
* A 409 from any callback means the task is no longer active: the run stops
  and posts nothing more.
"""

import asyncio
import logging
import time
from collections.abc import Awaitable, Callable
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

import aiosqlite
import httpx
from langgraph.checkpoint.sqlite.aio import AsyncSqliteSaver
from langgraph.errors import GraphRecursionError

from opspilot_agent.investigation.clients import DotnetClient, RagClient, RequestContext
from opspilot_agent.investigation.errors import (
    CallbackRejected,
    CallbackUnavailable,
    InvestigationFailed,
    RunCancelled,
    TaskInactive,
)
from opspilot_agent.investigation.graph import InvestigationRun, build_graph, build_result
from opspilot_agent.investigation.models import GraphState, InvestigationRequest
from opspilot_agent.investigation.prompts import PromptSet, load_prompts
from opspilot_agent.investigation.validation import sanitize_hypotheses
from opspilot_agent.metrics import AgentMetrics
from opspilot_agent.model_provider import attach_observer, create_chat_model
from opspilot_agent.settings import Settings

logger = logging.getLogger(__name__)


class TenantMismatch(Exception):
    """A checkpoint for this task ID belongs to another tenant."""


def _utc_now() -> datetime:
    return datetime.now(UTC)


class InvestigationRunner:
    def __init__(
        self,
        settings_provider: Callable[[], Settings],
        *,
        model_factory: Callable[[Settings], Any] = create_chat_model,
        transport: httpx.AsyncBaseTransport | None = None,
        clock: Callable[[], datetime] = _utc_now,
        sleep: Callable[[float], Awaitable[None]] = asyncio.sleep,
        retry_delays: dict[str, tuple[float, ...]] | None = None,
        prompts: PromptSet | None = None,
        metrics: AgentMetrics | None = None,
    ) -> None:
        self.metrics = metrics or AgentMetrics()
        self._settings_provider = settings_provider
        self._model_factory = model_factory
        self._transport = transport
        self._clock = clock
        self._sleep = sleep
        self._retry_delays = retry_delays or {}
        self._prompts = prompts or load_prompts()  # loaded (and validated) at startup
        self._model: Any = None
        self._connection: aiosqlite.Connection | None = None
        self._saver: AsyncSqliteSaver | None = None
        self._http: httpx.AsyncClient | None = None
        self._tasks: dict[str, tuple[int, asyncio.Task[None]]] = {}
        self._lock = asyncio.Lock()

    # ----- lifecycle --------------------------------------------------------

    async def open(self) -> None:
        if self._saver is not None:
            return
        path = Path(self._settings_provider().checkpoint_db_path)
        path.parent.mkdir(parents=True, exist_ok=True)
        self._connection = await aiosqlite.connect(path)
        self._saver = AsyncSqliteSaver(self._connection)
        await self._saver.setup()
        # Tombstones: a task whose result was acknowledged has its checkpoint deleted;
        # the tombstone lets a late re-dispatch answer `completed` without re-running.
        await self._connection.execute(
            "CREATE TABLE IF NOT EXISTS completed_tasks "
            "(task_id TEXT PRIMARY KEY, tenant_id TEXT NOT NULL, completed_at TEXT NOT NULL)"
        )
        await self._connection.commit()
        self._http = httpx.AsyncClient(transport=self._transport)

    async def close(self) -> None:
        """Stop running tasks without posting results (the checkpoint stays for a resume)."""
        tasks = [task for _, task in self._tasks.values() if not task.done()]
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        self._tasks.clear()
        if self._http is not None:
            await self._http.aclose()
            self._http = None
        if self._connection is not None:
            await self._connection.close()
            self._connection = None
        self._saver = None

    async def wait_idle(self) -> None:
        """Wait for every task started so far (used by tests)."""
        pending = [task for _, task in self._tasks.values() if not task.done()]
        if pending:
            await asyncio.gather(*pending, return_exceptions=True)

    # ----- start ------------------------------------------------------------

    async def start(self, request: InvestigationRequest, context: RequestContext) -> str:
        async with self._lock:
            await self.open()
            task_id = str(request.task_id)
            existing = self._tasks.get(task_id)
            if existing is not None and not existing[1].done():
                if request.attempt <= existing[0]:
                    return "running"
                # The watchdog re-queued the task: the in-process run is stale. Stop it at
                # its next await and resume from the checkpoint as the new attempt.
                existing[1].cancel()
                await asyncio.gather(existing[1], return_exceptions=True)

            cursor = await self._connection.execute(
                "SELECT tenant_id FROM completed_tasks WHERE task_id = ?", (task_id,)
            )
            tombstone = await cursor.fetchone()
            await cursor.close()
            if tombstone is not None:
                if tombstone[0] != context.tenant_id:
                    raise TenantMismatch(task_id)
                return "completed"

            run = self._make_run(request, context)
            graph = build_graph(run, self._saver)
            config = {
                "configurable": {"thread_id": task_id},
                "recursion_limit": request.limits.recursion_limit,
            }
            snapshot = await graph.aget_state(config)
            values: GraphState = snapshot.values or {}
            if values.get("tenant_id") not in (None, context.tenant_id):
                raise TenantMismatch(task_id)
            finished = bool(values) and not snapshot.next
            initial: GraphState | None = None
            if not values:
                initial = {
                    "task_id": task_id,
                    "tenant_id": context.tenant_id,
                    "llm_calls": 0,
                    "model_usage": [],
                    "evidence": [],
                    "evidence_loops": 0,
                }
            self._tasks[task_id] = (
                request.attempt,
                asyncio.create_task(
                    self._run(run, graph, config, request, initial, finished),
                    name=f"investigation-{task_id}",
                ),
            )
            return "completed" if finished else "accepted"

    def _make_run(self, request: InvestigationRequest, context: RequestContext) -> InvestigationRun:
        configuration = self._settings_provider()
        assert self._http is not None
        if self._model is None:
            self._model = self._model_factory(configuration)
            attach_observer(self._model, self.metrics)
        task_id = str(request.task_id)
        delays = self._retry_delays
        dotnet = DotnetClient(
            self._http,
            configuration.dotnet_api_url,
            _secret(configuration.agent_runtime_to_api_token),
            context,
            task_id,
            self._sleep,
            **{
                key: delays[name]
                for key, name in (("event_delays", "event"), ("evidence_delays", "evidence"), ("result_delays", "result"))
                if name in delays
            },
        )
        rag = RagClient(
            self._http,
            configuration.rag_service_url,
            _secret(configuration.agent_runtime_to_rag_token),
            context,
            task_id,
            self._sleep,
            **({"delays": delays["rag"]} if "rag" in delays else {}),
        )
        run = InvestigationRun(
            request=request,
            dotnet=dotnet,
            rag=rag,
            model=self._model,
            prompts=self._prompts,
            clock=self._clock,
            llm_node_timeout_seconds=configuration.llm_node_timeout_seconds,
            sleep=self._sleep,
            metrics=self.metrics,
        )
        run.tenant_id = context.tenant_id
        return run

    # ----- the background run -------------------------------------------------

    async def _run(
        self,
        run: InvestigationRun,
        graph: Any,
        config: dict[str, Any],
        request: InvestigationRequest,
        initial: GraphState | None,
        finished: bool,
    ) -> None:
        task_id = str(request.task_id)
        started = time.perf_counter()
        outcome: str | None = "failed"  # None: stopped by shutdown, which is not a finished run
        try:
            if not finished:
                remaining = (request.deadline_utc - self._clock()).total_seconds()
                if remaining <= 0:
                    raise InvestigationFailed("deadline_exceeded", "The investigation deadline passed.")
                try:
                    await asyncio.wait_for(graph.ainvoke(initial, config), remaining)
                except TimeoutError as error:
                    raise InvestigationFailed(
                        "deadline_exceeded", "The investigation deadline passed."
                    ) from error
                if run.cancel_requested:  # the end of the graph is also a node boundary
                    await run.emit("CancellationObserved", None, {"message": "Cancellation observed before the result."})
                    raise RunCancelled()
            state = (await graph.aget_state(config)).values
            body = await self._final_body(run, state)
            await self._post_result(run, task_id, body)
            outcome = "succeeded"
        except RunCancelled:
            outcome = "cancelled"
            await self._post_terminal(run, graph, config, task_id, "Cancelled", None, None)
        except InvestigationFailed as error:
            outcome = "timed_out" if error.code == "deadline_exceeded" else "failed"
            await self._post_terminal(run, graph, config, task_id, "Failed", error.code, error.message)
        except GraphRecursionError:
            await self._post_terminal(
                run, graph, config, task_id, "Failed", "limit_exceeded", "The graph recursion limit was reached."
            )
        except TaskInactive:
            outcome = "cancelled"
            logger.info("Task %s is no longer active; stopping the run.", task_id)
        except CallbackUnavailable as error:
            logger.error("Task %s: .NET callbacks are unavailable (%s); keeping the checkpoint.", task_id, error)
        except asyncio.CancelledError:
            outcome = None
            logger.info("Task %s run cancelled by shutdown; the checkpoint is kept.", task_id)
            raise
        except Exception as error:
            logger.exception("Task %s failed unexpectedly", task_id)
            await self._post_terminal(
                run, graph, config, task_id, "Failed", "internal_error", f"Unexpected {type(error).__name__}."
            )
        finally:
            if outcome is not None:
                self.metrics.observe_investigation(outcome, time.perf_counter() - started)

    async def _final_body(self, run: InvestigationRun, state: GraphState) -> dict[str, Any]:
        """ADR 0024 validation immediately before sending (idempotent after the node-level pass)."""
        issued_evidence = {item["evidence_id"] for item in state.get("evidence", [])}
        issued_chunks = {item["chunk_id"] for item in state.get("knowledge", [])}
        cleaned, removals = sanitize_hypotheses(state.get("hypotheses", []), issued_evidence, issued_chunks)
        if removals:
            await run.emit(
                "OutputRejected",
                None,
                {
                    "reason": "invented_references",
                    "removed_evidence_ids": removals.evidence_ids[:20],
                    "removed_chunk_ids": removals.chunk_ids[:20],
                },
            )
        return build_result({**state, "hypotheses": cleaned})

    async def _post_terminal(
        self,
        run: InvestigationRun,
        graph: Any,
        config: dict[str, Any],
        task_id: str,
        outcome: str,
        code: str | None,
        message: str | None,
    ) -> None:
        try:
            values = (await graph.aget_state(config)).values or {}
        except Exception:
            values = {}
        body = build_result(
            {"triage": values.get("triage"), "model_usage": values.get("model_usage", [])},  # type: ignore[typeddict-item]
            outcome,
        )
        body["error_code"] = code
        body["error_message"] = message
        await self._post_result(run, task_id, body)

    async def _post_result(self, run: InvestigationRun, task_id: str, body: dict[str, Any]) -> None:
        try:
            await run.dotnet.post_result(body)
            logger.info("Task %s result %s delivered.", task_id, body["outcome"])
            await self._retire(task_id, run.tenant_id)
        except TaskInactive:
            logger.info("Task %s already finished in .NET; result not needed.", task_id)
            await self._retire(task_id, run.tenant_id)
        except CallbackUnavailable as error:
            logger.error("Task %s result could not be delivered (%s); the watchdog will re-dispatch.", task_id, error)
        except CallbackRejected as error:
            logger.error("Task %s result was rejected by .NET: %s", task_id, error)


    async def _retire(self, task_id: str, tenant_id: str) -> None:
        """Result acknowledged: drop the checkpoint thread and leave a tombstone."""
        if self._saver is None or self._connection is None:
            return
        try:
            await self._connection.execute(
                "INSERT OR REPLACE INTO completed_tasks (task_id, tenant_id, completed_at) VALUES (?, ?, ?)",
                (task_id, tenant_id, self._clock().isoformat()),
            )
            await self._connection.commit()
            await self._saver.adelete_thread(task_id)
        except Exception:
            logger.exception("Task %s checkpoint cleanup failed", task_id)


def _secret(value: Any) -> str:
    return value.get_secret_value() if value is not None else ""
