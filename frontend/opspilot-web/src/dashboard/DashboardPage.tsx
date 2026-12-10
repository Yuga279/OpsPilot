import type { Me } from '../api/types'

const metrics = [
  { key: 'open', label: 'Open incidents', hint: 'Not yet resolved' },
  { key: 'critical', label: 'Critical & high', hint: 'Open, by severity' },
  { key: 'approvals', label: 'Awaiting approval', hint: 'Remediations on hold' },
  { key: 'mttr', label: 'Mean time to resolve', hint: 'Last 7 days' },
] as const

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

export function DashboardPage({ me }: { me: Me }) {
  const canRespond = me.role !== 'Viewer'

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

      <p className="inline-notice dashboard-notice">
        <strong>Dashboard insights are on the way.</strong> Metrics, trends, and activity will populate here as reporting is enabled for your workspace.
      </p>

      <ul className="metric-grid" aria-label="Key metrics">
        {metrics.map(metric => (
          <li key={metric.key} className="metric-card">
            <span className="metric-label">{metric.label}</span>
            <strong className="metric-value" aria-label={`${metric.label}: no data yet`}>—</strong>
            <span className="metric-hint">{metric.hint}</span>
          </li>
        ))}
      </ul>

      <div className="dashboard-grid">
        <section className="detail-card dashboard-panel panel-wide" aria-labelledby="trend-title">
          <div className="panel-heading"><h2 id="trend-title">Incident trend</h2><span>Last 30 days</span></div>
          <EmptyPanel icon="↗" title="No trend data yet">Incident volume by severity will be charted here once activity is recorded.</EmptyPanel>
        </section>
        <section className="detail-card dashboard-panel" aria-labelledby="services-title">
          <div className="panel-heading"><h2 id="services-title">Service health</h2></div>
          <EmptyPanel icon="◎" title="No service signals yet">Services with open incidents will be highlighted here.</EmptyPanel>
        </section>
        <section className="detail-card dashboard-panel panel-wide" aria-labelledby="activity-title">
          <div className="panel-heading"><h2 id="activity-title">Recent activity</h2></div>
          <EmptyPanel icon="◷" title="Nothing to show yet">Status changes, approvals, and new runbooks will appear as a live feed.</EmptyPanel>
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
