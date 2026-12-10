"""Request, model-output and state shapes for the investigation run."""

from datetime import UTC, datetime
from typing import Any, Literal, TypedDict
from uuid import UUID

from pydantic import BaseModel, ConfigDict, Field, field_validator

STEPS = (
    "TRIAGE",
    "COLLECT_EVIDENCE",
    "RETRIEVE_KNOWLEDGE",
    "GENERATE_HYPOTHESES",
    "PROPOSE_REMEDIATION",
)
EVIDENCE_OPERATIONS = ("Health", "Latency", "ErrorRate", "DbPool", "Deployments", "Logs")
ACTION_ALLOWLIST = ("RestartService", "ScaleDeployment", "RollbackDeployment")


class ServiceRef(BaseModel):
    key: str = Field(min_length=1, max_length=100)
    name: str = Field(default="", max_length=200)


class IncidentSnapshot(BaseModel):
    id: str
    number: str | None = None
    title: str = Field(max_length=500)
    description: str | None = Field(default=None, max_length=20_000)
    severity: str | None = None
    environment: str | None = None
    service_key: str | None = None
    created_at_utc: str | None = None


class Limits(BaseModel):
    recursion_limit: int = Field(default=25, ge=1, le=500)
    max_evidence_loops: int = Field(default=1, ge=0, le=10)
    llm_node_timeout_seconds: int = Field(default=60, ge=1, le=600)
    evidence_call_timeout_seconds: int = Field(default=10, ge=1, le=120)
    max_llm_calls: int = Field(default=8, ge=1, le=100)


class InvestigationRequest(BaseModel):
    model_config = ConfigDict(extra="ignore")

    task_id: UUID
    attempt: int = Field(default=1, ge=1)
    next_sequence: int = Field(default=1, ge=1)
    deadline_utc: datetime
    incident: IncidentSnapshot
    services: list[ServiceRef] = Field(min_length=1, max_length=20)
    limits: Limits = Field(default_factory=Limits)

    @field_validator("deadline_utc")
    @classmethod
    def _aware(cls, value: datetime) -> datetime:
        return value if value.tzinfo else value.replace(tzinfo=UTC)

    @property
    def service_keys(self) -> list[str]:
        return [service.key for service in self.services]


class InvestigationAccepted(BaseModel):
    task_id: str
    state: Literal["accepted", "running", "completed"]


# Structured model outputs. All fields are required so strict JSON schemas work.


class TriageOutput(BaseModel):
    category: str
    suspected_services: list[str]
    severity_assessment: Literal["Low", "Medium", "High", "Critical"]
    summary: str


class KnowledgeQueriesOutput(BaseModel):
    queries: list[str]


class HypothesisItem(BaseModel):
    title: str
    statement: str
    confidence: float
    supporting_evidence_ids: list[str]
    cited_chunk_ids: list[str]


class HypothesesOutput(BaseModel):
    hypotheses: list[HypothesisItem]
    needs_more_evidence: bool
    additional_services: list[str]


class ActionParameters(BaseModel):
    to_version: str | None
    replicas: int | None


class RemediationOutput(BaseModel):
    action_type: str
    target_service: str
    parameters: ActionParameters
    rationale: str
    addresses_hypothesis_rank: int


class GraphState(TypedDict, total=False):
    """Checkpointed state: IDs, typed summaries and evidence references only."""

    task_id: str
    tenant_id: str
    triage: dict[str, Any]
    evidence: list[dict[str, Any]]
    knowledge: list[dict[str, Any]]
    queries: list[str]
    hypotheses: list[dict[str, Any]]
    proposal: dict[str, Any] | None
    proposal_rejected: bool
    proposal_rejection_reason: str | None
    llm_calls: int
    model_usage: list[dict[str, Any]]
    evidence_loops: int
    loop_back: bool
    extra_services: list[str]
