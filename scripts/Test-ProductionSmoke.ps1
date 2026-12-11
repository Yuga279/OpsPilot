param(
    [Parameter(Mandatory = $true)]
    [string] $ApiBaseUrl,
    [string] $SessionCookie = '',
    [switch] $IncludeAuthenticatedMutations
)

$ErrorActionPreference = 'Stop'
$base = $ApiBaseUrl.TrimEnd('/')

function Invoke-Probe {
    param(
        [string] $Method,
        [string] $Url,
        [int[]] $ExpectedStatuses,
        [hashtable] $Headers = @{},
        [string] $Body = $null
    )

    try {
        $params = @{
            Method          = $Method
            Uri             = $Url
            Headers         = $Headers
            UseBasicParsing = $true
        }
        if ($null -ne $Body) {
            $params.ContentType = 'application/json'
            $params.Body = $Body
        }
        $response = Invoke-WebRequest @params
        $status = [int]$response.StatusCode
        $content = $response.Content
    }
    catch {
        $webResponse = $_.Exception.Response
        if ($null -eq $webResponse) {
            throw "Request failed for $Method $Url`: $($_.Exception.Message)"
        }
        $status = [int]$webResponse.StatusCode
        $content = ''
    }

    if ($ExpectedStatuses -notcontains $status) {
        throw "Smoke probe failed: $Method $Url returned HTTP $status (expected: $($ExpectedStatuses -join ', '))."
    }

    return [pscustomobject]@{
        Status  = $status
        Content = $content
    }
}

Write-Host "1. Checking API liveness and readiness on $base..."
Invoke-Probe -Method 'GET' -Url "$base/health/live" -ExpectedStatuses @(200) | Out-Null
Invoke-Probe -Method 'GET' -Url "$base/health/ready" -ExpectedStatuses @(200) | Out-Null

Write-Host '2. Verifying dev-only routes are disabled and protected routes fail closed...'
Invoke-Probe -Method 'POST' -Url "$base/api/dev/sign-in" -ExpectedStatuses @(404) -Body '{"userId":"10000000-0000-0000-0000-000000000001"}' | Out-Null
Invoke-Probe -Method 'GET' -Url "$base/api/incidents" -ExpectedStatuses @(401) | Out-Null
Invoke-Probe -Method 'GET' -Url "$base/api/me" -ExpectedStatuses @(401) | Out-Null

Write-Host '3. Verifying internal API route rejects missing or wrong service tokens...'
Invoke-Probe -Method 'POST' -Url "$base/internal/v1/simulation/evidence" -ExpectedStatuses @(401) `
    -Headers @{ 'Authorization' = 'Bearer invalid-token'; 'X-Service-Name' = 'agent-runtime' } `
    -Body '{"service":"payment-api","operation":"DbPool","window_minutes":60}' | Out-Null

if (-not [string]::IsNullOrWhiteSpace($SessionCookie)) {
    Write-Host '4. Verifying authenticated session, antiforgery, and read path...'
    $authHeaders = @{ 'Cookie' = $SessionCookie }
    Invoke-Probe -Method 'GET' -Url "$base/api/me" -ExpectedStatuses @(200) -Headers $authHeaders | Out-Null
    $af = Invoke-Probe -Method 'GET' -Url "$base/api/auth/antiforgery" -ExpectedStatuses @(200) -Headers $authHeaders
    $token = ($af.Content | ConvertFrom-Json).token
    if ([string]::IsNullOrWhiteSpace($token)) {
        throw 'Antiforgery endpoint returned an empty token.'
    }
    Invoke-Probe -Method 'GET' -Url "$base/api/incidents?page=1&pageSize=5" -ExpectedStatuses @(200) -Headers $authHeaders | Out-Null

    if ($IncludeAuthenticatedMutations) {
        Write-Host '5. Verifying diagnostics outbox ping with antiforgery token...'
        $mutHeaders = @{
            'Cookie'                = $SessionCookie
            'X-OpsPilot-Antiforgery' = $token
        }
        Invoke-Probe -Method 'POST' -Url "$base/api/diagnostics/ping" -ExpectedStatuses @(200) -Headers $mutHeaders | Out-Null
    }
}

Write-Host 'Production smoke verification succeeded.'
