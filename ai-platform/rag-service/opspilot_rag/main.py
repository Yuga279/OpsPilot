import hmac
from collections.abc import Callable
from typing import Annotated

from fastapi import Depends, FastAPI, HTTPException, Request
from fastapi.responses import JSONResponse
from pydantic import SecretStr

from opspilot_rag.settings import Settings, get_settings


def create_app(settings_provider: Callable[[], Settings] = get_settings) -> FastAPI:
    app = FastAPI(title="OpsPilot RAG API", version="0.1.0")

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
        return {
            "correlation_id": request.headers["X-Correlation-Id"],
            "request_id": request.headers["X-Request-Id"],
            "tenant_id": request.headers["X-Tenant-Id"],
            "traceparent": request.headers["traceparent"],
            "idempotency_key": request.headers["Idempotency-Key"],
        }

    @app.get("/health/live")
    def live() -> dict[str, str]:
        return {"status": "live"}

    @app.get("/health/ready")
    def ready(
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
        return {
            "status": "configured",
            "embedding_provider": configuration.embedding_provider,
            "embedding_model": configuration.active_embedding_model or "",
            "external_connectivity": "not_checked",
        }

    return app


def _is_configured(value: str | SecretStr | None) -> bool:
    if isinstance(value, SecretStr):
        return bool(value.get_secret_value().strip())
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
