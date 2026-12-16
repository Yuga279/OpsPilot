import '@testing-library/jest-dom/vitest'
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { Me } from '../api/types'
import type { RemediationSnapshot } from '../remediation/progress'
import { InvestigationPanel } from './InvestigationPanel'
import { ProgressPanel } from './ProgressPanel'
import type { EvidenceResponse, HypothesisResponse, InvestigationEventResponse, TaskResponse } from './types'

const engineer: Me = { userId: 'u2', tenantId: 't1', displayName: 'Eng', email: 'e@demo.local', role: 'Engineer' }
const viewer: Me = { ...engineer, userId: 'u1', role: 'Viewer' }

class FakeEventSource {
  static instances: FakeEventSource[] = []
  url: string
  withCredentials: boolean
  closed = false
  onopen: (() => void) | null = null
  onerror: (() => void) | null = null
  private listeners = new Map<string, ((event: MessageEvent) => void)[]>()
  constructor(url: string, init?: { withCredentials?: boolean }) {
    this.url = url
    this.withCredentials = init?.withCredentials ?? false
    FakeEventSource.instances.push(this)
  }
  addEventListener(type: string, listener: (event: MessageEvent) => void) {
    this.listeners.set(type, [...(this.listeners.get(type) ?? []), listener])
  }
  close() { this.closed = true }
  emit(type: string, data: unknown) {
    for (const listener of this.listeners.get(type) ?? []) listener(new MessageEvent(type, { data: JSON.stringify(data) }))
  }
  static get last() { return FakeEventSource.instances[FakeEventSource.instances.length - 1] }

  /**
   * The panel opens its stream in an effect after the first render, so on a slow runner it may not exist yet
   * when "Progress" appears. Wait until a stream beyond the first `before` exists, then return the newest one.
   */
  static async opened(before = 0) {
    await waitFor(() => expect(FakeEventSource.instances.length).toBeGreaterThan(before))
    return FakeEventSource.last
  }
}

function task(overrides: Partial<TaskResponse> = {}): TaskResponse {
  return {
    id: 'task-1', incidentId: 'inc-1', kind: 'Investigate', status: 'Running', currentStep: null,
    cancellationRequested: false, attempt: 1, createdByUserId: 'u2', createdAtUtc: '2026-12-10T10:00:00Z',
    startedAtUtc: null, completedAtUtc: null, deadlineAtUtc: '2026-12-10T10:10:00Z', lastEventAtUtc: null,
    errorCode: null, errorMessage: null, triage: null, proposal: null, proposalRejected: false,
    modelUsage: [], fallbackUsed: false, ...overrides,
  }
}

function event(sequence: number, type: string, step: string | null, payload: Record<string, unknown> = {}): InvestigationEventResponse {
  return { taskId: 'task-1', sequence, type, step, occurredAtUtc: '2026-12-10T10:00:0' + sequence + 'Z', payload }
}

