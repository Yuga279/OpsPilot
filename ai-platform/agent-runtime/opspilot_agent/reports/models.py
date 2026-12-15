"""Request, structured-output and response shapes for POST /v1/reports (contract section 4)."""

from typing import Any
from uuid import UUID

from pydantic import BaseModel, ConfigDict, Field

SUMMARY_MAX = 2000
ITEM_MAX = 500
LIST_MAX = 5


class _Lenient(BaseModel):
    model_config = ConfigDict(extra="ignore")


class ReportIncident(_Lenient):
    id: str = Field(min_length=1, max_length=100)
    number: str | None = Field(default=None, max_length=50)
    title: str = Field(max_length=500)
    severity: str | None = Field(default=None, max_length=50)
    environment: str | None = Field(default=None, max_length=50)
    status: str | None = Field(default=None, max_length=50)
    service_key: str | None = Field(default=None, max_length=100)


class ReportHypothesis(_Lenient):
    id: str = Field(min_length=1, max_length=100)
    rank: int = Field(ge=0, le=1000)
    title: str = Field(max_length=500)
    statement: str = Field(max_length=4000)
    confidence: float = Field(ge=0, le=1)


class ReportEvidence(_Lenient):
    id: str = Field(min_length=1, max_length=100)
    kind: str = Field(max_length=100)
    summary: str = Field(max_length=4000)


class ReportAction(_Lenient):
    id: str = Field(min_length=1, max_length=100)
    action_type: str = Field(max_length=100)
    target_service: str = Field(max_length=100)
    status: str = Field(max_length=50)
    parameters: dict[str, Any] = Field(default_factory=dict)


class ReportApproval(_Lenient):
    id: str = Field(min_length=1, max_length=100)
    status: str = Field(max_length=50)
    comment: str | None = Field(default=None, max_length=4000)


class ReportVerification(_Lenient):
    action_id: str = Field(min_length=1, max_length=100)
    outcome: str = Field(max_length=50)
    reason: str = Field(max_length=4000)


class ReportTimelineEntry(_Lenient):
    at_utc: str | None = Field(default=None, max_length=50)
    summary: str = Field(max_length=2000)


class ReportRunbookReference(_Lenient):
    chunk_id: str = Field(max_length=200)
    document_title: str | None = Field(default=None, max_length=500)
    heading_path: str | None = Field(default=None, max_length=1000)


class ReportFacts(_Lenient):
    hypotheses: list[ReportHypothesis] = Field(default_factory=list, max_length=50)
    evidence: list[ReportEvidence] = Field(default_factory=list, max_length=200)
    actions: list[ReportAction] = Field(default_factory=list, max_length=20)
    approvals: list[ReportApproval] = Field(default_factory=list, max_length=20)
    verification: ReportVerification | None = None
    timeline: list[ReportTimelineEntry] = Field(default_factory=list, max_length=200)
    runbook_references: list[ReportRunbookReference] = Field(default_factory=list, max_length=50)


class ReportLimits(_Lenient):
    llm_timeout_seconds: int = Field(default=60, ge=1, le=600)


class ReportRequest(_Lenient):
    report_id: UUID
    incident: ReportIncident
    facts: ReportFacts = Field(default_factory=ReportFacts)
    limits: ReportLimits = Field(default_factory=ReportLimits)

    def known_ids(self) -> dict[str, str]:
        """Lower-cased ID -> the spelling used in the request, for every referenceable record."""
        ids = [self.incident.id]
        ids += [item.id for item in self.facts.hypotheses]
        ids += [item.id for item in self.facts.evidence]
        ids += [item.id for item in self.facts.actions]
        ids += [item.id for item in self.facts.approvals]
        if self.facts.verification is not None:
            ids.append(self.facts.verification.action_id)
        return {value.lower(): value for value in ids}


class ReportNarrativeOutput(BaseModel):
    """What the model returns. Limits are enforced in service.py so a retry can be requested."""

    summary: str = Field(description="Plain-language summary of the incident, 1 to 2000 characters.")
    outstanding_risks: list[str] = Field(description="At most 5 items of 1 to 500 characters; may be empty.")
    follow_up_recommendations: list[str] = Field(
        description="At most 5 items of 1 to 500 characters; may be empty."
    )
    referenced_ids: list[str] = Field(
        description="Every ID from the data sections that appears in the text; may be empty."
    )


class ReportNarrative(BaseModel):
    summary: str
    outstanding_risks: list[str]
    follow_up_recommendations: list[str]
    referenced_ids: list[str]


class ReportModelUsage(BaseModel):
    provider: str
    model: str
    fallback: bool = False


class ReportResponse(BaseModel):
    report_id: str
    narrative: ReportNarrative
    model_usage: ReportModelUsage
