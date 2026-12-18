"""V5 P4 T28 UG11 live F13 Profile Revolution acceptance via STDIO."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import re
import time
import uuid

from v5_p3_t20_live import McpClient, dot
from v5_p3_t22_t23_live import _num_close


CORE_REVOLVE_CHECKS = (
    "geometry",
    "constraints",
    "history",
    "bodies",
    "non_target_bodies",
    "model_preservation",
    "profile_analysis",
    "revolve_definition",
)
CORE_SKETCH_CHECKS = ("geometry", "constraints", "history", "bodies", "non_target_bodies")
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


def wait_op(client: McpClient, oid: str, max_polls: int = 240, interval_s: float = 0.25) -> dict:
    for _ in range(max_polls):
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
    r"\(([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?),"
    r"([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?),"
    r"([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)\)"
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
        # Re-sort face/edge lists after topo-JID rounding so SaveAs+Reopen pick-point
        # sign/1e-12 drift cannot produce false-positive order mismatches.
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


def assert_vec_close(actual, expected: list[float], label: str, tol: float = 1e-6) -> None:
    assert isinstance(actual, list) and len(actual) == len(expected), (label, actual, expected)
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
    required: tuple[str, ...] = CORE_REVOLVE_CHECKS,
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


def assert_bystander_preserved(part_snap: dict, bystander_id: str, label: str) -> None:
    b = body_by_id(part_snap, bystander_id)
    assert b["is_solid"] is True, (label, b.get("journal_id"), b.get("is_solid"))
    assert_vol_close(b["volume_mm3"], 8000.0, f"{label}-bystander-vol", tol=0.05)
    assert_bbox_close(body_bbox(b), [-200.0, -200.0, 0.0, -180.0, -180.0, 20.0], f"{label}-bystander-bbox", tol=1e-3)
    assert len(b.get("faces") or []) == 6, (label, len(b.get("faces") or []))
    assert len(b.get("edges") or []) == 12, (label, len(b.get("edges") or []))


def assert_revolve_native_feature(exec_res: dict, label: str) -> None:
    fid = exec_res.get("feature_id")
    assert isinstance(fid, str) and fid.startswith("REVOLVED("), (label, fid)
    rev_def = exec_res.get("revolve_definition") or {}
    assert rev_def.get("native_feature_type") == "SWP104", (label, redact_safe(rev_def))


def assert_result_body_topology(exec_res: dict, expected_faces: int, expected_edges: int, label: str) -> None:
    rg = exec_res.get("result_geometry") or {}
    rg_bodies = rg.get("bodies") or []
    assert len(rg_bodies) == 1, (label, len(rg_bodies))
    rec = rg_bodies[0]
    assert rec.get("consistency_fault_count") == 0, (label, redact_safe(rec))
    assert rec.get("face_count") == expected_faces, (label, rec.get("face_count"), expected_faces)
    assert rec.get("edge_count") == expected_edges, (label, rec.get("edge_count"), expected_edges)


def ver_evidence(ver_res: dict) -> dict:
    ev = ver_res.get("evidence")
    return ev if isinstance(ev, dict) else ver_res


def m4_own_cut_ids(sketch: dict) -> list[str]:
    sup = sketch.get("support_association") or {}
    cuts = sup.get("own_cut_feature_journal_ids")
    assert isinstance(cuts, list), ("own_cut_feature_journal_ids missing", redact_safe(sup))
    return list(cuts)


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
    before_sk_by_id = {s["journal_id"]: s for s in before["sketches"]}
    after_sk_by_id = {s["journal_id"]: s for s in after["sketches"]}
    assert set(before_sk_by_id) == set(after_sk_by_id), (label, "sketch journal_ids differ after rollback")
    for sid, b_sk in before_sk_by_id.items():
        a_sk = after_sk_by_id[sid]
        assert _num_close(strip_session_tags(b_sk.get("constraints")), strip_session_tags(a_sk.get("constraints")), 1e-6), (
            label,
            sid,
            "sketch constraints differ after rollback",
        )
        assert _num_close(strip_session_tags(b_sk.get("geometry")), strip_session_tags(a_sk.get("geometry")), 1e-6), (
            label,
            sid,
            "sketch geometry differs after rollback",
        )
        assert _num_close(
            strip_session_tags(b_sk.get("support_association")),
            strip_session_tags(a_sk.get("support_association")),
            1e-6,
        ), (label, sid, "sketch support_association differs after rollback")
        if (b_sk.get("support_association") or {}).get("support_kind") == "FACE_SELECTOR":
            assert m4_own_cut_ids(b_sk) == m4_own_cut_ids(a_sk), (
                label,
                sid,
                "own_cut_feature_journal_ids differs after rollback",
                m4_own_cut_ids(b_sk),
                m4_own_cut_ids(a_sk),
            )
    assert before.get("curve_ids") == after.get("curve_ids"), (
        label,
        "curve_ids differ after rollback",
        len(before.get("curve_ids") or []),
        len(after.get("curve_ids") or []),
    )
    before_mod = (before.get("read_effects") or {}).get("is_modified_after_read")
    after_mod = (after.get("read_effects") or {}).get("is_modified_after_read")
    assert before_mod == after_mod, (label, "is_modified differs after rollback", before_mod, after_mod)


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


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--mcp-json")
    parser.add_argument("--install-root")
    parser.add_argument("--part", required=True)
    parser.add_argument("--save-part")
    parser.add_argument("--fixture-json", "--fixture-evidence", dest="fixture_evidence")
    parser.add_argument("--evidence-dir", required=True)
    parser.add_argument("--bootstrap-only", action="store_true")
    parser.add_argument("--pid", type=int)
    parser.add_argument("--session-epoch")
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError("T28 acceptance requires Python assertions enabled")

    mcp_json_path = resolve_mcp_json(args)
    ev_dir = Path(args.evidence_dir)
    ev_dir.mkdir(parents=True, exist_ok=True)

    save_path: Path | None = None
    postreopen_save_path: Path | None = None
    if not args.bootstrap_only:
        if not args.save_part:
            raise ValueError("--save-part is required unless --bootstrap-only is specified")
        save_path = Path(args.save_part)
        postreopen_save_path = save_path.with_name(f"{save_path.stem}-postreopen{save_path.suffix}")
        assert not save_path.exists(), f"save-part already exists: {save_path}"
        assert not postreopen_save_path.exists(), f"postreopen save-part already exists: {postreopen_save_path}"

    reg = json.loads(mcp_json_path.read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    client = RedactingMcpClient(
        [reg["command"], *reg["args"]],
        ev_dir / ("bootstrap.jsonl" if args.bootstrap_only else "events.jsonl"),
    )
    summary: dict = {
        "pid": args.pid,
        "session_epoch": args.session_epoch,
        "cases": [],
        "halted": False,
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
        oid = f"v5p4t28-{label}-{uuid.uuid4().hex[:12]}"
        summary["in_flight"] = oid
        err, body = client.call(name, dict(creds, operation_id=oid, **fields))
        if body.get("state") in {"QUEUED", "RUNNING"}:
            body = wait_op(client, oid)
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
        required_checks: tuple[str, ...] = CORE_REVOLVE_CHECKS,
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

    def apply_revolve(
        label: str,
        *,
        revision_id: str,
        required_checks: tuple[str, ...] = CORE_REVOLVE_CHECKS,
        **revolve_args,
    ) -> dict:
        prep_oid, prep_res, _, _ = operation(
            "nx_prepare_revolve", f"{label}-prep", revision_id=revision_id, **revolve_args
        )
        plan_view = prep_res.get("plan") or prep_res
        plan_id = plan_view.get("plan_id") or prep_res["plan_id"]
        run = execute_and_verify(label, plan_id, revision_id, required_checks=required_checks)
        run["prepare_op"] = prep_oid
        run["plan_view"] = plan_view
        return run

    def assert_capabilities_t28(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_adapter_scope"] == "ug11_direct", redact_safe(caps)
        assert caps["model_write_enabled"] is expected_write, redact_safe(caps)
        assert caps["model_revolve_adapter_available"] is True, redact_safe(caps)
        assert caps["model_revolve_write_enabled"] is expected_write, redact_safe(caps)
        assert "operation.prepare_revolve" in caps["available_operations"], redact_safe(caps["available_operations"])
        native = caps.get("model_native_geometry_support") or {}
        assert "operation.prepare_revolve" in (native.get("prepare_operations") or []), redact_safe(native)
        rev = native.get("revolve") or {}
        assert rev.get("operation") == "operation.prepare_revolve", redact_safe(rev)
        assert {"create", "unite", "subtract"} <= set(rev.get("modes") or []), redact_safe(rev)
        po = rev.get("profile_output")
        po_vals = set(po["values"]) if isinstance(po, dict) else set(po or [])
        assert {"solid", "sheet"} <= po_vals, redact_safe(rev)
        limitations = native.get("limitations") or []
        assert any(
            "M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED" in item
            and "Revolve" in item
            and "FACE_SELECTOR" in item
            for item in limitations
        ), redact_safe(limitations)

    try:
        client.initialize()
        if args.bootstrap_only:
            for _ in range(20):
                ready = read("nx_ensure_ready")
                if ready.get("ready"):
                    st = read("nx_bridge_status")
                    ident = {
                        k: st[k]
                        for k in ("pid", "session_epoch", "load_instance_id", "ownership_state", "model_adapter_scope")
                    }
                    (ev_dir / "bridge-identity.json").write_text(json.dumps(ident, indent=2), encoding="utf-8")
                    return
                assert ready.get("state") == "STARTING", ready.get("state")
                time.sleep(1.5)
            raise RuntimeError("nx_ensure_ready timed out")

        assert save_path is not None and postreopen_save_path is not None
        fixture_path = Path(args.fixture_evidence) if args.fixture_evidence else (ev_dir / "fixture.json")
        fixture = json.loads(fixture_path.read_text(encoding="utf-8-sig"))
        assert isinstance(fixture.get("build"), str) and fixture["build"].strip(), fixture.get("build")
        assert fixture["modified_after_save"] is False

        def sk_id(key: str) -> str:
            return fixture["sketches"][key]["sketch_journal_id"]

        blk_bystander_id = fixture["bodies"]["BLK_BYSTANDER"]["body_journal_id"]
        blk_z7_unite_id = fixture["bodies"]["BLK_Z7_UNITE"]["body_journal_id"]
        blk_z7_sub_id = fixture["bodies"]["BLK_Z7_SUB"]["body_journal_id"]
        blk_z7_split_id = fixture["bodies"]["BLK_Z7_SPLIT"]["body_journal_id"]
        blk_z8_m4_id = fixture["bodies"]["BLK_Z8_M4"]["body_journal_id"]
        blk_z9_miss_id = fixture["bodies"]["BLK_Z9_MISS"]["body_journal_id"]
        blk_z9_swallow_id = fixture["bodies"]["BLK_Z9_SWALLOW"]["body_journal_id"]
        blk_z9_bury_id = fixture["bodies"]["BLK_Z9_BURY"]["body_journal_id"]

        # === Group 1: Capabilities & Clean Readback + Read-Only Preview ===
        st_pre = read("nx_bridge_status")
        assert st_pre["pid"] == args.pid and st_pre["session_epoch"] == args.session_epoch
        assert st_pre["ownership_state"] == "HUMAN_OWNED"
        assert st_pre["writes_halted"] is False
        assert st_pre["model_revolve_adapter_available"] is True
        assert st_pre["model_revolve_write_enabled"] is False
        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t28(caps_pre, "HUMAN_OWNED", False)
        assert caps_pre["model_save_copy_enabled"] is False

        takeover = read(
            "nx_takeover",
            expected_pid=args.pid,
            expected_session_epoch=args.session_epoch,
            expected_part_path=args.part,
            artifact_scope="saved_independent_copy",
            authorize=True,
        )
        creds = {k: takeover[k] for k in ("ownership_id", "binding_epoch")}

        st_post = read("nx_bridge_status")
        assert st_post["ownership_state"] == "AI_OWNED"
        assert st_post["writes_halted"] is False
        assert st_post["model_revolve_adapter_available"] is True
        assert st_post["model_revolve_write_enabled"] is True
        caps_post = read("nx_get_capabilities")
        assert_capabilities_t28(caps_post, "AI_OWNED", True)
        assert caps_post["model_save_copy_enabled"] is True
        summary["cases"].append({"case": "1a-capabilities-pre-post-takeover", "status": "PASS"})

        part0 = read("nx_inspect_part", **creds)
        assert part0["read_effects"]["is_modified_before_read"] is False
        assert part0["read_effects"]["is_modified_after_read"] is False
        revision = part0["revision_id"]

        assert len(part0["bodies"]) == 8, len(part0["bodies"])
        for b_key, b_rec in fixture["bodies"].items():
            live_b = body_by_id(part0, b_rec["body_journal_id"])
            assert live_b["is_solid"] is True
            assert_vol_close(live_b["volume_mm3"], float(b_rec["expected_volume_mm3"]), f"g1-{b_key}-vol", tol=0.05)
            assert_bbox_close(body_bbox(live_b), b_rec["bbox_mm"], f"g1-{b_key}-bbox", tol=1e-3)

        live_sk_ids = {s["journal_id"] for s in part0["sketches"]}
        expected_sk_ids = {rec["sketch_journal_id"] for rec in fixture["sketches"].values()}
        assert live_sk_ids == expected_sk_ids, (live_sk_ids ^ expected_sk_ids)

        for dat_key, dat_rec in fixture["datum_planes"].items():
            dat_jid = dat_rec["feature_journal_id"]
            assert any(
                f["journal_id"] == dat_jid and isinstance(f.get("datum_plane"), dict)
                for f in part0["features"]
            ), (dat_key, dat_jid)

        sk_z1_live = inspect_sk(sk_id("sk_z1_basic"))
        z1_active = [g for g in sk_z1_live["geometry"] if g.get("reference_status") == "Active"]
        z1_ref = [g for g in sk_z1_live["geometry"] if g.get("reference_status") == "Reference"]
        assert len(z1_active) == 4 and len(z1_ref) == 1, (len(z1_active), len(z1_ref))

        # Read-only preview on clean part (with unnormalized axis_direction [0, 2.5, 0] -> [0, 1, 0])
        g2a_prep_oid, g2a_prep_res, _, _ = operation(
            "nx_prepare_revolve",
            "g1-clean-preview-z1-basic",
            revision_id=revision,
            sketch_id=sk_id("sk_z1_basic"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[0.0, 0.0, 0.0],
            axis_direction=[0.0, 2.5, 0.0],
            start_angle_deg=-45.0,
            end_angle_deg=90.0,
        )
        g2a_plan_view = g2a_prep_res.get("plan") or g2a_prep_res
        g2a_plan_id = g2a_plan_view.get("plan_id") or g2a_prep_res["plan_id"]
        assert g2a_plan_view["mode"] == "create"
        assert g2a_plan_view["profile_output"] == "solid"
        assert_vec_close(g2a_plan_view["axis_direction"], [0.0, 1.0, 0.0], "g1-preview-axis-dir")
        assert_vec_close(g2a_plan_view["native_axis_direction"], [0.0, 1.0, 0.0], "g1-preview-native-axis-dir")
        assert abs(float(g2a_plan_view["start_angle_deg"]) - (-45.0)) <= 1e-6
        assert abs(float(g2a_plan_view["end_angle_deg"]) - 90.0) <= 1e-6
        assert abs(float(g2a_plan_view["signed_span_deg"]) - 135.0) <= 1e-6
        assert abs(float(g2a_plan_view["native_start_angle_deg"]) - (-45.0)) <= 1e-6
        assert abs(float(g2a_plan_view["native_end_angle_deg"]) - 90.0) <= 1e-6
        assert g2a_plan_view["profile_analysis"]["excluded_reference_curve_count"] == 1
        assert g2a_plan_view["profile_analysis"]["input_curve_count"] == 4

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

        # === Group 2: Signed Cross-Zero & Negative-Span Solid + Ref Curve Exclusion (Zone 1) ===
        g2_expected_vol = 1875.0 * math.pi
        g2_expected_area = 200.0 + 750.0 * math.pi
        g2a = execute_and_verify("g2a-cross-zero", g2a_plan_id, revision)
        revision = g2a["revision_id"]
        g2a_exec = g2a["exec_res"]
        assert_revolve_native_feature(g2a_exec, "g2a")
        assert g2a_exec["body_id"] is not None and len(g2a_exec["body_ids"]) == 1 and len(g2a_exec["bodies"]) == 1
        assert g2a_exec["bodies"][0]["is_solid"] is True
        assert g2a_exec["profile_analysis"]["excluded_reference_curve_count"] == 1
        assert abs(float(g2a_exec["signed_span_deg"]) - 135.0) <= 1e-6
        assert_vec_close(g2a_exec["native_axis_direction"], [0.0, 1.0, 0.0], "g2a-native-axis")
        assert_vol_close(g2a_exec["volume_mm3"], g2_expected_vol, "g2a-exec-vol")
        assert_vol_close(g2a["ver_ev"]["volume_mm3"], g2_expected_vol, "g2a-ver-vol")
        assert_vol_close(g2a_exec["surface_area_mm2"], g2_expected_area, "g2a-exec-area")
        assert_vol_close(g2a["ver_ev"]["surface_area_mm2"], g2_expected_area, "g2a-ver-area")
        assert_bbox_close(
            g2a_exec["bbox_mm"],
            [0.0, 0.0, -30.0, 30.0, 10.0, 15.0 * math.sqrt(2.0)],
            "g2a-bbox",
        )
        assert_result_body_topology(g2a_exec, 6, 12, "g2a-topo")
        assert_bystander_preserved(read("nx_inspect_part", **creds), blk_bystander_id, "g2a")
        summary["cases"].append({
            "case": "2a-signed-cross-zero-solid-ref-excluded",
            "execute_op": g2a["execute_op"],
            "verify_op": g2a["verify_op"],
            "feature_id": g2a_exec["feature_id"],
            "body_id": g2a_exec["body_id"],
            "volume_mm3": g2a_exec["volume_mm3"],
            "surface_area_mm2": g2a_exec["surface_area_mm2"],
            "checks": g2a["checks"],
            "status": "PASS",
        })

        g2b = apply_revolve(
            "g2b-neg-span",
            revision_id=revision,
            sketch_id=sk_id("sk_z1_neg"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[100.0, 0.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=90.0,
            end_angle_deg=-45.0,
        )
        revision = g2b["revision_id"]
        g2b_exec = g2b["exec_res"]
        assert_revolve_native_feature(g2b_exec, "g2b")
        assert g2b_exec["body_id"] is not None and len(g2b_exec["body_ids"]) == 1
        assert abs(float(g2b_exec["signed_span_deg"]) - (-135.0)) <= 1e-6
        assert_vec_close(g2b["plan_view"]["native_axis_direction"], [0.0, -1.0, 0.0], "g2b-plan-native-axis")
        assert abs(float(g2b["plan_view"]["native_start_angle_deg"]) - (-90.0)) <= 1e-6
        assert abs(float(g2b["plan_view"]["native_end_angle_deg"]) - 45.0) <= 1e-6
        assert_vec_close(g2b_exec["native_axis_direction"], [0.0, -1.0, 0.0], "g2b-exec-native-axis")
        assert abs(float(g2b_exec["native_start_angle_deg"]) - (-90.0)) <= 1e-6
        assert abs(float(g2b_exec["native_end_angle_deg"]) - 45.0) <= 1e-6
        assert_vol_close(g2b_exec["volume_mm3"], g2_expected_vol, "g2b-exec-vol")
        assert_vol_close(g2b["ver_ev"]["volume_mm3"], g2_expected_vol, "g2b-ver-vol")
        assert_vol_close(g2b_exec["surface_area_mm2"], g2_expected_area, "g2b-exec-area")
        assert_bbox_close(
            g2b_exec["bbox_mm"],
            [100.0, 0.0, -30.0, 130.0, 10.0, 15.0 * math.sqrt(2.0)],
            "g2b-bbox",
        )
        assert_result_body_topology(g2b_exec, 6, 12, "g2b-topo")
        assert_bystander_preserved(read("nx_inspect_part", **creds), blk_bystander_id, "g2b")
        summary["cases"].append({
            "case": "2b-negative-span-solid",
            "execute_op": g2b["execute_op"],
            "verify_op": g2b["verify_op"],
            "feature_id": g2b_exec["feature_id"],
            "body_id": g2b_exec["body_id"],
            "native_axis_direction": g2b_exec["native_axis_direction"],
            "native_start_angle_deg": g2b_exec["native_start_angle_deg"],
            "native_end_angle_deg": g2b_exec["native_end_angle_deg"],
            "volume_mm3": g2b_exec["volume_mm3"],
            "checks": g2b["checks"],
            "status": "PASS",
        })

        # === Group 3: Driving-Dimension Parametric Edit Downstream Regeneration (Zone 2) ===
        g3_vol_init = 3000.0 * math.pi
        g3_vol_after = 5376.0 * math.pi
        g3 = apply_revolve(
            "g3-param-revolve",
            revision_id=revision,
            sketch_id=sk_id("sk_z2_param"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[200.0, 0.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=0.0,
            end_angle_deg=180.0,
        )
        revision = g3["revision_id"]
        g3_exec_oid = g3["execute_op"]
        g3_exec = g3["exec_res"]
        g3_body_id = g3_exec["body_id"]
        assert_revolve_native_feature(g3_exec, "g3")
        assert g3_body_id is not None and len(g3_exec["body_ids"]) == 1
        assert_vol_close(g3_exec["volume_mm3"], g3_vol_init, "g3-init-vol")
        assert_bbox_close(g3_exec["bbox_mm"], [170.0, 0.0, -30.0, 230.0, 12.0, 0.0], "g3-init-bbox")

        z2_width_dim_id = fixture["sketches"]["sk_z2_param"]["constraints"]["width_dim"]["journal_id"]
        g3_p_oid, g3_p_res, _, _ = operation(
            "nx_prepare_operation",
            "g3-prep-width-16",
            revision_id=revision,
            sketch_id=sk_id("sk_z2_param"),
            constraint_id=z2_width_dim_id,
            value="16",
            unit="mm",
        )
        g3_p_plan_id = (g3_p_res.get("plan") or {}).get("plan_id") or g3_p_res["plan_id"]
        g3_pe_oid, g3_pe_res, _, _ = operation("nx_execute_plan", "g3-exec-width-16", plan_id=g3_p_plan_id)
        assert g3_pe_res.get("mutation_state") == "APPLIED", safe_err_summary("g3-exec-width-16", g3_pe_res)
        revision = g3_pe_res["revision_id"]
        g3_pv_oid, g3_pv_res, _, _ = operation(
            "nx_verify_part", "g3-verify-width-16", execute_operation_id=g3_pe_oid
        )
        assert g3_pv_res.get("verified") is True, safe_err_summary("g3-verify-width-16", g3_pv_res)
        assert_checks_verified(g3_pv_res.get("checks"), "g3-verify-width-16", required=SAVE_COPY_CHECKS)

        part_g3 = read("nx_inspect_part", **creds)
        g3_body_after = body_by_id(part_g3, g3_body_id)
        assert_vol_close(g3_body_after["volume_mm3"], g3_vol_after, "g3-regen-vol", tol=0.5)
        assert_bbox_close(body_bbox(g3_body_after), [164.0, 0.0, -36.0, 236.0, 12.0, 0.0], "g3-regen-bbox")
        assert_bystander_preserved(part_g3, blk_bystander_id, "g3")
        summary["cases"].append({
            "case": "3-parametric-driving-dimension-downstream-regen",
            "revolve_exec_op": g3_exec_oid,
            "revolve_verify_op": g3["verify_op"],
            "param_prepare_op": g3_p_oid,
            "param_exec_op": g3_pe_oid,
            "param_verify_op": g3_pv_oid,
            "volume_before_mm3": g3_exec["volume_mm3"],
            "volume_after_mm3": g3_body_after["volume_mm3"],
            "expected_volume_after_mm3": g3_vol_after,
            "status": "PASS",
        })

        # === Group 4: Inner Loop (Hollow Ring) & Multi-Region Dual-Body Solid (Zone 3) ===
        g4a_expected_vol = 9000.0 * math.pi
        g4a_expected_area = 600.0 + 3600.0 * math.pi
        g4a = apply_revolve(
            "g4a-inner-loop",
            revision_id=revision,
            sketch_id=sk_id("sk_z3_inner"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[360.0, 0.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=0.0,
            end_angle_deg=180.0,
        )
        revision = g4a["revision_id"]
        g4a_exec = g4a["exec_res"]
        assert_revolve_native_feature(g4a_exec, "g4a")
        assert g4a_exec["profile_analysis"]["outer_loop_count"] == 1
        assert g4a_exec["profile_analysis"]["inner_loop_count"] == 1
        assert g4a_exec["body_id"] is not None and len(g4a_exec["body_ids"]) == 1
        assert g4a_exec["bodies"][0]["is_solid"] is True
        assert_vol_close(g4a_exec["volume_mm3"], g4a_expected_vol, "g4a-exec-vol")
        assert_vol_close(g4a["ver_ev"]["volume_mm3"], g4a_expected_vol, "g4a-ver-vol")
        assert_vol_close(g4a_exec["surface_area_mm2"], g4a_expected_area, "g4a-exec-area")
        assert_bbox_close(g4a_exec["bbox_mm"], [320.0, 0.0, -40.0, 400.0, 20.0, 0.0], "g4a-bbox")
        summary["cases"].append({
            "case": "4a-inner-loop-hollow-ring",
            "execute_op": g4a["execute_op"],
            "verify_op": g4a["verify_op"],
            "body_id": g4a_exec["body_id"],
            "volume_mm3": g4a_exec["volume_mm3"],
            "surface_area_mm2": g4a_exec["surface_area_mm2"],
            "checks": g4a["checks"],
            "status": "PASS",
        })

        g4b_expected_vols = sorted([1920.0 * math.pi, 3200.0 * math.pi])
        g4b_expected_total = 5120.0 * math.pi
        g4b = apply_revolve(
            "g4b-multi-region",
            revision_id=revision,
            sketch_id=sk_id("sk_z3_multi"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[500.0, 0.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=0.0,
            end_angle_deg=180.0,
        )
        revision = g4b["revision_id"]
        g4b_exec = g4b["exec_res"]
        assert_revolve_native_feature(g4b_exec, "g4b")
        assert g4b_exec["profile_analysis"]["outer_loop_count"] == 2
        assert g4b_exec["profile_analysis"]["inner_loop_count"] == 0
        assert g4b_exec.get("body_id") is None, g4b_exec.get("body_id")
        assert len(g4b_exec["body_ids"]) == 2 and len(g4b_exec["bodies"]) == 2
        assert all(b["is_solid"] is True for b in g4b_exec["bodies"])
        actual_g4b_vols = sorted(float(b["volume_mm3"]) for b in g4b_exec["bodies"])
        for idx, (av, ev) in enumerate(zip(actual_g4b_vols, g4b_expected_vols)):
            assert_vol_close(av, ev, f"g4b-body-{idx}-vol")
        assert_vol_close(g4b_exec["volume_mm3"], g4b_expected_total, "g4b-total-vol")
        assert_vol_close(g4b["ver_ev"]["volume_mm3"], g4b_expected_total, "g4b-ver-total-vol")
        assert_bbox_close(g4b_exec["bbox_mm"], [456.0, 0.0, -44.0, 544.0, 10.0, 0.0], "g4b-bbox")
        summary["cases"].append({
            "case": "4b-multi-region-dual-solid",
            "execute_op": g4b["execute_op"],
            "verify_op": g4b["verify_op"],
            "body_ids": g4b_exec["body_ids"],
            "individual_volumes_mm3": actual_g4b_vols,
            "total_volume_mm3": g4b_exec["volume_mm3"],
            "checks": g4b["checks"],
            "status": "PASS",
        })

        # === Group 5: 360 Circular Torus, 360 Elliptical Torus (0 edges!) & Axis-Touching Cone (Zone 4) ===
        g5a_vol = 1500.0 * (math.pi ** 2)
        g5a_area = 600.0 * (math.pi ** 2)
        g5a = apply_revolve(
            "g5a-torus-circ",
            revision_id=revision,
            sketch_id=sk_id("sk_z4_torus_circ"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[0.0, 200.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=0.0,
            end_angle_deg=360.0,
        )
        revision = g5a["revision_id"]
        g5a_exec = g5a["exec_res"]
        torus_circ_body_id = g5a_exec["body_id"]
        assert_revolve_native_feature(g5a_exec, "g5a")
        assert torus_circ_body_id is not None and len(g5a_exec["body_ids"]) == 1
        assert_vol_close(g5a_exec["volume_mm3"], g5a_vol, "g5a-exec-vol")
        assert_vol_close(g5a["ver_ev"]["volume_mm3"], g5a_vol, "g5a-ver-vol")
        assert_vol_close(g5a_exec["surface_area_mm2"], g5a_area, "g5a-exec-area")
        assert_vol_close(g5a["ver_ev"]["surface_area_mm2"], g5a_area, "g5a-ver-area")
        assert_bbox_close(g5a_exec["bbox_mm"], [-35.0, 195.0, -35.0, 35.0, 205.0, 35.0], "g5a-bbox", tol=2e-2)
        assert_result_body_topology(g5a_exec, 1, 0, "g5a-topo")
        g5a_live = body_by_id(read("nx_inspect_part", **creds), torus_circ_body_id)
        assert len(g5a_live["faces"]) == 1 and len(g5a_live["edges"]) == 0, (len(g5a_live["faces"]), len(g5a_live["edges"]))
        summary["cases"].append({
            "case": "5a-torus-circular-360",
            "execute_op": g5a["execute_op"],
            "verify_op": g5a["verify_op"],
            "body_id": torus_circ_body_id,
            "volume_mm3": g5a_exec["volume_mm3"],
            "surface_area_mm2": g5a_exec["surface_area_mm2"],
            "face_count": 1,
            "edge_count": 0,
            "checks": g5a["checks"],
            "status": "PASS",
        })

        g5b_vol = 1440.0 * (math.pi ** 2)
        ellip_len = float(fixture["sketches"]["sk_z4_torus_ellip"]["expected_curve_length_mm"])
        g5b_area = 2.0 * math.pi * 30.0 * ellip_len
        g5b = apply_revolve(
            "g5b-torus-ellip",
            revision_id=revision,
            sketch_id=sk_id("sk_z4_torus_ellip"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[140.0, 200.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=-180.0,
            end_angle_deg=180.0,
        )
        revision = g5b["revision_id"]
        g5b_exec = g5b["exec_res"]
        torus_ellip_body_id = g5b_exec["body_id"]
        assert_revolve_native_feature(g5b_exec, "g5b")
        assert torus_ellip_body_id is not None and len(g5b_exec["body_ids"]) == 1
        assert_vol_close(g5b_exec["volume_mm3"], g5b_vol, "g5b-exec-vol", tol=0.01)
        assert_vol_close(g5b["ver_ev"]["volume_mm3"], g5b_vol, "g5b-ver-vol", tol=0.01)
        assert_vol_close(g5b_exec["surface_area_mm2"], g5b_area, "g5b-exec-area", tol=0.5)
        assert_bbox_close(g5b_exec["bbox_mm"], [104.0, 196.0, -36.0, 176.0, 204.0, 36.0], "g5b-bbox", tol=2e-2)
        assert_result_body_topology(g5b_exec, 1, 0, "g5b-topo")
        g5b_live = body_by_id(read("nx_inspect_part", **creds), torus_ellip_body_id)
        assert len(g5b_live["faces"]) == 1 and len(g5b_live["edges"]) == 0, (len(g5b_live["faces"]), len(g5b_live["edges"]))
        summary["cases"].append({
            "case": "5b-torus-elliptical-360",
            "execute_op": g5b["execute_op"],
            "verify_op": g5b["verify_op"],
            "body_id": torus_ellip_body_id,
            "volume_mm3": g5b_exec["volume_mm3"],
            "surface_area_mm2": g5b_exec["surface_area_mm2"],
            "face_count": 1,
            "edge_count": 0,
            "checks": g5b["checks"],
            "status": "PASS",
        })

        g5c_vol = (2000.0 / 3.0) * math.pi
        g5c_area = 100.0 * math.pi * (1.0 + math.sqrt(5.0))
        g5c = apply_revolve(
            "g5c-cone",
            revision_id=revision,
            sketch_id=sk_id("sk_z4_cone"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[240.0, 200.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=0.0,
            end_angle_deg=360.0,
        )
        revision = g5c["revision_id"]
        g5c_exec = g5c["exec_res"]
        cone_body_id = g5c_exec["body_id"]
        assert_revolve_native_feature(g5c_exec, "g5c")
        assert cone_body_id is not None and len(g5c_exec["body_ids"]) == 1
        assert_vol_close(g5c_exec["volume_mm3"], g5c_vol, "g5c-exec-vol")
        assert_vol_close(g5c["ver_ev"]["volume_mm3"], g5c_vol, "g5c-ver-vol")
        assert_vol_close(g5c_exec["surface_area_mm2"], g5c_area, "g5c-exec-area")
        assert_vol_close(g5c["ver_ev"]["surface_area_mm2"], g5c_area, "g5c-ver-area")
        assert_bbox_close(g5c_exec["bbox_mm"], [230.0, 200.0, -10.0, 250.0, 220.0, 10.0], "g5c-bbox", tol=2e-2)
        assert_result_body_topology(g5c_exec, 2, 1, "g5c-topo")
        g5c_live = body_by_id(read("nx_inspect_part", **creds), cone_body_id)
        assert len(g5c_live["faces"]) == 2 and len(g5c_live["edges"]) == 1, (len(g5c_live["faces"]), len(g5c_live["edges"]))
        summary["cases"].append({
            "case": "5c-axis-touching-cone-360",
            "execute_op": g5c["execute_op"],
            "verify_op": g5c["verify_op"],
            "body_id": cone_body_id,
            "volume_mm3": g5c_exec["volume_mm3"],
            "surface_area_mm2": g5c_exec["surface_area_mm2"],
            "face_count": 2,
            "edge_count": 1,
            "checks": g5c["checks"],
            "status": "PASS",
        })

        # === Group 6: Open, Mixed & Spline Sheet Outputs + nx_query_faces Sheet Isolation (Zone 5) ===
        g6a_area = 125.0 * math.pi + 50.0 * (math.pi ** 2)
        g6a = apply_revolve(
            "g6a-sheet-open",
            revision_id=revision,
            sketch_id=sk_id("sk_z5_sheet_open"),
            mode="create",
            profile_output="sheet",
            axis_point_mm=[0.0, 400.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=0.0,
            end_angle_deg=180.0,
        )
        revision = g6a["revision_id"]
        g6a_exec = g6a["exec_res"]
        assert_revolve_native_feature(g6a_exec, "g6a")
        assert g6a_exec["body_id"] is not None and len(g6a_exec["body_ids"]) == 1
        assert g6a_exec["bodies"][0]["is_solid"] is False and g6a_exec["bodies"][0].get("volume_mm3") is None
        assert g6a_exec.get("volume_mm3") is None
        assert_vol_close(g6a_exec["surface_area_mm2"], g6a_area, "g6a-exec-area")
        assert_vol_close(g6a["ver_ev"]["surface_area_mm2"], g6a_area, "g6a-ver-area")
        assert_bbox_close(g6a_exec["bbox_mm"], [-20.0, 400.0, -20.0, 20.0, 415.0, 0.0], "g6a-bbox", tol=2e-2)
        sheet_open_body_id = g6a_exec["body_id"]
        summary["cases"].append({
            "case": "6a-sheet-open-line-arc",
            "execute_op": g6a["execute_op"],
            "verify_op": g6a["verify_op"],
            "body_id": sheet_open_body_id,
            "surface_area_mm2": g6a_exec["surface_area_mm2"],
            "expected_area_mm2": g6a_area,
            "checks": g6a["checks"],
            "status": "PASS",
        })

        g6b_areas_expected = sorted([150.0 * math.pi, 180.0 * (math.pi ** 2)])
        g6b_area = sum(g6b_areas_expected)
        g6b = apply_revolve(
            "g6b-sheet-mixed",
            revision_id=revision,
            sketch_id=sk_id("sk_z5_sheet_mixed"),
            mode="create",
            profile_output="sheet",
            axis_point_mm=[100.0, 400.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=0.0,
            end_angle_deg=180.0,
        )
        revision = g6b["revision_id"]
        g6b_exec = g6b["exec_res"]
        assert_revolve_native_feature(g6b_exec, "g6b")
        assert g6b_exec["profile_analysis"]["open_component_count"] == 1
        assert g6b_exec["profile_analysis"]["valid_closed_component_count"] == 1
        assert g6b_exec.get("body_id") is None, g6b_exec.get("body_id")
        assert len(g6b_exec["body_ids"]) == 2 and len(g6b_exec["bodies"]) == 2
        assert all(b["is_solid"] is False and b.get("volume_mm3") is None for b in g6b_exec["bodies"])
        assert g6b_exec.get("volume_mm3") is None
        assert_vol_close(g6b_exec["surface_area_mm2"], g6b_area, "g6b-exec-area")
        assert_vol_close(g6b["ver_ev"]["surface_area_mm2"], g6b_area, "g6b-ver-area")
        g6b_rg_bodies = (g6b_exec.get("result_geometry") or {}).get("bodies") or []
        assert len(g6b_rg_bodies) == 2
        actual_g6b_areas = sorted(float(b["surface_area_mm2"]) for b in g6b_rg_bodies)
        for idx, (aa, ea) in enumerate(zip(actual_g6b_areas, g6b_areas_expected)):
            assert_vol_close(aa, ea, f"g6b-sheet-body-{idx}-area")
        assert_bbox_close(g6b_exec["bbox_mm"], [67.0, 400.0, -33.0, 133.0, 410.0, 0.0], "g6b-bbox", tol=2e-2)
        summary["cases"].append({
            "case": "6b-sheet-mixed-dual-body",
            "execute_op": g6b["execute_op"],
            "verify_op": g6b["verify_op"],
            "body_ids": g6b_exec["body_ids"],
            "individual_areas_mm2": actual_g6b_areas,
            "surface_area_mm2": g6b_exec["surface_area_mm2"],
            "checks": g6b["checks"],
            "status": "PASS",
        })

        g6c_expected_area = float(fixture["sketches"]["sk_z5_sheet_spline"]["expected_revolve_180_area_mm2"])
        assert math.isfinite(g6c_expected_area) and g6c_expected_area > 500.0, g6c_expected_area
        g6c = apply_revolve(
            "g6c-sheet-spline",
            revision_id=revision,
            sketch_id=sk_id("sk_z5_sheet_spline"),
            mode="create",
            profile_output="sheet",
            axis_point_mm=[220.0, 400.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=0.0,
            end_angle_deg=180.0,
        )
        revision = g6c["revision_id"]
        g6c_exec = g6c["exec_res"]
        assert_revolve_native_feature(g6c_exec, "g6c")
        assert g6c_exec["body_id"] is not None and len(g6c_exec["body_ids"]) == 1
        assert g6c_exec["bodies"][0]["is_solid"] is False and g6c_exec["bodies"][0].get("volume_mm3") is None
        assert g6c_exec.get("volume_mm3") is None
        g6c_area = float(g6c_exec["surface_area_mm2"])
        assert_vol_close(g6c_area, g6c_expected_area, "g6c-exec-area", tol=0.05)
        assert_vol_close(g6c["ver_ev"]["surface_area_mm2"], g6c_expected_area, "g6c-ver-area", tol=0.05)

        sheet_body_ids = set(g6a_exec["body_ids"]) | set(g6b_exec["body_ids"]) | set(g6c_exec["body_ids"])
        assert len(sheet_body_ids) == 4, len(sheet_body_ids)

        q_all_planar = read("nx_query_faces", **creds, revision_id=revision, selector="all_planar")
        assert q_all_planar.get("selection_status") == "all", safe_err_summary("g6-all-planar", q_all_planar)
        q_all_cands = q_all_planar.get("candidates") or []
        assert len(q_all_cands) > 0, safe_err_summary("g6-all-planar", q_all_planar)
        q_all_body_ids = {c["body_id"] for c in q_all_cands}
        assert q_all_body_ids.isdisjoint(sheet_body_ids), (
            "sheet bodies leaked into nx_query_faces(all_planar)",
            sorted(q_all_body_ids & sheet_body_ids),
        )
        q_sheet_err, q_sheet_body = client.call(
            "nx_query_faces",
            dict(creds, revision_id=revision, selector="all_planar", body_id=sheet_open_body_id),
        )
        assert q_sheet_err is True, safe_err_summary("g6-query-sheet-body", q_sheet_body)
        q_sheet_code = (q_sheet_body.get("error") or {}).get("code")
        assert q_sheet_code == "UNSUPPORTED_BODY", safe_err_summary("g6-query-sheet-body", q_sheet_body)
        summary["cases"].append({
            "case": "6c-sheet-spline-and-query-faces-isolation",
            "execute_op": g6c["execute_op"],
            "verify_op": g6c["verify_op"],
            "spline_area_mm2": g6c_area,
            "expected_spline_area_mm2": g6c_expected_area,
            "all_planar_candidate_count": len(q_all_cands),
            "sheet_query_error_code": q_sheet_code,
            "sheet_body_ids": sorted(sheet_body_ids),
            "status": "PASS",
        })

        # === Group 7: 30-deg Inclined Datum Plane Sketch + Coplanar & Off-Plane Axis Tests (Zone 6) ===
        dp_rec = fixture["datum_planes"]["DP_Z6_INCLINED"]
        dp_origin = [float(x) for x in dp_rec["origin_mm"]]
        dp_y_axis = [float(x) for x in dp_rec["y_axis_world"]]

        g7_off_dir_oid, g7_off_dir_code, _, _, _ = operation(
            "nx_prepare_revolve",
            "g7-offplane-world-z",
            failure="REVOLVE_AXIS_NOT_IN_SKETCH_PLANE",
            revision_id=revision,
            sketch_id=sk_id("sk_z6_inclined"),
            mode="create",
            profile_output="solid",
            axis_point_mm=dp_origin,
            axis_direction=[0.0, 0.0, 1.0],
            start_angle_deg=0.0,
            end_angle_deg=90.0,
        )
        g7_off_pt_oid, g7_off_pt_code, _, _, _ = operation(
            "nx_prepare_revolve",
            "g7-offplane-shifted-origin",
            failure="REVOLVE_AXIS_NOT_IN_SKETCH_PLANE",
            revision_id=revision,
            sketch_id=sk_id("sk_z6_inclined"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[dp_origin[0], dp_origin[1], dp_origin[2] + 10.0],
            axis_direction=dp_y_axis,
            start_angle_deg=0.0,
            end_angle_deg=90.0,
        )
        assert read("nx_inspect_part", **creds)["revision_id"] == revision

        g7_expected_vol = (5000.0 / 3.0) * math.pi
        g7_expected_area = 200.0 + (2000.0 / 3.0) * math.pi
        g7 = apply_revolve(
            "g7-inclined-coplanar-neg",
            revision_id=revision,
            sketch_id=sk_id("sk_z6_inclined"),
            mode="create",
            profile_output="solid",
            axis_point_mm=dp_origin,
            axis_direction=dp_y_axis,
            start_angle_deg=60.0,
            end_angle_deg=-60.0,
        )
        revision = g7["revision_id"]
        g7_exec = g7["exec_res"]
        assert_revolve_native_feature(g7_exec, "g7")
        assert g7_exec["body_id"] is not None and len(g7_exec["body_ids"]) == 1
        assert abs(float(g7_exec["signed_span_deg"]) - (-120.0)) <= 1e-6
        assert_vec_close(
            g7_exec["native_axis_direction"],
            [-dp_y_axis[0], -dp_y_axis[1], -dp_y_axis[2]],
            "g7-native-axis",
        )
        assert abs(float(g7_exec["native_start_angle_deg"]) - (-60.0)) <= 1e-6
        assert abs(float(g7_exec["native_end_angle_deg"]) - 60.0) <= 1e-6
        assert_vol_close(g7_exec["volume_mm3"], g7_expected_vol, "g7-exec-vol")
        assert_vol_close(g7["ver_ev"]["volume_mm3"], g7_expected_vol, "g7-ver-vol")
        assert_vol_close(g7_exec["surface_area_mm2"], g7_expected_area, "g7-exec-area")
        part_g7 = read("nx_inspect_part", **creds)
        assert {b["journal_id"] for b in part_g7["bodies"] if b["is_solid"] is False} == sheet_body_ids
        assert_bystander_preserved(part_g7, blk_bystander_id, "g7")
        summary["cases"].append({
            "case": "7-inclined-datum-plane-coplanar-and-off-plane-axes",
            "offplane_dir_op": g7_off_dir_oid,
            "offplane_dir_code": g7_off_dir_code,
            "offplane_pt_op": g7_off_pt_oid,
            "offplane_pt_code": g7_off_pt_code,
            "execute_op": g7["execute_op"],
            "verify_op": g7["verify_op"],
            "body_id": g7_exec["body_id"],
            "volume_mm3": g7_exec["volume_mm3"],
            "checks": g7["checks"],
            "status": "PASS",
        })

        # Prepare an unexecuted plan on sk_postreopen before Group 8 so Group 10 proves STALE_PLAN cleanly.
        _, stale_prep_res, _, _ = operation(
            "nx_prepare_revolve",
            "g10-prep-will-be-stale",
            revision_id=revision,
            sketch_id=sk_id("sk_postreopen"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[640.0, 1200.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=-30.0,
            end_angle_deg=90.0,
        )
        stale_plan_id = (stale_prep_res.get("plan") or stale_prep_res).get("plan_id") or stale_prep_res["plan_id"]

        # === Group 8: Finite Boolean unite, subtract, and 1->2 split subtract (Zone 7) ===
        g8a_expected_vol = 72000.0 + 1000.0 * math.pi
        g8a = apply_revolve(
            "g8a-unite",
            revision_id=revision,
            sketch_id=sk_id("sk_z7_unite"),
            mode="unite",
            profile_output="solid",
            axis_point_mm=[0.0, 800.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=-90.0,
            end_angle_deg=30.0,
            target_body_id=blk_z7_unite_id,
        )
        revision = g8a["revision_id"]
        g8a_exec = g8a["exec_res"]
        assert_revolve_native_feature(g8a_exec, "g8a")
        assert g8a_exec["body_ids"] == [blk_z7_unite_id] and g8a_exec["body_id"] == blk_z7_unite_id
        assert_vol_close(g8a_exec["volume_mm3"], g8a_expected_vol, "g8a-unite-vol")
        assert_vol_close(g8a["ver_ev"]["volume_mm3"], g8a_expected_vol, "g8a-ver-vol")
        assert_bbox_close(g8a_exec["bbox_mm"], [-20.0, 780.0, -30.0, 40.0, 820.0, 25.0], "g8a-unite-bbox")
        assert_bystander_preserved(read("nx_inspect_part", **creds), blk_bystander_id, "g8a")
        summary["cases"].append({
            "case": "8a-boolean-finite-unite",
            "execute_op": g8a["execute_op"],
            "verify_op": g8a["verify_op"],
            "body_id": g8a_exec["body_id"],
            "volume_mm3": g8a_exec["volume_mm3"],
            "expected_volume_mm3": g8a_expected_vol,
            "checks": g8a["checks"],
            "status": "PASS",
        })

        g8b_expected_vol = 72000.0 - (2000.0 / 3.0) * math.pi
        g8b = apply_revolve(
            "g8b-subtract",
            revision_id=revision,
            sketch_id=sk_id("sk_z7_sub"),
            mode="subtract",
            profile_output="solid",
            axis_point_mm=[200.0, 800.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=-15.0,
            end_angle_deg=60.0,
            target_body_id=blk_z7_sub_id,
        )
        revision = g8b["revision_id"]
        g8b_exec = g8b["exec_res"]
        assert_revolve_native_feature(g8b_exec, "g8b")
        assert g8b_exec["body_ids"] == [blk_z7_sub_id] and g8b_exec["body_id"] == blk_z7_sub_id
        assert_vol_close(g8b_exec["volume_mm3"], g8b_expected_vol, "g8b-sub-vol")
        assert_vol_close(g8b["ver_ev"]["volume_mm3"], g8b_expected_vol, "g8b-ver-vol")
        assert_bbox_close(g8b_exec["bbox_mm"], [180.0, 780.0, -30.0, 240.0, 820.0, 0.0], "g8b-sub-bbox")
        assert_bystander_preserved(read("nx_inspect_part", **creds), blk_bystander_id, "g8b")
        summary["cases"].append({
            "case": "8b-boolean-finite-subtract",
            "execute_op": g8b["execute_op"],
            "verify_op": g8b["verify_op"],
            "body_id": g8b_exec["body_id"],
            "volume_mm3": g8b_exec["volume_mm3"],
            "expected_volume_mm3": g8b_expected_vol,
            "checks": g8b["checks"],
            "status": "PASS",
        })

        g8c = apply_revolve(
            "g8c-split-subtract",
            revision_id=revision,
            sketch_id=sk_id("sk_z7_split"),
            mode="subtract",
            profile_output="solid",
            axis_point_mm=[400.0, 800.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=-10.0,
            end_angle_deg=90.0,
            target_body_id=blk_z7_split_id,
        )
        revision = g8c["revision_id"]
        g8c_exec = g8c["exec_res"]
        split_body_ids = list(g8c_exec["body_ids"])
        assert_revolve_native_feature(g8c_exec, "g8c")
        assert g8c_exec.get("body_id") is None, g8c_exec.get("body_id")
        assert len(split_body_ids) == 2 and len(set(split_body_ids)) == 2 and len(g8c_exec["bodies"]) == 2
        assert blk_z7_split_id in split_body_ids, (blk_z7_split_id, split_body_ids)
        exec_split_by_id = {b["journal_id"]: b for b in g8c_exec["bodies"]}
        assert set(exec_split_by_id) == set(split_body_ids), (sorted(exec_split_by_id), split_body_ids)
        assert all(b["is_solid"] is True for b in g8c_exec["bodies"])
        split_vols = sorted(float(b["volume_mm3"]) for b in g8c_exec["bodies"])
        assert_vol_close(split_vols[0], 1120.0, "g8c-split-half-0")
        assert_vol_close(split_vols[1], 1120.0, "g8c-split-half-1")
        assert_vol_close(g8c_exec["volume_mm3"], 2240.0, "g8c-split-total")
        assert_vol_close(g8c["ver_ev"]["volume_mm3"], 2240.0, "g8c-ver-total")
        part_g8c = read("nx_inspect_part", **creds)
        inspected_split_by_id = {sbid: body_by_id(part_g8c, sbid) for sbid in split_body_ids}
        assert set(inspected_split_by_id) == set(split_body_ids)
        for sbid in split_body_ids:
            eb = exec_split_by_id[sbid]
            ib = inspected_split_by_id[sbid]
            assert ib["is_solid"] is True
            assert_vol_close(ib["volume_mm3"], float(eb["volume_mm3"]), f"g8c-inspected-vol-{sbid}", tol=1e-2)
            assert_bbox_close(body_bbox(ib), body_bbox(eb), f"g8c-inspected-bbox-{sbid}", tol=1e-3)
        assert_bystander_preserved(part_g8c, blk_bystander_id, "g8c")
        summary["cases"].append({
            "case": "8c-boolean-split-subtract",
            "execute_op": g8c["execute_op"],
            "verify_op": g8c["verify_op"],
            "body_ids": split_body_ids,
            "individual_volumes_mm3": split_vols,
            "total_volume_mm3": g8c_exec["volume_mm3"],
            "checks": g8c["checks"],
            "status": "PASS",
        })

        # === Group 9: M4 FACE_SELECTOR Sketch + Subtract Revolve + M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED (Zone 8) ===
        q_m4 = read(
            "nx_query_faces",
            **creds,
            revision_id=revision,
            selector="outermost positive Z side",
            body_id=blk_z8_m4_id,
        )
        assert q_m4.get("selection_status") == "unique" and len(q_m4.get("candidates") or []) == 1, safe_err_summary("g9-query-m4", q_m4)
        m4_cand = q_m4["candidates"][0]
        m4_frame = m4_cand["frame"]
        m4_delta = [float(m4_cand["centroid_mm"][i]) - float(m4_frame["origin_mm"][i]) for i in range(3)]
        m4_offset = [
            round(dot(m4_delta, [float(x) for x in m4_frame["x_axis_world"]]), 6),
            round(dot(m4_delta, [float(x) for x in m4_frame["y_axis_world"]]), 6),
        ]

        g9_sk_prep_oid, g9_sk_prep_res, _, _ = operation(
            "nx_prepare_sketch",
            "g9-prep-m4-sketch",
            revision_id=revision,
            support_face_selector="outermost positive Z side",
            support_body_id=blk_z8_m4_id,
            face_origin_offset_mm=m4_offset,
            constraint_mode="legacy_driving",
            geometries=[
                {
                    "id": "m4_cut_rect",
                    "type": "rectangle",
                    "corner_mm": [8.0, -5.0],
                    "width_mm": 10.0,
                    "height_mm": 10.0,
                },
            ],
        )
        g9_sk_plan_id = (g9_sk_prep_res.get("plan") or g9_sk_prep_res).get("plan_id") or g9_sk_prep_res["plan_id"]
        g9_sk = execute_and_verify("g9-m4-sketch", g9_sk_plan_id, revision, required_checks=CORE_SKETCH_CHECKS)
        revision = g9_sk["revision_id"]
        m4_sketch_id = g9_sk["exec_res"]["sketch_id"]

        sk_m4_before = inspect_sk(m4_sketch_id)
        sup_m4_before = sk_m4_before.get("support_association") or {}
        assert sup_m4_before.get("support_kind") == "FACE_SELECTOR", redact_safe(sup_m4_before)
        assert sup_m4_before.get("in_face_domain") is True, redact_safe(sup_m4_before)
        assert m4_own_cut_ids(sk_m4_before) == [], m4_own_cut_ids(sk_m4_before)

        m4_sk_frame = sk_m4_before.get("support_frame") or sup_m4_before.get("support_frame") or {}
        m4_axis_origin = [float(v) for v in m4_sk_frame["origin_mm"]]
        m4_axis_dir = [float(v) for v in m4_sk_frame["y_axis_world"]]

        m4_driving = g9_sk["exec_res"].get("driving_dimensions") or []
        m4_width_hits = [
            d for d in m4_driving
            if d.get("constraint_type") == "HorizontalDim" and d.get("role") == "width"
        ]
        assert len(m4_width_hits) == 1, redact_safe(m4_driving)
        m4_width_cid = m4_width_hits[0]["constraint_id"]

        g9_expected_vol = 108000.0 - (1300.0 / 3.0) * math.pi
        g9_cut = apply_revolve(
            "g9-m4-sub-revolve",
            revision_id=revision,
            required_checks=CORE_REVOLVE_CHECKS + ("support_association",),
            sketch_id=m4_sketch_id,
            mode="subtract",
            profile_output="solid",
            axis_point_mm=m4_axis_origin,
            axis_direction=m4_axis_dir,
            start_angle_deg=-15.0,
            end_angle_deg=60.0,
            target_body_id=blk_z8_m4_id,
        )
        revision = g9_cut["revision_id"]
        g9_cut_exec = g9_cut["exec_res"]
        g9_cut_feature_id = g9_cut_exec["feature_id"]
        assert_revolve_native_feature(g9_cut_exec, "g9-m4-cut")
        assert g9_cut_exec["body_ids"] == [blk_z8_m4_id]
        assert_vol_close(g9_cut_exec["volume_mm3"], g9_expected_vol, "g9-m4-vol")
        assert_vol_close(g9_cut["ver_ev"]["volume_mm3"], g9_expected_vol, "g9-m4-ver-vol")

        sk_m4_after = inspect_sk(m4_sketch_id)
        sup_m4_after = sk_m4_after.get("support_association") or {}
        assert sup_m4_after.get("support_kind") == "FACE_SELECTOR", redact_safe(sup_m4_after)
        assert sup_m4_after.get("in_face_domain") is True, redact_safe(sup_m4_after)
        assert m4_own_cut_ids(sk_m4_after) == [g9_cut_feature_id], (
            m4_own_cut_ids(sk_m4_after),
            g9_cut_feature_id,
        )

        g9_rej_oid, g9_rej_code, _, _, _ = operation(
            "nx_prepare_operation",
            "g9-m4-cut-edit-reject",
            failure="M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
            revision_id=revision,
            sketch_id=m4_sketch_id,
            constraint_id=m4_width_cid,
            value="12",
            unit="mm",
        )
        assert read("nx_inspect_part", **creds)["revision_id"] == revision
        summary["cases"].append({
            "case": "9-m4-face-selector-sketch-subtract-revolve-and-edit-guard",
            "sketch_prepare_op": g9_sk_prep_oid,
            "sketch_exec_op": g9_sk["execute_op"],
            "m4_sketch_id": m4_sketch_id,
            "cut_feature_id": g9_cut_feature_id,
            "cut_exec_op": g9_cut["execute_op"],
            "cut_verify_op": g9_cut["verify_op"],
            "m4_volume_after_mm3": g9_cut_exec["volume_mm3"],
            "in_face_domain_after_cut": sup_m4_after.get("in_face_domain"),
            "own_cut_feature_journal_ids_after_cut": m4_own_cut_ids(sk_m4_after),
            "edit_reject_op": g9_rej_oid,
            "edit_reject_code": g9_rej_code,
            "status": "PASS",
        })

        # === Group 10: Negative Rejections, Plan Lifecycle & Non-Halting Verify Mismatch ===
        rpc_invalid_cases = [
            ("sheet-unite", {
                "sketch_id": sk_id("sk_z5_sheet_open"), "mode": "unite", "profile_output": "sheet",
                "axis_point_mm": [0.0, 400.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": 0.0, "end_angle_deg": 90.0, "target_body_id": blk_z7_unite_id,
            }),
            ("sheet-subtract", {
                "sketch_id": sk_id("sk_z5_sheet_open"), "mode": "subtract", "profile_output": "sheet",
                "axis_point_mm": [0.0, 400.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": 0.0, "end_angle_deg": 90.0, "target_body_id": blk_z7_sub_id,
            }),
            ("create-with-target", {
                "sketch_id": sk_id("sk_z1_basic"), "mode": "create", "profile_output": "solid",
                "axis_point_mm": [0.0, 0.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": 0.0, "end_angle_deg": 90.0, "target_body_id": blk_z7_unite_id,
            }),
            ("unite-missing-target", {
                "sketch_id": sk_id("sk_z7_unite"), "mode": "unite", "profile_output": "solid",
                "axis_point_mm": [0.0, 800.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": 0.0, "end_angle_deg": 90.0,
            }),
            ("subtract-missing-target", {
                "sketch_id": sk_id("sk_z7_sub"), "mode": "subtract", "profile_output": "solid",
                "axis_point_mm": [200.0, 800.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": 0.0, "end_angle_deg": 90.0,
            }),
            ("zero-axis-dir", {
                "sketch_id": sk_id("sk_z1_basic"), "mode": "create", "profile_output": "solid",
                "axis_point_mm": [0.0, 0.0, 0.0], "axis_direction": [0.0, 0.0, 0.0],
                "start_angle_deg": 0.0, "end_angle_deg": 90.0,
            }),
            ("angle-above-360", {
                "sketch_id": sk_id("sk_z1_basic"), "mode": "create", "profile_output": "solid",
                "axis_point_mm": [0.0, 0.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": 0.0, "end_angle_deg": 360.1,
            }),
            ("angle-below-minus360", {
                "sketch_id": sk_id("sk_z1_basic"), "mode": "create", "profile_output": "solid",
                "axis_point_mm": [0.0, 0.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": -360.1, "end_angle_deg": 0.0,
            }),
            ("span-above-360", {
                "sketch_id": sk_id("sk_z1_basic"), "mode": "create", "profile_output": "solid",
                "axis_point_mm": [0.0, 0.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": -200.0, "end_angle_deg": 200.0,
            }),
            ("zero-span", {
                "sketch_id": sk_id("sk_z1_basic"), "mode": "create", "profile_output": "solid",
                "axis_point_mm": [0.0, 0.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": 45.0, "end_angle_deg": 45.0,
            }),
        ]
        rpc_rejected = []
        for tag, payload in rpc_invalid_cases:
            rpc_err = client.call_expect_rpc_error(
                "nx_prepare_revolve",
                dict(creds, operation_id=f"v5p4t28-g10-{tag}-{uuid.uuid4().hex[:10]}", revision_id=revision, **payload),
            )
            assert rpc_err.get("code") == -32602, (tag, redact_safe(rpc_err))
            rpc_rejected.append({"case": tag, "code": rpc_err["code"]})

        bridge_reject_cases = [
            ("off-plane-axis", "REVOLVE_AXIS_NOT_IN_SKETCH_PLANE", {
                "sketch_id": sk_id("sk_z1_basic"), "mode": "create", "profile_output": "solid",
                "axis_point_mm": [0.0, 0.0, 0.0], "axis_direction": [0.0, 0.0, 1.0],
                "start_angle_deg": 0.0, "end_angle_deg": 90.0,
            }),
            ("open-for-solid", "UNSUPPORTED_PROFILE", {
                "sketch_id": sk_id("sk_z5_sheet_open"), "mode": "create", "profile_output": "solid",
                "axis_point_mm": [0.0, 400.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": 0.0, "end_angle_deg": 180.0,
            }),
            ("branch-for-solid", "UNSUPPORTED_PROFILE", {
                "sketch_id": sk_id("sk_invalid_branch"), "mode": "create", "profile_output": "solid",
                "axis_point_mm": [700.0, 1200.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": 0.0, "end_angle_deg": 90.0,
            }),
            ("ref-only-for-solid", "UNSUPPORTED_PROFILE", {
                "sketch_id": sk_id("sk_invalid_ref_only"), "mode": "create", "profile_output": "solid",
                "axis_point_mm": [740.0, 1200.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": 0.0, "end_angle_deg": 90.0,
            }),
            ("body-not-found", "BODY_NOT_FOUND", {
                "sketch_id": sk_id("sk_z7_sub"), "mode": "subtract", "profile_output": "solid",
                "axis_point_mm": [200.0, 800.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": 0.0, "end_angle_deg": 60.0, "target_body_id": "NONEXISTENT_T28_BODY_99999",
            }),
            ("unsupported-sheet-target", "UNSUPPORTED_BODY", {
                "sketch_id": sk_id("sk_z7_unite"), "mode": "unite", "profile_output": "solid",
                "axis_point_mm": [0.0, 800.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                "start_angle_deg": 0.0, "end_angle_deg": 60.0, "target_body_id": sheet_open_body_id,
            }),
        ]
        bridge_rejected = []
        for tag, exp_code, payload in bridge_reject_cases:
            rej_oid, rej_code, _, _, _ = operation(
                "nx_prepare_revolve", f"g10-{tag}", failure=exp_code, revision_id=revision, **payload
            )
            assert read("nx_inspect_part", **creds)["revision_id"] == revision
            bridge_rejected.append({"case": tag, "operation_id": rej_oid, "code": rej_code})

        stale_oid, stale_code, stale_res, stale_body, _ = operation(
            "nx_execute_plan", "g10-stale-plan", plan_id=stale_plan_id, failure="STALE_PLAN"
        )
        assert stale_body.get("state") == "FAILED", safe_err_summary("g10-stale-plan", stale_body)
        assert stale_res.get("mutation_state") in {None, "UNCHANGED"}, safe_err_summary("g10-stale-plan", stale_res)
        assert read("nx_inspect_part", **creds)["revision_id"] == revision

        used_oid, used_code, _, _, _ = operation(
            "nx_execute_plan", "g10-plan-already-used", plan_id=g2a_plan_id, failure="PLAN_ALREADY_USED"
        )

        # g3_exec_oid created the revolved body before Group 3 resized width 10 -> 16 mm.
        vm_oid, vm_code, vm_res, vm_body, _ = operation(
            "nx_verify_part", "g10-verify-mismatch", execute_operation_id=g3_exec_oid, allow_any_failure=True
        )
        assert vm_body.get("state") == "FAILED", safe_err_summary("g10-verify-mismatch", vm_body)
        assert not vm_body.get("outcome_unknown"), safe_err_summary("g10-verify-mismatch", vm_body)
        assert vm_res.get("verified") is False, safe_err_summary("g10-verify-mismatch", vm_res)
        assert vm_code in {"UG11_VERIFICATION_MISMATCH", "PART_VERIFICATION_FAILED"}, safe_err_summary("g10-verify-mismatch", vm_body)
        assert read("nx_inspect_part", **creds)["revision_id"] == revision

        # Confirm verify mismatch is strictly non-halting: subsequent valid prepare succeeds immediately.
        post_vm_oid, _, _, _ = operation(
            "nx_prepare_revolve",
            "g10-post-vm-valid-prepare",
            revision_id=revision,
            sketch_id=sk_id("sk_postreopen"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[640.0, 1200.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=-30.0,
            end_angle_deg=90.0,
        )
        summary["cases"].append({
            "case": "10-negative-rejections-plan-lifecycle-and-verify-mismatch",
            "rpc_rejected": rpc_rejected,
            "bridge_rejected": bridge_rejected,
            "stale_plan_op": stale_oid,
            "stale_plan_code": stale_code,
            "plan_already_used_op": used_oid,
            "plan_already_used_code": used_code,
            "verify_mismatch_op": vm_oid,
            "verify_mismatch_code": vm_code,
            "post_verify_mismatch_prepare_op": post_vm_oid,
            "status": "PASS",
        })

        # === Group 11: Atomic Rollbacks (Zone 9 + Zone 8 M4) ===
        part_before_11 = read("nx_inspect_part", **creds)
        rb_summary = []
        rollback_cases = (
            (
                "g11a-axis-crossing",
                {
                    "sketch_id": sk_id("sk_z9_cross"), "mode": "create", "profile_output": "solid",
                    "axis_point_mm": [0.0, 1200.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                    "start_angle_deg": 0.0, "end_angle_deg": 180.0,
                },
                "671623",
                None,
            ),
            (
                "g11b-sub-miss",
                {
                    "sketch_id": sk_id("sk_z9_miss"), "mode": "subtract", "profile_output": "solid",
                    "axis_point_mm": [160.0, 1240.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                    "start_angle_deg": 0.0, "end_angle_deg": 180.0, "target_body_id": blk_z9_miss_id,
                },
                "671623",
                None,
            ),
            (
                "g11c-sub-swallow",
                {
                    "sketch_id": sk_id("sk_z9_swallow"), "mode": "subtract", "profile_output": "solid",
                    "axis_point_mm": [320.0, 1200.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                    "start_angle_deg": -15.0, "end_angle_deg": 90.0, "target_body_id": blk_z9_swallow_id,
                },
                "671623",
                None,
            ),
            (
                "g11d-unite-buried",
                {
                    "sketch_id": sk_id("sk_z9_bury"), "mode": "unite", "profile_output": "solid",
                    "axis_point_mm": [480.0, 1200.0, 0.0], "axis_direction": [0.0, 1.0, 0.0],
                    "start_angle_deg": 0.0, "end_angle_deg": 60.0, "target_body_id": blk_z9_bury_id,
                },
                None,
                "F13_REVOLVE_GEOMETRY_READBACK_FAILED",
            ),
            (
                "g11e-m4-sub-miss",
                {
                    "sketch_id": m4_sketch_id, "mode": "subtract", "profile_output": "solid",
                    "axis_point_mm": m4_axis_origin, "axis_direction": m4_axis_dir,
                    "start_angle_deg": -75.0, "end_angle_deg": -15.0, "target_body_id": blk_z8_m4_id,
                },
                "671623",
                None,
            ),
        )
        for tag, payload, expected_nx_code, expected_model_code in rollback_cases:
            pre_rb_revision = revision
            sib_prep_oid = None
            sibling_plan_id = None
            if tag == "g11d-unite-buried":
                sib_prep_oid, sib_prep_res, _, _ = operation(
                    "nx_prepare_revolve",
                    "g11d-sibling-prep",
                    revision_id=pre_rb_revision,
                    sketch_id=sk_id("sk_postreopen"),
                    mode="create",
                    profile_output="solid",
                    axis_point_mm=[640.0, 1200.0, 0.0],
                    axis_direction=[0.0, 1.0, 0.0],
                    start_angle_deg=0.0,
                    end_angle_deg=-90.0,
                )
                sibling_plan_id = (sib_prep_res.get("plan") or sib_prep_res).get("plan_id") or sib_prep_res["plan_id"]
            p_oid, p_res, _, _ = operation("nx_prepare_revolve", f"{tag}-prep", revision_id=pre_rb_revision, **payload)
            p_id = (p_res.get("plan") or p_res).get("plan_id") or p_res["plan_id"]
            e_oid, e_code, e_res, e_body, _ = operation(
                "nx_execute_plan", f"{tag}-exec", plan_id=p_id, allow_any_failure=True
            )
            assert e_body.get("state") == "FAILED", safe_err_summary(tag, e_body)
            assert e_res.get("mutation_state") == "ROLLED_BACK", safe_err_summary(tag, e_res)
            assert e_res.get("operation_phase") == "mutate_and_update", safe_err_summary(tag, e_res)
            assert e_code == "M3_OPERATION_ROLLED_BACK", (tag, e_code, safe_err_summary(tag, e_res))
            rb_adv = e_res.get("rollback_revision_advance") or {}
            assert rb_adv.get("revision_advanced_past_prepared") is True, (tag, redact_safe(rb_adv))
            err_codes = extract_error_codes(e_code, e_res, e_body)
            nx_err = extract_nx_error_code(e_res, e_body)
            if expected_nx_code is not None:
                assert nx_err == expected_nx_code, (tag, nx_err, expected_nx_code, safe_err_summary(tag, e_res))
            if expected_model_code is not None:
                assert e_res.get("model_error_code") == expected_model_code, (
                    tag,
                    e_res.get("model_error_code"),
                    expected_model_code,
                    safe_err_summary(tag, e_res),
                )

            part_after_rb = read("nx_inspect_part", **creds)
            assert int(part_after_rb["revision_id"]) > int(pre_rb_revision), (
                tag,
                pre_rb_revision,
                part_after_rb["revision_id"],
            )
            assert_part_state_restored(part_before_11, part_after_rb, tag)
            revision = part_after_rb["revision_id"]

            rb_entry = {
                "case": tag,
                "prepare_op": p_oid,
                "execute_op": e_oid,
                "error_code": e_code,
                "error_codes": sorted(err_codes),
                "nx_error_code": nx_err,
                "operation_phase": e_res.get("operation_phase"),
                "mutation_state": e_res.get("mutation_state"),
                "revision_before": pre_rb_revision,
                "revision_after": revision,
                "revision_advanced_past_prepared": rb_adv.get("revision_advanced_past_prepared"),
            }
            if tag == "g11d-unite-buried":
                replay_oid, replay_code, _, _, _ = operation(
                    "nx_execute_plan", "g11d-plan-consumed", plan_id=p_id, failure="PLAN_ALREADY_USED"
                )
                sib_oid, sib_code, sib_res, sib_body, _ = operation(
                    "nx_execute_plan", "g11d-sibling-stale", plan_id=sibling_plan_id, failure="STALE_PLAN"
                )
                assert sib_body.get("state") == "FAILED", safe_err_summary("g11d-sibling-stale", sib_body)
                assert sib_res.get("mutation_state") in {None, "UNCHANGED"}, safe_err_summary("g11d-sibling-stale", sib_res)
                assert read("nx_inspect_part", **creds)["revision_id"] == revision
                rb_entry["reused_plan_op"] = replay_oid
                rb_entry["reused_plan_code"] = replay_code
                rb_entry["sibling_prepare_op"] = sib_prep_oid
                rb_entry["sibling_stale_op"] = sib_oid
                rb_entry["sibling_stale_code"] = sib_code
            if tag == "g11e-m4-sub-miss":
                m4_cuts_after_rb = m4_own_cut_ids(inspect_sk(m4_sketch_id))
                assert m4_cuts_after_rb == [g9_cut_feature_id], (
                    "rolled-back M4 cut leaked into own_cut_feature_journal_ids",
                    m4_cuts_after_rb,
                    g9_cut_feature_id,
                )
                rb_entry["own_cut_feature_journal_ids"] = m4_cuts_after_rb
            rb_summary.append(rb_entry)

        summary["cases"].append({
            "case": "11-atomic-rollbacks",
            "rollbacks": rb_summary,
            "status": "PASS",
        })

        # === Group 12: Two-Round Save/Reopen + Post-Reopen Clean Preview & Clean Rollback + Return ===
        part_pre_save = read("nx_inspect_part", **creds)
        solids_pre = [b for b in part_pre_save["bodies"] if b["is_solid"] is True]
        sheets_pre = [b for b in part_pre_save["bodies"] if b["is_solid"] is False]
        assert len(solids_pre) == 19 and len(sheets_pre) == 4, (len(solids_pre), len(sheets_pre))

        save_path.parent.mkdir(parents=True, exist_ok=True)
        old_creds1 = dict(creds)
        save1_oid, saved1, _, _ = operation(
            "nx_save_copy",
            "g12-save-reopen-1",
            target_path=str(save_path),
            reopen=True,
            on_completed=apply_rotated_creds,
        )
        assert saved1["saved"] is True and saved1["reopened"] is True, safe_err_summary("g12-save-reopen-1", saved1)
        assert isinstance(saved1.get("new_ownership_id"), str) and saved1["new_ownership_id"], safe_err_summary("g12-save-reopen-1", saved1)
        assert isinstance(saved1.get("new_binding_epoch"), int) and not isinstance(saved1.get("new_binding_epoch"), bool), safe_err_summary("g12-save-reopen-1", saved1)
        assert creds["ownership_id"] != old_creds1["ownership_id"]
        assert creds["binding_epoch"] > old_creds1["binding_epoch"]
        save1_checks = assert_checks_verified(saved1.get("checks"), "g12-save-reopen-1", required=SAVE_COPY_CHECKS)

        reopened = read("nx_inspect_part", **creds)
        assert reopened["read_effects"]["is_modified_before_read"] is False
        assert reopened["read_effects"]["is_modified_after_read"] is False
        revision = reopened["revision_id"]
        assert len(reopened["bodies"]) == len(part_pre_save["bodies"]) == 23
        assert _num_close(
            strip_session_tags(reopened["bodies"]),
            strip_session_tags(part_pre_save["bodies"]),
            1e-3,
        ), "bodies changed across Round 1 save/reopen"

        # Verify key persisted features after Round 1 reopen: 0-edge tori, cone, split bodies, M4 cut, bystander.
        reopen_tc = body_by_id(reopened, torus_circ_body_id)
        assert len(reopen_tc["faces"]) == 1 and len(reopen_tc["edges"]) == 0
        reopen_te = body_by_id(reopened, torus_ellip_body_id)
        assert len(reopen_te["faces"]) == 1 and len(reopen_te["edges"]) == 0
        reopen_cone = body_by_id(reopened, cone_body_id)
        assert len(reopen_cone["faces"]) == 2 and len(reopen_cone["edges"]) == 1
        for sbid in split_body_ids:
            assert_vol_close(body_by_id(reopened, sbid)["volume_mm3"], 1120.0, f"g12-reopen-split-{sbid}", tol=0.2)
        assert_vol_close(body_by_id(reopened, blk_z8_m4_id)["volume_mm3"], g9_expected_vol, "g12-reopen-m4-vol", tol=0.5)
        assert_bystander_preserved(reopened, blk_bystander_id, "g12-reopen-1")
        sk_m4_reopen = inspect_sk(m4_sketch_id)
        assert (sk_m4_reopen.get("support_association") or {}).get("in_face_domain") is True
        assert m4_own_cut_ids(sk_m4_reopen) == [g9_cut_feature_id]

        # Post-reopen clean preview must preserve is_modified == False; retain plan ID to prove STALE_PLAN after clean rollback.
        clean_prep_oid, clean_prep_res, _, _ = operation(
            "nx_prepare_revolve",
            "g12-clean-reopen-preview",
            revision_id=revision,
            sketch_id=sk_id("sk_postreopen"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[640.0, 1200.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=-30.0,
            end_angle_deg=90.0,
        )
        clean_preview_plan_id = (clean_prep_res.get("plan") or clean_prep_res).get("plan_id") or clean_prep_res["plan_id"]
        after_clean_prep = read("nx_inspect_part", **creds)
        assert after_clean_prep["revision_id"] == revision
        assert after_clean_prep["read_effects"]["is_modified_before_read"] is False
        assert after_clean_prep["read_effects"]["is_modified_after_read"] is False

        # Post-reopen clean buried-unite rollback must restore is_modified == False and advance revision past prepared.
        pre_clean_rb_revision = revision
        clean_rb_p_oid, clean_rb_p_res, _, _ = operation(
            "nx_prepare_revolve",
            "g12-clean-rb-prep",
            revision_id=pre_clean_rb_revision,
            sketch_id=sk_id("sk_z9_bury"),
            mode="unite",
            profile_output="solid",
            axis_point_mm=[480.0, 1200.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=0.0,
            end_angle_deg=60.0,
            target_body_id=blk_z9_bury_id,
        )
        clean_rb_plan_id = (clean_rb_p_res.get("plan") or clean_rb_p_res).get("plan_id") or clean_rb_p_res["plan_id"]
        clean_rb_e_oid, clean_rb_code, clean_rb_res, clean_rb_body, _ = operation(
            "nx_execute_plan", "g12-clean-rb-exec", plan_id=clean_rb_plan_id, allow_any_failure=True
        )
        assert clean_rb_body.get("state") == "FAILED", safe_err_summary("g12-clean-rb-exec", clean_rb_body)
        assert clean_rb_res.get("mutation_state") == "ROLLED_BACK", safe_err_summary("g12-clean-rb-exec", clean_rb_res)
        assert clean_rb_res.get("operation_phase") == "mutate_and_update", safe_err_summary("g12-clean-rb-exec", clean_rb_res)
        assert clean_rb_code == "M3_OPERATION_ROLLED_BACK", (clean_rb_code, safe_err_summary("g12-clean-rb-exec", clean_rb_res))
        assert clean_rb_res.get("model_error_code") == "F13_REVOLVE_GEOMETRY_READBACK_FAILED", safe_err_summary(
            "g12-clean-rb-exec", clean_rb_res
        )
        clean_rb_adv = clean_rb_res.get("rollback_revision_advance") or {}
        assert clean_rb_adv.get("revision_advanced_past_prepared") is True, redact_safe(clean_rb_adv)
        clean_rb_codes = extract_error_codes(clean_rb_code, clean_rb_res, clean_rb_body)
        after_clean_rb = read("nx_inspect_part", **creds)
        assert int(after_clean_rb["revision_id"]) > int(pre_clean_rb_revision), (
            pre_clean_rb_revision,
            after_clean_rb["revision_id"],
        )
        assert after_clean_rb["read_effects"]["is_modified_before_read"] is False
        assert after_clean_rb["read_effects"]["is_modified_after_read"] is False
        assert_part_state_restored(reopened, after_clean_rb, "g12-clean-rollback")
        revision = after_clean_rb["revision_id"]

        # Sibling plan prepared before the clean rollback must fail STALE_PLAN while preserving clean is_modified == False.
        clean_sib_oid, clean_sib_code, clean_sib_res, clean_sib_body, _ = operation(
            "nx_execute_plan", "g12-clean-preview-sibling-stale", plan_id=clean_preview_plan_id, failure="STALE_PLAN"
        )
        assert clean_sib_body.get("state") == "FAILED", safe_err_summary("g12-clean-preview-sibling-stale", clean_sib_body)
        assert clean_sib_res.get("mutation_state") in {None, "UNCHANGED"}, safe_err_summary(
            "g12-clean-preview-sibling-stale", clean_sib_res
        )
        after_clean_sib = read("nx_inspect_part", **creds)
        assert after_clean_sib["revision_id"] == revision, (after_clean_sib["revision_id"], revision)
        assert after_clean_sib["read_effects"]["is_modified_before_read"] is False
        assert after_clean_sib["read_effects"]["is_modified_after_read"] is False

        # Post-reopen revolve on sk_postreopen using 0-endpoint negative span (0 -> -90 deg) to prove live -0.0 canonicalization.
        g12_post_vol = 1250.0 * math.pi
        g12_post_area = 200.0 + 500.0 * math.pi
        g12_post_bbox = [640.0, 1200.0, 0.0, 670.0, 1210.0, 30.0]
        g12_post = apply_revolve(
            "g12-postreopen-revolve",
            revision_id=revision,
            sketch_id=sk_id("sk_postreopen"),
            mode="create",
            profile_output="solid",
            axis_point_mm=[640.0, 1200.0, 0.0],
            axis_direction=[0.0, 1.0, 0.0],
            start_angle_deg=0.0,
            end_angle_deg=-90.0,
        )
        revision = g12_post["revision_id"]
        g12_post_exec = g12_post["exec_res"]
        assert_revolve_native_feature(g12_post_exec, "g12-post")
        assert g12_post_exec["body_id"] is not None and len(g12_post_exec["body_ids"]) == 1
        assert abs(float(g12_post_exec["signed_span_deg"]) - (-90.0)) <= 1e-6
        assert_vec_close(g12_post["plan_view"]["native_axis_direction"], [0.0, -1.0, 0.0], "g12-post-plan-native-axis")
        assert abs(float(g12_post["plan_view"]["native_start_angle_deg"])) <= 1e-6
        assert math.copysign(1.0, float(g12_post["plan_view"]["native_start_angle_deg"])) > 0.0, g12_post["plan_view"]["native_start_angle_deg"]
        assert abs(float(g12_post["plan_view"]["native_end_angle_deg"]) - 90.0) <= 1e-6
        assert_vec_close(g12_post_exec["native_axis_direction"], [0.0, -1.0, 0.0], "g12-post-exec-native-axis")
        assert abs(float(g12_post_exec["native_start_angle_deg"])) <= 1e-6
        assert math.copysign(1.0, float(g12_post_exec["native_start_angle_deg"])) > 0.0, g12_post_exec["native_start_angle_deg"]
        assert abs(float(g12_post_exec["native_end_angle_deg"]) - 90.0) <= 1e-6
        assert_vol_close(g12_post_exec["volume_mm3"], g12_post_vol, "g12-postreopen-vol")
        assert_vol_close(g12_post["ver_ev"]["volume_mm3"], g12_post_vol, "g12-postreopen-ver-vol")
        assert_vol_close(g12_post_exec["surface_area_mm2"], g12_post_area, "g12-postreopen-area")
        assert_bbox_close(g12_post_exec["bbox_mm"], g12_post_bbox, "g12-postreopen-bbox")
        pre_save2 = read("nx_inspect_part", **creds)

        old_creds2 = dict(creds)
        save2_oid, saved2, _, _ = operation(
            "nx_save_copy",
            "g12-save-reopen-2",
            target_path=str(postreopen_save_path),
            reopen=True,
            on_completed=apply_rotated_creds,
        )
        assert saved2["saved"] is True and saved2["reopened"] is True, safe_err_summary("g12-save-reopen-2", saved2)
        assert isinstance(saved2.get("new_ownership_id"), str) and saved2["new_ownership_id"], safe_err_summary("g12-save-reopen-2", saved2)
        assert isinstance(saved2.get("new_binding_epoch"), int) and not isinstance(saved2.get("new_binding_epoch"), bool), safe_err_summary("g12-save-reopen-2", saved2)
        assert creds["ownership_id"] != old_creds2["ownership_id"]
        assert creds["binding_epoch"] > old_creds2["binding_epoch"]
        save2_checks = assert_checks_verified(saved2.get("checks"), "g12-save-reopen-2", required=SAVE_COPY_CHECKS)
        final_part = read("nx_inspect_part", **creds)
        assert final_part["read_effects"]["is_modified_before_read"] is False
        assert final_part["read_effects"]["is_modified_after_read"] is False
        final_solids = [b for b in final_part["bodies"] if b["is_solid"] is True]
        final_sheets = [b for b in final_part["bodies"] if b["is_solid"] is False]
        assert len(final_solids) == 20 and len(final_sheets) == 4, (len(final_solids), len(final_sheets))
        assert len(final_part["bodies"]) == len(pre_save2["bodies"]) == 24
        assert _num_close(
            strip_session_tags(final_part["bodies"]),
            strip_session_tags(pre_save2["bodies"]),
            1e-3,
        ), "bodies changed across Round 2 save/reopen"
        post_body = body_by_id(final_part, g12_post_exec["body_id"])
        assert_vol_close(post_body["volume_mm3"], g12_post_vol, "g12-final-postreopen-vol", tol=0.2)
        assert_bbox_close(body_bbox(post_body), g12_post_bbox, "g12-final-postreopen-bbox")
        assert_bystander_preserved(final_part, blk_bystander_id, "g12-final")

        summary["cases"].append({
            "case": "12-two-round-save-reopen-clean-preview-rollback-and-postreopen-revolve",
            "save1_op": save1_oid,
            "save1_checks": save1_checks,
            "clean_preview_op": clean_prep_oid,
            "clean_rollback_prep_op": clean_rb_p_oid,
            "clean_rollback_exec_op": clean_rb_e_oid,
            "clean_rollback_codes": sorted(clean_rb_codes),
            "clean_rollback_revision_before": pre_clean_rb_revision,
            "clean_rollback_revision_after": after_clean_rb["revision_id"],
            "clean_preview_sibling_stale_op": clean_sib_oid,
            "clean_preview_sibling_stale_code": clean_sib_code,
            "is_modified_after_clean_preview": after_clean_prep["read_effects"]["is_modified_after_read"],
            "is_modified_after_clean_rollback": after_clean_rb["read_effects"]["is_modified_after_read"],
            "is_modified_after_clean_sibling_stale": after_clean_sib["read_effects"]["is_modified_after_read"],
            "postreopen_exec_op": g12_post["execute_op"],
            "postreopen_verify_op": g12_post["verify_op"],
            "postreopen_native_axis_direction": g12_post_exec["native_axis_direction"],
            "postreopen_native_start_angle_deg": g12_post_exec["native_start_angle_deg"],
            "postreopen_native_end_angle_deg": g12_post_exec["native_end_angle_deg"],
            "postreopen_checks": g12_post["checks"],
            "save2_op": save2_oid,
            "save2_checks": save2_checks,
            "final_solid_count": len(final_solids),
            "final_sheet_count": len(final_sheets),
            "status": "PASS",
        })
        summary["reopen_verified"] = True
    except Exception as exc:
        test_failed = True
        safe_msg = redact_safe(repr(exc))
        summary["error"] = safe_msg
        raise RuntimeError(safe_msg) from None
    finally:
        try:
            if creds:
                try:
                    st = read("nx_bridge_status")
                    summary["halted"] = bool(
                        summary.get("in_flight") or summary["halted"] or st["writes_halted"] or st["active_operations"]
                    )
                    if not summary["halted"]:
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
                    if not test_failed:
                        summary["error"] = safe_cleanup
                        raise RuntimeError(safe_cleanup) from None
        finally:
            if not args.bootstrap_only:
                (ev_dir / "summary.json").write_text(
                    json.dumps(redact_safe(summary), indent=2),
                    encoding="utf-8",
                )
            client.close()
    assert not summary["halted"]
    print("V5_P4_T28_LIVE_PASS")


if __name__ == "__main__":
    main()
