<#
.SYNOPSIS
Seeds the local OpsPilot database with the demo tenant, users, services and the Phase 4 scenario.

.DESCRIPTION
Idempotent: re-running it adds nothing twice and re-anchors the payment-db-pool-exhaustion scenario so it
started five minutes ago. Connection settings come from PGHOST, PGPORT, PGUSER and PGPASSWORD (see
Initialize-LocalDatabase.ps1). Emails and service keys are lowercase, as the application requires (ADR 0032).
#>
[CmdletBinding()]
param(
    [ValidatePattern('^[a-z_][a-z0-9_]{0,62}$')]
    [string] $Database = $(if ($env:PGDATABASE) { $env:PGDATABASE } else { 'opspilot' }),
    [string] $Psql
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PostgresTools.ps1')

$psqlPath = Resolve-Psql -Psql $Psql
Get-PostgresSettings -Database $Database | Out-Null

$sql = @'
BEGIN;

DO $seed$
DECLARE
    demo_tenant constant uuid := '11111111-1111-1111-1111-111111111111';
    isolation_tenant constant uuid := '22222222-2222-2222-2222-222222222222';
    payment_service constant uuid := '20000000-0000-0000-0000-000000000001';
    scenario_id constant varchar := 'payment-db-pool-exhaustion';
    now_utc constant timestamptz := now();
    scenario_start constant timestamptz := now() - interval '5 minutes';
    next_number integer;
    new_incident uuid;
BEGIN
    INSERT INTO tenancy.tenants (id, name, active) VALUES
        (demo_tenant, 'Demo Tenant', true),
        (isolation_tenant, 'Isolation Tenant', true)
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO tenancy.users (id, tenant_id, display_name, email, role, active) VALUES
        ('10000000-0000-0000-0000-000000000001', demo_tenant, 'Demo Viewer', 'viewer@demo.local', 0, true),
        ('10000000-0000-0000-0000-000000000002', demo_tenant, 'Demo Engineer', 'engineer@demo.local', 1, true),
        ('10000000-0000-0000-0000-000000000003', demo_tenant, 'Demo Approver', 'approver@demo.local', 2, true),
        ('10000000-0000-0000-0000-000000000004', demo_tenant, 'Demo Admin', 'admin@demo.local', 3, true),
        ('20000000-0000-0000-0000-000000000001', isolation_tenant, 'Isolation Engineer', 'engineer@isolation.local', 1, true)
    ON CONFLICT (id) DO NOTHING;

    INSERT INTO incidents.tenant_incident_counters (tenant_id, next_incident_number)
    VALUES (demo_tenant, 1)
    ON CONFLICT (tenant_id) DO NOTHING;

    INSERT INTO incidents.services (id, tenant_id, key, name, description) VALUES
        (payment_service, demo_tenant, 'payment-api', 'Payment API', 'Payment processing service'),
        ('20000000-0000-0000-0000-000000000002', demo_tenant, 'order-api', 'Order API', 'Order orchestration service'),
        ('20000000-0000-0000-0000-000000000003', demo_tenant, 'inventory-api', 'Inventory API', 'Inventory availability service'),
        ('20000000-0000-0000-0000-000000000004', demo_tenant, 'notification-api', 'Notification API', 'Customer notification service')
    ON CONFLICT (tenant_id, key) DO NOTHING;

    -- Phase 4 simulation scenario: payment-db-pool-exhaustion (docs/scenarios/payment-db-pool-exhaustion.md).
    -- Re-running the seed re-anchors the scenario start T to now minus 5 minutes.
    INSERT INTO simulation.service_states AS s
        (id, tenant_id, service_key, deployed_version, previous_version, replicas, health,
         active_scenario, scenario_started_at_utc, last_deployed_at_utc, updated_at_utc)
    SELECT gen_random_uuid(), demo_tenant, x.service_key, x.version, x.previous_version, x.replicas, x.health,
           CASE WHEN x.is_driver THEN scenario_id END,
           CASE WHEN x.is_driver THEN scenario_start END,
           scenario_start - make_interval(mins => x.deployed_minutes_before_start),
           now_utc
    FROM (VALUES
        ('payment-api', '2.4.0', '2.3.1', 3, 2, true, 25),
        ('order-api', '5.8.2', '5.8.1', 2, 1, false, 7200),
        ('inventory-api', '1.12.0', '1.11.4', 2, 0, false, 43200),
        ('notification-api', '3.1.2', '3.1.1', 2, 0, false, 8000)
    ) AS x (service_key, version, previous_version, replicas, health, is_driver, deployed_minutes_before_start)
    ON CONFLICT (tenant_id, service_key) DO UPDATE SET
        deployed_version = excluded.deployed_version,
        previous_version = excluded.previous_version,
        replicas = excluded.replicas,
        health = excluded.health,
        active_scenario = excluded.active_scenario,
        scenario_started_at_utc = excluded.scenario_started_at_utc,
        last_deployed_at_utc = excluded.last_deployed_at_utc,
        updated_at_utc = excluded.updated_at_utc;

    IF NOT EXISTS (
        SELECT 1 FROM incidents.incidents
        WHERE tenant_id = demo_tenant AND source = 1 AND title = 'Payment API checkout failures and high latency')
    THEN
        UPDATE incidents.tenant_incident_counters
        SET next_incident_number = next_incident_number + 1
        WHERE tenant_id = demo_tenant
        RETURNING next_incident_number - 1 INTO next_number;

        new_incident := gen_random_uuid();
        INSERT INTO incidents.incidents
            (id, tenant_id, number, title, description, severity, environment, source, status,
             service_id, manual_resolution, created_at_utc, updated_at_utc)
        VALUES
            (new_incident, demo_tenant, 'INC-' || lpad(next_number::text, 6, '0'),
             'Payment API checkout failures and high latency',
             'Customers report failed checkouts and slow payment confirmation. Payment API errors started shortly after the 2.4.0 deployment.',
             1, 0, 1, 0, payment_service, false, scenario_start, scenario_start);
        INSERT INTO incidents.incident_events
            (id, tenant_id, incident_id, type, actor_id, occurred_at_utc, from_value, to_value)
        VALUES
            (gen_random_uuid(), demo_tenant, new_incident, 0, 'seed', scenario_start, NULL, 'New');
    END IF;
END
$seed$;

COMMIT;
'@

Invoke-Psql -Psql $psqlPath -Database $Database -Sql $sql | Out-Null
Write-Output "Seeded database '$Database'."
