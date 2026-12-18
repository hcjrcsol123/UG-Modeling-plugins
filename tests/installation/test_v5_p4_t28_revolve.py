"""Offline V5 P4 T28 nx_prepare_revolve contract, capabilities, and halt tests."""

from __future__ import annotations

import json
import math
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


PREPARE_REVOLVE = "nx_prepare_revolve"
EXECUTE_PLAN = "nx_execute_plan"
VERIFY_PART = "nx_verify_part"
SAVE_COPY = "nx_save_copy"
REVOLVE_OP = "operation.prepare_revolve"


class Ug11P4T28RevolveTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p4-t28-")
        self.addCleanup(self._temp.cleanup)
        self.server = self._server("UG11", "11.0.0.33")

    def _server(self, family: str, version: str) -> McpServer:
        base = Path(self._temp.name) / family
        server = McpServer(BridgeConfig(
            pipe_name=f"{family}-p4-t28-test",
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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t28", "version": "1"}},
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server

    def _call(self, server: McpServer, name: str, arguments: dict, req_id: int = 2) -> dict:
        return server.handle_message({
            "jsonrpc": "2.0", "id": req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def _base_revolve(self, operation_id: str = "op-rev-1", **extra) -> dict:
        payload = {
            "operation_id": operation_id,
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "2",
            "sketch_id": "SKETCH_000",
            "mode": "create",
            "axis_point_mm": [0.0, 0.0, 0.0],
            "axis_direction": [0.0, 1.0, 0.0],
            "start_angle_deg": 0.0,
            "end_angle_deg": 90.0,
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
            "target_path": r"C:\temp\t28-out.prt",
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
                "model_boolean_adapter_available": True,
                "model_boolean_write_enabled": True,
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
            self.assertFalse(report["model_revolve_write_enabled"])
            if scope == "native_model":
                self.assertFalse(report["model_boolean_write_enabled"])
                self.assertFalse(report["model_hole_write_enabled"])
                self.assertFalse(report["model_helical_write_enabled"])
            self.assertEqual(report["unknown_operation_ids"], [operation_id])
        self.assertFalse(caps["model_save_copy_enabled"])

        blocked_calls = [
            (PREPARE_REVOLVE, self._base_revolve("op-blocked-rev")),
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
            PREPARE_REVOLVE,
            EXECUTE_PLAN,
            VERIFY_PART,
            SAVE_COPY,
            "nx_inspect_part",
            "nx_prepare_operation",
        }
        self.assertTrue(required_tools.issubset(_UG11_DIRECT_TOOLS))

        # Before takeover / adapter absent: revolve unavailable and absent from operations/support
        before_cases = [
            (
                "transport_only",
                self._status(
                    scope="transport_only",
                    ownership_state="HUMAN_OWNED",
                    model_takeover_available=False,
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
                    model_revolve_adapter_available=True,
                    model_revolve_write_enabled=False,
                    model_read_available=False,
                    model_write_enabled=False,
                ),
            ),
            (
                "revolve_adapter_false",
                self._status(
                    ownership_state="HUMAN_OWNED",
                    model_revolve_adapter_available=False,
                    model_revolve_write_enabled=False,
                    model_read_available=False,
                    model_write_enabled=False,
                ),
            ),
        ]
        for label, status in before_cases:
            with self.subTest(case=label):
                caps = self._caps(self.server, status, req_id=10)
                self.assertFalse(caps["model_revolve_adapter_available"])
                self.assertFalse(caps["model_revolve_write_enabled"])
                self.assertNotIn(REVOLVE_OP, caps["available_operations"])
                native = caps.get("model_native_geometry_support")
                if native is not None:
                    self.assertNotIn(REVOLVE_OP, native["prepare_operations"])
                    self.assertNotIn("revolve", native)

        # Pre-takeover HUMAN_OWNED with revolve adapter loaded: adapter available, write disabled
        human_caps = self._caps(
            self.server,
            self._status(
                ownership_state="HUMAN_OWNED",
                model_read_available=False,
                model_write_enabled=False,
                model_revolve_write_enabled=False,
            ),
            req_id=11,
        )
        self.assertTrue(human_caps["model_revolve_adapter_available"])
        self.assertFalse(human_caps["model_revolve_write_enabled"])

        # After takeover: full revolve capabilities and exact parity with NX2506
        ug11_caps = self._caps(self.server, self._status("ug11_direct"), req_id=12)
        nx2506 = self._server("NX2506", "2506.0.0.0")
        nx2506_caps = self._caps(nx2506, self._status("native_model"), req_id=13)

        self.assertEqual(ug11_caps["bridge_family"], "UG11")
        self.assertEqual(ug11_caps["model_adapter_scope"], "ug11_direct")
        self.assertTrue(ug11_caps["model_revolve_adapter_available"])
        self.assertTrue(ug11_caps["model_revolve_write_enabled"])
        self.assertIn(REVOLVE_OP, ug11_caps["available_operations"])
        self.assertIn("operation.execute_plan", ug11_caps["available_operations"])
        self.assertIn("operation.verify_part", ug11_caps["available_operations"])
        self.assertIn(REVOLVE_OP, ug11_caps["model_native_geometry_support"]["prepare_operations"])

        self.assertEqual(
            ug11_caps["model_native_geometry_support"]["revolve"],
            nx2506_caps["model_native_geometry_support"]["revolve"],
        )
        span_bound_text = "1e-9 < |end_angle_deg - start_angle_deg| <= 360"
        self.assertIn(
            span_bound_text,
            ug11_caps["model_native_geometry_support"]["revolve"]["signed_angle_interval"],
        )
        tools_list = self.server.handle_message({
            "jsonrpc": "2.0", "id": 130, "method": "tools/list", "params": {},
        })["result"]["tools"]
        revolve_tool = next(tool for tool in tools_list if tool["name"] == PREPARE_REVOLVE)
        self.assertIn(span_bound_text, revolve_tool["description"])

        limitations = ug11_caps["model_native_geometry_support"]["limitations"]
        self.assertTrue(
            any(
                "M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED" in item
                and "subtract" in item.lower()
                and "Revolve" in item
                and "FACE_SELECTOR" in item
                for item in limitations
            ),
            limitations,
        )

        # Revolve adapter alone (feature_plans=False, revolve=True) enables execute_plan/verify_part
        # and populates model_native_geometry_support for revolve without datum/sketch/extrude entries.
        for datum_enabled in (False, True):
            with self.subTest(case="revolve_only", datum_enabled=datum_enabled):
                revolve_only = self._caps(
                    self.server,
                    self._status(
                        model_datum_plane_adapter_available=datum_enabled,
                        model_feature_plan_adapter_available=False,
                        model_parameter_edit_adapter_available=False,
                    ),
                    req_id=14,
                )
                self.assertIn(REVOLVE_OP, revolve_only["available_operations"])
                self.assertIn("operation.execute_plan", revolve_only["available_operations"])
                self.assertIn("operation.verify_part", revolve_only["available_operations"])
                revolve_only_native = revolve_only["model_native_geometry_support"]
                self.assertEqual(revolve_only_native["prepare_operations"], [REVOLVE_OP])
                self.assertEqual(
                    revolve_only_native["revolve"],
                    nx2506_caps["model_native_geometry_support"]["revolve"],
                )
                self.assertNotIn("sketch", revolve_only_native)
                self.assertNotIn("extrude", revolve_only_native)

        # Gating matrix for model_revolve_write_enabled across BOTH UG11Direct and NX2506
        gating_cases = [
            ({}, True),
            ({"writes_halted": True, "write_halt_reason": "BRIDGE_HALTED"}, False),
            ({"model_write_enabled": False}, False),
            ({"model_revolve_adapter_available": False}, False),
            ({"model_revolve_write_enabled": False}, False),
            ({"ownership_state": "HUMAN_OWNED", "model_read_available": False}, False),
        ]
        for family_label, target_server, scope in (
            ("UG11", self.server, "ug11_direct"),
            ("NX2506", nx2506, "native_model"),
        ):
            for overrides, expected in gating_cases:
                with self.subTest(family=family_label, overrides=overrides):
                    gated = self._caps(target_server, self._status(scope, **overrides), req_id=15)
                    self.assertIs(gated["model_revolve_write_enabled"], expected)

            with self.subTest(family=family_label, case="missing_model_revolve_write_enabled"):
                missing_flag = self._status(scope)
                del missing_flag["model_revolve_write_enabled"]
                self.assertFalse(
                    self._caps(target_server, missing_flag, req_id=16)["model_revolve_write_enabled"]
                )

        # Local unknown operation id halts model_revolve_write_enabled on capabilities and status
        self.server._unknown_operation_ids.add("op-local-unknown")
        try:
            halted_caps = self._caps(self.server, self._status(), req_id=17)
            self.assertFalse(halted_caps["model_revolve_write_enabled"])
            self.assertFalse(halted_caps["model_write_enabled"])
            self.assertTrue(halted_caps["writes_halted"])
            self.assertEqual(halted_caps["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
            self.assertEqual(halted_caps["unknown_operation_ids"], ["op-local-unknown"])
            with patch.object(self.server._bridge, "call", return_value=self._status()):
                halted_status = self._call(self.server, "nx_bridge_status", {}, req_id=18)["result"]["structuredContent"]
            self.assertFalse(halted_status["model_revolve_write_enabled"])
            self.assertTrue(halted_status["writes_halted"])
        finally:
            self.server._unknown_operation_ids.discard("op-local-unknown")

    def test_valid_prepare_revolve_dispatch_and_wire_normalization(self) -> None:
        inv_sqrt3 = 1.0 / math.sqrt(3.0)
        cases = [
            (
                "default_solid_create",
                self._base_revolve("op-default-solid"),
                {
                    "operation_id": "op-default-solid", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "profile_output": "solid", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [0.0, 1.0, 0.0], "start_angle_deg": 0.0, "end_angle_deg": 90.0,
                },
            ),
            (
                "unnormalized_3_4_0",
                self._base_revolve("op-norm-340", axis_direction=[3, 4, 0], axis_point_mm=[10, -20, 5]),
                {
                    "operation_id": "op-norm-340", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "profile_output": "solid", "axis_point_mm": [10, -20, 5],
                    "axis_direction": [0.6, 0.8, 0.0], "start_angle_deg": 0.0, "end_angle_deg": 90.0,
                },
            ),
            (
                "huge_axis_direction",
                self._base_revolve("op-norm-huge", axis_direction=[0, 1e200, 0]),
                {
                    "operation_id": "op-norm-huge", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "profile_output": "solid", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [0.0, 1.0, 0.0], "start_angle_deg": 0.0, "end_angle_deg": 90.0,
                },
            ),
            (
                "tiny_axis_direction",
                self._base_revolve("op-norm-tiny", axis_direction=[0, 0, -1e-200]),
                {
                    "operation_id": "op-norm-tiny", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "profile_output": "solid", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [0.0, 0.0, -1.0], "start_angle_deg": 0.0, "end_angle_deg": 90.0,
                },
            ),
            (
                "diagonal_axis_direction",
                self._base_revolve("op-norm-diag", axis_direction=[2.0, -2.0, 2.0]),
                {
                    "operation_id": "op-norm-diag", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "profile_output": "solid", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [inv_sqrt3, -inv_sqrt3, inv_sqrt3],
                    "start_angle_deg": 0.0, "end_angle_deg": 90.0,
                },
            ),
            (
                "negative_span_90_to_minus45",
                self._base_revolve("op-neg-span", start_angle_deg=90, end_angle_deg=-45),
                {
                    "operation_id": "op-neg-span", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "profile_output": "solid", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [0.0, 1.0, 0.0], "start_angle_deg": 90, "end_angle_deg": -45,
                },
            ),
            (
                "cross_zero_minus45_to_90",
                self._base_revolve("op-cross-zero", start_angle_deg=-45, end_angle_deg=90),
                {
                    "operation_id": "op-cross-zero", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "profile_output": "solid", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [0.0, 1.0, 0.0], "start_angle_deg": -45, "end_angle_deg": 90,
                },
            ),
            (
                "negative_interval_minus150_to_minus30",
                self._base_revolve("op-neg-both", start_angle_deg=-150, end_angle_deg=-30),
                {
                    "operation_id": "op-neg-both", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "profile_output": "solid", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [0.0, 1.0, 0.0], "start_angle_deg": -150, "end_angle_deg": -30,
                },
            ),
            (
                "full_minus180_to_180",
                self._base_revolve("op-full-sym", start_angle_deg=-180, end_angle_deg=180),
                {
                    "operation_id": "op-full-sym", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "profile_output": "solid", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [0.0, 1.0, 0.0], "start_angle_deg": -180, "end_angle_deg": 180,
                },
            ),
            (
                "full_0_to_360",
                self._base_revolve("op-full-pos", start_angle_deg=0, end_angle_deg=360),
                {
                    "operation_id": "op-full-pos", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "profile_output": "solid", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [0.0, 1.0, 0.0], "start_angle_deg": 0, "end_angle_deg": 360,
                },
            ),
            (
                "full_360_to_0",
                self._base_revolve("op-full-rev", start_angle_deg=360, end_angle_deg=0),
                {
                    "operation_id": "op-full-rev", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "profile_output": "solid", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [0.0, 1.0, 0.0], "start_angle_deg": 360, "end_angle_deg": 0,
                },
            ),
            (
                "sheet_create",
                self._base_revolve("op-sheet-create", profile_output="sheet", start_angle_deg=15, end_angle_deg=195),
                {
                    "operation_id": "op-sheet-create", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "profile_output": "sheet", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [0.0, 1.0, 0.0], "start_angle_deg": 15, "end_angle_deg": 195,
                },
            ),
            (
                "unite_solid",
                self._base_revolve("op-unite", mode="unite", target_body_id="BODY_1", start_angle_deg=0, end_angle_deg=180),
                {
                    "operation_id": "op-unite", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "unite",
                    "profile_output": "solid", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [0.0, 1.0, 0.0], "start_angle_deg": 0, "end_angle_deg": 180,
                    "target_body_id": "BODY_1",
                },
            ),
            (
                "subtract_solid",
                self._base_revolve(
                    "op-subtract", mode="subtract", profile_output="solid",
                    target_body_id="BODY_2", start_angle_deg=180, end_angle_deg=-90,
                ),
                {
                    "operation_id": "op-subtract", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "subtract",
                    "profile_output": "solid", "axis_point_mm": [0.0, 0.0, 0.0],
                    "axis_direction": [0.0, 1.0, 0.0], "start_angle_deg": 180, "end_angle_deg": -90,
                    "target_body_id": "BODY_2",
                },
            ),
        ]

        for family, version in (("UG11", "11.0.0.33"), ("NX2506", "2506.0.0.0")):
            server = self._server(family, version)
            for idx, (label, args, expected_wire) in enumerate(cases, start=10):
                with self.subTest(family=family, case=label):
                    with patch.object(
                        server._bridge,
                        "call",
                        side_effect=lambda cmd, req: {"operation_id": req["operation_id"], "state": "QUEUED", "command": cmd},
                    ) as call:
                        resp = self._call(server, PREPARE_REVOLVE, args, req_id=idx)
                        call.assert_called_once()
                        dispatched_cmd, dispatched = call.call_args[0]
                        self.assertEqual(dispatched_cmd, REVOLVE_OP)
                        self.assertEqual(set(dispatched), set(expected_wire))
                        for key, expected_val in expected_wire.items():
                            if key == "axis_direction":
                                for got_c, exp_c in zip(dispatched[key], expected_val):
                                    self.assertAlmostEqual(got_c, exp_c, places=12)
                                self.assertAlmostEqual(math.hypot(*dispatched[key]), 1.0, places=12)
                            else:
                                self.assertEqual(dispatched[key], expected_val)
                        if expected_wire["mode"] == "create":
                            self.assertNotIn("target_body_id", dispatched)
                    self.assertNotIn("error", resp)
                    self.assertFalse(resp["result"]["isError"])
                    self.assertEqual(resp["result"]["structuredContent"]["command"], REVOLVE_OP)

    def test_invalid_prepare_revolve_rejected_before_dispatch(self) -> None:
        missing_sketch = self._base_revolve("op-missing-sketch")
        missing_sketch.pop("sketch_id")
        missing_axis_point = self._base_revolve("op-missing-point")
        missing_axis_point.pop("axis_point_mm")
        missing_axis_dir = self._base_revolve("op-missing-dir")
        missing_axis_dir.pop("axis_direction")
        missing_start = self._base_revolve("op-missing-start")
        missing_start.pop("start_angle_deg")
        missing_end = self._base_revolve("op-missing-end")
        missing_end.pop("end_angle_deg")

        invalid_cases = [
            ("sheet_unite", self._base_revolve(mode="unite", profile_output="sheet", target_body_id="BODY_1")),
            ("sheet_subtract", self._base_revolve(mode="subtract", profile_output="sheet", target_body_id="BODY_1")),
            ("create_with_target", self._base_revolve(mode="create", target_body_id="BODY_1")),
            ("unite_missing_target", self._base_revolve(mode="unite")),
            ("subtract_missing_target", self._base_revolve(mode="subtract")),
            ("unite_empty_target", self._base_revolve(mode="unite", target_body_id="")),
            ("subtract_blank_target", self._base_revolve(mode="subtract", target_body_id="   ")),
            ("zero_axis_dir", self._base_revolve(axis_direction=[0, 0, 0])),
            ("neg_zero_axis_dir", self._base_revolve(axis_direction=[0.0, -0.0, 0.0])),
            ("nan_axis_point", self._base_revolve(axis_point_mm=[float("nan"), 0.0, 0.0])),
            ("inf_axis_point", self._base_revolve(axis_point_mm=[0.0, float("inf"), 0.0])),
            ("ninf_axis_point", self._base_revolve(axis_point_mm=[0.0, 0.0, float("-inf")])),
            ("nan_axis_dir", self._base_revolve(axis_direction=[float("nan"), 1.0, 0.0])),
            ("inf_axis_dir", self._base_revolve(axis_direction=[0.0, float("inf"), 0.0])),
            ("ninf_axis_dir", self._base_revolve(axis_direction=[0.0, 0.0, float("-inf")])),
            ("nan_start_angle", self._base_revolve(start_angle_deg=float("nan"), end_angle_deg=90.0)),
            ("inf_end_angle", self._base_revolve(start_angle_deg=0.0, end_angle_deg=float("inf"))),
            ("axis_point_above_limit", self._base_revolve(axis_point_mm=[1_000_000.1, 0.0, 0.0])),
            ("axis_point_below_limit", self._base_revolve(axis_point_mm=[0.0, -1_000_001.0, 0.0])),
            ("axis_point_len_2", self._base_revolve(axis_point_mm=[0.0, 0.0])),
            ("axis_dir_len_4", self._base_revolve(axis_direction=[1.0, 0.0, 0.0, 0.0])),
            ("start_below_minus360", self._base_revolve(start_angle_deg=-360.1, end_angle_deg=0.0)),
            ("start_above_360", self._base_revolve(start_angle_deg=360.1, end_angle_deg=180.0)),
            ("end_below_minus360", self._base_revolve(start_angle_deg=-180.0, end_angle_deg=-360.1)),
            ("end_above_360", self._base_revolve(start_angle_deg=90.0, end_angle_deg=360.1)),
            ("zero_span_0_0", self._base_revolve(start_angle_deg=0.0, end_angle_deg=0.0)),
            ("zero_span_45_45", self._base_revolve(start_angle_deg=45.0, end_angle_deg=45.0)),
            ("tiny_span_below_eps", self._base_revolve(start_angle_deg=10.0, end_angle_deg=10.0 + 1e-10)),
            ("tiny_span_at_eps", self._base_revolve(start_angle_deg=0.0, end_angle_deg=1e-9)),
            ("span_above_360_pos", self._base_revolve(start_angle_deg=-200.0, end_angle_deg=200.0)),
            ("span_above_360_neg", self._base_revolve(start_angle_deg=200.0, end_angle_deg=-200.0)),
            ("span_just_above_360", self._base_revolve(start_angle_deg=-180.0, end_angle_deg=180.1)),
            ("bool_start_angle", self._base_revolve(start_angle_deg=True, end_angle_deg=90.0)),
            ("bool_end_angle", self._base_revolve(start_angle_deg=0.0, end_angle_deg=False)),
            ("bool_axis_point", self._base_revolve(axis_point_mm=[True, 0.0, 0.0])),
            ("bool_axis_dir", self._base_revolve(axis_direction=[0.0, True, 0.0])),
            ("bool_binding_epoch", self._base_revolve(binding_epoch=True)),
            ("invalid_mode", self._base_revolve(mode="intersect")),
            ("nonstring_mode", self._base_revolve(mode=1)),
            ("invalid_profile_output", self._base_revolve(profile_output="wire")),
            ("extra_field", self._base_revolve(unknown_field=True)),
            ("extra_depth_mm", self._base_revolve(depth_mm=10.0)),
            ("missing_sketch_id", missing_sketch),
            ("missing_axis_point", missing_axis_point),
            ("missing_axis_dir", missing_axis_dir),
            ("missing_start_angle", missing_start),
            ("missing_end_angle", missing_end),
        ]

        for family, version in (("UG11", "11.0.0.33"), ("NX2506", "2506.0.0.0")):
            server = self._server(family, version)
            with patch.object(server._bridge, "call") as call:
                for idx, (label, args) in enumerate(invalid_cases, start=100):
                    with self.subTest(family=family, case=label):
                        resp = self._call(server, PREPARE_REVOLVE, args, req_id=idx)
                        self.assertIn("error", resp, f"expected -32602 for {label}")
                        self.assertEqual(resp["error"]["code"], -32602)
                        if label in {
                            "zero_span_0_0",
                            "zero_span_45_45",
                            "tiny_span_below_eps",
                            "tiny_span_at_eps",
                            "span_above_360_pos",
                            "span_above_360_neg",
                            "span_just_above_360",
                        }:
                            self.assertIn(
                                "1e-9 < |end_angle_deg - start_angle_deg| <= 360",
                                resp["error"]["message"],
                            )
                call.assert_not_called()

    def test_non_halting_revolve_failures_do_not_freeze_subsequent_calls(self) -> None:
        # 1) Rolled-back / deterministic FAILED operation responses on prepare, execute, verify
        for tool, args_fn, code in (
            (PREPARE_REVOLVE, self._base_revolve, "REVOLVE_AXIS_NOT_IN_SKETCH_PLANE"),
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
                self.assertTrue(caps["model_revolve_write_enabled"])

                with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as call:
                    self._call(server, PREPARE_REVOLVE, self._base_revolve("op-next-rev"))
                    self._call(server, EXECUTE_PLAN, self._execute_args("op-next-exec"))
                    self.assertEqual(call.call_count, 2)

        # 2) Deterministic BridgeFailure(outcome_unknown=False) does not halt subsequent calls
        for code in ("M3_OPERATION_ROLLED_BACK", "REVOLVE_AXIS_NOT_IN_SKETCH_PLANE", "PART_VERIFICATION_FAILED"):
            with self.subTest(bridge_failure_code=code):
                server = self._server("UG11", "11.0.0.33")
                failure = BridgeFailure(code, "deterministic error", outcome_unknown=False)
                with patch.object(server._bridge, "call", side_effect=failure):
                    resp = self._call(server, PREPARE_REVOLVE, self._base_revolve(f"op-bf-{code}"))["result"]
                self.assertTrue(resp["isError"])
                self.assertEqual(resp["structuredContent"]["error"]["code"], code)
                self.assertEqual(server._unknown_operation_ids, set())
                with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as call:
                    next_resp = self._call(server, PREPARE_REVOLVE, self._base_revolve("op-bf-next"))
                    call.assert_called_once()
                    self.assertFalse(next_resp["result"]["isError"])

    def test_prepare_revolve_bridge_failure_outcome_unknown_halts_both_families(self) -> None:
        for family, version, scope in (
            ("UG11", "11.0.0.33", "ug11_direct"),
            ("NX2506", "2506.0.0.0", "native_model"),
        ):
            with self.subTest(family=family):
                server = self._server(family, version)
                failure = BridgeFailure("BRIDGE_TIMEOUT", "timed out", outcome_unknown=True)
                op_id = f"op-{family.lower()}-rev-timeout"
                with patch.object(server._bridge, "call", side_effect=failure) as call:
                    resp = self._call(server, PREPARE_REVOLVE, self._base_revolve(op_id))["result"]
                    call.assert_called_once()
                self.assertTrue(resp["isError"])
                self.assertEqual(resp["structuredContent"]["error"]["code"], "BRIDGE_TIMEOUT")
                self._assert_local_write_halt(server, op_id, scope=scope)

    def test_uncertain_prepare_revolve_outcomes_latch_and_enrich_without_dropping_bridge_fields(self) -> None:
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
            ("writes_halted_true", lambda op_id: {"operation_id": op_id, "state": "FAILED", "writes_halted": True}),
            ("outcome_unknown_true", lambda op_id: {"operation_id": op_id, "state": "FAILED", "outcome_unknown": True}),
            (
                "nested_state_unknown_frozen",
                lambda op_id: {"operation_id": op_id, "state": "FAILED", "result": {"state": "UNKNOWN_FROZEN"}},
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
                op_id = f"op-{family.lower()}-rev-{label}"
                with self.subTest(family=family, case=label):
                    server = self._server(family, version)
                    mock_reply = build_reply(op_id)
                    mock_reply["bridge_plan_id"] = f"plan-{label}"
                    with patch.object(server._bridge, "call", return_value=dict(mock_reply)) as call:
                        resp = self._call(server, PREPARE_REVOLVE, self._base_revolve(op_id), req_id=20)
                        call.assert_called_once()
                    payload = resp["result"]["structuredContent"]
                    for key, value in mock_reply.items():
                        self.assertEqual(payload[key], value)
                    expected_keys = set(mock_reply) | ({"diagnostic"} if "error" in mock_reply else set())
                    self.assertEqual(set(payload), expected_keys)
                    for status_only_key in (
                        "model_revolve_write_enabled",
                        "model_write_enabled",
                        "model_boolean_write_enabled",
                        "model_hole_write_enabled",
                        "model_helical_write_enabled",
                        "write_halt_reason",
                        "unknown_operation_ids",
                    ):
                        self.assertNotIn(status_only_key, payload)
                    if "writes_halted" not in mock_reply:
                        self.assertNotIn("writes_halted", payload)
                    if label == "state_unknown":
                        self.assertIn("do not replay", payload["diagnostic"]["next_step"])
                    self.assertIn(op_id, server._unknown_operation_ids)
                    self._assert_local_write_halt(server, op_id, scope=scope)

                    # Bridge-supplied write_halt_reason and unknown_operation_ids are preserved and unioned
                    bridge_status = self._status(
                        scope,
                        writes_halted=True,
                        write_halt_reason="ROLLBACK_UNVERIFIED",
                        unknown_operation_ids=["op-bridge-prior", op_id],
                    )
                    with patch.object(server._bridge, "call", return_value=bridge_status):
                        status_report = self._call(server, "nx_bridge_status", {}, req_id=60)["result"]["structuredContent"]
                        caps_report = self._call(server, "nx_get_capabilities", {}, req_id=61)["result"]["structuredContent"]
                    for report in (status_report, caps_report):
                        self.assertTrue(report["writes_halted"])
                        self.assertEqual(report["write_halt_reason"], "ROLLBACK_UNVERIFIED")
                        self.assertEqual(report["unknown_operation_ids"], sorted({"op-bridge-prior", op_id}))
                        self.assertFalse(report["model_write_enabled"])
                        self.assertFalse(report["model_revolve_write_enabled"])

            # Empty/whitespace bridge write_halt_reason falls back to CLIENT_OUTCOME_UNKNOWN while unioning IDs
            for empty_reason in (None, "", "   "):
                with self.subTest(family=family, case="fallback_reason", empty_reason=empty_reason):
                    server = self._server(family, version)
                    server._unknown_operation_ids.add("op-client-rev")
                    bridge_status = self._status(
                        scope,
                        writes_halted=False,
                        write_halt_reason=empty_reason,
                        unknown_operation_ids=["op-bridge-rev"],
                    )
                    with patch.object(server._bridge, "call", return_value=bridge_status):
                        status_report = self._call(server, "nx_bridge_status", {}, req_id=62)["result"]["structuredContent"]
                        caps_report = self._call(server, "nx_get_capabilities", {}, req_id=63)["result"]["structuredContent"]
                    for report in (status_report, caps_report):
                        self.assertTrue(report["writes_halted"])
                        self.assertEqual(report["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
                        self.assertEqual(report["unknown_operation_ids"], ["op-bridge-rev", "op-client-rev"])
                        self.assertFalse(report["model_revolve_write_enabled"])

    def test_cancel_operation_uncertain_outcomes_latch_and_block_revolve(self) -> None:
        families = (
            ("UG11", "11.0.0.33", "ug11_direct"),
            ("NX2506", "2506.0.0.0", "native_model"),
        )
        uncertain_replies = (
            ("state_unknown", lambda op_id: {"operation_id": op_id, "state": "UNKNOWN"}),
            ("writes_halted_true", lambda op_id: {"operation_id": op_id, "state": "FAILED", "writes_halted": True}),
        )
        for family, version, scope in families:
            for label, build_reply in uncertain_replies:
                op_id = f"op-{family.lower()}-cancel-{label}"
                with self.subTest(family=family, case=label):
                    server = self._server(family, version)
                    with patch.object(server._bridge, "call", return_value=build_reply(op_id)) as call:
                        resp = self._call(server, "nx_cancel_operation", {"operation_id": op_id}, req_id=70)
                        call.assert_called_once_with("operation.cancel", {"operation_id": op_id})
                    self.assertFalse(resp["result"]["isError"])
                    self.assertIn(op_id, server._unknown_operation_ids)
                    self._assert_local_write_halt(server, op_id, scope=scope)

            with self.subTest(family=family, case="bridge_failure_outcome_unknown"):
                server = self._server(family, version)
                op_id = f"op-{family.lower()}-cancel-timeout"
                failure = BridgeFailure("BRIDGE_TIMEOUT", "cancel timed out", outcome_unknown=True)
                with patch.object(server._bridge, "call", side_effect=failure) as call:
                    resp = self._call(server, "nx_cancel_operation", {"operation_id": op_id}, req_id=71)["result"]
                    call.assert_called_once_with("operation.cancel", {"operation_id": op_id})
                self.assertTrue(resp["isError"])
                self.assertEqual(resp["structuredContent"]["error"]["code"], "BRIDGE_TIMEOUT")
                self.assertIn(op_id, server._unknown_operation_ids)
                self._assert_local_write_halt(server, op_id, scope=scope)

            with self.subTest(family=family, case="deterministic_cancel_does_not_halt"):
                server = self._server(family, version)
                op_id = f"op-{family.lower()}-cancel-ok"
                with patch.object(
                    server._bridge,
                    "call",
                    return_value={"operation_id": op_id, "state": "CANCELLED", "writes_halted": False},
                ) as call:
                    resp = self._call(server, "nx_cancel_operation", {"operation_id": op_id}, req_id=72)
                    call.assert_called_once_with("operation.cancel", {"operation_id": op_id})
                self.assertFalse(resp["result"]["isError"])
                self.assertEqual(server._unknown_operation_ids, set())
                with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as call:
                    next_resp = self._call(server, PREPARE_REVOLVE, self._base_revolve("op-after-cancel"), req_id=73)
                    call.assert_called_once()
                    self.assertFalse(next_resp["result"]["isError"])

    def test_model_read_unknown_bridge_failures_latch_local_halt_while_ordinary_reads_do_not(self) -> None:
        inspect_args = {"ownership_id": "owner-1", "binding_epoch": 1}
        families = (
            ("UG11", "11.0.0.33", "ug11_direct"),
            ("NX2506", "2506.0.0.0", "native_model"),
        )
        for family, version, scope in families:
            # 1) Exact Codex probe: M3_ANALYSIS_STATE_UNKNOWN with outcome_unknown=False and True
            for outcome_unknown in (False, True):
                with self.subTest(family=family, code="M3_ANALYSIS_STATE_UNKNOWN", outcome_unknown=outcome_unknown):
                    server = self._server(family, version)
                    failure = BridgeFailure(
                        "M3_ANALYSIS_STATE_UNKNOWN",
                        "native section cleanup failed",
                        outcome_unknown=outcome_unknown,
                    )
                    with patch.object(server._bridge, "call", side_effect=failure) as call:
                        resp = self._call(server, "nx_inspect_part", inspect_args, req_id=80)["result"]
                        call.assert_called_once_with("model.inspect_part", inspect_args)
                    self.assertTrue(resp["isError"])
                    self.assertEqual(resp["structuredContent"]["error"]["code"], "M3_ANALYSIS_STATE_UNKNOWN")
                    self.assertIn("unknown", resp["structuredContent"]["diagnostic"]["next_step"].lower())
                    expected_sentinel = "nx_inspect_part:M3_ANALYSIS_STATE_UNKNOWN"
                    self.assertEqual(server._unknown_operation_ids, {expected_sentinel})
                    self._assert_local_write_halt(server, expected_sentinel, scope=scope)

            # 2) All remaining UNKNOWN-class bridge failure codes also latch on model reads
            for code in (
                "PARAMETER_ANALYSIS_STATE_UNKNOWN",
                "REFERENCE_ANALYSIS_STATE_UNKNOWN",
                "ROLLBACK_UNVERIFIED",
                "SAVE_RESULT_UNKNOWN",
                "OPERATION_OUTCOME_UNKNOWN",
            ):
                with self.subTest(family=family, unknown_code=code):
                    server = self._server(family, version)
                    failure = BridgeFailure(code, "uncertain bridge state", outcome_unknown=False)
                    with patch.object(server._bridge, "call", side_effect=failure):
                        resp = self._call(server, "nx_inspect_part", inspect_args, req_id=81)["result"]
                    self.assertTrue(resp["isError"])
                    self.assertEqual(resp["structuredContent"]["error"]["code"], code)
                    expected_sentinel = f"nx_inspect_part:{code}"
                    self.assertEqual(server._unknown_operation_ids, {expected_sentinel})
                    self._assert_local_write_halt(server, expected_sentinel, scope=scope)

            # 3) Structured BridgeFailure details with writes_halted/outcome_unknown latch and surface sanitized details
            for detail_case, detail_payload, expected_id in (
                (
                    "writes_halted_sentinel",
                    {
                        "writes_halted": True,
                        "cleanup_stage": "section_dispose",
                        "cleanup_error_message": r"Failed on C:\private\secret.prt",
                    },
                    "nx_inspect_part:CLEANUP_HALT",
                ),
                (
                    "outcome_unknown_with_op_id",
                    {
                        "outcome_unknown": True,
                        "operation_id": "op-native-cleanup-9",
                        "cleanup_stage": "rollback_verify",
                    },
                    "op-native-cleanup-9",
                ),
            ):
                with self.subTest(family=family, detail_case=detail_case):
                    server = self._server(family, version)
                    failure = BridgeFailure(
                        "CLEANUP_HALT",
                        "native cleanup halted writes",
                        outcome_unknown=False,
                        details=detail_payload,
                    )
                    with patch.object(server._bridge, "call", side_effect=failure):
                        resp = self._call(server, "nx_inspect_part", inspect_args, req_id=82)["result"]
                    self.assertTrue(resp["isError"])
                    surfaced = resp["structuredContent"]["details"]
                    self.assertEqual(surfaced["cleanup_stage"], detail_payload["cleanup_stage"])
                    if "cleanup_error_message" in surfaced:
                        self.assertNotIn("secret.prt", surfaced["cleanup_error_message"])
                    self.assertEqual(server._unknown_operation_ids, {expected_id})
                    self._assert_local_write_halt(server, expected_id, scope=scope)

            # 4) Ordinary non-UNKNOWN model read failures remain strictly non-halting
            for ordinary_code in ("MODEL_READ_FAILED", "STALE_BINDING", "BODY_NOT_FOUND", "UNSUPPORTED_BODY"):
                with self.subTest(family=family, ordinary_code=ordinary_code):
                    server = self._server(family, version)
                    failure = BridgeFailure(ordinary_code, "ordinary deterministic read failure", outcome_unknown=False)
                    with patch.object(server._bridge, "call", side_effect=failure) as call:
                        resp = self._call(server, "nx_inspect_part", inspect_args, req_id=83)["result"]
                        call.assert_called_once_with("model.inspect_part", inspect_args)
                    self.assertTrue(resp["isError"])
                    self.assertEqual(resp["structuredContent"]["error"]["code"], ordinary_code)
                    self.assertNotIn("details", resp["structuredContent"])
                    self.assertEqual(server._unknown_operation_ids, set())
                    with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as call:
                        next_resp = self._call(
                            server, PREPARE_REVOLVE, self._base_revolve(f"op-after-{ordinary_code}"), req_id=84
                        )
                        call.assert_called_once()
                        self.assertFalse(next_resp["result"]["isError"])

    def test_jsonl_bridge_error_diagnostics_flow_to_server_details_and_local_halt(self) -> None:
        inspect_args = {"ownership_id": "owner-1", "binding_epoch": 1}
        wire_diagnostics = {
            "cleanup_stage": "dispose",
            "secondary_error": "section cleanup failed",
            "cleanup_error_message": r"Failed on C:\private\secret.prt",
        }
        wire_envelope = (
            json.dumps({
                "id": "1",
                "error": {
                    "code": "M3_ANALYSIS_STATE_UNKNOWN",
                    "message": "native section cleanup failed",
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

                messages: queue.Queue[object] = queue.Queue()
                messages.put(wire_envelope)
                with patch.object(server._bridge, "_ensure_process", return_value=(object(), messages)), \
                     patch.object(server._bridge, "_write_request"):
                    with self.assertRaises(BridgeFailure) as raised:
                        server._bridge._call_locked("model.inspect_part", inspect_args)
                self.assertEqual(raised.exception.code, "M3_ANALYSIS_STATE_UNKNOWN")
                self.assertFalse(raised.exception.outcome_unknown)
                self.assertEqual(raised.exception.details, wire_diagnostics)

                # Reset bridge request counter and exercise full JsonlBridge._call_locked -> McpServer path
                server._bridge._next_id = 1
                messages2: queue.Queue[object] = queue.Queue()
                messages2.put(wire_envelope)
                with patch.object(server._bridge, "_ensure_process", return_value=(object(), messages2)), \
                     patch.object(server._bridge, "_write_request"), \
                     patch.object(server._bridge, "call", side_effect=server._bridge._call_locked):
                    resp = self._call(server, "nx_inspect_part", inspect_args, req_id=90)["result"]
                self.assertTrue(resp["isError"])
                self.assertEqual(resp["structuredContent"]["error"]["code"], "M3_ANALYSIS_STATE_UNKNOWN")
                surfaced = resp["structuredContent"]["details"]
                self.assertEqual(surfaced["cleanup_stage"], "dispose")
                self.assertEqual(surfaced["secondary_error"], "section cleanup failed")
                self.assertNotIn("secret.prt", surfaced["cleanup_error_message"])
                self.assertIn("unknown", resp["structuredContent"]["diagnostic"]["next_step"].lower())
                expected_sentinel = "nx_inspect_part:M3_ANALYSIS_STATE_UNKNOWN"
                self.assertEqual(server._unknown_operation_ids, {expected_sentinel})
                self._assert_local_write_halt(server, expected_sentinel, scope=scope)

                retained_diag = {
                    "cleanup_stage": "delete_undo_mark",
                    "cleanup_error_code": "NX_CLEANUP_ERR",
                    "cleanup_exception_message": r"Failed on C:\Users\secret_user\private_model.prt",
                    "original_exception_message": r"While reading C:\Users\secret_user\private_model.prt",
                }
                halted_bridge_status = self._status(
                    scope,
                    writes_halted=True,
                    write_halt_reason="M3_ANALYSIS_STATE_UNKNOWN",
                    write_halt_diagnostics=dict(retained_diag),
                )

                # Local halt latched + retained write_halt_diagnostics -> sanitized in both structuredContent & text
                with patch.object(server._bridge, "call", return_value=dict(halted_bridge_status)):
                    local_halted_status = self._call(server, "nx_bridge_status", {}, req_id=91)["result"]
                for serialized in (
                    json.dumps(local_halted_status["structuredContent"]),
                    local_halted_status["content"][0]["text"],
                ):
                    self.assertNotIn("secret_user", serialized)
                    self.assertNotIn("private_model.prt", serialized)
                local_sc = local_halted_status["structuredContent"]
                self.assertTrue(local_sc["writes_halted"])
                self.assertEqual(local_sc["write_halt_diagnostics"]["cleanup_stage"], "delete_undo_mark")
                self.assertEqual(local_sc["write_halt_diagnostics"]["cleanup_error_code"], "NX_CLEANUP_ERR")

                # Local halt latched without write_halt_diagnostics -> does NOT inject an empty key
                with patch.object(server._bridge, "call", return_value=self._status(scope)):
                    no_diag_halted = self._call(server, "nx_bridge_status", {}, req_id=92)["result"]["structuredContent"]
                self.assertNotIn("write_halt_diagnostics", no_diag_halted)

                # Bridge-side halt ONLY (empty _unknown_operation_ids) -> still sanitized in both structuredContent & text
                bridge_only_server = self._server(family, version)
                self.assertEqual(bridge_only_server._unknown_operation_ids, set())
                with patch.object(bridge_only_server._bridge, "call", return_value=dict(halted_bridge_status)):
                    bridge_halted_status = self._call(bridge_only_server, "nx_bridge_status", {}, req_id=93)["result"]
                for serialized in (
                    json.dumps(bridge_halted_status["structuredContent"]),
                    bridge_halted_status["content"][0]["text"],
                ):
                    self.assertNotIn("secret_user", serialized)
                    self.assertNotIn("private_model.prt", serialized)
                bridge_sc = bridge_halted_status["structuredContent"]
                self.assertTrue(bridge_sc["writes_halted"])
                self.assertEqual(bridge_sc["write_halt_diagnostics"]["cleanup_stage"], "delete_undo_mark")
                self.assertEqual(bridge_sc["write_halt_diagnostics"]["cleanup_error_code"], "NX_CLEANUP_ERR")

                # Ordinary unhalted status without write_halt_diagnostics -> does NOT inject an empty key
                with patch.object(bridge_only_server._bridge, "call", return_value=self._status(scope)):
                    ordinary_status = self._call(bridge_only_server, "nx_bridge_status", {}, req_id=94)["result"]["structuredContent"]
                self.assertNotIn("write_halt_diagnostics", ordinary_status)

        # Fallback: error.details is also parsed into BridgeFailure.details when error.diagnostics is absent
        base = Path(self._temp.name) / "details-fallback"
        base.mkdir(parents=True, exist_ok=True)
        token_file = base / "bridge.token"
        token_file.write_text("0" * 64, encoding="utf-8")
        bridge = JsonlBridge(BridgeConfig("fallback-pipe", token_file, base / "M2JsonlHelper.exe"))
        fallback_details = {"writes_halted": True, "stage": "reopen"}
        fallback_line = (
            json.dumps({
                "id": "1",
                "error": {
                    "code": "SAVE_RESULT_UNKNOWN",
                    "message": "save reopen uncertain",
                    "details": fallback_details,
                },
            }) + "\n"
        ).encode("utf-8")
        fallback_queue: queue.Queue[object] = queue.Queue()
        fallback_queue.put(fallback_line)
        with patch.object(bridge, "_ensure_process", return_value=(object(), fallback_queue)), \
             patch.object(bridge, "_write_request"):
            with self.assertRaises(BridgeFailure) as fallback_raised:
                bridge._call_locked("operation.save_copy", {})
        self.assertEqual(fallback_raised.exception.details, fallback_details)


if __name__ == "__main__":
    unittest.main()
