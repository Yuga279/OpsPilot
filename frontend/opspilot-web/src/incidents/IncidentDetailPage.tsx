import * as React from 'react'
import { api, apiFetch } from '../api/client'
import type { Incident, IncidentEvent, Me } from '../api/types'
import { formatDateTime, formatRelative, humanize } from '../format'
import { IncidentAlertsPanel } from '../alerting/IncidentAlertsPanel'
import { InvestigationPanel } from '../investigation/InvestigationPanel'
import type { RemediationSnapshot } from '../remediation/progress'
import { RemediationPanel } from '../remediation/RemediationPanel'

type NoteAction = { status: string; kind: 'resolve' | 'reopen' }

function transitionLabel(status: string, current: string) {
  if (status === 'Triaging' && current === 'Resolved') return 'Reopen'
  if (status === 'Resolved') return 'Resolve'
  return `Move to ${humanize(status)}`
}

function describeEvent(event: IncidentEvent): string {
  switch (event.type) {
    case 'Created': return 'Incident created'
    case 'StatusChanged': return 'Status changed'
    case 'Assigned': return 'Assignee changed'
    case 'Reopened': return 'Incident reopened'
    case 'AlertFired': return 'Alert fired'
    case 'AlertResolved': return 'All alerts cleared'
    case 'FieldChanged': return event.fieldName ? `${humanize(event.fieldName)} updated` : 'Details updated'
    default: return humanize(event.type)
  }
}

function formatEventValue(event: IncidentEvent, value?: string): string {
  if (!value) return '—'
  const isStatus = event.type === 'StatusChanged' || event.type === 'Reopened' || event.fieldName?.toLowerCase() === 'status'
  return isStatus ? humanize(value) : value
}

