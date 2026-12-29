# Assemble an offline Windows release for UG-Modeling-plugins V2 (runtime 2.0.0, plugin 2.0.0) from prepared NX2506 Full and UG11 UG11Direct bridge builds.
param(
    [Parameter(Mandatory=$true)][string]$BuildRoot,
    [string]$OutputZip = '',
    [Parameter(Mandatory=$true)][string]$NxOpenVersion,
    [Parameter(Mandatory=$true)][string]$Ug11BuildRoot,
    [Parameter(Mandatory=$true)][string]$Ug11NxOpenVersion
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$brand = 'UG-Modeling-plugins V2'
$expectedVersion = '2.0.0'
$expectedToolCount = 48
$defaultZipName = 'UG-Modeling-plugins-2.0.0-v2.zip'
$project = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$build = (Resolve-Path -LiteralPath $BuildRoot).Path
$ug11Build = (Resolve-Path -LiteralPath $Ug11BuildRoot).Path
if ([string]::IsNullOrWhiteSpace($OutputZip)) {
    $OutputZip = Join-Path $project ('artifacts/releases/' + $defaultZipName)
}
$output = [IO.Path]::GetFullPath($OutputZip)
if ([string]::Equals($build,$ug11Build,[StringComparison]::OrdinalIgnoreCase)) { throw 'NX2506 and UG11 require separate bridge build roots.' }
function Read-BridgeBuild([string]$root,[string]$family,[string]$expectedVersion) {
    $path = Join-Path $root 'bridge-build.json'
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Bridge build metadata missing for $family." }
    $record = Get-Content -LiteralPath $path -Raw -Encoding utf8 | ConvertFrom-Json
    if ($record.schema_version -ne 1 -or $record.bridge_family -cne $family -or
        [string]$record.nxopen_version -cne $expectedVersion) { throw "Bridge build metadata does not match $family and the requested SDK file version." }
    if (($family -eq 'NX2506' -and $record.build_flavor -cne 'Full') -or
        ($family -eq 'UG11' -and $record.build_flavor -cne 'UG11Direct')) {
        throw "UG-Modeling-plugins V2 requires NX2506 Full and UG11 UG11Direct bridge builds; got $($record.build_flavor) for $family."
    }
    return $record
}
$nxBuildRecord = Read-BridgeBuild $build 'NX2506' $NxOpenVersion
$ugBuildRecord = Read-BridgeBuild $ug11Build 'UG11' $Ug11NxOpenVersion
if ($nxBuildRecord.nxopen_version -notmatch '^2506\.\d+\.\d+\.\d+$' -or $ugBuildRecord.nxopen_version -notmatch '^11\.\d+\.\d+\.\d+$') { throw 'Bridge builds require compatible NX2506 and UG11 NXOpen file versions.' }
if ([IO.Path]::GetExtension($output) -ne '.zip') { throw 'OutputZip must have a .zip extension.' }
if (Test-Path -LiteralPath $output) { throw 'OutputZip already exists; select a new output path.' }
$nativeNames = @('M2Bridge.dll','M2Entry.dll','M2JsonlHelper.exe','M2Startup.dll','ReferenceGeometryNative.dll')
foreach ($name in $nativeNames) {
    if (-not (Test-Path -LiteralPath (Join-Path $build $name) -PathType Leaf)) { throw "Missing prepared bridge artifact: $name" }
}
foreach ($name in $nativeNames) {
    if (-not (Test-Path -LiteralPath (Join-Path $ug11Build $name) -PathType Leaf)) { throw "Missing prepared UG11 bridge artifact: $name" }
}
$parent = [IO.Path]::GetDirectoryName($output)
[IO.Directory]::CreateDirectory($parent) | Out-Null
$stage = Join-Path $parent ('.release-stage-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($stage) | Out-Null
function Add-File([string]$source,[string]$relative) {
    if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "Missing release input: $source" }
    $target = Join-Path $stage $relative
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
    Copy-Item -LiteralPath $source -Destination $target
}
try {
    Add-File (Join-Path $project 'tools/install/install-release.ps1') 'install.ps1'
    Add-File (Join-Path $project 'docs/installed-README.md') 'README.md'
    $package = Join-Path $project 'src/nx_sketch_mcp'
    foreach ($file in Get-ChildItem -LiteralPath $package -Recurse -File -Filter '*.py') {
        # This standalone, test-only journal generator is not imported by the service.
        if ($file.FullName -ieq (Join-Path $package 'reference_rebuild/ug11/runtime.py')) { continue }
        Add-File $file.FullName (Join-Path 'app/src/nx_sketch_mcp' ([IO.Path]::GetRelativePath($package,$file.FullName)))
    }
    foreach ($template in @('reference_rebuild/ug11/ExtrudeSolids.cs','reference_rebuild/ug11/revolve_template.cs','reference_rebuild/ug11/templates/SketchBinding.cs')) {
        Add-File (Join-Path $package $template) (Join-Path 'app/src/nx_sketch_mcp' $template)
    }
    foreach ($family in @('NX2506','UG11')) {
        $familyBuild = if ($family -eq 'UG11') { $ug11Build } else { $build }
        foreach ($name in ($nativeNames | Where-Object { $_ -ne 'M2Startup.dll' })) { Add-File (Join-Path $familyBuild $name) (Join-Path ("app/native/$family/M2") $name) }
        Add-File (Join-Path $familyBuild 'M2Startup.dll') ("app/native/$family/nx-profile/startup/M2Startup.dll")
    }
    foreach ($name in @('mcp_stdio.py','run-mcp.ps1','start-nx-global.ps1','start-mcp.ps1')) {
        Add-File (Join-Path $project ('tools/runtime/' + $name)) ('app/tools/' + $name)
    }
    Add-File (Join-Path $project 'tools/install/verify-installed-package.py') 'app/tools/verify-installed-package.py'
    Add-File (Join-Path $project 'tools/diagnostics/verify-nx-local-network.ps1') 'app/tools/verify-m2-local-network.ps1'
    Add-File (Join-Path $project 'tools/diagnostics/find-nx-installations.ps1') 'app/tools/diagnostics/find-nx-installations.ps1'
    Add-File (Join-Path $project 'tools/diagnostics/find-nx-launch-entries.ps1') 'app/tools/diagnostics/find-nx-launch-entries.ps1'
    Add-File (Join-Path $project 'tools/diagnostics/block-nx-inbound.ps1') 'app/tools/diagnostics/block-nx-inbound.ps1'
    Add-File (Join-Path $project 'docs/installed-app-README.md') 'app/README.md'
    Add-File (Join-Path $project 'plugins/codex-marketplace/.agents/plugins/marketplace.json') 'app/codex-marketplace/.agents/plugins/marketplace.json'
    foreach ($relative in @('plugin.json','mcp.json','skills/nx-modeling/SKILL.md')) {
        Add-File (Join-Path $project ('plugins/nx-sketch-mcp/' + $relative)) ('app/codex-marketplace/plugins/nx-sketch-mcp/' + $relative)
    }
    foreach ($doc in @('installed-user-guide.md','session/session-epoch-takeover.md')) {
        Add-File (Join-Path $project ('docs/' + $doc)) ('app/docs/' + $doc)
    }
    $probe = 'import sys; sys.exit(0 if sys.version_info >= (3, 11) and sys.maxsize > 2**32 else 1)'
    $python = $null
    $pythonArgs = @()
    $prevErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        foreach ($cmd in @(Get-Command python.exe -CommandType Application -All -ErrorAction SilentlyContinue)) {
            if (-not $cmd -or [string]::IsNullOrWhiteSpace($cmd.Source)) { continue }
            $global:LASTEXITCODE = 1
            try { $null = & $cmd.Source -I -B -c $probe 2>$null } catch { continue }
            if ($LASTEXITCODE -eq 0) { $python = $cmd.Source; break }
        }
        if (-not $python) {
            $py = Get-Command py.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($py -and -not [string]::IsNullOrWhiteSpace($py.Source)) {
                $global:LASTEXITCODE = 1
                try { $null = & $py.Source -3 -I -B -c $probe 2>$null } catch {}
                if ($LASTEXITCODE -eq 0) { $python = $py.Source; $pythonArgs = @('-3') }
            }
        }
    } finally {
        $ErrorActionPreference = $prevErrorAction
    }
    if (-not $python) { throw '64-bit Python >= 3.11 is required (via python.exe on PATH or py.exe -3).' }
    $result = & $python @pythonArgs -I -B (Join-Path $stage 'app/tools/verify-installed-package.py') (Join-Path $stage 'app')
    if ($LASTEXITCODE -ne 0) { throw 'Staged offline MCP verification failed.' }
    $smoke = ($result | Out-String) | ConvertFrom-Json
    if ($smoke.installed_stdio -ne 'PASS' -or $smoke.native_execution -ne 'NOT_RUN' -or
        [string]$smoke.version -cne $expectedVersion -or [int]$smoke.tool_count -ne $expectedToolCount) {
        throw "Invalid staged V2 verification result (expected version=$expectedVersion, tools=$expectedToolCount)."
    }
    $plugin = Get-Content -LiteralPath (Join-Path $stage 'app/codex-marketplace/plugins/nx-sketch-mcp/plugin.json') -Raw -Encoding utf8 | ConvertFrom-Json
    if ([string]$plugin.version -cne $expectedVersion) {
        throw "Plugin version mismatch: expected $expectedVersion, got $($plugin.version)."
    }
    $manifest = [ordered]@{schema_version=2;brand=$brand;version=[string]$smoke.version;codex_plugin_version=[string]$plugin.version;families=[ordered]@{NX2506=[string]$nxBuildRecord.nxopen_version;UG11=[string]$ugBuildRecord.nxopen_version};bridge_flavors=[ordered]@{NX2506=[string]$nxBuildRecord.build_flavor;UG11=[string]$ugBuildRecord.build_flavor};compatibility=[ordered]@{min_nx_major=11;default_ug11_bridge_range='NX 11 - NX 2412';default_full_bridge_range='NX 2506+';verified_versions=@([string]$ugBuildRecord.nxopen_version,[string]$nxBuildRecord.nxopen_version)}}
    [IO.File]::WriteAllText((Join-Path $stage 'release.json'),($manifest | ConvertTo-Json -Depth 4),[Text.UTF8Encoding]::new($false))
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($stage,$output,[IO.Compression.CompressionLevel]::Optimal,$false)
    Write-Output ("Release: $output; brand: $brand; version: $($smoke.version); plugin: $($plugin.version); tools: $($smoke.tool_count); offline STDIO: PASS; native execution: NOT_RUN")
} finally {
    if (Test-Path -LiteralPath $stage) {
        $resolved = (Resolve-Path -LiteralPath $stage).Path
        if ([IO.Path]::GetDirectoryName($resolved) -ne $parent -or -not [IO.Path]::GetFileName($resolved).StartsWith('.release-stage-')) { throw 'Unexpected release staging path; retained.' }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
