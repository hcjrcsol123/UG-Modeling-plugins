"""V5 P2 installed-MCP live UG11 acceptance; no project imports.

Validates T14 (nx_prepare_datum_plane), T15 (nx_prepare_sketch),
T11 (nx_inspect_sketch), T42 (nx_prepare_operation), plus cross-cutting
T02/T08/T10/T43/T44/T45/T06 on an independent UG11 work part.
Pre-records every operation_id with flush+fsync before dispatch, redacts
ownership credentials, never replays uncertain operations, and halts
immediately on UNKNOWN or writes_halted.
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


def as_float(value):
    if isinstance(value, bool):
        return float('nan')
    if isinstance(value, (int, float)):
        return float(value)
    if isinstance(value, str):
        try:
            return float(value)
        except ValueError:
            return float('nan')
    return float('nan')


def near(actual, expected, tolerance=1e-3):
    val = as_float(actual)
    return math.isfinite(val) and abs(val - expected) <= tolerance


def vector(actual, expected, tolerance=1e-3):
    return isinstance(actual, list) and len(actual) == len(expected) and all(
        near(a, e, tolerance) for a, e in zip(actual, expected)
    )


def dot3(a, b):
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def cross3(a, b):
    return [
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    ]


def norm3(v):
    length = math.sqrt(dot3(v, v))
    require(length > 1e-12, 'zero-length vector')
    return [v[0] / length, v[1] / length, v[2] / length]


def rodrigues(vec, axis, angle_deg):
    u = norm3(axis)
    rad = math.radians(angle_deg)
    c = math.cos(rad)
    s = math.sin(rad)
    uxv = cross3(u, vec)
    udotv = dot3(u, vec)
    return norm3([
        vec[i] * c + uxv[i] * s + u[i] * udotv * (1.0 - c)
        for i in range(3)
    ])


def local_to_world(origin, x_axis, y_axis, lx, ly):
    return [
        origin[i] + lx * x_axis[i] + ly * y_axis[i]
        for i in range(3)
    ]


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
        self.proc = subprocess.Popen(
            command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.DEVNULL, text=True, encoding='utf-8', bufsize=1,
        )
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

    def request(self, method, params, timeout=45):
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
            raise Stop(method + ': JSON-RPC error ' + json.dumps(row['error'], ensure_ascii=False))
        require(isinstance(row.get('result'), dict), method + ': missing result')
        return row['result']

    def initialize(self):
        result = self.request('initialize', {
            'protocolVersion': '2025-11-25',
            'capabilities': {},
            'clientInfo': {'name': 'v5-p2-acceptance', 'version': '1'},
        })
        require(result.get('protocolVersion') == '2025-11-25', 'protocol version mismatch')
        self.proc.stdin.write(json.dumps({'jsonrpc': '2.0', 'method': 'notifications/initialized', 'params': {}}) + '\n')
        self.proc.stdin.flush()
        self.ledger.write('initialize', result=result)

    def call(self, name, args, allow_error=False, timeout=45):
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
            raise Stop(name + ': rejected ' + json.dumps(body.get('error', body), ensure_ascii=False))
        return body

    def dispatch(self, name, args):
        require(not self.halted and not self.uncertain and self.active_op is None, 'writes stopped or operation unresolved')
        op = 'v5p2-' + uuid.uuid4().hex
        self.active_op = op
        self.ledger.write('before_dispatch', tool=name, operation_id=op, arguments=args)
        try:
            body = self.call(name, {**args, 'operation_id': op}, timeout=30)
        except BaseException:
            self.uncertain = True
            raise
        if body.get('operation_id') != op:
            self.uncertain = True
            raise Unknown(name + ': operation ID mismatch')
        return op, body

    def poll(self, op, body=None, terminal=('SUCCEEDED',), timeout=120):
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            body = body or self.call('nx_get_operation', {'operation_id': op})
            if body.get('operation_id') != op:
                self.uncertain = True
                raise Unknown('original operation ID mismatch')
            state = body.get('state')
            if state in ('SUCCEEDED', 'FAILED', 'CANCELLED'):
                self.active_op = None
                require(state in terminal, 'operation ' + op + ' ended ' + str(state) + ': ' + json.dumps(body.get('error'), ensure_ascii=False))
                return body
            if state not in ('QUEUED', 'RUNNING'):
                self.uncertain = True
                raise Unknown('operation state unresolved: ' + str(state))
            time.sleep(0.2)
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
    require(all(isinstance(result.get(k), list) for k in ('features', 'sketches', 'bodies', 'expressions')), 'inventory incomplete')
    require(isinstance(result.get('revision_id'), str) and result['revision_id'], 'missing revision_id')
    effects = result.get('read_effects') or {}
    require(effects.get('dirty_changed_by_read') is False, 'nx_inspect_part changed work part dirty state')
    return result


def inspect_sketch(client, creds, sketch_id):
    result = client.call('nx_inspect_sketch', {**creds, 'sketch_id': sketch_id})
    effects = result.get('read_effects') or {}
    require(effects.get('dirty_changed_by_read') is False, 'nx_inspect_sketch changed work part dirty state')
    sketch = result.get('sketch')
    require(isinstance(sketch, dict) and sketch.get('journal_id') == sketch_id, 'nx_inspect_sketch returned wrong sketch')
    return result, sketch


def apply_plan(client, creds, prepare_tool, prepare_args):
    prep_op, prepared = client.operation(prepare_tool, {**creds, **prepare_args})
    plan_id = (prepared.get('plan') or {}).get('plan_id') or prepared.get('plan_id')
    require(isinstance(plan_id, str) and plan_id, prepare_tool + ': missing plan_id')
    exec_op, executed = client.operation('nx_execute_plan', {**creds, 'plan_id': plan_id})
    require(executed.get('mutation_state') == 'APPLIED' and executed.get('plan_id') == plan_id,
            prepare_tool + ': execution did not apply')
    ver_op, verified = client.operation('nx_verify_part', {**creds, 'execute_operation_id': exec_op})
    require(verified.get('verified') is True and verified.get('execute_operation_id') == exec_op,
            prepare_tool + ': verification failed')
    checks = verified.get('checks') or {}
    require(isinstance(checks, dict) and checks and all(
        isinstance(v, dict) and v.get('status') == 'VERIFIED' for v in checks.values()
    ), prepare_tool + ': not all verification checks were VERIFIED')
    return {
        'prepare_op': prep_op,
        'plan_id': plan_id,
        'execute_op': exec_op,
        'verify_op': ver_op,
        'prepared': prepared,
        'executed': executed,
        'verified': verified,
        'revision_id': verified['revision_id'],
    }


def find_feature(model, feature_id):
    hits = [f for f in model['features'] if f.get('journal_id') == feature_id]
    require(len(hits) == 1, 'feature not uniquely found: ' + str(feature_id))
    return hits[0]


def match_line_by_endpoints(geometries, expected_start_world, expected_end_world, tol=1e-2):
    hits = []
    for g in geometries:
        if g.get('kind') != 'LINE':
            continue
        s = g.get('start')
        e = g.get('end')
        if (vector(s, expected_start_world, tol) and vector(e, expected_end_world, tol)) or (
            vector(s, expected_end_world, tol) and vector(e, expected_start_world, tol)
        ):
            hits.append(g)
    require(len(hits) == 1, 'expected unique LINE for world endpoints ' + str((expected_start_world, expected_end_world)))
    return hits[0]


def find_driving_dim(constraints, constraint_type, target_ref_substring, expected_val=None):
    hits = []
    for c in constraints:
        if c.get('class') != 'DIMENSIONAL' or c.get('constraint_type') != constraint_type:
            continue
        if c.get('is_driving') is not True or c.get('dimension_state') != 'Driving':
            continue
        refs = c.get('geometry_refs') or []
        if not any(target_ref_substring in r for r in refs):
            continue
        if expected_val is not None and not near(c.get('value'), expected_val, 1e-2):
            continue
        hits.append(c)
    require(len(hits) == 1, f'expected unique Driving {constraint_type} referencing {target_ref_substring}, got {len(hits)}')
    return hits[0]


def verify_driving_dimensions_consistency(executed, inspected_sketch):
    driving = executed.get('driving_dimensions')
    require(isinstance(driving, list) and len(driving) > 0, 'expected non-empty driving_dimensions in execute result')
    cids = [d.get('constraint_id') for d in driving]
    require(all(isinstance(cid, str) and cid for cid in cids), 'invalid constraint_id in driving_dimensions')
    require(len(cids) == len(set(cids)), 'duplicate constraint_id in driving_dimensions: ' + str(cids))

    exec_dims = {
        c['journal_id']: c for c in (executed.get('constraints') or [])
        if c.get('class') == 'DIMENSIONAL' and c.get('is_driving') is True
    }
    insp_dims = {
        c['journal_id']: c for c in (inspected_sketch.get('constraints') or [])
        if c.get('class') == 'DIMENSIONAL' and c.get('is_driving') is True
    }
    require(set(cids) == set(exec_dims.keys()) == set(insp_dims.keys()),
            f'driving_dimensions constraint_id set mismatch vs constraints: {cids} vs {list(exec_dims.keys())}')
    for d in driving:
        cid = d['constraint_id']
        for source_name, cmap in (('executed.constraints', exec_dims), ('inspected.constraints', insp_dims)):
            c = cmap[cid]
            require(
                d.get('constraint_type') == c.get('constraint_type')
                and d.get('expression_name') == c.get('expression_name')
                and d.get('expression_rhs') == c.get('expression_rhs')
                and sorted(d.get('geometry_refs') or []) == sorted(c.get('geometry_refs') or [])
                and near(d.get('value_mm'), as_float(c.get('value')), 1e-6),
                f'driving_dimensions[{cid}] mismatch against {source_name}: {d} vs {c}',
            )


def main():
    p = argparse.ArgumentParser(description=__doc__)
    launch = p.add_mutually_exclusive_group(required=True)
    launch.add_argument('--install-root', type=Path)
    launch.add_argument('--launch-argv-json', type=Path)
    for arg in ('part', 'reopen-part', 'edited-part', 'fixture', 'evidence-dir'):
        p.add_argument('--' + arg, type=Path, required=True)
    p.add_argument('--pid', type=int, required=True)
    p.add_argument('--session-epoch', required=True)
    a = p.parse_args()

    paths = [a.part, a.reopen_part, a.edited_part, a.fixture, a.evidence_dir]
    if (
        not all(x.is_absolute() for x in paths)
        or not a.part.is_file()
        or not a.fixture.is_file()
        or a.reopen_part.exists()
        or a.edited_part.exists()
        or a.evidence_dir.exists()
        or same_path(a.part, a.reopen_part)
        or same_path(a.part, a.edited_part)
        or same_path(a.reopen_part, a.edited_part)
        or a.pid <= 0
        or not a.session_epoch.startswith(str(a.pid) + ':')
    ):
        p.error('absolute paths, existing part/fixture, new output/evidence paths, distinct PRT paths, and matching PID:epoch required')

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
    ledger.write(
        'configuration',
        part=str(a.part),
        reopen_part=str(a.reopen_part),
        edited_part=str(a.edited_part),
        pid=a.pid,
        session_epoch=a.session_epoch,
        fixture=fixture,
    )

    summary = {'steps': [], 'operations': {}}
    client = None
    creds = None
    returned = False
    passed = False

    try:
        client = Client(command, ledger)
        client.initialize()
        tools = client.request('tools/list', {})
        ledger.write('tools_list', tool_count=len(tools.get('tools', [])))
        tool_names = {t.get('name') for t in tools.get('tools', [])}
        needed = {
            'nx_ensure_ready', 'nx_get_capabilities', 'nx_bridge_status', 'nx_bridge_ping',
            'nx_takeover', 'nx_return', 'nx_get_session', 'nx_inspect_part', 'nx_query_faces',
            'nx_inspect_sketch', 'nx_get_operation', 'nx_cancel_operation',
            'nx_prepare_datum_plane', 'nx_prepare_sketch', 'nx_prepare_extrude',
            'nx_prepare_operation', 'nx_execute_plan', 'nx_verify_part', 'nx_save_copy',
        }
        require(len(tool_names) == 47 and needed <= tool_names, 'installed MCP missing required 47 tools')

        ready = client.call('nx_ensure_ready', {})
        require(ready.get('ready') is True, 'NX not ready')
        status = client.call('nx_bridge_status', {})
        require(
            str(status.get('pid')) == str(a.pid)
            and status.get('session_epoch') == a.session_epoch
            and status.get('ownership_state') == 'HUMAN_OWNED'
            and status.get('model_adapter_scope') == 'ug11_direct'
            and status.get('model_datum_plane_adapter_available') is True
            and status.get('model_feature_plan_adapter_available') is True
            and status.get('model_parameter_edit_adapter_available') is True
            and status.get('model_save_copy_available') is True
            and status.get('writes_halted') is False
            and status.get('active_operations') == 0,
            'UG11 idle bridge status/capabilities mismatch',
        )
        nonce = uuid.uuid4().hex
        require(client.call('nx_bridge_ping', {'nonce': nonce}).get('nonce') == nonce, 'bridge ping mismatch')
        idle_caps = client.call('nx_get_capabilities', {})
        require(idle_caps.get('model_write_enabled') is False and idle_caps.get('ownership_state') == 'HUMAN_OWNED',
                'idle capabilities should not enable writes before takeover')

        # Read-only current_work_part check followed by writable saved_independent_copy takeover.
        for scope in ('current_work_part', 'saved_independent_copy'):
            client.uncertain = True
            taken = client.call('nx_takeover', {
                'expected_pid': a.pid,
                'expected_session_epoch': a.session_epoch,
                'expected_part_path': str(a.part),
                'artifact_scope': scope,
                'authorize': True,
            })
            require(
                taken.get('ownership_state') == 'AI_OWNED'
                and taken.get('session_epoch') == a.session_epoch
                and isinstance(taken.get('ownership_id'), str)
                and isinstance(taken.get('binding_epoch'), int),
                'takeover identity unresolved',
            )
            creds = {'ownership_id': taken['ownership_id'], 'binding_epoch': taken['binding_epoch']}
            client.uncertain = False
            session = client.call('nx_get_session', creds)
            require(
                same_path(session.get('part_path'), a.part)
                and session.get('part_units') == 'Millimeters'
                and str(session.get('process_id')) == str(a.pid)
                and session.get('session_epoch') == a.session_epoch
                and session.get('model_write_supported') is (scope == 'saved_independent_copy'),
                'session identity or write support mismatch',
            )
            if scope == 'current_work_part':
                client.uncertain = True
                ret_ro = client.call('nx_return', creds)
                require(ret_ro.get('ownership_state') == 'HUMAN_OWNED' and ret_ro.get('safe_for_human') is True,
                        'read-only return unsafe')
                creds = None
                client.uncertain = False

        caps = client.call('nx_get_capabilities', {})
        require(
            caps.get('model_write_enabled') is True
            and caps.get('writes_halted') is False
            and caps.get('model_datum_plane_adapter_available') is True
            and caps.get('model_datum_plane_write_enabled') is True
            and caps.get('model_feature_plan_adapter_available') is True
            and caps.get('model_parameter_edit_adapter_available') is True
            and caps.get('model_save_copy_enabled') is True,
            'writable capabilities not enabled',
        )

        # Baseline inventory & T10 dynamic planar face discovery.
        model0 = inventory(client, creds)
        rev = model0['revision_id']
        require(len(model0['bodies']) == 1 and len(model0['sketches']) == 0, 'expected clean 1-body input part')
        base_body_exp = fixture['base_body']
        require(
            vector(model0['bodies'][0].get('bbox_mm'), base_body_exp['bbox_mm'], fixture['linear_tolerance_mm'])
            and near(model0['bodies'][0].get('volume_mm3'), base_body_exp['volume_mm3'], fixture['volume_tolerance_mm3']),
            'base body geometry mismatch',
        )

        faces0 = client.call('nx_query_faces', {**creds, 'revision_id': rev, 'selector': 'all_planar'})
        require(faces0.get('selection_status') == 'all' and faces0.get('candidate_count') == 6, 'expected 6 planar faces')
        require((faces0.get('read_effects') or {}).get('dirty_changed_by_read') is False, 'face query dirtied part')
        inc_exp = fixture['inclined_face']
        inc_hits = [
            f for f in faces0['candidates']
            if vector(f.get('normal_world'), inc_exp['normal_world'], fixture['normal_tolerance'])
            and vector(f.get('centroid_mm'), inc_exp['centroid_mm'], fixture['linear_tolerance_mm'])
            and near(f.get('plane_offset_mm'), inc_exp['plane_offset_mm'], fixture['linear_tolerance_mm'])
            and near(f.get('area_mm2'), inc_exp['area_mm2'], fixture['area_tolerance_mm2'])
        ]
        require(len(inc_hits) == 1, 'inclined planar face not uniquely matched from nx_query_faces')
        inc_face = inc_hits[0]
        base_body_id = inc_face['body_id']
        inc_face_id = inc_face['face_journal_id']
        inc_face_tag = inc_face['face_tag']
        inc_normal = inc_face['normal_world']
        inc_centroid = inc_face['centroid_mm']
        require(base_body_id and inc_face_id and inc_face_tag, 'missing dynamic body/face identifiers')
        summary['inclined_face_initial'] = {
            'body_id': base_body_id, 'face_journal_id': inc_face_id, 'face_tag': inc_face_tag,
            'normal_world': inc_normal, 'centroid_mm': inc_centroid,
        }

        # =========================================================================
        # STEP 1 (First per user prompt): T14 Fixed Datum Plane + T15 Sketch on it
        # =========================================================================
        fixed_origin = [45.0, 12.0, 28.0]
        fixed_normal = [0.0, 0.6, 0.8]
        fixed_x = [1.0, 0.0, 0.0]
        fixed_y = cross3(fixed_normal, fixed_x)  # [0.0, 0.8, -0.6]

        dp_fixed = apply_plan(client, creds, 'nx_prepare_datum_plane', {
            'revision_id': rev,
            'origin_mm': fixed_origin,
            'normal': fixed_normal,
            'x_axis': fixed_x,
        })
        rev = dp_fixed['revision_id']
        fixed_datum_id = dp_fixed['executed']['datum_plane_id']
        summary['operations']['t14_fixed'] = dp_fixed['execute_op']

        model_dp1 = inventory(client, creds)
        feat_dp1 = find_feature(model_dp1, fixed_datum_id)
        dp1_rec = feat_dp1.get('datum_plane') or {}
        require(
            feat_dp1.get('feature_type') == 'ABSOLUTE_DATUM_PLANE'
            and dp1_rec.get('mode') == 'fixed'
            and dp1_rec.get('native') is True
            and vector(dp1_rec.get('origin'), fixed_origin, 1e-3)
            and vector(dp1_rec.get('normal'), fixed_normal, 1e-6)
            and vector(dp1_rec.get('x_axis'), fixed_x, 1e-6)
            and vector(dp1_rec.get('y_axis'), fixed_y, 1e-6),
            'T14 fixed datum plane readback mismatch',
        )
        summary['steps'].append({'item': 'T14.fixed', 'feature_id': fixed_datum_id, 'status': 'PASS'})

        # T15.1 Sketch on fixed datum plane (legacy_driving, omitting origin_mm to use datum origin)
        sk_datum_exec = apply_plan(client, creds, 'nx_prepare_sketch', {
            'revision_id': rev,
            'support_datum_plane_id': fixed_datum_id,
            'x_axis': fixed_x,
            'constraint_mode': 'legacy_driving',
            'geometries': [
                {'id': 'hl1', 'type': 'line', 'start_mm': [0.0, 0.0], 'end_mm': [16.0, 0.0]},
                {'id': 'vl1', 'type': 'line', 'start_mm': [0.0, 2.0], 'end_mm': [0.0, 14.0]},
                {'id': 'dl1', 'type': 'line', 'start_mm': [4.0, 3.0], 'end_mm': [14.0, 11.0]},
                {'id': 'c1', 'type': 'circle', 'center_mm': [-14.0, 8.0], 'diameter_mm': 10.0},
            ],
        })
        rev = sk_datum_exec['revision_id']
        datum_sketch_id = sk_datum_exec['executed']['sketch_id']
        summary['operations']['t15_datum_sketch'] = sk_datum_exec['execute_op']

        # T11.1 Inspect datum-supported sketch
        model_after_sk1 = inventory(client, creds)
        fixed_dp_feats = [f for f in model_after_sk1['features'] if f.get('feature_type') == 'ABSOLUTE_DATUM_PLANE']
        require(len(fixed_dp_feats) == 1, 'expected unique ABSOLUTE_DATUM_PLANE feature after datum sketch commit')
        fixed_datum_id = fixed_dp_feats[0]['journal_id']

        _, sk_datum = inspect_sketch(client, creds, datum_sketch_id)
        require(
            sk_datum.get('status') == 'WellConstrained'
            and sk_datum.get('degrees_of_freedom') == '0'
            and sk_datum.get('units') == 'Millimeters'
            and vector(sk_datum.get('origin'), fixed_origin, 1e-3)
            and vector(sk_datum.get('normal'), fixed_normal, 1e-6)
            and vector(sk_datum.get('x_axis'), fixed_x, 1e-6)
            and vector(sk_datum.get('y_axis'), fixed_y, 1e-6),
            'T11 datum sketch frame/status mismatch',
        )
        sup_datum = sk_datum.get('support_association') or {}
        require(
            sup_datum.get('support_kind') == 'DATUM_PLANE'
            and sup_datum.get('datum_plane_id') == fixed_datum_id
            and sup_datum.get('native') is True
            and sup_datum.get('native_feature_parent') is True
            and fixed_datum_id in (sup_datum.get('ancestor_feature_ids') or []),
            'T11 datum sketch support_association mismatch',
        )
        datum_geoms = sk_datum.get('geometry') or []
        require(len(datum_geoms) == 4 and all(g.get('reference_status') == 'Active' for g in datum_geoms),
                'T11 datum sketch geometry count or reference_status mismatch')
        hl1_obj = match_line_by_endpoints(
            datum_geoms,
            local_to_world(fixed_origin, fixed_x, fixed_y, 0.0, 0.0),
            local_to_world(fixed_origin, fixed_x, fixed_y, 16.0, 0.0),
        )
        vl1_obj = match_line_by_endpoints(
            datum_geoms,
            local_to_world(fixed_origin, fixed_x, fixed_y, 0.0, 2.0),
            local_to_world(fixed_origin, fixed_x, fixed_y, 0.0, 14.0),
        )
        dl1_obj = match_line_by_endpoints(
            datum_geoms,
            local_to_world(fixed_origin, fixed_x, fixed_y, 4.0, 3.0),
            local_to_world(fixed_origin, fixed_x, fixed_y, 14.0, 11.0),
        )
        c1_arcs = [g for g in datum_geoms if g.get('kind') == 'ARC']
        require(len(c1_arcs) == 1 and near(c1_arcs[0].get('radius_mm'), 5.0, 1e-3) and vector(
            c1_arcs[0].get('center'), local_to_world(fixed_origin, fixed_x, fixed_y, -14.0, 8.0), 1e-3
        ), 'T11 datum sketch circle readback mismatch')
        hl1_id = hl1_obj['journal_id']
        vl1_id = vl1_obj['journal_id']
        dl1_id = dl1_obj['journal_id']
        c1_id = c1_arcs[0]['journal_id']

        datum_constraints = sk_datum.get('constraints') or []
        require(any(c.get('class') == 'GEOMETRIC' for c in datum_constraints), 'expected geometric constraints')
        verify_driving_dimensions_consistency(sk_datum_exec['executed'], sk_datum)
        c1_diam_cid = find_driving_dim(datum_constraints, 'DiameterDim', c1_id + ':', 10.0)['journal_id']
        c1_xoff_cid = find_driving_dim(datum_constraints, 'HorizontalDim', c1_id + ':ArcCenter', 14.0)['journal_id']
        dl1_h_cid = find_driving_dim(datum_constraints, 'HorizontalDim', dl1_id + ':EndPoint', 10.0)['journal_id']
        dl1_v_cid = find_driving_dim(datum_constraints, 'VerticalDim', dl1_id + ':EndPoint', 8.0)['journal_id']
        summary['steps'].append({'item': 'T15.datum_frame+T11', 'sketch_id': datum_sketch_id, 'status': 'PASS'})

        # =========================================================================
        # STEP 2: T15 Sketch on Inclined Solid Face (composite stadium + inner hole)
        # =========================================================================
        inc_x = [0.0, 1.0, 0.0]
        inc_y = norm3(cross3(inc_normal, inc_x))
        sk_inc_exec = apply_plan(client, creds, 'nx_prepare_sketch', {
            'revision_id': rev,
            'support_body_id': base_body_id,
            'support_face_id': inc_face_id,
            'support_face_tag': inc_face_tag,
            'origin_mm': inc_centroid,
            'x_axis': inc_x,
            'constraint_mode': 'legacy_driving',
            'geometries': [
                {'id': 'sl_r', 'type': 'line', 'start_mm': [3.0, -2.0], 'end_mm': [3.0, 2.0]},
                {'id': 'sa_t', 'type': 'arc', 'center_mm': [0.0, 2.0], 'radius_mm': 3.0, 'start_angle_deg': 0.0, 'sweep_deg': 180.0},
                {'id': 'sl_l', 'type': 'line', 'start_mm': [-3.0, 2.0], 'end_mm': [-3.0, -2.0]},
                {'id': 'sa_b', 'type': 'arc', 'center_mm': [0.0, -2.0], 'radius_mm': 3.0, 'start_angle_deg': 180.0, 'sweep_deg': 180.0},
                {'id': 'sc_in', 'type': 'circle', 'center_mm': [0.0, 0.0], 'diameter_mm': 2.4},
            ],
        })
        rev = sk_inc_exec['revision_id']
        inc_sketch_id = sk_inc_exec['executed']['sketch_id']
        inc_prof = sk_inc_exec['executed'].get('profile_analysis') or {}
        require(
            inc_prof.get('status') == 'VALID_CLOSED_PROFILES'
            and inc_prof.get('outer_loop_count') == 1
            and inc_prof.get('inner_loop_count') == 1
            and inc_prof.get('closed_loop_count') == 2,
            'inclined composite stadium+hole profile analysis mismatch: ' + json.dumps(inc_prof),
        )
        summary['operations']['t15_inclined_face_sketch'] = sk_inc_exec['execute_op']

        _, sk_inc = inspect_sketch(client, creds, inc_sketch_id)
        verify_driving_dimensions_consistency(sk_inc_exec['executed'], sk_inc)
        sup_inc = sk_inc.get('support_association') or {}
        require(
            sup_inc.get('support_kind') == 'FACE'
            and sup_inc.get('support_body_id') == base_body_id
            and sup_inc.get('support_face_id') == inc_face_id
            and sup_inc.get('support_face_tag') == inc_face_tag
            and sup_inc.get('plane_method') == 'Coincident'
            and sup_inc.get('native') is True
            and vector(sk_inc.get('origin'), inc_centroid, 1e-3)
            and vector(sk_inc.get('normal'), inc_normal, 1e-6)
            and vector(sk_inc.get('x_axis'), inc_x, 1e-6),
            'T11 inclined face sketch support/frame mismatch',
        )
        inc_geoms = sk_inc.get('geometry') or []
        require(len(inc_geoms) == 5, 'expected 5 curves in inclined stadium+hole sketch')
        sl_r_obj = match_line_by_endpoints(
            inc_geoms,
            local_to_world(inc_centroid, inc_x, inc_y, 3.0, -2.0),
            local_to_world(inc_centroid, inc_x, inc_y, 3.0, 2.0),
        )
        sl_l_obj = match_line_by_endpoints(
            inc_geoms,
            local_to_world(inc_centroid, inc_x, inc_y, -3.0, 2.0),
            local_to_world(inc_centroid, inc_x, inc_y, -3.0, -2.0),
        )
        sl_r_id = sl_r_obj['journal_id']
        sl_l_id = sl_l_obj['journal_id']

        # Extrude the composite outer+inner loop section on the inclined face!
        ext_inc = apply_plan(client, creds, 'nx_prepare_extrude', {
            'revision_id': rev,
            'sketch_id': inc_sketch_id,
            'mode': 'create',
            'direction': 'positive',
            'extent': 'finite',
            'depth_mm': 5.0,
        })
        rev = ext_inc['revision_id']
        inc_boss_body_id = ext_inc['executed']['body_id']
        expected_stadium_vol = (6.0 * 4.0 + math.pi * 3.0 * 3.0 - math.pi * 1.2 * 1.2) * 5.0
        require(near(ext_inc['executed'].get('volume_mm3'), expected_stadium_vol, 0.05),
                'inclined composite extrude volume mismatch')
        summary['steps'].append({'item': 'T15.inclined_face_composite+extrude', 'sketch_id': inc_sketch_id, 'body_id': inc_boss_body_id, 'status': 'PASS'})

        # =========================================================================
        # STEP 3: Remaining T14 Datum Plane Modes (offset, angle, two_lines)
        # =========================================================================
        # Re-read live line JIDs via T11 after Step 2 added new curves to the part
        _, sk_datum_s3 = inspect_sketch(client, creds, datum_sketch_id)
        datum_geoms_s3 = sk_datum_s3.get('geometry') or []
        hl1_obj = match_line_by_endpoints(
            datum_geoms_s3,
            local_to_world(fixed_origin, fixed_x, fixed_y, 0.0, 0.0),
            local_to_world(fixed_origin, fixed_x, fixed_y, 16.0, 0.0),
        )
        vl1_obj = match_line_by_endpoints(
            datum_geoms_s3,
            local_to_world(fixed_origin, fixed_x, fixed_y, 0.0, 2.0),
            local_to_world(fixed_origin, fixed_x, fixed_y, 0.0, 14.0),
        )
        dl1_obj = match_line_by_endpoints(
            datum_geoms_s3,
            local_to_world(fixed_origin, fixed_x, fixed_y, 4.0, 3.0),
            local_to_world(fixed_origin, fixed_x, fixed_y, 14.0, 11.0),
        )
        hl1_id = hl1_obj['journal_id']
        vl1_id = vl1_obj['journal_id']
        dl1_id = dl1_obj['journal_id']

        _, sk_inc_s3 = inspect_sketch(client, creds, inc_sketch_id)
        inc_geoms_s3 = sk_inc_s3.get('geometry') or []
        sl_r_obj = match_line_by_endpoints(
            inc_geoms_s3,
            local_to_world(inc_centroid, inc_x, inc_y, 3.0, -2.0),
            local_to_world(inc_centroid, inc_x, inc_y, 3.0, 2.0),
        )
        sl_l_obj = match_line_by_endpoints(
            inc_geoms_s3,
            local_to_world(inc_centroid, inc_x, inc_y, -3.0, 2.0),
            local_to_world(inc_centroid, inc_x, inc_y, -3.0, -2.0),
        )
        sl_r_id = sl_r_obj['journal_id']
        sl_l_id = sl_l_obj['journal_id']

        # T14.2a Offset from fixed datum plane (+15 mm)
        dp_off_datum = apply_plan(client, creds, 'nx_prepare_datum_plane', {
            'revision_id': rev,
            'support_datum_plane_id': fixed_datum_id,
            'distance_mm': 15.0,
        })
        rev = dp_off_datum['revision_id']
        off_datum_id = dp_off_datum['executed']['datum_plane_id']
        dp_off_d_rec = dp_off_datum['executed']['datum_plane']
        require(
            dp_off_d_rec.get('mode') == 'offset'
            and dp_off_d_rec.get('support_kind') == 'DATUM_PLANE'
            and dp_off_d_rec.get('support_datum_plane_id') == fixed_datum_id
            and near(dp_off_d_rec.get('distance_mm'), 15.0, 1e-3)
            and near(dp_off_d_rec.get('native_expression_distance_mm'), 15.0, 1e-3)
            and vector(dp_off_d_rec.get('normal'), fixed_normal, 1e-6)
            and dp_off_d_rec.get('parent_reference_matches') is True,
            'T14 offset-from-datum readback mismatch',
        )

        # T14.2b Offset from inclined solid face (-8.5 mm, with support_face_tag)
        dp_off_face = apply_plan(client, creds, 'nx_prepare_datum_plane', {
            'revision_id': rev,
            'support_face_id': inc_face_id,
            'support_face_tag': inc_face_tag,
            'distance_mm': -8.5,
        })
        rev = dp_off_face['revision_id']
        off_face_id = dp_off_face['executed']['datum_plane_id']
        dp_off_f_rec = dp_off_face['executed']['datum_plane']
        require(
            dp_off_f_rec.get('mode') == 'offset'
            and dp_off_f_rec.get('support_kind') == 'FACE'
            and dp_off_f_rec.get('support_face_id') == inc_face_id
            and dp_off_f_rec.get('support_face_tag') == inc_face_tag
            and dp_off_f_rec.get('support_body_id') == base_body_id
            and near(dp_off_f_rec.get('distance_mm'), -8.5, 1e-3)
            and vector(dp_off_f_rec.get('normal'), inc_normal, 1e-6)
            and dp_off_f_rec.get('parent_reference_matches') is True,
            'T14 offset-from-inclined-face readback mismatch',
        )
        summary['steps'].append({'item': 'T14.offset(datum+inclined_face)', 'feature_ids': [off_datum_id, off_face_id], 'status': 'PASS'})

        # T14.3a Angle from fixed datum plane + diagonal line dl1 (+35 deg)
        dl1_axis_initial = [
            dl1_obj['end'][i] - dl1_obj['start'][i]
            for i in range(3)
        ]
        exp_angle_a_normal = rodrigues(fixed_normal, dl1_axis_initial, 35.0)
        dp_ang_datum = apply_plan(client, creds, 'nx_prepare_datum_plane', {
            'revision_id': rev,
            'support_datum_plane_id': fixed_datum_id,
            'axis_line_id': dl1_id,
            'angle_deg': 35.0,
        })
        rev = dp_ang_datum['revision_id']
        ang_datum_id = dp_ang_datum['executed']['datum_plane_id']
        dp_ang_d_rec = dp_ang_datum['executed']['datum_plane']
        require(
            dp_ang_d_rec.get('mode') == 'angle'
            and dp_ang_d_rec.get('support_kind') == 'DATUM_PLANE'
            and dp_ang_d_rec.get('support_datum_plane_id') == fixed_datum_id
            and dp_ang_d_rec.get('axis_line_id') == dl1_id
            and near(dp_ang_d_rec.get('angle_deg'), 35.0, 1e-3)
            and vector(dp_ang_d_rec.get('normal'), exp_angle_a_normal, 1e-5)
            and dp_ang_d_rec.get('normal_matches_angle') is True
            and dp_ang_d_rec.get('axis_in_result_plane') is True,
            'T14 angle-from-datum readback mismatch',
        )

        # T14.3b Angle from inclined solid face + sl_r (-25 deg)
        sl_r_axis = [sl_r_obj['end'][i] - sl_r_obj['start'][i] for i in range(3)]
        exp_angle_b_normal = rodrigues(inc_normal, sl_r_axis, -25.0)
        dp_ang_face = apply_plan(client, creds, 'nx_prepare_datum_plane', {
            'revision_id': rev,
            'support_face_id': inc_face_id,
            'support_face_tag': inc_face_tag,
            'axis_line_id': sl_r_id,
            'angle_deg': -25.0,
        })
        rev = dp_ang_face['revision_id']
        ang_face_id = dp_ang_face['executed']['datum_plane_id']
        dp_ang_f_rec = dp_ang_face['executed']['datum_plane']
        require(
            dp_ang_f_rec.get('mode') == 'angle'
            and dp_ang_f_rec.get('support_kind') == 'FACE'
            and dp_ang_f_rec.get('support_face_id') == inc_face_id
            and dp_ang_f_rec.get('support_face_tag') == inc_face_tag
            and dp_ang_f_rec.get('axis_line_id') == sl_r_id
            and near(dp_ang_f_rec.get('angle_deg'), -25.0, 1e-3)
            and vector(dp_ang_f_rec.get('normal'), exp_angle_b_normal, 1e-5)
            and dp_ang_f_rec.get('normal_matches_angle') is True
            and dp_ang_f_rec.get('axis_in_result_plane') is True,
            'T14 angle-from-inclined-face readback mismatch',
        )
        summary['steps'].append({'item': 'T14.angle(datum+inclined_face)', 'feature_ids': [ang_datum_id, ang_face_id], 'status': 'PASS'})

        # T14.4a Two-lines from intersecting infinite lines (hl1 & vl1)
        dp_2l_int = apply_plan(client, creds, 'nx_prepare_datum_plane', {
            'revision_id': rev,
            'line1_id': hl1_id,
            'line2_id': vl1_id,
        })
        rev = dp_2l_int['revision_id']
        twoline_int_id = dp_2l_int['executed']['datum_plane_id']
        dp_2l_i_rec = dp_2l_int['executed']['datum_plane']
        require(
            dp_2l_i_rec.get('mode') == 'two_lines'
            and dp_2l_i_rec.get('native_method') == 'TwoLines'
            and dp_2l_i_rec.get('native_alternate') == 'Three'
            and dp_2l_i_rec.get('all_line_endpoints_on_native_plane') is True
            and dp_2l_i_rec.get('normal_matches_plane_unoriented') is True
            and near(abs(dot3(dp_2l_i_rec.get('normal'), fixed_normal)), 1.0, 1e-5),
            'T14 two_lines intersecting readback mismatch',
        )

        # T14.4b Two-lines from distinct coplanar parallel lines (sl_r & sl_l)
        dp_2l_par = apply_plan(client, creds, 'nx_prepare_datum_plane', {
            'revision_id': rev,
            'line1_id': sl_r_id,
            'line2_id': sl_l_id,
        })
        rev = dp_2l_par['revision_id']
        twoline_par_id = dp_2l_par['executed']['datum_plane_id']
        dp_2l_p_rec = dp_2l_par['executed']['datum_plane']
        require(
            dp_2l_p_rec.get('mode') == 'two_lines'
            and dp_2l_p_rec.get('all_line_endpoints_on_native_plane') is True
            and dp_2l_p_rec.get('normal_matches_plane_unoriented') is True
            and near(abs(dot3(dp_2l_p_rec.get('normal'), inc_normal)), 1.0, 1e-5),
            'T14 two_lines parallel coplanar readback mismatch',
        )

        # T14.4c Skew lines must be rejected cleanly
        skew_op, skew_sub = client.dispatch('nx_prepare_datum_plane', {
            **creds, 'revision_id': rev, 'line1_id': hl1_id, 'line2_id': sl_r_id,
        })
        skew_done = client.poll(skew_op, skew_sub, terminal=('FAILED',))
        require(skew_done.get('state') == 'FAILED' and skew_done.get('writes_halted') is False,
                'skew two_lines did not fail cleanly')
        summary['steps'].append({'item': 'T14.two_lines(intersecting+parallel+skew_reject)', 'feature_ids': [twoline_int_id, twoline_par_id], 'status': 'PASS'})

        # =========================================================================
        # STEP 4: Remaining T15 Modes & Primitives (free_frame geometry_only, XY rectangle, selector_face)
        # =========================================================================
        free_origin = [-35.0, 20.0, 15.0]
        free_normal = [0.0, -0.8, 0.6]
        free_x = [1.0, 0.0, 0.0]
        sk_free_exec = apply_plan(client, creds, 'nx_prepare_sketch', {
            'revision_id': rev,
            'origin_mm': free_origin,
            'normal': free_normal,
            'x_axis': free_x,
            'constraint_mode': 'geometry_only',
            'geometries': [
                {'id': 'e1', 'type': 'ellipse', 'center_mm': [-20.0, 0.0], 'major_radius_mm': 8.0, 'minor_radius_mm': 5.0, 'rotation_deg': 30.0},
                {'id': 'ea1', 'type': 'elliptical_arc', 'center_mm': [10.0, 14.0], 'major_radius_mm': 7.0, 'minor_radius_mm': 4.0, 'rotation_deg': 15.0, 'start_angle_deg': 20.0, 'sweep_deg': 135.0},
                {'id': 'a_cw', 'type': 'arc', 'center_mm': [10.0, -14.0], 'radius_mm': 5.0, 'start_angle_deg': 150.0, 'sweep_deg': -110.0},
                {'id': 'sp1', 'type': 'spline', 'degree': 3, 'endpoint_condition': 'unconstrained',
                 'interpolation_points_mm': [[24.0, -6.0], [28.0, -2.0], [33.0, 1.0], [38.0, -1.0], [42.0, 4.0]]},
            ],
        })
        rev = sk_free_exec['revision_id']
        free_sketch_id = sk_free_exec['executed']['sketch_id']
        require(sk_free_exec['executed'].get('driving_dimensions') == [],
                'geometry_only sketch must return empty driving_dimensions')

        _, sk_free = inspect_sketch(client, creds, free_sketch_id)
        sup_free = sk_free.get('support_association') or {}
        free_geoms = sk_free.get('geometry') or []
        kinds_free = sorted(g.get('kind') for g in free_geoms)
        require(
            sup_free.get('support_kind') == 'WORLD_FRAME'
            and sup_free.get('native') is True
            and sk_free.get('constraints') == []
            and sk_free.get('status') == 'UnderConstrained'
            and kinds_free == ['ARC', 'ELLIPSE', 'ELLIPTICAL_ARC', 'SPLINE'],
            'T11 free_frame geometry_only readback mismatch: ' + str(kinds_free),
        )
        sp_rec = [g for g in free_geoms if g.get('kind') == 'SPLINE'][0]
        el_rec = [g for g in free_geoms if g.get('kind') == 'ELLIPSE'][0]
        ea_rec = [g for g in free_geoms if g.get('kind') == 'ELLIPTICAL_ARC'][0]
        require(
            sp_rec.get('interpolation_readback_status') == 'SUPPORTED'
            and sp_rec.get('degree') == 3
            and sp_rec.get('interpolation_point_count') == 5
            and sp_rec.get('interpolation_points_on_curve') is True
            and (sp_rec.get('nurbs_definition') or {}).get('degree') == 3
            and near(el_rec.get('major_radius_mm'), 8.0, 1e-3)
            and near(el_rec.get('minor_radius_mm'), 5.0, 1e-3)
            and near(ea_rec.get('major_radius_mm'), 7.0, 1e-3)
            and near(ea_rec.get('minor_radius_mm'), 4.0, 1e-3),
            'T11 spline/ellipse/elliptical_arc detailed readback mismatch',
        )
        summary['steps'].append({'item': 'T15.free_frame_geometry_only+T11(ellipse,elliptical_arc,arc_cw,spline)', 'sketch_id': free_sketch_id, 'status': 'PASS'})

        # T15.4 Principal XY plane legacy_driving rectangle + Extrude
        rect_origin = [70.0, -15.0, 5.0]
        sk_rect_exec = apply_plan(client, creds, 'nx_prepare_sketch', {
            'revision_id': rev,
            'plane': 'XY',
            'origin_mm': rect_origin,
            'constraint_mode': 'legacy_driving',
            'geometries': [
                {'id': 'r1', 'type': 'rectangle', 'corner_mm': [2.0, 3.0], 'width_mm': 12.0, 'height_mm': 9.0},
            ],
        })
        rev = sk_rect_exec['revision_id']
        rect_sketch_id = sk_rect_exec['executed']['sketch_id']
        _, sk_rect = inspect_sketch(client, creds, rect_sketch_id)
        require(sk_rect.get('status') == 'WellConstrained' and sk_rect.get('degrees_of_freedom') == '0',
                'rectangle sketch not WellConstrained')
        verify_driving_dimensions_consistency(sk_rect_exec['executed'], sk_rect)
        rect_constraints = sk_rect.get('constraints') or []
        r1_width_cid = find_driving_dim(rect_constraints, 'HorizontalDim', ':EndPoint', 12.0)['journal_id']
        r1_height_cid = find_driving_dim(rect_constraints, 'VerticalDim', ':EndPoint', 9.0)['journal_id']

        ext_rect = apply_plan(client, creds, 'nx_prepare_extrude', {
            'revision_id': rev,
            'sketch_id': rect_sketch_id,
            'mode': 'create',
            'direction': 'positive',
            'extent': 'finite',
            'depth_mm': 8.0,
        })
        rev = ext_rect['revision_id']
        rect_body_id = ext_rect['executed']['body_id']
        require(near(ext_rect['executed'].get('volume_mm3'), 864.0, 0.02), 'initial rectangle extrude volume mismatch')

        # T15.5 Selector-based face sketch (negative Z side of base_body_id, dynamically offset from queried face frame)
        q_negz = client.call('nx_query_faces', {
            **creds, 'revision_id': rev, 'selector': 'negative Z side', 'body_id': base_body_id,
        })
        require(q_negz.get('selection_status') == 'unique' and len(q_negz.get('candidates') or []) == 1,
                'expected unique negative Z side planar face on base body')
        negz_cand = q_negz['candidates'][0]
        negz_frame = negz_cand['frame']
        negz_delta = [negz_cand['centroid_mm'][i] - negz_frame['origin_mm'][i] for i in range(3)]
        negz_offset = [
            round(dot3(negz_delta, negz_frame['x_axis_world']) + 1.0, 6),
            round(dot3(negz_delta, negz_frame['y_axis_world']) - 0.5, 6),
        ]
        sk_sel_exec = apply_plan(client, creds, 'nx_prepare_sketch', {
            'revision_id': rev,
            'support_face_selector': 'negative Z side',
            'support_body_id': base_body_id,
            'face_origin_offset_mm': negz_offset,
            'constraint_mode': 'legacy_driving',
            'geometries': [
                {'id': 'sc1', 'type': 'circle', 'center_mm': [0.0, 0.0], 'diameter_mm': 6.0},
            ],
        })
        rev = sk_sel_exec['revision_id']
        sel_sketch_id = sk_sel_exec['executed']['sketch_id']
        _, sk_sel = inspect_sketch(client, creds, sel_sketch_id)
        verify_driving_dimensions_consistency(sk_sel_exec['executed'], sk_sel)
        sup_sel = sk_sel.get('support_association') or {}
        require(
            sup_sel.get('support_kind') == 'FACE_SELECTOR'
            and sup_sel.get('native') is True
            and sup_sel.get('selector_unique') is True
            and sup_sel.get('current_face_matches') is True
            and sup_sel.get('in_face_domain') is True,
            'T11 selector_face support_association mismatch',
        )

        # Downstream face-attached sketch on extruded rect_body_id (positive Z side)
        # so subsequent T42 edits to rect_sketch_id shift the face centroid hint in support_face_id!
        q_posz_ext = client.call('nx_query_faces', {
            **creds, 'revision_id': rev, 'selector': 'positive Z side', 'body_id': rect_body_id,
        })
        require(q_posz_ext.get('selection_status') == 'unique' and len(q_posz_ext.get('candidates') or []) == 1,
                'expected unique positive Z side planar face on extruded rectangle body')
        posz_cand = q_posz_ext['candidates'][0]
        posz_frame = posz_cand['frame']
        target_ext_top_origin = [75.0, -7.5, posz_cand['centroid_mm'][2]]
        posz_delta = [target_ext_top_origin[i] - posz_frame['origin_mm'][i] for i in range(3)]
        posz_offset = [
            round(dot3(posz_delta, posz_frame['x_axis_world']), 6),
            round(dot3(posz_delta, posz_frame['y_axis_world']), 6),
        ]
        sk_ext_top_exec = apply_plan(client, creds, 'nx_prepare_sketch', {
            'revision_id': rev,
            'support_face_selector': 'positive Z side',
            'support_body_id': rect_body_id,
            'face_origin_offset_mm': posz_offset,
            'constraint_mode': 'legacy_driving',
            'geometries': [
                {'id': 'ec1', 'type': 'circle', 'center_mm': [0.0, 0.0], 'diameter_mm': 3.0},
            ],
        })
        rev = sk_ext_top_exec['revision_id']
        ext_top_sketch_id = sk_ext_top_exec['executed']['sketch_id']
        _, sk_ext_top_0 = inspect_sketch(client, creds, ext_top_sketch_id)
        verify_driving_dimensions_consistency(sk_ext_top_exec['executed'], sk_ext_top_0)
        sup_ext_top_0 = sk_ext_top_0.get('support_association') or {}
        top_face_id_0 = sup_ext_top_0.get('support_face_id')
        top_face_tag_0 = sup_ext_top_0.get('support_face_tag')
        require(
            sup_ext_top_0.get('support_kind') == 'FACE_SELECTOR'
            and sup_ext_top_0.get('support_body_id') == rect_body_id
            and sup_ext_top_0.get('native') is True
            and sup_ext_top_0.get('selector_unique') is True
            and sup_ext_top_0.get('current_face_matches') is True
            and sup_ext_top_0.get('in_face_domain') is True
            and isinstance(top_face_id_0, str) and top_face_id_0
            and isinstance(top_face_tag_0, str) and top_face_tag_0,
            'initial downstream selector sketch on extruded body invalid',
        )
        summary['steps'].append({'item': 'T15.principal_XY+selector_face', 'sketch_ids': [rect_sketch_id, sel_sketch_id, ext_top_sketch_id], 'status': 'PASS'})

        # =========================================================================
        # STEP 5: T42 nx_prepare_operation Edits & Downstream Recalculation
        # =========================================================================
        # Re-read live curve & driving constraint JIDs via T11 after Step 4 sketches
        _, sk_datum_s5 = inspect_sketch(client, creds, datum_sketch_id)
        datum_geoms_s5 = sk_datum_s5.get('geometry') or []
        dl1_s5 = match_line_by_endpoints(
            datum_geoms_s5,
            local_to_world(fixed_origin, fixed_x, fixed_y, 4.0, 3.0),
            local_to_world(fixed_origin, fixed_x, fixed_y, 14.0, 11.0),
        )
        c1_s5 = [g for g in datum_geoms_s5 if g.get('kind') == 'ARC'][0]
        dl1_id = dl1_s5['journal_id']
        c1_id = c1_s5['journal_id']
        datum_constraints_s5 = sk_datum_s5.get('constraints') or []
        c1_diam_cid = find_driving_dim(datum_constraints_s5, 'DiameterDim', c1_id + ':', 10.0)['journal_id']
        c1_xoff_cid = find_driving_dim(datum_constraints_s5, 'HorizontalDim', c1_id + ':ArcCenter', 14.0)['journal_id']
        dl1_h_cid = find_driving_dim(datum_constraints_s5, 'HorizontalDim', dl1_id + ':EndPoint', 10.0)['journal_id']
        dl1_v_cid = find_driving_dim(datum_constraints_s5, 'VerticalDim', dl1_id + ':EndPoint', 8.0)['journal_id']

        _, sk_rect_s5 = inspect_sketch(client, creds, rect_sketch_id)
        rect_constraints_s5 = sk_rect_s5.get('constraints') or []
        r1_width_cid = find_driving_dim(rect_constraints_s5, 'HorizontalDim', ':EndPoint', 12.0)['journal_id']
        r1_height_cid = find_driving_dim(rect_constraints_s5, 'VerticalDim', ':EndPoint', 9.0)['journal_id']

        # 5.1 Circle diameter: 10 -> 14 mm
        ed_diam = apply_plan(client, creds, 'nx_prepare_operation', {
            'revision_id': rev,
            'sketch_id': datum_sketch_id,
            'constraint_id': c1_diam_cid,
            'value': '14',
            'unit': 'mm',
        })
        rev = ed_diam['revision_id']
        ed_after = ed_diam['executed'].get('after') or {}
        require(ed_after.get('expression_rhs') == '14' and ed_after.get('unit') == 'mm',
                'T42 diameter expression readback mismatch')

        # 5.2 Circle center X offset: 14 -> 18.5 mm
        ed_xoff = apply_plan(client, creds, 'nx_prepare_operation', {
            'revision_id': rev,
            'sketch_id': datum_sketch_id,
            'constraint_id': c1_xoff_cid,
            'value': '18.5',
            'unit': 'mm',
        })
        rev = ed_xoff['revision_id']

        # 5.3 Diagonal line horizontal projection: 10 -> 15 mm (drives angle_datum_id!)
        ed_lh = apply_plan(client, creds, 'nx_prepare_operation', {
            'revision_id': rev,
            'sketch_id': datum_sketch_id,
            'constraint_id': dl1_h_cid,
            'value': '15',
            'unit': 'mm',
        })
        rev = ed_lh['revision_id']

        # 5.4 Diagonal line vertical projection: 8 -> 17 mm (non-collinear slope 17/15 != 8/10 rotates angle_datum_id!)
        ed_lv = apply_plan(client, creds, 'nx_prepare_operation', {
            'revision_id': rev,
            'sketch_id': datum_sketch_id,
            'constraint_id': dl1_v_cid,
            'value': '17',
            'unit': 'mm',
        })
        rev = ed_lv['revision_id']

        # Verify T42 sketch geometry + associative angle DatumPlane normal recalculation!
        _, sk_datum_edited = inspect_sketch(client, creds, datum_sketch_id)
        ed_geoms = sk_datum_edited['geometry']
        c1_after = [g for g in ed_geoms if g['journal_id'] == c1_id][0]
        dl1_after = [g for g in ed_geoms if g['journal_id'] == dl1_id][0]
        require(
            near(c1_after.get('radius_mm'), 7.0, 1e-3)
            and vector(c1_after.get('center'), local_to_world(fixed_origin, fixed_x, fixed_y, -18.5, 8.0), 1e-3)
            and vector(dl1_after.get('start'), local_to_world(fixed_origin, fixed_x, fixed_y, 4.0, 3.0), 1e-3)
            and vector(dl1_after.get('end'), local_to_world(fixed_origin, fixed_x, fixed_y, 19.0, 20.0), 1e-3),
            'T42 edited sketch geometry mismatch',
        )
        model_after_t42 = inventory(client, creds)
        ang_d_after = find_feature(model_after_t42, ang_datum_id)['datum_plane']
        dl1_axis_edited = [dl1_after['end'][i] - dl1_after['start'][i] for i in range(3)]
        exp_angle_a_edited_normal = rodrigues(fixed_normal, dl1_axis_edited, 35.0)
        require(
            not vector(exp_angle_a_edited_normal, exp_angle_a_normal, 1e-3)
            and vector(ang_d_after.get('normal'), exp_angle_a_edited_normal, 1e-5)
            and ang_d_after.get('normal_matches_angle') is True
            and ang_d_after.get('axis_in_result_plane') is True,
            'downstream angle DatumPlane did not recalculate to expected rotated normal',
        )

        # 5.5 Extruded rectangle width: 12 -> 20 mm (3D solid recalculation: 864 -> 1440 mm3 + downstream face centroid shift!)
        ed_rw = apply_plan(client, creds, 'nx_prepare_operation', {
            'revision_id': rev,
            'sketch_id': rect_sketch_id,
            'constraint_id': r1_width_cid,
            'value': '20',
            'unit': 'mm',
        })
        rev = ed_rw['revision_id']
        model_pre_save = inventory(client, creds)
        rect_body_pre = [b for b in model_pre_save['bodies'] if b['journal_id'] == rect_body_id][0]
        require(
            near(rect_body_pre.get('volume_mm3'), 1440.0, 0.05)
            and vector(rect_body_pre.get('bbox_mm'), [72.0, -12.0, 5.0, 92.0, -3.0, 13.0], 1e-2),
            'downstream extruded solid did not recalculate after T42 width edit',
        )
        _, sk_ext_top_1 = inspect_sketch(client, creds, ext_top_sketch_id)
        sup_ext_top_1 = sk_ext_top_1.get('support_association') or {}
        top_face_id_1 = sup_ext_top_1.get('support_face_id')
        require(
            top_face_id_1 != top_face_id_0
            and sup_ext_top_1.get('support_face_tag') == top_face_tag_0
            and sup_ext_top_1.get('support_body_id') == rect_body_id
            and sup_ext_top_1.get('native') is True
            and sup_ext_top_1.get('selector_unique') is True
            and sup_ext_top_1.get('current_face_matches') is True
            and sup_ext_top_1.get('in_face_domain') is True,
            'downstream face-supported sketch failed associative check after upstream extrude width edit',
        )
        summary['steps'].append({'item': 'T42.four_signatures+downstream_recalc', 'status': 'PASS'})

        # =========================================================================
        # STEP 6: T45 Save Copy & Reopen + Re-inspect + Post-Reopen Edit & T44 Mismatch
        # =========================================================================
        old_creds_1 = dict(creds)
        save1_op, saved1 = client.operation('nx_save_copy', {
            **creds, 'target_path': str(a.reopen_part), 'reopen': True,
        })
        client.uncertain = True
        require(
            saved1.get('saved') is True
            and saved1.get('reopened') is True
            and same_path(saved1.get('saved_path'), a.reopen_part)
            and a.reopen_part.is_file()
            and isinstance(saved1.get('new_ownership_id'), str)
            and saved1['new_ownership_id'] != old_creds_1['ownership_id']
            and isinstance(saved1.get('new_binding_epoch'), int)
            and saved1['new_binding_epoch'] != old_creds_1['binding_epoch'],
            'first nx_save_copy(reopen=true) binding rotation failed',
        )
        creds = {'ownership_id': saved1['new_ownership_id'], 'binding_epoch': saved1['new_binding_epoch']}
        client.uncertain = False
        summary['operations']['t45_reopen_1'] = save1_op

        sess_reopen = client.call('nx_get_session', creds)
        require(same_path(sess_reopen.get('part_path'), a.reopen_part) and sess_reopen.get('part_units') == 'Millimeters'
                and sess_reopen.get('is_modified_after_read') is False, 'reopened session state invalid')

        model_reopen = inventory(client, creds)
        rev = model_reopen['revision_id']
        require(len(model_reopen['bodies']) == 3 and len(model_reopen['sketches']) == 6, 'reopened body/sketch count mismatch')
        datum_feats_reopen = [f for f in model_reopen['features'] if 'datum_plane' in f]
        require(len(datum_feats_reopen) == 7, 'expected all 7 datum planes preserved across reopen')

        # Re-inspect all sketches under rotated binding
        for sid, expected_kind in (
            (datum_sketch_id, 'DATUM_PLANE'),
            (inc_sketch_id, 'FACE'),
            (free_sketch_id, 'WORLD_FRAME'),
            (sel_sketch_id, 'FACE_SELECTOR'),
            (ext_top_sketch_id, 'FACE_SELECTOR'),
        ):
            _, sk_re = inspect_sketch(client, creds, sid)
            sup_re = sk_re.get('support_association') or {}
            require(sup_re.get('support_kind') == expected_kind and sup_re.get('native') is True,
                    f'reopened sketch {sid} lost native {expected_kind} support association')
        _, sk_datum_re = inspect_sketch(client, creds, datum_sketch_id)
        c1_re = [g for g in sk_datum_re['geometry'] if g.get('kind') == 'ARC'][0]
        c1_id = c1_re['journal_id']
        c1_diam_cid = find_driving_dim(sk_datum_re['constraints'], 'DiameterDim', c1_id + ':', 14.0)['journal_id']

        _, sk_rect_re = inspect_sketch(client, creds, rect_sketch_id)
        require(sk_rect_re.get('status') == 'WellConstrained', 'reopened rectangle sketch lost WellConstrained status')
        r1_height_cid = find_driving_dim(sk_rect_re['constraints'], 'VerticalDim', ':EndPoint', 9.0)['journal_id']

        # Post-reopen representative driving dimension edits:
        # (a) Edit circle diameter 14 -> 16 mm
        ed_post_c1 = apply_plan(client, creds, 'nx_prepare_operation', {
            'revision_id': rev,
            'sketch_id': datum_sketch_id,
            'constraint_id': c1_diam_cid,
            'value': '16',
            'unit': 'mm',
        })
        rev = ed_post_c1['revision_id']
        # (b) Edit extruded rectangle height 9 -> 15 mm (volume 1440 -> 2400 mm3!)
        ed_post_rh = apply_plan(client, creds, 'nx_prepare_operation', {
            'revision_id': rev,
            'sketch_id': rect_sketch_id,
            'constraint_id': r1_height_cid,
            'value': '15',
            'unit': 'mm',
        })
        rev = ed_post_rh['revision_id']

        _, sk_datum_post = inspect_sketch(client, creds, datum_sketch_id)
        c1_post = [g for g in sk_datum_post['geometry'] if g['journal_id'] == c1_id][0]
        require(near(c1_post.get('radius_mm'), 8.0, 1e-3), 'post-reopen circle diameter did not recalculate to 16 mm')

        model_post_edit = inventory(client, creds)
        rect_body_post = [b for b in model_post_edit['bodies'] if b['journal_id'] == rect_body_id][0]
        require(
            near(rect_body_post.get('volume_mm3'), 2400.0, 0.05)
            and vector(rect_body_post.get('bbox_mm'), [72.0, -12.0, 5.0, 92.0, 3.0, 13.0], 1e-2),
            'post-reopen extruded rectangle height edit did not recalculate 3D solid',
        )
        _, sk_ext_top_2 = inspect_sketch(client, creds, ext_top_sketch_id)
        sup_ext_top_2 = sk_ext_top_2.get('support_association') or {}
        require(
            sup_ext_top_2.get('support_face_id') != top_face_id_1
            and sup_ext_top_2.get('support_body_id') == rect_body_id
            and sup_ext_top_2.get('native') is True
            and sup_ext_top_2.get('selector_unique') is True
            and sup_ext_top_2.get('current_face_matches') is True
            and sup_ext_top_2.get('in_face_domain') is True,
            'post-reopen downstream face-supported sketch failed associative check after height edit',
        )

        # T44 Mismatch verification: verify earlier ed_post_c1 execute_op after subsequent r1_height edit
        mismatch_op, mismatch_sub = client.dispatch('nx_verify_part', {
            **creds, 'execute_operation_id': ed_post_c1['execute_op'],
        })
        mismatch_done = client.poll(mismatch_op, mismatch_sub, terminal=('FAILED',))
        require(
            mismatch_done.get('state') == 'FAILED'
            and (mismatch_done.get('result') or {}).get('verified') is False
            and mismatch_done.get('writes_halted') is False,
            'T44 prior-snapshot mismatch verification did not report clean FAILED/verified=false',
        )
        model_after_mismatch = inventory(client, creds)
        require(model_after_mismatch['revision_id'] == model_post_edit['revision_id'],
                'T44 mismatch verification altered model revision')

        # Save final edited PRT & reopen, then return UG11 cleanly!
        old_creds_2 = dict(creds)
        save2_op, saved2 = client.operation('nx_save_copy', {
            **creds, 'target_path': str(a.edited_part), 'reopen': True,
        })
        client.uncertain = True
        require(
            saved2.get('saved') is True
            and saved2.get('reopened') is True
            and same_path(saved2.get('saved_path'), a.edited_part)
            and a.edited_part.is_file()
            and isinstance(saved2.get('new_ownership_id'), str)
            and saved2['new_ownership_id'] != old_creds_2['ownership_id']
            and isinstance(saved2.get('new_binding_epoch'), int)
            and saved2['new_binding_epoch'] != old_creds_2['binding_epoch'],
            'final nx_save_copy(reopen=true) failed',
        )
        creds = {'ownership_id': saved2['new_ownership_id'], 'binding_epoch': saved2['new_binding_epoch']}
        client.uncertain = False
        summary['operations']['t45_reopen_2'] = save2_op
        summary['steps'].append({'item': 'T45.reopen+post_reopen_edit+T44_mismatch', 'status': 'PASS'})

        client.uncertain = True
        ret_final = client.call('nx_return', creds)
        require(ret_final.get('ownership_state') == 'HUMAN_OWNED' and ret_final.get('safe_for_human') is True,
                'final nx_return unsafe')
        creds = None
        client.uncertain = False
        status_final = client.call('nx_bridge_status', {})
        require(
            status_final.get('ownership_state') == 'HUMAN_OWNED'
            and status_final.get('writes_halted') is False
            and status_final.get('active_operations') == 0,
            'post-return bridge status not HUMAN_OWNED/clean',
        )
        returned = True
        passed = True
        summary['return_status'] = {
            'ownership_state': ret_final['ownership_state'],
            'safe_for_human': ret_final['safe_for_human'],
            'writes_halted': status_final['writes_halted'],
            'active_operations': status_final['active_operations'],
        }
        (a.evidence_dir / 'summary.json').write_text(json.dumps(summary, indent=2, ensure_ascii=False), encoding='utf-8')
    except BaseException as exc:
        ledger.write('failure', kind=type(exc).__name__, detail=str(exc), active_operation_id=client.active_op if client else None)
        if client and client.active_op:
            try:
                recovered = client.call('nx_get_operation', {'operation_id': client.active_op}, allow_error=True, timeout=10)
                ledger.write('interruption_recovery', original_operation_id=client.active_op, response=recovered)
            except BaseException as rec_exc:
                ledger.write('recovery_unavailable', original_operation_id=client.active_op, error=str(rec_exc))
    finally:
        if client and creds and not client.uncertain and not client.halted and not client.active_op:
            try:
                st = client.call('nx_bridge_status', {})
                if (
                    st.get('writes_halted') is False
                    and st.get('active_operations') == 0
                    and st.get('session_epoch') == a.session_epoch
                    and st.get('ownership_id') == creds['ownership_id']
                    and st.get('binding_epoch') == creds['binding_epoch']
                ):
                    res = client.call('nx_return', creds)
                    returned = res.get('ownership_state') == 'HUMAN_OWNED' and res.get('safe_for_human') is True
            except BaseException as exc:
                ledger.write('return_failure', detail=str(exc))
        ledger.write(
            'conclusion',
            passed=passed and returned,
            safe_return=returned,
            halted=client.halted if client else None,
            uncertain=client.uncertain if client else None,
            original_operation_id=client.active_op if client else None,
        )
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