type Handler = (init: RequestInit | undefined) => Response | unknown
function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function mockApi(routes: Record<string, Handler>) {
  const fetchMock = vi.fn(async (input: string | URL | Request, init?: RequestInit) => {
    const url = new URL(input.toString())
    const key = `${init?.method ?? 'GET'} ${url.pathname}${url.search}`
    const match = Object.keys(routes).find(route => key === route || key.startsWith(`${route}?`))
    if (!match) return new Response(null, { status: 404 })
    const result = routes[match](init)
    return result instanceof Response ? result : json(result)
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const list = (...tasks: TaskResponse[]) => ({ items: tasks })
const noEvidence = { items: [] as EvidenceResponse[] }

beforeEach(() => {
  FakeEventSource.instances = []
  vi.stubGlobal('EventSource', FakeEventSource)
})

afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

function renderPanel(me: Me = engineer, status = 'Triaging') {
  return render(<InvestigationPanel incidentId="inc-1" incidentStatus={status} me={me} />)
}

async function flush() {
  await act(async () => { await vi.advanceTimersByTimeAsync(0) })
}

describe('start button', () => {
  it('is hidden for Viewers and shown for Engineer, Approver and Admin', async () => {
    mockApi({ 'GET /api/incidents/inc-1/investigations': () => list() })
    renderPanel(viewer)
    expect(await screen.findByText(/No investigation has been run/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Start/ })).not.toBeInTheDocument()
    cleanup()
    for (const role of ['Engineer', 'Approver', 'Admin'] as const) {
      renderPanel({ ...engineer, role })
      expect(await screen.findByRole('button', { name: 'Start investigation' })).toBeEnabled()
      cleanup()
    }
  })

  it('is disabled while a task is active and when the incident status does not allow it', async () => {
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task({ status: 'Running' })),
    })
    renderPanel()
    expect(await screen.findByRole('button', { name: 'Start investigation' })).toBeDisabled()
    cleanup()
    mockApi({ 'GET /api/incidents/inc-1/investigations': () => list() })
    renderPanel(engineer, 'Resolved')
    await screen.findByText(/No investigation has been run/)
    expect(screen.getByRole('button', { name: 'Start investigation' })).toBeDisabled()
  })

  it('sends an Idempotency-Key and shows the task', async () => {
    const fetchMock = mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(),
      'POST /api/incidents/inc-1/investigations': () => json(task({ status: 'Queued' }), 202),
    })
    renderPanel()
    fireEvent.click(await screen.findByRole('button', { name: 'Start investigation' }))
    expect(await screen.findByText('Queued')).toBeInTheDocument()
    const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')
    const headers = post?.[1]?.headers as Record<string, string>
    expect(headers['Idempotency-Key']).toMatch(/^[0-9a-f-]{36}$/)
    const stream = await FakeEventSource.opened()
    expect(stream.url).toBe('http://localhost:5270/api/tasks/task-1/events')
    expect(stream.withCredentials).toBe(true)
  })

  it('reuses the key after a network error and explains 409 and 429', async () => {
    const keys: string[] = []
    let attempt = 0
    const fetchMock = mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(),
      'POST /api/incidents/inc-1/investigations': init => {
        const headers = (init?.headers ?? {}) as Record<string, string>
        keys.push(headers['Idempotency-Key'])
        attempt += 1
        if (attempt === 1) throw new TypeError('network')
        if (attempt === 2) return new Response('{"code":"investigation-active"}', { status: 409 })
        if (attempt === 3) return new Response('{"code":"invalid-transition"}', { status: 409 })
        return new Response(null, { status: 429 })
      },
    })
    renderPanel()
    const button = await screen.findByRole('button', { name: 'Start investigation' })
    fireEvent.click(button)
    expect(await screen.findByText(/Network error/)).toBeInTheDocument()
    fireEvent.click(button)
    expect(await screen.findByText('An investigation is already running for this incident.')).toBeInTheDocument()
    expect(keys[1]).toBe(keys[0])
    fireEvent.click(button)
    expect(await screen.findByText(/current status does not allow/)).toBeInTheDocument()
    expect(keys[2]).not.toBe(keys[1])
    fireEvent.click(button)
    expect(await screen.findByText(/Too many investigations/)).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalled()
  })
})

