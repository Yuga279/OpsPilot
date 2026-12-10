# Investigation scenario evaluation — 2026-12-10 (live)

Scenario `payment-db-pool-exhaustion`, incident "Payment API checkout failures and high latency", 5 runs against `http://localhost:5370`. Started 2026-12-10T14:20:54+00:00, finished 2026-12-10T14:23:49+00:00.

| Criterion | Result | Required | Pass |
|---|---|---|---|
| Top hypothesis names Payment API pool exhaustion | 5 of 5 | ≥ 4 | yes |
| Every hypothesis cites valid evidence | 5 of 5 runs | all | yes |

| Run | Status | Time (s) | Models | Top hypothesis | Pool exhaustion | Evidence valid | Runbook citations | Proposal |
|---|---|---|---|---|---|---|---|---|
| 1 | Succeeded (attempt 1) | 27.0 | openrouter:openai/gpt-4o-mini | Database connection pool exhaustion in Payment API | yes | yes | 4 | RollbackDeployment payment-api {"to_version": "2.3.1"} |
| 2 | Succeeded (attempt 1) | 33.1 | openrouter:openai/gpt-4o-mini | Database connection pool exhaustion | yes | yes | 3 | RollbackDeployment payment-api {"to_version": "2.3.1"} |
| 3 | Succeeded (attempt 1) | 48.1 | openrouter:openai/gpt-4o-mini | Database connection pool exhaustion in Payment API | yes | yes | 5 | RollbackDeployment payment-api {"to_version": "2.3.1"} |
| 4 | Succeeded (attempt 1) | 36.1 | openrouter:openai/gpt-4o-mini | Database connection pool exhaustion in Payment API | yes | yes | 3 | RollbackDeployment payment-api {"to_version": "2.3.1"} |
| 5 | Succeeded (attempt 1) | 30.1 | openrouter:openai/gpt-4o-mini | Database Connection Pool Exhaustion | yes | yes | 5 | RollbackDeployment payment-api {"to_version": "2.3.1"} |

## Top hypothesis per run

1. **Database connection pool exhaustion in Payment API** (Supported, confidence 0.85): The Payment API is experiencing database connection pool exhaustion due to issues in version 2.4.0, leading to high latency, increased error rates, and checkout failures. Evidence points to all connections being in use and many requests waiting for connections, correlating with symptom descriptions from the knowledge base.
2. **Database connection pool exhaustion** (Supported, confidence 0.9): The Payment API is experiencing connection pool exhaustion, leading to high latency and elevated error rates. Evidence shows that pool utilization has reached 100%, correlating with a significant spike in SQL timeout errors, which supports the claim of connection contention post-deployment of version 2.4.0.
3. **Database connection pool exhaustion in Payment API** (Supported, confidence 0.9): The Payment API is experiencing connection pool exhaustion, indicated by 100% pool utilization and increased error rates due to timeouts. This aligns with the deployment of version 2.4.0, which likely introduced a regression that did not properly manage database connections, leading to a shortage for incoming requests.
4. **Database connection pool exhaustion in Payment API** (Supported, confidence 0.9): The Payment API is experiencing database connection pool exhaustion, leading to increased latency and error rates. This condition was initiated after the 2.4.0 deployment, which is consistent with patterns of connection leaks seen in previous deployment histories.
5. **Database Connection Pool Exhaustion** (Supported, confidence 0.9): The Payment API is experiencing high latency and errors due to database connection pool exhaustion. The evidence shows 100% pool utilization and multiple errors related to SQL timeouts, which align with symptoms described in the knowledge base. This scenario suggests that the application might not be returning database connections appropriately, particularly after the recent deployment of version 2.4.0.
