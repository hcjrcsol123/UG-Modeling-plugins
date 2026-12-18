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


class Ug11P3T19SketchOffsetTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p3-t19-")
        self.addCleanup(self._temp.cleanup)
        base = Path(self._temp.name)
        config = BridgeConfig(
            pipe_name="ug11-p3-t19-test",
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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t19", "version": "1"}},
        })
        self.server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

    def _call(self, name: str, arguments: dict, req_id: int = 2) -> dict:
        return self.server.handle_message({
            "jsonrpc": "2.0", "id": req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def test_edit_sketch_offset_dispatch_and_status(self) -> None:
        self.assertIn("nx_edit_sketch_offset", _UG11_DIRECT_TOOLS)
        req = {
            "operation_id": "op-off-1", "ownership_id": "owner-1", "binding_epoch": 1, "revision_id": "2",
            "sketch_id": "SKETCH_000", "retain_original": True,
            "curve_chain": [{"curve_id": "LINE_1", "direction": "forward"}],
            "distance_mm": 2.0, "side": "left", "join_mode": "extension",
        }
        ok_reply = {"operation_id": "op-off-1", "state": "SUCCEEDED", "result": {"verified": True, "revision_id": "3"}}
        with patch.object(self.server._bridge, "call", return_value=ok_reply) as mock_call:
            resp = self._call("nx_edit_sketch_offset", req, req_id=10)
            mock_call.assert_called_once()
            self.assertEqual(mock_call.call_args[0][0], "operation.edit_sketch_offset")
            self.assertFalse(resp["result"]["isError"])
            body = resp["result"]["structuredContent"]
            self.assertTrue(body["success"])
            self.assertTrue(body["verified"])

        fail_reply = {"operation_id": "op-off-2", "state": "FAILED", "error": {"code": "OFFSET_SIDE_UNSUPPORTED", "message": "rolled back"}}
        with patch.object(self.server._bridge, "call", return_value=fail_reply):
            resp = self._call("nx_edit_sketch_offset", {**req, "operation_id": "op-off-2"}, req_id=11)
            self.assertTrue(resp["result"]["isError"])
            self.assertEqual(resp["result"]["structuredContent"]["error"]["code"], "OFFSET_SIDE_UNSUPPORTED")

    def test_unknown_outcome_halts_writes_and_capabilities(self) -> None:
        req = {
            "operation_id": "op-unk-1", "ownership_id": "owner-1", "binding_epoch": 1, "revision_id": "2",
            "sketch_id": "SKETCH_000", "retain_original": True,
            "curve_chain": [{"curve_id": "LINE_1", "direction": "forward"}],
            "distance_mm": 1.5, "side": "right", "join_mode": "arc",
        }
        with patch.object(self.server._bridge, "call", side_effect=BridgeFailure("TIMEOUT", "timed out", outcome_unknown=True)):
            resp = self._call("nx_edit_sketch_offset", req, req_id=20)
            body = resp["result"]["structuredContent"]
            self.assertTrue(body["outcome_unknown"])
            self.assertEqual(body["state"], "UNKNOWN")

        blocked = self._call("nx_edit_sketch_offset", {**req, "operation_id": "op-unk-2"}, req_id=21)
        self.assertTrue(blocked["result"]["isError"])
        self.assertEqual(blocked["result"]["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")

        bridge_status = {
            "ownership_state": "AI_OWNED",
            "model_adapter_scope": "ug11_direct",
            "model_takeover_available": True,
            "model_sketch_offset_adapter_available": True,
            "model_sketch_offset_write_enabled": True,
            "model_feature_plan_adapter_available": True,
            "model_read_enabled": True,
            "model_write_enabled": True,
            "writes_halted": False,
            "write_halt_reason": None,
            "active_operations": 0,
            "binding_identity": {"artifact_scope": "saved_independent_copy", "is_read_only": False},
        }
        with patch.object(self.server._bridge, "call", return_value=bridge_status):
            caps = self._call("nx_get_capabilities", {}, req_id=22)["result"]["structuredContent"]
            self.assertFalse(caps["model_sketch_offset_write_enabled"])
            self.assertTrue(caps["writes_halted"])


if __name__ == "__main__":
    unittest.main()
