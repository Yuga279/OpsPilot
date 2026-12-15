# ADR 0010: The API owns database schema migrations

- Status: accepted
- Date: 2026-12-10

> **Note (2026-12-15):** [ADR 0032](./0032-postgresql-data-plane.md) moves the
> database to PostgreSQL. This decision stands: `OpsPilot.Migrations` still
> applies the schema, the worker never does, and on Render the API's
> `preDeployCommand` runs it. Read "SQL Server" below as "the database"; local
> development uses PostgreSQL, not SQL Server Express.

## Context

The .NET API owns business data and the worker consumes the same SQL Server
database for outbox dispatch. Running schema upgrades from a worker can make
background startup unexpectedly destructive or race application deployment.

## Decision

Schema migrations are created and applied by the .NET API's release/developer
migration tooling. The worker never changes schema. Local initialization
accepts an explicit server and database rather than embedding those choices in
the script.

## Consequences

- Production deploys run a reviewed migration artifact before API rollout.
- Worker startup requires a compatible schema and fails visibly otherwise.
- SQL Server Express is a local development choice, not a production decision.
