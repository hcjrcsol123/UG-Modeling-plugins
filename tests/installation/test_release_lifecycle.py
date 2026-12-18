"""Offline release lifecycle on disposable fixtures; does not launch NX.

The bridge and NX files are deliberately nonfunctional fixtures. Only the
extracted installer's journal gate and launch mutex use isolated test names.
One test also injects a commit failure in its extracted installer copy.
"""
import ctypes
from ctypes import wintypes
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
import zipfile

ROOT = Path(__file__).resolve().parents[2]
BUILD = ROOT / 'tools/build/build-release.ps1'
NATIVE = ('M2Bridge.dll', 'M2Entry.dll', 'M2JsonlHelper.exe',
          'M2Startup.dll', 'ReferenceGeometryNative.dll')
GATE_ANCHOR = "$coordinationRoot = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.codex/nx-sketch-mcp/journal-coordination'"
MUTEX_ANCHOR = "$launchMutex = [Threading.Mutex]::new($false, ('Global\\NxSketchMcpDedicatedLaunch-' + $userSid))"
SEARCH_ANCHOR = "$searchRoots = @([Environment]::GetFolderPath('DesktopDirectory'), [Environment]::GetFolderPath('CommonDesktopDirectory'), [Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('CommonPrograms'))"


def run(args, cwd, env=None, input_text=None):
    return subprocess.run(args, cwd=cwd, env=env, input=input_text, capture_output=True,
                          text=True, encoding='utf8', errors='replace', timeout=180)


@unittest.skipUnless(os.name == 'nt', 'Windows release builder')
class ReleaseBuildMetadataTests(unittest.TestCase):
    def test_rejects_shared_or_mismatched_build_provenance(self):
        with tempfile.TemporaryDirectory(prefix='nx-build-metadata-') as directory:
            base = Path(directory)
            nx = base/'nx'
            ug = base/'ug'
            nx.mkdir()
            ug.mkdir()
            nx_record = dict(schema_version=1, bridge_family='NX2506', nxopen_version='2506.0.0.0', build_flavor='Full')
            ug_record = dict(schema_version=1, bridge_family='UG11', nxopen_version='11.0.0.33', build_flavor='UG11ReadOnly')
            (nx/'bridge-build.json').write_text(json.dumps(nx_record), encoding='utf8')
            (ug/'bridge-build.json').write_text(json.dumps(ug_record), encoding='utf8')
            def build(ug_root, sdk):
                return run(['pwsh', '-NoProfile', '-NonInteractive', '-File', str(BUILD),
                            '-BuildRoot', str(nx), '-Ug11BuildRoot', str(ug_root),
                            '-NxOpenVersion', '2506.0.0.0', '-Ug11NxOpenVersion', sdk,
                            '-OutputZip', str(base/'unused.zip')], base)
            result = build(nx, '11.0.0.33')
            self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn('separate bridge build roots', result.stderr)
            result = build(ug, '11.0.0.34')
            self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn('metadata does not match', result.stderr)
            ug_record['bridge_family'] = 'NX2506'
            (ug/'bridge-build.json').write_text(json.dumps(ug_record), encoding='utf8')
            result = build(ug, '11.0.0.33')
            self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn('metadata does not match', result.stderr)
            ug_record['bridge_family'] = 'UG11'
            ug_record['build_flavor'] = 'Full'
            (ug/'bridge-build.json').write_text(json.dumps(ug_record), encoding='utf8')
            result = build(ug, '11.0.0.33')
            self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertIn('Unsupported bridge build flavor', result.stderr)
            for flavor in ('UG11DirectExperimental', 'UG11DirectParameterExperimental',
                           'UG11DirectTrial', 'UG11DirectParameterTrial'):
                with self.subTest(flavor=flavor):
                    ug_record['build_flavor'] = flavor
                    (ug/'bridge-build.json').write_text(json.dumps(ug_record), encoding='utf8')
                    result = build(ug, '11.0.0.33')
                    self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
                    self.assertIn('Unsupported bridge build flavor', result.stderr)
            self.assertFalse((base/'unused.zip').exists())

    def test_direct_flavor_is_recorded_in_fixture_package(self):
        with tempfile.TemporaryDirectory(prefix='nx-build-direct-') as directory:
            base = Path(directory)
            nx, ug = base/'nx', base/'ug'
            nx.mkdir()
            ug.mkdir()
            for root, family, version, flavor, names in (
                (nx, 'NX2506', '2506.0.0.0', 'Full', NATIVE),
                (ug, 'UG11', '11.0.0.33', 'UG11Direct', NATIVE),
            ):
                (root/'bridge-build.json').write_text(json.dumps(dict(schema_version=1, bridge_family=family,
                    nxopen_version=version, build_flavor=flavor)), encoding='utf8')
                for name in names:
                    (root/name).write_bytes((family + ': disposable fixture: ' + name).encode())
            archive = base/'fixture.zip'
            result = run(['pwsh', '-NoProfile', '-NonInteractive', '-File', str(BUILD),
                          '-BuildRoot', str(nx), '-Ug11BuildRoot', str(ug),
                          '-NxOpenVersion', '2506.0.0.0', '-Ug11NxOpenVersion', '11.0.0.33',
                          '-OutputZip', str(archive)], base)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            with zipfile.ZipFile(archive) as package:
                manifest = json.loads(package.read('release.json'))
                self.assertEqual(manifest['bridge_flavors'], {'UG11': 'UG11Direct', 'NX2506': 'Full'})
                self.assertEqual(manifest['families']['UG11'], '11.0.0.33')
                names = set(package.namelist())
                self.assertIn('app/native/UG11/M2/M2Entry.dll', names)
                self.assertIn('app/native/UG11/nx-profile/startup/M2Startup.dll', names)
                self.assertIn('app/native/UG11/M2/ReferenceGeometryNative.dll', names)


