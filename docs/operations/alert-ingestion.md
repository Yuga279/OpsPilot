# Connecting alerts to OpsPilot

Prometheus Alertmanager and Grafana decide when something is wrong. OpsPilot
receives their notifications and opens incidents
([ADR 0035](../adr/0035-alert-ingestion.md)). The full contract is in
[alert-ingestion-v1.md](../api-contracts/alert-ingestion-v1.md).

## 1. Create an integration

Sign in as an Admin, open **Alert integrations**, and choose **New integration**:

- **Format:** *Alertmanager* for Prometheus Alertmanager and Grafana, *Generic*
  for anything that can send a JSON webhook.
- **Default severity and environment:** used when an alert has no recognised
  `severity` or `environment` label.
- **Service label:** the label whose value names the OpsPilot service (default
  `service`). Values are matched against service keys, ignoring case.

The key is shown once. Put it in the sender's secret store; OpsPilot keeps only
its hash.

## 2. Configure the sender

**Prometheus Alertmanager** (`alertmanager.yml`):

```yaml
receivers:
  - name: opspilot
    webhook_configs:
      - url: https://<api-host>/ingest/v1/alerts/alertmanager
        send_resolved: true
        http_config:
          authorization:
            type: Bearer
            credentials_file: /etc/alertmanager/opspilot-key   # or credentials: <key>
route:
  receiver: opspilot
  group_by: [alertname, service]
```

**Grafana alerting:** add a contact point of type *Webhook* with URL
`https://<api-host>/ingest/v1/alerts/alertmanager`, method POST, authorization
scheme `Bearer` and the key as credentials. Keep *Disable resolved message* off,
so OpsPilot learns when alerts clear.

**Anything else:** send the generic format to `/ingest/v1/alerts/generic`:

```bash
curl -X POST https://<api-host>/ingest/v1/alerts/generic \
  -H "Authorization: Bearer $OPSPILOT_ALERT_KEY" -H "Content-Type: application/json" \
  -d '{"alerts":[{"key":"disk-full-web-1","status":"firing","title":"Disk almost full on web-1","severity":"high","environment":"production","service":"payment-api"}]}'
```

Send the same `key` with `"status":"resolved"` when the problem clears.

## 3. Label conventions

| Label | Values OpsPilot understands | Sets |
|---|---|---|
| `severity` | critical; high, error; warning, warn, medium; info, information, low | Incident severity (most severe firing alert wins) |
| `environment` or `env` | prod, production; staging, stage; dev, development | Incident environment |
| the service label (default `service`) | a service key, for example `payment-api` | Incident service |
| `alertname` and the `summary` annotation | any text | Incident title |
| the `description` annotation | any text | First lines of the incident description |

The sender's grouping decides how many incidents open: one per alert group
while that group's incident is open. Group by alert name and service to get
one incident per problem per service.

## 4. What to expect

- A firing group opens one incident with source **Alert** and status **New**.
  Nothing starts an investigation automatically.
- Repeated notifications attach to the same incident. New alerts in the group
  add an "Alert fired" entry to the history.
- When every alert has cleared, the history says "All alerts cleared" and the
  incident page shows it. **The incident stays open** until someone resolves it,
  so a resolved incident always says whether a person closed it or recovery was
  verified.
- If the group fires again after its incident was resolved, a new incident opens
  and names the previous one.

## 5. Rotate or revoke a key

**Rotate** issues a new key and stops the old one at once: update the sender
first if you cannot afford a gap, or accept a few refused notifications.
**Revoke** stops the integration for good; its incidents are kept. Rotating and
revoking are audited.

## 6. Troubleshooting

| Sender sees | Cause |
|---|---|
| 401 | Wrong, rotated, inactive or revoked key, or the key is not sent as `Authorization: Bearer`. |
| 400 "Wrong route for this key" | An Alertmanager-format key sent to `/generic`, or the reverse. |
| 400 "Invalid alert payload" | Not JSON, no `alerts`, more than 200 alerts, or a generic alert without `key`/`title`. |
| 413 | Body over 1 MiB: lower `max_alerts` in Alertmanager or split the batch. |
| 429 | More than 60 requests a minute from one integration (`AlertIngestion__PermitsPerMinute`). |
| Incident has no service | The service label is missing or its value is not a service key; the description names the value. |

`opspilot_alert_notifications_total` and `opspilot_alert_incidents_created_total`
on the API's `/metrics` count notifications by outcome and incidents opened
([metrics.md](./metrics.md)).

## 7. Try it locally

With the API running on `http://localhost:5270` and the Docker monitoring stack
([ADR 0033](../adr/0033-docker-monitoring-stack.md)):

```powershell
./scripts/New-LocalAlertIntegration.ps1        # writes OPSPILOT_ALERT_KEY to infrastructure/.env
docker compose -f infrastructure/docker-compose.monitoring.yml up -d grafana
```

Grafana now has the rule **OpsPilotRagDown** in the *OpsPilot* folder. Stop the
RAG service: within about two minutes (1 minute pending, 30 seconds group wait)
an incident "The OpsPilot RAG service is down" opens. Start the RAG service again
and the incident records that the alert cleared. The provisioning replaces
Grafana's notification policy tree, which is fine for this local stack only.
