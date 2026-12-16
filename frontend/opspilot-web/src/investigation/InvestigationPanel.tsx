import './investigation.css'
import * as React from 'react'
import type { Me } from '../api/types'
import { cancelTask, InvestigationApiError, listEvidence, listHypotheses, listInvestigations, startInvestigation } from './api'
import { EvidenceView } from './EvidenceView'
import { HypothesesView } from './HypothesesView'
import { ProgressPanel } from './ProgressPanel'
import { ProposalCard } from './ProposalCard'
import { isActive } from './types'
import type { EvidenceResponse, HypothesisResponse, TaskResponse } from './types'
import type { RemediationSnapshot } from '../remediation/progress'
import { useTaskEvents } from './useTaskEvents'

const startableStatuses = ['New', 'Triaging', 'Failed', 'Investigating']

interface Props {
  incidentId: string
  incidentStatus: string
  me: Me
  /** Called once when a task that was active reaches a terminal state, so the page can refresh the incident. */
  onTaskFinished?: () => void
  /** The Remediation section's latest state, for the remediation rows of the Progress panel. */
  remediation?: RemediationSnapshot | null
}

export function InvestigationPanel({ incidentId, incidentStatus, me, onTaskFinished, remediation = null }: Props) {
  const [taskState, setTaskState] = React.useState<{ incidentId: string, items: TaskResponse[] } | null>(null)
  const tasks = taskState?.incidentId === incidentId ? taskState.items : null
  const setTasks = React.useCallback((update: (prev: TaskResponse[] | null) => TaskResponse[] | null) => {
    setTaskState(prev => {
      const next = update(prev?.incidentId === incidentId ? prev.items : null)
      return next ? { incidentId, items: next } : null
    })
  }, [incidentId])
  const [loadError, setLoadError] = React.useState('')
  const [starting, setStarting] = React.useState(false)
  const [startError, setStartError] = React.useState('')
  const [cancelling, setCancelling] = React.useState(false)
  const [cancelError, setCancelError] = React.useState('')
  const [evidenceState, setEvidenceState] = React.useState<{ taskId: string, items: EvidenceResponse[] } | null>(null)
  const [evidenceError, setEvidenceError] = React.useState('')
  const [hypothesesState, setHypothesesState] = React.useState<{ taskId: string, items: HypothesisResponse[] } | null>(null)
  const [hypothesesError, setHypothesesError] = React.useState('')
  // Reused only after a network error so a retried click cannot create a second task.
  const keyRef = React.useRef<string | null>(null)

  const loadTasks = React.useCallback(async () => {
    try {
      const result = await listInvestigations(incidentId)
      setTasks(() => result.items)
      setLoadError('')
    } catch {
      setLoadError('Unable to load investigations.')
    }
  }, [incidentId, setTasks])

  React.useEffect(() => {
    let cancelled = false
    listInvestigations(incidentId)
      .then(result => { if (!cancelled) { setTasks(() => result.items); setLoadError('') } })
      .catch(() => { if (!cancelled) setLoadError('Unable to load investigations.') })
    return () => { cancelled = true }
  }, [incidentId, setTasks])

  const latest = tasks?.[0] ?? null
  const latestId = latest?.id ?? null
  const active = latest ? isActive(latest.status) : false

  const knownRef = React.useRef<TaskResponse[] | null>(null)
  React.useEffect(() => { knownRef.current = tasks })
  const finishedRef = React.useRef(onTaskFinished)
  React.useEffect(() => { finishedRef.current = onTaskFinished })
  const replaceTask = React.useCallback((task: TaskResponse) => {
    const before = knownRef.current?.find(item => item.id === task.id)
    setTasks(prev => prev ? prev.map(item => item.id === task.id ? task : item) : prev)
    if (before && isActive(before.status) && !isActive(task.status)) finishedRef.current?.()
  }, [setTasks])
  const { events, state } = useTaskEvents(latestId, { onTask: replaceTask })

  const evidenceEvents = events.filter(event => event.type === 'EvidenceCollected').length
  const latestStatus = latest?.status ?? null
  const succeeded = latestStatus === 'Succeeded'

  React.useEffect(() => {
    if (!latestId || (isActive(latestStatus ?? 'Queued') && evidenceEvents === 0)) return
    let cancelled = false
    listEvidence(incidentId, latestId)
      .then(result => { if (!cancelled) { setEvidenceState({ taskId: latestId, items: result.items }); setEvidenceError('') } })
      .catch(() => { if (!cancelled) setEvidenceError('Unable to load evidence.') })
    return () => { cancelled = true }
  }, [incidentId, latestId, latestStatus, evidenceEvents])

  React.useEffect(() => {
    if (!latestId || !succeeded) return
    let cancelled = false
    listHypotheses(incidentId, latestId)
      .then(result => { if (!cancelled) { setHypothesesState({ taskId: latestId, items: result.items }); setHypothesesError('') } })
      .catch(() => { if (!cancelled) setHypothesesError('Unable to load hypotheses.') })
    return () => { cancelled = true }
  }, [incidentId, latestId, succeeded])

  const canStartRole = me.role !== 'Viewer'
  const statusAllows = startableStatuses.includes(incidentStatus)
  const canStart = canStartRole && statusAllows && !active && !starting && tasks !== null

  async function start() {
    setStartError('')
    setStarting(true)
    keyRef.current ??= crypto.randomUUID()
    try {
      const task = await startInvestigation(incidentId, keyRef.current)
      keyRef.current = null
      setTasks(prev => [task, ...(prev ?? []).filter(item => item.id !== task.id)])
    } catch (error) {
      if (error instanceof InvestigationApiError) {
        // Keep the key on a lost race: retrying the same click stays idempotent.
        const raced = error.status === 409 && error.mentions('concurrency-conflict')
        if (!raced) keyRef.current = null
        if (raced) {
          setStartError('Could not start right now — try again.')
        } else if (error.status === 409 && error.mentions('invalid-transition')) {
          setStartError('This incident\'s current status does not allow an investigation.')
        } else if (error.status === 409 && error.mentions('investigation-active')) {
          setStartError('An investigation is already running for this incident.')
          void loadTasks()
        } else if (error.status === 429) setStartError('Too many investigations were started. Wait a minute, then try again.')
        else if (error.status === 403) setStartError('Your role is not allowed to start investigations.')
        else setStartError('Unable to start the investigation. Try again.')
      } else {
        setStartError('Network error. Try again; the request will not be duplicated.')
      }
    } finally {
      setStarting(false)
    }
  }

  async function cancel() {
    if (!latest) return
    setCancelError('')
    setCancelling(true)
    try {
      try {
        replaceTask(await cancelTask(latest.id))
      } catch (first) {
        // A lost race with an event write is retried once.
        if (first instanceof InvestigationApiError && first.status === 409 && first.mentions('concurrency-conflict')) {
          replaceTask(await cancelTask(latest.id))
        } else throw first
      }
    } catch (error) {
      if (error instanceof InvestigationApiError && error.status === 409 && error.mentions('task-terminal')) {
        setCancelError('The investigation has already finished.')
        void loadTasks()
      } else if (error instanceof InvestigationApiError && error.status === 409) {
        setCancelError('Could not cancel right now — try again.')
      } else setCancelError('Unable to cancel the investigation. Try again.')
    } finally {
      setCancelling(false)
    }
  }

  const evidence = evidenceState?.taskId === latestId ? evidenceState.items : null
  const hypotheses = hypothesesState?.taskId === latestId ? hypothesesState.items : null
  const evidenceIds = React.useMemo(() => new Set((evidence ?? []).map(item => item.id)), [evidence])
  const hint = !canStartRole
    ? 'Viewers can see investigations but cannot start them.'
    : !statusAllows ? `Investigations cannot be started while the incident is ${incidentStatus}.`
    : active ? 'An investigation is already in progress.' : ''

  return (
    <section className="investigation-panel" aria-labelledby="investigation-title">
      <div className="investigation-header">
        <div>
          <h2 id="investigation-title">Investigation</h2>
          <p className="investigation-muted">An AI agent gathers evidence and runbook knowledge, then ranks likely causes. Findings are suggestions, not facts.</p>
        </div>
        {canStartRole && (
          <button type="button" className="investigation-button" disabled={!canStart} onClick={() => void start()}>
            {starting ? 'Starting…' : latest && !active ? 'Start new investigation' : 'Start investigation'}
          </button>
        )}
      </div>
      {hint && <p className="investigation-muted" role="status">{hint}</p>}
      {startError && <p className="investigation-alert" role="alert">{startError}</p>}

      {tasks === null && !loadError && <p role="status" className="investigation-muted">Loading investigations…</p>}
      {loadError && (
        <p className="investigation-alert" role="alert">{loadError} <button type="button" className="investigation-link-button" onClick={() => void loadTasks()}>Retry</button></p>
      )}
      {tasks && tasks.length === 0 && <p className="investigation-empty">No investigation has been run for this incident yet.</p>}

      {latest && (
        <>
          <ProgressPanel
            task={latest}
            events={events}
            remediation={remediation}
            streamState={state}
            canCancel={canStartRole}
            cancelling={cancelling}
            cancelError={cancelError}
            onCancel={() => void cancel()}
          />
          {latest.triage && (
            <section className="investigation-section" aria-labelledby="investigation-triage">
              <h3 id="investigation-triage">Triage</h3>
              <p><strong>{latest.triage.category}</strong> · severity assessment {latest.triage.severityAssessment}</p>
              <p>{latest.triage.summary}</p>
              {latest.triage.suspectedServices.length > 0 && <p className="investigation-muted">Suspected services: {latest.triage.suspectedServices.join(', ')}</p>}
            </section>
          )}
          {succeeded && (
            <section className="investigation-section" aria-labelledby="investigation-hypotheses">
              <h3 id="investigation-hypotheses">Hypotheses</h3>
              <HypothesesView items={hypotheses} loading={!hypothesesError} error={hypothesesError} evidenceIds={evidenceIds} />
            </section>
          )}
          {succeeded && (
            <section className="investigation-section" aria-labelledby="investigation-proposal">
              <h3 id="investigation-proposal">Proposed action</h3>
              <ProposalCard proposal={latest.proposal} rejected={latest.proposalRejected} />
            </section>
          )}
          {(!active || evidenceEvents > 0) && (
            <section className="investigation-section" aria-labelledby="investigation-evidence">
              <h3 id="investigation-evidence">Evidence</h3>
              <EvidenceView items={evidence} loading={!evidenceError} error={evidenceError} />
            </section>
          )}
        </>
      )}
    </section>
  )
}
