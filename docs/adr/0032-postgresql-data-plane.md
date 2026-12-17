# ADR 0032: Move the relational database from SQL Server to PostgreSQL

- Status: accepted (decisions confirmed by the owner on 2026-12-15)
- Date: 2026-12-15
- Plan: [PostgreSQL migration plan](../plans/postgresql-migration.md)
- Supersedes: the database path of
  [ADR 0031](./0031-production-hosting-and-data-plane.md) (Path A, managed SQL
  Server). The rest of ADR 0031 stands: Render services, Cloudflare Pages and
  R2, OIDC and antiforgery, the migration runner and startup schema checks.

## Context

ADR 0031 chose a managed SQL Server-compatible database for staging and
production. No provider was chosen (an open item in the
[production deployment plan](../plans/production-deployment.md)), and the
choice turned out to be awkward:

- Render, which hosts every other service, offers managed PostgreSQL but not
  SQL Server. A SQL Server would live with another provider and be reached over
  the public internet, so its firewall must admit Render's outbound addresses
  and, for the release workflow's migration step, GitHub's changing runner
  addresses.
- The only lasting free managed SQL Server is the Azure SQL Database free
  offer. Other options are time-limited credits (AWS RDS, Express edition
  only) or self-managed servers.
- Cloudflare D1 (Path B) is SQLite and is reachable from .NET only through an
  HTTP API, so it remains unsuitable.

No staging or production database exists yet, so there is no data to move.
The change is a port of schema and code, not a data migration.

### What depends on SQL Server today

Measured on `main` at `18d9dae9`:

| Area | SQL Server feature | Where |
|---|---|---|
| EF Core provider | `UseSqlServer` | API and worker startup |
| Schema | 6 T-SQL scripts, 787 lines: `uniqueidentifier` (66), `nvarchar` (89), `datetimeoffset` (38), `bit` (6), `IDENTITY` (2); 133 catalog lookups and 47 `IF EXISTS` guards for idempotency | `infrastructure/sql/` |
| Optimistic concurrency | `rowversion` on 11 tables, exposed as the incident `ETag` | Schema, `OpsPilotDbContext`, `IncidentsController` |
| Outbox claim | `TOP`, `WITH (UPDLOCK, READPAST, ROWLOCK)`, `OUTPUT inserted.*`, `SYSUTCDATETIME()`, `DATEADD` | `SqlOutboxStore` |
| Partial unique indexes | `HasFilter("[Status] ...")` on 2 indexes | `OpsPilotDbContext`, scripts 002 and 003 |
| Duplicate-key detection | `SqlException { Number: 2601 or 2627 }` | `InternalSupport`, `KnowledgeController` |
| JSON payloads | 16 `nvarchar(max)` columns | `OpsPilotDbContext` |
| Raw connections | `SqlConnection` | health check, connectivity check, schema-version check, migration runner |
| Case-insensitive text | the default SQL Server collation | unique keys on `Email`, service `Key`, `ServiceKey`; incident search with `Title.Contains` |
| Tooling | `sqlcmd` | `Initialize-LocalDatabase.ps1`, `Seed-DevelopmentData.ps1`; the CI `outbox-integration` job's SQL Server container |

## Options considered

- **Path A: keep SQL Server (ADR 0031).** No code change. Needs an external
  provider (Azure SQL, AWS RDS) and a public firewall path from Render and
  GitHub.
- **Path B: Cloudflare D1.** SQLite semantics, no TCP access from .NET, and no
  row locking for the outbox. Rejected again.
- **Path C: PostgreSQL on Render (proposed).** The database runs on Render's
  private network next to the API and worker, with point-in-time recovery on
  paid plans. Npgsql's EF Core provider (10.x, matching EF Core 10) is mature,
  and `FOR UPDATE SKIP LOCKED` is the standard PostgreSQL outbox claim. It also
  opens a later option of a shared PostgreSQL checkpointer for the Agent
  Runtime, which ADR 0031 left open.

## Decision

Adopt Path C, cut over completely, and keep the existing architecture:
hand-written SQL migrations, the .NET-owned transactional outbox, and the same
tenancy and concurrency guarantees. The owner confirmed rows 2, 4, 5 and 6 on
2026-12-15; the other rows have no competing option.

