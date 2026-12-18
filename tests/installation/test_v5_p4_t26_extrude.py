"""Offline V5 P4 T26 nx_prepare_extrude contract, capabilities, and halt tests."""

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


PREPARE_EXTRUDE = "nx_prepare_extrude"
EXECUTE_PLAN = "nx_execute_plan"
VERIFY_PART = "nx_verify_part"
SAVE_COPY = "nx_save_copy"
EXTRUDE_OP = "operation.prepare_extrude"


class Ug11P4T26ExtrudeTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p4-t26-")
        self.addCleanup(self._temp.cleanup)
        self.server = self._server("UG11", "11.0.0.33")

    def _server(self, family: str, version: str) -> McpServer:
        base = Path(self._temp.name) / family
        server = McpServer(BridgeConfig(
            pipe_name=f"{family}-p4-t26-test",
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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "t26", "version": "1"}},
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server

    def _call(self, server: McpServer, name: str, arguments: dict, req_id: int = 2) -> dict:
        return server.handle_message({
            "jsonrpc": "2.0", "id": req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def _base_extrude(self, operation_id: str = "op-ext-1", **extra) -> dict:
        payload = {
            "operation_id": operation_id,
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "2",
            "sketch_id": "SKETCH_000",
            "mode": "create",
            "direction": "positive",
            "extent": "finite",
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
            "target_path": r"C:\temp\out.prt",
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
        with patch.object(server._bridge, "call", return_value=self._status(scope)):
            caps = self._call(server, "nx_get_capabilities", {}, req_id=50)["result"]["structuredContent"]
            status = self._call(server, "nx_bridge_status", {}, req_id=51)["result"]["structuredContent"]
        for report in (caps, status):
            self.assertTrue(report["writes_halted"])
            self.assertEqual(report["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
            self.assertFalse(report["model_write_enabled"])
            self.assertEqual(report["unknown_operation_ids"], [operation_id])
        self.assertFalse(caps["model_save_copy_enabled"])

        blocked_calls = [
            (PREPARE_EXTRUDE, self._base_extrude("op-blocked-ext", depth_mm=10)),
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
            PREPARE_EXTRUDE,
            EXECUTE_PLAN,
            VERIFY_PART,
            SAVE_COPY,
            "nx_inspect_part",
            "nx_prepare_operation",
        }
        self.assertTrue(required_tools.issubset(_UG11_DIRECT_TOOLS))

        caps = self._caps(self.server, self._status())
        self.assertEqual(caps["bridge_family"], "UG11")
        self.assertEqual(caps["model_adapter_scope"], "ug11_direct")
        self.assertIn(EXTRUDE_OP, caps["available_operations"])
        self.assertIn(EXTRUDE_OP, caps["model_native_geometry_support"]["prepare_operations"])

        extrude = caps["model_native_geometry_support"]["extrude"]
        self.assertEqual(extrude["operation"], EXTRUDE_OP)
        self.assertEqual(extrude["modes"], ["create", "unite", "subtract"])
        self.assertEqual(extrude["directions"], ["positive", "negative"])
        self.assertEqual(extrude["extents"], ["finite", "through_all"])
        self.assertEqual(extrude["through_all_modes"], ["unite", "subtract"])
        self.assertEqual(extrude["profile_output"]["values"], ["solid", "sheet"])
        self.assertEqual(extrude["profile_output"]["default"], "solid")
        self.assertIn("create", extrude["profile_output"]["sheet_requires"])
        self.assertIn("finite", extrude["profile_output"]["sheet_requires"])
        self.assertIn("open and closed", extrude["profile_output"]["sheet_requires"])
        self.assertTrue(extrude["profile_output"]["sheet_native_verification"])
        self.assertEqual(extrude["unsupported_profile_error"], "UNSUPPORTED_PROFILE")
        self.assertEqual(len(extrude["supported_profiles"]), 2)
        limitations = caps["model_native_geometry_support"]["limitations"]
        self.assertIsInstance(limitations, list)
        self.assertTrue(
            any(
                "M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED" in item
                and "subtract" in item.lower()
                and "FACE_SELECTOR" in item
                for item in limitations
            ),
            limitations,
        )
        for field in (
            "profiles_per_sketch",
            "section_selection",
            "finite_limits",
            "through_all_start",
            "through_all_dependency_boundary",
            "boolean_target",
        ):
            self.assertIsInstance(extrude[field], str)
            self.assertTrue(extrude[field])

        gating_cases = [
            ({}, True),
            ({"ownership_state": "HUMAN_OWNED", "model_read_available": False}, False),
            ({"writes_halted": True, "write_halt_reason": "BRIDGE_HALTED"}, False),
            ({"model_write_enabled": False}, False),
        ]
        for overrides, expected in gating_cases:
            with self.subTest(overrides=overrides):
                gated = self._caps(self.server, self._status(**overrides))
                self.assertIs(gated["model_write_enabled"], expected)

        self.server._unknown_operation_ids.add("op-local-unknown")
        try:
            halted = self._caps(self.server, self._status())
            self.assertFalse(halted["model_write_enabled"])
            self.assertFalse(halted["model_save_copy_enabled"])
            self.assertTrue(halted["writes_halted"])
            self.assertEqual(halted["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
            self.assertEqual(halted["unknown_operation_ids"], ["op-local-unknown"])
        finally:
            self.server._unknown_operation_ids.discard("op-local-unknown")

    def test_valid_prepare_extrude_dispatch_and_wire_normalization(self) -> None:
        cases = [
            (
                "legacy_depth",
                self._base_extrude("op-legacy", depth_mm=12.5),
                {
                    "operation_id": "op-legacy", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "direction": "positive", "extent": "finite", "profile_output": "solid",
                    "start_offset_mm": 0, "end_offset_mm": 12.5,
                },
            ),
            (
                "bidirectional_negative",
                self._base_extrude("op-bidir", direction="negative", start_offset_mm=-4, end_offset_mm=16),
                {
                    "operation_id": "op-bidir", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "direction": "negative", "extent": "finite", "profile_output": "solid",
                    "start_offset_mm": -4, "end_offset_mm": 16,
                },
            ),
            (
                "shifted_positive_finite",
                self._base_extrude("op-shift-pos", start_offset_mm=5, end_offset_mm=17),
                {
                    "operation_id": "op-shift-pos", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "direction": "positive", "extent": "finite", "profile_output": "solid",
                    "start_offset_mm": 5, "end_offset_mm": 17,
                },
            ),
            (
                "shifted_negative_finite",
                self._base_extrude("op-shift-neg", start_offset_mm=-12, end_offset_mm=-3),
                {
                    "operation_id": "op-shift-neg", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "direction": "positive", "extent": "finite", "profile_output": "solid",
                    "start_offset_mm": -12, "end_offset_mm": -3,
                },
            ),
            (
                "sheet_create_finite_depth",
                self._base_extrude("op-sheet-depth", profile_output="sheet", depth_mm=8),
                {
                    "operation_id": "op-sheet-depth", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "direction": "positive", "extent": "finite", "profile_output": "sheet",
                    "start_offset_mm": 0, "end_offset_mm": 8,
                },
            ),
            (
                "sheet_create_finite_offsets",
                self._base_extrude(
                    "op-sheet-off", direction="negative", profile_output="sheet",
                    start_offset_mm=-2, end_offset_mm=6,
                ),
                {
                    "operation_id": "op-sheet-off", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "create",
                    "direction": "negative", "extent": "finite", "profile_output": "sheet",
                    "start_offset_mm": -2, "end_offset_mm": 6,
                },
            ),
            (
                "unite_finite",
                self._base_extrude("op-unite-fin", mode="unite", target_body_id="BODY_1", depth_mm=10),
                {
                    "operation_id": "op-unite-fin", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "unite",
                    "direction": "positive", "extent": "finite", "profile_output": "solid",
                    "start_offset_mm": 0, "end_offset_mm": 10, "target_body_id": "BODY_1",
                },
            ),
            (
                "subtract_finite",
                self._base_extrude(
                    "op-sub-fin", mode="subtract", direction="negative",
                    target_body_id="BODY_2", start_offset_mm=-1, end_offset_mm=9,
                ),
                {
                    "operation_id": "op-sub-fin", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "subtract",
                    "direction": "negative", "extent": "finite", "profile_output": "solid",
                    "start_offset_mm": -1, "end_offset_mm": 9, "target_body_id": "BODY_2",
                },
            ),
            (
                "unite_through_all_default_start",
                self._base_extrude("op-unite-ta-def", mode="unite", extent="through_all", target_body_id="BODY_1"),
                {
                    "operation_id": "op-unite-ta-def", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "unite",
                    "direction": "positive", "extent": "through_all", "profile_output": "solid",
                    "start_offset_mm": 0, "target_body_id": "BODY_1",
                },
            ),
            (
                "unite_through_all_signed_start",
                self._base_extrude(
                    "op-unite-ta-signed", mode="unite", direction="negative",
                    extent="through_all", target_body_id="BODY_1", start_offset_mm=-2,
                ),
                {
                    "operation_id": "op-unite-ta-signed", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "unite",
                    "direction": "negative", "extent": "through_all", "profile_output": "solid",
                    "start_offset_mm": -2, "target_body_id": "BODY_1",
                },
            ),
            (
                "subtract_through_all_default_start",
                self._base_extrude("op-sub-ta-def", mode="subtract", extent="through_all", target_body_id="BODY_2"),
                {
                    "operation_id": "op-sub-ta-def", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "subtract",
                    "direction": "positive", "extent": "through_all", "profile_output": "solid",
                    "start_offset_mm": 0, "target_body_id": "BODY_2",
                },
            ),
            (
                "subtract_through_all_signed_start",
                self._base_extrude(
                    "op-sub-ta-signed", mode="subtract", extent="through_all",
                    target_body_id="BODY_2", start_offset_mm=-2,
                ),
                {
                    "operation_id": "op-sub-ta-signed", "ownership_id": "owner-1", "binding_epoch": 1,
                    "revision_id": "2", "sketch_id": "SKETCH_000", "mode": "subtract",
                    "direction": "positive", "extent": "through_all", "profile_output": "solid",
                    "start_offset_mm": -2, "target_body_id": "BODY_2",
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
                        resp = self._call(server, PREPARE_EXTRUDE, args, req_id=idx)
                        call.assert_called_once_with(EXTRUDE_OP, expected_wire)
                        dispatched = call.call_args[0][1]
                        self.assertNotIn("depth_mm", dispatched)
                        if expected_wire["extent"] == "through_all":
                            self.assertNotIn("end_offset_mm", dispatched)
                    self.assertNotIn("error", resp)
                    self.assertFalse(resp["result"]["isError"])
                    self.assertEqual(resp["result"]["structuredContent"]["command"], EXTRUDE_OP)

    def test_invalid_prepare_extrude_rejected_before_dispatch(self) -> None:
        missing_sketch = self._base_extrude("op-missing-sketch", depth_mm=10)
        missing_sketch.pop("sketch_id")

        invalid_cases = [
            ("create_through_all", self._base_extrude(mode="create", extent="through_all")),
            ("create_with_target", self._base_extrude(mode="create", depth_mm=10, target_body_id="BODY_1")),
            ("unite_missing_target", self._base_extrude(mode="unite", depth_mm=10)),
            ("subtract_missing_target", self._base_extrude(mode="subtract", depth_mm=10)),
            ("unite_empty_target", self._base_extrude(mode="unite", depth_mm=10, target_body_id="   ")),
            ("sheet_unite", self._base_extrude(mode="unite", profile_output="sheet", depth_mm=10, target_body_id="BODY_1")),
            ("sheet_subtract", self._base_extrude(mode="subtract", profile_output="sheet", depth_mm=10, target_body_id="BODY_1")),
            ("sheet_create_through_all", self._base_extrude(mode="create", extent="through_all", profile_output="sheet")),
            ("sheet_unite_through_all", self._base_extrude(mode="unite", extent="through_all", profile_output="sheet", target_body_id="BODY_1")),
            ("depth_with_start", self._base_extrude(depth_mm=10, start_offset_mm=0)),
            ("depth_with_end", self._base_extrude(depth_mm=10, end_offset_mm=10)),
            ("depth_with_both", self._base_extrude(depth_mm=10, start_offset_mm=0, end_offset_mm=10)),
            ("through_all_with_depth", self._base_extrude(mode="subtract", extent="through_all", target_body_id="BODY_1", depth_mm=10)),
            ("through_all_with_end", self._base_extrude(mode="subtract", extent="through_all", target_body_id="BODY_1", end_offset_mm=10)),
            ("through_all_with_pair", self._base_extrude(mode="unite", extent="through_all", target_body_id="BODY_1", start_offset_mm=0, end_offset_mm=10)),
            ("finite_end_equals_start", self._base_extrude(start_offset_mm=5, end_offset_mm=5)),
            ("finite_end_less_than_start", self._base_extrude(start_offset_mm=5, end_offset_mm=2)),
            ("finite_only_start", self._base_extrude(start_offset_mm=0)),
            ("finite_only_end", self._base_extrude(end_offset_mm=10)),
            ("finite_no_limits", self._base_extrude()),
            ("finite_zero_depth", self._base_extrude(depth_mm=0)),
            ("finite_negative_depth", self._base_extrude(depth_mm=-3)),
            ("nan_depth", self._base_extrude(depth_mm=float("nan"))),
            ("inf_depth", self._base_extrude(depth_mm=float("inf"))),
            ("ninf_start", self._base_extrude(start_offset_mm=float("-inf"), end_offset_mm=5)),
            ("nan_end", self._base_extrude(start_offset_mm=0, end_offset_mm=float("nan"))),
            ("overflow_span", self._base_extrude(start_offset_mm=-1e308, end_offset_mm=1e308)),
            ("through_all_inf_start", self._base_extrude(mode="unite", extent="through_all", target_body_id="BODY_1", start_offset_mm=float("inf"))),
            ("bool_depth", self._base_extrude(depth_mm=True)),
            ("bool_start", self._base_extrude(start_offset_mm=False, end_offset_mm=5)),
            ("bool_end", self._base_extrude(start_offset_mm=0, end_offset_mm=True)),
            ("bool_through_all_start", self._base_extrude(mode="subtract", extent="through_all", target_body_id="BODY_1", start_offset_mm=True)),
            ("bool_binding_epoch", self._base_extrude(binding_epoch=True, depth_mm=10)),
            ("invalid_mode", self._base_extrude(mode="intersect", depth_mm=10)),
            ("invalid_direction", self._base_extrude(direction="both", depth_mm=10)),
            ("invalid_extent", self._base_extrude(extent="to_face", depth_mm=10)),
            ("invalid_profile_output", self._base_extrude(profile_output="wire", depth_mm=10)),
            ("nonstring_mode", self._base_extrude(mode=1, depth_mm=10)),
            ("extra_field", self._base_extrude(depth_mm=10, unknown_field=True)),
            ("missing_sketch_id", missing_sketch),
        ]

        for family, version in (("UG11", "11.0.0.33"), ("NX2506", "2506.0.0.0")):
            server = self._server(family, version)
            with patch.object(server._bridge, "call") as call:
                for idx, (label, args) in enumerate(invalid_cases, start=100):
                    with self.subTest(family=family, case=label):
                        resp = self._call(server, PREPARE_EXTRUDE, args, req_id=idx)
                        self.assertIn("error", resp, f"expected -32602 for {label}")
                        self.assertEqual(resp["error"]["code"], -32602)
                call.assert_not_called()

    def test_rolled_back_execute_plan_does_not_halt_writes(self) -> None:
        for code in ("M3_BOOLEAN_NO_EFFECT", "F12_MODEL_PRESERVATION_FAILED"):
            with self.subTest(code=code):
                server = self._server("UG11", "11.0.0.33")
                rolled_back = {
                    "operation_id": f"op-rb-{code}",
                    "state": "FAILED",
                    "writes_halted": False,
                    "error": {"code": code, "message": "rolled back cleanly"},
                    "result": {"mutation_state": "ROLLED_BACK", "verified": False},
                }
                with patch.object(server._bridge, "call", return_value=rolled_back) as call:
                    resp = self._call(server, EXECUTE_PLAN, self._execute_args(f"op-rb-{code}"))
                    call.assert_called_once()
                self.assertEqual(resp["result"]["structuredContent"]["result"]["mutation_state"], "ROLLED_BACK")
                self.assertEqual(server._unknown_operation_ids, set())

                caps = self._caps(server, self._status())
                self.assertFalse(caps["writes_halted"])
                self.assertTrue(caps["model_write_enabled"])

                with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as call:
                    self._call(server, PREPARE_EXTRUDE, self._base_extrude("op-next-ext", depth_mm=10))
                    self._call(server, EXECUTE_PLAN, self._execute_args("op-next-exec"))
                    self.assertEqual(call.call_count, 2)

    def test_verify_part_mismatch_does_not_halt_writes(self) -> None:
        mismatch_responses = [
            {
                "operation_id": "op-ver-fail",
                "state": "FAILED",
                "writes_halted": False,
                "error": {"code": "UG11_VERIFICATION_FAILED", "message": "measured geometry mismatch"},
                "result": {"verified": False},
            },
            {
                "operation_id": "op-ver-unverified",
                "state": "SUCCEEDED",
                "writes_halted": False,
                "result": {"verified": False},
            },
        ]
        for payload in mismatch_responses:
            with self.subTest(state=payload["state"]):
                server = self._server("UG11", "11.0.0.33")
                with patch.object(server._bridge, "call", return_value=payload) as call:
                    resp = self._call(server, VERIFY_PART, self._verify_args(payload["operation_id"]))
                    call.assert_called_once()
                self.assertIs(resp["result"]["structuredContent"]["result"]["verified"], False)
                self.assertEqual(server._unknown_operation_ids, set())

                caps = self._caps(server, self._status())
                self.assertFalse(caps["writes_halted"])
                self.assertTrue(caps["model_write_enabled"])

                with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as call:
                    self._call(server, PREPARE_EXTRUDE, self._base_extrude("op-after-ver", depth_mm=5))
                    call.assert_called_once()

    def test_prepare_extrude_unknown_and_bridge_failure_halt_behavior(self) -> None:
        # 1) Bridge returns UNKNOWN state (M3_ANALYSIS_STATE_UNKNOWN) -> local write halt
        unknown_reply = {
            "operation_id": "op-prep-unk",
            "state": "UNKNOWN",
            "writes_halted": True,
            "error": {"code": "M3_ANALYSIS_STATE_UNKNOWN", "message": "analysis state unknown"},
        }
        with patch.object(self.server._bridge, "call", return_value=unknown_reply) as call:
            resp = self._call(self.server, PREPARE_EXTRUDE, self._base_extrude("op-prep-unk", depth_mm=10))
            call.assert_called_once()
        body = resp["result"]["structuredContent"]
        self.assertEqual(body["operation_id"], "op-prep-unk")
        self.assertEqual(body["state"], "UNKNOWN")
        self.assertEqual(body["error"]["code"], "M3_ANALYSIS_STATE_UNKNOWN")
        self.assertIn("do not replay", body["diagnostic"]["next_step"])
        self._assert_local_write_halt(self.server, "op-prep-unk")

        self.server._unknown_operation_ids.clear()
        with patch.object(self.server._bridge, "call", return_value={"state": "QUEUED"}) as call:
            unblocked = self._call(self.server, PREPARE_EXTRUDE, self._base_extrude("op-prep-after-clear", depth_mm=10))
            call.assert_called_once()
            self.assertFalse(unblocked["result"]["isError"])

        # 2) Bridge raises BridgeFailure(outcome_unknown=True) -> local write halt
        server2 = self._server("UG11", "11.0.0.33")
        failure = BridgeFailure("BRIDGE_TIMEOUT", "timed out", outcome_unknown=True)
        with patch.object(server2._bridge, "call", side_effect=failure) as call:
            resp = self._call(server2, PREPARE_EXTRUDE, self._base_extrude("op-prep-timeout", depth_mm=10))["result"]
            call.assert_called_once()
        self.assertTrue(resp["isError"])
        self.assertEqual(resp["structuredContent"]["error"]["code"], "BRIDGE_TIMEOUT")
        self._assert_local_write_halt(server2, "op-prep-timeout")

        # 3) Known deterministic BridgeFailure(outcome_unknown=False) does NOT halt writes
        server3 = self._server("UG11", "11.0.0.33")
        known_failure = BridgeFailure("UNSUPPORTED_PROFILE", "open profile for solid", outcome_unknown=False)
        with patch.object(server3._bridge, "call", side_effect=known_failure):
            resp = self._call(server3, PREPARE_EXTRUDE, self._base_extrude("op-prep-known-err", depth_mm=10))["result"]
        self.assertTrue(resp["isError"])
        self.assertEqual(resp["structuredContent"]["error"]["code"], "UNSUPPORTED_PROFILE")
        self.assertEqual(server3._unknown_operation_ids, set())
        with patch.object(server3._bridge, "call", return_value={"state": "QUEUED"}) as call:
            self._call(server3, PREPARE_EXTRUDE, self._base_extrude("op-prep-retry", depth_mm=10))
            call.assert_called_once()

    def test_execute_plan_unknown_and_bridge_failure_halt_behavior(self) -> None:
        # 1) Direct UNKNOWN state from operation.execute_plan (ROLLBACK_UNVERIFIED)
        unknown_exec = {
            "operation_id": "op-exec-unk",
            "state": "UNKNOWN",
            "writes_halted": True,
            "error": {"code": "ROLLBACK_UNVERIFIED", "message": "rollback could not be verified"},
        }
        with patch.object(self.server._bridge, "call", return_value=unknown_exec) as call:
            resp = self._call(self.server, EXECUTE_PLAN, self._execute_args("op-exec-unk"))
            call.assert_called_once()
        body = resp["result"]["structuredContent"]
        self.assertEqual(body["operation_id"], "op-exec-unk")
        self.assertEqual(body["state"], "UNKNOWN")
        self.assertEqual(body["error"]["code"], "ROLLBACK_UNVERIFIED")
        self.assertIn("do not replay", body["diagnostic"]["next_step"])
        self._assert_local_write_halt(self.server, "op-exec-unk")

        self.server._unknown_operation_ids.clear()
        with patch.object(self.server._bridge, "call", return_value={"state": "QUEUED"}) as call:
            self._call(self.server, EXECUTE_PLAN, self._execute_args("op-exec-after-clear"))
            call.assert_called_once()

        # 2) BridgeFailure(outcome_unknown=True) during operation.execute_plan
        server2 = self._server("UG11", "11.0.0.33")
        failure = BridgeFailure("TRANSPORT_ERROR", "pipe broken", outcome_unknown=True)
        with patch.object(server2._bridge, "call", side_effect=failure) as call:
            resp = self._call(server2, EXECUTE_PLAN, self._execute_args("op-exec-timeout"))["result"]
            call.assert_called_once()
        self.assertTrue(resp["isError"])
        self.assertEqual(resp["structuredContent"]["error"]["code"], "TRANSPORT_ERROR")
        self._assert_local_write_halt(server2, "op-exec-timeout")

        # 3) Polling UNKNOWN via nx_get_operation also triggers local write halt
        server3 = self._server("UG11", "11.0.0.33")
        polled_unknown = {
            "operation_id": "op-exec-polled-unk",
            "kind": "execute_plan",
            "state": "UNKNOWN",
            "error": {"code": "ROLLBACK_UNVERIFIED", "message": "rollback unverified"},
        }
        with patch.object(server3._bridge, "call", return_value=polled_unknown) as call:
            self._call(server3, "nx_get_operation", {"operation_id": "op-exec-polled-unk"})
            call.assert_called_once_with("operation.get", {"operation_id": "op-exec-polled-unk"})
        self._assert_local_write_halt(server3, "op-exec-polled-unk")

    def test_nx2506_extrude_capabilities_and_halt_parity(self) -> None:
        ug11_caps = self._caps(self.server, self._status("ug11_direct"))
        nx2506 = self._server("NX2506", "2506.0.0.0")
        nx2506_caps = self._caps(nx2506, self._status("native_model"))

        self.assertIn(EXTRUDE_OP, nx2506_caps["available_operations"])
        self.assertIn(EXTRUDE_OP, nx2506_caps["model_native_geometry_support"]["prepare_operations"])
        nx2506_ext = nx2506_caps["model_native_geometry_support"]["extrude"]
        ug11_ext = ug11_caps["model_native_geometry_support"]["extrude"]

        self.assertIn("NX2506", nx2506_ext["native_acceptance_status"])
        shared_keys = (
            "supported_profiles",
            "profiles_per_sketch",
            "unsupported_profile_error",
            "section_selection",
            "profile_output",
            "modes",
            "directions",
            "extents",
            "through_all_modes",
            "finite_limits",
            "through_all_start",
            "through_all_dependency_boundary",
            "boolean_target",
        )
        for key in shared_keys:
            with self.subTest(key=key):
                self.assertEqual(ug11_ext[key], nx2506_ext[key])
        for family_label, caps in (("UG11", ug11_caps), ("NX2506", nx2506_caps)):
            with self.subTest(family=family_label, check="m4_limitation"):
                limitations = caps["model_native_geometry_support"]["limitations"]
                self.assertTrue(any("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED" in item for item in limitations))

        unknown_exec = {"operation_id": "op-nx2506-unk", "state": "UNKNOWN"}
        with patch.object(nx2506._bridge, "call", return_value=unknown_exec):
            self._call(nx2506, EXECUTE_PLAN, self._execute_args("op-nx2506-unk"))
        self._assert_local_write_halt(nx2506, "op-nx2506-unk", scope="native_model")

    def test_uncertain_operation_outcomes_latch_local_write_halt(self) -> None:
        families = (
            ("UG11", "11.0.0.33", "ug11_direct"),
            ("NX2506", "2506.0.0.0", "native_model"),
        )
        uncertain_shapes = (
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
        tools = (
            (PREPARE_EXTRUDE, lambda op_id: self._base_extrude(op_id, depth_mm=10)),
            (EXECUTE_PLAN, lambda op_id: self._execute_args(op_id)),
            (
                VERIFY_PART,
                lambda op_id: {
                    "operation_id": op_id,
                    "ownership_id": "owner-1",
                    "binding_epoch": 1,
                    "execute_operation_id": "exec-prior",
                },
            ),
            (
                "nx_save_copy",
                lambda op_id: {
                    "operation_id": op_id,
                    "ownership_id": "owner-1",
                    "binding_epoch": 1,
                    "target_path": r"C:\temp\t26-uncertain-copy.prt",
                    "reopen": True,
                },
            ),
            ("nx_get_operation", lambda op_id: {"operation_id": op_id}),
        )

        for family, version, scope in families:
            for tool, build_args in tools:
                for label, build_reply in uncertain_shapes:
                    op_id = f"op-{family.lower()}-{tool}-{label}"
                    with self.subTest(family=family, tool=tool, case=label):
                        server = self._server(family, version)
                        with patch.object(server._bridge, "call", return_value=build_reply(op_id)) as call:
                            self._call(server, tool, build_args(op_id), req_id=10)
                            call.assert_called_once()
                        self.assertIn(op_id, server._unknown_operation_ids)
                        self._assert_local_write_halt(server, op_id, scope=scope)

                # Deterministic FAILED / ROLLED_BACK with writes_halted=False remains non-halting
                clean_op = f"op-{family.lower()}-{tool}-clean-fail"
                clean_reply = {
                    "operation_id": clean_op,
                    "state": "FAILED",
                    "writes_halted": False,
                    "outcome_unknown": False,
                    "result": {"mutation_state": "ROLLED_BACK", "writes_halted": False, "outcome_unknown": False},
                }
                with self.subTest(family=family, tool=tool, case="deterministic_rolled_back"):
                    server = self._server(family, version)
                    with patch.object(server._bridge, "call", return_value=clean_reply) as call:
                        self._call(server, tool, build_args(clean_op), req_id=11)
                        call.assert_called_once()
                    self.assertEqual(server._unknown_operation_ids, set())
                    with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as call:
                        self._call(server, PREPARE_EXTRUDE, self._base_extrude("op-after-clean-ext", depth_mm=5), req_id=12)
                        self._call(server, EXECUTE_PLAN, self._execute_args("op-after-clean-exec"), req_id=13)
                        self.assertEqual(call.call_count, 2)

    def test_with_local_write_halt_unions_unknown_ids_and_preserves_bridge_reason(self) -> None:
        families = (
            ("UG11", "11.0.0.33", "ug11_direct"),
            ("NX2506", "2506.0.0.0", "native_model"),
        )
        for family, version, scope in families:
            with self.subTest(family=family, case="union_and_preserve_bridge_reason"):
                server = self._server(family, version)
                server._unknown_operation_ids.update({"op-client-a", "op-shared"})
                bridge_status = self._status(
                    scope,
                    writes_halted=True,
                    write_halt_reason="ROLLBACK_UNVERIFIED",
                    unknown_operation_ids=["op-bridge-z", "op-shared"],
                )
                merged = server._with_local_write_halt(bridge_status)
                self.assertTrue(merged["writes_halted"])
                self.assertEqual(merged["write_halt_reason"], "ROLLBACK_UNVERIFIED")
                self.assertEqual(merged["unknown_operation_ids"], ["op-bridge-z", "op-client-a", "op-shared"])
                self.assertFalse(merged["model_write_enabled"])

                with patch.object(server._bridge, "call", return_value=bridge_status):
                    status_report = self._call(server, "nx_bridge_status", {}, req_id=60)["result"]["structuredContent"]
                    caps_report = self._call(server, "nx_get_capabilities", {}, req_id=61)["result"]["structuredContent"]
                for report in (status_report, caps_report):
                    self.assertTrue(report["writes_halted"])
                    self.assertEqual(report["write_halt_reason"], "ROLLBACK_UNVERIFIED")
                    self.assertEqual(report["unknown_operation_ids"], ["op-bridge-z", "op-client-a", "op-shared"])
                    self.assertFalse(report["model_write_enabled"])
                self.assertFalse(caps_report["model_save_copy_enabled"])

            for empty_reason in (None, "", "   "):
                with self.subTest(family=family, case="fallback_reason", empty_reason=empty_reason):
                    server = self._server(family, version)
                    server._unknown_operation_ids.add("op-client-2")
                    bridge_status = self._status(
                        scope,
                        writes_halted=False,
                        write_halt_reason=empty_reason,
                        unknown_operation_ids=["op-bridge-1"],
                    )
                    with patch.object(server._bridge, "call", return_value=bridge_status):
                        status_report = self._call(server, "nx_bridge_status", {}, req_id=62)["result"]["structuredContent"]
                        caps_report = self._call(server, "nx_get_capabilities", {}, req_id=63)["result"]["structuredContent"]
                    for report in (status_report, caps_report):
                        self.assertTrue(report["writes_halted"])
                        self.assertEqual(report["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
                        self.assertEqual(report["unknown_operation_ids"], ["op-bridge-1", "op-client-2"])
                        self.assertFalse(report["model_write_enabled"])

            with self.subTest(family=family, case="reference_read_unknown_priority"):
                server = self._server(family, version)
                server._unknown_operation_ids.add("op-client-ref")
                server._unknown_reference_read = True
                bridge_status = self._status(
                    scope,
                    writes_halted=True,
                    write_halt_reason="ROLLBACK_UNVERIFIED",
                    unknown_operation_ids=["op-bridge-ref"],
                )
                merged = server._with_local_write_halt(bridge_status)
                self.assertTrue(merged["writes_halted"])
                self.assertEqual(merged["write_halt_reason"], "REFERENCE_READ_OUTCOME_UNKNOWN")
                self.assertEqual(merged["unknown_operation_ids"], ["op-bridge-ref", "op-client-ref"])
                self.assertFalse(merged["model_read_enabled"])
                self.assertFalse(merged["model_read_available"])


if __name__ == "__main__":
    unittest.main()
