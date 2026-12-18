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


class Ug11P3T22SketchProjectionTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p3-t22-")
        self.addCleanup(self._temp.cleanup)
        base = Path(self._temp.name)
        config = BridgeConfig(
            pipe_name="ug11-p3-t22-test",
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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t22", "version": "1"}},
        })
        self.server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

    def _call(self, name: str, arguments: dict, req_id: int = 2) -> dict:
        return self.server.handle_message({
            "jsonrpc": "2.0", "id": req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def test_t22_routing_and_direction_normalization(self) -> None:
        self.assertIn("nx_prepare_sketch_projection", _UG11_DIRECT_TOOLS)

        common = {
            "ownership_id": "owner-1", "binding_epoch": 1, "revision_id": "1",
            "sketch_id": "SKETCH_000", "source_curve_ids": ["LINE_1", "EDGE_1"],
        }
        cases = [
            (
                {
                    **common, "operation_id": "op-proj-assoc",
                    "direction_xyz": [0.0, 0.0, -5.0], "associative": True,
                },
                [0.0, 0.0, -1.0],
            ),
            (
                {
                    **common, "operation_id": "op-proj-indep",
                    "direction_xyz": [3.0, 4.0, 0.0], "associative": False,
                },
                [0.6, 0.8, 0.0],
            ),
        ]
        with patch.object(self.server._bridge, "call") as bridge_call:
            bridge_call.side_effect = lambda command, payload: {
                "command": command,
                "operation_id": payload["operation_id"],
                "associative": payload["associative"],
                "direction_xyz": payload["direction_xyz"],
                "source_curve_ids": payload["source_curve_ids"],
            }
            for idx, (args, expected_dir) in enumerate(cases, start=10):
                resp = self._call("nx_prepare_sketch_projection", args, req_id=idx)
                self.assertNotIn("error", resp)
                body = resp["result"]["structuredContent"]
                self.assertEqual(body["command"], "operation.prepare_sketch_projection")
                self.assertEqual(body["operation_id"], args["operation_id"])
                self.assertIs(body["associative"], args["associative"])
                self.assertEqual(body["source_curve_ids"], args["source_curve_ids"])
                for got, want in zip(body["direction_xyz"], expected_dir, strict=True):
                    self.assertAlmostEqual(got, want, places=12)
            self.assertEqual(bridge_call.call_count, 2)

    def test_t22_validation_rejects_invalid_projection_arguments(self) -> None:
        valid = {
            "operation_id": "op-bad", "ownership_id": "owner-1", "binding_epoch": 1,
            "revision_id": "1", "sketch_id": "SKETCH_000",
            "source_curve_ids": ["LINE_1"], "direction_xyz": [0.0, 0.0, 1.0],
            "associative": True,
        }
        missing_field = dict(valid)
        missing_field.pop("associative")
        invalid_cases = [
            {**valid, "source_curve_ids": []},
            {**valid, "source_curve_ids": ["LINE_1", "LINE_1"]},
            {**valid, "source_curve_ids": [f"CURVE_{i}" for i in range(129)]},
            {**valid, "direction_xyz": [0.0, 0.0, 0.0]},
            {**valid, "direction_xyz": [float("nan"), 0.0, 1.0]},
            {**valid, "direction_xyz": [float("inf"), 0.0, 0.0]},
            {**valid, "direction_xyz": [0.0, 1.0]},
            {**valid, "direction_xyz": [0.0, 0.0, 1.0, 0.0]},
            {**valid, "associative": "true"},
            {**valid, "associative": 1},
            missing_field,
            {**valid, "unexpected": True},
        ]
        for idx, args in enumerate(invalid_cases, start=30):
            resp = self._call("nx_prepare_sketch_projection", args, req_id=idx)
            self.assertIn("error", resp, f"expected -32602 for case {idx}")
            self.assertEqual(resp["error"]["code"], -32602)

    def test_capabilities_expose_sketch_projection_gating(self) -> None:
        cases = [
            ("HUMAN_OWNED", False, False, False, False),
            ("HUMAN_OWNED", True, False, False, False),
            ("AI_OWNED", False, True, False, False),
            ("AI_OWNED", True, True, False, True),
            ("AI_OWNED", True, False, False, False),
            ("AI_OWNED", True, True, True, False),
        ]
        for idx, (ownership_state, bridge_write_flag, model_write_enabled, writes_halted, expected_write_enabled) in enumerate(cases, start=50):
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
                "model_sketch_projection_write_enabled": bridge_write_flag,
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
                self.assertIs(caps["model_read_available"], ownership_state == "AI_OWNED")
                if ownership_state == "AI_OWNED":
                    self.assertIsNone(caps["unavailable_reason"])
                self.assertTrue(caps["model_sketch_projection_adapter_available"])
                self.assertIs(caps["model_sketch_projection_write_enabled"], expected_write_enabled)
                self.assertIn("operation.prepare_sketch_projection", caps["available_operations"])
                self.assertIn("operation.edit_sketch_projection", caps["available_operations"])
                self.assertIn("curve_ids", caps["read_support"]["part"])
                self.assertIn("edge_ids", caps["read_support"]["part"])
                self.assertIn(
                    "operation.prepare_sketch_projection",
                    caps["model_native_geometry_support"]["prepare_operations"],
                )
                proj_cap = caps["model_native_geometry_support"]["sketch_projection"]
                self.assertEqual(proj_cap["prepare_operation"], "operation.prepare_sketch_projection")
                self.assertEqual(proj_cap["edit_operation"], "operation.edit_sketch_projection")
                self.assertTrue(proj_cap["adapter_available"])
                self.assertIs(proj_cap["write_enabled"], expected_write_enabled)
                self.assertIn("supported_sources", proj_cap)
                self.assertIn("prepare_supported_sources", proj_cap)
                joined_sources = " ".join(proj_cap["prepare_supported_sources"]).lower()
                self.assertIn("trimmed circular", joined_sources)
                self.assertIn("ellipse", joined_sources)
                self.assertIn("spline", joined_sources)
                self.assertIn("request_fields", proj_cap)

        # Verify local unknown-outcome halt also disables projection write capability.
        self.server._unknown_operation_ids.add("op-unknown-local")
        try:
            halted_status = {
                "ownership_state": "AI_OWNED",
                "model_adapter_scope": "ug11_direct",
                "model_takeover_available": True,
                "model_feature_plan_adapter_available": True,
                "model_sketch_projection_adapter_available": True,
                "model_sketch_projection_write_enabled": True,
                "model_read_available": True,
                "model_write_enabled": True,
                "writes_halted": False,
                "write_halt_reason": None,
                "active_operations": 0,
                "binding_identity": {"artifact_scope": "saved_independent_copy", "is_read_only": False},
            }
            with patch.object(self.server._bridge, "call", return_value=halted_status):
                caps = self._call("nx_get_capabilities", {}, req_id=99)["result"]["structuredContent"]
                self.assertFalse(caps["model_sketch_projection_write_enabled"])
                self.assertFalse(caps["model_native_geometry_support"]["sketch_projection"]["write_enabled"])
        finally:
            self.server._unknown_operation_ids.discard("op-unknown-local")


if __name__ == "__main__":
    unittest.main()