@unittest.skipUnless(os.name == 'nt', 'Windows release and file locking')
class ReleaseLifecycleTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory(prefix='nx-release-suite-')
        cls.addClassCleanup(cls.temp.cleanup)
        cls.base = Path(cls.temp.name)
        archive = os.environ.get('NX_A2_RELEASE_ZIP')
        if archive:
            cls.archive = cls.base / 'release.zip'
            shutil.copyfile(Path(archive).resolve(strict=True), cls.archive)
        else:
            bridge = cls.base / 'bridge-fixture'
            bridge.mkdir()
            for name in NATIVE:
                (bridge / name).write_bytes(('nonfunctional test fixture: ' + name).encode())
            (bridge/'bridge-build.json').write_text(json.dumps(dict(schema_version=1, bridge_family='NX2506',
                nxopen_version='2506.0.0.0', build_flavor='Full')), encoding='utf8')
            ug_bridge = cls.base / 'ug11-fixture'
            ug_bridge.mkdir()
            for name in NATIVE:
                (ug_bridge / name).write_bytes(('UG11 fixture: ' + name).encode())
            (ug_bridge/'bridge-build.json').write_text(json.dumps(dict(schema_version=1, bridge_family='UG11',
                nxopen_version='11.0.0.33', build_flavor='UG11Direct')), encoding='utf8')
            cls.archive = cls.base / 'release.zip'
            built = run(['pwsh', '-NoProfile', '-NonInteractive', '-File', str(BUILD),
                         '-BuildRoot', str(bridge), '-OutputZip', str(cls.archive),
                         '-NxOpenVersion', '2506.0.0.0', '-Ug11BuildRoot', str(ug_bridge),
                         '-Ug11NxOpenVersion', '11.0.0.33'], cls.base)
            if built.returncode:
                raise AssertionError('fixture package build failed:\n' + built.stdout + built.stderr)

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='nx-release-test-')
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        self.package = self.base / 'extracted-release'
        self.package.mkdir()
        with zipfile.ZipFile(self.archive) as archive:
            archive.extractall(self.package)
        script = self.package / 'install.ps1'
        text = script.read_text(encoding='utf8')
        self.assertEqual(text.count(GATE_ANCHOR), 1, 'journal isolation anchor changed')
        self.assertEqual(text.count(MUTEX_ANCHOR), 1, 'mutex isolation anchor changed')
        text = text.replace(GATE_ANCHOR, '$coordinationRoot = $env:NX_TEST_GATE')
        text = text.replace(MUTEX_ANCHOR, "$launchMutex = [Threading.Mutex]::new($false, ('Local\\NxA2Fixture-' + $env:NX_TEST_MUTEX))")
        script.write_text(text, encoding='utf8')
        discovery = self.package/'app/tools/diagnostics/find-nx-launch-entries.ps1'
        discovery_text = discovery.read_text(encoding='utf8')
        self.assertEqual(discovery_text.count(SEARCH_ANCHOR), 1, 'shortcut search isolation anchor changed')
        discovery.write_text(discovery_text.replace(SEARCH_ANCHOR, '$searchRoots = @($env:NX_TEST_SHORTCUT_ROOT)'), encoding='utf8')
        self.gate = self.base / 'journal'
        self.gate.mkdir()
        self.shortcuts = self.base / 'shortcuts'
        self.shortcuts.mkdir()
        self.install = self.base / 'installed'
        self.client_home = self.base / 'client-home'
        self.client_home.mkdir()
        self.client_config = self.client_home / 'config.toml'
        self.client_bytes = b'# fixture client config; no registrations\n'
        self.client_config.write_bytes(self.client_bytes)
        self.env = os.environ.copy()
        self.env.update(CODEX_HOME=str(self.client_home), NX_TEST_GATE=str(self.gate),
                        NX_TEST_MUTEX=self.base.name, NX_TEST_SHORTCUT_ROOT=str(self.shortcuts))
        self.env.pop('PYTHONPATH', None)
        self.nx = self.fixture_nx('nx2506', '2506.0.0.0')

    def fixture_nx(self, name, version):
        root = self.base / name
        managed = root / 'NXBIN/managed'
        managed.mkdir(parents=True)
        dll = managed / 'NXOpen.dll'
        code = r'''
$source = '[assembly: System.Reflection.AssemblyVersion("' + $env:NX_TEST_VERSION + '")]' +
          '[assembly: System.Reflection.AssemblyFileVersion("' + $env:NX_TEST_VERSION + '")] public class Fixture {}'
Add-Type -TypeDefinition $source -OutputAssembly $env:NX_TEST_DLL
'''
        env = dict(self.env, NX_TEST_VERSION=version, NX_TEST_DLL=str(dll))
        made = run(['powershell.exe', '-NoProfile', '-NonInteractive', '-Command', code], self.base, env)
        self.assertEqual(made.returncode, 0, made.stdout + made.stderr)
        for path in (root/'NXBIN/ugraf.exe', root/'NXBIN/run_journal.exe',
                     managed/'NXOpen.UF.dll', managed/'NXOpen.Utilities.dll', managed/'NXOpenUI.dll'):
            shutil.copyfile(dll, path)
        return root

    def invoke(self, nx=None, selection=('-DirectLaunch',)):
        return run(['pwsh', '-NoProfile', '-NonInteractive', '-File', str(self.package/'install.ps1'),
                    '-InstallRoot', str(self.install), '-NxRoot', str(nx or self.nx), *selection], self.base, self.env)

    def shortcut(self, name, target):
        path = self.shortcuts / name
        code = r'''
$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut($env:NX_TEST_LNK)
$link.TargetPath = $env:NX_TEST_EXE
$link.Arguments = '-test-fixture'
$link.WorkingDirectory = $env:NX_TEST_WORKING
$link.Save()
'''
        env = dict(self.env, NX_TEST_LNK=str(path), NX_TEST_EXE=str(target), NX_TEST_WORKING=str(self.base))
        result = run(['powershell.exe', '-NoProfile', '-NonInteractive', '-Command', code], self.base, env)
        self.assert_success(result)
        return path

    def assert_success(self, result):
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def assert_client_untouched(self):
        self.assertEqual(self.client_config.read_bytes(), self.client_bytes)
        self.assertEqual(sorted(p.name for p in self.client_home.iterdir()), ['config.toml'])

    def assert_stdio(self):
        requests = [
            {'jsonrpc': '2.0', 'id': 1, 'method': 'initialize', 'params': {
                'protocolVersion': '2025-11-25', 'capabilities': {},
                'clientInfo': {'name': 'release-test', 'version': '1'}}},
            {'jsonrpc': '2.0', 'method': 'notifications/initialized', 'params': {}},
            {'jsonrpc': '2.0', 'id': 2, 'method': 'tools/list', 'params': {}},
        ]
        result = run(['pwsh', '-NoProfile', '-NonInteractive', '-File',
                      str(self.install/'app/tools/start-mcp.ps1')], self.base, self.env,
                     ''.join(json.dumps(item) + '\n' for item in requests))
        self.assert_success(result)
        responses = {item.get('id'): item for item in
                     (json.loads(line) for line in result.stdout.splitlines() if line.strip())}
        self.assertEqual(responses[1]['result']['protocolVersion'], '2025-11-25')
        names = [item['name'] for item in responses[2]['result']['tools']]
        self.assertIn('nx_ensure_ready', names)
        self.assertIn('nx_get_capabilities', names)
        self.assertEqual(len(names), len(set(names)))

    def test_first_install_repeat_update_and_stable_stdio(self):
        self.assert_success(self.invoke())
        self.assertTrue((self.install/'installation.json').is_file())
        self.assertFalse((self.install/'app/src/nx_sketch_mcp/reference_rebuild/ug11/runtime.py').exists())
        config = self.install/'mcp-config.json'
        data = json.loads(config.read_text(encoding='utf-8-sig'))
        self.assertIs(data['launch']['nx_mode'], False)
        self.assertNotIn('shortcut_path', data['launch'])
        data['timeout_seconds'] = 7
        custom = json.dumps(data, ensure_ascii=False).encode('utf8')
        config.write_bytes(custom)
        token = Path(data['token_file'])
        token.write_bytes(b'disposable private token')
        # The installed command must work with the unpacked package unavailable.
        moved_package = self.base/'package-unavailable'
        self.package.rename(moved_package)
        try:
            self.assert_stdio()
        finally:
            moved_package.rename(self.package)
        for _ in range(2):
            self.assert_success(self.invoke())
            self.assertEqual(config.read_bytes(), custom)
            self.assertEqual(token.read_bytes(), b'disposable private token')
            self.assert_client_untouched()
            self.assert_stdio()
        self.assertNotIn(str(ROOT).lower(), (self.install/'installation.json').read_text(encoding='utf-8-sig').lower())

    def test_failed_first_install_can_retry(self):
        payload = self.package/'app/native/NX2506/M2/M2Entry.dll'
        saved = payload.read_bytes()
        payload.unlink()
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertFalse((self.install/'installation.json').exists())
        payload.write_bytes(saved)
        self.assert_success(self.invoke())
        self.assert_stdio()
        self.assert_client_untouched()

    def test_failed_first_install_during_commit_rolls_back_and_retries(self):
        self.install.mkdir()
        target = self.install/'README.md'
        target.write_bytes(b'preexisting readme')
        script = self.package/'install.ps1'
        original = script.read_text(encoding='utf8')
        anchor = "$stagedMetadata = Join-Path $stage 'installation.json'"
        self.assertEqual(original.count(anchor), 1)
        script.write_text(original.replace(anchor, "throw 'fixture commit failure'"), encoding='utf8')
        try:
            result = self.invoke()
        finally:
            script.write_text(original, encoding='utf8')
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn('fixture commit failure', result.stderr)
        self.assertEqual(target.read_bytes(), b'preexisting readme')
        self.assertFalse((self.install/'app').exists())
        self.assertFalse((self.install/'mcp-config.json').exists())
        self.assertFalse((self.install/'installation.json').exists())
        self.assert_success(self.invoke())
        self.assertEqual(target.read_bytes(), b'preexisting readme')
        self.assert_success(self.invoke())
        self.assertEqual(target.read_bytes(), b'preexisting readme')
        self.assert_stdio()
        self.assert_client_untouched()

    def test_failed_update_restores_installed_program_and_configuration(self):
        self.assert_success(self.invoke())
        config = self.install/'mcp-config.json'
        before_config = config.read_bytes()
        target = self.install/'installation.json'
        before_metadata = target.read_bytes()
        app_file = self.install/'app/src/nx_sketch_mcp/server.py'
        app_file.write_bytes(app_file.read_bytes() + b'\n# prior installation fixture\n')
        before_app = app_file.read_bytes()
        added_file = self.install/'app/docs/installed-user-guide.md'
        added_file.unlink()
        kernel = ctypes.WinDLL('kernel32', use_last_error=True)
        kernel.CreateFileW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                                      wintypes.LPVOID, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
        kernel.CreateFileW.restype = wintypes.HANDLE
        kernel.CloseHandle.argtypes = [wintypes.HANDLE]
        handle = kernel.CreateFileW(str(target), 0x80000000, 1, None, 3, 0x80, None)
        self.assertNotEqual(handle, ctypes.c_void_p(-1).value)
        try:
            result = self.invoke()
        finally:
            kernel.CloseHandle(handle)
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(target.read_bytes(), before_metadata)
        self.assertEqual(config.read_bytes(), before_config)
        self.assertEqual(app_file.read_bytes(), before_app)
        self.assertFalse(added_file.exists())
        self.assert_stdio()
        self.assert_success(self.invoke())
        self.assertTrue(added_file.is_file())
        self.assert_stdio()

    def test_selects_isolated_ug11_and_rejects_mismatch(self):
        ug11 = self.fixture_nx('ug11', '11.0.0.33')
        self.assert_success(self.invoke(ug11))
        config = self.install/'mcp-config.json'
        before = config.read_bytes()
        data = json.loads(before)
        self.assertEqual(data['launch']['bridge_family'], 'UG11')
        self.assertEqual(data['launch']['nxopen_version'], '11.0.0.33')
        self.assertEqual(Path(data['helper_path']), self.install/'app/native/UG11/M2/M2JsonlHelper.exe')
        self.assertEqual(Path(data['launch']['startup_directory']), self.install/'app/native/UG11/nx-profile/startup')
        self.assertTrue((self.install/'app/native/UG11/M2/ReferenceGeometryNative.dll').is_file())
        self.assert_stdio()
        mixed = dict(data, helper_path=str(self.install/'app/native/NX2506/M2/M2JsonlHelper.exe'))
        config.write_text(json.dumps(mixed), encoding='utf8')
        result = run(['pwsh', '-NoProfile', '-NonInteractive', '-File',
                      str(self.install/'app/tools/start-mcp.ps1')], self.base, self.env, '')
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn('selected bridge family', result.stderr)
        launched = run(['pwsh', '-NoProfile', '-NonInteractive', '-File',
                        str(self.install/'app/tools/start-nx-global.ps1'),
                        '-Config', str(config), '-AsJson'], self.base, self.env)
        self.assertNotEqual(launched.returncode, 0, launched.stdout + launched.stderr)
        self.assertEqual(json.loads(launched.stdout)['code'], 'LAUNCH_CONFIGURATION_INVALID')
        self.assertIn('selected bridge family', json.loads(launched.stdout)['message'])
        config.write_bytes(before)
        result = self.invoke(self.nx)
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(config.read_bytes(), before)
        data['launch']['nx_executable'] = str(self.nx/'NXBIN/ugraf.exe')
        config.write_text(json.dumps(data), encoding='utf8')
        result = run(['pwsh', '-NoProfile', '-NonInteractive', '-File',
                      str(self.install/'app/tools/start-mcp.ps1')], self.base, self.env, '')
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn('does not match', result.stderr)

    def test_rejects_different_sdk_build(self):
        ug11 = self.fixture_nx('ug11-other', '11.0.0.34')
        result = self.invoke(ug11)
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn('NXOpen file version', result.stderr)
        self.assertFalse((self.install/'installation.json').exists())

    def test_migrates_legacy_nx2506_managed_launch(self):
        self.assert_success(self.invoke())
        config = self.install/'mcp-config.json'
        data = json.loads(config.read_text(encoding='utf8'))
        data['helper_path'] = str(self.install/'app/workspace/build/current/M2/M2JsonlHelper.exe')
        data['launch']['startup_directory'] = str(self.install/'app/nx-profile/startup')
        del data['launch']['bridge_family']
        del data['launch']['nxopen_version']
        data['timeout_seconds'] = 9
        config.write_text(json.dumps(data), encoding='utf8')
        previous = config.read_bytes()
        script = self.package/'install.ps1'
        original = script.read_text(encoding='utf8')
        anchor = "$stagedMetadata = Join-Path $stage 'installation.json'"
        self.assertEqual(original.count(anchor), 1)
        script.write_text(original.replace(anchor, "throw 'fixture migration failure'"), encoding='utf8')
        try:
            result = self.invoke()
        finally:
            script.write_text(original, encoding='utf8')
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(config.read_bytes(), previous)
        self.assertEqual(list(self.install.glob('mcp-config.json.pre-a3-*.bak')), [])
        self.assert_success(self.invoke())
        metadata = json.loads((self.install/'installation.json').read_text(encoding='utf8'))
        backup = Path(metadata['pre_a3_config_backup'])
        self.assertEqual(backup.read_bytes(), previous)
        migrated = json.loads(config.read_text(encoding='utf8'))
        self.assertEqual(migrated['timeout_seconds'], 9)
        self.assertEqual(migrated['token_file'], data['token_file'])
        self.assertEqual(migrated['launch']['nx_mode'], data['launch']['nx_mode'])
        self.assertEqual(migrated['launch']['bridge_family'], 'NX2506')
        self.assertEqual(Path(migrated['helper_path']), self.install/'app/native/NX2506/M2/M2JsonlHelper.exe')
        self.assert_stdio()
        # Exercise the real A2 release where its archived ZIP is available.
        a2_archive = ROOT/'artifacts/releases/nx-sketch-mcp-0.22.0-nx2506.zip'
        if a2_archive.is_file():
            old_package = self.base/'a2-release'
            old_package.mkdir()
            with zipfile.ZipFile(a2_archive) as archive:
                archive.extractall(old_package)
            old_script = old_package/'install.ps1'
            old_text = old_script.read_text(encoding='utf8')
            self.assertEqual(old_text.count(GATE_ANCHOR), 1)
            self.assertEqual(old_text.count(MUTEX_ANCHOR), 1)
            old_script.write_text(old_text.replace(GATE_ANCHOR, '$coordinationRoot = $env:NX_TEST_GATE').replace(
                MUTEX_ANCHOR, "$launchMutex = [Threading.Mutex]::new($false, ('Local\\NxA2Fixture-' + $env:NX_TEST_MUTEX))"), encoding='utf8')
            config.write_bytes(backup.read_bytes())
            current_package, self.package = self.package, old_package
            try:
                self.assert_success(self.invoke())
            finally:
                self.package = current_package
            self.assertEqual(config.read_bytes(), previous)
            self.assert_stdio()

    def test_external_configuration_still_binds_paths_to_installed_family(self):
        ug11 = self.fixture_nx('ug11-external', '11.0.0.33')
        self.assert_success(self.invoke(ug11))
        metadata_path = self.install/'installation.json'
        metadata = json.loads(metadata_path.read_text(encoding='utf8'))
        config = json.loads((self.install/'mcp-config.json').read_text(encoding='utf8'))
        external_root = self.base/'external-config'
        external_root.mkdir()
        external_config = external_root/'mcp-config.json'
        session = Path(config['token_file']).parts[-3]
        token = external_root/'sessions'/session/'private'/'bridge.token'
        token.parent.mkdir(parents=True)
        config['token_file'] = str(token)
        external_config.write_text(json.dumps(config), encoding='utf8')
        metadata['mcp_config'] = str(external_config)
        metadata_path.write_text(json.dumps(metadata), encoding='utf8')
        self.assert_stdio()
        cases = (
            ('helper_path', str(self.install/'app/native/NX2506/M2/M2JsonlHelper.exe')),
            ('startup_directory', str(self.install/'app/native/NX2506/nx-profile/startup')),
        )
        for field, path in cases:
            with self.subTest(field=field):
                mixed = json.loads(json.dumps(config))
                if field == 'helper_path':
                    mixed[field] = path
                else:
                    mixed['launch'][field] = path
                external_config.write_text(json.dumps(mixed), encoding='utf8')
                result = run(['pwsh', '-NoProfile', '-NonInteractive', '-File',
                              str(self.install/'app/tools/start-mcp.ps1')], self.base, self.env, '')
                self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertIn('selected bridge family', result.stderr)
                result = run(['pwsh', '-NoProfile', '-NonInteractive', '-File',
                              str(self.install/'app/tools/start-nx-global.ps1'),
                              '-Config', str(external_config), '-AsJson'], self.base, self.env)
                self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertEqual(json.loads(result.stdout)['code'], 'LAUNCH_CONFIGURATION_INVALID')
                self.assertIn('selected bridge family', json.loads(result.stdout)['message'])

    def test_unidentified_existing_app_is_preserved(self):
        app = self.install/'app'
        app.mkdir(parents=True)
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertTrue(app.is_dir())
        self.assertEqual(list(app.iterdir()), [])
        self.assertFalse((self.install/'installation.json').exists())

    def test_shortcut_selection_and_preservation(self):
        ug11 = self.fixture_nx('ug11', '11.0.0.33')
        wrong = self.shortcut('wrong.lnk', ug11/'NXBIN/ugraf.exe')
        right = self.shortcut('right.lnk', self.nx/'NXBIN/ugraf.exe')
        result = self.invoke(selection=('-LaunchShortcut', str(wrong)))
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertFalse((self.install/'installation.json').exists())
        self.assert_success(self.invoke(selection=('-LaunchShortcut', str(right))))
        config = self.install/'mcp-config.json'
        before = config.read_bytes()
        self.assertEqual(Path(json.loads(before)['launch']['shortcut_path']), right)
        self.assert_success(self.invoke(selection=()))
        self.assertEqual(config.read_bytes(), before)
        self.assert_stdio()

    def test_automatic_shortcut_search_requires_selection_when_none_or_multiple(self):
        result = self.invoke(selection=())
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertFalse((self.install/'installation.json').exists())
        self.shortcut('first.lnk', self.nx/'NXBIN/ugraf.exe')
        self.shortcut('second.lnk', self.nx/'NXBIN/ugraf.exe')
        result = self.invoke(selection=())
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertFalse((self.install/'installation.json').exists())
        self.assertNotIn('-test-fixture', result.stdout + result.stderr)
        self.assertIn('first.lnk', result.stdout)
        self.assertIn('second.lnk', result.stdout)

    def test_explicit_direct_nx_mode_is_saved_and_preserved(self):
        self.assert_success(self.invoke(selection=('-DirectLaunch', '-NxMode')))
        config = self.install/'mcp-config.json'
        before = config.read_bytes()
        self.assertTrue(json.loads(before)['launch']['nx_mode'])
        self.assert_success(self.invoke(selection=()))
        self.assertEqual(config.read_bytes(), before)

    def test_legacy_config_without_launch_updates_but_rejects_new_choice(self):
        self.assert_success(self.invoke())
        config = self.install/'mcp-config.json'
        legacy = json.loads(config.read_text(encoding='utf-8-sig'))
        del legacy['launch']
        config.write_text(json.dumps(legacy), encoding='utf8')
        before = config.read_bytes()
        self.assert_success(self.invoke(selection=()))
        self.assertEqual(config.read_bytes(), before)
        app_file = self.install/'app/src/nx_sketch_mcp/server.py'
        app_file.write_bytes(app_file.read_bytes() + b'\n# legacy update sentinel\n')
        before_app = app_file.read_bytes()
        result = self.invoke(selection=('-DirectLaunch', '-NxMode'))
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(config.read_bytes(), before)
        self.assertEqual(app_file.read_bytes(), before_app)

    def test_private_paths_overlapping_managed_files_are_preserved(self):
        self.assert_success(self.invoke())
        metadata_path = self.install/'installation.json'
        config_path = self.install/'mcp-config.json'
        metadata = json.loads(metadata_path.read_text(encoding='utf-8-sig'))
        original_config = json.loads(config_path.read_text(encoding='utf-8-sig'))
        targets = [self.install/'app/src/nx_sketch_mcp/server.py',
                   self.install/'README.md', metadata_path]
        for target in targets:
            with self.subTest(kind='token', target=str(target)):
                metadata_path.write_text(json.dumps(metadata), encoding='utf8')
                config = dict(original_config, token_file=str(target))
                config_path.write_text(json.dumps(config), encoding='utf8')
                before = target.read_bytes()
                result = self.invoke()
                self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertEqual(target.read_bytes(), before)
            with self.subTest(kind='config', target=str(target)):
                config_path.write_text(json.dumps(original_config), encoding='utf8')
                metadata_path.write_text(json.dumps(dict(metadata, mcp_config=str(target))), encoding='utf8')
                before = target.read_bytes()
                result = self.invoke()
                self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertEqual(target.read_bytes(), before)


if __name__ == '__main__':
    unittest.main()
