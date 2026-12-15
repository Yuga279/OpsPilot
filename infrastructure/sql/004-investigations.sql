-- 004: investigation tasks, events, evidence, hypotheses and simulation state
-- (Phase 4; ADR 0007, ADR 0023, ADR 0024). PostgreSQL; see 001 for conventions.

CREATE SCHEMA IF NOT EXISTS investigations;
CREATE SCHEMA IF NOT EXISTS simulation;

CREATE TABLE IF NOT EXISTS investigations.investigation_tasks (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    incident_id uuid NOT NULL,
    -- 0 Investigate
    kind integer NOT NULL DEFAULT 0,
    -- 0 Queued, 1 Dispatched, 2 Running, 3 Succeeded, 4 Failed, 5 Cancelled, 6 TimedOut (active = 0, 1, 2)
    status integer NOT NULL DEFAULT 0,
    current_step varchar(50) NULL,
    cancellation_requested boolean NOT NULL DEFAULT false,
    attempt integer NOT NULL DEFAULT 1,
    idempotency_key varchar(100) NOT NULL,
    created_by_user_id uuid NOT NULL,
    created_at_utc timestamptz NOT NULL,
    dispatched_at_utc timestamptz NULL,
    started_at_utc timestamptz NULL,
    completed_at_utc timestamptz NULL,
    deadline_at_utc timestamptz NOT NULL,
    last_event_at_utc timestamptz NULL,
    error_code varchar(100) NULL,
    error_message varchar(2000) NULL,
    triage_json text NULL,
    proposal_json text NULL,
    model_usage_json text NULL,
    proposal_rejected boolean NOT NULL DEFAULT false,
    CONSTRAINT pk_investigation_tasks PRIMARY KEY (id),
    CONSTRAINT fk_investigation_tasks_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT fk_investigation_tasks_incidents_tenant FOREIGN KEY (tenant_id, incident_id) REFERENCES incidents.incidents (tenant_id, id),
    CONSTRAINT ux_investigation_tasks_tenant_id UNIQUE (tenant_id, id),
    CONSTRAINT ck_investigation_tasks_status CHECK (status BETWEEN 0 AND 6),
    CONSTRAINT ck_investigation_tasks_attempt CHECK (attempt >= 1)
);

-- At most one active (Queued, Dispatched or Running) task per incident: the real guard behind the API check.
CREATE UNIQUE INDEX IF NOT EXISTS ux_investigation_tasks_active_per_incident
    ON investigations.investigation_tasks (tenant_id, incident_id)
    WHERE status IN (0, 1, 2);

CREATE UNIQUE INDEX IF NOT EXISTS ux_investigation_tasks_idempotency
    ON investigations.investigation_tasks (tenant_id, incident_id, idempotency_key);

CREATE INDEX IF NOT EXISTS ix_investigation_tasks_status_last_event
    ON investigations.investigation_tasks (status, last_event_at_utc);

CREATE TABLE IF NOT EXISTS investigations.investigation_events (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    task_id uuid NOT NULL,
    sequence integer NOT NULL,
    type varchar(50) NOT NULL,
    step varchar(50) NULL,
    payload_json text NOT NULL,
    occurred_at_utc timestamptz NOT NULL,
    CONSTRAINT pk_investigation_events PRIMARY KEY (id),
    CONSTRAINT fk_investigation_events_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT fk_investigation_events_tasks_tenant FOREIGN KEY (tenant_id, task_id) REFERENCES investigations.investigation_tasks (tenant_id, id)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_investigation_events_task_sequence
    ON investigations.investigation_events (task_id, sequence);

CREATE TABLE IF NOT EXISTS investigations.incident_evidence (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    incident_id uuid NOT NULL,
    task_id uuid NOT NULL,
    -- 0 Health, 1 Latency, 2 ErrorRate, 3 DbPool, 4 Deployments, 5 Logs, 6 KnowledgeReference,
    -- 7 PreActionBaseline, 8 PostActionCheck
    kind integer NOT NULL,
    service_key varchar(100) NULL,
    -- Normalized operation|service|window|query; makes repeated evidence requests idempotent.
    request_key varchar(450) NOT NULL,
    query varchar(200) NULL,
    summary varchar(1000) NOT NULL,
    result_json text NOT NULL,
    window_start_utc timestamptz NULL,
    window_end_utc timestamptz NULL,
    captured_at_utc timestamptz NOT NULL,
    CONSTRAINT pk_incident_evidence PRIMARY KEY (id),
    CONSTRAINT fk_incident_evidence_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT fk_incident_evidence_incidents_tenant FOREIGN KEY (tenant_id, incident_id) REFERENCES incidents.incidents (tenant_id, id),
    CONSTRAINT fk_incident_evidence_tasks_tenant FOREIGN KEY (tenant_id, task_id) REFERENCES investigations.investigation_tasks (tenant_id, id),
    CONSTRAINT ck_incident_evidence_kind CHECK (kind BETWEEN 0 AND 8)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_incident_evidence_task_request_key
    ON investigations.incident_evidence (task_id, request_key);

CREATE INDEX IF NOT EXISTS ix_incident_evidence_tenant_incident
    ON investigations.incident_evidence (tenant_id, incident_id);

CREATE TABLE IF NOT EXISTS investigations.root_cause_hypotheses (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    incident_id uuid NOT NULL,
    task_id uuid NOT NULL,
    rank integer NOT NULL,
    title varchar(200) NOT NULL,
    statement varchar(4000) NOT NULL,
    confidence double precision NOT NULL,
    supporting_evidence_ids_json text NOT NULL,
    cited_chunk_ids_json text NOT NULL,
    -- 0 Supported, 1 Unverified
    status integer NOT NULL,
    created_at_utc timestamptz NOT NULL,
    CONSTRAINT pk_root_cause_hypotheses PRIMARY KEY (id),
    CONSTRAINT fk_root_cause_hypotheses_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT fk_root_cause_hypotheses_incidents_tenant FOREIGN KEY (tenant_id, incident_id) REFERENCES incidents.incidents (tenant_id, id),
    CONSTRAINT fk_root_cause_hypotheses_tasks_tenant FOREIGN KEY (tenant_id, task_id) REFERENCES investigations.investigation_tasks (tenant_id, id),
    CONSTRAINT ck_root_cause_hypotheses_status CHECK (status BETWEEN 0 AND 1),
    CONSTRAINT ck_root_cause_hypotheses_confidence CHECK (confidence >= 0 AND confidence <= 1)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_root_cause_hypotheses_task_rank
    ON investigations.root_cause_hypotheses (task_id, rank);

CREATE INDEX IF NOT EXISTS ix_root_cause_hypotheses_tenant_incident
    ON investigations.root_cause_hypotheses (tenant_id, incident_id);

CREATE TABLE IF NOT EXISTS simulation.service_states (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    service_key varchar(100) NOT NULL,
    deployed_version varchar(50) NOT NULL,
    previous_version varchar(50) NULL,
    replicas integer NOT NULL,
    -- 0 Healthy, 1 Degraded, 2 Unhealthy
    health integer NOT NULL,
    active_scenario varchar(100) NULL,
    scenario_started_at_utc timestamptz NULL,
    last_deployed_at_utc timestamptz NOT NULL,
    updated_at_utc timestamptz NOT NULL,
    CONSTRAINT pk_service_states PRIMARY KEY (id),
    CONSTRAINT fk_service_states_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT ck_service_states_health CHECK (health BETWEEN 0 AND 2),
    CONSTRAINT ck_service_states_replicas CHECK (replicas >= 0)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_service_states_tenant_service_key
    ON simulation.service_states (tenant_id, service_key);
