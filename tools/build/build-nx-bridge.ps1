# Offline build for the M2/M3 CLR-only IPC bridge, JSONL helper, and NX entry assembly.
# The default Full target preserves the existing NX2506 build. UG11Minimum
# builds an explicitly diagnostic-only adapter for the NX 11 SDK.
# This script compiles only. It does not start NX or load an NX image.
param(
    [string]$OutputDirectory = '',
    [ValidateSet('Full', 'UG11Minimum', 'UG11ReadOnly', 'UG11DirectExperimental', 'UG11DirectParameterExperimental', 'UG11DirectTrial', 'UG11DirectParameterTrial', 'UG11Direct')][string]$TargetFamily = 'Full'
)
$ErrorActionPreference = 'Stop'

$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$sourceRoot = Join-Path $projectRoot 'src\bridge'
if ($TargetFamily -ne 'Full' -and [string]::IsNullOrWhiteSpace($OutputDirectory)) {
    throw "$TargetFamily requires an explicit isolated OutputDirectory"
}
$outputDir = if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    Join-Path $projectRoot 'workspace\build\current\M2'
} else {
    [System.IO.Path]::GetFullPath($OutputDirectory)
}
$frameworkDir = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$compilerCandidates = @(
    'C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe',
    (Join-Path $frameworkDir 'csc.exe')
)
$compiler = $null
foreach ($candidate in $compilerCandidates) {
    if (Test-Path -LiteralPath $candidate) { $compiler = $candidate; break }
}
if (-not $compiler) { throw 'No offline C# compiler found (Roslyn or .NET Framework csc).' }

$frameworkRefs = @(
    'System.dll',
    'System.Core.dll',
    'System.Xml.dll',
    'System.Security.dll',
    'System.Runtime.Remoting.dll',
    'System.Windows.Forms.dll',
    'System.Drawing.dll'
)
$refs = @()
foreach ($name in $frameworkRefs) {
    $path = Join-Path $frameworkDir $name
    if (-not (Test-Path -LiteralPath $path)) { throw "required Framework reference missing: $name" }
    $refs += $path
}

