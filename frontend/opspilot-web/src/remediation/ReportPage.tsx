import './remediation.css'
import * as React from 'react'
import { formatDateTime, humanize } from '../format'
import { usePolling } from '../knowledge/usePolling'
import { getReport, RemediationApiError } from './api'
import { actionNames, incidentLink, metricNames } from './format'
import { ParamsList, RiskBadge, StatusBadge } from './helpers'
import type { ReportFacts, ReportResponse } from './types'

function download(report: ReportResponse) {
  if (!report.markdown) return
  const name = `${report.facts?.incident.number ?? report.incidentId}-report-v${report.version}.md`
  const url = URL.createObjectURL(new Blob([report.markdown], { type: 'text/markdown' }))
  const link = document.createElement('a')
  link.href = url
  link.download = name
  document.body.appendChild(link)
  link.click()
  link.remove()
  URL.revokeObjectURL(url)
}

function FactsView({ facts }: { facts: ReportFacts }) {
  const { incident } = facts
  return (
    <div className="remediation-facts-block">
      <dl className="remediation-facts">
        <dt>Incident</dt><dd>{incident.number} · {incident.title}</dd>
        <dt>Severity</dt><dd>{incident.severity}</dd>
        <dt>Environment</dt><dd>{incident.environment}</dd>
        <dt>Service</dt><dd>{incident.service ?? 'Unassigned'}</dd>
        <dt>Status</dt><dd>{humanize(incident.status)}{incident.manualResolution ? ' (resolved manually)' : ''}</dd>
        <dt>Opened</dt><dd>{formatDateTime(incident.createdAtUtc)}</dd>
        {incident.resolvedAtUtc && <><dt>Resolved</dt><dd>{formatDateTime(incident.resolvedAtUtc)}</dd></>}
        {incident.resolutionNote && <><dt>Resolution note</dt><dd>{incident.resolutionNote}</dd></>}
      </dl>

      <h3>Timeline</h3>
      {facts.timeline.length === 0 ? <p className="remediation-muted">No timeline entries.</p> : (
        <ol className="remediation-timeline">
          {facts.timeline.map(item => (
            <li key={`${item.refId}-${item.atUtc}-${item.kind}`}><time dateTime={item.atUtc}>{formatDateTime(item.atUtc)}</time> <span className="remediation-badge">{item.kind}</span> {item.summary}</li>
          ))}
        </ol>
      )}

      <h3>Hypotheses and evidence</h3>
      {facts.hypotheses.length === 0 ? <p className="remediation-muted">No hypotheses.</p> : (
        <ul className="remediation-list">
          {facts.hypotheses.map(item => (
            <li key={item.id}>
              <strong>#{item.rank} {item.title}</strong> · {item.status} · confidence {Math.round(item.confidence * 100)}%
              <p>{item.statement}</p>
              {item.evidence.length > 0 && <ul className="remediation-list">{item.evidence.map(ev => <li key={ev.id}><strong>{ev.kind}</strong>: {ev.summary}</li>)}</ul>}
            </li>
          ))}
        </ul>
      )}

      {facts.runbookReferences.length > 0 && (
        <>
          <h3>Runbook references</h3>
          <ul className="remediation-list">
            {facts.runbookReferences.map(item => <li key={item.chunkId}><a href={`#knowledge/${encodeURIComponent(item.documentId)}`}>{item.documentTitle}</a>{item.headingPath ? ` · ${item.headingPath}` : ''}</li>)}
          </ul>
        </>
      )}

      <h3>Remediation</h3>
      {facts.remediation.length === 0 ? <p className="remediation-muted">No remediation was requested.</p> : (
        <ul className="remediation-list">
          {facts.remediation.map(item => (
            <li key={item.planId}>
              <span className="remediation-row"><strong>Version {item.version}</strong><StatusBadge status={item.status} /><RiskBadge level={item.riskLevel} /></span>
              {actionNames[item.actionType] ?? item.actionType} on {item.targetService} ({item.environment}) · <ParamsList params={item.parameters} />
              {item.action && <p>Action: {item.action.status}, attempt {item.action.attempt}</p>}
            </li>
          ))}
        </ul>
      )}

      {facts.approvals.length > 0 && (
        <>
          <h3>Approvals</h3>
          <ul className="remediation-list">
            {facts.approvals.map(item => (
              <li key={item.id}>Version {item.planVersion}: <StatusBadge status={item.status} />{item.requestedBy ? ` requested by ${item.requestedBy}` : ''}{item.decidedBy ? `, decided by ${item.decidedBy}` : ''}{item.comment ? ` — “${item.comment}”` : ''}</li>
            ))}
          </ul>
        </>
      )}

      {facts.verification && (
        <>
          <h3>Verification</h3>
          <p><strong>{humanize(facts.verification.outcome)}</strong> — {facts.verification.reason}</p>
          <ul className="remediation-list">
            {facts.verification.criteria.map(item => (
              <li key={item.metric}>{metricNames[item.metric] ?? item.metric}: {item.before ?? '—'} → {item.after ?? '—'} (healthy {item.healthy}, threshold {item.threshold}) · {item.met ? 'met' : item.movedHalfway ? 'moved halfway' : 'not met'}</li>
            ))}
          </ul>
        </>
      )}
    </div>
  )
}

