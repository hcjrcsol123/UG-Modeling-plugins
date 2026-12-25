"""Verify the installed MCP entry point offline, without starting NX."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile


def main():
    if sys.version_info < (3, 11) or sys.maxsize <= 2**32:
        raise RuntimeError('64-bit Python >= 3.11 is required')
    if len(sys.argv) != 2:
        raise SystemExit('expected installed app path')
    app = Path(sys.argv[1]).resolve(strict=True)
    launcher = app / 'tools' / 'mcp_stdio.py'
    if not launcher.is_file():
        raise RuntimeError('installed STDIO launcher is missing')
    with tempfile.TemporaryDirectory(prefix='nx-install-smoke-') as directory:
        config = Path(directory) / 'config.json'
        config.write_text('{}', encoding='utf8')
        requests = [
            {'jsonrpc': '2.0', 'id': 1, 'method': 'initialize', 'params': {
                'protocolVersion': '2025-11-25', 'capabilities': {},
                'clientInfo': {'name': 'install-check', 'version': '1'}}},
            {'jsonrpc': '2.0', 'method': 'notifications/initialized', 'params': {}},
            {'jsonrpc': '2.0', 'id': 2, 'method': 'tools/list', 'params': {}},
        ]
        child = subprocess.run([sys.executable, '-I', '-B', str(launcher), '--config', str(config)],
                               cwd=directory, input=''.join(json.dumps(r) + '\n' for r in requests),
                               capture_output=True, text=True, encoding='utf8', errors='replace', timeout=60)
        if child.returncode:
            raise RuntimeError('installed STDIO entry failed: ' + child.stderr[:500])
        responses = [json.loads(line) for line in child.stdout.splitlines() if line.strip()]
        by_id = {response.get('id'): response for response in responses}
        init = by_id.get(1, {}).get('result', {})
        listing = by_id.get(2, {}).get('result', {}).get('tools', [])
        names = [item['name'] for item in listing]
        required = {'nx_ensure_ready', 'nx_get_capabilities', 'nx_bridge_status', 'nx_bridge_ping',
                    'nx_inspect_reference', 'nx_analyze_v3_reference', 'nx_prepare_v3_composition',
                    'nx_v3_compare_design_options'}
        removed = {'nx_v3_review_disk_source', 'nx_v3_export_reviewed_ug11',
                   'nx_v3_start_parametric_file_analysis', 'nx_v3_get_parametric_file_analysis'}
        if (init.get('protocolVersion') != '2025-11-25' or not init.get('serverInfo', {}).get('version')
                or not required.issubset(names) or removed.intersection(names)
                or len(names) != len(set(names))):
            raise RuntimeError('installed MCP initialization or tool listing is invalid')
    print(json.dumps({'version': init['serverInfo']['version'], 'tool_count': len(names),
                      'installed_stdio': 'PASS', 'native_execution': 'NOT_RUN'}))


if __name__ == '__main__':
    main()
