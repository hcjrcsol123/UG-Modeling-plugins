param(
    [Parameter(Mandatory = $true)]
    [string] $Config
)

$ErrorActionPreference = 'Stop'
$launcher = Join-Path $PSScriptRoot 'mcp_stdio.py'
if (-not (Test-Path -LiteralPath $launcher -PathType Leaf)) {
    throw "MCP launcher was not found: $launcher"
}
$configPath = (Resolve-Path -LiteralPath $Config).Path

function Resolve-SupportedPython {
    $probe = 'import sys; sys.exit(0 if sys.version_info >= (3, 11) and sys.maxsize > 2**32 else 1)'
    $prevErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        foreach ($cmd in @(Get-Command python.exe -CommandType Application -All -ErrorAction SilentlyContinue)) {
            if (-not $cmd -or [string]::IsNullOrWhiteSpace($cmd.Source)) { continue }
            $global:LASTEXITCODE = 1
            try { $null = & $cmd.Source -I -B -c $probe 2>$null } catch { continue }
            if ($LASTEXITCODE -eq 0) { return @{ Exe = $cmd.Source; Args = @() } }
        }
        $py = Get-Command py.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($py -and -not [string]::IsNullOrWhiteSpace($py.Source)) {
            $global:LASTEXITCODE = 1
            try { $null = & $py.Source -3 -I -B -c $probe 2>$null } catch {}
            if ($LASTEXITCODE -eq 0) { return @{ Exe = $py.Source; Args = @('-3') } }
        }
    } finally {
        $ErrorActionPreference = $prevErrorAction
    }
    throw '64-bit Python >= 3.11 is required (via python.exe on PATH or py.exe -3).'
}
$python = Resolve-SupportedPython
$pythonArgs = @($python.Args)
& $python.Exe @pythonArgs -I -B $launcher --config $configPath
exit $LASTEXITCODE
