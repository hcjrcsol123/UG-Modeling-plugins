"""Offline V5 P4 T35 feature pattern contract, capabilities, and write-halt tests."""

import json
import math
from pathlib import Path
import queue
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src"))

from nx_sketch_mcp.bridge import BridgeFailure
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, _UG11_DIRECT_TOOLS


TOOL = "nx_prepare_feature_pattern"
OP = "operation.prepare_feature_pattern"
ADAPTER = "model_feature_pattern_adapter_available"
WRITE = "model_feature_pattern_write_enabled"
NATIVE = "model_native_geometry_support"
FAMILIES = {"UG11": ("11.0.0.33", "ug11_direct"), "NX2506": ("2506.0.0.0", "native_model")}
COMMON = dict(
    operation_id="pattern-1",
    ownership_id="owner",
    binding_epoch=1,
    revision_id="2",
    seed_feature_id="EXTRUDE(1)",
    count1=3,
)
LINEAR = dict(COMMON, mode="linear", direction1=[1, 0, 0], pitch1_mm=25.0)
RECTANGULAR = dict(
    COMMON,
    mode="rectangular",
    direction1=[1, 0, 0],
    pitch1_mm=25.0,
    direction2=[0, 1, 0],
    pitch2_mm=20.0,
    count2=4,
)
CIRCULAR = dict(
    COMMON,
    mode="circular",
    axis_origin_mm=[0, 0, 0],
    axis_direction=[0, 0, 1],
    angle_deg=45.0,
)


def call(server: McpServer, name: str, args: dict) -> dict:
    return server.handle_message({
        "jsonrpc": "2.0",
        "id": 2,
        "method": "tools/call",
        "params": {"name": name, "arguments": args},
    })


def status(family: str = "UG11") -> dict:
    return dict(
        model_adapter_scope=FAMILIES[family][1],
        model_takeover_available=True,
        ownership_state="AI_OWNED",
        model_read_available=True,
        model_write_enabled=True,
        writes_halted=False,
        model_feature_pattern_adapter_available=True,
        model_feature_pattern_write_enabled=True,
    )


def caps(server: McpServer, flags: dict) -> dict:
    with patch.object(server._bridge, "call", return_value=flags):
        return call(server, "nx_get_capabilities", {})["result"]["structuredContent"]


