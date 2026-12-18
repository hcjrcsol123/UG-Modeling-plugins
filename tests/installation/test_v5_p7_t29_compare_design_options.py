"""Offline V5 P7 T29 UG11 design option comparison (nx_v3_compare_design_options) tests."""

from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src"))

from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, _UG11_DIRECT_TOOLS


TOOL = "nx_v3_compare_design_options"
FRAME = {
    "origin": [0.0, 0.0, 0.0],
    "x_axis": [1.0, 0.0, 0.0],
    "y_axis": [0.0, 1.0, 0.0],
}


def _driven_profile_edges(prefix: str) -> tuple[list[dict], list[dict]]:
    """Build line, arc, and spline edges plus unique single-use expression steps."""
    expr_steps: list[dict] = []

    def row(tag: str) -> list[str]:
        names = [f"{prefix}_{tag}_{axis}" for axis in ("x", "y", "z")]
        expr_steps.extend({"kind": "expression", "name": name, "value": 0.0} for name in names)
        return names

    edges = [
        {
            "kind": "line",
            "start": [0.0, 0.0, 0.0],
            "end": [20.0, 0.0, 0.0],
            "point_expressions": [row("l0"), row("l1")],
        },
        {
            "kind": "arc",
            "start": [20.0, 0.0, 0.0],
            "mid": [25.0, 5.0, 0.0],
            "end": [20.0, 10.0, 0.0],
            "point_expressions": [row("a0"), row("a1"), row("a2")],
        },
        {
            "kind": "spline",
            "method": "by_poles",
            "order": 3,
            "knots": [0.0, 0.0, 0.0, 1.0, 1.0, 1.0],
            "poles": [[20.0, 10.0, 0.0], [10.0, 12.0, 0.0], [0.0, 0.0, 0.0]],
            "pole_expressions": [row("s0"), row("s1"), row("s2")],
        },
    ]
    return edges, expr_steps


def _empty_plan() -> dict:
    return {"construction": {"profiles": {}, "nodes": []}}


def _call(server: McpServer, name: str, arguments: dict) -> dict:
    return server.handle_message({
        "jsonrpc": "2.0",
        "id": 2,
        "method": "tools/call",
        "params": {"name": name, "arguments": arguments},
    })


