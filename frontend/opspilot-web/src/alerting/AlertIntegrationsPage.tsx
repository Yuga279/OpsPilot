import * as React from 'react'
import { env } from '../config/env'
import {
  createAlertIntegration, listAlertIntegrations, revokeAlertIntegration, rotateAlertIntegrationKey, updateAlertIntegration,
} from '../api/client'
import type { ApiResult } from '../api/client'
import type {
  AlertIntegration, AlertIntegrationFormat, AlertIntegrationWithKey, IncidentEnvironment, IncidentSeverity,
} from '../api/types'
import { formatDateTime, formatRelative } from '../format'
import { incidentEnvironments, incidentSeverities } from '../incidents/constants'
import { snippetsFor } from './snippets'

const formats: AlertIntegrationFormat[] = ['Alertmanager', 'Generic']

function CopyButton({ text, label }: { text: string; label: string }) {
  const [copied, setCopied] = React.useState(false)
  async function copy() {
    try {
      await navigator.clipboard.writeText(text)
      setCopied(true)
      window.setTimeout(() => setCopied(false), 2000)
    } catch {
      setCopied(false)
    }
  }
  return <button type="button" className="ghost-button" aria-label={label} onClick={() => void copy()}>{copied ? 'Copied' : 'Copy'}</button>
}

/** Shows the plaintext key once. The key lives only in this component's props and is dropped on dismiss. */
function KeyPanel({ result, onDismiss }: { result: AlertIntegrationWithKey; onDismiss: () => void }) {
  const { integration, key } = result
  return (
    <section className="detail-card" role="dialog" aria-modal="false" aria-labelledby="key-panel-title">
      <div className="section-title"><h2 id="key-panel-title">Key for {integration.name}</h2></div>
      <p className="inline-notice" role="alert"><strong>This key is shown only once.</strong> Copy it now and store it somewhere safe. You can rotate it later, but it cannot be displayed again.</p>
      <div className="label-row"><code className="mono" data-testid="integration-key">{key}</code><CopyButton text={key} label="Copy key" /></div>
      {snippetsFor(integration, env.apiBaseUrl, key).map(snippet => (
        <div key={snippet.title}>
          <div className="label-row"><h3>{snippet.title}</h3><CopyButton text={snippet.text} label={`Copy ${snippet.title} configuration`} /></div>
          <pre className="mono" aria-label={`${snippet.title} configuration`}>{snippet.text}</pre>
        </div>
      ))}
      <div className="form-actions"><button type="button" className="primary-button" onClick={onDismiss}>I have saved the key</button></div>
    </section>
  )
}

function describe(result: Extract<ApiResult<unknown>, { ok: false }>, fallback: string): string {
  if (result.status === 409) return result.detail ?? 'An integration with that name already exists.'
  return result.detail ?? fallback
}

