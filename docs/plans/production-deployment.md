# Production deployment plan

- Status: ready for staging provisioning (in-repo deployment engineering complete; live cloud provisioning gates remain open)
- Scope: deploy the five existing OpsPilot applications to production with a
  Cloudflare-hosted frontend and document storage, Render-hosted application
  services, Pinecone, and a production-grade relational database.
- Decision owner: platform/architecture owner

## Purpose and non-goal

This plan turns the current local-first implementation into a supportable
production deployment. It covers the React frontend, .NET API, .NET worker,
RAG API, Agent Runtime, SQL data, document storage, and the external AI and
Pinecone integrations.

It does **not** make a production deployment from the current PowerShell
launchers, nor does it treat Cloudflare D1 as a transparent replacement for
SQL Server. Current use of EF Core's SQL Server provider, T-SQL migrations,
`rowversion`, filtered indexes, and the locking claim in `SqlOutboxStore`
means D1 requires a separate database-migration programme.

## Deployment decision gate

Choose one database path before provisioning application services. Record the
choice in a new ADR that supersedes the "hosting undecided" statement in
`docs/architecture/deployment-boundaries.md`.

| Path | Decision | Result | Recommendation |
|---|---|---|---|
| A | Retain SQL Server semantics and use a managed SQL Server-compatible production database. | Keeps EF Core mappings, handwritten T-SQL, outbox lease claims, and existing tests largely intact. | **Recommended for the first production release.** |
| B | Make Cloudflare D1 mandatory. | Requires a SQLite schema, a new persistence/data-access approach, a new outbox and concurrency design, and full regression testing before production. | Treat as a follow-on replatforming project, not as deployment configuration. |

Do not provision a D1 database or a Cloudflare Queue as a partial substitute
for the current `messaging.OutboxMessages` table. Decide the durable-work
architecture as part of Path B, and implement it end to end before switching
traffic.

### Recommended target topology (Path A)

```text
Browser
  |
  +-- app.<domain>        Cloudflare static frontend
  |
  +-- api.<domain>        Render: .NET API ---- managed SQL Server
                                |  |                 |
                                |  +-- R2 document    +-- schema / outbox
                                |      storage
                                +-- internal calls --> Render: RAG API --> Pinecone
                                                    --> Render: Agent Runtime

Render background worker --- managed SQL Server / R2 --- RAG API / Agent Runtime
```

The RAG API and Agent Runtime have no browser-facing routes and must be
internal-only. The worker has no public route other than the health endpoint
needed by the hosting platform. The API is the only application service
reachable from the frontend.

Use subdomains of one custom registrable domain, for example
`app.example.com` and `api.example.com`. This keeps the browser and API
same-site, which is required by the current `SameSite=Strict` cookie design.
Do not use unrelated public platform domains as the permanent frontend and
API origins.

## Delivery sequence

### 0. Approve architecture and operating model

- [x] Select Path A or Path B and create the decision ADR. (Recorded in [ADR 0031](../adr/0031-production-hosting-and-data-plane.md): Path A.)
- [ ] Name the production, staging, and development environments; assign
      separate accounts/projects, DNS names, secrets, and data stores to each.
- [ ] ~~Confirm the managed SQL Server service for Path A~~ Superseded by
      [ADR 0032](../adr/0032-postgresql-data-plane.md): Render managed
      PostgreSQL (`opspilot-db` in `render.yaml`, paid plan for backups and
      point-in-time recovery), or another host per the
      [provider guide](../operations/postgresql-providers.md). Still open:
      confirm the plan, backup retention, a restore test, capacity, cost and
      owner.
- [ ] Define production data retention, deletion, and backup requirements for
      SQL records, R2 documents, Pinecone vectors, and LangGraph checkpoints.
- [ ] Name service owners, on-call/escalation contacts, and an incident
      communication channel before the first live deployment.

**Exit gate:** the database path, production domains, environments, data
retention, and service ownership are approved in writing. No production
credentials exist in repository files.

### 1. Make every deployable platform-ready

Add a repeatable, Linux-compatible packaging path for all five applications.
The existing `run.ps1` scripts remain local-development helpers; they are not
production startup commands.

- [x] Add a production build/start definition for `backend/OpsPilot.Api` that
      listens on the injected `PORT`, binds to `0.0.0.0`, and exposes
      `/health/live` and `/health/ready`.
