[CmdletBinding()]
param(
    [string]$Server = $env:SQLSERVER,
    [string]$Database = $(if ($env:SQLDATABASE) { $env:SQLDATABASE } else { "OpsPilot" }),
    # A SQL login instead of Windows authentication (CI on Linux); the password comes from SQLCMDPASSWORD.
    [string]$SqlUser
)

$ErrorActionPreference = "Stop"
if (-not $Server) {
    $Server = "localhost\SQLEXPRESS01"
}

$connection = "Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=True"
$sql = @"
DECLARE @DemoTenant uniqueidentifier = '11111111-1111-1111-1111-111111111111';
DECLARE @IsolationTenant uniqueidentifier = '22222222-2222-2222-2222-222222222222';
IF NOT EXISTS (SELECT 1 FROM tenancy.Tenants WHERE Id = @DemoTenant)
    INSERT tenancy.Tenants(Id, Name, Active) VALUES(@DemoTenant, N'Demo Tenant', 1);
IF NOT EXISTS (SELECT 1 FROM tenancy.Tenants WHERE Id = @IsolationTenant)
    INSERT tenancy.Tenants(Id, Name, Active) VALUES(@IsolationTenant, N'Isolation Tenant', 1);

IF NOT EXISTS (SELECT 1 FROM tenancy.Users WHERE Id = '10000000-0000-0000-0000-000000000001')
    INSERT tenancy.Users(Id, TenantId, DisplayName, Email, Role, Active)
    VALUES('10000000-0000-0000-0000-000000000001', @DemoTenant, N'Demo Viewer', 'viewer@demo.local', 0, 1);
IF NOT EXISTS (SELECT 1 FROM tenancy.Users WHERE Id = '10000000-0000-0000-0000-000000000002')
    INSERT tenancy.Users(Id, TenantId, DisplayName, Email, Role, Active)
    VALUES('10000000-0000-0000-0000-000000000002', @DemoTenant, N'Demo Engineer', 'engineer@demo.local', 1, 1);
IF NOT EXISTS (SELECT 1 FROM tenancy.Users WHERE Id = '10000000-0000-0000-0000-000000000003')
    INSERT tenancy.Users(Id, TenantId, DisplayName, Email, Role, Active)
    VALUES('10000000-0000-0000-0000-000000000003', @DemoTenant, N'Demo Approver', 'approver@demo.local', 2, 1);
IF NOT EXISTS (SELECT 1 FROM tenancy.Users WHERE Id = '10000000-0000-0000-0000-000000000004')
    INSERT tenancy.Users(Id, TenantId, DisplayName, Email, Role, Active)
    VALUES('10000000-0000-0000-0000-000000000004', @DemoTenant, N'Demo Admin', 'admin@demo.local', 3, 1);

IF NOT EXISTS (SELECT 1 FROM incidents.TenantIncidentCounters WHERE TenantId = @DemoTenant)
    INSERT incidents.TenantIncidentCounters(TenantId, NextIncidentNumber) VALUES(@DemoTenant, 1);

DECLARE @PaymentService uniqueidentifier = '20000000-0000-0000-0000-000000000001';
DECLARE @OrderService uniqueidentifier = '20000000-0000-0000-0000-000000000002';
DECLARE @InventoryService uniqueidentifier = '20000000-0000-0000-0000-000000000003';
DECLARE @NotificationService uniqueidentifier = '20000000-0000-0000-0000-000000000004';

IF NOT EXISTS (SELECT 1 FROM incidents.Services WHERE TenantId = @DemoTenant AND [Key] = 'payment-api')
    INSERT incidents.Services(Id, TenantId, [Key], Name, Description) VALUES(@PaymentService, @DemoTenant, 'payment-api', N'Payment API', N'Payment processing service');
IF NOT EXISTS (SELECT 1 FROM incidents.Services WHERE TenantId = @DemoTenant AND [Key] = 'order-api')
    INSERT incidents.Services(Id, TenantId, [Key], Name, Description) VALUES(@OrderService, @DemoTenant, 'order-api', N'Order API', N'Order orchestration service');
IF NOT EXISTS (SELECT 1 FROM incidents.Services WHERE TenantId = @DemoTenant AND [Key] = 'inventory-api')
    INSERT incidents.Services(Id, TenantId, [Key], Name, Description) VALUES(@InventoryService, @DemoTenant, 'inventory-api', N'Inventory API', N'Inventory availability service');
IF NOT EXISTS (SELECT 1 FROM incidents.Services WHERE TenantId = @DemoTenant AND [Key] = 'notification-api')
    INSERT incidents.Services(Id, TenantId, [Key], Name, Description) VALUES(@NotificationService, @DemoTenant, 'notification-api', N'Notification API', N'Customer notification service');
