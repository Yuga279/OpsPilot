# ADR 0015: Test strategy and failure injection

- Status: accepted
- Date: 2026-12-10
- Plans: [Phase 1.2](../plans/phase-1.2-platform-core.md),
  [Phase 6](../plans/phase-6-reliability-evaluation.md)

> **Note (2026-12-15):** [ADR 0032](./0032-postgresql-data-plane.md) moves the
> database to PostgreSQL. The strategy stands with the engine swapped: each
> integration test creates and drops its own PostgreSQL database on the server
> named by `OPSPILOT_TEST_DB_CONNECTION` (formerly `OPSPILOT_TEST_SQL_CONNECTION`),
> and CI runs them against a `postgres:17` service container. `rowversion` and
> filtered indexes become `xmin` and partial indexes; the outbox claim uses
> `FOR UPDATE SKIP LOCKED`.

## Context

Local development is Windows-hosted without Docker, on SQL Server Express.
Concurrency tokens, filtered unique indexes, and outbox row locking behave
differently outside SQL Server, so integration tests need the real engine.
Phase 6 must show safe behaviour when dependencies fail.

## Options considered

- **In-memory or SQLite EF Core providers.** Fast, but they do not reproduce
  SQL Server locking, `rowversion`, or filtered indexes.
- **One shared, long-lived test database.** Test runs interfere with each
  other.
- **Containers for every test run.** Conflicts with the Docker-free local
  workflow.
- **A disposable database per test run (chosen),** with a SQL Server service
  container only in CI.

## Decision

- Integration tests use WebApplicationFactory and a disposable database per
  test run on the configured SQL Server; the fixture creates, migrates, and
  drops it.
- CI runs the same tests against a SQL Server service container. Local
  development stays Docker-free.
- End-to-end tests: a script starts the five apps on test ports with test
  environment files against a disposable database. One Playwright smoke test
  covers the demo flow.
- Failure injection uses configuration-driven fault handlers on .NET outbound
  HTTP, the simulation executor, and the Python provider clients, enabled only
  in Development and test environments. Crash tests kill and restart
  processes; SQL outages use invalid connection settings.
- Tests that call real, rate-limited, or paid providers are opt-in and never
  required for CI.

## Consequences

- The local SQL login used by tests needs permission to create and drop
  databases.
- Fault hooks must fail startup if enabled outside Development and test.
- CI needs no external provider credentials.

## Validation

Implemented 2026-12-15 (Phase 6). Evidence from local runs on the
development machine:

- Failure injection: `scripts/Test-FailureInjection.ps1` passed 146 tests
  (.NET `Category=FailureInjection` 92 with SQL Server Express, Agent Runtime
  23, RAG 31). Each row of the Phase 6 table maps to named tests in
  [failure-injection.md](../operations/failure-injection.md). Fault handlers
  refuse to start outside Development and Test
  (`Reliability/FaultInjectionTests`, Python observability tests).
- End-to-end: `scripts/Start-E2EStack.ps1` started the five apps on test ports
  against a disposable database, and the Playwright smoke test
  (`frontend/opspilot-web/e2e/demo-flow.spec.ts`) passed in 15 s with the test
  model.
- CI: the `e2e` and `failure-injection` jobs passed on GitHub Actions on
  2026-12-16 (PR #6, run 49721031671) on Ubuntu with a SQL Server service
  container, so the scripts also work on Linux.
- Not yet verified: the crash and restart tests run in-process; no test kills
  a real OS process or stops SQL Server mid-transaction.
