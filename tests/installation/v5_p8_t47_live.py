"""V5 P8 T47 UG11 11.0.0.33 live nx_get_journal acceptance."""
from __future__ import annotations

import argparse
import base64
import json
import locale
import math
import os
from pathlib import Path
import re
import shutil
import sys
import time
import traceback
import unittest.mock
import uuid

_THIS_DIR = Path(__file__).resolve().parent
if str(_THIS_DIR) not in sys.path:
    sys.path.insert(0, str(_THIS_DIR))

from v5_p4_t36_live import redact_safe, safe_err_summary
from v5_p5_t38_live import T38McpClient


EXPECTED_CASES = (
    "case_1_persistent_readback_across_server_restart",
    "case_2_output_truncation_64k_and_non_utf8_fallback",
    "case_3_large_observations_256k_available_on_disk",
    "case_4_isolated_unknown_and_reserved_preserve_active_json",
    "case_5_gate_independence_unknown_ref_read_and_offline",
    "case_6_readback_while_nx_running_and_rejected_omits_streams",
)

_MAX_STREAM_BYTES = 65536
_MAX_OBS_BYTES = 262144
_CASE3_DIR_COUNT = 20
_CASE3_FILES_PER_DIR = 100
_CASE3_LINE_COUNT = 650

_SCRIPT_1_TEMPLATE = """import json
import sys
import NXOpen
import NXOpen.UF

session = NXOpen.Session.GetSession()
part = session.Parts.NewDisplay({prt_repr}, NXOpen.Part.Units.Millimeters)
part.Curves.CreateLine(NXOpen.Point3d(0.0, 0.0, 0.0), NXOpen.Point3d(40.0, 0.0, 0.0))
save_status = part.Save(
    NXOpen.BasePart.SaveComponents.TrueValue,
    NXOpen.BasePart.CloseAfterSave.FalseValue,
)
save_status.Dispose()
part.Curves.CreateLine(NXOpen.Point3d(0.0, 50.0, 0.0), NXOpen.Point3d(40.0, 50.0, 0.0))
has_is_modified = hasattr(part, "IsModified")
uf_dirty = bool(NXOpen.UF.UFSession.GetUFSession().Part.IsModified(part.Tag))
assert has_is_modified is False, "Unexpected Part.IsModified: " + repr(has_is_modified)
assert uf_dirty is True, "Expected uf_dirty=True, got " + repr(uf_dirty)
probe_line = ("T47_C1_PROBE:" + json.dumps({{
    "has_is_modified": has_is_modified,
    "uf_dirty": uf_dirty,
    "part_path": str(part.FullPath),
}}) + "\\n").encode("utf-8")
out_bytes = "UG11_T47_C1_\\u4e2d\\u6587_STDOUT\\n".encode("utf-8")
err_bytes = "UG11_T47_C1_\\u4e2d\\u6587_STDERR\\n".encode("utf-8")
if hasattr(sys.stdout, "buffer"):
    sys.stdout.flush()
    sys.stdout.buffer.write(probe_line + out_bytes)
    sys.stdout.buffer.flush()
else:
    sys.stdout.write(probe_line.decode("utf-8") + out_bytes.decode("utf-8"))
    sys.stdout.flush()
if hasattr(sys.stderr, "buffer"):
    sys.stderr.flush()
    sys.stderr.buffer.write(err_bytes)
    sys.stderr.buffer.flush()
else:
    sys.stderr.write(err_bytes.decode("utf-8"))
    sys.stderr.flush()
"""

_SCRIPT_2_TEMPLATE = """import os
import sys
import NXOpen

_ = NXOpen.Session.GetSession()
out_prefix = "UG11_T47_C2_STDOUT_START_\\u4e2d\\u6587\\n".encode("utf-8")
out_payload = out_prefix + (b"A" * 70000) + b"\\nUG11_T47_C2_STDOUT_TAIL_AFTER_64K\\n"
if hasattr(sys.stdout, "buffer"):
    sys.stdout.flush()
    sys.stdout.buffer.write(out_payload)
    sys.stdout.buffer.flush()
else:
    os.write(1, out_payload)

err_prefix = b"UG11_T47_C2_STDERR_NON_UTF8:" + b"\\x81\\xff\\x90\\xff" + b":END\\n"
err_payload = err_prefix + (b"B" * 70000) + b"\\nUG11_T47_C2_STDERR_TAIL_AFTER_64K\\n"
if hasattr(sys.stderr, "buffer"):
    sys.stderr.flush()
    sys.stderr.buffer.write(err_payload)
    sys.stderr.buffer.flush()
else:
    os.write(2, err_payload)
"""

_SCRIPT_3_TEMPLATE = """import json
import os
import sys
import NXOpen

obs_root = sys.argv[1]
prt_path = sys.argv[2]
dir_count = {dir_count}
files_per_dir = {files_per_dir}
line_count = {line_count}

suffix = "x" * 64
for d in range(dir_count):
    subdir = os.path.join(obs_root, "d_%02d" % d)
    if not os.path.isdir(subdir):
        os.makedirs(subdir)
    for f in range(files_per_dir):
        idx = d * files_per_dir + f
        fpath = os.path.join(subdir, "item_%04d_%s.txt" % (idx, suffix))
        with open(fpath, "wb") as handle:
            handle.write(b"0")

session = NXOpen.Session.GetSession()
part = session.Parts.NewDisplay(prt_path, NXOpen.Part.Units.Millimeters)
for i in range(line_count):
    y = float(i)
    part.Curves.CreateLine(
        NXOpen.Point3d(0.0, y, 0.0),
        NXOpen.Point3d(10.0, y, 0.0),
    )
save_status = part.Save(
    NXOpen.BasePart.SaveComponents.TrueValue,
    NXOpen.BasePart.CloseAfterSave.FalseValue,
)
save_status.Dispose()
print("T47_C3_COUNTS:" + json.dumps({{
    "files": dir_count * files_per_dir,
    "dirs": dir_count,
    "lines": line_count,
    "part_path": str(part.FullPath),
}}))
sys.stdout.flush()
"""

_SCRIPT_4A = "import os\nos._exit(0)\n"


def _strict_json_value(value):
    if isinstance(value, float) and not math.isfinite(value):
        return "<non-finite:NaN>" if math.isnan(value) else f"<non-finite:{value}>"
    if isinstance(value, dict):
        return {k: _strict_json_value(v) for k, v in value.items()}
    if isinstance(value, list):
        return [_strict_json_value(v) for v in value]
    return value


