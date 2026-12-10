import { env } from '../config/env'
import type { KnowledgeDocument, KnowledgeDocumentPage, KnowledgeSearchResponse } from './types'

export const maxUploadBytes = 10 * 1024 * 1024
export const allowedExtensions = ['.md', '.txt', '.pdf']

export class ApiError extends Error {
  status: number
  existingDocumentId: string | null
  constructor(status: number, message: string, existingDocumentId: string | null = null) {
    super(message)
    this.status = status
    this.existingDocumentId = existingDocumentId
  }
}

async function toError(response: Response, fallback: string): Promise<ApiError> {
  let title: string | undefined
  let detail: string | undefined
  let existing: string | null = null
  try {
    const body = await response.json() as { title?: string, detail?: string, existingDocumentId?: string }
    title = body.title
    detail = body.detail
    existing = body.existingDocumentId ?? null
  } catch {
    // Not ProblemDetails; fall back to a generic message.
  }
  const message = [title, detail].filter(Boolean).join(': ') || fallback
  return new ApiError(response.status, message, existing)
}

async function request<T>(path: string, init: RequestInit, fallback: string): Promise<T> {
  const response = await fetch(`${env.apiBaseUrl}${path}`, { credentials: 'include', ...init })
  if (!response.ok) throw await toError(response, `${fallback} (HTTP ${response.status}).`)
  return await response.json() as T
}

export function listDocuments(status: string, page: number, pageSize: number) {
  const query = new URLSearchParams({ page: String(page), pageSize: String(pageSize) })
  if (status) query.set('status', status)
  return request<KnowledgeDocumentPage>(`/api/knowledge/documents?${query}`, {}, 'Unable to load documents')
}

export function getDocument(id: string) {
  return request<KnowledgeDocument>(`/api/knowledge/documents/${encodeURIComponent(id)}`, {}, 'Unable to load the document')
}

export function uploadDocument(file: File, title: string, source: string) {
  const form = new FormData()
  form.append('file', file)
  if (title.trim()) form.append('title', title.trim())
  if (source.trim()) form.append('source', source.trim())
  return request<KnowledgeDocument>('/api/knowledge/documents', { method: 'POST', body: form }, 'Upload failed')
}

export function deleteDocument(id: string) {
  return request<KnowledgeDocument>(`/api/knowledge/documents/${encodeURIComponent(id)}`, { method: 'DELETE' }, 'Delete failed')
}

export function reindexDocument(id: string) {
  return request<KnowledgeDocument>(`/api/knowledge/documents/${encodeURIComponent(id)}/reindex`, { method: 'POST' }, 'Re-index failed')
}

export function reindexAll() {
  return request<{ queued: number }>('/api/knowledge/reindex', { method: 'POST' }, 'Re-index all failed')
}

export function searchKnowledge(query: string) {
  return request<KnowledgeSearchResponse>('/api/knowledge/search', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ query, topK: 5 }),
  }, 'Search failed')
}

export function validateUpload(file: File): string | null {
  const dot = file.name.lastIndexOf('.')
  const extension = dot >= 0 ? file.name.slice(dot).toLowerCase() : ''
  if (!allowedExtensions.includes(extension)) {
    return `Unsupported file type. Allowed types: ${allowedExtensions.join(', ')}.`
  }
  if (file.size > maxUploadBytes) return 'The file is larger than the 10 MB limit.'
  if (file.size === 0) return 'The file is empty.'
  return null
}

export function uploadErrorMessage(error: unknown): string {
  if (!(error instanceof ApiError)) return 'Unable to reach the OpsPilot API.'
  switch (error.status) {
    case 413: return `The file is too large. ${error.message}`
    case 415: return `Unsupported file type. ${error.message}`
    case 422: return `The file content was rejected. ${error.message}`
    default: return error.message
  }
}
