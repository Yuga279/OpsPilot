<#
.SYNOPSIS
Stops the apps started by Start-E2EStack.ps1 (only those PIDs and their child processes) and drops its database.
#>
param([switch] $KeepDatabase)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$statePath = Join-Path $root '.e2e/stack.json'
if (-not (Test-Path $statePath)) { Write-Host 'No E2E stack is recorded.'; return }
$stack = Get-Content $statePath -Raw | ConvertFrom-Json
. (Join-Path $PSScriptRoot 'E2EPorts.ps1')

function Stop-Tree([int] $ProcessId) {
    if ($IsWindows -or $env:OS -eq 'Windows_NT') {
        & taskkill /PID $ProcessId /T /F 2>$null | Out-Null
    }
    else {
        # Children first (uv -> python, npx -> node), found by parent PID, then the process itself.
        foreach ($child in @(& pgrep -P $ProcessId 2>$null)) {
            if ($child) { Stop-Tree ([int]$child) }
        }
        Stop-Process -Id $ProcessId -Force -ErrorAction SilentlyContinue
    }
}

foreach ($app in $stack.Apps) {
    if (Get-Process -Id $app.Pid -ErrorAction SilentlyContinue) {
        Stop-Tree $app.Pid
        Write-Host "Stopped $($app.Name) ($($app.Pid))"
    }
}

if (-not $KeepDatabase -and $stack.Database -match '^opspilot_e2e_[a-z0-9]+$') {
    . (Join-Path $PSScriptRoot 'PostgresTools.ps1')
    # Same server as Start-E2EStack.ps1; the password still comes from PGPASSWORD.
    $env:PGHOST = $stack.PgHost
    $env:PGPORT = $stack.PgPort
    $env:PGUSER = $stack.PgUser
    try {
        Invoke-Psql -Psql (Resolve-Psql) -Database 'postgres' -Sql "DROP DATABASE IF EXISTS $($stack.Database) WITH (FORCE);" | Out-Null
        Write-Host "Dropped $($stack.Database)"
    }
    catch {
        Write-Warning "Could not drop $($stack.Database): $($_.Exception.Message)"
    }
}
Remove-Item $statePath -Force
