"""V5 P4 T32 UG11 live F15 Solid Boolean (nx_prepare_boolean) acceptance via STDIO."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import re
import time
import uuid

from v5_p3_t20_live import McpClient
from v5_p3_t22_t23_live import _num_close


CORE_BOOLEAN_CHECKS = (
    "boolean_definition",
    "model_preservation",
    "body_effect",
    "geometry",
    "bodies",
    "history",
    "support_associations",
)
SAVE_COPY_CHECKS = ("expression", "geometry", "history", "associations")
REDACTED_SECRET_KEYS = {"ownership_id", "new_ownership_id"}
_OWNERSHIP_QUOTED_RE = re.compile(
    r"""((?:\\?['"])?(?:new_)?ownership_id(?:\\?['"])?\s*[:=]\s*\\?['"])(?:[^'"\\]|\\[^'"])*(\\?['"])""",
    re.IGNORECASE,
)
_OWNERSHIP_BARE_RE = re.compile(
    r"""((?:\\?['"])?(?:new_)?ownership_id(?:\\?['"])?\s*[:=][ \t]*)(?!\\?['"]|<redacted>)(?:Bearer[ \t]+)?[^\s,'")}\]]+""",
    re.IGNORECASE,
)
_OWNERSHIP_CLI_FLAG_RE = re.compile(
    r"""((?<!\w)--?(?:new[_-])?ownership[_-]id[ \t]+)(?!<redacted>)(?:Bearer[ \t]+)?(?:\\?['"](?:[^'"\\]|\\[^'"])*\\?['"]|[^\s,'")}\]]+)""",
    re.IGNORECASE,
)
_AUTH_BEARER_RE = re.compile(
    r"""((?:\\?['"])?authorization(?:\\?['"])?\s*[:=][ \t]*)(?:\\?['"][ \t]*Bearer[ \t]+(?:[^'"\\]|\\[^'"])*\\?['"]|Bearer[ \t]+(?:\\?['"](?:[^'"\\]|\\[^'"])*\\?['"]|[^\s,'")}\]]+))""",
    re.IGNORECASE,
)
_TOKEN_KV_QUOTED_RE = re.compile(
    r"""(?:\\?['"])?[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*(?:\\?['"])?\s*[:=][ \t]*(?:Bearer[ \t]+)?\\?['"](?:[^'"\\]|\\[^'"])*\\?['"]""",
    re.IGNORECASE,
)
_TOKEN_KV_BARE_RE = re.compile(
    r"""(?:(?:\\?['"])[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*(?:\\?['"])|(?<!\w)(?:--?)?[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*)\s*[:=][ \t]*(?:Bearer[ \t]+)?[^\s,'")}\]]+""",
    re.IGNORECASE,
)
_TOKEN_CLI_FLAG_RE = re.compile(
    r"""(?<!\w)--?[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*[ \t]+(?:Bearer[ \t]+)?(?:\\?['"](?:[^'"\\]|\\[^'"])*\\?['"]|[^\s,'")}\]]+)""",
    re.IGNORECASE,
)


def _redact_text(text: str) -> str:
    out = _OWNERSHIP_QUOTED_RE.sub(r"\1<redacted>\2", text)
    out = _OWNERSHIP_BARE_RE.sub(r"\1<redacted>", out)
    out = _OWNERSHIP_CLI_FLAG_RE.sub(r"\1<redacted>", out)
    out = _AUTH_BEARER_RE.sub(r"\1<redacted>", out)
    out = _TOKEN_KV_QUOTED_RE.sub("<redacted_secret>=<redacted>", out)
    out = _TOKEN_KV_BARE_RE.sub("<redacted_secret>=<redacted>", out)
    out = _TOKEN_CLI_FLAG_RE.sub("<redacted_secret>=<redacted>", out)
    return out


def redact_safe(value):
    """Redact all ownership_id and token-like secrets before persisting logs/summaries."""
    if isinstance(value, dict):
        out = {}
        for k, v in value.items():
            kl = str(k).lower()
            if "token" in kl:
                out["<redacted_secret>"] = "<redacted>"
            elif kl in REDACTED_SECRET_KEYS or "ownership_id" in kl or kl == "authorization":
                out[k] = "<redacted>"
            else:
                out[k] = redact_safe(v)
        return out
    if isinstance(value, list):
        return [redact_safe(item) for item in value]
    if isinstance(value, tuple):
        return [redact_safe(item) for item in value]
    if isinstance(value, str):
        return _redact_text(value)
    return value


def extract_nx_error_code(res: dict, body: dict) -> str | None:
    ev = res.get("evidence") if isinstance(res.get("evidence"), dict) else {}
    diag = res.get("operation_diagnostics") if isinstance(res.get("operation_diagnostics"), dict) else {}
    for candidate in (
        res.get("nx_error_code"),
        ev.get("nx_error_code"),
        diag.get("nx_error_code"),
        (body.get("error") or {}).get("nx_error_code") if isinstance(body.get("error"), dict) else None,
    ):
        if candidate is not None and not isinstance(candidate, bool):
            text = str(candidate).strip()
            if text:
                return text
    return None


def extract_error_codes(code: str | None, res: dict, body: dict) -> set[str]:
    codes: set[str] = set()
    ev = res.get("evidence") if isinstance(res.get("evidence"), dict) else {}
    for candidate in (
        code,
        res.get("model_error_code"),
        res.get("operation_exception_code"),
        ev.get("model_error_code"),
        ev.get("operation_exception_code"),
        (body.get("error") or {}).get("code") if isinstance(body.get("error"), dict) else None,
    ):
        if isinstance(candidate, str) and candidate:
            codes.add(candidate)
    return codes


def _extract_failure_diagnostics(res, record, err_obj) -> dict:
    diag = {}
    if isinstance(err_obj, dict):
        if err_obj.get("message"):
            diag["error_message"] = err_obj.get("message")
        if err_obj.get("details") is not None:
            diag["error_details"] = err_obj.get("details")
    for src in (res, record):
        if not isinstance(src, dict):
            continue
        for key in (
            "model_error_code",
            "operation_exception_code",
            "details",
            "evidence",
            "failure_evidence",
            "operation_diagnostics",
        ):
            if key not in diag and src.get(key) is not None:
                diag[key] = src.get(key)
        checks = src.get("checks")
        if "failed_checks" not in diag and isinstance(checks, dict):
            failed = {
                k: v for k, v in checks.items()
                if not (isinstance(v, dict) and v.get("status") == "VERIFIED")
            }
            if failed:
                diag["failed_checks"] = failed
    return diag


def safe_err_summary(label: str, body) -> dict:
    if not isinstance(body, dict):
        return {"label": label, "value": redact_safe(body)}
    record = body.get("operation") if isinstance(body.get("operation"), dict) else body
    res = record.get("result") if isinstance(record.get("result"), dict) else body
    err_obj = body.get("error") or (record.get("error") if isinstance(record, dict) else None)
    err_code = err_obj.get("code") if isinstance(err_obj, dict) else body.get("error_code")
    out = {
        "label": label,
        "operation_id": body.get("operation_id") or (record.get("operation_id") if isinstance(record, dict) else None),
        "state": body.get("state") or (record.get("state") if isinstance(record, dict) else None),
        "error_code": err_code,
        "mutation_state": res.get("mutation_state") if isinstance(res, dict) else None,
        "nx_error_code": extract_nx_error_code(res if isinstance(res, dict) else {}, body),
        "operation_phase": res.get("operation_phase") if isinstance(res, dict) else None,
        "writes_halted": (
            body.get("writes_halted")
            if "writes_halted" in body
            else (res.get("writes_halted") if isinstance(res, dict) else None)
        ),
    }
    out.update(_extract_failure_diagnostics(res, record, err_obj))
    return redact_safe(out)


class RedactingMcpClient(McpClient):
    """McpClient subclass that redacts ownership_id and token-like secrets and supports RPC error checks."""

    def _record(self, event: str, **fields):
        payload = redact_safe({"ts": time.time(), "event": event, **fields})
        self.log.write(json.dumps(payload, ensure_ascii=False) + "\n")
        self.log.flush()

    def _send(self, payload: dict) -> dict:
        try:
            return super()._send(payload)
        except Exception as exc:
            raise RuntimeError(redact_safe(str(exc))) from None

    def call(self, name: str, arguments: dict) -> tuple[bool, dict]:
        try:
            return super().call(name, arguments)
        except Exception as exc:
            raise RuntimeError(redact_safe(str(exc))) from None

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
        self._record("rpc_error", tool=name, error=resp["error"])
        return resp["error"]


def wait_op(client: McpClient, oid: str, timeout_s: float = 60.0, interval_s: float = 0.25) -> dict:
    deadline = time.monotonic() + max(5.0, float(timeout_s))
    while time.monotonic() < deadline:
        is_err, body = client.call("nx_get_operation", {"operation_id": oid})
        if is_err:
            return body
        if body.get("state") not in {"QUEUED", "RUNNING"}:
            return body
        time.sleep(interval_s)
    raise RuntimeError(f"Timed out waiting for operation {oid}")


def resolve_mcp_json(args: argparse.Namespace) -> Path:
    if args.mcp_json:
        return Path(args.mcp_json)
    if args.install_root:
        return (
            Path(args.install_root)
            / "app"
            / "codex-marketplace"
            / "plugins"
            / "nx-sketch-mcp"
            / "mcp.json"
        )
    raise ValueError("Either --mcp-json or --install-root must be provided")


_TOPO_JID_TRIPLE_RE = re.compile(
    r"\(([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?[0-9]+)?),"
    r"([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?[0-9]+)?),"
    r"([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?[0-9]+)?)\)"
)


def _normalize_topo_jid(text: str) -> str:
    if "{" not in text or "}" not in text:
        return text
    open_idx = text.find("{")
    close_idx = text.rfind("}")
    if close_idx <= open_idx:
        return text
    inner = text[open_idx + 1 : close_idx]

    def _round_triple(match: re.Match) -> str:
        vals = [round(float(match.group(i)), 5) for i in (1, 2, 3)]
        vals = [0.0 if v == 0.0 else v for v in vals]
        return f"({vals[0]:.5f},{vals[1]:.5f},{vals[2]:.5f})"

    return text[: open_idx + 1] + _TOPO_JID_TRIPLE_RE.sub(_round_triple, inner) + text[close_idx:]


def strip_session_tags(value):
    if isinstance(value, dict):
        out = {k: strip_session_tags(v) for k, v in value.items() if k != "tag"}
        if isinstance(out.get("faces"), list) and "is_solid" in out:
            out["faces"] = sorted(
                out["faces"],
                key=lambda f: (
                    str(f.get("journal_id", "")),
                    str(f.get("face_type", "")),
                )
                if isinstance(f, dict)
                else ("", ""),
            )
        if isinstance(out.get("edges"), list) and "is_solid" in out:
            out["edges"] = sorted(
                out["edges"],
                key=lambda e: (
                    str(e.get("journal_id", "")),
                    str(e.get("edge_type", "")),
                )
                if isinstance(e, dict)
                else ("", ""),
            )
        if isinstance(out.get("edge_ids"), list) and "is_solid" in out:
            out["edge_ids"] = sorted(str(eid) for eid in out["edge_ids"])
        return out
    if isinstance(value, list):
        return [strip_session_tags(item) for item in value]
    if isinstance(value, str) and (value.startswith("FACE ") or value.startswith("EDGE ")):
        return _normalize_topo_jid(value)
    return value


def body_by_id(part_snap: dict, body_jid: str) -> dict:
    hits = [b for b in part_snap["bodies"] if b.get("journal_id") == body_jid]
    assert len(hits) == 1, (body_jid, [b.get("journal_id") for b in part_snap["bodies"]])
    return hits[0]


def assert_body_absent(part_snap: dict, body_jid: str, label: str) -> None:
    hits = [b for b in part_snap["bodies"] if b.get("journal_id") == body_jid]
    assert len(hits) == 0, (label, "expected consumed body to disappear", body_jid)


def body_bbox(rec: dict) -> list[float]:
    raw = rec.get("bbox_mm")
    if raw is None:
        raw = rec.get("wcs_box_enclosure_absolute_mm")
    assert isinstance(raw, list) and len(raw) == 6, redact_safe(rec)
    return [float(x) for x in raw]


def assert_bbox_close(actual, expected: list[float], label: str, tol: float = 1e-2) -> None:
    assert isinstance(actual, list) and len(actual) == 6, (label, actual)
    for idx, (a, e) in enumerate(zip(actual, expected)):
        assert abs(float(a) - float(e)) <= tol, (label, idx, actual, expected)


def assert_vol_close(actual, expected: float, label: str, tol: float | None = None) -> None:
    assert actual is not None and not isinstance(actual, bool), (label, actual)
    val = float(actual)
    limit = tol if tol is not None else max(0.05, abs(expected) * 1e-4)
    assert math.isfinite(val) and abs(val - expected) <= limit, (label, val, expected, limit)


def assert_checks_verified(
    checks: dict,
    label: str,
    required: tuple[str, ...] = CORE_BOOLEAN_CHECKS,
) -> dict[str, str]:
    assert isinstance(checks, dict) and checks, (label, redact_safe(checks))
    statuses: dict[str, str] = {}
    for name in required:
        item = checks.get(name)
        assert isinstance(item, dict) and item.get("status") == "VERIFIED", (label, name, redact_safe(item))
    for name, item in checks.items():
        assert isinstance(item, dict) and item.get("status") == "VERIFIED", (label, name, redact_safe(item))
        statuses[name] = item["status"]
    return statuses


def ver_evidence(ver_res: dict) -> dict:
    ev = ver_res.get("evidence")
    return ev if isinstance(ev, dict) else ver_res


def assert_bystander_preserved(part_snap: dict, bystander_id: str, label: str) -> None:
    b = body_by_id(part_snap, bystander_id)
    assert b["is_solid"] is True, (label, b.get("journal_id"), b.get("is_solid"))
    assert_vol_close(b["volume_mm3"], 1728.0, f"{label}-bystander-vol", tol=0.05)
    assert_bbox_close(body_bbox(b), [100.0, 1000.0, 0.0, 112.0, 1012.0, 12.0], f"{label}-bystander-bbox", tol=1e-3)
    assert len(b.get("faces") or []) == 6, (label, len(b.get("faces") or []))
    assert len(b.get("edges") or []) == 12, (label, len(b.get("edges") or []))


def assert_boolean_result(
    exec_res: dict,
    ver_res: dict,
    *,
    operation: str,
    retain_tools: bool,
    target_body_id: str,
    tool_body_ids: list[str],
    expected_output_count: int,
    expected_total_volume_mm3: float,
    label: str,
) -> tuple[list[str], float]:
    fid = exec_res.get("feature_id")
    assert isinstance(fid, str) and fid.strip(), (label, fid)
    assert exec_res.get("operation") == operation, (label, exec_res.get("operation"))
    assert exec_res.get("retain_tools") is retain_tools, (label, exec_res.get("retain_tools"))
    assert exec_res.get("target_body_id") == target_body_id, (label, exec_res.get("target_body_id"))
    assert list(exec_res.get("tool_body_ids") or []) == list(tool_body_ids), (
        label,
        exec_res.get("tool_body_ids"),
        tool_body_ids,
    )

    body_ids = list(exec_res.get("body_ids") or [])
    bodies = list(exec_res.get("bodies") or [])
    assert len(body_ids) == expected_output_count, (label, body_ids, expected_output_count)
    assert len(set(body_ids)) == expected_output_count, (label, body_ids)
    assert len(bodies) == expected_output_count, (label, len(bodies), expected_output_count)
    if expected_output_count == 1:
        assert exec_res.get("body_id") == body_ids[0], (label, exec_res.get("body_id"), body_ids)
    else:
        assert exec_res.get("body_id") is None, (label, exec_res.get("body_id"))

    for rec in bodies:
        assert rec.get("is_solid") is True, (label, redact_safe(rec))
    exec_total_vol = sum(float(rec["volume_mm3"]) for rec in bodies)
    assert_vol_close(exec_total_vol, expected_total_volume_mm3, f"{label}-exec-vol")

    native_def = exec_res.get("native_definition") or {}
    assert native_def.get("operation") == operation, (label, redact_safe(native_def))
    assert native_def.get("retain_tools") is retain_tools, (label, redact_safe(native_def))
    assert native_def.get("retain_target") is False, (label, redact_safe(native_def))
    assert native_def.get("copy_targets") is False, (label, redact_safe(native_def))
    assert native_def.get("copy_tools") is retain_tools, (label, redact_safe(native_def))

    rg_bodies = (exec_res.get("result_geometry") or {}).get("bodies") or []
    assert len(rg_bodies) == expected_output_count, (label, len(rg_bodies))
    for rg in rg_bodies:
        assert rg.get("consistency_fault_count") == 0, (label, redact_safe(rg))

    body_effect = exec_res.get("body_effect") or {}
    if "result_volume_mm3" in body_effect:
        assert_vol_close(body_effect["result_volume_mm3"], expected_total_volume_mm3, f"{label}-effect-vol")

    ver_ev = ver_evidence(ver_res)
    ver_bodies = list(ver_ev.get("bodies") or [])
    if ver_bodies:
        assert len(ver_bodies) == expected_output_count, (label, len(ver_bodies))
        ver_total_vol = sum(float(rec["volume_mm3"]) for rec in ver_bodies)
        assert_vol_close(ver_total_vol, expected_total_volume_mm3, f"{label}-ver-vol")

    return body_ids, exec_total_vol


def assert_part_state_restored(before: dict, after: dict, label: str) -> None:
    assert len(before["bodies"]) == len(after["bodies"]), (label, len(before["bodies"]), len(after["bodies"]))
    assert _num_close(
        strip_session_tags(before["bodies"]),
        strip_session_tags(after["bodies"]),
        1e-4,
    ), (label, "bodies differ after rollback")
    assert len(before["features"]) == len(after["features"]), (
        label,
        len(before["features"]),
        len(after["features"]),
    )
    assert _num_close(
        strip_session_tags(before["features"]),
        strip_session_tags(after["features"]),
        1e-6,
    ), (label, "features differ after rollback")
    assert len(before["expressions"]) == len(after["expressions"]), (
        label,
        len(before["expressions"]),
        len(after["expressions"]),
    )
    assert _num_close(
        strip_session_tags(before["expressions"]),
        strip_session_tags(after["expressions"]),
        1e-6,
    ), (label, "expressions differ after rollback")
    assert len(before["sketches"]) == len(after["sketches"]), (
        label,
        len(before["sketches"]),
        len(after["sketches"]),
    )
    assert _num_close(
        strip_session_tags(before["sketches"]),
        strip_session_tags(after["sketches"]),
        1e-6,
    ), (label, "sketches differ after rollback")
    assert before.get("curve_ids") == after.get("curve_ids"), (
        label,
        "curve_ids differ after rollback",
        len(before.get("curve_ids") or []),
        len(after.get("curve_ids") or []),
    )
    before_mod = (before.get("read_effects") or {}).get("is_modified_after_read")
    after_mod = (after.get("read_effects") or {}).get("is_modified_after_read")
    assert before_mod == after_mod, (label, "is_modified differs after rollback", before_mod, after_mod)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--mcp-json")
    parser.add_argument("--install-root")
    parser.add_argument("--part-path", "--part", dest="part_path", required=True)
    parser.add_argument("--fixture-json", "--fixture-evidence", dest="fixture_json")
    parser.add_argument("--output-dir")
    parser.add_argument("--save-part")
    parser.add_argument("--evidence-dir")
    parser.add_argument("--events-path")
    parser.add_argument("--summary-path")
    parser.add_argument("--bootstrap-only", action="store_true")
    parser.add_argument("--timeout", type=float, default=60.0)
    parser.add_argument("--pid", type=int)
    parser.add_argument("--session-epoch")
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError("T32 acceptance requires Python assertions enabled")

    mcp_json_path = resolve_mcp_json(args)
    ev_dir_opt = Path(args.evidence_dir) if args.evidence_dir else None

    if args.bootstrap_only:
        if args.events_path:
            ep = Path(args.events_path)
            events_path = ep.with_name("bootstrap.jsonl") if ep.name.lower() == "events.jsonl" else ep
        elif ev_dir_opt is not None:
            events_path = ev_dir_opt / "bootstrap.jsonl"
        elif args.summary_path:
            events_path = Path(args.summary_path).parent / "bootstrap.jsonl"
        else:
            events_path = Path("bootstrap.jsonl")
        summary_path = Path(args.summary_path) if args.summary_path else (events_path.parent / "summary.json")
    else:
        if args.events_path:
            events_path = Path(args.events_path)
        elif ev_dir_opt is not None:
            events_path = ev_dir_opt / "events.jsonl"
        elif args.summary_path:
            events_path = Path(args.summary_path).parent / "events.jsonl"
        else:
            raise ValueError("--events-path or --evidence-dir is required unless --bootstrap-only is specified")
        if args.summary_path:
            summary_path = Path(args.summary_path)
        elif ev_dir_opt is not None:
            summary_path = ev_dir_opt / "summary.json"
        else:
            summary_path = events_path.parent / "summary.json"

    events_path.parent.mkdir(parents=True, exist_ok=True)
    summary_path.parent.mkdir(parents=True, exist_ok=True)
    identity_path = (ev_dir_opt if ev_dir_opt is not None else events_path.parent) / "bridge-identity.json"

    save_path: Path | None = None
    postreopen_save_path: Path | None = None
    if not args.bootstrap_only:
        if args.save_part:
            save_path = Path(args.save_part)
        elif args.output_dir:
            save_path = Path(args.output_dir) / "T32-Boolean-final.prt"
        else:
            raise ValueError("--output-dir or --save-part is required unless --bootstrap-only is specified")
        postreopen_save_path = save_path.with_name(f"{save_path.stem}-postreopen{save_path.suffix}")
        assert not save_path.exists(), f"save-part already exists: {save_path}"
        assert not postreopen_save_path.exists(), f"postreopen save-part already exists: {postreopen_save_path}"

    reg = json.loads(mcp_json_path.read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    client = RedactingMcpClient([reg["command"], *reg["args"]], events_path)
    summary: dict = {
        "pid": args.pid,
        "session_epoch": args.session_epoch,
        "cases": [],
        "halted": False,
        "reopen_verified": False,
        "verdict": "INCOMPLETE",
    }
    creds: dict = {}
    test_failed = False

    def read(name: str, **fields) -> dict:
        err, body = client.call(name, fields)
        assert not err, safe_err_summary(name, body)
        return body

    def inspect_sk(sid: str) -> dict:
        return read("nx_inspect_sketch", **creds, sketch_id=sid)["sketch"]

    def assert_safe_bridge(label: str, oid: str) -> dict:
        st = read("nx_bridge_status")
        if st["writes_halted"] or st["active_operations"]:
            summary["halted"] = True
            raise RuntimeError((
                "Unsafe bridge state",
                label,
                oid,
                safe_err_summary(label, st),
                {"active_operations": st.get("active_operations")},
            ))
        return st

    def apply_rotated_creds(res_payload: dict) -> None:
        if not isinstance(res_payload, dict):
            return
        new_oid = res_payload.get("new_ownership_id")
        new_epoch = res_payload.get("new_binding_epoch")
        if isinstance(new_oid, str) and new_oid and isinstance(new_epoch, int) and not isinstance(new_epoch, bool):
            creds.clear()
            creds["ownership_id"] = new_oid
            creds["binding_epoch"] = new_epoch

    def operation(
        name: str,
        label: str,
        *,
        failure: str | None = None,
        allow_any_failure: bool = False,
        on_completed=None,
        **fields,
    ):
        oid = f"v5p4t32-{label}-{uuid.uuid4().hex[:12]}"
        summary["in_flight"] = oid
        err, body = client.call(name, dict(creds, operation_id=oid, **fields))
        if body.get("state") in {"QUEUED", "RUNNING"}:
            body = wait_op(client, oid, timeout_s=args.timeout)
        record = body.get("operation") or body
        res = record.get("result") or {}
        if on_completed is not None:
            on_completed(res)
        code = (body.get("error") or record.get("error") or {}).get("code")
        expect_fail = failure is not None or allow_any_failure
        if (
            body.get("outcome_unknown")
            or body.get("state") in {"UNKNOWN", "UNKNOWN_FROZEN"}
            or record.get("writes_halted")
            or res.get("writes_halted")
            or (body.get("state") not in {"SUCCEEDED", "FAILED"} and not (err and expect_fail))
        ):
            summary["unknown_detail"] = {"label": label, "oid": oid, "state": body.get("state"), "code": code}
            raise RuntimeError(("Unexpected outcome", safe_err_summary(label, body)))
        del summary["in_flight"]
        assert_safe_bridge(label, oid)
        if expect_fail:
            assert err or body.get("state") == "FAILED", safe_err_summary(label, body)
            if failure is not None:
                assert code == failure, (failure, safe_err_summary(label, body))
            return oid, code, res, body, record
        if err or body.get("state") != "SUCCEEDED":
            err_obj = body.get("error") or record.get("error") or {}
            failure_info = {
                "label": label,
                "operation_id": oid,
                "code": code,
                "state": body.get("state"),
                "mutation_state": res.get("mutation_state"),
                "nx_error_code": extract_nx_error_code(res, body),
                "operation_phase": res.get("operation_phase"),
                "message": err_obj.get("message") if isinstance(err_obj, dict) else None,
            }
            failure_info.update(_extract_failure_diagnostics(res, record, err_obj))
            summary["failure"] = redact_safe(failure_info)
            raise AssertionError(safe_err_summary(label, body))
        return oid, res, body, record

    def execute_and_verify(
        label: str,
        plan_id: str,
        prev_revision: str,
        required_checks: tuple[str, ...] = CORE_BOOLEAN_CHECKS,
    ) -> dict:
        exec_oid, exec_res, _, _ = operation("nx_execute_plan", f"{label}-exec", plan_id=plan_id)
        assert exec_res.get("mutation_state") == "APPLIED", safe_err_summary(f"{label}-exec", exec_res)
        new_rev = exec_res["revision_id"]
        assert new_rev != prev_revision, (label, prev_revision, new_rev)
        ver_oid, ver_res, _, _ = operation(
            "nx_verify_part", f"{label}-verify", execute_operation_id=exec_oid
        )
        assert ver_res.get("verified") is True, safe_err_summary(f"{label}-verify", ver_res)
        checks = assert_checks_verified(ver_res.get("checks"), f"{label}-verify", required=required_checks)
        return {
            "plan_id": plan_id,
            "execute_op": exec_oid,
            "verify_op": ver_oid,
            "exec_res": exec_res,
            "ver_res": ver_res,
            "ver_ev": ver_evidence(ver_res),
            "checks": checks,
            "revision_id": ver_res.get("revision_id") or new_rev,
        }

    def apply_boolean(
        label: str,
        *,
        revision_id: str,
        operation_name: str,
        target_body_id: str,
        tool_body_ids: list[str],
        retain_tools: bool,
    ) -> dict:
        prep_oid, prep_res, _, _ = operation(
            "nx_prepare_boolean",
            f"{label}-prep",
            revision_id=revision_id,
            operation=operation_name,
            target_body_id=target_body_id,
            tool_body_ids=tool_body_ids,
            retain_tools=retain_tools,
        )
        plan_view = prep_res.get("plan") or prep_res
        plan_id = plan_view.get("plan_id") or prep_res["plan_id"]
        run = execute_and_verify(label, plan_id, revision_id, required_checks=CORE_BOOLEAN_CHECKS)
        run["prepare_op"] = prep_oid
        run["plan_view"] = plan_view
        return run

    def assert_capabilities_t32(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_adapter_scope"] == "ug11_direct", redact_safe(caps)
        assert caps["model_write_enabled"] is expected_write, redact_safe(caps)
        assert caps["model_boolean_adapter_available"] is True, redact_safe(caps)
        assert caps["model_boolean_write_enabled"] is expected_write, redact_safe(caps)
        assert "operation.prepare_boolean" in caps["available_operations"], redact_safe(caps["available_operations"])
        native = caps.get("model_native_geometry_support") or {}
        assert "operation.prepare_boolean" in (native.get("prepare_operations") or []), redact_safe(native)
        bool_cap = native.get("boolean") or {}
        assert (bool_cap.get("prepare_operation") or bool_cap.get("operation")) == "operation.prepare_boolean", redact_safe(bool_cap)
        assert bool_cap.get("adapter_available") is True, redact_safe(bool_cap)
        assert bool_cap.get("write_enabled") is expected_write, redact_safe(bool_cap)
        assert {"unite", "subtract", "intersect"} <= set(bool_cap.get("operations") or []), redact_safe(bool_cap)

    try:
        client.initialize()
        if args.bootstrap_only:
            attempts = max(20, int(math.ceil(args.timeout / 1.5)))
            for _ in range(attempts):
                ready = read("nx_ensure_ready")
                if ready.get("ready"):
                    st = read("nx_bridge_status")
                    ident = {
                        k: st[k]
                        for k in ("pid", "session_epoch", "load_instance_id", "ownership_state", "model_adapter_scope")
                    }
                    identity_path.write_text(json.dumps(ident, indent=2), encoding="utf-8")
                    return
                assert ready.get("state") == "STARTING", redact_safe(ready)
                time.sleep(1.5)
            raise RuntimeError("nx_ensure_ready timed out")

        assert save_path is not None and postreopen_save_path is not None
        fixture_path = Path(args.fixture_json) if args.fixture_json else (summary_path.parent / "fixture.json")
        fixture = json.loads(fixture_path.read_text(encoding="utf-8-sig"))
        assert isinstance(fixture.get("build"), str) and fixture["build"].strip(), fixture.get("build")
        assert fixture["modified_after_save"] is False

        def b_id(key: str) -> str:
            return fixture["bodies"][key]["body_journal_id"]

        def sk_id(key: str) -> str:
            return fixture["sketches"][key]["sketch_journal_id"]

        bystander_id = b_id("bystander_solid")
        neg_sheet_id = b_id("neg_sheet")

        # === Group 1: Pre/Post-Takeover Capabilities & Clean-Part Readback + Preview ===
        st_pre = read("nx_bridge_status")
        assert st_pre["pid"] == args.pid and st_pre["session_epoch"] == args.session_epoch
        assert st_pre["ownership_state"] == "HUMAN_OWNED"
        assert st_pre["writes_halted"] is False
        assert st_pre["model_adapter_scope"] == "ug11_direct"
        assert st_pre["model_boolean_adapter_available"] is True
        assert st_pre["model_boolean_write_enabled"] is False
        summary["model_adapter_scope"] = st_pre["model_adapter_scope"]
        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t32(caps_pre, "HUMAN_OWNED", False)
        assert caps_pre["model_save_copy_enabled"] is False

        takeover = read(
            "nx_takeover",
            expected_pid=args.pid,
            expected_session_epoch=args.session_epoch,
            expected_part_path=args.part_path,
            artifact_scope="saved_independent_copy",
            authorize=True,
        )
        creds = {k: takeover[k] for k in ("ownership_id", "binding_epoch")}

        st_post = read("nx_bridge_status")
        assert st_post["ownership_state"] == "AI_OWNED"
        assert st_post["writes_halted"] is False
        assert st_post["model_boolean_adapter_available"] is True
        assert st_post["model_boolean_write_enabled"] is True
        caps_post = read("nx_get_capabilities")
        assert_capabilities_t32(caps_post, "AI_OWNED", True)
        assert caps_post["model_save_copy_enabled"] is True
        summary["cases"].append({"case": "1a-capabilities-pre-post-takeover", "status": "PASS"})

        part0 = read("nx_inspect_part", **creds)
        assert part0["read_effects"]["is_modified_before_read"] is False
        assert part0["read_effects"]["is_modified_after_read"] is False
        initial_revision = part0["revision_id"]
        revision = initial_revision

        assert len(part0["bodies"]) == len(fixture["bodies"]) == 46, len(part0["bodies"])
        for b_key, b_rec in fixture["bodies"].items():
            live_b = body_by_id(part0, b_rec["body_journal_id"])
            assert live_b["is_solid"] is b_rec["is_solid"], (b_key, live_b.get("is_solid"), b_rec["is_solid"])
            if b_rec["is_solid"]:
                assert_vol_close(live_b["volume_mm3"], float(b_rec["expected_volume_mm3"]), f"g1-{b_key}-vol", tol=0.05)
            else:
                assert live_b.get("volume_mm3") is None, (b_key, live_b.get("volume_mm3"))
            assert_bbox_close(body_bbox(live_b), b_rec["bbox_mm"], f"g1-{b_key}-bbox", tol=1e-3)

        m4_sk0 = inspect_sk(sk_id("m4_face_sketch"))
        m4_sup0 = m4_sk0.get("support_association") or {}
        assert m4_sup0.get("support_kind") == "FACE_SELECTOR", redact_safe(m4_sup0)
        assert m4_sup0.get("native") is True, redact_safe(m4_sup0)
        assert m4_sup0.get("selector_unique") is True, redact_safe(m4_sup0)
        assert m4_sup0.get("current_face_matches") is True, redact_safe(m4_sup0)
        assert m4_sup0.get("in_face_domain") is True, redact_safe(m4_sup0)
        assert m4_sup0.get("support_body_id") == b_id("m4_base_body"), redact_safe(m4_sup0)

        m4_dual_sk0 = inspect_sk(sk_id("m4_dual_face_sketch"))
        m4_dual_sup0 = m4_dual_sk0.get("support_association") or {}
        assert m4_dual_sup0.get("support_kind") == "FACE_SELECTOR", redact_safe(m4_dual_sup0)
        assert m4_dual_sup0.get("native") is True, redact_safe(m4_dual_sup0)
        assert m4_dual_sup0.get("selector_unique") is True, redact_safe(m4_dual_sup0)
        assert m4_dual_sup0.get("current_face_matches") is True, redact_safe(m4_dual_sup0)
        assert m4_dual_sup0.get("in_face_domain") is True, redact_safe(m4_dual_sup0)
        assert m4_dual_sup0.get("support_body_id") == b_id("m4_dual_target"), redact_safe(m4_dual_sup0)

        # Clean-part read-only preview on u_consume_target + u_consume_tool (must keep is_modified == False)
        g2a_prep_oid, g2a_prep_res, _, _ = operation(
            "nx_prepare_boolean",
            "g1-clean-preview-u-consume",
            revision_id=revision,
            operation="unite",
            target_body_id=b_id("u_consume_target"),
            tool_body_ids=[b_id("u_consume_tool")],
            retain_tools=False,
        )
        g2a_plan_view = g2a_prep_res.get("plan") or g2a_prep_res
        g2a_plan_id = g2a_plan_view.get("plan_id") or g2a_prep_res["plan_id"]
        assert g2a_plan_view["operation"] == "unite"
        assert g2a_plan_view["target_body_id"] == b_id("u_consume_target")
        assert list(g2a_plan_view["tool_body_ids"]) == [b_id("u_consume_tool")]
        assert g2a_plan_view["retain_tools"] is False

        part_after_preview = read("nx_inspect_part", **creds)
        assert part_after_preview["revision_id"] == revision
        assert part_after_preview["read_effects"]["is_modified_before_read"] is False
        assert part_after_preview["read_effects"]["is_modified_after_read"] is False
        summary["cases"].append({
            "case": "1b-clean-readback-parity-and-readonly-preview",
            "preview_op": g2a_prep_oid,
            "revision_id": revision,
            "status": "PASS",
        })

        # === Group 2: Unite (retain_tools=False, retain_tools=True, 2-tool unite) ===
        g2a = execute_and_verify("g2a-unite-consume", g2a_plan_id, revision)
        revision = g2a["revision_id"]
        g2a_body_ids, g2a_vol = assert_boolean_result(
            g2a["exec_res"], g2a["ver_res"],
            operation="unite", retain_tools=False,
            target_body_id=b_id("u_consume_target"),
            tool_body_ids=[b_id("u_consume_tool")],
            expected_output_count=1,
            expected_total_volume_mm3=12000.0,
            label="g2a-unite-consume",
        )
        assert g2a_body_ids == [b_id("u_consume_target")]
        p_g2a = read("nx_inspect_part", **creds)
        g2a_live = body_by_id(p_g2a, b_id("u_consume_target"))
        assert_vol_close(g2a_live["volume_mm3"], 12000.0, "g2a-live-vol")
        assert_bbox_close(body_bbox(g2a_live), [0.0, 0.0, 0.0, 30.0, 20.0, 20.0], "g2a-live-bbox")
        assert_body_absent(p_g2a, b_id("u_consume_tool"), "g2a-tool-consumed")
        assert_bystander_preserved(p_g2a, bystander_id, "g2a")
        summary["cases"].append({
            "case": "2a-unite-single-consume",
            "execute_op": g2a["execute_op"],
            "verify_op": g2a["verify_op"],
            "feature_id": g2a["exec_res"]["feature_id"],
            "body_id": g2a["exec_res"]["body_id"],
            "volume_mm3": g2a_vol,
            "checks": g2a["checks"],
            "status": "PASS",
        })

        g2b = apply_boolean(
            "g2b-unite-retain",
            revision_id=revision,
            operation_name="unite",
            target_body_id=b_id("u_retain_target"),
            tool_body_ids=[b_id("u_retain_tool")],
            retain_tools=True,
        )
        revision = g2b["revision_id"]
        g2b_body_ids, g2b_vol = assert_boolean_result(
            g2b["exec_res"], g2b["ver_res"],
            operation="unite", retain_tools=True,
            target_body_id=b_id("u_retain_target"),
            tool_body_ids=[b_id("u_retain_tool")],
            expected_output_count=1,
            expected_total_volume_mm3=14000.0,
            label="g2b-unite-retain",
        )
        assert g2b_body_ids == [b_id("u_retain_target")]
        p_g2b = read("nx_inspect_part", **creds)
        g2b_live = body_by_id(p_g2b, b_id("u_retain_target"))
        assert_vol_close(g2b_live["volume_mm3"], 14000.0, "g2b-live-vol")
        assert_bbox_close(body_bbox(g2b_live), [80.0, 0.0, 0.0, 115.0, 20.0, 20.0], "g2b-live-bbox")
        g2b_tool_live = body_by_id(p_g2b, b_id("u_retain_tool"))
        assert g2b_tool_live["is_solid"] is True
        assert_vol_close(g2b_tool_live["volume_mm3"], 8000.0, "g2b-retained-tool-vol")
        assert_bbox_close(body_bbox(g2b_tool_live), [95.0, 0.0, 0.0, 115.0, 20.0, 20.0], "g2b-retained-tool-bbox")
        assert_bystander_preserved(p_g2b, bystander_id, "g2b")
        summary["cases"].append({
            "case": "2b-unite-single-retain",
            "execute_op": g2b["execute_op"],
            "verify_op": g2b["verify_op"],
            "feature_id": g2b["exec_res"]["feature_id"],
            "body_id": g2b["exec_res"]["body_id"],
            "volume_mm3": g2b_vol,
            "retained_tool_volume_mm3": g2b_tool_live["volume_mm3"],
            "checks": g2b["checks"],
            "status": "PASS",
        })

        g2c = apply_boolean(
            "g2c-unite-multi",
            revision_id=revision,
            operation_name="unite",
            target_body_id=b_id("u_multi_target"),
            tool_body_ids=[b_id("u_multi_tool1"), b_id("u_multi_tool2")],
            retain_tools=False,
        )
        revision = g2c["revision_id"]
        g2c_body_ids, g2c_vol = assert_boolean_result(
            g2c["exec_res"], g2c["ver_res"],
            operation="unite", retain_tools=False,
            target_body_id=b_id("u_multi_target"),
            tool_body_ids=[b_id("u_multi_tool1"), b_id("u_multi_tool2")],
            expected_output_count=1,
            expected_total_volume_mm3=4000.0,
            label="g2c-unite-multi",
        )
        assert g2c_body_ids == [b_id("u_multi_target")]
        p_g2c = read("nx_inspect_part", **creds)
        g2c_live = body_by_id(p_g2c, b_id("u_multi_target"))
        assert_vol_close(g2c_live["volume_mm3"], 4000.0, "g2c-live-vol")
        assert_bbox_close(body_bbox(g2c_live), [-5.0, 200.0, 0.0, 35.0, 210.0, 10.0], "g2c-live-bbox")
        assert_body_absent(p_g2c, b_id("u_multi_tool1"), "g2c-tool1-consumed")
        assert_body_absent(p_g2c, b_id("u_multi_tool2"), "g2c-tool2-consumed")
        assert_bystander_preserved(p_g2c, bystander_id, "g2c")
        summary["cases"].append({
            "case": "2c-unite-two-tools-consume",
            "execute_op": g2c["execute_op"],
            "verify_op": g2c["verify_op"],
            "feature_id": g2c["exec_res"]["feature_id"],
            "body_id": g2c["exec_res"]["body_id"],
            "volume_mm3": g2c_vol,
            "checks": g2c["checks"],
            "status": "PASS",
        })

        # === Group 3: Subtract (consume, retain, 2-tool, 1->2 split) ===
        g3a = apply_boolean(
            "g3a-sub-consume",
            revision_id=revision,
            operation_name="subtract",
            target_body_id=b_id("s_consume_target"),
            tool_body_ids=[b_id("s_consume_tool")],
            retain_tools=False,
        )
        revision = g3a["revision_id"]
        g3a_body_ids, g3a_vol = assert_boolean_result(
            g3a["exec_res"], g3a["ver_res"],
            operation="subtract", retain_tools=False,
            target_body_id=b_id("s_consume_target"),
            tool_body_ids=[b_id("s_consume_tool")],
            expected_output_count=1,
            expected_total_volume_mm3=7000.0,
            label="g3a-sub-consume",
        )
        assert g3a_body_ids == [b_id("s_consume_target")]
        p_g3a = read("nx_inspect_part", **creds)
        g3a_live = body_by_id(p_g3a, b_id("s_consume_target"))
        assert_vol_close(g3a_live["volume_mm3"], 7000.0, "g3a-live-vol")
        assert_bbox_close(body_bbox(g3a_live), [0.0, 400.0, 0.0, 20.0, 420.0, 20.0], "g3a-live-bbox")
        assert_body_absent(p_g3a, b_id("s_consume_tool"), "g3a-tool-consumed")
        summary["cases"].append({
            "case": "3a-subtract-single-consume",
            "execute_op": g3a["execute_op"],
            "verify_op": g3a["verify_op"],
            "feature_id": g3a["exec_res"]["feature_id"],
            "body_id": g3a["exec_res"]["body_id"],
            "volume_mm3": g3a_vol,
            "checks": g3a["checks"],
            "status": "PASS",
        })

        g3b = apply_boolean(
            "g3b-sub-retain",
            revision_id=revision,
            operation_name="subtract",
            target_body_id=b_id("s_retain_target"),
            tool_body_ids=[b_id("s_retain_tool")],
            retain_tools=True,
        )
        revision = g3b["revision_id"]
        g3b_body_ids, g3b_vol = assert_boolean_result(
            g3b["exec_res"], g3b["ver_res"],
            operation="subtract", retain_tools=True,
            target_body_id=b_id("s_retain_target"),
            tool_body_ids=[b_id("s_retain_tool")],
            expected_output_count=1,
            expected_total_volume_mm3=6000.0,
            label="g3b-sub-retain",
        )
        assert g3b_body_ids == [b_id("s_retain_target")]
        p_g3b = read("nx_inspect_part", **creds)
        g3b_live = body_by_id(p_g3b, b_id("s_retain_target"))
        assert_vol_close(g3b_live["volume_mm3"], 6000.0, "g3b-live-vol")
        assert_bbox_close(body_bbox(g3b_live), [80.0, 400.0, 0.0, 100.0, 420.0, 20.0], "g3b-live-bbox")
        g3b_tool_live = body_by_id(p_g3b, b_id("s_retain_tool"))
        assert g3b_tool_live["is_solid"] is True
        assert_vol_close(g3b_tool_live["volume_mm3"], 2000.0, "g3b-retained-tool-vol")
        assert_bbox_close(body_bbox(g3b_tool_live), [85.0, 405.0, 0.0, 95.0, 415.0, 20.0], "g3b-retained-tool-bbox")
        summary["cases"].append({
            "case": "3b-subtract-single-retain",
            "execute_op": g3b["execute_op"],
            "verify_op": g3b["verify_op"],
            "feature_id": g3b["exec_res"]["feature_id"],
            "body_id": g3b["exec_res"]["body_id"],
            "volume_mm3": g3b_vol,
            "retained_tool_volume_mm3": g3b_tool_live["volume_mm3"],
            "checks": g3b["checks"],
            "status": "PASS",
        })

        g3c = apply_boolean(
            "g3c-sub-multi",
            revision_id=revision,
            operation_name="subtract",
            target_body_id=b_id("s_multi_target"),
            tool_body_ids=[b_id("s_multi_tool1"), b_id("s_multi_tool2")],
            retain_tools=False,
        )
        revision = g3c["revision_id"]
        g3c_body_ids, g3c_vol = assert_boolean_result(
            g3c["exec_res"], g3c["ver_res"],
            operation="subtract", retain_tools=False,
            target_body_id=b_id("s_multi_target"),
            tool_body_ids=[b_id("s_multi_tool1"), b_id("s_multi_tool2")],
            expected_output_count=1,
            expected_total_volume_mm3=3500.0,
            label="g3c-sub-multi",
        )
        assert g3c_body_ids == [b_id("s_multi_target")]
        p_g3c = read("nx_inspect_part", **creds)
        g3c_live = body_by_id(p_g3c, b_id("s_multi_target"))
        assert_vol_close(g3c_live["volume_mm3"], 3500.0, "g3c-live-vol")
        assert_bbox_close(body_bbox(g3c_live), [160.0, 400.0, 0.0, 200.0, 410.0, 10.0], "g3c-live-bbox")
        assert_body_absent(p_g3c, b_id("s_multi_tool1"), "g3c-tool1-consumed")
        assert_body_absent(p_g3c, b_id("s_multi_tool2"), "g3c-tool2-consumed")
        summary["cases"].append({
            "case": "3c-subtract-two-tools-consume",
            "execute_op": g3c["execute_op"],
            "verify_op": g3c["verify_op"],
            "feature_id": g3c["exec_res"]["feature_id"],
            "body_id": g3c["exec_res"]["body_id"],
            "volume_mm3": g3c_vol,
            "checks": g3c["checks"],
            "status": "PASS",
        })

        g3d = apply_boolean(
            "g3d-sub-split",
            revision_id=revision,
            operation_name="subtract",
            target_body_id=b_id("s_split_target"),
            tool_body_ids=[b_id("s_split_tool")],
            retain_tools=False,
        )
        revision = g3d["revision_id"]
        split_body_ids, g3d_vol = assert_boolean_result(
            g3d["exec_res"], g3d["ver_res"],
            operation="subtract", retain_tools=False,
            target_body_id=b_id("s_split_target"),
            tool_body_ids=[b_id("s_split_tool")],
            expected_output_count=2,
            expected_total_volume_mm3=2000.0,
            label="g3d-sub-split",
        )
        assert g3d["exec_res"].get("body_id") is None
        split_vols = sorted(float(b["volume_mm3"]) for b in g3d["exec_res"]["bodies"])
        assert_vol_close(split_vols[0], 1000.0, "g3d-split-0-vol")
        assert_vol_close(split_vols[1], 1000.0, "g3d-split-1-vol")
        p_g3d = read("nx_inspect_part", **creds)
        assert_body_absent(p_g3d, b_id("s_split_tool"), "g3d-tool-consumed")
        split_bboxes = sorted((body_bbox(body_by_id(p_g3d, sbid)) for sbid in split_body_ids), key=lambda bb: bb[0])
        assert_bbox_close(split_bboxes[0], [260.0, 400.0, 0.0, 270.0, 410.0, 10.0], "g3d-split-left-bbox")
        assert_bbox_close(split_bboxes[1], [280.0, 400.0, 0.0, 290.0, 410.0, 10.0], "g3d-split-right-bbox")
        assert_bystander_preserved(p_g3d, bystander_id, "g3d")
        summary["cases"].append({
            "case": "3d-subtract-split-1-to-2",
            "execute_op": g3d["execute_op"],
            "verify_op": g3d["verify_op"],
            "feature_id": g3d["exec_res"]["feature_id"],
            "body_id": g3d["exec_res"]["body_id"],
            "body_ids": split_body_ids,
            "individual_volumes_mm3": split_vols,
            "total_volume_mm3": g3d_vol,
            "checks": g3d["checks"],
            "status": "PASS",
        })

        # === Group 4: Intersect (consume, retain, and 2-tool T cap (U1 cup U2)) ===
        g4a = apply_boolean(
            "g4a-int-consume",
            revision_id=revision,
            operation_name="intersect",
            target_body_id=b_id("i_consume_target"),
            tool_body_ids=[b_id("i_consume_tool")],
            retain_tools=False,
        )
        revision = g4a["revision_id"]
        g4a_body_ids, g4a_vol = assert_boolean_result(
            g4a["exec_res"], g4a["ver_res"],
            operation="intersect", retain_tools=False,
            target_body_id=b_id("i_consume_target"),
            tool_body_ids=[b_id("i_consume_tool")],
            expected_output_count=1,
            expected_total_volume_mm3=2000.0,
            label="g4a-int-consume",
        )
        p_g4a = read("nx_inspect_part", **creds)
        g4a_live = body_by_id(p_g4a, g4a_body_ids[0])
        assert_vol_close(g4a_live["volume_mm3"], 2000.0, "g4a-live-vol")
        assert_bbox_close(body_bbox(g4a_live), [10.0, 610.0, 0.0, 20.0, 620.0, 20.0], "g4a-live-bbox")
        assert_body_absent(p_g4a, b_id("i_consume_tool"), "g4a-tool-consumed")
        summary["cases"].append({
            "case": "4a-intersect-single-consume",
            "execute_op": g4a["execute_op"],
            "verify_op": g4a["verify_op"],
            "feature_id": g4a["exec_res"]["feature_id"],
            "body_id": g4a["exec_res"]["body_id"],
            "volume_mm3": g4a_vol,
            "checks": g4a["checks"],
            "status": "PASS",
        })

        g4b = apply_boolean(
            "g4b-int-retain",
            revision_id=revision,
            operation_name="intersect",
            target_body_id=b_id("i_retain_target"),
            tool_body_ids=[b_id("i_retain_tool")],
            retain_tools=True,
        )
        revision = g4b["revision_id"]
        g4b_body_ids, g4b_vol = assert_boolean_result(
            g4b["exec_res"], g4b["ver_res"],
            operation="intersect", retain_tools=True,
            target_body_id=b_id("i_retain_target"),
            tool_body_ids=[b_id("i_retain_tool")],
            expected_output_count=1,
            expected_total_volume_mm3=1600.0,
            label="g4b-int-retain",
        )
        p_g4b = read("nx_inspect_part", **creds)
        g4b_live = body_by_id(p_g4b, g4b_body_ids[0])
        assert_vol_close(g4b_live["volume_mm3"], 1600.0, "g4b-live-vol")
        assert_bbox_close(body_bbox(g4b_live), [92.0, 610.0, 0.0, 100.0, 620.0, 20.0], "g4b-live-bbox")
        g4b_tool_live = body_by_id(p_g4b, b_id("i_retain_tool"))
        assert g4b_tool_live["is_solid"] is True
        assert_vol_close(g4b_tool_live["volume_mm3"], 4680.0, "g4b-retained-tool-vol")
        assert_bbox_close(body_bbox(g4b_tool_live), [92.0, 610.0, -2.0, 105.0, 625.0, 22.0], "g4b-retained-tool-bbox")
        summary["cases"].append({
            "case": "4b-intersect-single-retain",
            "execute_op": g4b["execute_op"],
            "verify_op": g4b["verify_op"],
            "feature_id": g4b["exec_res"]["feature_id"],
            "body_id": g4b["exec_res"]["body_id"],
            "volume_mm3": g4b_vol,
            "retained_tool_volume_mm3": g4b_tool_live["volume_mm3"],
            "checks": g4b["checks"],
            "status": "PASS",
        })

        g4c = apply_boolean(
            "g4c-int-multi-union",
            revision_id=revision,
            operation_name="intersect",
            target_body_id=b_id("i_multi_target"),
            tool_body_ids=[b_id("i_multi_tool1"), b_id("i_multi_tool2")],
            retain_tools=False,
        )
        revision = g4c["revision_id"]
        g4c_body_ids, g4c_vol = assert_boolean_result(
            g4c["exec_res"], g4c["ver_res"],
            operation="intersect", retain_tools=False,
            target_body_id=b_id("i_multi_target"),
            tool_body_ids=[b_id("i_multi_tool1"), b_id("i_multi_tool2")],
            expected_output_count=1,
            expected_total_volume_mm3=1500.0,
            label="g4c-int-multi-union",
        )
        # Strictly distinguish T cap (U1 cup U2) = 1500 mm3 from T cap U1 cap U2 = 300 mm3
        assert abs(g4c_vol - 300.0) > 500.0, g4c_vol
        p_g4c = read("nx_inspect_part", **creds)
        g4c_live = body_by_id(p_g4c, g4c_body_ids[0])
        assert_vol_close(g4c_live["volume_mm3"], 1500.0, "g4c-live-vol")
        assert_bbox_close(body_bbox(g4c_live), [160.0, 600.0, 0.0, 185.0, 606.0, 10.0], "g4c-live-bbox")
        assert_body_absent(p_g4c, b_id("i_multi_tool1"), "g4c-tool1-consumed")
        assert_body_absent(p_g4c, b_id("i_multi_tool2"), "g4c-tool2-consumed")
        assert_bystander_preserved(p_g4c, bystander_id, "g4c")
        summary["cases"].append({
            "case": "4c-intersect-two-tools-union-semantics",
            "execute_op": g4c["execute_op"],
            "verify_op": g4c["verify_op"],
            "feature_id": g4c["exec_res"]["feature_id"],
            "body_id": g4c["exec_res"]["body_id"],
            "volume_mm3": g4c_vol,
            "checks": g4c["checks"],
            "status": "PASS",
        })

        # === Group 5: Negative Rejections, Plan Lifecycle & Non-Halting Verify Mismatch ===
        rpc_invalid_cases = [
            ("invalid-op", {
                "operation": "xor", "target_body_id": b_id("rb_buried_target"),
                "tool_body_ids": [b_id("rb_buried_tool")], "retain_tools": False,
            }),
            ("empty-tools", {
                "operation": "unite", "target_body_id": b_id("rb_buried_target"),
                "tool_body_ids": [], "retain_tools": False,
            }),
            ("duplicate-tools", {
                "operation": "unite", "target_body_id": b_id("rb_buried_target"),
                "tool_body_ids": [b_id("rb_buried_tool"), b_id("rb_buried_tool")], "retain_tools": False,
            }),
            ("target-in-tools", {
                "operation": "subtract", "target_body_id": b_id("rb_buried_target"),
                "tool_body_ids": [b_id("rb_buried_target")], "retain_tools": False,
            }),
            ("missing-retain-tools", {
                "operation": "unite", "target_body_id": b_id("rb_buried_target"),
                "tool_body_ids": [b_id("rb_buried_tool")],
            }),
            ("nonbool-retain-tools", {
                "operation": "unite", "target_body_id": b_id("rb_buried_target"),
                "tool_body_ids": [b_id("rb_buried_tool")], "retain_tools": "true",
            }),
        ]
        rpc_rejected = []
        for tag, payload in rpc_invalid_cases:
            rpc_err = client.call_expect_rpc_error(
                "nx_prepare_boolean",
                dict(creds, operation_id=f"v5p4t32-g5-{tag}-{uuid.uuid4().hex[:10]}", revision_id=revision, **payload),
            )
            assert rpc_err.get("code") == -32602, (tag, redact_safe(rpc_err))
            rpc_rejected.append({"case": tag, "code": rpc_err["code"]})

        bridge_reject_cases = [
            ("sheet-as-target", "UNSUPPORTED_BODY", revision, {
                "operation": "unite", "target_body_id": neg_sheet_id,
                "tool_body_ids": [b_id("rb_buried_target")], "retain_tools": False,
            }),
            ("sheet-as-tool", "UNSUPPORTED_BODY", revision, {
                "operation": "subtract", "target_body_id": b_id("rb_buried_target"),
                "tool_body_ids": [neg_sheet_id], "retain_tools": False,
            }),
            ("missing-target-body", "BODY_NOT_FOUND", revision, {
                "operation": "unite", "target_body_id": "NONEXISTENT_T32_TARGET_99999",
                "tool_body_ids": [b_id("rb_buried_tool")], "retain_tools": False,
            }),
            ("missing-tool-body", "BODY_NOT_FOUND", revision, {
                "operation": "subtract", "target_body_id": b_id("rb_buried_target"),
                "tool_body_ids": ["NONEXISTENT_T32_TOOL_99999"], "retain_tools": False,
            }),
            ("stale-revision", "STALE_REVISION", initial_revision, {
                "operation": "unite", "target_body_id": b_id("rb_buried_target"),
                "tool_body_ids": [b_id("rb_buried_tool")], "retain_tools": False,
            }),
        ]
        bridge_rejected = []
        for tag, exp_code, req_rev, payload in bridge_reject_cases:
            rej_oid, rej_code, _, _, _ = operation(
                "nx_prepare_boolean", f"g5-{tag}", failure=exp_code, revision_id=req_rev, **payload
            )
            assert read("nx_inspect_part", **creds)["revision_id"] == revision
            bridge_rejected.append({"case": tag, "operation_id": rej_oid, "code": rej_code})

        used_oid, used_code, _, _, _ = operation(
            "nx_execute_plan", "g5-plan-already-used", plan_id=g2a_plan_id, failure="PLAN_ALREADY_USED"
        )

        # Verify mismatch on earlier Group 2 execute op (part has mutated since g2a) must fail cleanly without halting.
        vm_oid, vm_code, vm_res, vm_body, _ = operation(
            "nx_verify_part", "g5-verify-mismatch", execute_operation_id=g2a["execute_op"], allow_any_failure=True
        )
        assert vm_body.get("state") == "FAILED", safe_err_summary("g5-verify-mismatch", vm_body)
        assert not vm_body.get("outcome_unknown"), safe_err_summary("g5-verify-mismatch", vm_body)
        assert vm_res.get("verified") is False, safe_err_summary("g5-verify-mismatch", vm_res)
        assert vm_code == "PART_VERIFICATION_FAILED", safe_err_summary("g5-verify-mismatch", vm_body)
        assert read("nx_inspect_part", **creds)["revision_id"] == revision

        post_vm_oid, _, _, _ = operation(
            "nx_prepare_boolean",
            "g5-post-vm-valid-prepare",
            revision_id=revision,
            operation="unite",
            target_body_id=b_id("reopen_target"),
            tool_body_ids=[b_id("reopen_tool")],
            retain_tools=False,
        )
        summary["cases"].append({
            "case": "5-negative-rejections-plan-lifecycle-and-verify-mismatch",
            "rpc_rejected": rpc_rejected,
            "bridge_rejected": bridge_rejected,
            "plan_already_used_op": used_oid,
            "plan_already_used_code": used_code,
            "verify_mismatch_op": vm_oid,
            "verify_mismatch_code": vm_code,
            "post_verify_mismatch_prepare_op": post_vm_oid,
            "status": "PASS",
        })

        # === Group 6: Atomic Rollbacks (Zone 5) ===
        part_before_6 = read("nx_inspect_part", **creds)
        rb_summary = []
        rollback_cases = (
            ("g6a-buried-unite", "unite", b_id("rb_buried_target"), [b_id("rb_buried_tool")], False),
            ("g6b-disjoint-subtract", "subtract", b_id("rb_disjoint_target"), [b_id("rb_disjoint_tool")], False),
            ("g6c-fullcover-intersect", "intersect", b_id("rb_cover_target"), [b_id("rb_cover_tool")], False),
            ("g6d-disjoint-intersect", "intersect", b_id("rb_disjoint_target"), [b_id("rb_disjoint_tool")], False),
            ("g6e-total-subtract", "subtract", b_id("rb_cover_target"), [b_id("rb_cover_tool")], False),
            ("g6f-disjoint-unite", "unite", b_id("rb_disjoint_target"), [b_id("rb_disjoint_tool")], False),
        )
        for tag, op_name, t_id, tool_ids, retain in rollback_cases:
            pre_rb_revision = revision
            sib_prep_oid = None
            sibling_plan_id = None
            if tag == "g6a-buried-unite":
                sib_prep_oid, sib_prep_res, _, _ = operation(
                    "nx_prepare_boolean",
                    "g6a-sibling-prep",
                    revision_id=pre_rb_revision,
                    operation="unite",
                    target_body_id=b_id("reopen_target"),
                    tool_body_ids=[b_id("reopen_tool")],
                    retain_tools=False,
                )
                sibling_plan_id = (sib_prep_res.get("plan") or sib_prep_res).get("plan_id") or sib_prep_res["plan_id"]

            p_oid, p_res, _, _ = operation(
                "nx_prepare_boolean",
                f"{tag}-prep",
                revision_id=pre_rb_revision,
                operation=op_name,
                target_body_id=t_id,
                tool_body_ids=tool_ids,
                retain_tools=retain,
            )
            p_id = (p_res.get("plan") or p_res).get("plan_id") or p_res["plan_id"]
            e_oid, e_code, e_res, e_body, _ = operation(
                "nx_execute_plan", f"{tag}-exec", plan_id=p_id, allow_any_failure=True
            )
            assert e_body.get("state") == "FAILED", safe_err_summary(tag, e_body)
            assert e_res.get("mutation_state") == "ROLLED_BACK", safe_err_summary(tag, e_res)
            assert e_code == "M3_OPERATION_ROLLED_BACK", (tag, e_code, safe_err_summary(tag, e_res))
            rb_adv = e_res.get("rollback_revision_advance") or {}
            assert rb_adv.get("revision_advanced_past_prepared") is True, (tag, redact_safe(rb_adv))

            part_after_rb = read("nx_inspect_part", **creds)
            assert int(part_after_rb["revision_id"]) > int(pre_rb_revision), (
                tag,
                pre_rb_revision,
                part_after_rb["revision_id"],
            )
            assert_part_state_restored(part_before_6, part_after_rb, tag)
            revision = part_after_rb["revision_id"]

            rb_entry = {
                "case": tag,
                "prepare_op": p_oid,
                "execute_op": e_oid,
                "error_code": e_code,
                "error_codes": sorted(extract_error_codes(e_code, e_res, e_body)),
                "nx_error_code": extract_nx_error_code(e_res, e_body),
                "operation_phase": e_res.get("operation_phase"),
                "mutation_state": e_res.get("mutation_state"),
                "revision_before": pre_rb_revision,
                "revision_after": revision,
                "revision_advanced_past_prepared": rb_adv.get("revision_advanced_past_prepared"),
            }
            if tag == "g6a-buried-unite":
                replay_oid, replay_code, _, _, _ = operation(
                    "nx_execute_plan", "g6a-plan-consumed", plan_id=p_id, failure="PLAN_ALREADY_USED"
                )
                sib_oid, sib_code, sib_res, sib_body, _ = operation(
                    "nx_execute_plan", "g6a-sibling-stale", plan_id=sibling_plan_id, failure="STALE_PLAN"
                )
                assert sib_body.get("state") == "FAILED", safe_err_summary("g6a-sibling-stale", sib_body)
                assert sib_res.get("mutation_state") in {None, "UNCHANGED"}, safe_err_summary("g6a-sibling-stale", sib_res)
                assert read("nx_inspect_part", **creds)["revision_id"] == revision
                rb_entry["reused_plan_op"] = replay_oid
                rb_entry["reused_plan_code"] = replay_code
                rb_entry["sibling_prepare_op"] = sib_prep_oid
                rb_entry["sibling_stale_op"] = sib_oid
                rb_entry["sibling_stale_code"] = sib_code
            rb_summary.append(rb_entry)

        assert_bystander_preserved(read("nx_inspect_part", **creds), bystander_id, "g6")
        summary["cases"].append({
            "case": "6-atomic-rollbacks",
            "rollbacks": rb_summary,
            "status": "PASS",
        })

        # === Group 7: M4 Support Body & Parametric Sketch Interaction (Zone 7) ===
        m4_base_id = b_id("m4_base_body")
        m4_face_sk_id = sk_id("m4_face_sketch")
        m4_cut_sk_id = sk_id("m4_cut_sketch")
        m4_cut_width_cid = fixture["sketches"]["m4_cut_sketch"]["constraints"]["width_dim"]["journal_id"]

        g7a = apply_boolean(
            "g7a-m4-safe-subtract",
            revision_id=revision,
            operation_name="subtract",
            target_body_id=m4_base_id,
            tool_body_ids=[b_id("m4_safe_tool")],
            retain_tools=False,
        )
        revision = g7a["revision_id"]
        assert g7a["checks"]["support_associations"] == "VERIFIED", redact_safe(g7a["checks"])
        _, g7a_vol = assert_boolean_result(
            g7a["exec_res"], g7a["ver_res"],
            operation="subtract", retain_tools=False,
            target_body_id=m4_base_id,
            tool_body_ids=[b_id("m4_safe_tool")],
            expected_output_count=1,
            expected_total_volume_mm3=31200.0,
            label="g7a-m4-safe-subtract",
        )
        p_g7a = read("nx_inspect_part", **creds)
        assert_vol_close(body_by_id(p_g7a, m4_base_id)["volume_mm3"], 31200.0, "g7a-m4-live-vol")
        assert_body_absent(p_g7a, b_id("m4_safe_tool"), "g7a-safe-tool-consumed")
        m4_sk_after_safe = inspect_sk(m4_face_sk_id)
        m4_sup_safe = m4_sk_after_safe.get("support_association") or {}
        assert m4_sup_safe.get("support_kind") == "FACE_SELECTOR", redact_safe(m4_sup_safe)
        assert m4_sup_safe.get("in_face_domain") is True, redact_safe(m4_sup_safe)
        assert m4_sup_safe.get("current_face_matches") is True, redact_safe(m4_sup_safe)
        assert m4_sup_safe.get("selector_unique") is True, redact_safe(m4_sup_safe)

        # Damaging subtract cutting right across m4_face_sketch on top face must roll back cleanly.
        pre_7b_rev = revision
        g7b_p_oid, g7b_p_res, _, _ = operation(
            "nx_prepare_boolean",
            "g7b-m4-damage-prep",
            revision_id=pre_7b_rev,
            operation="subtract",
            target_body_id=m4_base_id,
            tool_body_ids=[b_id("m4_damage_tool")],
            retain_tools=False,
        )
        g7b_plan_id = (g7b_p_res.get("plan") or g7b_p_res).get("plan_id") or g7b_p_res["plan_id"]
        g7b_e_oid, g7b_code, g7b_res, g7b_body, _ = operation(
            "nx_execute_plan", "g7b-m4-damage-exec", plan_id=g7b_plan_id, allow_any_failure=True
        )
        assert g7b_body.get("state") == "FAILED", safe_err_summary("g7b-m4-damage", g7b_body)
        assert g7b_res.get("mutation_state") == "ROLLED_BACK", safe_err_summary("g7b-m4-damage", g7b_res)
        assert g7b_code in {"M3_OPERATION_ROLLED_BACK", "M4_OPERATION_ROLLED_BACK"}, safe_err_summary("g7b-m4-damage", g7b_res)
        g7b_diag = g7b_res.get("operation_diagnostics")
        assert isinstance(g7b_diag, dict) and "support_associations" in g7b_diag, safe_err_summary("g7b-m4-damage", g7b_res)
        g7b_sup_diag = g7b_diag["support_associations"]
        if isinstance(g7b_sup_diag, dict):
            assert (
                g7b_sup_diag.get("status") != "VERIFIED"
                or g7b_sup_diag.get("all_valid") is False
            ), redact_safe(g7b_sup_diag)
            g7b_sup_items = g7b_sup_diag.get("associations")
            if isinstance(g7b_sup_items, list):
                assert any(
                    isinstance(item, dict)
                    and item.get("sketch_id") == m4_face_sk_id
                    and item.get("status") != "VERIFIED"
                    for item in g7b_sup_items
                ), redact_safe(g7b_sup_diag)
        else:
            assert isinstance(g7b_sup_diag, list) and g7b_sup_diag, redact_safe(g7b_sup_diag)
            m4_face_diag_hits = [
                item for item in g7b_sup_diag
                if isinstance(item, dict) and item.get("sketch_id") == m4_face_sk_id
            ]
            assert len(m4_face_diag_hits) == 1, redact_safe(g7b_sup_diag)
            assert m4_face_diag_hits[0].get("status") != "VERIFIED", redact_safe(m4_face_diag_hits[0])
        g7b_adv = g7b_res.get("rollback_revision_advance") or {}
        assert g7b_adv.get("revision_advanced_past_prepared") is True, redact_safe(g7b_adv)
        p_g7b = read("nx_inspect_part", **creds)
        assert int(p_g7b["revision_id"]) > int(pre_7b_rev), (pre_7b_rev, p_g7b["revision_id"])
        assert_part_state_restored(p_g7a, p_g7b, "g7b-m4-damage-rollback")
        revision = p_g7b["revision_id"]

        # Safe subtract of editable sketch-driven m4_cut_tool -> succeeds, then editing m4_cut_sketch width is refused.
        g7c = apply_boolean(
            "g7c-m4-cut-subtract",
            revision_id=revision,
            operation_name="subtract",
            target_body_id=m4_base_id,
            tool_body_ids=[b_id("m4_cut_tool")],
            retain_tools=False,
        )
        revision = g7c["revision_id"]
        assert g7c["checks"]["support_associations"] == "VERIFIED", redact_safe(g7c["checks"])
        _, g7c_vol = assert_boolean_result(
            g7c["exec_res"], g7c["ver_res"],
            operation="subtract", retain_tools=False,
            target_body_id=m4_base_id,
            tool_body_ids=[b_id("m4_cut_tool")],
            expected_output_count=1,
            expected_total_volume_mm3=30688.0,
            label="g7c-m4-cut-subtract",
        )
        p_g7c = read("nx_inspect_part", **creds)
        assert_vol_close(body_by_id(p_g7c, m4_base_id)["volume_mm3"], 30688.0, "g7c-m4-live-vol")
        assert_body_absent(p_g7c, b_id("m4_cut_tool"), "g7c-cut-tool-consumed")

        g7c_rej_oid, g7c_rej_code, _, _, _ = operation(
            "nx_prepare_operation",
            "g7c-m4-cut-edit-reject",
            failure="M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
            revision_id=revision,
            sketch_id=m4_cut_sk_id,
            constraint_id=m4_cut_width_cid,
            value="12",
            unit="mm",
        )
        assert read("nx_inspect_part", **creds)["revision_id"] == revision
        assert_bystander_preserved(read("nx_inspect_part", **creds), bystander_id, "g7")
        summary["cases"].append({
            "case": "7-m4-support-body-safe-subtract-damage-rollback-and-edit-refusal",
            "safe_exec_op": g7a["execute_op"],
            "safe_verify_op": g7a["verify_op"],
            "safe_volume_mm3": g7a_vol,
            "safe_checks": g7a["checks"],
            "damage_prepare_op": g7b_p_oid,
            "damage_exec_op": g7b_e_oid,
            "damage_error_code": g7b_code,
            "damage_error_codes": sorted(extract_error_codes(g7b_code, g7b_res, g7b_body)),
            "damage_support_diagnostics": g7b_sup_diag,
            "cut_exec_op": g7c["execute_op"],
            "cut_verify_op": g7c["verify_op"],
            "cut_volume_mm3": g7c_vol,
            "cut_edit_reject_op": g7c_rej_oid,
            "cut_edit_reject_code": g7c_rej_code,
            "status": "PASS",
        })

        # === Group 7d: Legitimate Target-Only M4 Edit + Dual-Driver M4 Refusal (Zone 7) ===
        m4_base_sk_id = sk_id("m4_base_sketch")
        m4_base_width_cid = fixture["sketches"]["m4_base_sketch"]["constraints"]["width_dim"]["journal_id"]
        g7d_p_oid, g7d_p_res, _, _ = operation(
            "nx_prepare_operation",
            "g7d-prep-m4-base-width-44",
            revision_id=revision,
            sketch_id=m4_base_sk_id,
            constraint_id=m4_base_width_cid,
            value="44",
            unit="mm",
        )
        g7d_p_plan_id = (g7d_p_res.get("plan") or {}).get("plan_id") or g7d_p_res["plan_id"]
        g7d_pe_oid, g7d_pe_res, _, _ = operation(
            "nx_execute_plan", "g7d-exec-m4-base-width-44", plan_id=g7d_p_plan_id
        )
        assert g7d_pe_res.get("mutation_state") == "APPLIED", safe_err_summary("g7d-exec-m4-base-width-44", g7d_pe_res)
        revision = g7d_pe_res["revision_id"]
        g7d_pv_oid, g7d_pv_res, _, _ = operation(
            "nx_verify_part", "g7d-verify-m4-base-width-44", execute_operation_id=g7d_pe_oid
        )
        assert g7d_pv_res.get("verified") is True, safe_err_summary("g7d-verify-m4-base-width-44", g7d_pv_res)
        g7d_param_checks = assert_checks_verified(
            g7d_pv_res.get("checks"), "g7d-verify-m4-base-width-44", required=SAVE_COPY_CHECKS
        )
        p_g7d_base = read("nx_inspect_part", **creds)
        m4_base_after_edit = body_by_id(p_g7d_base, m4_base_id)
        # m4_base_body expands [0,44]x[1200,1240]x[0,20]=35200; m4_safe_tool removes 800; m4_cut_tool ([32,42]x[1232,1242]x[-2,8]) removes 10*8*8=640 -> 33760
        assert_vol_close(m4_base_after_edit["volume_mm3"], 33760.0, "g7d-m4-base-width-44-vol", tol=0.2)
        assert_bbox_close(
            body_bbox(m4_base_after_edit),
            [0.0, 1200.0, 0.0, 44.0, 1240.0, 20.0],
            "g7d-m4-base-width-44-bbox",
        )
        m4_sup_after_target_edit = inspect_sk(m4_face_sk_id).get("support_association") or {}
        assert m4_sup_after_target_edit.get("support_kind") == "FACE_SELECTOR", redact_safe(m4_sup_after_target_edit)
        assert m4_sup_after_target_edit.get("in_face_domain") is True, redact_safe(m4_sup_after_target_edit)
        assert m4_sup_after_target_edit.get("current_face_matches") is True, redact_safe(m4_sup_after_target_edit)
        assert m4_sup_after_target_edit.get("selector_unique") is True, redact_safe(m4_sup_after_target_edit)

        m4_dual_target_id = b_id("m4_dual_target")
        m4_dual_tool_id = b_id("m4_dual_tool")
        m4_dual_sk_id = sk_id("m4_dual_sketch")
        m4_dual_face_sk_id = sk_id("m4_dual_face_sketch")
        m4_dual_width_cid = fixture["sketches"]["m4_dual_sketch"]["constraints"]["width_dim"]["journal_id"]

        g7d_dual = apply_boolean(
            "g7d-m4-dual-subtract",
            revision_id=revision,
            operation_name="subtract",
            target_body_id=m4_dual_target_id,
            tool_body_ids=[m4_dual_tool_id],
            retain_tools=False,
        )
        revision = g7d_dual["revision_id"]
        assert g7d_dual["checks"]["support_associations"] == "VERIFIED", redact_safe(g7d_dual["checks"])
        g7d_dual_body_ids, g7d_dual_vol = assert_boolean_result(
            g7d_dual["exec_res"], g7d_dual["ver_res"],
            operation="subtract", retain_tools=False,
            target_body_id=m4_dual_target_id,
            tool_body_ids=[m4_dual_tool_id],
            expected_output_count=1,
            expected_total_volume_mm3=13500.0,
            label="g7d-m4-dual-subtract",
        )
        assert g7d_dual_body_ids == [m4_dual_target_id]
        p_g7d_dual = read("nx_inspect_part", **creds)
        m4_dual_live = body_by_id(p_g7d_dual, m4_dual_target_id)
        assert_vol_close(m4_dual_live["volume_mm3"], 13500.0, "g7d-m4-dual-live-vol")
        assert_bbox_close(
            body_bbox(m4_dual_live),
            [200.0, 1200.0, 5.0, 230.0, 1230.0, 20.0],
            "g7d-m4-dual-live-bbox",
        )
        assert_body_absent(p_g7d_dual, m4_dual_tool_id, "g7d-dual-tool-consumed")
        m4_dual_sup_after = inspect_sk(m4_dual_face_sk_id).get("support_association") or {}
        assert m4_dual_sup_after.get("support_kind") == "FACE_SELECTOR", redact_safe(m4_dual_sup_after)
        assert m4_dual_sup_after.get("in_face_domain") is True, redact_safe(m4_dual_sup_after)
        assert m4_dual_sup_after.get("current_face_matches") is True, redact_safe(m4_dual_sup_after)
        assert m4_dual_sup_after.get("selector_unique") is True, redact_safe(m4_dual_sup_after)

        # Shared sketch drives BOTH m4_dual_target and subtracted m4_dual_tool -> edit MUST be refused
        g7d_dual_rej_oid, g7d_dual_rej_code, _, _, _ = operation(
            "nx_prepare_operation",
            "g7d-m4-dual-edit-reject",
            failure="M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
            revision_id=revision,
            sketch_id=m4_dual_sk_id,
            constraint_id=m4_dual_width_cid,
            value="34",
            unit="mm",
        )
        assert read("nx_inspect_part", **creds)["revision_id"] == revision
        assert_bystander_preserved(read("nx_inspect_part", **creds), bystander_id, "g7d")
        summary["cases"].append({
            "case": "7d-m4-target-only-edit-and-dual-driver-refusal",
            "target_edit_prepare_op": g7d_p_oid,
            "target_edit_exec_op": g7d_pe_oid,
            "target_edit_verify_op": g7d_pv_oid,
            "target_edit_checks": g7d_param_checks,
            "target_edit_volume_mm3": m4_base_after_edit["volume_mm3"],
            "dual_subtract_exec_op": g7d_dual["execute_op"],
            "dual_subtract_verify_op": g7d_dual["verify_op"],
            "dual_subtract_feature_id": g7d_dual["exec_res"]["feature_id"],
            "dual_subtract_volume_mm3": g7d_dual_vol,
            "dual_subtract_checks": g7d_dual["checks"],
            "dual_edit_reject_op": g7d_dual_rej_oid,
            "dual_edit_reject_code": g7d_dual_rej_code,
            "status": "PASS",
        })

        # === Group 9: Chained Booleans — Consume & Retain Prior Boolean Outputs (Zone 9) ===
        chain_a1_id = b_id("chain_a1")
        chain_a2_id = b_id("chain_a2")
        chain_host_consume_id = b_id("chain_host_consume")

        g9a_unite = apply_boolean(
            "g9a-chain-unite",
            revision_id=revision,
            operation_name="unite",
            target_body_id=chain_a1_id,
            tool_body_ids=[chain_a2_id],
            retain_tools=False,
        )
        revision = g9a_unite["revision_id"]
        g9a_unite_body_ids, g9a_unite_vol = assert_boolean_result(
            g9a_unite["exec_res"], g9a_unite["ver_res"],
            operation="unite", retain_tools=False,
            target_body_id=chain_a1_id,
            tool_body_ids=[chain_a2_id],
            expected_output_count=1,
            expected_total_volume_mm3=6000.0,
            label="g9a-chain-unite",
        )
        assert g9a_unite_body_ids == [chain_a1_id]
        chain_a_out_id = g9a_unite_body_ids[0]
        p_g9a_u = read("nx_inspect_part", **creds)
        assert_vol_close(body_by_id(p_g9a_u, chain_a_out_id)["volume_mm3"], 6000.0, "g9a-unite-live-vol")
        assert_bbox_close(
            body_bbox(body_by_id(p_g9a_u, chain_a_out_id)),
            [0.0, 1600.0, 0.0, 30.0, 1620.0, 10.0],
            "g9a-unite-live-bbox",
        )
        assert_body_absent(p_g9a_u, chain_a2_id, "g9a-chain-a2-consumed")

        g9a_sub = apply_boolean(
            "g9a-chain-subtract-consume",
            revision_id=revision,
            operation_name="subtract",
            target_body_id=chain_host_consume_id,
            tool_body_ids=[chain_a_out_id],
            retain_tools=False,
        )
        revision = g9a_sub["revision_id"]
        g9a_sub_body_ids, g9a_sub_vol = assert_boolean_result(
            g9a_sub["exec_res"], g9a_sub["ver_res"],
            operation="subtract", retain_tools=False,
            target_body_id=chain_host_consume_id,
            tool_body_ids=[chain_a_out_id],
            expected_output_count=1,
            expected_total_volume_mm3=12000.0,
            label="g9a-chain-subtract-consume",
        )
        assert g9a_sub_body_ids == [chain_host_consume_id]
        p_g9a_s = read("nx_inspect_part", **creds)
        g9a_host_live = body_by_id(p_g9a_s, chain_host_consume_id)
        assert_vol_close(g9a_host_live["volume_mm3"], 12000.0, "g9a-host-live-vol")
        assert_bbox_close(
            body_bbox(g9a_host_live),
            [-10.0, 1595.0, -5.0, 15.0, 1625.0, 15.0],
            "g9a-host-live-bbox",
        )
        assert_body_absent(p_g9a_s, chain_a_out_id, "g9a-prior-boolean-output-consumed")
        assert_bystander_preserved(p_g9a_s, bystander_id, "g9a")
        summary["cases"].append({
            "case": "9a-chained-boolean-consume-prior-output",
            "unite_exec_op": g9a_unite["execute_op"],
            "unite_verify_op": g9a_unite["verify_op"],
            "unite_feature_id": g9a_unite["exec_res"]["feature_id"],
            "unite_volume_mm3": g9a_unite_vol,
            "unite_checks": g9a_unite["checks"],
            "subtract_exec_op": g9a_sub["execute_op"],
            "subtract_verify_op": g9a_sub["verify_op"],
            "subtract_feature_id": g9a_sub["exec_res"]["feature_id"],
            "subtract_volume_mm3": g9a_sub_vol,
            "subtract_checks": g9a_sub["checks"],
            "status": "PASS",
        })

        chain_b1_id = b_id("chain_b1")
        chain_b2_id = b_id("chain_b2")
        chain_host_retain_id = b_id("chain_host_retain")

        g9b_unite = apply_boolean(
            "g9b-chain-unite",
            revision_id=revision,
            operation_name="unite",
            target_body_id=chain_b1_id,
            tool_body_ids=[chain_b2_id],
            retain_tools=False,
        )
        revision = g9b_unite["revision_id"]
        g9b_unite_body_ids, g9b_unite_vol = assert_boolean_result(
            g9b_unite["exec_res"], g9b_unite["ver_res"],
            operation="unite", retain_tools=False,
            target_body_id=chain_b1_id,
            tool_body_ids=[chain_b2_id],
            expected_output_count=1,
            expected_total_volume_mm3=6000.0,
            label="g9b-chain-unite",
        )
        assert g9b_unite_body_ids == [chain_b1_id]
        chain_b_out_id = g9b_unite_body_ids[0]
        p_g9b_u = read("nx_inspect_part", **creds)
        assert_vol_close(body_by_id(p_g9b_u, chain_b_out_id)["volume_mm3"], 6000.0, "g9b-unite-live-vol")
        assert_bbox_close(
            body_bbox(body_by_id(p_g9b_u, chain_b_out_id)),
            [100.0, 1600.0, 0.0, 130.0, 1620.0, 10.0],
            "g9b-unite-live-bbox",
        )
        assert_body_absent(p_g9b_u, chain_b2_id, "g9b-chain-b2-consumed")

        g9b_sub = apply_boolean(
            "g9b-chain-subtract-retain",
            revision_id=revision,
            operation_name="subtract",
            target_body_id=chain_host_retain_id,
            tool_body_ids=[chain_b_out_id],
            retain_tools=True,
        )
        revision = g9b_sub["revision_id"]
        g9b_sub_body_ids, g9b_sub_vol = assert_boolean_result(
            g9b_sub["exec_res"], g9b_sub["ver_res"],
            operation="subtract", retain_tools=True,
            target_body_id=chain_host_retain_id,
            tool_body_ids=[chain_b_out_id],
            expected_output_count=1,
            expected_total_volume_mm3=12000.0,
            label="g9b-chain-subtract-retain",
        )
        assert g9b_sub_body_ids == [chain_host_retain_id]
        p_g9b_s = read("nx_inspect_part", **creds)
        g9b_host_live = body_by_id(p_g9b_s, chain_host_retain_id)
        assert_vol_close(g9b_host_live["volume_mm3"], 12000.0, "g9b-host-live-vol")
        assert_bbox_close(
            body_bbox(g9b_host_live),
            [90.0, 1595.0, -5.0, 115.0, 1625.0, 15.0],
            "g9b-host-live-bbox",
        )
        g9b_tool_live = body_by_id(p_g9b_s, chain_b_out_id)
        assert g9b_tool_live["is_solid"] is True
        assert_vol_close(g9b_tool_live["volume_mm3"], 6000.0, "g9b-retained-prior-output-vol")
        assert_bbox_close(
            body_bbox(g9b_tool_live),
            [100.0, 1600.0, 0.0, 130.0, 1620.0, 10.0],
            "g9b-retained-prior-output-bbox",
        )
        assert_bystander_preserved(p_g9b_s, bystander_id, "g9b")
        summary["cases"].append({
            "case": "9b-chained-boolean-retain-prior-output",
            "unite_exec_op": g9b_unite["execute_op"],
            "unite_verify_op": g9b_unite["verify_op"],
            "unite_feature_id": g9b_unite["exec_res"]["feature_id"],
            "unite_volume_mm3": g9b_unite_vol,
            "unite_checks": g9b_unite["checks"],
            "subtract_exec_op": g9b_sub["execute_op"],
            "subtract_verify_op": g9b_sub["verify_op"],
            "subtract_feature_id": g9b_sub["exec_res"]["feature_id"],
            "subtract_volume_mm3": g9b_sub_vol,
            "retained_prior_output_volume_mm3": g9b_tool_live["volume_mm3"],
            "subtract_checks": g9b_sub["checks"],
            "status": "PASS",
        })

        # === Group 8: Round 1 Save/Reopen -> Clean Preview & Rollback -> Post-Reopen Unite -> Upstream Edit -> Round 2 Save/Reopen ===
        part_pre_save1 = read("nx_inspect_part", **creds)
        solids_pre1 = [b for b in part_pre_save1["bodies"] if b["is_solid"] is True]
        sheets_pre1 = [b for b in part_pre_save1["bodies"] if b["is_solid"] is False]
        assert len(solids_pre1) == 30 and len(sheets_pre1) == 1, (len(solids_pre1), len(sheets_pre1))

        save_path.parent.mkdir(parents=True, exist_ok=True)
        old_creds1 = dict(creds)
        save1_oid, saved1, _, _ = operation(
            "nx_save_copy",
            "g8-save-reopen-1",
            target_path=str(save_path),
            reopen=True,
            on_completed=apply_rotated_creds,
        )
        assert saved1["saved"] is True and saved1["reopened"] is True, safe_err_summary("g8-save-reopen-1", saved1)
        assert isinstance(saved1.get("new_ownership_id"), str) and saved1["new_ownership_id"]
        assert isinstance(saved1.get("new_binding_epoch"), int) and not isinstance(saved1.get("new_binding_epoch"), bool)
        assert creds["ownership_id"] != old_creds1["ownership_id"]
        assert creds["binding_epoch"] > old_creds1["binding_epoch"]
        save1_checks = assert_checks_verified(saved1.get("checks"), "g8-save-reopen-1", required=SAVE_COPY_CHECKS)

        reopened = read("nx_inspect_part", **creds)
        assert reopened["read_effects"]["is_modified_before_read"] is False
        assert reopened["read_effects"]["is_modified_after_read"] is False
        revision = reopened["revision_id"]
        assert len(reopened["bodies"]) == len(part_pre_save1["bodies"]) == 31
        assert _num_close(
            strip_session_tags(reopened["bodies"]),
            strip_session_tags(part_pre_save1["bodies"]),
            1e-3,
        ), "bodies changed across Round 1 save/reopen"

        # Spot-check key persisted booleans after Round 1 reopen
        assert_vol_close(body_by_id(reopened, b_id("u_consume_target"))["volume_mm3"], 12000.0, "g8-r1-u-consume", tol=0.2)
        assert_vol_close(body_by_id(reopened, b_id("u_retain_target"))["volume_mm3"], 14000.0, "g8-r1-u-retain", tol=0.2)
        assert_vol_close(body_by_id(reopened, b_id("u_retain_tool"))["volume_mm3"], 8000.0, "g8-r1-u-retain-tool", tol=0.2)
        assert_vol_close(body_by_id(reopened, b_id("u_multi_target"))["volume_mm3"], 4000.0, "g8-r1-u-multi", tol=0.2)
        for sbid in split_body_ids:
            assert_vol_close(body_by_id(reopened, sbid)["volume_mm3"], 1000.0, f"g8-r1-split-{sbid}", tol=0.2)
        assert_vol_close(body_by_id(reopened, g4c_body_ids[0])["volume_mm3"], 1500.0, "g8-r1-i-multi", tol=0.2)
        assert_vol_close(body_by_id(reopened, m4_base_id)["volume_mm3"], 33760.0, "g8-r1-m4", tol=0.2)
        assert (inspect_sk(m4_face_sk_id).get("support_association") or {}).get("in_face_domain") is True
        assert_vol_close(body_by_id(reopened, m4_dual_target_id)["volume_mm3"], 13500.0, "g8-r1-m4-dual", tol=0.2)
        assert_body_absent(reopened, m4_dual_tool_id, "g8-r1-m4-dual-tool-absent")
        assert (inspect_sk(m4_dual_face_sk_id).get("support_association") or {}).get("in_face_domain") is True
        assert_vol_close(body_by_id(reopened, chain_host_consume_id)["volume_mm3"], 12000.0, "g8-r1-chain-consume-host", tol=0.2)
        assert_body_absent(reopened, chain_a_out_id, "g8-r1-chain-a-out-absent")
        assert_body_absent(reopened, chain_a2_id, "g8-r1-chain-a2-absent")
        assert_vol_close(body_by_id(reopened, chain_host_retain_id)["volume_mm3"], 12000.0, "g8-r1-chain-retain-host", tol=0.2)
        assert_vol_close(body_by_id(reopened, chain_b_out_id)["volume_mm3"], 6000.0, "g8-r1-chain-b-out-retained", tol=0.2)
        assert_body_absent(reopened, chain_b2_id, "g8-r1-chain-b2-absent")
        reopened_feature_ids = {f.get("journal_id") for f in reopened["features"]}
        for expected_fid in (
            g7d_dual["exec_res"]["feature_id"],
            g9a_unite["exec_res"]["feature_id"],
            g9a_sub["exec_res"]["feature_id"],
            g9b_unite["exec_res"]["feature_id"],
            g9b_sub["exec_res"]["feature_id"],
        ):
            assert expected_fid in reopened_feature_ids, ("persisted BooleanFeature missing after Round 1 reopen", expected_fid)
        assert_bystander_preserved(reopened, bystander_id, "g8-reopen-1")

        # Clean-part preview on reopen_target (must keep is_modified == False)
        reopen_target_id = b_id("reopen_target")
        reopen_tool_id = b_id("reopen_tool")
        reopen_buried_id = b_id("reopen_buried_tool")
        clean_prep_oid, clean_prep_res, _, _ = operation(
            "nx_prepare_boolean",
            "g8-clean-reopen-preview",
            revision_id=revision,
            operation="unite",
            target_body_id=reopen_target_id,
            tool_body_ids=[reopen_tool_id],
            retain_tools=False,
        )
        clean_preview_plan_id = (clean_prep_res.get("plan") or clean_prep_res).get("plan_id") or clean_prep_res["plan_id"]
        after_clean_prep = read("nx_inspect_part", **creds)
        assert after_clean_prep["revision_id"] == revision
        assert after_clean_prep["read_effects"]["is_modified_before_read"] is False
        assert after_clean_prep["read_effects"]["is_modified_after_read"] is False

        # Clean-part buried-unite rollback on reopen_target must restore is_modified == False and advance revision.
        pre_clean_rb_rev = revision
        clean_rb_p_oid, clean_rb_p_res, _, _ = operation(
            "nx_prepare_boolean",
            "g8-clean-rb-prep",
            revision_id=pre_clean_rb_rev,
            operation="unite",
            target_body_id=reopen_target_id,
            tool_body_ids=[reopen_buried_id],
            retain_tools=False,
        )
        clean_rb_plan_id = (clean_rb_p_res.get("plan") or clean_rb_p_res).get("plan_id") or clean_rb_p_res["plan_id"]
        clean_rb_e_oid, clean_rb_code, clean_rb_res, clean_rb_body, _ = operation(
            "nx_execute_plan", "g8-clean-rb-exec", plan_id=clean_rb_plan_id, allow_any_failure=True
        )
        assert clean_rb_body.get("state") == "FAILED", safe_err_summary("g8-clean-rb-exec", clean_rb_body)
        assert clean_rb_res.get("mutation_state") == "ROLLED_BACK", safe_err_summary("g8-clean-rb-exec", clean_rb_res)
        assert clean_rb_code == "M3_OPERATION_ROLLED_BACK", safe_err_summary("g8-clean-rb-exec", clean_rb_res)
        clean_rb_adv = clean_rb_res.get("rollback_revision_advance") or {}
        assert clean_rb_adv.get("revision_advanced_past_prepared") is True, redact_safe(clean_rb_adv)

        after_clean_rb = read("nx_inspect_part", **creds)
        assert int(after_clean_rb["revision_id"]) > int(pre_clean_rb_rev)
        assert after_clean_rb["read_effects"]["is_modified_before_read"] is False
        assert after_clean_rb["read_effects"]["is_modified_after_read"] is False
        assert_part_state_restored(reopened, after_clean_rb, "g8-clean-rollback")
        revision = after_clean_rb["revision_id"]

        # Pre-rollback preview plan must now reject with STALE_PLAN while preserving clean is_modified == False.
        clean_sib_oid, clean_sib_code, clean_sib_res, clean_sib_body, _ = operation(
            "nx_execute_plan", "g8-clean-preview-sibling-stale", plan_id=clean_preview_plan_id, failure="STALE_PLAN"
        )
        assert clean_sib_body.get("state") == "FAILED", safe_err_summary("g8-clean-preview-sibling-stale", clean_sib_body)
        assert clean_sib_res.get("mutation_state") in {None, "UNCHANGED"}
        after_clean_sib = read("nx_inspect_part", **creds)
        assert after_clean_sib["revision_id"] == revision
        assert after_clean_sib["read_effects"]["is_modified_before_read"] is False
        assert after_clean_sib["read_effects"]["is_modified_after_read"] is False

        # Post-reopen unite(reopen_target, [reopen_tool], retain_tools=False) -> 2500 mm3
        g8_unite = apply_boolean(
            "g8-postreopen-unite",
            revision_id=revision,
            operation_name="unite",
            target_body_id=reopen_target_id,
            tool_body_ids=[reopen_tool_id],
            retain_tools=False,
        )
        revision = g8_unite["revision_id"]
        reopen_unite_feat_id = g8_unite["exec_res"]["feature_id"]
        g8_unite_body_ids, g8_unite_vol = assert_boolean_result(
            g8_unite["exec_res"], g8_unite["ver_res"],
            operation="unite", retain_tools=False,
            target_body_id=reopen_target_id,
            tool_body_ids=[reopen_tool_id],
            expected_output_count=1,
            expected_total_volume_mm3=2500.0,
            label="g8-postreopen-unite",
        )
        assert g8_unite_body_ids == [reopen_target_id]
        p_after_unite = read("nx_inspect_part", **creds)
        assert_vol_close(body_by_id(p_after_unite, reopen_target_id)["volume_mm3"], 2500.0, "g8-unite-live-vol")
        assert_bbox_close(
            body_bbox(body_by_id(p_after_unite, reopen_target_id)),
            [-5.0, 1400.0, 0.0, 20.0, 1410.0, 10.0],
            "g8-unite-live-bbox",
        )
        assert_body_absent(p_after_unite, reopen_tool_id, "g8-reopen-tool-consumed")

        # Upstream driving-dimension edit: reopen_sketch width 20 -> 26 mm -> united volume 2500 -> 3100 mm3
        reopen_sk_id = sk_id("reopen_sketch")
        reopen_width_cid = fixture["sketches"]["reopen_sketch"]["constraints"]["width_dim"]["journal_id"]
        g8_p_oid, g8_p_res, _, _ = operation(
            "nx_prepare_operation",
            "g8-prep-reopen-width-26",
            revision_id=revision,
            sketch_id=reopen_sk_id,
            constraint_id=reopen_width_cid,
            value="26",
            unit="mm",
        )
        g8_p_plan_id = (g8_p_res.get("plan") or {}).get("plan_id") or g8_p_res["plan_id"]
        g8_pe_oid, g8_pe_res, _, _ = operation("nx_execute_plan", "g8-exec-reopen-width-26", plan_id=g8_p_plan_id)
        assert g8_pe_res.get("mutation_state") == "APPLIED", safe_err_summary("g8-exec-reopen-width-26", g8_pe_res)
        revision = g8_pe_res["revision_id"]
        g8_pv_oid, g8_pv_res, _, _ = operation(
            "nx_verify_part", "g8-verify-reopen-width-26", execute_operation_id=g8_pe_oid
        )
        assert g8_pv_res.get("verified") is True, safe_err_summary("g8-verify-reopen-width-26", g8_pv_res)
        param_checks = assert_checks_verified(g8_pv_res.get("checks"), "g8-verify-reopen-width-26", required=SAVE_COPY_CHECKS)

        pre_save2 = read("nx_inspect_part", **creds)
        reopen_body_after_edit = body_by_id(pre_save2, reopen_target_id)
        assert_vol_close(reopen_body_after_edit["volume_mm3"], 3100.0, "g8-regen-vol", tol=0.2)
        assert_bbox_close(body_bbox(reopen_body_after_edit), [-5.0, 1400.0, 0.0, 26.0, 1410.0, 10.0], "g8-regen-bbox")

        # Round 2 Save/Reopen verifying persisted BooleanFeature + regenerated geometry + invariant bystander
        old_creds2 = dict(creds)
        save2_oid, saved2, _, _ = operation(
            "nx_save_copy",
            "g8-save-reopen-2",
            target_path=str(postreopen_save_path),
            reopen=True,
            on_completed=apply_rotated_creds,
        )
        assert saved2["saved"] is True and saved2["reopened"] is True, safe_err_summary("g8-save-reopen-2", saved2)
        assert isinstance(saved2.get("new_ownership_id"), str) and saved2["new_ownership_id"]
        assert isinstance(saved2.get("new_binding_epoch"), int) and not isinstance(saved2.get("new_binding_epoch"), bool)
        assert creds["ownership_id"] != old_creds2["ownership_id"]
        assert creds["binding_epoch"] > old_creds2["binding_epoch"]
        save2_checks = assert_checks_verified(saved2.get("checks"), "g8-save-reopen-2", required=SAVE_COPY_CHECKS)

        final_part = read("nx_inspect_part", **creds)
        assert final_part["read_effects"]["is_modified_before_read"] is False
        assert final_part["read_effects"]["is_modified_after_read"] is False
        final_solids = [b for b in final_part["bodies"] if b["is_solid"] is True]
        final_sheets = [b for b in final_part["bodies"] if b["is_solid"] is False]
        assert len(final_solids) == 29 and len(final_sheets) == 1, (len(final_solids), len(final_sheets))
        assert len(final_part["bodies"]) == len(pre_save2["bodies"]) == 30
        assert _num_close(
            strip_session_tags(final_part["bodies"]),
            strip_session_tags(pre_save2["bodies"]),
            1e-3,
        ), "bodies changed across Round 2 save/reopen"
        assert any(
            f.get("journal_id") == reopen_unite_feat_id for f in final_part["features"]
        ), ("persisted BooleanFeature missing after Round 2 reopen", reopen_unite_feat_id)
        final_reopen_body = body_by_id(final_part, reopen_target_id)
        assert_vol_close(final_reopen_body["volume_mm3"], 3100.0, "g8-final-reopen-vol", tol=0.2)
        assert_bbox_close(body_bbox(final_reopen_body), [-5.0, 1400.0, 0.0, 26.0, 1410.0, 10.0], "g8-final-reopen-bbox")
        assert_bystander_preserved(final_part, bystander_id, "g8-final")

        summary["cases"].append({
            "case": "8-two-round-save-reopen-clean-preview-rollback-postreopen-unite-and-upstream-regen",
            "save1_op": save1_oid,
            "save1_checks": save1_checks,
            "clean_preview_op": clean_prep_oid,
            "clean_rollback_prep_op": clean_rb_p_oid,
            "clean_rollback_exec_op": clean_rb_e_oid,
            "clean_rollback_codes": sorted(extract_error_codes(clean_rb_code, clean_rb_res, clean_rb_body)),
            "clean_rollback_revision_before": pre_clean_rb_rev,
            "clean_rollback_revision_after": after_clean_rb["revision_id"],
            "clean_preview_sibling_stale_op": clean_sib_oid,
            "clean_preview_sibling_stale_code": clean_sib_code,
            "is_modified_after_clean_preview": after_clean_prep["read_effects"]["is_modified_after_read"],
            "is_modified_after_clean_rollback": after_clean_rb["read_effects"]["is_modified_after_read"],
            "is_modified_after_clean_sibling_stale": after_clean_sib["read_effects"]["is_modified_after_read"],
            "postreopen_unite_exec_op": g8_unite["execute_op"],
            "postreopen_unite_verify_op": g8_unite["verify_op"],
            "postreopen_unite_feature_id": reopen_unite_feat_id,
            "postreopen_unite_volume_mm3": g8_unite_vol,
            "postreopen_unite_checks": g8_unite["checks"],
            "param_prepare_op": g8_p_oid,
            "param_exec_op": g8_pe_oid,
            "param_verify_op": g8_pv_oid,
            "param_checks": param_checks,
            "regenerated_volume_mm3": final_reopen_body["volume_mm3"],
            "save2_op": save2_oid,
            "save2_checks": save2_checks,
            "final_solid_count": len(final_solids),
            "final_sheet_count": len(final_sheets),
            "status": "PASS",
        })
        summary["reopen_verified"] = True
        summary["verdict"] = "V5_P4_T32_LIVE_PASS"
    except Exception as exc:
        test_failed = True
        safe_msg = redact_safe(repr(exc))
        summary["error"] = safe_msg
        summary["verdict"] = "FAIL"
        raise RuntimeError(safe_msg) from None
    finally:
        try:
            if creds:
                try:
                    st = read("nx_bridge_status")
                    summary["halted"] = bool(
                        summary.get("in_flight") or summary["halted"] or st["writes_halted"] or st["active_operations"]
                    )
                    if summary["halted"]:
                        summary["verdict"] = "FAIL"
                    else:
                        ret = read("nx_return", **creds)
                        end = read("nx_bridge_status")
                        summary["return_status"] = {
                            "pid": end["pid"],
                            "session_epoch": end["session_epoch"],
                            "ownership_state": ret["ownership_state"],
                            "safe_for_human": ret["safe_for_human"],
                            "writes_halted": end["writes_halted"],
                            "active_operations": end["active_operations"],
                        }
                        assert ret["ownership_state"] == "HUMAN_OWNED" and ret["safe_for_human"]
                        assert not end["writes_halted"] and end["active_operations"] == 0
                except Exception as cleanup_exc:
                    safe_cleanup = redact_safe(repr(cleanup_exc))
                    summary["return_error"] = safe_cleanup
                    summary["verdict"] = "FAIL"
                    if not test_failed:
                        summary["error"] = safe_cleanup
                        raise RuntimeError(safe_cleanup) from None
        finally:
            if not args.bootstrap_only:
                summary_path.write_text(
                    json.dumps(redact_safe(summary), indent=2),
                    encoding="utf-8",
                )
            client.close()
    assert not summary["halted"] and summary.get("verdict") == "V5_P4_T32_LIVE_PASS"
    print("V5_P4_T32_LIVE_PASS")


if __name__ == "__main__":
    main()