export function AlertIntegrationsPage() {
  const [items, setItems] = React.useState<AlertIntegration[] | null>(null)
  const [loadError, setLoadError] = React.useState('')
  const [reload, setReload] = React.useState(0)
  const [actionError, setActionError] = React.useState('')
  const [busy, setBusy] = React.useState<string | null>(null)
  const [keyResult, setKeyResult] = React.useState<AlertIntegrationWithKey | null>(null)

  const [name, setName] = React.useState('')
  const [format, setFormat] = React.useState<AlertIntegrationFormat>('Alertmanager')
  const [severity, setSeverity] = React.useState<IncidentSeverity>('High')
  const [environment, setEnvironment] = React.useState<IncidentEnvironment>('Production')
  const [serviceLabel, setServiceLabel] = React.useState('service')
  const [formError, setFormError] = React.useState('')
  const [creating, setCreating] = React.useState(false)

  React.useEffect(() => {
    const controller = new AbortController()
    listAlertIntegrations(controller.signal).then(result => {
      if (controller.signal.aborted) return
      if (result.ok) { setItems(result.value); setLoadError('') }
      else setLoadError(result.status === 403 ? 'Only Admins can manage alert integrations.' : 'Unable to load alert integrations.')
    }).catch(() => {
      if (!controller.signal.aborted) setLoadError('Unable to load alert integrations.')
    })
    return () => controller.abort()
  }, [reload])

  function replaceItem(updated: AlertIntegration) {
    setItems(current => (current ?? []).map(item => item.id === updated.id ? updated : item))
  }

  async function create(event: React.FormEvent) {
    event.preventDefault()
    if (!name.trim()) { setFormError('Enter a name for the integration.'); return }
    setCreating(true)
    setFormError('')
    try {
      const result = await createAlertIntegration({
        name: name.trim(), format, defaultSeverity: severity, defaultEnvironment: environment,
        serviceLabel: serviceLabel.trim() || undefined,
      })
      if (!result.ok) { setFormError(describe(result, 'Unable to create the integration.')); return }
      setKeyResult(result.value)
      setItems(current => [...(current ?? []), result.value.integration])
      setName('')
    } catch {
      setFormError('Unable to reach the OpsPilot API.')
    } finally {
      setCreating(false)
    }
  }

  async function run(id: string, action: () => Promise<void>) {
    setBusy(id)
    setActionError('')
    try { await action() } catch { setActionError('Unable to reach the OpsPilot API.') } finally { setBusy(null) }
  }

  const rotate = (item: AlertIntegration) => {
    if (!window.confirm(`Rotate the key for "${item.name}"? The current key stops working immediately.`)) return
    void run(item.id, async () => {
      const result = await rotateAlertIntegrationKey(item.id)
      if (!result.ok) { setActionError(describe(result, 'Unable to rotate the key.')); return }
      replaceItem(result.value.integration)
      setKeyResult(result.value)
    })
  }

  const revoke = (item: AlertIntegration) => {
    if (!window.confirm(`Revoke "${item.name}"? Its key stops working and it cannot be re-activated.`)) return
    void run(item.id, async () => {
      const result = await revokeAlertIntegration(item.id)
      if (!result.ok) { setActionError(describe(result, 'Unable to revoke the integration.')); return }
      setReload(value => value + 1)
    })
  }

  const toggle = (item: AlertIntegration) => void run(item.id, async () => {
    const result = await updateAlertIntegration(item.id, { active: !item.active })
    if (!result.ok) { setActionError(describe(result, 'Unable to update the integration.')); return }
    replaceItem(result.value)
  })

  return (
    <section className="content" aria-labelledby="alert-integrations-title">
      <div className="page-heading">
        <div><p className="eyebrow">ADMINISTRATION / ALERTING</p><h1 id="alert-integrations-title">Alert integrations</h1><p className="page-description">Connect Alertmanager, Grafana or any webhook sender so firing alerts open incidents automatically.</p></div>
      </div>
      {keyResult && <KeyPanel result={keyResult} onDismiss={() => setKeyResult(null)} />}
      <form className="incident-form" onSubmit={event => void create(event)} aria-label="New integration" noValidate>
        <div className="form-section-heading"><h2>New integration</h2></div>
        <div className="form-grid">
          <label>Name<input value={name} maxLength={100} aria-invalid={Boolean(formError)} onChange={event => { setName(event.target.value); setFormError('') }} /></label>
          <label>Format<select value={format} onChange={event => setFormat(event.target.value as AlertIntegrationFormat)}>{formats.map(value => <option key={value} value={value}>{value}</option>)}</select></label>
          <label>Default severity<select value={severity} onChange={event => setSeverity(event.target.value as IncidentSeverity)}>{incidentSeverities.map(value => <option key={value} value={value}>{value}</option>)}</select></label>
          <label>Default environment<select value={environment} onChange={event => setEnvironment(event.target.value as IncidentEnvironment)}>{incidentEnvironments.map(value => <option key={value} value={value}>{value}</option>)}</select></label>
          <label>Service label<input value={serviceLabel} maxLength={100} onChange={event => setServiceLabel(event.target.value)} /></label>
        </div>
        {formError && <p className="form-error" role="alert">{formError}</p>}
        <div className="form-actions"><button type="submit" className="primary-button" disabled={creating}>{creating && <span className="spinner spinner-light" />}Create integration</button></div>
      </form>
      {actionError && <div className="inline-alert" role="alert">{actionError}</div>}
      {loadError && <div className="inline-alert" role="alert"><span>{loadError}</span><button type="button" className="text-button" onClick={() => setReload(value => value + 1)}>Try again</button></div>}
      {!items && !loadError && <p role="status" className="loading-state"><span className="spinner" />Loading integrations…</p>}
      {items && items.length === 0 && (
        <div className="empty-state"><strong>No alert integrations yet</strong><p>Create one above to get an ingest URL and key.</p></div>
      )}
      {items && items.length > 0 && (
        <div className="doc-table-wrap">
          <table className="doc-table">
            <thead><tr><th>Name</th><th>Format</th><th>Key</th><th>Defaults</th><th>State</th><th>Last used</th><th>Actions</th></tr></thead>
            <tbody>
              {items.map(item => {
                const revoked = Boolean(item.revokedAtUtc)
                return (
                  <tr key={item.id}>
                    <td>{item.name}</td>
                    <td>{item.format}</td>
                    <td><code className="mono">opsk_{item.keyPrefix}_…</code></td>
                    <td>{item.defaultSeverity} · {item.defaultEnvironment} · label “{item.serviceLabel}”</td>
                    <td>{revoked
                      ? <span className="badge badge-deleted" title={formatDateTime(item.revokedAtUtc!)}>Revoked</span>
                      : <span className={`badge ${item.active ? 'badge-indexed' : 'badge-pending'}`}>{item.active ? 'Active' : 'Inactive'}</span>}</td>
                    <td>{item.lastUsedAtUtc ? <time dateTime={item.lastUsedAtUtc} title={formatDateTime(item.lastUsedAtUtc)}>{formatRelative(item.lastUsedAtUtc)}</time> : 'Never'}</td>
                    <td>
                      <div className="actions">
                        <button type="button" className="ghost-button" disabled={busy === item.id || revoked} onClick={() => rotate(item)} aria-label={`Rotate key for ${item.name}`}>Rotate key</button>
                        {!revoked && <button type="button" className="ghost-button" disabled={busy === item.id} onClick={() => toggle(item)} aria-label={`${item.active ? 'Deactivate' : 'Activate'} ${item.name}`}>{item.active ? 'Deactivate' : 'Activate'}</button>}
                        {!revoked && <button type="button" className="ghost-button" disabled={busy === item.id} onClick={() => revoke(item)} aria-label={`Revoke ${item.name}`}>Revoke</button>}
                      </div>
                    </td>
                  </tr>
                )
              })}
            </tbody>
          </table>
        </div>
      )}
    </section>
  )
}
