-- Phase 5: remediation plans, approvals, simulated actions, recovery verification and incident reports
-- (ADR 0025, ADR 0026, ADR 0027, ADR 0028). Idempotent; applied by OpsPilot.Migrations only (ADR 0010).

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'remediation')
    EXEC('CREATE SCHEMA remediation');

-- Evidence kinds 7 PreActionBaseline and 8 PostActionCheck (contract section 5).
IF EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = 'CK_IncidentEvidence_Kind'
      AND parent_object_id = OBJECT_ID('investigations.IncidentEvidence')
      AND definition NOT LIKE '%<=(8)%')
    ALTER TABLE investigations.IncidentEvidence DROP CONSTRAINT CK_IncidentEvidence_Kind;
IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints
    WHERE name = 'CK_IncidentEvidence_Kind'
      AND parent_object_id = OBJECT_ID('investigations.IncidentEvidence'))
    ALTER TABLE investigations.IncidentEvidence
        ADD CONSTRAINT CK_IncidentEvidence_Kind CHECK (Kind BETWEEN 0 AND 8);

IF OBJECT_ID('remediation.RemediationPlans', 'U') IS NULL
CREATE TABLE remediation.RemediationPlans (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_RemediationPlans PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    IncidentId uniqueidentifier NOT NULL,
    SourceTaskId uniqueidentifier NOT NULL,
    Version int NOT NULL,
    ActionType nvarchar(50) NOT NULL,
    TargetService nvarchar(100) NOT NULL,
    -- 0 Production, 1 Staging, 2 Development
    Environment int NOT NULL,
    ParametersJson nvarchar(2000) NOT NULL,
    ProposedParametersJson nvarchar(2000) NOT NULL,
    -- 0 R0 ... 4 R4
    RiskLevel int NOT NULL,
    RequiresApproval bit NOT NULL,
    ActionHash char(64) NOT NULL,
    Rationale nvarchar(2000) NOT NULL,
    HypothesisRank int NULL,
    Justification nvarchar(2000) NULL,
    -- 0 Proposed, 1 Requested, 2 Approved, 3 Rejected, 4 Expired, 5 Superseded, 6 Executing, 7 Executed, 8 Failed
    Status int NOT NULL,
    RequestedByUserId uniqueidentifier NOT NULL,
    IdempotencyKey nvarchar(100) NOT NULL,
    CreatedAtUtc datetimeoffset NOT NULL,
    UpdatedAtUtc datetimeoffset NOT NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT FK_RemediationPlans_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT FK_RemediationPlans_Incidents FOREIGN KEY (IncidentId) REFERENCES incidents.Incidents(Id),
    CONSTRAINT FK_RemediationPlans_Tasks FOREIGN KEY (SourceTaskId) REFERENCES investigations.InvestigationTasks(Id),
    CONSTRAINT CK_RemediationPlans_Status CHECK (Status BETWEEN 0 AND 8),
    CONSTRAINT CK_RemediationPlans_RiskLevel CHECK (RiskLevel BETWEEN 0 AND 4),
    CONSTRAINT CK_RemediationPlans_Environment CHECK (Environment BETWEEN 0 AND 2),
    CONSTRAINT CK_RemediationPlans_Version CHECK (Version >= 1)
);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_RemediationPlans_Incident_Version'
      AND object_id = OBJECT_ID('remediation.RemediationPlans'))
    CREATE UNIQUE INDEX UX_RemediationPlans_Incident_Version
        ON remediation.RemediationPlans(TenantId, IncidentId, Version);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_RemediationPlans_Idempotency'
      AND object_id = OBJECT_ID('remediation.RemediationPlans'))
    CREATE UNIQUE INDEX UX_RemediationPlans_Idempotency
        ON remediation.RemediationPlans(TenantId, IncidentId, IdempotencyKey);