| # | Question | Decision | Alternative not taken |
|---|---|---|---|
| 1 | Engine and version | PostgreSQL 16 or later, available from every major host. Local development, CI and the hosted database run the same major version. | — |
| 2 | Hosting | **Provider-neutral, Render by default.** The application depends only on standard PostgreSQL and one connection string (`ConnectionStrings__Default`), so moving to Neon, Supabase, Azure Database for PostgreSQL, AWS RDS or a self-managed server is a configuration change. The default is Render managed PostgreSQL on a paid instance for staging and production, so backups and point-in-time recovery exist; Render's free instance expires after 30 days and has no backups, so it suits only short-lived demos. See *Provider neutrality* below. | Tie the design to Render-only features |
| 3 | Support both engines? | No. Replace SQL Server entirely. With no production data, dual support only doubles the test matrix. | A provider switch kept for a transition period |
| 4 | Identifier naming | **Confirmed:** snake_case tables and columns through the `EFCore.NamingConventions` package, schemas kept (`incidents`, `messaging`, ...). All hand-written SQL is rewritten anyway, and unquoted lowercase names avoid quoting mistakes for good. | Keep PascalCase, which requires double quotes in every hand-written statement |
| 5 | Optimistic concurrency | **Confirmed:** map PostgreSQL's `xmin` system column as a `uint` row version (`IsRowVersion()`), the Npgsql-documented pattern. The incident `ETag` stays an opaque string, so the frontend is unchanged. `xmin` is a 32-bit transaction counter; a false match needs a wraparound landing on the same value between a read and its update, which we accept. | An explicit `Version` column incremented by a `SaveChanges` interceptor |
| 6 | Text comparison | **Confirmed:** keep PostgreSQL's case-sensitive default. Normalise `Email` and service keys to lowercase when they are written, so their unique keys stay case-insensitive in effect. Make incident search case-insensitive with `ILIKE` (`EF.Functions.ILike`). Idempotency keys become case-sensitive, which is correct. | `citext` columns, or a nondeterministic collation (which blocks `LIKE` before PostgreSQL 18) |
| 7 | Time values | `timestamptz` for every `datetimeoffset`. The code already writes UTC everywhere (`...AtUtc`); Npgsql rejects a non-zero offset, so any value that is not UTC fails loudly instead of being stored shifted. | — |
| 8 | JSON payload columns | `text`, for parity: no change to how payloads are written, compared or hashed. | `jsonb`, later and per column, where a query needs it |
| 9 | Outbox claim | `UPDATE ... WHERE id IN (SELECT id ... ORDER BY created_at_utc, id LIMIT @batch FOR UPDATE SKIP LOCKED) RETURNING ...`, with the same lease, attempt and dead-letter semantics. | — |
| 10 | Migrations | Keep `OpsPilot.Migrations`: SHA-256 checksums, ordered scripts, a history table, and `Database:RequiredSchemaVersion` checks at startup. Replace the T-SQL scripts with a PostgreSQL set renumbered from `001`, and run each script in one transaction (PostgreSQL has transactional DDL). The runner takes only a connection string, so it runs anywhere: Render's API `preDeployCommand` is the default path, and the release workflow's migration step stays available, optional, for hosts where that is how migrations run. | Migrations tied to one host's deploy hook |
| 11 | Duplicate-key detection | `PostgresException { SqlState: "23505" }` (`unique_violation`), behind one shared helper. | — |
| 12 | Local development | A native Windows PostgreSQL install (no Docker, per the earlier local-development decision), set up and seeded by rewritten PowerShell scripts using `psql`. CI uses a `postgres` service container. | — |

### Provider neutrality

These rules keep row 2's promise that changing provider is configuration only:

- Use only core PostgreSQL 16 features: no provider-specific extensions, APIs
  or SQL. An extension may be added later only through a new ADR, and only if
  the major hosts all offer it.
- All connection details, including TLS (`SSL Mode`), timeouts and pooling,
  come from the connection string. The code never assumes a host name, port or
  provider.
- Transaction-mode connection poolers (for example Supabase's pooler or Neon's
  pooled endpoint) need Npgsql options such as disabling automatic statement
  preparation. Prefer the provider's direct or session-mode connection;
  otherwise set the options in the connection string, not in code.
- Render-specific wiring stays in `render.yaml` (`databases:` and
  `fromDatabase`). Any other provider supplies `ConnectionStrings__Default` as
  an ordinary secret.
- A provider guide lists a connection-string example and the migration path for
  each supported host.

## Consequences

- By default the database moves onto Render's private network. No public
  firewall rules are needed, and the release workflow does not need to reach
  the database. A host outside Render brings back a firewall path, which that
  host's guide entry describes.
- Every hand-written SQL statement, the six schema scripts, the SQL integration
  tests, the CI service container and the local database scripts are
  rewritten. Behaviour must not change except for the text-comparison rules in
  row 6.
- Engineers install PostgreSQL locally in place of SQL Server Express.
- ADR 0031's database path is superseded. Until the
  [migration plan](../plans/postgresql-migration.md) completes, the code still
  runs on SQL Server; the ADR index notes this.

## Validation

Implemented on 2026-12-15. The evidence is in the
[migration plan](../plans/postgresql-migration.md#implementation-notes-2026-12-15).

- Done:
  - The full .NET suite (392 tests, none skipped) passed against
    PostgreSQL 17.12, including the SQL integration tests.
  - The outbox test passed: eight parallel workers drain 200 messages with
    no double claim.
  - A test confirms that the schema scripts match the EF model.
  - A live API and worker passed a smoke test against a seeded database.
- Open:
  - CI green with the `postgres` service container.
  - A Render staging deploy that migrates through `preDeployCommand`.
  - The Phase 3 to 5 browser walkthroughs repeated on PostgreSQL.
  - The same build run against a second provider (for example Neon).
