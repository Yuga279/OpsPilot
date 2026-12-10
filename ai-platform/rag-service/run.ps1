$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
& (Join-Path $repositoryRoot 'scripts\Start-PythonService.ps1') `
    -ServiceDirectory 'ai-platform\rag-service' `
    -PackageName 'opspilot-rag-service' `
    -AppModule 'opspilot_rag.main:app' `
    -PortName 'Rag'
exit $LASTEXITCODE
