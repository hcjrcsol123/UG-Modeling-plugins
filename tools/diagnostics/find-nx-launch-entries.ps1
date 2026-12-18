#requires -Version 7.0
# Read shortcut identities without displaying launch arguments or environment values.
param(
    [Parameter(Mandatory=$true)][string]$NxExe,
    [string]$ShortcutPath = ''
)
$ErrorActionPreference = 'Stop'
if (-not [IO.Path]::IsPathFullyQualified($NxExe)) { throw 'NxExe must be an absolute path.' }
$selectedExe = [IO.Path]::GetFullPath($NxExe)
if ([IO.Path]::GetFileName($selectedExe) -ine 'ugraf.exe') { throw 'NxExe must identify ugraf.exe.' }
$searchRoots = @([Environment]::GetFolderPath('DesktopDirectory'), [Environment]::GetFolderPath('CommonDesktopDirectory'), [Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('CommonPrograms'))
$paths = [Collections.Generic.List[string]]::new()
if ($ShortcutPath) {
    if (-not [IO.Path]::IsPathFullyQualified($ShortcutPath) -or [IO.Path]::GetExtension($ShortcutPath) -ine '.lnk') { throw 'LaunchShortcut must be an absolute .lnk path.' }
    $paths.Add([IO.Path]::GetFullPath($ShortcutPath))
} else {
    foreach ($root in @($searchRoots | Where-Object { $_ } | Select-Object -Unique)) {
        foreach ($entry in @(Get-ChildItem -LiteralPath $root -Filter '*.lnk' -File -Recurse -ErrorAction SilentlyContinue)) {
            if (-not $paths.Contains($entry.FullName)) { $paths.Add($entry.FullName) }
        }
    }
}
$shell = New-Object -ComObject WScript.Shell
$entries = @($paths | ForEach-Object {
    $path = $_
    $status = 'unreadable'
    $argumentMode = 'unavailable'
    $workingDirectory = $null
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        try {
            $shortcut = $shell.CreateShortcut($path)
            $target = [Environment]::ExpandEnvironmentVariables([string]$shortcut.TargetPath)
            $arguments = ([string]$shortcut.Arguments).Trim()
            $argumentMode = if (-not $arguments) { 'none' } elseif ($arguments -ieq '-nx') { 'nx' } else { 'custom' }
            $workingDirectory = [string]$shortcut.WorkingDirectory
            if ([IO.Path]::IsPathFullyQualified($target) -and [string]::Equals([IO.Path]::GetFullPath($target),$selectedExe,[StringComparison]::OrdinalIgnoreCase)) { $status = 'matches_selected_nx' }
            else { $status = 'different_or_unconfirmed_target' }
        } catch { $status = 'unreadable' }
    }
    [ordered]@{name=[IO.Path]::GetFileNameWithoutExtension($path); path=$path; status=$status; argument_mode=$argumentMode; working_directory=$workingDirectory}
})
if (-not $ShortcutPath) { $entries = @($entries | Where-Object { $_.status -eq 'matches_selected_nx' }) }
[ordered]@{schema_version=1; selected_executable=$selectedExe; entries=$entries;
    guidance='Choose the shortcut you normally use with the required license. A wrapper or script whose target is not the selected ugraf.exe cannot be verified; ask its administrator for a directly matching NX shortcut or confirm direct launch.'} | ConvertTo-Json -Depth 5
