from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "src"))

from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, _UG11_DIRECT_TOOLS


class Ug11P3T24SketchReferenceConversionTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p3-t24-")
        self.addCleanup(self._temp.cleanup)
        base = Path(self._temp.name)
        config = BridgeConfig(
            pipe_name="ug11-p3-t24-test",
            token_file=base / "bridge.token",
            helper_path=base / "M2JsonlHelper.exe",
            launch=LaunchConfig(
                nx_executable=base / "NXBIN" / "ugraf.exe",
                startup_directory=base / "startup",
                bridge_family="UG11",
                nxopen_version="11.0.0.33",
            ),
        )
        self.server = McpServer(config)
        self.addCleanup(self.server.close)
        self.server.handle_message({
            "jsonrpc": "2.0", "id": 1, "method": "initialize",
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t24", "version": "1"}},
        })
        self.server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

    def _call(self, name: str, arguments: dict, req_id: int = 2) -> dict:
        return self.server.handle_message({
            "jsonrpc": "2.0", "id": req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def test_t24_routing_reference_and_active(self) -> None:
        self.assertIn("nx_prepare_sketch_reference_conversion", _UG11_DIRECT_TOOLS)

        common = {
            "ownership_id": "owner-1",
            "binding_epoch": 2,
            "revision_id": "3",
            "sketch_id": "SKETCH_000",
            "object_ids": ["LINE_1", "ARC_2", "DIM_3"],
        }
        cases = [
            {**common, "operation_id": "op-ref", "target_state": "reference"},
            {**common, "operation_id": "op-act", "target_state": "active"},
        ]
        captured: list[tuple[str, dict]] = []

        def fake_call(command: str, payload: dict) -> dict:
            captured.append((command, payload))
            return {"command": command, "payload": payload}

        with patch.object(self.server._bridge, "call", side_effect=fake_call) as bridge_call:
            for idx, args in enumerate(cases, start=10):
                resp = self._call("nx_prepare_sketch_reference_conversion", args, req_id=idx)
                self.assertNotIn("error", resp)
                self.assertFalse(resp["result"].get("isError", False))
                body = resp["result"]["structuredContent"]
                self.assertEqual(body["command"], "operation.prepare_sketch_reference_conversion")
                self.assertEqual(body["payload"], args)
            self.assertEqual(bridge_call.call_count, 2)
            self.assertEqual(captured[0], ("operation.prepare_sketch_reference_conversion", cases[0]))
            self.assertEqual(captured[1], ("operation.prepare_sketch_reference_conversion", cases[1]))

    def test_t24_validation_rejects_invalid_arguments(self) -> None:
        valid = {
            "operation_id": "op-bad",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "1",
            "sketch_id": "SKETCH_000",
            "object_ids": ["LINE_1"],
            "target_state": "reference",
        }
        missing_target = dict(valid)
        missing_target.pop("target_state")
        missing_objects = dict(valid)
        missing_objects.pop("object_ids")
        missing_sketch = dict(valid)
        missing_sketch.pop("sketch_id")

        invalid_cases = [
            {**valid, "object_ids": []},
            {**valid, "object_ids": ["LINE_1", "LINE_1"]},
            {**valid, "object_ids": [f"OBJ_{i}" for i in range(257)]},
            {**valid, "object_ids": [""]},
            {**valid, "object_ids": ["   "]},
            {**valid, "object_ids": [123]},
            {**valid, "object_ids": [None]},
            {**valid, "object_ids": [True]},
            {**valid, "object_ids": "LINE_1"},
            {**valid, "target_state": "driving"},
            {**valid, "target_state": ""},
            {**valid, "target_state": "   "},
            {**valid, "target_state": True},
            {**valid, "target_state": 0},
            missing_target,
            missing_objects,
            missing_sketch,
            {**valid, "extra": True},
        ]
        with patch.object(self.server._bridge, "call") as bridge_call:
            for idx, args in enumerate(invalid_cases, start=30):
                resp = self._call("nx_prepare_sketch_reference_conversion", args, req_id=idx)
                self.assertIn("error", resp, f"expected -32602 for case {idx}: {args!r}")
                self.assertEqual(resp["error"]["code"], -32602)
            bridge_call.assert_not_called()

    def test_capabilities_expose_sketch_reference_conversion_gating(self) -> None:
        expected_dim_fields = [
            "dimension_state",
            "solver_participation",
            "computed_size",
            "expression_value",
            "expression_flags",
        ]
        cases = [
            ("HUMAN_OWNED", False, False, False, False),
            ("HUMAN_OWNED", True, False, False, False),
            ("AI_OWNED", False, True, False, False),
            ("AI_OWNED", True, True, False, True),
            ("AI_OWNED", True, False, False, False),
            ("AI_OWNED", True, True, True, False),
        ]
        for idx, (ownership_state, bridge_write_flag, model_write_enabled, writes_halted, expected_write_enabled) in enumerate(cases, start=60):
            bridge_status = {
                "ownership_state": ownership_state,
                "model_adapter_scope": "ug11_direct",
                "model_takeover_available": True,
                "model_face_query_adapter_available": True,
                "model_datum_plane_adapter_available": True,
                "model_sketch_corner_adapter_available": True,
                "model_sketch_corner_write_enabled": ownership_state == "AI_OWNED",
                "model_sketch_offset_adapter_available": True,
                "model_sketch_offset_write_enabled": ownership_state == "AI_OWNED",
                "model_sketch_pattern_adapter_available": True,
                "model_sketch_pattern_write_enabled": ownership_state == "AI_OWNED",
                "model_sketch_projection_adapter_available": True,
                "model_sketch_projection_write_enabled": ownership_state == "AI_OWNED",
                "model_sketch_reference_conversion_adapter_available": True,
                "model_sketch_reference_conversion_write_enabled": bridge_write_flag,
                "model_feature_plan_adapter_available": True,
                "model_parameter_edit_adapter_available": True,
                "model_save_copy_available": True,
                "model_read_available": ownership_state == "AI_OWNED",
                "model_write_enabled": model_write_enabled,
                "writes_halted": writes_halted,
                "write_halt_reason": "BRIDGE_HALTED" if writes_halted else None,
                "active_operations": 0,
                "binding_identity": {"artifact_scope": "saved_independent_copy", "is_read_only": False},
            }
            with patch.object(self.server._bridge, "call", return_value=bridge_status):
                caps = self._call("nx_get_capabilities", {}, req_id=idx)["result"]["structuredContent"]
                self.assertTrue(caps["model_sketch_reference_conversion_adapter_available"])
                self.assertIs(caps["model_sketch_reference_conversion_write_enabled"], expected_write_enabled)
                self.assertIn("operation.prepare_sketch_reference_conversion", caps["available_operations"])
                self.assertIn("operation.edit_sketch_reference_conversion", caps["available_operations"])
                self.assertEqual(caps["read_support"]["sketch_dimension_fields"], expected_dim_fields)
                self.assertIn(
                    "operation.prepare_sketch_reference_conversion",
                    caps["model_native_geometry_support"]["prepare_operations"],
                )
                ref_cap = caps["model_native_geometry_support"]["sketch_reference_conversion"]
                self.assertEqual(ref_cap["prepare_operation"], "operation.prepare_sketch_reference_conversion")
                self.assertEqual(ref_cap["edit_operation"], "operation.edit_sketch_reference_conversion")
                self.assertTrue(ref_cap["adapter_available"])
                self.assertIs(ref_cap["write_enabled"], expected_write_enabled)
                self.assertEqual(ref_cap["supported_curve_types"], ["Line", "Arc"])
                self.assertEqual(ref_cap["full_circle_arc"], "supported")
                self.assertEqual(ref_cap["unsupported_selected_curve_types"], ["Ellipse", "EllipticalArc", "Spline", "other"])
                self.assertEqual(ref_cap["supported_dimension_types"], ["HorizontalDim", "VerticalDim"])
                self.assertEqual(ref_cap["dimension_unit"], "mm")
                self.assertEqual(ref_cap["execution"]["prepare"], "read-only preview plan; use nx_execute_plan and nx_verify_part")
                self.assertEqual(ref_cap["execution"]["edit"], "prepare, execute, and verify under one operation_id")

        # Verify local unknown-outcome halt forces model_sketch_reference_conversion_write_enabled=False
        # on both nx_bridge_status and nx_get_capabilities.
        self.server._unknown_operation_ids.add("op-unknown-local")
        try:
            halted_status = {
                "ownership_state": "AI_OWNED",
                "model_adapter_scope": "ug11_direct",
                "model_takeover_available": True,
                "model_feature_plan_adapter_available": True,
                "model_sketch_reference_conversion_adapter_available": True,
                "model_sketch_reference_conversion_write_enabled": True,
                "model_read_available": True,
                "model_write_enabled": True,
                "writes_halted": False,
                "write_halt_reason": None,
                "active_operations": 0,
                "binding_identity": {"artifact_scope": "saved_independent_copy", "is_read_only": False},
            }
            with patch.object(self.server._bridge, "call", return_value=halted_status):
                status = self._call("nx_bridge_status", {}, req_id=98)["result"]["structuredContent"]
                self.assertFalse(status["model_sketch_reference_conversion_write_enabled"])
                self.assertTrue(status["writes_halted"])

                caps = self._call("nx_get_capabilities", {}, req_id=99)["result"]["structuredContent"]
                self.assertFalse(caps["model_sketch_reference_conversion_write_enabled"])
                self.assertFalse(caps["model_native_geometry_support"]["sketch_reference_conversion"]["write_enabled"])
        finally:
            self.server._unknown_operation_ids.discard("op-unknown-local")

    def test_nx2506_reference_conversion_non_regression(self) -> None:
        base = Path(self._temp.name) / "nx2506"
        nx2506_config = BridgeConfig(
            pipe_name="nx2506-refconv-test",
            token_file=base / "bridge.token",
            helper_path=base / "M2JsonlHelper.exe",
            launch=LaunchConfig(
                nx_executable=base / "NXBIN" / "ugraf.exe",
                startup_directory=base / "startup",
                bridge_family="NX2506",
                nxopen_version="2506.0.0.0",
            ),
        )
        nx2506_server = McpServer(nx2506_config)
        self.addCleanup(nx2506_server.close)
        nx2506_server.handle_message({
            "jsonrpc": "2.0", "id": 1, "method": "initialize",
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "nx2506", "version": "1"}},
        })
        nx2506_server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

        nx2506_status = {
            "ownership_state": "AI_OWNED",
            "model_adapter_scope": "native_model",
            "model_takeover_available": True,
            "model_sketch_reference_conversion_adapter_available": True,
            "model_sketch_reference_conversion_write_enabled": True,
            "model_read_available": True,
            "model_write_enabled": True,
            "writes_halted": False,
            "write_halt_reason": None,
            "active_operations": 0,
            "binding_identity": {"artifact_scope": "saved_independent_copy", "is_read_only": False},
        }
        with patch.object(nx2506_server._bridge, "call", return_value=nx2506_status):
            caps = nx2506_server.handle_message({
                "jsonrpc": "2.0", "id": 2, "method": "tools/call",
                "params": {"name": "nx_get_capabilities", "arguments": {}},
            })["result"]["structuredContent"]
            self.assertTrue(caps["model_sketch_reference_conversion_adapter_available"])
            self.assertTrue(caps["model_sketch_reference_conversion_write_enabled"])
            self.assertIn("operation.prepare_sketch_reference_conversion", caps["available_operations"])
            self.assertIn("operation.edit_sketch_reference_conversion", caps["available_operations"])

        nx2506_server._unknown_operation_ids.add("op-nx2506-unknown")
        try:
            with patch.object(nx2506_server._bridge, "call", return_value=nx2506_status):
                st = nx2506_server.handle_message({
                    "jsonrpc": "2.0", "id": 3, "method": "tools/call",
                    "params": {"name": "nx_bridge_status", "arguments": {}},
                })["result"]["structuredContent"]
                self.assertFalse(st["model_sketch_reference_conversion_write_enabled"])
                self.assertTrue(st["writes_halted"])
        finally:
            nx2506_server._unknown_operation_ids.discard("op-nx2506-unknown")

        edit_ok = {"operation_id": "op-nx2506-edit", "state": "SUCCEEDED", "result": {"verified": True, "revision_id": "2"}}
        with patch.object(nx2506_server._bridge, "call", return_value=edit_ok) as call:
            resp = nx2506_server.handle_message({
                "jsonrpc": "2.0", "id": 4, "method": "tools/call",
                "params": {
                    "name": "nx_edit_sketch_reference_conversion",
                    "arguments": {
                        "operation_id": "op-nx2506-edit", "ownership_id": "owner-1", "binding_epoch": 1,
                        "revision_id": "1", "sketch_id": "SKETCH_000", "object_ids": ["LINE_1"], "target_state": "reference",
                    },
                },
            })
            call.assert_called_once()
            self.assertEqual(call.call_args[0][0], "operation.edit_sketch_reference_conversion")
            self.assertFalse(resp["result"]["isError"])


if __name__ == "__main__":
    unittest.main()
