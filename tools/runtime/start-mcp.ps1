#requires -Version 7.0
# Stable STDIO entry point in <installation>/app/tools.
$ErrorActionPreference = 'Stop'
$installRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$metadata = Get-Content -Raw -Encoding utf8 -LiteralPath (Join-Path $installRoot 'installation.json') | ConvertFrom-Json
$configPath = [string]$metadata.mcp_config
if ([string]::IsNullOrWhiteSpace($configPath)) {
    $configPath = Join-Path $installRoot 'mcp-config.json'
}
$python = (Get-Command python.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
& $python -I -B (Join-Path $PSScriptRoot 'mcp_stdio.py') --config $configPath
exit $LASTEXITCODE
