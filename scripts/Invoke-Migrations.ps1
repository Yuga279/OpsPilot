param(
    [switch]$NoBuild,
    # Allow a database server that is not on this machine (for example a shared or staging server).
    [switch]$AllowRemote,
    # After migrating, load the demo tenant and users (infrastructure\seed\development-data.sql). Idempotent.
    [switch]$Seed
)

# Applies pending schema migrations (infrastructure\sql) to the database named by
# ConnectionStrings__Default in backend\OpsPilot.Api\.env, using OpsPilot.Migrations.
# Only a local server is accepted unless -AllowRemote is given, so starting the local stack
# never changes the schema of a shared database by accident.

$ErrorActionPreference = 'Stop'

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $PSScriptRoot 'Import-EnvironmentFile.ps1')
Import-OpsPilotEnvironmentFile -Path (Join-Path $repositoryRoot 'backend\OpsPilot.Api\.env')

function Get-OpsPilotDatabaseHost([string]$connectionString) {
    # A postgresql:// URL (ADR 0032): the host is the URL's host.
    if ($connectionString -match '^\s*postgres(ql)?://') {
        $uri = $null
        if ([Uri]::TryCreate($connectionString.Trim(), [UriKind]::Absolute, [ref]$uri)) { return $uri.Host }
        return ''
    }
    $builder = New-Object System.Data.Common.DbConnectionStringBuilder
    # A property assignment on a dictionary would set a key in PowerShell; call the setter instead.
    $builder.set_ConnectionString($connectionString)
    foreach ($key in 'Host', 'Server') {
        if ($builder.ContainsKey($key)) {
            # Npgsql allows a list of hosts ("a,b") and a port per host ("a:5433"); all must be local.
            $hosts = @(([string]$builder[$key]).Split(',') | ForEach-Object { ($_.Trim() -replace ':\d+$', '') })
            if (@($hosts | Where-Object { $_ -notin @('localhost', '127.0.0.1', '::1', '[::1]', $env:COMPUTERNAME) }).Count -gt 0) {
                return ($hosts -join ',')
            }
            return $hosts[0]
        }
    }
    return ''
}

$databaseHost = Get-OpsPilotDatabaseHost $env:ConnectionStrings__Default
# An empty or unparsed host is not trusted as local.
$localHosts = @('localhost', '127.0.0.1', '::1', '[::1]', $env:COMPUTERNAME)
$isLocal = ($databaseHost -ne '') -and ($localHosts -contains $databaseHost)
if (-not $isLocal -and -not $AllowRemote) {
    Write-Error "Refusing to apply migrations to '$databaseHost', which is not a local PostgreSQL server. Point ConnectionStrings__Default in backend\OpsPilot.Api\.env at a local server, or run scripts\Invoke-Migrations.ps1 -AllowRemote on purpose."
    exit 1
}

$runArguments = @('--project', (Join-Path $repositoryRoot 'backend\OpsPilot.Migrations\OpsPilot.Migrations.csproj'))
if ($NoBuild) {
    $runArguments += '--no-build'
}
if ($Seed) {
    $runArguments += @('--', '--seed', (Join-Path $repositoryRoot 'infrastructure\seed\development-data.sql'))
}
dotnet run @runArguments
exit $LASTEXITCODE
