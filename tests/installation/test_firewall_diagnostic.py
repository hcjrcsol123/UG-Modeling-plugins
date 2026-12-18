"""Offline contract checks for the read-only firewall diagnostic."""
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / 'tools/diagnostics/verify-nx-local-network.ps1'

WRAPPER = r'''
function Get-NetFirewallProfile { param($PolicyStore)
    if ($PolicyStore -ne 'ActiveStore') { throw 'Wrong policy store' }
    if ($env:NX_CASE -eq 'denied') { throw 'fixture access denied' }
    $merge = if ($env:NX_CASE -in @('merge_disabled','group_policy')) { 'False' }
             elseif ($env:NX_CASE -eq 'merge_unspecified') { 'NotConfigured' } else { 'True' }
    [pscustomobject]@{Name='Private'; Enabled='True'; AllowLocalFirewallRules=$merge}
}
function Get-NetConnectionProfile { [pscustomobject]@{NetworkCategory='Private'} }
function Get-NetFirewallRule { param($PolicyStore, $Name)
    if ($PolicyStore -ne 'ActiveStore') { throw 'Wrong policy store' }
    if ($env:NX_CASE -eq 'missing') { throw 'fixture rule not found' }
    $enforcement = if ($env:NX_CASE -eq 'inactive') { @('ProfileInactive') } else { @('Enforced','ProfileInactive') }
    $source = if ($env:NX_CASE -eq 'group_policy') { 'GroupPolicy' }
              elseif ($env:NX_CASE -eq 'source_unknown') { 'Dynamic' } else { 'Local' }
    if ($env:NX_CASE -in @('other_executable','dual_version')) {
        [pscustomobject]@{Name='nx-sketch-mcp-local-only-ugraf'; Program='C:\other\ugraf.exe'}
    }
    if ($env:NX_CASE -ne 'other_executable') {
        [pscustomobject]@{Name='nx-sketch-mcp-local-only-ugraf-selected'; Program=$env:NX_EXE; Enabled='True'; Direction='Inbound'; Action='Block'; Profile='Any'; EnforcementStatus=$enforcement; PolicyStoreSourceType=$source}
    }
}
function Get-NetFirewallApplicationFilter { process {
    [pscustomobject]@{Program=$_.Program}
} }
function Get-NetFirewallPortFilter { process {
    $protocol = if ($env:NX_CASE -eq 'mismatch') { 'UDP' } else { 'TCP' }
    $remote = if ($env:NX_CASE -eq 'remote_port') { '1234' } else { 'Any' }
    [pscustomobject]@{Protocol=$protocol; LocalPort='Any'; RemotePort=$remote}
} }
function Get-NetFirewallAddressFilter { process {
    $local = if ($env:NX_CASE -eq 'local_address') { '127.0.0.1' }
             elseif ($env:NX_CASE -eq 'filter_unknown') { $null } else { 'Any' }
    [pscustomobject]@{LocalAddress=$local; RemoteAddress='Any'}
} }
& $env:NX_SCRIPT -NxExe $env:NX_EXE
'''


class FirewallDiagnosticTests(unittest.TestCase):
    def test_effective_policy_and_unknown_results(self):
        with tempfile.TemporaryDirectory(prefix='nx-firewall-test-') as directory:
            exe = Path(directory) / 'ugraf.exe'
            exe.touch()
            for case, status in [('match', 'confirmed'), ('dual_version', 'confirmed'),
                                 ('other_executable', 'not_configured'), ('mismatch', 'not_configured'),
                                 ('local_address', 'not_configured'), ('remote_port', 'not_configured'),
                                 ('merge_disabled', 'not_configured'), ('merge_unspecified', 'unconfirmed'),
                                 ('group_policy', 'confirmed'), ('source_unknown', 'unconfirmed'),
                                 ('filter_unknown', 'unconfirmed'), ('inactive', 'unconfirmed'),
                                 ('missing', 'unconfirmed'), ('denied', 'unconfirmed')]:
                with self.subTest(case=case):
                    env = os.environ.copy()
                    env.update(NX_CASE=case, NX_EXE=str(exe), NX_SCRIPT=str(SCRIPT))
                    result = subprocess.run(['powershell.exe', '-NoProfile', '-NonInteractive',
                                             '-ExecutionPolicy', 'Bypass', '-Command', WRAPPER],
                                            env=env, cwd=ROOT, capture_output=True, text=True,
                                            encoding='utf8', errors='replace', timeout=30)
                    report = json.loads(result.stdout)
                    self.assertEqual(report['status'], status)
                    self.assertEqual(report['inbound_isolation_configured'], status == 'confirmed')
                    self.assertEqual(result.returncode == 0, status == 'confirmed')
                    self.assertTrue(report['reason'])
                    self.assertTrue(report['next_step'])
                    self.assertFalse(report['changed_firewall'])
                    if case in ('missing', 'denied'):
                        self.assertTrue(report['error_id'])
                        self.assertNotIn('fixture', report['reason'])


if __name__ == '__main__':
    unittest.main()
