import { deriveRemediationSteps, remediationSteps } from '../remediation/progress'
import type { RemediationSnapshot } from '../remediation/progress'
import { agentSteps, isActive } from './types'
import type { InvestigationEventResponse, TaskResponse } from './types'
import type { StreamState } from './useTaskEvents'
import { deriveStepStates, describeEvent, effectiveStatus, errorText, stepLabel } from './progress'
import type { StepState } from './progress'

const stateText: Record<StepState, string> = {
  pending: 'Pending',
  running: 'Running',
  done: 'Done',
  failed: 'Failed',
}

const streamText: Record<StreamState, string> = {
  idle: '',
  connecting: 'Connecting to live updates…',
  live: 'Live updates connected.',
  reconnecting: 'Connection lost. Reconnecting…',
  polling: 'Live stream unavailable. Checking for updates every 2 seconds.',
  ended: 'Updates complete.',
}

function time(value: string): string {
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? value : date.toLocaleTimeString()
}

// The app routes on the URL hash, so scroll to the section instead of linking to its id.
function goToRemediation() {
  const heading = document.getElementById('remediation-title')
  if (!heading) return
  heading.scrollIntoView({ behavior: 'smooth', block: 'start' })
  heading.setAttribute('tabindex', '-1')
  heading.focus({ preventScroll: true })
}

interface Props {
  task: TaskResponse
  events: InvestigationEventResponse[]
  /** The Remediation section's latest state; null until it has loaded. */
  remediation?: RemediationSnapshot | null
  streamState: StreamState
  canCancel: boolean
  cancelling: boolean
  cancelError: string
  onCancel: () => void
}

export function ProgressPanel({ task, events, remediation = null, streamState, canCancel, cancelling, cancelError, onCancel }: Props) {
  const status = effectiveStatus(task, events.length)
  const active = isActive(task.status)
  const steps = deriveStepStates(events, task)
  const later = deriveRemediationSteps(remediation, task.id)
  const fallback = task.fallbackUsed || events.some(event => event.type === 'ModelFallback')
  const statusClass = status.toLowerCase()

  return (
    <section className="investigation-progress" aria-labelledby={`investigation-progress-${task.id}`}>
      <div className="investigation-subheading">
        <h3 id={`investigation-progress-${task.id}`}>Progress</h3>
        <span className={`investigation-badge investigation-status-${statusClass}`}>{status === 'TimedOut' ? 'Timed out' : status}</span>
        {active && canCancel && (
          task.cancellationRequested
            ? <span className="investigation-note" role="status">Cancellation requested</span>
            : <button type="button" className="investigation-button investigation-button-secondary" disabled={cancelling} onClick={onCancel}>{cancelling ? 'Cancelling…' : 'Cancel investigation'}</button>
        )}
      </div>

      {cancelError && <p className="investigation-alert" role="alert">{cancelError}</p>}

      {status === 'Failed' && (
        <div className="investigation-alert" role="alert">
          <strong>The investigation failed.</strong>
          <p>{errorText(task.errorCode)}{task.errorMessage ? ` Details: ${task.errorMessage}` : ''}</p>
          {task.errorCode && <p className="investigation-muted">Error code: <code>{task.errorCode}</code></p>}
          <p>You can start a new investigation.</p>
        </div>
      )}
      {status === 'TimedOut' && (
        <div className="investigation-alert" role="alert">
          <strong>The investigation timed out.</strong>
          <p>{errorText(task.errorCode ?? 'deadline_exceeded')}{task.errorMessage ? ` Details: ${task.errorMessage}` : ''}</p>
          <p>You can start a new investigation.</p>
        </div>
      )}
      {status === 'Cancelled' && <p className="investigation-notice" role="status">The investigation was cancelled. Partial results, if any, are shown below.</p>}
      {fallback && (
        <p className="investigation-notice investigation-notice-warning" role="status">
          The fallback AI model was used for part of this investigation. Review the findings with extra care.
        </p>
      )}

      <div aria-live="polite">
        <ol className="investigation-steps">
          {agentSteps.map(step => {
            const state = steps[step]
            return (
              <li key={step} className={`investigation-step investigation-step-${state}`} data-step={step}>
                <span className="investigation-step-icon" aria-hidden="true" />
                <span className="investigation-step-name">{stepLabel(step)}</span>
                <span className="investigation-step-state">{stateText[state]}</span>
              </li>
            )
          })}
          {remediationSteps.map(step => {
            const { state, text } = later[step]
            return (
              <li key={step} className={`investigation-step investigation-step-${state}${state === 'pending' ? ' investigation-step-later' : ''}`} data-step={step}>
                <span className="investigation-step-icon" aria-hidden="true" />
                <span className="investigation-step-name">{stepLabel(step)}</span>
                <span className="investigation-step-state">{text}</span>
              </li>
            )
          })}
        </ol>
        <p className="investigation-muted investigation-stream">
          Policy, approval, action, verification and the report follow a remediation request; details are in the Remediation section.{' '}
          <button type="button" className="investigation-link-button" onClick={goToRemediation}>Go to Remediation</button>
        </p>
        {streamText[streamState] && <p className="investigation-muted investigation-stream">{streamText[streamState]}</p>}
      </div>

      <h4 className="investigation-log-title">Event log</h4>
      {events.length === 0 ? (
        <p className="investigation-muted">{active ? 'Waiting for the first event…' : 'No events were recorded.'}</p>
      ) : (
        <ol className="investigation-log" role="log" aria-live="polite" aria-label="Investigation event log">
          {events.map(event => {
            const { label, detail } = describeEvent(event)
            return (
              <li key={event.sequence}>
                <time dateTime={event.occurredAtUtc}>{time(event.occurredAtUtc)}</time>
                <span><strong>{label}</strong>{detail && <span className="investigation-muted"> — {detail}</span>}</span>
              </li>
            )
          })}
        </ol>
      )}
    </section>
  )
}
