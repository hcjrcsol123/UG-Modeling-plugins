"""Offline UG11 standalone Python journal routing, observation and supervision."""

import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
from types import ModuleType, SimpleNamespace
import unittest
from unittest.mock import Mock, call, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src"))

from nx_sketch_mcp import journal
from nx_sketch_mcp.bridge import BridgeFailure
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, TOOLS, _UG11_DIRECT_TOOLS


class JournalServerTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.args = dict(operation_id="t46", language="python", args=[], script_content="pass",
                         observation_root=str(self.root), timeout_seconds=5)
        self.server = McpServer(BridgeConfig(
            "ug11-t46", self.root / "bridge.token", self.root / "helper.exe",
            launch=LaunchConfig(self.root / "ugraf.exe", self.root / "startup",
                                bridge_family="UG11", nxopen_version="11.0.0.33"),
        ))
        self.addCleanup(self.server.close)
        self.server.handle_message({
            "jsonrpc": "2.0", "id": 1, "method": "initialize",
            "params": {"protocolVersion": "2025-11-25", "capabilities": {},
                       "clientInfo": {"name": "t46", "version": "1"}},
        })
        self.server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def tool(self, name, args):
        return self.server.handle_message({
            "jsonrpc": "2.0", "id": 2, "method": "tools/call",
            "params": {"name": name, "arguments": args},
        })

    def test_catalog_and_schema(self):
        self.assertEqual(len(_UG11_DIRECT_TOOLS), 47)
        self.assertEqual(_UG11_DIRECT_TOOLS, {tool["name"] for tool in TOOLS})
        schema = next(t["inputSchema"] for t in TOOLS if t["name"] == "nx_run_journal")
        self.assertEqual(schema["properties"]["language"], {"const": "python"})
        self.assertEqual(schema["oneOf"], [{"required": ["script_path"]}, {"required": ["script_content"]}])
        self.assertEqual(set(schema["required"]), self.args.keys() - {"script_content"})
        self.assertFalse(schema["additionalProperties"])

    def test_capabilities_offline_and_connected(self):
        connected = {"model_adapter_scope": "ug11_direct", "model_takeover_available": True}
        with patch.object(self.server._bridge, "call", side_effect=[BridgeFailure("BRIDGE_OFFLINE", "offline"), connected]):
            offline = self.tool("nx_get_capabilities", {})["result"]["structuredContent"]
            online = self.tool("nx_get_capabilities", {})["result"]["structuredContent"]
        self.assertEqual(offline["unavailable_reason"]["code"], "BRIDGE_OFFLINE")
        self.assertEqual(online["model_adapter_scope"], "ug11_direct")
        support = offline["standalone_journal"]
        self.assertEqual(online["standalone_journal"], support)
        self.assertEqual(support["implemented_languages"], ["python"])
        self.assertEqual(support["tools"], ["nx_run_journal", "nx_get_journal"])
        self.assertEqual(support["unknown"], "never replayed or automatically cleared")

    @patch.object(journal, "_windows")
    def test_invalid_requests_and_missing_runner(self, _windows):
        base = self.args.copy()
        del base["script_content"]
        cases = [
            (dict(self.args, language="csharp"), "csharp"),
            (base, "exactly one"),
            (dict(self.args, script_path=__file__), "exactly one"),
            (dict(self.args, operation_id="con"), "operation_id"),
            (dict(self.args, operation_id="../bad"), "operation_id"),
            (dict(self.args, observation_root="relative"), "observation_root"),
            (dict(base, script_path="relative.py"), "script_path"),
            (self.args, "run_journal.exe"),
        ]
        cases.extend((dict(self.args, timeout_seconds=value), "timeout_seconds")
                     for value in (0, 86401, True, "5", float("inf")))
        for args, reason in cases:
            with self.subTest(args=args):
                error = self.tool("nx_run_journal", args)["error"]
                self.assertEqual(error["code"], -32602)
                self.assertIn(reason, error["message"])
        with patch.object(self.server, "_config", SimpleNamespace(
                launch=SimpleNamespace(bridge_family="UG11", nx_executable=None))):
            error = self.tool("nx_run_journal", self.args)["error"]
            self.assertEqual(error["code"], -32602)
            self.assertIn("launch.nx_executable", error["message"])

    def test_submission_and_reference_read_gate(self):
        record = {"operation_id": "t46", "status": "STARTING"}
        with patch.object(journal, "submit", return_value=record) as submit:
            self.assertEqual(self.tool("nx_run_journal", self.args)["result"]["structuredContent"], record)
            self.server._unknown_reference_read = True
            blocked = self.tool("nx_run_journal", self.args)["result"]
            self.assertEqual(blocked["structuredContent"]["error"]["code"], "REFERENCE_READ_CONSISTENCY_UNKNOWN")
            submit.assert_called_once_with(self.args, nx_executable=self.root / "ugraf.exe")
        with patch.object(journal, "get", return_value=record) as get:
            reply = self.tool("nx_get_journal", {"operation_id": "t46"})["result"]
            get.assert_called_once_with("t46")
            self.assertEqual(reply["structuredContent"], record)


