"""Offline generic snapshot, composition and restricted UG11 generation checks."""
from copy import deepcopy
import json
from pathlib import Path
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / 'src'))
from nx_sketch_mcp.reference_rebuild.service import analyze_current_reference, ReferenceBindingError
from nx_sketch_mcp.reference_rebuild.ir import Plan
from nx_sketch_mcp.reference_rebuild.ug11.runtime import prepare, UnsupportedPlan
from nx_sketch_mcp.server import McpServer
from nx_sketch_mcp.config import config_from_object


def snapshot():
    def face(tag, kind, origin, direction, sense, edges):
        return {'tag': tag, 'surface_type': kind, 'edge_tags': edges,
                'native_face_data': {'origin': origin, 'direction': direction,
                    'bounding_box': [-5, -5, -5, 5, 5, 5], 'radius': 2,
                    'radius_data': 0, 'normal_sense': sense, 'uf_type': 1}}
    return {'ok': True, 'complete': True, 'inventory_complete': True,
            'read_consistency_fault': False, 'guard_errors': [], 'verification_sample_errors': [],
            'geometry_details_complete': False, 'snapshot_id': 's1', 'binding_epoch': 1,
            'revision_id': 'r1', 'ownership_state': 'AI_OWNED', 'writes_halted': False,
            'revision_matches_cached_before_and_after': True, 'session_epoch': 'session',
            'load_instance_id': 'load', 'read_effects': {'unchanged': True,
                'is_modified_before': False, 'is_modified_after': False},
            'snapshot_consistency': {'two_native_samples_equal': True},
            'inventory': {'errors': [], 'selection_resolved': True, 'units': 'Millimeters',
                'load_state': 'FullyLoaded', 'part_path': 'synthetic.prt', 'selected_body': {
                    'journal_id': 'body', 'faces': [
                        face('c', 'Cylindrical', [0, 0, 0], [0, 0, 1], -1, ['e1', 'e2']),
                        face('p1', 'Planar', [0, 0, 0], [0, 0, 1], 1, ['e1']),
                        face('p2', 'Planar', [0, 0, 4], [0, 0, -1], 1, ['e2'])],
                    'edges': [{'tag': 'e1', 'edge_type': 'Circular', 'face_tags': ['c', 'p1']},
                              {'tag': 'e2', 'edge_type': 'Circular', 'face_tags': ['c', 'p2']}]}}}


