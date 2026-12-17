<#
.SYNOPSIS
Starts the five OpsPilot apps on test ports against a disposable database, for the end-to-end and Playwright
suites (ADR 0015). Works on Windows (a local PostgreSQL server) and in CI on Linux (a PostgreSQL container).
The server comes from PGHOST, PGPORT, PGUSER and PGPASSWORD (see PostgresTools.ps1); psql is used only to create
and drop the database.

.DESCRIPTION
1. Creates a new database (default opspilot_e2e_<random>), applies the migrations and seeds the demo data.
2. Builds the .NET solution, then starts the API, worker, RAG API, Agent Runtime and frontend with test
   environment variables only. The Python services run their test-only fake model, fake embedder and in-memory
   vector store, so no provider key or network access is needed. Fault injection and fakes refuse to start
   outside Development and test.
3. Waits until every app answers its health endpoint, and writes .e2e/stack.json (PIDs, URLs, database name)
   for Stop-E2EStack.ps1. Logs go to .e2e/logs/.

The developer's own .env files are not used for the .NET apps or the frontend. The Python services still read
their .env file if one exists, but every setting this script passes as an environment variable takes precedence.

.EXAMPLE
$env:PGPASSWORD = '...'; pwsh scripts/Start-E2EStack.ps1
#>
param(
    [ValidatePattern('^[a-z_][a-z0-9_]{0,62}$')]
    [string] $Database = ("opspilot_e2e_" + [guid]::NewGuid().ToString('N').Substring(0, 8)),
    [string] $Psql,
    [int] $TimeoutSeconds = 180,
    [switch] $NoBuild
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$state = Join-Path $root '.e2e'
$logs = Join-Path $state 'logs'
New-Item -ItemType Directory -Force -Path $logs, (Join-Path $state 'documents') | Out-Null
. (Join-Path $PSScriptRoot 'E2EPorts.ps1')
. (Join-Path $PSScriptRoot 'PostgresTools.ps1')

# ---- database ----
$psqlPath = Resolve-Psql -Psql $Psql
$settings = Get-PostgresSettings -Database $Database
Invoke-Psql -Psql $psqlPath -Database 'postgres' -Sql "CREATE DATABASE $Database;" | Out-Null
$connection = Get-NpgsqlConnectionString -Settings $settings

$configuration = 'Release'
if (-not $NoBuild) {
    & dotnet build (Join-Path $root 'backend/OpsPilot.sln') --configuration $configuration --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed.' }
}
& dotnet run --project (Join-Path $root 'backend/OpsPilot.Migrations/OpsPilot.Migrations.csproj') --configuration $configuration --no-build -- `
    --connection $connection --seed (Join-Path $root 'infrastructure/seed/development-data.sql')
if ($LASTEXITCODE -ne 0) { throw 'Migrations or seeding failed.' }

# ---- shared test secrets (test-only values, never used anywhere else) ----
$tokens = @{
    ApiToRag     = 'e2e-api-to-rag-token'
    WorkerToRag  = 'e2e-worker-to-rag-token'
    WorkerToAgent = 'e2e-worker-to-agent-token'
    AgentToRag   = 'e2e-agent-to-rag-token'
    AgentToApi   = 'e2e-agent-to-api-token'
}
$documents = Join-Path $state 'documents'
$common = @{ ConnectionStrings__Default = $connection; DocumentStorage__Provider = 'LocalDisk'; DocumentStorage__Root = $documents; Metrics__Enabled = 'true' }

$apps = @(
    @{ Name = 'api'; Health = "$($E2E.ApiUrl)/health/ready"; WorkingDirectory = $root
       Command = 'dotnet'; Arguments = @("backend/OpsPilot.Api/bin/$configuration/net10.0/OpsPilot.Api.dll")
       Environment = $common + @{
           ASPNETCORE_ENVIRONMENT = 'Development'; ASPNETCORE_URLS = $E2E.ApiUrl; Frontend__Origin = $E2E.FrontendUrl
           DevAuth__Enabled = 'true'; RAG_SERVICE_URL = $E2E.RagUrl; DOTNET_API_TO_RAG_TOKEN = $tokens.ApiToRag
           AGENT_RUNTIME_TO_API_TOKEN = $tokens.AgentToApi; InvestigationStart__PermitsPerMinute = '100' } },
    @{ Name = 'worker'; Health = "$($E2E.WorkerUrl)/health/ready"; WorkingDirectory = $root
       Command = 'dotnet'; Arguments = @("backend/OpsPilot.Worker/bin/$configuration/net10.0/OpsPilot.Worker.dll")
       Environment = $common + @{
           ASPNETCORE_ENVIRONMENT = 'Development'; DOTNET_ENVIRONMENT = 'Development'; ASPNETCORE_URLS = $E2E.WorkerUrl
           RAG_SERVICE_URL = $E2E.RagUrl; AGENT_RUNTIME_URL = $E2E.AgentUrl
           DOTNET_WORKER_TO_AGENT_TOKEN = $tokens.WorkerToAgent; DOTNET_WORKER_TO_RAG_TOKEN = $tokens.WorkerToRag
           Remediation__SettleSeconds = '2'; Remediation__ExpiryScanSeconds = '5' } },
    @{ Name = 'rag'; Health = "$($E2E.RagUrl)/health/live"; WorkingDirectory = (Join-Path $root 'ai-platform')
       Command = 'uv'; Arguments = @('run', '--locked', '--package', 'opspilot-rag-service', 'python', '-m', 'uvicorn', 'opspilot_rag.main:app', '--host', '127.0.0.1', '--port', "$($E2E.Rag)")
       Environment = @{
           ENVIRONMENT = 'test'; METRICS_ENABLED = 'true'; EMBEDDING_PROVIDER = 'fake'; VECTOR_STORE = 'memory'
           EMBEDDING_DIMENSION = '768'; EMBEDDING_CONFIG_VERSION = 'v1'
           PINECONE_INDEX_NAME = 'e2e-in-memory'; PINECONE_INDEX_EMBEDDING_IDENTITY = 'fake/hashing/768/v1'
           AGENT_RUNTIME_TO_RAG_TOKEN = $tokens.AgentToRag; DOTNET_WORKER_TO_RAG_TOKEN = $tokens.WorkerToRag; DOTNET_API_TO_RAG_TOKEN = $tokens.ApiToRag } },
    @{ Name = 'agent'; Health = "$($E2E.AgentUrl)/health/live"; WorkingDirectory = (Join-Path $root 'ai-platform')
       Command = 'uv'; Arguments = @('run', '--locked', '--package', 'opspilot-agent-runtime', 'python', '-m', 'uvicorn', 'opspilot_agent.main:app', '--host', '127.0.0.1', '--port', "$($E2E.Agent)")
       Environment = @{
           ENVIRONMENT = 'test'; METRICS_ENABLED = 'true'; MODEL_PROVIDER = 'fake'
           RAG_SERVICE_URL = $E2E.RagUrl; AGENT_RUNTIME_TO_RAG_TOKEN = $tokens.AgentToRag
           DOTNET_WORKER_TO_AGENT_TOKEN = $tokens.WorkerToAgent; DOTNET_API_URL = $E2E.ApiUrl; AGENT_RUNTIME_TO_API_TOKEN = $tokens.AgentToApi
           CHECKPOINT_DB_PATH = (Join-Path $state 'checkpoints.sqlite') } },
    @{ Name = 'frontend'; Health = "$($E2E.FrontendUrl)/healthz"; WorkingDirectory = (Join-Path $root 'frontend/opspilot-web')
       Command = 'npx'; Arguments = @('vite', '--host', 'localhost', '--port', "$($E2E.Frontend)", '--strictPort')
       Environment = @{ VITE_API_BASE_URL = $E2E.ApiUrl; VITE_AUTH_MODE = 'development' } }
)

$started = @()
foreach ($app in $apps) {
    $saved = @{}
    foreach ($key in $app.Environment.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, [string]$app.Environment[$key])
    }
    try {
        $command = (Get-Command $app.Command -ErrorAction Stop).Source
        $process = Start-Process -FilePath $command -ArgumentList $app.Arguments -WorkingDirectory $app.WorkingDirectory `
            -RedirectStandardOutput (Join-Path $logs "$($app.Name).out.log") -RedirectStandardError (Join-Path $logs "$($app.Name).err.log") `
            -PassThru -NoNewWindow
        $started += [pscustomobject]@{ Name = $app.Name; Pid = $process.Id; Health = $app.Health }
    }
    finally {
        foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    }
}

[pscustomobject]@{ Database = $Database; PgHost = $settings.Host; PgPort = $settings.Port; PgUser = $settings.Username; Apps = $started; Urls = $E2E } |
    ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $state 'stack.json') -Encoding utf8

$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
foreach ($app in $started) {
    while ($true) {
        try {
            $response = Invoke-WebRequest -Uri $app.Health -UseBasicParsing -TimeoutSec 5
            if ($response.StatusCode -eq 200) { Write-Host "$($app.Name) is up ($($app.Health))"; break }
        }
        catch { }
        if (-not (Get-Process -Id $app.Pid -ErrorAction SilentlyContinue)) {
            Get-Content (Join-Path $logs "$($app.Name).err.log") -Tail 40 -ErrorAction SilentlyContinue
            throw "$($app.Name) exited during start. See .e2e/logs/$($app.Name).*.log."
        }
        if ((Get-Date) -gt $deadline) { throw "$($app.Name) did not become healthy within $TimeoutSeconds s ($($app.Health))." }
        Start-Sleep -Seconds 2
    }
}
Write-Host "E2E stack ready on database $Database. Frontend: $($E2E.FrontendUrl)"
