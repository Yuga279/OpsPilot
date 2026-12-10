[CmdletBinding()]
param(
    [string]$EnvFile = $(Join-Path $PSScriptRoot "..\ai-platform\rag-service\.env")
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
    "GEMINI_API_KEY",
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

$controlHeaders = @{
    "Api-Key" = $values.PINECONE_API_KEY
    "X-Pinecone-Api-Version" = "2026-07"
}
$index = Invoke-RestMethod `
    -Uri "https://api.pinecone.io/indexes/$($values.PINECONE_INDEX_NAME)" `
    -Headers $controlHeaders `
    -TimeoutSec 30
$embeddingField = $index.schema.fields.embedding
if ($embeddingField.type -ne "dense_vector" -or
    [int]$embeddingField.dimension -ne $dimension -or
    $embeddingField.metric -ne "cosine") {
    throw "Pinecone index schema does not match the configured dense-vector identity."
}
if (-not $index.status.ready) {
    throw "Pinecone index is not ready."
}

Write-Output "Pinecone index: $($index.name)"
Write-Output "Pinecone dimension: $($embeddingField.dimension)"
Write-Output "Pinecone metric: $($embeddingField.metric)"
Write-Output "Pinecone state: $($index.status.state)"
Write-Output "Embedding identity: $activeIdentity"

$geminiUrl = "https://generativelanguage.googleapis.com/v1beta/models/$($values.GEMINI_EMBEDDING_MODEL):embedContent"
$geminiBody = @{
    content = @{ parts = @(@{ text = "OpsPilot embedding identity validation" }) }
    taskType = "RETRIEVAL_QUERY"
    outputDimensionality = $dimension
} | ConvertTo-Json -Depth 5 -Compress
$embedding = Invoke-RestMethod `
    -Uri $geminiUrl `
    -Method Post `
    -Headers @{ "x-goog-api-key" = $values.GEMINI_API_KEY } `
    -ContentType "application/json" `
    -Body $geminiBody `
    -TimeoutSec 30
$embeddingValues = @($embedding.embedding.values)
if ($embeddingValues.Count -ne $dimension) {
    throw "Gemini returned $($embeddingValues.Count) dimensions; expected $dimension."
}
Write-Output "Gemini embedding dimension: $($embeddingValues.Count)"

$dataHost = "https://$($index.host)"
$testId = "opspilot-ci-roundtrip-$([Guid]::NewGuid().ToString('N'))"
$upsertBody = @{
    documents = @(
        @{
            _id = $testId
            embedding = $embeddingValues
            test = "true"
        }
    )
} | ConvertTo-Json -Depth 6 -Compress
$deleteBody = @{ ids = @($testId) } | ConvertTo-Json -Compress
$upsertAttempted = $false

try {
    $upsertAttempted = $true
    Invoke-RestMethod `
        -Uri "$dataHost/namespaces/ci-validation/documents/upsert" `
        -Method Post `
        -Headers @{ "Api-Key" = $values.PINECONE_API_KEY; "X-Pinecone-Api-Version" = "2026-07" } `
        -ContentType "application/json" `
        -Body $upsertBody `
        -TimeoutSec 30 | Out-Null
    Write-Output "Pinecone dense-vector upsert: passed"
}
catch {
    throw "Pinecone dense-vector upsert failed."
}
finally {
    if ($upsertAttempted) {
        try {
            Invoke-RestMethod `
                -Uri "$dataHost/namespaces/ci-validation/documents/delete" `
                -Method Post `
                -Headers @{ "Api-Key" = $values.PINECONE_API_KEY; "X-Pinecone-Api-Version" = "2026-07" } `
                -ContentType "application/json" `
                -Body $deleteBody `
                -TimeoutSec 30 | Out-Null
            Write-Output "Pinecone test document cleanup: passed"
        }
        catch {
            throw "Pinecone test document cleanup failed."
        }
    }
}
