-- 005: remediation plans, approvals, simulated actions, recovery verification and incident
-- reports (Phase 5; ADR 0025, ADR 0026, ADR 0027, ADR 0028). PostgreSQL; see 001 for conventions.

CREATE SCHEMA IF NOT EXISTS remediation;

CREATE TABLE IF NOT EXISTS remediation.remediation_plans (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    incident_id uuid NOT NULL,
    source_task_id uuid NOT NULL,
    version integer NOT NULL,
    action_type varchar(50) NOT NULL,
    target_service varchar(100) NOT NULL,
    -- 0 Production, 1 Staging, 2 Development
    environment integer NOT NULL,
    parameters_json varchar(2000) NOT NULL,
    proposed_parameters_json varchar(2000) NOT NULL,
    -- 0 R0 ... 4 R4
    risk_level integer NOT NULL,
    requires_approval boolean NOT NULL,
    action_hash character(64) NOT NULL,
    rationale varchar(2000) NOT NULL,
    hypothesis_rank integer NULL,
    justification varchar(2000) NULL,
    -- 0 Proposed, 1 Requested, 2 Approved, 3 Rejected, 4 Expired, 5 Superseded, 6 Executing, 7 Executed, 8 Failed
    status integer NOT NULL,
    requested_by_user_id uuid NOT NULL,
    idempotency_key varchar(100) NOT NULL,
    created_at_utc timestamptz NOT NULL,
    updated_at_utc timestamptz NOT NULL,
    CONSTRAINT pk_remediation_plans PRIMARY KEY (id),
    CONSTRAINT fk_remediation_plans_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT fk_remediation_plans_incidents_tenant FOREIGN KEY (tenant_id, incident_id) REFERENCES incidents.incidents (tenant_id, id),
    CONSTRAINT fk_remediation_plans_tasks_tenant FOREIGN KEY (tenant_id, source_task_id) REFERENCES investigations.investigation_tasks (tenant_id, id),
    CONSTRAINT ux_remediation_plans_tenant_id UNIQUE (tenant_id, id),
    CONSTRAINT ck_remediation_plans_status CHECK (status BETWEEN 0 AND 8),
    CONSTRAINT ck_remediation_plans_risk_level CHECK (risk_level BETWEEN 0 AND 4),
    CONSTRAINT ck_remediation_plans_environment CHECK (environment BETWEEN 0 AND 2),
    CONSTRAINT ck_remediation_plans_version CHECK (version >= 1)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_remediation_plans_incident_version
    ON remediation.remediation_plans (tenant_id, incident_id, version);

CREATE UNIQUE INDEX IF NOT EXISTS ux_remediation_plans_idempotency
    ON remediation.remediation_plans (tenant_id, incident_id, idempotency_key);

CREATE TABLE IF NOT EXISTS remediation.approvals (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    incident_id uuid NOT NULL,
    plan_id uuid NOT NULL,
    plan_version integer NOT NULL,
    action_hash character(64) NOT NULL,
    risk_level integer NOT NULL,
    -- 0 Pending, 1 Approved, 2 Rejected, 3 Expired, 4 Invalidated
    status integer NOT NULL,
    requested_by_user_id uuid NOT NULL,
    decided_by_user_id uuid NULL,
    comment varchar(2000) NULL,
    requested_at_utc timestamptz NOT NULL,
    expires_at_utc timestamptz NOT NULL,
    decided_at_utc timestamptz NULL,
    decision_idempotency_key varchar(100) NULL,
    consumed_by_action_id uuid NULL,
    CONSTRAINT pk_approvals PRIMARY KEY (id),
    CONSTRAINT fk_approvals_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT fk_approvals_incidents_tenant FOREIGN KEY (tenant_id, incident_id) REFERENCES incidents.incidents (tenant_id, id),
    CONSTRAINT fk_approvals_plans_tenant FOREIGN KEY (tenant_id, plan_id) REFERENCES remediation.remediation_plans (tenant_id, id),
    CONSTRAINT ux_approvals_tenant_id UNIQUE (tenant_id, id),
    CONSTRAINT ck_approvals_status CHECK (status BETWEEN 0 AND 4),
    CONSTRAINT ck_approvals_risk_level CHECK (risk_level BETWEEN 0 AND 4),
    -- Separation of duties (ADR 0025): the requester never decides.
    CONSTRAINT ck_approvals_decider_is_not_requester CHECK (decided_by_user_id IS NULL OR decided_by_user_id <> requested_by_user_id)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_approvals_plan ON remediation.approvals (plan_id);
CREATE INDEX IF NOT EXISTS ix_approvals_status_expires ON remediation.approvals (status, expires_at_utc);
CREATE INDEX IF NOT EXISTS ix_approvals_tenant_incident ON remediation.approvals (tenant_id, incident_id);

CREATE TABLE IF NOT EXISTS remediation.agent_actions (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    incident_id uuid NOT NULL,
    plan_id uuid NOT NULL,
    approval_id uuid NOT NULL,
    idempotency_key varchar(100) NOT NULL,
    action_type varchar(50) NOT NULL,
    target_service varchar(100) NOT NULL,
    parameters_json varchar(2000) NOT NULL,
    -- 0 Pending, 1 Executing, 2 Succeeded, 3 Failed, 4 Unknown
    status integer NOT NULL,
    attempt integer NOT NULL,
    created_at_utc timestamptz NOT NULL,
    started_at_utc timestamptz NULL,
    completed_at_utc timestamptz NULL,
    result_json text NULL,
    error_code varchar(100) NULL,
    error_message varchar(2000) NULL,
    baseline_evidence_id uuid NULL,
    CONSTRAINT pk_agent_actions PRIMARY KEY (id),
    CONSTRAINT fk_agent_actions_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT fk_agent_actions_incidents_tenant FOREIGN KEY (tenant_id, incident_id) REFERENCES incidents.incidents (tenant_id, id),
    CONSTRAINT fk_agent_actions_plans_tenant FOREIGN KEY (tenant_id, plan_id) REFERENCES remediation.remediation_plans (tenant_id, id),
    CONSTRAINT fk_agent_actions_approvals_tenant FOREIGN KEY (tenant_id, approval_id) REFERENCES remediation.approvals (tenant_id, id),
    CONSTRAINT ux_agent_actions_tenant_id UNIQUE (tenant_id, id),
    CONSTRAINT ck_agent_actions_status CHECK (status BETWEEN 0 AND 4),
    CONSTRAINT ck_agent_actions_attempt CHECK (attempt >= 0)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_actions_tenant_key ON remediation.agent_actions (tenant_id, idempotency_key);
CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_actions_approval ON remediation.agent_actions (approval_id);
CREATE INDEX IF NOT EXISTS ix_agent_actions_tenant_incident ON remediation.agent_actions (tenant_id, incident_id);

CREATE TABLE IF NOT EXISTS remediation.recovery_verifications (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    incident_id uuid NOT NULL,
    action_id uuid NOT NULL,
    -- 0 Recovered, 1 PartiallyRecovered, 2 NotRecovered, 3 VerificationUnavailable
    outcome integer NOT NULL,
    reason varchar(1000) NOT NULL,
    criteria_json text NOT NULL,
    evidence_ids_json varchar(1000) NOT NULL,
    verified_at_utc timestamptz NOT NULL,
    CONSTRAINT pk_recovery_verifications PRIMARY KEY (id),
    CONSTRAINT fk_recovery_verifications_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT fk_recovery_verifications_incidents_tenant FOREIGN KEY (tenant_id, incident_id) REFERENCES incidents.incidents (tenant_id, id),
    CONSTRAINT fk_recovery_verifications_actions_tenant FOREIGN KEY (tenant_id, action_id) REFERENCES remediation.agent_actions (tenant_id, id),
    CONSTRAINT ck_recovery_verifications_outcome CHECK (outcome BETWEEN 0 AND 3)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_recovery_verifications_action ON remediation.recovery_verifications (action_id);
CREATE INDEX IF NOT EXISTS ix_recovery_verifications_tenant_incident ON remediation.recovery_verifications (tenant_id, incident_id);

CREATE TABLE IF NOT EXISTS remediation.incident_reports (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    incident_id uuid NOT NULL,
    version integer NOT NULL,
    -- 0 Generating, 1 Ready, 2 Failed
    status integer NOT NULL,
    -- 0 Verification, 1 ManualResolution
    trigger integer NOT NULL,
    facts_json text NULL,
    narrative_json text NULL,
    markdown text NULL,
    provider varchar(100) NULL,
    model varchar(200) NULL,
    error_message varchar(2000) NULL,
    created_at_utc timestamptz NOT NULL,
    generated_at_utc timestamptz NULL,
    CONSTRAINT pk_incident_reports PRIMARY KEY (id),
    CONSTRAINT fk_incident_reports_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id),
    CONSTRAINT fk_incident_reports_incidents_tenant FOREIGN KEY (tenant_id, incident_id) REFERENCES incidents.incidents (tenant_id, id),
    CONSTRAINT ck_incident_reports_status CHECK (status BETWEEN 0 AND 2),
    CONSTRAINT ck_incident_reports_trigger CHECK (trigger BETWEEN 0 AND 1),
    CONSTRAINT ck_incident_reports_version CHECK (version >= 1)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_incident_reports_incident_version
    ON remediation.incident_reports (tenant_id, incident_id, version);

CREATE TABLE IF NOT EXISTS simulation.applied_actions (
    id uuid NOT NULL,
    tenant_id uuid NOT NULL,
    idempotency_key varchar(100) NOT NULL,
    action_type varchar(50) NOT NULL,
    service_key varchar(100) NOT NULL,
    outcome_json text NOT NULL,
    applied_at_utc timestamptz NOT NULL,
    CONSTRAINT pk_applied_actions PRIMARY KEY (id),
    CONSTRAINT fk_applied_actions_tenants FOREIGN KEY (tenant_id) REFERENCES tenancy.tenants (id)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_applied_actions_tenant_key ON simulation.applied_actions (tenant_id, idempotency_key);
