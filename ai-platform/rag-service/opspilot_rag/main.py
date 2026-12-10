import hmac
import logging
from collections.abc import AsyncIterator, Awaitable, Callable
from contextlib import asynccontextmanager
from typing import Annotated, Any

import httpx
from fastapi import Depends, FastAPI, HTTPException, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from opentelemetry import trace
from pydantic import SecretStr

from opspilot_rag.embeddings import Embedder, ProviderEmbedder
from opspilot_rag.errors import RagServiceError
from opspilot_rag.models import (
    DeleteVectorsRequest,
    DeleteVectorsResponse,
    EmbeddingIdentityResponse,
    IndexRequest,
    IndexResponse,
    SearchRequest,
    SearchResponse,
)
from opspilot_rag.pinecone import PineconeIndexValidationError, validate_pinecone_index
from opspilot_rag.service import IndexCompatibility, RagService
from opspilot_rag.settings import Settings, get_settings
from opspilot_rag.telemetry import instrument_fastapi
from opspilot_rag.vector_store import PineconeVectorStore, VectorStore

logger = logging.getLogger(__name__)

_CONTEXT_HEADERS = ("X-Correlation-Id", "X-Request-Id", "X-Tenant-Id", "traceparent")
_INDEXER = frozenset({"dotnet-worker"})
_SEARCHERS = frozenset({"dotnet-api", "agent-runtime"})
_IDENTITY_READERS = frozenset({"dotnet-worker", "dotnet-api"})


def _is_internal_path(path: str) -> bool:
    return path in ("/internal", "/v1") or path.startswith(("/internal/", "/v1/"))


def _requires_context(path: str) -> bool:
    return path.startswith(("/internal/v1/", "/v1/"))


