"""Offline V5 P7 T31 UG11 V3 composition (nx_prepare_v3_composition) tests."""

from copy import deepcopy
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src"))

from nx_sketch_mcp.bridge import BridgeFailure
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, _UG11_DIRECT_TOOLS


TOOL = "nx_prepare_v3_composition"
OP = "operation.prepare_v3_composition"
OWNER = {"ownership_id": "owner-1", "binding_epoch": 1}
REQUEST = dict(OWNER, operation_id="op-1", revision_id="2")
FRAME = {"origin": [0, 0, 0], "x_axis": [1, 0, 0], "y_axis": [0, 1, 0]}
STEPS = [
    {"kind": "expression", "id": "radius", "name": "v3_radius", "formula": "5", "unit": "mm"},
    {
        "kind": "extrude", "id": "base", "frame": FRAME, "direction": [0, 0, 1],
        "edges": [{"kind": "circle", "center": [0, 0], "radius": 5.0, "radius_expression": "v3_radius"}],
        "start": 0, "end": 10,
    },
    {
        "kind": "revolve", "id": "ring", "frame": FRAME, "axis_point": [0, 0, 0], "axis_direction": [0, 1, 0],
        "edges": [{"kind": "circle", "center": [12, 0], "radius": 2.0}],
        "start_degrees": 0, "end_degrees": 360,
    },
    dict(FRAME, kind="prism", id="clip", lengths=[3, 4, 12]),
    {"kind": "boolean", "id": "cut", "operation": "subtract", "target": "base", "tools": ["clip"], "retain_tools": False},
]
ARGS = dict(REQUEST, steps=STEPS)


def _call(server: McpServer, name: str, arguments: dict) -> dict:
    return server.handle_message({
        "jsonrpc": "2.0",
        "id": 2,
        "method": "tools/call",
        "params": {"name": name, "arguments": arguments},
    })


