# ADR 0029: Local observability stack

- Status: accepted
- Date: 2026-12-10
- Plan: [Phase 6 — Reliability and evaluation](../plans/phase-6-reliability-evaluation.md)

## Context

The prompt requires Prometheus metrics and a Grafana dashboard for OpsPilot
itself, on a Windows host without Docker. Phase 1.2 already provides
OpenTelemetry, structured logs, and a `/metrics` endpoint on each backend
service.

## Options considered

- **Containers for Prometheus and Grafana.** Conflicts with the Docker-free
  local workflow.
- **A hosted monitoring service.** Adds accounts and cost before hosting is
  decided.
- **Windows binaries configured from files in the repository (chosen).**

## Decision

- Run Prometheus and Grafana as Windows binaries, started by a script.
- Keep their configuration in `infrastructure/prometheus/` and
  `infrastructure/grafana/`. Grafana's data source and dashboards are
  provisioned from files.
- Prometheus scrapes every backend service's `/metrics` endpoint.
- Commit the OpsPilot dashboard as JSON.
- Simulated system numbers are never exported as OpsPilot metrics, so
  monitoring of OpsPilot stays separate from the system it investigates.

## Consequences

- Developers install two more binaries for Phase 6 work; the start script
  checks for them.
- Production monitoring remains a hosting decision.

## Validation

Partly validated 2026-12-15. The configuration is committed
(`infrastructure/prometheus/prometheus.yml`, Grafana provisioning, and the
`opspilot-overview` dashboard), every backend exposes `/metrics` to the
contract in [metrics.md](../operations/metrics.md)
(`Observability/MetricsEndpointTests` and the Python metrics tests), and
`scripts/Start-Monitoring.ps1 -CheckOnly` correctly reports the missing binaries. Prometheus and Grafana are not
installed on the development machine, so the dashboard has **not** yet been
seen with live metrics. This ADR is verified when it has.
