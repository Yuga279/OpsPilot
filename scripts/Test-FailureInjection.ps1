<#
.SYNOPSIS
Runs the whole failure-injection suite (ADR 0015, Phase 6): the .NET tests tagged Category=FailureInjection and the
Python tests marked failure_injection for the Agent Runtime and the RAG API. Works in Windows PowerShell 5.1 and pwsh.

.DESCRIPTION
Console output and the .NET trx file are written to .e2e/failure-injection/. The script exits 1 when any part fails
(or runs no tests) and 0 only when all three parts pass. Tests that need SQL Server are skipped, not failed, unless
OPSPILOT_TEST_SQL_CONNECTION is set; the summary prints the skipped count so a skip is never mistaken for a pass.

.EXAMPLE
pwsh scripts/Test-FailureInjection.ps1
$env:OPSPILOT_TEST_SQL_CONNECTION = 'Server=localhost,1433;Database=master;User Id=sa;Password=...;Encrypt=False;TrustServerCertificate=True'
pwsh scripts/Test-FailureInjection.ps1 -NoBuild
#>
param(
    [string] $Configuration = 'Release',
    [switch] $NoBuild
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$out = Join-Path $root '.e2e/failure-injection'
New-Item -ItemType Directory -Force -Path $out | Out-Null
# uv would otherwise reuse a virtual environment inherited from another checkout.
Remove-Item Env:VIRTUAL_ENV -ErrorAction SilentlyContinue

$results = @()

function Invoke-Part([string] $Name, [string] $WorkingDirectory, [string] $Executable, [string[]] $Arguments, [string] $Log) {
    Write-Host "=== $Name ==="
    $logPath = Join-Path $out $Log
    Push-Location $WorkingDirectory
    try {
        # Native stderr must not become a terminating error under $ErrorActionPreference = 'Stop' in Windows PowerShell 5.1.
        $previous = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try { & $Executable @Arguments 2>&1 | ForEach-Object { "$_" } | Tee-Object -FilePath $logPath }
        finally { $ErrorActionPreference = $previous }
        $code = $LASTEXITCODE
    }
    finally { Pop-Location }
    $text = Get-Content -Path $logPath -Raw -ErrorAction SilentlyContinue
    $summary = ''
    if ($text -match '(?m)^\s*(Passed!|Failed!)\s*-\s*(.+)$') { $summary = "$($Matches[1]) $($Matches[2].Trim())" }
    elseif ($text -match '(?m)^=+\s*(.*(passed|failed).*?)\s*=+\s*$') { $summary = $Matches[1] }
    $ran = $text -match '(?m)(Passed:\s+[1-9])|(\b[1-9]\d* passed)'
    $script:results += [pscustomobject]@{ Part = $Name; ExitCode = $code; RanTests = [bool]$ran; Summary = $summary }
}

$solution = Join-Path $root 'backend/OpsPilot.Tests/OpsPilot.Tests.csproj'
$dotnetArgs = @('test', $solution, '--configuration', $Configuration, '--filter', 'Category=FailureInjection',
    '--logger', 'trx;LogFileName=failure-injection.trx', '--results-directory', $out)
if ($NoBuild) { $dotnetArgs += '--no-build' }
Invoke-Part '.NET (Category=FailureInjection)' $root 'dotnet' $dotnetArgs 'dotnet.log'

$ai = Join-Path $root 'ai-platform'
Invoke-Part 'Agent Runtime (-m failure_injection)' $ai 'uv' @('run', '--locked', '--package', 'opspilot-agent-runtime', 'python', '-m', 'pytest', 'agent-runtime/tests', '-m', 'failure_injection', '-ra') 'agent-runtime.log'
Invoke-Part 'RAG API (-m failure_injection)' $ai 'uv' @('run', '--locked', '--package', 'opspilot-rag-service', 'python', '-m', 'pytest', 'rag-service/tests', '-m', 'failure_injection', '-ra') 'rag-service.log'

Write-Host ''
Write-Host '=== Failure-injection summary ==='
$failed = $false
foreach ($r in $results) {
    $ok = ($r.ExitCode -eq 0) -and $r.RanTests
    if (-not $ok) { $failed = $true }
    $status = if ($ok) { 'PASS' } else { 'FAIL' }
    Write-Host ("{0}  {1}  {2}" -f $status, $r.Part, $r.Summary)
}
if (-not $env:OPSPILOT_TEST_SQL_CONNECTION) {
    Write-Host 'Note: OPSPILOT_TEST_SQL_CONNECTION is not set, so the SQL Server tests above were skipped.'
}
Write-Host "Logs and trx: $out"
if ($failed) { exit 1 }
exit 0
