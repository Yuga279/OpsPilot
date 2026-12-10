param(
    [Parameter(Mandatory = $true)]
    [string] $ServiceDirectory,
    [Parameter(Mandatory = $true)]
    [string] $PackageName,
    [Parameter(Mandatory = $true)]
    [string] $AppModule,
    [Parameter(Mandatory = $true)]
    [string] $PortName
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$serviceRoot = Join-Path $repositoryRoot $ServiceDirectory
$environmentFile = Join-Path $serviceRoot '.env'
if (-not (Test-Path -LiteralPath $environmentFile -PathType Leaf)) {
    throw "Service .env not found. Copy the service's .env.example and configure it."
}

$ports = Import-PowerShellDataFile -Path (Join-Path $repositoryRoot 'config\ports.psd1')
if (-not $ports.ContainsKey($PortName)) {
    throw "Unknown service port key: $PortName."
}

$uv = Get-Command uv -ErrorAction Stop
$serviceEnvironment = Join-Path $serviceRoot '.venv'
$python = Join-Path $serviceEnvironment 'Scripts\python.exe'
Remove-Item Env:VIRTUAL_ENV -ErrorAction SilentlyContinue
$env:UV_PROJECT_ENVIRONMENT = $serviceEnvironment
$workspaceRoot = Join-Path $repositoryRoot 'ai-platform'

if ((Test-Path -LiteralPath $serviceEnvironment -PathType Container) -and
    -not (Test-Path -LiteralPath $python -PathType Leaf)) {
    & $uv.Source venv --clear --python 3.12 $serviceEnvironment
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to repair the Python 3.12 environment for $PackageName (exit code $LASTEXITCODE)."
    }
}

Push-Location $workspaceRoot
try {
    & $uv.Source sync --locked --no-dev --package $PackageName
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to sync locked dependencies for $PackageName (exit code $LASTEXITCODE)."
    }

    & $python -m uvicorn $AppModule --host 127.0.0.1 --port $ports[$PortName]
    if ($LASTEXITCODE -ne 0) {
        throw "$PackageName exited with code $LASTEXITCODE."
    }
}
finally {
    Pop-Location
}
