"""One authorized NX2506 A2 check over the installed MCP STDIO entry.

The operator must have already connected the installed bridge and opened an
independent, saved, empty millimeter part. This script never starts NX itself.
"""
import argparse
import json
import math
import os
from pathlib import Path
import queue
import re
import subprocess
import sys
import threading
import time
import uuid


class Stop(Exception):
    pass


class Uncertain(Stop):
    pass


def same_path(a, b):
    return bool(a) and os.path.normcase(os.path.abspath(str(a))) == os.path.normcase(os.path.abspath(str(b)))


class Client:
    def __init__(self, entry):
        command = entry if isinstance(entry, list) else ['pwsh', '-NoProfile', '-NonInteractive', '-File', str(entry)]
        self.proc = subprocess.Popen(command,
                                     stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                     text=True, encoding='utf8', errors='strict', bufsize=1)
        self.lines = queue.Queue()
        self.serial = 0
        self.pending = False
        self.uncertain = False
        self.operation_id = None
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        try:
            for line in self.proc.stdout:
                self.lines.put(line)
        finally:
            self.lines.put(None)

    def request(self, method, params, timeout=75):
        self.serial += 1
        ident = self.serial
        try:
            self.proc.stdin.write(json.dumps({'jsonrpc': '2.0', 'id': ident, 'method': method,
                                              'params': params}, ensure_ascii=False) + '\n')
            self.proc.stdin.flush()
            line = self.lines.get(timeout=timeout)
            if line is None:
                raise ValueError('STDIO closed')
            response = json.loads(line)
            if response.get('id') != ident:
                raise ValueError('response identity mismatch')
        except Exception as exc:
            self.uncertain = True
            raise Uncertain('STDIO response unavailable or invalid') from exc
        if 'error' in response:
            raise Stop('JSON-RPC request rejected: ' + str(response['error'].get('code', 'unknown')))
        if not isinstance(response.get('result'), dict):
            self.uncertain = True
            raise Uncertain('missing JSON-RPC result')
        return response['result']

    def initialize(self):
        result = self.request('initialize', {'protocolVersion': '2025-11-25', 'capabilities': {},
                                            'clientInfo': {'name': 'a2-model-check', 'version': '1'}})
        if result.get('protocolVersion') != '2025-11-25':
            raise Stop('MCP protocol version mismatch')
        self.proc.stdin.write(json.dumps({'jsonrpc': '2.0', 'method': 'notifications/initialized', 'params': {}}) + '\n')
        self.proc.stdin.flush()
        return result

    def call(self, name, arguments):
        result = self.request('tools/call', {'name': name, 'arguments': arguments})
        body = result.get('structuredContent')
        if not isinstance(body, dict):
            self.uncertain = True
            raise Uncertain(name + ': missing structured result')
        if body.get('state') == 'UNKNOWN' or body.get('writes_halted') is True or body.get('outcome_unknown') is True:
            self.uncertain = True
            raise Uncertain(name + ': unknown outcome or writes halted')
        if (result.get('isError') is True or body.get('ok') is False) and body.get('state') != 'FAILED':
            error = body.get('error') or {}
            code = error.get('code', 'unknown') if isinstance(error, dict) else 'unknown'
            raise Stop(name + ': rejected, code=' + str(code))
        return body

    def operation(self, name, fields):
        op = 'a2-' + uuid.uuid4().hex
        self.operation_id = op
        self.pending = True
        value = self.call(name, {**fields, 'operation_id': op})
        for _ in range(601):
            if value.get('operation_id') != op:
                self.uncertain = True
                raise Uncertain('operation identity mismatch')
            state = value.get('state')
            if state == 'SUCCEEDED':
                self.pending = False
                if not isinstance(value.get('result'), dict):
                    if name == 'nx_save_copy':
                        self.uncertain = True
                        raise Uncertain('save succeeded but new ownership is unavailable')
                    raise Stop(name + ': successful operation has no result')
                return value['result'], op
            if state == 'FAILED':
                self.pending = False
                error = value.get('error') or {}
                raise Stop(name + ': operation failed, code=' + str(error.get('code', 'unknown')))
            if state not in ('QUEUED', 'RUNNING'):
                self.uncertain = True
                raise Uncertain(name + ': unrecognized operation state')
            time.sleep(0.2)
            value = self.call('nx_get_operation', {'operation_id': op})
        self.uncertain = True
        raise Uncertain(name + ': operation still pending; retain original operation ID ' + op)


