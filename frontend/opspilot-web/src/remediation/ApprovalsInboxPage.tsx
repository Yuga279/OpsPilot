import './remediation.css'
import * as React from 'react'
import type { Me } from '../api/types'
import { usePolling } from '../knowledge/usePolling'
import { listApprovals, RemediationApiError } from './api'
import { actionNames, useNow } from './format'
import { Countdown, RiskBadge } from './helpers'
import type { ApprovalResponse } from './types'

export function ApprovalsInboxPage({ me }: { me: Me }) {
  const allowed = me.role === 'Approver' || me.role === 'Admin'
  const [items, setItems] = React.useState<ApprovalResponse[] | null>(null)
  const [error, setError] = React.useState('')
  const [forbidden, setForbidden] = React.useState(false)
  const now = useNow(allowed)

  const load = React.useCallback(() => listApprovals()
    .then(result => {
      setItems(result.items)
      setError('')
    })
    .catch((reason: unknown) => {
      if (reason instanceof RemediationApiError && reason.status === 403) setForbidden(true)
      else setError('Unable to load approvals.')
    }), [])

  React.useEffect(() => {
    if (allowed) void load()
  }, [allowed, load])
  usePolling(allowed && !forbidden, () => void load(), 10000)

  return (
    <section className="content remediation-page" aria-labelledby="approvals-title">
      <div className="page-heading">
        <div>
          <p className="eyebrow">APPROVALS</p>
          <h1 id="approvals-title">Approvals</h1>
          <p className="page-description">Remediation actions waiting for a decision, soonest expiry first.</p>
        </div>
      </div>
      {(!allowed || forbidden) ? (
        <p className="remediation-empty" role="status">Reviewing approvals requires the Approver role. Ask an approver or administrator to review requests.</p>
      ) : (
        <div className="remediation-card">
          {error && <p className="remediation-alert" role="alert">{error} <button type="button" className="remediation-link-button" onClick={() => void load()}>Retry</button></p>}
          {!items && !error && <p role="status" className="remediation-muted">Loading approvals…</p>}
          {items && items.length === 0 && <p className="remediation-empty">No approvals are waiting.</p>}
          {items && items.length > 0 && (
            <div className="remediation-table-scroll">
              <table className="remediation-table">
                <caption className="remediation-sr-only">Pending approvals</caption>
                <thead>
                  <tr>
                    <th scope="col">Incident</th><th scope="col">Action</th><th scope="col">Target</th>
                    <th scope="col">Risk</th><th scope="col">Requester</th><th scope="col">Expires in</th><th scope="col"><span className="remediation-sr-only">Review</span></th>
                  </tr>
                </thead>
                <tbody>
                  {items.map(item => (
                    <tr key={item.id}>
                      <td><strong>{item.incidentNumber}</strong><br />{item.incidentTitle}</td>
                      <td>{actionNames[item.actionType] ?? item.actionType}</td>
                      <td>{item.targetService} · {item.environment}</td>
                      <td><RiskBadge level={item.riskLevel} /></td>
                      <td>{item.requestedByName ?? item.requestedByUserId}</td>
                      <td><Countdown expiresAtUtc={item.expiresAtUtc} now={now} /></td>
                      <td><a href={`#approvals/${encodeURIComponent(item.id)}`} aria-label={`Review ${item.incidentNumber}`}>Review</a></td>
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
