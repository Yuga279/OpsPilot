# ADR 0034: Store local logs and traces with Loki, Tempo and Alloy

- Status: accepted (the owner asked for Loki, Alloy and Tempo on 2026-12-17)
- Date: 2026-12-17
- Plan: [Phase 6 — Reliability and evaluation](../plans/phase-6-reliability-evaluation.md)
- Extends: [ADR 0033](./0033-docker-monitoring-stack.md) (the Docker
  monitoring stack) and [ADR 0029](./0029-local-observability-stack.md)
  (metrics stay with Prometheus scraping `/metrics`).

## Context

The Docker monitoring stack stored metrics only. Logs went to each service's
console and were lost when the terminal closed. Every service already created
OpenTelemetry spans and sent them over OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT`
was set, but nothing in the stack received them. A failed investigation could
not be followed across the API, worker, Agent Runtime and RAG API after the
fact.

## Options considered

- **Tail log files with a collector.** The applications write to the console,
  not files, and run on the host, so this needs file logging in all four
  services and host paths mounted into Docker.
- **Send logs and traces over OTLP to one collector (chosen).** The services
  already have the OTLP exporters and the endpoint setting. Logs keep their
  trace ID, so a log line links to its trace.
- **OpenTelemetry Collector instead of Alloy.** Equivalent here. Alloy is
  Grafana's distribution of it, has a component health UI, and was the
  owner's choice.

## Decision

- `infrastructure/docker-compose.monitoring.yml` adds three containers:
  - **Alloy** (`grafana/alloy:v1.23.0`): receives OTLP on host ports 4317
    (gRPC) and 4318 (HTTP), sends logs to Loki and traces to Tempo
    (`infrastructure/alloy/config.alloy`). UI on port 12345.
  - **Loki** (`grafana/loki:3.7.11`): one process, filesystem storage, logs
    through its native OTLP endpoint, 7-day retention
    (`infrastructure/loki/loki.docker.yml`). Port 3100.
  - **Tempo** (`grafana/tempo:3.1.2`): monolithic mode with no Kafka, local
    block storage, 7-day retention in the backend worker
    (`infrastructure/tempo/tempo.docker.yml`). Port 3200. Its OTLP port is
    not published, so only Alloy writes to it.
- Grafana gets two provisioned data sources: Loki (`opspilot-loki`) and
  Tempo (`opspilot-tempo`). A log line's `trace_id` opens the trace, and a
  span opens its service's log lines for that trace.
- One setting turns it on per service: `OTEL_EXPORTER_OTLP_ENDPOINT`, for
  example `http://localhost:4317`. Unset, nothing changes: logs go to the
  console only, and traces go to the console in Development.
  - .NET API and worker: `WithLogging(...AddOtlpExporter)` with the formatted
    message and scopes, added only when the endpoint is set. The console
    logger stays.
  - RAG API and Agent Runtime: a new `otel_exporter_otlp_endpoint` setting
    (read from the service's `.env`, which does not reach `os.environ`),
    falling back to the environment variable. `OtlpLogHandler` hands each
    record to an OpenTelemetry logger, next to the JSON stdout handler.
- Python log records sent over OTLP carry the same redacted text as the JSON
  lines. The traceback goes as redacted text (`exception.stacktrace`), never
  as the exception object, because the SDK would format that without
  redaction. Records from the `opentelemetry` loggers are dropped, so a
  failing exporter cannot feed back into itself.
- The Python OpenTelemetry floor is 1.46: that release moved the logs API to
  `opentelemetry.logs` and removed the SDK's `LoggingHandler`.
- Metrics are unchanged: Prometheus still scrapes `/metrics`. Alloy does not
  receive metrics.

## Consequences

- Logs and traces survive restarts in named volumes (`opspilot-loki-data`,
  `opspilot-tempo-data`) for 7 days.
- Logs in Loki carry what the console logs carry, including tenant and
  correlation IDs in scopes and messages. They stay on the developer's
  machine; the threat model's note on telemetry carrying tenant data applies.
- The stack is five containers. `scripts/Start-Monitoring.ps1` (no Docker)
  still covers metrics only.
- Production log and trace storage is still a hosting decision (production
  deployment plan, "logs, traces, and health status" item).

## Validation

Verified 2026-12-17 on Docker Desktop (engine 29.10.2):

- All five containers running. Loki and Tempo report `ready`. Alloy reports
  its receiver, batch processor and both exporters healthy. Grafana
  provisioned the Loki and Tempo data sources.
- Agent Runtime telemetry setup, run with the endpoint set: one span reached
  Tempo under `opspilot-agent-runtime`, and three log lines reached Loki with
  the same `trace_id`, `severity_text`, `logger` and `exception_type`. A test
  secret in the message and in the traceback arrived as `[REDACTED]`.
- .NET worker, run for 25 seconds with the endpoint set and an unreachable
  database: its startup, warning and error lines reached Loki under
  `opspilot-worker`, with the logger category and exception type. 18 of 19
  console lines arrived; the last batch was lost because the process was
  killed rather than stopped.
- Tests: `test_log_records_reach_the_otlp_logger_redacted_and_linked_to_the_trace`
  in both Python services; Agent Runtime 104 passed (3 skipped), RAG API 117
  passed (2 skipped); .NET API and worker build with no warnings; the .NET
  observability tests pass (3 of 3).
