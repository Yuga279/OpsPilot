-- 006: alert integrations, alert groups and alerts (ADR 0035). PostgreSQL; see 001 for conventions.

CREATE SCHEMA IF NOT EXISTS alerting;

CREATE TABLE IF NOT EXISTS alerting.alert_integrations (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    name varchar(100) NOT NULL,
    -- 0 Alertmanager, 1 Generic
    format integer NOT NULL,
    -- Finds the row for a presented key; the key itself is never stored.
    key_prefix varchar(16) NOT NULL,
    -- SHA-256 of the full key.
    key_hash bytea NOT NULL,
    -- 0 Critical, 1 High, 2 Medium, 3 Low
    default_severity integer NOT NULL,
    -- 0 Production, 1 Staging, 2 Development
    default_environment integer NOT NULL,
    service_label varchar(100) NOT NULL,
    active boolean NOT NULL DEFAULT true,
    created_by_user_id uuid NOT NULL,
    created_at_utc timestamptz NOT NULL,
    last_used_at_utc timestamptz NULL,
    revoked_at_utc timestamptz NULL,
    CONSTRAINT pk_alert_integrations PRIMARY KEY (id),
    CONSTRAINT fk_alert_integrations_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT fk_alert_integrations_users_tenant FOREIGN KEY (tenant_id, created_by_user_id) REFERENCES tenancy.users (tenant_id, id),
    CONSTRAINT ck_alert_integrations_key_hash_length CHECK (octet_length(key_hash) = 32),
    CONSTRAINT ux_alert_integrations_key_prefix UNIQUE (key_prefix),
    CONSTRAINT ux_alert_integrations_tenant_id UNIQUE (tenant_id, id)
);

-- Names are unique per tenant regardless of case.
CREATE UNIQUE INDEX IF NOT EXISTS ux_alert_integrations_tenant_name
    ON alerting.alert_integrations (tenant_id, lower(name));

CREATE TABLE IF NOT EXISTS alerting.alert_groups (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    integration_id uuid NOT NULL,
    -- Lowercase hex SHA-256 of the sender's full group key.
    group_key_hash character(64) NOT NULL,
    group_key varchar(1000) NOT NULL,
    group_labels_json text NOT NULL,
    current_incident_id uuid NULL,
    created_at_utc timestamptz NOT NULL,
    updated_at_utc timestamptz NOT NULL,
    CONSTRAINT pk_alert_groups PRIMARY KEY (id),
    CONSTRAINT fk_alert_groups_integrations_tenant FOREIGN KEY (tenant_id, integration_id) REFERENCES alerting.alert_integrations (tenant_id, id),
    CONSTRAINT fk_alert_groups_incidents_tenant FOREIGN KEY (tenant_id, current_incident_id) REFERENCES incidents.incidents (tenant_id, id),
    -- One row per group: concurrent notifications for a group lock this row (ADR 0035 decision 4).
    CONSTRAINT ux_alert_groups_integration_key UNIQUE (integration_id, group_key_hash),
    CONSTRAINT ux_alert_groups_tenant_id UNIQUE (tenant_id, id)
);

CREATE TABLE IF NOT EXISTS alerting.alerts (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    group_id uuid NOT NULL,
    incident_id uuid NOT NULL,
    fingerprint varchar(64) NOT NULL,
    -- 0 Firing, 1 Resolved
    status integer NOT NULL,
    alert_name varchar(200) NOT NULL,
    labels_json text NOT NULL,
    annotations_json text NOT NULL,
    generator_url varchar(2000) NULL,
    starts_at_utc timestamptz NOT NULL,
    ends_at_utc timestamptz NULL,
    first_seen_at_utc timestamptz NOT NULL,
    last_seen_at_utc timestamptz NOT NULL,
    CONSTRAINT pk_alerts PRIMARY KEY (id),
    CONSTRAINT fk_alerts_groups_tenant FOREIGN KEY (tenant_id, group_id) REFERENCES alerting.alert_groups (tenant_id, id),
    CONSTRAINT fk_alerts_incidents_tenant FOREIGN KEY (tenant_id, incident_id) REFERENCES incidents.incidents (tenant_id, id),
    CONSTRAINT ck_alerts_labels_size CHECK (length(labels_json) <= 8192),
    CONSTRAINT ck_alerts_annotations_size CHECK (length(annotations_json) <= 16384),
    CONSTRAINT ux_alerts_incident_fingerprint UNIQUE (incident_id, fingerprint)
);

CREATE INDEX IF NOT EXISTS ix_alerts_tenant_incident
    ON alerting.alerts (tenant_id, incident_id);
CREATE INDEX IF NOT EXISTS ix_incidents_tenant_source_created
    ON incidents.incidents (tenant_id, source, created_at_utc);
