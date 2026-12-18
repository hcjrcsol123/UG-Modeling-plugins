import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "src"))

from nx_sketch_mcp.bridge import BridgeFailure, JsonlBridge
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.readiness import NxReadiness
from nx_sketch_mcp.server import McpServer


class FakeBridge:
    def __init__(self, result):
        self.result = result

    def call(self, command, params, **kwargs):
        if isinstance(self.result, Exception):
            raise self.result
        return self.result

    def reset_connection(self):
        pass

    def close(self):
        pass


class FailureDiagnosticsTests(unittest.TestCase):
    def call_tool(self, bridge, name, arguments):
        server = McpServer(BridgeConfig(None, None, None))
        server._bridge = bridge
        server._initialized = True
        return server.handle_message({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                                      "params": {"name": name, "arguments": arguments}})["result"]

    def test_bridge_error_preserves_code_and_unknown_guidance(self):
        failure = BridgeFailure("BRIDGE_TIMEOUT", "The bridge timed out.", outcome_unknown=True)
        result = self.call_tool(FakeBridge(failure), "nx_bridge_ping", {"nonce": "x"})
        self.assertTrue(result["isError"])
        self.assertEqual(result["structuredContent"]["error"]["code"], "BRIDGE_TIMEOUT")
        diagnostic = result["structuredContent"]["diagnostic"]
        self.assertEqual(diagnostic["cause"], "unconfirmed")
        self.assertIn("inspect the session state", diagnostic["next_step"])
        self.assertNotIn("operation_id", diagnostic["next_step"])
        self.assertIn("does not identify a license or network fault", diagnostic["next_step"])

    def test_real_helper_start_failure_exposes_numeric_os_code_only(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            token = root / "token"
            token.write_text("private-token", encoding="utf8")
            bridge = JsonlBridge(BridgeConfig("pipe", token, root / "helper.exe"))
            with patch("nx_sketch_mcp.bridge.subprocess.Popen", side_effect=FileNotFoundError(2, "private-config")):
                with self.assertRaises(BridgeFailure) as raised:
                    bridge._call_locked("bridge.status", {})
            self.assertEqual(raised.exception.code, "BRIDGE_UNAVAILABLE")
            self.assertEqual(raised.exception.native_code, 2)
            result = self.call_tool(FakeBridge(raised.exception), "nx_bridge_ping", {"nonce": "x"})
            self.assertEqual(result["structuredContent"]["diagnostic"]["native_error_code"], 2)
            self.assertNotIn("private-config", json.dumps(result))

    def test_readiness_failure_keeps_bridge_evidence_and_does_not_claim_license(self):
        result = NxReadiness(BridgeConfig(None, None, None), FakeBridge(
            BridgeFailure("BRIDGE_NOT_READY", "not ready"))).ensure_ready()
        self.assertEqual(result["code"], "LAUNCH_UNCONFIGURED")
        self.assertEqual(result["last_bridge_error"]["code"], "BRIDGE_NOT_READY")
        self.assertEqual(result["last_bridge_error"]["diagnostic"]["cause"], "unconfirmed")

    def test_selected_executable_mismatch_stops_before_launch(self):
        launch = LaunchConfig(Path('selected/ugraf.exe'), Path('startup'), bridge_family='UG11', nxopen_version='11.0.0.33')
        config = BridgeConfig("pipe", Path('token'), Path('helper'), launch=launch)
        readiness = NxReadiness(config, FakeBridge(BridgeFailure('BRIDGE_TARGET_MISMATCH', 'other executable')))
        with patch.object(readiness, '_launch') as start:
            result = readiness.ensure_ready()
        self.assertEqual(result['code'], 'BRIDGE_TARGET_MISMATCH')
        self.assertFalse(result['ready'])
        start.assert_not_called()

    def test_started_bridge_must_match_launched_process_and_epoch(self):
        with tempfile.TemporaryDirectory() as directory:
            launch = LaunchConfig(Path('selected/ugraf.exe'), Path('startup'))
            config = BridgeConfig("pipe", Path(directory) / 'token', Path('helper'), launch=launch)
            launch_result = {'state': 'STARTED', 'nx_pid': 101, 'process_start_ticks': '202'}
            for status, expected in [({'pid': 101, 'session_epoch': '101:202'}, 'READY'),
                                     ({'pid': 101, 'session_epoch': '101:201'}, 'NEEDS_MANUAL_ACTION'),
                                     ({'pid': 102, 'session_epoch': '102:202'}, 'NEEDS_MANUAL_ACTION')]:
                with self.subTest(status=status):
                    readiness = NxReadiness(config, FakeBridge(status))
                    with patch.object(readiness, '_launch', return_value=launch_result):
                        result = readiness._prepare_locked(float('inf'), Path(directory) / 'ready.json', None)
                    self.assertEqual(result['state'], expected)

    def test_startup_error_keeps_local_log_private(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "startup.last_error.txt").write_text("123\nprivate-license-value\n", encoding="utf8")
            config = BridgeConfig("pipe", root / "bridge.token", root / "helper.exe")
            result = NxReadiness(config, FakeBridge(None))._startup_error(123, "621355968000000000")
            self.assertEqual(result["code"], "STARTUP_LOAD_FAILED")
            self.assertIn("startup.last_error.txt", result["message"])
            self.assertNotIn("private-license-value", json.dumps(result))

    def test_failed_operation_preserves_actual_error_and_evidence(self):
        operation = {"state": "FAILED", "kind": "save_copy", "error": {"code": "SAVE_RESULT_UNKNOWN", "message": "failed"},
                     "evidence": {"save_nx_error_code": "12345"}}
        result = self.call_tool(FakeBridge(operation), "nx_get_operation", {"operation_id": "op1"})["structuredContent"]
        self.assertEqual(result["error"]["code"], "SAVE_RESULT_UNKNOWN")
        self.assertEqual(result["evidence"]["save_nx_error_code"], "12345")
        self.assertEqual(result["diagnostic"]["cause"], "unconfirmed")
        self.assertIn("require confirmation", result["diagnostic"]["next_step"])

    def test_ordinary_error_messages_are_preserved(self):
        operation = {"state": "FAILED", "error": {"code": "INVALID_PROFILE", "message": "Close the profile before extruding."},
                     "result": {"evidence": {"operation_message": "The sketch is open."}}}
        result = self.call_tool(FakeBridge(operation), "nx_get_operation", {"operation_id": "op1"})["structuredContent"]
        self.assertEqual(result["error"]["message"], "Close the profile before extruding.")
        self.assertEqual(result["result"]["evidence"]["operation_message"], "The sketch is open.")
        failure = BridgeFailure("INVALID_ARGUMENT", "Set the sketch identifier before continuing.")
        bridge_result = self.call_tool(FakeBridge(failure), "nx_bridge_ping", {"nonce": "x"})["structuredContent"]
        self.assertEqual(bridge_result["error"]["message"], failure.message)

    def test_nested_flexnet_code_does_not_infer_unavailable_feature_is_missing(self):
        operation = {"state": "UNKNOWN", "writes_halted": True,
                     "error": {"code": "OPERATION_OUTCOME_UNKNOWN", "message": "Do not retry this operation."},
                     "result": {"evidence": {"operation_message": "License feature is not available. FlexNet Licensing error: -4,132. server=private-host"}}}
        result = self.call_tool(FakeBridge(operation), "nx_get_operation", {"operation_id": "op1"})["structuredContent"]
        self.assertEqual(result["diagnostic"]["cause"], "unconfirmed")
        self.assertEqual(result["diagnostic"]["license_error_code"], "-4")
        self.assertEqual(result["diagnostic"]["license_minor_code"], "132")
        self.assertTrue(result["writes_halted"])
        self.assertEqual(result["error"]["message"], "Do not retry this operation.")
        self.assertIn("do not replay", result["diagnostic"]["next_step"])
        self.assertNotIn("private-host", json.dumps(result))

    def test_existing_nested_error_fields_use_sensitive_text_diagnostics(self):
        for field in ("operation_error", "rollback_error", "analysis_message"):
            with self.subTest(field=field):
                operation = {"state": "UNKNOWN", "error": {"code": "OPERATION_OUTCOME_UNKNOWN", "message": "Inspect before retrying."},
                             "result": {"evidence": {field: "Cannot connect to license server system private-host"}}}
                result = self.call_tool(FakeBridge(operation), "nx_get_operation", {"operation_id": "op1"})["structuredContent"]
                self.assertEqual(result["diagnostic"]["cause"], "license_server_unreachable_reported")
                self.assertIn("do not replay", result["diagnostic"]["next_step"])
                self.assertNotIn("private-host", json.dumps(result))
                operation["result"]["evidence"][field] = "Check the sketch geometry."
                result = self.call_tool(FakeBridge(operation), "nx_get_operation", {"operation_id": "op1"})["structuredContent"]
                self.assertEqual(result["result"]["evidence"][field], "Check the sketch geometry.")

    def test_helper_transport_envelope_halts_write_and_read_has_no_operation_id(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            token = root / "token"
            token.write_text("token", encoding="utf8")
            bridge = JsonlBridge(BridgeConfig("pipe", token, root / "helper"))
            with patch.object(bridge, "_ensure_process", return_value=(object(), object())), \
                 patch.object(bridge, "_write_request"), \
                 patch.object(bridge, "_read_response", return_value={"error": {"code": "TRANSPORT_ERROR", "message": "pipe error"}}):
                with self.assertRaises(BridgeFailure) as raised:
                    bridge._call_locked("operation.execute_plan", {})
            self.assertTrue(raised.exception.outcome_unknown)
            server = McpServer(BridgeConfig(None, None, None))
            server._bridge = FakeBridge(raised.exception)
            server._initialized = True
            def call(name, arguments):
                return server.handle_message({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                    "params": {"name": name, "arguments": arguments}})["result"]
            write = call("nx_execute_plan", {"operation_id": "op1", "ownership_id": "owner", "binding_epoch": 1, "plan_id": "plan"})
            self.assertEqual(write["structuredContent"]["error"]["code"], "TRANSPORT_ERROR")
            self.assertEqual(write["structuredContent"]["diagnostic"]["layer"], "bridge_ipc")
            self.assertIn("do not replay", write["structuredContent"]["diagnostic"]["next_step"])
            self.assertIn("op1", server._unknown_operation_ids)
            retry = call("nx_execute_plan", {"operation_id": "op2", "ownership_id": "owner", "binding_epoch": 1, "plan_id": "plan"})
            self.assertEqual(retry["structuredContent"]["error"]["code"], "CLIENT_OUTCOME_UNKNOWN")
            read = call("nx_bridge_ping", {"nonce": "x"})["structuredContent"]
            self.assertNotIn("operation_id", read["diagnostic"]["next_step"])

    def test_reported_license_feature_error_preserves_nx_code_without_private_values(self):
        operation = {"state": "FAILED", "kind": "save_copy", "error": {"code": "SAVE_FAILED", "message": "failed at C:\\private\\model.prt"},
                     "evidence": {"save_nx_error_code": "12345", "save_exception_type": "NXException",
                                  "save_exception_message": "No such feature exists. FlexNet Licensing error: -5,147. server=private-host:27000"}}
        result = self.call_tool(FakeBridge(operation), "nx_get_operation", {"operation_id": "op1"})["structuredContent"]
        self.assertEqual(result["diagnostic"]["cause"], "license_feature_missing_reported")
        self.assertEqual(result["error"]["code"], "SAVE_FAILED")
        self.assertEqual(result["evidence"]["save_nx_error_code"], "12345")
        self.assertEqual(result["diagnostic"]["license_error_code"], "-5")
        self.assertEqual(result["diagnostic"]["license_minor_code"], "147")
        self.assertNotIn("private-host", json.dumps(result))
        self.assertNotIn("private\\\\model.prt", json.dumps(result))

    def test_reported_license_server_error_and_unknown_never_replays(self):
        operation = {"state": "UNKNOWN", "error": {"code": "OPERATION_OUTCOME_UNKNOWN", "message": "Cannot connect to license server system private-host"}}
        result = self.call_tool(FakeBridge(operation), "nx_get_operation", {"operation_id": "op1"})["structuredContent"]
        self.assertEqual(result["diagnostic"]["cause"], "license_server_unreachable_reported")
        self.assertIn("do not replay", result["diagnostic"]["next_step"])
        self.assertNotIn("private-host", json.dumps(result))

    def test_startup_interface_error_classified_from_log_without_paths(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "startup.last_error.txt").write_text("123\nSystem.MissingMethodException: C:\\private\\M2Entry.dll\n", encoding="utf8")
            config = BridgeConfig("pipe", root / "bridge.token", root / "helper.exe")
            result = NxReadiness(config, FakeBridge(None))._startup_error(123, "621355968000000000")
            self.assertEqual(result["diagnostic"]["cause"], "interface_load_failure_reported")
            self.assertNotIn("private", json.dumps(result["diagnostic"]))

    def test_bridge_operation_failure_does_not_claim_bridge_retry(self):
        failure = BridgeFailure("PART_REJECTED", "The selected part is unavailable.")
        result = self.call_tool(FakeBridge(failure), "nx_bridge_ping", {"nonce": "x"})["structuredContent"]
        self.assertEqual(result["diagnostic"]["layer"], "bridge_or_operation")
        self.assertNotIn("retry", result["diagnostic"]["next_step"])

    def test_unknown_operation_never_recommends_replay(self):
        operation = {"state": "UNKNOWN", "kind": "save_copy", "error": {"code": "SAVE_RESULT_UNKNOWN", "message": "unknown"}}
        result = self.call_tool(FakeBridge(operation), "nx_get_operation", {"operation_id": "op1"})["structuredContent"]
        self.assertIn("do not replay", result["diagnostic"]["next_step"])

    @unittest.skipUnless(os.name == "nt", "Windows launcher")
    def test_launcher_captures_failed_firewall_report_before_throw(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            checker = root / "checker.ps1"
            checker.write_text('param($NxExe)\n'
                               "'{\"status\":\"unconfirmed\",\"reason\":\"Policy unavailable\","
                               '\"next_step\":\"Ask administrator\",\"error_id\":\"AccessDenied\",'
                               "\"program\":\"private-path\"}'\nthrow 'failed'\n", encoding="utf8")
            harness = root / "harness.ps1"
            harness.write_text('param($Launcher,$Checker)\n'
                '$tokens=$null; $errors=$null\n'
                '$ast=[System.Management.Automation.Language.Parser]::ParseFile($Launcher,[ref]$tokens,[ref]$errors)\n'
                '$function=$ast.Find({param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] '
                '-and $node.Name -eq "Invoke-NxNetworkCheck"},$true)\n'
                'Invoke-Expression $function.Extent.Text\n'
                'Invoke-NxNetworkCheck $Checker "unused" | ConvertTo-Json -Compress\n', encoding="utf8")
            run = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                                  "-File", str(harness), str(ROOT / "tools/runtime/start-nx-global.ps1"), str(checker)],
                                 capture_output=True, text=True, encoding="utf8")
            self.assertEqual(run.returncode, 0, run.stderr)
            report = json.loads(run.stdout)
            self.assertEqual(report["status"], "unconfirmed")
            self.assertEqual(report["error_id"], "AccessDenied")
            self.assertIn("administrator", report["next_step"])
            self.assertNotIn("private-path", run.stdout)

    @unittest.skipUnless(os.name == "nt", "Windows launcher")
    def test_launcher_failure_does_not_echo_private_configuration(self):
        with tempfile.TemporaryDirectory() as directory:
            config = Path(directory) / "config.json"
            config.write_text('{"private-marker":"secret-license-value"}', encoding="utf8")
            script = ROOT / "tools/runtime/start-nx-global.ps1"
            run = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", str(script),
                                  "-Config", str(config), "-AsJson"], capture_output=True, text=True, encoding="utf8")
            result = json.loads(run.stdout)
            self.assertNotEqual(run.returncode, 0)
            self.assertEqual(result["code"], "LAUNCH_CONFIGURATION_INVALID")
            self.assertIn("valid pipe_name", result["message"])
            self.assertNotIn("secret-license-value", run.stdout)
            self.assertNotIn(str(config), run.stdout)

    @unittest.skipUnless(os.name == "nt", "Windows launcher")
    def test_missing_nx_executable_reports_safe_file_name(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            config = root / "config.json"
            config.write_text(json.dumps({"pipe_name": "test", "token_file": str(root / "bridge.token"),
                                          "helper_path": str(root / "M2JsonlHelper.exe")}), encoding="utf8")
            run = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                                  "-File", str(ROOT / "tools/runtime/start-nx-global.ps1"), "-Config", str(config),
                                  "-NxExe", str(root / "ugraf.exe"), "-StartupDirectory", str(root / "startup"), "-AsJson"],
                                 capture_output=True, text=True, encoding="utf8")
            result = json.loads(run.stdout)
            self.assertIn("ugraf.exe", result["message"])
            self.assertNotIn(str(root), result["message"])


if __name__ == "__main__":
    unittest.main()
