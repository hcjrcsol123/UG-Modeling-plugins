"""Offline V5 P6 T33 nx_prepare_spatial_curve contract, capabilities, and write-halt tests."""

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


TOOL = "nx_prepare_spatial_curve"
OP = "operation.prepare_spatial_curve"
ADAPTER = "model_spatial_curve_adapter_available"
WRITE = "model_spatial_curve_write_enabled"
NATIVE = "model_native_geometry_support"
FAMILIES = {"UG11": ("11.0.0.33", "ug11_direct"), "NX2506": ("2506.0.0.0", "native_model")}

COMMON = {
    "operation_id": "curve-1",
    "ownership_id": "owner-1",
    "binding_epoch": 1,
    "revision_id": "2",
}
LINE = dict(COMMON, curve_type="line", start_mm=[0, 0, 0], end_mm=[2, 0, 0])
THREE_POINTS = dict(LINE, curve_type="arc", definition_mode="three_points", through_mm=[1, 1, 1])
CIRCLE = dict(COMMON, curve_type="circle", center_mm=[1, 2, 3], normal=[0, 1, 0],
              x_axis=[1, 0, 0], radius_mm=5)
CENTER = dict(CIRCLE, curve_type="arc", definition_mode="center", start_angle_deg=0, end_angle_deg=-90)
CURVES = {"line": LINE, "three_points": THREE_POINTS, "circle": CIRCLE, "center": CENTER}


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


class Ug11P6T33SpatialCurveTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p6-t33-")
        self.addCleanup(self._temp.cleanup)

    def server(self, family: str = "UG11") -> McpServer:
        base = Path(self._temp.name) / family
        server = McpServer(BridgeConfig(
            pipe_name=f"{family}-t33-offline",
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
                "clientInfo": {"name": "t33", "version": "1"},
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
        self.assertIn("spatial_curves", report["read_support"]["part"])
        curve = native["spatial_curve"]
        nx = caps(self.server("NX2506"), status("NX2506"))[NATIVE]["spatial_curve"]
        self.assertEqual({key: curve[key] for key in nx}, nx)
        self.assertEqual(curve["prepare_operation"], OP)
        self.assertEqual(curve["types"], ["line", "arc", "circle"])
        self.assertIn("nx_execute_plan", curve["execution"]["prepare"])
        self.assertIn("nx_verify_part", curve["execution"]["verify"])
        self.assertIn("nx_get_operation", curve["execution"]["unknown_outcome"])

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
                self.assertNotIn("spatial_curve", native)

    def test_ug11_write_gates_preserve_adapter_visibility(self) -> None:
        server = self.server()
        for override in ({WRITE: False}, {"ownership_state": "HUMAN_OWNED"},
                         {"model_write_enabled": False}, {"writes_halted": True}):
            with self.subTest(override=override):
                report = caps(server, status(**override))
                self.assertIn(OP, report["available_operations"])
                self.assertTrue(report[ADAPTER])
                self.assertFalse(report[WRITE])
                self.assertFalse(report[NATIVE]["spatial_curve"]["write_enabled"])

    def test_valid_curve_dispatch(self) -> None:
        for family in FAMILIES:
            server = self.server(family)
            for mode, args in CURVES.items():
                with self.subTest(family=family, mode=mode):
                    with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as send:
                        reply = call(server, TOOL, args)["result"]
                        send.assert_called_once_with(OP, args)
                        self.assertEqual(reply["structuredContent"]["state"], "QUEUED")
                        self.assertFalse(server._unknown_operation_ids)

    def test_invalid_arguments_return_32602_before_dispatch(self) -> None:
        cases = {}
        for mode, args in CURVES.items():
            for field in args:
                cases[f"{mode}_missing_{field}"] = {k: v for k, v in args.items() if k != field}
            cases[f"{mode}_extra"] = dict(args, extra=True)
            coord = "start_mm" if "start_mm" in args else "center_mm"
            for value in (True, float("nan"), float("inf"), 1e9 + 1, -1e9 - 1):
                cases[f"{mode}_coord_{value}"] = dict(args, **{coord: [0, value, 0]})
            if "radius_mm" in args:
                for radius in (False, float("inf"), -1, 0, 1e-6, 1e9 + 1):
                    cases[f"{mode}_radius_{radius}"] = dict(args, radius_mm=radius)
                cases[f"{mode}_normal"] = dict(args, normal=[0, 1 + 2e-9, 0])
                cases[f"{mode}_axis"] = dict(args, x_axis=[1 - 2e-9, 0, 0])
                cases[f"{mode}_nonorthogonal"] = dict(args, x_axis=[1, 2e-9, 0])
            else:
                for distance in (0, 1e-6):
                    cases[f"{mode}_endpoints_{distance}"] = dict(args, end_mm=[distance, 0, 0])
        for sweep in (True, float("nan"), 0, 1e-7, -1e-7, 360, -360, 361):
            cases[f"sweep_{sweep}"] = dict(CENTER, end_angle_deg=sweep)
        cases.update(
            line_mode=dict(LINE, definition_mode="center"),
            circle_mode=dict(CIRCLE, definition_mode="center"),
            center_with_point=dict(CENTER, through_mm=[1, 1, 1]),
            points_with_center=dict(THREE_POINTS, center_mm=[0, 0, 0]),
            invalid_mode=dict(CENTER, definition_mode="three"),
            through_at_start=dict(THREE_POINTS, through_mm=[0, 0, 0]),
            through_at_end=dict(THREE_POINTS, through_mm=[2, 0, 0]),
            collinear=dict(THREE_POINTS, through_mm=[1, 0, 0]),
            nearly_collinear=dict(THREE_POINTS, through_mm=[1, 1e-8, 0]),
        )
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
                        result = call(server, TOOL, LINE)["result"]["structuredContent"]
                        if isinstance(failure, dict):
                            self.assertEqual(result, failure)
                        else:
                            self.assertEqual(result["error"]["code"], failure.code)
                        blocked = call(server, TOOL, dict(LINE, operation_id="curve-2"), 3)["result"]
                        self.assertTrue(blocked["isError"])
                        self.assertEqual(blocked["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")
                        send.assert_called_once_with(OP, LINE)
                    report = caps(server, status(family))
                    self.assertEqual(report["unknown_operation_ids"], ["curve-1"])
                    self.assertTrue(report["writes_halted"])
                    self.assertEqual(report["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
                    self.assertFalse(report[WRITE])
                    if family == "UG11":
                        self.assertFalse(report[NATIVE]["spatial_curve"]["write_enabled"])


if __name__ == "__main__":
    unittest.main()
