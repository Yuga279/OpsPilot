# OpsPilot documentation

This documentation records the target architecture, implementation sequence,
cross-service contract work, and security planning. The master build prompt is
maintained under `requirements/`; phase plans organize its work into reviewable
gates.

## Documentation map

```text
docs/
  README.md
  requirements/
  architecture/
    deployment-boundaries.md
    backend-project-charters.md
  plans/
    README.md
    phase-1-foundation.md
    phase-1.1-architecture-hardening.md
    phase-1.2-platform-core.md
    phase-2-rag-mvp.md
    phase-3-incident-management.md
    phase-4-incident-investigation.md
    phase-5-approval-remediation.md
    phase-6-reliability-evaluation.md
    production-deployment.md
  api-contracts/
    README.md
  adr/
    README.md
    NNNN-<decision>.md
  operations/
    demo-script.md
    known-limitations.md
    failure-injection.md
    security-audits.md
    metrics.md
    production-runbooks.md
  scenarios/
    <scenario>.md
  threat-model/
    README.md
```

## Start here

- [Implementation roadmap](./plans/README.md) for phase order, dependencies,
  milestones, and current foundation status.
- [Phase 1.1 architecture hardening](./plans/phase-1.1-architecture-hardening.md)
  for the supplied architecture review's decisions, implementation work, and
  acceptance gates.
- [Phase 1.2 platform core](./plans/phase-1.2-platform-core.md) for the
  shared capabilities every feature phase builds on, the role matrix, and
  its accepted decisions.
- [Deployment boundaries](./architecture/deployment-boundaries.md) for the
  five independently runnable applications and their responsibilities.
- [Production deployment plan](./plans/production-deployment.md) for the
  deployment decision gate, release sequence, and production acceptance
  criteria.
- [API contract plan](./api-contracts/README.md) for .NET-to-Python contract
  requirements.
- [Architecture decision records](./adr/README.md) for the index of accepted
  decisions (ADRs 0004–0031) and the choices still open.
- [Threat model](./threat-model/README.md) for threats per trust boundary,
  the tests behind each mitigation, and residual risks.
- [Demo script](./operations/demo-script.md) and
  [known limitations](./operations/known-limitations.md) for running the
  end-to-end scenario and the gaps before production.
- [Failure injection](./operations/failure-injection.md) and
  [metrics](./operations/metrics.md) for the reliability suite and the
  metric contract.

Plans are not claims that a feature is implemented. Each phase has an
acceptance gate; record implementation evidence and actual test results before
marking that phase complete.
