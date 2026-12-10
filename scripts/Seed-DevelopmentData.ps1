[CmdletBinding()]
param(
    [string]$Server = $env:SQLSERVER,
    [string]$Database = $(if ($env:SQLDATABASE) { $env:SQLDATABASE } else { "OpsPilot" })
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
"@

& sqlcmd -S $Server -d $Database -E -Q $sql
