# Compatibility launcher for clients registered to the original source path.
& (Join-Path $PSScriptRoot 'runtime/run-mcp.ps1') @args
exit $LASTEXITCODE
