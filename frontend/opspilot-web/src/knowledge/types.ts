export const documentStatuses = ['Pending', 'Indexing', 'Indexed', 'Failed', 'Deleting', 'Deleted'] as const
export type DocumentStatus = (typeof documentStatuses)[number]

export type KnowledgeDocument = {
  id: string
  title: string
  fileName: string
  contentType: string
  sizeBytes: number
  sha256: string
  source: string | null
  version: number
  status: DocumentStatus
  failureCode: string | null
  failureMessage: string | null
  chunkCount: number
  embeddingIdentity: string | null
  uploadedByUserId: string
  createdAtUtc: string
  updatedAtUtc: string
  indexedAtUtc: string | null
}

export type KnowledgeDocumentPage = {
  items: KnowledgeDocument[]
  page: number
  pageSize: number
  totalCount: number
}

export type SearchResult = {
  chunkId: string
  documentId: string
  documentTitle: string
  version: number
  chunkIndex: number
  headingPath: string | null
  page: number | null
  score: number | null
  text: string
}

export type KnowledgeSearchResponse = {
  embeddingIdentity: string
  results: SearchResult[]
}

export type Role = 'Viewer' | 'Engineer' | 'Approver' | 'Admin'

export const canUpload = (role: Role) => role === 'Engineer' || role === 'Approver' || role === 'Admin'
export const isAdmin = (role: Role) => role === 'Admin'
export const isInFlight = (status: DocumentStatus) =>
  status === 'Pending' || status === 'Indexing' || status === 'Deleting'