$bridgeSource = Join-Path $sourceRoot 'session\BridgeServer.cs'
$contractSource = Join-Path $sourceRoot 'session\SessionModelContract.cs'
$m3ContractSource = Join-Path $sourceRoot 'session\FeatureOperationContract.cs'
$f20GeometrySource = Join-Path $sourceRoot 'geometry\SpatialGeometry.cs'
$f20AdapterSource = Join-Path $sourceRoot 'geometry\SpatialCurveAdapter.cs'
$f21FactorySource = Join-Path $sourceRoot 'solids\SweepFactory.cs'
$f21AdapterSource = Join-Path $sourceRoot 'solids\SweepAdapter.cs'
$f21GeometrySource = Join-Path $sourceRoot 'solids\SweepGeometry.cs'
$f21DefinitionComparisonSource = Join-Path $sourceRoot 'solids\SweepDefinitionComparison.cs'
$helperSource = Join-Path $sourceRoot 'session\JsonlHelper.cs'
$entrySource = Join-Path $sourceRoot 'session\NxEntry.cs'
$featureNameHelperSource = Join-Path $sourceRoot 'session\NxFeatureNameHelper.cs'
$simpleFeatureVerificationSource = Join-Path $sourceRoot 'session\SimpleFeatureVerification.cs'
$adapterSource = Join-Path $sourceRoot 'session\OpenModelAdapter.cs'
$planarSelectorSource = Join-Path $sourceRoot 'session\PlanarFaceSelector.cs'
$ug11ReadSources = @(
    (Join-Path $sourceRoot 'session\Ug11ReadOnlyAdapter.cs'),
    (Join-Path $sourceRoot 'session\Ug11P2ReadSupport.cs'),
    (Join-Path $sourceRoot 'session\Ug11NativeInventory.cs'),
    (Join-Path $sourceRoot 'session\Ug11InventoryRevision.cs'),
    (Join-Path $sourceRoot 'session\Ug11PlanarFace.cs'),
    (Join-Path $sourceRoot 'session\Ug11PlanarBoundary.cs')
)
$v3ReferenceSource = Join-Path $sourceRoot 'reference_rebuild\ReferenceSnapshot.cs'
$v3ReferenceDetailSource = Join-Path $sourceRoot 'reference_rebuild\ReferenceDetail.cs'
$v3ReferenceGeometrySource = Join-Path $sourceRoot 'reference_rebuild\ReferenceGeometry.cs'
$v3ParameterBindingSource = Join-Path $sourceRoot 'reference_rebuild\ParameterBinding.cs'
$v3CompositionSources = @('reference_rebuild\SketchConstraintBinding.cs', 'reference_rebuild\CompositionSolids.cs', 'reference_rebuild\CompositionAdapter.cs') | ForEach-Object { Join-Path $sourceRoot $_ }
$v3SupportGraphPolicySource = Join-Path $sourceRoot 'reference_rebuild\SupportGraphPolicy.cs'
$m3FactorySource = Join-Path $sourceRoot 'solids\NxFeatureFactory.cs'
$v2SketchFactorySource = Join-Path $sourceRoot 'sketch\SketchFactory.cs'
$v2SketchCornerFactorySource = Join-Path $sourceRoot 'sketch\SketchCornerFactory.cs'
$v2SketchCornerAdapterSource = Join-Path $sourceRoot 'sketch\SketchCornerAdapter.cs'
$v2SketchOffsetFactorySource = Join-Path $sourceRoot 'sketch\SketchOffsetFactory.cs'
$v2SketchOffsetAdapterSource = Join-Path $sourceRoot 'sketch\SketchOffsetAdapter.cs'
$v2SketchPatternFactorySource = Join-Path $sourceRoot 'sketch\SketchPatternFactory.cs'
$v2SketchPatternAdapterSource = Join-Path $sourceRoot 'sketch\SketchPatternAdapter.cs'
$v2SketchProjectionFactorySource = Join-Path $sourceRoot 'sketch\SketchProjectionFactory.cs'
$v2SketchProjectionAdapterSource = Join-Path $sourceRoot 'sketch\SketchProjectionAdapter.cs'
$v2SketchReferenceConversionFactorySource = Join-Path $sourceRoot 'sketch\SketchReferenceConversionFactory.cs'
$v2SketchReferenceConversionAdapterSource = Join-Path $sourceRoot 'sketch\SketchReferenceConversionAdapter.cs'
$v2ProfileAnalyzerSource = Join-Path $sourceRoot 'sketch\SketchProfileAnalyzer.cs'
$f12BodyGeometrySnapshotSource = Join-Path $sourceRoot 'geometry\BodyGeometrySnapshot.cs'
$f12ExtrudePreservationSource = Join-Path $sourceRoot 'solids\ExtrudePreservation.cs'
$ug11ExtrudeSupportSource = Join-Path $sourceRoot 'solids\Ug11ExtrudeSupport.cs'
$ug11RevolveSupportSource = Join-Path $sourceRoot 'solids\Ug11RevolveSupport.cs'
$ug11RevolveAdapterSource = Join-Path $sourceRoot 'solids\Ug11RevolveAdapter.cs'
$ug11BooleanFactorySource = Join-Path $sourceRoot 'solids\Ug11BooleanFactory.cs'
$ug11BooleanSupportSource = Join-Path $sourceRoot 'solids\Ug11BooleanSupport.cs'
$ug11BooleanAdapterSource = Join-Path $sourceRoot 'solids\Ug11BooleanAdapter.cs'
$ug11BoxEdgeSupportSource = Join-Path $sourceRoot 'solids\Ug11BoxEdgeSupport.cs'
$ug11ChamferFactorySource = Join-Path $sourceRoot 'solids\Ug11ChamferFactory.cs'
$ug11ChamferSupportSource = Join-Path $sourceRoot 'solids\Ug11ChamferSupport.cs'
$ug11ChamferAdapterSource = Join-Path $sourceRoot 'solids\Ug11ChamferAdapter.cs'
$ug11EdgeBlendSources = @(
    (Join-Path $sourceRoot 'solids\Ug11EdgeBlendFactory.cs'),
    (Join-Path $sourceRoot 'solids\Ug11EdgeBlendSupport.cs'),
    (Join-Path $sourceRoot 'solids\Ug11EdgeBlendAdapter.cs')
)
$ug11FeatureMirrorSources = @(
    (Join-Path $sourceRoot 'solids\Ug11FeatureMirrorFactory.cs'),
    (Join-Path $sourceRoot 'solids\Ug11FeatureMirrorSupport.cs'),
    (Join-Path $sourceRoot 'solids\Ug11FeatureMirrorAdapter.cs')
)
$ug11FeaturePatternSources = @(
    (Join-Path $sourceRoot 'solids\Ug11FeaturePatternFactory.cs'),
    (Join-Path $sourceRoot 'solids\Ug11FeaturePatternSupport.cs'),
    (Join-Path $sourceRoot 'solids\Ug11FeaturePatternAdapter.cs')
)
$v2SketchRevolveFactorySource = Join-Path $sourceRoot 'solids\SketchRevolveFactory.cs'
$v2SketchRevolveAdapterSource = Join-Path $sourceRoot 'solids\SketchRevolveAdapter.cs'
$v2BooleanFactorySource = Join-Path $sourceRoot 'solids\BooleanFactory.cs'
$v2BooleanAdapterSource = Join-Path $sourceRoot 'solids\BooleanAdapter.cs'
$v2EdgeBlendFactorySource = Join-Path $sourceRoot 'solids\EdgeBlendFactory.cs'
$v2EdgeBlendAdapterSource = Join-Path $sourceRoot 'solids\EdgeBlendAdapter.cs'
$v2EdgeBlendCoverageSource = Join-Path $sourceRoot 'solids\EdgeBlendCoverage.cs'
$v2ChamferFactorySource = Join-Path $sourceRoot 'solids\ChamferFactory.cs'
$v2ChamferAdapterSource = Join-Path $sourceRoot 'solids\ChamferAdapter.cs'
$v2ChamferCoverageSource = Join-Path $sourceRoot 'solids\ChamferCoverage.cs'
$v2FeaturePatternFactorySource = Join-Path $sourceRoot 'solids\FeaturePatternFactory.cs'
$v2FeaturePatternAdapterSource = Join-Path $sourceRoot 'solids\FeaturePatternAdapter.cs'
$v2FeaturePatternCoverageSource = Join-Path $sourceRoot 'solids\FeaturePatternCoverage.cs'
$v2FeatureMirrorFactorySource = Join-Path $sourceRoot 'solids\FeatureMirrorFactory.cs'
$v2FeatureMirrorAdapterSource = Join-Path $sourceRoot 'solids\FeatureMirrorAdapter.cs'
$v2FeatureMirrorCoverageSource = Join-Path $sourceRoot 'solids\FeatureMirrorCoverage.cs'
$v2FeatureMirrorComparisonSource = Join-Path $sourceRoot 'solids\FeatureMirrorComparison.cs'
$v2HoleFactorySource = Join-Path $sourceRoot 'solids\HoleFactory.cs'
$v2HoleAdapterSource = Join-Path $sourceRoot 'solids\HoleAdapter.cs'
$v2HoleCoverageSource = Join-Path $sourceRoot 'solids\HoleCoverage.cs'
$f14ThreadStandardSource = Join-Path $sourceRoot 'solids\ThreadStandard.cs'
$ug11HoleSources = @(
    $f14ThreadStandardSource,
    $v2HoleCoverageSource,
    (Join-Path $sourceRoot 'solids\Ug11HoleFactory.cs'),
    (Join-Path $sourceRoot 'solids\Ug11HoleSupport.cs'),
    (Join-Path $sourceRoot 'solids\Ug11HoleAdapter.cs')
)
$ug11SpatialCurveSources = @()
$ug11SweepSources = @()
$ug11ReferenceSources = @()
$ug11CompositionSources = @()
if ($TargetFamily -in @('UG11Direct', 'UG11DirectTrial', 'UG11DirectParameterTrial')) {
    $ug11CompositionSources = @(
        (Join-Path $sourceRoot 'reference_rebuild\CompositionSolids.cs'),
        (Join-Path $sourceRoot 'reference_rebuild\SketchConstraintBinding.cs'),
        (Join-Path $sourceRoot 'reference_rebuild\Ug11CompositionAdapter.cs')
    )
    $ug11ReferenceSources = @($v3ReferenceSource, $v3ReferenceDetailSource, $v3ReferenceGeometrySource)
    $ug11ReferenceSources += @($v3ParameterBindingSource)
    $ug11SpatialCurveSources += (Join-Path $sourceRoot 'geometry\Ug11SpatialCurveAdapter.cs')
    $ug11SweepSources = @(
        $f21FactorySource,
        $f21GeometrySource,
        $f21DefinitionComparisonSource,
        (Join-Path $sourceRoot 'solids\Ug11SweepSupport.cs'),
        (Join-Path $sourceRoot 'solids\Ug11SweepAdapter.cs')
    )
}
$ug11ThreadSources = @(
    (Join-Path $sourceRoot 'solids\Ug11ThreadSupport.cs'),
    (Join-Path $sourceRoot 'solids\Ug11ThreadAdapter.cs'),
    (Join-Path $sourceRoot 'solids\Ug11HelicalGrooveSupport.cs'),
    (Join-Path $sourceRoot 'solids\Ug11HelicalGrooveAdapter.cs')
)
$m7FactorySource = Join-Path $sourceRoot 'solids\NxHelicalFactory.cs'
$targetSource = Join-Path $sourceRoot 'session\FrameworkTarget.cs'
$startupSource = Join-Path $sourceRoot 'session\NxStartup.cs'
$requiredSources = @($bridgeSource, $contractSource, $m3ContractSource, $v3SupportGraphPolicySource, $f20GeometrySource, $helperSource, $entrySource, $featureNameHelperSource, $targetSource, $startupSource)
if ($TargetFamily -ne 'UG11Minimum') { $requiredSources += $planarSelectorSource }
if ($TargetFamily -eq 'UG11Minimum') {
    $requiredSources += (Join-Path $sourceRoot 'session\Ug11MinimumAdapter.cs')
} elseif ($TargetFamily -eq 'UG11ReadOnly') {
    $requiredSources += $ug11ReadSources
} elseif ($TargetFamily -eq 'UG11DirectExperimental' -or $TargetFamily -eq 'UG11DirectParameterExperimental' -or $TargetFamily -eq 'UG11DirectTrial' -or $TargetFamily -eq 'UG11DirectParameterTrial' -or $TargetFamily -eq 'UG11Direct') {
    $requiredSources += $ug11ReadSources + @(
        $simpleFeatureVerificationSource,
        (Join-Path $sourceRoot 'session\Ug11FeatureAdapter.cs'), (Join-Path $sourceRoot 'session\Ug11WriteScope.cs'),
        (Join-Path $sourceRoot 'session\Ug11WriteTransaction.cs'), (Join-Path $sourceRoot 'sketch\Ug11PlanInputs.cs'),
        (Join-Path $sourceRoot 'sketch\Ug11RectangleFactory.cs'), (Join-Path $sourceRoot 'sketch\Ug11SketchCornerAdapter.cs'),
        (Join-Path $sourceRoot 'sketch\Ug11SketchOffsetAdapter.cs'),
        (Join-Path $sourceRoot 'sketch\Ug11SketchPatternAdapter.cs'),
        (Join-Path $sourceRoot 'sketch\Ug11SketchProjectionAdapter.cs'), $v2SketchProjectionFactorySource,
        (Join-Path $sourceRoot 'sketch\Ug11SketchReferenceConversionAdapter.cs'), $v2SketchReferenceConversionFactorySource,
        (Join-Path $sourceRoot 'solids\Ug11ExtrudeFactory.cs'),
        $f12BodyGeometrySnapshotSource, $ug11ExtrudeSupportSource,
        $v2SketchRevolveFactorySource, $ug11RevolveSupportSource, $ug11RevolveAdapterSource,
        $ug11BooleanFactorySource, $ug11BooleanSupportSource, $ug11BooleanAdapterSource,
        $ug11BoxEdgeSupportSource, $ug11ChamferFactorySource, $ug11ChamferSupportSource, $ug11ChamferAdapterSource,
        $m3FactorySource, $v2SketchFactorySource, $v2SketchPatternFactorySource, $v2ProfileAnalyzerSource) + $ug11EdgeBlendSources + $ug11FeatureMirrorSources + $ug11FeaturePatternSources + $ug11HoleSources + $ug11ThreadSources + $ug11SpatialCurveSources + $ug11SweepSources
    $requiredSources += $ug11ReferenceSources + $ug11CompositionSources
    if ($TargetFamily -eq 'UG11DirectParameterExperimental' -or $TargetFamily -eq 'UG11DirectParameterTrial' -or $TargetFamily -eq 'UG11Direct') {
        $requiredSources += @((Join-Path $sourceRoot 'session\Ug11SaveParameterAdapter.cs'), (Join-Path $sourceRoot 'session\Ug11SaveReload.cs'))
    }
} else {
    $requiredSources += @($simpleFeatureVerificationSource, $v3ReferenceSource, $v3ReferenceDetailSource, $v3ReferenceGeometrySource, $v3ParameterBindingSource) + $v3CompositionSources + @($f20AdapterSource, $f21FactorySource, $f21AdapterSource, $f21GeometrySource, $f21DefinitionComparisonSource, $adapterSource, $m3FactorySource, $v2SketchFactorySource, $v2SketchCornerFactorySource, $v2SketchCornerAdapterSource, $v2SketchOffsetFactorySource, $v2SketchOffsetAdapterSource, $v2SketchPatternFactorySource, $v2SketchPatternAdapterSource, $v2SketchProjectionFactorySource, $v2SketchProjectionAdapterSource, $v2SketchReferenceConversionFactorySource, $v2SketchReferenceConversionAdapterSource, $v2SketchRevolveFactorySource, $v2SketchRevolveAdapterSource, $v2BooleanFactorySource, $v2BooleanAdapterSource, $v2EdgeBlendFactorySource, $v2EdgeBlendAdapterSource, $v2EdgeBlendCoverageSource, $v2ChamferFactorySource, $v2ChamferAdapterSource, $v2ChamferCoverageSource, $v2FeaturePatternFactorySource, $v2FeaturePatternAdapterSource, $v2FeaturePatternCoverageSource, $v2FeatureMirrorFactorySource, $v2FeatureMirrorAdapterSource, $v2FeatureMirrorCoverageSource, $v2FeatureMirrorComparisonSource, $v2HoleFactorySource, $v2HoleAdapterSource, $v2HoleCoverageSource, $f14ThreadStandardSource, $v2ProfileAnalyzerSource, $f12BodyGeometrySnapshotSource, $f12ExtrudePreservationSource, $m7FactorySource)
}
foreach ($source in $requiredSources) {
    if (-not (Test-Path -LiteralPath $source)) { throw "source file missing: $source" }
}

