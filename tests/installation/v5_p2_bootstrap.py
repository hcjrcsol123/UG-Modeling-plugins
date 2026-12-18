"""Start or identify the isolated UG11 process through the installed manifest for V5 P2."""
import json
from pathlib import Path
import runpy
import sys
import time


def main():
    root = Path(sys.argv[1]).resolve(strict=True)
    dev = Path(sys.argv[2])
    old_sessions = root.parent / 'sessions'
    if dev.exists() or old_sessions.exists() or Path.cwd() != root / 'launch':
        raise SystemExit('Isolation precondition did not hold')
    manifest = root / 'install/app/codex-marketplace/plugins/nx-sketch-mcp/mcp.json'
    registration = json.loads(manifest.read_text(encoding='utf-8-sig'))['mcpServers']['nx-sketch-mcp']
    command = [registration['command'], *registration['args']]
    entry = root / 'install/app/tools/start-mcp.ps1'
    if Path(command[-1]).resolve(strict=True) != entry:
        raise SystemExit('Installed manifest did not select the independent entry')
    evidence = root / 'evidence'
    (evidence / 'launch-argv.json').write_text(json.dumps(command), encoding='utf-8')
    helper = runpy.run_path(str(evidence / 'v5_p2_acceptance.py'))
    ledger = helper['Ledger'](evidence / 'bootstrap')
    ledger.write(
        'isolation',
        cwd=str(Path.cwd()),
        dev_path=str(dev),
        dev_exists=dev.exists(),
        old_sessions=str(old_sessions),
        old_sessions_exist=old_sessions.exists(),
        manifest=str(manifest),
        command=command,
    )
    client = helper['Client'](command, ledger)
    try:
        client.initialize()
        for _ in range(6):
            ready = client.call('nx_ensure_ready', {}, timeout=60)
            if ready.get('ready'):
                status = client.call('nx_bridge_status', {})
                identity = {
                    key: status[key]
                    for key in ('pid', 'session_epoch', 'load_instance_id', 'ownership_state', 'model_adapter_scope')
                }
                (evidence / 'bridge-identity.json').write_text(json.dumps(identity), encoding='utf-8')
                return 0
            if ready.get('state') != 'STARTING':
                return 2
            time.sleep(1.5)
        return 2
    finally:
        client.proc.stdin.close()
        client.proc.wait(timeout=8)
        ledger.file.close()


if __name__ == '__main__':
    sys.exit(main())
