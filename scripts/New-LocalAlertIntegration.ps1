<#
.SYNOPSIS
Creates an alert integration on the local OpsPilot API and stores its key for the Docker Grafana (ADR 0035).

.DESCRIPTION
Signs in as the seeded development Admin (development sign-in, Development only), creates an Alertmanager-format
integration, and writes OPSPILOT_ALERT_KEY to infrastructure/.env, which git ignores. Grafana reads it through
docker-compose.monitoring.yml; restart Grafana afterwards so it picks the key up:

    docker compose -f infrastructure/docker-compose.monitoring.yml up -d grafana

The key is shown only by the API's create response; this script prints only its prefix.

.PARAMETER ApiBaseUrl
The local API. Defaults to http://localhost:5270.

.PARAMETER Name
The integration's name; it must be unique in the tenant. Defaults to "Local Grafana".

.PARAMETER AdminUserId
The development Admin to sign in as. Defaults to the seeded Demo Admin.

.PARAMETER PrintOnly
Print the key instead of writing it to infrastructure/.env.
#>
param(
    [string] $ApiBaseUrl = 'http://localhost:5270',
    [string] $Name = 'Local Grafana',
    [string] $AdminUserId = '10000000-0000-0000-0000-000000000004',
    [switch] $PrintOnly
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$envFile = Join-Path $repositoryRoot 'infrastructure\.env'

$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
Invoke-RestMethod -Method Post -Uri "$ApiBaseUrl/api/dev/sign-in" -WebSession $session `
    -ContentType 'application/json' -Body (@{ userId = $AdminUserId } | ConvertTo-Json) | Out-Null

$body = @{
    name               = $Name
    format             = 'Alertmanager'
    defaultSeverity    = 'Medium'
    defaultEnvironment = 'Development'
    serviceLabel       = 'service'
} | ConvertTo-Json
$created = Invoke-RestMethod -Method Post -Uri "$ApiBaseUrl/api/alert-integrations" -WebSession $session `
    -ContentType 'application/json' -Body $body

$key = $created.key
Write-Host "Created alert integration '$($created.integration.name)' (key prefix opsk_$($created.integration.keyPrefix)_...)."
Write-Host "Ingestion URL: $ApiBaseUrl$($created.integration.ingestPath)"

if ($PrintOnly) {
    Write-Host "Key (shown once): $key"
    return
}

$lines = @()
if (Test-Path $envFile) {
    $lines = @(Get-Content $envFile | Where-Object { $_ -notmatch '^OPSPILOT_ALERT_KEY=' })
}
$lines += "OPSPILOT_ALERT_KEY=$key"
# UTF-8 without a byte order mark: Windows PowerShell's -Encoding utf8 adds one, which docker compose misreads.
[System.IO.File]::WriteAllLines($envFile, [string[]] $lines, (New-Object System.Text.UTF8Encoding $false))
Write-Host "Wrote OPSPILOT_ALERT_KEY to $envFile. Restart Grafana to use it:"
Write-Host "    docker compose -f infrastructure/docker-compose.monitoring.yml up -d grafana"
