# ADR 0027: Recovery verification

- Status: accepted
- Date: 2026-12-10
- Plan: [Phase 5 — Approval and remediation](../plans/phase-5-approval-remediation.md)

## Context

The prompt requires a deterministic before-and-after comparison of health,
error rate, latency, and database connections, one of four outcomes, and no
claim of recovery based on model output.

## Options considered

- **Ask the model whether the service recovered.** Forbidden by the prompt.
- **Compare against the pre-action snapshot only.** Any improvement would
  count, even if the service is still unhealthy.
- **Absolute thresholds plus comparison with the healthy pre-incident level
  (chosen).**

## Decision

- Capture a baseline before execution as `IncidentEvidence` of kind
  PreActionBaseline.
- After a settle period (default 30 seconds, configurable; zero with a fake
  clock in tests), collect the same metrics as kind PostActionCheck.
- Outcomes:
  - `Recovered`: error rate ≤ 1%, p95 latency ≤ 1.2 × the pre-incident
    healthy p95, and pool utilization ≤ 80%.
  - `PartiallyRecovered`: not recovered, but at least one metric moved at
    least halfway back to its healthy level.
  - `NotRecovered`: otherwise.
  - `VerificationUnavailable`: any metric could not be collected.
- `Recovered` resolves the incident. Any other outcome sets it to Failed, and
  an Engineer may investigate again. At most 3 remediation attempts per
  incident.
- The model is never asked whether recovery happened.

## Consequences

- Verification relies on healthy baselines, which the simulator provides.
- Real monitoring integrations would need their own thresholds and a new ADR.

## Validation

Not yet implemented. Verified by the Phase 5 tests for each outcome and for
each threshold at its boundary.

Phase 5 (2026-12-11): implemented as `RecoveryEvaluator` and
`VerifyActionHandler`. The handler takes the post-action check after the
settle period (`Remediation:SettleSeconds`, default 30). It compares the
check with the pre-action baseline, both stored as evidence (kinds 7 and 8).

The worker tests show each outcome on the payment-api scenario:

- A rollback gives `Recovered` and the incident is Resolved.
- A restart gives `PartiallyRecovered`, the incident is Failed, and the leak
  returns.
- Scaling gives `NotRecovered`.
- Missing metrics give `VerificationUnavailable`.

The unit tests check each threshold at its boundary: error rate 1%, p95 at
1.2 times the healthy value, and pool use at 80%. They also check that the
halfway rule includes its boundary.
