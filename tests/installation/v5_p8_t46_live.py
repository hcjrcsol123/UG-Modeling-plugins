"""V5 P8 T46 UG11 11.0.0.33 live standalone journal (nx_run_journal / nx_get_journal) acceptance."""
from __future__ import annotations

import argparse
import json
import math
import os
from pathlib import Path
import re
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
    "offline_capabilities_and_rejections",
    "script_content_dirty_true",
    "script_path_args_dirty_false",
    "unhandled_exception_failed_and_finally_observation",
    "duplicate_operation_id_replay_rejected",
    "isolated_unknown_boundaries",
    "busy_nx_process_gate_rejected",
)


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
    return {
        k: stream_obj[k]
        for k in ("text", "encoding", "truncated", "text_may_contain_replacement", "path")
        if k in stream_obj
    }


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


class T46McpClient(T38McpClient):
    def _record(self, event: str, **fields):
        payload = _redact_profile({"ts": time.time(), "event": event, **_strict_json_value(fields)})
        self.log.write(json.dumps(payload, ensure_ascii=False, allow_nan=False) + "\n")
        self.log.flush()

    def record_event(self, event: str, **fields) -> None:
        self._record(event, **fields)

    def _send(self, payload: dict) -> dict:
        try:
            return super(T38McpClient, self)._send(payload)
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


def _poll_journal(client: T46McpClient, operation_id: str, timeout_s: float) -> dict:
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


def _assert_part_geometry(
    part_obs: dict,
    expected_lines: list[tuple[list[float], list[float]]],
    tol: float = 1e-6,
) -> tuple[list[dict], list[dict], list[dict], list[dict]]:
    cols = part_obs["collections"]
    curves = cols["Curves"]
    lines = [c for c in curves if c.get("type") == "Line"]
    arcs = [c for c in curves if c.get("type") == "Arc"]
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
    assert len(arcs) == 1, _redact_profile(arcs)
    arc = arcs[0]
    assert _vec_close(arc.get("center"), [20.0, 20.0, 0.0], tol), _redact_profile(arc)
    assert abs(float(arc["radius"]) - 10.0) <= tol, _redact_profile(arc)
    assert abs(float(arc["start_angle"]) - 0.0) <= tol, _redact_profile(arc)
    assert abs(float(arc["end_angle"]) - math.pi) <= tol, _redact_profile(arc)

    bodies = cols["Bodies"]
    features = cols["Features"]
    assert any(isinstance(b, dict) and b.get("type") == "Body" for b in bodies), _redact_profile(bodies)
    assert any(
        isinstance(f, dict)
        and (
            f.get("type") == "Block"
            or (f.get("type") == "Feature" and "BLOCK" in str(f.get("journal_id", "")).upper())
        )
        for f in features
    ), _redact_profile(features)
    return lines, arcs, bodies, features


