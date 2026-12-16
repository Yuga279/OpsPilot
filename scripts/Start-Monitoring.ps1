<#
.SYNOPSIS
Starts local Prometheus and Grafana for OpsPilot itself (ADR 0029), configured from infrastructure/.

.DESCRIPTION
Prometheus scrapes every backend /metrics endpoint listed in infrastructure/prometheus/prometheus.yml.
Grafana provisions the Prometheus data source and the OpsPilot dashboard from infrastructure/grafana/.
Nothing is installed by this script. Install the Windows binaries first, for example:

    winget install --id Prometheus.Prometheus
    winget install --id GrafanaLabs.Grafana.OSS

or unpack the release zips and pass -PrometheusPath / -GrafanaHome.

Each backend must run with metrics enabled (on by default in Development and test).
Prometheus: http://localhost:9090   Grafana: http://localhost:3000 (dashboard "OpsPilot").

.PARAMETER PrometheusPath
Path to prometheus.exe. Defaults to the one on PATH.

.PARAMETER GrafanaHome
Grafana's installation folder (the one that contains bin\grafana.exe or bin\grafana-server.exe and conf\).
Defaults to the folder of the grafana executable on PATH, then C:\Program Files\GrafanaLabs\grafana.

.PARAMETER CheckOnly
Only verify that both binaries and the configuration exist; start nothing.
#>
param(
    [string] $PrometheusPath,
    [string] $GrafanaHome,
    [switch] $CheckOnly
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$prometheusConfig = Join-Path $repositoryRoot 'infrastructure\prometheus\prometheus.yml'
$provisioning = Join-Path $repositoryRoot 'infrastructure\grafana\provisioning'
$dashboards = Join-Path $repositoryRoot 'infrastructure\grafana\dashboards'
$dataRoot = Join-Path $repositoryRoot '.monitoring'

$problems = @()
foreach ($path in @($prometheusConfig, $provisioning, $dashboards)) {
    if (-not (Test-Path -LiteralPath $path)) { $problems += "Missing configuration: $path" }
}

if (-not $PrometheusPath) {
    $command = Get-Command prometheus -ErrorAction SilentlyContinue
    if ($command) { $PrometheusPath = $command.Source }
}
if (-not $PrometheusPath -or -not (Test-Path -LiteralPath $PrometheusPath -PathType Leaf)) {
    $problems += 'prometheus.exe not found. Install it (winget install --id Prometheus.Prometheus) or pass -PrometheusPath.'
}

if (-not $GrafanaHome) {
    $command = Get-Command grafana, grafana-server -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { $GrafanaHome = Split-Path (Split-Path $command.Source -Parent) -Parent }
    elseif (Test-Path 'C:\Program Files\GrafanaLabs\grafana') { $GrafanaHome = 'C:\Program Files\GrafanaLabs\grafana' }
}
$grafanaExe = $null
if ($GrafanaHome) {
    foreach ($name in @('grafana.exe', 'grafana-server.exe')) {
        $candidate = Join-Path $GrafanaHome "bin\$name"
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { $grafanaExe = $candidate; break }
    }
}
if (-not $grafanaExe) {
    $problems += 'Grafana not found. Install it (winget install --id GrafanaLabs.Grafana.OSS) or pass -GrafanaHome.'
}

if ($problems.Count -gt 0) {
    $problems | ForEach-Object { Write-Error $_ -ErrorAction Continue }
    throw 'Monitoring prerequisites are missing.'
}
Write-Host "Prometheus: $PrometheusPath"
Write-Host "Grafana:    $grafanaExe"
if ($CheckOnly) { return }

New-Item -ItemType Directory -Force -Path (Join-Path $dataRoot 'prometheus'), (Join-Path $dataRoot 'grafana') | Out-Null

$prometheusArgs = @(
    "--config.file=`"$prometheusConfig`"",
    "--storage.tsdb.path=`"$(Join-Path $dataRoot 'prometheus')`"",
    '--web.listen-address=localhost:9090'
)
Start-Process -FilePath $PrometheusPath -ArgumentList $prometheusArgs -WindowStyle Minimized | Out-Null

# Grafana reads GF_* variables; the dashboard provider path is expanded from OPSPILOT_GRAFANA_DASHBOARDS.
$env:GF_PATHS_PROVISIONING = $provisioning
$env:GF_PATHS_DATA = Join-Path $dataRoot 'grafana'
$env:GF_PATHS_LOGS = Join-Path $dataRoot 'grafana\logs'
$env:GF_SERVER_HTTP_ADDR = 'localhost'
$env:GF_SERVER_HTTP_PORT = '3000'
$env:GF_AUTH_ANONYMOUS_ENABLED = 'true'
$env:GF_AUTH_ANONYMOUS_ORG_ROLE = 'Viewer'
$env:GF_DASHBOARDS_DEFAULT_HOME_DASHBOARD_PATH = Join-Path $dashboards 'opspilot.json'
$env:OPSPILOT_GRAFANA_DASHBOARDS = $dashboards
$grafanaArgs = if ((Split-Path $grafanaExe -Leaf) -eq 'grafana.exe') { @('server', "--homepath=`"$GrafanaHome`"") } else { @("--homepath=`"$GrafanaHome`"") }
Start-Process -FilePath $grafanaExe -ArgumentList $grafanaArgs -WorkingDirectory $GrafanaHome -WindowStyle Minimized | Out-Null

Write-Host 'Prometheus: http://localhost:9090/targets'
Write-Host 'Grafana:    http://localhost:3000 (anonymous Viewer; dashboard "OpsPilot")'
