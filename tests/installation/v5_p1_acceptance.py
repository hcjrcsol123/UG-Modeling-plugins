"""V5 P1 installed-MCP acceptance; no project imports.

Run --help for the fixture and gate protocol. Never replay an uncertain operation.
The JSONL ledger is flushed before dispatch and omits ownership credentials.
"""
import argparse
import json
import math
import os
from pathlib import Path
import queue
import subprocess
import sys
import threading
import time
import uuid


class Stop(Exception):
    pass


class Unknown(Stop):
    pass


def require(condition, message):
    if not condition:
        raise Stop(message)


def same_path(a, b):
    return bool(a) and os.path.normcase(os.path.abspath(str(a))) == os.path.normcase(os.path.abspath(str(b)))


def near(actual, expected, tolerance):
    return (isinstance(actual, (int, float)) and not isinstance(actual, bool)
            and math.isfinite(actual) and abs(actual - expected) <= tolerance)


def vector(actual, expected, tolerance):
    return isinstance(actual, list) and len(actual) == len(expected) and all(
        near(a, e, tolerance) for a, e in zip(actual, expected))


class Ledger:
    def __init__(self, directory):
        directory.mkdir(exist_ok=False)
        self.file = (directory / 'events.jsonl').open('x', encoding='utf-8')
        self.secrets = set()

    def clean(self, value, key=''):
        if any(s in key.lower() for s in ('ownership_id', 'binding_epoch', 'token', 'password', 'secret', 'credential')):
            return '[REDACTED]'
        if isinstance(value, dict):
            return {k: self.clean(v, str(k)) for k, v in value.items()}
        if isinstance(value, list):
            return [self.clean(v) for v in value]
        if isinstance(value, str):
            for secret in self.secrets:
                if secret:
                    value = value.replace(secret, '[REDACTED]')
        return value

    def register_secrets(self, value):
        if isinstance(value, dict):
            for key, item in value.items():
                if 'ownership_id' in key.lower() and isinstance(item, str):
                    self.secrets.add(item)
                self.register_secrets(item)
        elif isinstance(value, list):
            for item in value:
                self.register_secrets(item)

    def write(self, event, **data):
        row = self.clean({'time_utc': time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime()), 'event': event, **data})
        self.file.write(json.dumps(row, ensure_ascii=False, allow_nan=False) + '\n')
        self.file.flush()
        os.fsync(self.file.fileno())


