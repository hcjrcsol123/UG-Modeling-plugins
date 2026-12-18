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
from nx_sketch_mcp.server import McpServer, TOOLS, _UG11_DIRECT_TOOLS


PREPARE_TOOL = "nx_prepare_sketch_reference_conversion"
EDIT_TOOL = "nx_edit_sketch_reference_conversion"
EDIT_OPERATION = "operation.edit_sketch_reference_conversion"
WRITE_FLAG = "model_sketch_reference_conversion_write_enabled"


class Ug11P3T25SketchReferenceConversionTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p3-t25-")
        self.addCleanup(self._temp.cleanup)
        self.server = self._server("UG11", "11.0.0.33")

    def _server(self, family: str, version: str) -> McpServer:
        base = Path(self._temp.name) / family
        server = McpServer(BridgeConfig(
            pipe_name=f"{family}-p3-t25-test",
            token_file=base / "bridge.token",
            helper_path=base / "M2JsonlHelper.exe",
            launch=LaunchConfig(
                nx_executable=base / "NXBIN" / "ugraf.exe",
                startup_directory=base / "startup",
                bridge_family=family,
                nxopen_version=version,
            ),
        ))
        self.addCleanup(server.close)
        server.handle_message({
            "jsonrpc": "2.0", "id": 1, "method": "initialize",
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t25", "version": "1"}},
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server

    def _call(self, name: str, arguments: dict, req_id: int = 2) -> dict:
        return self.server.handle_message({
            "jsonrpc": "2.0", "id": req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def _conversion(self, operation_id: str, target_state: str = "reference") -> dict:
        return {
            "operation_id": operation_id, "ownership_id": "owner-1", "binding_epoch": 1,
            "revision_id": "2", "sketch_id": "SKETCH_000",
            "object_ids": ["LINE_1", "ARC_2", "DIM_3"], "target_state": target_state,
        }

    def _status(self) -> dict:
        return {
            "ownership_state": "AI_OWNED", "model_adapter_scope": "ug11_direct",
            "model_takeover_available": True, "model_feature_plan_adapter_available": True,
            "model_sketch_reference_conversion_adapter_available": True, WRITE_FLAG: True,
            "model_read_available": True, "model_write_enabled": True,
            "writes_halted": False, "write_halt_reason": None,
        }

    def _caps(self, status: dict) -> dict:
        with patch.object(self.server._bridge, "call", return_value=status):
            return self._call("nx_get_capabilities", {})["result"]["structuredContent"]

    def test_conversion_capabilities_and_write_gates(self) -> None:
        self.assertIn("nx_prepare_sketch_reference_conversion", _UG11_DIRECT_TOOLS)
        self.assertIn(EDIT_TOOL, _UG11_DIRECT_TOOLS)
        cases = [
            ({"ownership_state": "HUMAN_OWNED", "model_read_available": False}, False),
            ({}, True),
            ({WRITE_FLAG: False}, False),
            ({"model_write_enabled": False}, False),
            ({"writes_halted": True}, False),
        ]
        for overrides, expected in cases:
            with self.subTest(overrides=overrides):
                caps = self._caps({**self._status(), **overrides})
                self.assertIn(EDIT_OPERATION, caps["available_operations"])
                self.assertIs(caps[WRITE_FLAG], expected)
                support = caps["model_native_geometry_support"]["sketch_reference_conversion"]
                self.assertEqual(support["edit_operation"], EDIT_OPERATION)
                self.assertIs(support["write_enabled"], expected)

        status = self._status()
        del status[WRITE_FLAG]
        self.assertFalse(self._caps(status)[WRITE_FLAG])
        caps = self._caps({**self._status(), "model_sketch_reference_conversion_adapter_available": False})
        self.assertNotIn(EDIT_OPERATION, caps["available_operations"])
        self.assertFalse(caps[WRITE_FLAG])

    def test_ug11_solver_and_execution_contract(self) -> None:
        caps = self._caps({**self._status(), "model_sketch_projection_adapter_available": True})
        native = caps["model_native_geometry_support"]
        support = native["sketch_reference_conversion"]
        self.assertEqual(support["execution"], native["sketch_projection"]["execution"])
        self.assertEqual(support["execution"]["success_requires"], "state=SUCCEEDED and verified=true")
        self.assertIn("cached Sketch.GetStatus", support["solver_state"])
        description = next(tool["description"] for tool in TOOLS if tool["name"] == EDIT_TOOL)
        for contract in (support["solver_state"], description):
            self.assertNotIn("Sketch.Update()", contract)
            self.assertRegex(contract, r"ConvertToFromReferenceBuilder\.Commit\(\).*Sketch\.GetStatus.*"
                                       r"atomic rollback before model-level deactivation.*UpdateLevel\.Model.*"
                                       r"UpdateManager\.DoUpdate.*Sketch\.GetStatus")
            self.assertIn("UG11 lacks Sketch.CalculateStatus, SketchWorkRegionBuilder, and FindMovableObjects", contract)

    def test_edit_dispatches_exact_payload_and_requires_verification(self) -> None:
        for target in ("reference", "active"):
            with self.subTest(target=target):
                req = self._conversion(f"op-{target}", target)
                ok = {"operation_id": req["operation_id"], "state": "SUCCEEDED",
                      "result": {"verified": True, "revision_id": "3"}}
                with patch.object(self.server._bridge, "call", return_value=ok) as call:
                    result = self._call(EDIT_TOOL, req)["result"]
                    call.assert_called_once_with(EDIT_OPERATION, self._conversion(f"op-{target}", target))
                self.assertFalse(result["isError"])
                body = result["structuredContent"]
                self.assertEqual(body["state"], "SUCCEEDED")
                self.assertTrue(body["success"])
                self.assertTrue(body["verified"])

        unverified = {"operation_id": "op-unverified", "state": "SUCCEEDED", "result": {"verified": False}}
        with patch.object(self.server._bridge, "call", return_value=unverified):
            result = self._call(EDIT_TOOL, self._conversion("op-unverified"))["result"]
        self.assertTrue(result["isError"])
        body = result["structuredContent"]
        self.assertFalse(body["success"])
        self.assertFalse(body["verified"])
        self.assertEqual(body["error"]["code"], "OPERATION_UNVERIFIED")

    def test_invalid_edit_is_rejected_before_dispatch(self) -> None:
        with patch.object(self.server._bridge, "call") as call:
            for invalid in ({"object_ids": ["LINE_1", "LINE_1"]}, {"target_state": "driving"}):
                resp = self._call(EDIT_TOOL, {**self._conversion("op-invalid"), **invalid})
                self.assertEqual(resp["error"]["code"], -32602)
            call.assert_not_called()

    def test_rolled_back_failure_keeps_writes_enabled(self) -> None:
        failed = {
            "operation_id": "op-failed", "state": "FAILED", "writes_halted": False,
            "error": {"code": "ROLLED_BACK", "message": "inconsistent solver state"},
            "result": {"verified": False, "mutation_state": "ROLLED_BACK"},
        }
        with patch.object(self.server._bridge, "call", return_value=failed):
            result = self._call(EDIT_TOOL, self._conversion("op-failed", "active"))["result"]
        self.assertTrue(result["isError"])
        body = result["structuredContent"]
        self.assertEqual(body["state"], "FAILED")
        self.assertEqual(body["error"]["code"], "ROLLED_BACK")
        self.assertFalse(body["outcome_unknown"])
        caps = self._caps(self._status())
        self.assertFalse(caps["writes_halted"])
        self.assertTrue(caps[WRITE_FLAG])
        req = self._conversion("op-next")
        with patch.object(self.server._bridge, "call", return_value={"state": "QUEUED"}) as call:
            self._call(EDIT_TOOL, req)
            call.assert_called_once_with(EDIT_OPERATION, req)

    def _assert_unknown_and_halted(self, result: dict, operation_id: str, code: str) -> None:
        self.assertFalse(result["isError"])
        body = result["structuredContent"]
        self.assertEqual(body["operation_id"], operation_id)
        self.assertEqual(body["state"], "UNKNOWN")
        self.assertTrue(body["outcome_unknown"])
        self.assertFalse(body["success"])
        self.assertEqual(body["next_action"], "nx_get_operation")
        self.assertEqual(body["error"]["code"], code)
        self._assert_writes_halted(operation_id)

    def _assert_writes_halted(self, operation_id: str) -> None:
        with patch.object(self.server._bridge, "call", return_value=self._status()):
            caps = self._call("nx_get_capabilities", {}, req_id=3)["result"]["structuredContent"]
            status = self._call("nx_bridge_status", {}, req_id=4)["result"]["structuredContent"]
        self.assertEqual(status["unknown_operation_ids"], [operation_id])
        for report in (caps, status):
            self.assertTrue(report["writes_halted"])
            self.assertEqual(report["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
            self.assertFalse(report[WRITE_FLAG])
        self.assertFalse(caps["model_native_geometry_support"]["sketch_reference_conversion"]["write_enabled"])
        for tool in (PREPARE_TOOL, EDIT_TOOL):
            with self.subTest(tool=tool), patch.object(self.server._bridge, "call") as call:
                blocked = self._call(tool, self._conversion("op-blocked"), req_id=5)["result"]
                call.assert_not_called()
                self.assertTrue(blocked["isError"])
                self.assertEqual(blocked["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")

    def test_prepare_bridge_failure_with_unknown_outcome_halts_writes(self) -> None:
        req = self._conversion("prepare-timeout")
        failure = BridgeFailure("TIMEOUT", "timed out", outcome_unknown=True)
        with patch.object(self.server._bridge, "call", side_effect=failure) as call:
            result = self._call(PREPARE_TOOL, req)["result"]
            call.assert_called_once_with("operation.prepare_sketch_reference_conversion", req)
        self.assertTrue(result["isError"])
        self.assertEqual(result["structuredContent"]["error"]["code"], "TIMEOUT")
        self._assert_writes_halted(req["operation_id"])

    def test_prepare_unknown_state_halts_writes(self) -> None:
        req = self._conversion("prepare-unknown")
        unknown = {"state": "UNKNOWN"}
        with patch.object(self.server._bridge, "call", return_value=unknown) as call:
            result = self._call(PREPARE_TOOL, req)["result"]
            call.assert_called_once_with("operation.prepare_sketch_reference_conversion", req)
        self.assertEqual(result["structuredContent"], unknown)
        self._assert_writes_halted(req["operation_id"])

    def test_bridge_failure_with_unknown_outcome_halts_writes(self) -> None:
        req = self._conversion("op-timeout")
        failure = BridgeFailure("TIMEOUT", "timed out", outcome_unknown=True)
        with patch.object(self.server._bridge, "call", side_effect=failure) as call:
            result = self._call(EDIT_TOOL, req)["result"]
            call.assert_called_once_with(EDIT_OPERATION, req)
        self._assert_unknown_and_halted(result, "op-timeout", "TIMEOUT")

    def test_bridge_unknown_state_halts_writes(self) -> None:
        unknown = {
            "operation_id": "op-unknown", "kind": "edit_sketch_reference_conversion",
            "state": "UNKNOWN", "writes_halted": True,
            "error": {"code": "UNDO_CLEANUP_UNKNOWN", "message": "undo mark cleanup failed"},
            "result": {"verified": False, "mutation_state": "UNKNOWN"},
        }
        with patch.object(self.server._bridge, "call", return_value=unknown) as call:
            result = self._call(EDIT_TOOL, self._conversion("op-unknown"))["result"]
            call.assert_called_once()
        self.assertIs(result["structuredContent"]["verified"], False)
        self._assert_unknown_and_halted(result, "op-unknown", "UNDO_CLEANUP_UNKNOWN")

    def test_get_operation_wraps_unknown_and_halts_writes(self) -> None:
        for kind in ("execute_edit_sketch_reference_conversion", "edit_sketch_reference_conversion"):
            with self.subTest(kind=kind):
                self.server = self._server("UG11", "11.0.0.33")
                query = {"operation_id": f"op-{kind}"}
                unknown = {**query, "kind": kind, "state": "UNKNOWN"}
                with patch.object(self.server._bridge, "call", return_value=unknown) as call:
                    result = self._call("nx_get_operation", query)["result"]
                    call.assert_called_once_with("operation.get", query)
                self.assertEqual(result["structuredContent"]["operation"], unknown)
                self._assert_unknown_and_halted(result, query["operation_id"], "OPERATION_OUTCOME_UNKNOWN")

    def _get_execute_operation(self, state: str, **fields) -> dict:
        query = {"operation_id": "op-execute"}
        record = {**query, "kind": "execute_edit_sketch_reference_conversion", "state": state, **fields}
        with patch.object(self.server._bridge, "call", return_value=record) as call:
            result = self._call("nx_get_operation", query)["result"]
            call.assert_called_once_with("operation.get", query)
        self.assertEqual(result["structuredContent"]["state"], state)
        return result

    def test_get_operation_pending_requires_polling(self) -> None:
        for state in ("QUEUED", "RUNNING"):
            with self.subTest(state=state):
                result = self._get_execute_operation(state)
                self.assertFalse(result["isError"])
                body = result["structuredContent"]
                self.assertFalse(body["success"])
                self.assertFalse(body["outcome_unknown"])
                self.assertEqual(body["next_action"], "nx_get_operation")

    def test_get_operation_combined_success_requires_verification(self) -> None:
        for verified in (True, False):
            with self.subTest(verified=verified):
                result = self._get_execute_operation("SUCCEEDED", result={"combined_edit": True, "verified": verified})
                self.assertIs(result["isError"], not verified)
                body = result["structuredContent"]
                self.assertIs(body["verified"], verified)
                self.assertIs(body["success"], verified)
                if not verified:
                    self.assertEqual(body["error"]["code"], "OPERATION_UNVERIFIED")

    def test_get_operation_preserves_separate_execute_plan_success(self) -> None:
        result = self._get_execute_operation("SUCCEEDED", result={"revision_id": "3"})
        self.assertFalse(result["isError"])
        self.assertEqual(result["structuredContent"], {
            "operation_id": "op-execute", "kind": "execute_edit_sketch_reference_conversion",
            "state": "SUCCEEDED", "result": {"revision_id": "3"},
        })

    def test_get_operation_wraps_failure_and_cancellation(self) -> None:
        for state, code in (("FAILED", "ROLLED_BACK"), ("CANCELLED", "OPERATION_CANCELLED")):
            with self.subTest(state=state):
                fields = {"error": {"code": code, "message": "inconsistent solver state"}} if state == "FAILED" else {}
                result = self._get_execute_operation(state, **fields)
                self.assertTrue(result["isError"])
                body = result["structuredContent"]
                self.assertFalse(body["success"])
                self.assertFalse(body["outcome_unknown"])
                self.assertEqual(body["error"]["code"], code)

    def test_nx2506_keeps_its_solver_capabilities(self) -> None:
        self.server = self._server("NX2506", "2506.0.0.0")
        status = {**self._status(), "model_adapter_scope": "native_model"}
        self.assertFalse(self._caps({**status, WRITE_FLAG: False})[WRITE_FLAG])
        del status[WRITE_FLAG]
        caps = self._caps(status)
        self.assertTrue(caps[WRITE_FLAG])
        self.assertIn(EDIT_OPERATION, caps["available_operations"])
        support = caps["model_native_geometry_support"]["sketch_reference_conversion"]
        self.assertEqual(support["edit_operation"], EDIT_OPERATION)
        self.assertIn("Sketch.CalculateStatus", support["solver_evaluation"])
        self.assertIn("EntireSketch", support["work_region_scope"])


if __name__ == "__main__":
    unittest.main()