$nxBase = $env:UGII_BASE_DIR
if ([string]::IsNullOrWhiteSpace($nxBase)) { throw 'UGII_BASE_DIR is required to build M2Entry.dll.' }
$nxOpen = Join-Path $nxBase 'NXBIN\managed\NXOpen.dll'
$nxUf = Join-Path $nxBase 'NXBIN\managed\NXOpen.UF.dll'
$nxUtilities = Join-Path $nxBase 'NXBIN\managed\NXOpen.Utilities.dll'
$nxUi = Join-Path $nxBase 'NXBIN\managed\NXOpenUI.dll'
foreach ($reference in @($nxOpen, $nxUf, $nxUtilities, $nxUi)) {
    if (-not (Test-Path -LiteralPath $reference)) { throw "NXOpen reference missing under UGII_BASE_DIR: $reference" }
}
$sdkVersionInfo = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($nxOpen)
$sdkVersion = $sdkVersionInfo.FileMajorPart
$nxOpenVersion = $sdkVersionInfo.FileVersion
if ($TargetFamily -eq 'Full' -and $sdkVersion -eq 11) {
    throw 'Full bridge does not support the NX 11 SDK; select an explicit UG11 target and isolated output directory.'
}
if ($TargetFamily -eq 'UG11Minimum' -or $TargetFamily -eq 'UG11ReadOnly' -or $TargetFamily -eq 'UG11DirectExperimental' -or $TargetFamily -eq 'UG11DirectParameterExperimental' -or $TargetFamily -eq 'UG11DirectTrial' -or $TargetFamily -eq 'UG11DirectParameterTrial' -or $TargetFamily -eq 'UG11Direct') {
    if ($sdkVersion -ne 11) { throw "$TargetFamily requires an NX 11 SDK; NXOpen major version is $sdkVersion" }
}

