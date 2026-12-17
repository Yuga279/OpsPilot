# PostgreSQL providers

OpsPilot runs on any PostgreSQL 16 or later ([ADR 0032](../adr/0032-postgresql-data-plane.md)).
The API, the worker and the migration runner read one setting,
`ConnectionStrings__Default`. Moving to another host means changing that
setting. No code changes.

The setting takes either form:

- An Npgsql connection string:
  `Host=...;Port=5432;Database=...;Username=...;Password=...;SSL Mode=Require`.
- A `postgresql://` URL, as Render, Neon and Supabase hand out:
  `postgresql://user:password@host:5432/db?sslmode=require`. The services
  convert it at startup. They accept the URL parameters `sslmode`,
  `channel_binding`, `application_name` and `connect_timeout`, and refuse any
  other parameter. For other settings, use the Npgsql form.

## Rules for every host

- **Use a direct or session-mode connection.** The migration runner holds a
  session-level advisory lock, and Npgsql pools connections itself.
  Transaction-mode poolers (Neon's `-pooler` endpoint, Supabase port 6543)
  break both. If only a transaction pooler is reachable, run the migrations
  over a direct connection.
- **Use TLS for any connection that leaves a private network.**
  `SSL Mode=Require` encrypts the connection. `SSL Mode=VerifyFull` also
  checks the server certificate and needs the host's CA certificate
  (`Root Certificate=<path>`).
- **Keep the major version in step.** Local development and CI use
  PostgreSQL 17. A host on 16 works, because the schema uses only core
  features.
- **Migrations:**
  - On Render, the API's `preDeployCommand` runs `OpsPilot.Migrations`
    before each deploy. This works for any host Render can reach.
  - The release workflow's migration step is optional. It runs only when the
    target GitHub environment has a `DATABASE_CONNECTION_STRING` secret, and
    then GitHub's runners must be able to reach the database.
- **The schema check:** set `Database__RequiredSchemaVersion` to the last
  script name (currently `005-remediation.sql`). The API and worker then
  refuse to start against an older schema.

## Render (default)

| | |
|---|---|
| Provisioning | `render.yaml` declares `opspilot-db` (PostgreSQL 17, plan `0.1c-256mb`, the smallest paid instance) and wires `ConnectionStrings__Default` for the API and worker with `fromDatabase` (`connectionString`, the internal URL). |
| Connection string | Internal URL: `postgresql://opspilot:<password>@dpg-<id>-a/opspilot`. You never paste it; the Blueprint wires it. |
| TLS | Not needed on the private network. The external URL (`dpg-<id>-a.<region>-postgres.render.com`) requires TLS. |
| Pooling | None needed; connect directly. |
| Network | `ipAllowList: []` blocks every external connection. The database must be in the same region as the services; the Blueprint uses the default region for both. To connect from your machine for support work, add your IP to the allow list for a while, and use the external URL with `sslmode=require`. |
| Migrations | The API's `preDeployCommand`. |
| Backups | Paid instances include point-in-time recovery. The free instance expires after 30 days and has no backups, so use it only for short demos. |

## Neon

| | |
|---|---|
| Connection string | `postgresql://<user>:<password>@ep-<name>.<region>.aws.neon.tech/neondb?sslmode=require&channel_binding=require`. Use the **direct** endpoint, not the one with `-pooler` in its host name. |
| TLS | Required; the URL's `sslmode=require` sets it. |
| Pooling | Not needed. Npgsql pools connections. The `-pooler` endpoint is transaction mode, so avoid it (see the rules above). |
| Network | Reachable from anywhere by default. Neon's IP allow list (paid plans) can restrict it to Render's outbound addresses, which are listed on each Render service's *Connect* tab. |
| Migrations | Render `preDeployCommand`, or the release workflow with `DATABASE_CONNECTION_STRING`. |
| Notes | Free compute suspends after a few idle minutes. The first request afterwards waits briefly while it resumes, and readiness checks absorb that. |

On Render, delete the `databases:` entry and replace each `fromDatabase` block
with `sync: false`. Then paste the URL into `ConnectionStrings__Default` for
the API and the worker.

## Supabase

| | |
|---|---|
| Connection string | Session pooler: `postgresql://postgres.<project-ref>:<password>@aws-0-<region>.pooler.supabase.com:5432/postgres?sslmode=require`. The direct host `db.<project-ref>.supabase.co` is IPv6-only unless you buy the IPv4 add-on, and Render connects over IPv4. |
| TLS | `sslmode=require`. |
| Pooling | Use the session pooler (port 5432). Avoid the transaction pooler (port 6543). |
| Network | Supabase *Network restrictions* can limit access to Render's outbound addresses. |
| Migrations | Render `preDeployCommand`, or the release workflow. |
| Notes | Supabase adds its own schemas (`auth`, `storage`, ...). OpsPilot's schemas have different names, so they do not collide. |

## Azure Database for PostgreSQL (Flexible Server)

| | |
|---|---|
| Connection string | `Host=<server>.postgres.database.azure.com;Port=5432;Database=opspilot;Username=<admin>;Password=<password>;SSL Mode=Require` |
| TLS | Required by default (`require_secure_transport`). For `VerifyFull`, download Azure's root CA and set `Root Certificate`. |
| Pooling | Connect directly. The built-in PgBouncer runs on port 6432 in transaction mode, so avoid it. |
| Network | Public access with firewall rules: add Render's outbound IP addresses. Add GitHub's runners only if the release workflow migrates. |
| Migrations | Render `preDeployCommand` (preferred: no GitHub firewall rule needed). |
| Notes | Create the `opspilot` database first (`CREATE DATABASE opspilot;`). Backups and point-in-time restore are built in. |

## AWS RDS for PostgreSQL

| | |
|---|---|
| Connection string | `Host=<instance>.<id>.<region>.rds.amazonaws.com;Port=5432;Database=opspilot;Username=<master user>;Password=<password>;SSL Mode=Require` |
| TLS | RDS forces TLS when `rds.force_ssl` is on (the default from PostgreSQL 15). For `VerifyFull`, use the RDS CA bundle as `Root Certificate`. |
| Pooling | Connect directly. RDS Proxy pins sessions that hold advisory locks, so if you use it, run migrations over a direct connection. |
| Network | *Publicly accessible* on, and a security group that allows inbound 5432 from Render's outbound IP addresses only. |
| Migrations | Render `preDeployCommand`. |
| Notes | Create the `opspilot` database first. Automated backups give point-in-time recovery. |

## Checking a new host

1. Run the migrations once by hand:
   `dotnet run --project backend/OpsPilot.Migrations -- --connection "<connection string>"`.
   Then add `--verify`, which must report every script as applied.
2. Deploy the API and worker with the new `ConnectionStrings__Default`.
3. `GET /health/ready` on the API and on the worker reports `Healthy`. The
   `database` check opens a connection; the startup schema check has already
   passed by then.
