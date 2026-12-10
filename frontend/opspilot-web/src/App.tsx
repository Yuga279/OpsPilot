import './App.css'
import * as React from 'react'
import { env } from './config/env'
import type { Incident, IncidentEvent, IncidentList, Me, Service } from './api/types'
import { KnowledgePage } from './knowledge/KnowledgePage'
import { DocumentDetailPage } from './knowledge/DocumentDetailPage'
import { SearchPage } from './knowledge/SearchPage'

const seededUsers = [
  { id: '10000000-0000-0000-0000-000000000001', label: 'Viewer' },
  { id: '10000000-0000-0000-0000-000000000002', label: 'Engineer' },
  { id: '10000000-0000-0000-0000-000000000003', label: 'Approver' },
  { id: '10000000-0000-0000-0000-000000000004', label: 'Admin' },
] as const

async function api<T>(path: string, init?: RequestInit): Promise<{ response: Response; value: T }> {
  const response = await fetch(`${env.apiBaseUrl}${path}`, {
    credentials: 'include',
    ...init,
    headers: { 'Content-Type': 'application/json', ...init?.headers },
  })
  const value = await response.json().catch(() => undefined) as T
  return { response, value }
}

function useHash() {
  const [hash, setHash] = React.useState(window.location.hash)
  React.useEffect(() => {
    const onChange = () => setHash(window.location.hash)
    window.addEventListener('hashchange', onChange)
    return () => window.removeEventListener('hashchange', onChange)
  }, [])
  return hash
}

function App() {
  const hash = useHash()
  const route = hash || '#incidents'
  const [me, setMe] = React.useState<Me | null>(null)
  const [loading, setLoading] = React.useState(true)
  const [error, setError] = React.useState<string | null>(null)

  React.useEffect(() => {
    fetch(`${env.apiBaseUrl}/api/me`, { credentials: 'include' })
      .then(response => response.ok ? response.json() as Promise<Me> : null)
      .then(value => setMe(value))
      .catch(() => setError('Unable to reach the OpsPilot API.'))
      .finally(() => setLoading(false))
  }, [])

  async function signIn(userId: string) {
    setLoading(true)
    setError(null)
    try {
      const response = await fetch(`${env.apiBaseUrl}/api/dev/sign-in`, {
        method: 'POST',
        credentials: 'include',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ userId }),
      })
      if (!response.ok) throw new Error('Development sign-in failed.')
      setMe(await response.json() as Me)
    } catch {
      setError('Development sign-in failed. Check that the API is available and try again.')
    } finally {
      setLoading(false)
    }
  }

  const activeSection = route.startsWith('#knowledge')
    ? 'knowledge'
    : route === '#search' ? 'search'
      : route === '#approvals' ? 'approvals'
        : route === '#audit' ? 'audit' : 'incidents'

  return (
    <main className="shell">
      <a className="skip-link" href="#main-content">Skip to content</a>
      <header className="app-header">
        <div className="topbar">
          <a className="brand" href="#incidents" aria-label="OpsPilot home">
            <span className="brand-mark" aria-hidden="true"><span /></span>
            <span className="brand-copy"><strong>OpsPilot</strong><small>Operations workspace</small></span>
          </a>
          <div className="header-right">
            <span className="environment"><span className="environment-dot" />Local environment</span>
            {me && <div className="user-chip" title={`${me.displayName} · ${me.role}`}>
              <span className="user-avatar" aria-hidden="true">{me.displayName.slice(0, 1).toUpperCase()}</span>
              <span className="user-copy"><strong>{me.displayName}</strong><small>{me.role}</small></span>
            </div>}
          </div>
        </div>
        <nav className="navigation" aria-label="Primary">
          {[
            ['incidents', '#incidents', 'Incidents'],
            ['knowledge', '#knowledge', 'Knowledge'],
            ['search', '#search', 'Search'],
            ['approvals', '#approvals', 'Approvals'],
            ['audit', '#audit', 'Audit'],
          ].map(([section, href, label]) => (
            <a key={section} href={href} aria-current={activeSection === section ? 'page' : undefined}>
              <span className={`nav-icon nav-icon-${section}`} aria-hidden="true" />
              {label}
            </a>
          ))}
        </nav>
      </header>
      {loading ? (
        <section id="main-content" className="content"><p role="status" className="loading-state"><span className="spinner" />Loading OpsPilot…</p></section>
      ) : error ? (
        <section id="main-content" className="content service-error" role="alert">
          <p className="eyebrow">CONNECTION ISSUE</p><h1>OpsPilot is temporarily unavailable</h1><p>{error}</p>
          <button className="primary-button" type="button" onClick={() => window.location.reload()}>Retry connection</button>
        </section>
      ) : !me ? (
        <section id="main-content" className="welcome" aria-labelledby="welcome-title">
          <div className="welcome-copy">
            <p className="eyebrow"><span className="eyebrow-mark" />Development workspace</p>
            <h1 id="welcome-title">Operational clarity, from the first signal.</h1>
            <p className="intro">Explore incidents and runbooks in your OpsPilot workspace. Choose a demo role to continue.</p>
          </div>
          <div className="signin-card">
            <div><p className="eyebrow">GET STARTED</p><h2>Choose a demo role</h2><p>Role-based views help you preview the incident workflow.</p></div>
            <div className="user-picker">
              {seededUsers.map(user => <button key={user.id} type="button" onClick={() => void signIn(user.id)}><span className="role-avatar">{user.label.slice(0, 1)}</span><span>Continue as <strong>{user.label}</strong></span><span className="role-arrow" aria-hidden="true">→</span></button>)}
            </div>
          </div>
        </section>
      ) : route.startsWith('#incidents') ? (
        route === '#incidents/new' ? <IncidentCreate /> : route.startsWith('#incidents/') ? <IncidentDetail me={me} id={route.split('/')[1]} /> : <IncidentListScreen me={me} />
      ) : hash === '#knowledge' ? (
        <KnowledgePage role={me.role} />
      ) : hash.startsWith('#knowledge/') ? (
        <DocumentDetailPage id={hash.slice('#knowledge/'.length)} role={me.role} />
      ) : hash === '#search' ? (
        <SearchPage />
      ) : (
        <WorkspacePlaceholder me={me} title={hash === '#audit' ? 'Audit' : 'Approvals'} />
      )}
    </main>
  )
}