def transaction(client, creds, revision, tool, fields):
    prepared, _ = client.operation(tool, {**creds, 'revision_id': revision, **fields})
    plan_id = (prepared.get('plan') or {}).get('plan_id')
    if not isinstance(plan_id, str) or not plan_id:
        raise Stop(tool + ': missing plan identity')
    executed, execute_id = client.operation('nx_execute_plan', {**creds, 'plan_id': plan_id})
    if executed.get('mutation_state') != 'APPLIED' or executed.get('plan_id') != plan_id:
        raise Stop(tool + ': applied plan not established')
    verified, _ = client.operation('nx_verify_part', {**creds, 'execute_operation_id': execute_id})
    if (verified.get('verified') is not True or verified.get('execute_operation_id') != execute_id or
            verified.get('plan_id') != plan_id or not isinstance(verified.get('revision_id'), str)):
        raise Stop(tool + ': fresh verification not established')
    return executed, verified


def read_geometry(part):
    bodies = part.get('bodies')
    if not isinstance(bodies, list) or len(bodies) != 1 or bodies[0].get('is_solid') is not True:
        raise Stop('expected exactly one solid body')
    body = bodies[0]
    box, volume = body.get('bbox_mm'), body.get('volume_mm3')
    if (not isinstance(box, list) or len(box) != 6 or
            any(isinstance(v, bool) or not isinstance(v, (int, float)) or not math.isfinite(v) for v in box) or
            isinstance(volume, bool) or not isinstance(volume, (int, float)) or not math.isfinite(volume)):
        raise Stop('body volume or bounding box unavailable')
    expected = [0, 0, 0, 20, 10, 5]
    return {'bbox_mm': box, 'volume_mm3': volume, 'bbox_limit_mm': 0.001,
            'volume_limit_mm3': 0.1, 'measurement': 'NX inspect, mass-property accuracy setting 0.99',
            'within_limits': all(abs(a-b) <= 0.001 for a, b in zip(box, expected)) and abs(volume-1000) <= 0.1}


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--install-root', required=True, type=Path)
    p.add_argument('--input-part', required=True, type=Path)
    p.add_argument('--output-part', required=True, type=Path)
    p.add_argument('--evidence', required=True, type=Path, help='new summary JSON file')
    p.add_argument('--pid', required=True, type=int)
    p.add_argument('--session-epoch', required=True)
    a = p.parse_args()
    entry = a.install_root/'app/tools/start-mcp.ps1'
    if (not all(x.is_absolute() for x in (a.install_root, a.input_part, a.output_part, a.evidence)) or
            not entry.is_file() or not a.input_part.is_file() or a.input_part.suffix.lower() != '.prt' or
            a.output_part.suffix.lower() != '.prt' or a.output_part.exists() or not a.output_part.parent.is_dir() or
            a.evidence.exists() or not a.evidence.parent.is_dir() or same_path(a.input_part, a.output_part) or
            a.pid <= 0 or not re.fullmatch(str(a.pid) + r':[1-9][0-9]*', a.session_epoch)):
        p.error('absolute paths, existing independent part/installed entry, new output and evidence, and current PID:epoch required')
    report = {'status': 'INCONCLUSIVE', 'stage': 'initialize', 'pid': a.pid, 'session_epoch': a.session_epoch,
              'input_part': str(a.input_part), 'output_part': str(a.output_part), 'return': 'NOT_ATTEMPTED'}
    client = None
    creds = None
    try:
        client = Client(entry)
        init = client.initialize()
        report['server_version'] = (init.get('serverInfo') or {}).get('version')
        listing = client.request('tools/list', {})
        names = {item.get('name') for item in listing.get('tools', [])}
        required = {'nx_bridge_status', 'nx_bridge_ping', 'nx_takeover', 'nx_get_session', 'nx_inspect_part',
                    'nx_prepare_sketch', 'nx_prepare_extrude', 'nx_execute_plan', 'nx_get_operation',
                    'nx_verify_part', 'nx_save_copy', 'nx_return'}
        if not required <= names:
            raise Stop('required installed MCP tools missing')
        report['tool_count'] = len(names)
        report['stage'] = 'bridge_identity'
        status = client.call('nx_bridge_status', {})
        if (status.get('session_epoch') != a.session_epoch or str(status.get('pid')) != str(a.pid) or
                status.get('writes_halted') is not False or status.get('active_operations') != 0 or
                str(status.get('in_flight')) != '0' or status.get('ownership_state') != 'HUMAN_OWNED'):
            raise Stop('bridge PID/epoch, ownership, or idle state mismatch')
        nonce = 'a2-' + uuid.uuid4().hex
        ping = client.call('nx_bridge_ping', {'nonce': nonce})
        if ping.get('nonce') != nonce:
            raise Stop('bridge ping did not echo nonce')
        report['stage'] = 'takeover'
        client.uncertain = True  # lost takeover response cannot be safely returned automatically
        taken = client.call('nx_takeover', {'expected_pid': a.pid, 'expected_session_epoch': a.session_epoch,
                                           'expected_part_path': str(a.input_part),
                                           'artifact_scope': 'saved_independent_copy', 'authorize': True})
        owner, epoch = taken.get('ownership_id'), taken.get('binding_epoch')
        if (taken.get('ownership_state') != 'AI_OWNED' or taken.get('session_epoch') != a.session_epoch or
                not isinstance(owner, str) or not owner or type(epoch) is not int or epoch < 1):
            raise Uncertain('takeover identity unresolved')
        creds = {'ownership_id': owner, 'binding_epoch': epoch}
        client.uncertain = False
        report['binding_epoch'] = epoch
        report['stage'] = 'blank_preflight'
        session = client.call('nx_get_session', creds)
        if (not same_path(session.get('part_path'), a.input_part) or session.get('part_units') != 'Millimeters' or
                str(session.get('process_id')) != str(a.pid) or session.get('session_epoch') != a.session_epoch):
            raise Stop('part path or millimeter units mismatch')
        before = client.call('nx_inspect_part', creds)
        if any(not isinstance(before.get(k), list) for k in ('features', 'sketches', 'bodies')):
            raise Stop('test part inventory unavailable')
        baseline = [f.get('feature_type') for f in before['features']]
        report['baseline'] = {'feature_types': baseline, 'sketches': len(before['sketches']),
                              'bodies': len(before['bodies'])}
        # The supplied plain-mm Modeling template can contain its reference datum CSYS.
        if before['sketches'] or before['bodies'] or any(k != 'DATUM_CSYS' for k in baseline):
            raise Stop('test part contains modeling geometry or non-datum features')
        revision = before.get('revision_id')
        if not isinstance(revision, str) or not revision:
            raise Stop('revision unavailable')
        report['stage'] = 'sketch'
        sketch, verified = transaction(client, creds, revision, 'nx_prepare_sketch',
            {'plane': 'XY', 'origin_mm': [0, 0, 0], 'geometries': [
                {'id': 'r1', 'type': 'rectangle', 'corner_mm': [0, 0], 'width_mm': 20, 'height_mm': 10}]})
        sketch_id = sketch.get('sketch_id')
        if not isinstance(sketch_id, str) or not sketch_id:
            raise Stop('created sketch identity unavailable')
        report['stage'] = 'extrude'
        extrude, verified = transaction(client, creds, verified['revision_id'], 'nx_prepare_extrude',
            {'sketch_id': sketch_id, 'mode': 'create', 'direction': 'positive', 'extent': 'finite', 'depth_mm': 5})
        report['fresh_verify'] = {'verified': verified.get('verified'), 'volume_mm3': extrude.get('volume_mm3')}
        report['stage'] = 'save_reopen'
        saved, _ = client.operation('nx_save_copy', {**creds, 'target_path': str(a.output_part), 'reopen': True})
        new_owner, new_epoch = saved.get('new_ownership_id'), saved.get('new_binding_epoch')
        if (saved.get('saved') is not True or saved.get('reopened') is not True or
                not same_path(saved.get('saved_path'), a.output_part) or not a.output_part.is_file() or
                not isinstance(new_owner, str) or not new_owner or new_owner == owner or
                type(new_epoch) is not int or new_epoch == epoch):
            client.uncertain = True
            raise Uncertain('save/reopen ownership identity unresolved')
        creds = {'ownership_id': new_owner, 'binding_epoch': new_epoch}
        report['reopened_binding_epoch'] = new_epoch
        report['stage'] = 'reopen_readback'
        session = client.call('nx_get_session', creds)
        if (not same_path(session.get('part_path'), a.output_part) or session.get('part_units') != 'Millimeters' or
                str(session.get('process_id')) != str(a.pid) or session.get('session_epoch') != a.session_epoch):
            raise Stop('reopened part path or units mismatch')
        reopened = client.call('nx_inspect_part', creds)
        kinds = [f.get('feature_type') for f in reopened.get('features', [])]
        report['reopened_feature_types'] = kinds
        if len(reopened.get('sketches', [])) != 1 or kinds.count('EXTRUDE') != 1:
            raise Stop('reopened sketch or extrude count mismatch')
        report['geometry'] = read_geometry(reopened)
        if not report['geometry']['within_limits']:
            raise Stop('measured body dimensions or volume outside acceptance limits')
        report['stage'] = 'return'
        client.uncertain = True
        returned = client.call('nx_return', creds)
        if returned.get('ownership_state') != 'HUMAN_OWNED' or returned.get('safe_for_human') is not True:
            client.uncertain = True
            raise Uncertain('safe return not established')
        creds = None
        client.uncertain = False
        report.update(status='NX2506_PASS', stage='complete', **{'return': 'HUMAN_OWNED_SAFE'})
    except Exception as exc:
        report['failure'] = str(exc)
        if client and (client.pending or client.uncertain) and client.operation_id:
            report['last_operation_id'] = client.operation_id
        report['status'] = 'STOP_MANUAL_CHECK' if client and (client.uncertain or client.pending) else 'FAIL'
        if client and creds and not client.uncertain and not client.pending:
            try:
                status = client.call('nx_bridge_status', {})
                if (status.get('writes_halted') is False and status.get('active_operations') == 0 and
                        str(status.get('in_flight')) == '0' and str(status.get('pid')) == str(a.pid) and
                        status.get('ownership_state') == 'AI_OWNED' and status.get('ownership_id') == creds['ownership_id'] and
                        status.get('binding_epoch') == creds['binding_epoch'] and status.get('session_epoch') == a.session_epoch):
                    client.uncertain = True
                    returned = client.call('nx_return', creds)
                    if returned.get('ownership_state') == 'HUMAN_OWNED' and returned.get('safe_for_human') is True:
                        report['return'] = 'HUMAN_OWNED_SAFE'
                    else:
                        report['return'] = 'UNCONFIRMED'
                else:
                    report['return'] = 'NOT_SAFE_TO_ATTEMPT'
            except Exception:
                report['return'] = 'UNCONFIRMED'
        if report['return'] in ('NOT_SAFE_TO_ATTEMPT', 'UNCONFIRMED'):
            report['status'] = 'STOP_MANUAL_CHECK'
    finally:
        with a.evidence.open('x', encoding='utf8') as out:
            json.dump(report, out, ensure_ascii=False, indent=2, allow_nan=False)
            out.write('\n')
        print(json.dumps(report, ensure_ascii=False, allow_nan=False))
    return 0 if report['status'] == 'NX2506_PASS' else 2


if __name__ == '__main__':
    sys.exit(main())