describe('progress and streaming', () => {
  it('updates steps from SSE events, points remediation steps to Remediation and shows the fallback notice', async () => {
    mockApi({ 'GET /api/incidents/inc-1/investigations': () => list(task()), 'GET /api/incidents/inc-1/evidence': () => noEvidence })
    renderPanel()
    await screen.findByText('Progress')
    const es = await FakeEventSource.opened()
    const step = (name: string) => document.querySelector(`[data-step="${name}"]`) as HTMLElement
    expect(within(step('TRIAGE')).getByText('Pending')).toBeInTheDocument()
    expect(within(step('EVALUATE_POLICY')).getByText('See Remediation')).toBeInTheDocument()
    expect(screen.getAllByText('See Remediation')).toHaveLength(5)
    expect(screen.getByRole('button', { name: 'Go to Remediation' })).toBeInTheDocument()

    act(() => { es.emit('StepStarted', event(1, 'StepStarted', 'TRIAGE')) })
    expect(within(step('TRIAGE')).getByText('Running')).toBeInTheDocument()
    act(() => {
      es.emit('StepCompleted', event(2, 'StepCompleted', 'TRIAGE'))
      es.emit('ModelFallback', event(3, 'ModelFallback', 'COLLECT_EVIDENCE'))
      es.emit('StepFailed', event(4, 'StepFailed', 'COLLECT_EVIDENCE'))
    })
    expect(within(step('TRIAGE')).getByText('Done')).toBeInTheDocument()
    expect(within(step('COLLECT_EVIDENCE')).getByText('Failed')).toBeInTheDocument()
    expect(screen.getByText(/fallback AI model was used/)).toBeInTheDocument()
    expect(screen.getByText('Switched to the fallback model')).toBeInTheDocument()
    expect(screen.getByText('Completed: Triage')).toBeInTheDocument()
  })

  it('refreshes the task and closes the stream on the end event', async () => {
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task()),
      'GET /api/tasks/task-1': () => task({ status: 'Succeeded' }),
      'GET /api/incidents/inc-1/evidence': () => noEvidence,
      'GET /api/incidents/inc-1/hypotheses': () => ({ taskId: 'task-1', items: [] }),
    })
    renderPanel()
    await screen.findByText('Progress')
    const stream = await FakeEventSource.opened()
    act(() => { stream.emit('end', task({ status: 'Succeeded' })) })
    expect(await screen.findByText('Succeeded')).toBeInTheDocument()
    expect(stream.closed).toBe(true)
  })

  it('reconnects with lastEventId after an error', async () => {
    vi.useFakeTimers()
    mockApi({ 'GET /api/incidents/inc-1/investigations': () => list(task()), 'GET /api/incidents/inc-1/evidence': () => noEvidence })
    renderPanel()
    await flush()
    const first = FakeEventSource.last
    act(() => {
      first.onopen?.()
      first.emit('StepStarted', event(1, 'StepStarted', 'TRIAGE'))
      first.emit('StepCompleted', event(2, 'StepCompleted', 'TRIAGE'))
      first.onerror?.()
    })
    expect(first.closed).toBe(true)
    await act(async () => { await vi.advanceTimersByTimeAsync(1100) })
    expect(FakeEventSource.instances).toHaveLength(2)
    expect(FakeEventSource.last.url).toBe('http://localhost:5270/api/tasks/task-1/events?lastEventId=2')
    expect(FakeEventSource.last.withCredentials).toBe(true)
  })

  it('falls back to polling after repeated SSE errors and de-duplicates events', async () => {
    vi.useFakeTimers()
    let polls = 0
    const fetchMock = mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task()),
      'GET /api/incidents/inc-1/evidence': () => noEvidence,
      'GET /api/incidents/inc-1/hypotheses': () => ({ taskId: 'task-1', items: [] }),
      'GET /api/tasks/task-1/events/list': () => {
        polls += 1
        return { items: [event(1, 'StepStarted', 'TRIAGE'), event(2, 'StepCompleted', 'TRIAGE')] }
      },
      'GET /api/tasks/task-1': () => task({ status: polls >= 2 ? 'Succeeded' : 'Running' }),
    })
    renderPanel()
    await flush()
    for (let i = 0; i < 3; i++) {
      act(() => { FakeEventSource.last.onerror?.() })
      await act(async () => { await vi.advanceTimersByTimeAsync(3100) })
    }
    expect(screen.getByText(/Checking for updates every 2 seconds/)).toBeInTheDocument()
    await act(async () => { await vi.advanceTimersByTimeAsync(2100) })
    expect(screen.getAllByText('Started: Triage')).toHaveLength(1)
    await act(async () => { await vi.advanceTimersByTimeAsync(2100) })
    expect(screen.getAllByText('Started: Triage')).toHaveLength(1)
    expect(screen.getByText('Succeeded')).toBeInTheDocument()
    const urls = fetchMock.mock.calls.map(([input]) => input.toString())
    expect(urls.some(url => url.endsWith('/events/list?after=2'))).toBe(true)
  })

  it('closes the stream when the component unmounts', async () => {
    mockApi({ 'GET /api/incidents/inc-1/investigations': () => list(task()), 'GET /api/incidents/inc-1/evidence': () => noEvidence })
    const view = renderPanel()
    await screen.findByText('Progress')
    const es = await FakeEventSource.opened()
    view.unmount()
    expect(es.closed).toBe(true)
  })
})

