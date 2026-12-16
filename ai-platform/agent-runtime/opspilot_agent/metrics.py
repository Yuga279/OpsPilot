"""Prometheus metrics of the Agent Runtime (names and labels: docs/operations/metrics.md).

One registry per app. Label values are bounded; never put tenant, task or
incident IDs, prompts or error messages into a label.
"""

from prometheus_client import CollectorRegistry, Counter, Histogram

_LLM_BUCKETS = (0.25, 0.5, 1, 2, 4, 8, 15, 30, 60, 120)
_RUN_BUCKETS = (1, 2.5, 5, 10, 20, 30, 60, 120, 300, 600, 1200)


class AgentMetrics:
    def __init__(self, registry: CollectorRegistry | None = None) -> None:
        self.registry = registry or CollectorRegistry()
        self.http = Histogram(
            "http_server_request_duration_seconds",
            "Duration of inbound HTTP requests.",
            ["http_request_method", "http_route", "http_response_status_code"],
            registry=self.registry,
        )
        self.investigation = Histogram(
            "opspilot_agent_investigation_duration_seconds",
            "Duration of an investigation run in this process.",
            ["outcome"],
            buckets=_RUN_BUCKETS,
            registry=self.registry,
        )
        self.llm_request = Histogram(
            "opspilot_llm_request_duration_seconds",
            "Duration of one model call (primary and fallback are separate observations).",
            ["provider", "model", "step", "outcome"],
            buckets=_LLM_BUCKETS,
            registry=self.registry,
        )
        self.llm_tokens = Counter(
            "opspilot_llm_tokens_total",
            "Tokens reported by model responses.",
            ["provider", "model", "kind"],
            registry=self.registry,
        )
        self.llm_fallback = Counter(
            "opspilot_llm_fallback_total",
            "Times the Gemini fallback model was used.",
            ["step", "reason"],
            registry=self.registry,
        )
        self.tool_invocations = Counter(
            "opspilot_agent_tool_invocations_total",
            "Calls from the graph to the .NET evidence route or the RAG search.",
            ["tool", "outcome"],
            registry=self.registry,
        )

    # The ModelObserver protocol used by model_provider.

    def observe_llm_request(self, provider: str, model: str, step: str, outcome: str, seconds: float) -> None:
        self.llm_request.labels(provider=provider, model=model, step=step, outcome=outcome).observe(seconds)

    def add_llm_tokens(self, provider: str, model: str, input_tokens: int, output_tokens: int) -> None:
        if input_tokens > 0:
            self.llm_tokens.labels(provider=provider, model=model, kind="input").inc(input_tokens)
        if output_tokens > 0:
            self.llm_tokens.labels(provider=provider, model=model, kind="output").inc(output_tokens)

    def count_llm_fallback(self, step: str, reason: str) -> None:
        self.llm_fallback.labels(step=step, reason=reason).inc()

    def count_tool(self, tool: str, outcome: str) -> None:
        self.tool_invocations.labels(tool=tool, outcome=outcome).inc()

    def observe_investigation(self, outcome: str, seconds: float) -> None:
        self.investigation.labels(outcome=outcome).observe(seconds)