class Ug11P7T29CompareDesignOptionsTests(unittest.TestCase):
    def _server(self) -> McpServer:
        temp = tempfile.TemporaryDirectory(prefix="ug11-p7-t29-")
        self.addCleanup(temp.cleanup)
        base = Path(temp.name)
        server = McpServer(BridgeConfig(
            pipe_name="UG11-t29-offline",
            token_file=base / "bridge.token",
            helper_path=base / "M2JsonlHelper.exe",
            launch=LaunchConfig(
                nx_executable=base / "NXBIN" / "ugraf.exe",
                startup_directory=base / "startup",
                bridge_family="UG11",
                nxopen_version="11.0.0.33",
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
                "clientInfo": {"name": "t29", "version": "1"},
            },
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server

    def test_direct_tool_catalog_and_schema(self):
        tools = self._server().handle_message({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})["result"]["tools"]
        self.assertEqual(len(tools), 47)
        self.assertIn(TOOL, _UG11_DIRECT_TOOLS)
        self.assertEqual(len(_UG11_DIRECT_TOOLS), 47)
        self.assertEqual(_UG11_DIRECT_TOOLS, {tool["name"] for tool in tools})
        tool = next(item for item in tools if item["name"] == TOOL)
        schema = tool["inputSchema"]
        self.assertEqual(schema["required"], ["plan", "groups"])
        self.assertIs(schema["additionalProperties"], False)
        self.assertEqual(set(schema["properties"]), {"plan", "groups"})
        self.assertEqual(
            tool["annotations"],
            {
                "readOnlyHint": True,
                "destructiveHint": False,
                "idempotentHint": True,
                "openWorldHint": False,
            },
        )

    def test_review_shared_profile_with_line_arc_spline(self):
        server = self._server()
        edges, expr_steps = _driven_profile_edges("shared")
        self.assertEqual(len(expr_steps), 24)
        for consumer_ids in (["op_a1", "op_a2"], ["op_a1", "op_a2", "op_a3"]):
            plan = {
                "construction": {
                    "profiles": {"prof_a": {"kind": "closed_profile"}},
                    "nodes": [{"id": cid, "profile": "prof_a"} for cid in consumer_ids],
                }
            }
            groups = [
                expr_steps,
                [{"kind": "extrude", "id": cid, "frame": FRAME, "edges": edges} for cid in consumer_ids],
            ]
            with self.subTest(consumers=consumer_ids), patch.object(server._bridge, "call") as send:
                reply = _call(server, TOOL, {"plan": plan, "groups": groups})["result"]
                send.assert_not_called()
                self.assertFalse(reply["isError"])
                body = reply["structuredContent"]
                self.assertEqual(body["schema"], "v3-design-comparison/1")
                self.assertEqual(body["input_scope"], "client_supplied")
                self.assertIs(body["execution_approved"], False)
                guidance = body["design_guidance"]
                self.assertEqual(guidance["schema"], "v3-design-guidance/1")
                self.assertEqual(guidance["status"], "advisory_only")
                self.assertIs(guidance["execution_approved"], False)
                self.assertEqual(len(guidance["actions"]), 1)
                action = guidance["actions"][0]
                self.assertEqual(action["action"], "review_shared_profile")
                self.assertEqual(action["applicable_to"], consumer_ids)
                expected_dups = len(consumer_ids) - 1
                self.assertEqual(action["estimated_benefit"]["duplicate_profile_instances"], expected_dups)
                self.assertEqual(
                    action["estimated_benefit"]["duplicate_curve_producing_features"],
                    expected_dups * 3,
                )

    def test_keep_independent_by_profile_identity_and_drivers(self):
        server = self._server()
        edges_left, expr_left = _driven_profile_edges("left")
        edges_right, expr_right = _driven_profile_edges("right")
        cases = [
            (
                "different_profile_identity",
                {"prof_a": {}, "prof_b": {}},
                [{"id": "op_1", "profile": "prof_a"}, {"id": "op_2", "profile": "prof_b"}],
                expr_left,
                edges_left,
            ),
            (
                "different_named_drivers",
                {"prof_a": {}},
                [{"id": "op_1", "profile": "prof_a"}, {"id": "op_2", "profile": "prof_a"}],
                expr_left + expr_right,
                edges_right,
            ),
        ]
        for label, profiles, nodes, exprs, op2_edges in cases:
            plan = {"construction": {"profiles": profiles, "nodes": nodes}}
            groups = [
                exprs,
                [
                    {"kind": "extrude", "id": "op_1", "frame": FRAME, "edges": edges_left},
                    {"kind": "revolve", "id": "op_2", "frame": FRAME, "edges": op2_edges},
                ],
            ]
            with self.subTest(case=label), patch.object(server._bridge, "call") as send:
                reply = _call(server, TOOL, {"plan": plan, "groups": groups})["result"]
                send.assert_not_called()
                self.assertFalse(reply["isError"])
                body = reply["structuredContent"]
                self.assertIs(body["execution_approved"], False)
                actions = body["design_guidance"]["actions"]
                self.assertEqual(len(actions), 1)
                self.assertEqual(actions[0]["action"], "keep_independent")
                self.assertEqual(actions[0]["applicable_to"], ["op_1", "op_2"])
                self.assertEqual(actions[0]["estimated_benefit"]["status"], "not_estimated")

    def test_review_circular_pattern_and_suppressions(self):
        server = self._server()
        faces = ["FACE_1", "FACE_2", "FACE_3"]
        decision = {
            "path": "decisions/circular-pattern-1.json",
            "record": {
                "authority": "explicit user reply in this conversation",
                "scope": {"equal_angular_spacing": True, "fixed_count": 3},
                "observation_binding": {
                    "snapshot_id": "p1-snap-1",
                    "analysis_path": "analysis/p1.json",
                    "source_face_ids": faces,
                },
            },
        }
        plan = {
            "p1_snapshot_id": "p1-snap-1",
            "construction": {
                "profiles": {},
                "nodes": [],
                "members": [
                    {"member_index": idx, "p1_cylinder_face": face}
                    for idx, face in enumerate(faces)
                ],
            },
            "user_decisions": [decision],
        }
        with patch.object(server._bridge, "call") as send:
            reply = _call(server, TOOL, {"plan": plan, "groups": []})["result"]
            send.assert_not_called()
            self.assertFalse(reply["isError"])
            actions = reply["structuredContent"]["design_guidance"]["actions"]
            self.assertEqual(len(actions), 1)
            self.assertEqual(actions[0]["action"], "review_circular_pattern")
            self.assertEqual(actions[0]["applicable_to"], faces)
            self.assertEqual(actions[0]["estimated_benefit"]["status"], "unknown")

            mismatch = {
                **plan,
                "user_decisions": [
                    {
                        **decision,
                        "record": {
                            **decision["record"],
                            "observation_binding": {
                                **decision["record"]["observation_binding"],
                                "snapshot_id": "p1-snap-other",
                            },
                        },
                    }
                ],
            }
            suppressed_mismatch = _call(server, TOOL, {"plan": mismatch, "groups": []})["result"]
            self.assertFalse(suppressed_mismatch["isError"])
            self.assertEqual(suppressed_mismatch["structuredContent"]["design_guidance"]["actions"], [])

            bound = {
                **plan,
                "user_decisions": [
                    decision,
                    {
                        "path": "decisions/relation-bound.json",
                        "record": {"source_binding": {"relation_decision_path": decision["path"]}},
                    },
                ],
            }
            suppressed_bound = _call(server, TOOL, {"plan": bound, "groups": []})["result"]
            self.assertFalse(suppressed_bound["isError"])
            self.assertEqual(suppressed_bound["structuredContent"]["design_guidance"]["actions"], [])
            send.assert_not_called()

    def test_empty_actions_still_returns_guidance_base_and_limitations(self):
        server = self._server()
        edges, expr_steps = _driven_profile_edges("unique")
        plan = {
            "construction": {
                "profiles": {"prof_u": {}},
                "nodes": [{"id": "op_u", "profile": "prof_u"}],
            }
        }
        groups = [expr_steps, [{"kind": "extrude", "id": "op_u", "frame": FRAME, "edges": edges}]]
        with patch.object(server._bridge, "call") as send:
            reply = _call(server, TOOL, {"plan": plan, "groups": groups})["result"]
            send.assert_not_called()
            self.assertFalse(reply["isError"])
            body = reply["structuredContent"]
            self.assertEqual(body["schema"], "v3-design-comparison/1")
            self.assertIs(body["execution_approved"], False)
            guidance = body["design_guidance"]
            self.assertEqual(guidance["actions"], [])
            self.assertIs(guidance["execution_approved"], False)
            self.assertEqual(
                [pref["id"] for pref in guidance["preferences"]],
                ["prefer_native_parametric_sketch", "name_sketches_and_features_by_purpose"],
            )
            self.assertEqual(len(guidance["limitations"]), 3)

    def test_negative_rejections_and_fail_closed_gate(self):
        server = self._server()
        plan = _empty_plan()
        with patch.object(server._bridge, "call") as send:
            for args in ({}, {"plan": plan}, {"groups": []}, {"plan": plan, "groups": [], "extra": True}):
                with self.subTest(rpc_invalid=args):
                    self.assertEqual(_call(server, TOOL, args)["error"]["code"], -32602)

            malformed = [
                ("missing_construction", {"plan": {}, "groups": []}),
                ("missing_profiles", {"plan": {"construction": {"nodes": []}}, "groups": []}),
                ("missing_nodes", {"plan": {"construction": {"profiles": {}}}, "groups": []}),
                ("non_dict_step", {"plan": plan, "groups": [["not-a-dict"]]}),
                ("nan_value", {"plan": {**plan, "nan": float("nan")}, "groups": []}),
                (
                    "oversized_bytes",
                    {
                        "plan": {"construction": {"profiles": {"big": "x" * 500001}, "nodes": []}},
                        "groups": [],
                    },
                ),
                ("too_many_groups", {"plan": plan, "groups": [[] for _ in range(129)]}),
                ("too_many_steps", {"plan": plan, "groups": [[{"kind": "noop"} for _ in range(513)]]}),
                ("unhashable_expr", {"plan": plan, "groups": [[{"kind": "expression", "name": ["bad"]}]]}),
            ]
            for label, args in malformed:
                with self.subTest(rejected=label):
                    reply = _call(server, TOOL, args)["result"]
                    self.assertTrue(reply["isError"])
                    self.assertEqual(reply["structuredContent"]["error"]["code"], "V3_DESIGN_COMPARISON_REJECTED")

            server._unknown_reference_read = True
            gated = _call(server, TOOL, {"plan": plan, "groups": []})["result"]
            self.assertTrue(gated["isError"])
            self.assertEqual(gated["structuredContent"]["error"]["code"], "REFERENCE_READ_CONSISTENCY_UNKNOWN")
            send.assert_not_called()


if __name__ == "__main__":
    unittest.main()
