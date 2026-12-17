-- 001: tenancy, audit and the transactional outbox (ADR 0032).
-- PostgreSQL 16 or later. Identifiers are unquoted snake_case, matching EF Core's
-- snake_case naming convention. There is no row-version column: EF Core uses the
-- xmin system column for optimistic concurrency. Each script runs in one
-- transaction with its history row (OpsPilot.Migrations), and is also safe to re-run.

CREATE SCHEMA IF NOT EXISTS tenancy;
CREATE SCHEMA IF NOT EXISTS audit;
CREATE SCHEMA IF NOT EXISTS messaging;

CREATE TABLE IF NOT EXISTS tenancy.tenants (
    id uuid NOT NULL,
    name varchar(200) NOT NULL,
    active boolean NOT NULL DEFAULT true,
    CONSTRAINT pk_tenants PRIMARY KEY (id)
);

CREATE TABLE IF NOT EXISTS tenancy.users (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    display_name varchar(200) NOT NULL,
    -- Stored lowercase (ADR 0032 row 6), so the unique key is case-insensitive in effect.
    email varchar(320) NOT NULL,
    role integer NOT NULL,
    active boolean NOT NULL DEFAULT true,
    CONSTRAINT pk_users PRIMARY KEY (id),
    CONSTRAINT fk_users_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT ux_users_tenant_email UNIQUE (tenant_id, email),
    -- Target of tenant-scoped foreign keys: a child row must reference a parent of its own tenant.
    CONSTRAINT ux_users_tenant_id UNIQUE (tenant_id, id)
);

CREATE TABLE IF NOT EXISTS audit.audit_events (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    actor_type integer NOT NULL,
    actor_id varchar(200) NOT NULL,
    action varchar(200) NOT NULL,
    resource_type varchar(200) NOT NULL,
    resource_id varchar(200) NOT NULL,
    occurred_at_utc timestamptz NOT NULL,
    correlation_id varchar(200) NOT NULL,
    details_json text NOT NULL,
    CONSTRAINT pk_audit_events PRIMARY KEY (id)
);

CREATE TABLE IF NOT EXISTS messaging.outbox_messages (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    type varchar(200) NOT NULL,
    payload_json text NOT NULL,
    correlation_id varchar(200) NOT NULL,
    trace_parent varchar(200) NOT NULL,
    created_at_utc timestamptz NOT NULL,
    available_at_utc timestamptz NOT NULL,
    attempts integer NOT NULL DEFAULT 0,
    lock_owner varchar(200) NULL,
    lease_expires_at_utc timestamptz NULL,
    -- 0 Pending, 1 Processing, 2 Succeeded, 3 DeadLetter
    status integer NOT NULL DEFAULT 0,
    last_error varchar(2000) NULL,
    CONSTRAINT pk_outbox_messages PRIMARY KEY (id)
);

CREATE INDEX IF NOT EXISTS ix_outbox_messages_status_available_at_utc
    ON messaging.outbox_messages (status, available_at_utc);
