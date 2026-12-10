import type { SearchResult } from './types'

/** Passages scoring below this are shown as lower relevance. */
export const relevanceFloor = 0.7
/** Passages this far below the best score are also shown as lower relevance. */
export const relevanceGap = 0.15
/** Passages longer than this are collapsed with a "Show more" toggle. */
export const passagePreviewLength = 600

/** Splits results into strong and weaker matches. Results without a score count as strong. */
export function splitByRelevance(results: SearchResult[]): { strong: SearchResult[]; weak: SearchResult[] } {
  const scores = results.map(r => r.score).filter((s): s is number => s !== null)
  const best = scores.length ? Math.max(...scores) : null
  const isWeak = (r: SearchResult) => r.score !== null && best !== null && (r.score < relevanceFloor || r.score < best - relevanceGap)
  return { strong: results.filter(r => !isWeak(r)), weak: results.filter(isWeak) }
}
