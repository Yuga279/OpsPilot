import { formatDateTime, humanize } from '../format'
import { actionNames, metricNames } from './format'
import { ParamsList, StatusBadge } from './helpers'
import type { ActionResponse, CriterionResponse } from './types'

const outcomeText: Record<string, string> = {
  Recovered: 'The service recovered.',
  PartiallyRecovered: 'The service only partly recovered.',
  NotRecovered: 'The service did not recover.',
  VerificationUnavailable: 'Recovery could not be verified because metrics were unavailable.',
}

function num(value: number | null): string {
  return value === null || value === undefined ? '—' : String(value)
}

function criterionState(criterion: CriterionResponse): string {
  if (criterion.met) return 'Met'
  if (criterion.movedHalfway) return 'Moved halfway'
  return 'Not met'
}

export function ActionPanel({ action }: { action: ActionResponse }) {
  const verification = action.verification
  const inFlight = action.status === 'Pending' || action.status === 'Executing' || action.status === 'Unknown'
  return (
    <section className="remediation-action" aria-label="Action and verification">
      <h4>Action and verification</h4>
      <dl className="remediation-facts">
        <dt>Action</dt><dd>{actionNames[action.actionType] ?? action.actionType} on {action.targetService}</dd>
        <dt>Parameters</dt><dd><ParamsList params={action.parameters} /></dd>
        <dt>Execution status</dt><dd><StatusBadge status={action.status} /></dd>
        <dt>Attempt</dt><dd>{action.attempt}</dd>
        {action.completedAtUtc && <><dt>Completed</dt><dd><time dateTime={action.completedAtUtc}>{formatDateTime(action.completedAtUtc)}</time></dd></>}
      </dl>
      {action.status === 'Unknown' && <p className="remediation-muted" role="status">The result of this action is not yet known. The system is checking it.</p>}
      {inFlight && action.status !== 'Unknown' && <p className="remediation-muted" role="status">The action is {action.status === 'Pending' ? 'queued' : 'running'}…</p>}
      {action.status === 'Failed' && (
        <p className="remediation-alert" role="alert">The action failed{action.errorMessage ? `: ${action.errorMessage}` : '.'}{action.errorCode ? ` (${action.errorCode})` : ''}</p>
      )}

      {action.status === 'Succeeded' && !verification && <p className="remediation-muted" role="status">Waiting for recovery verification…</p>}
      {verification && (
        <div className="remediation-verification">
          <p className="remediation-row">
            <strong>Outcome</strong>
            <span className={`remediation-badge remediation-outcome-${verification.outcome.toLowerCase()}`}>{humanize(verification.outcome)}</span>
          </p>
          <p>{outcomeText[verification.outcome] ?? ''} {verification.reason}</p>
          <div className="remediation-table-scroll">
            <table className="remediation-table">
              <caption>Metrics before and after the action</caption>
              <thead>
                <tr>
                  <th scope="col">Metric</th><th scope="col">Before (baseline)</th><th scope="col">After</th>
                  <th scope="col">Healthy</th><th scope="col">Threshold</th><th scope="col">Criterion</th>
                </tr>
              </thead>
              <tbody>
                {verification.criteria.map(item => (
                  <tr key={item.metric}>
                    <th scope="row">{metricNames[item.metric] ?? item.metric}</th>
                    <td>{num(item.before)}</td><td>{num(item.after)}</td><td>{num(item.healthy)}</td><td>≤ {num(item.threshold)}</td>
                    <td><span className={`remediation-badge ${item.met ? 'remediation-status-approved' : item.movedHalfway ? 'remediation-status-pending' : 'remediation-status-rejected'}`}>{criterionState(item)}</span></td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>
      )}
    </section>
  )
}