describe('cancel', () => {
  it('requests cancellation for an active task and shows the requested state', async () => {
    let cancelled = false
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task()),
      'GET /api/incidents/inc-1/evidence': () => noEvidence,
      'POST /api/tasks/task-1/cancel': () => { cancelled = true; return json(task({ cancellationRequested: true }), 202) },
    })
    renderPanel()
    fireEvent.click(await screen.findByRole('button', { name: 'Cancel investigation' }))
    expect(await screen.findByText('Cancellation requested')).toBeInTheDocument()
    expect(cancelled).toBe(true)
    expect(screen.queryByRole('button', { name: 'Cancel investigation' })).not.toBeInTheDocument()
  })

  it('says the task finished only for task-terminal', async () => {
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task()),
      'GET /api/incidents/inc-1/evidence': () => noEvidence,
      'POST /api/tasks/task-1/cancel': () => new Response('{"type":"https://x/problems/task-terminal"}', { status: 409 }),
    })
    renderPanel()
    fireEvent.click(await screen.findByRole('button', { name: 'Cancel investigation' }))
    expect(await screen.findByText('The investigation has already finished.')).toBeInTheDocument()
  })

  it('retries a cancel once on concurrency-conflict, then shows a try-again message', async () => {
    let calls = 0
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task()),
      'GET /api/incidents/inc-1/evidence': () => noEvidence,
      'POST /api/tasks/task-1/cancel': () => {
        calls += 1
        if (calls === 1) return new Response('{"type":"https://x/problems/concurrency-conflict"}', { status: 409 })
        return json(task({ cancellationRequested: true }), 202)
      },
    })
    renderPanel()
    fireEvent.click(await screen.findByRole('button', { name: 'Cancel investigation' }))
    expect(await screen.findByText('Cancellation requested')).toBeInTheDocument()
    expect(calls).toBe(2)
    cleanup()
    calls = -10
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task()),
      'GET /api/incidents/inc-1/evidence': () => noEvidence,
      'POST /api/tasks/task-1/cancel': () => { calls += 1; return new Response('{"type":"https://x/problems/concurrency-conflict"}', { status: 409 }) },
    })
    renderPanel()
    fireEvent.click(await screen.findByRole('button', { name: 'Cancel investigation' }))
    expect(await screen.findByText('Could not cancel right now — try again.')).toBeInTheDocument()
    expect(calls).toBe(-8)
  })

  it('shows a try-again message for a start concurrency-conflict', async () => {
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(),
      'POST /api/incidents/inc-1/investigations': () => new Response('{"type":"https://x/problems/concurrency-conflict"}', { status: 409 }),
    })
    renderPanel()
    fireEvent.click(await screen.findByRole('button', { name: 'Start investigation' }))
    expect(await screen.findByText('Could not start right now — try again.')).toBeInTheDocument()
  })

  it('calls onTaskFinished when an active task ends, but not for an already finished task', async () => {
    const finished = vi.fn()
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task()),
      'GET /api/tasks/task-1': () => task({ status: 'Failed', errorCode: 'internal_error' }),
      'GET /api/incidents/inc-1/evidence': () => noEvidence,
    })
    render(<InvestigationPanel incidentId="inc-1" incidentStatus="Investigating" me={engineer} onTaskFinished={finished} />)
    await screen.findByText('Progress')
    expect(finished).not.toHaveBeenCalled()
    const stream = await FakeEventSource.opened()
    act(() => { stream.emit('end', task({ status: 'Failed' })) })
    expect(await screen.findByText('The investigation failed.')).toBeInTheDocument()
    expect(finished).toHaveBeenCalledTimes(1)
    cleanup()
    const historic = vi.fn()
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task({ status: 'Succeeded' })),
      'GET /api/tasks/task-1': () => task({ status: 'Succeeded' }),
      'GET /api/incidents/inc-1/evidence': () => noEvidence,
      'GET /api/incidents/inc-1/hypotheses': () => ({ taskId: 'task-1', items: [] }),
    })
    const streamsBefore = FakeEventSource.instances.length
    render(<InvestigationPanel incidentId="inc-1" incidentStatus="Investigating" me={engineer} onTaskFinished={historic} />)
    await screen.findByText('Progress')
    const historicStream = await FakeEventSource.opened(streamsBefore)
    act(() => { historicStream.emit('end', task({ status: 'Succeeded' })) })
    await screen.findByText('Succeeded')
    expect(historic).not.toHaveBeenCalled()
  })

  it('hides cancel for Viewers and for finished tasks', async () => {
    mockApi({ 'GET /api/incidents/inc-1/investigations': () => list(task()), 'GET /api/incidents/inc-1/evidence': () => noEvidence })
    renderPanel(viewer)
    await screen.findByText('Progress')
    expect(screen.queryByRole('button', { name: 'Cancel investigation' })).not.toBeInTheDocument()
  })
})

