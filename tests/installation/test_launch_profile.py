"""Exercise the Windows shortcut launch options with a disposable argument recorder."""
from pathlib import Path
import os
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import sys


ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "src"))
from nx_sketch_mcp import journal


@unittest.skipUnless(os.name == "nt", "Windows shortcut launch contract")
class LaunchProfileTest(unittest.TestCase):
    def test_journal_uses_the_selected_nx_directory(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            executable = root / "selected" / "NXBIN" / "ugraf.exe"
            executable.parent.mkdir(parents=True)
            runner = executable.with_name("run_journal.exe")
            runner.touch()
            request = {"operation_id": "selected-runner", "language": "python",
                       "script_content": "pass", "args": [], "observation_root": str(root), "timeout_seconds": 5}
            with patch.object(journal, "_root", return_value=root / "journal"), patch.object(journal.subprocess, "Popen") as spawn:
                with self.assertRaisesRegex(ValueError, "launch.nx_executable"):
                    journal.submit(request, nx_executable=None)
                recorded = journal.submit(request, nx_executable=executable)
                self.assertEqual(recorded["request"]["runner"], str(runner))
                spawn.assert_called_once()

    def test_shortcut_direct_and_retargeted_entry(self):
        with tempfile.TemporaryDirectory(prefix="nx icon arguments ") as directory:
            harness = Path(directory) / "check.ps1"
            harness.write_text(r"""
param($Launcher)
$ErrorActionPreference = 'Stop'
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($Launcher, [ref]$tokens, [ref]$errors)
foreach ($name in @('Get-NxStartOptions','Test-AbsoluteWindowsPath')) {
    $node = $ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name}, $true)
    Invoke-Expression $node.Extent.Text
}
$base = $PSScriptRoot
$exe = Join-Path $base 'record.exe'
$work = (New-Item -ItemType Directory -Path (Join-Path $base 'shortcut cwd')).FullName
$source = @'
using System;
using System.IO;
class Recorder { public static void Main(string[] args) {
    File.WriteAllLines(Environment.GetEnvironmentVariable("NX_TEST_OUTPUT"),
        new string[] {Environment.CurrentDirectory, String.Join("|", args)});
} }
'@
Add-Type -TypeDefinition $source -OutputAssembly $exe -OutputType ConsoleApplication
$iconPath = Join-Path $base 'daily.lnk'
$icon = (New-Object -ComObject WScript.Shell).CreateShortcut($iconPath)
$icon.TargetPath = $exe
$icon.Arguments = '-nx "test argument"'
$icon.WorkingDirectory = $work
$icon.Save()
$env:NX_TEST_OUTPUT = Join-Path $base 'result.txt'
$profileData = [pscustomobject]@{shortcut_path=$iconPath}
$options = Get-NxStartOptions $profileData $exe
$process = Start-Process @options -WindowStyle Hidden -Wait -PassThru
$rows = [IO.File]::ReadAllLines($env:NX_TEST_OUTPUT)
if ($process.ExitCode -ne 0 -or $rows[0] -ne $work -or $rows[1] -cne '-nx|test argument') { throw 'Shortcut argument or directory mismatch' }
foreach ($nxMode in @($true, $false)) {
    $options = Get-NxStartOptions ([pscustomobject]@{nx_mode=$nxMode}) $exe
    if ($options.WorkingDirectory -ne $base -or ($nxMode -and $options.ArgumentList -cne '-nx') -or
        (-not $nxMode -and $options.ContainsKey('ArgumentList'))) { throw 'Direct launch mode mismatch' }
}
$icon.TargetPath = Join-Path $base 'different.exe'
$icon.Save()
try { Get-NxStartOptions $profileData $exe; throw 'Accepted a changed shortcut' }
catch { if ($_.Exception.Message -notlike 'The NX shortcut no longer targets*') { throw } }
""", encoding="utf-8")
            result = subprocess.run(
                ["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                 "-File", str(harness), str(ROOT / "tools/runtime/start-nx-global.ps1")],
                capture_output=True, text=True, errors="replace", timeout=60,
            )
            self.assertEqual(result.returncode, 0, result.stderr)
