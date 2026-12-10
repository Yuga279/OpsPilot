import * as React from 'react'
import { api, readProblem } from '../api/client'
import type { Incident, Service } from '../api/types'
import { incidentEnvironments, incidentSeverities } from './constants'

const titleLimit = 200
const descriptionLimit = 10000

export function IncidentCreatePage() {
  const [services, setServices] = React.useState<Service[] | null>(null)
  const [serviceError, setServiceError] = React.useState('')
  const [error, setError] = React.useState('')
  const [fieldErrors, setFieldErrors] = React.useState<Record<string, string>>({})
  const [submitting, setSubmitting] = React.useState(false)
  const [title, setTitle] = React.useState('')
  const [description, setDescription] = React.useState('')
  const errorRef = React.useRef<HTMLDivElement>(null)

  React.useEffect(() => {
    let active = true
    void api<Service[]>('/api/services').then(({ response, value }) => {
      if (!response.ok) throw new Error('Unable to load services.')
      if (active) setServices(value)
    }).catch(() => {
      if (active) {
        setServices([])
        setServiceError('The service list could not be loaded. You can still create an incident without assigning a service.')
      }
    })
    return () => { active = false }
  }, [])

  React.useEffect(() => {
    if (error) errorRef.current?.focus()
  }, [error])

  async function submit(event: React.FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (submitting) return
    if (!title.trim()) {
      setFieldErrors({ title: 'Enter a title that describes the disruption.' })
      return
    }
    const form = new FormData(event.currentTarget)
    const body = {
      title: title.trim(),
      description: description.trim() || null,
      severity: String(form.get('severity')),
      environment: String(form.get('environment')),
      serviceId: String(form.get('service') || '') || null,
    }
    setSubmitting(true)
    setError('')
    setFieldErrors({})
    try {
      const { response, value } = await api<Incident>('/api/incidents', { method: 'POST', body: JSON.stringify(body) })
      if (response.ok) { window.location.hash = `#incidents/${value.id}`; return }
      const problem = readProblem(value)
      setFieldErrors(problem.fieldErrors)
      setError(problem.detail
        ? `Could not create incident. ${problem.detail}`
        : response.status === 403
          ? 'You do not have permission to create incidents.'
          : 'Could not create incident. Review the fields and try again.')
    } catch {
      setError('Unable to reach the OpsPilot API. Your incident was not submitted.')
    } finally {
      setSubmitting(false)
    }
  }

  return (
    <section className="content" aria-labelledby="create-title">
      <div className="page-heading">
        <div><p className="eyebrow">INCIDENT RESPONSE / NEW</p><h1 id="create-title">Create incident</h1><p className="page-description">Capture the key details so your team can respond quickly.</p></div>
        <a className="back-link" href="#incidents">← <span>Back to incidents</span></a>
      </div>
      {error && <div ref={errorRef} tabIndex={-1} role="alert" className="inline-alert">{error}</div>}
      <form className="incident-form" noValidate onSubmit={event => void submit(event)}>
        <div className="form-section-heading"><div><h2>Incident details</h2><p>Only the title is required. You can refine the rest as the response progresses.</p></div></div>
        <label>
          <span className="label-row">Title <span className="required-label">Required</span></span>
          <input name="title" required maxLength={titleLimit} value={title} autoFocus onChange={event => { setTitle(event.target.value); if (fieldErrors.title) setFieldErrors({ ...fieldErrors, title: '' }) }} placeholder="e.g. Elevated payment processing errors" aria-invalid={Boolean(fieldErrors.title)} aria-describedby="title-help" />
          <span id="title-help" className="field-footer">
            {fieldErrors.title ? <small className="field-error">{fieldErrors.title}</small> : <small className="field-hint">A short summary responders will recognise at a glance.</small>}
            <small className="char-count">{title.length}/{titleLimit}</small>
          </span>
        </label>
        <label>
          <span className="label-row">Description <span className="optional-label">Optional</span></span>
          <textarea name="description" maxLength={descriptionLimit} value={description} onChange={event => setDescription(event.target.value)} placeholder="Describe what is happening, who is affected, and when it started." aria-invalid={Boolean(fieldErrors.description)} />
          {fieldErrors.description && <small className="field-error">{fieldErrors.description}</small>}
        </label>
        <div className="form-grid">
          <label>Severity
            <select name="severity" defaultValue="Medium">{incidentSeverities.map(value => <option key={value}>{value}</option>)}</select>
          </label>
          <label>Environment
            <select name="environment" defaultValue="Production">{incidentEnvironments.map(value => <option key={value}>{value}</option>)}</select>
          </label>
          <label>Service
            <select name="service" defaultValue="" disabled={services === null}>
              <option value="">{services === null ? 'Loading services…' : 'Unassigned'}</option>
              {services?.map(service => <option value={service.id} key={service.id}>{service.name}</option>)}
            </select>
            {serviceError && <small className="field-hint" role="status">{serviceError}</small>}
          </label>
        </div>
        <div className="form-actions">
          <a className="secondary-link" href="#incidents">Cancel</a>
          <button className="primary-button" type="submit" disabled={submitting}>{submitting && <span className="spinner spinner-light" />}{submitting ? 'Creating…' : 'Create incident'}</button>
        </div>
      </form>
    </section>
  )
}
