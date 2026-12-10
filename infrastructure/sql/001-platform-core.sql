IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'tenancy')
    EXEC('CREATE SCHEMA tenancy');
IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'audit')
    EXEC('CREATE SCHEMA audit');
IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = 'messaging')
    EXEC('CREATE SCHEMA messaging');

IF OBJECT_ID('tenancy.Tenants', 'U') IS NULL
CREATE TABLE tenancy.Tenants (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_Tenants PRIMARY KEY,
    Name nvarchar(200) NOT NULL,
    Active bit NOT NULL CONSTRAINT DF_Tenants_Active DEFAULT(1),
    RowVersion rowversion NOT NULL
);

IF OBJECT_ID('tenancy.Users', 'U') IS NULL
CREATE TABLE tenancy.Users (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_Users PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    DisplayName nvarchar(200) NOT NULL,
    Email nvarchar(320) NOT NULL,
    Role int NOT NULL,
    Active bit NOT NULL CONSTRAINT DF_Users_Active DEFAULT(1),
    RowVersion rowversion NOT NULL,
    CONSTRAINT FK_Users_Tenants FOREIGN KEY (TenantId) REFERENCES tenancy.Tenants(Id),
    CONSTRAINT UX_Users_TenantEmail UNIQUE (TenantId, Email)
);

IF OBJECT_ID('audit.AuditEvents', 'U') IS NULL
CREATE TABLE audit.AuditEvents (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_AuditEvents PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    ActorType int NOT NULL,
    ActorId nvarchar(200) NOT NULL,
    Action nvarchar(200) NOT NULL,
    ResourceType nvarchar(200) NOT NULL,
    ResourceId nvarchar(200) NOT NULL,
    OccurredAtUtc datetimeoffset NOT NULL,
    CorrelationId nvarchar(200) NOT NULL,
    DetailsJson nvarchar(max) NOT NULL
);

IF OBJECT_ID('messaging.OutboxMessages', 'U') IS NULL
CREATE TABLE messaging.OutboxMessages (
    Id uniqueidentifier NOT NULL CONSTRAINT PK_OutboxMessages PRIMARY KEY,
    TenantId uniqueidentifier NOT NULL,
    Type nvarchar(200) NOT NULL,
    PayloadJson nvarchar(max) NOT NULL,
    CorrelationId nvarchar(200) NOT NULL,
    TraceParent nvarchar(200) NOT NULL,
    CreatedAtUtc datetimeoffset NOT NULL,
    AvailableAtUtc datetimeoffset NOT NULL,
    Attempts int NOT NULL CONSTRAINT DF_Outbox_Attempts DEFAULT(0),
    LockOwner nvarchar(200) NULL,
    LeaseExpiresAtUtc datetimeoffset NULL,
    Status int NOT NULL CONSTRAINT DF_Outbox_Status DEFAULT(0),
    LastError nvarchar(2000) NULL
);

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = 'IX_OutboxMessages_Status_AvailableAtUtc'
      AND object_id = OBJECT_ID('messaging.OutboxMessages'))
    CREATE INDEX IX_OutboxMessages_Status_AvailableAtUtc
        ON messaging.OutboxMessages(Status, AvailableAtUtc);
