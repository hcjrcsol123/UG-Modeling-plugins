"""V5 P4 T26 UG11 live extended Extrude acceptance via STDIO."""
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


CORE_EXTRUDE_CHECKS = ("geometry", "constraints", "history", "bodies", "non_target_bodies")
SAVE_COPY_CHECKS = ("expression", "geometry", "history", "associations")
REDACTED_SECRET_KEYS = {"ownership_id", "new_ownership_id"}
_OWNERSHIP_QUOTED_RE = re.compile(
    r"""((?:\\?['"])?(?:new_)?ownership_id(?:\\?['"])?\s*[:=]\s*\\?['"])(?:[^'"\\]|\\[^'"])*(\\?['"])""",
    re.IGNORECASE,
)
_OWNERSHIP_BARE_RE = re.compile(
    r"""((?:\\?['"])?(?:new_)?ownership_id(?:\\?['"])?\s*[:=]\s*)(?!\\?['"]|<redacted>)([^\s,'")}\]]+)""",
    re.IGNORECASE,
)
_TOKEN_KV_QUOTED_RE = re.compile(
    r"""(?:\\?['"])?[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*(?:\\?['"])?\s*[:=]\s*\\?['"](?:[^'"\\]|\\[^'"])*\\?['"]""",
    re.IGNORECASE,
)
_TOKEN_KV_BARE_RE = re.compile(
    r"""\b[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*\s*[:=]\s*[^\s,'")}\]]+""",
    re.IGNORECASE,
)
_TOKEN_WORD_RE = re.compile(r"token", re.IGNORECASE)


def _redact_text(text: str) -> str:
    out = _OWNERSHIP_QUOTED_RE.sub(r"\1<redacted>\2", text)
    out = _OWNERSHIP_BARE_RE.sub(r"\1<redacted>", out)
    out = _TOKEN_KV_QUOTED_RE.sub("<redacted_secret>=<redacted>", out)
    out = _TOKEN_KV_BARE_RE.sub("<redacted_secret>=<redacted>", out)
    out = _TOKEN_WORD_RE.sub("<redacted_secret>", out)
    return out


def redact_safe(value):
    """Redact all ownership_id and token-like secrets before persisting logs/summaries."""
    if isinstance(value, dict):
        out = {}
        for k, v in value.items():
            kl = str(k).lower()
            if "token" in kl:
                out["<redacted_secret>"] = "<redacted>"
            elif kl in REDACTED_SECRET_KEYS or "ownership_id" in kl:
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


def safe_err_summary(label: str, body) -> dict:
    if not isinstance(body, dict):
        return {"label": label, "value": redact_safe(body)}
    record = body.get("operation") if isinstance(body.get("operation"), dict) else body
    res = record.get("result") if isinstance(record.get("result"), dict) else body
    err_obj = body.get("error") or (record.get("error") if isinstance(record, dict) else None)
    err_code = err_obj.get("code") if isinstance(err_obj, dict) else body.get("error_code")
    return redact_safe({
        "label": label,
        "operation_id": body.get("operation_id") or (record.get("operation_id") if isinstance(record, dict) else None),
        "state": body.get("state") or (record.get("state") if isinstance(record, dict) else None),
        "error_code": err_code,
        "mutation_state": res.get("mutation_state") if isinstance(res, dict) else None,
        "nx_error_code": res.get("nx_error_code") if isinstance(res, dict) else None,
        "operation_phase": res.get("operation_phase") if isinstance(res, dict) else None,
        "writes_halted": (
            body.get("writes_halted")
            if "writes_halted" in body
            else (res.get("writes_halted") if isinstance(res, dict) else None)
        ),
    })


class RedactingMcpClient(McpClient):
    """McpClient subclass that redacts ownership_id and token-like secrets and supports RPC error checks."""

    def _record(self, event: str, **fields):
        payload = redact_safe({"ts": time.time(), "event": event, **fields})
        self.log.write(json.dumps(payload, ensure_ascii=False) + "\n")
        self.log.flush()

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
        return {k: strip_session_tags(v) for k, v in value.items() if k != "tag"}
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


def assert_vol_close(actual, expected: float, label: str, tol: float | None = None) -> None:
    assert actual is not None and not isinstance(actual, bool), (label, actual)
    val = float(actual)
    limit = tol if tol is not None else max(0.05, abs(expected) * 1e-4)
    assert math.isfinite(val) and abs(val - expected) <= limit, (label, val, expected, limit)