New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
$metadataPath = Join-Path $outputDir 'bridge-build.json'
# Invalidate any previous metadata before compiling so a failed build cannot be
# mistaken for the previous complete artifact set in this same directory.
[System.IO.File]::WriteAllText($metadataPath, '{"schema_version":1,"build_state":"incomplete"}', [System.Text.UTF8Encoding]::new($false))
$bridgeDll = Join-Path $outputDir 'M2Bridge.dll'
$helperExe = Join-Path $outputDir 'M2JsonlHelper.exe'
$entryDll = Join-Path $outputDir 'M2Entry.dll'
$startupDll = Join-Path $outputDir 'M2Startup.dll'

function Invoke-M2Csc([string]$label, [string]$target, [string]$output, [string[]]$references, [string[]]$sources) {
    $arguments = @('/nologo', '/langversion:5', "/target:$target", '/platform:x64', '/optimize+', "/out:$output")
    if ($compiler -ne (Join-Path $frameworkDir 'csc.exe')) { $arguments += '/deterministic' }
    if ($TargetFamily -eq 'UG11Direct') { $arguments += '/define:UG11_DIRECT' }
    elseif ($TargetFamily -eq 'UG11DirectParameterTrial') { $arguments += '/define:UG11_EXPERIMENTAL,UG11_NATIVE_TRIAL,UG11_PARAMETER_TRIAL' }
    elseif ($TargetFamily -eq 'UG11DirectTrial') { $arguments += '/define:UG11_EXPERIMENTAL,UG11_NATIVE_TRIAL' }
    elseif ($TargetFamily -eq 'UG11DirectExperimental' -or $TargetFamily -eq 'UG11DirectParameterExperimental') { $arguments += '/define:UG11_EXPERIMENTAL' }
    foreach ($reference in $references) { $arguments += "/reference:$reference" }
    $arguments += $sources
    Write-Output ("compile " + $label)
    & $compiler @arguments
    if ($LASTEXITCODE -ne 0) { throw "compile failed: $label (exit $LASTEXITCODE)" }
}

