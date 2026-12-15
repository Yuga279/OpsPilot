import type { EvidenceResponse, HypothesisResponse, ProposalResponse } from '../investigation/types'

export type RiskLevel = 'R0' | 'R1' | 'R2' | 'R3' | 'R4'
export type Params = Record<string, string | number>
export type ActionType = 'RestartService' | 'ScaleDeployment' | 'RollbackDeployment'

export interface RemediationRequestBody {
  taskId?: string
  parameters?: Params
  justification?: string
}

export interface DecisionRequestBody {
  decision: 'Approve' | 'Reject'
  comment?: string
  actionHash: string
}

export interface PolicyResponse {
  allowed: boolean
  riskLevel: RiskLevel | null
  requiresApproval: boolean
  justificationRequired: boolean
  violations: string[]
}

export interface PlanResponse {
  id: string
  incidentId: string
  sourceTaskId: string
  version: number
  actionType: ActionType
  targetService: string
  environment: string
  parameters: Params
  proposedParameters: Params
  riskLevel: RiskLevel
  requiresApproval: boolean
  actionHash: string
  rationale: string
  hypothesisRank: number | null
  justification: string | null
  status: string
  requestedByUserId: string
  requestedByName: string | null
  createdAtUtc: string
  updatedAtUtc: string
}

export interface ApprovalResponse {
  id: string
  planId: string
  incidentId: string
  incidentNumber: string
  incidentTitle: string
  planVersion: number
  actionHash: string
  actionType: string
  targetService: string
  environment: string
  parameters: Params
  riskLevel: RiskLevel
  justificationRequired: boolean
  status: string
  requestedByUserId: string
  requestedByName: string | null
  decidedByUserId: string | null
  decidedByName: string | null
  comment: string | null
  requestedAtUtc: string
  expiresAtUtc: string
  decidedAtUtc: string | null
  canDecide: boolean
}

export interface MetricSnapshot {
  errorRatePercent: number | null
  p95Ms: number | null
  poolUtilizationPercent: number | null
  health: string | null
}

export type MetricName = 'errorRatePercent' | 'p95Ms' | 'poolUtilizationPercent'

export interface CriterionResponse {
  metric: MetricName
  before: number | null
  after: number | null
  healthy: number
  threshold: number
  met: boolean
  movedHalfway: boolean
}

export interface VerificationResponse {
  id: string
  actionId: string
  outcome: string
  reason: string
  baseline: MetricSnapshot | null
  post: MetricSnapshot | null
  healthy: MetricSnapshot
  criteria: CriterionResponse[]
  evidenceIds: string[]
  verifiedAtUtc: string
}

export interface ActionResponse {
  id: string
  planId: string
  approvalId: string
  incidentId: string
  idempotencyKey: string
  actionType: string
  targetService: string
  parameters: Params
  status: string
  attempt: number
  createdAtUtc: string
  startedAtUtc: string | null
  completedAtUtc: string | null
  result: Record<string, unknown> | null
  errorCode: string | null
  errorMessage: string | null
  verification: VerificationResponse | null
}

export interface RemediationItem {
  plan: PlanResponse
  approval: ApprovalResponse | null
  action: ActionResponse | null
}

export interface RemediationOverviewResponse {
  incidentStatus: string
  attemptsUsed: number
  maxAttempts: number
  proposal: { taskId: string, proposal: ProposalResponse, policy: PolicyResponse } | null
  items: RemediationItem[]
}

export interface RemediationRequestResponse {
  plan: PlanResponse
  approval: ApprovalResponse | null
  policy: PolicyResponse
}

export interface DecisionResponse {
  approval: ApprovalResponse
  action: ActionResponse | null
}

export interface ApprovalDetailResponse {
  approval: ApprovalResponse
  plan: PlanResponse
  incident: { id: string, number: string, title: string, status: string, environment: string }
  hypothesis: HypothesisResponse | null
  evidence: EvidenceResponse[]
  action: ActionResponse | null
}

export interface ReportFacts {
  incident: {
    id: string, number: string, title: string, severity: string, environment: string
    status: string, service: string | null, createdAtUtc: string, resolvedAtUtc: string | null
    resolutionNote: string | null, manualResolution: boolean
  }
  timeline: { atUtc: string, kind: 'Incident' | 'Investigation' | 'Approval' | 'Action' | 'Verification', summary: string, refId: string }[]
  hypotheses: {
    id: string, rank: number, title: string, statement: string, confidence: number, status: string
    evidence: { id: string, kind: string, summary: string }[]
  }[]
  runbookReferences: { chunkId: string, documentId: string, documentTitle: string, headingPath: string | null }[]
  remediation: {
    planId: string, version: number, actionType: string, targetService: string, environment: string
    parameters: Params, riskLevel: RiskLevel, status: string
    action: { id: string, status: string, attempt: number } | null
  }[]
  approvals: {
    id: string, planVersion: number, status: string, requestedBy: string | null
    decidedBy: string | null, comment: string | null, decidedAtUtc: string | null
  }[]
  verification: { actionId: string, outcome: string, reason: string, criteria: CriterionResponse[] } | null
}

export interface ReportNarrative {
  summary: string
  outstandingRisks: string[]
  followUps: string[]
}

export interface ReportResponse {
  id: string
  incidentId: string
  version: number
  status: 'Generating' | 'Ready' | 'Failed'
  trigger: 'Verification' | 'ManualResolution'
  facts: ReportFacts | null
  narrative: ReportNarrative | null
  markdown: string | null
  provider: string | null
  model: string | null
  errorMessage: string | null
  createdAtUtc: string
  generatedAtUtc: string | null
}

export interface AuditEntryResponse {
  id: string
  actorType: 'User' | 'System' | 'Service'
  actorId: string
  actorName: string | null
  action: string
  resourceType: string
  resourceId: string
  occurredAtUtc: string
  correlationId: string
  details: Record<string, unknown>
}