function WorkspacePlaceholder({ me, title }: { me: Me; title: string }) {
  return (
    <section id="main-content" className="content workspace-placeholder">
      <p className="eyebrow">OPS PILOT WORKSPACE</p>
      <h1>{title}</h1>
      <p className="page-description">This area is planned for a later release. The current workspace includes incident response and operational knowledge.</p>
      <div className="status-card"><span className="user-avatar" aria-hidden="true">{me.displayName.slice(0, 1).toUpperCase()}</span><div><strong>{me.displayName}</strong><p>{me.email} · {me.role}</p></div></div>
      <a className="secondary-link" href="#incidents">Return to incidents</a>
    </section>
  )
}

function IncidentListScreen({ me }: { me: Me }) {
  const [data, setData] = React.useState<IncidentList | null>(null)
  const [status, setStatus] = React.useState('')
  const [search, setSearch] = React.useState('')
  const [debouncedSearch, setDebouncedSearch] = React.useState('')
  const [loadedQuery, setLoadedQuery] = React.useState<string | null>(null)
  const [loadError, setLoadError] = React.useState<{ query: string; message: string } | null>(null)
  const queryKey = `${status}\u0000${debouncedSearch}`
  const loading = loadedQuery !== queryKey
  const error = loadError?.query === queryKey ? loadError.message : ''

  React.useEffect(() => {
    const timer = window.setTimeout(() => setDebouncedSearch(search.trim()), 250)
    return () => window.clearTimeout(timer)
  }, [search])

  React.useEffect(() => {
    const controller = new AbortController()
    const query = new URLSearchParams()
    if (status) query.set('status', status)
    if (debouncedSearch) query.set('search', debouncedSearch)
    void api<IncidentList>(`/api/incidents?${query}`, { signal: controller.signal }).then(({ response, value }) => {
      if (!response.ok) throw new Error('Unable to load incidents.')
      setData(value)
    }).catch((reason: unknown) => {
      if (!controller.signal.aborted) {
        setLoadError({ query: queryKey, message: reason instanceof Error ? reason.message : 'Unable to load incidents.' })
      }
    }).finally(() => {
      if (!controller.signal.aborted) setLoadedQuery(queryKey)
    })
    return () => controller.abort()
  }, [status, debouncedSearch, queryKey])

  return (
    <section id="main-content" className="content">
      <div className="page-heading"><div><p className="eyebrow">OPERATIONS / INCIDENT RESPONSE</p><h1>Incidents</h1><p className="page-description">Monitor, triage, and manage active service disruptions.</p></div>{me.role !== 'Viewer' && <a className="primary-link" href="#incidents/new"><span aria-hidden="true">＋</span> New incident</a>}</div>
      <div className="filters"><label className="search-field"><span className="search-icon" aria-hidden="true" /><input aria-label="Search incidents" placeholder="Search by title or incident ID" value={search} onChange={event => setSearch(event.target.value)} /></label><label className="filter-field"><span>Status</span><select aria-label="Filter status" value={status} onChange={event => setStatus(event.target.value)}><option value="">All statuses</option>{['New','Triaging','Investigating','AwaitingApproval','Remediating','Verifying','Resolved','Failed'].map(value => <option key={value}>{value}</option>)}</select></label></div>
      {error && <p role="alert" className="error-text">{error}</p>}
      {loading && !data ? <p role="status" className="loading-state"><span className="spinner" />Loading incidents…</p> : null}
      {!loading && !error && data?.items.length ? <><div className="list-summary"><span><strong>{data.items.length}</strong> incident{data.items.length === 1 ? '' : 's'} shown</span><span>Updated just now</span></div><div className="incident-table">{data.items.map(item => <a className="incident-row" href={`#incidents/${item.id}`} key={item.id}><div className="incident-main"><strong>{item.number}</strong><span>{item.title}</span></div><span className={`badge severity-${item.severity.toLowerCase()}`}>{item.severity}</span><span className={`badge status status-${item.status.toLowerCase()}`}>{item.status}</span><span className="row-arrow" aria-hidden="true">↗</span></a>)}</div></> : null}
      {!loading && !error && data?.items.length === 0 ? <div className="empty-state"><span className="empty-icon" aria-hidden="true">⌕</span><strong>No incidents found</strong><p>Try adjusting your filters or create an incident to get started.</p>{me.role !== 'Viewer' && <a className="secondary-link" href="#incidents/new">Create incident</a>}</div> : null}
      {loading && data ? <p role="status" className="refresh-indicator"><span className="spinner" />Updating results…</p> : null}
    </section>
  )
}

