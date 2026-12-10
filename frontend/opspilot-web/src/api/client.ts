import { env } from '../config/env'

export async function api<T>(path: string, init?: RequestInit): Promise<{ response: Response; value: T }> {
  const response = await fetch(`${env.apiBaseUrl}${path}`, {
    credentials: 'include',
    ...init,
    headers: { 'Content-Type': 'application/json', ...init?.headers },
  })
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
