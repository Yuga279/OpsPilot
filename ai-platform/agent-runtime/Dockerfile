FROM python:3.12-slim-bookworm

COPY --from=ghcr.io/astral-sh/uv:0.13.13 /uv /uvx /bin/
WORKDIR /app
ENV UV_COMPILE_BYTECODE=1
ENV UV_LINK_MODE=copy
ENV UV_NO_DEV=1

COPY pyproject.toml uv.lock ./
COPY rag-service/pyproject.toml rag-service/
COPY agent-runtime/pyproject.toml agent-runtime/
RUN uv sync --locked --no-install-workspace --package opspilot-agent-runtime

COPY agent-runtime/ agent-runtime/
RUN uv sync --locked --package opspilot-agent-runtime

RUN useradd --create-home --uid 10001 appuser && chown -R appuser:appuser /app
USER appuser
WORKDIR /app/agent-runtime
EXPOSE 8002
ENTRYPOINT ["sh", "-c", "exec /app/.venv/bin/uvicorn opspilot_agent.main:app --host 0.0.0.0 --port ${PORT:-8002} --timeout-graceful-shutdown 30"]
