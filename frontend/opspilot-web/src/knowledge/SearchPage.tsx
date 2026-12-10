import * as React from 'react'
import { ApiError, searchKnowledge } from './api'
import type { SearchResult } from './types'
import { passagePreviewLength, splitByRelevance } from './relevance'


function searchErrorMessage(e: unknown): string {
  if (e instanceof ApiError) {
    if (e.status === 429) return 'Too many searches, try again shortly.'
    if (e.status === 503 || e.status === 504) return 'Search is currently unavailable. Try again later.'
    return e.message
  }
  return 'Unable to reach the OpsPilot API.'
}

function ResultItem({ result }: { result: SearchResult }) {
  const [expanded, setExpanded] = React.useState(false)
  const long = result.text.length > passagePreviewLength
  const textId = `passage-${result.chunkId}`
  return (
    <li className="result">
      <h3><a href={`#knowledge/${result.documentId}`}>{result.documentTitle}</a><span className="result-open" aria-hidden="true">↗</span></h3>
      <p className="result-meta">
        {result.headingPath && <span>{result.headingPath}</span>}
        {result.page !== null && <span>Page {result.page}</span>}
        <span>Score {result.score === null ? '—' : result.score.toFixed(3)}</span>
      </p>
      <p id={textId} className={`result-text${long && !expanded ? ' is-clamped' : ''}`}>
        {long && !expanded ? `${result.text.slice(0, passagePreviewLength).trimEnd()}…` : result.text}
      </p>
      {long && (
        <button type="button" className="text-button result-toggle" aria-expanded={expanded} aria-controls={textId} onClick={() => setExpanded(value => !value)}>
          {expanded ? 'Show less' : 'Show more'}
        </button>
      )}
    </li>
  )
}

export function SearchPage() {
  const [query, setQuery] = React.useState('')
  const [busy, setBusy] = React.useState(false)
  const [error, setError] = React.useState<string | null>(null)
  const [results, setResults] = React.useState<SearchResult[] | null>(null)
  const [showWeak, setShowWeak] = React.useState(false)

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
    setShowWeak(false)
    try {
      setResults((await searchKnowledge(trimmed)).results)
    } catch (e) {
      setError(searchErrorMessage(e))
    } finally {
      setBusy(false)
    }
  }

  const { strong, weak } = results ? splitByRelevance(results) : { strong: [], weak: [] }
  const noStrongMatch = results !== null && results.length > 0 && strong.length === 0

  return (
    <section className="page search-page" aria-labelledby="search-title">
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
      {error && <p role="alert" className="inline-alert">{error}</p>}
      {results && results.length === 0 && <div className="empty-state"><span className="empty-icon" aria-hidden="true">⌕</span><strong>No matching passages</strong><p>Try a different query or include service names and symptoms.</p></div>}
      {results && results.length > 0 && (
        <div className="search-results-heading">
          <h2>{noStrongMatch ? 'Closest passages' : 'Relevant passages'}</h2>
          <span>{noStrongMatch ? `${weak.length} results` : `${strong.length} result${strong.length === 1 ? '' : 's'}`}</span>
          {noStrongMatch && <p className="inline-notice search-notice" role="status">No strong matches for this question. These are the closest passages; try naming the service or the symptom.</p>}
          <ol className="results">
            {(noStrongMatch ? weak : strong).map(r => <ResultItem key={r.chunkId} result={r} />)}
          </ol>
          {!noStrongMatch && weak.length > 0 && (
            <div className="weak-results">
              <button type="button" className="text-button" aria-expanded={showWeak} aria-controls="weak-results" onClick={() => setShowWeak(value => !value)}>
                {showWeak ? 'Hide' : 'Show'} {weak.length} lower-relevance passage{weak.length === 1 ? '' : 's'}
              </button>
              {showWeak && <ol id="weak-results" className="results results-weak">{weak.map(r => <ResultItem key={r.chunkId} result={r} />)}</ol>}
            </div>
          )}
        </div>
      )}
    </section>
  )
}
