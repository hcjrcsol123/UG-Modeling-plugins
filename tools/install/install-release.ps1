#requires -Version 7.0
# Install or update an unpacked UG-Modeling-plugins V2 release (2.0.0, NX2506 Full + UG11 UG11Direct). This does not register a client or start NX.
param(
    [Parameter(Mandatory=$true)][string]$NxRoot,
    [string]$InstallRoot = '',
    [string]$LaunchShortcut = '',
    [switch]$DirectLaunch,
    [switch]$NxMode,
    [string]$BridgeFamily = 'Auto'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ([string]::IsNullOrWhiteSpace($BridgeFamily) -or $BridgeFamily -ieq 'Auto') { $BridgeFamily = 'Auto' }
$bridgeFamilyRequested = ($BridgeFamily -cne 'Auto')
if ($bridgeFamilyRequested -and $BridgeFamily -cnotmatch '^(?:UG11|NX[0-9]+)$') {
    throw 'BridgeFamily must be Auto, UG11, or NX<major> (e.g. NX2506).'
}
if ($LaunchShortcut -and $DirectLaunch) { throw 'Choose either LaunchShortcut or DirectLaunch.' }
if ($NxMode -and -not $DirectLaunch) { throw 'NxMode is only valid with DirectLaunch.' }
if ([string]::IsNullOrWhiteSpace($InstallRoot)) {
    $codexHome = $env:CODEX_HOME
    if ([string]::IsNullOrWhiteSpace($codexHome)) { $codexHome = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.codex' }
    $InstallRoot = Join-Path $codexHome 'nx-sketch-mcp'
}
$package = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\','/')
$install = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\','/')
$sep = [IO.Path]::DirectorySeparatorChar
if ($install -eq [IO.Path]::GetPathRoot($install).TrimEnd('\','/') -or
    $install.Equals($package,[StringComparison]::OrdinalIgnoreCase) -or
    $install.StartsWith($package + $sep,[StringComparison]::OrdinalIgnoreCase) -or
    $package.StartsWith($install + $sep,[StringComparison]::OrdinalIgnoreCase)) {
    throw 'Installation root must not overlap the release package or be a drive root.'
}
$release = Get-Content -LiteralPath (Join-Path $package 'release.json') -Raw -Encoding utf8 | ConvertFrom-Json
if ($release.schema_version -ne 2 -or [string]::IsNullOrWhiteSpace([string]$release.version) -or -not $release.families) {
    throw 'Unsupported release manifest.'
}
$packageApp = Join-Path $package 'app'
$discovery = Join-Path $packageApp 'tools/diagnostics/find-nx-installations.ps1'
$selection = (& $discovery -NxRoot @($NxRoot) -SelectRoot $NxRoot | Out-String) | ConvertFrom-Json
if ($selection.result -ne 'selected') { throw ('NX selection failed: ' + $selection.result + '. ' + $selection.reason) }
$candidate = @($selection.candidates | Where-Object { $_.root -ieq $selection.selected_root })[0]
$actualNxOpenVersion = [string]$candidate.files.nxopen.file_version
$nxMajor = if ($actualNxOpenVersion -match '^([0-9]+)(?:\.[0-9]+){1,3}$') { [int]$Matches[1] } else { 0 }
if ($candidate.status -ne 'identified' -or $nxMajor -lt 11) { throw 'Selected NX installation is not supported (requires NX 11 or later with matching ugraf/NXOpen major version); no installation was changed.' }
if ($bridgeFamilyRequested) {
    if ($nxMajor -eq 11 -and $BridgeFamily -cne 'UG11') { throw 'UG11 (NX 11) requires the UG11 bridge; use -BridgeFamily Auto or UG11.' }
    $family = $BridgeFamily
} elseif ($release.families.PSObject.Properties[[string]$candidate.family]) {
    $family = [string]$candidate.family
} elseif ($nxMajor -ge 2506) {
    $family = 'NX2506'
} else {
    $family = 'UG11'
}
$versionProperty = $release.families.PSObject.Properties[$family]
if (-not $versionProperty) { throw "Selected bridge family '$family' is not bundled in this release package; no installation was changed." }
$builtSdkVersion = [string]$versionProperty.Value
$sdkVersion = $actualNxOpenVersion
$selectedExe = [IO.Path]::GetFullPath([string]$candidate.files.ugraf.path)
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
$verifier = Join-Path $packageApp 'tools/verify-installed-package.py'
function Verify-App([string]$path) {
    $output = & $python.Exe @pythonArgs -I -B $verifier $path
    if ($LASTEXITCODE -ne 0) { throw 'Offline MCP verification failed.' }
    $result = ($output | Out-String) | ConvertFrom-Json
    if ($result.installed_stdio -ne 'PASS' -or $result.native_execution -ne 'NOT_RUN' -or [string]$result.version -ne [string]$release.version) { throw 'Offline MCP verification or release version mismatch.' }
}
$requiredFiles = @('tools/start-mcp.ps1','tools/mcp_stdio.py','tools/verify-installed-package.py',
    'tools/diagnostics/find-nx-launch-entries.ps1')
foreach ($name in @('NX2506','UG11')) {
    foreach ($file in @('M2Bridge.dll','M2Entry.dll','M2JsonlHelper.exe','ReferenceGeometryNative.dll')) { $requiredFiles += "native/$name/M2/$file" }
    $requiredFiles += "native/$name/nx-profile/startup/M2Startup.dll"
}
foreach ($relative in $requiredFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $packageApp $relative) -PathType Leaf)) { throw ('Release file missing: ' + $relative) }
}
if (Get-Process -Name ugraf,run_journal,M2JsonlHelper,NxSketchMcp.BridgeHelper -ErrorAction SilentlyContinue) { throw 'Save and close NX, Journal and helper before installing; no process was changed.' }
function Assert-NoReparse([string]$path) {
    $current = [IO.Path]::GetFullPath($path)
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            if (((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw ('Reparse point in installation path: ' + $current) }
        }
        $parent = [IO.Path]::GetDirectoryName($current)
        if (-not $parent -or $parent -eq $current) { break }
        $current = $parent
    }
}
Assert-NoReparse $install
[IO.Directory]::CreateDirectory($install) | Out-Null
$app = Join-Path $install 'app'
$metadataPath = Join-Path $install 'installation.json'
$lockPath = Join-Path $install '.v3-install.lock'
$stage = Join-Path $install ('.nx-install-stage-' + [guid]::NewGuid().ToString('N'))
$stageApp = Join-Path $stage 'app'
$backupRoot = Join-Path $stage 'backup'
$journalPath = Join-Path $stage 'transaction.json'
$applied = [Collections.Generic.List[object]]::new()
$lock = $null; $launchMutex = $null; $mutexAcquired = $false; $journalGate = $null; $cleanup = $true; $sessionDir = $null; $sessionCreated = $false; $existing = $true; $isLegacyA2 = $false; $newAppCreated = $false; $newAppPlanned = $false
function Write-Journal {
    $temporaryJournal = Join-Path $stage 'transaction.json.tmp'
    [IO.File]::WriteAllText($temporaryJournal, (@{entries=@($applied.ToArray()); installation_root=$install; first_install=(-not $existing); new_app_planned=$newAppPlanned; session_dir=$sessionDir} | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
    [IO.File]::Move($temporaryJournal,$journalPath,$true)
}
function Equal-FileBytes([string]$left, [string]$right) {
    $a = [IO.File]::Open($left,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
    $b = $null
    try {
        $b = [IO.File]::Open($right,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
        if ($a.Length -ne $b.Length) { return $false }
        $x = [byte[]]::new(65536); $y = [byte[]]::new(65536)
        while (($n = $a.Read($x,0,$x.Length)) -gt 0) {
            $m = 0
            while ($m -lt $n) { $r = $b.Read($y,$m,$n-$m); if ($r -le 0) { return $false }; $m += $r }
            for ($j=0; $j -lt $n; $j++) { if ($x[$j] -ne $y[$j]) { return $false } }
        }
        return $b.ReadByte() -eq -1
    } finally { if ($b) { $b.Dispose() }; $a.Dispose() }
}
function Apply-File([string]$source, [string]$target, [string]$backupRelative) {
    Assert-NoReparse $target
    $exists = Test-Path -LiteralPath $target -PathType Leaf
    if ((Test-Path -LiteralPath $target) -and -not $exists) { throw ('Target is not a file: ' + $target) }
    $backup = Join-Path $backupRoot $backupRelative
    if ($exists) { [IO.Directory]::CreateDirectory((Split-Path -Parent $backup)) | Out-Null; Copy-Item -LiteralPath $target -Destination $backup }
    $applied.Add(@{target=$target; backup=$backup; existed=$exists})
    Write-Journal
    [IO.Directory]::CreateDirectory((Split-Path -Parent $target)) | Out-Null
    Copy-Item -LiteralPath $source -Destination $target -Force
    if ([IO.Path]::GetExtension($target) -eq '.py') { [IO.File]::SetLastWriteTimeUtc($target,[DateTime]::UtcNow.AddSeconds(30)) }
}
try {
    Assert-NoReparse $lockPath
    $lock = [IO.File]::Open($lockPath,[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    $unfinished = @(Get-ChildItem -LiteralPath $install -Filter '.nx-install-stage-*' -Force)
    if ($unfinished.Count) { throw ('An earlier installation stage exists. Inspect and recover it before retrying: ' + $unfinished[0].FullName) }
    Assert-NoReparse $metadataPath
    $existing = Test-Path -LiteralPath $metadataPath -PathType Leaf
    if ((Test-Path -LiteralPath $metadataPath) -and -not $existing) { throw 'installation.json is not a file.' }
    if ($existing) {
        $metadata = Get-Content -LiteralPath $metadataPath -Raw -Encoding utf8 | ConvertFrom-Json
        $configProp = $metadata.PSObject.Properties['mcp_config']
        $configPath = if ($configProp -and -not [string]::IsNullOrWhiteSpace([string]$configProp.Value)) { [string]$configProp.Value } else { Join-Path $install 'mcp-config.json' }
        if (-not [IO.Path]::IsPathFullyQualified($configPath)) { throw 'Existing mcp_config must be absolute.' }
        $configPath = [IO.Path]::GetFullPath($configPath)
        if ($configPath.StartsWith($app + $sep,[StringComparison]::OrdinalIgnoreCase) -or
            $configPath.Equals($metadataPath,[StringComparison]::OrdinalIgnoreCase) -or
            $configPath.Equals((Join-Path $install 'README.md'),[StringComparison]::OrdinalIgnoreCase)) { throw 'Existing MCP configuration overlaps managed files; preserve and relocate it before updating.' }
        Assert-NoReparse $configPath
        if (-not (Test-Path -LiteralPath $configPath -PathType Leaf)) { throw 'Existing MCP configuration is missing; preserve and repair it before updating.' }
        $config = Get-Content -LiteralPath $configPath -Raw -Encoding utf8 | ConvertFrom-Json
        $tokenProp = $config.PSObject.Properties['token_file']
        if ($tokenProp -and -not [string]::IsNullOrWhiteSpace([string]$tokenProp.Value)) {
            if (-not [IO.Path]::IsPathFullyQualified([string]$tokenProp.Value)) { throw 'Existing token_file must be absolute.' }
            $tokenPath = [IO.Path]::GetFullPath([string]$tokenProp.Value)
            if ($tokenPath.StartsWith($app + $sep,[StringComparison]::OrdinalIgnoreCase) -or
                $tokenPath.Equals($metadataPath,[StringComparison]::OrdinalIgnoreCase) -or
                $tokenPath.Equals((Join-Path $install 'README.md'),[StringComparison]::OrdinalIgnoreCase)) { throw 'Existing token overlaps managed files; preserve and relocate it before updating.' }
            Assert-NoReparse $tokenPath
        }
        $oldLaunch = $config.PSObject.Properties['launch']
        if ($oldLaunch -and $oldLaunch.Value -and $oldLaunch.Value.PSObject.Properties['nx_executable'] -and
            -not [string]::Equals([IO.Path]::GetFullPath([string]$oldLaunch.Value.nx_executable),$selectedExe,[StringComparison]::OrdinalIgnoreCase)) {
            throw 'Existing launch configuration selects a different NX executable; preserve it and select the configured NX root.'
        }
        $helperProp = $config.PSObject.Properties['helper_path']
        $startupProp = if ($oldLaunch -and $oldLaunch.Value) { $oldLaunch.Value.PSObject.Properties['startup_directory'] } else { $null }
        $isLegacyA2 = [bool]($oldLaunch -and $oldLaunch.Value -and $helperProp -and $startupProp -and
            [string]::Equals([string]$helperProp.Value,(Join-Path $app 'workspace/build/current/M2/M2JsonlHelper.exe'),[StringComparison]::OrdinalIgnoreCase) -and
            [string]::Equals([string]$startupProp.Value,(Join-Path $app 'nx-profile/startup'),[StringComparison]::OrdinalIgnoreCase))
        if (-not $isLegacyA2) {
            $bf = if ($oldLaunch -and $oldLaunch.Value) { $oldLaunch.Value.PSObject.Properties['bridge_family'] } else { $null }
            $preservedFamily = if ($oldLaunch -and $oldLaunch.Value) {
                if ($bf -and -not [string]::IsNullOrWhiteSpace([string]$bf.Value)) { [string]$bf.Value } else { 'NX2506' }
            } else { '' }
            if ($bridgeFamilyRequested) {
                if ([string]::IsNullOrWhiteSpace($preservedFamily)) {
                    throw 'Existing configuration has no launch profile. Omit -BridgeFamily to preserve manual configuration, or migrate the configuration separately.'
                }
                if ($preservedFamily -cne $BridgeFamily) {
                    throw 'The requested BridgeFamily differs from the preserved existing configuration; inspect it before changing the bridge family.'
                }
            } elseif (-not [string]::IsNullOrWhiteSpace($preservedFamily)) {
                $family = $preservedFamily
                $versionProperty = $release.families.PSObject.Properties[$family]
                if (-not $versionProperty -or $versionProperty.Name -cne $family) {
                    throw "Preserved bridge family '$family' is not bundled in this release package; no installation was changed."
                }
                $builtSdkVersion = [string]$versionProperty.Value
            }
        }
    } else {
        $configPath = Join-Path $install 'mcp-config.json'
        if ((Test-Path -LiteralPath $configPath) -or (Test-Path -LiteralPath $app)) { throw 'Existing app or configuration has no installation.json; preserve it and inspect before installation.' }
        $metadata = [pscustomobject]@{}
    }
    $launchDiscovery = Join-Path $packageApp 'tools/diagnostics/find-nx-launch-entries.ps1'
    if ($LaunchShortcut) {
        $launchReport = (& $launchDiscovery -NxExe $selectedExe -ShortcutPath $LaunchShortcut | Out-String) | ConvertFrom-Json
        if (@($launchReport.entries).Count -ne 1 -or $launchReport.entries[0].status -ne 'matches_selected_nx') {
            throw 'The selected shortcut does not directly target the selected ugraf.exe. For a wrapper or script, ask its administrator for a directly matching NX shortcut or confirm direct launch.'
        }
        $LaunchShortcut = [string]$launchReport.entries[0].path
    } elseif (-not $existing -and -not $DirectLaunch) {
        $launchReport = (& $launchDiscovery -NxExe $selectedExe | Out-String) | ConvertFrom-Json
        $matching = @($launchReport.entries | Where-Object { $_.status -eq 'matches_selected_nx' })
        [ordered]@{entries=$matching; guidance=$launchReport.guidance} | ConvertTo-Json -Depth 5 | Write-Output
        throw 'Choose the usual licensed NX shortcut with -LaunchShortcut, or explicitly select -DirectLaunch and, if applicable, -NxMode.'
    }
    if ($existing -and ($LaunchShortcut -or $DirectLaunch)) {
        $oldLaunch = $config.PSObject.Properties['launch']
        if (-not $oldLaunch -or -not $oldLaunch.Value) { throw 'Existing configuration has no launch profile. Omit launch selection to preserve manual configuration, or migrate the configuration separately.' }
        if ($oldLaunch -and $oldLaunch.Value) {
            $oldShortcut = $oldLaunch.Value.PSObject.Properties['shortcut_path']
            $oldMode = $oldLaunch.Value.PSObject.Properties['nx_mode']
            $oldShortcutPath = if ($oldShortcut) { [string]$oldShortcut.Value } else { '' }
            $oldNxMode = if ($oldMode) { [bool]$oldMode.Value } else { $false }
            if (($LaunchShortcut -and -not [string]::Equals($LaunchShortcut,$oldShortcutPath,[StringComparison]::OrdinalIgnoreCase)) -or
                ($DirectLaunch -and ($oldShortcutPath -or $oldNxMode -ne [bool]$NxMode))) {
                throw 'The requested launch choice differs from the preserved existing configuration; inspect it before changing the launch profile.'
            }
        }
    }
    $isVerifiedExact = ([string]$candidate.family -ceq $family -and $actualNxOpenVersion -ceq $builtSdkVersion)
    if (-not $isVerifiedExact) {
        Write-Warning ("Compatibility mode: target NX $nxMajor ($actualNxOpenVersion) will use prebuilt $family bridge (built against $builtSdkVersion). Verified baselines are UG11 (11.0.0.33) and NX2506 (2506.0.0.0); if an API mismatch occurs, rebuild from source against the target NX SDK.")
    }
    [IO.Directory]::CreateDirectory($stageApp) | Out-Null
    [IO.Directory]::CreateDirectory($backupRoot) | Out-Null
    $files = [Collections.Generic.List[object]]::new()
    foreach ($file in Get-ChildItem -LiteralPath $packageApp -Recurse -File -Force) {
        Assert-NoReparse $file.FullName
        $relative = [IO.Path]::GetRelativePath($packageApp,$file.FullName)
        $staged = Join-Path $stageApp $relative
        [IO.Directory]::CreateDirectory((Split-Path -Parent $staged)) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $staged
        $files.Add(@{source=$staged; relative=$relative})
    }
    # Older schema-2 packages have no plugin. For plugin releases, resolve the
    # launcher in staging so it participates in the normal file transaction.
    $pluginVersion = $release.PSObject.Properties['codex_plugin_version']
    if ($pluginVersion) {
        $marketRoot = Join-Path $stageApp 'codex-marketplace'
        $pluginRoot = Join-Path $marketRoot 'plugins/nx-sketch-mcp'
        foreach ($path in @((Join-Path $marketRoot '.agents/plugins/marketplace.json'),(Join-Path $pluginRoot 'plugin.json'),(Join-Path $pluginRoot 'mcp.json'),(Join-Path $pluginRoot 'skills/nx-modeling/SKILL.md'))) {
            if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw ('Plugin release file missing: ' + $path) }
        }
        $plugin = Get-Content -LiteralPath (Join-Path $pluginRoot 'plugin.json') -Raw -Encoding utf8 | ConvertFrom-Json
        if ([string]::IsNullOrWhiteSpace([string]$pluginVersion.Value) -or [string]$plugin.version -cne [string]$pluginVersion.Value) { throw 'Plugin release version mismatch.' }
        $mcpPath = Join-Path $pluginRoot 'mcp.json'
        $mcp = Get-Content -LiteralPath $mcpPath -Raw -Encoding utf8 | ConvertFrom-Json
        $server = $mcp.mcpServers.'nx-sketch-mcp'
        if ($server.type -cne 'stdio' -or $server.command -cne 'pwsh.exe' -or @($server.args).Count -ne 4 -or $server.args[3] -cne '__INSTALL_ENTRY__') { throw 'Invalid plugin MCP template.' }
        $server.args[3] = Join-Path $app 'tools/start-mcp.ps1'
        [IO.File]::WriteAllText($mcpPath,($mcp | ConvertTo-Json -Depth 8),[Text.UTF8Encoding]::new($false))
    }
    Verify-App $stageApp
    $userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $launchMutex = [Threading.Mutex]::new($false, ('Global\NxSketchMcpDedicatedLaunch-' + $userSid))
    try { $mutexAcquired = $launchMutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $mutexAcquired = $true }
    if (-not $mutexAcquired) { throw 'NX launcher is preparing a session; installation stopped.' }
    $coordinationRoot = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.codex/nx-sketch-mcp/journal-coordination'
    [IO.Directory]::CreateDirectory($coordinationRoot) | Out-Null
    try { $journalGate = [IO.File]::Open((Join-Path $coordinationRoot 'gate.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None) }
    catch { throw 'NX journal coordination gate is held; installation stopped.' }
    if (Test-Path -LiteralPath (Join-Path $coordinationRoot 'active.json')) { throw 'NX journal has an active or unresolved operation; installation stopped.' }
    if (Get-Process -Name ugraf,run_journal,M2JsonlHelper,NxSketchMcp.BridgeHelper -ErrorAction SilentlyContinue) { throw 'NX-related process appeared during staging; installation stopped.' }
    if (-not $existing) {
        if (Test-Path -LiteralPath $app) { throw 'An app appeared during first-install staging; installation stopped.' }
        $newAppPlanned = $true
        Write-Journal
        [IO.Directory]::CreateDirectory($app) | Out-Null
        $newAppCreated = $true
    }
    foreach ($file in $files) { Apply-File $file.source (Join-Path $app $file.relative) (Join-Path 'app' $file.relative) }
    Verify-App $app
    if (-not $existing) {
        $sessionId = [guid]::NewGuid().ToString('N')
        $sessionDir = Join-Path $install ('sessions/' + $sessionId)
        $privateDir = Join-Path $sessionDir 'private'
        Assert-NoReparse $privateDir
        if (Test-Path -LiteralPath $sessionDir) { throw 'Generated session directory already exists; installation stopped.' }
        Write-Journal
        [IO.Directory]::CreateDirectory($privateDir) | Out-Null
        $sessionCreated = $true
        # The NX bridge creates the token here; inherit only the current user's access.
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $acl = Get-Acl -LiteralPath $privateDir -ErrorAction Stop
        $acl.SetAccessRuleProtection($true, $false)
        $inheritance = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit
        $rule = [Security.AccessControl.FileSystemAccessRule]::new($identity.User,[Security.AccessControl.FileSystemRights]::FullControl,$inheritance,[Security.AccessControl.PropagationFlags]::None,[Security.AccessControl.AccessControlType]::Allow)
        $acl.SetOwner($identity.User)
        $acl.AddAccessRule($rule)
        Set-Acl -LiteralPath $privateDir -AclObject $acl -ErrorAction Stop
        $config = [ordered]@{
            pipe_name = 'nx-sketch-mcp-' + $sessionId
            token_file = Join-Path $privateDir 'bridge.token'
            helper_path = Join-Path $app "native/$family/M2/M2JsonlHelper.exe"
            timeout_seconds = 45
            launch = [ordered]@{nx_executable=$selectedExe; startup_directory=(Join-Path $app "native/$family/nx-profile/startup"); ready_timeout_seconds=30; bridge_family=$family; nxopen_version=$sdkVersion}
        }
        if ($LaunchShortcut) { $config.launch.shortcut_path = $LaunchShortcut }
        elseif ($DirectLaunch) { $config.launch.nx_mode = [bool]$NxMode }
        $stagedConfig = Join-Path $stage 'mcp-config.json'
        [IO.File]::WriteAllText($stagedConfig,($config | ConvertTo-Json -Depth 8),[Text.UTF8Encoding]::new($false))
        Apply-File $stagedConfig $configPath 'mcp-config.json'
        $metadata | Add-Member -NotePropertyName mcp_config -NotePropertyValue $configPath
    }
    if ($existing -and $isLegacyA2) {
        if ($family -ne 'NX2506') { throw 'Legacy bridge configuration requires NX2506.' }
        # Retain the actual pre-upgrade configuration for a deliberate A2 rollback.
        $configBackup = $configPath + '.pre-a3-' + [guid]::NewGuid().ToString('N') + '.bak'
        Assert-NoReparse $configBackup
        if (Test-Path -LiteralPath $configBackup) { throw 'The generated pre-upgrade configuration backup already exists.' }
        $stagedPreviousConfig = Join-Path $stage 'pre-a3-config.bak'
        Copy-Item -LiteralPath $configPath -Destination $stagedPreviousConfig
        Apply-File $stagedPreviousConfig $configBackup 'pre-a3-config.bak'
        $metadata | Add-Member -NotePropertyName pre_a3_config_backup -NotePropertyValue $configBackup -Force
        $config.helper_path = Join-Path $app 'native/NX2506/M2/M2JsonlHelper.exe'
        $config.launch.startup_directory = Join-Path $app 'native/NX2506/nx-profile/startup'
        $config.launch | Add-Member -NotePropertyName bridge_family -NotePropertyValue $family -Force
        $config.launch | Add-Member -NotePropertyName nxopen_version -NotePropertyValue $sdkVersion -Force
        $stagedConfig = Join-Path $stage 'mcp-config.json'
        [IO.File]::WriteAllText($stagedConfig,($config | ConvertTo-Json -Depth 8),[Text.UTF8Encoding]::new($false))
        Apply-File $stagedConfig $configPath 'mcp-config.json'
    }
    $readme = Join-Path $package 'README.md'
    $installedReadme = Join-Path $install 'README.md'
    $readmeManaged = $true
    if ($existing) {
        $readmeProp = $metadata.PSObject.Properties['managed_readme']
        if ($readmeProp -and $readmeProp.Value -eq $false) { $readmeManaged = $false }
    } else {
        $readmeManaged = -not (Test-Path -LiteralPath $installedReadme)
        $metadata | Add-Member -NotePropertyName managed_readme -NotePropertyValue $readmeManaged
    }
    if ($readmeManaged -and (Test-Path -LiteralPath $readme -PathType Leaf)) { Apply-File $readme $installedReadme 'README.md' }
    $metadata | Add-Member -NotePropertyName version -NotePropertyValue ([string]$release.version) -Force
    $metadata | Add-Member -NotePropertyName updated_utc -NotePropertyValue ([DateTime]::UtcNow.ToString('o')) -Force
    $stagedMetadata = Join-Path $stage 'installation.json'
    [IO.File]::WriteAllText($stagedMetadata,($metadata | ConvertTo-Json -Depth 30),[Text.UTF8Encoding]::new($false))
    Apply-File $stagedMetadata $metadataPath 'installation.json'
    $compatNote = if ($isVerifiedExact) { "bridge: $family" } else { "bridge: $family (compatibility mode for NX $nxMajor / $actualNxOpenVersion, built against $builtSdkVersion)" }
    Write-Output ('Installed UG-Modeling-plugins V2 version ' + $release.version + '; ' + $compatNote + '; offline MCP verification passed; native execution not run. Client registration is separate.')
} catch {
    $failure = $_
    $rollbackErrors = [Collections.Generic.List[string]]::new()
    for ($i=$applied.Count-1; $i -ge 0; $i--) {
        $entry = $applied[$i]
        try {
            Assert-NoReparse $entry.target
            if ($entry.existed) {
                if (-not (Test-Path -LiteralPath $entry.target -PathType Leaf) -or -not (Equal-FileBytes $entry.target $entry.backup)) { Copy-Item -LiteralPath $entry.backup -Destination $entry.target -Force }
            }
            elseif (Test-Path -LiteralPath $entry.target -PathType Leaf) { Remove-Item -LiteralPath $entry.target -Force }
        } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    if ($sessionCreated -and (Test-Path -LiteralPath $sessionDir)) {
        try { Assert-NoReparse $sessionDir; Remove-Item -LiteralPath $sessionDir -Recurse -Force } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    if ($newAppCreated -and (Test-Path -LiteralPath $app -PathType Container)) {
        # Remove only empty directories created by this failed first installation.
        try {
            foreach ($dir in @(Get-ChildItem -LiteralPath $app -Directory -Recurse -Force | Sort-Object { $_.FullName.Length } -Descending)) {
                Assert-NoReparse $dir.FullName
                if (-not @(Get-ChildItem -LiteralPath $dir.FullName -Force).Count) { [IO.Directory]::Delete($dir.FullName) }
            }
            if (-not @(Get-ChildItem -LiteralPath $app -Force).Count) { [IO.Directory]::Delete($app) }
        } catch { $rollbackErrors.Add($_.Exception.Message) }
    }
    if ($rollbackErrors.Count) { $cleanup=$false; throw ('Install failed; rollback incomplete. Preserve ' + $stage + ': ' + ($rollbackErrors -join '; ')) }
    throw $failure
} finally {
    try {
        if ($cleanup -and (Test-Path -LiteralPath $stage)) {
            $actual = (Resolve-Path -LiteralPath $stage).Path
            if (-not [string]::Equals([IO.Path]::GetDirectoryName($actual),$install,[StringComparison]::OrdinalIgnoreCase) -or -not [IO.Path]::GetFileName($actual).StartsWith('.nx-install-stage-',[StringComparison]::Ordinal)) { throw 'Unsafe staging cleanup path; retained.' }
            Assert-NoReparse $actual
            Remove-Item -LiteralPath $actual -Recurse -Force
        }
    } finally {
        if ($journalGate) { $journalGate.Dispose() }
        if ($launchMutex) { if ($mutexAcquired) { $launchMutex.ReleaseMutex() }; $launchMutex.Dispose() }
        if ($lock) { $lock.Dispose() }
    }
}
