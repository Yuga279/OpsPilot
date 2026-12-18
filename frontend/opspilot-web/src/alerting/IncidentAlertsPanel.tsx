import * as React from 'react'
import { getIncidentAlerts } from '../api/client'
import type { IncidentAlertList } from '../api/types'
import { formatDateTime } from '../format'

function safeHttpUrl(value: string | null): string | null {
  if (!value) return null
  try {
    const url = new URL(value)
    return url.protocol === 'http:' || url.protocol === 'https:' ? url.toString() : null
  } catch {
    return null
  }
}

export function IncidentAlertsPanel({ incidentId }: { incidentId: string }) {
  const [state, setState] = React.useState<{ incidentId: string; data: IncidentAlertList } | null>(null)
  const [error, setError] = React.useState<{ incidentId: string; message: string } | null>(null)
  const [reload, setReload] = React.useState(0)

  React.useEffect(() => {
    const controller = new AbortController()
    getIncidentAlerts(incidentId, controller.signal).then(result => {
      if (controller.signal.aborted) return
      if (result.ok) { setState({ incidentId, data: result.value }); setError(null) }
      else setError({ incidentId, message: 'Unable to load alerts.' })
    }).catch(() => {
      if (!controller.signal.aborted) setError({ incidentId, message: 'Unable to load alerts.' })
    })
    return () => controller.abort()
  }, [incidentId, reload])

  const data = state?.incidentId === incidentId ? state.data : null
  const failure = error?.incidentId === incidentId ? error.message : ''

  return (
    <section className="detail-card" aria-labelledby="alerts-title">
      <div className="section-title"><h2 id="alerts-title">Alerts</h2><p>Alerts from your monitoring system linked to this incident.</p></div>
      {failure && <div className="inline-alert" role="alert"><span>{failure}</span><button type="button" className="text-button" onClick={() => setReload(value => value + 1)}>Try again</button></div>}
      {!data && !failure && <p role="status" className="loading-state"><span className="spinner" />Loading alerts…</p>}
      {data?.allCleared && <p className="inline-notice">All alerts have cleared. The incident stays open until someone resolves it.</p>}
      {data && data.items.length === 0 && <p className="muted-text">No alerts recorded.</p>}
      {data && data.items.length > 0 && (
        <ul className="activity-list">
          {data.items.map(alert => {
            const link = safeHttpUrl(alert.generatorUrl)
            const firing = alert.status === 'Firing'
            return (
              <li key={alert.id}>
                <div className="activity-main">
                  <strong>{alert.alertName}</strong>{' '}
                  <span className={`badge ${firing ? 'severity-critical' : 'status-resolved'}`}>{firing ? 'Firing' : 'Cleared'}</span>
                  <p className="muted-text">
                    Started <time dateTime={alert.startsAtUtc}>{formatDateTime(alert.startsAtUtc)}</time>
                    {alert.endsAtUtc && <> · Ended <time dateTime={alert.endsAtUtc}>{formatDateTime(alert.endsAtUtc)}</time></>}
                  </p>
                  {Object.keys(alert.labels).length > 0 && (
                    <p className="heading-badges">
                      {Object.entries(alert.labels).map(([name, value]) => <span key={name} className="badge mono">{name}={value}</span>)}
                    </p>
                  )}
                  {link && <a href={link} target="_blank" rel="noopener noreferrer">View in source</a>}
                </div>
              </li>
            )
          })}
        </ul>
      )}
    </section>
  )
}
