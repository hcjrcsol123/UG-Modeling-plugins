"""Offline V5 P4 T34 feature mirror contract and write-halt tests."""

import json
from pathlib import Path
import queue
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src"))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from v5_p4_t34_live import (
    assert_fixture_build, assert_reflected_faces_outward, build_verified_handoff, check_mirror,
)
from nx_sketch_mcp.bridge import BridgeFailure
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, _UG11_DIRECT_TOOLS


TOOL = "nx_prepare_feature_mirror"
OP = "operation.prepare_feature_mirror"
ADAPTER = "model_feature_mirror_adapter_available"
WRITE = "model_feature_mirror_write_enabled"
NATIVE = "model_native_geometry_support"
FAMILIES = {"UG11": ("11.0.0.33", "ug11_direct"), "NX2506": ("2506.0.0.0", "native_model")}
COMMON = dict(operation_id="mirror-1", ownership_id="owner", binding_epoch=1,
              revision_id="2", seed_feature_id="EXTRUDE(1)")
PLANE = dict(COMMON, plane_origin_mm=[-25, 0, 5], plane_normal=[0.6, 0.8, 0])
DATUM = dict(COMMON, datum_plane_id="DATUM_PLANE(2)")


def call(server, name, args):
    return server.handle_message({
        "jsonrpc": "2.0", "id": 2, "method": "tools/call",
        "params": {"name": name, "arguments": args},
    })


def status(family="UG11"):
    return dict(model_adapter_scope=FAMILIES[family][1], model_takeover_available=True,
                ownership_state="AI_OWNED", model_read_available=True, model_write_enabled=True,
                writes_halted=False, model_feature_mirror_adapter_available=True,
                model_feature_mirror_write_enabled=True)


def caps(server, flags):
    with patch.object(server._bridge, "call", return_value=flags):
        return call(server, "nx_get_capabilities", {})["result"]["structuredContent"]


