import './remediation.css'
import * as React from 'react'
import type { Me } from '../api/types'
import { formatDateTime } from '../format'
import { decideApproval, getApproval, RemediationApiError } from './api'
import { actionNames, describeError, incidentLink, useNow } from './format'
import { Countdown, Fingerprint, ParamsList, RiskBadge, StatusBadge } from './helpers'
import type { ApprovalDetailResponse, DecisionResponse } from './types'

function blockedReason(detail: ApprovalDetailResponse, me: Me): string {
  const { approval } = detail
  if (approval.status !== 'Pending') return `This approval is ${approval.status.toLowerCase()} and can no longer be decided.`
  if (approval.requestedByUserId === me.userId) return 'You requested this action; another approver must decide.'
  if (me.role !== 'Approver' && me.role !== 'Admin') return 'Deciding requires the Approver role.'
  return 'You cannot decide this approval.'
}

export function ApprovalPage({ me, id }: { me: Me, id: string }) {
  const [detail, setDetail] = React.useState<ApprovalDetailResponse | null>(null)
  const [loadError, setLoadError] = React.useState('')
  const [comment, setComment] = React.useState('')
  const [commentError, setCommentError] = React.useState('')
  const [submitting, setSubmitting] = React.useState<'Approve' | 'Reject' | null>(null)
  const [error, setError] = React.useState('')
  const [result, setResult] = React.useState<DecisionResponse | null>(null)
  const keyRef = React.useRef<{ key: string, signature: string } | null>(null)
  const pending = detail?.approval.status === 'Pending' && !result
  const now = useNow(pending)

  const load = React.useCallback(() => getApproval(id)
    .then(value => {
      setDetail(value)
      setLoadError('')
    })
    .catch((reason: unknown) => {
      setLoadError(reason instanceof RemediationApiError && reason.status === 404 ? 'Approval not found.' : 'Unable to load this approval.')
    }), [id])

  React.useEffect(() => { void load() }, [load])

  async function decide(decision: 'Approve' | 'Reject') {
    if (!detail) return
    const { approval } = detail
    if (decision === 'Approve' && approval.justificationRequired && !comment.trim()) {
      setCommentError('A comment is required to approve this action.')
      return
    }
    setCommentError('')
    setError('')
    const body = { decision, actionHash: approval.actionHash, ...(comment.trim() ? { comment: comment.trim() } : {}) }
    const signature = JSON.stringify(body)
    if (keyRef.current?.signature !== signature) keyRef.current = { key: crypto.randomUUID(), signature }
    setSubmitting(decision)
    try {
      const response = await decideApproval(approval.id, body, keyRef.current.key)
      keyRef.current = null
      setResult(response)
      setDetail(prev => prev ? { ...prev, approval: response.approval, action: response.action ?? prev.action } : prev)
    } catch (reason) {
      setError(describeError(reason, 'Unable to record the decision. Try again.'))
      if (reason instanceof RemediationApiError && reason.status === 409) void load()
    } finally {
      setSubmitting(null)
    }
  }

  if (!detail) {
    return (
      <section className="content remediation-page">
        {loadError
          ? <div className="empty-state" role="alert"><strong>{loadError}</strong><div className="empty-actions"><button type="button" className="secondary-link" onClick={() => void load()}>Try again</button><a className="secondary-link" href="#approvals">Back to approvals</a></div></div>
          : <p role="status" className="loading-state"><span className="spinner" />Loading approval…</p>}
      </section>
    )
  }

  const { approval, plan, incident, hypothesis, evidence } = detail
  const decidable = approval.canDecide && approval.status === 'Pending' && !result
  const action = result?.action ?? detail.action

  return (
    <section className="content remediation-page" aria-labelledby="approval-title">
      <div className="page-heading">
        <div>
          <p className="eyebrow">APPROVAL / {incident.number}</p>
          <h1 id="approval-title">{actionNames[approval.actionType] ?? approval.actionType} on {approval.targetService}</h1>
          <p className="page-description heading-badges"><RiskBadge level={approval.riskLevel} /><StatusBadge status={approval.status} /></p>
        </div>
        <a className="back-link" href="#approvals">← <span>Back to approvals</span></a>
      </div>

      <div className="remediation-card">
        <h2>Action under review</h2>
        <dl className="remediation-facts">
          <dt>Incident</dt><dd><a href={incidentLink(incident.id)}>{incident.number} · {incident.title}</a></dd>
          <dt>Action</dt><dd><code>{approval.actionType}</code></dd>
          <dt>Target service</dt><dd>{approval.targetService}</dd>
          <dt>Environment</dt><dd>{approval.environment}</dd>
          <dt>Parameters</dt><dd><ParamsList params={approval.parameters} /></dd>
          <dt>Risk</dt><dd><RiskBadge level={approval.riskLevel} /></dd>
          <dt>Plan version</dt><dd>{approval.planVersion}</dd>
          <dt>Requested by</dt><dd>{approval.requestedByName ?? approval.requestedByUserId} · <time dateTime={approval.requestedAtUtc}>{formatDateTime(approval.requestedAtUtc)}</time></dd>
          {plan.justification && <><dt>Requester note</dt><dd>{plan.justification}</dd></>}
          <dt>Expires</dt><dd>{approval.status === 'Pending' ? <Countdown expiresAtUtc={approval.expiresAtUtc} now={now} /> : <time dateTime={approval.expiresAtUtc}>{formatDateTime(approval.expiresAtUtc)}</time>}</dd>
          <dt>Action fingerprint</dt><dd><Fingerprint hash={approval.actionHash} /></dd>
        </dl>
        <h3>Rationale</h3>
        <p>{plan.rationale}</p>
      </div>

      <div className="remediation-card">
        <h2>Linked hypothesis</h2>
        {hypothesis ? (
          <>
            <p><strong>#{hypothesis.rank} {hypothesis.title}</strong> · confidence {Math.round(hypothesis.confidence * 100)}%</p>
            <p>{hypothesis.statement}</p>
          </>
        ) : <p className="remediation-muted">No hypothesis is linked to this plan.</p>}
        {evidence.length > 0 && (
          <>
            <h3>Supporting evidence</h3>
            <ul className="remediation-list">
              {evidence.map(item => <li key={item.id}><strong>{item.kind}</strong>{item.service ? ` · ${item.service}` : ''}: {item.summary}</li>)}
            </ul>
          </>
        )}
      </div>

      <div className="remediation-card">
        <h2>Decision</h2>
        {result ? (
          <div role="status">
            <p className="remediation-success">Decision recorded: this approval is now <StatusBadge status={result.approval.status} />.</p>
            {action && <p>Action status: <StatusBadge status={action.status} /> (attempt {action.attempt})</p>}
            <p><a href={incidentLink(incident.id)}>Follow the action on the incident</a></p>
          </div>
        ) : (
          <>
            {approval.status !== 'Pending' && (
              <p className="remediation-muted" role="status">
                {approval.status === 'Approved' || approval.status === 'Rejected'
                  ? `${approval.status} by ${approval.decidedByName ?? approval.decidedByUserId ?? 'an approver'}${approval.decidedAtUtc ? ` on ${formatDateTime(approval.decidedAtUtc)}` : ''}.`
                  : `This approval is ${approval.status.toLowerCase()}.`}
                {approval.comment ? ` Comment: ${approval.comment}` : ''}
              </p>
            )}
            {approval.status === 'Pending' && (
              <div className="remediation-field">
                <label htmlFor="decision-comment">Comment{approval.justificationRequired ? ' (required to approve)' : ' (optional)'}</label>
                <textarea id="decision-comment" rows={3} maxLength={2000} value={comment} disabled={!decidable} aria-invalid={Boolean(commentError)} aria-describedby={commentError ? 'decision-comment-notice decision-comment-error' : 'decision-comment-notice'} onChange={e => { setComment(e.target.value); setCommentError('') }} />
                <small id="decision-comment-notice" className="remediation-muted">Your comment is recorded in the incident report. The report narrative is written by an external AI model, which receives the report facts, including this comment. Do not include secrets or personal data.</small>
                {commentError && <small id="decision-comment-error" className="remediation-field-error" role="alert">{commentError}</small>}
              </div>
            )}
            {approval.status === 'Pending' && !decidable && <p className="remediation-muted" role="status">{blockedReason(detail, me)}</p>}
            {error && <p className="remediation-alert" role="alert">{error}</p>}
            {approval.status === 'Pending' && (
              <div className="remediation-actions">
                <button type="button" className="remediation-button" disabled={!decidable || submitting !== null} onClick={() => void decide('Approve')}>{submitting === 'Approve' ? 'Approving…' : 'Approve'}</button>
                <button type="button" className="remediation-button remediation-button-secondary" disabled={!decidable || submitting !== null} onClick={() => void decide('Reject')}>{submitting === 'Reject' ? 'Rejecting…' : 'Reject'}</button>
              </div>
            )}
          </>
        )}
      </div>
    </section>
  )
}
