"""One structured model call that writes the report narrative.

The facts come from .NET/SQL; the model writes only the summary, outstanding
risks and follow-up recommendations. Output is validated against the IDs in the
request, with one retry on invalid output. Model output is never echoed in
errors or in the correction message (only field locations and fixed messages).
"""

import asyncio
import json
import logging
import re
from pathlib import Path
from typing import Any

from langchain_core.exceptions import OutputParserException
from pydantic import ValidationError

from opspilot_agent.investigation.errors import OutputValidationError
from opspilot_agent.investigation.graph import STRUCTURED_OUTPUT_METHOD
from opspilot_agent.investigation.prompts import PromptSet, build_messages, describe_validation_error
from opspilot_agent.model_provider import CURRENT_STEP, ModelUsage
from opspilot_agent.reports.models import (
    ITEM_MAX,
    LIST_MAX,
    SUMMARY_MAX,
    ReportModelUsage,
    ReportNarrative,
    ReportNarrativeOutput,
    ReportRequest,
    ReportResponse,
)

logger = logging.getLogger(__name__)

PROMPT_VERSION = "v1"
_PROMPT_ROOT = Path(__file__).resolve().parents[2] / "prompts" / "report"
_STEP = "narrative"
_GUID = re.compile(r"(?<![0-9a-fA-F])[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}(?![0-9a-fA-F])")
_INVALID_OUTPUT_ERRORS = (ValidationError, OutputParserException, OutputValidationError, json.JSONDecodeError)


class ReportError(Exception):
    """Maps to a 502 with the contract's error code."""

    def __init__(self, code: str, message: str) -> None:
        super().__init__(f"{code}: {message}")
        self.code = code
        self.message = message


def load_report_prompts(version: str = PROMPT_VERSION, root: Path = _PROMPT_ROOT) -> PromptSet:
    directory = root / version
    common = (directory / "common.md").read_text(encoding="utf-8").strip()
    step = (directory / f"{_STEP}.md").read_text(encoding="utf-8").strip()
    return PromptSet(version=version, common=common, steps={_STEP: step})


def _sections(request: ReportRequest) -> dict[str, Any]:
    facts = request.facts
    return {
        "incident": request.incident.model_dump(),
        "hypotheses": [item.model_dump() for item in facts.hypotheses],
        "evidence": [item.model_dump() for item in facts.evidence],
        "actions": [item.model_dump() for item in facts.actions],
        "approvals": [item.model_dump() for item in facts.approvals],
        "verification": facts.verification.model_dump() if facts.verification else None,
        "timeline": [item.model_dump() for item in facts.timeline],
        "runbook_references": [item.model_dump() for item in facts.runbook_references],
    }


def validate_narrative(output: ReportNarrativeOutput, request: ReportRequest) -> ReportNarrative:
    """Normalise and check the model output; raises OutputValidationError.

    Lists longer than 5 are truncated to their first 5 items (a deliberate choice:
    the extra items are low value and a retry costs a model call). Empty items are
    dropped. A summary or item outside its length limit is invalid.
    """
    known = request.known_ids()
    allowed_in_text = set(known)
    # A chunk ID may embed a GUID; naming it in prose is not an invented ID.
    for reference in request.facts.runbook_references:
        allowed_in_text.update(match.lower() for match in _GUID.findall(reference.chunk_id))

    summary = output.summary.strip()
    if not 1 <= len(summary) <= SUMMARY_MAX:
        raise OutputValidationError(f"summary must be 1 to {SUMMARY_MAX} characters")

    def clean(items: list[str], name: str) -> list[str]:
        cleaned = [item.strip() for item in items if item and item.strip()][:LIST_MAX]
        if any(len(item) > ITEM_MAX for item in cleaned):
            raise OutputValidationError(f"each {name} item must be 1 to {ITEM_MAX} characters")
        return cleaned

    risks = clean(output.outstanding_risks, "outstanding_risks")
    follow_ups = clean(output.follow_up_recommendations, "follow_up_recommendations")

    referenced: list[str] = []
    for value in output.referenced_ids:
        canonical = known.get(value.strip().lower())
        if canonical is None:
            raise OutputValidationError("referenced_ids contains an ID that is not in the request")
        if canonical not in referenced:
            referenced.append(canonical)

    for text in (summary, *risks, *follow_ups):
        for token in _GUID.findall(text):
            if token.lower() not in allowed_in_text:
                raise OutputValidationError("the text contains an ID that is not in the request")

    return ReportNarrative(
        summary=summary,
        outstanding_risks=risks,
        follow_up_recommendations=follow_ups,
        referenced_ids=referenced,
    )


class ReportNarrator:
    def __init__(self, model: Any, prompts: PromptSet | None = None) -> None:
        self._model = model
        self._prompts = prompts or load_report_prompts()

    async def narrate(self, request: ReportRequest) -> ReportResponse:
        """One structured call, one retry on invalid output; the timeout covers both attempts."""
        loop = asyncio.get_running_loop()
        started = loop.time()
        budget = request.limits.llm_timeout_seconds
        sections = _sections(request)
        correction: list[dict[str, str]] | None = None
        for attempt in (1, 2):
            remaining = budget - (loop.time() - started)
            if remaining <= 0:
                raise ReportError("model_unavailable", "The model timed out.")
            messages = build_messages(self._prompts, _STEP, sections, correction=correction)
            CURRENT_STEP.set(_STEP)  # the metric label
            try:
                raw, usage = await asyncio.wait_for(self._invoke(messages), remaining)
            except TimeoutError as error:
                raise ReportError("model_unavailable", "The model timed out.") from error
            except _INVALID_OUTPUT_ERRORS as error:
                correction = describe_validation_error(error)
                logger.warning("Report model output rejected (%s), attempt %d", type(error).__name__, attempt)
                continue
            except Exception as error:
                logger.warning("Report model call failed with %s", type(error).__name__)
                raise ReportError(
                    "model_unavailable", f"No configured model answered ({type(error).__name__})."
                ) from error
            try:
                if raw is None:
                    raise OutputValidationError("the model returned no structured output")
                output = raw if isinstance(raw, ReportNarrativeOutput) else ReportNarrativeOutput.model_validate(raw)
                narrative = validate_narrative(output, request)
            except _INVALID_OUTPUT_ERRORS as error:
                correction = describe_validation_error(error)
                logger.warning("Report output failed validation (%s), attempt %d", type(error).__name__, attempt)
                continue
            return ReportResponse(
                report_id=str(request.report_id),
                narrative=narrative,
                model_usage=ReportModelUsage(provider=usage.provider, model=usage.model, fallback=usage.fallback),
            )
        raise ReportError("invalid_model_output", "The model output was invalid after one retry.")

    async def _invoke(self, messages: list[Any]) -> tuple[Any, ModelUsage]:
        structured = self._model.with_structured_output(ReportNarrativeOutput, method=STRUCTURED_OUTPUT_METHOD)
        tracked = getattr(structured, "ainvoke_tracked", None)
        if tracked is not None:
            return await tracked(messages)
        return await structured.ainvoke(messages), ModelUsage("unknown", "unknown")