def create_app(
    settings_provider: Callable[[], Settings] = get_settings,
    pinecone_client_factory: Callable[[], httpx.AsyncClient] | None = None,
    *,
    embedder_factory: Callable[[Settings], Embedder] | None = None,
    vector_store_factory: Callable[[Settings], VectorStore] | None = None,
    index_validator: Callable[[Settings], Awaitable[Any]] | None = None,
) -> FastAPI:
    services: dict[int, tuple[Settings, RagService]] = {}

    def pinecone_client(configuration: Settings) -> httpx.AsyncClient:
        if pinecone_client_factory is not None:
            return pinecone_client_factory()
        return httpx.AsyncClient(timeout=configuration.pinecone_timeout_seconds)

    def rag_service() -> RagService:
        configuration = settings_provider()
        cached = services.get(id(configuration))
        if cached is not None and cached[0] is configuration:
            return cached[1]

        async def validate() -> Any:
            if index_validator is not None:
                return await index_validator(configuration)
            async with pinecone_client(configuration) as client:
                return await validate_pinecone_index(configuration, client)

        compatibility = IndexCompatibility(validate, configuration.index_validation_cache_seconds)
        embedder = (
            embedder_factory(configuration) if embedder_factory else ProviderEmbedder(configuration)
        )
        if vector_store_factory is not None:
            store = vector_store_factory(configuration)
        else:
            api_key = configuration.pinecone_api_key.get_secret_value() if configuration.pinecone_api_key else ""
            store = PineconeVectorStore(api_key, compatibility.host, lambda: pinecone_client(configuration))
        service = RagService(configuration, embedder, store, compatibility)
        services.clear()  # keep only the service for the current settings object
        services[id(configuration)] = (configuration, service)
        return service

    @asynccontextmanager
    async def lifespan(_: FastAPI) -> AsyncIterator[None]:
        # Compare the index with the identity at startup; readiness and every
        # index/search call re-check and refuse on a mismatch.
        try:
            configuration = settings_provider()
            if configuration.pinecone_api_key and configuration.pinecone_index_name:
                compatible, detail = await rag_service().compatibility.status()
                if compatible:
                    logger.info("Pinecone index matches the active embedding identity.")
                else:
                    logger.warning("Pinecone index is not usable: %s", detail)
        except Exception:  # startup must not fail because a dependency is down
            logger.exception("Startup index compatibility check failed.")
        yield

    app = FastAPI(title="OpsPilot RAG API", version="1.0.0", lifespan=lifespan)
    instrument_fastapi(app)

    @app.middleware("http")
    async def authenticate_internal_service(request: Request, call_next):
        path = request.url.path
        if _is_internal_path(path):
            configuration = settings_provider()
            caller = request.headers.get("x-service-name", "")
            if not _is_valid_service_token(
                configuration.caller_tokens().get(caller),
                request.headers.get("authorization"),
            ):
                return JSONResponse(
                    status_code=401,
                    content={"detail": "Internal service authentication required."},
                    headers={"WWW-Authenticate": "Bearer"},
                )
            request.state.caller = caller
            if _requires_context(path):
                missing = [name for name in _CONTEXT_HEADERS if not request.headers.get(name)]
                if request.method not in ("GET", "HEAD", "OPTIONS") and not request.headers.get(
                    "Idempotency-Key"
                ):
                    missing.append("Idempotency-Key")
                if missing:
                    return JSONResponse(
                        status_code=400,
                        content={"detail": "Missing internal request context.", "missing_headers": missing},
                    )
        return await call_next(request)

    @app.exception_handler(RagServiceError)
    async def handle_service_error(_: Request, error: RagServiceError) -> JSONResponse:
        return JSONResponse(status_code=error.status_code, content=error.to_body())

    @app.exception_handler(RequestValidationError)
    async def handle_validation_error(request: Request, error: RequestValidationError) -> JSONResponse:
        fields = [".".join(str(part) for part in item.get("loc", ())) for item in error.errors()]
        message = "Invalid request: " + ", ".join(fields) if fields else "Invalid request."
        return JSONResponse(
            status_code=400,
            content=RagServiceError(400, "validation_error", message).to_body(),
        )

    def allowed(callers: frozenset[str]) -> Callable[[Request], str]:
        def check(request: Request) -> str:
            caller = getattr(request.state, "caller", "")
            if caller not in callers:
                raise RagServiceError(403, "caller_not_allowed", "This caller may not use this route.")
            return caller

        return check

    @app.post("/v1/index", response_model=IndexResponse, dependencies=[Depends(allowed(_INDEXER))])
    async def index_document(body: IndexRequest, request: Request) -> IndexResponse:
        return await rag_service().index(request.headers["X-Tenant-Id"], body)

    @app.post("/v1/search", response_model=SearchResponse, dependencies=[Depends(allowed(_SEARCHERS))])
    async def search(body: SearchRequest, request: Request) -> SearchResponse:
        return await rag_service().search(request.headers["X-Tenant-Id"], body)

    @app.post(
        "/v1/vectors/delete",
        response_model=DeleteVectorsResponse,
        dependencies=[Depends(allowed(_INDEXER))],
    )
    async def delete_vectors(body: DeleteVectorsRequest, request: Request) -> DeleteVectorsResponse:
        return await rag_service().delete(request.headers["X-Tenant-Id"], body.vector_ids)

    @app.get(
        "/v1/embedding-identity",
        response_model=EmbeddingIdentityResponse,
        dependencies=[Depends(allowed(_IDENTITY_READERS))],
    )
    async def embedding_identity() -> EmbeddingIdentityResponse:
        configuration = settings_provider()
        compatible, detail = await rag_service().compatibility.status()
        if configuration.active_embedding_identity != configuration.pinecone_index_embedding_identity:
            compatible, detail = False, "The active embedding identity differs from the index identity."
        return EmbeddingIdentityResponse(
            embedding_identity=configuration.active_embedding_identity or "",
            provider=configuration.embedding_provider,
            model=configuration.active_embedding_model or "",
            dimension=configuration.embedding_dimension or 0,
            config_version=configuration.embedding_config_version,
            index_name=configuration.pinecone_index_name or "",
            index_compatible=compatible,
            detail=detail,
        )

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
            "DOTNET_API_TO_RAG_TOKEN": configuration.dotnet_api_to_rag_token,
        }
        missing = [name for name, value in required.items() if not _is_configured(value)]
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
        try:
            async with pinecone_client(configuration) as client:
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
    if expected is None or not expected.get_secret_value() or authorization is None:
        return False
    scheme, separator, supplied = authorization.partition(" ")
    if scheme.lower() != "bearer" or not separator or not supplied:
        return False
    return hmac.compare_digest(expected.get_secret_value(), supplied)


app = create_app()
