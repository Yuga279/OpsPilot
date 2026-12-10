import type { ProposalResponse } from './types'

const actionNames: Record<ProposalResponse['actionType'], string> = {
  RestartService: 'Restart service',
  ScaleDeployment: 'Scale deployment',
  RollbackDeployment: 'Roll back deployment',
}

function show(value: unknown): string {
  return typeof value === 'object' && value !== null ? JSON.stringify(value) : String(value)
}

export function ProposalCard({ proposal, rejected }: { proposal: ProposalResponse | null, rejected: boolean }) {
  return (
    <div className="investigation-proposal">
      {rejected && (
        <p className="investigation-alert" role="alert">
          The proposed action was rejected by validation (an unsupported action or an unknown service) and was removed. No action is proposed.
        </p>
      )}
      {!proposal ? (
        !rejected && <p className="investigation-muted">No remediation was proposed.</p>
      ) : (
        <article className="investigation-proposal-card" aria-label="Proposed remediation">
          <h4>{actionNames[proposal.actionType] ?? proposal.actionType}</h4>
          <dl className="investigation-facts">
            <dt>Action type</dt><dd><code>{proposal.actionType}</code></dd>
            <dt>Target service</dt><dd>{proposal.targetService}</dd>
            <dt>Environment</dt><dd>{proposal.environment}</dd>
            <dt>Addresses hypothesis</dt><dd>#{proposal.addressesHypothesisRank}</dd>
            <dt>Parameters</dt>
            <dd>
              {Object.keys(proposal.parameters).length === 0 ? 'None' : (
                <ul className="investigation-params">
                  {Object.entries(proposal.parameters).map(([key, value]) => <li key={key}><code>{key}</code>: {show(value)}</li>)}
                </ul>
              )}
            </dd>
          </dl>
          <h5>Rationale</h5>
          <p>{proposal.rationale}</p>
          <p className="investigation-notice">This proposal is read-only. Approval and execution arrive in Phase 5; nothing has been or will be run from here.</p>
        </article>
      )}
    </div>
  )
}
