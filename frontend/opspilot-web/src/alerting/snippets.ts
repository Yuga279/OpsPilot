import type { AlertIntegration } from '../api/types'

export function alertmanagerSnippet(url: string, key: string): string {
  return `receivers:
  - name: opspilot
    webhook_configs:
      - url: ${url}
        send_resolved: true
        http_config:
          authorization:
            type: Bearer
            credentials: ${key}`
}

export function grafanaSnippet(url: string, key: string): string {
  return `Contact point type: Webhook
URL: ${url}
HTTP method: POST
Authorization header scheme: Bearer
Credentials: ${key}`
}

export function genericSnippet(url: string, key: string): string {
  const payload = JSON.stringify({
    alerts: [{
      key: 'disk-full-web-1',
      status: 'firing',
      title: 'Disk almost full on web-1',
      severity: 'high',
      environment: 'production',
      service: 'payment-api',
    }],
  })
  return `curl -X POST '${url}' \\
  -H 'Authorization: Bearer ${key}' \\
  -H 'Content-Type: application/json' \\
  -d '${payload}'`
}

export function snippetsFor(integration: AlertIntegration, baseUrl: string, key: string): { title: string; text: string }[] {
  const url = `${baseUrl}${integration.ingestPath}`
  return integration.format === 'Alertmanager'
    ? [{ title: 'Alertmanager', text: alertmanagerSnippet(url, key) }, { title: 'Grafana', text: grafanaSnippet(url, key) }]
    : [{ title: 'Generic webhook (curl)', text: genericSnippet(url, key) }]
}
