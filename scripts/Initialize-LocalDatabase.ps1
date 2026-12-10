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

& $sqlcmd.Source -S $Server -d $Database -E -b -i (Join-Path $PSScriptRoot "..\infrastructure\sql\001-platform-core.sql")
if ($LASTEXITCODE -ne 0) {
    throw "Failed to apply platform-core schema migration to database '$Database'."
}

& $sqlcmd.Source -S $Server -d $Database -E -b -i (Join-Path $PSScriptRoot "..\infrastructure\sql\002-incidents.sql")
if ($LASTEXITCODE -ne 0) {
    throw "Failed to apply incident schema migration to database '$Database'."
}

Write-Output "Database '$Database' is ready on server '$Server'."
