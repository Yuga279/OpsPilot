import './remediation.css'
import * as React from 'react'
import type { Me } from '../api/types'
import { formatDateTime, humanize } from '../format'
import { usePolling } from '../knowledge/usePolling'
import { ActionPanel } from './ActionPanel'
import { getRemediation, getReport, RemediationApiError } from './api'
import { actionNames, useNow } from './format'
import { Countdown, Fingerprint, RiskBadge, StatusBadge } from './helpers'
import { reportPending } from './progress'
import type { RemediationSnapshot } from './progress'
import { RequestRemediation } from './RequestRemediation'
import type { RemediationOverviewResponse, ReportResponse } from './types'

const requestableStatuses = ['Triaging', 'Investigating', 'AwaitingApproval']
const busyStatuses = ['Remediating', 'Verifying']
const busyActions = ['Pending', 'Executing', 'Unknown']

interface Props {
  incidentId: string
  incidentStatus: string
  me: Me
  /** Called when the remediation view reports a different incident status, so the page can refresh the incident. */
  onIncidentChanged?: () => void
  /** Receives every refresh, so the investigation's Progress panel can show the same remediation state. */
  onSnapshot?: (snapshot: RemediationSnapshot) => void
}

/** The latest report, or null when none exists yet (the API answers 404 until the worker starts writing it). */
async function findReport(incidentId: string): Promise<ReportResponse | null> {
  try {
    return await getReport(incidentId)
  } catch (error) {
    if (error instanceof RemediationApiError && error.status === 404) return null
    throw error
  }
}

export function RemediationPanel({ incidentId, incidentStatus, me, onIncidentChanged, onSnapshot }: Props) {
  const [state, setState] = React.useState<{ incidentId: string, value: RemediationOverviewResponse } | null>(null)
  const [loadError, setLoadError] = React.useState('')
  const [report, setReport] = React.useState<{ incidentId: string, value: ReportResponse | null } | null>(null)
  const overview = state?.incidentId === incidentId ? state.value : null
  const lastStatus = React.useRef<string | null>(null)
  const changedRef = React.useRef(onIncidentChanged)
  const snapshotRef = React.useRef(onSnapshot)
  React.useEffect(() => { changedRef.current = onIncidentChanged; snapshotRef.current = onSnapshot })

  const load = React.useCallback(() => getRemediation(incidentId)
    .then(async value => {
      // The report is looked up only once recovery has been verified; before that it cannot exist.
      const verified = value.items[0]?.action?.verification != null
      const latestReport = verified ? await findReport(incidentId).catch(() => undefined) : undefined
      setState({ incidentId, value })
      if (latestReport !== undefined) setReport({ incidentId, value: latestReport })
      setLoadError('')
      snapshotRef.current?.({ overview: value, report: verified ? latestReport : undefined })
      if (lastStatus.current !== null && lastStatus.current !== value.incidentStatus) changedRef.current?.()
      lastStatus.current = value.incidentStatus
    })
    .catch(() => setLoadError('Unable to load remediation.')), [incidentId])
  const currentReport = report?.incidentId === incidentId ? report.value : undefined

  React.useEffect(() => {
    lastStatus.current = null
    void load()
  }, [load, incidentStatus])

  const polling = overview !== null && (
    busyStatuses.includes(overview.incidentStatus)
    || overview.items.some(item => item.approval?.status === 'Pending' || (item.action !== null && busyActions.includes(item.action.status)))
    || reportPending({ overview, report: currentReport })
  )
  usePolling(polling, () => void load(), 2000)
  const now = useNow(overview?.items.some(item => item.approval?.status === 'Pending') ?? false)

  const canRequest = me.role !== 'Viewer'
  const latestAction = overview?.items.find(item => item.action)?.action ?? null

  return (
    <section className="remediation-panel" aria-labelledby="remediation-title">
      <div className="remediation-header">
        <div>
          <h2 id="remediation-title">Remediation</h2>
          <p className="remediation-muted">Proposed actions need policy checks and, for risky ones, an approver. Recovery is verified from metrics afterwards.</p>
        </div>
        <div className="remediation-links">
          <a href={`#incidents/${encodeURIComponent(incidentId)}/report`}>Incident report</a>
          <a href={`#incidents/${encodeURIComponent(incidentId)}/audit`}>Audit trail</a>
        </div>
      </div>

      {!overview && !loadError && <p role="status" className="remediation-muted">Loading remediation…</p>}
      {loadError && <p className="remediation-alert" role="alert">{loadError} <button type="button" className="remediation-link-button" onClick={() => void load()}>Retry</button></p>}

      {overview && (
        <>
          <p className="remediation-row">
            <strong>Attempts used</strong><span>{overview.attemptsUsed} / {overview.maxAttempts}</span>
            {polling && <span className="remediation-muted" role="status">Updating…</span>}
          </p>

          {overview.proposal && requestableStatuses.includes(overview.incidentStatus) && (
            <section className="remediation-section" aria-labelledby="remediation-request-title">
              <h3 id="remediation-request-title">{overview.incidentStatus === 'AwaitingApproval' ? 'Request a new plan version' : 'Request remediation'}</h3>
              {overview.incidentStatus === 'AwaitingApproval' && <p className="remediation-muted">A new request replaces the pending one; its approval is invalidated.</p>}
              <RequestRemediation
                key={overview.proposal.taskId}
                incidentId={incidentId}
                proposal={overview.proposal}
                canRequest={canRequest}
                attemptsExhausted={overview.attemptsUsed >= overview.maxAttempts}
                onRequested={() => void load()}
              />
            </section>
          )}
          {!overview.proposal && overview.items.length === 0 && (
            <p className="remediation-empty">No remediation has been proposed. Run an investigation that proposes an action first.</p>
          )}

          {overview.items.length > 0 && (
            <section className="remediation-section" aria-labelledby="remediation-plans-title">
              <h3 id="remediation-plans-title">Plan versions</h3>
              <ol className="remediation-plans">
                {overview.items.map(({ plan, approval }) => (
                  <li key={plan.id} className="remediation-plan">
                    <div className="remediation-row">
                      <strong>Version {plan.version}</strong>
                      <StatusBadge status={plan.status} />
                      <RiskBadge level={plan.riskLevel} />
                    </div>
                    <p>{actionNames[plan.actionType] ?? plan.actionType} on {plan.targetService} · {plan.environment}</p>
                    <p className="remediation-muted">Requested by {plan.requestedByName ?? plan.requestedByUserId} · <time dateTime={plan.createdAtUtc}>{formatDateTime(plan.createdAtUtc)}</time> · fingerprint <Fingerprint hash={plan.actionHash} /></p>
                    {approval ? (
                      <p className="remediation-row">
                        <span>Approval</span><StatusBadge status={approval.status} />
                        {approval.status === 'Pending' && <>expires in <Countdown expiresAtUtc={approval.expiresAtUtc} now={now} /></>}
                        {approval.decidedByName && <span className="remediation-muted">by {approval.decidedByName}</span>}
                        <a href={`#approvals/${encodeURIComponent(approval.id)}`}>Open approval</a>
                      </p>
                    ) : <p className="remediation-muted">{plan.requiresApproval ? 'No approval record.' : 'No approval needed.'}</p>}
                    {approval?.comment && <p className="remediation-muted">Comment: {approval.comment}</p>}
                  </li>
                ))}
              </ol>
            </section>
          )}

          {latestAction && <ActionPanel action={latestAction} />}
          {overview.incidentStatus && <p className="remediation-muted">Incident status: {humanize(overview.incidentStatus)}</p>}
        </>
      )}
    </section>
  )
}
