IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'incidents')
    EXEC('CREATE SCHEMA incidents');

IF OBJECT_ID('incidents.Services', 'U') IS NULL
CREATE TABLE incidents.Services (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_IncidentServices PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    [Key] nvarchar(100) NOT NULL,
    Name nvarchar(200) NOT NULL,
    Description nvarchar(max) NULL,
    CONSTRAINT FK_IncidentServices_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT UX_IncidentServices_TenantKey UNIQUE (TenantId, [Key])
);

IF OBJECT_ID('incidents.TenantIncidentCounters', 'U') IS NULL
CREATE TABLE incidents.TenantIncidentCounters (
    TenantId uniqueidentifier NOT NULL CONSTRAINT PK_TenantIncidentCounters PRIMARY KEY,
    NextIncidentNumber int NOT NULL CONSTRAINT DF_TenantIncidentCounters_Next DEFAULT(1),
    RowVersion rowversion NOT NULL,
    CONSTRAINT FK_TenantIncidentCounters_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id)
);

IF OBJECT_ID('incidents.Incidents', 'U') IS NULL
CREATE TABLE incidents.Incidents (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_Incidents PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    Number nvarchar(10) NOT NULL,
    Title nvarchar(200) NOT NULL,
    Description nvarchar(max) NULL,
    Severity int NOT NULL,
    Environment int NOT NULL,
    Source int NOT NULL,
    Status int NOT NULL,
    ServiceId uniqueidentifier NULL,
    AssigneeId uniqueidentifier NULL,
    ResolutionNote nvarchar(max) NULL,
    ManualResolution bit NOT NULL CONSTRAINT DF_Incidents_ManualResolution DEFAULT(0),
    ResolvedAtUtc datetimeoffset NULL,
    CreatedAtUtc datetimeoffset NOT NULL,
    UpdatedAtUtc datetimeoffset NOT NULL,
    RowVersion rowversion NOT NULL,
    CONSTRAINT FK_Incidents_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT FK_Incidents_Services FOREIGN KEY (ServiceId) REFERENCES incidents.Services(Id),
    CONSTRAINT FK_Incidents_Assignees FOREIGN KEY (AssigneeId) REFERENCES tenancy.Users(Id),
    CONSTRAINT UX_Incidents_TenantNumber UNIQUE (TenantId, Number)
);

IF OBJECT_ID('incidents.IncidentEvents', 'U') IS NULL
CREATE TABLE incidents.IncidentEvents (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_IncidentEvents PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    IncidentId uniqueidentifier NOT NULL,
    [Type] int NOT NULL,
    ActorId nvarchar(200) NOT NULL,
    OccurredAtUtc datetimeoffset NOT NULL,
    FieldName nvarchar(100) NULL,
    FromValue nvarchar(max) NULL,
    ToValue nvarchar(max) NULL,
    CONSTRAINT FK_IncidentEvents_Incidents FOREIGN KEY (IncidentId) REFERENCES incidents.Incidents(Id)
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Incidents_TenantStatusCreated' AND object_id=OBJECT_ID('incidents.Incidents'))
    CREATE INDEX IX_Incidents_TenantStatusCreated ON incidents.Incidents(TenantId, Status, CreatedAtUtc);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Incidents_TenantAssignee' AND object_id=OBJECT_ID('incidents.Incidents'))
    CREATE INDEX IX_Incidents_TenantAssignee ON incidents.Incidents(TenantId, AssigneeId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_Incidents_TenantService' AND object_id=OBJECT_ID('incidents.Incidents'))
    CREATE INDEX IX_Incidents_TenantService ON incidents.Incidents(TenantId, ServiceId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name='IX_IncidentEvents_TenantIncidentOccurred' AND object_id=OBJECT_ID('incidents.IncidentEvents'))
    CREATE INDEX IX_IncidentEvents_TenantIncidentOccurred ON incidents.IncidentEvents(TenantId, IncidentId, OccurredAtUtc);
