<#
.SYNOPSIS
Creates the local OpsPilot PostgreSQL database if it is missing and applies every schema migration.

.DESCRIPTION
Connection settings come from PGHOST, PGPORT, PGUSER and PGPASSWORD (defaults: localhost, 5432,
postgres; the password is required). Run Seed-DevelopmentData.ps1 afterwards for demo data.

.EXAMPLE
$env:PGPASSWORD = '<your postgres password>'
./scripts/Initialize-LocalDatabase.ps1
#>
param(
    [ValidatePattern('^[a-z_][a-z0-9_]{0,62}$')]
    [string] $Database = 'opspilot',
    [string] $Psql
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PostgresTools.ps1')

$psqlPath = Resolve-Psql -Psql $Psql
$settings = Get-PostgresSettings -Database $Database

$exists = Invoke-Psql -Psql $psqlPath -Database 'postgres' -Scalar `
    -Sql "SELECT 1 FROM pg_database WHERE datname = '$Database';"
if (-not $exists) {
    Invoke-Psql -Psql $psqlPath -Database 'postgres' -Sql "CREATE DATABASE $Database ENCODING 'UTF8';" | Out-Null
    Write-Output "Created database '$Database'."
}

# The connection string reaches the migration runner through the environment, not the command line,
# so the password does not appear in the process list.
$previous = $env:ConnectionStrings__Default
try {
    $env:ConnectionStrings__Default = Get-NpgsqlConnectionString -Settings $settings
    & dotnet run --project (Join-Path $PSScriptRoot '..\backend\OpsPilot.Migrations\OpsPilot.Migrations.csproj')
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to apply schema migrations to database '$Database'."
    }
}
finally {
    $env:ConnectionStrings__Default = $previous
}

Write-Output "Database '$Database' is ready on $($settings.Host):$($settings.Port)."