class JournalWrapperTests(unittest.TestCase):
    def setUp(self):
        self.part = SimpleNamespace(Tag=42, FullPath="test.prt", PartUnits=1, Curves=[], Bodies=[], Features=[])
        nx = ModuleType("NXOpen")
        nx.BasePart = SimpleNamespace(Units=SimpleNamespace(Millimeters=1, Inches=2))
        nx.Session = Mock()
        nx.Session.GetSession.return_value.Parts = [self.part]
        nx.Line = type("Line", (SimpleNamespace,), {})
        nx.Arc = type("Arc", (SimpleNamespace,), {})
        self.nx = nx
        modules = patch.dict(sys.modules, {"NXOpen": nx, "NXOpen.UF": None})
        modules.start()
        self.addCleanup(modules.stop)
        path = Path(journal.__file__).with_name("journal_wrapper.py")
        spec = importlib.util.spec_from_file_location("journal_wrapper", path)
        self.wrapper = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(self.wrapper)

    def install_uf(self):
        self.nx.UF = sys.modules["NXOpen.UF"] = ModuleType("NXOpen.UF")
        self.nx.UF.UFSession = Mock()
        return self.nx.UF.UFSession.GetUFSession.return_value.Part.IsModified

    def test_native_dirty_flag_without_uf(self):
        for dirty in (True, False):
            self.part.IsModified = dirty
            self.assertIs(self.wrapper._snapshot()["parts"][0]["dirty"], dirty)

    def test_ug11_dirty_flag_by_tag(self):
        modified = self.install_uf()
        for dirty in (True, False):
            modified.return_value = dirty
            self.assertIs(self.wrapper._snapshot()["parts"][0]["dirty"], dirty)
        self.assertEqual(modified.call_args_list, [call(42), call(42)])

    def test_uf_failure_makes_snapshot_incomplete(self):
        self.install_uf().side_effect = RuntimeError("UF failed")
        snapshot = self.wrapper._snapshot()
        self.assertFalse(snapshot["complete"])
        self.assertIn("UF failed", snapshot["errors"][0])
        self.assertEqual(snapshot["parts"], [])

    def test_inventory_changes(self):
        self.install_uf().return_value = False
        origin = SimpleNamespace(X=0, Y=0, Z=0)
        line = self.nx.Line(Tag=1, JournalIdentifier="L", Name="", StartPoint=origin, EndPoint=SimpleNamespace(X=1, Y=2, Z=3))
        arc = self.nx.Arc(Tag=2, JournalIdentifier="A", Name="", CenterPoint=origin, Radius=5, StartAngle=0, EndAngle=1)
        body = type("Body", (SimpleNamespace,), {})(Tag=3, JournalIdentifier="B", Name="old")
        feature = type("Feature", (SimpleNamespace,), {})(Tag=4, JournalIdentifier="F", Name="new")
        self.part.Curves = [line, arc]
        self.part.Bodies = [body]
        before = self.wrapper._snapshot()
        line.EndPoint.X = 4
        arc.Radius = 6
        self.part.Bodies.clear()
        self.part.Features.append(feature)
        after = self.wrapper._snapshot()
        self.assertTrue(before["complete"] and after["complete"])
        changes = self.wrapper._diff(before, after)
        self.assertEqual([r["object"]["type"] for r in changes["added"]], ["Feature"])
        self.assertEqual([r["object"]["type"] for r in changes["removed"]], ["Body"])
        changed = {r["before"]["type"]: r for r in changes["modified"]}
        self.assertEqual(changed["Line"]["before"]["end"], [1, 2, 3])
        self.assertEqual(changed["Line"]["after"]["end"], [4, 2, 3])
        self.assertEqual(changed["Arc"]["before"]["radius"], 5)
        self.assertEqual(changed["Arc"]["after"]["radius"], 6)

    def test_main_forwards_journal_args(self):
        self.part.IsModified = False
        with tempfile.TemporaryDirectory() as temp:
            source = Path(temp) / "journal.py"
            source.write_text("import NXOpen, sys\nNXOpen.script_argv = sys.argv[:]", encoding="utf-8")
            for name, prefix, args in (
                ("ug11", [], []),
                ("ug11_args", [], ["--flag", "val"]),
                ("nx2506", [self.wrapper.__file__], ["x"]),
                ("nx2506_empty", [self.wrapper.__file__], []),
                ("nx2506_upper", [self.wrapper.__file__.upper()], []),
                ("nx2506_relative", [os.path.relpath(self.wrapper.__file__)], []),
                ("synthetic", [str(Path(temp) / "missing-wrapper")], []),
            ):
                with self.subTest(layout=name):
                    observation = Path(temp) / (name + ".json")
                    argv = prefix + [str(source), str(observation)] + args
                    with patch.object(sys, "argv", argv), patch.object(sys, "path", sys.path.copy()):
                        self.wrapper.main()
                    self.assertEqual(self.nx.script_argv, [str(source)] + args)
                    self.assertEqual(journal._completed_model_observation(observation), "RETURNED")

    def test_missing_ug11_journal_preserves_file_argument(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            victim = root / "victim.prt"
            original = b"\x00PRT\xff\r\n"
            victim.write_bytes(original)
            argv = [str(root / "missing_journal.py"), str(root / "model-observation.json"), str(victim)]
            with patch.object(sys, "argv", argv), patch.object(sys, "path", sys.path.copy()):
                with self.assertRaisesRegex(ValueError, "^wrapper requires frozen journal and observation path$"):
                    self.wrapper.main()
            self.assertEqual(victim.read_bytes(), original)

    def test_parse_argv_falls_back_when_samefile_fails(self):
        tail = [__file__, "observation.json", "--flag"]
        for prefix in ([os.path.relpath(self.wrapper.__file__)], []):
            with self.subTest(prefix=prefix), patch.object(os.path, "samefile", side_effect=OSError):
                self.assertEqual(self.wrapper._parse_argv(prefix + tail), (__file__, tail[1], ["--flag"]))

    def test_parse_argv_rejects_missing_observation(self):
        source = __file__
        for argv in ([self.wrapper.__file__, source], [source]):
            with self.subTest(argv=argv):
                with self.assertRaisesRegex(ValueError, "wrapper requires frozen journal and observation path"):
                    self.wrapper._parse_argv(argv)

    def test_main_records_return_and_reraises_script_error(self):
        self.install_uf().return_value = False
        with tempfile.TemporaryDirectory() as temp:
            source = Path(temp) / "journal.py"
            report = Path(temp) / "report.json"
            for outcome, script in (("RETURNED", "pass"), ("RAISED", "raise RuntimeError('boom')")):
                source.write_text(script, encoding="utf-8")
                argv = [str(Path(temp) / "missing-wrapper"), str(source), str(report)]
                with patch.object(sys, "argv", argv), patch.object(sys, "path", sys.path.copy()):
                    if outcome == "RAISED":
                        with self.assertRaisesRegex(RuntimeError, "boom"):
                            self.wrapper.main()
                    else:
                        self.wrapper.main()
                self.assertEqual(journal._completed_model_observation(report), outcome)


class JournalSupervisorTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        self.marker = root / "active.json"
        self.output = root / "output"
        self.output.mkdir()
        directory = root / "operations" / "t46"
        directory.mkdir(parents=True)
        journal._json_write(directory / "state.json", {"operation_id": "t46", "status": "STARTING"})
        journal._json_write(directory / "request.json", {
            "language": "python", "runner": sys.executable, "args": [], "timeout_seconds": 5,
            "observation_root": str(self.output), "frozen_script_path": str(directory / "journal.py"),
        })
        self.processes = Mock(return_value=[])
        self.spawn = Mock()
        self.spawn.return_value.pid = 123
        for target in (patch.object(journal, "_root", return_value=root),
                       patch.object(journal, "_processes", self.processes),
                       patch.object(journal, "_gate", return_value=(Mock(), 1)),
                       patch.object(subprocess, "Popen", self.spawn),
                       patch.object(subprocess, "CREATE_NO_WINDOW", 0, create=True)):
            target.start()
            self.addCleanup(target.stop)

    def supervise(self):
        journal._supervise("t46")
        return journal.get("t46")

    def finish(self, outcome, code):
        def wait(timeout):
            command = self.spawn.call_args.args[0]
            snapshot = {"complete": True, "parts": [], "errors": []}
            journal._json_write(Path(command[4]), {
                "before": snapshot, "after": snapshot, "script_outcome": outcome,
                "changes": {"added": [], "modified": [], "removed": []},
            })
            (self.output / "result.txt").touch()
            return code

        self.spawn.return_value.wait.side_effect = wait
        record = self.supervise()
        self.assertEqual(record["exit_code"], code)
        self.assertEqual(record["model_observations"]["data"]["script_outcome"], outcome)
        return record

    def test_success_records_observations_and_clears_marker(self):
        record = self.finish("RETURNED", 0)
        self.assertEqual(record["status"], "SUCCEEDED")
        self.assertEqual(record["file_observations"]["data"]["created"], [str(self.output / "result.txt")])
        self.assertFalse(self.marker.exists())

    def test_nonzero_exit_with_exception_clears_marker(self):
        self.assertEqual(self.finish("RAISED", 1)["status"], "FAILED")
        self.assertFalse(self.marker.exists())

    def test_busy_nx_rejects_and_clears_own_marker(self):
        self.processes.return_value = [{"name": "ugraf.exe", "pid": 99}]
        record = self.supervise()
        self.assertEqual(record["status"], "REJECTED")
        self.assertEqual(record["processes"], self.processes.return_value)
        self.spawn.assert_not_called()
        self.assertFalse(self.marker.exists())

    def test_existing_marker_is_preserved(self):
        original = '{"operation_id":"other"}'
        self.marker.write_text(original, encoding="utf-8")
        self.assertEqual(self.supervise()["status"], "REJECTED")
        self.spawn.assert_not_called()
        self.assertEqual(self.marker.read_text(encoding="utf-8"), original)

    def test_zero_exit_with_exception_latches_unknown(self):
        self.assertEqual(self.finish("RAISED", 0)["status"], "UNKNOWN")
        self.assertEqual(json.loads(self.marker.read_text(encoding="utf-8"))["operation_id"], "t46")

    def test_timeout_latches_unknown_even_after_runner_exits(self):
        wait = self.spawn.return_value.wait
        wait.side_effect = [subprocess.TimeoutExpired(sys.executable, 5), 0]
        record = self.supervise()
        self.assertEqual(record["status"], "UNKNOWN")
        self.assertIn("timed_out_at", record)
        self.assertEqual(wait.call_args_list, [call(timeout=5), call()])
        self.assertEqual(json.loads(self.marker.read_text(encoding="utf-8"))["operation_id"], "t46")


if __name__ == "__main__":
    unittest.main()
