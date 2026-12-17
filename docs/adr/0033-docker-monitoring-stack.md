# ADR 0033: Run the local monitoring stack in Docker

- Status: accepted (the owner chose Docker for Prometheus and Grafana on 2026-12-17)
- Date: 2026-12-17
- Plan: [Phase 6 — Reliability and evaluation](../plans/phase-6-reliability-evaluation.md)
- Supersedes: the "Windows binaries, started by a script" part of
  [ADR 0029](./0029-local-observability-stack.md). The rest of ADR 0029
  stands: configuration in `infrastructure/`, file-provisioned data source and
  dashboard, every backend's `/metrics` scraped, and no simulated-system
  numbers exported as OpsPilot metrics.

## Context

ADR 0029 chose Prometheus and Grafana as Windows binaries because local
development was Docker-free. The binaries were never installed, so the
committed dashboard had not been seen with live metrics. Docker Desktop is now
available on the development machine.

## Options considered

- **Keep the Windows binaries.** Two installs per developer; still not done.
- **Docker for the whole local stack.** Changes how all five apps are run and
  debugged; not needed for monitoring.
- **Docker for Prometheus and Grafana only (chosen).** One compose file; the
  five apps keep running on the host as before.

## Decision

- `infrastructure/docker-compose.monitoring.yml` runs Prometheus
  (`prom/prometheus:v3.17.0`) and Grafana (`grafana/grafana:13.4.0`) on ports
  9090 and 3000, with named volumes for their data.
- Containers cannot reach the host through `localhost`, so the compose file
  uses Docker copies of two files: `prometheus/prometheus.docker.yml` (same
  jobs, targets on `host.docker.internal`) and
  `grafana/provisioning/datasources-docker/prometheus.yml` (Prometheus by
  container name, same `opspilot-prometheus` uid). Keep each in step with its
  original.
- The committed dashboard and dashboard provider are mounted unchanged.
- `scripts/Start-Monitoring.ps1` stays as the alternative for a machine
  without Docker.
- The five applications remain Docker-free.

## Consequences

- Monitoring needs Docker Desktop; nothing else is installed.
- Two scrape configurations and two data-source files exist. A target change
  must be made in both.
- Grafana requires a sign-in (`admin` / `admin` on a fresh volume, or
  `GRAFANA_ADMIN_USER` / `GRAFANA_ADMIN_PASSWORD`); the binary script's
  anonymous Viewer access is not enabled.

## Validation

Verified 2026-12-17 on Docker Desktop (engine 29.10.2). The compose stack ran
against the end-to-end stack (`scripts/Start-E2EStack.ps1`, test model,
disposable PostgreSQL 17 database), with the scrape targets pointed at the
end-to-end ports. All four targets were `up`, including the RAG API and Agent
Runtime, which listen on `127.0.0.1` only. Grafana's data source health check
reported "Successfully queried the Prometheus API" and the `opspilot-overview`
dashboard was provisioned into the OpsPilot folder. After the Playwright demo
flow passed, 22 of the dashboard's 28 queries returned series through
Prometheus. The six empty ones have no events to show: the two 5xx queries (no
server errors), LLM tokens (the test model reports no usage), fallback use (no
fallback) and the two provider-error queries (no errors).
