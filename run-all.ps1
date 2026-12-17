$ErrorActionPreference = 'Stop'

$repositoryRoot = $PSScriptRoot
$ports = Import-PowerShellDataFile -Path (Join-Path $repositoryRoot 'config\ports.psd1')
$voltaHome = Join-Path $env:ProgramFiles 'Volta'
$voltaBin = Join-Path $env:LOCALAPPDATA 'Volta\bin'
if (Test-Path -LiteralPath (Join-Path $voltaHome 'volta.exe') -PathType Leaf) {
    $env:Path = "$voltaBin;$voltaHome;$env:Path"
}

$apps = @(
    [pscustomobject]@{
        Name = 'React frontend'
        Directory = 'frontend\opspilot-web'
        Script = 'run.ps1'
        Environment = '.env'
        Url = "http://localhost:$($ports.Frontend)"
    },
    [pscustomobject]@{
        Name = '.NET API'
        Directory = 'backend\OpsPilot.Api'
        Script = 'run.ps1'
        Environment = '.env'
        Url = "http://localhost:$($ports.Api)"
        NoBuild = $true
    },
    [pscustomobject]@{
        Name = '.NET worker'
        Directory = 'backend\OpsPilot.Worker'
        Script = 'run.ps1'
        Environment = '.env'
        Url = "http://localhost:$($ports.Worker)"
        NoBuild = $true
    },
    [pscustomobject]@{
        Name = 'RAG API'
        Directory = 'ai-platform\rag-service'
        Script = 'run.ps1'
        Environment = '.env'
        Url = "http://127.0.0.1:$($ports.Rag)"
    },
    [pscustomobject]@{
        Name = 'Agent Runtime'
        Directory = 'ai-platform\agent-runtime'
        Script = 'run.ps1'
        Environment = '.env'
        Url = "http://127.0.0.1:$($ports.Agent)"
    }
)

$missing = @()
foreach ($app in $apps) {
    $appDirectory = Join-Path $repositoryRoot $app.Directory
    $scriptPath = Join-Path $appDirectory $app.Script
    $environmentPath = Join-Path $appDirectory $app.Environment

    if (-not (Test-Path -LiteralPath $scriptPath -PathType Leaf)) {
        $missing += "Launcher not found: $scriptPath"
    }
    if (-not (Test-Path -LiteralPath $environmentPath -PathType Leaf)) {
        $missing += "Environment file not found: $environmentPath (create it from that app's .env.example and configure it)"
    }
}

foreach ($commandName in @('dotnet', 'node', 'npm', 'uv', 'powershell.exe')) {
    if (-not (Get-Command $commandName -ErrorAction SilentlyContinue)) {
        $missing += "Required command not found: $commandName"
    }
}

$frontendDirectory = Join-Path $repositoryRoot 'frontend\opspilot-web'
$frontendPackage = Get-Content -LiteralPath (Join-Path $frontendDirectory 'package.json') -Raw | ConvertFrom-Json
$expectedNodeVersion = $frontendPackage.volta.node
Push-Location $frontendDirectory
try {
    $actualNodeVersion = $null
    try {
        $actualNodeVersion = (& node --version 2>$null | Out-String).Trim()
    }
    catch {
        $actualNodeVersion = $null
    }
    if ($LASTEXITCODE -ne 0 -or $actualNodeVersion -ne "v$expectedNodeVersion") {
        $missing += "Frontend requires Node.js $expectedNodeVersion from package.json; detected '$actualNodeVersion'. Install Volta or the pinned Node.js version."
    }

    $npmVersion = $null
    try {
        $npmVersion = (& npm --version 2>$null | Out-String).Trim()
    }
    catch {
        $npmVersion = $null
    }
    if ($LASTEXITCODE -ne 0 -or $npmVersion -notmatch '^\d+\.' -or [int]($npmVersion -split '\.')[0] -lt 7) {
        $missing += 'A working npm version 7 or newer is required for the frontend.'
    }
}
finally {
    Pop-Location
}

if ($missing.Count -gt 0) {
    throw "Cannot start all OpsPilot applications:`n - $($missing -join "`n - ")"
}

Push-Location $repositoryRoot
try {
    dotnet build '.\backend\OpsPilot.sln' --configuration Debug
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to build the .NET solution before launching services (exit code $LASTEXITCODE)."
    }
}
finally {
    Pop-Location
}

# Apply pending schema migrations using the API's connection string. Runs in a child process so the
# API's .env values do not leak into this session and from there into the other applications' windows.
# -AllowRemote: the configured database is a hosted PostgreSQL server (e.g. Neon), not a local one.
# -Seed: load the demo tenant and users the sign-in page offers (idempotent; needs no psql).
Write-Host 'Applying database schema migrations and demo seed data...'
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $repositoryRoot 'scripts\Invoke-Migrations.ps1') -NoBuild -AllowRemote -Seed
if ($LASTEXITCODE -ne 0) {
    throw "Database migration failed (exit code $LASTEXITCODE). Check that the PostgreSQL server is reachable and ConnectionStrings__Default in backend\OpsPilot.Api\.env is correct."
}

foreach ($app in $apps) {
    $appDirectory = Join-Path $repositoryRoot $app.Directory
    $scriptPath = Join-Path $appDirectory $app.Script
    # QuickEdit is turned off first: a click in the window would otherwise freeze the service (see the script).
    $launch = "& '{0}'; & '{1}'" -f (Join-Path $repositoryRoot 'scripts\Disable-ConsoleQuickEdit.ps1'), $scriptPath
    if ($app.NoBuild) {
        $launch += ' -NoBuild'
    }
    $arguments = '-NoProfile -NoExit -ExecutionPolicy Bypass -Command "{0}"' -f $launch
    $process = Start-Process `
        -FilePath 'powershell.exe' `
        -ArgumentList $arguments `
        -WorkingDirectory $appDirectory `
        -PassThru

    Write-Host ("Started {0} (PID {1}) - {2}" -f $app.Name, $process.Id, $app.Url)
}

Write-Host 'Each application is running in its own PowerShell window. Close a window or press Ctrl+C there to stop that application.'
Write-Host 'The .NET API and worker require the PostgreSQL database in ConnectionStrings__Default to be reachable.'
