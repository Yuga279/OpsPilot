import hmac
import logging
from collections.abc import AsyncIterator, Callable
from contextlib import asynccontextmanager
from datetime import UTC, datetime
from typing import Annotated, Any

import httpx
from fastapi import Depends, FastAPI, HTTPException, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse, Response
from prometheus_client import CONTENT_TYPE_LATEST, generate_latest
from pydantic import SecretStr

from opspilot_agent.investigation.clients import RequestContext
from opspilot_agent.investigation.models import InvestigationAccepted, InvestigationRequest
from opspilot_agent.investigation.runner import InvestigationRunner, TenantMismatch
from opspilot_agent.metrics import AgentMetrics
from opspilot_agent.model_provider import attach_observer, create_chat_model
from opspilot_agent.observability import (
    configure_logging,
    install_http_middleware,
    secret_values,
)
from opspilot_agent.reports.models import ReportRequest, ReportResponse
from opspilot_agent.reports.service import ReportError, ReportNarrator
from opspilot_agent.settings import Settings, get_settings
from opspilot_agent.telemetry import instrument_fastapi

logger = logging.getLogger(__name__)

_ORCHESTRATOR = frozenset({"dotnet-worker"})
_CONTEXT_HEADERS = ("X-Correlation-Id", "X-Request-Id", "X-Tenant-Id", "traceparent")


def _is_internal_path(path: str) -> bool:
    return path in ("/internal", "/v1") or path.startswith(("/internal/", "/v1/"))


