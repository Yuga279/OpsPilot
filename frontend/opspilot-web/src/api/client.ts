import { env } from '../config/env'
import type { AlertIntegration, AlertIntegrationCreate, AlertIntegrationUpdate, AlertIntegrationWithKey, IncidentAlertList } from './types'

let antiforgeryToken: string | null = null

export function clearAntiforgeryToken(): void {
  antiforgeryToken = null
}

async function getAntiforgeryToken(forceRefresh = false): Promise<string> {
  if (antiforgeryToken && !forceRefresh) return antiforgeryToken

  const response = await fetch(`${env.apiBaseUrl}/api/auth/antiforgery`, { credentials: 'include' })
  const body = await response.json().catch(() => undefined) as { token?: unknown } | undefined
  if (!response.ok || typeof body?.token !== 'string' || !body.token) {
    throw new Error('Unable to obtain an antiforgery token.')
  }
  antiforgeryToken = body.token
  return antiforgeryToken
}

function isMutatingMethod(method: string): boolean {
  return ['POST', 'PUT', 'PATCH', 'DELETE'].includes(method)
}

function toHeaderRecord(input?: HeadersInit): Record<string, string> {
  if (!input) return {}
  if (input instanceof Headers) return Object.fromEntries(input.entries())
  if (Array.isArray(input)) return Object.fromEntries(input)
  return { ...input }
}

function hasHeader(headers: Record<string, string>, name: string): boolean {
  const lower = name.toLowerCase()
  return Object.keys(headers).some(key => key.toLowerCase() === lower)
}

export async function apiFetch(path: string, init?: RequestInit): Promise<Response> {
  const method = (init?.method || 'GET').toUpperCase()
  const headers = toHeaderRecord(init?.headers)
  if (init?.body && !(init.body instanceof FormData) && !hasHeader(headers, 'Content-Type')) {
    headers['Content-Type'] = 'application/json'
  }
  const needsAntiforgery = env.authMode === 'oidc' && isMutatingMethod(method)
  if (needsAntiforgery) {
    headers['X-OpsPilot-Antiforgery'] = await getAntiforgeryToken()
  }
  const response = await fetch(`${env.apiBaseUrl}${path}`, {
    credentials: 'include',
    ...init,
    headers,
  })
  if (needsAntiforgery && response.status === 400) {
    const problem = await response.clone().json().catch(() => undefined) as { type?: string } | undefined
    if (problem?.type === 'https://opspilot.local/problems/antiforgery_validation_failed') {
      clearAntiforgeryToken()
      headers['X-OpsPilot-Antiforgery'] = await getAntiforgeryToken(true)
      return fetch(`${env.apiBaseUrl}${path}`, {
        credentials: 'include',
        ...init,
        headers,
      })
    }
  }
  return response
}

export async function api<T>(path: string, init?: RequestInit): Promise<{ response: Response; value: T }> {
  const response = await apiFetch(path, init)
  const value = await response.json().catch(() => undefined) as T
  return { response, value }
}

type ProblemDetails = { title?: string; detail?: string; errors?: Record<string, string | string[]> }

/** Extracts a readable message and per-field errors from an RFC 7807 problem response. */
export function readProblem(value: unknown): { detail: string | null; fieldErrors: Record<string, string> } {
  const problem = (value && typeof value === 'object' ? value : {}) as ProblemDetails
  const fieldErrors: Record<string, string> = {}
  for (const [key, messages] of Object.entries(problem.errors ?? {})) {
    const message = Array.isArray(messages) ? messages[0] : messages
    if (message) fieldErrors[key.charAt(0).toLowerCase() + key.slice(1)] = message
  }
  return { detail: problem.detail?.trim() || null, fieldErrors }
}

export type ApiResult<T> = { ok: true; value: T } | { ok: false; status: number; detail: string | null; fieldErrors: Record<string, string> }

async function call<T>(path: string, init?: RequestInit): Promise<ApiResult<T>> {
  const { response, value } = await api<T>(path, init)
  if (response.ok) return { ok: true, value }
  return { ok: false, status: response.status, ...readProblem(value) }
}

const jsonBody = (body: unknown): RequestInit => ({ body: JSON.stringify(body) })

export const listAlertIntegrations = (signal?: AbortSignal) =>
  call<AlertIntegration[]>('/api/alert-integrations', { signal })

export const createAlertIntegration = (body: AlertIntegrationCreate) =>
  call<AlertIntegrationWithKey>('/api/alert-integrations', { method: 'POST', ...jsonBody(body) })

export const updateAlertIntegration = (id: string, body: AlertIntegrationUpdate) =>
  call<AlertIntegration>(`/api/alert-integrations/${encodeURIComponent(id)}`, { method: 'PATCH', ...jsonBody(body) })

export const rotateAlertIntegrationKey = (id: string) =>
  call<AlertIntegrationWithKey>(`/api/alert-integrations/${encodeURIComponent(id)}/rotate`, { method: 'POST' })

export const revokeAlertIntegration = (id: string) =>
  call<undefined>(`/api/alert-integrations/${encodeURIComponent(id)}`, { method: 'DELETE' })

export const getIncidentAlerts = (incidentId: string, signal?: AbortSignal) =>
  call<IncidentAlertList>(`/api/incidents/${encodeURIComponent(incidentId)}/alerts`, { signal })