$bridgeRefs = @($refs)
Invoke-M2Csc 'M2Bridge.dll' 'library' $bridgeDll $bridgeRefs @($bridgeSource, $contractSource, $m3ContractSource, $v3SupportGraphPolicySource, $f20GeometrySource, $targetSource)
Invoke-M2Csc 'M2JsonlHelper.exe' 'exe' $helperExe (@($refs) + @($bridgeDll)) @($helperSource, $targetSource)
if ($TargetFamily -eq 'UG11Minimum') {
    Invoke-M2Csc 'M2Entry.dll (UG11 minimum)' 'library' $entryDll (@($refs) + @($bridgeDll, $nxOpen)) @($entrySource, $featureNameHelperSource, (Join-Path $sourceRoot 'session\Ug11MinimumAdapter.cs'), $targetSource)
} elseif ($TargetFamily -eq 'UG11ReadOnly') {
    Invoke-M2Csc 'M2Entry.dll (UG11 read only)' 'library' $entryDll (@($refs) + @($bridgeDll, $nxOpen, $nxUf, $nxUtilities, $nxUi)) (@($entrySource, $featureNameHelperSource, $planarSelectorSource, $targetSource) + $ug11ReadSources)
} elseif ($TargetFamily -eq 'UG11DirectExperimental' -or $TargetFamily -eq 'UG11DirectParameterExperimental' -or $TargetFamily -eq 'UG11DirectTrial' -or $TargetFamily -eq 'UG11DirectParameterTrial' -or $TargetFamily -eq 'UG11Direct') {
    $directSources = @($entrySource, $featureNameHelperSource, $simpleFeatureVerificationSource, $planarSelectorSource, (Join-Path $sourceRoot 'session\Ug11FeatureAdapter.cs'), (Join-Path $sourceRoot 'session\Ug11WriteScope.cs'), (Join-Path $sourceRoot 'session\Ug11WriteTransaction.cs'), (Join-Path $sourceRoot 'sketch\Ug11PlanInputs.cs'), (Join-Path $sourceRoot 'sketch\Ug11RectangleFactory.cs'), (Join-Path $sourceRoot 'sketch\Ug11SketchCornerAdapter.cs'), (Join-Path $sourceRoot 'sketch\Ug11SketchOffsetAdapter.cs'), (Join-Path $sourceRoot 'sketch\Ug11SketchPatternAdapter.cs'), (Join-Path $sourceRoot 'sketch\Ug11SketchProjectionAdapter.cs'), $v2SketchProjectionFactorySource, (Join-Path $sourceRoot 'sketch\Ug11SketchReferenceConversionAdapter.cs'), $v2SketchReferenceConversionFactorySource, (Join-Path $sourceRoot 'solids\Ug11ExtrudeFactory.cs'), $f12BodyGeometrySnapshotSource, $ug11ExtrudeSupportSource, $v2SketchRevolveFactorySource, $ug11RevolveSupportSource, $ug11RevolveAdapterSource, $ug11BooleanFactorySource, $ug11BooleanSupportSource, $ug11BooleanAdapterSource, $ug11BoxEdgeSupportSource, $ug11ChamferFactorySource, $ug11ChamferSupportSource, $ug11ChamferAdapterSource, $m3FactorySource, $v2SketchFactorySource, $v2SketchPatternFactorySource, $v2ProfileAnalyzerSource, $targetSource) + $ug11ReadSources + $ug11EdgeBlendSources + $ug11FeatureMirrorSources + $ug11FeaturePatternSources + $ug11HoleSources + $ug11ThreadSources + $ug11SpatialCurveSources + $ug11SweepSources
    $directSources += $ug11ReferenceSources + $ug11CompositionSources
    if ($TargetFamily -eq 'UG11DirectParameterExperimental' -or $TargetFamily -eq 'UG11DirectParameterTrial' -or $TargetFamily -eq 'UG11Direct') {
        $directSources += @((Join-Path $sourceRoot 'session\Ug11SaveParameterAdapter.cs'), (Join-Path $sourceRoot 'session\Ug11SaveReload.cs'))
    }
    Invoke-M2Csc "M2Entry.dll ($TargetFamily)" 'library' $entryDll (@($refs) + @($bridgeDll, $nxOpen, $nxUf, $nxUtilities, $nxUi)) $directSources
} else {
    Invoke-M2Csc 'M2Entry.dll' 'library' $entryDll (@($refs) + @($bridgeDll, $nxOpen, $nxUf, $nxUtilities, $nxUi)) @($entrySource, $featureNameHelperSource, $simpleFeatureVerificationSource, $adapterSource, $planarSelectorSource, $v3ReferenceSource, $v3ReferenceDetailSource, $v3ReferenceGeometrySource, $v3ParameterBindingSource, $v3CompositionSources[0], $v3CompositionSources[1], $v3CompositionSources[2], $f20AdapterSource, $f21FactorySource, $f21AdapterSource, $f21GeometrySource, $f21DefinitionComparisonSource, $m3FactorySource, $v2SketchFactorySource, $v2SketchCornerFactorySource, $v2SketchCornerAdapterSource, $v2SketchOffsetFactorySource, $v2SketchOffsetAdapterSource, $v2SketchPatternFactorySource, $v2SketchPatternAdapterSource, $v2SketchProjectionFactorySource, $v2SketchProjectionAdapterSource, $v2SketchReferenceConversionFactorySource, $v2SketchReferenceConversionAdapterSource, $v2SketchRevolveFactorySource, $v2SketchRevolveAdapterSource, $v2BooleanFactorySource, $v2BooleanAdapterSource, $v2EdgeBlendFactorySource, $v2EdgeBlendAdapterSource, $v2EdgeBlendCoverageSource, $v2ChamferFactorySource, $v2ChamferAdapterSource, $v2ChamferCoverageSource, $v2FeaturePatternFactorySource, $v2FeaturePatternAdapterSource, $v2FeaturePatternCoverageSource, $v2FeatureMirrorFactorySource, $v2FeatureMirrorAdapterSource, $v2FeatureMirrorCoverageSource, $v2FeatureMirrorComparisonSource, $v2HoleFactorySource, $v2HoleAdapterSource, $v2HoleCoverageSource, $f14ThreadStandardSource, $v2ProfileAnalyzerSource, $f12BodyGeometrySnapshotSource, $f12ExtrudePreservationSource, $m7FactorySource, $targetSource)
}
Invoke-M2Csc 'M2Startup.dll' 'library' $startupDll (@($refs) + @($nxOpen, $nxUtilities)) @($startupSource, $targetSource)

