import './remediation.css'
import * as React from 'react'
import type { Me } from '../api/types'
import { formatDateTime } from '../format'
import { listAudit, RemediationApiError } from './api'
import { incidentLink } from './format'
import type { AuditEntryResponse } from './types'

export function AuditPage({ me, id }: { me: Me, id: string }) {
  // State is kept with the incident it belongs to, so another incident's audit rows are never shown under this one.
  const [state, setState] = React.useState<{ id: string, items: AuditEntryResponse[] | null, error: string, forbidden: boolean } | null>(null)
  const latestId = React.useRef(id)
  React.useEffect(() => { latestId.current = id }, [id])

  const load = React.useCallback(() => listAudit(id)
    .then(result => ({ items: result.items as AuditEntryResponse[] | null, error: '', forbidden: false }))
    .catch((reason: unknown) => {
      if (reason instanceof RemediationApiError && reason.status === 403) return { items: null, error: '', forbidden: true }
      if (reason instanceof RemediationApiError && reason.status === 404) return { items: null, error: 'Incident not found.', forbidden: false }
      return { items: null, error: 'Unable to load the audit trail.', forbidden: false }
    })
    .then(next => {
      // A late response for an incident the page no longer shows is ignored.
      if (latestId.current === id) setState({ id, ...next })
    }), [id])

  React.useEffect(() => {
    if (me.role !== 'Viewer') void load()
  }, [load, me.role])

  const current = state?.id === id ? state : null
  const items = current?.items ?? null
  const error = current?.error ?? ''
  const forbidden = me.role === 'Viewer' || (current?.forbidden ?? false)

  return (
    <section className="content remediation-page" aria-labelledby="audit-title">
      <div className="page-heading">
        <div>
          <p className="eyebrow">AUDIT TRAIL</p>
          <h1 id="audit-title">Incident audit trail</h1>
          <p className="page-description">Who did what for this incident, oldest first.</p>
        </div>
        <a className="back-link" href={incidentLink(id)}>← <span>Back to incident</span></a>
      </div>
      {forbidden ? (
        <p className="remediation-empty" role="status">Viewing the audit trail requires the Engineer role or higher.</p>
      ) : (
        <div className="remediation-card">
          {error && <p className="remediation-alert" role="alert">{error} <button type="button" className="remediation-link-button" onClick={() => void load()}>Retry</button></p>}
          {!items && !error && <p role="status" className="remediation-muted">Loading audit trail…</p>}
          {items && items.length === 0 && <p className="remediation-empty">No audit entries yet.</p>}
          {items && items.length > 0 && (
            <div className="remediation-table-scroll">
              <table className="remediation-table">
                <caption className="remediation-sr-only">Audit entries</caption>
                <thead>
                  <tr><th scope="col">Time</th><th scope="col">Actor</th><th scope="col">Action</th><th scope="col">Resource</th><th scope="col">Details</th></tr>
                </thead>
                <tbody>
                  {items.map(item => (
                    <tr key={item.id}>
                      <td><time dateTime={item.occurredAtUtc}>{formatDateTime(item.occurredAtUtc)}</time></td>
                      <td>{item.actorName ?? item.actorId} <span className="remediation-badge">{item.actorType}</span></td>
                      <td><code>{item.action}</code></td>
                      <td>{item.resourceType}<br /><small className="remediation-muted">{item.resourceId}</small></td>
                      <td>
                        {Object.keys(item.details).length === 0 ? '—' : (
                          <details><summary>Details</summary><pre className="remediation-pre">{JSON.stringify(item.details, null, 2)}</pre></details>
                        )}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>
      )}
    </section>
  )
}
