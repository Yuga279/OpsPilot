import { apiFetch } from '../api/client'
import type {
  ActionResponse, ApprovalDetailResponse, ApprovalResponse, AuditEntryResponse, DecisionRequestBody, DecisionResponse,
  RemediationOverviewResponse, RemediationRequestBody, RemediationRequestResponse, ReportResponse,
} from './types'

export class RemediationApiError extends Error {
  status: number
  body: string
  /** Problem code, the last segment of the ProblemDetails `type` (for example `policy-violation`). */
  code: string
  violations: string[]
  constructor(status: number, message: string, body: string) {
    super(message)
    this.status = status
    this.body = body
    let code = ''
    let violations: string[] = []
    try {
      const problem = JSON.parse(body) as { type?: unknown, violations?: unknown }
      if (typeof problem.type === 'string') code = problem.type.split('/').pop() ?? ''
      if (Array.isArray(problem.violations)) violations = problem.violations.filter((item): item is string => typeof item === 'string')
    } catch {
      // Not JSON; fall back to the status code only.
    }
    this.code = code
    this.violations = violations
  }
  mentions(code: string): boolean {
    return this.code === code || this.body.toLowerCase().includes(code)
  }
}

async function request<T>(path: string, init: RequestInit | undefined, fallback: string): Promise<{ value: T, status: number }> {
  const response = await apiFetch(path, init)
  if (!response.ok) {
    const body = await response.text().catch(() => '')
    throw new RemediationApiError(response.status, `${fallback} (HTTP ${response.status}).`, body)
  }
  return { value: await response.json() as T, status: response.status }
}

const enc = encodeURIComponent

function post(idempotencyKey: string, body: unknown): RequestInit {
  return { method: 'POST', headers: { 'Idempotency-Key': idempotencyKey }, body: JSON.stringify(body) }
}

export async function getRemediation(incidentId: string) {
  return (await request<RemediationOverviewResponse>(`/api/incidents/${enc(incidentId)}/remediation`, undefined, 'Unable to load remediation')).value
}

export async function requestRemediation(incidentId: string, body: RemediationRequestBody, idempotencyKey: string) {
  return (await request<RemediationRequestResponse>(`/api/incidents/${enc(incidentId)}/remediation`, post(idempotencyKey, body), 'Unable to request the remediation')).value
}

export async function listApprovals() {
  return (await request<{ items: ApprovalResponse[] }>('/api/approvals', undefined, 'Unable to load approvals')).value
}

export async function getApproval(approvalId: string) {
  return (await request<ApprovalDetailResponse>(`/api/approvals/${enc(approvalId)}`, undefined, 'Unable to load the approval')).value
}

export async function decideApproval(approvalId: string, body: DecisionRequestBody, idempotencyKey: string) {
  return (await request<DecisionResponse>(`/api/approvals/${enc(approvalId)}/decision`, post(idempotencyKey, body), 'Unable to record the decision')).value
}

export async function getAction(actionId: string) {
  return (await request<ActionResponse>(`/api/actions/${enc(actionId)}`, undefined, 'Unable to load the action')).value
}

/** 200 and 202 both return the report; a `Generating` status means it is still being written. */
export async function getReport(incidentId: string) {
  return (await request<ReportResponse>(`/api/incidents/${enc(incidentId)}/report`, undefined, 'Unable to load the report')).value
}

export async function listAudit(incidentId: string) {
  return (await request<{ items: AuditEntryResponse[] }>(`/api/incidents/${enc(incidentId)}/audit`, undefined, 'Unable to load the audit trail')).value
}
