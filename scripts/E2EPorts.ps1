# Test ports for the end-to-end stack (ADR 0015); separate from config/ports.psd1 so a running dev stack is untouched.
$E2E = @{
    Frontend = 5183
    Api = 5280
    Worker = 5111
    Rag = 8011
    Agent = 8012
}
$E2E.FrontendUrl = "http://localhost:$($E2E.Frontend)"
$E2E.ApiUrl = "http://localhost:$($E2E.Api)"
$E2E.WorkerUrl = "http://localhost:$($E2E.Worker)"
$E2E.RagUrl = "http://127.0.0.1:$($E2E.Rag)"
$E2E.AgentUrl = "http://127.0.0.1:$($E2E.Agent)"

# sqlcmd is on PATH on Windows; on Linux runners the Microsoft package installs it under /opt/mssql-tools*/bin.
function Add-SqlcmdToPath {
    if (Get-Command sqlcmd -ErrorAction SilentlyContinue) { return }
    foreach ($dir in '/opt/mssql-tools18/bin', '/opt/mssql-tools/bin') {
        if (Test-Path (Join-Path $dir 'sqlcmd')) {
            $env:PATH = $dir + [IO.Path]::PathSeparator + $env:PATH
            return
        }
    }
    throw 'sqlcmd was not found. Install mssql-tools18 (or go-sqlcmd) and put it on PATH.'
}