def assert_checks_verified(
    checks: dict,
    label: str,
    required: tuple[str, ...] = CORE_EXTRUDE_CHECKS,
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
    assert_vol_close(b["volume_mm3"], 4000.0, f"{label}-bystander-vol", tol=0.05)
    assert_bbox_close(body_bbox(b), [200.0, 100.0, 0.0, 220.0, 120.0, 10.0], f"{label}-bystander-bbox", tol=1e-3)


def m4_own_cut_ids(sketch: dict) -> list[str]:
    sup = sketch.get("support_association") or {}
    cuts = sup.get("own_cut_feature_journal_ids")
    assert isinstance(cuts, list), ("own_cut_feature_journal_ids missing", redact_safe(sup))
    return list(cuts)


def assert_through_all_definition(exec_res: dict, label: str) -> dict:
    ext_def = exec_res.get("extrude_definition") or {}
    assert ext_def.get("end_trim_type") == "ThroughAll", (label, redact_safe(ext_def))
    assert ext_def.get("extent_matches") is True, (label, redact_safe(ext_def))
    assert ext_def.get("native_feature_expression_membership_matches_request") is True, (label, redact_safe(ext_def))
    active_exprs = ext_def.get("expected_active_expression_names") or []
    assert len(active_exprs) == 1, (label, active_exprs)
    assert ext_def.get("native_feature_expression_names") == active_exprs, (label, redact_safe(ext_def))
    parent_ids = ext_def.get("parent_feature_ids") or []
    assert len(parent_ids) >= 2, (label, parent_ids)
    return {
        "end_trim_type": ext_def["end_trim_type"],
        "active_expressions": list(active_exprs),
        "parent_feature_ids": list(parent_ids),
    }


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
    for candidate in (
        code,
        res.get("model_error_code"),
        res.get("operation_exception_code"),
        (res.get("evidence") or {}).get("model_error_code") if isinstance(res.get("evidence"), dict) else None,
        (res.get("evidence") or {}).get("operation_exception_code") if isinstance(res.get("evidence"), dict) else None,
        (body.get("error") or {}).get("code") if isinstance(body.get("error"), dict) else None,
    ):
        if isinstance(candidate, str) and candidate:
            codes.add(candidate)
    return codes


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
        raise RuntimeError("T26 acceptance requires Python assertions enabled")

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
    summary: dict = {"cases": [], "halted": False}
    creds: dict = {}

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

    def operation(
        name: str,
        label: str,
        *,
        failure: str | None = None,
        allow_any_failure: bool = False,
        **fields,
    ):
        oid = f"v5p4t26-{label}-{uuid.uuid4().hex[:12]}"
        summary["in_flight"] = oid
        err, body = client.call(name, dict(creds, operation_id=oid, **fields))
        if body.get("state") in {"QUEUED", "RUNNING"}:
            body = wait_op(client, oid)
        record = body.get("operation") or body
        res = record.get("result") or {}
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
            summary["failure"] = {
                "label": label,
                "operation_id": oid,
                "code": code,
                "state": body.get("state"),
                "mutation_state": res.get("mutation_state"),
                "message": (body.get("error") or record.get("error") or {}).get("message"),
            }
            raise AssertionError(safe_err_summary(label, body))
        return oid, res, body, record

    def execute_and_verify(
        label: str,
        plan_id: str,
        prev_revision: str,
        required_checks: tuple[str, ...] = CORE_EXTRUDE_CHECKS,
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
            "checks": checks,
            "revision_id": ver_res.get("revision_id") or new_rev,
        }

    def apply_extrude(
        label: str,
        *,
        revision_id: str,
        required_checks: tuple[str, ...] = CORE_EXTRUDE_CHECKS,
        **extrude_args,
    ) -> dict:
        prep_oid, prep_res, _, _ = operation(
            "nx_prepare_extrude", f"{label}-prep", revision_id=revision_id, **extrude_args
        )
        plan_view = prep_res.get("plan") or prep_res
        plan_id = plan_view.get("plan_id") or prep_res["plan_id"]
        run = execute_and_verify(label, plan_id, revision_id, required_checks=required_checks)
        run["prepare_op"] = prep_oid
        run["plan_view"] = plan_view
        return run

    def assert_capabilities_t26(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_write_enabled"] is expected_write, redact_safe(caps)
        assert caps["model_feature_plan_adapter_available"] is True, redact_safe(caps)
        assert "operation.prepare_extrude" in caps["available_operations"], redact_safe(caps["available_operations"])
        ext = caps["model_native_geometry_support"]["extrude"]
        assert {"create", "unite", "subtract"} <= set(ext["modes"]), redact_safe(ext)
        assert {"positive", "negative"} <= set(ext["directions"]), redact_safe(ext)
        assert {"finite", "through_all"} <= set(ext["extents"]), redact_safe(ext)
        po = ext["profile_output"]
        po_vals = set(po["values"]) if isinstance(po, dict) else set(po)
        assert {"solid", "sheet"} <= po_vals, redact_safe(ext)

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

        blk_main_id = fixture["bodies"]["BLK_MAIN"]["body_journal_id"]
        blk_split_id = fixture["bodies"]["BLK_SPLIT"]["body_journal_id"]
        blk_bystander_id = fixture["bodies"]["BLK_BYSTANDER"]["body_journal_id"]
        blk_m4_id = fixture["bodies"]["BLK_M4"]["body_journal_id"]
        blk_thru_regen_id = fixture["bodies"]["BLK_THRU_REGEN"]["body_journal_id"]

        # === Group 1: Pre-takeover & post-takeover capabilities ===
        st_pre = read("nx_bridge_status")
        assert st_pre["pid"] == args.pid and st_pre["session_epoch"] == args.session_epoch
        assert st_pre["ownership_state"] == "HUMAN_OWNED"
        assert st_pre["writes_halted"] is False
        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t26(caps_pre, "HUMAN_OWNED", False)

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
        caps_post = read("nx_get_capabilities")
        assert_capabilities_t26(caps_post, "AI_OWNED", True)
        assert caps_post["model_save_copy_enabled"] is True
        summary["cases"].append({"case": "1-capabilities-pre-post-takeover", "status": "PASS"})

        # === Group 2: Clean-part readback, fixture parity, and read-only prepare preview ===
        part0 = read("nx_inspect_part", **creds)
        assert part0["read_effects"]["is_modified_before_read"] is False
        assert part0["read_effects"]["is_modified_after_read"] is False
        revision = part0["revision_id"]

        assert len(part0["bodies"]) == 5, len(part0["bodies"])
        for b_key, b_rec in fixture["bodies"].items():
            live_b = body_by_id(part0, b_rec["body_journal_id"])
            assert live_b["is_solid"] is True
            assert_vol_close(live_b["volume_mm3"], float(b_rec["expected_volume_mm3"]), f"g2-{b_key}-vol", tol=0.05)
            assert_bbox_close(body_bbox(live_b), b_rec["bbox_mm"], f"g2-{b_key}-bbox", tol=1e-3)

        live_sk_ids = {s["journal_id"] for s in part0["sketches"]}
        expected_sk_ids = {rec["sketch_journal_id"] for rec in fixture["sketches"].values()}
        assert live_sk_ids == expected_sk_ids, (live_sk_ids ^ expected_sk_ids)

        for dat_key, dat_rec in fixture["datum_planes"].items():
            dat_jid = dat_rec["feature_journal_id"]
            assert any(
                f["journal_id"] == dat_jid and isinstance(f.get("datum_plane"), dict)
                for f in part0["features"]
            ), (dat_key, dat_jid)

        sk_bidir_live = inspect_sk(sk_id("sk_bidir_neg"))
        bidir_active = [g for g in sk_bidir_live["geometry"] if g.get("reference_status") == "Active"]
        bidir_ref = [g for g in sk_bidir_live["geometry"] if g.get("reference_status") == "Reference"]
        assert len(bidir_active) == 4 and len(bidir_ref) == 1, (len(bidir_active), len(bidir_ref))

        g3_prep_oid, g3_prep_res, _, _ = operation(
            "nx_prepare_extrude",
            "g2-clean-preview-bidir-neg",
            revision_id=revision,
            sketch_id=sk_id("sk_bidir_neg"),
            mode="create",
            direction="negative",
            extent="finite",
            profile_output="solid",
            start_offset_mm=-4,
            end_offset_mm=16,
        )
        g3_plan_view = g3_prep_res.get("plan") or g3_prep_res
        g3_plan_id = g3_plan_view.get("plan_id") or g3_prep_res["plan_id"]
        assert g3_plan_view["mode"] == "create"
        assert g3_plan_view["direction"] == "negative"
        assert g3_plan_view["extent"] == "finite"
        assert g3_plan_view["profile_output"] == "solid"
        assert abs(float(g3_plan_view["start_offset_mm"]) - (-4.0)) <= 1e-6
        assert abs(float(g3_plan_view["end_offset_mm"]) - 16.0) <= 1e-6
        assert abs(float(g3_plan_view["span_mm"]) - 20.0) <= 1e-6
        assert g3_plan_view["profile_analysis"]["excluded_reference_curve_count"] == 1
        assert g3_plan_view["profile_analysis"]["input_curve_count"] == 4

        part_after_preview = read("nx_inspect_part", **creds)
        assert part_after_preview["revision_id"] == revision
        assert part_after_preview["read_effects"]["is_modified_before_read"] is False
        assert part_after_preview["read_effects"]["is_modified_after_read"] is False
        summary["cases"].append({
            "case": "2-clean-readback-parity-and-readonly-preview",
            "preview_op": g3_prep_oid,
            "revision_id": revision,
            "status": "PASS",
        })

        # === Group 3: Bidirectional negative solid create (sk_bidir_neg, ref diagonal excluded) ===
        g3 = execute_and_verify("g3-bidir-neg", g3_plan_id, revision)
        revision = g3["revision_id"]
        g3_exec = g3["exec_res"]
        assert len(g3_exec["body_ids"]) == 1 and len(g3_exec["bodies"]) == 1
        assert g3_exec["bodies"][0]["is_solid"] is True
        assert abs(float(g3_exec["start_offset_mm"]) - (-4.0)) <= 1e-6
        assert abs(float(g3_exec["end_offset_mm"]) - 16.0) <= 1e-6
        assert abs(float(g3_exec["span_mm"]) - 20.0) <= 1e-6
        assert g3_exec["profile_analysis"]["excluded_reference_curve_count"] == 1
        assert_vol_close(g3_exec["volume_mm3"], 24000.0, "g3-exec-vol")
        assert_bbox_close(g3_exec["bbox_mm"], [0.0, 0.0, -16.0, 40.0, 30.0, 4.0], "g3-exec-bbox")
        assert_vol_close((g3["ver_res"].get("evidence") or g3["ver_res"])["volume_mm3"], 24000.0, "g3-ver-vol")
        part_g3 = read("nx_inspect_part", **creds)
        assert_bystander_preserved(part_g3, blk_bystander_id, "g3")
        summary["cases"].append({
            "case": "3-bidirectional-negative-solid-ref-excluded",
            "execute_op": g3["execute_op"],
            "verify_op": g3["verify_op"],
            "body_id": g3_exec["body_id"],
            "volume_mm3": g3_exec["volume_mm3"],
            "checks": g3["checks"],
            "status": "PASS",
        })

        # === Group 4: Offset-shifted positive solid create + driving dimension edit (20 -> 26) ===
        g4 = apply_extrude(
            "g4-shifted-pos",
            revision_id=revision,
            sketch_id=sk_id("sk_shifted_pos"),
            mode="create",
            direction="positive",
            extent="finite",
            profile_output="solid",
            start_offset_mm=5,
            end_offset_mm=17,
        )
        revision = g4["revision_id"]
        g4_exec_oid = g4["execute_op"]
        g4_exec = g4["exec_res"]
        shifted_body_id = g4_exec["body_id"]
        assert len(g4_exec["body_ids"]) == 1 and g4_exec["bodies"][0]["is_solid"] is True
        assert_vol_close(g4_exec["volume_mm3"], 3600.0, "g4-init-vol")
        assert_bbox_close(g4_exec["bbox_mm"], [0.0, 45.0, 5.0, 20.0, 60.0, 17.0], "g4-init-bbox")

        width_dim_id = fixture["sketches"]["sk_shifted_pos"]["constraints"]["width_dim"]["journal_id"]
        g4_p_oid, g4_p_res, _, _ = operation(
            "nx_prepare_operation",
            "g4-prep-width-26",
            revision_id=revision,
            sketch_id=sk_id("sk_shifted_pos"),
            constraint_id=width_dim_id,
            value="26",
            unit="mm",
        )
        g4_p_plan_id = (g4_p_res.get("plan") or {}).get("plan_id") or g4_p_res["plan_id"]
        g4_pe_oid, g4_pe_res, _, _ = operation("nx_execute_plan", "g4-exec-width-26", plan_id=g4_p_plan_id)
        assert g4_pe_res.get("mutation_state") == "APPLIED", safe_err_summary("g4-exec-width-26", g4_pe_res)
        revision = g4_pe_res["revision_id"]
        g4_pv_oid, g4_pv_res, _, _ = operation(
            "nx_verify_part", "g4-verify-width-26", execute_operation_id=g4_pe_oid
        )
        assert g4_pv_res.get("verified") is True, safe_err_summary("g4-verify-width-26", g4_pv_res)
        assert_checks_verified(g4_pv_res.get("checks"), "g4-verify-width-26", required=SAVE_COPY_CHECKS)

        part_g4 = read("nx_inspect_part", **creds)
        shifted_after = body_by_id(part_g4, shifted_body_id)
        assert_vol_close(shifted_after["volume_mm3"], 4680.0, "g4-resized-vol", tol=0.2)
        assert_bbox_close(body_bbox(shifted_after), [0.0, 45.0, 5.0, 26.0, 60.0, 17.0], "g4-resized-bbox")
        assert_bystander_preserved(part_g4, blk_bystander_id, "g4")
        summary["cases"].append({
            "case": "4-offset-shifted-positive-and-parametric-resize",
            "extrude_exec_op": g4_exec_oid,
            "extrude_verify_op": g4["verify_op"],
            "param_prepare_op": g4_p_oid,
            "param_exec_op": g4_pe_oid,
            "param_verify_op": g4_pv_oid,
            "volume_before_mm3": g4_exec["volume_mm3"],
            "volume_after_mm3": shifted_after["volume_mm3"],
            "status": "PASS",
        })

        # === Group 5: Inner-loop solid create (sk_inner_loop, legacy depth_mm=10) ===
        g5 = apply_extrude(
            "g5-inner-loop",
            revision_id=revision,
            sketch_id=sk_id("sk_inner_loop"),
            mode="create",
            direction="positive",
            extent="finite",
            profile_output="solid",
            depth_mm=10,
        )
        revision = g5["revision_id"]
        g5_exec = g5["exec_res"]
        g5_expected_vol = (1200.0 - 36.0 * math.pi) * 10.0
        assert g5_exec["profile_analysis"]["outer_loop_count"] == 1
        assert g5_exec["profile_analysis"]["inner_loop_count"] == 1
        assert len(g5_exec["body_ids"]) == 1 and g5_exec["bodies"][0]["is_solid"] is True
        assert_vol_close(g5_exec["volume_mm3"], g5_expected_vol, "g5-exec-vol")
        assert_vol_close((g5["ver_res"].get("evidence") or g5["ver_res"])["volume_mm3"], g5_expected_vol, "g5-ver-vol")
        assert_bbox_close(g5_exec["bbox_mm"], [70.0, 0.0, 0.0, 110.0, 30.0, 10.0], "g5-exec-bbox")
        summary["cases"].append({
            "case": "5-inner-loop-solid-depth-mm",
            "execute_op": g5["execute_op"],
            "verify_op": g5["verify_op"],
            "volume_mm3": g5_exec["volume_mm3"],
            "expected_volume_mm3": g5_expected_vol,
            "checks": g5["checks"],
            "status": "PASS",
        })

        # === Group 6: Multi-region disjoint solid create (sk_multi_region, start=0, end=8) ===
        g6 = apply_extrude(
            "g6-multi-region",
            revision_id=revision,
            sketch_id=sk_id("sk_multi_region"),
            mode="create",
            direction="positive",
            extent="finite",
            profile_output="solid",
            start_offset_mm=0,
            end_offset_mm=8,
        )
        revision = g6["revision_id"]
        g6_exec = g6["exec_res"]
        g6_expected_vols = sorted([150.0 * 8.0, 49.0 * math.pi * 8.0])
        g6_expected_total = sum(g6_expected_vols)
        assert g6_exec["profile_analysis"]["outer_loop_count"] == 2
        assert g6_exec["profile_analysis"]["inner_loop_count"] == 0
        assert len(g6_exec["body_ids"]) == 2 and len(g6_exec["bodies"]) == 2
        assert all(b["is_solid"] is True for b in g6_exec["bodies"])
        actual_g6_vols = sorted(float(b["volume_mm3"]) for b in g6_exec["bodies"])
        for idx, (av, ev) in enumerate(zip(actual_g6_vols, g6_expected_vols)):
            assert_vol_close(av, ev, f"g6-body-{idx}-vol")
        assert_vol_close(g6_exec["volume_mm3"], g6_expected_total, "g6-total-vol")
        assert_bbox_close(g6_exec["bbox_mm"], [140.0, 0.0, 0.0, 187.0, 22.0, 8.0], "g6-bbox")
        summary["cases"].append({
            "case": "6-multi-region-disjoint-solids",
            "execute_op": g6["execute_op"],
            "verify_op": g6["verify_op"],
            "body_ids": g6_exec["body_ids"],
            "total_volume_mm3": g6_exec["volume_mm3"],
            "checks": g6["checks"],
            "status": "PASS",
        })

        # === Group 7: Sheet extrudes (sk_sheet_open + sk_sheet_mixed, start=-2, end=10) ===
        sheet_checks = CORE_EXTRUDE_CHECKS + ("sheet_surface_area",)
        g7a_expected_area = (35.0 + 5.0 * math.pi) * 12.0
        g7a = apply_extrude(
            "g7a-sheet-open",
            revision_id=revision,
            required_checks=sheet_checks,
            sketch_id=sk_id("sk_sheet_open"),
            mode="create",
            direction="positive",
            extent="finite",
            profile_output="sheet",
            start_offset_mm=-2,
            end_offset_mm=10,
        )
        revision = g7a["revision_id"]
        g7a_exec = g7a["exec_res"]
        assert len(g7a_exec["body_ids"]) >= 1 and len(g7a_exec["bodies"]) == len(g7a_exec["body_ids"])
        assert all(b["is_solid"] is False and b.get("volume_mm3") is None for b in g7a_exec["bodies"])
        assert g7a_exec.get("volume_mm3") is None
        assert_vol_close(g7a_exec["surface_area_mm2"], g7a_expected_area, "g7a-area")
        assert_vol_close(g7a_exec["expected_surface_area_mm2"], g7a_expected_area, "g7a-expected-area")
        assert g7a["ver_res"]["checks"]["sheet_surface_area"]["status"] == "VERIFIED"
        assert_bbox_close(g7a_exec["bbox_mm"], [230.0, 0.0, -2.0, 260.0, 25.0, 10.0], "g7a-bbox")
        sheet_open_body_id = g7a_exec["body_ids"][0]

        g7b_expected_area = (10.0 + 10.0 * math.pi) * 12.0
        g7b = apply_extrude(
            "g7b-sheet-mixed",
            revision_id=revision,
            required_checks=sheet_checks,
            sketch_id=sk_id("sk_sheet_mixed"),
            mode="create",
            direction="positive",
            extent="finite",
            profile_output="sheet",
            start_offset_mm=-2,
            end_offset_mm=10,
        )
        revision = g7b["revision_id"]
        g7b_exec = g7b["exec_res"]
        assert g7b_exec["profile_analysis"]["open_component_count"] == 1
        assert g7b_exec["profile_analysis"]["valid_closed_component_count"] == 1
        assert len(g7b_exec["body_ids"]) == 2 and len(g7b_exec["bodies"]) == 2
        assert all(b["is_solid"] is False and b.get("volume_mm3") is None for b in g7b_exec["bodies"])
        assert g7b_exec.get("volume_mm3") is None
        assert_vol_close(g7b_exec["surface_area_mm2"], g7b_expected_area, "g7b-area")
        assert_vol_close(g7b_exec["expected_surface_area_mm2"], g7b_expected_area, "g7b-expected-area")
        g7b_sheet_ev = g7b_exec.get("sheet_surface_area_evidence") or {}
        g7b_sheet_bodies = g7b_sheet_ev.get("sheet_bodies") or []
        assert len(g7b_sheet_bodies) == 2, redact_safe(g7b_sheet_ev)
        actual_g7b_areas = sorted(float(sb["surface_area_mm2"]) for sb in g7b_sheet_bodies)
        expected_g7b_areas = sorted([120.0, 120.0 * math.pi])
        for idx, (aa, ea) in enumerate(zip(actual_g7b_areas, expected_g7b_areas)):
            assert_vol_close(aa, ea, f"g7b-sheet-body-{idx}-area")
        assert g7b["ver_res"]["checks"]["sheet_surface_area"]["status"] == "VERIFIED"
        assert_bbox_close(g7b_exec["bbox_mm"], [275.0, 0.0, -2.0, 285.0, 27.0, 10.0], "g7b-bbox")
        sheet_body_ids = set(g7a_exec["body_ids"]) | set(g7b_exec["body_ids"])
        summary["cases"].append({
            "case": "7-sheet-extrudes-open-and-mixed",
            "open_exec_op": g7a["execute_op"],
            "open_verify_op": g7a["verify_op"],
            "open_area_mm2": g7a_exec["surface_area_mm2"],
            "mixed_exec_op": g7b["execute_op"],
            "mixed_verify_op": g7b["verify_op"],
            "mixed_area_mm2": g7b_exec["surface_area_mm2"],
            "mixed_individual_areas_mm2": actual_g7b_areas,
            "sheet_body_ids": sorted(sheet_body_ids),
            "status": "PASS",
        })

        # === Group 7b: Ellipse solid + open spline sheet + nx_query_faces with sheets present ===
        g7c = apply_extrude(
            "g7c-ellipse-solid",
            revision_id=revision,
            sketch_id=sk_id("sk_ellipse_solid"),
            mode="create",
            direction="positive",
            extent="finite",
            profile_output="solid",
            depth_mm=10,
        )
        revision = g7c["revision_id"]
        g7c_exec = g7c["exec_res"]
        g7c_expected_vol = 1120.0 * math.pi
        assert len(g7c_exec["body_ids"]) == 1 and g7c_exec["bodies"][0]["is_solid"] is True
        assert_vol_close(g7c_exec["volume_mm3"], g7c_expected_vol, "g7c-ellipse-vol")
        assert_vol_close((g7c["ver_res"].get("evidence") or g7c["ver_res"])["volume_mm3"], g7c_expected_vol, "g7c-ellipse-ver-vol")
        assert_bbox_close(g7c_exec["bbox_mm"], [151.0, -78.0, 0.0, 179.0, -62.0, 10.0], "g7c-ellipse-bbox", tol=2e-2)

        spline_len = float(fixture["sketches"]["sk_spline_sheet"]["expected_curve_length_mm"])
        g7d_expected_area = spline_len * 10.0
        g7d = apply_extrude(
            "g7d-spline-sheet",
            revision_id=revision,
            required_checks=sheet_checks,
            sketch_id=sk_id("sk_spline_sheet"),
            mode="create",
            direction="positive",
            extent="finite",
            profile_output="sheet",
            start_offset_mm=0,
            end_offset_mm=10,
        )
        revision = g7d["revision_id"]
        g7d_exec = g7d["exec_res"]
        assert len(g7d_exec["body_ids"]) == 1 and len(g7d_exec["bodies"]) == 1
        assert g7d_exec["bodies"][0]["is_solid"] is False and g7d_exec["bodies"][0].get("volume_mm3") is None
        assert g7d_exec.get("volume_mm3") is None
        assert_vol_close(g7d_exec["surface_area_mm2"], g7d_expected_area, "g7d-spline-area")
        assert_vol_close(g7d_exec["expected_surface_area_mm2"], g7d_expected_area, "g7d-spline-expected-area")
        assert g7d["ver_res"]["checks"]["sheet_surface_area"]["status"] == "VERIFIED"
        sheet_body_ids |= set(g7d_exec["body_ids"])
        assert len(sheet_body_ids) == 4, len(sheet_body_ids)

        q_all_planar = read("nx_query_faces", **creds, revision_id=revision, selector="all_planar")
        assert q_all_planar.get("selection_status") == "all", safe_err_summary("g7-all-planar", q_all_planar)
        q_all_cands = q_all_planar.get("candidates") or []
        assert len(q_all_cands) > 0, safe_err_summary("g7-all-planar", q_all_planar)
        q_all_body_ids = {c["body_id"] for c in q_all_cands}
        assert q_all_body_ids.isdisjoint(sheet_body_ids), (
            "sheet bodies leaked into nx_query_faces(all_planar)",
            sorted(q_all_body_ids & sheet_body_ids),
        )
        q_sheet_err, q_sheet_body = client.call(
            "nx_query_faces",
            dict(creds, revision_id=revision, selector="all_planar", body_id=sheet_open_body_id),
        )
        assert q_sheet_err is True, safe_err_summary("g7-query-sheet-body", q_sheet_body)
        q_sheet_code = (q_sheet_body.get("error") or {}).get("code")
        assert q_sheet_code == "UNSUPPORTED_BODY", safe_err_summary("g7-query-sheet-body", q_sheet_body)
        summary["cases"].append({
            "case": "7b-ellipse-solid-spline-sheet-and-face-query-with-sheets",
            "ellipse_exec_op": g7c["execute_op"],
            "ellipse_verify_op": g7c["verify_op"],
            "ellipse_volume_mm3": g7c_exec["volume_mm3"],
            "spline_exec_op": g7d["execute_op"],
            "spline_verify_op": g7d["verify_op"],
            "spline_area_mm2": g7d_exec["surface_area_mm2"],
            "all_planar_candidate_count": len(q_all_cands),
            "sheet_query_error_code": q_sheet_code,
            "sheet_body_ids": sorted(sheet_body_ids),
            "status": "PASS",
        })

        # === Group 8: Inclined datum sketch negative bidirectional solid create (with sheet bodies present) ===
        part_before_g8 = read("nx_inspect_part", **creds)
        sheets_before_g8 = [b for b in part_before_g8["bodies"] if b["is_solid"] is False]
        assert {b["journal_id"] for b in sheets_before_g8} == sheet_body_ids
        g8 = apply_extrude(
            "g8-inclined-neg",
            revision_id=revision,
            sketch_id=sk_id("sk_inclined"),
            mode="create",
            direction="negative",
            extent="finite",
            profile_output="solid",
            start_offset_mm=-2,
            end_offset_mm=8,
        )
        revision = g8["revision_id"]
        g8_exec = g8["exec_res"]
        s3 = math.sqrt(3.0)
        g8_expected_bbox = [
            10.0,
            -65.0 - 3.5 * s3 - 1.0,
            10.0 - 3.5 - 4.0 * s3,
            30.0,
            -65.0 + 3.5 * s3 + 4.0,
            10.0 + 3.5 + s3,
        ]
        assert len(g8_exec["body_ids"]) == 1 and g8_exec["bodies"][0]["is_solid"] is True
        assert_vol_close(g8_exec["volume_mm3"], 2800.0, "g8-vol")
        assert_bbox_close(g8_exec["bbox_mm"], g8_expected_bbox, "g8-bbox", tol=2e-2)
        part_after_g8 = read("nx_inspect_part", **creds)
        assert {b["journal_id"] for b in part_after_g8["bodies"] if b["is_solid"] is False} == sheet_body_ids
        assert_bystander_preserved(part_after_g8, blk_bystander_id, "g8")
        summary["cases"].append({
            "case": "8-inclined-datum-negative-solid-with-sheets-present",
            "execute_op": g8["execute_op"],
            "verify_op": g8["verify_op"],
            "body_id": g8_exec["body_id"],
            "volume_mm3": g8_exec["volume_mm3"],
            "checks": g8["checks"],
            "status": "PASS",
        })

        # === Group 9: Boolean finite unite (+4000) + finite subtract (-3200) on BLK_MAIN ===
        g9a = apply_extrude(
            "g9a-unite-boss",
            revision_id=revision,
            sketch_id=sk_id("sk_unite_boss"),
            mode="unite",
            direction="positive",
            extent="finite",
            profile_output="solid",
            start_offset_mm=15,
            end_offset_mm=30,
            target_body_id=blk_main_id,
        )
        revision = g9a["revision_id"]
        g9a_exec = g9a["exec_res"]
        assert g9a_exec["body_ids"] == [blk_main_id], g9a_exec["body_ids"]
        assert_vol_close(g9a_exec["volume_mm3"], 52000.0, "g9a-unite-vol")
        assert_bbox_close(g9a_exec["bbox_mm"], [0.0, 100.0, 0.0, 60.0, 140.0, 30.0], "g9a-unite-bbox")
        assert_bystander_preserved(read("nx_inspect_part", **creds), blk_bystander_id, "g9a")

        g9b = apply_extrude(
            "g9b-sub-pocket",
            revision_id=revision,
            sketch_id=sk_id("sk_sub_pocket"),
            mode="subtract",
            direction="negative",
            extent="finite",
            profile_output="solid",
            start_offset_mm=-22,
            end_offset_mm=-12,
            target_body_id=blk_main_id,
        )
        revision = g9b["revision_id"]
        g9b_exec = g9b["exec_res"]
        assert g9b_exec["body_ids"] == [blk_main_id], g9b_exec["body_ids"]
        assert_vol_close(g9b_exec["volume_mm3"], 48800.0, "g9b-sub-vol")
        assert_bystander_preserved(read("nx_inspect_part", **creds), blk_bystander_id, "g9b")
        summary["cases"].append({
            "case": "9-boolean-finite-unite-and-subtract",
            "unite_exec_op": g9a["execute_op"],
            "unite_verify_op": g9a["verify_op"],
            "unite_volume_mm3": g9a_exec["volume_mm3"],
            "sub_exec_op": g9b["execute_op"],
            "sub_verify_op": g9b["verify_op"],
            "sub_volume_mm3": g9b_exec["volume_mm3"],
            "status": "PASS",
        })

        # === Group 10: Boolean through_all subtract (-320*pi) + through_all unite (+480) on BLK_MAIN ===
        g10a_expected_vol = 48800.0 - 320.0 * math.pi
        g10a = apply_extrude(
            "g10a-sub-through",
            revision_id=revision,
            sketch_id=sk_id("sk_sub_through"),
            mode="subtract",
            direction="negative",
            extent="through_all",
            profile_output="solid",
            start_offset_mm=-25,
            target_body_id=blk_main_id,
        )
        revision = g10a["revision_id"]
        g10a_exec = g10a["exec_res"]
        assert g10a["plan_view"].get("end_offset_mm") is None and g10a["plan_view"].get("span_mm") is None
        assert g10a_exec.get("end_offset_mm") is None and g10a_exec.get("span_mm") is None
        assert abs(float(g10a_exec["start_offset_mm"]) - (-25.0)) <= 1e-6
        assert g10a_exec["body_ids"] == [blk_main_id], g10a_exec["body_ids"]
        g10a_def = assert_through_all_definition(g10a_exec, "g10a-sub-through")
        assert_vol_close(g10a_exec["volume_mm3"], g10a_expected_vol, "g10a-through-sub-vol")
        assert_bystander_preserved(read("nx_inspect_part", **creds), blk_bystander_id, "g10a")

        g10b_expected_vol = g10a_expected_vol + 480.0
        g10b = apply_extrude(
            "g10b-unite-through",
            revision_id=revision,
            sketch_id=sk_id("sk_unite_through"),
            mode="unite",
            direction="negative",
            extent="through_all",
            profile_output="solid",
            start_offset_mm=-26,
            target_body_id=blk_main_id,
        )
        revision = g10b["revision_id"]
        g10b_exec = g10b["exec_res"]
        assert g10b["plan_view"].get("end_offset_mm") is None and g10b["plan_view"].get("span_mm") is None
        assert g10b_exec.get("end_offset_mm") is None and g10b_exec.get("span_mm") is None
        assert abs(float(g10b_exec["start_offset_mm"]) - (-26.0)) <= 1e-6
        assert g10b_exec["body_ids"] == [blk_main_id], g10b_exec["body_ids"]
        g10b_def = assert_through_all_definition(g10b_exec, "g10b-unite-through")
        assert_vol_close(g10b_exec["volume_mm3"], g10b_expected_vol, "g10b-through-unite-vol")
        assert_bystander_preserved(read("nx_inspect_part", **creds), blk_bystander_id, "g10b")
        summary["cases"].append({
            "case": "10-boolean-through-all-subtract-and-unite",
            "sub_exec_op": g10a["execute_op"],
            "sub_verify_op": g10a["verify_op"],
            "sub_volume_mm3": g10a_exec["volume_mm3"],
            "sub_end_trim_type": g10a_def["end_trim_type"],
            "sub_active_expressions": g10a_def["active_expressions"],
            "sub_parent_feature_ids": g10a_def["parent_feature_ids"],
            "unite_exec_op": g10b["execute_op"],
            "unite_verify_op": g10b["verify_op"],
            "unite_volume_mm3": g10b_exec["volume_mm3"],
            "unite_end_trim_type": g10b_def["end_trim_type"],
            "unite_active_expressions": g10b_def["active_expressions"],
            "unite_parent_feature_ids": g10b_def["parent_feature_ids"],
            "status": "PASS",
        })

        # === Group 10c: Zone 9 native ThroughAll dynamic regeneration (20 -> 28 mm thickness) ===
        g10c_vol_before = 8000.0 - 320.0 * math.pi
        g10c = apply_extrude(
            "g10c-thru-regen-hole",
            revision_id=revision,
            sketch_id=sk_id("sk_thru_regen_hole"),
            mode="subtract",
            direction="positive",
            extent="through_all",
            profile_output="solid",
            start_offset_mm=0,
            target_body_id=blk_thru_regen_id,
        )
        revision = g10c["revision_id"]
        g10c_exec = g10c["exec_res"]
        assert g10c["plan_view"].get("end_offset_mm") is None and g10c["plan_view"].get("span_mm") is None
        assert g10c_exec.get("end_offset_mm") is None and g10c_exec.get("span_mm") is None
        assert abs(float(g10c_exec["start_offset_mm"])) <= 1e-6
        assert g10c_exec["body_ids"] == [blk_thru_regen_id], g10c_exec["body_ids"]
        g10c_def = assert_through_all_definition(g10c_exec, "g10c-thru-regen-hole")
        expected_g10c_parents = {
            fixture["sketches"]["sk_thru_regen_hole"]["feature_journal_id"],
            fixture["bodies"]["BLK_THRU_REGEN"]["feature_journal_id"],
        }
        assert set(g10c_def["parent_feature_ids"]) == expected_g10c_parents, (
            g10c_def["parent_feature_ids"],
            sorted(expected_g10c_parents),
        )
        assert_vol_close(g10c_exec["volume_mm3"], g10c_vol_before, "g10c-thru-init-vol")
        assert_bbox_close(g10c_exec["bbox_mm"], [310.0, 105.0, 0.0, 330.0, 125.0, 20.0], "g10c-thru-init-bbox")

        thru_width_dim_id = fixture["sketches"]["sk_blk_thru_regen"]["constraints"]["width_dim"]["journal_id"]
        g10c_p_oid, g10c_p_res, _, _ = operation(
            "nx_prepare_operation",
            "g10c-prep-width-28",
            revision_id=revision,
            sketch_id=sk_id("sk_blk_thru_regen"),
            constraint_id=thru_width_dim_id,
            value="28",
            unit="mm",
        )
        g10c_p_plan_id = (g10c_p_res.get("plan") or {}).get("plan_id") or g10c_p_res["plan_id"]
        g10c_pe_oid, g10c_pe_res, _, _ = operation("nx_execute_plan", "g10c-exec-width-28", plan_id=g10c_p_plan_id)
        assert g10c_pe_res.get("mutation_state") == "APPLIED", safe_err_summary("g10c-exec-width-28", g10c_pe_res)
        revision = g10c_pe_res["revision_id"]
        g10c_pv_oid, g10c_pv_res, _, _ = operation(
            "nx_verify_part", "g10c-verify-width-28", execute_operation_id=g10c_pe_oid
        )
        assert g10c_pv_res.get("verified") is True, safe_err_summary("g10c-verify-width-28", g10c_pv_res)
        assert_checks_verified(g10c_pv_res.get("checks"), "g10c-verify-width-28", required=SAVE_COPY_CHECKS)

        part_g10c = read("nx_inspect_part", **creds)
        thru_after = body_by_id(part_g10c, blk_thru_regen_id)
        g10c_vol_after = 11200.0 - 448.0 * math.pi
        assert_vol_close(thru_after["volume_mm3"], g10c_vol_after, "g10c-thru-regen-vol", tol=0.2)
        assert_bbox_close(body_bbox(thru_after), [310.0, 105.0, 0.0, 338.0, 125.0, 20.0], "g10c-thru-regen-bbox")
        assert_bystander_preserved(part_g10c, blk_bystander_id, "g10c")
        summary["cases"].append({
            "case": "10c-through-all-dynamic-regeneration",
            "extrude_exec_op": g10c["execute_op"],
            "extrude_verify_op": g10c["verify_op"],
            "end_trim_type": g10c_def["end_trim_type"],
            "active_expressions": g10c_def["active_expressions"],
            "parent_feature_ids": g10c_def["parent_feature_ids"],
            "param_prepare_op": g10c_p_oid,
            "param_exec_op": g10c_pe_oid,
            "param_verify_op": g10c_pv_oid,
            "volume_before_mm3": g10c_exec["volume_mm3"],
            "volume_after_mm3": thru_after["volume_mm3"],
            "expected_volume_after_mm3": g10c_vol_after,
            "status": "PASS",
        })

        # Prepare an unexecuted plan on sk_postreopen before Group 11 so Group 13 can prove STALE_PLAN cleanly.
        _, stale_prep_res, _, _ = operation(
            "nx_prepare_extrude",
            "g13-prep-will-be-stale",
            revision_id=revision,
            sketch_id=sk_id("sk_postreopen"),
            mode="create",
            direction="negative",
            extent="finite",
            profile_output="solid",
            start_offset_mm=-2,
            end_offset_mm=10,
        )
        stale_plan_id = (stale_prep_res.get("plan") or stale_prep_res).get("plan_id") or stale_prep_res["plan_id"]

        # === Group 11: Split-body subtract on BLK_SPLIT (2 bodies, 18000 mm^3, delta -4500 mm^3) ===
        g11 = apply_extrude(
            "g11-split-cut",
            revision_id=revision,
            sketch_id=sk_id("sk_split_cut"),
            mode="subtract",
            direction="positive",
            extent="finite",
            profile_output="solid",
            start_offset_mm=-2,
            end_offset_mm=17,
            target_body_id=blk_split_id,
        )
        revision = g11["revision_id"]
        g11_exec = g11["exec_res"]
        assert len(g11_exec["body_ids"]) == 2 and len(g11_exec["bodies"]) == 2
        assert all(b["is_solid"] is True for b in g11_exec["bodies"])
        split_vols = sorted(float(b["volume_mm3"]) for b in g11_exec["bodies"])
        assert_vol_close(split_vols[0], 9000.0, "g11-split-half-0")
        assert_vol_close(split_vols[1], 9000.0, "g11-split-half-1")
        assert_vol_close(g11_exec["volume_mm3"], 18000.0, "g11-split-total")
        assert_vol_close((g11["ver_res"].get("evidence") or g11["ver_res"])["volume_mm3"], 18000.0, "g11-verify-total")
        assert_bystander_preserved(read("nx_inspect_part", **creds), blk_bystander_id, "g11")
        summary["cases"].append({
            "case": "11-split-body-subtract",
            "execute_op": g11["execute_op"],
            "verify_op": g11["verify_op"],
            "body_ids": g11_exec["body_ids"],
            "total_volume_mm3": g11_exec["volume_mm3"],
            "checks": g11["checks"],
            "status": "PASS",
        })

        # === Group 12: Live FACE_SELECTOR sketch on BLK_M4 + subtract + M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED ===
        q_m4 = read(
            "nx_query_faces",
            **creds,
            revision_id=revision,
            selector="outermost positive Z side",
            body_id=blk_m4_id,
        )
        assert q_m4.get("selection_status") == "unique" and len(q_m4.get("candidates") or []) == 1, safe_err_summary("g12-query-m4", q_m4)
        m4_cand = q_m4["candidates"][0]
        m4_frame = m4_cand["frame"]
        m4_delta = [float(m4_cand["centroid_mm"][i]) - float(m4_frame["origin_mm"][i]) for i in range(3)]
        m4_offset = [
            round(dot(m4_delta, [float(x) for x in m4_frame["x_axis_world"]]), 6),
            round(dot(m4_delta, [float(x) for x in m4_frame["y_axis_world"]]), 6),
        ]

        g12_sk_prep_oid, g12_sk_prep_res, _, _ = operation(
            "nx_prepare_sketch",
            "g12-prep-m4-sketch",
            revision_id=revision,
            support_face_selector="outermost positive Z side",
            support_body_id=blk_m4_id,
            face_origin_offset_mm=m4_offset,
            constraint_mode="legacy_driving",
            geometries=[
                {"id": "m4_cut_circle", "type": "circle", "center_mm": [0.0, 0.0], "diameter_mm": 12.0},
            ],
        )
        g12_sk_plan_id = (g12_sk_prep_res.get("plan") or g12_sk_prep_res).get("plan_id") or g12_sk_prep_res["plan_id"]
        g12_sk = execute_and_verify("g12-m4-sketch", g12_sk_plan_id, revision)
        revision = g12_sk["revision_id"]
        m4_sketch_id = g12_sk["exec_res"]["sketch_id"]

        sk_m4_before = inspect_sk(m4_sketch_id)
        sup_m4_before = sk_m4_before.get("support_association") or {}
        assert sup_m4_before.get("support_kind") == "FACE_SELECTOR", redact_safe(sup_m4_before)
        assert sup_m4_before.get("in_face_domain") is True, redact_safe(sup_m4_before)
        assert m4_own_cut_ids(sk_m4_before) == [], m4_own_cut_ids(sk_m4_before)
        m4_driving = g12_sk["exec_res"].get("driving_dimensions") or []
        m4_diam_hits = [d for d in m4_driving if d.get("constraint_type") == "DiameterDim"]
        assert len(m4_diam_hits) == 1, redact_safe(m4_driving)
        m4_diam_cid = m4_diam_hits[0]["constraint_id"]

        g12_expected_vol = 19200.0 - 180.0 * math.pi
        g12_cut = apply_extrude(
            "g12-m4-sub-pocket",
            revision_id=revision,
            sketch_id=m4_sketch_id,
            mode="subtract",
            direction="negative",
            extent="finite",
            profile_output="solid",
            start_offset_mm=0,
            end_offset_mm=5,
            target_body_id=blk_m4_id,
        )
        revision = g12_cut["revision_id"]
        g12_cut_feature_id = g12_cut["exec_res"]["feature_id"]
        assert g12_cut["exec_res"]["body_ids"] == [blk_m4_id]
        assert_vol_close(g12_cut["exec_res"]["volume_mm3"], g12_expected_vol, "g12-m4-vol")

        sk_m4_after = inspect_sk(m4_sketch_id)
        sup_m4_after = sk_m4_after.get("support_association") or {}
        assert sup_m4_after.get("support_kind") == "FACE_SELECTOR", redact_safe(sup_m4_after)
        assert sup_m4_after.get("in_face_domain") is True, redact_safe(sup_m4_after)
        assert m4_own_cut_ids(sk_m4_after) == [g12_cut_feature_id], (
            m4_own_cut_ids(sk_m4_after),
            g12_cut_feature_id,
        )

        g12_rej_oid, g12_rej_code, _, _, _ = operation(
            "nx_prepare_operation",
            "g12-m4-cut-edit-reject",
            failure="M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
            revision_id=revision,
            sketch_id=m4_sketch_id,
            constraint_id=m4_diam_cid,
            value="14",
            unit="mm",
        )
        assert read("nx_inspect_part", **creds)["revision_id"] == revision
        summary["cases"].append({
            "case": "12-face-selector-sketch-subtract-and-m4-edit-guard",
            "sketch_prepare_op": g12_sk_prep_oid,
            "sketch_exec_op": g12_sk["execute_op"],
            "m4_sketch_id": m4_sketch_id,
            "cut_exec_op": g12_cut["execute_op"],
            "cut_verify_op": g12_cut["verify_op"],
            "m4_volume_after_mm3": g12_cut["exec_res"]["volume_mm3"],
            "in_face_domain_after_cut": sup_m4_after.get("in_face_domain"),
            "own_cut_feature_journal_ids_after_cut": m4_own_cut_ids(sk_m4_after),
            "edit_reject_op": g12_rej_oid,
            "edit_reject_code": g12_rej_code,
            "status": "PASS",
        })

        # === Group 13: Negative rejections ===
        rpc_invalid_cases = [
            ("create-through-all", {
                "sketch_id": sk_id("sk_bidir_neg"), "mode": "create", "direction": "positive",
                "extent": "through_all",
            }),
            ("sheet-unite", {
                "sketch_id": sk_id("sk_sheet_open"), "mode": "unite", "direction": "positive",
                "extent": "finite", "profile_output": "sheet", "depth_mm": 5, "target_body_id": blk_main_id,
            }),
            ("sheet-through-all", {
                "sketch_id": sk_id("sk_sheet_open"), "mode": "subtract", "direction": "positive",
                "extent": "through_all", "profile_output": "sheet", "target_body_id": blk_main_id,
            }),
            ("finite-depth-and-offsets", {
                "sketch_id": sk_id("sk_bidir_neg"), "mode": "create", "direction": "positive",
                "extent": "finite", "depth_mm": 5, "start_offset_mm": 0, "end_offset_mm": 5,
            }),
            ("finite-end-le-start", {
                "sketch_id": sk_id("sk_bidir_neg"), "mode": "create", "direction": "positive",
                "extent": "finite", "start_offset_mm": 10, "end_offset_mm": 5,
            }),
            ("through-all-with-end-offset", {
                "sketch_id": sk_id("sk_sub_through"), "mode": "subtract", "direction": "negative",
                "extent": "through_all", "start_offset_mm": -25, "end_offset_mm": 10, "target_body_id": blk_main_id,
            }),
            ("unite-missing-target", {
                "sketch_id": sk_id("sk_unite_boss"), "mode": "unite", "direction": "positive",
                "extent": "finite", "depth_mm": 5,
            }),
            ("create-with-target", {
                "sketch_id": sk_id("sk_bidir_neg"), "mode": "create", "direction": "positive",
                "extent": "finite", "depth_mm": 5, "target_body_id": blk_main_id,
            }),
        ]
        rpc_rejected = []
        for tag, payload in rpc_invalid_cases:
            rpc_err = client.call_expect_rpc_error(
                "nx_prepare_extrude",
                dict(creds, operation_id=f"v5p4t26-g13-{tag}-{uuid.uuid4().hex[:10]}", revision_id=revision, **payload),
            )
            assert rpc_err.get("code") == -32602, (tag, redact_safe(rpc_err))
            rpc_rejected.append({"case": tag, "code": rpc_err["code"]})

        bridge_reject_cases = [
            ("open-for-solid", "UNSUPPORTED_PROFILE", {
                "sketch_id": sk_id("sk_sheet_open"), "mode": "create", "direction": "positive",
                "extent": "finite", "profile_output": "solid", "depth_mm": 5,
            }),
            ("branch-for-solid", "UNSUPPORTED_PROFILE", {
                "sketch_id": sk_id("sk_invalid_branch"), "mode": "create", "direction": "positive",
                "extent": "finite", "profile_output": "solid", "depth_mm": 5,
            }),
            ("branch-for-sheet", "UNSUPPORTED_PROFILE", {
                "sketch_id": sk_id("sk_invalid_branch"), "mode": "create", "direction": "positive",
                "extent": "finite", "profile_output": "sheet", "depth_mm": 5,
            }),
            ("ref-only-for-solid", "UNSUPPORTED_PROFILE", {
                "sketch_id": sk_id("sk_invalid_ref_only"), "mode": "create", "direction": "positive",
                "extent": "finite", "profile_output": "solid", "depth_mm": 5,
            }),
            ("body-not-found", "BODY_NOT_FOUND", {
                "sketch_id": sk_id("sk_unite_boss"), "mode": "subtract", "direction": "positive",
                "extent": "finite", "start_offset_mm": 0, "end_offset_mm": 5,
                "target_body_id": "NONEXISTENT_T26_BODY_99999",
            }),
            ("unsupported-sheet-target", "UNSUPPORTED_BODY", {
                "sketch_id": sk_id("sk_unite_boss"), "mode": "unite", "direction": "positive",
                "extent": "finite", "start_offset_mm": 0, "end_offset_mm": 5,
                "target_body_id": sheet_open_body_id,
            }),
        ]
        bridge_rejected = []
        for tag, exp_code, payload in bridge_reject_cases:
            rej_oid, rej_code, _, _, _ = operation(
                "nx_prepare_extrude", f"g13-{tag}", failure=exp_code, revision_id=revision, **payload
            )
            assert read("nx_inspect_part", **creds)["revision_id"] == revision
            bridge_rejected.append({"case": tag, "operation_id": rej_oid, "code": rej_code})

        stale_oid, stale_code, stale_res, stale_body, _ = operation(
            "nx_execute_plan", "g13-stale-plan", plan_id=stale_plan_id, failure="STALE_PLAN"
        )
        assert stale_body.get("state") == "FAILED" or stale_code == "STALE_PLAN"
        assert stale_res.get("mutation_state") in {None, "UNCHANGED"}, safe_err_summary("g13-stale-plan", stale_res)

        used_oid, used_code, _, _, _ = operation(
            "nx_execute_plan", "g13-plan-already-used", plan_id=g3_plan_id, failure="PLAN_ALREADY_USED"
        )

        vm_oid, vm_code, vm_res, vm_body, _ = operation(
            "nx_verify_part", "g13-verify-mismatch", execute_operation_id=g4_exec_oid, allow_any_failure=True
        )
        assert vm_body.get("state") == "FAILED", safe_err_summary("g13-verify-mismatch", vm_body)
        assert not vm_body.get("outcome_unknown"), safe_err_summary("g13-verify-mismatch", vm_body)
        assert vm_res.get("verified") is False, safe_err_summary("g13-verify-mismatch", vm_res)
        assert vm_code == "UG11_VERIFICATION_MISMATCH", safe_err_summary("g13-verify-mismatch", vm_body)
        assert read("nx_inspect_part", **creds)["revision_id"] == revision

        summary["cases"].append({
            "case": "13-negative-rejections-and-verify-mismatch",
            "rpc_rejected": rpc_rejected,
            "bridge_rejected": bridge_rejected,
            "stale_plan_op": stale_oid,
            "stale_plan_code": stale_code,
            "plan_already_used_op": used_oid,
            "plan_already_used_code": used_code,
            "verify_mismatch_op": vm_oid,
            "verify_mismatch_code": vm_code,
            "status": "PASS",
        })

        # === Group 14: Atomic rollback tests (miss, swallow, buried unite, M4 subtract rollback) ===
        part_before_14 = read("nx_inspect_part", **creds)
        rb_summary = []
        for tag, target_sk_id, rb_mode, z_start, z_end, rb_target_body, expected_nx_code in (
            ("g14a-sub-miss", sk_id("sk_sub_miss"), "subtract", 0, 20, blk_main_id, "670030"),
            ("g14b-sub-swallow", sk_id("sk_sub_swallow"), "subtract", -5, 35, blk_main_id, "670029"),
            ("g14c-unite-buried-no-effect", sk_id("sk_unite_boss"), "unite", 2, 18, blk_main_id, None),
            ("g14d-m4-cut-rollback", m4_sketch_id, "subtract", 10, 15, blk_m4_id, "670030"),
        ):
            p_oid, p_res, _, _ = operation(
                "nx_prepare_extrude",
                f"{tag}-prep",
                revision_id=revision,
                sketch_id=target_sk_id,
                mode=rb_mode,
                direction="positive",
                extent="finite",
                profile_output="solid",
                start_offset_mm=z_start,
                end_offset_mm=z_end,
                target_body_id=rb_target_body,
            )
            p_id = (p_res.get("plan") or p_res).get("plan_id") or p_res["plan_id"]
            e_oid, e_code, e_res, e_body, _ = operation(
                "nx_execute_plan", f"{tag}-exec", plan_id=p_id, allow_any_failure=True
            )
            assert e_body.get("state") == "FAILED", safe_err_summary(tag, e_body)
            assert e_res.get("mutation_state") == "ROLLED_BACK", safe_err_summary(tag, e_res)
            assert e_res.get("operation_phase") == "mutate_and_update", safe_err_summary(tag, e_res)
            err_codes = extract_error_codes(e_code, e_res, e_body)
            nx_err = e_res.get("nx_error_code")
            if expected_nx_code is None:
                assert "M3_BOOLEAN_NO_EFFECT" in err_codes, (tag, sorted(err_codes), safe_err_summary(tag, e_res))
            else:
                assert ("M3_BOOLEAN_NO_EFFECT" in err_codes) or (nx_err == expected_nx_code), (
                    tag,
                    sorted(err_codes),
                    expected_nx_code,
                    safe_err_summary(tag, e_res),
                )
            part_after_rb = read("nx_inspect_part", **creds)
            assert_part_state_restored(part_before_14, part_after_rb, tag)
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
            }
            if tag == "g14d-m4-cut-rollback":
                m4_cuts_after_rb = m4_own_cut_ids(inspect_sk(m4_sketch_id))
                assert m4_cuts_after_rb == [g12_cut_feature_id], (
                    "rolled-back M4 cut leaked into own_cut_feature_journal_ids",
                    m4_cuts_after_rb,
                    g12_cut_feature_id,
                )
                rb_entry["own_cut_feature_journal_ids"] = m4_cuts_after_rb
            rb_summary.append(rb_entry)
        summary["cases"].append({
            "case": "14-atomic-boolean-rollbacks",
            "rollbacks": rb_summary,
            "status": "PASS",
        })

        # === Group 15: Save-copy & reopen persistence + clean checks + post-reopen extrude + 2nd save ===
        part_pre_save = read("nx_inspect_part", **creds)
        solids_pre = [b for b in part_pre_save["bodies"] if b["is_solid"] is True]
        sheets_pre = [b for b in part_pre_save["bodies"] if b["is_solid"] is False]
        assert len(solids_pre) == 13 and len(sheets_pre) == 4, (len(solids_pre), len(sheets_pre))

        save_path.parent.mkdir(parents=True, exist_ok=True)
        save1_oid, saved1, _, _ = operation(
            "nx_save_copy", "g15-save-reopen", target_path=str(save_path), reopen=True
        )
        assert saved1["saved"] is True and saved1["reopened"] is True, safe_err_summary("g15-save-reopen", saved1)
        save1_checks = assert_checks_verified(saved1.get("checks"), "g15-save-reopen", required=SAVE_COPY_CHECKS)
        old_creds = creds
        creds = {
            "ownership_id": saved1["new_ownership_id"],
            "binding_epoch": saved1["new_binding_epoch"],
        }
        assert creds["ownership_id"] != old_creds["ownership_id"]
        assert creds["binding_epoch"] != old_creds["binding_epoch"]

        reopened = read("nx_inspect_part", **creds)
        assert reopened["read_effects"]["is_modified_before_read"] is False
        assert reopened["read_effects"]["is_modified_after_read"] is False
        revision = reopened["revision_id"]
        assert len(reopened["bodies"]) == len(part_pre_save["bodies"]) == 17
        assert _num_close(
            strip_session_tags(reopened["bodies"]),
            strip_session_tags(part_pre_save["bodies"]),
            1e-3,
        ), "bodies changed across save/reopen"
        assert_bystander_preserved(reopened, blk_bystander_id, "g15-reopen")
        sk_m4_reopen = inspect_sk(m4_sketch_id)
        assert (sk_m4_reopen.get("support_association") or {}).get("in_face_domain") is True
        assert m4_own_cut_ids(sk_m4_reopen) == [g12_cut_feature_id]

        # Clean reopened preview must preserve is_modified == False.
        clean_prep_oid, _, _, _ = operation(
            "nx_prepare_extrude",
            "g15-clean-reopen-preview",
            revision_id=revision,
            sketch_id=sk_id("sk_postreopen"),
            mode="create",
            direction="negative",
            extent="finite",
            profile_output="solid",
            start_offset_mm=-2,
            end_offset_mm=10,
        )
        after_clean_prep = read("nx_inspect_part", **creds)
        assert after_clean_prep["revision_id"] == revision
        assert after_clean_prep["read_effects"]["is_modified_before_read"] is False
        assert after_clean_prep["read_effects"]["is_modified_after_read"] is False

        # Clean reopened post-commit rollback (buried unite -> M3_BOOLEAN_NO_EFFECT) must restore is_modified == False.
        clean_rb_p_oid, clean_rb_p_res, _, _ = operation(
            "nx_prepare_extrude",
            "g15-clean-rb-prep",
            revision_id=revision,
            sketch_id=sk_id("sk_unite_boss"),
            mode="unite",
            direction="positive",
            extent="finite",
            profile_output="solid",
            start_offset_mm=2,
            end_offset_mm=18,
            target_body_id=blk_main_id,
        )
        clean_rb_plan_id = (clean_rb_p_res.get("plan") or clean_rb_p_res).get("plan_id") or clean_rb_p_res["plan_id"]
        clean_rb_e_oid, clean_rb_code, clean_rb_res, clean_rb_body, _ = operation(
            "nx_execute_plan", "g15-clean-rb-exec", plan_id=clean_rb_plan_id, allow_any_failure=True
        )
        assert clean_rb_body.get("state") == "FAILED", safe_err_summary("g15-clean-rb-exec", clean_rb_body)
        assert clean_rb_res.get("mutation_state") == "ROLLED_BACK", safe_err_summary("g15-clean-rb-exec", clean_rb_res)
        clean_rb_codes = extract_error_codes(clean_rb_code, clean_rb_res, clean_rb_body)
        assert "M3_BOOLEAN_NO_EFFECT" in clean_rb_codes, (sorted(clean_rb_codes), safe_err_summary("g15-clean-rb-exec", clean_rb_res))
        after_clean_rb = read("nx_inspect_part", **creds)
        assert after_clean_rb["read_effects"]["is_modified_before_read"] is False
        assert after_clean_rb["read_effects"]["is_modified_after_read"] is False
        assert_part_state_restored(reopened, after_clean_rb, "g15-clean-rollback")
        revision = after_clean_rb["revision_id"]

        # Post-reopen extrude on sk_postreopen + verify + 2nd save_copy(reopen=True).
        g15_post = apply_extrude(
            "g15-postreopen-extrude",
            revision_id=revision,
            sketch_id=sk_id("sk_postreopen"),
            mode="create",
            direction="negative",
            extent="finite",
            profile_output="solid",
            start_offset_mm=-2,
            end_offset_mm=10,
        )
        revision = g15_post["revision_id"]
        g15_post_exec = g15_post["exec_res"]
        assert len(g15_post_exec["body_ids"]) == 1 and g15_post_exec["bodies"][0]["is_solid"] is True
        assert_vol_close(g15_post_exec["volume_mm3"], 3600.0, "g15-postreopen-vol")
        assert_bbox_close(g15_post_exec["bbox_mm"], [85.0, -80.0, -10.0, 105.0, -65.0, 2.0], "g15-postreopen-bbox")
        pre_save2 = read("nx_inspect_part", **creds)

        save2_oid, saved2, _, _ = operation(
            "nx_save_copy", "g15-save-postreopen", target_path=str(postreopen_save_path), reopen=True
        )
        assert saved2["saved"] is True and saved2["reopened"] is True, safe_err_summary("g15-save-postreopen", saved2)
        save2_checks = assert_checks_verified(saved2.get("checks"), "g15-save-postreopen", required=SAVE_COPY_CHECKS)
        creds = {
            "ownership_id": saved2["new_ownership_id"],
            "binding_epoch": saved2["new_binding_epoch"],
        }
        final_part = read("nx_inspect_part", **creds)
        assert final_part["read_effects"]["is_modified_before_read"] is False
        assert final_part["read_effects"]["is_modified_after_read"] is False
        final_solids = [b for b in final_part["bodies"] if b["is_solid"] is True]
        final_sheets = [b for b in final_part["bodies"] if b["is_solid"] is False]
        assert len(final_solids) == 14 and len(final_sheets) == 4, (len(final_solids), len(final_sheets))
        assert len(final_part["bodies"]) == len(pre_save2["bodies"]) == 18
        assert _num_close(
            strip_session_tags(final_part["bodies"]),
            strip_session_tags(pre_save2["bodies"]),
            1e-3,
        ), "bodies changed across 2nd save/reopen"
        post_body = body_by_id(final_part, g15_post_exec["body_id"])
        assert_vol_close(post_body["volume_mm3"], 3600.0, "g15-final-postreopen-vol", tol=0.2)
        assert_bbox_close(body_bbox(post_body), [85.0, -80.0, -10.0, 105.0, -65.0, 2.0], "g15-final-postreopen-bbox")
        assert_bystander_preserved(final_part, blk_bystander_id, "g15-final")

        summary["cases"].append({
            "case": "15-save-reopen-clean-checks-and-postreopen-extrude",
            "save1_op": save1_oid,
            "save1_checks": save1_checks,
            "clean_preview_op": clean_prep_oid,
            "clean_rollback_prep_op": clean_rb_p_oid,
            "clean_rollback_exec_op": clean_rb_e_oid,
            "clean_rollback_codes": sorted(clean_rb_codes),
            "is_modified_after_clean_preview": after_clean_prep["read_effects"]["is_modified_after_read"],
            "is_modified_after_clean_rollback": after_clean_rb["read_effects"]["is_modified_after_read"],
            "postreopen_exec_op": g15_post["execute_op"],
            "postreopen_verify_op": g15_post["verify_op"],
            "postreopen_checks": g15_post["checks"],
            "save2_op": save2_oid,
            "save2_checks": save2_checks,
            "final_solid_count": len(final_solids),
            "final_sheet_count": len(final_sheets),
            "status": "PASS",
        })
        summary["reopen_verified"] = True
    except Exception as exc:
        summary["error"] = redact_safe(repr(exc))
        raise
    finally:
        try:
            if creds:
                st = read("nx_bridge_status")
                summary["halted"] = bool(
                    summary.get("in_flight") or summary["halted"] or st["writes_halted"] or st["active_operations"]
                )
                if not summary["halted"]:
                    ret = read("nx_return", **creds)
                    end = read("nx_bridge_status")
                    summary["return_status"] = {
                        "ownership_state": ret["ownership_state"],
                        "safe_for_human": ret["safe_for_human"],
                        "writes_halted": end["writes_halted"],
                        "active_operations": end["active_operations"],
                    }
                    assert ret["ownership_state"] == "HUMAN_OWNED" and ret["safe_for_human"]
                    assert not end["writes_halted"] and end["active_operations"] == 0
        finally:
            if not args.bootstrap_only:
                (ev_dir / "summary.json").write_text(
                    json.dumps(redact_safe(summary), indent=2),
                    encoding="utf-8",
                )
            client.close()
    assert not summary["halted"]
    print("V5_P4_T26_LIVE_PASS")


if __name__ == "__main__":
    main()
