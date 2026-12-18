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


class Ug11P3T16SketchCornerTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p3-t16-")
        self.addCleanup(self._temp.cleanup)
        base = Path(self._temp.name)
        config = BridgeConfig(
            pipe_name="ug11-p3-t16-test",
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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t16", "version": "1"}},
        })
        self.server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

    def _call(self, name: str, arguments: dict, req_id: int = 2) -> dict:
        return self.server.handle_message({
            "jsonrpc": "2.0", "id": req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def test_t16_routing_and_t17_enabled(self) -> None:
        self.assertIn("nx_prepare_sketch_corner", _UG11_DIRECT_TOOLS)
        self.assertIn("nx_edit_sketch_corner", _UG11_DIRECT_TOOLS)

        common = {
            "ownership_id": "owner-1", "binding_epoch": 1, "revision_id": "1",
            "sketch_id": "SKETCH_000", "curve1_id": "LINE_1", "curve2_id": "LINE_2",
            "curve1_end": "end", "curve2_end": "start",
        }
        cases = [
            {**common, "operation_id": "op-fillet", "kind": "fillet", "radius_mm": 2.0},
            {**common, "operation_id": "op-chamfer-eq", "kind": "chamfer", "distance1_mm": 3.0, "distance2_mm": 3.0},
            {**common, "operation_id": "op-chamfer-ang", "kind": "chamfer", "distance1_mm": 4.0, "angle_deg": 30.0},
        ]
        with patch.object(self.server._bridge, "call") as bridge_call:
            bridge_call.side_effect = lambda command, payload: {"command": command, "operation_id": payload["operation_id"]}
            for idx, args in enumerate(cases, start=10):
                resp = self._call("nx_prepare_sketch_corner", args, req_id=idx)
                body = resp["result"]["structuredContent"]
                self.assertEqual(body["command"], "operation.prepare_sketch_corner")
                self.assertEqual(body["operation_id"], args["operation_id"])

    def test_capabilities_expose_sketch_corner_prepare(self) -> None:
        bridge_status = {
            "ownership_state": "AI_OWNED",
            "model_adapter_scope": "ug11_direct",
            "model_takeover_available": True,
            "model_face_query_adapter_available": True,
            "model_datum_plane_adapter_available": True,
            "model_sketch_corner_adapter_available": True,
            "model_feature_plan_adapter_available": True,
            "model_parameter_edit_adapter_available": True,
            "model_save_copy_available": True,
            "model_read_enabled": True,
            "model_write_enabled": True,
            "writes_halted": False,
            "write_halt_reason": None,
            "active_operations": 0,
            "binding_identity": {"artifact_scope": "saved_independent_copy", "is_read_only": False},
        }
        with patch.object(self.server._bridge, "call", return_value=bridge_status):
            caps = self._call("nx_get_capabilities", {}, req_id=20)["result"]["structuredContent"]
            self.assertTrue(caps["model_sketch_corner_adapter_available"])
            self.assertIn("operation.prepare_sketch_corner", caps["available_operations"])
            self.assertIn("operation.edit_sketch_corner", caps["available_operations"])
            self.assertTrue(caps["model_sketch_corner_write_enabled"])
            self.assertIn("operation.prepare_sketch_corner", caps["model_native_geometry_support"]["prepare_operations"])
            self.assertEqual(caps["model_native_geometry_support"]["sketch_corner"]["prepare_operation"], "operation.prepare_sketch_corner")
            self.assertEqual(caps["model_native_geometry_support"]["sketch_corner"]["edit_operation"], "operation.edit_sketch_corner")


if __name__ == "__main__":
    unittest.main()
