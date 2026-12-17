# PostgreSQL migration

## Goal

Replace SQL Server with PostgreSQL across local development, CI, staging and
production, with no change in behaviour except the text-comparison rules
recorded in [ADR 0032](../adr/0032-postgresql-data-plane.md). The database then
runs on Render's private network next to the API and worker by default, and
can move to any other PostgreSQL host by configuration alone (ADR 0032 row 2).

## Entry criteria

- [ADR 0032](../adr/0032-postgresql-data-plane.md) is accepted, with rows 2
  (hosting), 4 (naming), 5 (concurrency) and 6 (text comparison) confirmed by
  the owner. Done on 2026-12-15.
- The Phase 4 and Phase 5 browser walkthroughs have been run on SQL Server,
  so their results are a baseline to compare against.
- `main` is green in CI.
- No staging or production database exists yet. If one is created before
  this plan starts, add a data-copy step to this plan first.

## Decisions

All decisions are in [ADR 0032](../adr/0032-postgresql-data-plane.md),
including its provider-neutrality rules. Change one only through a new ADR
that supersedes it, and update this plan in the same change.

| Decision | Choice |
|---|---|
| Hosting | Provider-neutral; Render managed PostgreSQL by default |
| Naming | snake_case through `EFCore.NamingConventions` |
| Concurrency | PostgreSQL's built-in `xmin` as a `uint` row version |
| Text comparison | Case-sensitive; emails and service keys lowercased on write; incident search with `ILIKE` |

## Work items

Work on one branch and merge once, when the acceptance gate passes. `main`
stays on SQL Server until then.

### 1. Schema scripts (`infrastructure/sql/`)

- Replace the six T-SQL scripts with PostgreSQL scripts renumbered from `001`,
  keeping the same tables, schemas, keys, checks and indexes:

  | SQL Server | PostgreSQL |
  |---|---|
  | `uniqueidentifier` | `uuid` |
  | `nvarchar(n)`, `nvarchar(max)` | `varchar(n)`, `text` |
  | `datetimeoffset` | `timestamptz` |
  | `bit` | `boolean` |
  | `int IDENTITY` | `int GENERATED ALWAYS AS IDENTITY` |
  | `rowversion` column | none: the `xmin` system column (ADR 0032 row 5) |
  | `IF NOT EXISTS (SELECT ... FROM sys....)` guards | `CREATE ... IF NOT EXISTS`, or a `DO` block for constraints |
  | Filtered index `WHERE Status <> 5` | Partial index, same predicate |

- Remove the `rowversion` columns from all 11 tables.
- Lowercase unique keys for `tenancy.users (tenant_id, email)` and
  `incidents.services (tenant_id, key)` stay plain unique constraints, because
  values are normalised on write (ADR 0032 row 6).
- Port the seed data in `Seed-DevelopmentData.ps1` to PostgreSQL syntax.

### 2. Migration runner (`backend/OpsPilot.Migrations`)

