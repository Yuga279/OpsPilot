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
