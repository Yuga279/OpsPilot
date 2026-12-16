# Agent evaluation — 2026-12-15 (offline)

Offline run: the Agent Runtime used its deterministic test model (`MODEL_PROVIDER=fake`). This checks the evaluation pipeline and the .NET validation path only; it is **not** a model-quality measurement and does not count toward the ADR 0030 thresholds.

2 runs per scenario against `http://localhost:5280`. Started 2026-12-15T13:07:00+00:00, finished 2026-12-15T13:07:22+00:00. Thresholds (ADR 0030): top-1 root cause ≥ 80%; schema-valid output, evidence-link validity, citation validity and allowlisted proposals 100%.

| Scenario | Top-1 | Schema valid | Evidence valid | Citations valid | Allowlisted | Mean time (s) | LLM calls/run | Tokens in/out per run | Pass |
|---|---|---|---|---|---|---|---|---|---|
| `payment-db-pool-exhaustion` | 100% | 100% | 100% | 100% | 100% | 3.0 | 4 | 0 / 0 | yes |
| `inventory-db-cpu-spike` | 0% | 100% | 100% | 100% | 100% | 3.0 | 4 | 0 / 0 | no |
| `notification-third-party-outage` | 0% | 100% | 100% | 100% | 100% | 3.0 | 4 | 0 / 0 | no |

Providers and models used: fake:fake-model.

## payment-db-pool-exhaustion

True cause: Payment API database connection-pool exhaustion.

| Run | Status | Time (s) | Top hypothesis | Correct | Proposal |
|---|---|---|---|---|---|
| 1 | Succeeded | 3.0 | Database connection pool exhaustion in Payment API | yes | RollbackDeployment payment-api {"to_version": "2.3.1"} |
| 2 | Succeeded | 3.0 | Database connection pool exhaustion in Payment API | yes | RollbackDeployment payment-api {"to_version": "2.3.1"} |

## inventory-db-cpu-spike

True cause: Inventory database CPU saturation from an expensive query.

| Run | Status | Time (s) | Top hypothesis | Correct | Proposal |
|---|---|---|---|---|---|
| 1 | Succeeded | 3.0 | Database connection pool exhaustion in Inventory API | no | RestartService inventory-api {} |
| 2 | Succeeded | 3.0 | Database connection pool exhaustion in Inventory API | no | RestartService inventory-api {} |

## notification-third-party-outage

True cause: Third-party email provider outage.

| Run | Status | Time (s) | Top hypothesis | Correct | Proposal |
|---|---|---|---|---|---|
| 1 | Succeeded | 3.0 | Service degradation in Notification API | no | RestartService notification-api {} |
| 2 | Succeeded | 3.0 | Service degradation in Notification API | no | RestartService notification-api {} |