export function IncidentDetailPage({ me, id }: { me: Me; id: string }) {
  const [incident, setIncident] = React.useState<Incident | null>(null)
  const [eventsState, setEventsState] = React.useState<{ incidentId: string; items: IncidentEvent[] } | null>(null)
  const [etag, setEtag] = React.useState('')
  const [message, setMessage] = React.useState('')
  const [notice, setNotice] = React.useState('')
  const [conflict, setConflict] = React.useState(false)
  const [loadFailure, setLoadFailure] = React.useState<{ incidentId: string; message: string } | null>(null)
  const [eventFailure, setEventFailure] = React.useState<{ incidentId: string; message: string } | null>(null)
  const [loadedIncidentId, setLoadedIncidentId] = React.useState<string | null>(null)
  const [updating, setUpdating] = React.useState<string | null>(null)
  const [remediation, setRemediation] = React.useState<{ incidentId: string; snapshot: RemediationSnapshot } | null>(null)
  const [noteAction, setNoteAction] = React.useState<NoteAction | null>(null)
  const [note, setNote] = React.useState('')
  const [noteError, setNoteError] = React.useState('')

  const loadIncident = React.useCallback((signal?: AbortSignal) => apiFetch(`/api/incidents/${encodeURIComponent(id)}`, { signal })
    .then(async response => {
      if (!response.ok) throw new Error(response.status === 404 ? 'Incident not found.' : 'Unable to load this incident.')
      const value = await response.json() as Incident
      setEtag(response.headers.get('etag') ?? '')
      setIncident(value)
      setConflict(false)
      setMessage('')
      setLoadFailure(null)
    })
    .catch((reason: unknown) => {
      if (!signal?.aborted) {
        setLoadFailure({ incidentId: id, message: reason instanceof Error ? reason.message : 'Unable to load this incident.' })
      }
    })
    .finally(() => {
      if (!signal?.aborted) setLoadedIncidentId(id)
    }), [id])

  const loadEvents = React.useCallback((signal?: AbortSignal) => api<{ items: IncidentEvent[] }>(`/api/incidents/${encodeURIComponent(id)}/events?pageSize=100`, { signal })
    .then(({ response, value }) => {
      if (!response.ok) throw new Error('Unable to load the incident timeline.')
      setEventsState({ incidentId: id, items: value.items })
      setEventFailure(null)
    })
    .catch((reason: unknown) => {
      if (!signal?.aborted) {
        setEventFailure({ incidentId: id, message: reason instanceof Error ? reason.message : 'Unable to load the incident timeline.' })
      }
    }), [id])

  React.useEffect(() => {
    const controller = new AbortController()
    void loadIncident(controller.signal)
    void loadEvents(controller.signal)
    return () => controller.abort()
  }, [loadIncident, loadEvents])

  async function patch(body: Record<string, unknown>, label: string) {
    setUpdating(label)
    setNotice('')
    try {
      const response = await apiFetch(`/api/incidents/${encodeURIComponent(id)}`, { method: 'PATCH', headers: { 'Content-Type': 'application/json', 'If-Match': etag }, body: JSON.stringify(body) })
      if (response.status === 412) { setConflict(true); setMessage('Someone else changed this incident.') }
      else if (response.status === 428) setMessage('Reload this incident before editing.')
      else if (response.status === 409) setMessage('That status transition is not allowed.')
      else if (response.status === 403) setMessage('You do not have permission to change this incident.')
      else if (!response.ok) setMessage('Update failed. Please try again.')
      else {
        setEtag(response.headers.get('etag') ?? '')
        const updated = await response.json() as Incident
        setIncident(updated)
        setMessage('')
        setConflict(false)
        setNoteAction(null)
        setNote('')
        setNotice(`Status updated to ${humanize(updated.status)}.`)
        void loadEvents()
      }
    } catch {
      setMessage('Unable to reach the OpsPilot API. Your change was not saved.')
    } finally {
      setUpdating(null)
    }
  }

  const currentIncident = incident?.id === id ? incident : null
  const events = eventsState?.incidentId === id ? eventsState.items : null
  const currentLoadFailure = loadFailure?.incidentId === id ? loadFailure.message : ''
  const currentEventFailure = eventFailure?.incidentId === id ? eventFailure.message : ''

  if (!currentIncident) {
    return (
      <section className="content">
        {loadedIncidentId !== id ? <p role="status" className="loading-state"><span className="spinner" />Loading incident…</p> : (
          <div className="empty-state" role={currentLoadFailure ? 'alert' : undefined}>
            <span className="empty-icon" aria-hidden="true">!</span>
            <strong>{currentLoadFailure || 'Incident not found.'}</strong>
            <p>It may have been removed, or the link may be incorrect.</p>
            <div className="empty-actions">
              <button className="secondary-link" type="button" onClick={() => void loadIncident()}>Try again</button>
              <a className="secondary-link" href="#incidents">Back to incidents</a>
            </div>
          </div>
        )}
      </section>
    )
  }

  const canEdit = me.role !== 'Viewer'
  const active = currentIncident

  function startTransition(status: string) {
    const isReopen = status === 'Triaging' && active.status === 'Resolved'
    if (status === 'Resolved' || isReopen) {
      setNoteAction({ status, kind: isReopen ? 'reopen' : 'resolve' })
      setNote('')
      setNoteError('')
      setMessage('')
      return
    }
    void patch({ status }, status)
  }

  function submitNote(event: React.FormEvent) {
    event.preventDefault()
    if (!noteAction) return
    if (!note.trim()) {
      setNoteError(noteAction.kind === 'reopen' ? 'Enter a reason to reopen this incident.' : 'Enter a resolution note before resolving this incident.')
      return
    }
    void patch({ status: noteAction.status, [noteAction.kind === 'reopen' ? 'reopenReason' : 'resolutionNote']: note.trim() }, noteAction.status)
  }

  return (
    <section className="content" aria-labelledby="incident-title">
      <div className="page-heading">
        <div>
          <p className="eyebrow">INCIDENT RESPONSE / {active.number}</p>
          <h1 id="incident-title">{active.title}</h1>
          <p className="page-description heading-badges">
            <span className={`badge severity-${active.severity.toLowerCase()}`}>{active.severity}</span>
            <span className={`badge status status-${active.status.toLowerCase()}`}>{humanize(active.status)}</span>
            {active.source === 'Alert' && <span className="badge">Alert</span>}
            <span>{active.serviceName ?? 'Unassigned service'} · {active.environment}</span>
          </p>
        </div>
        <a className="back-link" href="#incidents">← <span>Back to incidents</span></a>
      </div>
      {conflict && <div className="conflict-banner" role="alert"><span>{message} Reload to see the latest version before making changes.</span><button type="button" onClick={() => void loadIncident()}>Reload latest</button></div>}
      {message && !conflict && <div className="inline-alert" role="alert">{message}</div>}
      {notice && <p className="inline-success" role="status">{notice}</p>}
      <div className="detail-grid">
        <div className="detail-stack">
          <section className="detail-card" aria-labelledby="overview-title">
            <div className="section-title"><h2 id="overview-title">Incident overview</h2><p>Current state and response ownership.</p></div>
            <dl>
              <dt>Status</dt><dd><span className={`badge status status-${active.status.toLowerCase()}`}>{humanize(active.status)}</span></dd>
              <dt>Severity</dt><dd><span className={`badge severity-${active.severity.toLowerCase()}`}>{active.severity}</span></dd>
              <dt>Environment</dt><dd>{active.environment}</dd>
              <dt>Service</dt><dd>{active.serviceName ?? 'Unassigned'}</dd>
              <dt>Assignee</dt><dd>{active.assigneeName ?? 'Unassigned'}</dd>
              <dt>Source</dt><dd>{humanize(active.source)}</dd>
              <dt>Opened</dt><dd><time dateTime={active.createdAtUtc}>{formatDateTime(active.createdAtUtc)}</time></dd>
              <dt>Last updated</dt><dd><time dateTime={active.updatedAtUtc} title={formatDateTime(active.updatedAtUtc)}>{formatRelative(active.updatedAtUtc)}</time></dd>
              {active.resolvedAtUtc && <><dt>Resolved</dt><dd><time dateTime={active.resolvedAtUtc}>{formatDateTime(active.resolvedAtUtc)}</time></dd></>}
            </dl>
            {canEdit ? (
              active.manualTransitions.length > 0 && (
                <div className="actions-panel">
                  <h3>Next steps</h3>
                  {noteAction ? (
                    <form className="note-form" onSubmit={submitNote}>
                      <label htmlFor="transition-note">{noteAction.kind === 'reopen' ? 'Reopen reason' : 'Resolution note'}</label>
                      <textarea id="transition-note" autoFocus rows={3} maxLength={2000} value={note} aria-invalid={Boolean(noteError)} onChange={event => { setNote(event.target.value); setNoteError('') }} placeholder={noteAction.kind === 'reopen' ? 'Why does this incident need more work?' : 'What fixed it, and is any follow-up needed?'} />
                      {noteError && <small className="field-error" role="alert">{noteError}</small>}
                      <div className="note-actions">
                        <button type="button" className="ghost-button" disabled={updating !== null} onClick={() => { setNoteAction(null); setNoteError('') }}>Cancel</button>
                        <button type="submit" className="primary-button" disabled={updating !== null}>{updating && <span className="spinner spinner-light" />}{noteAction.kind === 'reopen' ? 'Reopen incident' : 'Resolve incident'}</button>
                      </div>
                    </form>
                  ) : (
                    <div className="actions">
                      {active.manualTransitions.map(status => (
                        <button type="button" key={status} className={status === 'Resolved' ? '' : 'ghost-button'} disabled={updating !== null} onClick={() => startTransition(status)}>
                          {updating === status && <span className={status === 'Resolved' ? 'spinner spinner-light' : 'spinner'} />}{transitionLabel(status, active.status)}
                        </button>
                      ))}
                    </div>
                  )}
                </div>
              )
            ) : <p className="readonly-note">You have read-only access to this incident.</p>}
          </section>
          {active.description && (
            <section className="detail-card" aria-labelledby="description-title">
              <h2 id="description-title" className="card-title">Description</h2>
              <p className="description-text">{active.description}</p>
            </section>
          )}
        </div>
        <section className="detail-card timeline" aria-labelledby="timeline-title">
          <div className="timeline-heading">
            <h2 id="timeline-title">Event timeline</h2>
            {events && <span>{events.length} event{events.length === 1 ? '' : 's'}</span>}
          </div>
          {currentEventFailure && <div className="inline-alert" role="alert"><span>{currentEventFailure}</span><button type="button" className="text-button" onClick={() => void loadEvents()}>Try again</button></div>}
          {!events && !currentEventFailure && <p role="status" className="loading-state"><span className="spinner" />Loading timeline…</p>}
          {events && events.length > 0 && (
            <ol className="timeline-list">
              {events.map(event => (
                <li key={event.id} className={`timeline-event timeline-${event.type.toLowerCase()}`}>
                  <strong>{describeEvent(event)}</strong>
                  <time dateTime={event.occurredAtUtc} title={formatDateTime(event.occurredAtUtc)}>{formatRelative(event.occurredAtUtc)} · {formatDateTime(event.occurredAtUtc)}</time>
                  {(event.fromValue || event.toValue) && event.type !== 'Created' && (
                    <p className="timeline-change">
                      <span>{formatEventValue(event, event.fromValue)}</span>
                      <span aria-label="changed to">→</span>
                      <span>{formatEventValue(event, event.toValue)}</span>
                    </p>
                  )}
                </li>
              ))}
            </ol>
          )}
          {events && events.length === 0 && !currentEventFailure && <p className="muted-text">No events recorded yet.</p>}
        </section>
      </div>
      {active.source === 'Alert' && <IncidentAlertsPanel incidentId={active.id} />}
      <InvestigationPanel
        incidentId={active.id}
        incidentStatus={active.status}
        me={me}
        remediation={remediation?.incidentId === active.id ? remediation.snapshot : null}
        onTaskFinished={() => void loadIncident()}
      />
      <RemediationPanel
        incidentId={active.id}
        incidentStatus={active.status}
        me={me}
        onIncidentChanged={() => void loadIncident()}
        onSnapshot={snapshot => setRemediation({ incidentId: active.id, snapshot })}
      />
    </section>
  )
}
