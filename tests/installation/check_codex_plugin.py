"""Exercise an installed local NX plugin through a fresh Codex app-server chat."""
import argparse
import json
import os
from pathlib import Path
import queue
import shutil
import subprocess
import threading
import time
import tomllib
import uuid


class AppServer:
    def __init__(self, command, cwd, env, stderr):
        self.process = subprocess.Popen(
            command, cwd=cwd, env=env, stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=stderr, text=True, encoding="utf-8",
        )
        self.replies = queue.Queue()
        self.request_id = 0
        self.reader = threading.Thread(target=self._read, daemon=True)
        self.reader.start()

    def _read(self):
        for line in self.process.stdout:
            self.replies.put(json.loads(line))
        self.replies.put(None)

    def request(self, method, params):
        self.request_id += 1
        request_id = self.request_id
        self.send({"id": request_id, "method": method, "params": params})
        while True:
            try:
                reply = self.replies.get(timeout=55)
            except queue.Empty as exc:
                raise RuntimeError(f"Codex timed out on {method}") from exc
            if reply is None:
                raise RuntimeError(f"Codex app-server exited on {method}")
            if reply.get("id") == request_id and ("result" in reply or "error" in reply):
                if "error" in reply:
                    raise RuntimeError(f"{method}: {reply['error']}")
                return reply["result"]

    def send(self, message):
        self.process.stdin.write(json.dumps(message) + "\n")
        self.process.stdin.flush()

    def close(self):
        self.process.stdin.close()
        try:
            self.process.wait(timeout=12)
        except subprocess.TimeoutExpired:
            self.process.terminate()
            self.process.wait(timeout=12)
        self.reader.join(timeout=2)


