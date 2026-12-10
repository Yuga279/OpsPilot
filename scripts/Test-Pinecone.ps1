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

if (-not $values.PINECONE_API_KEY -or -not $values.PINECONE_INDEX_NAME) {
    throw "PINECONE_API_KEY and PINECONE_INDEX_NAME must be configured."
}

$headers = @{
    "Api-Key" = $values.PINECONE_API_KEY
    "X-Pinecone-Api-Version" = "2026-07"
}

$index = Invoke-RestMethod `
    -Uri "https://api.pinecone.io/indexes/$($values.PINECONE_INDEX_NAME)" `
    -Headers $headers `
    -TimeoutSec 30

Write-Output "Pinecone index: $($index.name)"
Write-Output "Pinecone dimension: $($index.dimension)"
Write-Output "Pinecone metric: $($index.metric)"
Write-Output "Pinecone state: $($index.status.state)"

$geminiDimension = $null
if ($values.GEMINI_API_KEY -and $values.GEMINI_EMBEDDING_MODEL) {
    try {
        $geminiUrl = "https://generativelanguage.googleapis.com/v1beta/models/$($values.GEMINI_EMBEDDING_MODEL):embedContent?key=$($values.GEMINI_API_KEY)"
        $geminiBody = @{
            model = "models/$($values.GEMINI_EMBEDDING_MODEL)"
            content = @{ parts = @(@{ text = "OpsPilot embedding identity validation" }) }
        } | ConvertTo-Json -Depth 5 -Compress
        $embedding = Invoke-RestMethod `
            -Uri $geminiUrl `
            -Method Post `
            -ContentType "application/json" `
            -Body $geminiBody `
            -TimeoutSec 30
        $geminiDimension = @($embedding.embedding.values).Count
        Write-Output "Gemini embedding dimension: $geminiDimension"
        if ($geminiDimension -ne $index.dimension) {
            Write-Warning "Embedding identity mismatch: Gemini=$geminiDimension, Pinecone=$($index.dimension). Do not index traffic until a matching index is selected."
        }
    }
    catch {
        Write-Warning "Gemini embedding validation failed: $($_.Exception.Message)"
    }
}

$dataHost = "https://$($index.host)"
$upsertBody = @{
    documents = @(
        @{
            _id = "opspilot-ci-roundtrip"
            chunk_text = "OpsPilot Pinecone live round-trip validation"
            test = "true"
        }
    )
} | ConvertTo-Json -Depth 6 -Compress
$upsertFile = Join-Path $env:TEMP "opspilot-pinecone-upsert.json"
$deleteFile = Join-Path $env:TEMP "opspilot-pinecone-delete.json"
$upsertResponseFile = Join-Path $env:TEMP "opspilot-pinecone-upsert-response.txt"
$deleteResponseFile = Join-Path $env:TEMP "opspilot-pinecone-delete-response.txt"
[IO.File]::WriteAllText($upsertFile, $upsertBody, [Text.UTF8Encoding]::new($false))

try {
    $upsertStatus = curl.exe -sS -o $upsertResponseFile -w "%{http_code}" -X POST `
        "$dataHost/namespaces/ci-validation/documents/upsert" `
        -H "Api-Key: $($values.PINECONE_API_KEY)" `
        -H "X-Pinecone-Api-Version: 2026-07" `
        -H "Content-Type: application/json" `
        --data-binary "@$upsertFile"

    if ($upsertStatus -notin @("200", "201", "202", "204")) {
        $upsertResponse = Get-Content $upsertResponseFile -Raw
        throw "Pinecone upsert test failed with HTTP ${upsertStatus}:`n$upsertResponse"
    }
    Write-Output "Pinecone documents upsert: passed"

    $deleteBody = @{ ids = @("opspilot-ci-roundtrip") } | ConvertTo-Json -Compress
    [IO.File]::WriteAllText($deleteFile, $deleteBody, [Text.UTF8Encoding]::new($false))
    $deleteStatus = curl.exe -sS -o $deleteResponseFile -w "%{http_code}" -X POST `
        "$dataHost/namespaces/ci-validation/documents/delete" `
        -H "Api-Key: $($values.PINECONE_API_KEY)" `
        -H "X-Pinecone-Api-Version: 2026-07" `
        -H "Content-Type: application/json" `
        --data-binary "@$deleteFile"

    if ($deleteStatus -notin @("200", "201", "202", "204")) {
        $deleteResponse = Get-Content $deleteResponseFile -Raw
        throw "Pinecone cleanup test failed with HTTP ${deleteStatus}:`n$deleteResponse"
    }
    Write-Output "Pinecone documents cleanup: passed"
}
finally {
    Remove-Item $upsertFile, $deleteFile, $upsertResponseFile, $deleteResponseFile -Force -ErrorAction SilentlyContinue
}
