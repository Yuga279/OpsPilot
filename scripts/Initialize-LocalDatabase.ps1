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

$connectionString = "Server=$Server;Database=$Database;Integrated Security=True;TrustServerCertificate=True;Encrypt=True"
& dotnet run --project (Join-Path $PSScriptRoot "..\backend\OpsPilot.Migrations\OpsPilot.Migrations.csproj") -- --connection $connectionString
if ($LASTEXITCODE -ne 0) {
    throw "Failed to apply schema migrations to database '$Database'."
}

Write-Output "Database '$Database' is ready on server '$Server'."
