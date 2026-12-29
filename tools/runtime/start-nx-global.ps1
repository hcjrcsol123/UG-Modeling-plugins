param(
    [string] $Config = '',
    [string] $NxExe = '',
    [string] $StartupDirectory = '',
    [int] $ExistingProcessId = 0,
    [string] $ExistingStartTicks = '',
    [switch] $AsJson
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

function Write-LaunchResult($Result) {
    if ($AsJson) { [Console]::Out.WriteLine(($Result | ConvertTo-Json -Depth 5 -Compress)) }
    else { Write-Output ([pscustomobject]$Result) }
}

function Test-AbsoluteWindowsPath([string] $PathValue) {
    return $PathValue -match '^(?:[A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+[\\/])'
}

function Get-NxMajorVersion([string] $VersionValue) {
    if ($VersionValue -match '^([0-9]+)(?:\.[0-9]+){1,3}$') { return [int]$Matches[1] }
    return 0
}

function Get-NxEnvironmentOverride([string] $ProcessValue, [string] $UserValue, [string] $MachineValue) {
    # Preserve explicit per-process settings, including session-specific choices.
    if (-not [string]::IsNullOrWhiteSpace($ProcessValue)) { return $null }
    if (-not [string]::IsNullOrWhiteSpace($UserValue)) { return $UserValue }
    if (-not [string]::IsNullOrWhiteSpace($MachineValue)) { return $MachineValue }
    return $null
}

function Get-RunningNx {
    return @(Get-Process -Name 'ugraf' -ErrorAction SilentlyContinue)
}

function ConvertTo-PositivePid($Value) {
    if ($null -eq $Value -or $Value -is [bool]) { return 0 }
    if ($Value -is [int] -or $Value -is [long]) {
        if ($Value -gt 0 -and $Value -le [int]::MaxValue) { return [int]$Value }
        return 0
    }
    $parsed = 0
    if ($Value -is [string] -and $Value -match '^\d+$' -and [int]::TryParse($Value, [ref]$parsed) -and $parsed -gt 0) {
        return $parsed
    }
    return 0
}

function Test-ActiveJournalPid([int] $ProcessId) {
    if ($ProcessId -le 0 -or $ProcessId -eq $PID) { return $false }
    try {
        $proc = Get-Process -Id $ProcessId -ErrorAction Stop
    }
    catch {
        return $false
    }
    try {
        if ($proc.HasExited) { return $false }
    }
    catch {
        # Fall through to ProcessName check if HasExited is inaccessible.
    }
    $name = [string]$proc.ProcessName
    if ([string]::IsNullOrWhiteSpace($name) -or $name -ieq 'ugraf') { return $false }
    $allowed = @('run_journal', 'python', 'pythonw', 'pwsh', 'powershell', 'cmd')
    return ($allowed -contains $name.ToLowerInvariant())
}

function Get-NxStartOptions($Launch, [string]$Executable) {
    $options = @{ FilePath=$Executable; WorkingDirectory=[IO.Path]::GetDirectoryName($Executable) }
    if ($null -ne $Launch -and $Launch.shortcut_path) {
        $shortcutPath = [string]$Launch.shortcut_path
        if (-not (Test-AbsoluteWindowsPath $shortcutPath) -or [IO.Path]::GetExtension($shortcutPath) -ine '.lnk' -or
            -not (Test-Path -LiteralPath $shortcutPath -PathType Leaf)) { throw 'The configured NX shortcut is missing or invalid.' }
        $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcutPath)
        $target = [Environment]::ExpandEnvironmentVariables([string]$shortcut.TargetPath)
        if (-not (Test-AbsoluteWindowsPath $target) -or [IO.Path]::GetFullPath($target) -ine $Executable) {
            throw 'The NX shortcut no longer targets the selected ugraf.exe.'
        }
        if ($shortcut.WorkingDirectory) {
            $options.WorkingDirectory = [Environment]::ExpandEnvironmentVariables([string]$shortcut.WorkingDirectory)
        }
        if ($shortcut.Arguments) { $options.ArgumentList = [string]$shortcut.Arguments }
    } elseif ($Launch.nx_mode) {
        $options.ArgumentList = '-nx'
    } elseif ($null -ne $Launch -and -not $Launch.PSObject.Properties['nx_mode']) {
        # Preserve the previous working directory for existing launch profiles.
        $options.WorkingDirectory = [Environment]::GetFolderPath('MyDocuments')
    }
    return $options
}