IF OBJECT_ID('remediation.Approvals', 'U') IS NULL
CREATE TABLE remediation.Approvals (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_Approvals PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    IncidentId uniqueidentifier NOT NULL,
    PlanId uniqueidentifier NOT NULL,
    PlanVersion int NOT NULL,
    ActionHash char(64) NOT NULL,
    RiskLevel int NOT NULL,
    -- 0 Pending, 1 Approved, 2 Rejected, 3 Expired, 4 Invalidated
    Status int NOT NULL,
    RequestedByUserId uniqueidentifier NOT NULL,
    DecidedByUserId uniqueidentifier NULL,
    Comment nvarchar(2000) NULL,
    RequestedAtUtc datetimeoffset NOT NULL,
    ExpiresAtUtc datetimeoffset NOT NULL,
    DecidedAtUtc datetimeoffset NULL,
    DecisionIdempotencyKey nvarchar(100) NULL,
    ConsumedByActionId uniqueidentifier NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT FK_Approvals_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT FK_Approvals_Incidents FOREIGN KEY (IncidentId) REFERENCES incidents.Incidents(Id),
    CONSTRAINT FK_Approvals_Plans FOREIGN KEY (PlanId) REFERENCES remediation.RemediationPlans(Id),
    CONSTRAINT CK_Approvals_Status CHECK (Status BETWEEN 0 AND 4),
    CONSTRAINT CK_Approvals_RiskLevel CHECK (RiskLevel BETWEEN 0 AND 4),
    -- Separation of duties (ADR 0025): the requester never decides.
    CONSTRAINT CK_Approvals_DeciderIsNotRequester CHECK (DecidedByUserId IS NULL OR DecidedByUserId <> RequestedByUserId)
);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_Approvals_Plan'
      AND object_id = OBJECT_ID('remediation.Approvals'))
    CREATE UNIQUE INDEX UX_Approvals_Plan ON remediation.Approvals(PlanId);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_Approvals_Status_Expires'
      AND object_id = OBJECT_ID('remediation.Approvals'))
    CREATE INDEX IX_Approvals_Status_Expires ON remediation.Approvals(Status, ExpiresAtUtc);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_Approvals_Tenant_Incident'
      AND object_id = OBJECT_ID('remediation.Approvals'))
    CREATE INDEX IX_Approvals_Tenant_Incident ON remediation.Approvals(TenantId, IncidentId);

IF OBJECT_ID('remediation.AgentActions', 'U') IS NULL
CREATE TABLE remediation.AgentActions (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_AgentActions PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    IncidentId uniqueidentifier NOT NULL,
    PlanId uniqueidentifier NOT NULL,
    ApprovalId uniqueidentifier NOT NULL,
    IdempotencyKey nvarchar(100) NOT NULL,
    ActionType nvarchar(50) NOT NULL,
    TargetService nvarchar(100) NOT NULL,
    ParametersJson nvarchar(2000) NOT NULL,
    -- 0 Pending, 1 Executing, 2 Succeeded, 3 Failed, 4 Unknown
    Status int NOT NULL,
    Attempt int NOT NULL,
    CreatedAtUtc datetimeoffset NOT NULL,
    StartedAtUtc datetimeoffset NULL,
    CompletedAtUtc datetimeoffset NULL,
    ResultJson nvarchar(max) NULL,
    ErrorCode nvarchar(100) NULL,
    ErrorMessage nvarchar(2000) NULL,
    BaselineEvidenceId uniqueidentifier NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT FK_AgentActions_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT FK_AgentActions_Incidents FOREIGN KEY (IncidentId) REFERENCES incidents.Incidents(Id),
    CONSTRAINT FK_AgentActions_Plans FOREIGN KEY (PlanId) REFERENCES remediation.RemediationPlans(Id),
    CONSTRAINT FK_AgentActions_Approvals FOREIGN KEY (ApprovalId) REFERENCES remediation.Approvals(Id),
    CONSTRAINT CK_AgentActions_Status CHECK (Status BETWEEN 0 AND 4),
    CONSTRAINT CK_AgentActions_Attempt CHECK (Attempt >= 0)
);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_AgentActions_Tenant_Key'
      AND object_id = OBJECT_ID('remediation.AgentActions'))
    CREATE UNIQUE INDEX UX_AgentActions_Tenant_Key ON remediation.AgentActions(TenantId, IdempotencyKey);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_AgentActions_Approval'
      AND object_id = OBJECT_ID('remediation.AgentActions'))
    CREATE UNIQUE INDEX UX_AgentActions_Approval ON remediation.AgentActions(ApprovalId);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_AgentActions_Tenant_Incident'
      AND object_id = OBJECT_ID('remediation.AgentActions'))
    CREATE INDEX IX_AgentActions_Tenant_Incident ON remediation.AgentActions(TenantId, IncidentId);