class Client:
    def __init__(self, command, ledger):
        self.ledger = ledger
        self.proc = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                     stderr=subprocess.DEVNULL, text=True, encoding='utf-8', bufsize=1)
        self.serial = 0
        self.lock = threading.Lock()
        self.pending = {}
        self.halted = False
        self.uncertain = False
        self.active_op = None
        threading.Thread(target=self.read, daemon=True).start()

    def read(self):
        try:
            for line in self.proc.stdout:
                try:
                    row = json.loads(line)
                    q = self.pending.get(row.get('id'))
                    if q:
                        q.put(row)
                except Exception:
                    pass
        finally:
            for q in list(self.pending.values()):
                q.put(None)

    def request(self, method, params, timeout=30):
        with self.lock:
            self.serial += 1
            ident = self.serial
            q = queue.Queue()
            self.pending[ident] = q
            self.proc.stdin.write(json.dumps({'jsonrpc': '2.0', 'id': ident, 'method': method, 'params': params}) + '\n')
            self.proc.stdin.flush()
        try:
            row = q.get(timeout=timeout)
        except queue.Empty as exc:
            raise Unknown(method + ': transport timeout') from exc
        finally:
            self.pending.pop(ident, None)
        if row is None:
            raise Unknown(method + ': transport closed')
        if 'error' in row:
            self.ledger.write('rpc_error', method=method, error=row['error'])
            raise Stop(method + ': JSON-RPC error')
        require(isinstance(row.get('result'), dict), method + ': missing result')
        return row['result']

    def initialize(self):
        result = self.request('initialize', {'protocolVersion': '2025-11-25', 'capabilities': {},
                               'clientInfo': {'name': 'v5-p1-acceptance', 'version': '1'}})
        require(result.get('protocolVersion') == '2025-11-25', 'protocol version mismatch')
        self.proc.stdin.write(json.dumps({'jsonrpc': '2.0', 'method': 'notifications/initialized', 'params': {}}) + '\n')
        self.proc.stdin.flush()
        self.ledger.write('initialize', result=result)

    def call(self, name, args, allow_error=False, timeout=30):
        result = self.request('tools/call', {'name': name, 'arguments': args}, timeout)
        body = result.get('structuredContent')
        if not isinstance(body, dict):
            raise Unknown(name + ': missing structuredContent')
        self.ledger.register_secrets(result)
        self.ledger.write('response', tool=name, response={'structuredContent': body, 'isError': result.get('isError')})
        if body.get('writes_halted') is True or body.get('state') == 'UNKNOWN' or body.get('outcome_unknown') is True:
            self.halted = True
            self.uncertain = True
            raise Unknown(name + ': unknown outcome or writes halted')
        if not allow_error and (result.get('isError') or body.get('ok') is False) and body.get('state') != 'FAILED':
            raise Stop(name + ': rejected ' + str(body.get('error', '')))
        return body

    def dispatch(self, name, args):
        require(not self.halted and not self.uncertain and self.active_op is None, 'writes stopped or operation unresolved')
        op = 'v5p1-' + uuid.uuid4().hex
        self.active_op = op
        self.ledger.write('before_dispatch', tool=name, operation_id=op, arguments=args)
        try:
            body = self.call(name, {**args, 'operation_id': op}, timeout=15)
        except BaseException:
            self.uncertain = True
            raise
        if body.get('operation_id') != op:
            self.uncertain = True
            raise Unknown(name + ': operation ID mismatch')
        return op, body

    def poll(self, op, body=None, terminal=('SUCCEEDED',), timeout=90):
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            body = body or self.call('nx_get_operation', {'operation_id': op})
            if body.get('operation_id') != op:
                self.uncertain = True
                raise Unknown('original operation ID mismatch')
            state = body.get('state')
            if state in ('SUCCEEDED', 'FAILED', 'CANCELLED'):
                self.active_op = None
                require(state in terminal, 'operation ' + op + ' ended ' + str(state))
                return body
            if state not in ('QUEUED', 'RUNNING'):
                self.uncertain = True
                raise Unknown('operation state unresolved: ' + str(state))
            time.sleep(.2)
            body = None
        self.uncertain = True
        raise Unknown('operation remains pending: ' + op)

    def operation(self, name, args):
        op, body = self.dispatch(name, args)
        body = self.poll(op, body)
        require(isinstance(body.get('result'), dict), name + ': missing operation result')
        return op, body['result']


def inventory(client, creds):
    result = client.call('nx_inspect_part', creds)
    require(all(isinstance(result.get(k), list) for k in ('features', 'sketches', 'bodies')), 'inventory incomplete')
    require(isinstance(result.get('revision_id'), str), 'missing revision')
    return result


def match_bodies(model, expected, tol, vtol):
    unmatched = list(model['bodies'])
    found = []
    for body in expected:
        matches = [b for b in unmatched if b.get('is_solid') is True and vector(b.get('bbox_mm'), body['bbox_mm'], tol)
                   and near(b.get('volume_mm3'), body['volume_mm3'], vtol)]
        require(len(matches) == 1, 'body bounding box/volume differs or is ambiguous')
        found.append(matches[0])
        unmatched.remove(matches[0])
    require(not unmatched, 'unexpected additional body')
    require(all(isinstance(b.get('journal_id'), str) and b['journal_id'] for b in found), 'body ID missing')
    return found


