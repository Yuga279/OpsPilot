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

if (-not $KeepDatabase -and $stack.Database -like 'OpsPilot_E2E_*') {
    Add-SqlcmdToPath
    [string[]] $authentication = if ($stack.SqlUser) { @('-U', $stack.SqlUser, '-C') } else { @('-E') }
    & sqlcmd -S $stack.SqlServer @authentication -b -Q "IF DB_ID(N'$($stack.Database)') IS NOT NULL BEGIN ALTER DATABASE [$($stack.Database)] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$($stack.Database)]; END"
    if ($LASTEXITCODE -eq 0) { Write-Host "Dropped $($stack.Database)" }
}
Remove-Item $statePath -Force
