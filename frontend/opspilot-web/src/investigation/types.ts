export type TaskStatus = 'Queued' | 'Dispatched' | 'Running' | 'Succeeded' | 'Failed' | 'Cancelled' | 'TimedOut'

export interface ProposalResponse {
  actionType: 'RestartService' | 'ScaleDeployment' | 'RollbackDeployment'
  targetService: string
  environment: string
  parameters: Record<string, unknown>
  rationale: string
  addressesHypothesisRank: number
}

export interface TaskResponse {
  id: string
  incidentId: string
  kind: 'Investigate'
  status: TaskStatus
  currentStep: string | null
  cancellationRequested: boolean
  attempt: number
  createdByUserId: string
  createdAtUtc: string
  startedAtUtc: string | null
  completedAtUtc: string | null
  deadlineAtUtc: string
  lastEventAtUtc: string | null
  errorCode: string | null
  errorMessage: string | null
  triage: { category: string, suspectedServices: string[], severityAssessment: string, summary: string } | null
  proposal: ProposalResponse | null
  proposalRejected: boolean
  modelUsage: { step: string, provider: string, model: string, fallback: boolean }[]
  fallbackUsed: boolean
}

export interface InvestigationEventResponse {
  taskId: string
  sequence: number
  type: string
  step: string | null
  occurredAtUtc: string
  payload: Record<string, unknown>
}

export interface EvidenceResponse {
  id: string
  taskId: string
  kind: string
  service: string | null
  query: string | null
  summary: string
  capturedAtUtc: string
  windowStartUtc: string | null
  windowEndUtc: string | null
  result: Record<string, unknown>
}

export interface HypothesisCitation {
  chunkId: string
  documentId: string
  documentTitle: string
  headingPath: string | null
  text: string
}

export interface HypothesisResponse {
  id: string
  rank: number
  title: string
  statement: string
  confidence: number
  status: 'Supported' | 'Unverified'
  supportingEvidenceIds: string[]
  citations: HypothesisCitation[]
}

export const activeStatuses: readonly TaskStatus[] = ['Queued', 'Dispatched', 'Running']

export function isActive(status: TaskStatus): boolean {
  return activeStatuses.includes(status)
}

export const agentSteps = ['TRIAGE', 'COLLECT_EVIDENCE', 'RETRIEVE_KNOWLEDGE', 'GENERATE_HYPOTHESES', 'PROPOSE_REMEDIATION'] as const
export const dotnetSteps = ['EVALUATE_POLICY', 'AWAIT_APPROVAL', 'EXECUTE_ACTION', 'VERIFY_RECOVERY', 'GENERATE_REPORT'] as const

export const eventTypes = [
  'StepStarted', 'StepCompleted', 'StepFailed', 'EvidenceCollected',
  'KnowledgeRetrieved', 'ModelFallback', 'OutputRejected', 'CancellationObserved',
] as const
