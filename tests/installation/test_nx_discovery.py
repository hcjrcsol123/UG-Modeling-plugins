"""Read-only installation discovery with temporary versioned file fixtures."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / 'tools/diagnostics/find-nx-installations.ps1'


class DiscoveryTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='nx-discovery-test-')
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)

    def fixture(self, name, version):
        root = self.base / name
        managed = root / 'NXBIN/managed'
        managed.mkdir(parents=True)
        dll = managed / 'NXOpen.dll'
        script = r'''
$source = '[assembly: System.Reflection.AssemblyVersion("' + $env:NX_TEST_VERSION + '")]' +
          '[assembly: System.Reflection.AssemblyFileVersion("' + $env:NX_TEST_VERSION + '")] public class Fixture {}'
Add-Type -TypeDefinition $source -OutputAssembly $env:NX_TEST_DLL
'''
        env = os.environ.copy()
        env.update(NX_TEST_VERSION=version, NX_TEST_DLL=str(dll))
        # Windows PowerShell's compiler emits the Win32 file-version resource
        # read by the detector. PowerShell 7 Add-Type only emitted CLR metadata here.
        subprocess.run(['powershell.exe', '-NoProfile', '-NonInteractive', '-Command', script], env=env,
                       check=True, capture_output=True, text=True, timeout=60)
        shutil.copyfile(dll, root / 'NXBIN/ugraf.exe')
        shutil.copyfile(dll, root / 'NXBIN/run_journal.exe')
        for name in ('NXOpen.UF.dll', 'NXOpen.Utilities.dll', 'NXOpenUI.dll'):
            shutil.copyfile(dll, managed / name)
        return root

    def invoke(self, roots, selected=None, extra_env=None):
        wrapper = r'''
$roots = @(ConvertFrom-Json $env:NX_TEST_ROOTS)
$options = @{NxRoot = $roots}
if ($env:NX_TEST_SELECTED) { $options.SelectRoot = $env:NX_TEST_SELECTED }
& $env:NX_TEST_SCRIPT @options
'''
        env = os.environ.copy()
        env.pop('SPLM_LICENSE_SERVER', None)
        env.pop('UGS_LICENSE_SERVER', None)
        env.update(NX_TEST_ROOTS=json.dumps([str(p) for p in roots]),
                   NX_TEST_SELECTED=str(selected or ''), NX_TEST_SCRIPT=str(SCRIPT))
        if extra_env:
            env.update(extra_env)
        result = subprocess.run(['pwsh', '-NoProfile', '-NonInteractive', '-Command', wrapper], env=env,
                                cwd=ROOT, capture_output=True, text=True, encoding='utf8', timeout=60)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        return json.loads(result.stdout)

    def test_single_ug11_and_license_scope(self):
        root = self.fixture('ug11', '11.0.0.33')
        report = self.invoke([root], extra_env={'SPLM_LICENSE_SERVER': 'private-license-value'})
        self.assertEqual(report['result'], 'selected')
        self.assertEqual(Path(report['selected_root']), root)
        candidate = report['candidates'][0]
        self.assertEqual(candidate['family'], 'UG11')
        self.assertEqual(candidate['files']['ugraf']['file_version'], '11.0.0.33')
        self.assertEqual(candidate['files']['nxopen']['file_version'], '11.0.0.33')
        self.assertEqual(candidate['missing'], [])
        self.assertEqual(report['license_environment']['operation_license'], 'not_tested')
        self.assertTrue(report['license_environment']['configured'])
        self.assertEqual(report['license_environment']['sources']['SPLM_LICENSE_SERVER'], 'Process')
        self.assertNotIn('private-license-value', json.dumps(report))

    def test_two_versions_require_and_respect_selection(self):
        ug = self.fixture('ug11', '11.0.0.33')
        nx = self.fixture('nx2506', '2506.0.0.0')
        report = self.invoke([ug, nx])
        self.assertEqual(report['result'], 'selection_required')
        self.assertIsNone(report['selected_root'])
        self.assertEqual([c['family'] for c in report['candidates']], ['UG11', 'NX2506'])
        for root in (ug, nx):
            report = self.invoke([ug, nx], root)
            self.assertEqual(report['result'], 'selected')
            self.assertEqual(Path(report['selected_root']), root)

    def test_missing_and_incomplete_roots(self):
        missing = self.base / 'absent'
        report = self.invoke([missing, self.base / 'also-absent'])
        self.assertEqual(report['result'], 'not_found')
        self.assertEqual(set(report['candidates'][0]['missing']), {
            'ugraf', 'run_journal', 'nxopen', 'nxopen_uf', 'nxopen_utilities', 'nxopen_ui'})
        root = self.fixture('partial', '11.0.0.33')
        self.assertEqual(self.invoke([missing, root])['selected_root'], str(root))
        (root / 'NXBIN/managed/NXOpen.UF.dll').unlink()
        report = self.invoke([root], root)
        self.assertEqual(report['result'], 'selection_unconfirmed')
        self.assertEqual(report['candidates'][0]['missing'], ['nxopen_uf'])


if __name__ == '__main__':
    unittest.main()
