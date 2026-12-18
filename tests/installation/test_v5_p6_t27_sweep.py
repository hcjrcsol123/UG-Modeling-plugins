"""Offline V5 P6 T27 nx_prepare_sweep contract, capabilities, and write-halt tests."""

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


TOOL = "nx_prepare_sweep"
OP = "operation.prepare_sweep"
ADAPTER = "model_sweep_adapter_available"
WRITE = "model_sweep_write_enabled"
NATIVE = "model_native_geometry_support"
FAMILIES = {"UG11": ("11.0.0.33", "ug11_direct"), "NX2506": ("2506.0.0.0", "native_model")}

SWEEP = {
    "operation_id": "sweep-1",
    "ownership_id": "owner-1",
    "binding_epoch": 1,
    "revision_id": "2",
    "sketch_id": "SKETCH_000",
    "path_curve_ids": ["LINE_1"],
    "profile_output": "solid",
    "orientation_mode": "transport",
    "twist_angle_deg": 0,
}
TWIST = dict(SWEEP, profile_output="sheet", orientation_mode="linear_twist", twist_angle_deg=90)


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


class Ug11P6T27SweepTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p6-t27-")
        self.addCleanup(self._temp.cleanup)

    def server(self, family: str = "UG11") -> McpServer:
        base = Path(self._temp.name) / family
        server = McpServer(BridgeConfig(
            pipe_name=f"{family}-t27-offline",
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
                "clientInfo": {"name": "t27", "version": "1"},
            },
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server

    def test_ug11_direct_tool_and_native_support(self) -> None:
        self.assertIn(TOOL, _UG11_DIRECT_TOOLS)
        report = caps(self.server(), status())
        self.assertTrue(report[ADAPTER])
        self.assertTrue(report[WRITE])
        native = report[NATIVE]
        self.assertIn(OP, report["available_operations"])
        self.assertIn(OP, native["prepare_operations"])
        self.assertIn("operation.execute_plan", report["available_operations"])
        self.assertIn("operation.verify_part", report["available_operations"])
        sweep = native["sweep"]
        nx = caps(self.server("NX2506"), status("NX2506"))[NATIVE]["sweep"]
        self.assertEqual(set(sweep), set(nx) | {"execution"})
        self.assertEqual({key: sweep[key] for key in nx}, nx)
        self.assertEqual(sweep["prepare_operation"], OP)
        self.assertIn("nx_execute_plan", sweep["execution"]["prepare"])
        self.assertIn("nx_verify_part", sweep["execution"]["verify"])
        self.assertIn("nx_get_operation", sweep["execution"]["unknown_outcome"])

    def test_ug11_journal_validates_locally(self) -> None:
        self.assertIn("nx_run_journal", _UG11_DIRECT_TOOLS)
        server = self.server()
        with patch.object(server._bridge, "call") as send:
            self.assertEqual(call(server, "nx_run_journal", {})["error"]["code"], -32602)
            send.assert_not_called()

    def test_ug11_exposure_requires_direct_takeover_and_adapter(self) -> None:
        server = self.server()
        for override in (
            {"model_adapter_scope": "transport_only"},
            {"model_takeover_available": False},
            {ADAPTER: False, "model_hole_adapter_available": True},
        ):
            with self.subTest(override=override):
                report = caps(server, status(**override))
                self.assertFalse(report[ADAPTER])
                self.assertFalse(report[WRITE])
                self.assertNotIn(OP, report["available_operations"])
                native = report.get(NATIVE, {})
                self.assertNotIn(OP, native.get("prepare_operations", []))
                self.assertNotIn("sweep", native)

    def test_ug11_write_gates_preserve_adapter_visibility(self) -> None:
        server = self.server()
        for override in ({WRITE: False}, {"ownership_state": "HUMAN_OWNED"},
                         {"model_write_enabled": False}, {"writes_halted": True}):
            with self.subTest(override=override):
                report = caps(server, status(**override))
                self.assertIn(OP, report["available_operations"])
                self.assertTrue(report[ADAPTER])
                self.assertFalse(report[WRITE])
                self.assertFalse(report[NATIVE]["sweep"]["write_enabled"])

    def test_valid_sweep_dispatch(self) -> None:
        cases = (SWEEP, TWIST, dict(TWIST, twist_angle_deg=-90,
                                    path_curve_ids=[f"LINE_{i}" for i in range(32)]))
        for family in FAMILIES:
            server = self.server(family)
            for args in cases:
                with self.subTest(family=family, twist=args["twist_angle_deg"]):
                    with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as send:
                        reply = call(server, TOOL, args)["result"]
                        send.assert_called_once_with(OP, args)
                        self.assertEqual(reply["structuredContent"]["state"], "QUEUED")
                        self.assertFalse(server._unknown_operation_ids)

    def test_invalid_arguments_return_32602_before_dispatch(self) -> None:
        cases = {
            "empty": dict(SWEEP, path_curve_ids=[]),
            "too_many": dict(SWEEP, path_curve_ids=[f"LINE_{i}" for i in range(33)]),
            "duplicate": dict(SWEEP, path_curve_ids=["LINE_1", "LINE_1"]),
            "non_string": dict(SWEEP, path_curve_ids=[1]),
            "profile": dict(SWEEP, profile_output="wire"),
            "orientation": dict(SWEEP, orientation_mode="fixed"),
            "transport_twist": dict(SWEEP, twist_angle_deg=1),
            "extra": dict(SWEEP, extra=True),
        }
        for angle in (-91, 91, True, float("nan"), float("inf")):
            cases[f"twist_{angle}"] = dict(TWIST, twist_angle_deg=angle)
        for family in FAMILIES:
            server = self.server(family)
            with patch.object(server._bridge, "call") as send:
                for label, args in cases.items():
                    with self.subTest(family=family, case=label):
                        self.assertEqual(call(server, TOOL, args)["error"]["code"], -32602)
                send.assert_not_called()

    def test_uncertain_outcome_latches_id_and_blocks_next_prepare(self) -> None:
        failures = [
            BridgeFailure("BRIDGE_TIMEOUT", "timeout", outcome_unknown=True),
            {"state": "UNKNOWN"},
            {"state": "UNKNOWN_FROZEN"},
            {"preparation_state": "UNKNOWN"},
            {"preparation_state": "UNKNOWN_FROZEN"},
            {"outcome_unknown": True},
            {"state": "FAILED", "writes_halted": True},
            {"result": {"outcome_unknown": True}},
        ]
        for family in FAMILIES:
            for failure in failures:
                with self.subTest(family=family, failure=failure):
                    server = self.server(family)
                    with patch.object(server._bridge, "call", side_effect=[failure]) as send:
                        result = call(server, TOOL, SWEEP)["result"]["structuredContent"]
                        if isinstance(failure, dict):
                            self.assertEqual(result, failure)
                        else:
                            self.assertEqual(result["error"]["code"], failure.code)
                        blocked = call(server, TOOL, dict(SWEEP, operation_id="sweep-2"), 3)["result"]
                        self.assertTrue(blocked["isError"])
                        self.assertEqual(blocked["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")
                        send.assert_called_once_with(OP, SWEEP)
                    report = caps(server, status(family))
                    self.assertEqual(report["unknown_operation_ids"], ["sweep-1"])
                    self.assertTrue(report["writes_halted"])
                    self.assertEqual(report["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
                    self.assertFalse(report[WRITE])
                    if family == "UG11":
                        self.assertFalse(report[NATIVE]["sweep"]["write_enabled"])


if __name__ == "__main__":
    unittest.main()
