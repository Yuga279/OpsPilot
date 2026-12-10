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
    const response = await fetch(`${env.apiBaseUrl}/api/dev/sign-in`, {
      method: 'POST',
      credentials: 'include',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ userId }),
    })
    if (!response.ok) setError('Development sign-in failed.')
    else setMe(await response.json() as Me)
    setLoading(false)
  }

  return (
    <main className="shell">
      <header className="topbar">
        <a className="brand" href="/" aria-label="OpsPilot home"><span className="brand-mark">O</span><span>OpsPilot</span></a>
        <span className="environment">LOCAL MVP</span>
      </header>
      <nav className="navigation" aria-label="Primary">
        <a href="#incidents">Incidents</a>
        <a href="#knowledge">Knowledge</a>
        <a href="#search">Search</a>
        <a href="#approvals">Approvals</a>
        <a href="#audit">Audit</a>
      </nav>
      {loading ? (
        <section className="content"><p role="status">Loading OpsPilot…</p></section>
      ) : error ? (
        <section className="content" role="alert"><h1>Service unavailable</h1><p>{error}</p></section>
      ) : !me ? (
        <section className="welcome" aria-labelledby="welcome-title">
          <p className="eyebrow">DEVELOPMENT SIGN-IN</p>
          <h1 id="welcome-title">Choose a seeded user.</h1>
          <div className="user-picker">
            {seededUsers.map(user => <button key={user.id} type="button" onClick={() => void signIn(user.id)}>Sign in as {user.label}</button>)}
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
        <section className="welcome"><p className="eyebrow">INCIDENT INTELLIGENCE</p><h1>Operations, with context.</h1><div className="status-card"><span className="status-dot"/><div><strong>{me.displayName}</strong><p>{me.email} · Role {me.role}</p></div></div></section>
      )}
    </main>
  )
}

function IncidentListScreen({ me }: { me: Me }) {
  const [data, setData] = React.useState<IncidentList | null>(null)
  const [status, setStatus] = React.useState('')
  const [search, setSearch] = React.useState('')
  const [error, setError] = React.useState('')

  React.useEffect(() => {
    const query = new URLSearchParams()
    if (status) query.set('status', status)
    if (search) query.set('search', search)
    void api<IncidentList>(`/api/incidents?${query}`).then(({ response, value }) => {
      if (!response.ok) setError('Unable to load incidents.')
      else setData(value)
    })
  }, [status, search])

  return (
    <section className="content">
      <div className="page-heading"><div><p className="eyebrow">OPERATIONS</p><h1>Incidents</h1></div>{me.role !== 'Viewer' && <a className="primary-link" href="#incidents/new">New incident</a>}</div>
      <div className="filters"><input aria-label="Search incidents" placeholder="Search title or number" value={search} onChange={event => setSearch(event.target.value)} /><select aria-label="Filter status" value={status} onChange={event => setStatus(event.target.value)}><option value="">All statuses</option>{['New','Triaging','Investigating','AwaitingApproval','Remediating','Verifying','Resolved','Failed'].map(value => <option key={value}>{value}</option>)}</select></div>
      {error && <p role="alert" className="error-text">{error}</p>}
      {data?.items.length ? <div className="incident-table">{data.items.map(item => <a className="incident-row" href={`#incidents/${item.id}`} key={item.id}><div><strong>{item.number}</strong><span>{item.title}</span></div><span className={`badge severity-${item.severity.toLowerCase()}`}>{item.severity}</span><span className="badge status">{item.status}</span></a>)}</div> : <div className="empty-state"><strong>No incidents found</strong><p>Adjust the filters or create a new incident.</p></div>}
    </section>
  )
}

