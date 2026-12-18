import * as React from 'react'
import { api } from '../api/client'
import type { DashboardActivity, DashboardSummary, Me } from '../api/types'
import { formatDateTime, formatDuration, formatRelative, humanize } from '../format'
import { TrendChart } from './TrendChart'

const refreshIntervalMs = 60_000

function greeting(now = new Date()) {
  const hour = now.getHours()
  if (hour < 12) return 'Good morning'
  if (hour < 18) return 'Good afternoon'
  return 'Good evening'
}

function EmptyPanel({ icon, title, children }: { icon: string; title: string; children: string }) {
  return (
    <div className="panel-empty">
      <span className="empty-icon" aria-hidden="true">{icon}</span>
      <strong>{title}</strong>
      <p>{children}</p>
    </div>
  )
}

function describeActivity(item: DashboardActivity): string {
  switch (item.type) {
    case 'Created': return 'Incident created'
    case 'Reopened': return 'Reopened'
    case 'AlertFired': return item.toValue ? `Alert fired: ${item.toValue}` : 'Alert fired'
    case 'AlertResolved': return 'All alerts cleared'
    case 'Assigned': return 'Assignee changed'
    case 'StatusChanged': return item.toValue ? `Moved to ${humanize(item.toValue)}` : 'Status changed'
    case 'FieldChanged': return item.fieldName ? `${humanize(item.fieldName)} updated` : 'Details updated'
    default: return humanize(item.type)
  }
}

type Metric = { key: string; label: string; value: string | null; hint: string; tone?: 'alert' | 'warn' }

function metricsFor(summary: DashboardSummary | null): Metric[] {
  const mttr = summary?.meanTimeToResolveMinutes
  return [
    { key: 'open', label: 'Open incidents', value: summary ? String(summary.openIncidents) : null, hint: 'Not yet resolved' },
    { key: 'critical', label: 'Critical & high', value: summary ? String(summary.criticalOrHighOpen) : null, hint: 'Open, by severity', tone: summary?.criticalOrHighOpen ? 'alert' : undefined },
    { key: 'approvals', label: 'Awaiting approval', value: summary ? String(summary.awaitingApproval) : null, hint: 'Remediations on hold', tone: summary?.awaitingApproval ? 'warn' : undefined },
    {
      key: 'mttr',
      label: 'Mean time to resolve',
      value: summary && mttr !== null && mttr !== undefined ? formatDuration(mttr) : null,
      hint: summary?.resolvedLast7Days ? `Last 7 days · ${summary.resolvedLast7Days} resolved` : 'Last 7 days · none resolved',
    },
  ]
}

