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


class Ug11P3T23SketchProjectionTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p3-t23-")
        self.addCleanup(self._temp.cleanup)
        base = Path(self._temp.name)
        config = BridgeConfig(
            pipe_name="ug11-p3-t23-test",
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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t23", "version": "1"}},
        })
        self.server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

    def _call(self, name: str, arguments: dict, req_id: int = 2) -> dict:
        return self.server.handle_message({
            "jsonrpc": "2.0", "id": req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def _projection(self, operation_id: str, associative: bool = True) -> dict:
        return {
            "operation_id": operation_id, "ownership_id": "owner-1",
            "binding_epoch": 1, "revision_id": "2", "sketch_id": "SKETCH_000",
            "source_curve_ids": ["LINE_1", "EDGE_1"],
            "direction_xyz": [0.0, 0.0, -5.0],
            "associative": associative,
        }

    def _status(self, enabled: bool = True) -> dict:
        return {
            "ownership_state": "AI_OWNED", "model_adapter_scope": "ug11_direct",
            "model_takeover_available": True, "model_sketch_projection_adapter_available": True,
            "model_sketch_projection_write_enabled": enabled, "model_feature_plan_adapter_available": True,
            "model_read_available": True, "model_write_enabled": True,
            "writes_halted": False, "write_halt_reason": None, "active_operations": 0,
            "binding_identity": {"artifact_scope": "saved_independent_copy", "is_read_only": False},
        }

    def _caps(self, enabled: bool = True) -> dict:
        with patch.object(self.server._bridge, "call", return_value=self._status(enabled)):
            return self._call("nx_get_capabilities", {}, req_id=22)["result"]["structuredContent"]

    def test_edit_sketch_projection_dispatch_and_status(self) -> None:
        self.assertIn("nx_edit_sketch_projection", _UG11_DIRECT_TOOLS)
        caps = self._caps()
        self.assertIn("operation.edit_sketch_projection", caps["available_operations"])
        self.assertTrue(caps["model_sketch_projection_write_enabled"])
        proj_cap = caps["model_native_geometry_support"]["sketch_projection"]
        self.assertTrue(proj_cap["write_enabled"])
        joined = " ".join(proj_cap["supported_sources"]).lower()
        self.assertIn("trimmed circular", joined)
        self.assertIn("ellipse", joined)
        self.assertIn("spline", joined)
        self.assertFalse(self._caps(False)["model_sketch_projection_write_enabled"])
        req = self._projection("op-proj-1", associative=True)
        ok = {"operation_id": req["operation_id"], "state": "SUCCEEDED",
              "result": {"verified": True, "revision_id": "3"}}
        with patch.object(self.server._bridge, "call", return_value=ok) as call:
            resp = self._call("nx_edit_sketch_projection", req, req_id=10)
            call.assert_called_once()
            self.assertEqual(call.call_args[0][0], "operation.edit_sketch_projection")
            self.assertEqual(call.call_args[0][1]["source_curve_ids"], req["source_curve_ids"])
            self.assertEqual(call.call_args[0][1]["direction_xyz"], [0.0, 0.0, -1.0])
            self.assertIs(call.call_args[0][1]["associative"], True)
            self.assertFalse(resp["result"]["isError"])
            body = resp["result"]["structuredContent"]
            self.assertTrue(body["success"])
            self.assertTrue(body["verified"])
        unverified = {"operation_id": "op-proj-unverified", "state": "SUCCEEDED",
                      "result": {"verified": False}}
        with patch.object(self.server._bridge, "call", return_value=unverified):
            resp = self._call("nx_edit_sketch_projection", self._projection("op-proj-unverified"), req_id=12)
            self.assertTrue(resp["result"]["isError"])
            body = resp["result"]["structuredContent"]
            self.assertFalse(body["verified"])
            self.assertFalse(body["success"])
            self.assertEqual(body["error"]["code"], "OPERATION_UNVERIFIED")
        failure = {"operation_id": "op-proj-2", "state": "FAILED",
                   "error": {"code": "PROJECTION_VERIFY_FAILED", "message": "rolled back"}}
        with patch.object(self.server._bridge, "call", return_value=failure):
            resp = self._call("nx_edit_sketch_projection", self._projection("op-proj-2", associative=False), req_id=11)
            self.assertTrue(resp["result"]["isError"])
            self.assertEqual(resp["result"]["structuredContent"]["error"]["code"], "PROJECTION_VERIFY_FAILED")

    def test_unknown_outcome_halts_projection_writes(self) -> None:
        failure = BridgeFailure("TIMEOUT", "timed out", outcome_unknown=True)
        with patch.object(self.server._bridge, "call", side_effect=failure) as call:
            resp = self._call("nx_edit_sketch_projection", self._projection("op-unk-1"), req_id=20)
            body = resp["result"]["structuredContent"]
            self.assertTrue(body["outcome_unknown"])
            self.assertEqual(body["state"], "UNKNOWN")
            blocked = self._call("nx_edit_sketch_projection", self._projection("op-unk-2"), req_id=21)
            self.assertTrue(blocked["result"]["isError"])
            self.assertEqual(blocked["result"]["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")
            call.assert_called_once()
        caps = self._caps()
        self.assertFalse(caps["model_sketch_projection_write_enabled"])
        self.assertFalse(caps["model_native_geometry_support"]["sketch_projection"]["write_enabled"])
        self.assertTrue(caps["writes_halted"])
        with patch.object(self.server._bridge, "call", return_value=self._status(True)):
            bridge_status = self._call("nx_bridge_status", {}, req_id=23)["result"]["structuredContent"]
        self.assertFalse(bridge_status["model_sketch_projection_write_enabled"])
        self.assertTrue(bridge_status["writes_halted"])
        self.assertEqual(bridge_status["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")

    def test_bridge_unknown_state_and_get_operation_wrapping(self) -> None:
        unknown_payload = {
            "operation_id": "op-proj-unk-bridge",
            "kind": "edit_sketch_projection",
            "state": "UNKNOWN",
            "writes_halted": True,
            "error": {"code": "UNDO_CLEANUP_UNKNOWN", "message": "undo mark cleanup failed"},
            "result": {"verified": False, "mutation_state": "UNKNOWN"},
        }
        with patch.object(self.server._bridge, "call", return_value=unknown_payload):
            resp = self._call("nx_edit_sketch_projection", self._projection("op-proj-unk-bridge"), req_id=30)
            self.assertFalse(resp["result"]["isError"])
            body = resp["result"]["structuredContent"]
            self.assertTrue(body["outcome_unknown"])
            self.assertEqual(body["state"], "UNKNOWN")
            self.assertEqual(body["next_action"], "nx_get_operation")
            self.assertFalse(body["verified"])
            self.assertFalse(body["success"])

        # Bridge UNKNOWN must also trigger local client write halt for subsequent writes.
        blocked = self._call("nx_edit_sketch_projection", self._projection("op-proj-after-unk"), req_id=32)
        self.assertTrue(blocked["result"]["isError"])
        self.assertEqual(blocked["result"]["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")

        op_query = {
            "operation_id": "op-proj-unk-bridge",
            "kind": "edit_sketch_projection",
            "state": "UNKNOWN",
            "writes_halted": True,
            "error": {"code": "UNDO_CLEANUP_UNKNOWN", "message": "undo mark cleanup failed"},
            "result": {"verified": False, "mutation_state": "UNKNOWN"},
        }
        with patch.object(self.server._bridge, "call", return_value=op_query):
            qresp = self._call("nx_get_operation", {"operation_id": "op-proj-unk-bridge"}, req_id=31)
            qbody = qresp["result"]["structuredContent"]
            self.assertEqual(qbody["state"], "UNKNOWN")
            self.assertTrue(qbody["outcome_unknown"])


if __name__ == "__main__":
    unittest.main()
