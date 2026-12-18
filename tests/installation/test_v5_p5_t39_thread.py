"""Offline V5 P5 T39 nx_prepare_thread contract, capabilities, and write-halt tests."""

from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src"))

from nx_sketch_mcp.bridge import BridgeFailure
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, _UG11_DIRECT_TOOLS


TOOL = "nx_prepare_thread"
OP = "operation.prepare_thread"
GROOVE_OP = "operation.prepare_helical_groove"
ADAPTER = "model_helical_adapter_available"
WRITE = "model_helical_write_enabled"
NATIVE = "model_native_geometry_support"
FAMILIES = {"UG11": ("11.0.0.33", "ug11_direct"), "NX2506": ("2506.0.0.0", "native_model")}

VALID_THREAD = {
    "operation_id": "thread-1",
    "ownership_id": "owner-1",
    "binding_epoch": 1,
    "revision_id": "2",
    "target_body_id": "BODY_1",
    "axis": "Z",
    "axis_origin_mm": [0.0, 0.0, 0.0],
    "start_mm": 0.0,
    "length_mm": 12.0,
    "handedness": "right",
    "direction": "positive",
    "major_diameter_mm": 10.0,
    "minor_diameter_mm": 8.376,
    "pitch_mm": 1.5,
}


def call(server: McpServer, name: str, args: dict, req_id: int = 2) -> dict:
    return server.handle_message({
        "jsonrpc": "2.0",
        "id": req_id,
        "method": "tools/call",
        "params": {"name": name, "arguments": args},
    })


def status(family: str = "UG11", **overrides) -> dict:
    base = {
        "model_adapter_scope": FAMILIES[family][1],
        "model_takeover_available": True,
        "ownership_state": "AI_OWNED",
        "model_read_available": True,
        "model_write_enabled": True,
        "writes_halted": False,
        "write_halt_reason": None,
        "active_operations": 0,
        ADAPTER: True,
        WRITE: True,
        "binding_identity": {
            "artifact_scope": "saved_independent_copy",
            "is_read_only": False,
        },
    }
    base.update(overrides)
    return base


def caps(server: McpServer, flags: dict) -> dict:
    with patch.object(server._bridge, "call", return_value=flags):
        return call(server, "nx_get_capabilities", {})["result"]["structuredContent"]


