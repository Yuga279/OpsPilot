import * as React from 'react'
import { requestRemediation } from './api'
import { actionNames, describeError, violationsOf } from './format'
import { RiskBadge } from './helpers'
import type { Params, RemediationOverviewResponse } from './types'

type Proposal = NonNullable<RemediationOverviewResponse['proposal']>

function toParams(raw: Record<string, unknown>): Params {
  const result: Params = {}
  for (const [key, value] of Object.entries(raw)) {
    if (typeof value === 'string' || typeof value === 'number') result[key] = value
  }
  return result
}

interface Props {
  incidentId: string
  proposal: Proposal
  canRequest: boolean
  attemptsExhausted: boolean
  onRequested: () => void
}

export function RequestRemediation({ incidentId, proposal, canRequest, attemptsExhausted, onRequested }: Props) {
  const { proposal: action, policy } = proposal
  const proposed = React.useMemo(() => toParams(action.parameters), [action.parameters])
  const [replicas, setReplicas] = React.useState(String(proposed.replicas ?? ''))
  const [toVersion, setToVersion] = React.useState(String(proposed.to_version ?? ''))
  const [justification, setJustification] = React.useState('')
  const [submitting, setSubmitting] = React.useState(false)
  const [error, setError] = React.useState('')
  const [violations, setViolations] = React.useState<string[]>([])
  const [done, setDone] = React.useState('')
  const [fieldError, setFieldError] = React.useState('')
  const keyRef = React.useRef<{ key: string, signature: string } | null>(null)

  const edited: Params = {}
  if (action.actionType === 'ScaleDeployment') {
    const parsed = Number(replicas)
    edited.replicas = replicas.trim() !== '' && Number.isInteger(parsed) ? parsed : replicas
  } else if (action.actionType === 'RollbackDeployment') {
    edited.to_version = toVersion.trim()
  }
  const keys = Array.from(new Set([...Object.keys(proposed), ...Object.keys(edited)]))
  const changed = keys.filter(key => String(proposed[key] ?? '') !== String(edited[key] ?? ''))

  function validate(): string {
    if (action.actionType === 'ScaleDeployment') {
      const value = Number(replicas)
      if (replicas.trim() === '' || !Number.isInteger(value) || value < 1 || value > 10) return 'Replicas must be a whole number from 1 to 10.'
    }
    if (action.actionType === 'RollbackDeployment' && !toVersion.trim()) return 'Enter the version to roll back to.'
    return ''
  }

  async function submit(event: React.FormEvent) {
    event.preventDefault()
    const problem = validate()
    setFieldError(problem)
    if (problem) return
    setError('')
    setViolations([])
    const body = {
      taskId: proposal.taskId,
      ...(changed.length > 0 ? { parameters: edited } : {}),
      ...(justification.trim() ? { justification: justification.trim() } : {}),
    }
    // The same key is reused only while the submission is unchanged, so a retry cannot create a second plan.
    const signature = JSON.stringify(body)
    if (keyRef.current?.signature !== signature) keyRef.current = { key: crypto.randomUUID(), signature }
    setSubmitting(true)
    try {
      const result = await requestRemediation(incidentId, body, keyRef.current.key)
      keyRef.current = null
      setDone(result.approval ? 'Remediation requested. It now waits for an approver.' : 'Remediation requested.')
      onRequested()
    } catch (reason) {
      setViolations(violationsOf(reason))
      setError(describeError(reason, 'Unable to request the remediation. Try again.'))
    } finally {
      setSubmitting(false)
    }
  }

  const risk = policy.riskLevel
  // The policy shown was evaluated on the unedited proposal; an edited request is evaluated again by the server.
  const blocked = !policy.allowed && changed.length === 0
  const approvalText = policy.requiresApproval
    ? (policy.justificationRequired || risk === 'R4'
      ? 'Needs approval. R4 actions need an approver justification note.'
      : 'Needs approval from an Approver who is not the requester.')
    : 'No approval needed.'

  return (
    <form className="remediation-request" aria-label="Request remediation" onSubmit={e => void submit(e)}>
      <h4>{actionNames[action.actionType] ?? action.actionType} on {action.targetService}</h4>
      <p className="remediation-row"><RiskBadge level={risk} /><span>{approvalText}</span></p>
      <p className="remediation-muted">{action.rationale}</p>
      {!policy.allowed && (
        <div className="remediation-alert" role="alert">
          Policy refuses this proposal{changed.length > 0 ? '. Your edited parameters will be checked again when you submit.' : '.'}
          {policy.violations.length > 0 && <ul className="remediation-list">{policy.violations.map(item => <li key={item}>{item}</li>)}</ul>}
        </div>
      )}

      {canRequest && action.actionType === 'ScaleDeployment' && (
        <div className="remediation-field">
          <label htmlFor="rem-replicas">Replicas (1–10)</label>
          <input id="rem-replicas" type="number" inputMode="numeric" min={1} max={10} step={1} value={replicas} aria-invalid={Boolean(fieldError)} onChange={e => { setReplicas(e.target.value); setFieldError('') }} />
        </div>
      )}
      {canRequest && action.actionType === 'RollbackDeployment' && (
        <div className="remediation-field">
          <label htmlFor="rem-version">Roll back to version</label>
          <input id="rem-version" type="text" maxLength={50} value={toVersion} aria-invalid={Boolean(fieldError)} onChange={e => { setToVersion(e.target.value); setFieldError('') }} />
        </div>
      )}
      {fieldError && <small className="remediation-field-error" role="alert">{fieldError}</small>}

      <div className="remediation-table-scroll">
        <table className="remediation-table">
          <caption>Parameters compared with the investigation proposal</caption>
          <thead><tr><th scope="col">Parameter</th><th scope="col">Proposed</th><th scope="col">Requested</th></tr></thead>
          <tbody>
            {keys.length === 0 && <tr><td colSpan={3}>This action has no parameters.</td></tr>}
            {keys.map(key => {
              const isChanged = changed.includes(key)
              return (
                <tr key={key} className={isChanged ? 'remediation-diff-changed' : undefined}>
                  <th scope="row"><code>{key}</code></th>
                  <td>{String(proposed[key] ?? '—')}</td>
                  <td>{String(edited[key] ?? '—')}{isChanged && <span className="remediation-changed-tag"> (changed)</span>}</td>
                </tr>
              )
            })}
          </tbody>
        </table>
      </div>

      {canRequest ? (
        <>
          <div className="remediation-field">
            <label htmlFor="rem-justification">Justification (optional)</label>
            <textarea id="rem-justification" rows={3} maxLength={2000} value={justification} onChange={e => setJustification(e.target.value)} placeholder="Why is this action needed?" />
          </div>
          {error && (
            <div className="remediation-alert" role="alert">
              {error}
              {violations.length > 0 && <ul className="remediation-list">{violations.map(item => <li key={item}>{item}</li>)}</ul>}
            </div>
          )}
          {done && <p className="remediation-success" role="status">{done}</p>}
          {attemptsExhausted && <p className="remediation-muted" role="status">The maximum number of attempts has been used.</p>}
          <button type="submit" className="remediation-button" disabled={submitting || blocked || attemptsExhausted}>
            {submitting ? 'Requesting…' : 'Request remediation'}
          </button>
        </>
      ) : (
        <p className="remediation-muted" role="status">Viewers can see this proposal but cannot request remediation.</p>
      )}
    </form>
  )
}