- [x] Add a separate production build/start definition for
      `backend/OpsPilot.Worker`. Ensure the worker has a supervised process
      lifecycle and only begins dispatching after configuration and database
      readiness succeed.
- [x] Add production build/start definitions for
      `ai-platform/rag-service` and `ai-platform/agent-runtime` using the
      locked `uv` workspace dependencies. Start Uvicorn with `--host 0.0.0.0`
      and the injected `PORT`; do not use the current launcher default of
      `127.0.0.1`.
- [x] Build the frontend with a staging or production `VITE_API_BASE_URL`.
      Treat it as public build-time configuration and never place a secret in
      a `VITE_*` value.
- [x] Add graceful shutdown and readiness behaviour for all services so an
      interrupted deployment does not abandon an in-flight outbox lease or
      investigation without a visible retry path.
- [x] Add platform build checks to CI: build each deployable from a clean
      checkout, run its production command, and probe its health endpoints.

**Exit gate:** each service can be built and started on Linux without
PowerShell, a local `.env`, or a fixed localhost port.

### 2. Replace production-only local state

#### 2.1 Documents: R2 implementation

`IDocumentStore` is the intended replacement boundary. Add an R2-backed
implementation without changing the knowledge controller or worker handler
contracts.

- [x] Implement `R2DocumentStore` for `SaveAsync`, `ReadAsync`, and
      `DeleteAsync` in `OpsPilot.Infrastructure` using R2's S3-compatible
      interface or a narrowly scoped R2 client.
- [x] Preserve the existing storage-key rules: keys are tenant/document/version
      scoped, inaccessible to callers, and cannot escape their expected
      prefix. Do not make buckets or objects public.
- [x] Register the R2 implementation in both the API and worker through a
      single explicit storage-provider setting. Keep `LocalDiskDocumentStore`
      for local development and tests.
- [x] Add unit and integration tests for read/write/delete, missing objects,
      tenant isolation, retry-safe indexing, and an R2 access-denied response.
- [ ] Configure separate staging and production buckets, least-privilege
      credentials for only the API and worker, encryption, retention/versioning
      policy, lifecycle rules, and backup/restore verification.

#### 2.2 Agent checkpoints

The Agent Runtime currently writes SQLite checkpoints to
`ai-platform/agent-runtime/.data/checkpoints.sqlite`.

- [x] Choose either a Render persistent disk with documented backup and
      recovery behaviour, or replace the SQLite checkpointer with a managed,
      durable checkpoint store. (Render persistent disk in `render.yaml`.)
- [x] Ensure only one compatible runtime instance can write a SQLite
      checkpoint database. If horizontal scaling is required, select a shared
      checkpointer instead of a shared disk assumption. (`numInstances: 1`.)
- [ ] Test runtime restart, deployment replacement, and failed checkpoint
      recovery during an investigation.

**Exit gate:** no production-critical bytes, documents, or checkpoints rely
on an ephemeral service filesystem. Restore tests have succeeded for the
chosen stores.

### 3. Prepare the data plane and release migration process

The database is PostgreSQL ([ADR 0032](../adr/0032-postgresql-data-plane.md));
the schema and transaction model are unchanged from SQL Server.

- [ ] Provision separate PostgreSQL databases for staging and production (the
      Render Blueprint declares one per Blueprint instance). Off Render,
      require TLS and a narrowly scoped role for the API and worker.
- [x] Turn `infrastructure/sql/*.sql` into a versioned, idempotent release
      migration artifact owned by the API release process, as required by ADR
      0010. The worker must never apply schema changes. (`OpsPilot.Migrations`.)
- [x] Add schema-version validation at API and worker startup so a service
      fails clearly when deployed against an incompatible database. (`SchemaVersionVerifier`.)
- [x] Establish backwards-compatible migration rules: expand schema, deploy
      compatible code, backfill if needed, then contract only in a later
      release. Do not make destructive schema changes in the same release as
      a feature cutover. (Documented in `docs/operations/production-runbooks.md`.)
- [ ] Exercise backup, restore, migration, and rollback against staging data
      before the production release.
- [ ] Load-test the SQL-backed SSE polling and outbox claim query under the
      expected concurrent user and worker load; set pool sizes, poll cadence,
      and database alert thresholds from those results.

