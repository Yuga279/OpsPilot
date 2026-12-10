# ADR 0015: Test strategy and failure injection

- Status: accepted
- Date: 2026-12-10
- Plans: [Phase 1.2](../plans/phase-1.2-platform-core.md),
  [Phase 6](../plans/phase-6-reliability-evaluation.md)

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

Not yet implemented. Verified by the Phase 1.2 integration-test project and
the Phase 6 failure-injection suite.
