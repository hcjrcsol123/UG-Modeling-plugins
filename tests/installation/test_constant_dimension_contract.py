"""Offline contract tests for native numeric-constant (p#=<num>) sketch and feature modeling."""

from __future__ import annotations

from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "src"))

from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.reference_rebuild.design_guidance import SKETCH_PREFERENCE, design_guidance_base
from nx_sketch_mcp.server import McpServer, TOOLS, _UG11_DIRECT_TOOLS


class ConstantDimensionContractTests(unittest.TestCase):
    def _make_server(self, *, bridge_family: str = "UG11") -> tuple[McpServer, dict]:
        temp = tempfile.TemporaryDirectory(prefix="nx-const-dim-")
        self.addCleanup(temp.cleanup)
        base = Path(temp.name)
        launch = LaunchConfig(
            nx_executable=base / "NXBIN" / "ugraf.exe",
            startup_directory=base / "startup",
            bridge_family=bridge_family,
            nxopen_version="11.0.0.33" if bridge_family == "UG11" else "2506.1700",
        )
        server = McpServer(BridgeConfig(
            pipe_name="nx-const-dim-test",
            token_file=base / "bridge.token",
            helper_path=base / "M2JsonlHelper.exe",
            launch=launch,
        ))
        self.addCleanup(server.close)
        init = server.handle_message({
            "jsonrpc": "2.0",
            "id": 1,
            "method": "initialize",
            "params": {
                "protocolVersion": "2025-11-25",
                "capabilities": {},
                "clientInfo": {"name": "const-dim-test", "version": "1"},
            },
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server, init["result"]

    def _call(self, server: McpServer, name: str, arguments: dict, req_id: int = 2) -> dict:
        return server.handle_message({
            "jsonrpc": "2.0",
            "id": req_id,
            "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })

    def test_tool_descriptions_and_guidance_promote_native_numeric_constants(self) -> None:
        server, init_result = self._make_server(bridge_family="UG11")
        tools = server.handle_message({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})["result"]["tools"]
        self.assertEqual(len(tools), 47)
        self.assertEqual(_UG11_DIRECT_TOOLS, {tool["name"] for tool in tools})
        by_name = {tool["name"]: tool for tool in tools}

        sketch_tool = by_name["nx_prepare_sketch"]
        self.assertEqual(
            sketch_tool["inputSchema"]["properties"]["constraint_mode"],
            {"type": "string", "enum": ["legacy_driving", "geometry_only"], "default": "legacy_driving"},
        )
        self.assertIn("p#=<num>", sketch_tool["description"])
        self.assertIn("double-click", sketch_tool["description"])
        self.assertIn("opt-in", sketch_tool["description"])
        self.assertNotIn("m3_", sketch_tool["description"])

        comp_tool = by_name["nx_prepare_v3_composition"]
        self.assertEqual(
            comp_tool["inputSchema"]["required"],
            ["operation_id", "ownership_id", "binding_epoch", "revision_id", "steps"],
        )
        self.assertIn("p#=<num>", comp_tool["description"])
        self.assertIn("double-click", comp_tool["description"])
        self.assertIn("parametric linkage is explicitly requested", comp_tool["description"])

        journal_tool = by_name["nx_run_journal"]
        self.assertEqual(
            set(journal_tool["inputSchema"]["required"]),
            {"operation_id", "language", "args", "observation_root", "timeout_seconds"},
        )
        self.assertIn("p#=<num>", journal_tool["description"])
        self.assertIn("Expressions.Rename", journal_tool["description"])
        self.assertIn("double-click", journal_tool["description"])
        self.assertIn("parametric linkage is explicitly requested", journal_tool["description"])

        self.assertIn("p#=<num>", SKETCH_PREFERENCE)
        self.assertIn("double-click", SKETCH_PREFERENCE)
        self.assertIn("p#=<num>", init_result["instructions"])
        base = design_guidance_base()
        self.assertEqual(
            [pref["id"] for pref in base["preferences"]],
            ["prefer_native_parametric_sketch", "name_sketches_and_features_by_purpose"],
        )

        # Full capability response preserves schema and documents p#=<num> on legacy_driving.
        full_server, _ = self._make_server(bridge_family="NX2506")
        status = {
            "ownership_state": "AI_OWNED",
            "model_adapter_scope": "native_model",
            "model_takeover_available": True,
            "model_feature_plan_adapter_available": True,
            "model_write_enabled": True,
            "writes_halted": False,
        }
        with patch.object(full_server._bridge, "call", return_value=status):
            caps = self._call(full_server, "nx_get_capabilities", {})["result"]["structuredContent"]
        self.assertIn(
            "p#=<num>",
            caps["model_native_geometry_support"]["sketch"]["constraint_modes"]["legacy_driving"],
        )

    def test_prepare_sketch_and_readback_accept_native_p_expressions(self) -> None:
        server, _ = self._make_server(bridge_family="UG11")
        sketch_args = {
            "operation_id": "op-sketch-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "plane": "XY",
            "origin_mm": [0.0, 0.0, 0.0],
            "geometries": [
                {"id": "rect1", "type": "rectangle", "corner_mm": [0.0, 0.0], "width_mm": 20.0, "height_mm": 10.0},
            ],
        }
        prepared_reply = {
            "operation_id": "op-sketch-1",
            "state": "SUCCEEDED",
            "result": {"plan": {"plan_id": "plan-1"}},
        }
        with patch.object(server._bridge, "call", return_value=prepared_reply) as send:
            resp = self._call(server, "nx_prepare_sketch", sketch_args, req_id=10)
            self.assertNotIn("error", resp)
            self.assertFalse(resp["result"]["isError"])
            cmd, payload = send.call_args.args
            self.assertEqual(cmd, "operation.prepare_sketch")
            self.assertNotIn("constraint_mode", payload)
            self.assertEqual(payload["geometries"][0]["id"], "rect1")

        # Explicit constraint_mode='legacy_driving' preserves wire compatibility.
        with patch.object(server._bridge, "call", return_value=prepared_reply) as send:
            resp = self._call(
                server,
                "nx_prepare_sketch",
                dict(sketch_args, operation_id="op-sketch-2", constraint_mode="legacy_driving"),
                req_id=11,
            )
            self.assertNotIn("error", resp)
            self.assertFalse(resp["result"]["isError"])
            self.assertNotIn("constraint_mode", send.call_args.args[1])

        # Native NX p#=<num> driving dimensions pass through inspect/prepare/execute/verify cleanly.
        native_sketch_readback = {
            "ownership_state": "AI_OWNED",
            "sketch": {
                "journal_id": "SKETCH_000",
                "constraints": [
                    {
                        "journal_id": "DIM_W",
                        "class": "DIMENSIONAL",
                        "constraint_type": "HorizontalDim",
                        "is_driving": True,
                        "value": 20.0,
                        "expression_name": "p1",
                        "expression_rhs": "20",
                        "expression_value": 20.0,
                    },
                    {
                        "journal_id": "DIM_H",
                        "class": "DIMENSIONAL",
                        "constraint_type": "VerticalDim",
                        "is_driving": True,
                        "value": 10.0,
                        "expression_name": "p2",
                        "expression_rhs": "10",
                        "expression_value": 10.0,
                    },
                ],
            },
        }
        with patch.object(server._bridge, "call", return_value=native_sketch_readback):
            inspected = self._call(
                server,
                "nx_inspect_sketch",
                {"ownership_id": "owner-1", "binding_epoch": 1, "sketch_id": "SKETCH_000"},
                req_id=12,
            )["result"]["structuredContent"]
        expr_names = [c["expression_name"] for c in inspected["sketch"]["constraints"]]
        self.assertEqual(expr_names, ["p1", "p2"])
        self.assertTrue(all(not name.startswith("m3_") for name in expr_names))

        # Editing a native p# driving dimension through nx_prepare_operation requires no m3_ prefix.
        edit_args = {
            "operation_id": "op-edit-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-2",
            "sketch_id": "SKETCH_000",
            "constraint_id": "DIM_W",
            "value": "25",
            "unit": "mm",
        }
        edit_reply = {
            "operation_id": "op-edit-1",
            "state": "SUCCEEDED",
            "result": {
                "plan": {"plan_id": "plan-edit-1"},
                "target": {"expression_name": "p1", "expression_rhs": "20", "unit": "mm"},
            },
        }
        with patch.object(server._bridge, "call", return_value=edit_reply) as send:
            edited = self._call(server, "nx_prepare_operation", edit_args, req_id=13)["result"]
            self.assertFalse(edited["isError"])
            self.assertEqual(send.call_args.args[0], "operation.prepare")
            self.assertEqual(edited["structuredContent"]["result"]["target"]["expression_name"], "p1")

    def test_v3_composition_allows_constant_only_and_opt_in_expression_steps(self) -> None:
        server, _ = self._make_server(bridge_family="UG11")
        frame = {"origin": [0, 0, 0], "x_axis": [1, 0, 0], "y_axis": [0, 1, 0]}
        constant_only = {
            "operation_id": "op-comp-const",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "steps": [
                {
                    "kind": "extrude",
                    "id": "base",
                    "frame": frame,
                    "direction": [0, 0, 1],
                    "edges": [{"kind": "circle", "center": [0, 0], "radius": 10.0}],
                    "start": 0,
                    "end": 15,
                },
            ],
        }
        with patch.object(server._bridge, "call", return_value={"operation_id": "op-comp-const", "state": "QUEUED"}) as send:
            reply = self._call(server, "nx_prepare_v3_composition", constant_only, req_id=20)["result"]
            self.assertFalse(reply["isError"])
            self.assertEqual(send.call_args.args[0], "operation.prepare_v3_composition")
            self.assertEqual([s["kind"] for s in send.call_args.args[1]["steps"]], ["extrude"])


if __name__ == "__main__":
    unittest.main()
