"""Offline V5 P2 UG11 MCP tool routing and capability contract tests."""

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


class Ug11P2CapabilitiesTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p2-caps-")
        self.addCleanup(self._temp.cleanup)
        base = Path(self._temp.name)
        launch = LaunchConfig(
            nx_executable=base / "NXBIN" / "ugraf.exe",
            startup_directory=base / "startup",
            bridge_family="UG11",
            nxopen_version="11.0.0.33",
        )
        config = BridgeConfig(
            pipe_name="ug11-p2-test",
            token_file=base / "bridge.token",
            helper_path=base / "M2JsonlHelper.exe",
            launch=launch,
        )
        self.server = McpServer(config)
        self.addCleanup(self.server.close)
        init = self.server.handle_message({
            "jsonrpc": "2.0",
            "id": 1,
            "method": "initialize",
            "params": {
                "protocolVersion": "2025-11-25",
                "capabilities": {},
                "clientInfo": {"name": "ug11-p2-test", "version": "1"},
            },
        })
        self.assertEqual(init["result"]["protocolVersion"], "2025-11-25")
        self.server.handle_message({
            "jsonrpc": "2.0",
            "method": "notifications/initialized",
            "params": {},
        })

    def _call_tool(self, name: str, arguments: dict, req_id: int = 2) -> dict:
        return self.server.handle_message({
            "jsonrpc": "2.0",
            "id": req_id,
            "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def test_ug11_direct_tools_allow_datum_plane_and_journal(self) -> None:
        self.assertIn("nx_prepare_datum_plane", _UG11_DIRECT_TOOLS)
        self.assertIn("nx_prepare_sketch", _UG11_DIRECT_TOOLS)
        self.assertIn("nx_inspect_sketch", _UG11_DIRECT_TOOLS)
        self.assertIn("nx_prepare_operation", _UG11_DIRECT_TOOLS)
        self.assertIn("nx_save_copy", _UG11_DIRECT_TOOLS)
        self.assertIn("nx_run_journal", _UG11_DIRECT_TOOLS)

    def test_ug11_prepare_datum_plane_dispatches_all_four_modes(self) -> None:
        cases = [
            {
                "operation_id": "op-fixed",
                "ownership_id": "owner-1",
                "binding_epoch": 1,
                "revision_id": "1",
                "origin_mm": [10.0, 20.0, 30.0],
                "normal": [0.0, 0.0, 1.0],
                "x_axis": [1.0, 0.0, 0.0],
            },
            {
                "operation_id": "op-offset-face",
                "ownership_id": "owner-1",
                "binding_epoch": 1,
                "revision_id": "1",
                "support_face_id": "FACE_1",
                "support_face_tag": "42",
                "distance_mm": 12.5,
            },
            {
                "operation_id": "op-angle-datum",
                "ownership_id": "owner-1",
                "binding_epoch": 1,
                "revision_id": "1",
                "support_datum_plane_id": "DATUM_PLANE(1)",
                "axis_line_id": "LINE_1",
                "angle_deg": -45.0,
            },
            {
                "operation_id": "op-two-lines",
                "ownership_id": "owner-1",
                "binding_epoch": 1,
                "revision_id": "1",
                "line1_id": "LINE_A",
                "line2_id": "LINE_B",
            },
        ]
        with patch.object(self.server._bridge, "call") as bridge_call:
            bridge_call.side_effect = lambda command, payload: {
                "operation_id": payload["operation_id"],
                "state": "QUEUED",
                "command": command,
            }
            for idx, args in enumerate(cases, start=10):
                response = self._call_tool("nx_prepare_datum_plane", args, req_id=idx)
                self.assertNotIn("error", response)
                body = response["result"]["structuredContent"]
                self.assertEqual(body["command"], "operation.prepare_datum_plane")
                self.assertEqual(body["operation_id"], args["operation_id"])

    def test_ug11_capabilities_report_p2_features_and_respect_local_halt(self) -> None:
        bridge_status = {
            "ownership_state": "AI_OWNED",
            "model_adapter_scope": "ug11_direct",
            "model_takeover_available": True,
            "model_face_query_adapter_available": True,
            "model_datum_plane_adapter_available": True,
            "model_feature_plan_adapter_available": True,
            "model_parameter_edit_adapter_available": True,
            "model_save_copy_available": True,
            "model_read_available": True,
            "model_write_enabled": True,
            "writes_halted": False,
            "write_halt_reason": None,
            "active_operations": 0,
            "binding_identity": {
                "artifact_scope": "saved_independent_copy",
                "is_read_only": False,
            },
        }
        with patch.object(self.server._bridge, "call", return_value=bridge_status):
            response = self._call_tool("nx_get_capabilities", {}, req_id=30)
            caps = response["result"]["structuredContent"]
            self.assertEqual(caps["bridge_family"], "UG11")
            self.assertEqual(caps["model_adapter_scope"], "ug11_direct")
            self.assertIs(caps["model_read_enabled"], True)
            self.assertIsNone(caps.get("unavailable_reason"))
            self.assertTrue(caps["model_datum_plane_adapter_available"])
            self.assertTrue(caps["model_datum_plane_write_enabled"])
            self.assertTrue(caps["model_write_enabled"])
            self.assertTrue(caps["model_save_copy_enabled"])
            self.assertIn("operation.prepare_datum_plane", caps["available_operations"])
            self.assertEqual(
                caps["model_datum_plane_write_support"]["modes"],
                ["fixed", "offset", "angle", "two_lines"],
            )
            sketch_support = caps["model_native_geometry_support"]["sketch"]
            self.assertEqual(
                sketch_support["placement_modes"],
                ["principal", "free_frame", "face_frame", "selector_face", "datum_frame"],
            )
            self.assertEqual(
                sketch_support["primitives"],
                ["line", "rectangle", "circle", "arc", "ellipse", "elliptical_arc", "spline"],
            )
            self.assertEqual(
                caps["read_support"]["sketch_constraint_classes"],
                ["DIMENSIONAL", "GEOMETRIC"],
            )
            self.assertEqual(len(caps["model_write_support"]["supported_geometry_signatures"]), 5)
            self.assertEqual(
                caps["model_save_copy_support"]["checks"],
                ["expression", "geometry", "history", "associations"],
            )

            self.server._unknown_operation_ids.add("op-unknown")
            halted_resp = self._call_tool("nx_get_capabilities", {}, req_id=31)
            halted_caps = halted_resp["result"]["structuredContent"]
            self.assertFalse(halted_caps["model_write_enabled"])
            self.assertFalse(halted_caps["model_datum_plane_write_enabled"])
            self.assertFalse(halted_caps["model_save_copy_enabled"])
            self.assertTrue(halted_caps["writes_halted"])


if __name__ == "__main__":
    unittest.main()