def create_app(
    settings_provider: Callable[[], Settings] = get_settings,
    *,
    model_factory: Callable[[Settings], Any] = create_chat_model,
    outbound_transport: httpx.AsyncBaseTransport | None = None,
    clock: Callable[[], datetime] = lambda: datetime.now(UTC),
    retry_delays: dict[str, tuple[float, ...]] | None = None,
) -> FastAPI:
    initial_settings = settings_provider()
    configure_logging(secret_values(initial_settings))
    metrics = AgentMetrics()
    runner = InvestigationRunner(
        settings_provider,
        model_factory=model_factory,
        transport=outbound_transport,
        clock=clock,
        retry_delays=retry_delays,
        metrics=metrics,
    )

    @asynccontextmanager
    async def lifespan(_: FastAPI) -> AsyncIterator[None]:
        try:
            await runner.open()
        except Exception:  # a broken checkpoint path must not stop liveness; start() retries
            logger.exception("Could not open the checkpoint database at startup.")
        try:
            yield
        finally:
            await runner.close()

    app = FastAPI(title="OpsPilot Agent Runtime", version="0.1.0", lifespan=lifespan)
    app.state.runner = runner
    app.state.metrics = metrics
    instrument_fastapi(app, initial_settings.environment, initial_settings.otel_exporter_otlp_endpoint)

    @app.middleware("http")
    async def authenticate_internal_service(request: Request, call_next):
        if _is_internal_path(request.url.path):
            configuration = settings_provider()
            caller = request.headers.get("x-service-name", "")
            expected = (
                configuration.dotnet_worker_to_agent_token
                if caller == "dotnet-worker"
                else None
            )
            if not _is_valid_service_token(
                expected,
                request.headers.get("authorization"),
            ):
                return JSONResponse(
                    status_code=401,
                    content={"detail": "Internal service authentication required."},
                    headers={"WWW-Authenticate": "Bearer"},
                )
            request.state.caller = caller
            if request.url.path.startswith(("/internal/v1/", "/v1/")):
                missing = [name for name in _CONTEXT_HEADERS if not request.headers.get(name)]
                if request.method not in ("GET", "HEAD", "OPTIONS") and not request.headers.get("Idempotency-Key"):
                    missing.append("Idempotency-Key")
                if missing:
                    return JSONResponse(
                        status_code=400,
                        content={"detail": "Missing internal request context.", "missing_headers": missing},
                    )
        return await call_next(request)

    def _custom_model(configuration: Settings) -> bool:
        return model_factory is not create_chat_model or configuration.model_provider == "fake"

    @app.exception_handler(RequestValidationError)
    async def handle_validation_error(_: Request, error: RequestValidationError) -> JSONResponse:
        fields = [".".join(str(part) for part in item.get("loc", ()) if part != "body") for item in error.errors()]
        return JSONResponse(
            status_code=400,
            content={"detail": "Invalid request.", "invalid_fields": fields},
        )

    def allowed(callers: frozenset[str]) -> Callable[[Request], str]:
        def check(request: Request) -> str:
            caller = getattr(request.state, "caller", "")
            if caller not in callers:
                raise HTTPException(status_code=403, detail="This caller may not use this route.")
            return caller

        return check

    @app.post(
        "/v1/investigations",
        status_code=202,
        response_model=InvestigationAccepted,
        dependencies=[Depends(allowed(_ORCHESTRATOR))],
    )
    async def start_investigation(body: InvestigationRequest, request: Request) -> InvestigationAccepted:
        configuration = settings_provider()
        missing = _missing_run_configuration(configuration, custom_model=_custom_model(configuration))
        if missing:
            raise HTTPException(
                status_code=503,
                detail={"status": "not_ready", "missing_configuration": missing},
            )
        context = RequestContext(
            tenant_id=request.headers["X-Tenant-Id"],
            correlation_id=request.headers["X-Correlation-Id"],
            traceparent=request.headers["traceparent"],
        )
        try:
            state = await runner.start(body, context)
        except TenantMismatch:
            raise HTTPException(status_code=409, detail="The task belongs to a different tenant.") from None
        except ValueError as error:  # model configuration problems
            logger.error("Investigation could not start: %s", type(error).__name__)
            raise HTTPException(status_code=503, detail="The model provider is not configured.") from None
        return InvestigationAccepted(task_id=str(body.task_id), state=state)  # type: ignore[arg-type]

    report_model: list[Any] = []  # the model is built on first use and then shared

    @app.post(
        "/v1/reports",
        response_model=ReportResponse,
        dependencies=[Depends(allowed(_ORCHESTRATOR))],
    )
    async def write_report(body: ReportRequest) -> ReportResponse:
        configuration = settings_provider()
        missing = _missing_run_configuration(configuration, custom_model=_custom_model(configuration))
        if missing:
            raise HTTPException(
                status_code=503,
                detail={"status": "not_ready", "missing_configuration": missing},
            )
        if not report_model:
            try:
                report_model.append(model_factory(configuration))
                attach_observer(report_model[0], metrics)
            except ValueError as error:  # model configuration problems
                logger.error("Report model could not be created: %s", type(error).__name__)
                raise HTTPException(status_code=503, detail="The model provider is not configured.") from None
        try:
            return await ReportNarrator(report_model[0]).narrate(body)
        except ReportError as error:
            raise HTTPException(
                status_code=502, detail={"code": error.code, "message": error.message}
            ) from None

    @app.post("/internal/v1/diagnostics/ping")
    def diagnostic_ping(request: Request) -> dict[str, str]:
        return {
            "correlation_id": request.headers["X-Correlation-Id"],
            "request_id": request.headers["X-Request-Id"],
            "tenant_id": request.headers["X-Tenant-Id"],
            "traceparent": request.headers["traceparent"],
            "idempotency_key": request.headers["Idempotency-Key"],
        }

    @app.get("/metrics", include_in_schema=False)
    def prometheus_metrics() -> Response:
        # Anonymous by design (docs/operations/metrics.md); never expose it to the public internet.
        if not settings_provider().metrics_active:
            raise HTTPException(status_code=404, detail="Not found.")
        return Response(generate_latest(metrics.registry), media_type=CONTENT_TYPE_LATEST)

    @app.get("/health/live")
    def live() -> dict[str, str]:
        return {"status": "live"}

    @app.get("/health/ready")
    def ready(
        configuration: Annotated[Settings, Depends(settings_provider)],
    ) -> dict[str, str]:
        fake = configuration.model_provider == "fake"
        required: dict[str, Any] = {
            "AGENT_RUNTIME_TO_RAG_TOKEN": configuration.agent_runtime_to_rag_token,
            "DOTNET_WORKER_TO_AGENT_TOKEN": configuration.dotnet_worker_to_agent_token,
            "AGENT_RUNTIME_TO_API_TOKEN": configuration.agent_runtime_to_api_token,
        }
        if not fake:
            required.update(
                {
                    "OPENROUTER_API_KEY": configuration.openrouter_api_key,
                    "OPENROUTER_MODEL": configuration.openrouter_model,
                }
            )
        if configuration.gemini_fallback_enabled and not fake:
            required.update(
                {
                    "GEMINI_API_KEY": configuration.gemini_api_key,
                    "GEMINI_MODEL": configuration.gemini_model,
                }
            )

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
            "primary_provider": "fake" if fake else "openrouter",
            "fallback_provider": (
                "gemini" if configuration.gemini_fallback_enabled and not fake else "disabled"
            ),
            "external_connectivity": "not_checked",
        }

    install_http_middleware(app, metrics.http)  # last, so it is the outermost middleware
    return app


def _missing_run_configuration(configuration: Settings, *, custom_model: bool) -> list[str]:
    required: dict[str, Any] = {
        "AGENT_RUNTIME_TO_API_TOKEN": configuration.agent_runtime_to_api_token,
        "AGENT_RUNTIME_TO_RAG_TOKEN": configuration.agent_runtime_to_rag_token,
    }
    if not custom_model:
        required.update(
            {
                "OPENROUTER_API_KEY": configuration.openrouter_api_key,
                "OPENROUTER_MODEL": configuration.openrouter_model,
            }
        )
        if configuration.gemini_fallback_enabled:
            required.update(
                {"GEMINI_API_KEY": configuration.gemini_api_key, "GEMINI_MODEL": configuration.gemini_model}
            )
    return [name for name, value in required.items() if not _is_configured(value)]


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
