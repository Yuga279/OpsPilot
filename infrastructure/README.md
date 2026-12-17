# Infrastructure assets

- `sql/`: the ordered schema scripts applied by `backend/OpsPilot.Migrations`.
- `prometheus/prometheus.yml`: local scrape configuration for every backend
  `/metrics` endpoint ([ADR 0029](../docs/adr/0029-local-observability-stack.md)).
  `prometheus/prometheus.docker.yml` is the same for Docker, with targets on
  `host.docker.internal`; keep the two in step.
- `grafana/provisioning/`: the Prometheus data source and the dashboard
  provider, loaded by Grafana at start. `datasources-docker/` is the data
  source for Docker (Prometheus by container name).
- `grafana/dashboards/opspilot.json`: the OpsPilot dashboard.
- `docker-compose.monitoring.yml`: Prometheus, Grafana, Loki, Tempo and Alloy
  in Docker ([ADR 0033](../docs/adr/0033-docker-monitoring-stack.md),
  [ADR 0034](../docs/adr/0034-local-logs-and-traces.md)).
- `alloy/config.alloy`: receives OTLP from the services; logs to Loki, traces
  to Tempo.
- `loki/loki.docker.yml` and `tempo/tempo.docker.yml`: single-process log and
  trace storage, 7-day retention. `datasources-docker/` also provisions Loki
  and Tempo in Grafana.

## Monitoring

Start the monitoring stack in Docker from the repository root:

```powershell
docker compose -f infrastructure/docker-compose.monitoring.yml up -d
docker compose -f infrastructure/docker-compose.monitoring.yml down
```

- Prometheus: <http://localhost:9090/targets>
- Grafana: <http://localhost:3000>, dashboard **OpsPilot overview**. Sign in
  with `admin` / `admin` on first start (or set `GRAFANA_ADMIN_USER` and
  `GRAFANA_ADMIN_PASSWORD` before the first start); Grafana asks for a new
  password.

Prometheus scrapes the development ports from `config/ports.psd1`. Each backend
must run with metrics enabled (on by default in Development and test).

### Logs and traces

Each service sends its logs and traces to Alloy when its `.env` sets:

```
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317
```

Set it in all four `.env` files (API, worker, RAG API, Agent Runtime) and
restart the services. Without it, logs go to the console only.

- Logs: Grafana **Explore**, data source **Loki**, for example
  `{service_name="opspilot-worker"}` or `{service_name=~"opspilot-.+"} |= "corr-..."`.
  The services are `opspilot-api`, `opspilot-worker`, `opspilot-rag-service`
  and `opspilot-agent-runtime`.
- Traces: Grafana **Explore**, data source **Tempo**. A log line's `trace_id`
  opens its trace, and a span opens its log lines.
- Alloy's pipeline health: <http://localhost:12345>.

Without Docker, `scripts/Start-Monitoring.ps1` starts the Windows binaries
instead (`-CheckOnly` verifies the binaries and configuration). That route
has metrics only.

Metric names and labels are defined in
[`docs/operations/metrics.md`](../docs/operations/metrics.md). Production
monitoring is a hosting decision and is not configured here.