class Ug11P4T35FeaturePatternTests(unittest.TestCase):
    def server(self, family: str = "UG11") -> McpServer:
        base = Path(__file__).resolve().parent / family
        server = McpServer(BridgeConfig(
            pipe_name="t35-offline",
            token_file=base / "bridge.token",
            helper_path=base / "helper.exe",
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
                "clientInfo": {"name": "t35", "version": "1"},
            },
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized"})
        return server

    def test_ug11_exposure_requires_direct_takeover_and_adapter(self) -> None:
        self.assertIn(TOOL, _UG11_DIRECT_TOOLS)
        server = self.server()
        for override in (
            {"model_adapter_scope": "transport_only"},
            {"model_takeover_available": False},
            {ADAPTER: False, "model_feature_mirror_adapter_available": True},
        ):
            with self.subTest(override=override):
                report = caps(server, status() | override)
                self.assertFalse(report[ADAPTER])
                self.assertFalse(report[WRITE])
                self.assertNotIn(OP, report["available_operations"])
                native = report.get(NATIVE, {})
                self.assertNotIn("feature_pattern", native)
                self.assertNotIn(OP, native.get("prepare_operations", []))

    def test_pattern_only_matches_nx2506_and_exposes_execution(self) -> None:
        report = caps(self.server(), status())
        self.assertTrue(report[ADAPTER])
        self.assertTrue(report[WRITE])
        for op in (OP, "operation.execute_plan", "operation.verify_part"):
            self.assertIn(op, report["available_operations"])
        self.assertEqual(report[NATIVE]["prepare_operations"], [OP])
        pattern = report[NATIVE]["feature_pattern"]
        nx = caps(self.server("NX2506"), status("NX2506"))[NATIVE]["feature_pattern"]
        self.assertEqual(
            nx,
            dict(
                prepare_operation=OP,
                adapter_available=True,
                write_enabled=True,
                modes=["linear", "rectangular", "circular"],
                instance_count="each count 2 to 32; rectangular product at most 32",
                directions="unit vectors within 1e-9; rectangular directions orthogonal within 1e-9",
                circular_angle=(
                    "signed nonzero step; absolute step times count1 minus one strictly less than 360 degrees"
                ),
            ),
        )
        self.assertEqual(pattern, dict(nx, execution=pattern["execution"]))
        for key, tool in (
            ("prepare", "nx_execute_plan"),
            ("verify", "nx_verify_part"),
            ("unknown_outcome", "nx_get_operation"),
        ):
            self.assertIn(tool, pattern["execution"][key])

    def test_prior_p4_adapters_keep_independent_write_flags(self) -> None:
        flags = status()
        prior = ("revolve", "boolean", "chamfer", "edge_blend", "feature_mirror")
        for key in prior:
            flags[f"model_{key}_adapter_available"] = True
            flags[f"model_{key}_write_enabled"] = True
        for enabled in (True, False):
            report = caps(self.server(), flags | {WRITE: enabled})
            expected = [f"operation.prepare_{key}" for key in prior] + [OP]
            self.assertEqual(report[NATIVE]["prepare_operations"], expected)
            self.assertTrue(set(expected).issubset(report["available_operations"]))
            self.assertIs(report[NATIVE]["feature_pattern"]["write_enabled"], enabled)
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
                    gated = flags | {key: value}
                    if value is None:
                        del gated[key]
                    report = caps(server, gated)
                    self.assertFalse(report[WRITE])
                    self.assertIs(report[ADAPTER], key != ADAPTER)
                    self.assertIs(OP in report["available_operations"], key != ADAPTER)
                    if key != ADAPTER:
                        pattern = report[NATIVE]["feature_pattern"]
                        self.assertTrue(pattern["adapter_available"])
                        self.assertFalse(pattern["write_enabled"])
            self.assertTrue(caps(server, flags)[WRITE])

    def test_all_three_modes_dispatch_unchanged(self) -> None:
        valid_cases = (
            LINEAR,
            dict(LINEAR, direction1=[1 + 5e-10, 0, 0]),
            RECTANGULAR,
            dict(RECTANGULAR, count1=4, count2=8, direction2=[5e-10, 1, 0]),
            CIRCULAR,
            dict(CIRCULAR, count1=5, angle_deg=-89.9, axis_direction=[0, 0, 1 - 5e-10]),
        )
        for family in FAMILIES:
            server = self.server(family)
            for args in valid_cases:
                with self.subTest(family=family, args=args):
                    with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as send:
                        reply = call(server, TOOL, args)["result"]
                        send.assert_called_once_with(OP, args)
                    self.assertEqual(reply["structuredContent"]["state"], "QUEUED")

    def test_invalid_arguments_never_reach_bridge(self) -> None:
        cases: dict[str, dict] = {}
        for name, base in (("linear", LINEAR), ("rectangular", RECTANGULAR), ("circular", CIRCULAR)):
            for key in base:
                cases[f"{name} missing {key}"] = {k: v for k, v in base.items() if k != key}
        cases.update(
            unsupported_mode=dict(COMMON, mode="helix", direction1=[1, 0, 0], pitch1_mm=10.0),
            nonstring_mode=dict(COMMON, mode=1, direction1=[1, 0, 0], pitch1_mm=10.0),
            linear_with_count2=dict(LINEAR, count2=2),
            linear_with_axis=dict(LINEAR, axis_origin_mm=[0, 0, 0]),
            rectangular_with_axis=dict(RECTANGULAR, angle_deg=45.0),
            circular_with_direction1=dict(CIRCULAR, direction1=[1, 0, 0]),
            circular_with_count2=dict(CIRCULAR, count2=2),
            extra_field=dict(LINEAR, extra="nope"),
            rectangular_product_over_32=dict(RECTANGULAR, count1=6, count2=6),
            rectangular_product_33=dict(RECTANGULAR, count1=3, count2=11),
            rectangular_nonorthogonal=dict(RECTANGULAR, direction2=[2e-9, math.sqrt(1.0 - 4e-18), 0]),
            circular_zero_angle=dict(CIRCULAR, angle_deg=0),
            circular_zero_float_angle=dict(CIRCULAR, angle_deg=0.0),
            circular_span_exact_360=dict(CIRCULAR, count1=5, angle_deg=90.0),
            circular_negative_span_360=dict(CIRCULAR, count1=4, angle_deg=-120.0),
            circular_span_over_360=dict(CIRCULAR, count1=5, angle_deg=100.0),
            circular_angle_bool=dict(CIRCULAR, angle_deg=True),
            circular_angle_inf=dict(CIRCULAR, angle_deg=float("inf")),
            circular_angle_nan=dict(CIRCULAR, angle_deg=float("nan")),
            epoch_zero=dict(LINEAR, binding_epoch=0),
            epoch_bool=dict(LINEAR, binding_epoch=True),
        )
        for field in ("count1", "count2"):
            base = LINEAR if field == "count1" else RECTANGULAR
            for bad in (1, 33, True, 2.0, "2"):
                cases[f"{field} {bad!r}"] = base | {field: bad}
        for field in ("pitch1_mm", "pitch2_mm"):
            base = LINEAR if field == "pitch1_mm" else RECTANGULAR
            for bad in (0, -5.0, float("inf"), float("nan"), True, "10"):
                cases[f"{field} {bad!r}"] = base | {field: bad}
        for base, field, unit in (
            (LINEAR, "direction1", True),
            (RECTANGULAR, "direction2", True),
            (CIRCULAR, "axis_direction", True),
            (CIRCULAR, "axis_origin_mm", False),
        ):
            bad_vectors = [[1, 0], [1, 0, 0, 0], [float("inf"), 0, 0], [0, float("nan"), 0], [True, 0, 0]]
            if unit:
                bad_vectors.extend([[0, 0, 0], [1 + 2e-9, 0, 0]])
            for vec in bad_vectors:
                cases[f"{field} {vec!r}"] = base | {field: vec}
        for key in ("operation_id", "ownership_id", "revision_id", "seed_feature_id"):
            limit = 4096 if key == "seed_feature_id" else 128
            for label, value in (("empty", ""), ("overlong", "x" * (limit + 1)), ("number", 1)):
                cases[f"{key} {label}"] = LINEAR | {key: value}
        for family in FAMILIES:
            server = self.server(family)
            with patch.object(server._bridge, "call") as send:
                for label, args in cases.items():
                    with self.subTest(family=family, case=label):
                        self.assertEqual(call(server, TOOL, args)["error"]["code"], -32602)
                send.assert_not_called()

    def test_known_failures_allow_next_prepare(self) -> None:
        error = dict(code="STALE_REVISION", message="revision changed")
        for family in FAMILIES:
            for failure in (dict(state="FAILED", error=error), BridgeFailure(**error, outcome_unknown=False)):
                with self.subTest(family=family, failure=failure):
                    server = self.server(family)
                    with patch.object(server._bridge, "call", side_effect=[failure, {"state": "QUEUED"}]):
                        reply = call(server, TOOL, LINEAR)["result"]["structuredContent"]
                        self.assertEqual(reply["error"]["code"], error["code"])
                        self.assertFalse(server._unknown_operation_ids)
                        next_reply = call(server, TOOL, dict(CIRCULAR, operation_id="next", revision_id="3"))
                        self.assertEqual(next_reply["result"]["structuredContent"]["state"], "QUEUED")

    def test_uncertain_results_latch_and_block_further_dispatch(self) -> None:
        signals = [
            {"state": "UNKNOWN"},
            {"state": "UNKNOWN_FROZEN"},
            {"preparation_state": "UNKNOWN"},
            {"preparation_state": "UNKNOWN_FROZEN"},
            {"writes_halted": True},
            {"outcome_unknown": True},
        ]
        replies = [dict(state="FAILED") | signal for signal in signals]
        replies.extend(dict(state="FAILED", result=signal) for signal in signals)
        replies.append(BridgeFailure("BRIDGE_TIMEOUT", "timeout", outcome_unknown=True))
        for family in FAMILIES:
            for reply in replies:
                with self.subTest(family=family, reply=reply):
                    server = self.server(family)
                    with patch.object(server._bridge, "call", side_effect=[reply]) as send:
                        response = call(server, TOOL, LINEAR)["result"]["structuredContent"]
                        if isinstance(reply, dict):
                            self.assertEqual(response, reply)
                        else:
                            self.assertEqual(response["error"]["code"], reply.code)
                        self.assertEqual(server._unknown_operation_ids, {"pattern-1"})
                        execute = dict(operation_id="exec", ownership_id="owner", binding_epoch=1, plan_id="plan")
                        for tool, args in ((TOOL, dict(RECTANGULAR, operation_id="next")), ("nx_execute_plan", execute)):
                            blocked = call(server, tool, args)["result"]["structuredContent"]
                            self.assertEqual(blocked["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")
                        send.assert_called_once_with(OP, LINEAR)

    def test_local_halt_overrides_writable_bridge_status_and_capabilities(self) -> None:
        for family in FAMILIES:
            server = self.server(family)
            server._unknown_operation_ids.add("pattern-1")
            with patch.object(server._bridge, "call", return_value=status(family)):
                for tool in ("nx_bridge_status", "nx_get_capabilities"):
                    report = call(server, tool, {})["result"]["structuredContent"]
                    self.assertTrue(report["writes_halted"])
                    self.assertFalse(report["model_write_enabled"])
                    self.assertFalse(report[WRITE])
                    self.assertEqual(report["unknown_operation_ids"], ["pattern-1"])
                self.assertFalse(report[NATIVE]["feature_pattern"]["write_enabled"])

    def test_jsonl_error_and_write_halt_diagnostics_redact_paths(self) -> None:
        message = r"Cleanup failed on C:\Users\private_user\secret_pattern.prt"
        diagnostics = dict(cleanup_stage="pattern_cleanup", cleanup_error_message=message)
        error = dict(code="M3_ANALYSIS_STATE_UNKNOWN", message=message, diagnostics=diagnostics)
        for family in FAMILIES:
            server = self.server(family)
            bridge = server._bridge
            halted = dict(
                status(family),
                writes_halted=True,
                write_halt_reason=error["code"],
                write_halt_diagnostics=diagnostics,
            )
            messages = queue.Queue()
            for envelope in (dict(id="1", error=error), dict(id="2", result=halted)):
                messages.put((json.dumps(envelope) + "\n").encode())
            with patch.object(Path, "is_file", return_value=True), \
                 patch.object(bridge, "_ensure_process", return_value=(object(), messages)), \
                 patch.object(bridge, "_write_request"), \
                 patch.object(bridge, "call", bridge._call_locked):
                failure = call(server, TOOL, CIRCULAR)["result"]
                report = call(server, "nx_bridge_status", {})["result"]
            self.assertEqual(failure["structuredContent"]["error"]["code"], error["code"])
            self.assertEqual(server._unknown_operation_ids, {"pattern-1"})
            self.assertFalse(report["structuredContent"][WRITE])
            for response, key in ((failure, "details"), (report, "write_halt_diagnostics")):
                self.assertEqual(response["structuredContent"][key]["cleanup_stage"], "pattern_cleanup")
                self.assertNotIn("private_user", json.dumps(response))
                self.assertNotIn("secret_pattern.prt", json.dumps(response))


if __name__ == "__main__":
    unittest.main()
