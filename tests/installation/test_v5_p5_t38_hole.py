"""Offline V5 P5 T38 nx_prepare_hole contract, capabilities, and write-halt tests."""

from __future__ import annotations

import json
from pathlib import Path
import queue
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src"))

from nx_sketch_mcp.bridge import BridgeFailure
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, _UG11_DIRECT_TOOLS


TOOL = "nx_prepare_hole"
OP = "operation.prepare_hole"
ADAPTER = "model_hole_adapter_available"
WRITE = "model_hole_write_enabled"
NATIVE = "model_native_geometry_support"
FAMILIES = {"UG11": ("11.0.0.33", "ug11_direct"), "NX2506": ("2506.0.0.0", "native_model")}

COMMON = {
    "operation_id": "hole-1",
    "ownership_id": "owner-1",
    "binding_epoch": 1,
    "revision_id": "2",
    "target_body_id": "BODY_1",
    "position_mm": [20.0, 20.0, 20.0],
    "direction": [0.0, 0.0, -1.0],
}

VARIANTS = {
    ("simple", "blind"): {**COMMON, "kind": "simple", "depth_mode": "blind", "diameter_mm": 8.0, "hole_depth_mm": 10.0},
    ("simple", "through"): {**COMMON, "kind": "simple", "depth_mode": "through", "diameter_mm": 8.0},
    ("counterbore", "blind"): {
        **COMMON,
        "kind": "counterbore",
        "depth_mode": "blind",
        "diameter_mm": 6.6,
        "hole_depth_mm": 14.0,
        "counterbore_diameter_mm": 11.0,
        "counterbore_depth_mm": 6.0,
    },
    ("counterbore", "through"): {
        **COMMON,
        "kind": "counterbore",
        "depth_mode": "through",
        "diameter_mm": 6.6,
        "counterbore_diameter_mm": 11.0,
        "counterbore_depth_mm": 6.0,
    },
    ("countersink", "blind"): {
        **COMMON,
        "kind": "countersink",
        "depth_mode": "blind",
        "diameter_mm": 6.0,
        "hole_depth_mm": 12.0,
        "countersink_diameter_mm": 10.0,
        "countersink_angle_deg": 90.0,
    },
    ("countersink", "through"): {
        **COMMON,
        "kind": "countersink",
        "depth_mode": "through",
        "diameter_mm": 6.0,
        "countersink_diameter_mm": 10.0,
        "countersink_angle_deg": 90.0,
    },
    ("threaded", "blind"): {
        **COMMON,
        "kind": "threaded",
        "depth_mode": "blind",
        "hole_depth_mm": 14.0,
        "thread_standard": "Metric Coarse",
        "thread_size": "M8x1.25",
        "radial_engage": "0.75",
        "pitch_mm": 1.25,
        "hand": "right",
        "thread_depth_mm": 10.0,
    },
    ("threaded", "through"): {
        **COMMON,
        "kind": "threaded",
        "depth_mode": "through",
        "thread_standard": "Metric Coarse",
        "thread_size": "M8x1.25",
        "radial_engage": "0.75",
        "pitch_mm": 1.25,
        "hand": "left",
        "thread_depth_mm": 10.0,
    },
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
        "model_hole_adapter_available": True,
        "model_hole_write_enabled": True,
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


class Ug11P5T38HoleTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="ug11-p5-t38-")
        self.addCleanup(self._temp.cleanup)

    def server(self, family: str = "UG11") -> McpServer:
        base = Path(self._temp.name) / family
        server = McpServer(BridgeConfig(
            pipe_name=f"{family}-t38-offline",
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
                "clientInfo": {"name": "t38", "version": "1"},
            },
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server

    def test_ug11_direct_tools_allows_hole_and_journal(self) -> None:
        self.assertIn(TOOL, _UG11_DIRECT_TOOLS)
        self.assertIn("nx_run_journal", _UG11_DIRECT_TOOLS)

    def test_ug11_exposure_requires_direct_takeover_and_adapter(self) -> None:
        server = self.server("UG11")
        for override in (
            {"model_adapter_scope": "transport_only"},
            {"model_takeover_available": False},
            {ADAPTER: False, "model_feature_pattern_adapter_available": True},
        ):
            with self.subTest(override=override):
                report = caps(server, status(**override))
                self.assertFalse(report[ADAPTER])
                self.assertFalse(report[WRITE])
                self.assertNotIn(OP, report["available_operations"])
                native = report.get(NATIVE, {})
                self.assertNotIn("hole", native)
                self.assertNotIn(OP, native.get("prepare_operations", []))

    def test_hole_only_matches_nx2506_and_exposes_execution(self) -> None:
        report = caps(self.server("UG11"), status("UG11"))
        self.assertTrue(report[ADAPTER])
        self.assertTrue(report[WRITE])
        for op in (OP, "operation.execute_plan", "operation.verify_part"):
            self.assertIn(op, report["available_operations"])
        self.assertEqual(report[NATIVE]["prepare_operations"], [OP])
        ug11_hole = report[NATIVE]["hole"]
        nx_hole = caps(self.server("NX2506"), status("NX2506"))[NATIVE]["hole"]
        self.assertEqual(
            nx_hole,
            {
                "prepare_operation": OP,
                "adapter_available": True,
                "write_enabled": True,
                "entry_scope": "one planar face interior with an inward normal world direction; 0.01 mm containment witness",
                "coverage_scope": "operations must prove complete native hole wall coverage; intersections or other unproved geometry are rejected",
                "thread_geometry": "thread metadata only; no physical thread geometry",
            },
        )
        self.assertEqual(ug11_hole, dict(nx_hole, execution=ug11_hole["execution"]))
        for key, tool in (
            ("prepare", "nx_execute_plan"),
            ("verify", "nx_verify_part"),
            ("unknown_outcome", "nx_get_operation"),
        ):
            self.assertIn(tool, ug11_hole["execution"][key])

    def test_prior_p4_adapters_keep_independent_write_flags(self) -> None:
        prior = ("revolve", "boolean", "chamfer", "edge_blend", "feature_mirror", "feature_pattern")
        flags = status("UG11")
        for key in prior:
            flags[f"model_{key}_adapter_available"] = True
            flags[f"model_{key}_write_enabled"] = True
        for enabled in (True, False):
            report = caps(self.server("UG11"), flags | {WRITE: enabled})
            expected = [f"operation.prepare_{key}" for key in prior] + [OP]
            self.assertEqual(report[NATIVE]["prepare_operations"], expected)
            self.assertTrue(set(expected).issubset(report["available_operations"]))
            self.assertIs(report[NATIVE]["hole"]["write_enabled"], enabled)
            for key in prior:
                self.assertTrue(report[f"model_{key}_write_enabled"])

    def test_write_gates_and_pre_takeover_visibility(self) -> None:
        for family in FAMILIES:
            server = self.server(family)
            flags = status(family)
            for key, value in (
                ("ownership_state", "HUMAN_OWNED"),
                ("writes_halted", True),
                ("model_write_enabled", False),
                (ADAPTER, False),
                (WRITE, False),
                (ADAPTER, None),
                (WRITE, None),
            ):
                with self.subTest(family=family, key=key, value=value):
                    gated = dict(flags)
                    if value is None:
                        gated.pop(key, None)
                    else:
                        gated[key] = value
                    report = caps(server, gated)
                    self.assertFalse(report[WRITE])
                    self.assertIs(report[ADAPTER], key != ADAPTER)
                    self.assertIs(OP in report["available_operations"], key != ADAPTER)
                    if key != ADAPTER:
                        hole_support = report[NATIVE]["hole"]
                        self.assertTrue(hole_support["adapter_available"])
                        self.assertFalse(hole_support["write_enabled"])
            self.assertTrue(caps(server, flags)[WRITE])

    def test_all_eight_variants_dispatch_to_prepare_hole(self) -> None:
        for family in FAMILIES:
            server = self.server(family)
            for (kind, depth_mode), payload in VARIANTS.items():
                with self.subTest(family=family, kind=kind, depth_mode=depth_mode):
                    with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as send:
                        reply = call(server, TOOL, payload)["result"]
                        send.assert_called_once_with(OP, payload)
                    self.assertFalse(reply["isError"])
                    self.assertEqual(reply["structuredContent"]["state"], "QUEUED")

            # Direction vector is normalized before dispatch
            unnormalized = dict(VARIANTS[("simple", "blind")], direction=[0.0, 0.0, -5.0])
            expected = dict(VARIANTS[("simple", "blind")], direction=[0.0, 0.0, -1.0])
            with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as send:
                reply = call(server, TOOL, unnormalized)["result"]
                send.assert_called_once_with(OP, expected)
            self.assertFalse(reply["isError"])

    def test_invalid_arguments_rejected_with_32602_before_dispatch(self) -> None:
        simple_blind = VARIANTS[("simple", "blind")]
        simple_through = VARIANTS[("simple", "through")]
        cbore_blind = VARIANTS[("counterbore", "blind")]
        csink_blind = VARIANTS[("countersink", "blind")]
        threaded_blind = VARIANTS[("threaded", "blind")]

        cases: dict[str, dict] = {}
        for (kind, depth_mode), base in VARIANTS.items():
            for key in base:
                cases[f"{kind}_{depth_mode}_missing_{key}"] = {k: v for k, v in base.items() if k != key}

        cases.update(
            unsupported_kind={**simple_blind, "kind": "tapered"},
            nonstring_kind={**simple_blind, "kind": 1},
            unsupported_depth_mode={**simple_blind, "depth_mode": "through_all"},
            nonstring_depth_mode={**simple_blind, "depth_mode": 2},
            through_with_hole_depth={**simple_through, "hole_depth_mm": 10.0},
            simple_with_counterbore_fields={**simple_blind, "counterbore_diameter_mm": 12.0},
            simple_with_extra_field={**simple_blind, "extra": True},
            threaded_with_diameter_mm={**threaded_blind, "diameter_mm": 6.8},
            direction_zero={**simple_blind, "direction": [0, 0, 0]},
            direction_short={**simple_blind, "direction": [0, -1]},
            direction_inf={**simple_blind, "direction": [float("inf"), 0, -1]},
            direction_bool={**simple_blind, "direction": [True, 0, -1]},
            position_over_limit={**simple_blind, "position_mm": [1_000_000.1, 0, 0]},
            position_under_limit={**simple_blind, "position_mm": [0, -1_000_000.1, 0]},
            position_nan={**simple_blind, "position_mm": [0, 0, float("nan")]},
            counterbore_dia_equal={**cbore_blind, "counterbore_diameter_mm": cbore_blind["diameter_mm"]},
            counterbore_dia_smaller={**cbore_blind, "counterbore_diameter_mm": 5.0},
            counterbore_depth_equal={**cbore_blind, "counterbore_depth_mm": cbore_blind["hole_depth_mm"]},
            counterbore_depth_greater={**cbore_blind, "counterbore_depth_mm": 20.0},
            countersink_dia_equal={**csink_blind, "countersink_diameter_mm": csink_blind["diameter_mm"]},
            countersink_dia_smaller={**csink_blind, "countersink_diameter_mm": 5.0},
            countersink_angle_zero={**csink_blind, "countersink_angle_deg": 0},
            countersink_angle_180={**csink_blind, "countersink_angle_deg": 180},
            countersink_angle_inf={**csink_blind, "countersink_angle_deg": float("inf")},
            countersink_angle_bool={**csink_blind, "countersink_angle_deg": True},
            countersink_cone_exceeds_depth={
                **csink_blind,
                "diameter_mm": 6.0,
                "countersink_diameter_mm": 12.0,
                "countersink_angle_deg": 60.0,
                "hole_depth_mm": 4.0,
            },
            threaded_bad_hand={**threaded_blind, "hand": "clockwise"},
            threaded_depth_exceeds_hole_depth={**threaded_blind, "thread_depth_mm": 15.0, "hole_depth_mm": 14.0},
            threaded_blank_standard={**threaded_blind, "thread_standard": "   "},
            threaded_overlong_size={**threaded_blind, "thread_size": "M" * 129},
            threaded_empty_engage={**threaded_blind, "radial_engage": ""},
            epoch_zero={**simple_blind, "binding_epoch": 0},
            epoch_bool={**simple_blind, "binding_epoch": True},
        )

        for field in ("diameter_mm", "hole_depth_mm"):
            for bad in (0, -1.0, 1_000_000.1, float("nan"), float("inf"), True, "8"):
                cases[f"{field}_{bad!r}"] = {**simple_blind, field: bad}

        for key in ("operation_id", "ownership_id", "revision_id", "target_body_id"):
            limit = 4096 if key == "target_body_id" else 128
            values = [("empty", ""), ("overlong", "x" * (limit + 1)), ("int", 1), ("surrogate", "\ud800")]
            if key != "operation_id":
                values.append(("blank", "   "))
            for label, value in values:
                cases[f"{key}_{label}"] = {**simple_blind, key: value}

        for family in FAMILIES:
            server = self.server(family)
            with patch.object(server._bridge, "call") as send:
                for label, args in cases.items():
                    with self.subTest(family=family, case=label):
                        resp = call(server, TOOL, args)
                        self.assertEqual(resp["error"]["code"], -32602)
                send.assert_not_called()

    def test_known_failures_allow_next_prepare(self) -> None:
        error = {"code": "INVALID_HOLE_ENTRY", "message": "entry point not on planar face"}
        payload = VARIANTS[("simple", "blind")]
        for family in FAMILIES:
            for failure in ({"state": "FAILED", "error": error}, BridgeFailure(**error, outcome_unknown=False)):
                with self.subTest(family=family, failure=failure):
                    server = self.server(family)
                    with patch.object(server._bridge, "call", side_effect=[failure, {"state": "QUEUED"}]):
                        reply = call(server, TOOL, payload)["result"]["structuredContent"]
                        self.assertEqual(reply["error"]["code"], error["code"])
                        self.assertFalse(server._unknown_operation_ids)
                        next_reply = call(server, TOOL, {**VARIANTS[("threaded", "through")], "operation_id": "hole-2", "revision_id": "3"})
                        self.assertEqual(next_reply["result"]["structuredContent"]["state"], "QUEUED")

    def _assert_local_write_halt(self, server: McpServer, op_id: str, family: str) -> None:
        with patch.object(server._bridge, "call", return_value=status(family)):
            caps_report = call(server, "nx_get_capabilities", {}, req_id=50)["result"]["structuredContent"]
            status_report = call(server, "nx_bridge_status", {}, req_id=51)["result"]["structuredContent"]
        for report in (caps_report, status_report):
            self.assertTrue(report["writes_halted"])
            self.assertEqual(report["write_halt_reason"], "CLIENT_OUTCOME_UNKNOWN")
            self.assertFalse(report["model_write_enabled"])
            self.assertFalse(report[WRITE])
            self.assertEqual(report["unknown_operation_ids"], [op_id])
        self.assertFalse(caps_report[NATIVE]["hole"]["write_enabled"])

        execute = {"operation_id": "exec-after-halt", "ownership_id": "owner-1", "binding_epoch": 1, "plan_id": "plan-1"}
        for blocked_tool, args in (
            (TOOL, {**VARIANTS[("simple", "blind")], "operation_id": "hole-after-halt"}),
            ("nx_execute_plan", execute),
        ):
            with self.subTest(blocked_tool=blocked_tool), patch.object(server._bridge, "call") as send:
                blocked = call(server, blocked_tool, args, req_id=52)["result"]
                send.assert_not_called()
                self.assertTrue(blocked["isError"])
                self.assertEqual(blocked["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")

    def test_uncertain_results_latch_and_block_further_dispatch(self) -> None:
        signals = [
            {"state": "UNKNOWN"},
            {"state": "UNKNOWN_FROZEN"},
            {"preparation_state": "UNKNOWN"},
            {"preparation_state": "UNKNOWN_FROZEN"},
            {"writes_halted": True},
            {"outcome_unknown": True},
        ]
        replies = [{"state": "FAILED", **signal} for signal in signals]
        replies.extend({"state": "FAILED", "result": signal} for signal in signals)
        replies.append(BridgeFailure("BRIDGE_TIMEOUT", "timeout", outcome_unknown=True))
        replies.append(BridgeFailure("M3_ANALYSIS_STATE_UNKNOWN", "hole cleanup uncertain", outcome_unknown=False))
        replies.append(BridgeFailure("ROLLBACK_UNVERIFIED", "rollback unverified", outcome_unknown=False))
        replies.append(BridgeFailure("OPERATION_FAILED", "write halt reported", outcome_unknown=False, details={"writes_halted": True}))
        replies.append(BridgeFailure("OPERATION_FAILED", "uncertain outcome reported", outcome_unknown=False, details={"outcome_unknown": True}))

        payload = VARIANTS[("simple", "blind")]
        for family in FAMILIES:
            for reply in replies:
                with self.subTest(family=family, reply=reply):
                    server = self.server(family)
                    with patch.object(server._bridge, "call", side_effect=[reply]) as send:
                        response = call(server, TOOL, payload)["result"]["structuredContent"]
                        if isinstance(reply, dict):
                            self.assertEqual(response, reply)
                        else:
                            self.assertEqual(response["error"]["code"], reply.code)
                        send.assert_called_once_with(OP, payload)
                    self.assertEqual(server._unknown_operation_ids, {"hole-1"})
                    self._assert_local_write_halt(server, "hole-1", family)

    def test_local_halt_with_local_write_halt_helper_and_jsonl_sanitization(self) -> None:
        message = r"Cleanup failed on C:\Users\private_user\secret_hole.prt"
        diagnostics = {"cleanup_stage": "hole_builder_dispose", "cleanup_error_message": message}
        error = {"code": "M3_ANALYSIS_STATE_UNKNOWN", "message": message, "diagnostics": diagnostics}
        payload = VARIANTS[("threaded", "blind")]

        for family in FAMILIES:
            server = self.server(family)
            token_file = server._config.token_file
            assert token_file is not None
            token_file.parent.mkdir(parents=True, exist_ok=True)
            token_file.write_text("0" * 64, encoding="utf-8")

            halted = status(
                family,
                writes_halted=True,
                write_halt_reason=error["code"],
                write_halt_diagnostics=diagnostics,
            )
            messages: queue.Queue[object] = queue.Queue()
            for envelope in ({"id": "1", "error": error}, {"id": "2", "result": halted}):
                messages.put((json.dumps(envelope) + "\n").encode("utf-8"))
            with patch.object(server._bridge, "_ensure_process", return_value=(object(), messages)), \
                 patch.object(server._bridge, "_write_request"), \
                 patch.object(server._bridge, "call", server._bridge._call_locked):
                failure = call(server, TOOL, payload)["result"]
                report = call(server, "nx_bridge_status", {})["result"]

            self.assertTrue(failure["isError"])
            self.assertEqual(failure["structuredContent"]["error"]["code"], error["code"])
            self.assertEqual(server._unknown_operation_ids, {"hole-1"})
            self.assertFalse(report["structuredContent"][WRITE])
            for response, key in ((failure, "details"), (report, "write_halt_diagnostics")):
                self.assertEqual(response["structuredContent"][key]["cleanup_stage"], "hole_builder_dispose")
                serialized = json.dumps(response)
                self.assertNotIn("private_user", serialized)
                self.assertNotIn("secret_hole.prt", serialized)


if __name__ == "__main__":
    unittest.main()
