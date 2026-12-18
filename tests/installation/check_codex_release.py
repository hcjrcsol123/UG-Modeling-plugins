"""Check the published STDIO command using a private Codex CLI configuration."""
import json
import os
from pathlib import Path
import queue
import shutil
import subprocess
import sys
import threading

from test_release_lifecycle import ReleaseLifecycleTests, run


def check(archive):
    os.environ["NX_A2_RELEASE_ZIP"] = str(Path(archive).resolve(strict=True))
    ReleaseLifecycleTests.setUpClass()
    test = ReleaseLifecycleTests()
    try:
        test.setUp()
        # Use the real user's confirmed icon only as an explicit read-only launch profile.
        # Default to the disposable fixture for machines without that icon.
        root = os.environ.get("NX_A2_TEST_NX_ROOT")
        icon = os.environ.get("NX_A2_TEST_SHORTCUT")
        selection = ("-LaunchShortcut", icon) if icon else ("-DirectLaunch",)
        test.assert_success(test.invoke(nx=root, selection=selection))
        entry = str(test.install / "app/tools/start-mcp.ps1")
        command = [shutil.which("pwsh.exe"), "-NoProfile", "-NonInteractive", "-File", entry]
        def codex(*args):
            result = run(["codex.exe", *args], test.base, test.env)
            test.assert_success(result)
            return result.stdout
        codex("mcp", "add", "nx-sketch-mcp", "--", *command)
        test.assert_success(test.invoke(nx=root, selection=selection))
        services = json.loads(codex("mcp", "list", "--json"))
        test.assertEqual([s["name"] for s in services].count("nx-sketch-mcp"), 1)
        transport = json.loads(codex("mcp", "get", "nx-sketch-mcp", "--json"))["transport"]
        test.assertEqual([transport["command"], *transport["args"]], command)
        # Keep stdin open between requests as a live client does.
        with subprocess.Popen(command, cwd=test.base, env=test.env, stdin=subprocess.PIPE,
                              stdout=subprocess.PIPE, text=True, encoding="utf-8") as host:
            replies = queue.Queue()
            def read_stdout():
                for line in host.stdout:
                    replies.put(line)
            reader = threading.Thread(target=read_stdout, daemon=True)
            reader.start()
            def send(obj):
                host.stdin.write(json.dumps({"jsonrpc": "2.0", **obj}) + "\n")
                host.stdin.flush()
            try:
                send({"id": 1, "method": "initialize", "params": {"protocolVersion": "2025-11-25",
                      "capabilities": {}, "clientInfo": {"name": "a2-registration-check", "version": "1"}}})
                initialized = json.loads(replies.get(timeout=30))["result"]
                send({"method": "notifications/initialized"})
                send({"id": 2, "method": "tools/list", "params": {}})
                names = [tool["name"] for tool in json.loads(replies.get(timeout=30))["result"]["tools"]]
                test.assertIn("nx_ensure_ready", names)
                test.assertEqual(len(names), 47)
            finally:
                host.stdin.close()
                reader.join(timeout=10)
        print(json.dumps({"client": codex("--version").strip(), "registrations_after_reinstall": 1,
                          "protocol": initialized["protocolVersion"], "version": initialized["serverInfo"]["version"],
                          "tools": len(names), "native_execution": "NOT_RUN"}))
    finally:
        test.doCleanups()
        ReleaseLifecycleTests.doClassCleanups()


if __name__ == "__main__":
    check(sys.argv[1])
