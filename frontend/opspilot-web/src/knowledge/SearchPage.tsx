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
    <section className="page" aria-labelledby="search-title">
      <h1 id="search-title">Search knowledge</h1>
      <form className="panel" onSubmit={e => void submit(e)}>
        <label>Question
          <textarea rows={3} maxLength={2000} value={query} onChange={e => setQuery(e.target.value)} />
        </label>
        <button type="submit" disabled={busy}>{busy ? 'Searching…' : 'Search'}</button>
      </form>
      {busy && <p role="status">Searching…</p>}
      {error && <p role="alert" className="form-error">{error}</p>}
      {results && results.length === 0 && <p role="status">No matching passages found.</p>}
      {results && results.length > 0 && (
        <ol className="results">
          {results.map(r => (
            <li key={r.chunkId} className="result">
              <h2><a href={`#knowledge/${r.documentId}`}>{r.documentTitle}</a></h2>
              <p className="result-meta">
                {r.headingPath && <span>{r.headingPath}</span>}
                {r.page !== null && <span>Page {r.page}</span>}
                <span>Score {r.score === null ? '—' : r.score.toFixed(3)}</span>
              </p>
              <p className="result-text">{r.text}</p>
            </li>
          ))}
        </ol>
      )}
    </section>
  )
}
