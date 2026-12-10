$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot '.env'))) {
    throw "Frontend .env not found. Copy .env.example to .env first."
}

$voltaHome = Join-Path $env:ProgramFiles 'Volta'
$voltaBin = Join-Path $env:LOCALAPPDATA 'Volta\bin'
if (Test-Path -LiteralPath (Join-Path $voltaHome 'volta.exe') -PathType Leaf) {
    $env:Path = "$voltaBin;$voltaHome;$env:Path"
}

$viteEntryPoint = Join-Path $PSScriptRoot 'node_modules\vite\bin\vite.js'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$ports = Import-PowerShellDataFile -Path (Join-Path $repositoryRoot 'config\ports.psd1')
if (-not (Test-Path -LiteralPath $viteEntryPoint -PathType Leaf)) {
    Push-Location $PSScriptRoot
    try {
        npm ci
        if ($LASTEXITCODE -ne 0) {
            throw "Frontend dependency installation failed (exit code $LASTEXITCODE)."
        }
    }
    finally {
        Pop-Location
    }
}

Push-Location $PSScriptRoot
try {
    npm run dev -- --host localhost --port $ports.Frontend
    if ($LASTEXITCODE -ne 0) {
        throw "Frontend dev server exited with code $LASTEXITCODE."
    }
}
finally {
    Pop-Location
}
