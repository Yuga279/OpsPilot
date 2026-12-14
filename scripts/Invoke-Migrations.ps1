param(
    [switch]$NoBuild
)

# Applies pending schema migrations (infrastructure\sql) to the database named by
# ConnectionStrings__Default in backend\OpsPilot.Api\.env, using OpsPilot.Migrations.

$ErrorActionPreference = 'Stop'

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $PSScriptRoot 'Import-EnvironmentFile.ps1')
Import-OpsPilotEnvironmentFile -Path (Join-Path $repositoryRoot 'backend\OpsPilot.Api\.env')

$runArguments = @('--project', (Join-Path $repositoryRoot 'backend\OpsPilot.Migrations\OpsPilot.Migrations.csproj'))
if ($NoBuild) {
    $runArguments += '--no-build'
}
dotnet run @runArguments
exit $LASTEXITCODE