- Switch to `Npgsql`. Keep checksum validation, ordering and `--verify`.
- Move the history table to `public.opspilot_schema_migrations`.
- Run each script and its history row in one transaction.
- Keep `Database:RequiredSchemaVersion` and point its default at the new last
  script name (update `release.yml`'s `required_schema_version` default too).

### 3. EF Core model (`backend/OpsPilot.Infrastructure`)

- Replace `Microsoft.EntityFrameworkCore.SqlServer` with
  `Npgsql.EntityFrameworkCore.PostgreSQL` 10.x and add
  `EFCore.NamingConventions` (snake_case) in `Directory.Packages.props`.
- `UseSqlServer` becomes `UseNpgsql(...).UseSnakeCaseNamingConvention()` in the
  API, the worker and every test that builds the model for a real database.
- Map a `uint` row version to `xmin` with `IsRowVersion()` on the 11 entities
  that had `rowversion`. Change the `RowVersion` property type from `byte[]` to
  `uint`, and update `IncidentsController`'s `ETag` helpers to format and parse
  the number. The header stays an opaque quoted string.
- Remove the `HasColumnType("nvarchar(max)")` calls on the 16 JSON columns
  (`text` is the default for `string`).
- Rewrite the two `HasFilter` predicates without square brackets.

### 4. Hand-written SQL and error handling

- `backend/OpsPilot.Worker/SqlOutboxStore.cs`: rename to
  `PostgresOutboxStore`. Claim with `FOR UPDATE SKIP LOCKED ... RETURNING`,
  use `now()` and `make_interval(...)` for leases and retry delays, and keep
  every lease-ownership check in the complete, retry, release and dead-letter
  statements.
- `SchemaVersionVerifier`, `SqlServerConnectivity` and `SqlServerHealthCheck`:
  use `NpgsqlConnection`, renamed to database-neutral names.
- Replace both `SqlException { Number: 2601 or 2627 }` checks with one shared
  `IsUniqueViolation(Exception)` helper that checks `PostgresException.SqlState
  == "23505"`.

### 5. Text comparison (ADR 0032 row 6)

- Normalise user emails and service keys to lowercase where they are created
  or updated, including the seed script.
- Incident search: `EF.Functions.ILike(x.Title, pattern)`, with the user's
  `%` and `_` escaped.
- Check every other `Contains`, `StartsWith` or equality on user-entered text
  and record what was decided for each.

### 6. Local development and scripts

- `scripts/Initialize-LocalDatabase.ps1`: create the database with `psql` on a
  native Windows PostgreSQL install, then run the migration runner.
- `scripts/Seed-DevelopmentData.ps1`: port to `psql`.
- Update every `.env.example` and `appsettings*.json` connection string to the
  Npgsql format (`Host=...;Database=...;Username=...;Password=...`).
- Document the local install (version, service, default port 5432) in the
  root `README.md`, replacing the SQL Server Express instructions.

### 7. CI, containers and Render

- `ci.yml`: replace the `outbox-integration` job's SQL Server service
  container with `postgres`, and point `OPSPILOT_TEST_SQL_CONNECTION` at it.
  Rename the variable to `OPSPILOT_TEST_DB_CONNECTION`.
- `render.yaml`: add a `databases:` entry for PostgreSQL and wire
  `ConnectionStrings__Default` for the API and worker with `fromDatabase`, so
  no connection string is pasted by hand.
- `release.yml`: keep the migration step, but optional. It runs when the
  target environment has a `DATABASE_CONNECTION_STRING` secret (hosts that migrate
  from the release), and otherwise skips with a notice, because Render's
  `preDeployCommand` migrates. Make the step fail on a migration error
  (`set -o pipefail` before the `tee` pipes).
- Check that the Dockerfiles still build: the migration runner's `sql/`
  content and the Npgsql packages must be published.

### 8. Documentation

- Write `docs/operations/postgresql-providers.md`: for Render (default), Neon,
  Supabase, Azure Database for PostgreSQL and AWS RDS, give a connection-string
  example, the TLS setting, any pooler options, the firewall or network step,
  and where migrations run.

- Accept ADR 0032, add its validation evidence, and mark ADR 0031's database
  path as superseded in the ADR index.
- Update `docs/plans/production-deployment.md` (database path, the open
  "confirm the managed SQL Server service" item) and the ADR index wording on
  the SQL Server outbox.
- Update the other documents that assume SQL Server: `README.md`,
  [ADR 0010](../adr/0010-api-owns-schema-migrations.md) and
  [ADR 0015](../adr/0015-test-strategy-and-failure-injection.md) (by a
  superseding note, not an edit of the accepted text).

## Tests

- **Port** the SQL integration tests (`SqlOutboxStoreTests`,
  `KnowledgeSqlSchemaTests`, `InvestigationSqlSchemaTests`,
  `RemediationSqlSchemaTests`, `SchemaVersionAndMigrationsTests`) to
  PostgreSQL. Each creates and drops its own database, as today.
- **Schema matches the model:** migrations apply twice without error, and
  every table, column, type and nullability matches the EF model (via
  `information_schema`).
- **Outbox:** several parallel claimers never claim the same message; leases
  expire and are re-claimed; only the lease owner can complete, retry or
  dead-letter; attempts and backoff are unchanged.
- **Concurrency:** a stale `If-Match` on an incident returns 412; concurrent
  task transitions, approval decisions and plan updates still raise
  `DbUpdateConcurrencyException`.
- **Uniqueness:** each unique and partial-unique index rejects duplicates, and
  the API maps the violation to the same response as before (for example,
  409 for a duplicate document).
- **Text:** emails and service keys differing only in case collide; incident
  search is case-insensitive; idempotency keys differing only in case do not
  collide.
- **Time:** a non-UTC `DateTimeOffset` write fails in a test, proving the
  guard.
- The existing in-memory unit tests (11 files) run unchanged.
- The full .NET suite, the Python suites and the frontend suite pass; nothing
  outside .NET should change.

## Acceptance gate

Run the Phase 3, 4 and 5 browser walkthroughs on PostgreSQL locally and on
staging and compare with the SQL Server baseline. Create, assign and update
incidents (a stale update is rejected); upload and index a runbook; investigate
the seeded Payment API incident through to a cited hypothesis; approve and run
the simulated rollback, and see recovery verified and the report generated.

- [x] ADR 0032 accepted with rows 2, 4, 5 and 6 confirmed (2026-12-15).
- [x] Schema scripts and migration runner ported; migrations apply twice and
      `--verify` passes.
- [x] EF model, concurrency tokens, filters and JSON columns ported.
- [x] Outbox store, schema check, health check and duplicate-key handling
      ported.
- [x] Text-comparison changes made and tested.
- [x] Local scripts and connection strings updated; a fresh machine reaches a
      seeded database with the documented steps. (Checked on PostgreSQL 17.12:
      empty server, then `Initialize-LocalDatabase.ps1` and
      `Seed-DevelopmentData.ps1`, each run twice.)
- [x] CI green with the `postgres` service container. All nine jobs passed on
      PR #5 at `6769ee1b` (2026-12-17, run 50054732003); `outbox-integration`,
      `failure-injection` and `e2e` ran against a `postgres:17` service
      container.
- [ ] Render Blueprint provisions the database and wires the API and worker;
      staging deploys and migrates through `preDeployCommand`.
- [ ] Browser walkthroughs match the SQL Server baseline. **Local half done
      2026-12-17; staging still to do.** On the E2E stack (test model, fresh
      PostgreSQL 17 database), a scripted Chromium walkthrough with a
      screenshot per step passed every gate step: create an incident, assign it
      (through the API: there is no assign control in the UI), move it to
      Triaging, a stale update from a second tab rejected with the reload
      banner; upload the payment runbook (Indexed, 10 chunks) and find it in
      search; investigate the seeded incident to hypothesis #1 citing two
      runbook passages; approve the rollback, recovery `Recovered`, incident
      Resolved and the report generated with facts. It found one defect, not
      specific to PostgreSQL: the CORS policy did not expose `ETag`, so every
      status change from the incident page failed with 428. Fixed in
      `Program.cs` with `CorsTests`.
- [ ] Provider neutrality shown: the same build connects to a second provider
      (for example a Neon free database) with only a connection-string change;
      migrations apply and the API and worker report ready.
- [x] The provider guide is written
      ([postgresql-providers.md](../operations/postgresql-providers.md)).
- [x] No SQL Server package, `SqlClient` reference, T-SQL script or `sqlcmd`
      call remains (`grep` evidence below).

## Implementation notes (2026-12-15)

Choices made while porting, within ADR 0032:

- **Five scripts, final shape.** No database existed, so the six T-SQL
  scripts became five PostgreSQL scripts (`001-platform-core` to
  `005-remediation`). The tenant-scoped foreign keys of the old `005` are
  declared inline. `Database:RequiredSchemaVersion` is now
  `005-remediation.sql` (in `render.yaml` and `release.yml`).
- **Search uses `lower()`, not `ILIKE`.** Incident search compares
  `lower(title)` and `lower(number)` with `Contains`, which Npgsql translates
  to `strpos()`. The result is the case-insensitive search ADR 0032 row 6
  asks for. `%` and `_` match literally with no escaping, and the in-memory
  test provider runs the same query.
- **Connection URLs.** `fromDatabase` on Render supplies a `postgresql://`
  URL, and Neon and Supabase hand out the same form. `PostgresConnectionString`
  converts it to Npgsql's keyword form at startup (API, worker and migration
  runner). Unknown URL parameters are refused, not dropped.
