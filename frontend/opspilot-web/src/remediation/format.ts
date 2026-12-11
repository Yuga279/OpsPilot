import * as React from 'react'
import { RemediationApiError } from './api'

export const actionNames: Record<string, string> = {
  RestartService: 'Restart service',
  ScaleDeployment: 'Scale deployment',
  RollbackDeployment: 'Roll back deployment',
}

export const metricNames: Record<string, string> = {
  errorRatePercent: 'Error rate (%)',
  p95Ms: 'p95 latency (ms)',
  poolUtilizationPercent: 'DB pool utilization (%)',
}

const problemMessages: Record<string, string> = {
  'idempotency-key-required': 'The request could not be identified as unique. Reload the page and try again.',
  'no-proposal': 'The latest investigation has no remediation proposal to request.',
  'invalid-transition': 'The incident\'s current status does not allow this step.',
  'investigation-active': 'An investigation is still running for this incident. Wait for it to finish.',
  'attempts-exhausted': 'The maximum number of remediation attempts has been used for this incident.',
  'requester-cannot-decide': 'You requested this action; another approver must decide.',
  'hash-mismatch': 'The action changed after you opened this page. Reload to review the current action before deciding.',
  'approval-decided': 'This approval has already been decided differently.',
  'approval-expired': 'This approval has expired.',
  'approval-invalidated': 'This approval was replaced by a newer plan version and can no longer be decided.',
  'justification-required': 'A comment is required to approve this action.',
}

/** Readable text for a failed remediation call. `policy-violation` details are returned by `violationsOf`. */
export function describeError(error: unknown, fallback: string): string {
  if (error instanceof RemediationApiError) {
    const known = problemMessages[error.code] ?? Object.entries(problemMessages).find(([code]) => error.mentions(code))?.[1]
    if (known) return known
    if (error.code === 'policy-violation' || error.mentions('policy-violation')) return 'Policy refused this action.'
    if (error.status === 403) return 'Your role is not allowed to do this.'
    if (error.status === 404) return 'This item was not found.'
    if (error.status === 429) return 'Too many requests. Wait a minute, then try again.'
    return fallback
  }
  return 'Network error. Try again; the request will not be duplicated.'
}

export function violationsOf(error: unknown): string[] {
  return error instanceof RemediationApiError && (error.code === 'policy-violation' || error.mentions('policy-violation')) ? error.violations : []
}

/** First 12 characters of an action hash. */
export function fingerprint(hash: string): string {
  return hash.slice(0, 12)
}

/** `mm:ss`, or null once the time has passed. */
export function formatCountdown(expiresAtUtc: string, now: number): string | null {
  const remaining = Math.ceil((new Date(expiresAtUtc).getTime() - now) / 1000)
  if (!(remaining > 0)) return null
  const minutes = Math.floor(remaining / 60)
  const seconds = remaining % 60
  return `${String(minutes).padStart(2, '0')}:${String(seconds).padStart(2, '0')}`
}

/** Current time in ms, refreshed every second while `active`. */
export function useNow(active = true): number {
  const [now, setNow] = React.useState(() => Date.now())
  React.useEffect(() => {
    if (!active) return
    const handle = setInterval(() => setNow(Date.now()), 1000)
    return () => clearInterval(handle)
  }, [active])
  return now
}

export function incidentLink(id: string) { return `#incidents/${encodeURIComponent(id)}` }