function IncidentCreate() {
  const [services, setServices] = React.useState<Service[]>([])
  const [serviceError, setServiceError] = React.useState('')
  const [error, setError] = React.useState('')
  const [fieldErrors, setFieldErrors] = React.useState<Record<string, string>>({})
  const [submitting, setSubmitting] = React.useState(false)
  React.useEffect(() => {
    let active = true
    void api<Service[]>('/api/services').then(({ response, value }) => {
      if (!response.ok) throw new Error('Unable to load services.')
      if (active) setServices(value)
    }).catch(() => {
      if (active) setServiceError('The service list could not be loaded. You can still create an incident without assigning a service.')
    })
    return () => { active = false }
  }, [])

  async function submit(event: React.FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (submitting) return
    const form = new FormData(event.currentTarget)
    const body = { title: String(form.get('title') || ''), description: String(form.get('description') || '') || null, severity: String(form.get('severity')), environment: String(form.get('environment')), serviceId: String(form.get('service') || '') || null }
    setSubmitting(true)
    setError('')
    setFieldErrors({})
    try {
      const { response, value } = await api<Incident>('/api/incidents', { method: 'POST', body: JSON.stringify(body) })
      if (response.ok) { window.location.hash = `#incidents/${value.id}`; return }
      setError('Could not create incident. Review the fields and try again.')
      setFieldErrors((value as { errors?: Record<string, string> })?.errors ?? {})
    } catch {
      setError('Unable to reach the OpsPilot API. Your incident was not submitted.')
    } finally {
      setSubmitting(false)
    }
  }

  return <section id="main-content" className="content"><div className="page-heading"><div><p className="eyebrow">INCIDENT RESPONSE / NEW</p><h1>Create incident</h1><p className="page-description">Capture the key details so your team can respond quickly.</p></div><a className="back-link" href="#incidents">← <span>Back to incidents</span></a></div>{error && <p role="alert" className="error-text">{error}</p>}<form className="incident-form" onSubmit={event => void submit(event)}><div className="form-section-heading"><div><h2>Incident details</h2><p>Fields marked required must be completed.</p></div></div><label>Title <span className="required-label">Required</span><input name="title" required maxLength={200} placeholder="e.g. Elevated payment processing errors" aria-invalid={Boolean(fieldErrors.title)} />{fieldErrors.title && <small className="field-error">{fieldErrors.title}</small>}</label><label>Description <span className="optional-label">Optional</span><textarea name="description" maxLength={10000} placeholder="Describe what is happening, who is affected, and when it started." /></label><div className="form-grid"><label>Severity<select name="severity" defaultValue="Medium"><option>Critical</option><option>High</option><option>Medium</option><option>Low</option></select></label><label>Environment<select name="environment" defaultValue="Production"><option>Production</option><option>Staging</option><option>Development</option></select></label><label>Service<select name="service" defaultValue=""><option value="">Unassigned</option>{services.map(service => <option value={service.id} key={service.id}>{service.name}</option>)}</select>{serviceError && <small className="field-hint" role="status">{serviceError}</small>}</label></div><div className="form-actions"><a className="secondary-link" href="#incidents">Cancel</a><button className="primary-button" type="submit" disabled={submitting}>{submitting && <span className="spinner spinner-light" />}{submitting ? 'Creating…' : 'Create incident'}</button></div></form></section>
}

