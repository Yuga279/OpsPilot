import { fingerprint, formatCountdown } from './format'
import type { Params, RiskLevel } from './types'

export function Countdown({ expiresAtUtc, now }: { expiresAtUtc: string, now: number }) {
  const text = formatCountdown(expiresAtUtc, now)
  return text
    ? <span className="remediation-countdown" role="timer" aria-label={`Expires in ${text}`}>{text}</span>
    : <span className="remediation-countdown remediation-countdown-expired">Expired</span>
}

const riskHints: Record<RiskLevel, string> = {
  R0: 'Read only', R1: 'Low risk', R2: 'Medium risk', R3: 'High risk', R4: 'Critical risk',
}

export function RiskBadge({ level }: { level: RiskLevel | null }) {
  if (!level) return <span className="remediation-badge">No risk level</span>
  return <span className={`remediation-badge remediation-risk-${level.toLowerCase()}`} title={riskHints[level]}>{level} · {riskHints[level]}</span>
}

export function StatusBadge({ status }: { status: string }) {
  return <span className={`remediation-badge remediation-status-${status.toLowerCase()}`}>{status}</span>
}

export function ParamsList({ params }: { params: Params }) {
  const entries = Object.entries(params)
  if (entries.length === 0) return <>None</>
  return <ul className="remediation-params">{entries.map(([key, value]) => <li key={key}><code>{key}</code>: {String(value)}</li>)}</ul>
}

export function Fingerprint({ hash }: { hash: string }) {
  return (
    <details className="remediation-fingerprint">
      <summary title={hash}><code>{fingerprint(hash)}</code></summary>
      <code className="remediation-hash">{hash}</code>
    </details>
  )
}