export function DashboardPage({ me }: { me: Me }) {
  const canRespond = me.role !== 'Viewer'
  const [summary, setSummary] = React.useState<DashboardSummary | null>(null)
  const [error, setError] = React.useState<string | null>(null)
  const [loading, setLoading] = React.useState(true)
  const [refreshToken, setRefreshToken] = React.useState(0)

  React.useEffect(() => {
    const controller = new AbortController()
    const utcOffsetMinutes = -new Date().getTimezoneOffset()
    api<DashboardSummary>(`/api/dashboard/summary?utcOffsetMinutes=${utcOffsetMinutes}`, { signal: controller.signal })
      .then(({ response, value }) => {
        if (!response.ok) throw new Error('Dashboard data could not be loaded.')
        setSummary(value)
        setError(null)
      })
      .catch((reason: unknown) => {
        if (controller.signal.aborted) return
        setError(reason instanceof Error && reason.message === 'Dashboard data could not be loaded.' ? reason.message : 'Unable to reach the OpsPilot API.')
      })
      .finally(() => {
        if (!controller.signal.aborted) setLoading(false)
      })
    return () => controller.abort()
  }, [refreshToken])

  React.useEffect(() => {
    const handle = window.setInterval(() => setRefreshToken(value => value + 1), refreshIntervalMs)
    return () => window.clearInterval(handle)
  }, [])

  function refresh() {
    setLoading(true)
    setRefreshToken(value => value + 1)
  }

  const metrics = metricsFor(summary)
  const hasTrend = Boolean(summary?.trend?.some(d => d.critical + d.high + d.medium + d.low > 0))

  return (
    <section className="content dashboard" aria-labelledby="dashboard-title">
      <div className="page-heading">
        <div>
          <p className="eyebrow">OPERATIONS OVERVIEW</p>
          <h1 id="dashboard-title">Dashboard</h1>
          <p className="page-description">{greeting()}, {me.displayName}. Here is the state of your operations at a glance.</p>
        </div>
        {canRespond && <a className="primary-link" href="#incidents/new"><span aria-hidden="true">＋</span> New incident</a>}
      </div>

      {error && <div className="inline-alert" role="alert"><span>{error}</span><button type="button" className="text-button" onClick={refresh}>Try again</button></div>}
      <div className="list-summary dashboard-status">
        <span aria-live="polite">
          {summary
            ? <>Updated <time dateTime={summary.generatedAtUtc} title={formatDateTime(summary.generatedAtUtc)}>{formatRelative(summary.generatedAtUtc)}</time> · refreshes every minute</>
            : loading ? 'Loading dashboard…' : 'No data available'}
        </span>
        <button type="button" className="text-button" disabled={loading} onClick={refresh}>{loading ? 'Refreshing…' : 'Refresh'}</button>
      </div>

      <ul className="metric-grid" aria-label="Key metrics" aria-busy={loading}>
        {metrics.map(metric => (
          <li key={metric.key} className={`metric-card${metric.tone ? ` metric-${metric.tone}` : ''}`}>
            <span className="metric-label">{metric.label}</span>
            {metric.value === null
              ? <strong className="metric-value metric-empty" aria-label={`${metric.label}: no data yet`}>—</strong>
              : <strong className="metric-value" aria-label={`${metric.label}: ${metric.value}`}>{metric.value}</strong>}
            <span className="metric-hint">{metric.hint}</span>
          </li>
        ))}
      </ul>

      <div className="dashboard-grid">
        <section className="detail-card dashboard-panel panel-wide" aria-labelledby="trend-title">
          <div className="panel-heading"><h2 id="trend-title">Incidents opened per day</h2><span>Last 30 days · by severity</span></div>
          {summary && hasTrend
            ? <TrendChart days={summary.trend} stale={loading} />
            : <EmptyPanel icon="↗" title={summary ? 'No incidents in the last 30 days' : 'No trend data yet'}>{summary ? 'Daily incident volume by severity will appear here once incidents are opened.' : 'Daily incident volume by severity will be charted here.'}</EmptyPanel>}
        </section>
        <section className="detail-card dashboard-panel" aria-labelledby="services-title">
          <div className="panel-heading"><h2 id="services-title">Service health</h2><span>Open incidents</span></div>
          {summary && summary.services.length > 0 ? (
            <ul className="service-list">
              {summary.services.map(service => (
                <li key={service.serviceId ?? 'unassigned'}>
                  <span className={`service-dot${service.criticalOrHighOpen ? ' service-dot-alert' : ''}`} aria-hidden="true" />
                  <span className="service-name">{service.serviceName ?? 'Unassigned service'}</span>
                  <span className="service-counts">
                    {service.criticalOrHighOpen > 0 && <span className="badge severity-critical">{service.criticalOrHighOpen} critical/high</span>}
                    <span><strong>{service.openIncidents}</strong> open</span>
                  </span>
                </li>
              ))}
            </ul>
          ) : (
            <EmptyPanel icon="◎" title={summary ? 'All services healthy' : 'No service signals yet'}>{summary ? 'No service has an open incident right now.' : 'Services with open incidents will be highlighted here.'}</EmptyPanel>
          )}
        </section>
        <section className="detail-card dashboard-panel panel-wide" aria-labelledby="activity-title">
          <div className="panel-heading"><h2 id="activity-title">Recent activity</h2>{summary && summary.recentActivity.length > 0 && <a className="panel-link" href="#incidents">View incidents</a>}</div>
          {summary && summary.recentActivity.length > 0 ? (
            <ol className="activity-list">
              {summary.recentActivity.map(item => (
                <li key={item.eventId}>
                  <a href={`#incidents/${item.incidentId}`}>
                    <span className="activity-main"><strong>{describeActivity(item)}</strong><span>{item.incidentNumber} · {item.incidentTitle}</span></span>
                    <time dateTime={item.occurredAtUtc} title={formatDateTime(item.occurredAtUtc)}>{formatRelative(item.occurredAtUtc)}</time>
                  </a>
                </li>
              ))}
            </ol>
          ) : (
            <EmptyPanel icon="◷" title="Nothing to show yet">Incident status changes and updates will appear here as they happen.</EmptyPanel>
          )}
        </section>
        <section className="detail-card dashboard-panel" aria-labelledby="actions-title">
          <div className="panel-heading"><h2 id="actions-title">Quick actions</h2></div>
          <ul className="quick-actions">
            {canRespond && <li><a href="#incidents/new"><span className="quick-icon" aria-hidden="true">＋</span><span><strong>Declare an incident</strong><small>Start a coordinated response</small></span></a></li>}
            <li><a href="#incidents"><span className="quick-icon" aria-hidden="true">≡</span><span><strong>Review incidents</strong><small>Triage and track open work</small></span></a></li>
            <li><a href="#search"><span className="quick-icon" aria-hidden="true">⌕</span><span><strong>Search runbooks</strong><small>Find operational guidance</small></span></a></li>
            {canRespond && <li><a href="#knowledge"><span className="quick-icon" aria-hidden="true">⇪</span><span><strong>Upload a runbook</strong><small>Grow the knowledge base</small></span></a></li>}
          </ul>
        </section>
      </div>
    </section>
  )
}
