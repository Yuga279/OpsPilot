"""Regenerate contracts/internal/opspilot-rag.v1.json from the FastAPI app (ADR 0013).

Usage, from ai-platform/:
    uv run --package opspilot-rag-service python rag-service/scripts/export_openapi.py [--check]

FastAPI generates the request and response schemas. This script keeps only the
internal routes and adds what the authentication middleware enforces: the
caller headers, the per-route caller list, and the typed error responses.
"""

import argparse
import json
import sys
from pathlib import Path

from opspilot_rag.main import create_app
from opspilot_rag.settings import Settings

ROOT = Path(__file__).resolve().parents[3]
SNAPSHOT = ROOT / "contracts" / "internal" / "opspilot-rag.v1.json"

CALLERS = {
    "/v1/index": ["dotnet-worker"],
    "/v1/search": ["dotnet-api", "agent-runtime"],
    "/v1/vectors/delete": ["dotnet-worker"],
    "/v1/embedding-identity": ["dotnet-worker", "dotnet-api"],
    "/internal/v1/diagnostics/ping": ["dotnet-worker", "agent-runtime", "dotnet-api"],
}

ERRORS = {
    "/v1/index": {
        "400": "validation_error, sha256_mismatch, invalid_tenant",
        "409": "dimension_mismatch",
        "413": "file_too_large, too_many_pages, text_too_large",
        "415": "unsupported_content_type, invalid_content",
        "422": "encrypted_pdf, malformed_pdf, no_text_extracted",
        "429": "provider_rate_limited (retryable)",
        "502": "provider_rejected, vector_store_rejected",
        "503": "provider_unavailable, vector_store_unavailable, index_unavailable (retryable)",
    },
    "/v1/search": {
        "400": "validation_error, invalid_tenant",
        "409": "dimension_mismatch",
        "429": "provider_rate_limited (retryable)",
        "502": "provider_rejected, vector_store_rejected",
        "503": "provider_unavailable, vector_store_unavailable, index_unavailable (retryable)",
    },
    "/v1/vectors/delete": {
        "400": "validation_error, invalid_tenant",
        "502": "vector_store_rejected",
        "503": "vector_store_unavailable, index_unavailable (retryable)",
    },
    "/v1/embedding-identity": {},
}


def _header(name: str, description: str, fmt: str | None = None) -> dict:
    schema: dict = {"type": "string"}
    if fmt:
        schema["format"] = fmt
    return {"name": name, "in": "header", "required": True, "description": description, "schema": schema}


def build() -> dict:
    app = create_app(lambda: Settings(_env_file=None))
    generated = app.openapi()
    paths: dict = {}
    for path, operations in generated["paths"].items():
        if path not in CALLERS:
            continue
        for method, operation in operations.items():
            parameters = [
                _header("X-Service-Name", f"Caller: one of {', '.join(CALLERS[path])}."),
                _header("X-Correlation-Id", "Correlation ID."),
                _header("X-Request-Id", "Request ID."),
                _header("X-Tenant-Id", "Trusted tenant ID; derives the namespace.", "uuid"),
                _header("traceparent", "W3C trace context."),
            ]
            if method != "get":
                parameters.append(_header("Idempotency-Key", "Idempotency key for the request."))
            operation["parameters"] = parameters
            operation["security"] = [{"callerToken": []}]
            operation["x-allowed-callers"] = CALLERS[path]
            responses = operation.setdefault("responses", {})
            responses.pop("422", None)  # FastAPI's default; validation errors return 400 here.
            responses["400"] = {"description": "Missing context headers or invalid request."}
            responses["401"] = {"description": "Missing or invalid caller token."}
            if path.startswith("/v1/"):
                responses["403"] = {
                    "description": "caller_not_allowed",
                    "content": {"application/json": {"schema": {"$ref": "#/components/schemas/ServiceError"}}},
                }
            for status, codes in ERRORS.get(path, {}).items():
                responses[status] = {
                    "description": codes,
                    "content": {"application/json": {"schema": {"$ref": "#/components/schemas/ServiceError"}}},
                }
            operation.pop("operationId", None)
        paths[path] = operations

    schemas = {
        name: schema
        for name, schema in generated.get("components", {}).get("schemas", {}).items()
        if name not in ("HTTPValidationError", "ValidationError")
    }
    schemas["ServiceError"] = {
        "type": "object",
        "required": ["error"],
        "properties": {
            "error": {
                "type": "object",
                "required": ["code", "message", "retryable"],
                "properties": {
                    "code": {"type": "string"},
                    "message": {"type": "string"},
                    "retryable": {"type": "boolean"},
                },
            }
        },
    }
    return {
        "openapi": generated["openapi"],
        "info": {"title": "OpsPilot RAG Internal API", "version": "1.0.0"},
        "paths": dict(sorted(paths.items())),
        "components": {
            "schemas": dict(sorted(schemas.items())),
            "securitySchemes": {
                "callerToken": {
                    "type": "http",
                    "scheme": "bearer",
                    "description": "Per-caller token: DOTNET_WORKER_TO_RAG_TOKEN, DOTNET_API_TO_RAG_TOKEN, or AGENT_RUNTIME_TO_RAG_TOKEN.",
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
        current = SNAPSHOT.read_text(encoding="utf-8") if SNAPSHOT.exists() else ""
        if current != content:
            print(f"{SNAPSHOT} is stale; run export_openapi.py to regenerate it.", file=sys.stderr)
            return 1
        print("RAG contract snapshot is current.")
        return 0
    SNAPSHOT.write_text(content, encoding="utf-8", newline="\n")
    print(f"Wrote {SNAPSHOT}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