def _redact_profile(value):
    user_profile = os.environ.get("USERPROFILE", "")
    username = os.environ.get("USERNAME", "")
    username_re = (
        re.compile(rf"(?<![A-Za-z0-9_]){re.escape(username)}(?![A-Za-z0-9_])")
        if username
        else None
    )

    def scrub_str(text: str) -> str:
        out = text
        if user_profile:
            for variant in (
                user_profile,
                user_profile.replace("\\", "\\\\"),
                user_profile.replace("\\", "/"),
            ):
                out = re.sub(re.escape(variant), "<USERPROFILE>", out, flags=re.IGNORECASE)
        if username_re is not None:
            out = username_re.sub("<USERNAME>", out)
        return out

    def walk(item):
        if isinstance(item, dict):
            return {k: walk(v) for k, v in item.items()}
        if isinstance(item, list):
            return [walk(v) for v in item]
        if isinstance(item, str):
            return scrub_str(item)
        return item

    return walk(redact_safe(value))


def _sanitize_stream(stream_obj) -> dict | None:
    if not isinstance(stream_obj, dict):
        return None
    out: dict = {
        k: stream_obj[k]
        for k in ("encoding", "truncated", "text_may_contain_replacement", "path")
        if k in stream_obj
    }
    if "base64" in stream_obj:
        raw_b64 = stream_obj["base64"]
        out["has_base64"] = True
        out["base64_decoded_len"] = len(base64.b64decode(raw_b64))
    else:
        out["has_base64"] = False
    text = stream_obj.get("text")
    if isinstance(text, str):
        out["text_len"] = len(text)
        if len(text) <= 512:
            out["text"] = text
        else:
            out["text_prefix"] = text[:160]
            out["text_suffix"] = text[-120:]
    return out


def _summarize_request(req_obj) -> dict | None:
    if not isinstance(req_obj, dict):
        return None
    summary = {
        k: req_obj[k]
        for k in (
            "operation_id",
            "language",
            "source_path",
            "script_path",
            "args",
            "observation_root",
            "timeout_seconds",
            "runner",
            "frozen_script_path",
        )
        if k in req_obj
    }
    if "script_content" in req_obj and "source_path" not in summary:
        summary["has_script_content"] = True
    return summary