For Path B, stop here and execute the D1 replatforming work below before
deploying production traffic.

### 4. Complete the production security boundary

- [x] Implement production OIDC or another approved production identity
      provider. The existing `/api/dev/sign-in` route must stay unavailable
      outside Development, and the production principal must issue the same
      user, tenant, and role claims that authorization uses today.
- [x] Implement and test antiforgery protection for every cookie-authenticated
      state-changing request. ADR 0011 specifies it, but it is not currently
      registered in the API startup path.
- [x] Configure HTTPS-only cookies, production forwarding/proxy settings, and
      the exact `Frontend:Origin` custom-domain URL. Verify credentialed CORS,
      sign-in/sign-out, refresh, and SSE in real browsers. (Server/client configuration and automated tests done; live custom-domain browser verification happens on staging.)
- [ ] Keep RAG, Agent Runtime, and worker endpoints private. Restrict API
      internal routes to service-token authentication, rotate the distinct
      caller tokens, and store them only in the owning service's secret store.
- [ ] Store SQL, R2, Pinecone, OpenRouter, Gemini, and internal service tokens
      in platform-managed secrets. Document rotation without downtime and scan
      CI logs, container output, and telemetry for secret leakage.
- [ ] Apply upload size/type controls and gateway rate limits in addition to
      the application's existing tenant/user rate limits. Record an incident
      response procedure for provider abuse or unexpected model spend.

**Exit gate:** an unauthenticated request cannot reach protected API data;
cross-tenant access is rejected; internal routes reject browser cookies and
incorrect service tokens; browser authentication and SSE work on the custom
domains; no development sign-in works in staging or production.

### 5. Provision and configure staging

- [ ] Create a Cloudflare static-site project for the frontend and separate
      Render services for API, worker, RAG API, and Agent Runtime.
- [ ] Configure Render health checks, restart policy, service dependencies,
      CPU/memory/disk limits, and minimum instances based on the load test.
- [ ] Configure private service discovery/network access for Python services;
      only the API may be public.
- [ ] Create staging R2 storage, staging Pinecone index/namespace policy, and
      staging database. Never point staging at production data or provider
      credentials.
- [ ] Inject the environment variables listed in each service's `.env.example`
      plus the production-only hosting values. Validate names and presence at
      startup without logging secret values.
- [ ] Run `Provision-PineconeEmbeddingIndex.ps1`'s equivalent controlled
      provisioning process once per environment and verify the embedding
      identity before accepting uploads.

**Exit gate:** all staging services report healthy; no public path reaches the
Python services or worker; the API can reach only its required dependencies.

### 6. Automate release, verification, and promotion

- [x] Add a deployment workflow triggered by a reviewed release/tag. It must
      run the existing .NET, frontend, Python, contract-snapshot, and SQL
      integration checks before any promotion. (`.github/workflows/release.yml`.)
- [x] Build immutable frontend artifacts and service images, publish their
      digests, and promote the same tested artifacts from staging to
      production.
- [x] Run the reviewed schema migration artifact as a distinct release step
      before API/worker rollout. Capture its output and schema version as a
      release artifact.
- [x] Deploy in this order: storage/database prerequisites; RAG API and Agent
      Runtime; API; worker; frontend. Start the worker only after the API,
      database, storage, and dependent internal services pass readiness.
- [x] Add post-deploy smoke tests for sign-in, an authorized API request,
      and a service-token rejection (`scripts/Test-ProductionSmoke.ps1`); expand
      with live document upload/index/search/citation, outbox retry, and
      investigation SSE probes against provisioned staging dependencies.
- [x] Define rollback per component. Use immutable artifact rollback for
      stateless services; use a forward-fix or tested compatible rollback for
      schema changes; pause the worker before a rollback that could change
      message semantics. (`docs/operations/production-runbooks.md`.)

Status (2026-12-15): the Blueprint services deploy from `main` only after every
GitHub check on the commit passes (`autoDeployTrigger: checksPass`), with the
API's `preDeployCommand` applying migrations first. `release.yml` had never run
and could not have: CI was not callable (`workflow_call` added) and the smoke
step mixed bash into PowerShell (fixed); a production release now fails instead
of skipping a missing deploy hook, Cloudflare secret, or smoke URL. Still open:
Render builds its own images from the Dockerfiles, so the GHCR images and
digests are not what runs, and deploy hooks are not awaited in order. Both need
image-backed Render services (`runtime: image`) and a Render API key.

