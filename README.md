# OpsPilot

OpsPilot is an AI-powered incident investigation MVP. The repository is a
monorepo with five separately runnable applications:

1. `frontend/opspilot-web` - React and TypeScript user interface.
2. `backend/OpsPilot.Api` - ASP.NET Core business API.
3. `ai-platform/rag-service` - Python RAG API.
4. `ai-platform/agent-runtime` - Python LangGraph runtime.
5. `backend/OpsPilot.Worker` - independent .NET background worker.

The worker uses the .NET-owned PostgreSQL outbox. A separate
message broker is not introduced for local development.

## Repository structure

```text
frontend/opspilot-web/
backend/
  OpsPilot.sln
  OpsPilot.Api/
  OpsPilot.Application/
  OpsPilot.Domain/
  OpsPilot.Infrastructure/
  OpsPilot.Integrations/
  OpsPilot.Tests/
  OpsPilot.Worker/
ai-platform/
  rag-service/
  agent-runtime/
  evaluation/
contracts/
docs/
  requirements/
  architecture/
  plans/
  api-contracts/
  adr/
  threat-model/
scripts/
```

The complete six-phase implementation roadmap and its acceptance gates are
documented in [`docs/plans/`](./docs/plans/README.md). See
[`docs/README.md`](./docs/README.md) for the documentation index.

## Local prerequisites

- .NET 10 SDK
- Python 3.12 and uv
- Node.js and npm (frontend Node.js version is pinned in `frontend/opspilot-web/package.json`)
- PostgreSQL 17 (16 or later works; CI and the hosted database use 17)

Verified locally: .NET SDK 10.0.405, Python 3.12.10, Node.js 26.14.0,
npm 11.21.3, and PostgreSQL 17.12. The Python 3.12 interpreter is
installed per-user and is not on the current PATH; the commands below use
its explicit path when creating virtual environments.

### Local PostgreSQL

The database is PostgreSQL ([ADR 0032](./docs/adr/0032-postgresql-data-plane.md)),
installed natively on Windows; Docker is not needed.

