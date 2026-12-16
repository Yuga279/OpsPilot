# Infrastructure assets

- `sql/`: the ordered schema scripts applied by `backend/OpsPilot.Migrations`.
- `prometheus/prometheus.yml`: local scrape configuration for every backend
  `/metrics` endpoint ([ADR 0029](../docs/adr/0029-local-observability-stack.md)).
- `grafana/provisioning/`: the Prometheus data source and the dashboard
  provider, loaded by Grafana at start.
- `grafana/dashboards/opspilot.json`: the OpsPilot dashboard.

Start both with `scripts/Start-Monitoring.ps1` (`-CheckOnly` verifies the
binaries and configuration). Metric names and labels are defined in
[`docs/operations/metrics.md`](../docs/operations/metrics.md). Production
monitoring is a hosting decision and is not configured here.