**Exit gate:** a staging release has completed automatically from a clean
checkout, with recorded artifact digests, migration output, smoke-test output,
and a successful rollback rehearsal.

### 7. Establish operations before production cutover

- [ ] Send structured logs, traces, and health status to a retained,
      access-controlled observability destination. Correlate API, worker, RAG,
      Agent Runtime, and provider calls using the existing trace/correlation
      context.
- [x] Define dashboards and alerts for API error/latency, auth failures,
      database health and connection exhaustion, outbox queue age and dead
      letters, RAG/indexing failures, checkpoint failures, SSE disconnects,
      Pinecone errors, R2 errors, and OpenRouter/Gemini usage and cost. (`docs/operations/production-runbooks.md`.)
- [x] Write operational runbooks for failed outbox messages, provider outage,
      R2 restore, SQL restore, Pinecone re-index, token rotation, checkpoint
      recovery, and rollback. Link them from `datasets/runbooks/` or the
      operations documentation location chosen by the team. (`docs/operations/production-runbooks.md`.)
- [ ] Schedule recurring access reviews, dependency updates, backup-restore
      tests, provider cost reviews, and a disaster-recovery exercise.

**Production release gate:** all previous exit gates pass in staging; the
rollback rehearsal and restore tests have evidence; operational alerts route
to an owner; and the product owner explicitly approves production cutover.

## Path B: required D1 replatforming work

> Path B was not taken. The database moved to PostgreSQL instead
> ([ADR 0032](../adr/0032-postgresql-data-plane.md),
> [migration plan](./postgresql-migration.md)); this section is kept as the
> record of what D1 would have required.

If D1 is a hard requirement, create a separately estimated project and do not
mix it with the Path A release. Its minimum scope is:

1. Translate `infrastructure/sql` into SQLite/D1 schema and migrations,
   including named-schema removal, supported index expressions, data type
   mapping, and a replacement optimistic-concurrency token.
2. Replace `UseSqlServer`, raw `Microsoft.Data.SqlClient` access, SQL Server
   health checks, and the handwritten migration runner. Either adopt a
   compatible data layer or define a versioned service boundary in front of
   D1; do not allow the .NET API to depend on an unsupported driver.
3. Redesign tenant data access, auditing, incident-number allocation, and all
   transactional assumptions. Verify equivalent tenant isolation and audit
   guarantees.
4. Replace `SqlOutboxStore`'s `UPDLOCK`, `READPAST`, lease, and atomic claim
   logic with a durable design that has one clear ownership/acknowledgement
   protocol. If Cloudflare Queues is selected, introduce the required consumer
   component and make retry, duplicate delivery, dead-letter handling, and
   observability explicit.
5. Port the full SQL integration suite and add high-concurrency, crash,
   duplicate-delivery, and recovery tests. Prove that each outbox message is
   processed at least once without unsafe concurrent handling.
6. Plan and rehearse a one-way data migration, a freeze/cutover window, data
   reconciliation, rollback criteria, and a period of dual-read or dual-write
   only if it has a verified consistency model.

**Path B exit gate:** all relational behaviour, outbox semantics, security
isolation, and recovery guarantees have automated evidence on the new data
plane. Only then may the deployment workflow target D1.

## Evidence to attach to the release

- Decision ADR and approved environment/topology diagram.
- Build logs and image/artifact digests for all five deployables.
- Staging migration output, database backup/restore evidence, and schema
  compatibility test output.
- R2 document-store, Pinecone, outbox, checkpoint-recovery, and end-to-end
  smoke-test output.
- Browser evidence for OIDC, antiforgery, CORS, cookie handling, and SSE.
- Security review of public routes, secret ownership, and service tokens.
- Dashboard/alert links, on-call ownership, runbooks, rollback rehearsal, and
  explicit production-cutover approval.

## Out of scope

- Approval/remediation features and the broader Phase 5/6 product work.
- Replacing Pinecone or the selected LLM/embedding providers.
- Real infrastructure remediation.
- A D1 migration unless Path B is explicitly chosen.
