import type { MouseEvent } from 'react'
import { evidenceAnchor } from './anchors'
import type { HypothesisResponse } from './types'

function jumpTo(event: MouseEvent<HTMLAnchorElement>, id: string) {
  // The app uses hash routing, so a plain #fragment link would navigate away from the incident.
  event.preventDefault()
  const target = document.getElementById(evidenceAnchor(id))
  if (!target) return
  target.scrollIntoView?.({ behavior: 'smooth', block: 'center' })
  target.focus({ preventScroll: true })
}

function excerpt(text: string): string {
  const trimmed = text.trim()
  return trimmed.length > 280 ? `${trimmed.slice(0, 277)}…` : trimmed
}

interface Props {
  items: HypothesisResponse[] | null
  loading: boolean
  error: string
  evidenceIds: Set<string>
}

export function HypothesesView({ items, loading, error, evidenceIds }: Props) {
  if (loading && !items) return <p role="status" className="investigation-muted">Loading hypotheses…</p>
  if (error) return <p className="investigation-alert" role="alert">{error}</p>
  if (!items || items.length === 0) return <p className="investigation-muted">No hypotheses were produced.</p>

  return (
    <ol className="investigation-hypotheses">
      {[...items].sort((a, b) => a.rank - b.rank).map(h => {
        const percent = Math.round(Math.min(1, Math.max(0, h.confidence)) * 100)
        const unverified = h.status === 'Unverified'
        return (
          <li key={h.id} className="investigation-hypothesis">
            <header>
              <span className="investigation-rank" aria-label={`Rank ${h.rank}`}>#{h.rank}</span>
              <h4>{h.title}</h4>
              <span className={`investigation-badge ${unverified ? 'investigation-badge-unverified' : 'investigation-badge-supported'}`}>{h.status}</span>
            </header>
            {unverified && (
              <p className="investigation-notice investigation-notice-warning">
                Unverified: none of the evidence cited for this hypothesis could be confirmed for this investigation. Treat it as a lead to check, not a conclusion.
              </p>
            )}
            <p>{h.statement}</p>
            <div className="investigation-confidence">
              <span>Confidence</span>
              <div className="investigation-bar" aria-hidden="true"><div style={{ width: `${percent}%` }} /></div>
              <strong>{percent}%</strong>
            </div>

            <h5>Supporting evidence</h5>
            {h.supportingEvidenceIds.length === 0 ? <p className="investigation-muted">None cited.</p> : (
              <ul className="investigation-links">
                {h.supportingEvidenceIds.map((id, i) => (
                  <li key={id}>
                    {evidenceIds.has(id)
                      ? <a href={`#${evidenceAnchor(id)}`} onClick={e => jumpTo(e, id)}>Evidence {i + 1}</a>
                      : <span className="investigation-muted">Evidence {i + 1} (not available)</span>}
                  </li>
                ))}
              </ul>
            )}

            <h5>Cited passages</h5>
            {h.citations.length === 0 ? <p className="investigation-muted">No runbook passages cited.</p> : (
              <ul className="investigation-citations">
                {h.citations.map(c => (
                  <li key={c.chunkId}>
                    <a href={`#knowledge/${encodeURIComponent(c.documentId)}`}>{c.documentTitle}</a>
                    {c.headingPath && <span className="investigation-muted"> · {c.headingPath}</span>}
                    <blockquote>{excerpt(c.text)}</blockquote>
                  </li>
                ))}
              </ul>
            )}
          </li>
        )
      })}
    </ol>
  )
}
