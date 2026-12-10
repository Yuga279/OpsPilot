-- Phase 4: investigation tasks, events, evidence, hypotheses and simulation state (ADR 0007, ADR 0023, ADR 0024).
-- Idempotent; applied by the API's migration tooling only (ADR 0010).

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'investigations')
    EXEC('CREATE SCHEMA investigations');
IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'simulation')
    EXEC('CREATE SCHEMA simulation');

IF OBJECT_ID('investigations.InvestigationTasks', 'U') IS NULL
CREATE TABLE investigations.InvestigationTasks (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_InvestigationTasks PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    IncidentId uniqueidentifier NOT NULL,
    -- 0 Investigate
    Kind int NOT NULL CONSTRAINT DF_InvestigationTasks_Kind DEFAULT(0),
    -- 0 Queued, 1 Dispatched, 2 Running, 3 Succeeded, 4 Failed, 5 Cancelled, 6 TimedOut (active = 0, 1, 2)
    Status int NOT NULL CONSTRAINT DF_InvestigationTasks_Status DEFAULT(0),
    CurrentStep nvarchar(50) NULL,
    CancellationRequested bit NOT NULL CONSTRAINT DF_InvestigationTasks_CancellationRequested DEFAULT(0),
    Attempt int NOT NULL CONSTRAINT DF_InvestigationTasks_Attempt DEFAULT(1),
    IdempotencyKey nvarchar(100) NOT NULL,
    CreatedByUserId uniqueidentifier NOT NULL,
    CreatedAtUtc datetimeoffset NOT NULL,
    DispatchedAtUtc datetimeoffset NULL,
    StartedAtUtc datetimeoffset NULL,
    CompletedAtUtc datetimeoffset NULL,
    DeadlineAtUtc datetimeoffset NOT NULL,
    LastEventAtUtc datetimeoffset NULL,
    ErrorCode nvarchar(100) NULL,
    ErrorMessage nvarchar(2000) NULL,
    TriageJson nvarchar(max) NULL,
    ProposalJson nvarchar(max) NULL,
    ModelUsageJson nvarchar(max) NULL,
    ProposalRejected bit NOT NULL CONSTRAINT DF_InvestigationTasks_ProposalRejected DEFAULT(0),
    RowVersion rowversion NOT NULL,
    CONSTRAINT FK_InvestigationTasks_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT FK_InvestigationTasks_Incidents FOREIGN KEY (IncidentId) REFERENCES incidents.Incidents(Id),
    CONSTRAINT CK_InvestigationTasks_Status CHECK (Status BETWEEN 0 AND 6),
    CONSTRAINT CK_InvestigationTasks_Attempt CHECK (Attempt >= 1)
);

-- At most one active (Queued, Dispatched or Running) task per incident: the real guard behind the API check.
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_InvestigationTasks_ActivePerIncident'
      AND object_id = OBJECT_ID('investigations.InvestigationTasks'))
    CREATE UNIQUE INDEX UX_InvestigationTasks_ActivePerIncident
        ON investigations.InvestigationTasks(TenantId, IncidentId)
        WHERE Status IN (0, 1, 2);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_InvestigationTasks_Idempotency'
      AND object_id = OBJECT_ID('investigations.InvestigationTasks'))
    CREATE UNIQUE INDEX UX_InvestigationTasks_Idempotency
        ON investigations.InvestigationTasks(TenantId, IncidentId, IdempotencyKey);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_InvestigationTasks_Status_LastEvent'
      AND object_id = OBJECT_ID('investigations.InvestigationTasks'))
    CREATE INDEX IX_InvestigationTasks_Status_LastEvent
        ON investigations.InvestigationTasks(Status, LastEventAtUtc);

IF OBJECT_ID('investigations.InvestigationEvents', 'U') IS NULL
CREATE TABLE investigations.InvestigationEvents (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_InvestigationEvents PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    TaskId uniqueidentifier NOT NULL,
    Sequence int NOT NULL,
    [Type] nvarchar(50) NOT NULL,
    Step nvarchar(50) NULL,
    PayloadJson nvarchar(max) NOT NULL,
    OccurredAtUtc datetimeoffset NOT NULL,
    CONSTRAINT FK_InvestigationEvents_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT FK_InvestigationEvents_Tasks FOREIGN KEY (TaskId) REFERENCES investigations.InvestigationTasks(Id)
);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_InvestigationEvents_Task_Sequence'
      AND object_id = OBJECT_ID('investigations.InvestigationEvents'))
    CREATE UNIQUE INDEX UX_InvestigationEvents_Task_Sequence
        ON investigations.InvestigationEvents(TaskId, Sequence);

