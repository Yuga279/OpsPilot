# ADR 0031: Production hosting, data plane, and security boundary

- Status: accepted
- Date: 2026-12-11
- Plan: [Production deployment plan](../plans/production-deployment.md)
- Supersedes: the "Production hosting remains undecided" decision in
  [Deployment boundaries](../architecture/deployment-boundaries.md) and
  [ADR index](./README.md)

## Context

OpsPilot was built as five independently runnable local applications backed by
SQL Server (`OpsPilot.Infrastructure`), local disk document storage
(`LocalDiskDocumentStore`), a local SQLite LangGraph checkpointer, Pinecone, and
cookie-based development sign-in (`DevAuth`). Moving to production requires an
explicit hosting topology, relational database decision (Path A vs Path B),
durable object and checkpoint storage, OIDC + antiforgery browser security, and
versioned schema migrations.

## Options considered

- **Path A: Managed SQL Server + Render services + Cloudflare Pages & R2 (chosen).**
  Retains EF Core SQL Server mappings, `rowversion` concurrency tokens,
  handwritten T-SQL migrations, filtered unique indexes, and `SqlOutboxStore`
  locking leases (`UPDLOCK`, `READPAST`, `ROWLOCK`) without replatforming the
  data layer.
- **Path B: Cloudflare D1 / SQLite replatforming.**
  Requires translating all T-SQL schemas and indexes, replacing EF Core's SQL
  Server provider and `SqlClient` outbox store, redesigning optimistic
  concurrency, and re-proving transactional and isolation guarantees on a new
  engine.

## Decision

- **Database path (Path A).** Production and staging use a managed SQL
  Server-compatible database over encrypted connections with narrowly scoped
  API and worker credentials. Path B (D1) remains deferred as a separate
  replatforming programme.
- **Topology & same-site custom domains.**
  - `app.<domain>`: React/Vite static frontend on Cloudflare Pages/Workers with
    `VITE_AUTH_MODE=oidc` and `VITE_API_BASE_URL=https://api.<domain>`.
  - `api.<domain>`: Public Render web service (`backend/OpsPilot.Api/Dockerfile`),
    the only application service reachable from the browser. Same registrable
    domain preserves `SameSite=Strict` cookies and `__Host-OpsPilot.Antiforgery`.
  - Private Render services (`type: pserv`): `opspilot-worker`, `opspilot-rag`,
    and `opspilot-agent-runtime`, reachable only on Render's private network
    and exposing `/health/live` and `/health/ready` for platform supervision.
- **Document storage.** `IDocumentStore` selects `R2DocumentStore` when
  `DocumentStorage:Provider=R2` using a private Cloudflare R2 bucket via
  `AWSSDK.S3` (`LocalDiskDocumentStore` remains default for local development
  and tests).
- **Agent checkpoints.** `opspilot-agent-runtime` runs as a single instance
  (`numInstances: 1`) backed by a persistent disk at `/var/data/checkpoints.sqlite`
  (`CHECKPOINT_DB_PATH`). Scaling beyond one instance requires replacing
  `AsyncSqliteSaver` with a shared checkpointer (still recorded as an open
  decision for post-MVP scale).
- **Schema migrations & startup validation.** `OpsPilot.Migrations` packages
  `infrastructure/sql/*.sql`, enforces no `GO` batches, tracks SHA-256 checksums
  in `dbo.OpsPilotSchemaMigrations`, and runs before API/worker rollout. Both
  API and worker verify `Database:RequiredSchemaVersion` on startup via
  `SchemaVersionVerifier`.
- **Production authentication & antiforgery.** Outside `Development`,
  `DevAuth:Enabled=true` throws at startup and `/api/dev/*` returns `404`.
  `GET /api/auth/sign-in` challenges OpenID Connect (`code` + PKCE),
  `OidcClaimsTransformer` maps `sub`, `tenant_id`, and `role` claims,
  `UseForwardedHeaders()` preserves `https` scheme/host behind TLS proxies, and
  `CookieAntiforgeryFilter` enforces `X-OpsPilot-Antiforgery` on all
  cookie-authenticated state-changing requests while exempting internal
  `ServiceToken` requests.

## Consequences

- No SQL Server semantics, EF Core mappings, or outbox lease guarantees are
  sacrificed for the first production release.
- Browser and API must share one registrable custom domain (`app.<domain>` and
  `api.<domain>`).
- Production deployments require `OpsPilot.Migrations` to run prior to API/worker
  startup whenever `Database:RequiredSchemaVersion` advances.

## Validation

Verified by `ProductionAuthAndAntiforgeryTests`, `R2DocumentStoreDeploymentTests`,
and `SchemaVersionAndMigrationsTests` in `OpsPilot.Tests`, frontend OIDC/antiforgery
tests in `client.test.tsx`, and CI container build/health-probe and SQL migration
checks.