function IncidentDetail({ me, id }: { me: Me; id: string }) {
  const [incident, setIncident] = React.useState<Incident | null>(null)
  const [eventsState, setEventsState] = React.useState<{ incidentId: string; items: IncidentEvent[] } | null>(null)
  const [etag, setEtag] = React.useState('')
  const [message, setMessage] = React.useState('')
  const [conflict, setConflict] = React.useState(false)
  const [loadFailure, setLoadFailure] = React.useState<{ incidentId: string; message: string } | null>(null)
  const [eventFailure, setEventFailure] = React.useState<{ incidentId: string; message: string } | null>(null)
  const [loadedIncidentId, setLoadedIncidentId] = React.useState<string | null>(null)
  const [updating, setUpdating] = React.useState(false)

  const reload = React.useCallback(async (signal?: AbortSignal) => {
    try {
      const response = await fetch(`${env.apiBaseUrl}/api/incidents/${id}`, { credentials: 'include', signal })
      if (!response.ok) throw new Error(response.status === 404 ? 'Incident not found.' : 'Unable to load this incident.')
      setEtag(response.headers.get('etag') ?? '')
      setIncident(await response.json() as Incident)
      setConflict(false)
      setLoadFailure(null)
    } catch (reason) {
      if (!signal?.aborted) {
        setLoadFailure({ incidentId: id, message: reason instanceof Error ? reason.message : 'Unable to load this incident.' })
      }
    } finally {
      if (!signal?.aborted) setLoadedIncidentId(id)
    }
  }, [id])

  React.useEffect(() => {
    const controller = new AbortController()
    fetch(`${env.apiBaseUrl}/api/incidents/${id}`, { credentials: 'include', signal: controller.signal }).then(async response => {
      if (!response.ok) throw new Error(response.status === 404 ? 'Incident not found.' : 'Unable to load this incident.')
      setEtag(response.headers.get('etag') ?? '')
      setIncident(await response.json() as Incident)
      setConflict(false)
      setLoadFailure(null)
    }).catch((reason: unknown) => {
      if (!controller.signal.aborted) {
        setLoadFailure({ incidentId: id, message: reason instanceof Error ? reason.message : 'Unable to load this incident.' })
      }
    }).finally(() => {
      if (!controller.signal.aborted) setLoadedIncidentId(id)
    })
    void api<{ items: IncidentEvent[] }>(`/api/incidents/${id}/events`, { signal: controller.signal }).then(({ response, value }) => {
      if (!response.ok) throw new Error('Unable to load the incident timeline.')
      setEventsState({ incidentId: id, items: value.items })
      setEventFailure(null)
    }).catch((reason: unknown) => {
      if (!controller.signal.aborted) {
        setEventFailure({ incidentId: id, message: reason instanceof Error ? reason.message : 'Unable to load the incident timeline.' })
      }
    })
    return () => controller.abort()
  }, [id, reload])

  async function patch(body: Record<string, unknown>) {
    setUpdating(true)
    try {
      const response = await fetch(`${env.apiBaseUrl}/api/incidents/${id}`, { method: 'PATCH', credentials: 'include', headers: { 'Content-Type': 'application/json', 'If-Match': etag }, body: JSON.stringify(body) })
      if (response.status === 412) { setConflict(true); setMessage('Someone else changed this incident.') }
      else if (response.status === 428) setMessage('Reload this incident before editing.')
      else if (response.status === 409) setMessage('That status transition is not allowed.')
      else if (!response.ok) setMessage('Update failed. Please try again.')
      else {
        setEtag(response.headers.get('etag') ?? '')
        setIncident(await response.json() as Incident)
        setMessage('')
        setConflict(false)
      }
    } catch {
      setMessage('Unable to reach the OpsPilot API. Your change was not saved.')
    } finally {
      setUpdating(false)
    }
  }

  const currentIncident = incident?.id === id ? incident : null
  const events = eventsState?.incidentId === id ? eventsState.items : []
  const currentLoadFailure = loadFailure?.incidentId === id ? loadFailure.message : ''
  const currentEventFailure = eventFailure?.incidentId === id ? eventFailure.message : ''

  if (!currentIncident) {
    return <section id="main-content" className="content">
      {loadedIncidentId !== id ? <p role="status" className="loading-state"><span className="spinner" />Loading incident…</p> : (
        <div className="empty-state" role={currentLoadFailure ? 'alert' : undefined}>
          <strong>{currentLoadFailure || 'Incident not found.'}</strong>
          <button className="secondary-link" type="button" onClick={() => void reload()}>Try again</button>
        </div>
      )}
    </section>
  }
  const canEdit = me.role !== 'Viewer'
  const activeIncident = currentIncident
  function applyTransition(status: string) {
    const isReopen = status === 'Triaging' && activeIncident.status === 'Resolved'
    if (status === 'Resolved' || isReopen) {
      const note = window.prompt(isReopen ? 'Reopen reason' : 'Resolution note')
      if (note === null) return
      if (!note.trim()) {
        setMessage(isReopen ? 'Enter a reason to reopen this incident.' : 'Enter a resolution note before resolving this incident.')
        return
      }
      void patch({ status, [isReopen ? 'reopenReason' : 'resolutionNote']: note.trim() })
    } else {
      void patch({ status })
    }
  }

  return (
    <section id="main-content" className="content">
      <div className="page-heading">
        <div><p className="eyebrow">INCIDENT RESPONSE / {activeIncident.number}</p><h1>{activeIncident.title}</h1><p className="page-description">{activeIncident.serviceName ?? 'Unassigned service'} · {activeIncident.environment}</p></div>
        <a className="back-link" href="#incidents">← <span>Back to incidents</span></a>
      </div>
      {conflict && <div className="conflict-banner" role="alert"><span>{message}</span><button type="button" onClick={() => void reload()}>Reload latest</button></div>}
      {message && !conflict && <p className="error-text" role="alert">{message}</p>}
      <div className="detail-grid">
        <section className="detail-card">
          <div className="section-title"><h2>Incident overview</h2><p>Current state and response ownership.</p></div>
          <dl>
            <dt>Status</dt><dd><span className={`badge status status-${activeIncident.status.toLowerCase()}`}>{activeIncident.status}</span></dd>
            <dt>Severity</dt><dd><span className={`badge severity-${activeIncident.severity.toLowerCase()}`}>{activeIncident.severity}</span></dd>
            <dt>Environment</dt><dd>{activeIncident.environment}</dd>
            <dt>Service</dt><dd>{activeIncident.serviceName ?? 'Unassigned'}</dd>
            <dt>Assignee</dt><dd>{activeIncident.assigneeName ?? 'Unassigned'}</dd>
          </dl>
          {canEdit && <div className="actions">{activeIncident.manualTransitions.map(status => <button type="button" key={status} disabled={updating} onClick={() => applyTransition(status)}>{updating && <span className="spinner spinner-light" />}{status === 'Triaging' && activeIncident.status === 'Resolved' ? 'Reopen' : status === 'Resolved' ? 'Resolve' : `Move to ${status}`}</button>)}</div>}
        </section>
        <section className="detail-card timeline">
          <h2>Event timeline</h2>
          {currentEventFailure && <p role="alert" className="error-text">{currentEventFailure}</p>}
          {events.length ? events.map(event => <article key={event.id}><strong>{event.type}</strong><time>{new Date(event.occurredAtUtc).toLocaleString()}</time>{event.fieldName && <p>{event.fieldName}: {event.fromValue ?? '—'} → {event.toValue ?? '—'}</p>}</article>) : !currentEventFailure && <p>No events recorded.</p>}
        </section>
      </div>
    </section>
  )
}

export default App
