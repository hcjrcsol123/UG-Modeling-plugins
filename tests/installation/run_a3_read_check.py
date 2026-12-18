"""Inspect a saved independent UG11 PRT through the installed MCP transport."""

import argparse
import json
from math import isclose
from pathlib import Path
import sys

from run_a2_model_check import Client, Stop, same_path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--install-root', type=Path, required=True)
    parser.add_argument('--handshake', type=Path, required=True)
    parser.add_argument('--part', type=Path, required=True)
    parser.add_argument('--scope', choices=('saved_independent_copy', 'current_work_part'), default='saved_independent_copy')
    parser.add_argument('--bbox', type=float, nargs=6, required=True)
    parser.add_argument('--volume', type=float, required=True)
    parser.add_argument('--added-bbox', type=float, nargs=6)
    parser.add_argument('--added-volume', type=float)
    parser.add_argument('--driving-dimensions', type=float, nargs=2, metavar=('WIDTH', 'HEIGHT'))
    parser.add_argument('--repeat-inventory', type=int, choices=range(1, 11), default=1)
    parser.add_argument('--evidence', type=Path, required=True)
    args = parser.parse_args()
    part = args.part.resolve(strict=True)
    if part.suffix.lower() != '.prt' or args.evidence.exists() or (args.added_bbox is None) != (args.added_volume is None):
        parser.error('use an existing independent PRT and a new evidence file')
    handshake = json.loads(args.handshake.read_text(encoding='utf8'))
    pid, epoch = handshake['process']['pid'], handshake['bridge']['session_epoch']
    report = {'phase': 'initialize', 'pid': pid, 'session_epoch': epoch, 'expected_part': str(part),
              'return': 'NOT_ATTEMPTED', 'passed': False}
    client = Client(args.install_root.resolve() / 'app/tools/start-mcp.ps1')
    creds = None

    def call(name, arguments):
        response = client.request('tools/call', {'name': name, 'arguments': arguments})
        body = response['structuredContent']
        if response.get('isError') or body.get('ok') is False:
            report['error'] = body.get('error')
            if isinstance(body.get('diagnostic'), dict):
                report['diagnostic'] = body['diagnostic']
            raise Stop(name + ' failed')
        if body.get('writes_halted') is True or body.get('state') == 'UNKNOWN':
            client.uncertain = True
            raise Stop(name + ' returned an unresolved state')
        return body

    try:
        report['server_version'] = client.initialize()['serverInfo']['version']
        report['tool_count'] = len(client.request('tools/list', {})['tools'])
        report['phase'] = 'binding'
        status = call('nx_bridge_status', {})
        if (status['pid'], status['session_epoch'], status['ownership_state'], status['model_adapter_scope']) != (
                pid, epoch, 'HUMAN_OWNED', 'ug11_direct') or status['writes_halted'] or status['active_operations']:
            raise Stop('selected idle UG11 bridge identity differs')
        capabilities = call('nx_get_capabilities', {})
        report['available_operations'] = capabilities['available_operations']
        report['phase'] = 'takeover'
        taken = call('nx_takeover', {'expected_pid': pid, 'expected_session_epoch': epoch,
                                     'expected_part_path': str(part), 'artifact_scope': args.scope,
                                     'authorize': True})
        if taken['ownership_state'] != 'AI_OWNED' or taken['session_epoch'] != epoch:
            client.uncertain = True
            raise Stop('successful takeover did not establish its identity')
        creds = {k: taken[k] for k in ('ownership_id', 'binding_epoch')}
        report['binding_epoch'] = taken['binding_epoch']
        report['phase'] = 'inventory'
        session = call('nx_get_session', creds)
        report['session'] = {k: session.get(k) for k in ('part_path', 'part_units', 'process_id', 'session_epoch',
                                                        'nx_full_version', 'artifact_scope', 'is_read_only')}
        if (not same_path(session.get('part_path'), part) or session.get('part_units') != 'Millimeters'
                or str(session.get('process_id')) != str(pid) or session.get('session_epoch') != epoch):
            raise Stop('independent millimeter part identity differs')
        model = call('nx_inspect_part', creds)
        if args.repeat_inventory > 1:
            reports = [model] + [call('nx_inspect_part', creds) for _ in range(args.repeat_inventory - 1)]
            report['inventory_repetitions'] = [
                {'revision_id': item.get('revision_id'),
                 'body_measurements': [{k: body.get(k) for k in ('journal_id', 'bbox_mm', 'volume_mm3')} for body in item['bodies']]}
                for item in reports]
        report['read_effects'] = model.get('read_effects')
        report['features'] = [feature.get('feature_type') for feature in model['features']]
        report['bodies'] = [{k: body.get(k) for k in ('journal_id', 'is_solid', 'bbox_mm', 'volume_mm3')}
                            | {'faces': len(body['faces']), 'edges': len(body['edges'])}
                            for body in model['bodies']]
        if args.driving_dimensions is not None:
            if len(model['sketches']) != 1 or 'EXTRUDE' not in report['features']:
                raise Stop('single native sketch and extrusion expected in this PRT')
            sketch_id = model['sketches'][0]['journal_id']
            sketch = call('nx_inspect_sketch', {**creds, 'sketch_id': sketch_id})['sketch']
            report['sketch'] = sketch
            for name, expected in zip(('HorizontalDim', 'VerticalDim'), args.driving_dimensions, strict=True):
                constraint = next(c for c in sketch['constraints'] if c['constraint_type'] == name and c['is_driving'])
                if not isclose(float(constraint['expression_value']), expected, rel_tol=0, abs_tol=0.001):
                    raise Stop('fresh native driving dimension differs from expected value')
        report['phase'] = 'compare'
        expected_bodies = [(args.bbox, args.volume)]
        if args.added_bbox is not None:
            expected_bodies.append((args.added_bbox, args.added_volume))
        unmatched = report['bodies'].copy()
        for bounds, volume in expected_bodies:
            matches = [body for body in unmatched if body['is_solid'] and body['faces'] == 6 and body['edges'] == 12
                       and body['bbox_mm'] is not None and
                       all(isclose(a, b, rel_tol=0, abs_tol=0.001) for a, b in zip(body['bbox_mm'], bounds, strict=True))
                       and isclose(body['volume_mm3'], volume, rel_tol=0, abs_tol=0.1)]
            if len(matches) != 1:
                raise Stop('independent solid geometry differs from fixture input')
            unmatched.remove(matches[0])
        if unmatched:
            raise Stop('unexpected additional geometry in the independent part')
        report['passed'] = True
    except Exception as exc:
        report['failure'] = str(exc)
    finally:
        try:
            if not client.uncertain:
                final = call('nx_bridge_status', {})
                same_session = final.get('pid') == pid and final.get('session_epoch') == epoch
                if same_session and creds and final.get('ownership_id') == creds['ownership_id'] and final.get('binding_epoch') == creds['binding_epoch'] and not final.get('active_operations'):
                    returned = call('nx_return', creds)
                    if returned.get('ownership_state') == 'HUMAN_OWNED' and returned.get('safe_for_human') is True:
                        report['return'] = 'HUMAN_OWNED_SAFE'
                elif same_session and not creds and final.get('ownership_state') == 'HUMAN_OWNED':
                    report['return'] = 'REMAINED_HUMAN_OWNED'
        except Exception as exc:
            report['return_error'] = str(exc)
        finally:
            client.proc.stdin.close()
            client.proc.wait(timeout=15)
            with args.evidence.open('x', encoding='utf8') as stream:
                json.dump(report, stream, ensure_ascii=False, indent=2)
            print(json.dumps(report, ensure_ascii=False))
    return 0 if report['passed'] and report['return'] == 'HUMAN_OWNED_SAFE' else 2


if __name__ == '__main__':
    sys.exit(main())
