import { agentSteps, isActive } from './types'
import type { InvestigationEventResponse, TaskResponse, TaskStatus } from './types'

export type StepState = 'pending' | 'running' | 'done' | 'failed'

export const stepLabels: Record<string, string> = {
  TRIAGE: 'Triage',
  COLLECT_EVIDENCE: 'Collect evidence',
  RETRIEVE_KNOWLEDGE: 'Retrieve knowledge',
  GENERATE_HYPOTHESES: 'Generate hypotheses',
  PROPOSE_REMEDIATION: 'Propose remediation',
  EVALUATE_POLICY: 'Evaluate policy',
  AWAIT_APPROVAL: 'Await approval',
  EXECUTE_ACTION: 'Execute action',
  VERIFY_RECOVERY: 'Verify recovery',
  GENERATE_REPORT: 'Generate report',
}

export function stepLabel(step: string | null): string {
  if (!step) return ''
  return stepLabels[step] ?? step
}

export function deriveStepStates(events: InvestigationEventResponse[], task: TaskResponse | null): Record<string, StepState> {
  const states: Record<string, StepState> = {}
  for (const step of agentSteps) states[step] = 'pending'
  for (const event of events) {
    if (!event.step || !(event.step in states)) continue
    if (event.type === 'StepStarted') states[event.step] = 'running'
    else if (event.type === 'StepCompleted') states[event.step] = 'done'
    else if (event.type === 'StepFailed') states[event.step] = 'failed'
  }
  if (task && !isActive(task.status) && task.status !== 'Succeeded') {
    for (const step of agentSteps) if (states[step] === 'running') states[step] = 'failed'
  }
  return states
}

export function effectiveStatus(task: TaskResponse, eventCount: number): TaskStatus {
  if ((task.status === 'Queued' || task.status === 'Dispatched') && eventCount > 0) return 'Running'
  return task.status
}

function text(value: unknown): string | null {
  return typeof value === 'string' && value.trim() ? value.trim() : null
}

export function describeEvent(event: InvestigationEventResponse): { label: string, detail: string | null } {
  const step = stepLabel(event.step)
  const message = text(event.payload.message)
  switch (event.type) {
    case 'StepStarted': return { label: `Started: ${step || 'step'}`, detail: message }
    case 'StepCompleted': return { label: `Completed: ${step || 'step'}`, detail: message }
    case 'StepFailed': return { label: `Failed: ${step || 'step'}`, detail: message }
    case 'EvidenceCollected': {
      const op = text(event.payload.operation) ?? text(event.payload.kind)
      const service = text(event.payload.service)
      return { label: `Collected evidence${op ? `: ${op}` : ''}${service ? ` (${service})` : ''}`, detail: message ?? text(event.payload.summary) }
    }
    case 'KnowledgeRetrieved': return { label: 'Retrieved runbook passages', detail: message }
    case 'ModelFallback': return { label: 'Switched to the fallback model', detail: message }
    case 'OutputRejected': return { label: 'Model output was rejected', detail: message }
    case 'CancellationObserved': return { label: 'Cancellation observed, stopping', detail: message }
    default: return { label: event.type, detail: message }
  }
}

const errorMessages: Record<string, string> = {
  agent_unreachable: 'The investigation service could not be reached. Try again in a moment.',
  agent_rejected: 'The investigation service rejected the request.',
  model_unavailable: 'The AI model was unavailable, including the fallback model.',
  invalid_model_output: 'The AI model returned output that could not be validated.',
  limit_exceeded: 'The investigation reached its safety limits before finishing.',
  deadline_exceeded: 'The investigation ran past its deadline.',
  evidence_unavailable: 'Evidence could not be collected from the monitoring data.',
  knowledge_unavailable: 'The knowledge base could not be searched.',
  result_rejected: 'The investigation result failed validation and was not stored.',
  watchdog_timeout: 'The investigation stopped responding and was ended automatically.',
  internal_error: 'An internal error stopped the investigation.',
}

export function errorText(code: string | null): string {
  if (!code) return 'The investigation failed.'
  return errorMessages[code] ?? 'The investigation failed.'
}
