"""Offline V5 P7 T41 UG11 block binding (nx_prepare_block_binding) tests."""

from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src"))

from nx_sketch_mcp.bridge import BridgeFailure
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, _UG11_DIRECT_TOOLS


TOOL = "nx_prepare_block_binding"
OP = "operation.prepare_block_binding"
OWNER = {"ownership_id": "owner-1", "binding_epoch": 1}
REQUEST = dict(OWNER, operation_id="op-1", revision_id="2")
ARGS = dict(
    REQUEST, sketch_id="sketch-1", x_constraint_id="x", y_constraint_id="y",
    width_constraint_id="width", height_constraint_id="height",
    extrude_feature_id="extrude-1", body_id="body-1", action="bind",
)
ADAPTER = "model_v3_block_binding_adapter_available"
WRITE = "model_v3_block_binding_write_enabled"
STATUS = {
    "model_adapter_scope": "ug11_direct",
    "model_takeover_available": True,
    "ownership_state": "AI_OWNED",
    "model_write_enabled": True,
    "writes_halted": False,
}


def _call(server: McpServer, name: str, arguments: dict) -> dict:
    return server.handle_message({
        "jsonrpc": "2.0",
        "id": 2,
        "method": "tools/call",
        "params": {"name": name, "arguments": arguments},
    })


class Ug11P7T41BlockBindingTests(unittest.TestCase):
    def _server(self) -> McpServer:
        temp = tempfile.TemporaryDirectory(prefix="ug11-p7-t41-")
        self.addCleanup(temp.cleanup)
        base = Path(temp.name)
        server = McpServer(BridgeConfig(
            pipe_name="UG11-t41-offline",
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
                "clientInfo": {"name": "t41", "version": "1"},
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
        self.assertEqual(set(schema["required"]), set(ARGS))
        self.assertEqual(set(schema["properties"]), set(ARGS) | {"value"})
        self.assertEqual(schema["properties"]["action"]["enum"], ["bind", "edit_width", "edit_x"])
        self.assertIs(schema["additionalProperties"], False)
        self.assertIs(tool["annotations"]["readOnlyHint"], True)

    def test_capabilities_require_explicit_adapter_and_write_flags(self):
        server = self._server()
        enabled = {ADAPTER: True, WRITE: True}
        cases = [
            ({}, False, False),
            ({WRITE: True}, False, False),
            ({ADAPTER: True}, True, False),
            (enabled, True, True),
            (dict(enabled, ownership_state="HUMAN_OWNED"), True, False),
            (dict(enabled, model_write_enabled=False), True, False),
            (dict(enabled, writes_halted=True), True, False),
            (dict(enabled, model_feature_plan_adapter_available=True), True, True),
        ]
        for flag in (False, 1, "true"):
            cases.append(({ADAPTER: flag, WRITE: True}, False, False))
            cases.append(({ADAPTER: True, WRITE: flag}, True, False))

        for flags, available, writable in cases:
            with self.subTest(flags=flags), patch.object(server._bridge, "call", return_value=STATUS | flags) as send:
                caps = _call(server, "nx_get_capabilities", {})["result"]["structuredContent"]
                send.assert_called_once_with("bridge.status", {})
                self.assertIs(caps[ADAPTER], available)
                self.assertIs(caps[WRITE], writable)
                self.assertIs(OP in caps["available_operations"], available)
                native = caps.get("model_native_geometry_support", {})
                self.assertIs(OP in native.get("prepare_operations", []), available)

    def test_invalid_arguments_never_reach_bridge(self):
        server = self._server()
        invalid_cases = [
            {key: value for key, value in ARGS.items() if key != missing}
            for missing in ARGS
        ]
        invalid_cases.extend([
            dict(ARGS, extra=True),
            dict(ARGS, binding_epoch=True),
            dict(ARGS, binding_epoch=0),
            dict(ARGS, sketch_id=""),
            dict(ARGS, height_constraint_id=ARGS["x_constraint_id"]),
            dict(ARGS, action="edit_height", value="10"),
            dict(ARGS, value="1"),
            dict(ARGS, action="edit_width"),
            dict(ARGS, action="edit_x"),
            dict(ARGS, action="edit_width", value="0"),
            dict(ARGS, action="edit_x", value="-1"),
            dict(ARGS, action="edit_x", value="5 mm"),
            dict(ARGS, action="edit_width", value=5),
        ])
        with patch.object(server._bridge, "call") as send:
            for args in invalid_cases:
                with self.subTest(args=args):
                    self.assertEqual(_call(server, TOOL, args)["error"]["code"], -32602)
            send.assert_not_called()

    def test_all_actions_forwarded_unchanged(self):
        server = self._server()
        for args in (ARGS, dict(ARGS, action="edit_width", value="12.50"), dict(ARGS, action="edit_x", value="2")):
            prepared = {"operation_id": args["operation_id"], "preparation_state": "PREPARED"}
            with self.subTest(args=args), patch.object(server._bridge, "call", return_value=prepared) as send:
                reply = _call(server, TOOL, args.copy())["result"]
                send.assert_called_once_with(OP, args)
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
        failure = BridgeFailure("INVALID_BLOCK_BINDING", "Invalid block binding")
        with patch.object(server._bridge, "call", side_effect=failure) as send:
            reply = _call(server, TOOL, ARGS)["result"]
            send.assert_called_once_with(OP, ARGS)
            self.assertTrue(reply["isError"])
            self.assertEqual(reply["structuredContent"]["error"]["code"], failure.code)
            self.assertFalse(server._unknown_operation_ids)

    def test_unknown_reference_read_blocks_block_binding_locally(self):
        server = self._server()
        server._unknown_reference_read = True
        with patch.object(server._bridge, "call") as send:
            reply = _call(server, TOOL, ARGS)["result"]
            self.assertTrue(reply["isError"])
            self.assertEqual(reply["structuredContent"]["error"]["code"], "REFERENCE_READ_CONSISTENCY_UNKNOWN")
            send.assert_not_called()

    def test_local_write_halt_forces_block_binding_write_disabled_in_status(self):
        bridge_status = STATUS | {ADAPTER: True, WRITE: True}
        for mode in ("unknown_operation", "unknown_reference_read"):
            server = self._server()
            if mode == "unknown_operation":
                server._unknown_operation_ids.add("op-unknown")
            else:
                server._unknown_reference_read = True
            with self.subTest(mode=mode), patch.object(server._bridge, "call", return_value=bridge_status):
                status = _call(server, "nx_bridge_status", {})["result"]["structuredContent"]
                self.assertIs(status["writes_halted"], True)
                self.assertIs(status[WRITE], False)


if __name__ == "__main__":
    unittest.main()
