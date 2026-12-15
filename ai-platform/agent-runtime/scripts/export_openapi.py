"""Regenerate contracts/internal/opspilot-agent-runtime.v1.json from the FastAPI app (ADR 0013).

Usage, from ai-platform/:
    uv run --package opspilot-agent-runtime python agent-runtime/scripts/export_openapi.py [--check]

FastAPI generates the request and response schemas. This script keeps only the
/v1/ and /internal/ routes (the health probes and any metrics route are not part
of the contract) and adds what the authentication middleware enforces: the
caller headers, the caller list, and the error responses.
"""

import argparse
import json
import sys
from pathlib import Path

from opspilot_agent.main import create_app
from opspilot_agent.settings import Settings

ROOT = Path(__file__).resolve().parents[3]
SNAPSHOT = ROOT / "contracts" / "internal" / "opspilot-agent-runtime.v1.json"

CALLERS = {
    "/v1/investigations": ["dotnet-worker"],
    "/v1/reports": ["dotnet-worker"],
    "/internal/v1/diagnostics/ping": ["dotnet-worker"],
}

SUMMARIES = {
    "/v1/investigations": (
        "Start or resume an investigation run (caller dotnet-worker only). Authentication: X-Service-Name "
        "dotnet-worker plus Authorization Bearer token. Idempotent by task_id; the tenant comes from "
        "X-Tenant-Id, never from the body or the model. The run is asynchronous: events and the final result "
        "are posted back to the .NET internal API. The worker call times out client-side and retries "
        "transport errors, 408, 429 and 5xx with the same Idempotency-Key; a run is cancelled by the "
        "cancellation_requested flag returned by the event callback, not by this route."
    ),
    "/v1/reports": (
        "Write the narrative of an incident report (caller dotnet-worker only). Synchronous: one structured "
        "model call with one retry on invalid output, bounded by limits.llm_timeout_seconds. The facts come "
        "from the .NET API; the model writes only the summary, outstanding risks and follow-up "
        "recommendations. Every referenced_ids entry is an ID from the request, and no GUID in the text is "
        "outside the request's IDs."
    ),
    "/internal/v1/diagnostics/ping": "Echo the internal request context (caller dotnet-worker only). Used to verify service wiring.",
}

# Responses the middleware, the caller check and the handlers add; none come from the route signatures.
ERRORS = {
    "/v1/investigations": {
        "202": "accepted (new or resumed from a stored checkpoint), running (already in this process) or completed (finished checkpoint; the stored result callback is re-posted)",
        "400": "Missing context headers (missing_headers) or invalid body (invalid_fields)",
        "401": "Missing or invalid service token",
        "403": "Caller may not use this route",
        "409": "The task belongs to a different tenant",
        "503": "Runtime or model provider not configured (detail.status not_ready; missing_configuration lists setting names only)",
    },
    "/v1/reports": {
        "200": "Validated narrative and the provider and model that answered",
        "400": "Missing context headers (missing_headers) or invalid body (invalid_fields)",
        "401": "Missing or invalid service token",
        "403": "Caller may not use this route",
        "502": "detail.code is invalid_model_output (still invalid after one retry) or model_unavailable (provider failure or timeout); detail.message never contains model output",
        "503": "Runtime or model provider not configured (detail.status not_ready; missing_configuration lists setting names only)",
    },
    "/internal/v1/diagnostics/ping": {
        "200": "Context echo",
        "400": "Missing context headers (missing_headers)",
        "401": "Missing or invalid service token",
    },
}

NO_BODY_ERRORS = {"401"}

SCHEMA_NOTES = {
    "ReportFacts": (
        "Every list may be empty and verification may be null. Item fields: hypotheses {id, rank, title, "
        "statement, confidence}; evidence {id, kind, summary}; actions {id, action_type, target_service, "
        "status, parameters}; approvals {id, status, comment}; verification {action_id, outcome, reason}; "
        "timeline {at_utc, summary}; runbook_references {chunk_id, document_title, heading_path}. "
        "Unknown fields are ignored."
    ),
}


def _header(name: str, description: str, fmt: str | None = None, enum: list[str] | None = None) -> dict:
    schema: dict = {"type": "string"}
    if fmt:
        schema["format"] = fmt
    if enum:
        schema["enum"] = enum
    parameter: dict = {"name": name, "in": "header", "required": True, "schema": schema}
    if description:
        parameter["description"] = description
    return parameter


def _is_contract_path(path: str) -> bool:
    return path in CALLERS


def build() -> dict:
    app = create_app(lambda: Settings(_env_file=None))
    generated = app.openapi()
    paths: dict = {}
    for path, operations in generated["paths"].items():
        if not _is_contract_path(path):
            continue
        for operation in operations.values():
            callers = CALLERS[path]
            operation["summary"] = SUMMARIES[path]
            operation["parameters"] = [
                _header("X-Service-Name", f"Caller: {', '.join(callers)}", enum=callers),
                _header("X-Correlation-Id", ""),
                _header("X-Request-Id", ""),
                _header("X-Tenant-Id", "Trusted tenant of the run; never read from the body", "uuid"),
                _header("traceparent", "W3C trace context"),
                _header("Idempotency-Key", ""),
            ]
            operation["security"] = [{"serviceToken": []}]
            operation["x-allowed-callers"] = callers
            responses = operation.setdefault("responses", {})
            responses.pop("422", None)  # FastAPI's default; validation errors return 400 here.
            for status, description in ERRORS[path].items():
                response = responses.setdefault(status, {})
                response["description"] = description
                if status not in NO_BODY_ERRORS and not status.startswith("2"):
                    response["content"] = {
                        "application/json": {"schema": {"$ref": "#/components/schemas/ServiceError"}}
                    }
            operation.pop("operationId", None)
        paths[path] = operations

    schemas = {
        name: schema
        for name, schema in generated.get("components", {}).get("schemas", {}).items()
        if name not in ("HTTPValidationError", "ValidationError")
    }
    for name, note in SCHEMA_NOTES.items():
        if name in schemas:
            schemas[name]["description"] = note
    schemas["ServiceError"] = {
        "type": "object",
        "description": "Error body. detail is a message, or an object with status/code/message and missing_configuration.",
        "properties": {
            "detail": {"anyOf": [{"type": "string"}, {"type": "object", "additionalProperties": True}]},
            "missing_headers": {"type": "array", "items": {"type": "string"}},
            "invalid_fields": {"type": "array", "items": {"type": "string"}},
        },
    }
    return {
        "openapi": generated["openapi"],
        "info": {"title": "OpsPilot Agent Runtime Internal API", "version": "1.0.0"},
        "paths": dict(sorted(paths.items())),
        "components": {
            "schemas": dict(sorted(schemas.items())),
            "securitySchemes": {
                "serviceToken": {
                    "type": "http",
                    "scheme": "bearer",
                    "description": "DOTNET_WORKER_TO_AGENT_TOKEN, sent with X-Service-Name: dotnet-worker.",
                }
            },
        },
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--check", action="store_true", help="Fail if the committed snapshot is stale.")
    arguments = parser.parse_args()
    content = json.dumps(build(), indent=2, sort_keys=False) + "\n"
    if arguments.check:
        current = SNAPSHOT.read_text(encoding="utf-8").replace("\r\n", "\n") if SNAPSHOT.exists() else ""
        if current != content:
            print(f"{SNAPSHOT} is stale; run export_openapi.py to regenerate it.", file=sys.stderr)
            return 1
        print("Agent Runtime contract snapshot is current.")
        return 0
    SNAPSHOT.write_text(content, encoding="utf-8", newline="\n")
    print(f"Wrote {SNAPSHOT}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