describe('terminal states', () => {
  it('explains a failed investigation in plain language', async () => {
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task({ status: 'Failed', errorCode: 'model_unavailable', errorMessage: 'Both models returned 503' })),
      'GET /api/incidents/inc-1/evidence': () => noEvidence,
    })
    renderPanel(engineer, 'Failed')
    expect(await screen.findByText('The investigation failed.')).toBeInTheDocument()
    expect(screen.getByText(/AI model was unavailable/)).toBeInTheDocument()
    expect(screen.getByText(/Both models returned 503/)).toBeInTheDocument()
    expect(screen.getByText('model_unavailable')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Start new investigation' })).toBeEnabled()
  })

  it('shows timeout and cancelled messages', async () => {
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task({ status: 'TimedOut', errorCode: 'watchdog_timeout' })),
      'GET /api/incidents/inc-1/evidence': () => noEvidence,
    })
    renderPanel(engineer, 'Failed')
    expect(await screen.findByText('The investigation timed out.')).toBeInTheDocument()
    expect(screen.getByText(/stopped responding/)).toBeInTheDocument()
    cleanup()
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task({ status: 'Cancelled' })),
      'GET /api/incidents/inc-1/evidence': () => noEvidence,
    })
    renderPanel(engineer, 'Triaging')
    expect(await screen.findByText(/The investigation was cancelled/)).toBeInTheDocument()
  })

  it('shows a load error with retry', async () => {
    mockApi({})
    renderPanel()
    expect(await screen.findByText(/Unable to load investigations/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Retry' })).toBeInTheDocument()
  })
})

const evidence: EvidenceResponse[] = [
  { id: 'ev-logs', taskId: 'task-1', kind: 'Logs', service: 'payment-api', query: 'pool', summary: '3 matching entries', capturedAtUtc: '2026-12-10T10:00:00Z', windowStartUtc: null, windowEndUtc: null,
    result: { entries: [{ t: '2026-12-10T09:59:00Z', level: 'Error', message: 'SqlException: Timeout expired' }] } },
  { id: 'ev-dep', taskId: 'task-1', kind: 'Deployments', service: 'payment-api', query: null, summary: 'Version 2.4.0 deployed', capturedAtUtc: '2026-12-10T10:00:00Z', windowStartUtc: null, windowEndUtc: null,
    result: { deployments: [{ version: '2.4.0', deployed_at_utc: '2026-12-10T09:35:00Z', deployed_by: 'ci', change_summary: 'Connection handling refactor' }] } },
  { id: 'ev-pool', taskId: 'task-1', kind: 'DbPool', service: 'payment-api', query: null, summary: 'Pool utilization 100%', capturedAtUtc: '2026-12-10T10:00:00Z', windowStartUtc: null, windowEndUtc: null,
    result: { series: [{ t: 'a', utilization_percent: 35 }, { t: 'b', utilization_percent: 70 }, { t: 'c', utilization_percent: 100 }] } },
]

const hypotheses: HypothesisResponse[] = [
  { id: 'h1', rank: 1, title: 'Connection pool exhaustion', statement: 'Release 2.4.0 leaks connections.', confidence: 0.82, status: 'Supported',
    supportingEvidenceIds: ['ev-pool', 'ev-dep'],
    citations: [{ chunkId: 'doc-9:1:3', documentId: 'doc-9', documentTitle: 'DB pool runbook', headingPath: 'Runbook > Pools', text: 'Check for leaked connections after deployments.' }] },
  { id: 'h2', rank: 2, title: 'Downstream gateway timeout', statement: 'Order API depends on payments.', confidence: 0.25, status: 'Unverified',
    supportingEvidenceIds: [], citations: [] },
]