function IncidentCreate() {
  const [services, setServices] = React.useState<Service[]>([])
  const [error, setError] = React.useState('')
  const [fieldErrors, setFieldErrors] = React.useState<Record<string, string>>({})
  React.useEffect(() => { void api<Service[]>('/api/services').then(result => { if (result.response.ok) setServices(result.value) }) }, [])

  async function submit(event: React.FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const form = new FormData(event.currentTarget)
    const body = { title: String(form.get('title') || ''), description: String(form.get('description') || '') || null, severity: String(form.get('severity')), environment: String(form.get('environment')), serviceId: String(form.get('service') || '') || null }
    const { response, value } = await api<Incident>('/api/incidents', { method: 'POST', body: JSON.stringify(body) })
    if (response.ok) { window.location.hash = `#incidents/${value.id}` }
    else {
      setError('Could not create incident.')
      setFieldErrors((value as { errors?: Record<string, string> })?.errors ?? {})
    }
  }

  return <section className="content"><div className="page-heading"><div><p className="eyebrow">NEW INCIDENT</p><h1>Create incident</h1></div><a href="#incidents">Cancel</a></div>{error && <p role="alert" className="error-text">{error}</p>}<form className="incident-form" onSubmit={submit}><label>Title<input name="title" required maxLength={200}/>{fieldErrors.title && <small>{fieldErrors.title}</small>}</label><label>Description<textarea name="description" maxLength={10000}/></label><div className="form-grid"><label>Severity<select name="severity"><option>Critical</option><option>High</option><option selected>Medium</option><option>Low</option></select></label><label>Environment<select name="environment"><option>Production</option><option>Staging</option><option>Development</option></select></label><label>Service<select name="service"><option value="">Unassigned</option>{services.map(service => <option value={service.id} key={service.id}>{service.name}</option>)}</select></label></div><button className="primary-button" type="submit">Create incident</button></form></section>
}

function IncidentDetail({ me, id }: { me: Me; id: string }) {
  const [incident, setIncident] = React.useState<Incident | null>(null)
  const [events, setEvents] = React.useState<IncidentEvent[]>([])
  const [etag, setEtag] = React.useState('')
  const [message, setMessage] = React.useState('')
  const [conflict, setConflict] = React.useState(false)

  async function reload() {
    const response = await fetch(`${env.apiBaseUrl}/api/incidents/${id}`, { credentials: 'include' })
    if (response.ok) {
      setEtag(response.headers.get('etag') ?? '')
      setIncident(await response.json() as Incident)
      setConflict(false)
    }
  }
  React.useEffect(() => { void reload(); void api<{ items: IncidentEvent[] }>(`/api/incidents/${id}/events`).then(result => { if (result.response.ok) setEvents(result.value.items) }) }, [id])

  async function patch(body: Record<string, unknown>) {
    const response = await fetch(`${env.apiBaseUrl}/api/incidents/${id}`, { method: 'PATCH', credentials: 'include', headers: { 'Content-Type': 'application/json', 'If-Match': etag }, body: JSON.stringify(body) })
    if (response.status === 412) { setConflict(true); setMessage('Someone else changed this incident.') }
    else if (response.status === 428) setMessage('Reload this incident before editing.')
    else if (response.status === 409) setMessage('That status transition is not allowed.')
    else if (!response.ok) setMessage('Update failed.')
    else {
      setEtag(response.headers.get('etag') ?? '')
      setIncident(await response.json() as Incident)
      setMessage('')
      setConflict(false)
    }
  }

  if (!incident) return <section className="content"><p role="status">Loading incident…</p></section>
  const canEdit = me.role !== 'Viewer'
  return <section className="content"><div className="page-heading"><div><p className="eyebrow">{incident.number}</p><h1>{incident.title}</h1></div><a href="#incidents">Back</a></div>{conflict && <div className="conflict-banner" role="alert"><span>{message}</span><button type="button" onClick={() => void reload()}>Reload</button></div>}{message && !conflict && <p className="error-text" role="alert">{message}</p>}<div className="detail-grid"><section className="detail-card"><dl><dt>Status</dt><dd>{incident.status}</dd><dt>Severity</dt><dd>{incident.severity}</dd><dt>Environment</dt><dd>{incident.environment}</dd><dt>Service</dt><dd>{incident.serviceName ?? 'Unassigned'}</dd><dt>Assignee</dt><dd>{incident.assigneeName ?? 'Unassigned'}</dd></dl>{canEdit && <div className="actions">{incident.manualTransitions.map(status => <button type="button" key={status} onClick={() => void patch(status === 'Resolved' ? { status, resolutionNote: window.prompt('Resolution note') } : status === 'Triaging' && incident.status === 'Resolved' ? { status, resolutionNote: window.prompt('Reopen reason') } : { status })}>{status === 'Triaging' && incident.status === 'Resolved' ? 'Reopen' : status === 'Resolved' ? 'Resolve' : `Move to ${status}`}</button>)}</div>}</section><section className="detail-card timeline"><h2>Event timeline</h2>{events.length ? events.map(event => <article key={event.id}><strong>{event.type}</strong><time>{new Date(event.occurredAtUtc).toLocaleString()}</time>{event.fieldName && <p>{event.fieldName}: {event.fromValue ?? '—'} → {event.toValue ?? '—'}</p>}</article>) : <p>No events recorded.</p>}</section></div></section>
}

export default App
