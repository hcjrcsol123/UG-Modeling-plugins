"""Offline V5 P7 T09 UG11 reference snapshot and consistency tests."""

from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src"))

from nx_sketch_mcp.bridge import BridgeFailure
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, _UG11_DIRECT_TOOLS


TOOL = "nx_inspect_reference"
OP = "model.inspect_reference"
ADAPTER = "model_reference_adapter_available"
DETAIL_ADAPTER = "model_reference_detail_adapter_available"
OWNER = {"ownership_id": "owner-1", "binding_epoch": 1}
REQUEST = dict(OWNER, revision_id="2", snapshot_id="snap-1")
FACE = {
    "label": "top", "uf_type": 22, "surface_type": "Planar",
    "bounding_box": [0, 0, 5, 10, 20, 5], "edge_count": 4,
}
DETAIL = {
    "match_linear": 0.01, "curve_tolerance": 0.001, "surface_tolerance": 0.002,
    "selectors": [FACE],
}


def call(server: McpServer, name: str, args: dict) -> dict:
    return server.handle_message({
        "jsonrpc": "2.0", "id": 2, "method": "tools/call",
        "params": {"name": name, "arguments": args},
    })


class Ug11P7T09InspectReferenceTests(unittest.TestCase):
    def server(self) -> McpServer:
        temp = tempfile.TemporaryDirectory(prefix="ug11-p7-t09-")
        self.addCleanup(temp.cleanup)
        base = Path(temp.name)
        server = McpServer(BridgeConfig(
            pipe_name="UG11-t09-offline", token_file=base / "bridge.token",
            helper_path=base / "M2JsonlHelper.exe",
            launch=LaunchConfig(
                nx_executable=base / "NXBIN" / "ugraf.exe", startup_directory=base / "startup",
                bridge_family="UG11", nxopen_version="11.0.0.33",
            ),
        ))
        self.addCleanup(server.close)
        server.handle_message({
            "jsonrpc": "2.0", "id": 1, "method": "initialize",
            "params": {"protocolVersion": "2025-11-25", "capabilities": {},
                       "clientInfo": {"name": "t09", "version": "1"}},
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server

    def test_direct_tool_catalog(self):
        tools = self.server().handle_message({
            "jsonrpc": "2.0", "id": 2, "method": "tools/list",
        })["result"]["tools"]
        self.assertEqual(len(tools), 47)
        self.assertIn(TOOL, _UG11_DIRECT_TOOLS)
        self.assertEqual(len(_UG11_DIRECT_TOOLS), 47)
        self.assertEqual(_UG11_DIRECT_TOOLS, {tool["name"] for tool in tools})

    def test_capabilities_require_takeover_and_matching_adapters(self):
        status = {
            "model_adapter_scope": "ug11_direct", "model_takeover_available": True,
            "ownership_state": "AI_OWNED", "model_read_available": True,
            ADAPTER: True, DETAIL_ADAPTER: True,
        }
        server = self.server()
        for override, inventory, detail in (
            ({}, True, True),
            ({DETAIL_ADAPTER: False}, True, False),
            ({ADAPTER: False}, False, False),
            ({"model_takeover_available": False}, False, False),
            ({"model_adapter_scope": "transport_only"}, False, False),
        ):
            with self.subTest(override=override), patch.object(server._bridge, "call", return_value=status | override):
                report = call(server, "nx_get_capabilities", {})["result"]["structuredContent"]
                self.assertIs(report[ADAPTER], inventory)
                self.assertIs(report[DETAIL_ADAPTER], detail)
                self.assertEqual(OP in report["available_operations"], inventory)

    def test_inventory_and_detail_forwarding(self):
        server = self.server()
        for extra in ({}, {"body_id": "BODY_1"}, {"body_id": "BODY_1", "detail": DETAIL}):
            args = REQUEST | extra
            schema = "v3-reference-detail-v2" if "detail" in extra else "v3-reference-inventory-v1"
            payload = {"ok": True, "schema": schema, "snapshot_id": args["snapshot_id"]}
            with self.subTest(extra=extra), patch.object(server._bridge, "call", return_value=payload) as send:
                reply = call(server, TOOL, args)["result"]
                send.assert_called_once_with(OP, args)
                self.assertFalse(reply["isError"])
                self.assertEqual(reply["structuredContent"], payload)

    def test_invalid_arguments_never_reach_bridge(self):
        server = self.server()
        with patch.object(server._bridge, "call") as send:
            for args in (
                dict(OWNER, revision_id="2"), dict(REQUEST, extra=True),
                dict(REQUEST, detail=dict(DETAIL, match_linear=0)),
                dict(REQUEST, detail=dict(DETAIL, curve_tolerance=-1)),
                dict(REQUEST, detail=dict(DETAIL, surface_tolerance=True)),
                dict(REQUEST, detail=dict(DETAIL, selectors=[])),
                dict(REQUEST, detail=dict(DETAIL, selectors=[dict(FACE, uf_type=16)])),
            ):
                with self.subTest(args=args):
                    self.assertEqual(call(server, TOOL, args)["error"]["code"], -32602)
            send.assert_not_called()

    def test_incomplete_snapshot_allows_another_read_and_return(self):
        server = self.server()
        payload = {"ok": False, "read_consistency_fault": False, "snapshot_id": "snap-1"}
        with patch.object(server._bridge, "call", return_value=payload) as send:
            reply = call(server, TOOL, REQUEST)["result"]
            self.assertTrue(reply["isError"])
            self.assertEqual(reply["structuredContent"], payload)
            self.assertFalse(server._unknown_reference_read)
            send.return_value = {"ok": True}
            self.assertFalse(call(server, TOOL, dict(REQUEST, snapshot_id="snap-2"))["result"]["isError"])
            send.assert_called_with(OP, dict(REQUEST, snapshot_id="snap-2"))
            self.assertFalse(call(server, "nx_return", OWNER)["result"]["isError"])
            send.assert_called_with("ownership.return", OWNER)

    def test_unknown_reference_read_blocks_model_actions_and_return(self):
        for outcome in (
            {"ok": False, "read_consistency_fault": True},
            {"ok": False, "writes_halted": True},
            BridgeFailure("BRIDGE_TIMEOUT", "Read timed out", outcome_unknown=True),
            BridgeFailure("M3_ANALYSIS_STATE_UNKNOWN",
                          "Work part dirty state changed or could not be confirmed during binding check."),
        ):
            server = self.server()
            with self.subTest(outcome=outcome), patch.object(server._bridge, "call", side_effect=[outcome]) as send:
                self.assertTrue(call(server, TOOL, REQUEST)["result"]["isError"])
                self.assertTrue(server._unknown_reference_read)
                for name in ("nx_inspect_part", "nx_return"):
                    reply = call(server, name, OWNER)["result"]
                    self.assertTrue(reply["isError"])
                    self.assertEqual(reply["structuredContent"]["error"]["code"], "REFERENCE_READ_CONSISTENCY_UNKNOWN")
                send.assert_called_once_with(OP, REQUEST)
                send.side_effect = None
                send.return_value = {"writes_halted": False}
                report = call(server, "nx_get_capabilities", {})["result"]["structuredContent"]
                self.assertIs(report["writes_halted"], True)
                self.assertIs(report["reference_read_outcome_unknown"], True)
                self.assertEqual(report["reference_read_gate_scope"], "current_server_process_only")


if __name__ == "__main__":
    unittest.main()