function Invoke-NxNetworkCheck([string] $Checker, [string] $NxPath) {
    $networkLines = [Collections.Generic.List[string]]::new()
    $networkError = $null
    try { & $Checker -NxExe $NxPath | ForEach-Object { $networkLines.Add([string]$_) } }
    catch { $networkError = $_ }
    if ($null -eq $networkError) { return $null }
    # The diagnostic emits its report before raising a failure.
    $networkReport = $null
    if ($networkLines.Count -gt 0) {
        try { $networkReport = ($networkLines -join "`n") | ConvertFrom-Json -ErrorAction Stop }
        catch { $networkReport = $null }
    }
    if ($null -ne $networkReport -and $networkReport.status -in @('not_configured', 'unconfirmed')) {
        # These fields are fixed text or an error identifier. Do not forward
        # the executable path, listener details or private configuration.
        return @{status=$networkReport.status; reason=$networkReport.reason;
            next_step=$networkReport.next_step; error_id=$networkReport.error_id}
    }
    throw $networkError
}

$failureCode = 'LAUNCH_FAILED'
$launchMutex = $null
$journalGate = $null
$mutexAcquired = $false
try {
    if ([string]::IsNullOrWhiteSpace($Config)) {
        $nxMcpCodexHome = $env:CODEX_HOME
        if ([string]::IsNullOrWhiteSpace($nxMcpCodexHome)) {
            $nxMcpCodexHome = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.codex'
        }
        $Config = Join-Path (Join-Path $nxMcpCodexHome 'nx-sketch-mcp') 'mcp-config.json'
    }
    $configPath = [IO.Path]::GetFullPath($Config)
    $failureCode = 'LAUNCH_CONFIGURATION_INVALID'
    $configData = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json -ErrorAction Stop
    $pipeName = [string]$configData.pipe_name
    $tokenValue = [string]$configData.token_file
    $helperValue = [string]$configData.helper_path
    if ($pipeName -notmatch '^[A-Za-z0-9_.-]{1,128}$' -or
        -not (Test-AbsoluteWindowsPath $tokenValue) -or -not (Test-AbsoluteWindowsPath $helperValue)) {
        throw 'Bridge configuration requires a valid pipe_name and absolute token_file/helper_path.'
    }
    if ($null -ne $configData.launch) {
        if ([string]::IsNullOrWhiteSpace($StartupDirectory)) { $StartupDirectory = [string]$configData.launch.startup_directory }
        if ($PSBoundParameters.ContainsKey('NxExe') -eq $false) { $NxExe = [string]$configData.launch.nx_executable }
    }
    if (-not (Test-AbsoluteWindowsPath $StartupDirectory) -or
        -not (Test-AbsoluteWindowsPath $NxExe)) {
        throw 'A launch profile requires absolute nx_executable and startup_directory paths.'
    }
    $nxPath = [IO.Path]::GetFullPath($NxExe)
    $startupPath = [IO.Path]::GetFullPath($StartupDirectory).TrimEnd('\', '/')
    $tokenPath = [IO.Path]::GetFullPath($tokenValue)
    $helperPath = [IO.Path]::GetFullPath($helperValue)
    $entryPath = Join-Path (Split-Path -Parent $helperPath) 'M2Entry.dll'
    $bridgePath = Join-Path (Split-Path -Parent $helperPath) 'M2Bridge.dll'
    $startupDll = Join-Path $startupPath 'M2Startup.dll'
    if ((Split-Path -Leaf $nxPath) -ine 'ugraf.exe') { throw 'nx_executable must identify ugraf.exe.' }
    foreach ($required in @($nxPath, $helperPath, $entryPath, $bridgePath, $startupDll)) {
        if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "Required installed file is missing: $required" }
    }
    $familyProperty = $configData.launch.PSObject.Properties['bridge_family']
    $versionProperty = $configData.launch.PSObject.Properties['nxopen_version']
    if ([bool]$familyProperty -ne [bool]$versionProperty) { throw 'Bridge family and NXOpen version must be configured together.' }
    $family = if ($familyProperty) { [string]$familyProperty.Value } else { 'NX2506' }
    $sdkVersion = if ($versionProperty) { [string]$versionProperty.Value } else { '2506.0.0.0' }
    $configuredMajor = Get-NxMajorVersion $sdkVersion
    if ($family -cnotmatch '^(?:UG11|NX[0-9]+)$' -or $configuredMajor -lt 11) { throw 'Bridge family and NXOpen version must identify a supported build.' }
    $nativeRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'native'
    if ($familyProperty -and (Test-Path -LiteralPath $nativeRoot -PathType Container)) {
        $expected = Join-Path $nativeRoot $family
        if ($helperPath -ine [IO.Path]::GetFullPath((Join-Path $expected 'M2/M2JsonlHelper.exe')) -or
            $startupPath -ine [IO.Path]::GetFullPath((Join-Path $expected 'nx-profile/startup'))) {
            throw 'The helper and startup paths must belong to the selected bridge family.'
        }
    }
    $discovery = Join-Path $PSScriptRoot 'diagnostics/find-nx-installations.ps1'
    if (-not (Test-Path -LiteralPath $discovery)) { $discovery = Join-Path $PSScriptRoot '../diagnostics/find-nx-installations.ps1' }
    $nxRoot = Split-Path -Parent (Split-Path -Parent $nxPath)
    $report = (& $discovery -NxRoot @($nxRoot) -SelectRoot $nxRoot | Out-String) | ConvertFrom-Json
    $candidate = @($report.candidates | Where-Object { $_.root -ieq $report.selected_root })
    if ($report.result -ne 'selected' -or $candidate.Count -ne 1 -or $candidate[0].files.ugraf.path -ine $nxPath) {
        throw 'The selected NX installation does not match the configured bridge family and NX major version.'
    }
    $actualMajor = Get-NxMajorVersion ([string]$candidate[0].files.nxopen.file_version)
    if ($actualMajor -lt 11 -or $actualMajor -ne $configuredMajor) {
        throw 'The selected NX installation does not match the configured bridge family and NX major version.'
    }
    if ($actualMajor -eq 11 -and $family -cne 'UG11') {
        throw 'UG11 (NX 11) requires the UG11 bridge family.'
    }
    $startOptions = Get-NxStartOptions $configData.launch $nxPath
    if ((Split-Path -Leaf $startupPath) -ine 'startup') { throw 'startup_directory must identify the NX user directory startup subdirectory.' }
    $startupDlls = @(Get-ChildItem -LiteralPath $startupPath -Filter '*.dll' -File)
    if ($startupDlls.Count -ne 1 -or $startupDlls[0].Name -ine 'M2Startup.dll') {
        throw 'The dedicated startup directory must contain only M2Startup.dll as a startup DLL.'
    }
    $tokenDirectory = Split-Path -Parent $tokenPath
    if (-not (Test-Path -LiteralPath $tokenDirectory -PathType Container)) { throw 'The private session directory is missing.' }

    # Shared by all profiles and direct launcher invocations for this Windows user.
    $failureCode = 'STARTUP_COORDINATION_UNAVAILABLE'
    $userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $launchMutex = [Threading.Mutex]::new($false, ('Global\NxSketchMcpDedicatedLaunch-' + $userSid))
    try { $mutexAcquired = $launchMutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $mutexAcquired = $true }
    if (-not $mutexAcquired) {
        Write-LaunchResult @{state='STARTING'; ready=$false; code='STARTUP_IN_PROGRESS';
            message='Another launcher is preparing NX for this Windows user. Retry nx_ensure_ready.'}
        exit 0
    }

    # The same exclusive file gate is held for the entire standalone Journal run.
    # A durable marker survives a crashed supervisor and deliberately blocks startup.
    $coordinationRoot = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.codex/nx-sketch-mcp/journal-coordination'
    [IO.Directory]::CreateDirectory($coordinationRoot) | Out-Null
    $failureCode = 'JOURNAL_COORDINATION_UNAVAILABLE'
    try {
        $journalGate = [IO.File]::Open((Join-Path $coordinationRoot 'gate.lock'), [IO.FileMode]::OpenOrCreate,
            [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    } catch {
        Write-LaunchResult @{state='NEEDS_MANUAL_ACTION'; ready=$false; code='JOURNAL_COORDINATION_BUSY';
            message='A Journal or launcher holds the shared coordination gate; no NX process was changed.'}
        exit 0
    }
    $activeMarkerPath = Join-Path $coordinationRoot 'active.json'
    if (Test-Path -LiteralPath $activeMarkerPath) {
        $journalRunning = $false
        try {
            $markerText = Get-Content -LiteralPath $activeMarkerPath -Raw -Encoding UTF8 -ErrorAction Stop
            $marker = $markerText | ConvertFrom-Json -ErrorAction Stop
            if ($null -ne $marker) {
                $childPid = ConvertTo-PositivePid $marker.child_pid
                $supervisorPid = ConvertTo-PositivePid $marker.supervisor_pid
                if ($childPid -eq 0 -and $marker.PSObject.Properties['runner_pid']) {
                    $childPid = ConvertTo-PositivePid $marker.runner_pid
                }
                if ($childPid -gt 0) {
                    $journalRunning = Test-ActiveJournalPid $childPid
                } elseif ($supervisorPid -gt 0) {
                    $journalRunning = Test-ActiveJournalPid $supervisorPid
                }
            }
        }
        catch {
            $journalRunning = $false
        }
        if ($journalRunning) {
            Write-LaunchResult @{state='NEEDS_MANUAL_ACTION'; ready=$false; code='JOURNAL_OUTCOME_UNRESOLVED';
                message='An active Journal process holds the coordination marker. Wait for it to finish or run nx_terminate_journal before retrying.'}
            exit 0
        }
        Remove-Item -LiteralPath $activeMarkerPath -Force -ErrorAction SilentlyContinue
    }

    $running = @(Get-RunningNx)
    $managed = @($running | Where-Object { $_.Id -eq $ExistingProcessId })
    if ($managed.Count -eq 1 -and $ExistingStartTicks -match '^\d+$' -and
        [string]$managed[0].StartTime.ToUniversalTime().Ticks -eq $ExistingStartTicks -and
        [string]$managed[0].Path -ieq $nxPath) {
        Write-LaunchResult @{state='EXISTING_MANAGED'; nx_pid=$managed[0].Id; process_start_ticks=$ExistingStartTicks}
        exit 0
    }
    if ($running.Count -gt 0) {
        Write-LaunchResult @{state='NEEDS_MANUAL_ACTION'; ready=$false; code='EXISTING_NX';
            nx_pids=@($running | ForEach-Object { $_.Id });
            message='An existing NX session is not this managed startup. Load the bridge there manually or close it yourself before retrying. No NX process was changed.'}
        exit 0
    }

    $failureCode = 'INBOUND_ISOLATION_UNAVAILABLE'
    # Read-only check; this call deliberately does not create a per-launch report file.
    $networkChecker = Join-Path $PSScriptRoot 'verify-m2-local-network.ps1'
    if (-not (Test-Path -LiteralPath $networkChecker -PathType Leaf)) { $networkChecker = Join-Path $PSScriptRoot '../diagnostics/verify-nx-local-network.ps1' }
    $networkDiagnostic = Invoke-NxNetworkCheck $networkChecker $nxPath
    if ($null -ne $networkDiagnostic) {
        Write-LaunchResult @{state='FAILED'; ready=$false; code=$failureCode;
            message='The inbound isolation check did not confirm the required policy.';
            network_diagnostic=$networkDiagnostic}
        exit 1
    }
    if (@(Get-RunningNx).Count -gt 0) {
        Write-LaunchResult @{state='NEEDS_MANUAL_ACTION'; ready=$false; code='EXISTING_NX';
            message='NX appeared during preparation. Inspect the existing session before retrying; no process was changed.'}
        exit 0
    }
    $failureCode = 'SESSION_PATH_INVALID'
    $installDirectory = Split-Path -Parent $configPath
    $rootPrefix = [IO.Path]::GetFullPath($installDirectory).TrimEnd('\') + '\'
    if (-not $tokenPath.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'token_file must be below the configuration installation directory.'
    }
    $relativeToken = $tokenPath.Substring($rootPrefix.Length).Replace('/', '\')
    $sessionMatch = [regex]::Match($relativeToken, '^sessions\\(?<session>[0-9a-fA-F]{32})\\private\\bridge\.token$')
    if (-not $sessionMatch.Success) { throw 'token_file must be sessions/<guid>/private/bridge.token below the configuration directory.' }
    foreach ($directory in @($installDirectory, (Join-Path $installDirectory 'sessions'),
        (Join-Path (Join-Path $installDirectory 'sessions') $sessionMatch.Groups['session'].Value), $tokenDirectory)) {
        $item = Get-Item -LiteralPath $directory -ErrorAction Stop
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'The session path contains a reparse point; refusing token cleanup.'
        }
    }
    if (Test-Path -LiteralPath $tokenPath) {
        $item = Get-Item -LiteralPath $tokenPath -Force -ErrorAction Stop
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'The stale token is not a regular file; refusing cleanup.'
        }
        if (($item.Attributes -band ([IO.FileAttributes]::ReadOnly -bor [IO.FileAttributes]::Hidden)) -ne 0) {
            Write-LaunchResult @{state='NEEDS_MANUAL_ACTION'; ready=$false; code='SESSION_TOKEN_PROTECTED';
                message='The stale private token is read-only or hidden. Inspect the session directory before retrying.'}
            exit 0
        }
        $failureCode = 'SESSION_TOKEN_CLEANUP_UNAVAILABLE'
        Remove-Item -LiteralPath $tokenPath -ErrorAction Stop
    }

    $failureCode = 'NX_START_FAILED'
    $nxBin = Split-Path -Parent $nxPath
    $childEnvironment = @{
        NX_SKETCH_MCP_M2_PIPE = $pipeName
        NX_SKETCH_MCP_M2_TOKEN_FILE = $tokenPath
        NX_SKETCH_MCP_M2_ENTRY_DLL = $entryPath
        UGII_USER_DIR = (Split-Path -Parent $startupPath)
        UGII_BASE_DIR = (Split-Path -Parent $nxBin)
        UGII_ROOT_DIR = $null
    }
    $entryDirectory = Split-Path -Parent $entryPath
    $inheritedPath = [Environment]::GetEnvironmentVariable('PATH', 'Process')
    $childEnvironment['PATH'] = (@($entryDirectory, $nxBin, $inheritedPath) -join ';').TrimEnd(';')
    # Only these two NX settings receive fallbacks when the host filtered them.
    # Explicit process settings win; never persist user or machine changes.
    foreach ($name in @('SPLM_LICENSE_SERVER', 'UGII_LANG')) {
        $processValue = [Environment]::GetEnvironmentVariable($name, 'Process')
        if ([string]::IsNullOrWhiteSpace($processValue)) {
            $userValue = [Environment]::GetEnvironmentVariable($name, 'User')
            $machineValue = $null
            if ([string]::IsNullOrWhiteSpace($userValue)) {
                $machineValue = [Environment]::GetEnvironmentVariable($name, 'Machine')
            }
            $fallback = Get-NxEnvironmentOverride -ProcessValue $processValue -UserValue $userValue -MachineValue $machineValue
            if (-not [string]::IsNullOrWhiteSpace($fallback)) {
                $childEnvironment[$name] = $fallback
            }
        }
    }
    $previousEnvironment = @{}
    try {
        foreach ($key in $childEnvironment.Keys) {
            $previousEnvironment[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
            [Environment]::SetEnvironmentVariable($key, $childEnvironment[$key], 'Process')
        }
        $nxProcess = Start-Process @startOptions -WindowStyle Normal -PassThru -ErrorAction Stop
        $nxProcess.Refresh()
        Write-LaunchResult @{state='STARTED'; nx_pid=$nxProcess.Id;
            process_start_ticks=[string]$nxProcess.StartTime.ToUniversalTime().Ticks;
            message='A dedicated NX GUI was started with the installed startup bridge. No model was opened or taken over.'}
    }
    finally {
        foreach ($key in $previousEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($key, $previousEnvironment[$key], 'Process')
        }
    }
}
catch {
    $failureState = if ($failureCode -in @('SESSION_TOKEN_CLEANUP_UNAVAILABLE', 'SESSION_PATH_INVALID')) { 'NEEDS_MANUAL_ACTION' } else { 'FAILED' }
    $caughtException = $_.Exception
    # Exception text can contain private configuration paths or values. Preserve
    # the numeric Windows error where available, but do not publish that text.
    $message = switch ($failureCode) {
        'LAUNCH_CONFIGURATION_INVALID' {
            $detail = $caughtException.Message
            $safeDetails = @(
                'Bridge configuration requires a valid pipe_name and absolute token_file/helper_path.',
                'A launch profile requires absolute nx_executable and startup_directory paths.',
                'nx_executable must identify ugraf.exe.',
                'The configured NX shortcut is missing or invalid.',
                'The NX shortcut no longer targets the selected ugraf.exe.',
                'The selected NX installation does not match the configured bridge family and NX major version.',
                'UG11 (NX 11) requires the UG11 bridge family.',
                'Bridge family and NXOpen version must be configured together.',
                'Bridge family and NXOpen version must identify a supported build.',
                'The helper and startup paths must belong to the selected bridge family.',
                'startup_directory must identify the NX user directory startup subdirectory.',
                'The dedicated startup directory must contain only M2Startup.dll as a startup DLL.',
                'The private session directory is missing.'
            )
            if ($detail -in $safeDetails) { $detail }
            elseif ($detail -like 'Required installed file is missing: *') {
                $missingName = [IO.Path]::GetFileName($detail.Substring('Required installed file is missing: '.Length))
                if ($missingName -in @('ugraf.exe', 'M2JsonlHelper.exe', 'M2Entry.dll', 'M2Bridge.dll', 'M2Startup.dll')) {
                    "Required installed file is missing: $missingName"
                } else { 'A required installed file is missing; inspect the local launch configuration.' }
            } else { 'The launch configuration could not be read or is invalid; inspect it locally.' }
        }
        'INBOUND_ISOLATION_UNAVAILABLE' { 'The inbound isolation check failed or could not be completed; inspect the read-only local-network report.' }
        'NX_START_FAILED' { 'Windows could not start the selected NX executable; inspect the Windows error and local NX startup state.' }
        'SESSION_PATH_INVALID' { 'The private session path cannot be safely used; inspect the local session configuration.' }
        'SESSION_TOKEN_CLEANUP_UNAVAILABLE' { 'The stale session token could not be removed; inspect the private session directory.' }
        default { 'The NX launcher could not complete this stage; inspect the local installation and session state.' }
    }
    $failure = @{state=$failureState; ready=$false; code=$failureCode; message=$message}
    if ($caughtException -is [ComponentModel.Win32Exception]) { $failure.native_error_code = $caughtException.NativeErrorCode }
    elseif ($null -ne $caughtException.HResult) { $failure.exception_hresult = $caughtException.HResult }
    Write-LaunchResult $failure
    exit 1
}
finally {
    if ($null -ne $journalGate) { $journalGate.Dispose() }
    if ($null -ne $launchMutex) {
        if ($mutexAcquired) { $launchMutex.ReleaseMutex() }
        $launchMutex.Dispose()
    }
}
