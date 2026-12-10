import { env } from '../config/env'
import type { EvidenceResponse, HypothesisResponse, InvestigationEventResponse, TaskResponse } from './types'

export class InvestigationApiError extends Error {
  status: number
  body: string
  constructor(status: number, message: string, body: string) {
    super(message)
    this.status = status
    this.body = body
  }
  /** True when the (lower-cased) response body mentions the given problem code. */
  mentions(code: string): boolean {
    return this.body.toLowerCase().includes(code)
  }
}

async function request<T>(path: string, init: RequestInit | undefined, fallback: string): Promise<T> {
  const response = await fetch(`${env.apiBaseUrl}${path}`, { credentials: 'include', ...init })
  if (!response.ok) {
    const body = await response.text().catch(() => '')
    throw new InvestigationApiError(response.status, `${fallback} (HTTP ${response.status}).`, body)
  }
  return await response.json() as T
}

const enc = encodeURIComponent

export function listInvestigations(incidentId: string) {
  return request<{ items: TaskResponse[] }>(`/api/incidents/${enc(incidentId)}/investigations`, undefined, 'Unable to load investigations')
}

export function startInvestigation(incidentId: string, idempotencyKey: string) {
  return request<TaskResponse>(`/api/incidents/${enc(incidentId)}/investigations`, {
    method: 'POST',
    headers: { 'Idempotency-Key': idempotencyKey },
  }, 'Unable to start the investigation')
}

export function getTask(taskId: string) {
  return request<TaskResponse>(`/api/tasks/${enc(taskId)}`, undefined, 'Unable to load the task')
}

export function listTaskEvents(taskId: string, after: number) {
  return request<{ items: InvestigationEventResponse[] }>(`/api/tasks/${enc(taskId)}/events/list?after=${after}`, undefined, 'Unable to load events')
}

export function cancelTask(taskId: string) {
  return request<TaskResponse>(`/api/tasks/${enc(taskId)}/cancel`, { method: 'POST' }, 'Unable to cancel the investigation')
}

export function listEvidence(incidentId: string, taskId?: string) {
  const query = taskId ? `?taskId=${enc(taskId)}` : ''
  return request<{ items: EvidenceResponse[] }>(`/api/incidents/${enc(incidentId)}/evidence${query}`, undefined, 'Unable to load evidence')
}

export function listHypotheses(incidentId: string, taskId?: string) {
  const query = taskId ? `?taskId=${enc(taskId)}` : ''
  return request<{ taskId: string, items: HypothesisResponse[] }>(`/api/incidents/${enc(incidentId)}/hypotheses${query}`, undefined, 'Unable to load hypotheses')
}

export function eventsUrl(taskId: string, lastEventId: number): string {
  const base = `${env.apiBaseUrl}/api/tasks/${enc(taskId)}/events`
  return lastEventId > 0 ? `${base}?lastEventId=${lastEventId}` : base
}
