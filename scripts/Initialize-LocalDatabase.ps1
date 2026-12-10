param(
    [string] $Server = '.\SQLEXPRESS01',
    [ValidatePattern('^[A-Za-z_][A-Za-z0-9_]{0,127}$')]
    [string] $Database = 'OpsPilot'
)

$ErrorActionPreference = 'Stop'

$sqlcmd = Get-Command sqlcmd -ErrorAction Stop
$query = "IF DB_ID(N'$Database') IS NULL CREATE DATABASE [$Database];"

& $sqlcmd.Source -S $Server -E -b -Q $query
if ($LASTEXITCODE -ne 0) {
    throw "Failed to initialize database '$Database' on server '$Server'."
}

# Apply every migration script in order; each script is idempotent.
$migrations = Get-ChildItem -Path (Join-Path $PSScriptRoot "..\infrastructure\sql") -Filter '*.sql' |
    Sort-Object Name
foreach ($migration in $migrations) {
    # -I turns on QUOTED_IDENTIFIER, which filtered indexes require.
    & $sqlcmd.Source -S $Server -d $Database -E -b -I -i $migration.FullName
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to apply schema migration '$($migration.Name)' to database '$Database'."
    }
}

Write-Output "Database '$Database' is ready on server '$Server'."