IF OBJECT_ID('remediation.RecoveryVerifications', 'U') IS NULL
CREATE TABLE remediation.RecoveryVerifications (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_RecoveryVerifications PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    IncidentId uniqueidentifier NOT NULL,
    ActionId uniqueidentifier NOT NULL,
    -- 0 Recovered, 1 PartiallyRecovered, 2 NotRecovered, 3 VerificationUnavailable
    Outcome int NOT NULL,
    Reason nvarchar(1000) NOT NULL,
    CriteriaJson nvarchar(max) NOT NULL,
    EvidenceIdsJson nvarchar(1000) NOT NULL,
    VerifiedAtUtc datetimeoffset NOT NULL,
    CONSTRAINT FK_RecoveryVerifications_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT FK_RecoveryVerifications_Incidents FOREIGN KEY (IncidentId) REFERENCES incidents.Incidents(Id),
    CONSTRAINT FK_RecoveryVerifications_Actions FOREIGN KEY (ActionId) REFERENCES remediation.AgentActions(Id),
    CONSTRAINT CK_RecoveryVerifications_Outcome CHECK (Outcome BETWEEN 0 AND 3)
);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_RecoveryVerifications_Action'
      AND object_id = OBJECT_ID('remediation.RecoveryVerifications'))
    CREATE UNIQUE INDEX UX_RecoveryVerifications_Action ON remediation.RecoveryVerifications(ActionId);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_RecoveryVerifications_Tenant_Incident'
      AND object_id = OBJECT_ID('remediation.RecoveryVerifications'))
    CREATE INDEX IX_RecoveryVerifications_Tenant_Incident ON remediation.RecoveryVerifications(TenantId, IncidentId);

IF OBJECT_ID('remediation.IncidentReports', 'U') IS NULL
CREATE TABLE remediation.IncidentReports (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_IncidentReports PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    IncidentId uniqueidentifier NOT NULL,
    Version int NOT NULL,
    -- 0 Generating, 1 Ready, 2 Failed
    Status int NOT NULL,
    -- 0 Verification, 1 ManualResolution
    [Trigger] int NOT NULL,
    FactsJson nvarchar(max) NULL,
    NarrativeJson nvarchar(max) NULL,
    Markdown nvarchar(max) NULL,
    Provider nvarchar(100) NULL,
    Model nvarchar(200) NULL,
    ErrorMessage nvarchar(2000) NULL,
    CreatedAtUtc datetimeoffset NOT NULL,
    GeneratedAtUtc datetimeoffset NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT FK_IncidentReports_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT FK_IncidentReports_Incidents FOREIGN KEY (IncidentId) REFERENCES incidents.Incidents(Id),
    CONSTRAINT CK_IncidentReports_Status CHECK (Status BETWEEN 0 AND 2),
    CONSTRAINT CK_IncidentReports_Trigger CHECK ([Trigger] BETWEEN 0 AND 1),
    CONSTRAINT CK_IncidentReports_Version CHECK (Version >= 1)
);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_IncidentReports_Incident_Version'
      AND object_id = OBJECT_ID('remediation.IncidentReports'))
    CREATE UNIQUE INDEX UX_IncidentReports_Incident_Version
        ON remediation.IncidentReports(TenantId, IncidentId, Version);

IF OBJECT_ID('simulation.AppliedActions', 'U') IS NULL
CREATE TABLE simulation.AppliedActions (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_AppliedActions PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    IdempotencyKey nvarchar(100) NOT NULL,
    ActionType nvarchar(50) NOT NULL,
    ServiceKey nvarchar(100) NOT NULL,
    OutcomeJson nvarchar(max) NOT NULL,
    AppliedAtUtc datetimeoffset NOT NULL,
    CONSTRAINT FK_AppliedActions_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id)
);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_AppliedActions_Tenant_Key'
      AND object_id = OBJECT_ID('simulation.AppliedActions'))
    CREATE UNIQUE INDEX UX_AppliedActions_Tenant_Key ON simulation.AppliedActions(TenantId, IdempotencyKey);