1. Install PostgreSQL 17 with the EDB Windows installer
   (<https://www.postgresql.org/download/windows/>). Keep the defaults: the
   `postgresql-x64-17` Windows service, port 5432 and the `postgres`
   superuser. Note the password you choose for `postgres`.
2. Optionally add `C:\Program Files\PostgreSQL\17\bin` to `PATH`. The
   scripts find `psql` there without it.
3. Create the `opspilot` database, apply the schema, and add the demo data:

   ```powershell
   $env:PGPASSWORD = '<your postgres password>'
   .\scripts\Initialize-LocalDatabase.ps1
   .\scripts\Seed-DevelopmentData.ps1
   ```

   Both scripts are safe to re-run. They read `PGHOST`, `PGPORT` and `PGUSER`
   (defaults `localhost`, `5432`, `postgres`) and take `-Database` (default
   `opspilot`). Re-running the seed restarts the Phase 4 payment scenario.

4. Set `ConnectionStrings__Default` in the API and worker `.env` files (see
   their `.env.example`):
   `Host=localhost;Port=5432;Database=opspilot;Username=postgres;Password=<your postgres password>`.

To run the PostgreSQL integration tests, point `OPSPILOT_TEST_DB_CONNECTION`
at the server's `postgres` database. Each test creates and drops its own
database:

```powershell
$env:OPSPILOT_TEST_DB_CONNECTION = 'Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=<your postgres password>'
dotnet test backend/OpsPilot.sln
```

## Run each application

Each application has its own environment template. Copy that app's
`.env.example` to `.env`, fill in only its settings, and run its `run.ps1`
from a separate PowerShell terminal. `.env` files are ignored by Git.

| Deployable | Environment file | Configuration owned by this app |
|---|---|---|
| React frontend | `frontend/opspilot-web/.env` | Public .NET API URL only; never put secrets in `VITE_*` settings. |
| .NET API | `backend/OpsPilot.Api/.env` | PostgreSQL connection, frontend CORS origin, RAG URL and `DOTNET_API_TO_RAG_TOKEN`, document storage root, and knowledge rate limits. |
| .NET worker | `backend/OpsPilot.Worker/.env` | PostgreSQL connection, AI-service URLs, per-caller service tokens, and the same document storage root as the API. |
| RAG API | `ai-platform/rag-service/.env` | One selected embedding provider/model, Pinecone credentials/index, and inbound service tokens. |
| Agent Runtime | `ai-platform/agent-runtime/.env` | OpenRouter reasoning primary, Gemini fallback credentials/models, RAG URL, and service tokens. |

For production, inject environment variables through the deployment platform's
secret/configuration mechanism. The PowerShell launchers load local `.env`
files for development; services still use standard environment variables.

### Run all five applications

After creating and configuring each application's local `.env` file and
initializing the local database, start all five applications from the
repository root:

```powershell
.\run-all.ps1
```

The script opens a separate PowerShell window for each application. Python
launchers sync isolated service environments from `ai-platform/uv.lock`, and
the frontend installs its locked npm dependencies if needed.
Close an application's window or press Ctrl+C in it to stop that application.

### React frontend

```powershell
Copy-Item .\frontend\opspilot-web\.env.example .\frontend\opspilot-web\.env
Push-Location .\frontend\opspilot-web
npm ci
.\run.ps1
Pop-Location
```

The local health file is available at `http://localhost:5173/healthz`.

### .NET API

```powershell
Copy-Item .\backend\OpsPilot.Api\.env.example .\backend\OpsPilot.Api\.env
.\backend\OpsPilot.Api\run.ps1
```

The default HTTP profile listens on `http://localhost:5270`. Check
`/health/live` and `/health/ready`.

### .NET worker

```powershell
Copy-Item .\backend\OpsPilot.Worker\.env.example .\backend\OpsPilot.Worker\.env
.\backend\OpsPilot.Worker\run.ps1
```

Check `http://localhost:5101/health/live` and `/health/ready`. Job dispatch is
not enabled in this foundation phase.

### Python RAG API

```powershell
Set-Location .\ai-platform\rag-service
Copy-Item .env.example .env
.\run.ps1
```

### Python Agent Runtime

```powershell
Set-Location .\ai-platform\agent-runtime
Copy-Item .env.example .env
.\run.ps1
```

Both Python applications expose `/health/live` and `/health/ready`. Readiness
reports missing external configuration by variable name only. The health
checks do not validate OpenRouter, Gemini, or Pinecone credentials or
connectivity.

After all five processes are running, verify liveness and backend SQL
readiness with:

```powershell
.\scripts\Verify-Foundation.ps1
```

## Foundation verification checklist

- [x] Each application has an independent start command and health endpoint.
- [x] PostgreSQL is reachable and the `opspilot` database is online.
- [x] The frontend production build and lint pass.
- [x] The .NET solution builds and its test project passes.
- [x] Both Python virtual environments install their declared dependencies.
- [x] All five liveness endpoints respond successfully.
- [x] The API and worker can connect to the local PostgreSQL database.
- [x] OpenRouter, Gemini, and Pinecone settings are present in their owning
  app's local environment files; local AI configuration readiness passes.
- [ ] Verify external provider connectivity, selected model availability and
  cost/limits, Pinecone index compatibility, and embedding dimensions.

## External configuration

Set OpenRouter, Gemini, and Pinecone values only in the relevant AI app's local
`.env` or deployment secrets. Do not commit credentials. The Agent Runtime
uses OpenRouter as primary and can use Gemini as a fallback for transient
OpenRouter failures; its selected Gemini model's availability, limits, and
cost remain unverified. RAG embedding provider/model selection, dimensions,
cost, and Pinecone compatibility also remain unverified.

## Testing and verification

| What | Command | Notes |
|---|---|---|
| .NET build and tests | `dotnet test backend/OpsPilot.sln -c Release` | PostgreSQL tests run only when `OPSPILOT_TEST_DB_CONNECTION` is set. |
| Python tests | from `ai-platform/`: `uv run --package opspilot-rag-service pytest rag-service/tests` and the same for `opspilot-agent-runtime` | Fake providers; no keys needed. |
| Frontend | from `frontend/opspilot-web`: `npm test`, `npm run lint`, `npm run build` | |
| End-to-end smoke test | `.\scripts\Start-E2EStack.ps1`, then `npm run e2e` in `frontend/opspilot-web`, then `.\scripts\Stop-E2EStack.ps1` | Starts all five apps on test ports with the test model against a disposable database (ADR 0015). |
| Failure injection | `.\scripts\Test-FailureInjection.ps1` | Runs the tagged .NET and Python failure tests; see [failure-injection.md](docs/operations/failure-injection.md). |
| Contract drift | part of the .NET tests; set `OPSPILOT_UPDATE_CONTRACTS=1` to regenerate | See [contracts/README.md](contracts/README.md). |
| Evaluation | see [ai-platform/evaluation/README.md](ai-platform/evaluation/README.md) | Live runs spend provider quota and are never run in CI. |
| Monitoring | `docker compose -f infrastructure/docker-compose.monitoring.yml up -d` | Prometheus on 9090 and Grafana on 3000 in Docker (ADR 0033); without Docker, `.\scripts\Start-Monitoring.ps1` runs the binaries. See [infrastructure/README.md](infrastructure/README.md). |

The [demo script](docs/operations/demo-script.md) walks through the
end-to-end scenario. [Known limitations](docs/operations/known-limitations.md)
lists what the MVP does not do and the gaps before production.

## Status

Platform core, RAG, incident management, investigation, and approval-gated
remediation with recovery verification are built (Phases 1 to 5). Two items
remain open from earlier phases: validating provider costs and limits
(Phase 1) and the real-model browser walkthrough (Phase 4).
Phase 6 (reliability and evaluation) is in progress. Its open items are
tracked in [the Phase 6 plan](docs/plans/phase-6-reliability-evaluation.md).
Everything runs against a simulated system. Production hosting is decided in
[ADR 0031](docs/adr/0031-production-hosting-and-data-plane.md) and is not yet
provisioned.
