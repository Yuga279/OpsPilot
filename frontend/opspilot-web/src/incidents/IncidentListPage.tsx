import * as React from 'react'
import { api } from '../api/client'
import type { IncidentList, Me } from '../api/types'
import { formatDateTime, formatRelative, humanize } from '../format'
import { incidentSeverities, incidentSources, incidentStatuses } from './constants'

const pageSize = 20

export function IncidentListPage({ me }: { me: Me }) {
  const [data, setData] = React.useState<IncidentList | null>(null)
  const [status, setStatus] = React.useState('')
  const [severity, setSeverity] = React.useState('')
  const [source, setSource] = React.useState('')
  const [search, setSearch] = React.useState('')
  const [debouncedSearch, setDebouncedSearch] = React.useState('')
  const [page, setPage] = React.useState(1)
  const [refreshToken, setRefreshToken] = React.useState(0)
  const [loadedQuery, setLoadedQuery] = React.useState<string | null>(null)
  const [loadError, setLoadError] = React.useState<{ query: string; message: string } | null>(null)
  const queryKey = [status, severity, source, debouncedSearch, page, refreshToken].join('\u0000')
  const loading = loadedQuery !== queryKey
  const error = loadError?.query === queryKey ? loadError.message : ''
  const hasFilters = Boolean(status || severity || source || search.trim())
  const canCreate = me.role !== 'Viewer'

  React.useEffect(() => {
    const timer = window.setTimeout(() => {
      setDebouncedSearch(search.trim())
      setPage(1)
    }, 250)
    return () => window.clearTimeout(timer)
  }, [search])

  React.useEffect(() => {
    const controller = new AbortController()
    const query = new URLSearchParams({ page: String(page), pageSize: String(pageSize) })
    if (status) query.set('status', status)
    if (severity) query.set('severity', severity)
    if (source) query.set('source', source)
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
  }, [status, severity, source, debouncedSearch, page, queryKey])

  function clearFilters() {
    setStatus('')
    setSeverity('')
    setSource('')
    setSearch('')
    setDebouncedSearch('')
    setPage(1)
  }

  const totalPages = data ? Math.max(1, Math.ceil(data.total / data.pageSize)) : 1
  const firstShown = data && data.items.length ? (data.page - 1) * data.pageSize + 1 : 0
  const lastShown = data ? firstShown + data.items.length - 1 : 0

  return (
    <section className="content" aria-labelledby="incidents-title">
      <div className="page-heading">
        <div><p className="eyebrow">OPERATIONS / INCIDENT RESPONSE</p><h1 id="incidents-title">Incidents</h1><p className="page-description">Monitor, triage, and manage active service disruptions.</p></div>
        {canCreate && <a className="primary-link" href="#incidents/new"><span aria-hidden="true">＋</span> New incident</a>}
      </div>
      <div className="filters" role="search">
        <label className="search-field"><span className="search-icon" aria-hidden="true" /><input type="search" aria-label="Search incidents" placeholder="Search by title or incident ID" value={search} onChange={event => setSearch(event.target.value)} /></label>
        <label className="filter-field"><span>Status</span>
          <select aria-label="Filter status" value={status} onChange={event => { setStatus(event.target.value); setPage(1) }}>
            <option value="">All statuses</option>
            {incidentStatuses.map(value => <option key={value} value={value}>{humanize(value)}</option>)}
          </select>
        </label>
        <label className="filter-field"><span>Severity</span>
          <select aria-label="Filter severity" value={severity} onChange={event => { setSeverity(event.target.value); setPage(1) }}>
            <option value="">All severities</option>
            {incidentSeverities.map(value => <option key={value} value={value}>{value}</option>)}
          </select>
        </label>
        <label className="filter-field"><span>Source</span>
          <select aria-label="Filter source" value={source} onChange={event => { setSource(event.target.value); setPage(1) }}>
            <option value="">All sources</option>
            {incidentSources.map(value => <option key={value} value={value}>{value}</option>)}
          </select>
        </label>
        {hasFilters && <button type="button" className="text-button filters-clear" onClick={clearFilters}>Clear filters</button>}
      </div>
      {error && <div className="inline-alert" role="alert"><span>{error}</span><button type="button" className="text-button" onClick={() => setRefreshToken(value => value + 1)}>Try again</button></div>}
      {loading && !data ? <p role="status" className="loading-state"><span className="spinner" />Loading incidents…</p> : null}
      {!error && data?.items.length ? <>
        <div className="list-summary">
          <span aria-live="polite">Showing <strong>{firstShown}–{lastShown}</strong> of <strong>{data.total}</strong> incident{data.total === 1 ? '' : 's'}</span>
          <button type="button" className="text-button" disabled={loading} onClick={() => setRefreshToken(value => value + 1)}>{loading ? 'Refreshing…' : 'Refresh'}</button>
        </div>
        <div className={`incident-table${loading ? ' is-refreshing' : ''}`} aria-busy={loading}>
          {data.items.map(item => (
            <a className="incident-row" href={`#incidents/${item.id}`} key={item.id}>
              <div className="incident-main">
                <strong>{item.number}</strong>
                <span>{item.title}</span>
                <small className="incident-meta">{item.serviceName ?? 'Unassigned service'} · {item.environment} · <time dateTime={item.updatedAtUtc} title={formatDateTime(item.updatedAtUtc)}>Updated {formatRelative(item.updatedAtUtc)}</time></small>
              </div>
              <span className={`badge severity-${item.severity.toLowerCase()}`}>{item.severity}</span>
              <span className={`badge status status-${item.status.toLowerCase()}`}>{humanize(item.status)}</span>
              <span className="row-arrow" aria-hidden="true">→</span>
            </a>
          ))}
        </div>
        {totalPages > 1 && (
          <nav className="pager" aria-label="Incident pages">
            <button type="button" disabled={loading || data.page <= 1} onClick={() => setPage(data.page - 1)}>Previous</button>
            <span>Page {data.page} of {totalPages}</span>
            <button type="button" disabled={loading || data.page >= totalPages} onClick={() => setPage(data.page + 1)}>Next</button>
          </nav>
        )}
      </> : null}
      {!loading && !error && data?.items.length === 0 ? (
        <div className="empty-state">
          <span className="empty-icon" aria-hidden="true">⌕</span>
          {hasFilters ? <>
            <strong>No incidents found</strong>
            <p>No incidents match the current filters.</p>
            <button type="button" className="secondary-link" onClick={clearFilters}>Clear filters</button>
          </> : <>
            <strong>No incidents found</strong>
            <p>{canCreate ? 'Nothing is on fire. Create an incident when a disruption needs coordinated response.' : 'Nothing is on fire. Incidents raised by your team will appear here.'}</p>
            {canCreate && <a className="secondary-link" href="#incidents/new">Create incident</a>}
          </>}
        </div>
      ) : null}
    </section>
  )
}
