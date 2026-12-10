param(
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
. (Join-Path $repositoryRoot 'scripts\Import-EnvironmentFile.ps1')
Import-OpsPilotEnvironmentFile -Path (Join-Path $PSScriptRoot '.env')
$ports = Import-PowerShellDataFile -Path (Join-Path $repositoryRoot 'config\ports.psd1')
if (-not $env:ASPNETCORE_URLS) {
    $env:ASPNETCORE_URLS = "http://localhost:$($ports.Worker)"
}

Push-Location $repositoryRoot
try {
    $runArguments = @('--project', '.\backend\OpsPilot.Worker\OpsPilot.Worker.csproj', '--no-launch-profile')
    if ($NoBuild) {
        $runArguments += '--no-build'
    }
    dotnet run @runArguments
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}
finally {
    Pop-Location
}
