import '@testing-library/jest-dom/vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { Me } from '../api/types'
import { parseRoute, sectionOf } from '../routing'
import { ActionPanel } from './ActionPanel'
import { ApprovalPage } from './ApprovalPage'
import { ApprovalsInboxPage } from './ApprovalsInboxPage'
import { AuditPage } from './AuditPage'
import { deriveRemediationSteps } from './progress'
import type { RemediationSnapshot } from './progress'
import { RemediationPanel } from './RemediationPanel'
import { ReportPage } from './ReportPage'
import type {
  ActionResponse, ApprovalDetailResponse, ApprovalResponse, PlanResponse, RemediationOverviewResponse, ReportResponse,
} from './types'

const engineer: Me = { userId: 'u2', tenantId: 't1', displayName: 'Eng', email: 'e@demo.local', role: 'Engineer' }
const approver: Me = { ...engineer, userId: 'u3', displayName: 'App', role: 'Approver' }
const viewer: Me = { ...engineer, userId: 'u1', role: 'Viewer' }
const hash = 'abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789'

type Handler = (init: RequestInit | undefined) => Response | unknown
function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}
function mockApi(routes: Record<string, Handler>) {
  const fetchMock = vi.fn(async (input: string | URL | Request, init?: RequestInit) => {
    const url = new URL(input.toString())
    const key = `${init?.method ?? 'GET'} ${url.pathname}`
    const handler = routes[key]
    if (!handler) return new Response(null, { status: 404 })
    const result = handler(init)
    return result instanceof Response ? result : json(result)
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

function plan(overrides: Partial<PlanResponse> = {}): PlanResponse {
  return {
    id: 'plan-1', incidentId: 'inc-1', sourceTaskId: 'task-1', version: 1, actionType: 'ScaleDeployment',
    targetService: 'payment-api', environment: 'Production', parameters: { replicas: 3 }, proposedParameters: { replicas: 3 },
    riskLevel: 'R3', requiresApproval: true, actionHash: hash, rationale: 'Add capacity.', hypothesisRank: 1,
    justification: null, status: 'Requested', requestedByUserId: 'u2', requestedByName: 'Eng',
    createdAtUtc: '2026-12-10T10:00:00Z', updatedAtUtc: '2026-12-10T10:00:00Z', ...overrides,
  }
}

function approval(overrides: Partial<ApprovalResponse> = {}): ApprovalResponse {
  return {
    id: 'appr-1', planId: 'plan-1', incidentId: 'inc-1', incidentNumber: 'INC-000001', incidentTitle: 'Pool exhausted',
    planVersion: 1, actionHash: hash, actionType: 'RollbackDeployment', targetService: 'payment-api', environment: 'Production',
    parameters: { to_version: '2.3.1' }, riskLevel: 'R4', justificationRequired: true, status: 'Pending',
    requestedByUserId: 'u2', requestedByName: 'Eng', decidedByUserId: null, decidedByName: null, comment: null,
    requestedAtUtc: '2026-12-10T10:00:00Z', expiresAtUtc: new Date(Date.now() + 5 * 60_000).toISOString(), decidedAtUtc: null,
    canDecide: true, ...overrides,
  }
}

function action(overrides: Partial<ActionResponse> = {}): ActionResponse {
  return {
    id: 'act-1', planId: 'plan-1', approvalId: 'appr-1', incidentId: 'inc-1', idempotencyKey: 'approval:appr-1',
    actionType: 'RollbackDeployment', targetService: 'payment-api', parameters: { to_version: '2.3.1' }, status: 'Succeeded',
    attempt: 1, createdAtUtc: '2026-12-10T10:00:00Z', startedAtUtc: null, completedAtUtc: null, result: null,
    errorCode: null, errorMessage: null, verification: null, ...overrides,
  }
}

function overview(overrides: Partial<RemediationOverviewResponse> = {}): RemediationOverviewResponse {
  return {
    incidentStatus: 'Triaging', attemptsUsed: 0, maxAttempts: 3, items: [],
    proposal: {
      taskId: 'task-1',
      proposal: { actionType: 'ScaleDeployment', targetService: 'payment-api', environment: 'Production', parameters: { replicas: 3 }, rationale: 'Add capacity.', addressesHypothesisRank: 1 },
      policy: { allowed: true, riskLevel: 'R3', requiresApproval: true, justificationRequired: false, violations: [] },
    },
    ...overrides,
  }
}

function detail(a: ApprovalResponse): ApprovalDetailResponse {
  return {
    approval: a, plan: plan({ actionType: 'RollbackDeployment', riskLevel: 'R4' }),
    incident: { id: 'inc-1', number: 'INC-000001', title: 'Pool exhausted', status: 'AwaitingApproval', environment: 'Production' },
    hypothesis: null, evidence: [], action: null,
  }
}

describe('request remediation', () => {
  it('shows risk and the parameter diff, and posts with an Idempotency-Key', async () => {
    const fetchMock = mockApi({
      'GET /api/incidents/inc-1/remediation': () => overview(),
      'POST /api/incidents/inc-1/remediation': () => json({ plan: plan(), approval: approval(), policy: overview().proposal!.policy }, 201),
    })
    render(<RemediationPanel incidentId="inc-1" incidentStatus="Triaging" me={engineer} />)
    expect(await screen.findByText(/R3 · High risk/)).toBeInTheDocument()
    expect(screen.getByText(/Needs approval/)).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText(/Replicas/), { target: { value: '5' } })
    expect(screen.getByText(/\(changed\)/)).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Request remediation' }))
    await waitFor(() => expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(true))
    const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')![1]!
    expect((post.headers as Record<string, string>)['Idempotency-Key']).toBeTruthy()
    expect(JSON.parse(post.body as string)).toEqual({ taskId: 'task-1', parameters: { replicas: 5 } })
    expect(await screen.findByText(/waits for an approver/)).toBeInTheDocument()
  })

  it('shows policy violations from a 422 problem', async () => {
    mockApi({
      'GET /api/incidents/inc-1/remediation': () => overview(),
      'POST /api/incidents/inc-1/remediation': () => json({ type: 'https://opspilot.local/problems/policy-violation', violations: ['Replicas out of range'] }, 422),
    })
    render(<RemediationPanel incidentId="inc-1" incidentStatus="Triaging" me={engineer} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Request remediation' }))
    expect(await screen.findByText('Replicas out of range')).toBeInTheDocument()
    expect(screen.getByText('Policy refused this action.')).toBeInTheDocument()
  })

  it('blocks a refused proposal until its parameters are edited', async () => {
    const refused = overview()
    refused.proposal!.proposal.parameters = { replicas: 50 }
    refused.proposal!.policy = { allowed: false, riskLevel: 'R3', requiresApproval: true, justificationRequired: false, violations: ['Replicas must be from 1 to 10.'] }
    const fetchMock = mockApi({
      'GET /api/incidents/inc-1/remediation': () => refused,
      'POST /api/incidents/inc-1/remediation': () => json({ plan: plan(), approval: approval(), policy: overview().proposal!.policy }, 201),
    })
    render(<RemediationPanel incidentId="inc-1" incidentStatus="Triaging" me={engineer} />)
    expect(await screen.findByText('Replicas must be from 1 to 10.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Request remediation' })).toBeDisabled()
    fireEvent.change(screen.getByLabelText(/Replicas/), { target: { value: '4' } })
    expect(screen.getByText(/checked again when you submit/)).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Request remediation' }))
    await waitFor(() => expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(true))
    const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')![1]!
    expect(JSON.parse(post.body as string)).toEqual({ taskId: 'task-1', parameters: { replicas: 4 } })
  })

  it('is read-only for Viewers', async () => {
    mockApi({ 'GET /api/incidents/inc-1/remediation': () => overview() })
    render(<RemediationPanel incidentId="inc-1" incidentStatus="Triaging" me={viewer} />)
    expect(await screen.findByText(/cannot request remediation/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Request remediation' })).not.toBeInTheDocument()
  })
})

describe('approval page', () => {
  it('disables the decision for the requester', async () => {
    mockApi({ 'GET /api/approvals/appr-1': () => detail(approval({ canDecide: false, requestedByUserId: 'u3' })) })
    render(<ApprovalPage me={approver} id="appr-1" />)
    expect(await screen.findByText(/You requested this action; another approver must decide/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Approve' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Reject' })).toBeDisabled()
    expect(screen.getByText(hash.slice(0, 12))).toBeInTheDocument()
  })

  it('needs a comment to approve R4 and posts the reviewed hash', async () => {
    const decided = approval({ status: 'Approved' })
    const fetchMock = mockApi({
      'GET /api/approvals/appr-1': () => detail(approval()),
      'POST /api/approvals/appr-1/decision': () => ({ approval: decided, action: action({ status: 'Pending' }) }),
    })
    render(<ApprovalPage me={approver} id="appr-1" />)
    fireEvent.click(await screen.findByRole('button', { name: 'Approve' }))
    expect(await screen.findByText('A comment is required to approve this action.')).toBeInTheDocument()
    expect(fetchMock.mock.calls.some(([, init]) => init?.method === 'POST')).toBe(false)
    fireEvent.change(screen.getByLabelText(/Comment/), { target: { value: 'Checked the release notes' } })
    fireEvent.click(screen.getByRole('button', { name: 'Approve' }))
    expect(await screen.findByText(/Decision recorded/)).toBeInTheDocument()
    const post = fetchMock.mock.calls.find(([, init]) => init?.method === 'POST')![1]!
    expect((post.headers as Record<string, string>)['Idempotency-Key']).toBeTruthy()
    expect(JSON.parse(post.body as string)).toEqual({ decision: 'Approve', comment: 'Checked the release notes', actionHash: hash })
  })
})

describe('approvals inbox', () => {
  it('renders a live countdown and Expired at zero', async () => {
    mockApi({
      'GET /api/approvals': () => ({ items: [approval(), approval({ id: 'appr-2', incidentNumber: 'INC-000002', expiresAtUtc: new Date(Date.now() - 1000).toISOString() })] }),
    })
    render(<ApprovalsInboxPage me={approver} />)
    expect(await screen.findByText('INC-000001')).toBeInTheDocument()
    expect(screen.getByRole('timer')).toHaveTextContent(/0[45]:\d\d/)
    expect(screen.getByText('Expired')).toBeInTheDocument()
  })

  it('tells other roles it requires the Approver role', () => {
    const fetchMock = mockApi({})
    render(<ApprovalsInboxPage me={engineer} />)
    expect(screen.getByText(/requires the Approver role/)).toBeInTheDocument()
    expect(fetchMock).not.toHaveBeenCalled()
  })
})

describe('report page', () => {
  const report: ReportResponse = {
    id: 'rep-1', incidentId: 'inc-1', version: 1, status: 'Ready', trigger: 'Verification', markdown: '# r',
    provider: 'openrouter', model: 'test-model', errorMessage: null, createdAtUtc: '2026-12-10T10:00:00Z', generatedAtUtc: null,
    narrative: { summary: 'The leak was fixed.', outstandingRisks: ['Leak may return'], followUps: [] },
    facts: {
      incident: { id: 'inc-1', number: 'INC-000001', title: 'Pool exhausted', severity: 'High', environment: 'Production', status: 'Resolved', service: 'payment-api', createdAtUtc: '2026-12-10T09:00:00Z', resolvedAtUtc: null, resolutionNote: null, manualResolution: false },
      timeline: [], hypotheses: [], runbookReferences: [], remediation: [], approvals: [], verification: null,
    },
  }

  it('separates facts from the model-written narrative', async () => {
    mockApi({ 'GET /api/incidents/inc-1/report': () => report })
    render(<ReportPage id="inc-1" />)
    const facts = await screen.findByRole('region', { name: 'Facts' })
    const narrative = screen.getByRole('region', { name: 'Narrative (model-written)' })
    expect(within(facts).getByText(/INC-000001 · Pool exhausted/)).toBeInTheDocument()
    expect(within(narrative).getByText('The leak was fixed.')).toBeInTheDocument()
    expect(within(narrative).getByText(/openrouter \/ test-model/)).toBeInTheDocument()
    expect(within(facts).queryByText('The leak was fixed.')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Download Markdown' })).toBeEnabled()
  })

  it('shows a generating state for a 202 and a message for 404', async () => {
    mockApi({ 'GET /api/incidents/inc-1/report': () => json({ ...report, status: 'Generating', facts: null, narrative: null, markdown: null }, 202) })
    render(<ReportPage id="inc-1" />)
    expect(await screen.findByText(/being generated/)).toBeInTheDocument()
    cleanup()
    mockApi({})
    render(<ReportPage id="inc-1" />)
    expect(await screen.findByText(/No report yet/)).toBeInTheDocument()
  })

  it('never shows the previous incident\'s report after switching incidents', async () => {
    mockApi({ 'GET /api/incidents/inc-1/report': () => report })
    const { rerender } = render(<ReportPage id="inc-1" />)
    expect(await screen.findByText('The leak was fixed.')).toBeInTheDocument()
    rerender(<ReportPage id="inc-2" />)
    expect(await screen.findByText(/No report yet/)).toBeInTheDocument()
    expect(screen.queryByText('The leak was fixed.')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Download Markdown' })).not.toBeInTheDocument()
  })
})

describe('audit page', () => {
  it('never shows the previous incident\'s audit rows after switching incidents', async () => {
    mockApi({
      'GET /api/incidents/inc-1/audit': () => ({ items: [{
        id: 'aud-1', actorType: 'User', actorId: 'u2', actorName: 'Eng', action: 'remediation.request', resourceType: 'RemediationPlan',
        resourceId: 'plan-1', occurredAtUtc: '2026-12-10T10:00:00Z', correlationId: 'c', details: {},
      }] }),
      'GET /api/incidents/inc-2/audit': () => json({ type: 'https://opspilot.local/problems/not-found' }, 500),
    })
    const { rerender } = render(<AuditPage me={engineer} id="inc-1" />)
    expect(await screen.findByText('remediation.request')).toBeInTheDocument()
    rerender(<AuditPage me={engineer} id="inc-2" />)
    expect(await screen.findByText(/Unable to load the audit trail/)).toBeInTheDocument()
    expect(screen.queryByText('remediation.request')).not.toBeInTheDocument()
  })
})

describe('action panel', () => {
  it('shows before/after metrics and the outcome', () => {
    const healthy = { errorRatePercent: 0.5, p95Ms: 200, poolUtilizationPercent: 30, health: 'Healthy' }
    render(<ActionPanel action={action({
      verification: {
        id: 'v1', actionId: 'act-1', outcome: 'PartiallyRecovered', reason: 'Pool moved halfway.', baseline: null, post: null, healthy,
        evidenceIds: [], verifiedAtUtc: '2026-12-10T10:05:00Z',
        criteria: [{ metric: 'poolUtilizationPercent', before: 98, after: 60, healthy: 30, threshold: 80, met: true, movedHalfway: true },
          { metric: 'errorRatePercent', before: 12, after: 6, healthy: 0.5, threshold: 1, met: false, movedHalfway: true }],
      },
    })} />)
    expect(screen.getByText('Partially recovered')).toBeInTheDocument()
    const row = screen.getByRole('row', { name: /DB pool utilization/ })
    expect(within(row).getByText('98')).toBeInTheDocument()
    expect(within(row).getByText('60')).toBeInTheDocument()
    expect(within(row).getByText('Met')).toBeInTheDocument()
    expect(screen.getByText('Moved halfway')).toBeInTheDocument()
  })
})

describe('routing', () => {
  it('parses the Phase 5 routes', () => {
    expect(parseRoute('#approvals')).toEqual({ name: 'approvals' })
    expect(parseRoute('#approvals/a1')).toEqual({ name: 'approval', id: 'a1' })
    expect(parseRoute('#incidents/i1/report')).toEqual({ name: 'incident-report', id: 'i1' })
    expect(parseRoute('#incidents/i1/audit')).toEqual({ name: 'incident-audit', id: 'i1' })
    expect(parseRoute('#incidents/i1/other')).toEqual({ name: 'not-found' })
    expect(parseRoute('#incidents/i1/report/x')).toEqual({ name: 'not-found' })
    expect(sectionOf(parseRoute('#approvals/a1'))).toBe('approvals')
    expect(sectionOf(parseRoute('#incidents/i1/audit'))).toBe('incidents')
  })
})


describe('remediation rows of the investigation progress', () => {
  const rollback = plan({ actionType: 'RollbackDeployment', riskLevel: 'R4' })
  const verification = {
    id: 'ver-1', actionId: 'act-1', outcome: 'Recovered', reason: 'ok', baseline: null, post: null,
    healthy: { errorRatePercent: 1, p95Ms: 300, poolUtilizationPercent: 50, health: 'Healthy' }, criteria: [], evidenceIds: [],
    verifiedAtUtc: new Date().toISOString(),
  }
  const report = { id: 'rep-1', incidentId: 'inc-1', version: 1, status: 'Ready', trigger: 'Verification', facts: null, narrative: null,
    markdown: null, provider: null, model: null, errorMessage: null, createdAtUtc: '2026-12-10T10:00:00Z', generatedAtUtc: null } as ReportResponse
  const snap = (items: RemediationOverviewResponse['items'], r: RemediationSnapshot['report'] = undefined): RemediationSnapshot =>
    ({ overview: overview({ items }), report: r })
  const texts = (s: RemediationSnapshot | null, taskId = 'task-1') =>
    Object.values(deriveRemediationSteps(s, taskId)).map(v => `${v.state}:${v.text}`)

  it('points to the Remediation section until its data has loaded', () => {
    expect(texts(null)).toEqual(Array(5).fill('pending:See Remediation'))
  })

  it('shows nothing requested, including for a plan from another investigation', () => {
    expect(texts(snap([]))).toEqual(Array(5).fill('pending:Not requested'))
    expect(texts(snap([{ plan: rollback, approval: approval(), action: null }]), 'task-2')).toEqual(Array(5).fill('pending:Not requested'))
  })

  it('follows the lifecycle from approval to the report', () => {
    expect(texts(snap([{ plan: rollback, approval: approval(), action: null }]))).toEqual([
      'done:R4 · approval required', 'running:Awaiting approver', 'pending:Waiting', 'pending:Waiting', 'pending:Waiting'])
    expect(texts(snap([{ plan: rollback, approval: approval({ status: 'Approved' }), action: action({ status: 'Executing' }) }]))).toEqual([
      'done:R4 · approval required', 'done:Approved', 'running:Running', 'pending:Waiting', 'pending:Waiting'])
    expect(texts(snap([{ plan: rollback, approval: approval({ status: 'Approved' }), action: action({ status: 'Unknown' }) }]))[2]).toBe('running:Checking the result')
    expect(texts(snap([{ plan: rollback, approval: approval({ status: 'Approved' }), action: action() }])).slice(2)).toEqual([
      'done:Succeeded', 'running:Verifying', 'pending:Waiting'])
    const verified = [{ plan: rollback, approval: approval({ status: 'Approved' }), action: action({ verification }) }]
    expect(texts(snap(verified, null)).slice(3)).toEqual(['done:Recovered', 'running:Writing'])
    expect(texts(snap(verified, { ...report, status: 'Generating' })).slice(3)).toEqual(['done:Recovered', 'running:Writing'])
    expect(texts(snap(verified, report)).slice(3)).toEqual(['done:Recovered', 'done:Ready'])
  })

  it('stops at a rejected approval, a failed action or a failed recovery', () => {
    expect(texts(snap([{ plan: rollback, approval: approval({ status: 'Rejected' }), action: null }])).slice(1)).toEqual([
      'failed:Rejected', 'pending:Skipped', 'pending:Skipped', 'pending:Skipped'])
    expect(texts(snap([{ plan: rollback, approval: approval({ status: 'Approved' }), action: action({ status: 'Failed' }) }])).slice(2)).toEqual([
      'failed:Failed', 'pending:Skipped', 'pending:Skipped'])
    const notRecovered = action({ verification: { ...verification, outcome: 'NotRecovered' } })
    expect(texts(snap([{ plan: rollback, approval: approval({ status: 'Approved' }), action: notRecovered }], report))[3]).toBe('failed:Not recovered')
    expect(texts(snap([{ plan: plan({ requiresApproval: false, riskLevel: 'R1' }), approval: null, action: action({ status: 'Pending' }) }])).slice(0, 3)).toEqual([
      'done:R1 · no approval needed', 'done:Not needed', 'running:Queued'])
  })

  it('shares every refresh, and picks up an approval made elsewhere within one poll', async () => {
    let decided = false
    mockApi({
      'GET /api/incidents/inc-1/remediation': () => overview({
        incidentStatus: decided ? 'Remediating' : 'AwaitingApproval',
        items: [{ plan: rollback, approval: approval({ status: decided ? 'Approved' : 'Pending' }), action: decided ? action({ status: 'Executing' }) : null }],
      }),
    })
    const snapshots: RemediationSnapshot[] = []
    render(<RemediationPanel incidentId="inc-1" incidentStatus="AwaitingApproval" me={engineer} onSnapshot={s => snapshots.push(s)} />)
    await waitFor(() => expect(snapshots).toHaveLength(1))
    expect(texts(snapshots[0])[1]).toBe('running:Awaiting approver')
    decided = true
    await waitFor(() => expect(texts(snapshots.at(-1)!)[1]).toBe('done:Approved'), { timeout: 4000 })
    expect(texts(snapshots.at(-1)!)[2]).toBe('running:Running')
  })

  it('looks up the report only after verification, treating 404 as not written yet', async () => {
    let reportReady = false
    const fetchMock = mockApi({
      'GET /api/incidents/inc-1/remediation': () => overview({
        incidentStatus: 'Resolved',
        items: [{ plan: rollback, approval: approval({ status: 'Approved' }), action: action({ verification }) }],
      }),
      'GET /api/incidents/inc-1/report': () => reportReady ? report : json({ type: 'report-not-found' }, 404),
    })
    const snapshots: RemediationSnapshot[] = []
    render(<RemediationPanel incidentId="inc-1" incidentStatus="Resolved" me={engineer} onSnapshot={s => snapshots.push(s)} />)
    await waitFor(() => expect(snapshots).toHaveLength(1))
    expect(snapshots[0].report).toBeNull()
    expect(texts(snapshots[0])[4]).toBe('running:Writing')
    reportReady = true
    // The panel keeps refreshing while the report is outstanding.
    await waitFor(() => expect(texts(snapshots.at(-1)!)[4]).toBe('done:Ready'), { timeout: 4000 })
    expect(fetchMock.mock.calls.some(([input]) => input.toString().endsWith('/report'))).toBe(true)
  })

  it('does not ask for a report before recovery is verified', async () => {
    const fetchMock = mockApi({
      'GET /api/incidents/inc-1/remediation': () => overview({ items: [{ plan: rollback, approval: approval(), action: null }] }),
    })
    const snapshots: RemediationSnapshot[] = []
    render(<RemediationPanel incidentId="inc-1" incidentStatus="AwaitingApproval" me={engineer} onSnapshot={s => snapshots.push(s)} />)
    await waitFor(() => expect(snapshots).toHaveLength(1))
    expect(snapshots[0].report).toBeUndefined()
    expect(fetchMock.mock.calls.some(([input]) => input.toString().endsWith('/report'))).toBe(false)
  })
})
