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
- `docker-compose.monitoring.yml`: Prometheus and Grafana in Docker
  ([ADR 0033](../docs/adr/0033-docker-monitoring-stack.md)).

## Monitoring

Start Prometheus and Grafana in Docker from the repository root:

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

Without Docker, `scripts/Start-Monitoring.ps1` starts the Windows binaries
instead (`-CheckOnly` verifies the binaries and configuration).

Metric names and labels are defined in
[`docs/operations/metrics.md`](../docs/operations/metrics.md). Production
monitoring is a hosting decision and is not configured here.
