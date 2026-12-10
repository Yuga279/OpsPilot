# Investigation scenario evaluation — 2026-12-10 (live)

Scenario `payment-db-pool-exhaustion`, incident "Payment API checkout failures and high latency", 5 runs against `http://localhost:5370`. Started 2026-12-10T14:15:10+00:00, finished 2026-12-10T14:17:36+00:00.

| Criterion | Result | Required | Pass |
|---|---|---|---|
| Top hypothesis names Payment API pool exhaustion | 3 of 5 | ≥ 4 | no |
| Every hypothesis cites valid evidence | 2 of 5 runs | all | no |

| Run | Status | Time (s) | Models | Top hypothesis | Pool exhaustion | Evidence valid | Runbook citations | Proposal |
|---|---|---|---|---|---|---|---|---|
| 1 | Failed (attempt 1) | 9.2 |  | — | no | no | 0 | none |
| 2 | Succeeded (attempt 1) | 39.1 | openrouter:openai/gpt-4o-mini | Database connection pool exhaustion causing failures | yes | yes | 4 | RollbackDeployment payment-api {"to_version": "2.3.1"} |
| 3 | Succeeded (attempt 1) | 39.1 | openrouter:openai/gpt-4o-mini | Database connection pool exhaustion | yes | yes | 3 | RollbackDeployment payment-api {"to_version": "2.3.1"} |
| 4 | Failed (attempt 1) | 6.0 |  | — | no | no | 0 | none |
| 5 | Succeeded (attempt 1) | 51.1 | openrouter:openai/gpt-4o-mini | Database connection pool exhaustion causes payment API failures | yes | no | 3 | RollbackDeployment payment-api {"to_version": "2.3.1"} |

## Top hypothesis per run

2. **Database connection pool exhaustion causing failures** (Supported, confidence 0.9): The payment-api is experiencing database connection pool exhaustion, resulting in high error rates and timeouts. This has been corroborated by evidence showing 100% pool utilization with multiple waiting requests and errors related to SQL timeouts. The recent deployment of version 2.4.0 may have introduced this issue as it coincides with the spike in errors and latency.
3. **Database connection pool exhaustion** (Supported, confidence 0.9): The Payment API is experiencing a connection pool exhaustion, which has led to intermittent timeouts and high latency after the 2.4.0 deployment. Evidence shows 100% utilization of the database connection pool, causing a significant rise in error rates and latency.
5. **Database connection pool exhaustion causes payment API failures** (Supported, confidence 0.9): The Payment API is experiencing connection pool exhaustion, which began after the 2.4.0 deployment. Evidence shows that pool utilization is at 100% with many waiting requests, leading to high latency and error rates in payment transactions. This aligns with reports of timeouts and degraded service that coincide with the deployment.
