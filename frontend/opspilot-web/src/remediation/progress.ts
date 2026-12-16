import type { RemediationOverviewResponse, ReportResponse } from './types'

/** The remediation half of the incident lifecycle, as shown in the investigation's Progress panel. */
export const remediationSteps = ['EVALUATE_POLICY', 'AWAIT_APPROVAL', 'EXECUTE_ACTION', 'VERIFY_RECOVERY', 'GENERATE_REPORT'] as const
export type RemediationStep = typeof remediationSteps[number]
export type RemediationStepState = 'pending' | 'running' | 'done' | 'failed'

export interface RemediationStepView {
  state: RemediationStepState
  text: string
}

/** What the Remediation section knows right now; the incident page passes it to the Progress panel. */
export interface RemediationSnapshot {
  overview: RemediationOverviewResponse
  /** `undefined` while not looked up yet, `null` when no report exists. */
  report: ReportResponse | null | undefined
}

const view = (state: RemediationStepState, text: string): RemediationStepView => ({ state, text })

const approvalText: Record<string, string> = {
  Rejected: 'Rejected',
  Expired: 'Expired',
  Invalidated: 'Invalidated by a newer plan',
}

const verificationText: Record<string, string> = {
  PartiallyRecovered: 'Partially recovered',
  NotRecovered: 'Not recovered',
  VerificationUnavailable: 'Could not verify',
}

/**
 * Derives the five remediation rows from the latest plan of the incident. Only a plan requested from this
 * investigation's proposal counts; any other plan belongs to a different investigation.
 */
export function deriveRemediationSteps(snapshot: RemediationSnapshot | null, taskId: string): Record<RemediationStep, RemediationStepView> {
  // Without the Remediation section's data (still loading, or it failed) point there instead of guessing.
  const initial = snapshot ? view('pending', 'Not requested') : view('pending', 'See Remediation')
  const steps = Object.fromEntries(remediationSteps.map(step => [step, initial])) as Record<RemediationStep, RemediationStepView>
  // Items are newest first.
  const latest = snapshot?.overview.items[0]
  if (!snapshot || !latest || latest.plan.sourceTaskId !== taskId) return steps
  const { plan, approval, action } = latest
  const waiting = view('pending', 'Waiting')
  const skipped = view('pending', 'Skipped')

  steps.EVALUATE_POLICY = view('done', `${plan.riskLevel} · ${plan.requiresApproval ? 'approval required' : 'no approval needed'}`)

  if (!plan.requiresApproval) steps.AWAIT_APPROVAL = view('done', 'Not needed')
  else if (!approval) steps.AWAIT_APPROVAL = waiting
  else if (approval.status === 'Pending') steps.AWAIT_APPROVAL = view('running', 'Awaiting approver')
  else if (approval.status === 'Approved') steps.AWAIT_APPROVAL = view('done', 'Approved')
  else steps.AWAIT_APPROVAL = view('failed', approvalText[approval.status] ?? approval.status)
  const stopped = steps.AWAIT_APPROVAL.state === 'failed'

  if (!action) steps.EXECUTE_ACTION = stopped ? skipped : waiting
  else if (action.status === 'Pending') steps.EXECUTE_ACTION = view('running', 'Queued')
  else if (action.status === 'Executing') steps.EXECUTE_ACTION = view('running', 'Running')
  else if (action.status === 'Unknown') steps.EXECUTE_ACTION = view('running', 'Checking the result')
  else if (action.status === 'Succeeded') steps.EXECUTE_ACTION = view('done', 'Succeeded')
  else steps.EXECUTE_ACTION = view('failed', action.status)

  const verification = action?.verification ?? null
  if (verification) {
    steps.VERIFY_RECOVERY = verification.outcome === 'Recovered'
      ? view('done', 'Recovered')
      : view('failed', verificationText[verification.outcome] ?? verification.outcome)
  } else if (action?.status === 'Succeeded') {
    steps.VERIFY_RECOVERY = view('running', 'Verifying')
  } else {
    steps.VERIFY_RECOVERY = stopped || action?.status === 'Failed' ? skipped : waiting
  }

  const report = snapshot.report
  if (report?.status === 'Ready') steps.GENERATE_REPORT = view('done', 'Ready')
  else if (report?.status === 'Failed') steps.GENERATE_REPORT = view('failed', 'Failed')
  else if (report?.status === 'Generating' || (verification && report === null)) steps.GENERATE_REPORT = view('running', 'Writing')
  else if (verification && report === undefined) steps.GENERATE_REPORT = view('running', 'Checking')
  else steps.GENERATE_REPORT = stopped || action?.status === 'Failed' ? skipped : waiting

  return steps
}

/** True while the report for a verified action is still to come, so the Remediation section keeps refreshing. */
export function reportPending(snapshot: RemediationSnapshot): boolean {
  const verification = snapshot.overview.items[0]?.action?.verification
  if (!verification) return false
  if (snapshot.report?.status === 'Ready' || snapshot.report?.status === 'Failed') return false
  // Stop asking after two minutes so a report that is never queued does not poll forever.
  return Date.now() - new Date(verification.verifiedAtUtc).getTime() < 120_000
}