class Ug11P5T39ThreadTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p5-t39-")
        self.addCleanup(self._temp.cleanup)

    def server(self, family: str = "UG11") -> McpServer:
        base = Path(self._temp.name) / family
        server = McpServer(BridgeConfig(
            pipe_name=f"{family}-t39-offline",
            token_file=base / "bridge.token",
            helper_path=base / "M2JsonlHelper.exe",
            launch=LaunchConfig(
                nx_executable=base / "NXBIN" / "ugraf.exe",
                startup_directory=base / "startup",
                bridge_family=family,
                nxopen_version=FAMILIES[family][0],
            ),
        ))
        self.addCleanup(server.close)
        server.handle_message({
            "jsonrpc": "2.0",
            "id": 1,
            "method": "initialize",
            "params": {
                "protocolVersion": "2025-11-25",
                "capabilities": {},
                "clientInfo": {"name": "t39", "version": "1"},
            },
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server

    def test_ug11_direct_tools_allow_thread_and_helical_groove(self) -> None:
        self.assertIn(TOOL, _UG11_DIRECT_TOOLS)
        self.assertIn("nx_prepare_helical_groove", _UG11_DIRECT_TOOLS)

    def test_ug11_capabilities_expose_thread_and_helical_groove(self) -> None:
        server = self.server("UG11")
        report = caps(server, status("UG11"))
        self.assertTrue(report[ADAPTER])
        self.assertTrue(report[WRITE])
        for op in (OP, "operation.execute_plan", "operation.verify_part"):
            self.assertIn(op, report["available_operations"])
        self.assertIn(GROOVE_OP, report["available_operations"])

        native = report[NATIVE]
        self.assertIn(OP, native["prepare_operations"])
        self.assertIn(GROOVE_OP, native["prepare_operations"])
        thread_support = native["thread"]
        self.assertEqual(thread_support["operation"], OP)
        self.assertEqual(thread_support["availability_requires"], [ADAPTER, WRITE])
        self.assertEqual(thread_support["supported_profile"], "external solid, single-start, 60-degree thread")
        self.assertEqual(thread_support["axis_choices"], ["X", "Y", "Z"])
        self.assertEqual(thread_support["handedness"], ["right", "left"])
        self.assertEqual(thread_support["axis_direction"], "positive or negative selected axis")
        self.assertEqual(thread_support["maximum_length_to_pitch_ratio"], 500)
        self.assertEqual(
            thread_support["ug11_native_construction"],
            "three-guide helical spline sweep and explicit target subtraction (UG11 lacks ThreadBuilder)",
        )
        self.assertEqual(thread_support["helical_groove_status"], "nx_prepare_helical_groove is supported")

        for override in (
            {"model_adapter_scope": "transport_only"},
            {"model_takeover_available": False},
            {ADAPTER: False},
        ):
            with self.subTest(override=override):
                gated = caps(server, status("UG11", **override))
                self.assertFalse(gated[ADAPTER])
                self.assertFalse(gated[WRITE])
                self.assertNotIn(OP, gated["available_operations"])
                self.assertNotIn("thread", gated.get(NATIVE, {}))

    def test_valid_prepare_thread_dispatches_and_schema_rejections_return_32602(self) -> None:
        for family in FAMILIES:
            server = self.server(family)
            with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as send:
                reply = call(server, TOOL, VALID_THREAD)["result"]
                send.assert_called_once_with(OP, VALID_THREAD)
            self.assertFalse(reply["isError"])
            self.assertEqual(reply["structuredContent"]["state"], "QUEUED")

        invalid_cases: dict[str, dict] = {
            "missing_pitch": {k: v for k, v in VALID_THREAD.items() if k != "pitch_mm"},
            "extra_field": {**VALID_THREAD, "extra": True},
            "minor_equal_major": {**VALID_THREAD, "minor_diameter_mm": VALID_THREAD["major_diameter_mm"]},
            "minor_greater_major": {**VALID_THREAD, "minor_diameter_mm": 12.0},
            "length_pitch_ratio_over_500": {**VALID_THREAD, "length_mm": 750.1, "pitch_mm": 1.5},
            "invalid_axis": {**VALID_THREAD, "axis": "W"},
            "invalid_direction": {**VALID_THREAD, "direction": "up"},
            "invalid_handedness": {**VALID_THREAD, "handedness": "clockwise"},
        }
        for family in FAMILIES:
            server = self.server(family)
            with patch.object(server._bridge, "call") as send:
                for label, args in invalid_cases.items():
                    with self.subTest(family=family, case=label):
                        resp = call(server, TOOL, args)
                        self.assertEqual(resp["error"]["code"], -32602)
                send.assert_not_called()

    def test_uncertain_results_and_write_halt_latch_subsequent_thread_writes(self) -> None:
        failures = [
            BridgeFailure("ROLLBACK_UNVERIFIED", "rollback unverified", outcome_unknown=False),
            BridgeFailure("OPERATION_FAILED", "write halt reported", outcome_unknown=False, details={"writes_halted": True}),
            BridgeFailure("OPERATION_FAILED", "uncertain outcome reported", outcome_unknown=False, details={"outcome_unknown": True}),
            BridgeFailure("BRIDGE_TIMEOUT", "timeout", outcome_unknown=True),
            {"state": "FAILED", "writes_halted": True},
        ]
        for family in FAMILIES:
            for failure in failures:
                with self.subTest(family=family, failure=failure):
                    server = self.server(family)
                    with patch.object(server._bridge, "call", side_effect=[failure]) as send:
                        response = call(server, TOOL, VALID_THREAD)["result"]["structuredContent"]
                        send.assert_called_once_with(OP, VALID_THREAD)
                        if isinstance(failure, dict):
                            self.assertEqual(response, failure)
                        else:
                            self.assertEqual(response["error"]["code"], failure.code)
                    self.assertEqual(server._unknown_operation_ids, {"thread-1"})

                    with patch.object(server._bridge, "call", return_value=status(family)):
                        caps_report = call(server, "nx_get_capabilities", {}, req_id=50)["result"]["structuredContent"]
                    self.assertTrue(caps_report["writes_halted"])
                    self.assertEqual(caps_report["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
                    self.assertFalse(caps_report[WRITE])
                    if family == "UG11":
                        self.assertFalse(caps_report[NATIVE]["thread"]["write_enabled"])

                    with patch.object(server._bridge, "call") as send:
                        blocked = call(server, TOOL, {**VALID_THREAD, "operation_id": "thread-2"}, req_id=51)["result"]
                        send.assert_not_called()
                    self.assertTrue(blocked["isError"])
                    self.assertEqual(blocked["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")


if __name__ == "__main__":
    unittest.main()
