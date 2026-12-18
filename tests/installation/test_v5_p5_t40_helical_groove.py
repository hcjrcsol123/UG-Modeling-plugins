"""Offline V5 P5 T40 nx_prepare_helical_groove contract, capabilities, and write-halt tests."""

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


TOOL = "nx_prepare_helical_groove"
OP = "operation.prepare_helical_groove"
ADAPTER = "model_helical_adapter_available"
WRITE = "model_helical_write_enabled"
NATIVE = "model_native_geometry_support"
FAMILIES = {"UG11": ("11.0.0.33", "ug11_direct"), "NX2506": ("2506.0.0.0", "native_model")}

VALID_GROOVE = {
    "operation_id": "groove-1",
    "ownership_id": "owner-1",
    "binding_epoch": 1,
    "revision_id": "2",
    "target_body_id": "BODY_1",
    "axis": "Z",
    "axis_origin_mm": [0.0, 0.0, 0.0],
    "start_mm": 0.0,
    "length_mm": 12.0,
    "handedness": "right",
    "lead_mm": 6.0,
    "root_diameter_mm": 16.0,
    "reference_diameter_mm": 18.0,
    "outer_diameter_mm": 20.0,
    "space_width_mm": 2.0,
    "flank_angle_deg": 30.0,
    "phase_deg": 0.0,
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


class Ug11P5T40HelicalGrooveTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p5-t40-")
        self.addCleanup(self._temp.cleanup)

    def server(self, family: str = "UG11") -> McpServer:
        base = Path(self._temp.name) / family
        server = McpServer(BridgeConfig(
            pipe_name=f"{family}-t40-offline",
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
                "clientInfo": {"name": "t40", "version": "1"},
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
        self.assertEqual(native["helical_groove_status"], "nx_prepare_helical_groove is supported")
        groove = native["helical_groove"]
        nx = caps(self.server("NX2506"), status("NX2506"))[NATIVE]["helical_groove"]
        self.assertEqual({key: groove[key] for key in nx}, nx)
        self.assertTrue(groove["write_enabled"])
        self.assertEqual(groove["prepare_operation"], OP)
        self.assertEqual(groove["samples_per_turn"], 96)
        self.assertEqual(groove["maximum_length_to_lead_ratio"], 50)
        self.assertIn("three-guide", groove["ug11_native_construction"])
        self.assertIn("explicit target subtraction", groove["ug11_native_construction"])
        self.assertIn("nx_verify_part", groove["execution"]["verify"])
        self.assertIn("nx_save_copy", groove["execution"]["save_copy"])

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
                self.assertNotIn("helical_groove", native)
                self.assertNotIn("helical_groove_status", native)

    def test_ug11_write_gates_preserve_adapter_visibility(self) -> None:
        server = self.server()
        for override in ({WRITE: False}, {"ownership_state": "HUMAN_OWNED"},
                         {"model_write_enabled": False}, {"writes_halted": True}):
            with self.subTest(override=override):
                report = caps(server, status(**override))
                self.assertIn(OP, report["available_operations"])
                self.assertTrue(report[ADAPTER])
                self.assertFalse(report[WRITE])
                self.assertFalse(report[NATIVE]["helical_groove"]["write_enabled"])

    def test_valid_groove_dispatch_at_length_and_phase_limits(self) -> None:
        for family in FAMILIES:
            server = self.server(family)
            for phase, hand in ((-360, "left"), (360, "right")):
                args = dict(VALID_GROOVE, length_mm=300, phase_deg=phase, handedness=hand)
                with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as send:
                    reply = call(server, TOOL, args)["result"]
                    send.assert_called_once_with(OP, args)
                    self.assertEqual(reply["structuredContent"]["state"], "QUEUED")
                    self.assertFalse(server._unknown_operation_ids)

    def test_invalid_arguments_return_32602_before_dispatch(self) -> None:
        cases = {
            f"missing_{field}": {k: v for k, v in VALID_GROOVE.items() if k != field}
            for field in VALID_GROOVE
        }
        cases.update(
            extra_direction=dict(VALID_GROOVE, direction="negative"),
            invalid_axis=dict(VALID_GROOVE, axis="W"),
            invalid_hand=dict(VALID_GROOVE, handedness="clockwise"),
            over_50_turns=dict(VALID_GROOVE, length_mm=300.1),
            root_equals_reference=dict(VALID_GROOVE, root_diameter_mm=18),
            outer_below_reference=dict(VALID_GROOVE, outer_diameter_mm=17),
            outer_equals_reference=dict(VALID_GROOVE, outer_diameter_mm=18),
            zero_angle=dict(VALID_GROOVE, flank_angle_deg=0),
            angle_at_limit=dict(VALID_GROOVE, flank_angle_deg=45),
            phase_low=dict(VALID_GROOVE, phase_deg=-361),
            phase_high=dict(VALID_GROOVE, phase_deg=361),
            negative_root_half_width=dict(VALID_GROOVE, space_width_mm=1),
            overlapping_turns=dict(VALID_GROOVE, space_width_mm=5),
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
            {"preparation_state": "UNKNOWN_FROZEN"},
            {"state": "FAILED", "writes_halted": True},
            {"result": {"outcome_unknown": True}},
        ]
        for family in FAMILIES:
            for failure in failures:
                with self.subTest(family=family, failure=failure):
                    server = self.server(family)
                    with patch.object(server._bridge, "call", side_effect=[failure]) as send:
                        result = call(server, TOOL, VALID_GROOVE)["result"]["structuredContent"]
                        if isinstance(failure, dict):
                            self.assertEqual(result, failure)
                        else:
                            self.assertEqual(result["error"]["code"], failure.code)
                        blocked = call(server, TOOL, dict(VALID_GROOVE, operation_id="groove-2"), 3)["result"]
                        self.assertTrue(blocked["isError"])
                        self.assertEqual(blocked["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")
                        send.assert_called_once_with(OP, VALID_GROOVE)
                    report = caps(server, status(family))
                    self.assertEqual(report["unknown_operation_ids"], ["groove-1"])
                    self.assertTrue(report["writes_halted"])
                    self.assertEqual(report["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
                    self.assertFalse(report[WRITE])
                    if family == "UG11":
                        self.assertFalse(report[NATIVE]["helical_groove"]["write_enabled"])


if __name__ == "__main__":
    unittest.main()
