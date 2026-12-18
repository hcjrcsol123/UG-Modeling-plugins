# Read-only effective firewall and optional dedicated NX listener capture.
param(
    [string]$OutputPath = '',
    [Parameter(Mandatory=$true)][string]$NxExe,
    [int]$NxPid = 0
)
$ErrorActionPreference = 'Stop'
if ($OutputPath -and (Test-Path -LiteralPath $OutputPath)) { throw 'Refusing to overwrite network evidence.' }
$profiles = @()
$connections = @()
$ruleReport = $null
$listeners = @()
$status = 'unconfirmed'
$reason = 'The effective firewall policy could not be read or evaluated.'
$nextStep = 'Check the NX executable path and Windows firewall access; ask the network administrator to inspect the effective policy.'
$errorId = ''
try {
    $nxPath = (Resolve-Path -LiteralPath $NxExe).Path
    $profiles = @(Get-NetFirewallProfile -PolicyStore ActiveStore)
    $connections = @(Get-NetConnectionProfile)
    # The same host can have a dedicated rule for each installed NX executable.
    $rules = @(Get-NetFirewallRule -PolicyStore ActiveStore -Name 'nx-sketch-mcp-local-only-ugraf*')
    $rule = $rules | Where-Object { [string]($_ | Get-NetFirewallApplicationFilter).Program -ieq $nxPath } | Select-Object -First 1
    if (-not $rule) {
        $status = 'not_configured'
        throw 'No nx-sketch-mcp inbound rule applies to the selected executable.'
    }
    $app = $rule | Get-NetFirewallApplicationFilter
    $port = $rule | Get-NetFirewallPortFilter
    $address = $rule | Get-NetFirewallAddressFilter
    $ruleReport = @{name=[string]$rule.Name; enabled=[string]$rule.Enabled; action=[string]$rule.Action;
        direction=[string]$rule.Direction; profile=[string]$rule.Profile; program=[string]$app.Program;
        policy_store_source_type=[string]$rule.PolicyStoreSourceType;
        enforcement_status=@($rule.EnforcementStatus | ForEach-Object { [string]$_ });
        protocol=[string]$port.Protocol; local_port=[string]$port.LocalPort; remote_port=[string]$port.RemotePort;
        local_address=[string]$address.LocalAddress; remote_address=[string]$address.RemoteAddress}
    $activeNames = @($connections | ForEach-Object {
        if ([string]$_.NetworkCategory -eq 'DomainAuthenticated') { 'Domain' } else { [string]$_.NetworkCategory }
    } | Select-Object -Unique)
    $activeProfiles = @($profiles | Where-Object { [string]$_.Name -in $activeNames })
    $enforcement = @($rule.EnforcementStatus | ForEach-Object { [string]$_ })
    $sourceType = [string]$rule.PolicyStoreSourceType
    $ruleValues = @($rule.Enabled, $rule.Direction, $rule.Action, $rule.Profile, $app.Program,
        $port.Protocol, $port.LocalPort, $port.RemotePort, $address.LocalAddress, $address.RemoteAddress)
    $missingValues = @($ruleValues | Where-Object { [string]::IsNullOrWhiteSpace([string]$_) }).Count -gt 0
    $disabledProfile = @($activeProfiles | Where-Object { [string]$_.Enabled -eq 'False' }).Count -gt 0
    $knownMismatch = -not $missingValues -and (
        [string]$rule.Enabled -ne 'True' -or [string]$rule.Direction -ne 'Inbound' -or
        [string]$rule.Action -ne 'Block' -or [string]$rule.Profile -ne 'Any' -or
        [string]$app.Program -ne $nxPath -or [string]$port.Protocol -ne 'TCP' -or
        [string]$port.LocalPort -ne 'Any' -or [string]$port.RemotePort -ne 'Any' -or
        [string]$address.LocalAddress -ne 'Any' -or [string]$address.RemoteAddress -ne 'Any')
    $localMergeDisabled = $sourceType -eq 'Local' -and
        @($activeProfiles | Where-Object { [string]$_.AllowLocalFirewallRules -eq 'False' }).Count -gt 0
    $localMergeUnknown = $sourceType -eq 'Local' -and
        @($activeProfiles | Where-Object { [string]$_.AllowLocalFirewallRules -ne 'True' }).Count -gt 0
    if ($knownMismatch -or $disabledProfile -or $localMergeDisabled) {
        $status = 'not_configured'
        $reason = 'The named rule or active firewall profiles do not match the launcher inbound isolation requirement.'
        $nextStep = 'Ask the network administrator to inspect the effective profiles and named rule for the selected NX executable.'
    } elseif ($activeNames.Count -eq 0 -or $activeProfiles.Count -ne $activeNames.Count -or
        $null -eq $rule -or $null -eq $app -or $null -eq $port -or $null -eq $address -or $missingValues -or
        @($activeProfiles | Where-Object { [string]$_.Enabled -ne 'True' }).Count -gt 0 -or
        $sourceType -notin @('Local', 'GroupPolicy') -or $localMergeUnknown -or
        'Enforced' -notin $enforcement -or
        @($enforcement | Where-Object { $_ -notin @('Enforced', 'ProfileInactive') }).Count -gt 0) {
        $reason = 'The active network profiles or enforcement of the named rule could not be confirmed.'
        $nextStep = 'Ask the network administrator to inspect the effective Windows firewall policy and the required NX inbound boundary.'
    } else {
        $status = 'confirmed'
        $reason = 'The required named inbound TCP isolation rule and enabled active firewall profiles were found in ActiveStore.'
        $nextStep = 'No firewall change is needed for this launch check.'
    }
    if ($NxPid -gt 0) {
        $process = Get-Process -Id $NxPid
        if ($process.ProcessName -ne 'ugraf' -or $process.Path -ne $nxPath) { throw 'Unexpected dedicated NX process.' }
        $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
            Where-Object { $_.OwningProcess -eq $NxPid } |
            Select-Object LocalAddress,LocalPort,OwningProcess)
    }
} catch {
    if ($status -eq 'not_configured' -and $null -eq $ruleReport) {
        $reason = 'No nx-sketch-mcp inbound rule applies to the selected executable.'
        $nextStep = 'Ask the network administrator to provision the inbound rule for the selected NX executable.'
    } else {
        $status = 'unconfirmed'
        $reason = 'The effective firewall policy or requested listener information could not be read or evaluated.'
        $nextStep = 'Check the NX executable path and Windows firewall access; ask the network administrator to inspect the effective policy.'
        $errorId = [string]$_.FullyQualifiedErrorId
    }
}
$report = [ordered]@{
    captured_utc = [DateTime]::UtcNow.ToString('o')
    status = $status
    reason = $reason
    next_step = $nextStep
    error_id = $errorId
    profiles = @($profiles | ForEach-Object { @{name=[string]$_.Name; enabled=[string]$_.Enabled; allow_local_rules=[string]$_.AllowLocalFirewallRules} })
    active_network_categories = @($connections | ForEach-Object { [string]$_.NetworkCategory })
    rule = $ruleReport
    inbound_isolation_configured = ($status -eq 'confirmed')
    nx_pid = $NxPid
    listeners = $listeners
    changed_firewall = $false
    note = 'Effective Windows firewall configuration captured where accessible; no external reachability scan was performed.'
}
if ($OutputPath) {
    [IO.File]::WriteAllText([IO.Path]::GetFullPath($OutputPath), ($report | ConvertTo-Json -Depth 7), [Text.UTF8Encoding]::new($false))
}
$report | ConvertTo-Json -Depth 7
if (-not $report.inbound_isolation_configured) {
    throw "$reason $nextStep Error identifier: $errorId"
}