class Ug11P4T34FeatureMirrorTests(unittest.TestCase):
    def server(self, family="UG11"):
        base = Path(__file__).resolve().parent / family
        server = McpServer(BridgeConfig(
            pipe_name="t34-offline", token_file=base / "bridge.token", helper_path=base / "helper.exe",
            launch=LaunchConfig(nx_executable=base / "NXBIN" / "ugraf.exe", startup_directory=base / "startup",
                                bridge_family=family, nxopen_version=FAMILIES[family][0]),
        ))
        self.addCleanup(server.close)
        server.handle_message({
            "jsonrpc": "2.0", "id": 1, "method": "initialize",
            "params": {"protocolVersion": "2025-11-25", "capabilities": {},
                       "clientInfo": {"name": "t34", "version": "1"}},
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized"})
        return server

    def test_ug11_exposure_requires_direct_takeover_and_adapter(self):
        self.assertIn(TOOL, _UG11_DIRECT_TOOLS)
        server = self.server()
        for override in ({"model_adapter_scope": "transport_only"}, {"model_takeover_available": False},
                         {ADAPTER: False, "model_edge_blend_adapter_available": True}):
            with self.subTest(override=override):
                report = caps(server, status() | override)
                self.assertFalse(report[ADAPTER])
                self.assertFalse(report[WRITE])
                self.assertNotIn(OP, report["available_operations"])
                native = report.get(NATIVE, {})
                self.assertNotIn("feature_mirror", native)
                self.assertNotIn(OP, native.get("prepare_operations", []))

    def test_mirror_only_matches_nx2506_and_exposes_execution(self):
        report = caps(self.server(), status())
        self.assertTrue(report[ADAPTER])
        self.assertTrue(report[WRITE])
        for op in (OP, "operation.execute_plan", "operation.verify_part"):
            self.assertIn(op, report["available_operations"])
        self.assertEqual(report[NATIVE]["prepare_operations"], [OP])
        mirror = report[NATIVE]["feature_mirror"]
        nx = caps(self.server("NX2506"), status("NX2506"))[NATIVE]["feature_mirror"]
        self.assertEqual(nx, dict(prepare_operation=OP, adapter_available=True, write_enabled=True,
                                  plane_inputs=["plane_origin_mm and plane_normal", "datum_plane_id"]))
        self.assertEqual(mirror, dict(nx, execution=mirror["execution"]))
        for key, tool in (("prepare", "nx_execute_plan"), ("verify", "nx_verify_part"),
                          ("unknown_outcome", "nx_get_operation")):
            self.assertIn(tool, mirror["execution"][key])

    def test_prior_p4_adapters_keep_independent_write_flags(self):
        flags = status()
        prior = ("revolve", "boolean", "chamfer", "edge_blend")
        for key in prior:
            flags[f"model_{key}_adapter_available"] = True
            flags[f"model_{key}_write_enabled"] = True
        for enabled in (True, False):
            report = caps(self.server(), flags | {WRITE: enabled})
            expected = [f"operation.prepare_{key}" for key in prior] + [OP]
            self.assertEqual(report[NATIVE]["prepare_operations"], expected)
            self.assertTrue(set(expected).issubset(report["available_operations"]))
            self.assertIs(report[NATIVE]["feature_mirror"]["write_enabled"], enabled)
            for key in prior:
                self.assertTrue(report[f"model_{key}_write_enabled"])

    def test_write_gates_and_pre_takeover_visibility(self):
        for family in FAMILIES:
            server = self.server(family)
            flags = status(family)
            for key, value in (("ownership_state", "HUMAN_OWNED"), ("writes_halted", True),
                               ("model_write_enabled", False), (ADAPTER, False), (WRITE, False),
                               (ADAPTER, None), (WRITE, None)):
                with self.subTest(family=family, key=key, value=value):
                    gated = flags | {key: value}
                    if value is None:
                        del gated[key]
                    report = caps(server, gated)
                    self.assertFalse(report[WRITE])
                    self.assertIs(report[ADAPTER], key != ADAPTER)
                    self.assertIs(OP in report["available_operations"], key != ADAPTER)
                    if key != ADAPTER:
                        mirror = report[NATIVE]["feature_mirror"]
                        self.assertTrue(mirror["adapter_available"])
                        self.assertFalse(mirror["write_enabled"])
            self.assertTrue(caps(server, flags)[WRITE])

    def test_both_plane_modes_dispatch_unchanged(self):
        for family in FAMILIES:
            server = self.server(family)
            for args in (PLANE, DATUM, dict(PLANE, plane_normal=[1 + 5e-10, 0, 0])):
                with self.subTest(family=family, args=args):
                    with patch.object(server._bridge, "call", return_value={"state": "QUEUED"}) as send:
                        reply = call(server, TOOL, args)["result"]
                        send.assert_called_once_with(OP, args)
                    self.assertEqual(reply["structuredContent"]["state"], "QUEUED")

    def test_invalid_arguments_never_reach_bridge(self):
        cases = {f"missing {k}": {a: b for a, b in PLANE.items() if a != k} for k in PLANE}
        cases.update(no_plane=COMMON, mixed=PLANE | DATUM, partial_mix=dict(DATUM, plane_normal=[1, 0, 0]),
                     extra=dict(DATUM, mode="datum"), nonunit=dict(PLANE, plane_normal=[1 + 2e-9, 0, 0]),
                     zero=dict(PLANE, plane_normal=[0, 0, 0]), epoch=dict(PLANE, binding_epoch=True))
        for key in ("plane_normal", "plane_origin_mm"):
            for vector in ([1, 0], [1, 0, 0, 0], [float("inf"), 0, 0], [0, float("nan"), 0]):
                cases[f"{key} {vector}"] = PLANE | {key: vector}
        for key in ("operation_id", "ownership_id", "revision_id", "seed_feature_id", "datum_plane_id"):
            limit = 4096 if key in ("seed_feature_id", "datum_plane_id") else 128
            for label, value in (("empty", ""), ("overlong", "x" * (limit + 1)), ("number", 1)):
                cases[f"{key} {label}"] = DATUM | {key: value}
        for family in FAMILIES:
            server = self.server(family)
            with patch.object(server._bridge, "call") as send:
                for label, args in cases.items():
                    with self.subTest(family=family, case=label):
                        self.assertEqual(call(server, TOOL, args)["error"]["code"], -32602)
                send.assert_not_called()

    def test_known_failures_allow_next_prepare(self):
        error = dict(code="STALE_REVISION", message="revision changed")
        for family in FAMILIES:
            for failure in (dict(state="FAILED", error=error), BridgeFailure(**error, outcome_unknown=False)):
                with self.subTest(family=family, failure=failure):
                    server = self.server(family)
                    with patch.object(server._bridge, "call", side_effect=[failure, {"state": "QUEUED"}]):
                        reply = call(server, TOOL, PLANE)["result"]["structuredContent"]
                        self.assertEqual(reply["error"]["code"], error["code"])
                        self.assertFalse(server._unknown_operation_ids)
                        next_reply = call(server, TOOL, dict(DATUM, operation_id="next", revision_id="3"))
                        self.assertEqual(next_reply["result"]["structuredContent"]["state"], "QUEUED")

    def test_uncertain_results_latch_and_block_further_dispatch(self):
        signals = [{"state": "UNKNOWN"}, {"state": "UNKNOWN_FROZEN"}, {"preparation_state": "UNKNOWN"},
                   {"preparation_state": "UNKNOWN_FROZEN"}, {"writes_halted": True}, {"outcome_unknown": True}]
        replies = [dict(state="FAILED") | signal for signal in signals]
        replies.extend(dict(state="FAILED", result=signal) for signal in signals)
        replies.append(BridgeFailure("BRIDGE_TIMEOUT", "timeout", outcome_unknown=True))
        for family in FAMILIES:
            for reply in replies:
                with self.subTest(family=family, reply=reply):
                    server = self.server(family)
                    with patch.object(server._bridge, "call", side_effect=[reply]) as send:
                        response = call(server, TOOL, PLANE)["result"]["structuredContent"]
                        if isinstance(reply, dict):
                            self.assertEqual(response, reply)
                        else:
                            self.assertEqual(response["error"]["code"], reply.code)
                        self.assertEqual(server._unknown_operation_ids, {"mirror-1"})
                        execute = dict(operation_id="exec", ownership_id="owner", binding_epoch=1, plan_id="plan")
                        for tool, args in ((TOOL, dict(DATUM, operation_id="next")), ("nx_execute_plan", execute)):
                            blocked = call(server, tool, args)["result"]["structuredContent"]
                            self.assertEqual(blocked["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")
                        send.assert_called_once_with(OP, PLANE)

    def test_local_halt_overrides_writable_bridge_status_and_capabilities(self):
        for family in FAMILIES:
            server = self.server(family)
            server._unknown_operation_ids.add("mirror-1")
            with patch.object(server._bridge, "call", return_value=status(family)):
                for tool in ("nx_bridge_status", "nx_get_capabilities"):
                    report = call(server, tool, {})["result"]["structuredContent"]
                    self.assertTrue(report["writes_halted"])
                    self.assertFalse(report["model_write_enabled"])
                    self.assertFalse(report[WRITE])
                    self.assertEqual(report["unknown_operation_ids"], ["mirror-1"])
                self.assertFalse(report[NATIVE]["feature_mirror"]["write_enabled"])

    def test_jsonl_error_and_write_halt_diagnostics_redact_paths(self):
        message = r"Cleanup failed on C:\Users\private_user\secret_mirror.prt"
        diagnostics = dict(cleanup_stage="mirror_cleanup", cleanup_error_message=message)
        error = dict(code="M3_ANALYSIS_STATE_UNKNOWN", message=message, diagnostics=diagnostics)
        for family in FAMILIES:
            server = self.server(family)
            bridge = server._bridge
            halted = dict(status(family), writes_halted=True, write_halt_reason=error["code"],
                          write_halt_diagnostics=diagnostics)
            messages = queue.Queue()
            for envelope in (dict(id="1", error=error), dict(id="2", result=halted)):
                messages.put((json.dumps(envelope) + "\n").encode())
            with patch.object(Path, "is_file", return_value=True), \
                 patch.object(bridge, "_ensure_process", return_value=(object(), messages)), \
                 patch.object(bridge, "_write_request"), patch.object(bridge, "call", bridge._call_locked):
                failure = call(server, TOOL, DATUM)["result"]
                report = call(server, "nx_bridge_status", {})["result"]
            self.assertEqual(failure["structuredContent"]["error"]["code"], error["code"])
            self.assertEqual(server._unknown_operation_ids, {"mirror-1"})
            self.assertFalse(report["structuredContent"][WRITE])
            for response, key in ((failure, "details"), (report, "write_halt_diagnostics")):
                self.assertEqual(response["structuredContent"][key]["cleanup_stage"], "mirror_cleanup")
                self.assertNotIn("private_user", json.dumps(response))
                self.assertNotIn("secret_mirror.prt", json.dumps(response))


class T34LiveValidationTests(unittest.TestCase):
    def test_handoff_and_fixture_build(self):
        ret = {"ownership_state": "HUMAN_OWNED", "safe_for_human": True}
        end = dict(pid=34, session_epoch="34:1", ownership_state="AI_OWNED",
                   writes_halted=False, active_operations=0)
        with self.assertRaises(AssertionError):
            build_verified_handoff(ret, end, 34, "34:1")
        end["ownership_state"] = "HUMAN_OWNED"
        self.assertEqual(build_verified_handoff(ret, end, 34, "34:1")["ownership_state"], "HUMAN_OWNED")
        with self.assertRaises(AssertionError):
            assert_fixture_build({"build": "11.0.0.99"})
        assert_fixture_build({"build": "11.0.0.33"})

    def test_reflected_faces_outward_and_check_mirror(self):
        faces = [
            dict(normal_matches=True, face_center_matches=True, plane_matches=True, bounds_match=True,
                 face_props_unit_normal=[1.0, 0.0, 0.0], expected_outward_normal=[1.0, 0.0, 0.0])
            for _ in range(6)
        ]
        native_geom = dict(bounding_box_matches=True, volume_mm3=24000.0, faces=faces, edges=[{}] * 12)
        assert_reflected_faces_outward(native_geom, "ok")

        # Inward / inverted normal must fail.
        bad_faces = [dict(f) for f in faces]
        bad_faces[0]["face_props_unit_normal"] = [-1.0, 0.0, 0.0]
        with self.assertRaises(AssertionError):
            assert_reflected_faces_outward(dict(native_geom, faces=bad_faces), "bad-normal")

        payload = {
            "kind": "create_feature_mirror",
            "feature_id": "MIRROR_SET(5)",
            "output_feature_id": "EXTRUDE(6)",
            "body_id": "EXTRUDE(6)",
            "body_ids": ["EXTRUDE(6)"],
            "seed_feature_id": "EXTRUDE(1)",
            "native_definition": {
                "feature_id": "MIRROR_SET(5)",
                "feature_type": "MIRROR_SET",
                "container_tag": None,
                "container_id": None,
                "seed_feature_id": "EXTRUDE(1)",
                "seed_feature_type": "EXTRUDE",
                "output_feature_id": "EXTRUDE(6)",
                "output_feature_type": "EXTRUDE",
                "body_id": "EXTRUDE(6)",
                "plane_mode": "datum",
                "datum_plane_id": "FIXED_DATUM_PLANE(2)",
                "plane_origin_mm": [0.0, 460.0, 0.0],
                "plane_normal": [0.0, 1.0, 0.0],
                "parent_ids": ["EXTRUDE(1)", "FIXED_DATUM_PLANE(2)"],
            },
            "geometry": {
                "status": "VERIFIED",
                "matches": True,
                "seed_feature_id": "EXTRUDE(1)",
                "instances": [{"body_id": "EXTRUDE(6)", "output_feature_id": "EXTRUDE(6)", "native_geometry": native_geom}],
            },
            "model_preservation": {
                "status": "VERIFIED",
                "body_count_matches": True,
                "feature_history_preserved": True,
                "mirrors_preserved": True,
                "expression_sharing": {
                    "status": "VERIFIED",
                    "changes": [{"allowed_shared_seed_expression": True, "output_references_same_expression": True}],
                },
            },
        }
        check_mirror(payload, "EXTRUDE(1)", "EXTRUDE", "datum", [0.0, 460.0, 0.0], [0.0, 1.0, 0.0],
                     "FIXED_DATUM_PLANE(2)", 24000.0, "datum-ok")
        payload["model_preservation"]["expression_sharing"]["changes"][0]["allowed_shared_seed_expression"] = False
        with self.assertRaises(AssertionError):
            check_mirror(payload, "EXTRUDE(1)", "EXTRUDE", "datum", [0.0, 460.0, 0.0], [0.0, 1.0, 0.0],
                         "FIXED_DATUM_PLANE(2)", 24000.0, "expr-bad")