class Ug11P7T31V3CompositionTests(unittest.TestCase):
    def _server(self) -> McpServer:
        temp = tempfile.TemporaryDirectory(prefix="ug11-p7-t31-")
        self.addCleanup(temp.cleanup)
        base = Path(temp.name)
        server = McpServer(BridgeConfig(
            pipe_name="UG11-t31-offline",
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
                "clientInfo": {"name": "t31", "version": "1"},
            },
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server

    def test_direct_tool_catalog_schema_and_annotations(self):
        tools = self._server().handle_message({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})["result"]["tools"]
        self.assertEqual(len(tools), 47)
        self.assertIn(TOOL, _UG11_DIRECT_TOOLS)
        self.assertEqual(len(_UG11_DIRECT_TOOLS), 47)
        self.assertEqual(_UG11_DIRECT_TOOLS, {tool["name"] for tool in tools})
        tool = next(item for item in tools if item["name"] == TOOL)
        schema = tool["inputSchema"]
        self.assertEqual(
            schema["required"],
            ["operation_id", "ownership_id", "binding_epoch", "revision_id", "steps"],
        )
        self.assertIs(schema["additionalProperties"], False)
        self.assertEqual(set(schema["properties"]), set(ARGS))
        self.assertEqual(schema["properties"]["steps"]["minItems"], 1)
        self.assertEqual(schema["properties"]["steps"]["maxItems"], 512)
        self.assertEqual(
            tool["annotations"],
            {
                "readOnlyHint": True,
                "destructiveHint": False,
                "idempotentHint": False,
                "openWorldHint": False,
            },
        )

    def test_ug11_capabilities_advertise_composition_by_adapter_and_ownership(self):
        server = self._server()
        status = {
            "model_adapter_scope": "ug11_direct",
            "model_takeover_available": True,
            "model_v3_composition_adapter_available": True,
            "model_v3_composition_write_enabled": True,
            "ownership_state": "AI_OWNED",
            "model_write_enabled": True,
            "writes_halted": False,
        }
        with patch.object(server._bridge, "call", return_value=status) as send:
            caps = _call(server, "nx_get_capabilities", {})["result"]["structuredContent"]
            send.assert_called_once_with("bridge.status", {})
            self.assertIn(OP, caps["available_operations"])
            self.assertIn(OP, caps["model_native_geometry_support"]["prepare_operations"])
            self.assertIs(caps["model_v3_composition_adapter_available"], True)
            self.assertIs(caps["model_v3_composition_write_enabled"], True)
            self.assertEqual(caps["model_v3_composition_write_support"]["operation"], OP)

            omitted_write = dict(status)
            omitted_write.pop("model_v3_composition_write_enabled")
            send.return_value = omitted_write
            caps = _call(server, "nx_get_capabilities", {})["result"]["structuredContent"]
            self.assertIs(caps["model_v3_composition_adapter_available"], True)
            self.assertIs(caps["model_v3_composition_write_enabled"], False)

            send.return_value = dict(status, model_feature_plan_adapter_available=True)
            caps = _call(server, "nx_get_capabilities", {})["result"]["structuredContent"]
            self.assertIn(OP, caps["model_native_geometry_support"]["prepare_operations"])

            send.return_value = dict(status, ownership_state="HUMAN_OWNED")
            caps = _call(server, "nx_get_capabilities", {})["result"]["structuredContent"]
            self.assertIs(caps["model_v3_composition_adapter_available"], True)
            self.assertIs(caps["model_v3_composition_write_enabled"], False)

            send.return_value = dict(status, model_v3_composition_adapter_available=False)
            caps = _call(server, "nx_get_capabilities", {})["result"]["structuredContent"]
            self.assertNotIn(OP, caps["available_operations"])
            self.assertNotIn("model_v3_composition_write_support", caps)

    def test_invalid_arguments_never_reach_bridge(self):
        server = self._server()
        invalid_cases = [
            {key: value for key, value in ARGS.items() if key != missing}
            for missing in ARGS
        ]
        invalid_cases.extend([
            dict(ARGS, extra=True),
            dict(ARGS, steps=[]),
            dict(ARGS, steps=[dict(STEPS[0], kind="invalid")]),
            dict(ARGS, steps=[{"kind": "expression"}]),
            dict(ARGS, steps=[dict(STEPS[0], id="")]),
            dict(ARGS, steps=[dict(STEPS[0], id="   ")]),
            dict(ARGS, steps=[STEPS[0], dict(STEPS[1], id=STEPS[0]["id"])]),
            dict(ARGS, steps=[dict(STEPS[1], end=float("nan"))]),
            dict(ARGS, steps=[dict(STEPS[1], end=float("inf"))]),
            dict(ARGS, steps=[dict(STEPS[0], formula="1" * 14001)]),
            dict(ARGS, binding_epoch=1.5),
            dict(ARGS, binding_epoch="1"),
            dict(ARGS, binding_epoch=True),
        ])
        with patch.object(server._bridge, "call") as send:
            for args in invalid_cases:
                with self.subTest(args=args):
                    self.assertEqual(_call(server, TOOL, args)["error"]["code"], -32602)
            send.assert_not_called()

    def test_all_step_kinds_forwarded_unchanged(self):
        server = self._server()
        prepared = {"operation_id": REQUEST["operation_id"], "preparation_state": "PREPARED"}
        with patch.object(server._bridge, "call", return_value=prepared) as send:
            reply = _call(server, TOOL, deepcopy(ARGS))["result"]
            send.assert_called_once_with(OP, ARGS)
            self.assertFalse(reply["isError"])
            self.assertFalse(server._unknown_operation_ids)

    def test_fail_closed_latches_unknown_operation(self):
        signals = [
            {"state": "UNKNOWN"},
            {"state": "UNKNOWN_FROZEN"},
            {"preparation_state": "UNKNOWN_FROZEN"},
            {"writes_halted": True},
            {"outcome_unknown": True},
        ]
        cases = [
            ("bridge_outcome_unknown", BridgeFailure("BRIDGE_TIMEOUT", "Prepare timed out", outcome_unknown=True)),
            ("unknown_code", BridgeFailure("OPERATION_OUTCOME_UNKNOWN", "Prepare outcome unknown", outcome_unknown=False)),
        ]
        for signal in signals:
            cases.append(("direct", signal))
            cases.append(("nested", {"result": signal}))

        for label, outcome in cases:
            server = self._server()
            with self.subTest(case=label, outcome=outcome), patch.object(server._bridge, "call", side_effect=[outcome]) as send:
                reply = _call(server, TOOL, ARGS)["result"]
                if isinstance(outcome, BridgeFailure):
                    self.assertTrue(reply["isError"])
                    self.assertEqual(reply["structuredContent"]["error"]["code"], outcome.code)
                self.assertEqual(server._unknown_operation_ids, {REQUEST["operation_id"]})

                for operation_id in (REQUEST["operation_id"], "op-2"):
                    gated = _call(server, TOOL, dict(ARGS, operation_id=operation_id))["result"]
                    self.assertTrue(gated["isError"])
                    self.assertEqual(gated["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")
                send.assert_called_once_with(OP, ARGS)

    def test_non_uncertain_bridge_failure_does_not_latch_unknown(self):
        server = self._server()
        failure = BridgeFailure("INVALID_COMPOSITION", "Invalid composition")
        with patch.object(server._bridge, "call", side_effect=failure) as send:
            reply = _call(server, TOOL, ARGS)["result"]
            send.assert_called_once_with(OP, ARGS)
            self.assertTrue(reply["isError"])
            self.assertEqual(reply["structuredContent"]["error"]["code"], failure.code)
            self.assertFalse(server._unknown_operation_ids)

    def test_unknown_reference_read_blocks_composition_locally(self):
        server = self._server()
        server._unknown_reference_read = True
        with patch.object(server._bridge, "call") as send:
            reply = _call(server, TOOL, ARGS)["result"]
            self.assertTrue(reply["isError"])
            self.assertEqual(reply["structuredContent"]["error"]["code"], "REFERENCE_READ_CONSISTENCY_UNKNOWN")
            send.assert_not_called()

    def test_local_write_halt_forces_composition_write_disabled_in_status(self):
        bridge_status = {
            "model_adapter_scope": "ug11_direct",
            "model_takeover_available": True,
            "model_v3_composition_adapter_available": True,
            "model_v3_composition_write_enabled": True,
            "ownership_state": "AI_OWNED",
            "model_write_enabled": True,
            "writes_halted": False,
        }
        for mode in ("unknown_operation", "unknown_reference_read"):
            server = self._server()
            if mode == "unknown_operation":
                server._unknown_operation_ids.add("op-unknown")
            else:
                server._unknown_reference_read = True
            with self.subTest(mode=mode), patch.object(server._bridge, "call", return_value=bridge_status):
                status = _call(server, "nx_bridge_status", {})["result"]["structuredContent"]
                self.assertIs(status["writes_halted"], True)
                self.assertIs(status["model_v3_composition_write_enabled"], False)


if __name__ == "__main__":
    unittest.main()
