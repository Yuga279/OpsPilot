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

# The seed SQL is shared with OpsPilot.Migrations --seed, which needs no psql (scripts\Invoke-Migrations.ps1 -Seed).
$sql = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\infrastructure\seed\development-data.sql') -Raw -Encoding UTF8

Invoke-Psql -Psql $psqlPath -Database $Database -Sql $sql | Out-Null
Write-Output "Seeded database '$Database'."
