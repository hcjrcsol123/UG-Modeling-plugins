from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "src"))

from nx_sketch_mcp.bridge import BridgeFailure
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, _UG11_DIRECT_TOOLS


class Ug11P3T21SketchPatternTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p3-t21-")
        self.addCleanup(self._temp.cleanup)
        base = Path(self._temp.name)
        config = BridgeConfig(
            pipe_name="ug11-p3-t21-test",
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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t21", "version": "1"}},
        })
        self.server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

    def _call(self, name: str, arguments: dict, req_id: int = 2) -> dict:
        return self.server.handle_message({
            "jsonrpc": "2.0", "id": req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def _pattern(self, operation_id: str) -> dict:
        return {
            "operation_id": operation_id, "ownership_id": "owner-1",
            "binding_epoch": 1, "revision_id": "2", "sketch_id": "SKETCH_000",
            "source_curve_ids": ["LINE_1", "ARC_1"], "mode": "linear",
            "direction_xy": [1.0, 0.0], "spacing_mm": 5.0, "instance_count": 3,
        }

    def _caps(self, enabled: bool = True) -> dict:
        status = {
            "ownership_state": "AI_OWNED", "model_adapter_scope": "ug11_direct",
            "model_takeover_available": True, "model_sketch_pattern_adapter_available": True,
            "model_sketch_pattern_write_enabled": enabled, "model_feature_plan_adapter_available": True,
            "model_read_enabled": True, "model_write_enabled": True,
            "writes_halted": False, "write_halt_reason": None, "active_operations": 0,
            "binding_identity": {"artifact_scope": "saved_independent_copy", "is_read_only": False},
        }
        with patch.object(self.server._bridge, "call", return_value=status):
            return self._call("nx_get_capabilities", {}, req_id=22)["result"]["structuredContent"]

    def test_edit_sketch_pattern_dispatch_and_status(self) -> None:
        self.assertIn("nx_edit_sketch_pattern", _UG11_DIRECT_TOOLS)
        caps = self._caps()
        self.assertIn("operation.edit_sketch_pattern", caps["available_operations"])
        self.assertTrue(caps["model_sketch_pattern_write_enabled"])
        self.assertTrue(caps["model_native_geometry_support"]["sketch_pattern"]["write_enabled"])
        self.assertFalse(self._caps(False)["model_sketch_pattern_write_enabled"])
        req = self._pattern("op-pattern-1")
        ok = {"operation_id": req["operation_id"], "state": "SUCCEEDED",
              "result": {"verified": True, "revision_id": "3"}}
        with patch.object(self.server._bridge, "call", return_value=ok) as call:
            resp = self._call("nx_edit_sketch_pattern", req, req_id=10)
            call.assert_called_once()
            self.assertEqual(call.call_args[0][0], "operation.edit_sketch_pattern")
            self.assertEqual(call.call_args[0][1]["source_curve_ids"], req["source_curve_ids"])
            self.assertFalse(resp["result"]["isError"])
            body = resp["result"]["structuredContent"]
            self.assertTrue(body["success"])
            self.assertTrue(body["verified"])
        failure = {"operation_id": "op-pattern-2", "state": "FAILED",
                   "error": {"code": "PATTERN_VERIFICATION_FAILED", "message": "rolled back"}}
        with patch.object(self.server._bridge, "call", return_value=failure):
            resp = self._call("nx_edit_sketch_pattern", self._pattern("op-pattern-2"), req_id=11)
            self.assertTrue(resp["result"]["isError"])
            self.assertEqual(resp["result"]["structuredContent"]["error"]["code"], "PATTERN_VERIFICATION_FAILED")

    def test_unknown_outcome_halts_pattern_writes(self) -> None:
        failure = BridgeFailure("TIMEOUT", "timed out", outcome_unknown=True)
        with patch.object(self.server._bridge, "call", side_effect=failure) as call:
            resp = self._call("nx_edit_sketch_pattern", self._pattern("op-unk-1"), req_id=20)
            body = resp["result"]["structuredContent"]
            self.assertTrue(body["outcome_unknown"])
            self.assertEqual(body["state"], "UNKNOWN")
            blocked = self._call("nx_edit_sketch_pattern", self._pattern("op-unk-2"), req_id=21)
            self.assertTrue(blocked["result"]["isError"])
            self.assertEqual(blocked["result"]["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")
            call.assert_called_once()
        caps = self._caps()
        self.assertFalse(caps["model_sketch_pattern_write_enabled"])
        self.assertTrue(caps["writes_halted"])


if __name__ == "__main__":
    unittest.main()
