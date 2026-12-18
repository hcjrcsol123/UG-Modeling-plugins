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


class Ug11P3T20SketchPatternTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p3-t20-")
        self.addCleanup(self._temp.cleanup)
        base = Path(self._temp.name)
        config = BridgeConfig(
            pipe_name="ug11-p3-t20-test",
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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t20", "version": "1"}},
        })
        self.server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

    def _call(self, name: str, arguments: dict, req_id: int = 2) -> dict:
        return self.server.handle_message({
            "jsonrpc": "2.0", "id": req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def test_t20_routing_all_four_modes(self) -> None:
        self.assertIn("nx_prepare_sketch_pattern", _UG11_DIRECT_TOOLS)

        common = {
            "ownership_id": "owner-1", "binding_epoch": 1, "revision_id": "1",
            "sketch_id": "SKETCH_000", "source_curve_ids": ["LINE_1", "ARC_1"],
        }
        cases = [
            {
                **common, "operation_id": "op-linear", "mode": "linear",
                "direction_xy": [3.0, 4.0], "spacing_mm": 5.0, "instance_count": 3,
            },
            {
                **common, "operation_id": "op-rect", "mode": "rectangular",
                "direction_x_xy": [1.0, 0.0], "direction_y_xy": [0.0, 1.0],
                "spacing_x_mm": 6.0, "spacing_y_mm": 4.0, "count_x": 3, "count_y": 2,
            },
            {
                **common, "operation_id": "op-circ", "mode": "circular",
                "center_xy": [10.0, 5.0], "angle_step_deg": -60.0, "instance_count": 4,
            },
            {
                **common, "operation_id": "op-mirror", "mode": "mirror",
                "axis_curve_id": "LINE_AXIS",
            },
        ]
        with patch.object(self.server._bridge, "call") as bridge_call:
            bridge_call.side_effect = lambda command, payload: {"command": command, "operation_id": payload["operation_id"], "mode": payload["mode"]}
            for idx, args in enumerate(cases, start=10):
                resp = self._call("nx_prepare_sketch_pattern", args, req_id=idx)
                self.assertNotIn("error", resp)
                body = resp["result"]["structuredContent"]
                self.assertEqual(body["command"], "operation.prepare_sketch_pattern")
                self.assertEqual(body["operation_id"], args["operation_id"])
                self.assertEqual(body["mode"], args["mode"])
            self.assertEqual(bridge_call.call_count, 4)

    def test_t20_validation_rejects_invalid_pattern_arguments(self) -> None:
        common = {
            "operation_id": "op-bad", "ownership_id": "owner-1", "binding_epoch": 1,
            "revision_id": "1", "sketch_id": "SKETCH_000", "source_curve_ids": ["LINE_1"],
        }
        invalid_cases = [
            {**common, "mode": "circular", "center_xy": [0.0, 0.0], "angle_step_deg": 120.0, "instance_count": 4},
            {**common, "mode": "circular", "center_xy": [0.0, 0.0], "angle_step_deg": 360.0, "instance_count": 2},
            {
                **common, "mode": "rectangular",
                "direction_x_xy": [1.0, 0.0], "direction_y_xy": [1.0, 1.0],
                "spacing_x_mm": 5.0, "spacing_y_mm": 5.0, "count_x": 2, "count_y": 2,
            },
            {**common, "mode": "mirror", "axis_curve_id": "LINE_1"},
            {**common, "mode": "linear", "direction_xy": [1.0, 0.0], "spacing_mm": 5.0, "instance_count": 1},
        ]
        for idx, args in enumerate(invalid_cases, start=30):
            resp = self._call("nx_prepare_sketch_pattern", args, req_id=idx)
            self.assertIn("error", resp, f"expected -32602 for {args}")
            self.assertEqual(resp["error"]["code"], -32602)

    def test_capabilities_expose_sketch_pattern_with_writes_disabled(self) -> None:
        for idx, ownership_state in enumerate(("HUMAN_OWNED", "AI_OWNED"), start=40):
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
                "model_sketch_pattern_write_enabled": False,
                "model_feature_plan_adapter_available": True,
                "model_parameter_edit_adapter_available": True,
                "model_save_copy_available": True,
                "model_read_enabled": ownership_state == "AI_OWNED",
                "model_write_enabled": ownership_state == "AI_OWNED",
                "writes_halted": False,
                "write_halt_reason": None,
                "active_operations": 0,
                "binding_identity": {"artifact_scope": "saved_independent_copy", "is_read_only": False},
            }
            with patch.object(self.server._bridge, "call", return_value=bridge_status):
                caps = self._call("nx_get_capabilities", {}, req_id=idx)["result"]["structuredContent"]
                self.assertTrue(caps["model_sketch_pattern_adapter_available"])
                self.assertFalse(caps["model_sketch_pattern_write_enabled"])
                self.assertIn("operation.prepare_sketch_pattern", caps["available_operations"])
                self.assertIn("operation.edit_sketch_pattern", caps["available_operations"])
                self.assertIn("operation.prepare_sketch_pattern", caps["model_native_geometry_support"]["prepare_operations"])
                pattern_cap = caps["model_native_geometry_support"]["sketch_pattern"]
                self.assertEqual(pattern_cap["prepare_operation"], "operation.prepare_sketch_pattern")
                self.assertTrue(pattern_cap["adapter_available"])
                self.assertFalse(pattern_cap["write_enabled"])
                self.assertEqual(pattern_cap["modes"], ["linear", "rectangular", "circular", "mirror"])


if __name__ == "__main__":
    unittest.main()
