"""Offline V5 P4 T36 nx_prepare_chamfer contract, capabilities, and halt tests."""

from __future__ import annotations

import json
from pathlib import Path
import queue
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "src"))

from nx_sketch_mcp.bridge import BridgeFailure, JsonlBridge
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, _UG11_DIRECT_TOOLS


PREPARE_CHAMFER = "nx_prepare_chamfer"
PREPARE_BOOLEAN = "nx_prepare_boolean"
EXECUTE_PLAN = "nx_execute_plan"
VERIFY_PART = "nx_verify_part"
SAVE_COPY = "nx_save_copy"
CHAMFER_OP = "operation.prepare_chamfer"
BOOLEAN_OP = "operation.prepare_boolean"

_SHARED_CHAMFER_SUPPORT_KEYS = (
    "prepare_operation",
    "adapter_available",
    "write_enabled",
    "edge_count",
    "geometry_scope",
    "reference_axis",
    "angle",
)


class Ug11P4T36ChamferTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p4-t36-")
        self.addCleanup(self._temp.cleanup)
        self.server = self._server("UG11", "11.0.0.33")

    def _server(self, family: str, version: str) -> McpServer:
        base = Path(self._temp.name) / family
        server = McpServer(BridgeConfig(
            pipe_name=f"{family}-p4-t36-test",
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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t36", "version": "1"}},
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server

    def _call(self, server: McpServer, name: str, arguments: dict, req_id: int = 2) -> dict:
        return server.handle_message({
            "jsonrpc": "2.0", "id": req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def _base_chamfer(self, operation_id: str = "op-chamfer-1", **extra) -> dict:
        payload = {
            "operation_id": operation_id,
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "2",
            "target_body_id": "BODY_1",
            "edge_ids": ["EDGE_1"],
            "mode": "equal_distance",
            "reference_axis": "x",
            "distance_mm": 2.5,
        }
        payload.update(extra)
        return payload

    def _execute_args(self, operation_id: str = "op-exec-1", plan_id: str = "plan-1") -> dict:
        return {
            "operation_id": operation_id,
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "plan_id": plan_id,
        }

    def _verify_args(self, operation_id: str = "op-ver-1", execute_operation_id: str = "op-exec-1") -> dict:
        return {
            "operation_id": operation_id,
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "execute_operation_id": execute_operation_id,
        }

    def _save_copy_args(self, operation_id: str = "op-save-1") -> dict:
        return {
            "operation_id": operation_id,
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "target_path": r"C:\temp\t36-out.prt",
            "reopen": True,
        }

    def _status(self, scope: str = "ug11_direct", **overrides) -> dict:
        status = {
            "ownership_state": "AI_OWNED",
            "model_adapter_scope": scope,
            "model_takeover_available": True,
            "model_face_query_adapter_available": True,
            "model_datum_plane_adapter_available": True,
            "model_feature_plan_adapter_available": True,
            "model_revolve_adapter_available": True,
            "model_revolve_write_enabled": True,
            "model_boolean_adapter_available": True,
            "model_boolean_write_enabled": True,
            "model_chamfer_adapter_available": True,
            "model_chamfer_write_enabled": True,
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
        status.update(overrides)
        return status

    def _caps(self, server: McpServer, status: dict, req_id: int = 2) -> dict:
        with patch.object(server._bridge, "call", return_value=status):
            return self._call(server, "nx_get_capabilities", {}, req_id=req_id)["result"]["structuredContent"]

    def _assert_local_write_halt(self, server: McpServer, operation_id: str, scope: str = "ug11_direct") -> None:
        status_overrides: dict[str, object] = {}
        if scope == "native_model":
            status_overrides = {
                "model_hole_adapter_available": True,
                "model_hole_write_enabled": True,
                "model_helical_adapter_available": True,
                "model_helical_write_enabled": True,
            }
        with patch.object(server._bridge, "call", return_value=self._status(scope, **status_overrides)):
            caps = self._call(server, "nx_get_capabilities", {}, req_id=50)["result"]["structuredContent"]
            status = self._call(server, "nx_bridge_status", {}, req_id=51)["result"]["structuredContent"]
        for report in (caps, status):
            self.assertTrue(report["writes_halted"])
            self.assertEqual(report["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
            self.assertFalse(report["model_write_enabled"])
            self.assertFalse(report["model_chamfer_write_enabled"])
            self.assertFalse(report["model_boolean_write_enabled"])
            self.assertFalse(report["model_revolve_write_enabled"])
            if scope == "native_model":
                self.assertFalse(report["model_hole_write_enabled"])
                self.assertFalse(report["model_helical_write_enabled"])
            self.assertEqual(report["unknown_operation_ids"], [operation_id])
        self.assertFalse(caps["model_save_copy_enabled"])
        self.assertFalse(caps["model_native_geometry_support"]["chamfer"]["write_enabled"])

        blocked_calls = [
            (PREPARE_CHAMFER, self._base_chamfer("op-blocked-chamfer")),
            (EXECUTE_PLAN, self._execute_args("op-blocked-exec")),
            (SAVE_COPY, self._save_copy_args("op-blocked-save")),
        ]
        for tool, args in blocked_calls:
            with self.subTest(blocked_tool=tool), patch.object(server._bridge, "call") as call:
                blocked = self._call(server, tool, args, req_id=52)["result"]
                call.assert_not_called()
                self.assertTrue(blocked["isError"])
                self.assertEqual(blocked["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")

    def test_ug11_direct_tools_and_capabilities_contract(self) -> None:
        required_tools = {
            PREPARE_CHAMFER,
            PREPARE_BOOLEAN,
            "nx_prepare_revolve",
            EXECUTE_PLAN,
            VERIFY_PART,
            SAVE_COPY,
            "nx_inspect_part",
            "nx_prepare_operation",
        }
        self.assertTrue(required_tools.issubset(_UG11_DIRECT_TOOLS))

        # Before takeover / adapter absent: chamfer unavailable and absent from operations/support
        before_cases = [
            (
                "transport_only",
                self._status(
                    scope="transport_only",
                    ownership_state="HUMAN_OWNED",
                    model_takeover_available=False,
                    model_chamfer_adapter_available=False,
                    model_chamfer_write_enabled=False,
                    model_boolean_adapter_available=False,
                    model_boolean_write_enabled=False,
                    model_revolve_adapter_available=False,
                    model_revolve_write_enabled=False,
                    model_feature_plan_adapter_available=False,
                    model_read_available=False,
                    model_write_enabled=False,
                ),
            ),
            (
                "takeover_unavailable",
                self._status(
                    ownership_state="HUMAN_OWNED",
                    model_takeover_available=False,
                    model_chamfer_adapter_available=True,
                    model_chamfer_write_enabled=False,
                    model_read_available=False,
                    model_write_enabled=False,
                ),
            ),
            (
                "chamfer_adapter_false",
                self._status(
                    ownership_state="HUMAN_OWNED",
                    model_chamfer_adapter_available=False,
                    model_chamfer_write_enabled=False,
                    model_read_available=False,
                    model_write_enabled=False,
                ),
            ),
        ]
        for label, status in before_cases:
            with self.subTest(case=label):
                caps = self._caps(self.server, status, req_id=10)
                self.assertFalse(caps["model_chamfer_adapter_available"])
                self.assertFalse(caps["model_chamfer_write_enabled"])
                self.assertNotIn(CHAMFER_OP, caps["available_operations"])
                native = caps.get("model_native_geometry_support")
                if native is not None:
                    self.assertNotIn(CHAMFER_OP, native["prepare_operations"])
                    self.assertNotIn("chamfer", native)

        # Pre-takeover HUMAN_OWNED with chamfer adapter loaded: adapter available, write disabled
        human_caps = self._caps(
            self.server,
            self._status(
                ownership_state="HUMAN_OWNED",
                model_read_available=False,
                model_write_enabled=False,
                model_chamfer_write_enabled=False,
            ),
            req_id=11,
        )
        self.assertTrue(human_caps["model_chamfer_adapter_available"])
        self.assertFalse(human_caps["model_chamfer_write_enabled"])
        self.assertTrue(human_caps["model_native_geometry_support"]["chamfer"]["adapter_available"])
        self.assertFalse(human_caps["model_native_geometry_support"]["chamfer"]["write_enabled"])

        # After takeover: full chamfer capabilities and NX2506 structure parity + UG11 execution/verify notes
        ug11_caps = self._caps(self.server, self._status("ug11_direct"), req_id=12)
        nx2506 = self._server("NX2506", "2506.0.0.0")
        nx2506_caps = self._caps(nx2506, self._status("native_model"), req_id=13)

        self.assertEqual(ug11_caps["bridge_family"], "UG11")
        self.assertEqual(ug11_caps["model_adapter_scope"], "ug11_direct")
        self.assertTrue(ug11_caps["model_chamfer_adapter_available"])
        self.assertTrue(ug11_caps["model_chamfer_write_enabled"])
        self.assertIn(CHAMFER_OP, ug11_caps["available_operations"])
        self.assertIn("operation.execute_plan", ug11_caps["available_operations"])
        self.assertIn("operation.verify_part", ug11_caps["available_operations"])
        self.assertIn(CHAMFER_OP, ug11_caps["model_native_geometry_support"]["prepare_operations"])

        ug11_chamfer = ug11_caps["model_native_geometry_support"]["chamfer"]
        nx2506_chamfer = nx2506_caps["model_native_geometry_support"]["chamfer"]
        for key in _SHARED_CHAMFER_SUPPORT_KEYS:
            self.assertEqual(ug11_chamfer[key], nx2506_chamfer[key], f"mismatch on chamfer.{key}")
        self.assertIn("execution", ug11_chamfer)
        self.assertIn("nx_execute_plan", ug11_chamfer["execution"]["prepare"])
        self.assertIn("nx_verify_part", ug11_chamfer["execution"]["verify"])
        self.assertIn("nx_get_operation", ug11_chamfer["execution"]["unknown_outcome"])

        # Chamfer-only vs Boolean-only vs Combined (with feature_plans=False, revolve=False)
        for datum_enabled in (False, True):
            with self.subTest(case="chamfer_only", datum_enabled=datum_enabled):
                chamfer_only = self._caps(
                    self.server,
                    self._status(
                        model_datum_plane_adapter_available=datum_enabled,
                        model_feature_plan_adapter_available=False,
                        model_revolve_adapter_available=False,
                        model_revolve_write_enabled=False,
                        model_boolean_adapter_available=False,
                        model_boolean_write_enabled=False,
                        model_chamfer_adapter_available=True,
                        model_chamfer_write_enabled=True,
                        model_parameter_edit_adapter_available=False,
                    ),
                    req_id=14,
                )
                self.assertIn(CHAMFER_OP, chamfer_only["available_operations"])
                self.assertNotIn(BOOLEAN_OP, chamfer_only["available_operations"])
                self.assertIn("operation.execute_plan", chamfer_only["available_operations"])
                self.assertIn("operation.verify_part", chamfer_only["available_operations"])
                native = chamfer_only["model_native_geometry_support"]
                self.assertEqual(native["prepare_operations"], [CHAMFER_OP])
                self.assertIn("chamfer", native)
                for key in _SHARED_CHAMFER_SUPPORT_KEYS:
                    self.assertEqual(native["chamfer"][key], nx2506_chamfer[key])
                self.assertNotIn("boolean", native)
                self.assertNotIn("sketch", native)
                self.assertNotIn("extrude", native)

            with self.subTest(case="boolean_only", datum_enabled=datum_enabled):
                boolean_only = self._caps(
                    self.server,
                    self._status(
                        model_datum_plane_adapter_available=datum_enabled,
                        model_feature_plan_adapter_available=False,
                        model_revolve_adapter_available=False,
                        model_revolve_write_enabled=False,
                        model_boolean_adapter_available=True,
                        model_boolean_write_enabled=True,
                        model_chamfer_adapter_available=False,
                        model_chamfer_write_enabled=False,
                        model_parameter_edit_adapter_available=False,
                    ),
                    req_id=15,
                )
                self.assertIn(BOOLEAN_OP, boolean_only["available_operations"])
                self.assertNotIn(CHAMFER_OP, boolean_only["available_operations"])
                self.assertIn("operation.execute_plan", boolean_only["available_operations"])
                self.assertIn("operation.verify_part", boolean_only["available_operations"])
                native = boolean_only["model_native_geometry_support"]
                self.assertEqual(native["prepare_operations"], [BOOLEAN_OP])
                self.assertIn("boolean", native)
                self.assertNotIn("chamfer", native)
                self.assertNotIn("sketch", native)
                self.assertNotIn("extrude", native)

            with self.subTest(case="boolean_and_chamfer_combined", datum_enabled=datum_enabled):
                combined = self._caps(
                    self.server,
                    self._status(
                        model_datum_plane_adapter_available=datum_enabled,
                        model_feature_plan_adapter_available=False,
                        model_revolve_adapter_available=False,
                        model_revolve_write_enabled=False,
                        model_boolean_adapter_available=True,
                        model_boolean_write_enabled=True,
                        model_chamfer_adapter_available=True,
                        model_chamfer_write_enabled=True,
                        model_parameter_edit_adapter_available=False,
                    ),
                    req_id=16,
                )
                self.assertIn(BOOLEAN_OP, combined["available_operations"])
                self.assertIn(CHAMFER_OP, combined["available_operations"])
                self.assertIn("operation.execute_plan", combined["available_operations"])
                self.assertIn("operation.verify_part", combined["available_operations"])
                native = combined["model_native_geometry_support"]
                self.assertEqual(native["prepare_operations"], [BOOLEAN_OP, CHAMFER_OP])
                self.assertIn("boolean", native)
                self.assertIn("chamfer", native)
                self.assertNotIn("sketch", native)
                self.assertNotIn("extrude", native)

        # Gating matrix for model_chamfer_write_enabled across BOTH UG11Direct and NX2506
        gating_cases = [
            ({}, True),
            ({"writes_halted": True, "write_halt_reason": "BRIDGE_HALTED"}, False),
            ({"model_write_enabled": False}, False),
            ({"model_chamfer_adapter_available": False}, False),
            ({"model_chamfer_write_enabled": False}, False),
            ({"ownership_state": "HUMAN_OWNED", "model_read_available": False}, False),
        ]
        for family_label, target_server, scope in (
            ("UG11", self.server, "ug11_direct"),
            ("NX2506", nx2506, "native_model"),
        ):
            for overrides, expected in gating_cases:
                with self.subTest(family=family_label, overrides=overrides):
                    gated = self._caps(target_server, self._status(scope, **overrides), req_id=17)
                    self.assertIs(gated["model_chamfer_write_enabled"], expected)
                    if gated["model_chamfer_adapter_available"]:
                        self.assertIs(gated["model_native_geometry_support"]["chamfer"]["write_enabled"], expected)

            for missing_key in ("model_chamfer_write_enabled", "model_chamfer_adapter_available"):
                with self.subTest(family=family_label, case=f"missing_{missing_key}"):
                    missing_flag = self._status(scope)
                    del missing_flag[missing_key]
                    gated = self._caps(target_server, missing_flag, req_id=18)
                    self.assertFalse(gated["model_chamfer_write_enabled"])
                    if missing_key == "model_chamfer_adapter_available":
                        self.assertFalse(gated["model_chamfer_adapter_available"])
                        self.assertNotIn(CHAMFER_OP, gated["available_operations"])
                        self.assertNotIn(CHAMFER_OP, gated["model_native_geometry_support"]["prepare_operations"])
                        if family_label == "UG11":
                            self.assertNotIn("chamfer", gated["model_native_geometry_support"])
                        else:
                            self.assertFalse(gated["model_native_geometry_support"]["chamfer"]["adapter_available"])
                            self.assertFalse(gated["model_native_geometry_support"]["chamfer"]["write_enabled"])
                    else:
                        self.assertFalse(gated["model_native_geometry_support"]["chamfer"]["write_enabled"])

            # Local unknown operation id halts model_chamfer_write_enabled on capabilities and status
            with self.subTest(family=family_label, case="local_unknown_halt"):
                target_server._unknown_operation_ids.add("op-local-unknown")
                try:
                    halted_caps = self._caps(target_server, self._status(scope), req_id=19)
                    self.assertFalse(halted_caps["model_chamfer_write_enabled"])
                    self.assertFalse(halted_caps["model_native_geometry_support"]["chamfer"]["write_enabled"])
                    self.assertFalse(halted_caps["model_write_enabled"])
                    self.assertTrue(halted_caps["writes_halted"])
                    self.assertEqual(halted_caps["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
                    self.assertEqual(halted_caps["unknown_operation_ids"], ["op-local-unknown"])
                    with patch.object(target_server._bridge, "call", return_value=self._status(scope)):
                        halted_status = self._call(target_server, "nx_bridge_status", {}, req_id=20)["result"]["structuredContent"]
                    self.assertFalse(halted_status["model_chamfer_write_enabled"])
                    self.assertTrue(halted_status["writes_halted"])
                    with patch.object(target_server._bridge, "call") as call:
                        blocked = self._call(target_server, PREPARE_CHAMFER, self._base_chamfer("op-halt-blocked"), req_id=21)["result"]
                        call.assert_not_called()
                        self.assertTrue(blocked["isError"])
                        self.assertEqual(blocked["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")
                finally:
                    target_server._unknown_operation_ids.discard("op-local-unknown")

    def test_valid_prepare_chamfer_dispatch_both_families(self) -> None:
        max_id = "E" * 4096
        max_op = "O" * 128
        cases = [
            (
                "equal_distance_x",
                self._base_chamfer("op-ch-eq-x", mode="equal_distance", reference_axis="x", distance_mm=3),
            ),
            (
                "equal_distance_y",
                self._base_chamfer("op-ch-eq-y", mode="equal_distance", reference_axis="y", distance_mm=2.5),
            ),
            (
                "two_distances_z",
                {
                    "operation_id": "op-ch-two-z",
                    "ownership_id": "owner-1",
                    "binding_epoch": 1,
                    "revision_id": "2",
                    "target_body_id": "BODY_1",
                    "edge_ids": ["EDGE_7"],
                    "mode": "two_distances",
                    "reference_axis": "z",
                    "distance_mm": 2.0,
                    "second_distance_mm": 4.5,
                },
            ),
            (
                "distance_angle_x",
                {
                    "operation_id": "op-ch-ang-x",
                    "ownership_id": "owner-1",
                    "binding_epoch": 1,
                    "revision_id": "2",
                    "target_body_id": "BODY_1",
                    "edge_ids": ["EDGE_3"],
                    "mode": "distance_angle",
                    "reference_axis": "x",
                    "distance_mm": 3.0,
                    "angle_deg": 35.0,
                },
            ),
            (
                "max_length_bounds",
                {
                    "operation_id": max_op,
                    "ownership_id": "W" * 128,
                    "binding_epoch": 1,
                    "revision_id": "R" * 128,
                    "target_body_id": "B" * 4096,
                    "edge_ids": [max_id],
                    "mode": "distance_angle",
                    "reference_axis": "y",
                    "distance_mm": 0.5,
                    "angle_deg": 89.5,
                },
            ),
        ]

        for family, version in (("UG11", "11.0.0.33"), ("NX2506", "2506.0.0.0")):
            server = self._server(family, version)
            for idx, (label, args) in enumerate(cases, start=10):
                with self.subTest(family=family, case=label):
                    with patch.object(
                        server._bridge,
                        "call",
                        side_effect=lambda cmd, req: {"operation_id": req["operation_id"], "state": "QUEUED", "command": cmd},
                    ) as call:
                        resp = self._call(server, PREPARE_CHAMFER, args, req_id=idx)
                        call.assert_called_once_with(CHAMFER_OP, args)
                    self.assertNotIn("error", resp)
                    self.assertFalse(resp["result"]["isError"])
                    self.assertEqual(resp["result"]["structuredContent"]["command"], CHAMFER_OP)

    def test_invalid_prepare_chamfer_rejected_before_dispatch(self) -> None:
        invalid_cases: list[tuple[str, dict]] = []

        for required_key in (
            "operation_id",
            "ownership_id",
            "binding_epoch",
            "revision_id",
            "target_body_id",
            "edge_ids",
            "mode",
            "reference_axis",
            "distance_mm",
        ):
            payload = self._base_chamfer(f"op-missing-{required_key}")
            payload.pop(required_key)
            invalid_cases.append((f"missing_{required_key}", payload))

        invalid_cases.extend([
            ("extra_unknown_key", self._base_chamfer(unknown_field=True)),
            ("extra_radius_mm", self._base_chamfer(radius_mm=1.0)),
            ("invalid_mode_chamfer", self._base_chamfer(mode="chamfer")),
            ("invalid_mode_upper", self._base_chamfer(mode="EQUAL_DISTANCE")),
            ("invalid_mode_empty", self._base_chamfer(mode="")),
            ("invalid_mode_blank", self._base_chamfer(mode="   ")),
            ("invalid_mode_int", self._base_chamfer(mode=1)),
            ("invalid_mode_none", self._base_chamfer(mode=None)),
            ("invalid_mode_bool", self._base_chamfer(mode=True)),
            ("invalid_mode_list", self._base_chamfer(mode=["equal_distance"])),
            ("equal_distance_with_second_distance", self._base_chamfer(mode="equal_distance", second_distance_mm=2.0)),
            ("equal_distance_with_angle", self._base_chamfer(mode="equal_distance", angle_deg=45.0)),
            ("equal_distance_with_both", self._base_chamfer(mode="equal_distance", second_distance_mm=2.0, angle_deg=45.0)),
            ("two_distances_missing_second", self._base_chamfer(mode="two_distances")),
            ("two_distances_with_angle_only", self._base_chamfer(mode="two_distances", angle_deg=45.0)),
            ("two_distances_with_second_and_angle", self._base_chamfer(mode="two_distances", second_distance_mm=2.0, angle_deg=45.0)),
            ("distance_angle_missing_angle", self._base_chamfer(mode="distance_angle")),
            ("distance_angle_with_second_only", self._base_chamfer(mode="distance_angle", second_distance_mm=2.0)),
            ("distance_angle_with_angle_and_second", self._base_chamfer(mode="distance_angle", angle_deg=45.0, second_distance_mm=2.0)),
            ("edge_ids_empty", self._base_chamfer(edge_ids=[])),
            ("edge_ids_len_2", self._base_chamfer(edge_ids=["EDGE_1", "EDGE_2"])),
            ("edge_ids_not_list_str", self._base_chamfer(edge_ids="EDGE_1")),
            ("edge_ids_not_list_none", self._base_chamfer(edge_ids=None)),
            ("edge_ids_not_list_dict", self._base_chamfer(edge_ids={"id": "EDGE_1"})),
            ("edge_ids_item_int", self._base_chamfer(edge_ids=[123])),
            ("edge_ids_item_none", self._base_chamfer(edge_ids=[None])),
            ("edge_ids_item_bool", self._base_chamfer(edge_ids=[True])),
            ("edge_ids_item_empty", self._base_chamfer(edge_ids=[""])),
            ("edge_ids_item_blank", self._base_chamfer(edge_ids=["   \t\n"])),
            ("edge_ids_item_overlong", self._base_chamfer(edge_ids=["E" * 4097])),
            ("edge_ids_item_surrogate", self._base_chamfer(edge_ids=["\ud800"])),
            ("reference_axis_upper_X", self._base_chamfer(reference_axis="X")),
            ("reference_axis_upper_Y", self._base_chamfer(reference_axis="Y")),
            ("reference_axis_upper_Z", self._base_chamfer(reference_axis="Z")),
            ("reference_axis_w", self._base_chamfer(reference_axis="w")),
            ("reference_axis_empty", self._base_chamfer(reference_axis="")),
            ("reference_axis_blank", self._base_chamfer(reference_axis="   ")),
            ("reference_axis_int", self._base_chamfer(reference_axis=1)),
            ("reference_axis_none", self._base_chamfer(reference_axis=None)),
            ("reference_axis_list", self._base_chamfer(reference_axis=["x"])),
            ("distance_mm_zero", self._base_chamfer(distance_mm=0)),
            ("distance_mm_negative", self._base_chamfer(distance_mm=-1.0)),
            ("distance_mm_nan", self._base_chamfer(distance_mm=float("nan"))),
            ("distance_mm_inf", self._base_chamfer(distance_mm=float("inf"))),
            ("distance_mm_neg_inf", self._base_chamfer(distance_mm=float("-inf"))),
            ("distance_mm_bool", self._base_chamfer(distance_mm=True)),
            ("distance_mm_str", self._base_chamfer(distance_mm="2.5")),
            ("distance_mm_none", self._base_chamfer(distance_mm=None)),
            ("second_distance_mm_zero", self._base_chamfer(mode="two_distances", second_distance_mm=0)),
            ("second_distance_mm_negative", self._base_chamfer(mode="two_distances", second_distance_mm=-0.5)),
            ("second_distance_mm_nan", self._base_chamfer(mode="two_distances", second_distance_mm=float("nan"))),
            ("second_distance_mm_inf", self._base_chamfer(mode="two_distances", second_distance_mm=float("inf"))),
            ("second_distance_mm_neg_inf", self._base_chamfer(mode="two_distances", second_distance_mm=float("-inf"))),
            ("second_distance_mm_bool", self._base_chamfer(mode="two_distances", second_distance_mm=True)),
            ("second_distance_mm_str", self._base_chamfer(mode="two_distances", second_distance_mm="2.5")),
            ("second_distance_mm_none", self._base_chamfer(mode="two_distances", second_distance_mm=None)),
            ("angle_deg_zero", self._base_chamfer(mode="distance_angle", angle_deg=0)),
            ("angle_deg_negative", self._base_chamfer(mode="distance_angle", angle_deg=-15.0)),
            ("angle_deg_90", self._base_chamfer(mode="distance_angle", angle_deg=90)),
            ("angle_deg_90_float", self._base_chamfer(mode="distance_angle", angle_deg=90.0)),
            ("angle_deg_over_90", self._base_chamfer(mode="distance_angle", angle_deg=120.0)),
            ("angle_deg_nan", self._base_chamfer(mode="distance_angle", angle_deg=float("nan"))),
            ("angle_deg_inf", self._base_chamfer(mode="distance_angle", angle_deg=float("inf"))),
            ("angle_deg_neg_inf", self._base_chamfer(mode="distance_angle", angle_deg=float("-inf"))),
            ("angle_deg_bool", self._base_chamfer(mode="distance_angle", angle_deg=True)),
            ("angle_deg_str", self._base_chamfer(mode="distance_angle", angle_deg="45")),
            ("angle_deg_none", self._base_chamfer(mode="distance_angle", angle_deg=None)),
            ("empty_target_body_id", self._base_chamfer(target_body_id="")),
            ("blank_target_body_id", self._base_chamfer(target_body_id="   \t\n")),
            ("overlong_target_body_id", self._base_chamfer(target_body_id="B" * 4097)),
            ("nonstring_target_body_id", self._base_chamfer(target_body_id=123)),
            ("none_target_body_id", self._base_chamfer(target_body_id=None)),
            ("surrogate_target_body_id", self._base_chamfer(target_body_id="\ud800")),
            ("binding_epoch_zero", self._base_chamfer(binding_epoch=0)),
            ("binding_epoch_negative", self._base_chamfer(binding_epoch=-1)),
            ("binding_epoch_bool_true", self._base_chamfer(binding_epoch=True)),
            ("binding_epoch_bool_false", self._base_chamfer(binding_epoch=False)),
            ("binding_epoch_float", self._base_chamfer(binding_epoch=1.5)),
            ("binding_epoch_str", self._base_chamfer(binding_epoch="1")),
            ("binding_epoch_none", self._base_chamfer(binding_epoch=None)),
            ("operation_id_empty", self._base_chamfer(operation_id="")),
            ("operation_id_overlong", self._base_chamfer(operation_id="o" * 129)),
            ("operation_id_int", self._base_chamfer(operation_id=123)),
            ("operation_id_none", self._base_chamfer(operation_id=None)),
            ("operation_id_surrogate", self._base_chamfer(operation_id="\ud800")),
            ("revision_id_empty", self._base_chamfer(revision_id="")),
            ("revision_id_blank", self._base_chamfer(revision_id="   ")),
            ("revision_id_overlong", self._base_chamfer(revision_id="r" * 129)),
            ("revision_id_int", self._base_chamfer(revision_id=2)),
            ("revision_id_none", self._base_chamfer(revision_id=None)),
            ("ownership_id_empty", self._base_chamfer(ownership_id="")),
            ("ownership_id_blank", self._base_chamfer(ownership_id="   ")),
            ("ownership_id_overlong", self._base_chamfer(ownership_id="w" * 129)),
            ("ownership_id_none", self._base_chamfer(ownership_id=None)),
        ])

        for family, version in (("UG11", "11.0.0.33"), ("NX2506", "2506.0.0.0")):
            server = self._server(family, version)
            with patch.object(server._bridge, "call") as call:
                for idx, (label, args) in enumerate(invalid_cases, start=100):
                    with self.subTest(family=family, case=label):
                        resp = self._call(server, PREPARE_CHAMFER, args, req_id=idx)
                        self.assertIn("error", resp, f"expected -32602 for {label}")
                        self.assertEqual(resp["error"]["code"], -32602)
                call.assert_not_called()

    def test_non_halting_chamfer_failures_do_not_freeze_subsequent_calls(self) -> None:
        # 1) Deterministic FAILED operation responses on prepare, execute, verify
        for tool, args_fn, code in (
            (PREPARE_CHAMFER, self._base_chamfer, "UNSUPPORTED_EDGE_BLEND_GEOMETRY"),
            (PREPARE_CHAMFER, self._base_chamfer, "UNSUPPORTED_BODY"),
            (PREPARE_CHAMFER, self._base_chamfer, "EDGE_NOT_FOUND"),
            (PREPARE_CHAMFER, self._base_chamfer, "STALE_REVISION"),
            (EXECUTE_PLAN, self._execute_args, "M3_OPERATION_ROLLED_BACK"),
            (VERIFY_PART, self._verify_args, "PART_VERIFICATION_FAILED"),
        ):
            with self.subTest(tool=tool, code=code):
                server = self._server("UG11", "11.0.0.33")
                failed_reply = {
                    "operation_id": f"op-fail-{code}",
                    "state": "FAILED",
                    "writes_halted": False,
                    "outcome_unknown": False,
                    "error": {"code": code, "message": "deterministic non-halting failure"},
                    "result": {"mutation_state": "ROLLED_BACK", "verified": False},
                }
                with patch.object(server._bridge, "call", return_value=failed_reply) as call:
                    resp = self._call(server, tool, args_fn(f"op-fail-{code}"))
                    call.assert_called_once()
                self.assertEqual(resp["result"]["structuredContent"]["error"]["code"], code)
                self.assertEqual(server._unknown_operation_ids, set())

                caps = self._caps(server, self._status())
                self.assertFalse(caps["writes_halted"])
                self.assertTrue(caps["model_chamfer_write_enabled"])
                self.assertTrue(caps["model_native_geometry_support"]["chamfer"]["write_enabled"])

                with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as call:
                    self._call(server, PREPARE_CHAMFER, self._base_chamfer("op-next-chamfer"))
                    self._call(server, EXECUTE_PLAN, self._execute_args("op-next-exec"))
                    self.assertEqual(call.call_count, 2)

        # 2) Deterministic BridgeFailure(outcome_unknown=False) does not latch halt across both families
        for family, version, scope in (
            ("UG11", "11.0.0.33", "ug11_direct"),
            ("NX2506", "2506.0.0.0", "native_model"),
        ):
            for code in (
                "UNSUPPORTED_EDGE_BLEND_GEOMETRY",
                "UNSUPPORTED_BODY",
                "STALE_REVISION",
                "M3_OPERATION_ROLLED_BACK",
            ):
                with self.subTest(family=family, bridge_failure_code=code):
                    server = self._server(family, version)
                    failure = BridgeFailure(code, "deterministic chamfer error", outcome_unknown=False)
                    with patch.object(server._bridge, "call", side_effect=failure):
                        resp = self._call(server, PREPARE_CHAMFER, self._base_chamfer(f"op-bf-{code}"))["result"]
                    self.assertTrue(resp["isError"])
                    self.assertEqual(resp["structuredContent"]["error"]["code"], code)
                    self.assertEqual(server._unknown_operation_ids, set())
                    caps = self._caps(server, self._status(scope))
                    self.assertFalse(caps["writes_halted"])
                    self.assertTrue(caps["model_chamfer_write_enabled"])
                    with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as call:
                        next_resp = self._call(server, PREPARE_CHAMFER, self._base_chamfer("op-bf-next"))
                        call.assert_called_once()
                        self.assertFalse(next_resp["result"]["isError"])

    def test_prepare_chamfer_unknown_bridge_failures_latch_sanitize_details_and_block(self) -> None:
        failure_cases = (
            (
                "bridge_timeout_outcome_unknown",
                BridgeFailure("BRIDGE_TIMEOUT", "timed out", outcome_unknown=True),
                False,
            ),
            (
                "m3_analysis_state_unknown_with_details",
                BridgeFailure(
                    "M3_ANALYSIS_STATE_UNKNOWN",
                    r"Chamfer builder cleanup failed on C:\private\secret.prt",
                    outcome_unknown=False,
                    details={
                        "cleanup_stage": "chamfer_builder_dispose",
                        "cleanup_error_message": r"Failed on C:\private\secret.prt",
                    },
                ),
                True,
            ),
            (
                "rollback_unverified_with_details",
                BridgeFailure(
                    "ROLLBACK_UNVERIFIED",
                    r"Undo verification failed on C:\private\secret.prt",
                    outcome_unknown=False,
                    details={
                        "cleanup_stage": "undo_verify",
                        "rollback_error": r"Cannot restore C:\private\secret.prt",
                    },
                ),
                True,
            ),
            (
                "details_writes_halted_true",
                BridgeFailure(
                    "CHAMFER_CLEANUP_HALT",
                    "native cleanup halted writes",
                    outcome_unknown=False,
                    details={
                        "writes_halted": True,
                        "cleanup_stage": "chamfer_commit",
                        "cleanup_error_message": r"Failed on C:\Users\secret_user\model.prt",
                    },
                ),
                True,
            ),
        )

        for family, version, scope in (
            ("UG11", "11.0.0.33", "ug11_direct"),
            ("NX2506", "2506.0.0.0", "native_model"),
        ):
            for label, failure, has_details in failure_cases:
                with self.subTest(family=family, case=label):
                    server = self._server(family, version)
                    op_id = f"op-{family.lower()}-ch-{label}"
                    with patch.object(server._bridge, "call", side_effect=failure) as call:
                        resp = self._call(server, PREPARE_CHAMFER, self._base_chamfer(op_id))["result"]
                        call.assert_called_once()
                    self.assertTrue(resp["isError"])
                    sc = resp["structuredContent"]
                    self.assertEqual(sc["error"]["code"], failure.code)
                    serialized = json.dumps(sc) + "\n" + resp["content"][0]["text"]
                    self.assertNotIn("secret.prt", serialized)
                    self.assertNotIn("secret_user", serialized)
                    self.assertIn("unknown", sc["diagnostic"]["next_step"].lower())
                    if has_details:
                        self.assertIn("details", sc)
                        self.assertEqual(sc["details"]["cleanup_stage"], failure.details["cleanup_stage"])
                    else:
                        self.assertNotIn("details", sc)
                    self.assertEqual(server._unknown_operation_ids, {op_id})
                    self._assert_local_write_halt(server, op_id, scope=scope)

    def test_uncertain_inline_prepare_chamfer_outcomes_latch_and_preserve_bridge_fields(self) -> None:
        families = (
            ("UG11", "11.0.0.33", "ug11_direct"),
            ("NX2506", "2506.0.0.0", "native_model"),
        )
        uncertain_shapes = (
            ("state_unknown", lambda op_id: {
                "operation_id": op_id,
                "state": "UNKNOWN",
                "error": {"code": "M3_ANALYSIS_STATE_UNKNOWN", "message": "analysis state unknown"},
            }),
            ("state_unknown_frozen", lambda op_id: {"operation_id": op_id, "state": "UNKNOWN_FROZEN"}),
            ("preparation_state_unknown", lambda op_id: {
                "operation_id": op_id,
                "preparation_state": "UNKNOWN",
            }),
            ("preparation_state_unknown_with_state_and_error", lambda op_id: {
                "operation_id": op_id,
                "state": "UNKNOWN",
                "result": {"preparation_state": "UNKNOWN"},
                "error": {"code": "M3_ANALYSIS_STATE_UNKNOWN", "message": "chamfer preparation state unknown"},
            }),
            ("preparation_state_unknown_frozen", lambda op_id: {"operation_id": op_id, "preparation_state": "UNKNOWN_FROZEN"}),
            ("writes_halted_true", lambda op_id: {"operation_id": op_id, "state": "FAILED", "writes_halted": True}),
            ("outcome_unknown_true", lambda op_id: {"operation_id": op_id, "state": "FAILED", "outcome_unknown": True}),
            (
                "nested_state_unknown_frozen",
                lambda op_id: {"operation_id": op_id, "state": "FAILED", "result": {"state": "UNKNOWN_FROZEN"}},
            ),
            (
                "nested_preparation_state_unknown",
                lambda op_id: {"operation_id": op_id, "state": "FAILED", "result": {"preparation_state": "UNKNOWN"}},
            ),
            (
                "nested_writes_halted_true",
                lambda op_id: {"operation_id": op_id, "state": "FAILED", "result": {"writes_halted": True}},
            ),
            (
                "nested_outcome_unknown_true",
                lambda op_id: {"operation_id": op_id, "state": "FAILED", "result": {"outcome_unknown": True}},
            ),
        )

        for family, version, scope in families:
            for label, build_reply in uncertain_shapes:
                op_id = f"op-{family.lower()}-ch-{label}"
                with self.subTest(family=family, case=label):
                    server = self._server(family, version)
                    mock_reply = build_reply(op_id)
                    mock_reply["bridge_plan_id"] = f"plan-{label}"
                    with patch.object(server._bridge, "call", return_value=dict(mock_reply)) as call:
                        resp = self._call(server, PREPARE_CHAMFER, self._base_chamfer(op_id), req_id=20)
                        call.assert_called_once()
                    payload = resp["result"]["structuredContent"]
                    for key, value in mock_reply.items():
                        self.assertEqual(payload[key], value)
                    expected_keys = set(mock_reply) | ({"diagnostic"} if "error" in mock_reply else set())
                    self.assertEqual(set(payload), expected_keys)
                    for status_only_key in (
                        "model_chamfer_write_enabled",
                        "model_boolean_write_enabled",
                        "model_revolve_write_enabled",
                        "model_write_enabled",
                        "write_halt_reason",
                        "unknown_operation_ids",
                    ):
                        self.assertNotIn(status_only_key, payload)
                    if label in ("state_unknown", "preparation_state_unknown_with_state_and_error"):
                        self.assertIn("do not replay", payload["diagnostic"]["next_step"])
                    self.assertIn(op_id, server._unknown_operation_ids)
                    self._assert_local_write_halt(server, op_id, scope=scope)

    def test_jsonl_bridge_chamfer_error_diagnostics_and_write_halt_sanitization(self) -> None:
        wire_diagnostics = {
            "cleanup_stage": "chamfer_builder_dispose",
            "secondary_error": "ChamferBuilder.Destroy failed",
            "cleanup_error_message": r"Failed on C:\private\secret_chamfer.prt",
        }
        wire_envelope = (
            json.dumps({
                "id": "1",
                "error": {
                    "code": "M3_ANALYSIS_STATE_UNKNOWN",
                    "message": r"Chamfer builder cleanup failed on C:\private\secret_chamfer.prt",
                    "diagnostics": wire_diagnostics,
                },
            }) + "\n"
        ).encode("utf-8")

        for family, version, scope in (
            ("UG11", "11.0.0.33", "ug11_direct"),
            ("NX2506", "2506.0.0.0", "native_model"),
        ):
            with self.subTest(family=family):
                server = self._server(family, version)
                token_file = server._config.token_file
                assert token_file is not None
                token_file.parent.mkdir(parents=True, exist_ok=True)
                token_file.write_text("0" * 64, encoding="utf-8")

                op_id = f"op-{family.lower()}-ch-wire"
                messages: queue.Queue[object] = queue.Queue()
                messages.put(wire_envelope)
                with patch.object(server._bridge, "_ensure_process", return_value=(object(), messages)), \
                     patch.object(server._bridge, "_write_request"), \
                     patch.object(server._bridge, "call", side_effect=server._bridge._call_locked):
                    resp = self._call(server, PREPARE_CHAMFER, self._base_chamfer(op_id), req_id=90)["result"]

                self.assertTrue(resp["isError"])
                self.assertEqual(resp["structuredContent"]["error"]["code"], "M3_ANALYSIS_STATE_UNKNOWN")
                surfaced = resp["structuredContent"]["details"]
                self.assertEqual(surfaced["cleanup_stage"], "chamfer_builder_dispose")
                self.assertEqual(surfaced["secondary_error"], "ChamferBuilder.Destroy failed")
                self.assertNotIn("secret_chamfer.prt", surfaced["cleanup_error_message"])
                self.assertNotIn("secret_chamfer.prt", resp["structuredContent"]["error"]["message"])
                self.assertIn("unknown", resp["structuredContent"]["diagnostic"]["next_step"].lower())
                self.assertEqual(server._unknown_operation_ids, {op_id})
                self._assert_local_write_halt(server, op_id, scope=scope)

                retained_diag = {
                    "cleanup_stage": "chamfer_undo_mark",
                    "cleanup_error_code": "NX_CHAMFER_CLEANUP_ERR",
                    "cleanup_exception_message": r"Failed on C:\Users\secret_user\private_chamfer.prt",
                    "original_exception_message": r"While executing C:\Users\secret_user\private_chamfer.prt",
                }
                halted_bridge_status = self._status(
                    scope,
                    writes_halted=True,
                    write_halt_reason="M3_ANALYSIS_STATE_UNKNOWN",
                    write_halt_diagnostics=dict(retained_diag),
                )

                # Local halt latched + write_halt_diagnostics -> sanitized and model_chamfer_write_enabled=False
                with patch.object(server._bridge, "call", return_value=dict(halted_bridge_status)):
                    local_halted = self._call(server, "nx_bridge_status", {}, req_id=91)["result"]
                for serialized in (
                    json.dumps(local_halted["structuredContent"]),
                    local_halted["content"][0]["text"],
                ):
                    self.assertNotIn("secret_user", serialized)
                    self.assertNotIn("private_chamfer.prt", serialized)
                local_sc = local_halted["structuredContent"]
                self.assertTrue(local_sc["writes_halted"])
                self.assertFalse(local_sc["model_chamfer_write_enabled"])
                self.assertEqual(local_sc["write_halt_diagnostics"]["cleanup_stage"], "chamfer_undo_mark")

                # Bridge-side halt only -> write_halt_diagnostics still sanitized
                bridge_only = self._server(family, version)
                with patch.object(bridge_only._bridge, "call", return_value=dict(halted_bridge_status)):
                    bridge_halted = self._call(bridge_only, "nx_bridge_status", {}, req_id=92)["result"]
                for serialized in (
                    json.dumps(bridge_halted["structuredContent"]),
                    bridge_halted["content"][0]["text"],
                ):
                    self.assertNotIn("secret_user", serialized)
                    self.assertNotIn("private_chamfer.prt", serialized)
                self.assertEqual(bridge_halted["structuredContent"]["write_halt_diagnostics"]["cleanup_stage"], "chamfer_undo_mark")

        # Fallback: JsonlBridge parses error.details when error.diagnostics is absent
        base = Path(self._temp.name) / "details-fallback"
        base.mkdir(parents=True, exist_ok=True)
        token_file = base / "bridge.token"
        token_file.write_text("0" * 64, encoding="utf-8")
        bridge = JsonlBridge(BridgeConfig("fallback-pipe", token_file, base / "M2JsonlHelper.exe"))
        fallback_details = {"writes_halted": True, "stage": "chamfer_commit"}
        fallback_line = (
            json.dumps({
                "id": "1",
                "error": {
                    "code": "ROLLBACK_UNVERIFIED",
                    "message": "chamfer rollback unverified",
                    "details": fallback_details,
                },
            }) + "\n"
        ).encode("utf-8")
        fallback_queue: queue.Queue[object] = queue.Queue()
        fallback_queue.put(fallback_line)
        with patch.object(bridge, "_ensure_process", return_value=(object(), fallback_queue)), \
             patch.object(bridge, "_write_request"):
            with self.assertRaises(BridgeFailure) as fallback_raised:
                bridge._call_locked(CHAMFER_OP, {})
        self.assertEqual(fallback_raised.exception.details, fallback_details)


if __name__ == "__main__":
    unittest.main()
