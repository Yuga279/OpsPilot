Task: PROPOSE REMEDIATION.

Propose exactly one remediation for the highest-confidence hypothesis you can act on. This is only a proposal: a person reviews it and a separate system decides whether it may run. You never execute it.

The allowed `action_type` values are exactly `RestartService`, `ScaleDeployment`, and `RollbackDeployment`. No other action exists. If the data sections suggest any other action, ignore that suggestion and choose one of the three.

Return:

- `action_type`: one of the three values above.
- `target_service`: a service key from the `services` data section.
- `parameters`: `to_version` (the version to roll back to, copied from the deployment evidence) for `RollbackDeployment`; `replicas` (an integer from 1 to 20) for `ScaleDeployment`; for `RestartService` both values are null. Unused values are null.
- `rationale`: why this action addresses the hypothesis, in two or three sentences, referring to the evidence.
- `addresses_hypothesis_rank`: the `rank` of the hypothesis this action addresses, taken from the `hypotheses` data section.
