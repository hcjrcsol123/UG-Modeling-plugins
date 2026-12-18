"""Offline UG11 standalone Python journal readback tests for nx_get_journal."""

import base64
import json
import locale
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src"))

from nx_sketch_mcp import journal
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, TOOLS, _UG11_DIRECT_TOOLS


def _init_server(config: BridgeConfig) -> McpServer:
    server = McpServer(config)
    server.handle_message({
        "jsonrpc": "2.0", "id": 1, "method": "initialize",
        "params": {"protocolVersion": "2025-11-25", "capabilities": {},
                   "clientInfo": {"name": "t47", "version": "1"}},
    })
    server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized"})
    return server


def _call_tool(server: McpServer, name: str, args: dict) -> dict:
    return server.handle_message({
        "jsonrpc": "2.0", "id": 2, "method": "tools/call",
        "params": {"name": name, "arguments": args},
    })


class GetJournalTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.coord = self.root / "coord"
        self.coord.mkdir()
        self.ugraf = self.root / "ugraf.exe"
        self.ugraf.write_bytes(b"")
        self.ugraf.with_name("run_journal.exe").write_bytes(b"")
        self.config = BridgeConfig(
            "ug11-t47", self.root / "bridge.token", self.root / "helper.exe",
            launch=LaunchConfig(self.ugraf, self.root / "startup",
                                bridge_family="UG11", nxopen_version="11.0.0.33"),
        )
        self.server = _init_server(self.config)
        self.addCleanup(self.server.close)
        root_patch = patch.object(journal, "_root", return_value=self.coord)
        root_patch.start()
        self.addCleanup(root_patch.stop)

    def op_dir(self, operation_id: str = "t47") -> Path:
        directory = self.coord / "operations" / operation_id
        directory.mkdir(parents=True, exist_ok=True)
        return directory

    def get_journal(self, operation_id: str = "t47", server: McpServer | None = None) -> dict:
        reply = _call_tool(server or self.server, "nx_get_journal", {"operation_id": operation_id})
        self.assertNotIn("error", reply)
        result = reply["result"]
        self.assertFalse(result.get("isError"))
        return result["structuredContent"]

    def test_catalog_schema_and_input_validation(self):
        self.assertEqual(len(_UG11_DIRECT_TOOLS), 47)
        self.assertIn("nx_get_journal", _UG11_DIRECT_TOOLS)
        tool = next(t for t in TOOLS if t["name"] == "nx_get_journal")
        self.assertTrue(tool["annotations"]["readOnlyHint"])
        self.assertTrue(tool["annotations"]["idempotentHint"])
        schema = tool["inputSchema"]
        self.assertEqual(schema["required"], ["operation_id"])
        self.assertFalse(schema["additionalProperties"])

        offline_server = _init_server(BridgeConfig(None, None, None))
        self.addCleanup(offline_server.close)
        offline_caps = _call_tool(offline_server, "nx_get_capabilities", {})
        self.assertIn("nx_get_journal", offline_caps["result"]["structuredContent"]["standalone_journal"]["tools"])
        ug11_caps = _call_tool(self.server, "nx_get_capabilities", {})
        self.assertIn("nx_get_journal", ug11_caps["result"]["structuredContent"]["standalone_journal"]["tools"])

        invalid_cases = [
            {},
            {"operation_id": "t47", "extra": 1},
            {"operation_id": ""},
            {"operation_id": "CON"},
            {"operation_id": "../bad"},
            {"operation_id": "a" * 65},
            {"operation_id": 123},
        ]
        for args in invalid_cases:
            with self.subTest(args=args):
                err = _call_tool(self.server, "nx_get_journal", args)["error"]
                self.assertEqual(err["code"], -32602)

        missing = _call_tool(self.server, "nx_get_journal", {"operation_id": "missing_op"})["error"]
        self.assertEqual(missing["code"], -32602)
        self.assertIn("operation_id not found", missing["message"])

    def test_gate_independence_offline_and_read_only_non_mutation(self):
        directory = self.op_dir("t47")
        state_path = directory / "state.json"
        active_path = self.coord / "active.json"
        gate_path = self.coord / "gate.lock"
        state_bytes = b'{\n  "operation_id": "t47",\n  "status": "UNKNOWN"\n}\n'
        active_bytes = b'{"operation_id":"t47","created_at":"2026-01-01T00:00:00+00:00"}'
        gate_bytes = b"lock-marker"
        state_path.write_bytes(state_bytes)
        active_path.write_bytes(active_bytes)
        gate_path.write_bytes(gate_bytes)

        self.server._unknown_reference_read = True
        blocked = _call_tool(self.server, "nx_run_journal", {
            "operation_id": "t47_run", "language": "python", "args": [],
            "script_content": "pass", "observation_root": str(self.root), "timeout_seconds": 5,
        })["result"]
        self.assertEqual(blocked["structuredContent"]["error"]["code"], "REFERENCE_READ_CONSISTENCY_UNKNOWN")

        got = self.get_journal("t47", server=self.server)
        self.assertEqual(got["status"], "UNKNOWN")
        self.assertTrue(got["state_is_last_recorded"])
        self.assertEqual(got["supervisor_health"], "unknown")

        offline_server = _init_server(BridgeConfig(None, None, None, launch=None))
        self.addCleanup(offline_server.close)
        got_offline = self.get_journal("t47", server=offline_server)
        self.assertEqual(got_offline["status"], "UNKNOWN")

        self.assertEqual(state_path.read_bytes(), state_bytes)
        self.assertEqual(active_path.read_bytes(), active_bytes)
        self.assertEqual(gate_path.read_bytes(), gate_bytes)

    def test_persistent_readback_all_statuses_and_fresh_server_instance(self):
        active_path = self.coord / "active.json"
        active_bytes = b'{"operation_id":"op_unknown"}'
        active_path.write_bytes(active_bytes)

        for status in ("STARTING", "RUNNING", "SUCCEEDED", "FAILED", "REJECTED", "UNKNOWN"):
            with self.subTest(status=status):
                op_id = f"op_{status.lower()}"
                directory = self.op_dir(op_id)
                state_path = directory / "state.json"
                payload = {"operation_id": op_id, "status": status, "marker": status}
                journal._json_write(state_path, payload)
                before_bytes = state_path.read_bytes()

                got = self.get_journal(op_id)
                self.assertEqual(got["operation_id"], op_id)
                self.assertEqual(got["status"], status)
                self.assertTrue(got["state_is_last_recorded"])
                self.assertEqual(got["supervisor_health"], "unknown")
                self.assertNotIn("stdout", got)
                self.assertNotIn("stderr", got)
                self.assertEqual(state_path.read_bytes(), before_bytes)

        self.assertEqual(active_path.read_bytes(), active_bytes)
        self.assertFalse((self.coord / "gate.lock").exists())

        with patch.object(journal, "_windows"), patch.object(subprocess, "Popen") as popen, \
                patch.object(subprocess, "CREATE_NO_WINDOW", 0, create=True), \
                patch.object(subprocess, "DETACHED_PROCESS", 0, create=True):
            submit_reply = _call_tool(self.server, "nx_run_journal", {
                "operation_id": "persisted_op", "language": "python", "args": ["--a"],
                "script_content": "x = 1", "observation_root": str(self.root), "timeout_seconds": 10,
            })
            self.assertNotIn("error", submit_reply)
            submitted = submit_reply["result"]["structuredContent"]
            popen.assert_called_once()

        fresh = _init_server(self.config)
        self.addCleanup(fresh.close)
        readback = self.get_journal("persisted_op", server=fresh)
        for key, value in submitted.items():
            self.assertEqual(readback[key], value)
        self.assertTrue(readback["state_is_last_recorded"])
        self.assertEqual(readback["supervisor_health"], "unknown")

    def test_reserved_dir_without_state_and_corrupt_or_unreadable_state(self):
        reserved_dir = self.op_dir("reserved_no_state")
        active_path = self.coord / "active.json"
        active_bytes = b'{"operation_id":"other"}'
        active_path.write_bytes(active_bytes)

        got = self.get_journal("reserved_no_state")
        self.assertEqual(got, {
            "operation_id": "reserved_no_state",
            "status": "UNKNOWN",
            "error": "reserved operation has no complete state record",
            "state_is_last_recorded": True,
            "supervisor_health": "unknown",
        })
        self.assertFalse((reserved_dir / "state.json").exists())
        self.assertEqual(active_path.read_bytes(), active_bytes)
        self.assertFalse((self.coord / "gate.lock").exists())

        corrupt_dir = self.op_dir("corrupt_json")
        (corrupt_dir / "state.json").write_bytes(b"{not valid json")
        with self.assertRaises(json.JSONDecodeError):
            journal.get("corrupt_json")
        self.assertEqual(_call_tool(self.server, "nx_get_journal", {"operation_id": "corrupt_json"})["error"]["code"], -32602)

        non_dict_dir = self.op_dir("non_dict_json")
        (non_dict_dir / "state.json").write_text("[]", encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "invalid operation record"):
            journal.get("non_dict_json")
        self.assertEqual(_call_tool(self.server, "nx_get_journal", {"operation_id": "non_dict_json"})["error"]["code"], -32602)

        unreadable_dir = self.op_dir("unreadable_state")
        (unreadable_dir / "state.json").mkdir()
        with self.assertRaises(PermissionError):
            journal.get("unreadable_state")

    def test_stdout_stderr_64k_cap_and_encoding_fallback(self):
        directory = self.op_dir("streams")
        journal._json_write(directory / "state.json", {"operation_id": "streams", "status": "SUCCEEDED"})
        locale_enc = locale.getencoding()

        exact_64k = b"a" * 65536
        over_64k = b"b" * 65537
        (directory / "stdout.bin").write_bytes(exact_64k)
        (directory / "stderr.bin").write_bytes(over_64k)
        got = self.get_journal("streams")
        self.assertEqual(got["stdout"]["path"], str(directory / "stdout.bin"))
        self.assertEqual(got["stderr"]["path"], str(directory / "stderr.bin"))
        self.assertFalse(got["stdout"]["truncated"])
        self.assertEqual(base64.b64decode(got["stdout"]["base64"]), exact_64k)
        self.assertEqual(got["stdout"]["encoding"], "utf-8")
        self.assertFalse(got["stdout"]["text_may_contain_replacement"])
        self.assertTrue(got["stderr"]["truncated"])
        self.assertEqual(base64.b64decode(got["stderr"]["base64"]), over_64k[:65536])

        utf8_multibyte = "中文-αβγ".encode("utf-8")
        utf8_with_replacement = "ok-\ufffd".encode("utf-8")
        (directory / "stdout.bin").write_bytes(utf8_multibyte)
        (directory / "stderr.bin").write_bytes(utf8_with_replacement)
        got = self.get_journal("streams")
        self.assertEqual(got["stdout"]["encoding"], "utf-8")
        self.assertFalse(got["stdout"]["text_may_contain_replacement"])
        self.assertEqual(got["stdout"]["text"], "中文-αβγ")
        self.assertEqual(got["stderr"]["encoding"], "utf-8")
        self.assertTrue(got["stderr"]["text_may_contain_replacement"])

        split_utf8 = (b"x" * 65535) + "中".encode("utf-8")
        invalid_bytes = b"\x81\xff\x90\xff"
        (directory / "stdout.bin").write_bytes(split_utf8)
        (directory / "stderr.bin").write_bytes(invalid_bytes)
        got = self.get_journal("streams")
        self.assertTrue(got["stdout"]["truncated"])
        self.assertEqual(got["stdout"]["encoding"], locale_enc)
        self.assertEqual(base64.b64decode(got["stdout"]["base64"]), split_utf8[:65536])
        self.assertFalse(got["stderr"]["truncated"])
        self.assertEqual(got["stderr"]["encoding"], locale_enc)
        self.assertTrue(got["stderr"]["text_may_contain_replacement"])
        self.assertEqual(base64.b64decode(got["stderr"]["base64"]), invalid_bytes)

    def test_file_and_model_observations_256k_boundary(self):
        directory = self.op_dir("obs")
        journal._json_write(directory / "state.json", {"operation_id": "obs", "status": "SUCCEEDED"})
        file_path = directory / "observation-report.json"
        model_path = directory / "model-observation.json"

        missing = self.get_journal("obs")
        self.assertEqual(missing["file_observations"], {"status": "unknown", "path": str(file_path)})
        self.assertEqual(missing["model_observations"], {"status": "unknown", "path": str(model_path)})

        file_path.write_bytes(b"{bad json")
        model_path.write_bytes(b"[]bad")
        corrupt = self.get_journal("obs")
        self.assertEqual(corrupt["file_observations"], {"status": "unknown", "path": str(file_path)})
        self.assertEqual(corrupt["model_observations"], {"status": "unknown", "path": str(model_path)})

        def make_json_of_size(size: int) -> bytes:
            prefix = b'{"k":"'
            suffix = b'"}'
            return prefix + (b"a" * (size - len(prefix) - len(suffix))) + suffix

        exact_256k = make_json_of_size(262144)
        over_256k = make_json_of_size(262145)
        self.assertEqual(len(exact_256k), 262144)
        self.assertEqual(len(over_256k), 262145)

        file_path.write_bytes(exact_256k)
        model_path.write_bytes(exact_256k)
        at_limit = self.get_journal("obs")
        self.assertEqual(at_limit["file_observations"]["status"], "available")
        self.assertFalse(at_limit["file_observations"]["truncated"])
        self.assertEqual(at_limit["file_observations"]["path"], str(file_path))
        self.assertEqual(at_limit["file_observations"]["data"], json.loads(exact_256k))
        self.assertEqual(at_limit["model_observations"]["status"], "available")
        self.assertFalse(at_limit["model_observations"]["truncated"])
        self.assertEqual(at_limit["model_observations"]["path"], str(model_path))
        self.assertEqual(at_limit["model_observations"]["data"], json.loads(exact_256k))

        file_path.write_bytes(over_256k)
        model_path.write_bytes(over_256k)
        above_limit = self.get_journal("obs")
        self.assertEqual(above_limit["file_observations"], {
            "status": "available_on_disk", "path": str(file_path), "truncated": True,
        })
        self.assertEqual(above_limit["model_observations"], {
            "status": "available_on_disk", "path": str(model_path), "truncated": True,
        })


if __name__ == "__main__":
    unittest.main()
