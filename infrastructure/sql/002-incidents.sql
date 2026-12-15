-- 002: services and incidents (Phase 3). PostgreSQL; see 001 for conventions.

CREATE SCHEMA IF NOT EXISTS incidents;

CREATE TABLE IF NOT EXISTS incidents.services (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    -- Stored lowercase (ADR 0032 row 6), so the unique key is case-insensitive in effect.
    key varchar(100) NOT NULL,
    name varchar(200) NOT NULL,
    description varchar(10000) NULL,
    CONSTRAINT pk_services PRIMARY KEY (id),
    CONSTRAINT fk_services_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT ux_services_tenant_key UNIQUE (tenant_id, key),
    CONSTRAINT ux_services_tenant_id UNIQUE (tenant_id, id)
);

CREATE TABLE IF NOT EXISTS incidents.tenant_incident_counters (
    tenant_id uuid NOT NULL,
    next_incident_number integer NOT NULL DEFAULT 1,
    CONSTRAINT pk_tenant_incident_counters PRIMARY KEY (tenant_id),
    CONSTRAINT fk_tenant_incident_counters_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id)
);

CREATE TABLE IF NOT EXISTS incidents.incidents (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    number varchar(10) NOT NULL,
    title varchar(200) NOT NULL,
    description varchar(10000) NULL,
    severity integer NOT NULL,
    environment integer NOT NULL,
    source integer NOT NULL,
    status integer NOT NULL,
    service_id uuid NULL,
    assignee_id uuid NULL,
    resolution_note varchar(10000) NULL,
    manual_resolution boolean NOT NULL DEFAULT false,
    resolved_at_utc timestamptz NULL,
    created_at_utc timestamptz NOT NULL,
    updated_at_utc timestamptz NOT NULL,
    CONSTRAINT pk_incidents PRIMARY KEY (id),
    CONSTRAINT fk_incidents_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT fk_incidents_services_tenant FOREIGN KEY (tenant_id, service_id) REFERENCES incidents.services (tenant_id, id),
    CONSTRAINT fk_incidents_assignees_tenant FOREIGN KEY (tenant_id, assignee_id) REFERENCES tenancy.users (tenant_id, id),
    CONSTRAINT ux_incidents_tenant_number UNIQUE (tenant_id, number),
    CONSTRAINT ux_incidents_tenant_id UNIQUE (tenant_id, id)
);

CREATE TABLE IF NOT EXISTS incidents.incident_events (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    incident_id uuid NOT NULL,
    type integer NOT NULL,
    actor_id varchar(200) NOT NULL,
    occurred_at_utc timestamptz NOT NULL,
    field_name varchar(100) NULL,
    from_value varchar(10000) NULL,
    to_value varchar(10000) NULL,
    CONSTRAINT pk_incident_events PRIMARY KEY (id),
    CONSTRAINT fk_incident_events_incidents_tenant FOREIGN KEY (tenant_id, incident_id) REFERENCES incidents.incidents (tenant_id, id)
);

CREATE INDEX IF NOT EXISTS ix_incidents_tenant_status_created
    ON incidents.incidents (tenant_id, status, created_at_utc);
CREATE INDEX IF NOT EXISTS ix_incidents_tenant_assignee
    ON incidents.incidents (tenant_id, assignee_id);
CREATE INDEX IF NOT EXISTS ix_incidents_tenant_service
    ON incidents.incidents (tenant_id, service_id);
CREATE INDEX IF NOT EXISTS ix_incident_events_tenant_incident_occurred
    ON incidents.incident_events (tenant_id, incident_id, occurred_at_utc);
