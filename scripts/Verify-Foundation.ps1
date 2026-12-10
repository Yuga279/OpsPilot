$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$ports = Import-PowerShellDataFile -Path (Join-Path $repositoryRoot 'config\ports.psd1')

$checks = @(
    @{ Name = 'React frontend'; Uri = "http://localhost:$($ports.Frontend)/healthz" },
    @{ Name = '.NET API'; Uri = "http://localhost:$($ports.Api)/health/live" },
    @{ Name = '.NET API SQL readiness'; Uri = "http://localhost:$($ports.Api)/health/ready" },
    @{ Name = '.NET worker'; Uri = "http://localhost:$($ports.Worker)/health/live" },
    @{ Name = '.NET worker SQL readiness'; Uri = "http://localhost:$($ports.Worker)/health/ready" },
    @{ Name = 'RAG API'; Uri = "http://127.0.0.1:$($ports.Rag)/health/live" },
    @{ Name = 'Agent Runtime'; Uri = "http://127.0.0.1:$($ports.Agent)/health/live" }
)

$failed = @()
foreach ($check in $checks) {
    try {
        $response = Invoke-WebRequest -Uri $check.Uri -Method Get -UseBasicParsing -TimeoutSec 5
        if ($response.StatusCode -ne 200) {
            $failed += "$($check.Name): HTTP $($response.StatusCode)"
        }
        else {
            Write-Output "$($check.Name): healthy"
        }
    }
    catch {
        $failed += "$($check.Name): $($_.Exception.Message)"
    }
}

if ($failed.Count -gt 0) {
    throw "Foundation health checks failed:`n$($failed -join "`n")"
}
