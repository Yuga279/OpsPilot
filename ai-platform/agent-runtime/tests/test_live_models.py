"""Opt-in live check: one structured call per configured model.

Runs only with OPSPILOT_LIVE_AGENT_TESTS=1 and real keys in agent-runtime/.env.
Never part of the default test run.
"""

import asyncio
import os

import pytest
from pydantic import BaseModel

from opspilot_agent.investigation.graph import STRUCTURED_OUTPUT_METHOD
from opspilot_agent.model_provider import create_chat_model
from opspilot_agent.settings import Settings

pytestmark = pytest.mark.skipif(
    os.environ.get("OPSPILOT_LIVE_AGENT_TESTS") != "1",
    reason="set OPSPILOT_LIVE_AGENT_TESTS=1 to call the real providers",
)


class Answer(BaseModel):
    city: str


def _ask(model) -> str:
    structured = model.with_structured_output(Answer, method=STRUCTURED_OUTPUT_METHOD)
    result, usage = asyncio.run(structured.ainvoke_tracked("Answer with the capital of France as JSON."))
    return f"{usage.provider}:{result.city}"


def test_primary_model_returns_structured_output() -> None:
    settings = Settings().model_copy(update={"gemini_fallback_enabled": False})
    assert _ask(create_chat_model(settings)).startswith("openrouter:")


def test_fallback_model_returns_structured_output() -> None:
    settings = Settings()
    if not (settings.gemini_api_key and settings.gemini_model):
        pytest.skip("Gemini is not configured")
    from langchain_google_genai import ChatGoogleGenerativeAI

    gemini = ChatGoogleGenerativeAI(
        model=settings.gemini_model,
        api_key=settings.gemini_api_key.get_secret_value(),
        request_timeout=settings.llm_timeout_seconds,
        retries=0,
    )
    try:
        result = gemini.with_structured_output(Answer, method=STRUCTURED_OUTPUT_METHOD).invoke(
            "Answer with the capital of France as JSON."
        )
    except Exception as error:  # a provider outage is not a code defect
        pytest.skip(f"Gemini unavailable: {type(error).__name__}")
    assert result.city
