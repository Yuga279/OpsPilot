$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
& (Join-Path $repositoryRoot 'scripts\Start-PythonService.ps1') `
    -ServiceDirectory 'ai-platform\agent-runtime' `
    -PackageName 'opspilot-agent-runtime' `
    -AppModule 'opspilot_agent.main:app' `
    -PortName 'Agent'
exit $LASTEXITCODE
