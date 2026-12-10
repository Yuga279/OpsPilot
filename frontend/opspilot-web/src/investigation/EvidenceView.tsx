import { describeTrend, evidenceAnchor } from './anchors'
import type { EvidenceResponse } from './types'

const kindOrder = ['Health', 'Latency', 'ErrorRate', 'DbPool', 'Deployments', 'Logs', 'KnowledgeReference']
const kindTitles: Record<string, string> = {
  Health: 'Health',
  Latency: 'Latency',
  ErrorRate: 'Error rate',
  DbPool: 'Database connection pool',
  Deployments: 'Deployments',
  Logs: 'Logs',
  KnowledgeReference: 'Knowledge references',
}

function asRecord(value: unknown): Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value) ? value as Record<string, unknown> : {}
}

function asRows(value: unknown): Record<string, unknown>[] {
  return Array.isArray(value) ? value.map(asRecord) : []
}

function str(value: unknown): string {
  if (value === null || value === undefined) return '—'
  return typeof value === 'object' ? JSON.stringify(value) : String(value)
}

function when(value: unknown): string {
  if (typeof value !== 'string') return str(value)
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? value : date.toLocaleString()
}

function seriesOf(result: Record<string, unknown>, key: string): number[] {
  return asRows(result.series)
    .map(point => point[key])
    .filter((v): v is number => typeof v === 'number' && Number.isFinite(v))
}

const seriesKey: Record<string, { key: string, label: string, unit: string }> = {
  Latency: { key: 'p95', label: 'p95 latency', unit: ' ms' },
  ErrorRate: { key: 'value', label: 'Error rate', unit: '%' },
  DbPool: { key: 'utilization_percent', label: 'Pool utilization', unit: '%' },
}

function Sparkline({ values, label, unit }: { values: number[], label: string, unit: string }) {
  if (values.length < 2) return <p className="investigation-muted">Not enough data points to draw a trend.</p>
  const width = 240
  const height = 56
  const pad = 4
  const min = Math.min(...values)
  const max = Math.max(...values)
  const span = max - min || 1
  const points = values.map((v, i) => {
    const x = pad + (i / (values.length - 1)) * (width - pad * 2)
    const y = height - pad - ((v - min) / span) * (height - pad * 2)
    return `${x.toFixed(1)},${y.toFixed(1)}`
  })
  const lastPoint = points[points.length - 1].split(',')
  return (
    <svg className="investigation-sparkline" viewBox={`0 0 ${width} ${height}`} role="img" aria-label={describeTrend(label, unit, values)} preserveAspectRatio="none">
      <polyline points={points.join(' ')} fill="none" stroke="currentColor" strokeWidth="2" strokeLinejoin="round" strokeLinecap="round" vectorEffect="non-scaling-stroke" />
      <circle cx={lastPoint[0]} cy={lastPoint[1]} r="3" fill="currentColor" />
    </svg>
  )
}

function EvidenceBody({ item }: { item: EvidenceResponse }) {
  const result = asRecord(item.result)
  const spec = seriesKey[item.kind]
  if (spec) {
    const values = seriesOf(result, spec.key)
    return (
      <div className="investigation-chart">
        <Sparkline values={values} label={spec.label} unit={spec.unit} />
        {values.length > 0 && (
          <p className="investigation-muted">
            First {Math.round(values[0])}{spec.unit} · latest {Math.round(values[values.length - 1])}{spec.unit} · peak {Math.round(Math.max(...values))}{spec.unit}
          </p>
        )}
      </div>
    )
  }
  if (item.kind === 'Deployments') {
    const rows = asRows(result.deployments)
    if (rows.length === 0) return <p className="investigation-muted">No deployments in the window.</p>
    return (
      <div className="investigation-table-scroll" tabIndex={0} role="region" aria-label="Deployments table">
        <table className="investigation-table">
          <thead><tr><th scope="col">Version</th><th scope="col">Deployed</th><th scope="col">By</th><th scope="col">Change</th></tr></thead>
          <tbody>
            {rows.map((row, i) => (
              <tr key={i}><td>{str(row.version)}</td><td>{when(row.deployed_at_utc)}</td><td>{str(row.deployed_by)}</td><td>{str(row.change_summary)}</td></tr>
            ))}
          </tbody>
        </table>
      </div>
    )
  }
  if (item.kind === 'Logs') {
    const rows = asRows(result.entries)
    if (rows.length === 0) return <p className="investigation-muted">No matching log entries.</p>
    return (
      <div className="investigation-table-scroll" tabIndex={0} role="region" aria-label="Logs table">
        <table className="investigation-table">
          <thead><tr><th scope="col">Time</th><th scope="col">Level</th><th scope="col">Message</th></tr></thead>
          <tbody>
            {rows.map((row, i) => (
              <tr key={i}><td>{when(row.t)}</td><td>{str(row.level)}</td><td className="investigation-wrap">{str(row.message)}</td></tr>
            ))}
          </tbody>
        </table>
      </div>
    )
  }
  if (item.kind === 'Health') {
    const checks = asRows(result.checks)
    return (
      <dl className="investigation-facts">
        <dt>Status</dt><dd>{str(result.status)}</dd>
        <dt>Version</dt><dd>{str(result.deployed_version)}</dd>
        <dt>Replicas</dt><dd>{str(result.ready_replicas)} / {str(result.replicas)} ready</dd>
        {checks.map((check, i) => <div key={i} className="investigation-fact-row"><dt>{str(check.name)}</dt><dd>{str(check.status)}</dd></div>)}
      </dl>
    )
  }
  return null
}

export function EvidenceView({ items, loading, error }: { items: EvidenceResponse[] | null, loading: boolean, error: string }) {
  if (loading && !items) return <p role="status" className="investigation-muted">Loading evidence…</p>
  if (error) return <p className="investigation-alert" role="alert">{error}</p>
  if (!items || items.length === 0) return <p className="investigation-muted">No evidence has been collected yet.</p>

  const groups = new Map<string, EvidenceResponse[]>()
  for (const item of items) groups.set(item.kind, [...(groups.get(item.kind) ?? []), item])
  const kinds = [...groups.keys()].sort((a, b) => {
    const ia = kindOrder.indexOf(a)
    const ib = kindOrder.indexOf(b)
    return (ia < 0 ? 99 : ia) - (ib < 0 ? 99 : ib)
  })

  return (
    <div className="investigation-evidence">
      {kinds.map(kind => (
        <section key={kind} className="investigation-group" aria-label={`${kindTitles[kind] ?? kind} evidence`}>
          <h4>{kindTitles[kind] ?? kind} <span className="investigation-count">{groups.get(kind)?.length}</span></h4>
          <div className="investigation-evidence-list">
            {groups.get(kind)?.map(item => (
              <article key={item.id} id={evidenceAnchor(item.id)} className="investigation-evidence-item" tabIndex={-1}>
                <header>
                  {item.service && <span className="investigation-badge">{item.service}</span>}
                  {item.query && <code>{item.query}</code>}
                  <time dateTime={item.capturedAtUtc}>{when(item.capturedAtUtc)}</time>
                </header>
                <p>{item.summary}</p>
                <EvidenceBody item={item} />
              </article>
            ))}
          </div>
        </section>
      ))}
    </div>
  )
}