IF NOT EXISTS (SELECT 1 FROM tenancy.Users WHERE Id = '20000000-0000-0000-0000-000000000001')
    INSERT tenancy.Users(Id, TenantId, DisplayName, Email, Role, Active)
    VALUES('20000000-0000-0000-0000-000000000001', @IsolationTenant, N'Isolation Engineer', 'engineer@isolation.local', 1, 1);

-- Phase 4 simulation scenario: payment-db-pool-exhaustion (docs/scenarios/payment-db-pool-exhaustion.md).
-- Re-running the seed re-anchors the scenario start T to now minus 5 minutes.
DECLARE @NowUtc datetimeoffset = SWITCHOFFSET(SYSDATETIMEOFFSET(), '+00:00');
DECLARE @ScenarioStart datetimeoffset = DATEADD(minute, -5, @NowUtc);
DECLARE @ScenarioId nvarchar(100) = N'payment-db-pool-exhaustion';
DECLARE @States TABLE (ServiceKey nvarchar(100), Version nvarchar(50), PreviousVersion nvarchar(50), Replicas int, Health int, IsDriver bit, DeployedMinutesBeforeStart int);
INSERT @States VALUES
    ('payment-api', '2.4.0', '2.3.1', 3, 2, 1, 25),
    ('order-api', '5.8.2', '5.8.1', 2, 1, 0, 7200),
    ('inventory-api', '1.12.0', '1.11.4', 2, 0, 0, 43200),
    ('notification-api', '3.1.2', '3.1.1', 2, 0, 0, 8000);

UPDATE s SET
    DeployedVersion = x.Version,
    PreviousVersion = x.PreviousVersion,
    Replicas = x.Replicas,
    Health = x.Health,
    ActiveScenario = CASE WHEN x.IsDriver = 1 THEN @ScenarioId ELSE NULL END,
    ScenarioStartedAtUtc = CASE WHEN x.IsDriver = 1 THEN @ScenarioStart ELSE NULL END,
    LastDeployedAtUtc = DATEADD(minute, -x.DeployedMinutesBeforeStart, @ScenarioStart),
    UpdatedAtUtc = @NowUtc
FROM simulation.ServiceStates s
JOIN @States x ON x.ServiceKey = s.ServiceKey
WHERE s.TenantId = @DemoTenant;

INSERT simulation.ServiceStates(Id, TenantId, ServiceKey, DeployedVersion, PreviousVersion, Replicas, Health, ActiveScenario, ScenarioStartedAtUtc, LastDeployedAtUtc, UpdatedAtUtc)
SELECT NEWID(), @DemoTenant, x.ServiceKey, x.Version, x.PreviousVersion, x.Replicas, x.Health,
    CASE WHEN x.IsDriver = 1 THEN @ScenarioId ELSE NULL END,
    CASE WHEN x.IsDriver = 1 THEN @ScenarioStart ELSE NULL END,
    DATEADD(minute, -x.DeployedMinutesBeforeStart, @ScenarioStart),
    @NowUtc
FROM @States x
WHERE NOT EXISTS (SELECT 1 FROM simulation.ServiceStates s WHERE s.TenantId = @DemoTenant AND s.ServiceKey = x.ServiceKey);

IF NOT EXISTS (SELECT 1 FROM incidents.Incidents WHERE TenantId = @DemoTenant AND Source = 1 AND Title = N'Payment API checkout failures and high latency')
BEGIN
    DECLARE @NextNumber int = (SELECT NextIncidentNumber FROM incidents.TenantIncidentCounters WHERE TenantId = @DemoTenant);
    DECLARE @IncidentId uniqueidentifier = NEWID();
    UPDATE incidents.TenantIncidentCounters SET NextIncidentNumber = @NextNumber + 1 WHERE TenantId = @DemoTenant;
    INSERT incidents.Incidents(Id, TenantId, Number, Title, Description, Severity, Environment, Source, Status, ServiceId, ManualResolution, CreatedAtUtc, UpdatedAtUtc)
    VALUES(@IncidentId, @DemoTenant, 'INC-' + RIGHT('000000' + CAST(@NextNumber AS varchar(6)), 6),
        N'Payment API checkout failures and high latency',
        N'Customers report failed checkouts and slow payment confirmation. Payment API errors started shortly after the 2.4.0 deployment.',
        1, 0, 1, 0, @PaymentService, 0, @ScenarioStart, @ScenarioStart);
    INSERT incidents.IncidentEvents(Id, TenantId, IncidentId, [Type], ActorId, OccurredAtUtc, FromValue, ToValue)
    VALUES(NEWID(), @DemoTenant, @IncidentId, 0, 'seed', @ScenarioStart, NULL, 'New');
END
"@

[string[]] $authentication = if ($SqlUser) { @('-U', $SqlUser, '-C') } else { @('-E') }
& sqlcmd -S $Server -d $Database @authentication -b -Q $sql
if ($LASTEXITCODE -ne 0) {
    throw "Seeding database '$Database' on '$Server' failed (sqlcmd exit code $LASTEXITCODE)."
}