def query(client, creds, revision, selector, body_id=None, allow_error=False):
    args = {**creds, 'revision_id': revision, 'selector': selector}
    if body_id is not None:
        args['body_id'] = body_id
    return client.call('nx_query_faces', args, allow_error=allow_error)


def check_faces(client, creds, model, fixture, two=False):
    rev = model['revision_id']
    bodies = match_bodies(model, fixture['bodies'][:2 if two else 1], fixture['linear_tolerance_mm'], fixture['volume_tolerance_mm3'])
    all_faces = query(client, creds, rev, 'all_planar')
    candidates = all_faces.get('candidates')
    require(all_faces.get('selection_status') == 'all' and isinstance(candidates, list) and
            len(candidates) == all_faces.get('candidate_count') == 6 * len(bodies), 'all_planar response incomplete')
    effects = all_faces.get('read_effects') or {}
    require(effects.get('is_modified_before_read') == effects.get('is_modified_after_read') and
            effects.get('dirty_changed_by_read') is False and all_faces.get('revision_id') == rev,
            'face query changed work part state')
    native_faces = [(b['tag'], f['tag'], f['journal_id']) for b in model['bodies'] for f in b['faces']
                    if f['face_type'] == 'Planar']
    returned_faces = [(f['body_tag'], f['face_tag'], f['face_journal_id']) for f in candidates]
    require(sorted(native_faces) == sorted(returned_faces) and len({f[1] for f in returned_faces}) == len(returned_faces),
            'query face and entity identities do not match live inventory')
    expected = fixture['inclined_face']
    hits = [f for f in candidates if f.get('body_id') == bodies[0]['journal_id'] and
            vector(f.get('normal_world'), expected['normal_world'], fixture['normal_tolerance']) and
            vector(f.get('centroid_mm'), expected['centroid_mm'], fixture['linear_tolerance_mm']) and
            near(f.get('plane_offset_mm'), expected['plane_offset_mm'], fixture['linear_tolerance_mm']) and
            near(f.get('area_mm2'), expected['area_mm2'], fixture['area_tolerance_mm2'])]
    require(len(hits) == 1 and hits[0].get('face_journal_id') and hits[0].get('face_tag'), 'inclined face geometry/identity mismatch')
    scoped = query(client, creds, rev, 'all_planar', bodies[0]['journal_id'])
    require(scoped.get('candidate_count') == sum(f.get('body_id') == bodies[0]['journal_id'] for f in candidates)
            and all(f.get('body_id') == bodies[0]['journal_id'] for f in scoped.get('candidates', [])), 'body scope mismatch')
    require(any(f.get('face_tag') == hits[0]['face_tag'] for f in scoped.get('candidates', [])), 'scoped face identity changed')
    selected = query(client, creds, rev, 'negative Z side', bodies[0]['journal_id'])
    require(selected.get('selection_status') == 'unique' and selected.get('candidate_count') == 1 and
            selected.get('candidates', [])[0].get('body_id') == bodies[0]['journal_id'], 'scoped directional selector was not unique')
    at = query(client, creds, rev, 'positive X side at x=35 mm', bodies[0]['journal_id'])
    require(at.get('selection_status') == 'unique' and at['candidates'][0]['body_id'] == bodies[0]['journal_id'],
            'at-coordinate selector did not identify the original right side')
    outer = query(client, creds, rev, 'outermost negative Z side')
    require(outer.get('selection_status') == 'unique' and outer['candidates'][0]['face_tag'] == selected['candidates'][0]['face_tag'],
            'outermost selector did not resolve the lowest bottom')
    no_match = query(client, creds, rev, 'positive X side at x=100 mm')
    require(no_match.get('selection_status') == 'none' and no_match.get('candidate_count') == 0,
            'no-match selector returned a face')
    unsupported = query(client, creds, rev, 'not a supported selector')
    require(unsupported.get('selection_status') == 'unsupported_selector' and unsupported.get('clarification_required') is True,
            'unsupported selector did not require clarification')
    invalid = query(client, creds, rev, 'all_planar', 'v5p1-nonexistent-body', allow_error=True)
    require(invalid.get('ok') is False or invalid.get('error') or invalid.get('selection_status') == 'none', 'invalid body accepted')
    stale = query(client, creds, 'v5p1-nonexistent-revision', 'all_planar', allow_error=True)
    require(stale.get('ok') is False or stale.get('error'), 'stale revision accepted')
    if two:
        for b in bodies:
            item = query(client, creds, rev, 'all_planar', b['journal_id'])
            require(item.get('candidate_count', 0) > 0 and all(f.get('body_id') == b['journal_id'] for f in item['candidates']), 'second body scope mismatch')
        ambiguous = query(client, creds, rev, 'negative Z side')
        require(ambiguous.get('selection_status') == 'ambiguous' and ambiguous.get('clarification_required') is True,
                'two-body ambiguous selector was not reported')
    return bodies


