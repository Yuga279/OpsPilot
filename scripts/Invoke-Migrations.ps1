param(
    [switch]$NoBuild,
    # Allow a database server that is not on this machine (for example a shared or staging server).
    [switch]$AllowRemote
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
    $builder = New-Object System.Data.Common.DbConnectionStringBuilder
    # A property assignment on a dictionary would set a key in PowerShell; call the setter instead.
    $builder.set_ConnectionString($connectionString)
    foreach ($key in 'Server', 'Data Source', 'Address', 'Addr', 'Network Address') {
        if ($builder.ContainsKey($key)) {
            # "tcp:host\instance,1433" -> "host"
            $server = ([string]$builder[$key]).Trim() -replace '^(tcp|np|lpc|admin):', ''
            return (($server -split '[\\,]')[0]).Trim()
        }
    }
    return ''
}

$databaseHost = Get-OpsPilotDatabaseHost $env:ConnectionStrings__Default
# An empty or unparsed host is not trusted as local.
$localHosts = @('.', '(local)', 'localhost', '127.0.0.1', '::1', '[::1]', $env:COMPUTERNAME)
$isLocal = ($databaseHost -ne '') -and (($localHosts -contains $databaseHost) -or ($databaseHost -like '(localdb)*'))
if (-not $isLocal -and -not $AllowRemote) {
    Write-Error "Refusing to apply migrations to '$databaseHost', which is not a local SQL Server. Point ConnectionStrings__Default in backend\OpsPilot.Api\.env at a local server, or run scripts\Invoke-Migrations.ps1 -AllowRemote on purpose."
    exit 1
}

$runArguments = @('--project', (Join-Path $repositoryRoot 'backend\OpsPilot.Migrations\OpsPilot.Migrations.csproj'))
if ($NoBuild) {
    $runArguments += '--no-build'
}
dotnet run @runArguments
exit $LASTEXITCODE
