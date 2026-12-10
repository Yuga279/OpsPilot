[CmdletBinding()]
param(
    [string]$EnvFile = $(Join-Path $PSScriptRoot "..\ai-platform\rag-service\.env"),
    [int]$WaitSeconds = 300
)

$ErrorActionPreference = "Stop"
$values = @{}
Get-Content $EnvFile | ForEach-Object {
    if ($_ -match '^([^=]+)=(.*)$') {
        $values[$Matches[1]] = $Matches[2]
    }
}

$required = @(
    "PINECONE_API_KEY",
    "PINECONE_INDEX_NAME",
    "PINECONE_INDEX_EMBEDDING_IDENTITY",
    "GEMINI_EMBEDDING_MODEL",
    "EMBEDDING_DIMENSION"
)
if ($required | Where-Object { -not $values[$_] }) {
    throw "Pinecone and Gemini identity settings must be configured."
}

$dimension = [int]$values.EMBEDDING_DIMENSION
$activeIdentity = "gemini/$($values.GEMINI_EMBEDDING_MODEL)/$dimension/$($values.EMBEDDING_CONFIG_VERSION)"
if ($activeIdentity -ne $values.PINECONE_INDEX_EMBEDDING_IDENTITY) {
    throw "Configured Gemini and Pinecone embedding identities do not match."
}

$headers = @{
    "Api-Key" = $values.PINECONE_API_KEY
    "X-Pinecone-Api-Version" = "2026-07"
}
$indexUri = "https://api.pinecone.io/indexes/$($values.PINECONE_INDEX_NAME)"
$index = $null
try {
    $index = Invoke-RestMethod -Uri $indexUri -Headers $headers -TimeoutSec 30
}
catch {
    $statusCode = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 0 }
    if ($statusCode -ne 404) {
        throw "Unable to describe the configured Pinecone index."
    }
}

if ($null -eq $index) {
    $body = @{
        name = $values.PINECONE_INDEX_NAME
        deployment = @{
            deployment_type = "managed"
            cloud = "aws"
            region = "us-east-1"
        }
        schema = @{
            fields = @{
                embedding = @{
                    type = "dense_vector"
                    dimension = $dimension
                    metric = "cosine"
                }
            }
        }
        read_capacity = @{ mode = "OnDemand" }
    } | ConvertTo-Json -Depth 8 -Compress

    try {
        Invoke-RestMethod `
            -Uri "https://api.pinecone.io/indexes" `
            -Method Post `
            -Headers $headers `
            -ContentType "application/json" `
            -Body $body `
            -TimeoutSec 30 | Out-Null
    }
    catch {
        throw "Pinecone index creation failed; the existing index was not modified."
    }

    $deadline = [DateTime]::UtcNow.AddSeconds($WaitSeconds)
    do {
        Start-Sleep -Seconds 5
        $index = Invoke-RestMethod -Uri $indexUri -Headers $headers -TimeoutSec 30
    } while (-not $index.status.ready -and [DateTime]::UtcNow -lt $deadline)
}

$embeddingField = $index.schema.fields.embedding
if ($embeddingField.type -ne "dense_vector" -or
    [int]$embeddingField.dimension -ne $dimension -or
    $embeddingField.metric -ne "cosine") {
    throw "Existing Pinecone index schema differs from the requested identity; it was not modified."
}
if (-not $index.status.ready) {
    throw "Pinecone index did not become ready within $WaitSeconds seconds."
}

Write-Output "Pinecone index is ready: $($index.name)"
Write-Output "Dimension: $($embeddingField.dimension); metric: $($embeddingField.metric)"
Write-Output "Embedding identity: $activeIdentity"
