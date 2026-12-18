# Compatibility entry point used by existing installations bound to this source tree.
& (Join-Path $PSScriptRoot 'diagnostics/verify-nx-local-network.ps1') @args
exit $LASTEXITCODE