def wait_file(path, seconds):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        if path.is_file():
            return
        time.sleep(.1)
    raise Stop('gate marker timed out: ' + str(path))


def main():
    p = argparse.ArgumentParser(description=__doc__, epilog='Fixture JSON: bodies=[{bbox_mm:[6 numbers],volume_mm3:number}, ...]; inclined_face={normal_world:[3],centroid_mm:[3],plane_offset_mm:number,area_mm2:number}; linear_tolerance_mm,volume_tolerance_mm3,normal_tolerance,area_tolerance_mm2; sketch={plane,origin_mm,geometries}; depth_mm. Gate: after prepare the harness creates --gate-request; operator starts the journal, which creates --gate-started and waits for --gate-release. All markers must be absent initially. Never reuse a halted or unresolved session.')
    launch = p.add_mutually_exclusive_group(required=True)
    launch.add_argument('--install-root', type=Path)
    launch.add_argument('--launch-argv-json', type=Path, help='JSON array of exact installed launch command arguments; never logged')
    for arg in ('part', 'output-part', 'fixture', 'evidence-dir', 'gate-request', 'gate-started', 'gate-release'):
        p.add_argument('--' + arg, type=Path, required=True)
    p.add_argument('--pid', type=int, required=True)
    p.add_argument('--session-epoch', required=True)
    p.add_argument('--gate-timeout', type=int, default=180)
    a = p.parse_args()
    paths = [a.part, a.output_part, a.fixture, a.evidence_dir, a.gate_request, a.gate_started, a.gate_release]
    if not all(x.is_absolute() for x in paths) or not a.part.is_file() or not a.fixture.is_file() or a.output_part.exists() or a.evidence_dir.exists() or any(x.exists() for x in (a.gate_request, a.gate_started, a.gate_release)) or same_path(a.part, a.output_part) or a.pid <= 0 or not a.session_epoch.startswith(str(a.pid) + ':'):
        p.error('absolute paths, existing part and fixture, new output/evidence/marker paths, distinct output, and matching PID:epoch required')
    fixture = json.loads(a.fixture.read_text(encoding='utf-8-sig'))
    if a.install_root:
        entry = a.install_root / 'app/tools/start-mcp.ps1'
        if not entry.is_file():
            p.error('installed start-mcp.ps1 not found')
        command = ['pwsh', '-NoProfile', '-NonInteractive', '-File', str(entry)]
    else:
        command = json.loads(a.launch_argv_json.read_text(encoding='utf-8-sig'))
        if not isinstance(command, list) or not command or not all(isinstance(x, str) and x for x in command):
            p.error('launch JSON must be a nonempty string array')
    ledger = Ledger(a.evidence_dir)
    ledger.write('configuration', part=str(a.part), output_part=str(a.output_part), fixture=fixture,
                 pid=a.pid, session_epoch=a.session_epoch, gate_request=str(a.gate_request),
                 gate_started=str(a.gate_started), gate_release=str(a.gate_release))
    client = None
    creds = None
    returned = False
    passed = False
    try:
        client = Client(command, ledger)
        client.initialize()
        tools = client.request('tools/list', {})
        ledger.write('tools_list', response=tools)
        needed = {'nx_ensure_ready', 'nx_get_capabilities', 'nx_bridge_status', 'nx_bridge_ping', 'nx_takeover', 'nx_return', 'nx_get_session', 'nx_inspect_part', 'nx_query_faces', 'nx_get_operation', 'nx_cancel_operation', 'nx_prepare_sketch', 'nx_prepare_extrude', 'nx_execute_plan', 'nx_verify_part', 'nx_save_copy'}
        require(needed <= {t.get('name') for t in tools.get('tools', [])}, 'installed MCP missing required tools')
        ready = client.call('nx_ensure_ready', {})
        require(ready.get('ready') is True, 'NX not ready')
        status = client.call('nx_bridge_status', {})
        require(str(status.get('pid')) == str(a.pid) and status.get('session_epoch') == a.session_epoch and status.get('ownership_state') == 'HUMAN_OWNED' and status.get('model_adapter_scope') == 'ug11_direct' and status.get('writes_halted') is False and status.get('active_operations') == 0, 'UG11 idle bridge identity mismatch')
        nonce = uuid.uuid4().hex
        require(client.call('nx_bridge_ping', {'nonce': nonce}).get('nonce') == nonce, 'bridge ping mismatch')
        client.call('nx_get_capabilities', {})
        for scope in ('current_work_part', 'saved_independent_copy'):
            client.uncertain = True
            taken = client.call('nx_takeover', {'expected_pid': a.pid, 'expected_session_epoch': a.session_epoch,
                                 'expected_part_path': str(a.part), 'artifact_scope': scope, 'authorize': True})
            require(taken.get('ownership_state') == 'AI_OWNED' and taken.get('session_epoch') == a.session_epoch and isinstance(taken.get('ownership_id'), str) and isinstance(taken.get('binding_epoch'), int), 'takeover identity unresolved')
            creds = {'ownership_id': taken['ownership_id'], 'binding_epoch': taken['binding_epoch']}
            client.uncertain = False
            session = client.call('nx_get_session', creds)
            require(same_path(session.get('part_path'), a.part) and session.get('part_units') == 'Millimeters' and str(session.get('process_id')) == str(a.pid) and session.get('session_epoch') == a.session_epoch, 'part identity or units mismatch')
            model = inventory(client, creds)
            check_faces(client, creds, model, fixture)
            if scope == 'current_work_part':
                client.uncertain = True
                returned_body = client.call('nx_return', creds)
                require(returned_body.get('ownership_state') == 'HUMAN_OWNED' and returned_body.get('safe_for_human') is True, 'first return unsafe')
                creds = None
                client.uncertain = False
        caps = client.call('nx_get_capabilities', {})
        require(caps.get('model_write_enabled') is True and caps.get('writes_halted') is False, 'write capability not enabled')
        revision = model['revision_id']
        _, prepared = client.operation('nx_prepare_sketch', {**creds, 'revision_id': revision, **fixture['sketch']})
        plan_id = (prepared.get('plan') or {}).get('plan_id')
        require(isinstance(plan_id, str) and plan_id, 'prepared sketch has no plan ID')
        # The external journal must start only after this marker, so preparation never deadlocks.
        a.gate_request.write_text('prepared\n', encoding='utf-8')
        ledger.write('gate_requested', plan_id=plan_id)
        wait_file(a.gate_started, a.gate_timeout)
        op, submitted = client.dispatch('nx_execute_plan', {**creds, 'plan_id': plan_id})
        queued = client.call('nx_get_operation', {'operation_id': op}, timeout=15)
        require(queued.get('operation_id') == op and queued.get('state') == 'QUEUED' and queued.get('cancellable') is True, 'operation was not observed queued and cancellable')
        cancelled = client.call('nx_cancel_operation', {'operation_id': op}, timeout=15)
        require(cancelled.get('operation_id') == op and cancelled.get('state') == 'CANCELLED', 'cancellation did not return CANCELLED')
        confirmed = client.call('nx_get_operation', {'operation_id': op}, timeout=15)
        require(confirmed.get('operation_id') == op and confirmed.get('state') == 'CANCELLED', 'original operation not CANCELLED')
        client.active_op = None
        a.gate_release.write_text('release\n', encoding='utf-8')
        ledger.write('gate_released')
        after_cancel = inventory(client, creds)
        require(after_cancel.get('revision_id') == revision and after_cancel['features'] == model['features'] and after_cancel['sketches'] == model['sketches'], 'cancelled operation changed model inventory')
        match_bodies(after_cancel, fixture['bodies'][:1], fixture['linear_tolerance_mm'], fixture['volume_tolerance_mm3'])
        # A fresh prepared plan avoids relying on a cancelled plan being reusable.
        _, prepared = client.operation('nx_prepare_sketch', {**creds, 'revision_id': revision, **fixture['sketch']})
        plan_id = (prepared.get('plan') or {}).get('plan_id')
        require(isinstance(plan_id, str) and plan_id, 'second sketch plan missing')
        _, stale_prepared = client.operation('nx_prepare_sketch', {**creds, 'revision_id': revision, **fixture['sketch']})
        stale_plan_id = (stale_prepared.get('plan') or {}).get('plan_id')
        require(isinstance(stale_plan_id, str) and stale_plan_id != plan_id, 'independent stale-plan candidate missing')
        execute_id, executed = client.operation('nx_execute_plan', {**creds, 'plan_id': plan_id})
        require(executed.get('mutation_state') == 'APPLIED' and executed.get('plan_id') == plan_id and executed.get('sketch_id'), 'sketch execution not applied')
        _, verified = client.operation('nx_verify_part', {**creds, 'execute_operation_id': execute_id})
        require(verified.get('verified') is True and verified.get('execute_operation_id') == execute_id and verified.get('plan_id') == plan_id and verified.get('revision_id'), 'sketch verification failed')
        pre_stale = inventory(client, creds)
        stale_op, stale_result = client.dispatch('nx_execute_plan', {**creds, 'plan_id': stale_plan_id})
        stale_result = client.poll(stale_op, stale_result, terminal=('FAILED',))
        error = stale_result.get('error') or {}
        require(isinstance(error, dict) and error.get('code') == 'STALE_PLAN', 'changed-revision plan did not fail as STALE_PLAN')
        stale_query = client.call('nx_get_operation', {'operation_id': stale_op})
        require(stale_query.get('operation_id') == stale_op and stale_query.get('state') == 'FAILED', 'stale plan original operation not queryable')
        post_stale = inventory(client, creds)
        require(all(pre_stale[k] == post_stale[k] for k in ('revision_id', 'features', 'sketches')), 'stale plan changed the part')
        _, prepared = client.operation('nx_prepare_extrude', {**creds, 'revision_id': verified['revision_id'], 'sketch_id': executed['sketch_id'], 'mode': 'create', 'direction': 'positive', 'extent': 'finite', 'depth_mm': fixture['depth_mm']})
        plan_id = (prepared.get('plan') or {}).get('plan_id')
        require(isinstance(plan_id, str) and plan_id, 'extrude plan missing')
        execute_id, executed = client.operation('nx_execute_plan', {**creds, 'plan_id': plan_id})
        require(executed.get('mutation_state') == 'APPLIED' and executed.get('plan_id') == plan_id, 'extrude execution not applied')
        _, verified = client.operation('nx_verify_part', {**creds, 'execute_operation_id': execute_id})
        require(verified.get('verified') is True and verified.get('execute_operation_id') == execute_id and verified.get('plan_id') == plan_id, 'extrude verification failed')
        check_faces(client, creds, inventory(client, creds), fixture, two=True)
        old_creds = creds
        _, saved = client.operation('nx_save_copy', {**creds, 'target_path': str(a.output_part), 'reopen': True})
        client.uncertain = True  # ownership rotates; do not use the old binding if validation fails
        require(saved.get('saved') is True and saved.get('reopened') is True and same_path(saved.get('saved_path'), a.output_part) and a.output_part.is_file() and isinstance(saved.get('new_ownership_id'), str) and saved['new_ownership_id'] != old_creds['ownership_id'] and isinstance(saved.get('new_binding_epoch'), int) and saved['new_binding_epoch'] != old_creds['binding_epoch'], 'save/reopen binding unresolved')
        creds = {'ownership_id': saved['new_ownership_id'], 'binding_epoch': saved['new_binding_epoch']}
        client.uncertain = False
        session = client.call('nx_get_session', creds)
        require(same_path(session.get('part_path'), a.output_part) and session.get('part_units') == 'Millimeters' and session.get('session_epoch') == a.session_epoch, 'reopened session mismatch')
        check_faces(client, creds, inventory(client, creds), fixture, two=True)
        client.uncertain = True
        returned_body = client.call('nx_return', creds)
        require(returned_body.get('ownership_state') == 'HUMAN_OWNED' and returned_body.get('safe_for_human') is True, 'final return unsafe')
        creds = None
        client.uncertain = False
        returned = True
        passed = True
    except BaseException as exc:
        ledger.write('failure', kind=type(exc).__name__, detail=str(exc), active_operation_id=client.active_op if client else None)
        if a.gate_request.exists() and not a.gate_release.exists():
            try:
                a.gate_release.write_text('release after stop\n', encoding='utf-8')
                ledger.write('gate_released_after_stop')
            except OSError as release_exc:
                ledger.write('gate_release_failed', error=str(release_exc))
        if client and client.active_op:
            # Query the original operation only; never submit a replacement.
            try:
                recovered = client.call('nx_get_operation', {'operation_id': client.active_op}, allow_error=True, timeout=10)
                ledger.write('interruption_recovery', original_operation_id=client.active_op, response=recovered)
            except BaseException as recovery_exc:
                ledger.write('recovery_unavailable', original_operation_id=client.active_op, error=str(recovery_exc))
    finally:
        if a.gate_request.exists() and not a.gate_release.exists():
            try:
                a.gate_release.write_text('release after stop\n', encoding='utf-8')
                ledger.write('gate_released_after_stop')
            except OSError as exc:
                ledger.write('gate_release_failed', error=str(exc))
        if client and creds and not client.uncertain and not client.halted and not client.active_op:
            try:
                status = client.call('nx_bridge_status', {})
                if status.get('writes_halted') is False and status.get('active_operations') == 0 and status.get('session_epoch') == a.session_epoch and status.get('ownership_id') == creds['ownership_id'] and status.get('binding_epoch') == creds['binding_epoch']:
                    result = client.call('nx_return', creds)
                    returned = result.get('ownership_state') == 'HUMAN_OWNED' and result.get('safe_for_human') is True
            except BaseException as exc:
                ledger.write('return_failure', detail=str(exc))
        ledger.write('conclusion', passed=passed and returned, safe_return=returned,
                     halted=client.halted if client else None, uncertain=client.uncertain if client else None,
                     original_operation_id=client.active_op if client else None)
        if client:
            try:
                client.proc.stdin.close()
                client.proc.wait(timeout=5)
            except Exception:
                client.proc.terminate()
        ledger.file.close()
    return 0 if passed and returned else 2


if __name__ == '__main__':
    sys.exit(main())
