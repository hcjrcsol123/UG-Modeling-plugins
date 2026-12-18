"""Run the UG11 native STEP-to-PRT acceptance against one isolated installed STDIO profile."""

import argparse
import json
from math import isclose
from pathlib import Path
import sys

from run_a2_model_check import Client, Stop, Uncertain, same_path, transaction


def equal_mm(actual, expected):
    return all(isclose(a, b, rel_tol=0, abs_tol=0.001) for a, b in zip(actual, expected, strict=True))


def match_body(model, box, volume):
    matches = [body for body in model['bodies'] if body['is_solid'] and body.get('bbox_mm') is not None
               and equal_mm(body['bbox_mm'], box) and isclose(body['volume_mm3'], volume, rel_tol=0, abs_tol=0.1)]
    if len(matches) != 1:
        raise Stop('expected one matching solid in independent readback')
    return {k: matches[0][k] for k in ('journal_id', 'bbox_mm', 'volume_mm3')}


def main():
    p = argparse.ArgumentParser(description=__doc__)
    entry = p.add_mutually_exclusive_group(required=True)
    entry.add_argument('--install-root', type=Path)
    entry.add_argument('--source-config', type=Path)
    p.add_argument('--handshake', type=Path, required=True)
    p.add_argument('--input-part', type=Path, required=True)
    p.add_argument('--output-part', type=Path)
    p.add_argument('--evidence', type=Path, required=True)
    p.add_argument('--gap', type=float, required=True)
    p.add_argument('--width', type=float, required=True)
    p.add_argument('--height', type=float, required=True)
    p.add_argument('--depth', type=float, required=True)
    edit = p.add_mutually_exclusive_group()
    edit.add_argument('--edited-width', type=float)
    edit.add_argument('--edited-height', type=float)
    a = p.parse_args()
    source = a.input_part.resolve(strict=True)
    target = a.output_part.resolve() if a.output_part else None
    edit_width = a.edited_width is not None
    edited_value = a.edited_width if edit_width else a.edited_height
    if (a.evidence.exists() or (target and (target.exists() or not target.parent.is_dir() or target.suffix.lower() != '.prt'))
            or (target is None) != (edited_value is None) or source.suffix.lower() != '.prt'):
        p.error('use an independent PRT, a new evidence file, and either both output and one edited dimension or neither')
    handshake = json.loads(a.handshake.read_text(encoding='utf8'))
    pid, session_epoch = handshake['process']['pid'], handshake['bridge']['session_epoch']
    report = {'phase': 'initialize', 'pid': pid, 'session_epoch': session_epoch, 'input': str(source),
              'output': str(target) if target else None, 'passed': False, 'return': 'NOT_ATTEMPTED'}
    if a.install_root:
        command = a.install_root.resolve() / 'app/tools/start-mcp.ps1'
    else:
        launcher = Path(__file__).resolve().parents[2] / 'tools/runtime/mcp_stdio.py'
        command = [sys.executable, '-I', '-B', str(launcher), '--config', str(a.source_config.resolve())]
    client = Client(command)
    creds = None
    try:
        report['server_version'] = client.initialize()['serverInfo']['version']
        report['phase'] = 'bridge'
        status = client.call('nx_bridge_status', {})
        if (status.get('pid'), status.get('session_epoch'), status.get('ownership_state')) != (pid, session_epoch, 'HUMAN_OWNED'):
            raise Stop('only the dedicated, currently human-owned UG11 session is authorized')
        caps = client.call('nx_get_capabilities', {})
        if caps.get('bridge_family') != 'UG11' or not caps.get('model_feature_plan_adapter_available'):
            raise Stop('this installed UG11 bridge has no native feature plan capability')
        if target and (not caps.get('model_parameter_edit_adapter_available') or
                       'operation.save_copy' not in caps['available_operations']):
            raise Stop('this installed UG11 bridge has no complete save and dimension capability')
        report['phase'] = 'takeover'
        taken = client.call('nx_takeover', {'expected_pid': pid, 'expected_session_epoch': session_epoch,
                                            'expected_part_path': str(source), 'artifact_scope': 'saved_independent_copy',
                                            'authorize': True})
        if taken.get('ownership_state') != 'AI_OWNED' or taken.get('session_epoch') != session_epoch:
            client.uncertain = True
            raise Uncertain('takeover did not establish the current owner')
        creds = {k: taken[k] for k in ('ownership_id', 'binding_epoch')}
        report['initial_binding_epoch'] = taken['binding_epoch']
        session = client.call('nx_get_session', creds)
        if not same_path(session['part_path'], source) or session['part_units'] != 'Millimeters':
            raise Stop('current work part identity or unit differs')
        before = client.call('nx_inspect_part', creds)
        if len(before['bodies']) != 1 or before['sketches'] or not before['bodies'][0]['is_solid']:
            raise Stop('test requires a work part with one imported solid and no sketch')
        original = before['bodies'][0]
        bounds = original['bbox_mm']
        plane_origin = [bounds[3] + a.gap, bounds[1], bounds[2]]
        x, y, z = plane_origin
        report['design'] = {'base_body_id': original['journal_id'], 'base_bbox_mm': bounds, 'origin_mm': plane_origin,
                            'width_mm': a.width, 'height_mm': a.height, 'depth_mm': a.depth, 'edited_width_mm': a.edited_width,
                            'edited_height_mm': a.edited_height}
        report['phase'] = 'sketch'
        sketch, verified = transaction(client, creds, before['revision_id'], 'nx_prepare_sketch',
                                       {'plane': 'XY', 'origin_mm': plane_origin, 'geometries': [
                                           {'id': 'outline', 'type': 'rectangle', 'corner_mm': [0, 0],
                                            'width_mm': a.width, 'height_mm': a.height}]})
        sketch_id = sketch.get('sketch_id')
        if not sketch_id:
            raise Stop('native sketch identity unavailable')
        report['created_sketch'] = sketch_id
        report['phase'] = 'extrude'
        transaction(client, creds, verified['revision_id'], 'nx_prepare_extrude',
                    {'sketch_id': sketch_id, 'mode': 'create', 'direction': 'positive', 'extent': 'finite', 'depth_mm': a.depth})
        modeled = client.call('nx_inspect_part', creds)
        if len(modeled['bodies']) != 2 or sum(f['feature_type'] == 'EXTRUDE' for f in modeled['features']) != 1:
            raise Stop('new native extrude and independent original body were expected')
        report['original_body_after'] = match_body(modeled, bounds, original['volume_mm3'])
        report['created_body'] = match_body(modeled, [x, y, z, x + a.width, y + a.height, z + a.depth],
                                            a.width * a.height * a.depth)
        if target:
            report['phase'] = 'save_reopen'
            saved, _ = client.operation('nx_save_copy', {**creds, 'target_path': str(target), 'reopen': True})
            report['save_evidence'] = {key: val for key, val in (saved.get('evidence') or {}).items()
                                       if key in ('phase', 'reload_method', 'modified_after_save', 'modified_immediately_after_open',
                                                  'modified_after_reopen_analysis', 'target_unloaded_after_close', 'reopen_comparison')}
            new_owner = saved.get('new_ownership_id')
            new_epoch = saved.get('new_binding_epoch')
            if (not saved.get('saved') or not saved.get('reopened') or not same_path(saved.get('saved_path'), target)
                    or not target.is_file() or not new_owner or new_owner == creds['ownership_id']
                    or not isinstance(new_epoch, int) or new_epoch == creds['binding_epoch']):
                client.uncertain = True
                raise Uncertain('save did not establish an observed reopen and new owner')
            old = creds
            creds = {'ownership_id': new_owner, 'binding_epoch': new_epoch}
            report['reopened_binding_epoch'] = new_epoch
            stale = client.request('tools/call', {'name': 'nx_get_session', 'arguments': old})
            if stale.get('isError') is not True:
                raise Stop('reopen retained access with the previous binding credentials')
            report['old_binding_rejected'] = True
            current = client.call('nx_get_session', creds)
            if not same_path(current['part_path'], target) or current['session_epoch'] != session_epoch:
                raise Stop('saved PRT did not reopen in the selected UG11 process')
            reopened = client.call('nx_inspect_part', creds)
            if len(reopened['sketches']) != 1:
                raise Stop('single native sketch unavailable in reopened PRT')
            sketch_id = reopened['sketches'][0]['journal_id']
            profile = client.call('nx_inspect_sketch', {**creds, 'sketch_id': sketch_id})['sketch']
            dim_name = 'width' if edit_width else 'height'
            dim_type = 'HorizontalDim' if edit_width else 'VerticalDim'
            original_dim = a.width if edit_width else a.height
            dimensions = [c for c in profile['constraints'] if c['is_driving'] and c['constraint_type'] == dim_type]
            if len(dimensions) != 1 or not isclose(float(dimensions[0]['value']), original_dim, abs_tol=0.001):
                raise Stop('unique editable dimension could not be independently resolved')
            constraint_id = dimensions[0]['journal_id']
            report[f'{dim_name}_before_edit'] = dimensions[0]
            report['phase'] = 'dimension_edit'
            transaction(client, creds, reopened['revision_id'], 'nx_prepare_operation',
                        {'sketch_id': sketch_id, 'constraint_id': constraint_id, 'value': str(edited_value), 'unit': 'mm'})
            edited = client.call('nx_inspect_sketch', {**creds, 'sketch_id': sketch_id})['sketch']
            dimension = next(c for c in edited['constraints'] if c['journal_id'] == constraint_id)
            if not dimension['is_driving'] or not isclose(float(dimension['expression_value']), edited_value, abs_tol=0.001):
                raise Stop('fresh driving dimension readback differs from the requested edit')
            report[f'{dim_name}_after_edit'] = dimension
            updated = client.call('nx_inspect_part', creds)
            report['original_body_after_edit'] = match_body(updated, bounds, original['volume_mm3'])
            width = edited_value if edit_width else a.width
            height = a.height if edit_width else edited_value
            report['created_body_after_edit'] = match_body(updated, [x, y, z, x + width, y + height, z + a.depth],
                                                           width * height * a.depth)
        report['passed'] = True
    except Exception as exc:
        report['failure'] = str(exc)
        if client.operation_id:
            report['operation_id'] = client.operation_id
            try:
                raw = client.request('tools/call', {'name': 'nx_get_operation',
                                                   'arguments': {'operation_id': client.operation_id}})['structuredContent']
                report['operation'] = {key: raw[key] for key in ('state', 'kind', 'error', 'diagnostic', 'writes_halted') if key in raw}
                detail = raw.get('result') or {}
                report['operation']['detail'] = {key: detail[key] for key in (
                    'mutation_state', 'verification_state', 'undo_mark_id', 'undo_mark_retained',
                    'operation_phase', 'model_error_code', 'nx_error_code', 'operation_detail', 'evidence',
                    'phase', 'reload_method', 'modified_immediately_after_open', 'modified_after_reopen_analysis',
                    'modified_after_save', 'reopen_comparison') if key in detail}
            except Exception as diagnostic:
                report['diagnostic_error'] = str(diagnostic)
    finally:
        try:
            if creds and not client.pending and not client.uncertain:
                status = client.call('nx_bridge_status', {})
                if (status.get('pid') == pid and status.get('session_epoch') == session_epoch
                        and status.get('ownership_id') == creds['ownership_id'] and not status.get('active_operations')
                        and status.get('writes_halted') is False):
                    returned = client.call('nx_return', creds)
                    if returned.get('ownership_state') == 'HUMAN_OWNED' and returned.get('safe_for_human') is True:
                        report['return'] = 'HUMAN_OWNED_SAFE'
            if client.pending or client.uncertain:
                report['return'] = 'PRESERVE_SESSION_FOR_INVESTIGATION'
        except Exception as exc:
            report['return_error'] = str(exc)
        finally:
            client.proc.stdin.close()
            client.proc.wait(timeout=15)
            with a.evidence.open('x', encoding='utf8') as stream:
                json.dump(report, stream, ensure_ascii=False, indent=2)
            print(json.dumps(report, ensure_ascii=False))
    return 0 if report['passed'] and report['return'] == 'HUMAN_OWNED_SAFE' else 2


if __name__ == '__main__':
    sys.exit(main())
