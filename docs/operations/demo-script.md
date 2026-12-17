# Demo script: investigate, approve, recover, report

This script walks through the end-to-end scenario: the Payment API connection
pool runs out after release 2.4.0. The steps are the same ones the Playwright
smoke test (`frontend/opspilot-web/e2e/demo-flow.spec.ts`) automates, so the
demo and the test cannot drift apart.

It takes about ten minutes with a real model, or about one minute with the
test model.

## Before the demo

1. All five apps are running (`.\run-all.ps1`). It applies the migrations and
   the demo seed to the PostgreSQL database in `ConnectionStrings__Default`
   first. On a new local server, create the database once:

   ```powershell
   $env:PGPASSWORD = '...'
   .\scripts\Initialize-LocalDatabase.ps1
   .\scripts\Seed-DevelopmentData.ps1
   ```

2. `.\scripts\Verify-Foundation.ps1` reports every app live and the API and
   worker ready.
3. Optional: start Prometheus and Grafana with
   `docker compose -f infrastructure/docker-compose.monitoring.yml up -d` (see
   [infrastructure/README.md](../../infrastructure/README.md)) and open the
   **OpsPilot overview** dashboard.
4. Optional: rehearse with no provider keys. Run the stack with the test model
   instead: `.\scripts\Start-E2EStack.ps1`, then open `http://localhost:5183`.
   That stack creates its own disposable database on the PostgreSQL server
   named by `PGHOST`, `PGPORT`, `PGUSER` and `PGPASSWORD`. Stop it with
   `.\scripts\Stop-E2EStack.ps1`.

## The flow

| Step | Who | What to do | What to point out |
|---|---|---|---|
| 1 | Engineer | Open `http://localhost:5173` and choose **Continue as Engineer**. | The header shows the user, the tenant and the role. Sign-in is a development-only switcher (ADR 0011). |
| 2 | Engineer | Open **Incidents**, then **Payment API checkout failures and high latency**. | The incident and its timeline come from the seeded demo tenant. |
| 3 | Engineer | Choose **Start investigation**. | Progress and the event log update live over SSE. Each step is a LangGraph node in the Agent Runtime. The .NET API owns the task. |
| 4 | Engineer | Wait for **Hypotheses** and **Proposed action**. | Every hypothesis links to evidence that was issued to this task, and to runbook passages. Unsupported claims are marked `Unverified`. The proposal is *Roll back deployment* of `payment-api` to 2.3.1, an allowlisted action (ADR 0025). |
| 5 | Engineer | Under **Request remediation**, enter a justification and submit. | The incident moves to *Awaiting approval*. The Engineer cannot approve their own request. |
| 6 | Approver | **Sign out**, choose **Continue as Approver**, open **Approvals**, then the request. | The approval is bound to the exact action, target and parameters. A changed proposal invalidates it (ADR 0025). An Admin cannot approve. |
| 7 | Approver | Enter a comment and choose **Approve**. | The worker runs the rollback against the simulation only. Nothing real is touched (ADR 0026). |
| 8 | Either | Return to the incident and open **Action and verification**. | After the settle period, verification compares fresh metrics with thresholds and reports **The service recovered.** (ADR 0027). |
| 9 | Either | Open **Incident report** and choose **Download Markdown**. | The report separates facts from model-written narrative (ADR 0028). |

## Variants

Two more scenarios have a different true cause. An Admin can switch the demo
tenant to one of them in Development:

```http
POST /api/dev/simulation/reset?scenario=inventory-db-cpu-spike
POST /api/dev/simulation/reset?scenario=notification-third-party-outage
```

- [Inventory API database CPU spike](../scenarios/inventory-db-cpu-spike.md):
  the Notification API deployment 12 minutes earlier is a red herring.
- [Notification API third-party outage](../scenarios/notification-third-party-outage.md):
  no recent deployment, so a rollback is the wrong answer.

Create an incident for the affected service, then investigate it as in step 3.

## Showing failure handling

- Approval rejected: in step 7 choose **Reject**. Nothing is executed and an
  audit record is written (the Audit page itself is not built yet).
- Dependency failure: start the worker with
  `Faults__Http__Rag=unavailable:3` (Development only). Indexing retries and
  then succeeds. See [failure-injection.md](./failure-injection.md) for the
  full table and the tests behind each row.
- Metrics: the Grafana dashboard shows investigation duration, approval wait,
  remediation outcomes, outbox backlog and dead letters, LLM latency, tokens
  and fallback use.