$bridgeFamily = if ($sdkVersion -eq 11) { 'UG11' } elseif ($sdkVersion -eq 2506) { 'NX2506' } else { 'NX' + $sdkVersion }
$metadata = [ordered]@{ schema_version = 1; bridge_family = $bridgeFamily; nxopen_version = $nxOpenVersion; build_flavor = $TargetFamily }
[System.IO.File]::WriteAllText($metadataPath, ($metadata | ConvertTo-Json), [System.Text.UTF8Encoding]::new($false))

Write-Output ''
Write-Output 'build complete'
if ($TargetFamily -eq 'Full') {
    Write-Output 'Optional P3 reference detail additionally requires tools/build/build-reference-native.ps1 in the same isolated output directory.'
} elseif ($TargetFamily -eq 'UG11Minimum') {
    Write-Output 'UG11 minimum: transport diagnostics only; native model takeover is unavailable.'
} elseif ($TargetFamily -eq 'UG11DirectTrial' -or $TargetFamily -eq 'UG11DirectParameterTrial') {
    Write-Output 'UG11 direct trial: execution gates are enabled only for an authorized isolated trial; not a release build.'
} elseif ($TargetFamily -eq 'UG11Direct') {
    Write-Output 'UG11 direct: build only after the scoped A3.2/A3.3 acceptance evidence is complete.'
} elseif ($TargetFamily -eq 'UG11DirectExperimental' -or $TargetFamily -eq 'UG11DirectParameterExperimental') {
    Write-Output 'UG11 direct experimental: not a release build; native feature operations require verification.'
} else {
    Write-Output 'UG11 read only: limited inventory, no native writes or save-copy operations.'
}
foreach ($artifact in @($bridgeDll, $helperExe, $entryDll, $startupDll, $metadataPath)) {
    $item = Get-Item -LiteralPath $artifact
    [pscustomobject]@{ path = $item.FullName; bytes = $item.Length }
}
