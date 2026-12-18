"""Readiness and live bridge proof using either the development or installed STDIO entry."""

import argparse
import json
from pathlib import Path
import subprocess
import sys
import time
import uuid

from run_a2_model_check import Client, same_path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument('--source-config', type=Path)
    source.add_argument('--install-root', type=Path)
    parser.add_argument('--reject-peer-for', type=Path, help='other installed NX executable for the mixed-profile check')
    parser.add_argument('--evidence', type=Path, required=True)
    args = parser.parse_args()
    if args.evidence.exists():
        parser.error('select a new evidence file')
    if args.install_root:
        root = args.install_root.resolve()
        metadata = json.loads((root / 'installation.json').read_text(encoding='utf-8-sig'))
        config_path = Path(metadata.get('mcp_config') or root / 'mcp-config.json')
        entry = root / 'app/tools/start-mcp.ps1'
    else:
        config_path = args.source_config.resolve()
        launcher = Path(__file__).resolve().parents[2] / 'tools/runtime/mcp_stdio.py'
        entry = [sys.executable, '-I', '-B', str(launcher), '--config', str(config_path)]
    config = json.loads(config_path.read_text(encoding='utf-8-sig'))
    profile = config['launch']
    evidence = {key: profile[key] for key in ('nx_executable', 'startup_directory', 'bridge_family',
                                               'nxopen_version', 'shortcut_path', 'nx_mode') if key in profile}
    evidence['helper_path'] = config['helper_path']
    client = Client(entry)
    try:
        server = client.initialize()['serverInfo']
        evidence['server_version'] = server['version']
        evidence['tools'] = sorted(t['name'] for t in client.request('tools/list', {})['tools'])
        evidence['readiness'] = []
        for _ in range(2):
            result = client.call('nx_ensure_ready', {})
            record = {k: v for k, v in result.items() if k in ('state', 'code', 'reason', 'nx_pid', 'diagnostic')}
            evidence['readiness'].append(record)
            print(json.dumps(record), flush=True)
            if result.get('ready') or result.get('state') != 'STARTING':
                break
            time.sleep(1)
        if not result.get('ready'):
            return 2
        status = client.call('nx_bridge_status', {})
        nonce = uuid.uuid4().hex
        probe = client.call('nx_bridge_ping', {'nonce': nonce})
        evidence['bridge'] = {k: v for k, v in status.items() if k.startswith('model_') or k in (
            'pid', 'session_epoch', 'ownership_state', 'writes_halted', 'active_operations', 'safe_for_human')}
        evidence['dispatch_ok'] = probe.get('nonce') == nonce
        pid = int(status['pid'])
        command = f"$p=Get-Process -Id {pid}; @{{path=$p.Path; pid=$p.Id; ticks=[string]$p.StartTime.ToUniversalTime().Ticks; executable_file_version=$p.MainModule.FileVersionInfo.FileVersion}} | ConvertTo-Json -Compress"
        process = json.loads(subprocess.check_output(['pwsh', '-NoProfile', '-Command', command], text=True, encoding='utf8'))
        evidence['process'] = process
        evidence['identity_matches'] = (same_path(process['path'], profile['nx_executable'])
                                        and status['session_epoch'] == f"{pid}:{process['ticks']}")
        if args.reject_peer_for:
            other = args.reject_peer_for.resolve(strict=True)
            if same_path(other, profile['nx_executable']):
                parser.error('the mismatched NX executable must differ from the selected one')
            command = [config['helper_path'], '--pipe-name', config['pipe_name'], '--token-file',
                       config['token_file'], '--expected-nx-executable', str(other)]
            request = {'id': 'wrong-target', 'command': 'ownership.takeover_if_session', 'params': {}}
            rejection = subprocess.run(command, input=json.dumps(request) + '\n', capture_output=True,
                                       text=True, encoding='utf8', timeout=10, check=True)
            evidence['wrong_target'] = json.loads(rejection.stdout).get('error', {}).get('code')
            if evidence['wrong_target'] != 'BRIDGE_TARGET_MISMATCH':
                return 4
        return 0 if evidence['dispatch_ok'] and evidence['identity_matches'] else 3
    finally:
        client.proc.stdin.close()
        client.proc.wait(timeout=15)
        with args.evidence.open('x', encoding='utf-8') as stream:
            json.dump(evidence, stream, ensure_ascii=False, indent=2)


if __name__ == '__main__':
    sys.exit(main())
