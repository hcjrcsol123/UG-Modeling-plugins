"""Verify that a prior executed sketch gets a precise mismatch after extrusion."""

import argparse
import json
from pathlib import Path
import runpy


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', type=Path)
    parser.add_argument('action', choices=('bootstrap', 'verify'))
    args = parser.parse_args()
    root = args.root.resolve(strict=True)
    evidence = root / 'evidence'
    namespace = runpy.run_path(str(Path(__file__).with_name('v5_p1_acceptance.py')))
    require, inventory = namespace['require'], namespace['inventory']
    ledger = namespace['Ledger'](evidence / ('t44-' + args.action))
    command = json.loads((evidence / 'launch-argv.json').read_text(encoding='utf8'))
    client = namespace['Client'](command, ledger)
    credentials = None
    safe, passed = False, False
    try:
        client.initialize()
        for _ in range(4):
            ready = client.call('nx_ensure_ready', {}, timeout=45)
            if ready.get('ready'):
                break
            require(ready.get('state') == 'STARTING', 'NX startup blocked')
        require(ready.get('ready'), 'NX startup unresolved')
        status = client.call('nx_bridge_status', {})
        require(status['model_adapter_scope'] == 'ug11_direct' and status['ownership_state'] == 'HUMAN_OWNED',
                'the designated UG11 session is not human-owned')
        identity = {key: status[key] for key in ('pid', 'session_epoch', 'load_instance_id')}
        identity_file = evidence / 't44-identity.json'
        if args.action == 'bootstrap':
            identity_file.write_text(json.dumps(identity), encoding='utf8')
            passed = True
            return 0
        require(identity == json.loads(identity_file.read_text(encoding='utf8')), 'UG11 session changed')
        source = root / 'input/t44/Inclined-V5-P1-T44.prt'
        target = root / 'input/t44/Inclined-V5-P1-T44-output.prt'
        fixture = json.loads((evidence / 'fixture.json').read_text(encoding='utf8'))
        require(source.is_file() and not target.exists(), 'expected this run’s independent input and new output')
        client.uncertain = True
        binding = client.call('nx_takeover', {'authorize': True, 'expected_pid': identity['pid'],
                              'expected_session_epoch': identity['session_epoch'], 'expected_part_path': str(source),
                              'artifact_scope': 'saved_independent_copy'})
        credentials = {key: binding[key] for key in ('ownership_id', 'binding_epoch')}
        require(binding['ownership_state'] == 'AI_OWNED', 'takeover did not establish ownership')
        client.uncertain = False
        initial = inventory(client, credentials)
        require(len(initial['bodies']) == 1 and not initial['sketches'], 'not the intended fresh input')
        _, prepared = client.operation('nx_prepare_sketch', {**credentials, 'revision_id': initial['revision_id'], **fixture['sketch']})
        sketch_op, sketch = client.operation('nx_execute_plan', {**credentials, 'plan_id': prepared['plan']['plan_id']})
        _, verified = client.operation('nx_verify_part', {**credentials, 'execute_operation_id': sketch_op})
        require(verified['verified'], 'fresh sketch verification failed')
        _, prepared = client.operation('nx_prepare_extrude', {**credentials, 'revision_id': verified['revision_id'],
                                      'sketch_id': sketch['sketch_id'], 'mode': 'create', 'direction': 'positive',
                                      'extent': 'finite', 'depth_mm': fixture['depth_mm']})
        extrude_op, _ = client.operation('nx_execute_plan', {**credentials, 'plan_id': prepared['plan']['plan_id']})
        _, verified = client.operation('nx_verify_part', {**credentials, 'execute_operation_id': extrude_op})
        require(verified['verified'], 'fresh extrusion verification failed')
        before = inventory(client, credentials)
        verify_op, receipt = client.dispatch('nx_verify_part', {**credentials, 'execute_operation_id': sketch_op})
        client.poll(verify_op, receipt, terminal=('FAILED',))
        mismatch = client.call('nx_get_operation', {'operation_id': verify_op})
        require(mismatch['state'] == 'FAILED' and mismatch['error']['code'] in ('UG11_VERIFICATION_FAILED', 'UG11_VERIFICATION_MISMATCH')
                and mismatch['result']['verified'] is False and mismatch['result']['execute_operation_id'] == sketch_op
                and mismatch['writes_halted'] is False, 'prior snapshot did not produce a known verification mismatch')
        after = inventory(client, credentials)
        require(all(before[key] == after[key] for key in ('revision_id', 'features', 'sketches')), 'verification unexpectedly changed the model')
        namespace['match_bodies'](after, fixture['bodies'], fixture['linear_tolerance_mm'], fixture['volume_tolerance_mm3'])
        _, saved = client.operation('nx_save_copy', {**credentials, 'target_path': str(target), 'reopen': True})
        client.uncertain = True
        require(saved['saved'] and saved['reopened'] and target.is_file(), 'save/reopen did not produce the expected copy')
        credentials = {'ownership_id': saved['new_ownership_id'], 'binding_epoch': saved['new_binding_epoch']}
        client.uncertain = False
        passed = True
    except Exception as exc:
        ledger.write('failure', detail=str(exc), operation_id=client.active_op)
        if client.active_op:
            try:
                client.call('nx_get_operation', {'operation_id': client.active_op}, allow_error=True, timeout=10)
            except Exception as recovery:
                ledger.write('recovery_unavailable', operation_id=client.active_op, detail=str(recovery))
    finally:
        if credentials and not client.uncertain and not client.halted and not client.active_op:
            try:
                returned = client.call('nx_return', credentials)
                safe = returned['ownership_state'] == 'HUMAN_OWNED' and returned['safe_for_human']
            except Exception as exc:
                ledger.write('return_failure', detail=str(exc))
        ledger.write('conclusion', passed=passed, safe_return=safe, halted=client.halted,
                     uncertain=client.uncertain, operation_id=client.active_op)
        client.proc.stdin.close()
        client.proc.wait(timeout=8)
        ledger.file.close()
    return 0 if passed and safe else 2


if __name__ == '__main__':
    raise SystemExit(main())
