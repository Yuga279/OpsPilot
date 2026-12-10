import hmac
from collections.abc import Callable
from typing import Annotated

import httpx
from fastapi import Depends, FastAPI, HTTPException, Request
from fastapi.responses import JSONResponse
from opentelemetry import trace
from pydantic import SecretStr

from opspilot_rag.pinecone import PineconeIndexValidationError, validate_pinecone_index
from opspilot_rag.settings import Settings, get_settings
from opspilot_rag.telemetry import instrument_fastapi


def create_app(
    settings_provider: Callable[[], Settings] = get_settings,
    pinecone_client_factory: Callable[[], httpx.AsyncClient] | None = None,
) -> FastAPI:
    app = FastAPI(title="OpsPilot RAG API", version="0.1.0")
    instrument_fastapi(app)

    @app.middleware("http")
    async def authenticate_internal_service(request: Request, call_next):
        if request.url.path == "/internal" or request.url.path.startswith("/internal/"):
            configuration = settings_provider()
            caller = request.headers.get("x-service-name", "")
            tokens = {
                "agent-runtime": configuration.agent_runtime_to_rag_token,
                "dotnet-worker": configuration.dotnet_worker_to_rag_token,
            }
            if not _is_valid_service_token(
                tokens.get(caller),
                request.headers.get("authorization"),
            ):
                return JSONResponse(
                    status_code=401,
                    content={"detail": "Internal service authentication required."},
                    headers={"WWW-Authenticate": "Bearer"},
                )
            if request.url.path.startswith("/internal/v1/"):
                missing = [
                    name
                    for name in (
                        "X-Correlation-Id",
                        "X-Request-Id",
                        "X-Tenant-Id",
                        "traceparent",
                    )
                    if not request.headers.get(name)
                ]
                if request.method not in ("GET", "HEAD", "OPTIONS"):
                    if not request.headers.get("Idempotency-Key"):
                        missing.append("Idempotency-Key")
                if missing:
                    return JSONResponse(
                        status_code=400,
                        content={"detail": "Missing internal request context.", "missing_headers": missing},
                    )
        return await call_next(request)

    @app.post("/internal/v1/diagnostics/ping")
    def diagnostic_ping(request: Request) -> dict[str, str]:
        span_context = trace.get_current_span().get_span_context()
        if not span_context.is_valid:
            raise RuntimeError("The diagnostics request has no active OpenTelemetry span.")
        return {
            "correlation_id": request.headers["X-Correlation-Id"],
            "request_id": request.headers["X-Request-Id"],
            "tenant_id": request.headers["X-Tenant-Id"],
            "traceparent": (
                f"00-{span_context.trace_id:032x}-{span_context.span_id:016x}-"
                f"{int(span_context.trace_flags):02x}"
            ),
            "idempotency_key": request.headers["Idempotency-Key"],
        }

    @app.get("/health/live")
    def live() -> dict[str, str]:
        return {"status": "live"}

    @app.get("/health/ready")
    async def ready(
        configuration: Annotated[Settings, Depends(settings_provider)],
    ) -> dict[str, str]:
        if configuration.embedding_provider == "gemini":
            provider_requirements = {
                "GEMINI_API_KEY": configuration.gemini_api_key,
                "GEMINI_EMBEDDING_MODEL": configuration.gemini_embedding_model,
            }
        else:
            provider_requirements = {
                "OPENROUTER_API_KEY": configuration.openrouter_api_key,
                "OPENROUTER_EMBEDDING_MODEL": configuration.openrouter_embedding_model,
            }

        required = {
            **provider_requirements,
            "PINECONE_API_KEY": configuration.pinecone_api_key,
            "PINECONE_INDEX_NAME": configuration.pinecone_index_name,
            "PINECONE_INDEX_EMBEDDING_IDENTITY": configuration.pinecone_index_embedding_identity,
            "EMBEDDING_DIMENSION": configuration.embedding_dimension,
            "EMBEDDING_CONFIG_VERSION": configuration.embedding_config_version,
            "AGENT_RUNTIME_TO_RAG_TOKEN": configuration.agent_runtime_to_rag_token,
            "DOTNET_WORKER_TO_RAG_TOKEN": configuration.dotnet_worker_to_rag_token,
        }
        missing = [
            name for name, value in required.items() if not _is_configured(value)
        ]
        if missing:
            raise HTTPException(
                status_code=503,
                detail={"status": "not_ready", "missing_configuration": missing},
            )
        if configuration.active_embedding_identity != configuration.pinecone_index_embedding_identity:
            raise HTTPException(
                status_code=503,
                detail={
                    "status": "not_ready",
                    "embedding_identity_mismatch": {
                        "active": configuration.active_embedding_identity,
                        "pinecone_index": configuration.pinecone_index_embedding_identity,
                    },
                },
            )
        client_factory = pinecone_client_factory or (
            lambda: httpx.AsyncClient(timeout=10.0)
        )
        try:
            async with client_factory() as client:
                await validate_pinecone_index(configuration, client)
        except PineconeIndexValidationError as error:
            raise HTTPException(
                status_code=503,
                detail={"status": "not_ready", "index_validation": str(error)},
            ) from error
        return {
            "status": "configured",
            "embedding_provider": configuration.embedding_provider,
            "embedding_model": configuration.active_embedding_model or "",
            "embedding_dimension": str(configuration.embedding_dimension),
            "embedding_identity": configuration.active_embedding_identity or "",
            "external_connectivity": "checked",
        }

    return app


def _is_configured(value: str | SecretStr | int | None) -> bool:
    if isinstance(value, SecretStr):
        return bool(value.get_secret_value().strip())
    if isinstance(value, int):
        return value > 0
    return bool(value and value.strip())


def _is_valid_service_token(
    expected: SecretStr | None,
    authorization: str | None,
) -> bool:
    if expected is None or authorization is None:
        return False
    scheme, separator, supplied = authorization.partition(" ")
    if scheme.lower() != "bearer" or not separator or not supplied:
        return False
    return hmac.compare_digest(expected.get_secret_value(), supplied)


app = create_app()
