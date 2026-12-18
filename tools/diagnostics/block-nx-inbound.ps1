# Run in an administrator PowerShell only when local-only NX use is intended.
# Adds one restrictive inbound TCP rule; no port is opened and no existing rule
# is changed. MCP stdio, local Windows IPC and NX outbound connections remain.
param(
    [string]$NxExe = (Join-Path $env:UGII_BASE_DIR 'NXBIN\ugraf.exe')
)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'This narrow firewall rule requires an administrator PowerShell. No firewall change was made.'
}
if (-not (Test-Path -LiteralPath $NxExe -PathType Leaf)) {
    throw 'The supplied installed NX executable does not exist.'
}
$nxPath = (Resolve-Path -LiteralPath $NxExe).Path
if ([IO.Path]::GetFileName($nxPath) -ne 'ugraf.exe') {
    throw 'This script only supports the installed ugraf.exe program.'
}

$rulePrefix = 'nx-sketch-mcp-local-only-ugraf'
$rules = @(Get-NetFirewallRule -Name "$rulePrefix*" -ErrorAction SilentlyContinue)
$rule = $rules | Where-Object { [string]($_ | Get-NetFirewallApplicationFilter).Program -ieq $nxPath } | Select-Object -First 1
if ($null -ne $rule) {
    $port = $rule | Get-NetFirewallPortFilter
    if ($rule.Direction -ne 'Inbound' -or $rule.Action -ne 'Block' -or
        $rule.Enabled -ne 'True' -or $rule.Profile -ne 'Any' -or
        $port.Protocol -ne 'TCP') {
        throw 'The existing rule for the selected executable has different settings.'
    }
} else {
    $ruleName = "$rulePrefix-$([guid]::NewGuid().ToString('N'))"
    $rule = New-NetFirewallRule -Name $ruleName -DisplayName 'nx-sketch-mcp: NX local-only inbound TCP' `
        -Description 'Block remote inbound TCP to NX for local-only use; nx-sketch-mcp uses stdio and Windows IPC.' `
        -Program $nxPath -Protocol TCP -Direction Inbound -Action Block -Enabled True -Profile Any
}

[pscustomobject]@{
    RuleName = [string]$rule.Name
    Program = $nxPath
    Direction = [string]$rule.Direction
    Action = [string]$rule.Action
    Profile = [string]$rule.Profile
    Enabled = [string]$rule.Enabled
    RemoveCommand = "Remove-NetFirewallRule -Name $($rule.Name)"
} | ConvertTo-Json