def _find_part_record(parts: list[dict], prt_path: Path) -> dict:
    target = str(prt_path.resolve()).casefold()
    for part in parts:
        raw_path = str(part.get("path", ""))
        if raw_path and Path(raw_path).resolve().as_posix().casefold() == prt_path.resolve().as_posix().casefold():
            return part
        if raw_path.casefold() == target:
            return part
    raise AssertionError(f"Part {prt_path} not found in model_observations parts: {_redact_profile(parts)}")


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
        raise RuntimeError("T46 acceptance requires Python assertions enabled")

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
    from nx_sketch_mcp.jsonutil import loads_unique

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
    client = T46McpClient(cmd, events_path)

    run_tag = f"t46r{args.trial}-{int(time.time())}-{uuid.uuid4().hex[:6]}"
    seq = 0

    def next_oid(label: str) -> str:
        nonlocal seq
        seq += 1
        oid = f"{run_tag}-{seq:02d}-{label}"
        assert len(oid) <= 64 and oid.isascii(), oid
        return oid

    def read(name: str, **fields) -> dict:
        err, body = client.call(name, fields)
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
        client.initialize()

        # 1. Offline capabilities & negative rejections (no ugraf.exe running)
        tools = client.list_tools()
        assert len(tools) == 47, len(tools)
        tool_names = {t["name"] for t in tools}
        assert "nx_run_journal" in tool_names and "nx_get_journal" in tool_names, tool_names

        caps = read("nx_get_capabilities")
        assert caps.get("bridge_family") == "UG11", _redact_profile(caps)
        sj = caps.get("standalone_journal")
        assert isinstance(sj, dict), _redact_profile(caps)
        assert sj.get("implemented_languages") == ["python"], _redact_profile(sj)
        assert sj.get("tools") == ["nx_run_journal", "nx_get_journal"], _redact_profile(sj)

        obs_1 = runtime_dir / "obs-case1"
        obs_1.mkdir(parents=True, exist_ok=True)
        dummy_py = runtime_dir / "dummy_case1.py"
        dummy_py.write_text("print('t46-dummy')\n", encoding="utf-8")

        base_req = {
            "operation_id": next_oid("neg"),
            "language": "python",
            "script_content": "print(1)\n",
            "args": [],
            "observation_root": str(obs_1),
            "timeout_seconds": 30,
        }
        negative_probes = [
            ("language_csharp", dict(base_req, operation_id=next_oid("neg-cs"), language="csharp")),
            ("both_path_and_content", dict(base_req, operation_id=next_oid("neg-both"), script_path=str(dummy_py))),
            ("reserved_con", dict(base_req, operation_id="CON")),
            ("relative_observation_root", dict(base_req, operation_id=next_oid("neg-rel"), observation_root="relative/obs")),
            ("timeout_zero", dict(base_req, operation_id=next_oid("neg-t0"), timeout_seconds=0)),
        ]
        for label, payload in negative_probes:
            rpc_err = client.call_expect_rpc_error("nx_run_journal", payload)
            assert rpc_err.get("code") == -32602, (label, _redact_profile(rpc_err))
        assert not real_active_json.exists()
        passed(
            "offline_capabilities_and_rejections",
            tool_count=len(tools),
            has_nx_run_journal=True,
            has_nx_get_journal=True,
            bridge_family=caps.get("bridge_family"),
            rejections=len(negative_probes),
            rejection_code=-32602,
        )

        # 2A. script_content, dirty=True via UG11 NXOpen.UF
        obs_2 = runtime_dir / "obs-case2"
        obs_2.mkdir(parents=True, exist_ok=True)
        prt_2a = (obs_2 / "t46_case2_part.prt").resolve()
        oid_2a = next_oid("c2a")
        script_2a = f"""import json
import sys
import NXOpen
import NXOpen.Features
import NXOpen.UF

session = NXOpen.Session.GetSession()
part = session.Parts.NewDisplay({repr(str(prt_2a))}, NXOpen.Part.Units.Millimeters)
part.Curves.CreateLine(NXOpen.Point3d(0.0, 0.0, 0.0), NXOpen.Point3d(40.0, 0.0, 0.0))
part.Curves.CreateArc(
    NXOpen.Point3d(20.0, 20.0, 0.0),
    NXOpen.Vector3d(1.0, 0.0, 0.0),
    NXOpen.Vector3d(0.0, 1.0, 0.0),
    10.0,
    0.0,
    3.141592653589793,
)
builder = part.Features.CreateBlockFeatureBuilder(NXOpen.Features.Feature.Null)
try:
    builder.SetOriginAndLengths(NXOpen.Point3d(0.0, 0.0, 0.0), "20", "15", "10")
    builder.CommitFeature()
finally:
    builder.Destroy()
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
probe_line = ("T46_DIRTY_PROBE:" + json.dumps({{
    "has_is_modified": has_is_modified,
    "uf_dirty": uf_dirty,
    "part_path": str(part.FullPath),
}}) + "\\n").encode("utf-8")
out_bytes = "UG11_T46_中文_STDOUT\\n".encode("utf-8")
err_bytes = "UG11_T46_中文_STDERR\\n".encode("utf-8")
if hasattr(sys.stdout, "buffer"):
    sys.stdout.buffer.write(probe_line + out_bytes)
    sys.stdout.buffer.flush()
else:
    sys.stdout.write(probe_line.decode("utf-8") + "UG11_T46_中文_STDOUT\\n")
    sys.stdout.flush()
if hasattr(sys.stderr, "buffer"):
    sys.stderr.buffer.write(err_bytes)
    sys.stderr.buffer.flush()
else:
    sys.stderr.write("UG11_T46_中文_STDERR\\n")
    sys.stderr.flush()
"""
        req_2a = {
            "operation_id": oid_2a,
            "language": "python",
            "script_content": script_2a,
            "args": [],
            "observation_root": str(obs_2),
            "timeout_seconds": 90,
        }
        err, sub_2a = client.call("nx_run_journal", req_2a)
        assert not err, safe_err_summary("case2a-submit", sub_2a)
        assert sub_2a.get("status") == "STARTING", _redact_profile(sub_2a)

        res_2a = _poll_journal(client, oid_2a, args.timeout)
        assert res_2a.get("status") == "SUCCEEDED", _redact_profile(res_2a)
        assert res_2a.get("exit_code") == 0, _redact_profile(res_2a)
        _wait_marker_absent(real_active_json, oid_2a)

        file_obs_2a = res_2a.get("file_observations") or {}
        assert file_obs_2a.get("status") == "available", _redact_profile(file_obs_2a)
        fo_2a = file_obs_2a.get("data") or {}
        assert fo_2a.get("before_errors") == [] and fo_2a.get("after_errors") == [], _redact_profile(file_obs_2a)
        created_2a = [Path(p).resolve() for p in fo_2a.get("created", [])]
        assert prt_2a in created_2a, _redact_profile(file_obs_2a)

        model_obs_2a = res_2a.get("model_observations") or {}
        assert model_obs_2a.get("status") == "available", _redact_profile(model_obs_2a)
        mo_2a = model_obs_2a["data"]
        assert mo_2a.get("script_outcome") == "RETURNED", _redact_profile(mo_2a)
        assert mo_2a["before"].get("complete") is True and mo_2a["before"].get("errors") == []
        assert mo_2a["after"].get("complete") is True and mo_2a["after"].get("errors") == []
        part_2a = _find_part_record(mo_2a["after"]["parts"], prt_2a)
        assert os.path.normcase(os.path.abspath(part_2a["path"])) == os.path.normcase(os.path.abspath(str(prt_2a))), _redact_profile(part_2a)
        assert part_2a.get("part_units") == "mm", _redact_profile(part_2a)
        assert part_2a.get("dirty") is True, _redact_profile(part_2a)

        stdout_2a = res_2a.get("stdout") or {}
        stderr_2a = res_2a.get("stderr") or {}
        probe_2a = _parse_stdout_json_line(stdout_2a, "T46_DIRTY_PROBE:")
        assert isinstance(probe_2a, dict), _redact_profile(probe_2a)
        assert probe_2a.get("has_is_modified") is False, _redact_profile(probe_2a)
        assert probe_2a.get("uf_dirty") is True and probe_2a.get("uf_dirty") == part_2a.get("dirty"), _redact_profile(probe_2a)
        assert os.path.normcase(os.path.abspath(probe_2a["part_path"])) == os.path.normcase(os.path.abspath(str(prt_2a))), _redact_profile(probe_2a)

        lines_2a, arcs_2a, bodies_2a, features_2a = _assert_part_geometry(
            part_2a,
            [
                ([0.0, 0.0, 0.0], [40.0, 0.0, 0.0]),
                ([0.0, 50.0, 0.0], [40.0, 50.0, 0.0]),
            ],
        )
        added_2a = mo_2a["changes"]["added"]
        assert len(added_2a) > 0 and all(item.get("part_tag") == part_2a.get("tag") for item in added_2a), _redact_profile(mo_2a["changes"])
        assert "UG11_T46_中文_STDOUT" in (stdout_2a.get("text") or ""), _redact_profile(stdout_2a)
        assert stdout_2a.get("encoding") == "utf-8", _redact_profile(stdout_2a)
        assert stdout_2a.get("truncated") is False, _redact_profile(stdout_2a)
        assert stdout_2a.get("text_may_contain_replacement") is False, _redact_profile(stdout_2a)
        assert "UG11_T46_中文_STDERR" in (stderr_2a.get("text") or ""), _redact_profile(stderr_2a)
        assert stderr_2a.get("encoding") == "utf-8", _redact_profile(stderr_2a)
        assert stderr_2a.get("truncated") is False, _redact_profile(stderr_2a)
        assert stderr_2a.get("text_may_contain_replacement") is False, _redact_profile(stderr_2a)
        passed(
            "script_content_dirty_true",
            operation_id=oid_2a,
            journal_status=res_2a["status"],
            exit_code=res_2a["exit_code"],
            dirty=part_2a["dirty"],
            has_is_modified=probe_2a["has_is_modified"],
            uf_dirty=probe_2a["uf_dirty"],
            line_count=len(lines_2a),
            arc_count=len(arcs_2a),
            body_count=len(bodies_2a),
            feature_count=len(features_2a),
        )

        # 2B. script_path + args, clean saved dirty=False via UG11 NXOpen.UF
        script_dir = runtime_dir / "scripts"
        script_dir.mkdir(parents=True, exist_ok=True)
        script_2b_path = (script_dir / "case2b_open_edit_save.py").resolve()
        script_2b_path.write_text(
            """import json
import sys
import NXOpen
import NXOpen.UF

session = NXOpen.Session.GetSession()
prt_path = sys.argv[2]
_, load_status = session.Parts.OpenBaseDisplay(prt_path)
if load_status is not None:
    load_status.Dispose()
part = session.Parts.Work
part.Curves.CreateLine(NXOpen.Point3d(0.0, 80.0, 0.0), NXOpen.Point3d(40.0, 80.0, 0.0))
save_status = part.Save(
    NXOpen.BasePart.SaveComponents.TrueValue,
    NXOpen.BasePart.CloseAfterSave.FalseValue,
)
save_status.Dispose()
has_is_modified = hasattr(part, "IsModified")
uf_dirty = bool(NXOpen.UF.UFSession.GetUFSession().Part.IsModified(part.Tag))
assert has_is_modified is False, "Unexpected Part.IsModified: " + repr(has_is_modified)
assert uf_dirty is False, "Expected uf_dirty=False, got " + repr(uf_dirty)
print("T46_DIRTY_PROBE:" + json.dumps({
    "has_is_modified": has_is_modified,
    "uf_dirty": uf_dirty,
    "part_path": str(part.FullPath),
}), flush=True)
print("T46_CASE2B_ARGS_JSON:" + json.dumps(sys.argv[1:]), flush=True)
""",
            encoding="utf-8",
        )
        oid_2b = next_oid("c2b")
        err, sub_2b = client.call(
            "nx_run_journal",
            {
                "operation_id": oid_2b,
                "language": "python",
                "script_path": str(script_2b_path),
                "args": ["t46-arg-1", str(prt_2a)],
                "observation_root": str(obs_2),
                "timeout_seconds": 90,
            },
        )
        assert not err, safe_err_summary("case2b-submit", sub_2b)
        res_2b = _poll_journal(client, oid_2b, args.timeout)
        assert res_2b.get("status") == "SUCCEEDED", _redact_profile(res_2b)
        assert res_2b.get("exit_code") == 0, _redact_profile(res_2b)
        _wait_marker_absent(real_active_json, oid_2b)

        file_obs_2b = res_2b.get("file_observations") or {}
        assert file_obs_2b.get("status") == "available", _redact_profile(file_obs_2b)
        fo_2b = file_obs_2b.get("data") or {}
        assert fo_2b.get("before_errors") == [] and fo_2b.get("after_errors") == [], _redact_profile(file_obs_2b)
        modified_2b = [Path(p).resolve() for p in fo_2b.get("modified", [])]
        assert prt_2a in modified_2b, _redact_profile(file_obs_2b)

        model_obs_2b = res_2b.get("model_observations") or {}
        assert model_obs_2b.get("status") == "available", _redact_profile(model_obs_2b)
        mo_2b = model_obs_2b["data"]
        assert mo_2b.get("script_outcome") == "RETURNED", _redact_profile(mo_2b)
        assert mo_2b["before"].get("complete") is True and mo_2b["before"].get("errors") == []
        assert mo_2b["after"].get("complete") is True and mo_2b["after"].get("errors") == []
        assert len(mo_2b["after"]["parts"]) == 1, _redact_profile(mo_2b["after"])
        part_2b = _find_part_record(mo_2b["after"]["parts"], prt_2a)
        assert os.path.normcase(os.path.abspath(part_2b["path"])) == os.path.normcase(os.path.abspath(str(prt_2a))), _redact_profile(part_2b)
        assert part_2b.get("part_units") == "mm", _redact_profile(part_2b)
        assert part_2b.get("dirty") is False, _redact_profile(part_2b)

        stdout_2b = res_2b.get("stdout") or {}
        probe_2b = _parse_stdout_json_line(stdout_2b, "T46_DIRTY_PROBE:")
        assert isinstance(probe_2b, dict), _redact_profile(probe_2b)
        assert probe_2b.get("has_is_modified") is False, _redact_profile(probe_2b)
        assert probe_2b.get("uf_dirty") is False and probe_2b.get("uf_dirty") == part_2b.get("dirty"), _redact_profile(probe_2b)
        assert os.path.normcase(os.path.abspath(probe_2b["part_path"])) == os.path.normcase(os.path.abspath(str(prt_2a))), _redact_profile(probe_2b)
        args_2b = _parse_stdout_json_line(stdout_2b, "T46_CASE2B_ARGS_JSON:")
        assert args_2b == ["t46-arg-1", str(prt_2a.resolve())], _redact_profile(args_2b)

        lines_2b, arcs_2b, bodies_2b, features_2b = _assert_part_geometry(
            part_2b,
            [
                ([0.0, 0.0, 0.0], [40.0, 0.0, 0.0]),
                ([0.0, 80.0, 0.0], [40.0, 80.0, 0.0]),
            ],
        )
        added_2b = mo_2b["changes"]["added"]
        assert len(added_2b) > 0 and all(item.get("part_tag") == part_2b.get("tag") for item in added_2b), _redact_profile(mo_2b["changes"])
        passed(
            "script_path_args_dirty_false",
            operation_id=oid_2b,
            journal_status=res_2b["status"],
            exit_code=res_2b["exit_code"],
            dirty=part_2b["dirty"],
            has_is_modified=probe_2b["has_is_modified"],
            uf_dirty=probe_2b["uf_dirty"],
            line_count=len(lines_2b),
            arc_count=len(arcs_2b),
            body_count=len(bodies_2b),
            feature_count=len(features_2b),
            args_echo=args_2b,
        )

        # 3. Unhandled script exception -> FAILED + finally observation
        obs_3 = runtime_dir / "obs-case3"
        obs_3.mkdir(parents=True, exist_ok=True)
        prt_3 = (obs_3 / "t46_case3_inmem.prt").resolve()
        oid_3 = next_oid("c3")
        script_3 = f"""import NXOpen

session = NXOpen.Session.GetSession()
part = session.Parts.NewDisplay({repr(str(prt_3))}, NXOpen.Part.Units.Millimeters)
part.Curves.CreateLine(NXOpen.Point3d(0.0, 0.0, 0.0), NXOpen.Point3d(25.0, 0.0, 0.0))
raise RuntimeError("T46_LIVE_SCRIPT_EXCEPTION")
"""
        err, sub_3 = client.call(
            "nx_run_journal",
            {
                "operation_id": oid_3,
                "language": "python",
                "script_content": script_3,
                "args": [],
                "observation_root": str(obs_3),
                "timeout_seconds": 90,
            },
        )
        assert not err, safe_err_summary("case3-submit", sub_3)
        res_3 = _poll_journal(client, oid_3, args.timeout)
        assert res_3.get("status") == "FAILED", _redact_profile(res_3)
        assert isinstance(res_3.get("exit_code"), int) and not isinstance(res_3.get("exit_code"), bool) and res_3["exit_code"] != 0, _redact_profile(res_3)
        assert "T46_LIVE_SCRIPT_EXCEPTION" in ((res_3.get("stderr") or {}).get("text") or ""), _redact_profile(res_3.get("stderr"))
        _wait_marker_absent(real_active_json, oid_3)
        model_obs_3 = res_3.get("model_observations") or {}
        assert model_obs_3.get("status") == "available", _redact_profile(model_obs_3)
        mo_3 = model_obs_3["data"]
        assert mo_3.get("script_outcome") == "RAISED", _redact_profile(mo_3)
        assert mo_3["after"].get("complete") is True and mo_3["after"].get("errors") == []
        assert len(mo_3["after"]["parts"]) == 1, _redact_profile(mo_3["after"])
        assert mo_3["after"]["parts"][0].get("dirty") is True, _redact_profile(mo_3["after"]["parts"][0])
        assert any(
            item.get("collection") == "Curves" and (item.get("object") or {}).get("type") == "Line"
            for item in mo_3["changes"]["added"]
        ), _redact_profile(mo_3["changes"])
        passed(
            "unhandled_exception_failed_and_finally_observation",
            operation_id=oid_3,
            journal_status=res_3["status"],
            exit_code=res_3["exit_code"],
            script_outcome=mo_3["script_outcome"],
            dirty=mo_3["after"]["parts"][0]["dirty"],
        )

        # 4. Duplicate operation_id replay rejection
        dup_err = client.call_expect_rpc_error("nx_run_journal", req_2a)
        assert dup_err.get("code") == -32602, _redact_profile(dup_err)
        assert "already reserved; replay is prohibited" in str(dup_err.get("message", "")), _redact_profile(dup_err)
        assert not real_active_json.exists()
        passed("duplicate_operation_id_replay_rejected", replayed_id=oid_2a, error_code=dup_err["code"])

        # 6. Real UG11 run_journal.exe UNKNOWN boundaries in isolated coordination directories
        def _iso_mo(res: dict) -> dict:
            data = ((res.get("model_observations") or {}).get("data")) or {}
            return {
                "script_outcome": data.get("script_outcome"),
                "after": data.get("after"),
                "changes": data.get("changes"),
            }

        iso_6a = runtime_dir / "isolated-unknown-exit0"
        iso_6a.mkdir(parents=True, exist_ok=True)
        obs_6a = runtime_dir / "obs-case6a"
        obs_6a.mkdir(parents=True, exist_ok=True)
        oid_6a = next_oid("c6a")
        req_6a = {
            "operation_id": oid_6a,
            "language": "python",
            "script_content": "import os\nos._exit(0)\n",
            "args": [],
            "observation_root": str(obs_6a),
            "timeout_seconds": 60,
        }
        with unittest.mock.patch.object(journal, "_root", return_value=iso_6a):
            with unittest.mock.patch.object(journal.subprocess, "Popen"):
                journal.submit(req_6a, nx_executable=nx_exe)
            journal._supervise(oid_6a)
            res_6a = journal.get(oid_6a)
            assert res_6a.get("status") == "UNKNOWN", _redact_profile(res_6a)
            assert res_6a.get("exit_code") == 0, _redact_profile(res_6a)
            mo_6a = (res_6a.get("model_observations") or {}).get("data") or {}
            assert mo_6a.get("script_outcome") == "RUNNING", _redact_profile(res_6a)
            assert mo_6a.get("after") is None and mo_6a.get("changes") is None, _redact_profile(res_6a)
            assert (iso_6a / "active.json").is_file()
            iso_marker_6a = loads_unique((iso_6a / "active.json").read_text(encoding="utf-8"))
            assert iso_marker_6a.get("operation_id") == oid_6a, _redact_profile(iso_marker_6a)
            client.record_event(
                "isolated_probe",
                probe="6A",
                operation_id=oid_6a,
                status=res_6a.get("status"),
                exit_code=res_6a.get("exit_code"),
                dispatched=res_6a.get("dispatched"),
                error=res_6a.get("error"),
                model_observations=_iso_mo(res_6a),
                isolated_marker=iso_marker_6a,
            )

            oid_6a_dup = next_oid("c6a-dup")
            req_6a_dup = dict(req_6a, operation_id=oid_6a_dup)
            with unittest.mock.patch.object(journal.subprocess, "Popen"):
                journal.submit(req_6a_dup, nx_executable=nx_exe)
            journal._supervise(oid_6a_dup)
            res_6a_dup = journal.get(oid_6a_dup)
            assert res_6a_dup.get("status") == "REJECTED", _redact_profile(res_6a_dup)
            assert res_6a_dup.get("dispatched") is False, _redact_profile(res_6a_dup)
            assert "journal coordination marker already exists" in str(res_6a_dup.get("error", "")), _redact_profile(res_6a_dup)
            iso_marker_6a_after = loads_unique((iso_6a / "active.json").read_text(encoding="utf-8"))
            assert iso_marker_6a_after.get("operation_id") == oid_6a, _redact_profile(iso_marker_6a_after)
            client.record_event(
                "isolated_probe",
                probe="6A-dup",
                operation_id=oid_6a_dup,
                status=res_6a_dup.get("status"),
                exit_code=res_6a_dup.get("exit_code"),
                dispatched=res_6a_dup.get("dispatched"),
                error=res_6a_dup.get("error"),
                model_observations=_iso_mo(res_6a_dup),
                isolated_marker=iso_marker_6a_after,
            )

        assert journal._processes() == []
        assert not real_active_json.exists()

        iso_6b = runtime_dir / "isolated-unknown-timeout"
        iso_6b.mkdir(parents=True, exist_ok=True)
        obs_6b = runtime_dir / "obs-case6b"
        obs_6b.mkdir(parents=True, exist_ok=True)
        oid_6b = next_oid("c6b")
        req_6b = {
            "operation_id": oid_6b,
            "language": "python",
            "script_content": "import time\ntime.sleep(3.0)\n",
            "args": [],
            "observation_root": str(obs_6b),
            "timeout_seconds": 1,
        }
        with unittest.mock.patch.object(journal, "_root", return_value=iso_6b):
            with unittest.mock.patch.object(journal.subprocess, "Popen"):
                journal.submit(req_6b, nx_executable=nx_exe)
            journal._supervise(oid_6b)
            res_6b = journal.get(oid_6b)
            assert res_6b.get("status") == "UNKNOWN", _redact_profile(res_6b)
            assert "timeout" in str(res_6b.get("error", "")).lower(), _redact_profile(res_6b)
            assert (iso_6b / "active.json").is_file()
            iso_marker_6b = loads_unique((iso_6b / "active.json").read_text(encoding="utf-8"))
            assert iso_marker_6b.get("operation_id") == oid_6b, _redact_profile(iso_marker_6b)
            client.record_event(
                "isolated_probe",
                probe="6B",
                operation_id=oid_6b,
                status=res_6b.get("status"),
                exit_code=res_6b.get("exit_code"),
                dispatched=res_6b.get("dispatched"),
                error=res_6b.get("error"),
                model_observations=_iso_mo(res_6b),
                isolated_marker=iso_marker_6b,
            )

        assert journal._processes() == []
        assert not real_active_json.exists()
        passed(
            "isolated_unknown_boundaries",
            exit0_id=oid_6a,
            exit0_status=res_6a["status"],
            exit0_exit_code=res_6a["exit_code"],
            exit0_marker_id=iso_marker_6a["operation_id"],
            blocked_id=oid_6a_dup,
            blocked_status=res_6a_dup["status"],
            timeout_id=oid_6b,
            timeout_status=res_6b["status"],
            timeout_marker_id=iso_marker_6b["operation_id"],
        )

        # 5. Busy NX process gate -> REJECTED (launch ugraf.exe cleanly via nx_ensure_ready)
        attempts = max(20, int(math.ceil(args.timeout / 1.5)))
        ready_resp = None
        for _ in range(attempts):
            ready = read("nx_ensure_ready")
            if ready.get("ready"):
                ready_resp = ready
                break
            assert ready.get("state") == "STARTING", _redact_profile(ready)
            time.sleep(1.5)
        assert ready_resp is not None, "nx_ensure_ready timed out"
        bridge_started = True

        st_busy = read("nx_bridge_status")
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

        obs_5 = runtime_dir / "obs-case5"
        obs_5.mkdir(parents=True, exist_ok=True)
        oid_5 = next_oid("c5-busy")
        err, sub_5 = client.call(
            "nx_run_journal",
            {
                "operation_id": oid_5,
                "language": "python",
                "script_content": "print('should_not_run')\n",
                "args": [],
                "observation_root": str(obs_5),
                "timeout_seconds": 30,
            },
        )
        assert not err, safe_err_summary("case5-submit", sub_5)
        res_5 = _poll_journal(client, oid_5, args.timeout)
        assert res_5.get("status") == "REJECTED", _redact_profile(res_5)
        assert res_5.get("dispatched") is False, _redact_profile(res_5)
        _wait_marker_absent(real_active_json, oid_5)
        procs_5 = res_5.get("processes") or []
        assert any(
            isinstance(p, dict)
            and str(p.get("name", "")).lower() == "ugraf.exe"
            and p.get("pid") == st_busy["pid"]
            for p in procs_5
        ), _redact_profile(res_5)

        st_end = read("nx_bridge_status")
        last_bridge_status = st_end
        assert st_end.get("pid") == st_busy["pid"], _redact_profile(st_end)
        assert st_end.get("session_epoch") == st_busy["session_epoch"], _redact_profile(st_end)
        assert st_end.get("load_instance_id") == st_busy["load_instance_id"], _redact_profile(st_end)
        assert st_end.get("ownership_state") == "HUMAN_OWNED", _redact_profile(st_end)
        assert st_end.get("writes_halted") is False, _redact_profile(st_end)
        assert st_end.get("active_operations") == 0, _redact_profile(st_end)
        summary["halted"] = bool(st_end.get("writes_halted"))
        passed(
            "busy_nx_process_gate_rejected",
            operation_id=oid_5,
            journal_status=res_5["status"],
            dispatched=res_5["dispatched"],
            pid=st_busy["pid"],
            session_epoch=st_busy["session_epoch"],
            load_instance_id=st_busy["load_instance_id"],
        )

        assert tuple(c["case"] for c in summary["cases"]) == EXPECTED_CASES
        summary["verdict"] = "V5_P8_T46_LIVE_PASS"
    except Exception as exc:
        if summary["halted"] is None and bridge_started:
            try:
                st_err = read("nx_bridge_status")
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
        client.close()

    assert summary["halted"] is False and summary.get("verdict") == "V5_P8_T46_LIVE_PASS"
    assert not real_active_json.exists()
    check_paths = [events_path, summary_path, identity_path]
    stage_prov = evidence_dir / "stage-provenance.json"
    if stage_prov.is_file():
        check_paths.append(stage_prov)
    leak_count = _assert_no_leaks(check_paths, loads_unique)
    assert leak_count == 0, f"LEAK_COUNT={leak_count}"
    print("V5_P8_T46_LIVE_PASS")


if __name__ == "__main__":
    main()