- **Migration lock.** The runner takes a PostgreSQL advisory lock, so two
  deploys that migrate at once run one after the other.
- **Release secret.** The optional release migration step reads
  `DATABASE_CONNECTION_STRING`. It skips with a notice when the secret is
  absent, and `set -euo pipefail` makes a failed migration fail the job.
- **Found while porting:**
  - A new test checks every EF table and column against
    `information_schema`. It caught `audit_events.actor_id` and
    `outbox_messages.lock_owner`, which were 200 characters in the scripts but
    unbounded in the model (a gap already present on SQL Server). The model
    now sets the length.
  - On a real PostgreSQL database, the dashboard's 30-day trend sent the
    caller's local midnight with its UTC offset, which Npgsql rejects. Any
    browser outside UTC would have had a broken dashboard. The value is now
    converted to UTC, and the event time the Agent Runtime sends is
    normalized the same way.
- **Kept as before:** creating a user whose email duplicates an existing one
  (in any case) still ends in an unhandled unique violation (500), as on
  SQL Server. Service keys are written only by the seed script, which uses
  lowercase.

### Evidence

- .NET: 392 tests passed with `OPSPILOT_TEST_DB_CONNECTION` set (none
  skipped), on PostgreSQL 17.12. These include the ported outbox, schema and
  migration tests and these new ones:
  - eight parallel workers drain 200 outbox messages with no double claim;
  - a failing script leaves no partial schema and no history row;
  - the scripts match the EF model;
  - incident search, ETag and concurrency, case rules, the UTC guard and the
    non-UTC dashboard;
  - connection-URL parsing.