class GenericReferenceTests(unittest.TestCase):
    def test_current_snapshot_yields_unconfirmed_slot_candidate(self):
        data = snapshot()
        request = {'snapshot_id': 's1', 'binding_epoch': 1, 'revision_id': 'r1'}
        report = analyze_current_reference(data, request=request, tolerances={'linear': .001, 'angular': .0001})
        self.assertIs(report['execution_approved'], False)
        candidate = next(c for c in report['analysis']['candidates'] if c['kind'] == 'possible_finite_cylindrical_slot')
        self.assertEqual(candidate['measured_geometry']['width'], 4.0)
        self.assertEqual(candidate['measured_geometry']['radius'], 2)
        self.assertIs(candidate['confirmed'], False)
        self.assertEqual(report['analysis']['coverage']['explained_faces'], 0)
        data['revision_id'] = 'changed'
        with self.assertRaises(ReferenceBindingError):
            analyze_current_reference(data, request=request, tolerances={'linear': .001, 'angular': .0001})

    def test_mcp_analysis_routes_fake_bridge_snapshot(self):
        class Bridge:
            def __init__(self): self.calls = []
            def call(self, name, args):
                self.calls.append((name, args))
                return snapshot()
            def close(self): pass
        server = McpServer(config_from_object({}))
        server._bridge.close()
        bridge = Bridge()
        server._bridge = bridge
        try:
            server.handle_message({'jsonrpc': '2.0', 'id': 1, 'method': 'initialize', 'params': {
                'protocolVersion': '2025-11-25', 'capabilities': {}, 'clientInfo': {'name': 'test', 'version': '1'}}})
            server.handle_message({'jsonrpc': '2.0', 'method': 'notifications/initialized', 'params': {}})
            args = {'ownership_id': 'owner', 'binding_epoch': 1, 'revision_id': 'r1',
                    'snapshot_id': 's1', 'linear': .001, 'angular': .0001}
            reply = server.handle_message({'jsonrpc': '2.0', 'id': 2, 'method': 'tools/call',
                                           'params': {'name': 'nx_analyze_v3_reference', 'arguments': args}})
            payload = reply['result']['structuredContent']
            self.assertIs(reply['result']['isError'], False)
            self.assertTrue(any(c['kind'] == 'possible_finite_cylindrical_slot'
                                for c in payload['analysis']['candidates']))
            self.assertEqual(bridge.calls[0][0], 'model.inspect_reference')
            self.assertNotIn('linear', bridge.calls[0][1])
        finally:
            server.close()

    def test_composition_validation_accepts_and_rejects(self):
        args = {'operation_id': 'op', 'ownership_id': 'owner', 'binding_epoch': 1,
                'revision_id': 'rev', 'steps': [{'id': 'one', 'kind': 'expression', 'name': 'w', 'value': 2}]}
        self.assertEqual(McpServer._validate_prepare_v3_composition(args)['steps'], args['steps'])
        bad = deepcopy(args); bad['steps'].append(dict(bad['steps'][0]))
        with self.assertRaises(ValueError):
            McpServer._validate_prepare_v3_composition(bad)
        bad = deepcopy(args); bad['steps'][0]['value'] = float('nan')
        with self.assertRaises(ValueError):
            McpServer._validate_prepare_v3_composition(bad)
        class Bridge:
            def __init__(self): self.calls = []
            def call(self, name, request):
                self.calls.append((name, request))
                return {'ok': True, 'state': 'QUEUED', 'operation_id': request['operation_id']}
            def close(self): pass
        server = McpServer(config_from_object({}))
        server._bridge.close()
        bridge = Bridge(); server._bridge = bridge
        try:
            server.handle_message({'jsonrpc': '2.0', 'id': 1, 'method': 'initialize', 'params': {
                'protocolVersion': '2025-11-25', 'capabilities': {}, 'clientInfo': {'name': 'test', 'version': '1'}}})
            server.handle_message({'jsonrpc': '2.0', 'method': 'notifications/initialized', 'params': {}})
            result = server.handle_message({'jsonrpc': '2.0', 'id': 2, 'method': 'tools/call',
                'params': {'name': 'nx_prepare_v3_composition', 'arguments': args}})
            self.assertIs(result['result']['isError'], False)
            self.assertEqual(bridge.calls[0][0], 'operation.prepare_v3_composition')
            self.assertEqual(bridge.calls[0][1]['steps'], args['steps'])
        finally:
            server.close()

    def test_ug11_block_generation_is_offline_and_no_overwrite(self):
        plan = Plan.from_json((ROOT / 'tests/parameter_binding/block-plan.json').read_text(encoding='utf8'))
        with tempfile.TemporaryDirectory(prefix='nx-block-generation-') as directory:
            target = Path(directory) / 'new'
            prepare(plan, target, 12, 33)
            info = json.loads((target / 'input.json').read_text(encoding='utf8'))
            self.assertEqual(info['mapped_inputs_mm']['edit_width'], 33)
            self.assertEqual(info['preparation_status'], 'generated_only')
            self.assertNotIn('@T11_', (target / 'T11Journal.cs').read_text(encoding='utf8'))
            self.assertIn('IsSupportedRuntime', (target / 'T11Journal.cs').read_text(encoding='utf8'))
            with self.assertRaises(FileExistsError):
                prepare(plan, target, 12, 33)
            with self.assertRaises(UnsupportedPlan):
                prepare(plan, Path(directory) / 'unchanged', 10, 30)
            unsupported = plan.to_dict()
            unsupported['reference']['path'] = 'manual://another-source'
            with self.assertRaises(UnsupportedPlan):
                prepare(Plan.from_dict(unsupported), Path(directory) / 'unsupported', 12, 33)
            self.assertFalse((Path(directory) / 'unsupported').exists())


if __name__ == '__main__':
    unittest.main()
