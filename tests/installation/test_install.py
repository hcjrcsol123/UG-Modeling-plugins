"""Isolated offline update checks; never touches an installed application."""
import ctypes
from ctypes import wintypes
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
INSTALLER = ROOT / 'tools/install/install-local.ps1'


class InstallTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='nx-install-test-')
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        self.install = self.base / 'install'
        self.build = self.base / 'build'
        self.install.mkdir(); self.build.mkdir()
        self.coordination = self.base / 'test-journal-coordination'
        self.coordination.mkdir()
        (self.install / 'installation.json').write_text(json.dumps({'source_root': str(ROOT), 'version': 'old', 'unrelated': 'preserve'}), encoding='utf8')
        self.config_bytes = json.dumps({'pipe_name':'fixture','token_file':str(self.install/'token.txt'),
                                        'helper_path':str(self.install/'app/workspace/build/current/M2/M2JsonlHelper.exe')}).encode('utf8')
        (self.install / 'mcp-config.json').write_bytes(self.config_bytes)
        (self.install / 'token.txt').write_bytes(b'private-token-not-read-or-changed')
        (self.install / 'README.md').write_bytes(b'personal-readme-preserved')
        (self.install / 'app/src/nx_sketch_mcp').mkdir(parents=True)
        (self.install / 'app/src/nx_sketch_mcp/server.py').write_bytes(b'old server sentinel')
        stale = self.install / 'app/src/nx_sketch_mcp/v3'
        stale.mkdir()
        for name in ('service.py', 'ir.py', 'regional_construction.py', 'construction_domain.py', 'flank_parameters.py'):
            (stale / name).write_text("raise RuntimeError('stale historical module loaded')\n", encoding='utf8')
        (self.install / 'app/private').mkdir()
        (self.install / 'app/private/extra.txt').write_bytes(b'private-app-sentinel')
        for name in ('M2Bridge.dll', 'M2Entry.dll', 'M2JsonlHelper.exe', 'M2Startup.dll', 'ReferenceGeometryNative.dll'):
            (self.build / name).write_bytes(('fixture-' + name).encode())


    def invoke(self, version='', clean=False):
        # Execute the production script text with only its source and shared
        # journal-gate roots redirected to this fixture. No real global files
        # or session gate are opened by an installer test.
        wrapper = r"""
$ErrorActionPreference='Stop'
$text=[IO.File]::ReadAllText($env:NX_TEST_INSTALLER)
$originalProject = "`$projectRoot = (Resolve-Path -LiteralPath (Join-Path `$PSScriptRoot '../..')).Path.TrimEnd('\','/')"
$originalGate = "`$coordinationRoot = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.codex/nx-sketch-mcp/journal-coordination'"
if (-not $text.Contains($originalProject) -or -not $text.Contains($originalGate)) { throw 'Test injection anchors changed.' }
$text=$text.Replace($originalProject, '`$projectRoot = $env:NX_TEST_PROJECT')
$text=$text.Replace($originalGate, '`$coordinationRoot = $env:NX_TEST_GATE')
$options=@{}; if ($env:NX_TEST_CLEAN -eq '1') { $options['CleanReplace']=$true }
& ([scriptblock]::Create($text)) -InstallRoot $env:NX_TEST_INSTALL -BuildRoot $env:NX_TEST_BUILD -Version $env:NX_TEST_VERSION @options
"""
        # Single-quoted PowerShell replacement text must contain the variable,
        # not an escaped backtick.
        wrapper = wrapper.replace("'`$projectRoot", "'$projectRoot").replace("'`$coordinationRoot", "'$coordinationRoot")
        env = os.environ.copy()
        env.update(NX_TEST_INSTALLER=str(INSTALLER), NX_TEST_PROJECT=str(ROOT), NX_TEST_GATE=str(self.coordination),
                   NX_TEST_INSTALL=str(self.install), NX_TEST_BUILD=str(self.build), NX_TEST_VERSION=version,
                   NX_TEST_CLEAN='1' if clean else '0')
        return subprocess.run(['pwsh','-NoProfile','-NonInteractive','-Command',wrapper], env=env,
                              cwd=ROOT, capture_output=True, text=True, encoding='utf8', errors='replace', timeout=180)


    def test_update_preserves_private_data_and_runs_offline(self):
        result = self.invoke()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn('offline MCP verification passed', result.stdout)
        for path, expected in [('mcp-config.json', self.config_bytes),
                               ('token.txt', b'private-token-not-read-or-changed'),
                               ('app/private/extra.txt', b'private-app-sentinel')]:
            self.assertEqual((self.install / path).read_bytes(), expected)
        self.assertEqual((self.install/'README.md').read_bytes(), (ROOT/'docs/installed-README.md').read_bytes())
        self.assertIn('stale historical module loaded', (self.install / 'app/src/nx_sketch_mcp/v3/service.py').read_text(encoding='utf8'))
        metadata = json.loads((self.install / 'installation.json').read_text(encoding='utf8'))
        self.assertEqual(metadata['source_root'], str(ROOT))
        metadata['source_root'] = str(self.base / 'offline-old-source')
        (self.install / 'installation.json').write_text(json.dumps(metadata), encoding='utf8')
        self.assertEqual(metadata['unrelated'], 'preserve')
        app = self.install / 'app'
        for name in ('M2Bridge.dll', 'M2Entry.dll', 'M2JsonlHelper.exe', 'M2Startup.dll', 'ReferenceGeometryNative.dll'):
            self.assertEqual((app / 'workspace/build/current/M2' / name).read_bytes(), (self.build / name).read_bytes())
        self.assertEqual((app / 'nx-profile/startup/M2Startup.dll').read_bytes(), (self.build / 'M2Startup.dll').read_bytes())
        for name in ('tools/mcp_stdio.py', 'tools/run-mcp.ps1', 'tools/verify-installed-package.py', 'tools/verify-m2-local-network.ps1',
                     'docs/installed-user-guide.md', 'docs/session/session-epoch-takeover.md'):
            self.assertTrue((app / name).is_file(), name)
        check = subprocess.run([os.sys.executable, '-I', '-B', str(app/'tools/verify-installed-package.py'), str(app)],
                               cwd=self.base, capture_output=True, text=True, encoding='utf8', timeout=60)
        self.assertEqual(check.returncode, 0, check.stdout + check.stderr)
        self.assertEqual(json.loads(check.stdout)['installed_stdio'], 'PASS')
        self.assertEqual(json.loads(check.stdout)['native_execution'], 'NOT_RUN')
        self.assertFalse(list(self.install.glob('.nx-install-stage-*')))

    def test_clean_replace_removes_old_managed_app_after_verification(self):
        result = self.invoke(clean=True)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertFalse((self.install/'app/src/nx_sketch_mcp/v3').exists())
        self.assertFalse((self.install/'app/private/extra.txt').exists())
        self.assertTrue((self.install/'app/tools/mcp_stdio.py').is_file())
        self.assertEqual((self.install/'token.txt').read_bytes(), b'private-token-not-read-or-changed')
        self.assertEqual((self.install/'README.md').read_bytes(), (ROOT/'docs/installed-README.md').read_bytes())
        self.assertFalse(list(self.install.glob('.nx-app-backup-*')))
        self.assertFalse(list(self.install.glob('.nx-install-stage-*')))

    def test_clean_replace_rejects_private_token_inside_app(self):
        config = json.loads(self.config_bytes)
        config['token_file'] = str(self.install/'app/private/credential')
        (self.install/'mcp-config.json').write_text(json.dumps(config), encoding='utf8')
        (self.install/'app/private/credential').write_bytes(b'private-token')
        result = self.invoke(clean=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('token must be under the installation root and outside app', result.stderr)
        self.assertEqual((self.install/'app/private/credential').read_bytes(), b'private-token')
        self.assertFalse(list(self.install.glob('.nx-app-backup-*')))

    def test_clean_replace_rolls_back_if_metadata_write_fails(self):
        if os.name != 'nt': self.skipTest('Windows file sharing test')
        target = self.install / 'installation.json'
        kernel = ctypes.WinDLL('kernel32', use_last_error=True)
        kernel.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                                      wintypes.LPVOID, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
        kernel.CreateFileW.restype = wintypes.HANDLE
        kernel.CloseHandle.argtypes = [wintypes.HANDLE]
        handle = kernel.CreateFileW(str(target), 0x80000000, 1, None, 3, 0x80, None)
        self.assertNotEqual(handle, ctypes.c_void_p(-1).value)
        try: result = self.invoke(clean=True)
        finally: kernel.CloseHandle(handle)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual((self.install/'app/private/extra.txt').read_bytes(), b'private-app-sentinel')
        self.assertEqual((self.install/'app/src/nx_sketch_mcp/server.py').read_bytes(), b'old server sentinel')
        self.assertFalse(list(self.install.glob('.nx-app-backup-*')))
        self.assertEqual((self.install/'README.md').read_bytes(), b'personal-readme-preserved')
        stages = list(self.install.glob('.nx-install-stage-*'))
        self.assertEqual(len(stages), 1)
        self.assertTrue((stages[0]/'app/tools/mcp_stdio.py').is_file())

    def test_clean_replace_rejects_reparse_without_touching_target(self):
        if os.name != 'nt': self.skipTest('Windows junction test')
        outside = self.base/'outside'
        outside.mkdir()
        (outside/'keep.txt').write_bytes(b'outside-kept')
        link = self.install/'app/linked-dir'
        created = subprocess.run(['pwsh', '-NoProfile', '-NonInteractive', '-Command',
                                  'New-Item -ItemType Junction -Path $env:NX_LINK -Target $env:NX_TARGET | Out-Null'],
                                 env={**os.environ, 'NX_LINK': str(link), 'NX_TARGET': str(outside)},
                                 capture_output=True, text=True)
        if created.returncode: self.skipTest('Cannot create test junction: ' + created.stderr)
        try:
            result = self.invoke(clean=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('Reparse point in old app', result.stderr)
            self.assertEqual((outside/'keep.txt').read_bytes(), b'outside-kept')
            self.assertEqual((self.install/'app/private/extra.txt').read_bytes(), b'private-app-sentinel')
        finally:
            link.rmdir()

    def test_source_binding_must_be_present_and_match_without_resolving_it(self):
        path = self.install/'installation.json'
        for metadata in ({'version': 'old'}, {'source_root': str(self.base/'different-source')}):
            path.write_text(json.dumps(metadata), encoding='utf8')
            result = self.invoke()
            self.assertNotEqual(result.returncode, 0)
            self.assertIn('source_root', result.stderr)
            self.assertEqual((self.install/'app/src/nx_sketch_mcp/server.py').read_bytes(), b'old server sentinel')

    def test_windows_partially_qualified_private_paths_are_rejected(self):
        if os.name != 'nt': self.skipTest('Windows path qualification')
        metadata_path = self.install/'installation.json'
        original_metadata = metadata_path.read_text(encoding='utf8')
        for path in ('C:relative', r'\rooted-current-drive'):
            with self.subTest(kind='source', path=path):
                metadata_path.write_text(json.dumps({'source_root': path}), encoding='utf8')
                result = self.invoke()
                self.assertNotEqual(result.returncode, 0)
                self.assertIn('source_root must be an absolute path', result.stderr)
            with self.subTest(kind='config', path=path):
                metadata_path.write_text(json.dumps({'source_root': str(ROOT), 'mcp_config': path}), encoding='utf8')
                result = self.invoke(clean=True)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn('configuration path must be absolute', result.stderr)
            with self.subTest(kind='token', path=path):
                metadata_path.write_text(original_metadata, encoding='utf8')
                config = json.loads(self.config_bytes)
                config['token_file'] = path
                (self.install/'mcp-config.json').write_text(json.dumps(config), encoding='utf8')
                result = self.invoke(clean=True)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn('token path is unavailable or not absolute', result.stderr)
        self.assertEqual((self.install/'app/private/extra.txt').read_bytes(), b'private-app-sentinel')

    def test_locked_root_readme_rolls_back_update(self):
        if os.name != 'nt': self.skipTest('Windows file sharing test')
        target = self.install/'README.md'
        kernel = ctypes.WinDLL('kernel32', use_last_error=True)
        kernel.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                                      wintypes.LPVOID, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
        kernel.CreateFileW.restype = wintypes.HANDLE
        kernel.CloseHandle.argtypes = [wintypes.HANDLE]
        handle = kernel.CreateFileW(str(target), 0x80000000, 1, None, 3, 0x80, None)
        self.assertNotEqual(handle, ctypes.c_void_p(-1).value)
        try: result = self.invoke()
        finally: kernel.CloseHandle(handle)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(target.read_bytes(), b'personal-readme-preserved')
        self.assertEqual((self.install/'app/src/nx_sketch_mcp/server.py').read_bytes(), b'old server sentinel')
        self.assertFalse(list(self.install.glob('.nx-install-stage-*')))

    def test_missing_native_dll_rejected_before_replacing_anything(self):
        (self.build / 'ReferenceGeometryNative.dll').unlink()
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('ReferenceGeometryNative.dll', result.stderr)
        self.assertEqual((self.install / 'app/src/nx_sketch_mcp/server.py').read_bytes(), b'old server sentinel')
        self.assertEqual((self.install / 'mcp-config.json').read_bytes(), self.config_bytes)


    def test_requested_version_mismatch_rejected_before_install(self):
        result = self.invoke(version='0.0.0')
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('Requested version differs', result.stderr)
        self.assertEqual((self.install / 'app/src/nx_sketch_mcp/server.py').read_bytes(), b'old server sentinel')
        self.assertEqual((self.install / 'README.md').read_bytes(), b'personal-readme-preserved')
        self.assertFalse(list(self.install.glob('.nx-install-stage-*')))


    def test_unresolved_journal_marker_prevents_replacement(self):
        (self.coordination / 'active.json').write_text('{}', encoding='utf8')
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('active or unresolved', result.stderr)
        self.assertEqual((self.install / 'app/src/nx_sketch_mcp/server.py').read_bytes(), b'old server sentinel')
        self.assertEqual((self.install / 'README.md').read_bytes(), b'personal-readme-preserved')
        self.assertTrue((self.coordination / 'active.json').exists())
        self.assertFalse(list(self.install.glob('.nx-install-stage-*')))


    def test_held_journal_gate_prevents_replacement(self):
        if os.name != 'nt': self.skipTest('Windows file sharing test')
        gate = self.coordination / 'gate.lock'
        gate.write_bytes(b'')
        kernel = ctypes.WinDLL('kernel32', use_last_error=True)
        kernel.CreateFileW.argtypes = [wintypes.LPCWSTR,wintypes.DWORD,wintypes.DWORD,wintypes.LPVOID,wintypes.DWORD,wintypes.DWORD,wintypes.HANDLE]
        kernel.CreateFileW.restype = wintypes.HANDLE
        kernel.CloseHandle.argtypes = [wintypes.HANDLE]
        handle = kernel.CreateFileW(str(gate), 0xC0000000, 0, None, 3, 0x80, None)
        self.assertNotEqual(handle, ctypes.c_void_p(-1).value)
        try: result = self.invoke()
        finally: kernel.CloseHandle(handle)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('journal coordination gate is held', result.stderr)
        self.assertEqual((self.install / 'app/src/nx_sketch_mcp/server.py').read_bytes(), b'old server sentinel')
        self.assertFalse(list(self.install.glob('.nx-install-stage-*')))


    def test_copy_failure_restores_previously_managed_files(self):
        if os.name != 'nt': self.skipTest('Windows file sharing test')
        target = self.install / 'app/src/nx_sketch_mcp/server.py'
        kernel = ctypes.WinDLL('kernel32', use_last_error=True)
        kernel.CreateFileW.argtypes = [wintypes.LPCWSTR,wintypes.DWORD,wintypes.DWORD,wintypes.LPVOID,wintypes.DWORD,wintypes.DWORD,wintypes.HANDLE]
        kernel.CreateFileW.restype = wintypes.HANDLE
        kernel.CloseHandle.argtypes = [wintypes.HANDLE]
        handle = kernel.CreateFileW(str(target), 0x80000000, 1, None, 3, 0x80, None)
        self.assertNotEqual(handle, ctypes.c_void_p(-1).value)
        try: result = self.invoke()
        finally: kernel.CloseHandle(handle)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(target.read_bytes(), b'old server sentinel')
        self.assertEqual((self.install / 'app/private/extra.txt').read_bytes(), b'private-app-sentinel')
        self.assertEqual((self.install / 'token.txt').read_bytes(), b'private-token-not-read-or-changed')
        self.assertFalse((self.install / 'app/src/nx_sketch_mcp/__init__.py').exists())
        self.assertFalse(list(self.install.glob('.nx-install-stage-*')))



class OfflineVerifierTests(unittest.TestCase):
    def test_requires_generic_tools_and_rejects_removed_tools(self):
        required = {'nx_ensure_ready', 'nx_get_capabilities', 'nx_bridge_status', 'nx_bridge_ping',
                    'nx_inspect_reference', 'nx_analyze_v3_reference', 'nx_prepare_v3_composition',
                    'nx_v3_compare_design_options'}
        removed = {'nx_v3_review_disk_source', 'nx_v3_export_reviewed_ug11',
                   'nx_v3_start_parametric_file_analysis', 'nx_v3_get_parametric_file_analysis'}
        with tempfile.TemporaryDirectory(prefix='nx-verifier-test-') as directory:
            app = Path(directory) / 'app'
            launcher = app / 'tools/mcp_stdio.py'
            launcher.parent.mkdir(parents=True)
            for names, expected in [(required, 0), *[(required - {name}, 1) for name in required],
                                    *[(required | {name}, 1) for name in removed]]:
                responses = [
                    {'jsonrpc': '2.0', 'id': 1, 'result': {'protocolVersion': '2025-11-25',
                        'serverInfo': {'version': 'test'}}},
                    {'jsonrpc': '2.0', 'id': 2, 'result': {'tools': [{'name': name} for name in names]}},
                ]
                launcher.write_text('import json\nprint(' + repr('\n'.join(json.dumps(r) for r in responses)) + ')\n', encoding='utf8')
                result = subprocess.run([os.sys.executable, '-I', '-B', str(ROOT/'tools/install/verify-installed-package.py'),
                                         str(app)], cwd=directory, capture_output=True, text=True, timeout=60)
                self.assertEqual(result.returncode == 0, expected == 0, (names, result.stderr))


class SourceLauncherCompatibilityTests(unittest.TestCase):
    def test_old_and_new_stdio_launchers_match(self):
        with tempfile.TemporaryDirectory(prefix='nx-launcher-test-') as directory:
            config = Path(directory) / 'config.json'
            config.write_text('{}', encoding='utf8')
            requests = [
                {'jsonrpc': '2.0', 'id': 1, 'method': 'initialize', 'params': {
                    'protocolVersion': '2025-11-25', 'capabilities': {},
                    'clientInfo': {'name': 'launcher-check', 'version': '1'}}},
                {'jsonrpc': '2.0', 'method': 'notifications/initialized', 'params': {}},
                {'jsonrpc': '2.0', 'id': 2, 'method': 'tools/list', 'params': {}},
            ]
            wire = ''.join(json.dumps(item) + '\n' for item in requests)
            commands = [
                [os.sys.executable, '-I', '-B', str(ROOT / path), '--config', str(config)]
                for path in ('tools/mcp_stdio.py', 'tools/runtime/mcp_stdio.py')
            ] + [
                ['pwsh', '-NoProfile', '-NonInteractive', '-File', str(ROOT / path), '-Config', str(config)]
                for path in ('tools/run-mcp.ps1', 'tools/runtime/run-mcp.ps1')
            ]
            results = []
            for command in commands:
                result = subprocess.run(command, input=wire, capture_output=True, text=True,
                                        encoding='utf8', errors='replace', timeout=60, cwd=directory)
                self.assertEqual(result.returncode, 0, result.stderr)
                responses = [json.loads(line) for line in result.stdout.splitlines()]
                self.assertEqual(len(responses), 2)
                self.assertEqual(len(responses[1]['result']['tools']), 47)
                results.append(responses)
            self.assertTrue(all(result == results[0] for result in results[1:]))


if __name__ == '__main__': unittest.main()
