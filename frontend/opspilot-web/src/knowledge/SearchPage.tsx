import * as React from 'react'
import { ApiError, searchKnowledge } from './api'
import type { SearchResult } from './types'

function searchErrorMessage(e: unknown): string {
  if (e instanceof ApiError) {
    if (e.status === 429) return 'Too many searches, try again shortly.'
    if (e.status === 503 || e.status === 504) return 'Search is currently unavailable. Try again later.'
    return e.message
  }
  return 'Unable to reach the OpsPilot API.'
}

export function SearchPage() {
  const [query, setQuery] = React.useState('')
  const [busy, setBusy] = React.useState(false)
  const [error, setError] = React.useState<string | null>(null)
  const [results, setResults] = React.useState<SearchResult[] | null>(null)

  async function submit(event: React.FormEvent) {
    event.preventDefault()
    if (busy) return
    const trimmed = query.trim()
    if (trimmed.length < 1 || trimmed.length > 2000) {
      setError('Enter a question of 1 to 2000 characters.')
      return
    }
    setBusy(true)
    setError(null)
    setResults(null)
    try {
      setResults((await searchKnowledge(trimmed)).results)
    } catch (e) {
      setError(searchErrorMessage(e))
    } finally {
      setBusy(false)
    }
  }

  return (
    <section id="main-content" className="page search-page" aria-labelledby="search-title">
      <div className="page-heading"><div><p className="eyebrow">KNOWLEDGE BASE / DISCOVERY</p><h1 id="search-title">Search knowledge</h1><p className="page-description">Find relevant operational guidance across your indexed runbooks.</p></div></div>
      <form className="panel search-form" onSubmit={e => void submit(e)}>
        <label htmlFor="knowledge-question">What do you need help with?</label>
        <textarea id="knowledge-question" rows={3} maxLength={2000} value={query} onChange={e => setQuery(e.target.value)} placeholder="e.g. How do I troubleshoot database connection pool exhaustion?" />
        <div className="search-form-footer">
          <span>Searches your tenant’s indexed documents</span>
          <button className="primary-button" type="submit" disabled={busy || !query.trim()}>{busy ? <><span className="spinner spinner-light" /> Searching…</> : <><span aria-hidden="true">⌕</span> Search runbooks</>}</button>
        </div>
      </form>
      {busy && <p role="status" className="loading-state"><span className="spinner" />Searching your knowledge base…</p>}
      {error && <p role="alert" className="form-error">{error}</p>}
      {results && results.length === 0 && <div className="empty-state"><span className="empty-icon" aria-hidden="true">⌕</span><strong>No matching passages</strong><p>Try a different query or include service names and symptoms.</p></div>}
      {results && results.length > 0 && (
        <div className="search-results-heading"><h2>Relevant passages</h2><span>{results.length} results</span><ol className="results">
          {results.map(r => (
            <li key={r.chunkId} className="result">
              <h3><a href={`#knowledge/${r.documentId}`}>{r.documentTitle}</a><span className="result-open" aria-hidden="true">↗</span></h3>
              <p className="result-meta">
                {r.headingPath && <span>{r.headingPath}</span>}
                {r.page !== null && <span>Page {r.page}</span>}
                <span>Score {r.score === null ? '—' : r.score.toFixed(3)}</span>
              </p>
              <p className="result-text">{r.text}</p>
            </li>
          ))}
        </ol></div>
      )}
    </section>
  )
}
