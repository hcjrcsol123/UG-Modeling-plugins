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


class Ug11P3T18SketchOffsetTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p3-t18-")
        self.addCleanup(self._temp.cleanup)
        base = Path(self._temp.name)
        config = BridgeConfig(
            pipe_name="ug11-p3-t18-test",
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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t18", "version": "1"}},
        })
        self.server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

    def _call(self, name: str, arguments: dict, req_id: int = 2) -> dict:
        return self.server.handle_message({
            "jsonrpc": "2.0", "id": req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def test_t18_routing_and_t19_enabled(self) -> None:
        self.assertIn("nx_prepare_sketch_offset", _UG11_DIRECT_TOOLS)
        self.assertIn("nx_edit_sketch_offset", _UG11_DIRECT_TOOLS)

        common = {
            "ownership_id": "owner-1", "binding_epoch": 1, "revision_id": "1",
            "sketch_id": "SKETCH_000", "retain_original": True,
            "curve_chain": [
                {"curve_id": "LINE_1", "direction": "forward"},
                {"curve_id": "ARC_1", "direction": "reverse"},
            ],
        }
        cases = [
            {**common, "operation_id": "op-left-ext", "distance_mm": 2.0, "side": "left", "join_mode": "extension"},
            {**common, "operation_id": "op-right-arc", "distance_mm": 1.5, "side": "right", "join_mode": "arc"},
        ]
        with patch.object(self.server._bridge, "call") as bridge_call:
            bridge_call.side_effect = lambda command, payload: {"command": command, "operation_id": payload["operation_id"]}
            for idx, args in enumerate(cases, start=10):
                resp = self._call("nx_prepare_sketch_offset", args, req_id=idx)
                body = resp["result"]["structuredContent"]
                self.assertEqual(body["command"], "operation.prepare_sketch_offset")
                self.assertEqual(body["operation_id"], args["operation_id"])

    def test_capabilities_expose_sketch_offset(self) -> None:
        bridge_status = {
            "ownership_state": "AI_OWNED",
            "model_adapter_scope": "ug11_direct",
            "model_takeover_available": True,
            "model_face_query_adapter_available": True,
            "model_datum_plane_adapter_available": True,
            "model_sketch_corner_adapter_available": True,
            "model_sketch_offset_adapter_available": True,
            "model_sketch_offset_write_enabled": True,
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
            caps = self._call("nx_get_capabilities", {}, req_id=30)["result"]["structuredContent"]
            self.assertTrue(caps["model_sketch_offset_adapter_available"])
            self.assertTrue(caps["model_sketch_offset_write_enabled"])
            self.assertIn("operation.prepare_sketch_offset", caps["available_operations"])
            self.assertIn("operation.edit_sketch_offset", caps["available_operations"])
            self.assertIn("operation.prepare_sketch_offset", caps["model_native_geometry_support"]["prepare_operations"])
            offset_cap = caps["model_native_geometry_support"]["sketch_offset"]
            self.assertEqual(offset_cap["prepare_operation"], "operation.prepare_sketch_offset")
            self.assertEqual(offset_cap["edit_operation"], "operation.edit_sketch_offset")
            self.assertTrue(offset_cap["write_enabled"])


if __name__ == "__main__":
    unittest.main()