def close_dedicated_nx(status, expected_exe, cwd, env):
    """Close the observed Human-owned NX window before ending the app-server."""
    command = [shutil.which("pwsh.exe"), "-NoProfile", "-NonInteractive", "-Command", r"""
$ErrorActionPreference = 'Stop'
$nxProcess = Get-Process -Id ([int]$env:NX_A4_OBSERVED_PID)
$epoch = '{0}:{1}' -f $nxProcess.Id,$nxProcess.StartTime.ToUniversalTime().Ticks
if ($nxProcess.Path -ine $env:NX_A4_EXPECTED_EXE -or $epoch -cne $env:NX_A4_OBSERVED_EPOCH) {
    throw 'NX process identity differs from the live bridge.'
}
$record = [ordered]@{
    pid=$nxProcess.Id
    exe=$nxProcess.Path
    file_version=$nxProcess.MainModule.FileVersionInfo.FileVersion
    command_line=(Get-CimInstance Win32_Process -Filter ('ProcessId = ' + $nxProcess.Id)).CommandLine
    window_title=$nxProcess.MainWindowTitle
    epoch_matches=$true
    close_method='Process.CloseMainWindow'
    normal_exit=$false
}
if (-not $nxProcess.CloseMainWindow()) { throw 'Normal close request was not accepted.' }
if (-not $nxProcess.WaitForExit(2000)) {
    Add-Type -AssemblyName UIAutomationClient
    Add-Type -AssemblyName UIAutomationTypes
    $scope = [Windows.Automation.TreeScope]
    $automation = [Windows.Automation.AutomationElement]
    $owned = [Windows.Automation.PropertyCondition]::new($automation::ProcessIdProperty,$nxProcess.Id)
    $windows = @($automation::RootElement.FindAll($scope::Children,$owned))
    $record['windows_after_close_request'] = @($windows | ForEach-Object { $_.Current.Name })
    $exitWindows = @($windows | Where-Object {
        $_.Current.Name -in @('Exit', '退出')
    })
    if ($exitWindows.Count -eq 1) {
        $controls = $exitWindows[0].FindAll($scope::Descendants,[Windows.Automation.Condition]::TrueCondition)
        $record['exit_dialog'] = @($controls | ForEach-Object { $_.Current.Name } | Where-Object { $_ })
        $confirm = @($controls | Where-Object {
            $_.Current.ControlType -eq [Windows.Automation.ControlType]::Button -and
            $_.Current.AutomationId -eq '1' -and $_.Current.IsEnabled
        })
        if ($confirm.Count -eq 1 -and -not ($record.exit_dialog -match '\.prt')) {
            $record['exit_confirmation'] = $confirm[0].Current.Name
            $confirm[0].GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        }
    }
}
$record.normal_exit = $nxProcess.WaitForExit(20000)
$record | ConvertTo-Json -Compress
"""]
    identity_env = {
        **env, "NX_A4_OBSERVED_PID": str(status["pid"]),
        "NX_A4_EXPECTED_EXE": str(expected_exe.resolve(strict=True)),
        "NX_A4_OBSERVED_EPOCH": status["session_epoch"],
    }
    result = subprocess.run(command, cwd=cwd, env=identity_env, capture_output=True, text=True,
                            encoding="utf-8", errors="replace", timeout=30)
    if result.returncode:
        raise RuntimeError(f"NX normal exit check: {result.stderr}")
    return json.loads(result.stdout)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--codex", required=True)
    parser.add_argument("--codex-home", type=Path, required=True)
    parser.add_argument("--cwd", type=Path, required=True)
    parser.add_argument("--install-root", type=Path, required=True)
    parser.add_argument("--expected-exe", type=Path, required=True)
    parser.add_argument("--marketplace", default="nx-sketch-local")
    parser.add_argument("--adapter", choices=("ug11_direct", "native_model"), required=True)
    parser.add_argument("--evidence", type=Path, required=True)
    args = parser.parse_args()
    plugin_id = f"nx-sketch-mcp@{args.marketplace}"
    cwd = args.cwd.resolve(strict=True)
    codex_home = args.codex_home.resolve(strict=True)
    env = {**os.environ, "CODEX_HOME": str(codex_home)}
    config = tomllib.loads((codex_home / "config.toml").read_text(encoding="utf-8"))
    assert config["plugins"][plugin_id]["enabled"]
    assert "nx-sketch-mcp" not in config.get("mcp_servers", {})
    version = subprocess.check_output([args.codex, "--version"], cwd=cwd, env=env, text=True).strip()
    command = [args.codex, "app-server", "--listen", "stdio://"]
    report = {
        "codex": version, "codex_home": str(codex_home), "cwd": str(cwd),
        "app_server_command": command, "plugin_id": plugin_id,
        "expected_adapter": args.adapter,
        "standalone_mcp_registration": False, "calls": [],
    }

    def save_report():
        args.evidence.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    with args.evidence.with_suffix(".stderr.log").open("w", encoding="utf-8") as stderr:
        app = AppServer(command, cwd, env, stderr)
        try:
            app.request("initialize", {
                "clientInfo": {"name": "nx-sketch-mcp-a4-acceptance", "version": "1"},
                "capabilities": {"experimentalApi": True},
            })
            app.send({"method": "initialized"})
            thread = app.request("thread/start", {"cwd": str(cwd), "ephemeral": True})["thread"]
            thread_id = thread["id"]
            report["codex_thread"] = {"id": thread_id, "ephemeral": True}

            skills = app.request("skills/list", {"cwds": [str(cwd)], "forceReload": True})["data"]
            plugin_skills = [skill for entry in skills for skill in entry["skills"]
                             if skill["pluginId"] == plugin_id]
            skill, = [item for item in plugin_skills
                      if item["name"] == "nx-sketch-mcp:nx-modeling" and item["enabled"]]
            report["skill"] = skill
            cached_plugin = Path(skill["path"]).resolve(strict=True).parents[2]
            assert cached_plugin.is_relative_to(codex_home / "plugins" / "cache")
            manifest = json.loads((cached_plugin / "plugin.json").read_text(encoding="utf-8-sig"))
            report["plugin_version"] = manifest["version"]
            mcp = json.loads((cached_plugin / "mcp.json").read_text(encoding="utf-8-sig"))
            registration = mcp["mcpServers"]["nx-sketch-mcp"]
            entry = Path(registration["args"][-1])
            assert entry.samefile(args.install_root / "app/tools/start-mcp.ps1")
            report["registration"] = registration
            assert len(mcp["mcpServers"]) == 1

            listing = app.request("mcpServerStatus/list", {
                "threadId": thread_id, "detail": "toolsAndAuthOnly", "limit": 50,
            })
            assert len(listing["data"]) == 1, [item["name"] for item in listing["data"]]
            server, = [item for item in listing["data"] if item["pluginId"] == plugin_id]
            names = sorted(server["tools"])
            assert len(names) == 47, names
            assert {"nx_ensure_ready", "nx_bridge_ping", "nx_bridge_status", "nx_get_capabilities"}.issubset(names)
            report["server"] = {"name": server["name"], "pluginId": server["pluginId"],
                                "serverInfo": server["serverInfo"], "tools": names}

            def call(name, arguments):
                result = app.request("mcpServer/tool/call", {
                    "threadId": thread_id, "server": server["name"],
                    "tool": name, "arguments": arguments,
                })
                payload = result["structuredContent"]
                report["calls"].append({"method": "mcpServer/tool/call", "tool": name,
                                        "isError": bool(result.get("isError")), "result": payload})
                save_report()
                assert not result.get("isError")
                return payload

            ready = call("nx_ensure_ready", {})
            for _ in range(2):
                if ready["state"] != "STARTING":
                    break
                time.sleep(2)
                ready = call("nx_ensure_ready", {})
            assert ready["state"] == "READY", ready
            assert ready["ownership_changed"] is False and ready["reused"] is False
            nonce = "a4-" + uuid.uuid4().hex
            ping = call("nx_bridge_ping", {"nonce": nonce})
            assert ping["ok"] and ping["nonce"] == nonce and ping["on_main_thread"]
            capabilities = call("nx_get_capabilities", {})
            status = call("nx_bridge_status", {})
            assert status["pid"] == ready["bridge_status"]["pid"]
            assert status["model_adapter_scope"] == args.adapter
            assert status["active_operations"] == 0 and int(status["in_flight"]) == 0
            assert status["ownership_state"] == capabilities["ownership_state"] == "HUMAN_OWNED"
            assert status["ownership_id"] is None and status["binding_identity"] is None
            assert status["writes_halted"] is False and capabilities["model_write_enabled"] is False
            report["nx_exit"] = close_dedicated_nx(status, args.expected_exe, cwd, env)
            assert report["nx_exit"]["normal_exit"]
            report["outcome"] = "PASS"
        finally:
            save_report()
            app.close()


if __name__ == "__main__":
    main()
