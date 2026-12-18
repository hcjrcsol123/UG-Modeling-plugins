"""Offline checks for the generic restricted rectangle-block executor."""
import itertools
import json
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'src'))
from nx_sketch_mcp.reference_rebuild.nx2506.nx2506_executor import Executor, ExecutionStopped


class FakeTransport:
    def __init__(self, fail=False):
        self.calls = []
        self.plan_kinds = {}
        self.execute_plans = {}
        self.fail = fail
        self.revision = 'r0'

    def call(self, name, args):
        self.calls.append((name, dict(args)))
        if self.fail:
            return {'ok': False, 'writes_halted': True}
        if name == 'nx_inspect_sketch':
            points = [([10, 5, 0], [40, 5, 0]), ([40, 5, 0], [40, 25, 0]),
                      ([40, 25, 0], [10, 25, 0]), ([10, 25, 0], [10, 5, 0])]
            lines = [{'kind': 'LINE', 'journal_id': 'L' + str(i), 'start': a, 'end': b}
                     for i, (a, b) in enumerate(points)]
            specs = [('x', 'HorizontalDim', ['L0:StartPoint', 'origin:None']),
                     ('y', 'VerticalDim', ['L0:StartPoint', 'origin:None']),
                     ('width', 'HorizontalDim', ['L0:StartPoint', 'L0:EndPoint']),
                     ('height', 'VerticalDim', ['L3:StartPoint', 'L3:EndPoint'])]
            constraints = [{'class': 'DIMENSIONAL', 'is_driving': True, 'constraint_type': kind,
                            'geometry_refs': refs, 'journal_id': role}
                           for role, kind, refs in specs]
            return {'ok': True, 'ownership_state': 'AI_OWNED', 'ownership_id': 'owner',
                    'binding_epoch': 1, 'revision_id': self.revision,
                    'sketch': {'journal_id': 'sketch', 'geometry': lines, 'constraints': constraints}}
        op = args['operation_id']
        if name.startswith('nx_prepare_'):
            plan_id = 'plan-' + op
            self.plan_kinds[plan_id] = name
            payload = {'plan': {'plan_id': plan_id}}
        elif name == 'nx_execute_plan':
            plan_id = args['plan_id']
            self.execute_plans[op] = plan_id
            payload = {'mutation_state': 'APPLIED', 'plan_id': plan_id}
            kind = self.plan_kinds[plan_id]
            payload.update({'nx_prepare_datum_plane': {'datum_plane_id': 'datum'},
                            'nx_prepare_sketch': {'sketch_id': 'sketch'},
                            'nx_prepare_extrude': {'feature_id': 'feature', 'body_ids': ['body']}}.get(kind, {}))
        elif name == 'nx_verify_part':
            execute_id = args['execute_operation_id']
            self.revision = 'r' + op
            payload = {'verified': True, 'execute_operation_id': execute_id,
                       'plan_id': self.execute_plans[execute_id], 'revision_id': self.revision}
        else:
            raise AssertionError(name)
        return {'ok': True, 'writes_halted': False, 'operation_id': op, 'state': 'SUCCEEDED', 'result': payload}


class GenericBlockTests(unittest.TestCase):
    def executor(self, transport):
        serial = itertools.count(1)
        return Executor(transport, 'owner', 1, 'r0', id_factory=lambda: str(next(serial)))

    def test_create_bind_and_edit(self):
        plan = json.loads((ROOT / 'tests/parameter_binding/block-plan.json').read_text(encoding='utf8'))
        transport = FakeTransport()
        executor = self.executor(transport)
        block = executor.create_block(plan)
        self.assertEqual(block['constraint_ids'], {k: k for k in ('x', 'y', 'width', 'height')})
        self.assertEqual(block['body_id'], 'body')
        self.assertEqual(executor.bind_or_edit(block['constraint_ids'], 'bind')['action'], 'bind')
        self.assertEqual(executor.bind_or_edit(block['constraint_ids'], 'edit_width', '36')['action'], 'edit_width')
        prepared = [args for name, args in transport.calls if name == 'nx_prepare_block_binding']
        self.assertEqual([item['action'] for item in prepared], ['bind', 'edit_width'])
        self.assertEqual(prepared[-1]['value'], '36')

    def test_uncertain_transport_stops_without_retry(self):
        plan = json.loads((ROOT / 'tests/parameter_binding/block-plan.json').read_text(encoding='utf8'))
        transport = FakeTransport(fail=True)
        executor = self.executor(transport)
        with self.assertRaises(ExecutionStopped):
            executor.create_block(plan)
        self.assertTrue(executor.stopped)
        self.assertEqual(len(transport.calls), 1)
        with self.assertRaises(ExecutionStopped):
            executor.create_block(plan)
        self.assertEqual(len(transport.calls), 1)


if __name__ == '__main__':
    unittest.main()