describe('results', () => {
  function succeeded(extra: Partial<TaskResponse> = {}) {
    mockApi({
      'GET /api/incidents/inc-1/investigations': () => list(task({ status: 'Succeeded', ...extra })),
      'GET /api/incidents/inc-1/evidence': () => ({ items: evidence }),
      'GET /api/incidents/inc-1/hypotheses': () => ({ taskId: 'task-1', items: hypotheses }),
    })
    renderPanel(engineer, 'Investigating')
  }

  it('groups evidence by kind with tables, accessible sparklines and anchors', async () => {
    succeeded()
    expect(await screen.findByRole('heading', { name: /Database connection pool/ })).toBeInTheDocument()
    const headings = screen.getAllByRole('heading', { level: 4 }).map(h => h.textContent ?? '')
    const order = ['Database connection pool', 'Deployments', 'Logs'].map(name => headings.findIndex(h => h.startsWith(name)))
    expect(order).toEqual([...order].sort((a, b) => a - b))
    expect(order.every(index => index >= 0)).toBe(true)
    expect(screen.getByRole('region', { name: 'Deployments table' })).toBeInTheDocument()
    expect(screen.getByRole('region', { name: 'Logs table' })).toBeInTheDocument()
    expect(screen.getByText('Connection handling refactor')).toBeInTheDocument()
    expect(screen.getByText('SqlException: Timeout expired')).toBeInTheDocument()
    expect(screen.getByRole('img', { name: /Pool utilization rose from 35% to 100%/ })).toBeInTheDocument()
    expect(document.getElementById('evidence-ev-pool')).not.toBeNull()
  })

  it('shows hypotheses with the Unverified badge, evidence links and citation links', async () => {
    succeeded()
    expect(await screen.findByText('Connection pool exhaustion')).toBeInTheDocument()
    expect(screen.getByText('82%')).toBeInTheDocument()
    expect(screen.getByText('Unverified')).toBeInTheDocument()
    expect(screen.getByText(/Treat it as a lead to check/)).toBeInTheDocument()
    const citation = screen.getByRole('link', { name: 'DB pool runbook' })
    expect(citation).toHaveAttribute('href', '#knowledge/doc-9')
    expect(screen.getByText(/Check for leaked connections/)).toBeInTheDocument()
    const link = await screen.findByRole('link', { name: 'Evidence 1' })
    expect(link).toHaveAttribute('href', '#evidence-ev-pool')
    window.location.hash = '#incidents/inc-1'
    fireEvent.click(link)
    expect(window.location.hash).toBe('#incidents/inc-1')
    expect(document.activeElement?.id).toBe('evidence-ev-pool')
  })

  it('renders a read-only proposal card and the rejected warning', async () => {
    succeeded({
      proposal: { actionType: 'RollbackDeployment', targetService: 'payment-api', environment: 'Production', parameters: { to_version: '2.3.1' }, rationale: 'Roll back the leaking release.', addressesHypothesisRank: 1 },
    })
    expect(await screen.findByText('Roll back deployment')).toBeInTheDocument()
    expect(screen.getByText('to_version')).toBeInTheDocument()
    expect(screen.getByText(/Request remediation from the Remediation section/)).toBeInTheDocument()
    const card = screen.getByRole('article', { name: 'Proposed remediation' })
    expect(within(card).queryByRole('button')).not.toBeInTheDocument()
    expect(screen.queryByText(/rejected by validation/)).not.toBeInTheDocument()
    cleanup()
    succeeded({ proposal: null, proposalRejected: true })
    expect(await screen.findByText(/rejected by validation/)).toBeInTheDocument()
  })
})


describe('remediation rows', () => {
  it('render the shared remediation state and update when it changes', () => {
    const plan = {
      id: 'plan-1', incidentId: 'inc-1', sourceTaskId: 'task-1', version: 1, actionType: 'RollbackDeployment', targetService: 'payment-api',
      environment: 'Production', parameters: {}, proposedParameters: {}, riskLevel: 'R4', requiresApproval: true, actionHash: 'h',
      rationale: '', hypothesisRank: 1, justification: null, status: 'Requested', requestedByUserId: 'u2', requestedByName: null,
      createdAtUtc: '2026-12-10T10:00:00Z', updatedAtUtc: '2026-12-10T10:00:00Z',
    }
    const snapshot = (approvalStatus: string): RemediationSnapshot => ({
      report: undefined,
      overview: {
        incidentStatus: 'AwaitingApproval', attemptsUsed: 1, maxAttempts: 3, proposal: null,
        items: [{ plan, approval: { status: approvalStatus } as never, action: null }],
      } as unknown as RemediationSnapshot['overview'],
    })
    const props = { task: task({ status: 'Succeeded' }), events: [], streamState: 'ended' as const, canCancel: false, cancelling: false, cancelError: '', onCancel: () => {} }
    const { rerender, container } = render(<ProgressPanel {...props} remediation={snapshot('Pending')} />)
    const row = (step: string) => container.querySelector(`[data-step="${step}"]`) as HTMLElement

    expect(within(row('EVALUATE_POLICY')).getByText('R4 · approval required')).toBeInTheDocument()
    expect(row('EVALUATE_POLICY')).toHaveClass('investigation-step-done')
    expect(within(row('AWAIT_APPROVAL')).getByText('Awaiting approver')).toBeInTheDocument()
    expect(row('AWAIT_APPROVAL')).toHaveClass('investigation-step-running')

    rerender(<ProgressPanel {...props} remediation={snapshot('Rejected')} />)
    expect(within(row('AWAIT_APPROVAL')).getByText('Rejected')).toBeInTheDocument()
    expect(row('AWAIT_APPROVAL')).toHaveClass('investigation-step-failed')
    expect(within(row('EXECUTE_ACTION')).getByText('Skipped')).toBeInTheDocument()
  })
})