IF OBJECT_ID('investigations.IncidentEvidence', 'U') IS NULL
CREATE TABLE investigations.IncidentEvidence (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_IncidentEvidence PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    IncidentId uniqueidentifier NOT NULL,
    TaskId uniqueidentifier NOT NULL,
    -- 0 Health, 1 Latency, 2 ErrorRate, 3 DbPool, 4 Deployments, 5 Logs, 6 KnowledgeReference
    Kind int NOT NULL,
    ServiceKey nvarchar(100) NULL,
    -- Normalized operation|service|window|query; makes repeated evidence requests idempotent.
    RequestKey nvarchar(450) NOT NULL,
    Query nvarchar(200) NULL,
    Summary nvarchar(1000) NOT NULL,
    ResultJson nvarchar(max) NOT NULL,
    WindowStartUtc datetimeoffset NULL,
    WindowEndUtc datetimeoffset NULL,
    CapturedAtUtc datetimeoffset NOT NULL,
    CONSTRAINT FK_IncidentEvidence_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT FK_IncidentEvidence_Incidents FOREIGN KEY (IncidentId) REFERENCES incidents.Incidents(Id),
    CONSTRAINT FK_IncidentEvidence_Tasks FOREIGN KEY (TaskId) REFERENCES investigations.InvestigationTasks(Id),
    CONSTRAINT CK_IncidentEvidence_Kind CHECK (Kind BETWEEN 0 AND 6)
);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_IncidentEvidence_Task_RequestKey'
      AND object_id = OBJECT_ID('investigations.IncidentEvidence'))
    CREATE UNIQUE INDEX UX_IncidentEvidence_Task_RequestKey
        ON investigations.IncidentEvidence(TaskId, RequestKey);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_IncidentEvidence_Tenant_Incident'
      AND object_id = OBJECT_ID('investigations.IncidentEvidence'))
    CREATE INDEX IX_IncidentEvidence_Tenant_Incident
        ON investigations.IncidentEvidence(TenantId, IncidentId);

IF OBJECT_ID('investigations.RootCauseHypotheses', 'U') IS NULL
CREATE TABLE investigations.RootCauseHypotheses (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_RootCauseHypotheses PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    IncidentId uniqueidentifier NOT NULL,
    TaskId uniqueidentifier NOT NULL,
    [Rank] int NOT NULL,
    Title nvarchar(200) NOT NULL,
    Statement nvarchar(4000) NOT NULL,
    Confidence float NOT NULL,
    SupportingEvidenceIdsJson nvarchar(max) NOT NULL,
    CitedChunkIdsJson nvarchar(max) NOT NULL,
    -- 0 Supported, 1 Unverified
    Status int NOT NULL,
    CreatedAtUtc datetimeoffset NOT NULL,
    CONSTRAINT FK_RootCauseHypotheses_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT FK_RootCauseHypotheses_Incidents FOREIGN KEY (IncidentId) REFERENCES incidents.Incidents(Id),
    CONSTRAINT FK_RootCauseHypotheses_Tasks FOREIGN KEY (TaskId) REFERENCES investigations.InvestigationTasks(Id),
    CONSTRAINT CK_RootCauseHypotheses_Status CHECK (Status BETWEEN 0 AND 1),
    CONSTRAINT CK_RootCauseHypotheses_Confidence CHECK (Confidence >= 0 AND Confidence <= 1)
);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_RootCauseHypotheses_Task_Rank'
      AND object_id = OBJECT_ID('investigations.RootCauseHypotheses'))
    CREATE UNIQUE INDEX UX_RootCauseHypotheses_Task_Rank
        ON investigations.RootCauseHypotheses(TaskId, [Rank]);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_RootCauseHypotheses_Tenant_Incident'
      AND object_id = OBJECT_ID('investigations.RootCauseHypotheses'))
    CREATE INDEX IX_RootCauseHypotheses_Tenant_Incident
        ON investigations.RootCauseHypotheses(TenantId, IncidentId);

IF OBJECT_ID('simulation.ServiceStates', 'U') IS NULL
CREATE TABLE simulation.ServiceStates (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_ServiceStates PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    ServiceKey nvarchar(100) NOT NULL,
    DeployedVersion nvarchar(50) NOT NULL,
    PreviousVersion nvarchar(50) NULL,
    Replicas int NOT NULL,
    -- 0 Healthy, 1 Degraded, 2 Unhealthy
    Health int NOT NULL,
    ActiveScenario nvarchar(100) NULL,
    ScenarioStartedAtUtc datetimeoffset NULL,
    LastDeployedAtUtc datetimeoffset NOT NULL,
    UpdatedAtUtc datetimeoffset NOT NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT FK_ServiceStates_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT CK_ServiceStates_Health CHECK (Health BETWEEN 0 AND 2),
    CONSTRAINT CK_ServiceStates_Replicas CHECK (Replicas >= 0)
);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'UX_ServiceStates_Tenant_ServiceKey'
      AND object_id = OBJECT_ID('simulation.ServiceStates'))
    CREATE UNIQUE INDEX UX_ServiceStates_Tenant_ServiceKey
        ON simulation.ServiceStates(TenantId, ServiceKey);