class T47McpClient(T38McpClient):
    def __init__(self, command: list[str], log_path: Path, server_label: str):
        super().__init__(command, log_path)
        self.server_label = server_label

    def _record(self, event: str, **fields):
        payload = _redact_profile({
            "ts": time.time(),
            "server": self.server_label,
            "event": event,
            **_strict_json_value(fields),
        })
        self.log.write(json.dumps(payload, ensure_ascii=False, allow_nan=False) + "\n")
        self.log.flush()

    def record_event(self, event: str, **fields) -> None:
        self._record(event, **fields)

    def _send(self, payload: dict) -> dict:
        try:
            return super()._send(payload)
        except Exception as exc:
            raise RuntimeError(_redact_profile(str(exc))) from None

    def list_tools(self) -> list[dict]:
        self.req_id += 1
        resp = self._send({"jsonrpc": "2.0", "id": self.req_id, "method": "tools/list", "params": {}})
        assert "result" in resp, safe_err_summary("tools/list", resp)
        tools = resp["result"]["tools"]
        names = {t.get("name") for t in tools if isinstance(t, dict)}
        self._record(
            "tools_list",
            tool_count=len(tools),
            has_nx_run_journal="nx_run_journal" in names,
            has_nx_get_journal="nx_get_journal" in names,
        )
        return tools

    def call_expect_rpc_error(self, name: str, arguments: dict) -> dict:
        self.req_id += 1
        self._record("call", tool=name, operation_id=arguments.get("operation_id"), arguments=arguments)
        resp = self._send({
            "jsonrpc": "2.0",
            "id": self.req_id,
            "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })
        assert "error" in resp, (name, "expected JSON-RPC error", safe_err_summary(name, resp))
        self._record(
            "rpc_error",
            tool=name,
            operation_id=arguments.get("operation_id"),
            error=resp["error"],
        )
        return resp["error"]

    def call(self, name: str, arguments: dict) -> tuple[bool, dict]:
        self.req_id += 1
        self._record("call", tool=name, operation_id=arguments.get("operation_id"), arguments=arguments)
        resp = self._send({
            "jsonrpc": "2.0",
            "id": self.req_id,
            "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })
        if "error" in resp:
            self._record(
                "rpc_error",
                tool=name,
                operation_id=arguments.get("operation_id"),
                error=resp["error"],
            )
            raise RuntimeError(_redact_profile(f"JSON-RPC error on {name}: {resp['error']}"))
        res = resp["result"]
        is_err = bool(res.get("isError"))
        body = res.get("structuredContent", {})
        if name in {"nx_get_capabilities", "nx_bridge_status", "nx_ensure_ready"}:
            self._record("result", tool=name, is_error=is_err, structuredContent=body)
        elif name == "nx_run_journal":
            self._record(
                "result",
                tool=name,
                is_error=is_err,
                operation_id=body.get("operation_id") or arguments.get("operation_id"),
                status=body.get("status"),
                error=body.get("error"),
                request=_summarize_request(body.get("request") or arguments),
            )
        elif name == "nx_get_journal":
            status = body.get("status")
            op_id = body.get("operation_id") or arguments.get("operation_id")
            if status in {"SUCCEEDED", "FAILED", "REJECTED", "UNKNOWN"}:
                runner = body.get("runner") if "runner" in body else (body.get("request") or {}).get("runner")
                self._record(
                    "result",
                    tool=name,
                    is_error=is_err,
                    operation_id=op_id,
                    status=status,
                    state_is_last_recorded=body.get("state_is_last_recorded"),
                    supervisor_health=body.get("supervisor_health"),
                    exit_code=body.get("exit_code"),
                    dispatched=body.get("dispatched"),
                    runner=runner,
                    runner_pid=body.get("runner_pid"),
                    processes=body.get("processes"),
                    error=body.get("error"),
                    model_observations=body.get("model_observations"),
                    file_observations=body.get("file_observations"),
                    stdout=_sanitize_stream(body.get("stdout")),
                    stderr=_sanitize_stream(body.get("stderr")),
                )
            else:
                self._record(
                    "result",
                    tool=name,
                    is_error=is_err,
                    operation_id=op_id,
                    status=status,
                    state_is_last_recorded=body.get("state_is_last_recorded"),
                    supervisor_health=body.get("supervisor_health"),
                )
        else:
            self._record("result", tool=name, is_error=is_err, state=body.get("state"), error=body.get("error"))
        return is_err, body


def _resolve_server_cmd(install_root: Path, config_path: Path) -> tuple[list[str], str | None]:
    mcp_stdio = install_root / "tools" / "runtime" / "mcp_stdio.py"
    if mcp_stdio.is_file():
        return [sys.executable, "-I", "-B", str(mcp_stdio), "--config", str(config_path)], None
    start_mcp = install_root / "app" / "tools" / "start-mcp.ps1"
    if start_mcp.is_file():
        return [
            "pwsh.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-File", str(start_mcp),
        ], None
    src_dir = install_root / "src"
    if (src_dir / "nx_sketch_mcp" / "server.py").is_file():
        return [sys.executable, "-B", "-m", "nx_sketch_mcp.server", "--config", str(config_path)], str(src_dir)
    raise FileNotFoundError(f"Could not locate staged MCP server entry under {install_root}")


def _poll_journal(client: T47McpClient, operation_id: str, timeout_s: float) -> dict:
    deadline = time.monotonic() + max(15.0, float(timeout_s))
    while time.monotonic() < deadline:
        err, body = client.call("nx_get_journal", {"operation_id": operation_id})
        assert not err, safe_err_summary("nx_get_journal", body)
        if body.get("status") not in {"STARTING", "RUNNING"}:
            return body
        time.sleep(0.25)
    raise RuntimeError(f"Timed out polling nx_get_journal for {operation_id}")


def _wait_marker_absent(real_active_json: Path, operation_id: str, timeout_s: float = 5.0) -> None:
    deadline = time.monotonic() + float(timeout_s)
    while True:
        if not real_active_json.exists():
            return
        try:
            raw = real_active_json.read_text(encoding="utf-8")
        except FileNotFoundError:
            return
        except (OSError, ValueError):
            raw = None
        if raw is not None:
            data = json.loads(raw)
            if isinstance(data, dict) and data.get("operation_id") != operation_id:
                raise AssertionError(
                    f"Unexpected active.json operation_id={data.get('operation_id')!r} (expected {operation_id!r})"
                )
        if time.monotonic() >= deadline:
            raise AssertionError(f"Journal coordination marker still exists after {timeout_s}s for {operation_id}")
        time.sleep(0.05)


def _parse_stdout_json_line(stream_obj: dict, prefix: str) -> object:
    text = (stream_obj.get("text") or "") if isinstance(stream_obj, dict) else ""
    matches = [line[len(prefix):] for line in text.splitlines() if line.startswith(prefix)]
    assert len(matches) == 1, (prefix, _redact_profile(matches), _redact_profile(text))
    return json.loads(matches[0])


def _vec_close(actual, expected: list[float], tol: float = 1e-6) -> bool:
    return (
        isinstance(actual, list)
        and len(actual) == len(expected)
        and all(abs(float(a) - float(e)) <= tol for a, e in zip(actual, expected))
    )


def _assert_lines_match(
    part_obs: dict,
    expected_lines: list[tuple[list[float], list[float]]],
    tol: float = 1e-6,
) -> list[dict]:
    cols = part_obs["collections"]
    curves = cols["Curves"]
    lines = [c for c in curves if c.get("type") == "Line"]
    assert len(lines) == len(expected_lines), _redact_profile(lines)
    remaining = list(lines)
    for exp_start, exp_end in expected_lines:
        idx = next(
            (
                i
                for i, ln in enumerate(remaining)
                if _vec_close(ln.get("start"), exp_start, tol) and _vec_close(ln.get("end"), exp_end, tol)
            ),
            None,
        )
        assert idx is not None, (exp_start, exp_end, _redact_profile(lines))
        remaining.pop(idx)
    return lines


def _find_part_record(parts: list[dict], prt_path: Path) -> dict:
    target = str(prt_path.resolve()).casefold()
    for part in parts:
        raw_path = str(part.get("path", ""))
        if raw_path and Path(raw_path).resolve().as_posix().casefold() == prt_path.resolve().as_posix().casefold():
            return part
        if raw_path.casefold() == target:
            return part
    raise AssertionError(f"Part {prt_path} not found in model_observations parts: {_redact_profile(parts)}")


def _make_inprocess_server(server_cls, config) -> object:
    srv = server_cls(config)
    init_resp = srv.handle_message({
        "jsonrpc": "2.0",
        "id": 1,
        "method": "initialize",
        "params": {
            "protocolVersion": "2025-11-25",
            "capabilities": {},
            "clientInfo": {"name": "v5-p8-t47-inprocess", "version": "1"},
        },
    })
    assert "result" in init_resp, _redact_profile(init_resp)
    srv.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
    return srv


def _call_inprocess_tool(srv, req_id: int, name: str, arguments: dict) -> tuple[bool, dict]:
    resp = srv.handle_message({
        "jsonrpc": "2.0",
        "id": req_id,
        "method": "tools/call",
        "params": {"name": name, "arguments": arguments},
    })
    assert "result" in resp, (name, _redact_profile(resp))
    res = resp["result"]
    return bool(res.get("isError")), res.get("structuredContent", {})


def _assert_no_leaks(paths: list[Path], loads_unique) -> int:
    user_profile = os.environ.get("USERPROFILE", "")
    username = os.environ.get("USERNAME", "")
    username_re = (
        re.compile(rf"(?<![A-Za-z0-9_]){re.escape(username)}(?![A-Za-z0-9_])")
        if username
        else None
    )
    leak_count = 0
    for path in paths:
        raw = path.read_text(encoding="utf-8")
        if user_profile:
            for variant in (
                user_profile,
                user_profile.replace("\\", "\\\\"),
                user_profile.replace("\\", "/"),
            ):
                if variant.lower() in raw.lower():
                    leak_count += 1
        if username_re is not None and username_re.search(raw):
            leak_count += 1
        if re.search(
            r'Bearer\s+[a-z0-9._~-]+|"(?:auth_token|session_token|access_token|secret_token|token)"\s*:|token\s*[:=]\s*[\'"]?[a-z0-9._~-]{8,}',
            raw,
            flags=re.IGNORECASE,
        ):
            leak_count += 1
        records = raw.splitlines() if path.suffix == ".jsonl" else [raw]
        assert records and all(isinstance(loads_unique(line), dict) for line in records), f"Invalid JSON in {path}"
    return leak_count


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--install-root", required=True)
    parser.add_argument("--config", required=True)
    parser.add_argument("--evidence-dir", required=True)
    parser.add_argument("--trial", type=int, required=True)
    parser.add_argument("--runtime-dir", required=True)
    parser.add_argument("--nx-executable", default=r"C:\0sf\NX11\NXBIN\ugraf.exe")
    parser.add_argument("--timeout", type=float, default=120.0)
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError("T47 acceptance requires Python assertions enabled")

    install_root = Path(args.install_root).resolve(strict=True)
    config_path = Path(args.config).resolve(strict=True)
    evidence_dir = Path(args.evidence_dir).resolve()
    runtime_dir = Path(args.runtime_dir).resolve()
    nx_exe = Path(args.nx_executable).resolve(strict=True)
    run_journal_exe = nx_exe.with_name("run_journal.exe")
    assert run_journal_exe.is_file(), f"Missing run_journal.exe beside {nx_exe}"

    staged_src = install_root / "src"
    assert (staged_src / "nx_sketch_mcp" / "journal.py").is_file(), f"Missing staged src under {install_root}"
    sys.path.insert(0, str(staged_src))
    from nx_sketch_mcp import journal
    from nx_sketch_mcp.config import load_config
    from nx_sketch_mcp.jsonutil import loads_unique
    from nx_sketch_mcp.server import McpServer

    real_root = journal._root()
    real_active_json = real_root / "active.json"
    if real_active_json.exists():
        raise RuntimeError("Pre-flight failed: real journal-coordination active.json already exists; aborting without modifying it")
    pre_procs = journal._processes()
    if pre_procs:
        raise RuntimeError(f"Pre-flight failed: NX-related processes already running: {pre_procs}")

    evidence_dir.mkdir(parents=True, exist_ok=True)
    runtime_dir.mkdir(parents=True, exist_ok=True)
    events_path = evidence_dir / "events.jsonl"
    summary_path = evidence_dir / "summary.json"
    identity_path = evidence_dir / "bridge-identity.json"
    assert not events_path.exists(), f"events.jsonl already exists: {events_path}"

    cmd, cwd = _resolve_server_cmd(install_root, config_path)
    if cwd is not None:
        os.chdir(cwd)
    active_client: T47McpClient | None = T47McpClient(cmd, events_path, server_label="server1")

    run_tag = f"t47r{args.trial}-{int(time.time())}-{uuid.uuid4().hex[:6]}"
    seq = 0

    def next_oid(label: str) -> str:
        nonlocal seq
        seq += 1
        oid = f"{run_tag}-{seq:02d}-{label}"
        assert len(oid) <= 64 and oid.isascii(), oid
        return oid

    def read(client_obj: T47McpClient, name: str, **fields) -> dict:
        err, body = client_obj.call(name, fields)
        assert not err, safe_err_summary(name, body)
        return body

    summary: dict = {
        "trial": args.trial,
        "build": "11.0.0.33",
        "pid": None,
        "session_epoch": None,
        "cases": [],
        "halted": None,
        "error": None,
        "verdict": "INCOMPLETE",
    }
    bridge_started = False
    last_bridge_status: dict | None = None

    def passed(case: str, **details) -> None:
        summary["cases"].append({"case": case, "status": "PASS", **details})

    try:
        # ------------------------------------------------------------------
        # Case 1: Persistent readback across MCP server restart
        # ------------------------------------------------------------------
        client1 = active_client
        assert client1 is not None
        client1.initialize()

        tools = client1.list_tools()
        assert len(tools) == 47, len(tools)
        tool_names = {t["name"] for t in tools}
        assert "nx_run_journal" in tool_names and "nx_get_journal" in tool_names, tool_names

        caps = read(client1, "nx_get_capabilities")
        assert caps.get("bridge_family") == "UG11", _redact_profile(caps)
        sj = caps.get("standalone_journal")
        assert isinstance(sj, dict), _redact_profile(caps)
        assert sj.get("implemented_languages") == ["python"], _redact_profile(sj)
        assert sj.get("tools") == ["nx_run_journal", "nx_get_journal"], _redact_profile(sj)

        missing_oid = next_oid("get-missing")
        get_neg_probes = [
            ("missing_operation_id", {}),
            ("extra_field", {"operation_id": next_oid("get-extra"), "extra": 1}),
            ("invalid_traversal", {"operation_id": "../bad"}),
            ("invalid_leading_dash", {"operation_id": "-bad"}),
            ("invalid_empty", {"operation_id": ""}),
            ("invalid_type", {"operation_id": 123}),
            ("reserved_con", {"operation_id": "CON"}),
            ("unknown_operation_id", {"operation_id": missing_oid}),
        ]
        for label, payload in get_neg_probes:
            rpc_err = client1.call_expect_rpc_error("nx_get_journal", payload)
            assert rpc_err.get("code") == -32602, (label, _redact_profile(rpc_err))
        assert not real_active_json.exists()

        obs_1 = runtime_dir / "obs-case1"
        obs_1.mkdir(parents=True, exist_ok=True)
        prt_1 = (obs_1 / "t47_case1_part.prt").resolve()
        oid_1 = next_oid("c1")
        script_1 = _SCRIPT_1_TEMPLATE.format(prt_repr=repr(str(prt_1)))
        err, sub_1 = client1.call(
            "nx_run_journal",
            {
                "operation_id": oid_1,
                "language": "python",
                "script_content": script_1,
                "args": [],
                "observation_root": str(obs_1),
                "timeout_seconds": 90,
            },
        )
        assert not err, safe_err_summary("case1-submit", sub_1)
        assert sub_1.get("status") == "STARTING", _redact_profile(sub_1)

        res_1 = _poll_journal(client1, oid_1, args.timeout)
        assert res_1.get("status") == "SUCCEEDED", _redact_profile(res_1)
        assert res_1.get("exit_code") == 0, _redact_profile(res_1)
        assert res_1.get("state_is_last_recorded") is True, _redact_profile(res_1)
        assert res_1.get("supervisor_health") == "unknown", _redact_profile(res_1)
        _wait_marker_absent(real_active_json, oid_1)

        file_obs_1 = res_1.get("file_observations") or {}
        assert file_obs_1.get("status") == "available", _redact_profile(file_obs_1)
        assert file_obs_1.get("truncated") is False, _redact_profile(file_obs_1)
        fo_1 = file_obs_1.get("data") or {}
        assert fo_1.get("before_errors") == [] and fo_1.get("after_errors") == [], _redact_profile(file_obs_1)
        assert prt_1 in [Path(p).resolve() for p in fo_1.get("created", [])], _redact_profile(file_obs_1)

        model_obs_1 = res_1.get("model_observations") or {}
        assert model_obs_1.get("status") == "available", _redact_profile(model_obs_1)
        assert model_obs_1.get("truncated") is False, _redact_profile(model_obs_1)
        mo_1 = model_obs_1["data"]
        assert mo_1.get("script_outcome") == "RETURNED", _redact_profile(mo_1)
        assert mo_1["before"].get("complete") is True and mo_1["before"].get("errors") == []
        assert mo_1["after"].get("complete") is True and mo_1["after"].get("errors") == []
        part_1 = _find_part_record(mo_1["after"]["parts"], prt_1)
        assert part_1.get("part_units") == "mm", _redact_profile(part_1)
        assert part_1.get("dirty") is True, _redact_profile(part_1)
        lines_1 = _assert_lines_match(
            part_1,
            [
                ([0.0, 0.0, 0.0], [40.0, 0.0, 0.0]),
                ([0.0, 50.0, 0.0], [40.0, 50.0, 0.0]),
            ],
        )
        added_1 = mo_1["changes"]["added"]
        assert len(added_1) == 2 and all(
            item.get("part_tag") == part_1.get("tag") and item.get("collection") == "Curves"
            for item in added_1
        ), _redact_profile(mo_1["changes"])

        probe_1 = _parse_stdout_json_line(res_1.get("stdout") or {}, "T47_C1_PROBE:")
        assert isinstance(probe_1, dict), _redact_profile(probe_1)
        assert probe_1.get("has_is_modified") is False and probe_1.get("uf_dirty") is True, _redact_profile(probe_1)

        # Completely shut down MCP server #1, then start a brand-new MCP server #2
        s1_pid = client1.proc.pid
        client1.close()
        assert client1.proc.returncode == 0, f"Server #1 exit code: {client1.proc.returncode}"
        active_client = None

        client2 = T47McpClient(cmd, events_path, server_label="server2")
        active_client = client2
        client2.initialize()
        s2_pid = client2.proc.pid
        assert s2_pid != s1_pid

        err_r, res_1_restart = client2.call("nx_get_journal", {"operation_id": oid_1})
        assert not err_r, safe_err_summary("case1-restart-get", res_1_restart)
        assert res_1_restart == res_1, (
            _redact_profile(res_1_restart),
            _redact_profile(res_1),
        )
        assert res_1_restart.get("status") == "SUCCEEDED"
        assert res_1_restart.get("state_is_last_recorded") is True
        assert res_1_restart.get("supervisor_health") == "unknown"
        assert (res_1_restart.get("file_observations") or {}).get("status") == "available"
        assert (res_1_restart.get("model_observations") or {}).get("status") == "available"
        part_1_r = _find_part_record(res_1_restart["model_observations"]["data"]["after"]["parts"], prt_1)
        assert part_1_r.get("dirty") is True
        _assert_lines_match(
            part_1_r,
            [
                ([0.0, 0.0, 0.0], [40.0, 0.0, 0.0]),
                ([0.0, 50.0, 0.0], [40.0, 50.0, 0.0]),
            ],
        )
        passed(
            "case_1_persistent_readback_across_server_restart",
            operation_id=oid_1,
            tool_count=len(tools),
            negative_probes=len(get_neg_probes),
            rejection_code=-32602,
            server1_pid=s1_pid,
            server2_pid=s2_pid,
            journal_status=res_1_restart["status"],
            state_is_last_recorded=res_1_restart["state_is_last_recorded"],
            supervisor_health=res_1_restart["supervisor_health"],
            dirty=part_1_r["dirty"],
            line_count=len(lines_1),
            exact_restart_match=True,
        )

        # ------------------------------------------------------------------
        # Case 2: 64 KiB output truncation & non-UTF-8 locale fallback
        # ------------------------------------------------------------------
        obs_2 = runtime_dir / "obs-case2"
        obs_2.mkdir(parents=True, exist_ok=True)
        oid_2 = next_oid("c2")
        err, sub_2 = client2.call(
            "nx_run_journal",
            {
                "operation_id": oid_2,
                "language": "python",
                "script_content": _SCRIPT_2_TEMPLATE,
                "args": [],
                "observation_root": str(obs_2),
                "timeout_seconds": 90,
            },
        )
        assert not err, safe_err_summary("case2-submit", sub_2)
        res_2 = _poll_journal(client2, oid_2, args.timeout)
        assert res_2.get("status") == "SUCCEEDED", _redact_profile(res_2)
        assert res_2.get("exit_code") == 0, _redact_profile(res_2)
        assert res_2.get("state_is_last_recorded") is True
        assert res_2.get("supervisor_health") == "unknown"
        _wait_marker_absent(real_active_json, oid_2)

        stdout_2 = res_2.get("stdout") or {}
        stderr_2 = res_2.get("stderr") or {}
        stdout_bin_path = Path(stdout_2["path"])
        stderr_bin_path = Path(stderr_2["path"])
        assert stdout_bin_path.is_file() and stderr_bin_path.is_file()

        stdout_disk = stdout_bin_path.read_bytes()
        stderr_disk = stderr_bin_path.read_bytes()
        assert len(stdout_disk) > _MAX_STREAM_BYTES, len(stdout_disk)
        assert len(stderr_disk) > _MAX_STREAM_BYTES, len(stderr_disk)

        stdout_decoded_b64 = base64.b64decode(stdout_2["base64"])
        stderr_decoded_b64 = base64.b64decode(stderr_2["base64"])
        assert len(stdout_decoded_b64) == _MAX_STREAM_BYTES, len(stdout_decoded_b64)
        assert len(stderr_decoded_b64) == _MAX_STREAM_BYTES, len(stderr_decoded_b64)
        assert stdout_decoded_b64 == stdout_disk[:_MAX_STREAM_BYTES]
        assert stderr_decoded_b64 == stderr_disk[:_MAX_STREAM_BYTES]

        assert stdout_2.get("truncated") is True, _sanitize_stream(stdout_2)
        assert stdout_2.get("encoding") == "utf-8", _sanitize_stream(stdout_2)
        assert stdout_2.get("text_may_contain_replacement") is False, _sanitize_stream(stdout_2)
        assert "UG11_T47_C2_STDOUT_START_中文" in (stdout_2.get("text") or "")
        assert b"UG11_T47_C2_STDOUT_TAIL_AFTER_64K" in stdout_disk
        assert b"UG11_T47_C2_STDOUT_TAIL_AFTER_64K" not in stdout_decoded_b64

        expected_fallback_encoding = locale.getencoding()
        raw_marker = b"\x81\xff\x90\xff"
        assert stderr_2.get("truncated") is True, _sanitize_stream(stderr_2)
        assert stderr_2.get("encoding") == expected_fallback_encoding, _sanitize_stream(stderr_2)
        assert stderr_2.get("text_may_contain_replacement") is True, _sanitize_stream(stderr_2)
        assert raw_marker in stderr_decoded_b64
        assert "UG11_T47_C2_STDERR_NON_UTF8:" in (stderr_2.get("text") or "")
        assert "\ufffd" in (stderr_2.get("text") or "")
        assert b"UG11_T47_C2_STDERR_TAIL_AFTER_64K" in stderr_disk
        assert b"UG11_T47_C2_STDERR_TAIL_AFTER_64K" not in stderr_decoded_b64

        client2.record_event(
            "case2_stream_proof",
            operation_id=oid_2,
            stdout_disk_bytes=len(stdout_disk),
            stdout_b64_bytes=len(stdout_decoded_b64),
            stdout_prefix_exact_match=(stdout_decoded_b64 == stdout_disk[:_MAX_STREAM_BYTES]),
            stdout_encoding=stdout_2["encoding"],
            stdout_truncated=stdout_2["truncated"],
            stdout_replacement=stdout_2["text_may_contain_replacement"],
            stderr_disk_bytes=len(stderr_disk),
            stderr_b64_bytes=len(stderr_decoded_b64),
            stderr_prefix_exact_match=(stderr_decoded_b64 == stderr_disk[:_MAX_STREAM_BYTES]),
            stderr_encoding=stderr_2["encoding"],
            stderr_expected_locale_encoding=expected_fallback_encoding,
            stderr_truncated=stderr_2["truncated"],
            stderr_replacement=stderr_2["text_may_contain_replacement"],
            stderr_raw_marker_in_b64=(raw_marker in stderr_decoded_b64),
        )
        passed(
            "case_2_output_truncation_64k_and_non_utf8_fallback",
            operation_id=oid_2,
            stdout_disk_bytes=len(stdout_disk),
            stdout_b64_bytes=len(stdout_decoded_b64),
            stdout_encoding=stdout_2["encoding"],
            stderr_disk_bytes=len(stderr_disk),
            stderr_b64_bytes=len(stderr_decoded_b64),
            stderr_encoding=stderr_2["encoding"],
        )

        # ------------------------------------------------------------------
        # Case 3: >256 KiB file_observations & model_observations -> available_on_disk
        # ------------------------------------------------------------------
        obs_3 = runtime_dir / "obs-case3"
        obs_3.mkdir(parents=True, exist_ok=True)
        prt_3 = (obs_3 / "t47_case3_many_lines.prt").resolve()
        oid_3 = next_oid("c3")
        script_3 = _SCRIPT_3_TEMPLATE.format(
            dir_count=_CASE3_DIR_COUNT,
            files_per_dir=_CASE3_FILES_PER_DIR,
            line_count=_CASE3_LINE_COUNT,
        )
        try:
            err, sub_3 = client2.call(
                "nx_run_journal",
                {
                    "operation_id": oid_3,
                    "language": "python",
                    "script_content": script_3,
                    "args": [str(obs_3), str(prt_3)],
                    "observation_root": str(obs_3),
                    "timeout_seconds": 120,
                },
            )
            assert not err, safe_err_summary("case3-submit", sub_3)
            res_3 = _poll_journal(client2, oid_3, max(args.timeout, 120.0))
            assert res_3.get("status") == "SUCCEEDED", _redact_profile(res_3)
            assert res_3.get("exit_code") == 0, _redact_profile(res_3)
            assert res_3.get("state_is_last_recorded") is True
            assert res_3.get("supervisor_health") == "unknown"
            _wait_marker_absent(real_active_json, oid_3)

            c3_counts = _parse_stdout_json_line(res_3.get("stdout") or {}, "T47_C3_COUNTS:")
            assert isinstance(c3_counts, dict), _redact_profile(c3_counts)
            assert c3_counts.get("files") == _CASE3_DIR_COUNT * _CASE3_FILES_PER_DIR
            assert c3_counts.get("lines") == _CASE3_LINE_COUNT

            file_obs_3 = res_3.get("file_observations") or {}
            assert file_obs_3.get("status") == "available_on_disk", _redact_profile(file_obs_3)
            assert file_obs_3.get("truncated") is True, _redact_profile(file_obs_3)
            assert "data" not in file_obs_3, _redact_profile(file_obs_3)
            fo_3_path = Path(file_obs_3["path"])
            assert fo_3_path.is_file(), fo_3_path
            fo_3_size = fo_3_path.stat().st_size
            assert fo_3_size > _MAX_OBS_BYTES, fo_3_size
            fo_3_disk = json.loads(fo_3_path.read_text(encoding="utf-8"))
            assert fo_3_disk.get("before_errors") == [] and fo_3_disk.get("after_errors") == []
            created_txt = [p for p in fo_3_disk.get("created", []) if p.endswith(".txt")]
            assert len(created_txt) == _CASE3_DIR_COUNT * _CASE3_FILES_PER_DIR, len(created_txt)
            assert prt_3 in [Path(p).resolve() for p in fo_3_disk.get("created", [])]

            model_obs_3 = res_3.get("model_observations") or {}
            assert model_obs_3.get("status") == "available_on_disk", _redact_profile(model_obs_3)
            assert model_obs_3.get("truncated") is True, _redact_profile(model_obs_3)
            assert "data" not in model_obs_3, _redact_profile(model_obs_3)
            mo_3_path = Path(model_obs_3["path"])
            assert mo_3_path.is_file(), mo_3_path
            mo_3_size = mo_3_path.stat().st_size
            assert mo_3_size > _MAX_OBS_BYTES, mo_3_size
            mo_3_disk = json.loads(mo_3_path.read_text(encoding="utf-8"))
            assert mo_3_disk.get("script_outcome") == "RETURNED"
            assert mo_3_disk["before"].get("complete") is True and mo_3_disk["before"].get("errors") == []
            assert mo_3_disk["after"].get("complete") is True and mo_3_disk["after"].get("errors") == []
            part_3 = _find_part_record(mo_3_disk["after"]["parts"], prt_3)
            curves_3 = [c for c in part_3["collections"]["Curves"] if c.get("type") == "Line"]
            assert len(curves_3) == _CASE3_LINE_COUNT, len(curves_3)
            assert len(mo_3_disk["changes"]["added"]) == _CASE3_LINE_COUNT, len(mo_3_disk["changes"]["added"])

            client2.record_event(
                "case3_disk_proof",
                operation_id=oid_3,
                file_report_bytes=fo_3_size,
                model_report_bytes=mo_3_size,
                created_txt_count=len(created_txt),
                line_count=len(curves_3),
                added_change_count=len(mo_3_disk["changes"]["added"]),
            )
            passed(
                "case_3_large_observations_256k_available_on_disk",
                operation_id=oid_3,
                file_report_bytes=fo_3_size,
                model_report_bytes=mo_3_size,
                created_txt_count=len(created_txt),
                line_count=len(curves_3),
            )
        finally:
            shutil.rmtree(obs_3, ignore_errors=True)

        # ------------------------------------------------------------------
        # Case 4: Isolated UNKNOWN & reserved-without-state preserve active.json
        # ------------------------------------------------------------------
        iso_4 = runtime_dir / "isolated-case4"
        iso_4.mkdir(parents=True, exist_ok=True)
        obs_4 = runtime_dir / "obs-case4"
        obs_4.mkdir(parents=True, exist_ok=True)
        oid_4a = next_oid("c4a")
        oid_4b = next_oid("c4b-rsv")
        req_4a = {
            "operation_id": oid_4a,
            "language": "python",
            "script_content": _SCRIPT_4A,
            "args": [],
            "observation_root": str(obs_4),
            "timeout_seconds": 60,
        }
        cfg = load_config(config_path)
        srv_4 = _make_inprocess_server(McpServer, cfg)
        try:
            with unittest.mock.patch.object(journal, "_root", return_value=iso_4):
                with unittest.mock.patch.object(journal.subprocess, "Popen"):
                    journal.submit(req_4a, nx_executable=nx_exe)
                journal._supervise(oid_4a)

                iso_active_path = iso_4 / "active.json"
                iso_state_4a_path = iso_4 / "operations" / oid_4a / "state.json"
                assert iso_active_path.is_file() and iso_state_4a_path.is_file()
                active_bytes_before = iso_active_path.read_bytes()
                state_bytes_before = iso_state_4a_path.read_bytes()

                err_4a, res_4a = _call_inprocess_tool(srv_4, 2, "nx_get_journal", {"operation_id": oid_4a})
                assert not err_4a, _redact_profile(res_4a)
                assert res_4a.get("status") == "UNKNOWN", _redact_profile(res_4a)
                assert res_4a.get("state_is_last_recorded") is True, _redact_profile(res_4a)
                assert res_4a.get("supervisor_health") == "unknown", _redact_profile(res_4a)
                assert iso_active_path.read_bytes() == active_bytes_before
                assert iso_state_4a_path.read_bytes() == state_bytes_before

                iso_marker_4a = loads_unique(active_bytes_before.decode("utf-8"))
                assert iso_marker_4a.get("operation_id") == oid_4a, _redact_profile(iso_marker_4a)
                client2.record_event(
                    "isolated_probe",
                    probe="4A",
                    operation_id=oid_4a,
                    status=res_4a.get("status"),
                    exit_code=res_4a.get("exit_code"),
                    state_is_last_recorded=res_4a.get("state_is_last_recorded"),
                    supervisor_health=res_4a.get("supervisor_health"),
                    active_json_unchanged=(iso_active_path.read_bytes() == active_bytes_before),
                    state_json_unchanged=(iso_state_4a_path.read_bytes() == state_bytes_before),
                    isolated_marker=iso_marker_4a,
                )

                # 4(b): Reserved operation dir without state.json alongside isolated active.json
                iso_4b_dir = iso_4 / "operations" / oid_4b
                iso_4b_dir.mkdir(parents=True, exist_ok=False)
                iso_state_4b_path = iso_4b_dir / "state.json"
                assert not iso_state_4b_path.exists()

                err_4b, res_4b = _call_inprocess_tool(srv_4, 3, "nx_get_journal", {"operation_id": oid_4b})
                assert not err_4b, _redact_profile(res_4b)
                assert res_4b.get("status") == "UNKNOWN", _redact_profile(res_4b)
                assert res_4b.get("error") == "reserved operation has no complete state record", _redact_profile(res_4b)
                assert res_4b.get("state_is_last_recorded") is True, _redact_profile(res_4b)
                assert res_4b.get("supervisor_health") == "unknown", _redact_profile(res_4b)
                assert not iso_state_4b_path.exists()
                assert iso_active_path.read_bytes() == active_bytes_before

                client2.record_event(
                    "isolated_probe",
                    probe="4B",
                    operation_id=oid_4b,
                    status=res_4b.get("status"),
                    error=res_4b.get("error"),
                    state_is_last_recorded=res_4b.get("state_is_last_recorded"),
                    supervisor_health=res_4b.get("supervisor_health"),
                    state_json_missing=(not iso_state_4b_path.exists()),
                    active_json_unchanged=(iso_active_path.read_bytes() == active_bytes_before),
                    isolated_marker=loads_unique(iso_active_path.read_text(encoding="utf-8")),
                )
        finally:
            srv_4.close()

        assert journal._processes() == []
        assert not real_active_json.exists()
        passed(
            "case_4_isolated_unknown_and_reserved_preserve_active_json",
            unknown_id=oid_4a,
            reserved_id=oid_4b,
            active_json_preserved=True,
            state_json_preserved=True,
        )

        # ------------------------------------------------------------------
        # Case 5: Gate independence (_unknown_reference_read=True & offline bridge)
        # ------------------------------------------------------------------
        srv_5 = _make_inprocess_server(McpServer, cfg)
        oid_5_blocked = next_oid("c5-refblk")
        obs_5 = runtime_dir / "obs-case5"
        obs_5.mkdir(parents=True, exist_ok=True)
        try:
            err_cap5, cap_5 = _call_inprocess_tool(srv_5, 2, "nx_get_capabilities", {})
            assert not err_cap5, _redact_profile(cap_5)
            assert cap_5.get("ownership_state") == "UNKNOWN", _redact_profile(cap_5)
            unavail = cap_5.get("unavailable_reason") or {}
            assert unavail.get("code") == "BRIDGE_NOT_READY", _redact_profile(cap_5)

            srv_5._unknown_reference_read = True
            err_get5, res_5_get = _call_inprocess_tool(srv_5, 3, "nx_get_journal", {"operation_id": oid_1})
            assert not err_get5, _redact_profile(res_5_get)
            assert res_5_get == res_1, (_redact_profile(res_5_get), _redact_profile(res_1))

            err_run5, res_5_run = _call_inprocess_tool(
                srv_5,
                4,
                "nx_run_journal",
                {
                    "operation_id": oid_5_blocked,
                    "language": "python",
                    "script_content": "print('blocked')\n",
                    "args": [],
                    "observation_root": str(obs_5),
                    "timeout_seconds": 30,
                },
            )
            assert err_run5 is True, _redact_profile(res_5_run)
            run5_code = (res_5_run.get("error") or {}).get("code")
            assert run5_code == "REFERENCE_READ_CONSISTENCY_UNKNOWN", _redact_profile(res_5_run)
            blocked_dir = real_root / "operations" / oid_5_blocked
            assert not blocked_dir.exists()
            assert not real_active_json.exists()

            client2.record_event(
                "inprocess_gate_probe",
                operation_id=oid_1,
                blocked_operation_id=oid_5_blocked,
                bridge_offline=True,
                unavailable_code=unavail.get("code"),
                get_status=res_5_get.get("status"),
                get_matches_case1=(res_5_get == res_1),
                run_error_code=run5_code,
                blocked_dir_exists=blocked_dir.exists(),
            )
        finally:
            srv_5.close()

        passed(
            "case_5_gate_independence_unknown_ref_read_and_offline",
            operation_id=oid_1,
            blocked_operation_id=oid_5_blocked,
            get_status=res_5_get["status"],
            run_error_code=run5_code,
            bridge_offline_code=unavail.get("code"),
        )

        # ------------------------------------------------------------------
        # Case 6: Readback while ugraf.exe is running & REJECTED omits streams
        # ------------------------------------------------------------------
        attempts = max(20, int(math.ceil(args.timeout / 1.5)))
        ready_resp = None
        for _ in range(attempts):
            ready = read(client2, "nx_ensure_ready")
            if ready.get("ready"):
                ready_resp = ready
                break
            assert ready.get("state") == "STARTING", _redact_profile(ready)
            time.sleep(1.5)
        assert ready_resp is not None, "nx_ensure_ready timed out"
        bridge_started = True

        st_busy = read(client2, "nx_bridge_status")
        last_bridge_status = st_busy
        assert st_busy.get("ownership_state") == "HUMAN_OWNED", _redact_profile(st_busy)
        assert st_busy.get("writes_halted") is False, _redact_profile(st_busy)
        assert st_busy.get("active_operations") == 0, _redact_profile(st_busy)
        assert st_busy.get("model_adapter_scope") == "ug11_direct", _redact_profile(st_busy)
        summary["pid"] = st_busy["pid"]
        summary["session_epoch"] = st_busy["session_epoch"]
        ident = {
            k: st_busy[k]
            for k in ("pid", "session_epoch", "load_instance_id", "ownership_state", "model_adapter_scope")
        }
        identity_path.write_text(json.dumps(_redact_profile(ident), indent=2, allow_nan=False), encoding="utf-8")

        obs_6 = runtime_dir / "obs-case6"
        obs_6.mkdir(parents=True, exist_ok=True)
        oid_6 = next_oid("c6-busy")
        err, sub_6 = client2.call(
            "nx_run_journal",
            {
                "operation_id": oid_6,
                "language": "python",
                "script_content": "print('should_not_run')\n",
                "args": [],
                "observation_root": str(obs_6),
                "timeout_seconds": 30,
            },
        )
        assert not err, safe_err_summary("case6-submit", sub_6)
        res_6 = _poll_journal(client2, oid_6, args.timeout)
        assert res_6.get("status") == "REJECTED", _redact_profile(res_6)
        assert res_6.get("dispatched") is False, _redact_profile(res_6)
        assert res_6.get("state_is_last_recorded") is True, _redact_profile(res_6)
        assert res_6.get("supervisor_health") == "unknown", _redact_profile(res_6)
        assert "stdout" not in res_6 and "stderr" not in res_6, _redact_profile(res_6)
        _wait_marker_absent(real_active_json, oid_6)
        procs_6 = res_6.get("processes") or []
        assert any(
            isinstance(p, dict)
            and str(p.get("name", "")).lower() == "ugraf.exe"
            and p.get("pid") == st_busy["pid"]
            for p in procs_6
        ), _redact_profile(res_6)

        # While ugraf.exe is STILL running, Case 1's operation_id still reads back SUCCEEDED cleanly
        err_c1_live, res_1_live = client2.call("nx_get_journal", {"operation_id": oid_1})
        assert not err_c1_live, safe_err_summary("case6-c1-live-get", res_1_live)
        assert res_1_live == res_1, (_redact_profile(res_1_live), _redact_profile(res_1))

        st_end = read(client2, "nx_bridge_status")
        last_bridge_status = st_end
        assert st_end.get("pid") == st_busy["pid"], _redact_profile(st_end)
        assert st_end.get("session_epoch") == st_busy["session_epoch"], _redact_profile(st_end)
        assert st_end.get("load_instance_id") == st_busy["load_instance_id"], _redact_profile(st_end)
        assert st_end.get("ownership_state") == "HUMAN_OWNED", _redact_profile(st_end)
        assert st_end.get("writes_halted") is False, _redact_profile(st_end)
        assert st_end.get("active_operations") == 0, _redact_profile(st_end)
        summary["halted"] = bool(st_end.get("writes_halted"))
        passed(
            "case_6_readback_while_nx_running_and_rejected_omits_streams",
            case1_operation_id=oid_1,
            rejected_operation_id=oid_6,
            rejected_status=res_6["status"],
            dispatched=res_6["dispatched"],
            omits_stdout=("stdout" not in res_6),
            omits_stderr=("stderr" not in res_6),
            pid=st_busy["pid"],
            session_epoch=st_busy["session_epoch"],
            load_instance_id=st_busy["load_instance_id"],
        )

        assert tuple(c["case"] for c in summary["cases"]) == EXPECTED_CASES
        summary["verdict"] = "V5_P8_T47_LIVE_PASS"
    except Exception as exc:
        if summary["halted"] is None and bridge_started and active_client is not None:
            try:
                st_err = read(active_client, "nx_bridge_status")
                if "writes_halted" in st_err:
                    summary["halted"] = bool(st_err["writes_halted"])
            except Exception:
                if last_bridge_status is not None and "writes_halted" in last_bridge_status:
                    summary["halted"] = bool(last_bridge_status["writes_halted"])
        summary["error"] = _redact_profile(repr(exc))
        summary["verdict"] = "FAIL"
        raise RuntimeError(_redact_profile(traceback.format_exc())) from None
    finally:
        summary_path.write_text(
            json.dumps(_redact_profile(_strict_json_value(summary)), indent=2, ensure_ascii=False, allow_nan=False),
            encoding="utf-8",
        )
        if active_client is not None:
            active_client.close()

    assert summary["halted"] is False and summary.get("verdict") == "V5_P8_T47_LIVE_PASS"
    assert not real_active_json.exists()
    check_paths = [events_path, summary_path, identity_path]
    stage_prov = evidence_dir / "stage-provenance.json"
    if stage_prov.is_file():
        check_paths.append(stage_prov)
    leak_count = _assert_no_leaks(check_paths, loads_unique)
    assert leak_count == 0, f"LEAK_COUNT={leak_count}"
    print("V5_P8_T47_LIVE_PASS")


if __name__ == "__main__":
    main()