- Live check: this branch's API (given a `postgresql://` URL) and worker
  (given a keyword string) reported `/health/ready` Healthy against the
  seeded database. Through the API: dev sign-in, a case-insensitive search,
  incident create (ETag `"2990"`), an update with the current ETag (200, new
  ETag), and the old ETag rejected with 412. The worker claimed and retried an
  outbox message.
- `git grep` for `Microsoft.Data.SqlClient`, `EntityFrameworkCore.SqlServer`,
  `UseSqlServer`, `SqlConnection`, `SqlException`, `SqlDbType`, `sqlcmd`,
  `nvarchar`, `uniqueidentifier`, `datetimeoffset`, `rowversion`,
  `SYSUTCDATETIME`, `UPDLOCK`, `READPAST`, `SQLEXPRESS`,
  `OPSPILOT_TEST_SQL_CONNECTION`, `mssql` and `SQL_CONNECTION_STRING` over
  `backend`, `infrastructure`, `scripts`, `.github`, `render.yaml` and
  `README.md` finds nothing.

## Exit artifacts

- PostgreSQL schema scripts and the updated migration runner.
- Ported EF model, outbox store and SQL integration tests.
- Updated local scripts, CI workflow and Render Blueprint.
- ADR 0032 accepted, with validation evidence; ADR 0031's database path marked
  superseded.

## Out of scope

- Moving the Agent Runtime's SQLite checkpointer to PostgreSQL. ADR 0032 makes
  it possible; it needs its own decision.
- `jsonb` columns, full-text search, or other PostgreSQL-only features.
- Copying data from an existing SQL Server database (none exists).
- Read replicas, connection pooling services and performance tuning beyond
  matching today's behaviour.
