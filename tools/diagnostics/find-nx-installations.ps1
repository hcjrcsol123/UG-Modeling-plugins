# Read-only NX installation discovery. Explicit roots replace automatic discovery.
param(
    [string[]]$NxRoot = @(),
    [string]$SelectRoot = ''
)
$ErrorActionPreference = 'Stop'
$roots = [System.Collections.Generic.List[object]]::new()
function Get-NormalRoot([string]$path) {
    $full = [IO.Path]::GetFullPath([IO.Path]::Combine($PWD.ProviderPath, $path))
    if ($full -eq [IO.Path]::GetPathRoot($full)) { return $full }
    return $full.TrimEnd('\', '/')
}
function Add-Root([string]$path, [string]$source) {
    if ([string]::IsNullOrWhiteSpace($path)) { return }
    $full = Get-NormalRoot $path
    if (-not @($roots | Where-Object { $_.root -ieq $full }).Count) {
        $roots.Add([pscustomobject]@{root=$full; source=$source})
    }
}
if ($NxRoot.Count -gt 0) {
    foreach ($path in $NxRoot) { Add-Root $path 'explicit' }
} else {
    Add-Root $env:UGII_BASE_DIR 'environment:UGII_BASE_DIR'
    # Registration is used only as a source of paths, never modified.
    foreach ($key in @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
                       'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*',
                       'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*')) {
        foreach ($entry in @(Get-ItemProperty -Path $key -ErrorAction SilentlyContinue)) {
            if ($entry.DisplayName -match '(?i)\b(?:NX|UG)(?=\b|\d)|\bUnigraphics\b' -and $entry.InstallLocation) {
                Add-Root $entry.InstallLocation 'windows:uninstall'
            }
        }
    }
    foreach ($programFiles in @($env:ProgramFiles, ${env:ProgramFiles(x86)} | Select-Object -Unique)) {
        if (-not $programFiles) { continue }
        foreach ($vendor in @('Siemens', 'UGS')) {
            $parent = Join-Path $programFiles $vendor
            foreach ($dir in @(Get-ChildItem -LiteralPath $parent -Directory -ErrorAction SilentlyContinue | Where-Object Name -match '^(?i:NX|UG)')) {
                Add-Root $dir.FullName 'standard_directory'
            }
        }
    }
}
function Get-FileInfo([string]$root, [string]$relative) {
    $path = [IO.Path]::Combine($root, $relative)
    $exists = [IO.File]::Exists($path)
    $version = $null
    if ($exists) {
        $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($path).FileVersion
        if ([string]::IsNullOrWhiteSpace($version)) { $version = $null }
    }
    return [ordered]@{path=$path; exists=[bool]$exists; file_version=$version}
}
$candidates = @($roots | ForEach-Object {
    $root = $_.root
    $files = [ordered]@{
        ugraf = Get-FileInfo $root 'NXBIN\ugraf.exe'
        run_journal = Get-FileInfo $root 'NXBIN\run_journal.exe'
        nxopen = Get-FileInfo $root 'NXBIN\managed\NXOpen.dll'
        nxopen_uf = Get-FileInfo $root 'NXBIN\managed\NXOpen.UF.dll'
        nxopen_utilities = Get-FileInfo $root 'NXBIN\managed\NXOpen.Utilities.dll'
        nxopen_ui = Get-FileInfo $root 'NXBIN\managed\NXOpenUI.dll'
    }
    $missing = @($files.Keys | Where-Object { -not $files[$_].exists })
    $family = 'unknown'
    $majorVersion = $null
    $recommendedBridgeFamily = $null
    $exeVersion = $files.ugraf.file_version
    $nxopenVersion = $files.nxopen.file_version
    $exeMajor = if ($exeVersion -match '^([0-9]+)(?:\.[0-9]+){1,3}$') { [int]$Matches[1] } else { 0 }
    $nxopenMajor = if ($nxopenVersion -match '^([0-9]+)(?:\.[0-9]+){1,3}$') { [int]$Matches[1] } else { 0 }
    if ($exeMajor -ge 11 -and $exeMajor -eq $nxopenMajor) {
        $majorVersion = $exeMajor
        $family = if ($exeMajor -eq 11) { 'UG11' } else { 'NX' + $exeMajor }
        $recommendedBridgeFamily = if ($exeMajor -ge 2506) { 'NX2506' } else { 'UG11' }
    }
    $status = if ($missing.Count -eq $files.Count) { 'not_found' } elseif ($missing.Count) { 'incomplete' } elseif ($family -eq 'unknown') { 'version_unconfirmed' } else { 'identified' }
    $reason = switch ($status) {
        'not_found' { 'NX runtime files were not found under this root.' }
        'incomplete' { 'One or more checked runtime files are missing.' }
        'version_unconfirmed' { 'Executable and NXOpen file versions do not establish a supported NX installation (NX 11 or later with matching major version).' }
        default { $null }
    }
    [ordered]@{root=$root; source=$_.source; status=$status; family=$family; major_version=$majorVersion; recommended_bridge_family=$recommendedBridgeFamily; files=$files; missing=$missing; reason=$reason}
})
$selected = $null
if ($SelectRoot) {
    $selection = Get-NormalRoot $SelectRoot
    $selected = @($candidates | Where-Object { $_.root -ieq $selection }) | Select-Object -First 1
    if (-not $selected) {
        $result = 'selection_not_found'; $reason = 'The selected root is not among the candidates.'
        $next = 'Choose a reported root, or include the intended root in NxRoot.'
    } elseif ($selected.status -ne 'identified') {
        $result = 'selection_unconfirmed'; $reason = 'The selected candidate is missing files or has an unconfirmed version.'
        $next = 'Inspect the selected candidate files and versions before using it.'
    } else {
        $result = 'selected'; $reason = $null; $next = 'Use this root for the subsequent version-specific configuration.'
    }
} else {
    $found = @($candidates | Where-Object { $_.status -ne 'not_found' })
    if ($found.Count -eq 1 -and $found[0].status -eq 'identified') {
        $selected = $found[0]; $result = 'selected'; $reason = $null
        $next = 'Use this root for the subsequent version-specific configuration.'
    } elseif ($found.Count -gt 1) {
        $result = 'selection_required'; $reason = 'Multiple candidate roots were found.'
        $next = 'Review the candidates and specify SelectRoot.'
    } elseif ($found.Count -eq 1) {
        $result = 'installation_unconfirmed'; $reason = $found[0].reason
        $next = 'Inspect the candidate files and versions, or provide the intended NxRoot.'
    } else {
        $result = 'not_found'; $reason = 'No NX installation was found in the checked roots.'
        $next = 'Provide the NX installation root with NxRoot or inspect the local installation.'
    }
}
# The launcher imports SPLM_LICENSE_SERVER from User or Machine if Process is blank.
# Other inherited settings are visible only in the process environment.
$licenseSources = [ordered]@{}
foreach ($name in @('SPLM_LICENSE_SERVER', 'UGS_LICENSE_SERVER')) {
    $scopes = if ($name -eq 'SPLM_LICENSE_SERVER') { 'Process', 'User', 'Machine' } else { 'Process' }
    foreach ($scope in $scopes) {
        if (-not [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name, $scope))) {
            $licenseSources[$name] = $scope
            break
        }
    }
}
[ordered]@{
    schema_version = 1
    result = $result
    reason = $reason
    next_step = $next
    candidates = $candidates
    selected_root = if ($result -eq 'selected') { $selected.root } else { $null }
    license_environment = [ordered]@{configured = ($licenseSources.Count -gt 0); configured_variables = @($licenseSources.Keys); sources = $licenseSources; operation_license = 'not_tested'}
    scope = 'Read-only file and environment inspection; no NX process, license operation, SDK, or firewall check.'
} | ConvertTo-Json -Depth 8