export function ReportPage({ id }: { id: string }) {
  // State is kept with the incident it belongs to, so another incident's report is never shown under this one.
  const [state, setState] = React.useState<{ id: string, report: ReportResponse | null, missing: boolean, error: string } | null>(null)
  const latestId = React.useRef(id)
  const inFlight = React.useRef(false)
  React.useEffect(() => { latestId.current = id }, [id])

  const load = React.useCallback(() => getReport(id)
    .then(value => ({ report: value as ReportResponse | null, missing: false, error: '' }))
    .catch((reason: unknown) => reason instanceof RemediationApiError && reason.status === 404
      ? { report: null, missing: true, error: '' }
      : { report: null, missing: false, error: 'Unable to load the report.' })
    .then(next => {
      // A late response for an incident the page no longer shows is ignored.
      if (latestId.current !== id) return
      setState(previous => ({
        id, ...next,
        // A failed refresh keeps the report already shown for this incident.
        report: next.error && previous?.id === id ? previous.report : next.report,
      }))
    }), [id])

  React.useEffect(() => { void load() }, [load])
  const current = state?.id === id ? state : null
  const report = current?.report ?? null
  const missing = current?.missing ?? false
  const error = current?.error ?? ''
  const loaded = current !== null
  const generating = report?.status === 'Generating'
  usePolling(generating, () => {
    if (inFlight.current) return
    inFlight.current = true
    void load().finally(() => { inFlight.current = false })
  }, 2000)

  return (
    <section className="content remediation-page" aria-labelledby="report-title">
      <div className="page-heading">
        <div>
          <p className="eyebrow">INCIDENT REPORT{report ? ` / VERSION ${report.version}` : ''}</p>
          <h1 id="report-title">Incident report</h1>
        </div>
        <a className="back-link" href={incidentLink(id)}>← <span>Back to incident</span></a>
      </div>

      {!loaded && <p role="status" className="loading-state"><span className="spinner" />Loading report…</p>}
      {missing && <p className="remediation-empty" role="status">No report yet. One is created when recovery is verified or the incident is resolved.</p>}
      {error && <p className="remediation-alert" role="alert">{error} <button type="button" className="remediation-link-button" onClick={() => void load()}>Retry</button></p>}

      {report && (
        <>
          <p className="remediation-row">
            <StatusBadge status={report.status} />
            <span className="remediation-muted">Trigger: {humanize(report.trigger)} · created {formatDateTime(report.createdAtUtc)}</span>
            <button type="button" className="remediation-button remediation-button-secondary" disabled={!report.markdown} onClick={() => download(report)}>Download Markdown</button>
          </p>
          {generating && <p className="remediation-muted" role="status"><span className="spinner" /> The report is being generated. This page updates automatically.</p>}
          {report.status === 'Failed' && (
            <p className="remediation-alert" role="alert">The narrative could not be generated{report.errorMessage ? `: ${report.errorMessage}` : '.'} The facts below are still accurate.</p>
          )}

          {report.facts && (
            <section className="remediation-card remediation-facts-section" aria-labelledby="report-facts">
              <h2 id="report-facts">Facts</h2>
              <p className="remediation-muted">Taken directly from OpsPilot records.</p>
              <FactsView facts={report.facts} />
            </section>
          )}

          {report.narrative && (
            <section className="remediation-card remediation-narrative-section" aria-labelledby="report-narrative">
              <h2 id="report-narrative">Narrative (model-written)</h2>
              <p className="remediation-notice">Written by an AI model{report.provider ? ` (${report.provider}${report.model ? ` / ${report.model}` : ''})` : ''}. Check it against the facts above.</p>
              <p>{report.narrative.summary}</p>
              {report.narrative.outstandingRisks.length > 0 && (
                <><h3>Outstanding risks</h3><ul className="remediation-list">{report.narrative.outstandingRisks.map((item, index) => <li key={`${index}-${item}`}>{item}</li>)}</ul></>
              )}
              {report.narrative.followUps.length > 0 && (
                <><h3>Follow-ups</h3><ul className="remediation-list">{report.narrative.followUps.map((item, index) => <li key={`${index}-${item}`}>{item}</li>)}</ul></>
              )}
            </section>
          )}
        </>
      )}
    </section>
  )
}
