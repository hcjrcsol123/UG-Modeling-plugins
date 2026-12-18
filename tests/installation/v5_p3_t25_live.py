"""V5 P3 T25 UG11 live sketch reference conversion acceptance via STDIO."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import re
import time
import uuid

from v5_p3_t20_live import McpClient, dot, pt_close, sketch_frame
from v5_p3_t22_t23_live import (
    ANG_TOL,
    POS_TOL,
    _num_close,
    cross3,
    diff_existing,
    dist3,
    geom_map,
    vec3,
    vec_len,
)


def wait_op(client: McpClient, oid: str, max_polls: int = 180, interval_s: float = 0.25) -> dict:
    for _ in range(max_polls):
        is_err, body = client.call("nx_get_operation", {"operation_id": oid})
        if is_err:
            return body
        if body.get("state") not in {"QUEUED", "RUNNING"}:
            return body
        time.sleep(interval_s)
    raise RuntimeError(f"Timed out waiting for operation {oid}")


EXPECTED_DIM_FIELDS = [
    "dimension_state",
    "solver_participation",
    "computed_size",
    "expression_value",
    "expression_flags",
]
EXPECTED_CHECKS = (
    "reference_conversion_targets",
    "sketch_geometry",
    "sketch_constraints",
    "sketch_frames",
    "source_associations",
    "non_target_geometry",
    "history",
    "bodies",
    "sketch_solver_status",
    "profile_candidates",
    "dirty_state",
)
CLEAN_SOLVER_STATUSES = {"UnderConstrained", "WellConstrained"}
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


class RedactingMcpClient(McpClient):
    """McpClient subclass that redacts both ownership_id and any token keys in events.jsonl."""

    def _record(self, event: str, **fields):
        payload = redact_safe({"ts": time.time(), "event": event, **fields})
        self.log.write(json.dumps(payload, ensure_ascii=False) + "\n")
        self.log.flush()


def assert_orthonormal_frame(frame: dict, expected: dict) -> None:
    for key in ("origin_mm", "x_axis_world", "y_axis_world", "normal_world"):
        assert pt_close(frame[key], expected[key], POS_TOL), (key, frame[key], expected[key])
    ux = vec3(frame["x_axis_world"])
    uy = vec3(frame["y_axis_world"])
    un = vec3(frame["normal_world"])
    assert abs(vec_len(ux) - 1.0) <= ANG_TOL, ux
    assert abs(vec_len(uy) - 1.0) <= ANG_TOL, uy
    assert abs(vec_len(un) - 1.0) <= ANG_TOL, un
    assert abs(dot(ux, uy)) <= ANG_TOL, (ux, uy)
    assert abs(dot(ux, un)) <= ANG_TOL, (ux, un)
    assert abs(dot(uy, un)) <= ANG_TOL, (uy, un)
    assert abs(dot(cross3(ux, uy), un) - 1.0) <= ANG_TOL, (ux, uy, un)


def assert_all_checks_verified(checks: dict, label: str) -> dict[str, str]:
    assert isinstance(checks, dict), (label, checks)
    statuses: dict[str, str] = {}
    for name in EXPECTED_CHECKS:
        item = checks.get(name)
        assert isinstance(item, dict) and item.get("status") == "VERIFIED", (
            label,
            name,
            {k: (v.get("status") if isinstance(v, dict) else v) for k, v in checks.items()},
        )
        statuses[name] = item["status"]
    return statuses


def extract_contour_candidates_after(res: dict, ver: dict | None = None) -> list[dict]:
    for container in (
        res,
        res.get("evidence") if isinstance(res.get("evidence"), dict) else None,
        (ver or {}).get("evidence") if isinstance((ver or {}).get("evidence"), dict) else None,
    ):
        if isinstance(container, dict) and isinstance(container.get("contour_candidates_after"), list):
            return container["contour_candidates_after"]
    for checks in (
        (ver or {}).get("checks"),
        (res.get("verification") or {}).get("checks"),
        (res.get("evidence") or {}).get("checks") if isinstance(res.get("evidence"), dict) else None,
    ):
        if isinstance(checks, dict):
            pc = checks.get("profile_candidates")
            detail = pc.get("detail") if isinstance(pc, dict) else None
            if isinstance(detail, dict) and isinstance(detail.get("candidates_after"), list):
                return detail["candidates_after"]
    raise AssertionError(("contour_candidates_after missing from result/verification", res, ver))


def extract_select_all_project_feature_curves(res: dict, ver: dict | None = None) -> bool:
    native_op = res.get("native_operation") if isinstance(res.get("native_operation"), dict) else {}
    factory = native_op.get("factory") if isinstance(native_op.get("factory"), dict) else {}
    for candidate in (
        factory.get("select_all_project_feature_curves"),
        native_op.get("select_all_project_feature_curves"),
    ):
        if isinstance(candidate, bool):
            return candidate
    for checks in (
        (ver or {}).get("checks"),
        (res.get("verification") or {}).get("checks"),
        (res.get("evidence") or {}).get("checks") if isinstance(res.get("evidence"), dict) else None,
    ):
        if isinstance(checks, dict):
            tgt = checks.get("reference_conversion_targets")
            detail = tgt.get("detail") if isinstance(tgt, dict) else None
            fe = detail.get("factory_evidence") if isinstance(detail, dict) else None
            if isinstance(fe, dict) and isinstance(fe.get("select_all_project_feature_curves"), bool):
                return fe["select_all_project_feature_curves"]
            if isinstance(detail, dict) and isinstance(detail.get("select_all_project_feature_curves"), bool):
                return detail["select_all_project_feature_curves"]
    ev = res.get("evidence") if isinstance(res.get("evidence"), dict) else {}
    ev_nat = ev.get("native_operation") if isinstance(ev.get("native_operation"), dict) else {}
    ev_fac = ev_nat.get("factory") if isinstance(ev_nat.get("factory"), dict) else {}
    for candidate in (
        ev_fac.get("select_all_project_feature_curves"),
        ev_nat.get("select_all_project_feature_curves"),
    ):
        if isinstance(candidate, bool):
            return candidate
    raise AssertionError(("select_all_project_feature_curves missing from result/verification", res, ver))


def extract_rollback_evidence(res: dict, label: str) -> dict:
    ev = res.get("evidence") if isinstance(res.get("evidence"), dict) else {}
    native_op = res.get("native_operation") if isinstance(res.get("native_operation"), dict) else {}
    if isinstance(ev.get("rollback"), dict):
        rollback = ev["rollback"]
    elif isinstance(native_op.get("rollback"), dict):
        rollback = native_op["rollback"]
    elif isinstance(ev, dict) and ev:
        rollback = ev
    else:
        raise AssertionError((label, "missing rollback evidence", res))
    assert rollback.get("undo_to_mark_succeeded") is True, (label, rollback)
    if "restored" in rollback:
        assert rollback["restored"] is True, (label, rollback)
    if "full_restoration_proven" in rollback:
        assert rollback["full_restoration_proven"] is True, (label, rollback)
    restored_keys = sorted(k for k in rollback if k.endswith("_restored"))
    assert len(restored_keys) >= 10, (label, restored_keys, rollback)
    assert "dirty_state_restored" in rollback, (label, rollback)
    assert all(rollback[k] is True for k in restored_keys), (
        label,
        {k: rollback[k] for k in restored_keys},
    )
    return rollback


def cons_map(sk: dict) -> dict[str, dict]:
    items = {c["journal_id"]: c for c in sk["constraints"]}
    assert len(items) == len(sk["constraints"])
    return items


def feature_by_id(part_snap: dict, feature_jid: str) -> dict:
    hits = [f for f in part_snap["features"] if f["journal_id"] == feature_jid]
    assert len(hits) == 1, (feature_jid, hits)
    return hits[0]


def expr_by_name(part_snap: dict, expr_name: str) -> dict:
    hits = [e for e in part_snap["expressions"] if e.get("name") == expr_name]
    assert len(hits) == 1, (expr_name, hits)
    return hits[0]


def line_length(geom: dict) -> float:
    assert geom["kind"] == "LINE", geom
    return dist3(geom["start"], geom["end"])


def strip_session_tags(value):
    if isinstance(value, dict):
        return {k: strip_session_tags(v) for k, v in value.items() if k != "tag"}
    if isinstance(value, list):
        return [strip_session_tags(item) for item in value]
    return value


def assert_sketch_untouched(before: dict, after: dict, label: str) -> None:
    assert not diff_existing(before, after), (label, "geometry changed")
    assert len(before["geometry"]) == len(after["geometry"]), (label, len(before["geometry"]), len(after["geometry"]))
    assert len(before["constraints"]) == len(after["constraints"]), (
        label,
        len(before["constraints"]),
        len(after["constraints"]),
    )
    b_cons = cons_map(before)
    a_cons = cons_map(after)
    assert set(b_cons) == set(a_cons), (label, set(b_cons), set(a_cons))
    for jid, bc in b_cons.items():
        ac = a_cons[jid]
        assert bc.get("dimension_state") == ac.get("dimension_state"), (label, jid, bc, ac)
        assert bc.get("solver_participation") == ac.get("solver_participation"), (label, jid, bc, ac)
        if bc.get("computed_size") is not None:
            assert abs(float(bc["computed_size"]) - float(ac["computed_size"])) <= 1e-6, (label, jid, bc, ac)
        if bc.get("expression_value") is not None:
            assert abs(float(bc["expression_value"]) - float(ac["expression_value"])) <= 1e-6, (label, jid, bc, ac)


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
        raise RuntimeError("T25 acceptance requires Python assertions enabled")

    mcp_json_path = resolve_mcp_json(args)
    ev_dir = Path(args.evidence_dir)
    ev_dir.mkdir(parents=True, exist_ok=True)

    save_path: Path | None = None
    postreopen_save_path: Path | None = None
    if not args.bootstrap_only:
        if not args.save_part:
            raise ValueError("--save-part is required unless --bootstrap-only is specified")
        save_path = Path(args.save_part)
        stem = save_path.stem[:-6] if save_path.stem.endswith("-final") else save_path.stem
        postreopen_save_path = save_path.with_name(f"{stem}-postreopen{save_path.suffix}")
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
        assert not err, (name, body.get("error"))
        return body

    def inspect_sk(sid: str) -> dict:
        return read("nx_inspect_sketch", **creds, sketch_id=sid)["sketch"]

    def assert_safe_bridge(label: str, oid: str) -> dict:
        st = read("nx_bridge_status")
        if st["writes_halted"] or st["active_operations"]:
            summary["halted"] = True
            raise RuntimeError(("Unsafe bridge state", label, oid, st))
        return st

    def operation(
        name: str,
        label: str,
        *,
        failure: str | None = None,
        allow_any_failure: bool = False,
        **fields,
    ):
        oid = f"v5p3t25-{label}-{uuid.uuid4().hex[:12]}"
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
            raise RuntimeError(("Unexpected outcome", label, oid, body.get("state"), code))
        del summary["in_flight"]
        assert_safe_bridge(label, oid)
        if expect_fail:
            assert err or body.get("state") == "FAILED", (label, body.get("state"), body)
            if failure is not None:
                assert code == failure, (label, code, failure, body)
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
            raise AssertionError((label, code, body.get("state"), res.get("mutation_state"), body))
        return oid, res, body, record

    def edit_ref_conv(label: str, *, revision_id: str, sketch_id: str, object_ids: list[str], target_state: str):
        oid, res, body, record = operation(
            "nx_edit_sketch_reference_conversion",
            label,
            revision_id=revision_id,
            sketch_id=sketch_id,
            object_ids=object_ids,
            target_state=target_state,
        )
        assert body.get("success") is True and body.get("verified") is True, (label, body)
        assert res.get("mutation_state") == "APPLIED" and res.get("verified") is True, (label, res)
        ver_block = res.get("verification") or {}
        assert ver_block.get("verified") is True, (label, ver_block)
        checks = assert_all_checks_verified(ver_block.get("checks"), label)
        return oid, res, body, checks

    def assert_capabilities_t25(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_sketch_reference_conversion_adapter_available"] is True
        assert caps["model_sketch_reference_conversion_write_enabled"] is expected_write, caps
        assert "operation.prepare_sketch_reference_conversion" in caps["available_operations"]
        assert "operation.edit_sketch_reference_conversion" in caps["available_operations"]
        assert caps["read_support"]["sketch_dimension_fields"] == EXPECTED_DIM_FIELDS
        native = caps["model_native_geometry_support"]
        assert "operation.prepare_sketch_reference_conversion" in native["prepare_operations"]
        rc = native["sketch_reference_conversion"]
        assert rc["prepare_operation"] == "operation.prepare_sketch_reference_conversion"
        assert rc["edit_operation"] == "operation.edit_sketch_reference_conversion"
        assert rc["adapter_available"] is True
        assert rc["write_enabled"] is expected_write
        assert rc["supported_curve_types"] == ["Line", "Arc"]
        assert rc["supported_dimension_types"] == ["HorizontalDim", "VerticalDim"]
        assert rc["dimension_unit"] == "mm"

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
        assert fixture["modified_after_save"] is False

        # === Check 1: Pre-takeover & post-takeover bridge status + capabilities ===
        st_pre = read("nx_bridge_status")
        assert st_pre["pid"] == args.pid and st_pre["session_epoch"] == args.session_epoch
        assert st_pre["ownership_state"] == "HUMAN_OWNED"
        assert st_pre["model_sketch_reference_conversion_adapter_available"] is True
        assert st_pre["model_sketch_reference_conversion_write_enabled"] is False
        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t25(caps_pre, "HUMAN_OWNED", False)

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
        assert st_post["model_sketch_reference_conversion_adapter_available"] is True
        assert st_post["model_sketch_reference_conversion_write_enabled"] is True
        assert st_post["writes_halted"] is False
        caps_post = read("nx_get_capabilities")
        assert caps_post["model_write_enabled"] is True
        assert_capabilities_t25(caps_post, "AI_OWNED", True)
        summary["cases"].append({"case": "1-pre-post-takeover-capabilities", "status": "PASS"})

        # Baseline clean part & fixture parity readback across all 6 sketches.
        part0 = read("nx_inspect_part", **creds)
        assert part0["read_effects"]["is_modified_before_read"] is False
        assert part0["read_effects"]["is_modified_after_read"] is False
        revision = part0["revision_id"]

        assert set(fixture["sketches"]) == {
            "sk_source",
            "sk_main",
            "sk_negatives",
            "sk_inclined",
            "sk_other",
            "sk_overcon",
        }, list(fixture["sketches"])
        sk_source_m = fixture["sketches"]["sk_source"]
        sk_main_m = fixture["sketches"]["sk_main"]
        sk_neg_m = fixture["sketches"]["sk_negatives"]
        sk_inc_m = fixture["sketches"]["sk_inclined"]
        sk_other_m = fixture["sketches"]["sk_other"]
        sk_overcon_m = fixture["sketches"]["sk_overcon"]

        sk_source_id = sk_source_m["sketch_journal_id"]
        sk_main_id = sk_main_m["sketch_journal_id"]
        sk_neg_id = sk_neg_m["sketch_journal_id"]
        sk_inc_id = sk_inc_m["sketch_journal_id"]
        sk_other_id = sk_other_m["sketch_journal_id"]
        sk_overcon_id = sk_overcon_m["sketch_journal_id"]
        sk_main_feat_id = sk_main_m["feature_journal_id"]

        cproj_pair_feat_jid = fixture["cproj_features"]["cproj_pair"]["feature_journal_id"]
        cproj_driven_feat_jid = fixture["cproj_features"]["cproj_driven"]["feature_journal_id"]
        assert feature_by_id(part0, cproj_pair_feat_jid)["feature_type"].upper() == "CPROJ"
        assert feature_by_id(part0, cproj_driven_feat_jid)["feature_type"].upper() == "CPROJ"

        for sk_key, sk_m in fixture["sketches"].items():
            sk_live = inspect_sk(sk_m["sketch_journal_id"])
            assert sk_live["status"] in CLEAN_SOLVER_STATUSES, (sk_key, sk_live["status"])
            g_live_map = geom_map(sk_live)
            c_live_map = cons_map(sk_live)
            for role, c_rec in sk_m["curves"].items():
                g = g_live_map[c_rec["journal_id"]]
                assert g["reference_status"] == c_rec["reference_status"], (sk_key, role, g, c_rec)
                assert g["object_type"] == c_rec["object_type"], (sk_key, role, g, c_rec)
            for role, obj_rec in (sk_m.get("non_curve_objects") or {}).items():
                g = g_live_map[obj_rec["journal_id"]]
                assert g["object_type"] == obj_rec["object_type"], (sk_key, role, g, obj_rec)
                assert "reference_status" not in g, (sk_key, role, g)
            for role, d_rec in sk_m["constraints"].items():
                d = c_live_map[d_rec["journal_id"]]
                assert d["dimension_state"] == d_rec["dimension_state"], (sk_key, role, d, d_rec)
                assert abs(float(d["computed_size"]) - float(d_rec["computed_size"])) <= 1e-6, (sk_key, role, d, d_rec)
                if d_rec["expression_name"] is None:
                    assert d["expression_name"] is None and d["expression_value"] is None
                else:
                    assert d["expression_name"] == d_rec["expression_name"]
                    assert abs(float(d["expression_value"]) - float(d_rec["expression_value"])) <= 1e-6

        assert "standalone_point" in (sk_neg_m.get("non_curve_objects") or {}), sk_neg_m
        assert sk_neg_m["non_curve_objects"]["standalone_point"]["object_type"] == "Point", sk_neg_m
        assert sk_inc_m.get("continuous_auto_dimensioning_setting") is True, sk_inc_m

        def main_curve(role: str) -> str:
            return sk_main_m["curves"][role]["journal_id"]

        def main_dim(role: str) -> str:
            return sk_main_m["constraints"][role]["journal_id"]

        def neg_curve(role: str) -> str:
            return sk_neg_m["curves"][role]["journal_id"]

        def neg_non_curve(role: str) -> str:
            return sk_neg_m["non_curve_objects"][role]["journal_id"]

        def neg_dim(role: str) -> str:
            return sk_neg_m["constraints"][role]["journal_id"]

        def inc_curve(role: str) -> str:
            return sk_inc_m["curves"][role]["journal_id"]

        def inc_dim(role: str) -> str:
            return sk_inc_m["constraints"][role]["journal_id"]

        def other_curve(role: str) -> str:
            return sk_other_m["curves"][role]["journal_id"]

        src_len_dim_id = sk_source_m["constraints"]["src_len_dim"]["journal_id"]
        src_line_id = sk_source_m["curves"]["src_line"]["journal_id"]
        overcon_ref_dim_id = sk_overcon_m["constraints"]["overcon_ref_h_dim"]["journal_id"]
        overcon_drv_dim_id = sk_overcon_m["constraints"]["overcon_driving_h_dim"]["journal_id"]

        # Verify initial diverged dim explicitly on live part.
        sk_main_init = inspect_sk(sk_main_id)
        div_init = cons_map(sk_main_init)[main_dim("ref_h_dim_diverged")]
        assert div_init["dimension_state"] == "Reference"
        assert div_init["expression_rhs"].strip() == "15"
        assert abs(float(div_init["expression_value"]) - 15.0) <= 1e-6
        assert abs(float(div_init["computed_size"]) - 22.0) <= 1e-6

        # === Check 2: prepare -> execute -> verify (active_line_h, active_partial_arc, active_full_circle -> reference) ===
        sk_other_before_2 = inspect_sk(sk_other_id)
        sk_inc_before_2 = inspect_sk(sk_inc_id)
        active_before_2 = {
            g["journal_id"] for g in sk_main_init["geometry"] if g.get("reference_status") == "Active"
        }
        batch_curves = [
            main_curve("active_line_h"),
            main_curve("active_partial_arc"),
            main_curve("active_full_circle"),
        ]
        prep2_oid, prep2_res, _, _ = operation(
            "nx_prepare_sketch_reference_conversion",
            "c2-prep-active-to-ref",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=batch_curves,
            target_state="reference",
        )
        plan2 = prep2_res["plan"]
        assert plan2["changed_count"] == 3 and plan2["already_target_count"] == 0
        assert plan2["dirty_before"] is False
        part_after_prep2 = read("nx_inspect_part", **creds)
        assert part_after_prep2["revision_id"] == revision
        assert part_after_prep2["read_effects"]["is_modified_before_read"] is False
        assert part_after_prep2["read_effects"]["is_modified_after_read"] is False

        plan2_id = plan2.get("plan_id") or prep2_res["plan_id"]
        exec2_oid, exec2_res, _, _ = operation("nx_execute_plan", "c2-exec-active-to-ref", plan_id=plan2_id)
        assert exec2_res.get("mutation_state") == "APPLIED", exec2_res
        assert exec2_res["revision_id"] != revision
        revision = exec2_res["revision_id"]

        ver2_oid, ver2_res, _, _ = operation(
            "nx_verify_part", "c2-verify-active-to-ref", execute_operation_id=exec2_oid
        )
        assert ver2_res.get("verified") is True, ver2_res
        ver2_checks = assert_all_checks_verified(ver2_res.get("checks"), "c2-verify-active-to-ref")

        cands_after_2 = extract_contour_candidates_after(exec2_res, ver2_res)
        cand_ids_2 = {c["curve_id"] for c in cands_after_2}
        assert set(batch_curves).isdisjoint(cand_ids_2), (batch_curves, cand_ids_2)
        assert cand_ids_2 == active_before_2 - set(batch_curves), (cand_ids_2, active_before_2)

        sk_main_after_2 = inspect_sk(sk_main_id)
        g_after_2 = geom_map(sk_main_after_2)
        for cid in batch_curves:
            assert g_after_2[cid]["reference_status"] == "Reference", (cid, g_after_2[cid])
        assert_sketch_untouched(sk_other_before_2, inspect_sk(sk_other_id), "c2-sk-other")
        assert_sketch_untouched(sk_inc_before_2, inspect_sk(sk_inc_id), "c2-sk-inclined")
        summary["cases"].append({
            "case": "2-prepare-execute-verify-active-to-ref",
            "prepare_op": prep2_oid,
            "execute_op": exec2_oid,
            "verify_op": ver2_oid,
            "checks": ver2_checks,
            "revision_id": revision,
            "status": "PASS",
        })

        # === Check 3: Direct nx_edit_sketch_reference_conversion round-trip -> active + idempotent replay + conflict ===
        rev_before_3 = revision
        edit3_oid, edit3_res, _, edit3_checks = edit_ref_conv(
            "c3-direct-ref-to-active",
            revision_id=rev_before_3,
            sketch_id=sk_main_id,
            object_ids=batch_curves,
            target_state="active",
        )
        revision = edit3_res["revision_id"]
        cands_after_3 = extract_contour_candidates_after(edit3_res)
        assert {c["curve_id"] for c in cands_after_3} == active_before_2
        g_after_3 = geom_map(inspect_sk(sk_main_id))
        for cid in batch_curves:
            assert g_after_3[cid]["reference_status"] == "Active", (cid, g_after_3[cid])

        # Idempotent replay (exact same operation_id + exact same payload).
        idem_err, idem_body = client.call(
            "nx_edit_sketch_reference_conversion",
            dict(
                creds,
                operation_id=edit3_oid,
                revision_id=rev_before_3,
                sketch_id=sk_main_id,
                object_ids=batch_curves,
                target_state="active",
            ),
        )
        idem_rec = idem_body.get("operation") or idem_body
        idem_res = idem_rec.get("result") or {}
        assert not idem_err and idem_body.get("state") == "SUCCEEDED", idem_body
        assert idem_body.get("success") is True and idem_body.get("verified") is True, idem_body
        assert idem_res.get("plan_id") == edit3_res.get("plan_id"), (idem_res, edit3_res)
        assert idem_res.get("revision_id") == revision, (idem_res, revision)

        # OPERATION_ID_CONFLICT (same operation_id + different payload).
        conf_err, conf_body = client.call(
            "nx_edit_sketch_reference_conversion",
            dict(
                creds,
                operation_id=edit3_oid,
                revision_id=rev_before_3,
                sketch_id=sk_main_id,
                object_ids=[main_curve("active_line_h")],
                target_state="active",
            ),
        )
        assert conf_err and (conf_body.get("error") or {}).get("code") == "OPERATION_ID_CONFLICT", conf_body
        assert_safe_bridge("c3-conflict", edit3_oid)
        assert read("nx_inspect_part", **creds)["revision_id"] == revision
        summary["cases"].append({
            "case": "3-direct-edit-roundtrip-idempotency-conflict",
            "operation_id": edit3_oid,
            "checks": edit3_checks,
            "revision_id": revision,
            "status": "PASS",
        })

        # === Check 4: Multi-edge CPROJ single-curve isolation (cproj_pair_1 only: active -> reference -> active) ===
        cproj_pair_1 = main_curve("cproj_pair_1")
        cproj_pair_2 = main_curve("cproj_pair_2")
        c4_ref_oid, c4_ref_res, _, c4_ref_checks = edit_ref_conv(
            "c4-cproj-pair1-to-ref",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[cproj_pair_1],
            target_state="reference",
        )
        assert extract_select_all_project_feature_curves(c4_ref_res) is False
        revision = c4_ref_res["revision_id"]
        g_after_4a = geom_map(inspect_sk(sk_main_id))
        assert g_after_4a[cproj_pair_1]["reference_status"] == "Reference", g_after_4a[cproj_pair_1]
        assert g_after_4a[cproj_pair_2]["reference_status"] == "Active", g_after_4a[cproj_pair_2]
        assert feature_by_id(read("nx_inspect_part", **creds), cproj_pair_feat_jid)["feature_type"].upper() == "CPROJ"

        c4_act_oid, c4_act_res, _, c4_act_checks = edit_ref_conv(
            "c4-cproj-pair1-to-active",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[cproj_pair_1],
            target_state="active",
        )
        assert extract_select_all_project_feature_curves(c4_act_res) is False
        revision = c4_act_res["revision_id"]
        g_after_4b = geom_map(inspect_sk(sk_main_id))
        assert g_after_4b[cproj_pair_1]["reference_status"] == "Active"
        assert g_after_4b[cproj_pair_2]["reference_status"] == "Active"
        summary["cases"].append({
            "case": "4-multi-edge-cproj-isolation",
            "ref_op": c4_ref_oid,
            "active_op": c4_act_oid,
            "select_all_project_feature_curves": False,
            "checks_ref": c4_ref_checks,
            "checks_active": c4_act_checks,
            "revision_id": revision,
            "status": "PASS",
        })

        # === Check 5: Live CPROJ associativity while reference (cproj_driven_line -> ref, then edit src_len_dim 20 -> 26) ===
        cproj_driven = main_curve("cproj_driven_line")
        assert abs(line_length(geom_map(inspect_sk(sk_main_id))[cproj_driven]) - 20.0) <= 1e-4
        c5_ref_oid, c5_ref_res, _, _ = edit_ref_conv(
            "c5-cproj-driven-to-ref",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[cproj_driven],
            target_state="reference",
        )
        revision = c5_ref_res["revision_id"]
        g_driven_ref = geom_map(inspect_sk(sk_main_id))[cproj_driven]
        assert g_driven_ref["reference_status"] == "Reference"
        assert abs(line_length(g_driven_ref) - 20.0) <= 1e-4

        sk_src_now = inspect_sk(sk_source_id)
        src_dim_live = cons_map(sk_src_now)[src_len_dim_id]
        assert src_dim_live["constraint_type"] == "HorizontalDim" and src_dim_live["dimension_state"] == "Driving"
        c5_prep_oid, c5_prep_res, _, _ = operation(
            "nx_prepare_operation",
            "c5-prep-src-len-26",
            revision_id=revision,
            sketch_id=sk_source_id,
            constraint_id=src_len_dim_id,
            value="26",
            unit="mm",
        )
        c5_plan_id = (c5_prep_res.get("plan") or {}).get("plan_id") or c5_prep_res["plan_id"]
        c5_exec_oid, c5_exec_res, _, _ = operation("nx_execute_plan", "c5-exec-src-len-26", plan_id=c5_plan_id)
        assert c5_exec_res.get("mutation_state") == "APPLIED", c5_exec_res
        revision = c5_exec_res["revision_id"]
        c5_ver_oid, c5_ver_res, _, _ = operation(
            "nx_verify_part", "c5-verify-src-len-26", execute_operation_id=c5_exec_oid
        )
        assert c5_ver_res.get("verified") is True, c5_ver_res

        src_line_after = geom_map(inspect_sk(sk_source_id))[src_line_id]
        assert abs(line_length(src_line_after) - 26.0) <= 1e-4, src_line_after
        driven_after = geom_map(inspect_sk(sk_main_id))[cproj_driven]
        driven_len_after = line_length(driven_after)
        assert driven_after["reference_status"] == "Reference", driven_after
        assert abs(driven_len_after - 26.0) <= 1e-4, (driven_len_after, driven_after)
        summary["cases"].append({
            "case": "5-live-cproj-associativity-while-reference",
            "ref_op": c5_ref_oid,
            "param_prep_op": c5_prep_oid,
            "param_exec_op": c5_exec_oid,
            "param_verify_op": c5_ver_oid,
            "cproj_driven_length_after_mm": driven_len_after,
            "revision_id": revision,
            "status": "PASS",
        })

        # === Check 6: Dimensions Driving <-> Reference (driving_h_dim, driving_v_dim) ===
        drv_h = main_dim("driving_h_dim")
        drv_v = main_dim("driving_v_dim")
        sk_main_c6 = inspect_sk(sk_main_id)
        h_before = cons_map(sk_main_c6)[drv_h]
        v_before = cons_map(sk_main_c6)[drv_v]
        h_expr_name = h_before["expression_name"]
        v_expr_name = v_before["expression_name"]
        part_c6_before = read("nx_inspect_part", **creds)
        sk_main_exprs_before = set(feature_by_id(part_c6_before, sk_main_feat_id)["expression_ids"])
        assert {h_expr_name, v_expr_name} <= sk_main_exprs_before, (h_expr_name, v_expr_name, sk_main_exprs_before)

        c6_ref_oid, c6_ref_res, _, c6_ref_checks = edit_ref_conv(
            "c6-dims-to-ref",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[drv_h, drv_v],
            target_state="reference",
        )
        revision = c6_ref_res["revision_id"]
        c_after_6a = cons_map(inspect_sk(sk_main_id))
        for jid, exp_val, exp_name in ((drv_h, 20.0, h_expr_name), (drv_v, 12.0, v_expr_name)):
            d = c_after_6a[jid]
            assert d["dimension_state"] == "Reference", d
            assert d["solver_participation"] == "MEASUREMENT_ONLY", d
            assert abs(float(d["computed_size"]) - exp_val) <= 1e-6, d
            assert abs(float(d["expression_value"]) - exp_val) <= 1e-6, d
            assert abs(float(d["expression_rhs"].strip()) - exp_val) <= 1e-6, d
            assert d["expression_name"] == exp_name, d
        sk_main_exprs_ref = set(feature_by_id(read("nx_inspect_part", **creds), sk_main_feat_id)["expression_ids"])
        assert h_expr_name not in sk_main_exprs_ref and v_expr_name not in sk_main_exprs_ref, sk_main_exprs_ref

        c6_act_oid, c6_act_res, _, c6_act_checks = edit_ref_conv(
            "c6-dims-to-active",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[drv_h, drv_v],
            target_state="active",
        )
        revision = c6_act_res["revision_id"]
        c_after_6b = cons_map(inspect_sk(sk_main_id))
        for jid, exp_val, exp_name in ((drv_h, 20.0, h_expr_name), (drv_v, 12.0, v_expr_name)):
            d = c_after_6b[jid]
            assert d["dimension_state"] == "Driving", d
            assert d["solver_participation"] == "DRIVES_GEOMETRY", d
            assert abs(float(d["computed_size"]) - exp_val) <= 1e-6, d
            assert abs(float(d["expression_value"]) - exp_val) <= 1e-6, d
            assert d["expression_name"] == exp_name, d
        sk_main_exprs_act = set(feature_by_id(read("nx_inspect_part", **creds), sk_main_feat_id)["expression_ids"])
        assert {h_expr_name, v_expr_name} <= sk_main_exprs_act, sk_main_exprs_act
        summary["cases"].append({
            "case": "6-dimensions-driving-reference-roundtrip",
            "ref_op": c6_ref_oid,
            "active_op": c6_act_oid,
            "checks_ref": c6_ref_checks,
            "checks_active": c6_act_checks,
            "checks_verified_count": len(c6_ref_checks),
            "checks_active_verified_count": len(c6_act_checks),
            "revision_id": revision,
            "status": "PASS",
        })

        # === Check 7: Diverged ComputedSize != Expression.Value promotion (ref_h_dim_diverged: 15 -> 22) ===
        div_dim_id = main_dim("ref_h_dim_diverged")
        div_line_id = main_curve("ref_h_dim_diverged_line")
        div_before = cons_map(inspect_sk(sk_main_id))[div_dim_id]
        div_expr_name = div_before["expression_name"]
        assert div_before["dimension_state"] == "Reference"
        assert abs(float(div_before["expression_value"]) - 15.0) <= 1e-6
        assert abs(float(div_before["computed_size"]) - 22.0) <= 1e-6

        c7_oid, c7_res, _, c7_checks = edit_ref_conv(
            "c7-diverged-ref-dim-to-active",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[div_dim_id],
            target_state="active",
        )
        revision = c7_res["revision_id"]
        objs_before_7 = (c7_res.get("prepare_plan") or {}).get("objects")
        if not isinstance(objs_before_7, list):
            objs_before_7 = c7_res.get("objects")
        objs_after_7 = c7_res.get("objects_after")
        assert isinstance(objs_before_7, list) and len(objs_before_7) == 1, (
            "expected single before-object record in c7 result",
            c7_res,
        )
        assert isinstance(objs_after_7, list) and len(objs_after_7) == 1, (
            "expected single objects_after record in c7 result",
            c7_res,
        )
        assert objs_after_7[0]["expression_name"] == objs_before_7[0]["expression_name"] == div_expr_name
        assert objs_after_7[0]["expression_tag"] == objs_before_7[0]["expression_tag"]
        assert abs(float(objs_after_7[0]["computed_size_after"]) - 22.0) <= 1e-6
        assert abs(float(objs_after_7[0]["expression_value_after"]) - 22.0) <= 1e-6

        sk_main_after_7 = inspect_sk(sk_main_id)
        div_after = cons_map(sk_main_after_7)[div_dim_id]
        assert div_after["dimension_state"] == "Driving", div_after
        assert div_after["solver_participation"] == "DRIVES_GEOMETRY", div_after
        assert abs(float(div_after["computed_size"]) - 22.0) <= 1e-6, div_after
        assert abs(float(div_after["expression_value"]) - 22.0) <= 1e-6, div_after
        assert abs(float(div_after["expression_rhs"].strip()) - 22.0) <= 1e-6, div_after
        assert div_after["expression_name"] == div_expr_name, div_after
        assert abs(line_length(geom_map(sk_main_after_7)[div_line_id]) - 22.0) <= 1e-6
        part_after_7 = read("nx_inspect_part", **creds)
        assert div_expr_name in feature_by_id(part_after_7, sk_main_feat_id)["expression_ids"]
        assert abs(float(expr_by_name(part_after_7, div_expr_name)["value"]) - 22.0) <= 1e-6
        # Independently re-read live expression_tag via read-only prepare to prove tag & name preservation.
        _, c7_tag_res, _, _ = operation(
            "nx_prepare_sketch_reference_conversion",
            "c7-check-preserved-expr-tag",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[div_dim_id],
            target_state="reference",
        )
        c7_live_obj = c7_tag_res["plan"]["objects"][0]
        assert c7_live_obj["expression_name"] == div_expr_name, c7_live_obj
        assert c7_live_obj["expression_tag"] == objs_before_7[0]["expression_tag"], (c7_live_obj, objs_before_7[0])
        assert read("nx_inspect_part", **creds)["revision_id"] == revision
        summary["cases"].append({
            "case": "7-diverged-ref-dim-promotion-15-to-22",
            "operation_id": c7_oid,
            "checks": c7_checks,
            "checks_verified_count": len(c7_checks),
            "expression_name": div_expr_name,
            "expression_rhs_after": div_after["expression_rhs"],
            "expression_value_after": float(div_after["expression_value"]),
            "computed_size_after": float(div_after["computed_size"]),
            "revision_id": revision,
            "status": "PASS",
        })

        # === Check 8: Mixed-state curves + dims + already-target no-ops in BOTH directions on sk_main ===
        mix_to_ref_ids = [
            main_curve("active_line_v"),
            main_curve("ref_line"),
            drv_h,
            main_dim("ref_h_dim"),
            main_curve("active_full_circle"),
            main_curve("ref_partial_arc"),
        ]
        c8_ref_oid, c8_ref_res, _, c8_ref_checks = edit_ref_conv(
            "c8-mixed-to-ref",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=mix_to_ref_ids,
            target_state="reference",
        )
        revision = c8_ref_res["revision_id"]
        pp8a = c8_ref_res["prepare_plan"]
        assert pp8a["changed_count"] == 3 and pp8a["already_target_count"] == 3, pp8a
        assert [o["object_id"] for o in pp8a["objects"]] == mix_to_ref_ids
        assert [o["will_change"] for o in pp8a["objects"]] == [True, False, True, False, True, False]
        c8_ref_after = c8_ref_res.get("objects_after")
        assert isinstance(c8_ref_after, list) and len(c8_ref_after) == len(mix_to_ref_ids), c8_ref_res
        assert [o["object_id"] for o in c8_ref_after] == mix_to_ref_ids
        assert all(o["current_state"] == "reference" for o in c8_ref_after)
        sk_main_8a = inspect_sk(sk_main_id)
        g8a, c8a = geom_map(sk_main_8a), cons_map(sk_main_8a)
        for cid in (main_curve("active_line_v"), main_curve("ref_line"), main_curve("active_full_circle"), main_curve("ref_partial_arc")):
            assert g8a[cid]["reference_status"] == "Reference"
        for did in (drv_h, main_dim("ref_h_dim")):
            assert c8a[did]["dimension_state"] == "Reference"

        mix_to_act_ids = [
            main_curve("active_line_v"),
            main_curve("active_line_h"),
            drv_h,
            drv_v,
            main_curve("active_full_circle"),
        ]
        c8_act_oid, c8_act_res, _, c8_act_checks = edit_ref_conv(
            "c8-mixed-to-active",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=mix_to_act_ids,
            target_state="active",
        )
        revision = c8_act_res["revision_id"]
        pp8b = c8_act_res["prepare_plan"]
        assert pp8b["changed_count"] == 3 and pp8b["already_target_count"] == 2, pp8b
        assert [o["object_id"] for o in pp8b["objects"]] == mix_to_act_ids
        assert [o["will_change"] for o in pp8b["objects"]] == [True, False, True, False, True]
        c8_act_after = c8_act_res.get("objects_after")
        assert isinstance(c8_act_after, list) and len(c8_act_after) == len(mix_to_act_ids), c8_act_res
        assert [o["object_id"] for o in c8_act_after] == mix_to_act_ids
        assert all(o["current_state"] == "active" for o in c8_act_after)
        sk_main_8b = inspect_sk(sk_main_id)
        g8b, c8b = geom_map(sk_main_8b), cons_map(sk_main_8b)
        for cid in (main_curve("active_line_v"), main_curve("active_line_h"), main_curve("active_full_circle")):
            assert g8b[cid]["reference_status"] == "Active"
        for did in (drv_h, drv_v):
            assert c8b[did]["dimension_state"] == "Driving"
        summary["cases"].append({
            "case": "8-mixed-curves-dims-noops-both-directions",
            "to_ref_op": c8_ref_oid,
            "to_active_op": c8_act_oid,
            "checks_to_ref": c8_ref_checks,
            "checks_to_active": c8_act_checks,
            "checks_verified_count": len(c8_ref_checks),
            "checks_active_verified_count": len(c8_act_checks),
            "revision_id": revision,
            "status": "PASS",
        })

        # === Check 9: 3D inclined face sketch (sk_inclined) round-trip + sketch-level auto-dim suppress/restore ===
        inc_line = inc_curve("inclined_active_line")
        inc_ref_line = inc_curve("inclined_ref_line")
        inc_dim_id = inc_dim("inclined_driving_h_dim")
        inc_frame_before = sketch_frame(inspect_sk(sk_inc_id))
        assert abs(float(inc_frame_before["normal_world"][0])) > 0.1 and abs(float(inc_frame_before["normal_world"][2])) > 0.1

        c9_ref_oid, c9_ref_res, _, c9_ref_checks = edit_ref_conv(
            "c9-inclined-to-ref",
            revision_id=revision,
            sketch_id=sk_inc_id,
            object_ids=[inc_line, inc_dim_id],
            target_state="reference",
        )
        revision = c9_ref_res["revision_id"]
        nat9a = c9_ref_res.get("native_operation")
        assert isinstance(nat9a, dict), c9_ref_res
        assert nat9a.get("sketch_continuous_auto_dimensioning_before") is True, nat9a
        assert nat9a.get("continuous_auto_dimensioning_suppressed") is True, nat9a
        assert nat9a.get("sketch_continuous_auto_dimensioning_after") is True, nat9a
        assert nat9a.get("continuous_auto_dimensioning_restored") is True, nat9a
        sk_inc_9a = inspect_sk(sk_inc_id)
        assert_orthonormal_frame(sketch_frame(sk_inc_9a), inc_frame_before)
        assert geom_map(sk_inc_9a)[inc_line]["reference_status"] == "Reference"
        assert geom_map(sk_inc_9a)[inc_ref_line]["reference_status"] == "Reference"
        assert cons_map(sk_inc_9a)[inc_dim_id]["dimension_state"] == "Reference"

        c9_act_oid, c9_act_res, _, c9_act_checks = edit_ref_conv(
            "c9-inclined-to-active",
            revision_id=revision,
            sketch_id=sk_inc_id,
            object_ids=[inc_line, inc_dim_id],
            target_state="active",
        )
        revision = c9_act_res["revision_id"]
        nat9b = c9_act_res.get("native_operation")
        assert isinstance(nat9b, dict), c9_act_res
        assert nat9b.get("sketch_continuous_auto_dimensioning_before") is True, nat9b
        assert nat9b.get("continuous_auto_dimensioning_suppressed") is True, nat9b
        assert nat9b.get("sketch_continuous_auto_dimensioning_after") is True, nat9b
        assert nat9b.get("continuous_auto_dimensioning_restored") is True, nat9b
        sk_inc_9b = inspect_sk(sk_inc_id)
        assert_orthonormal_frame(sketch_frame(sk_inc_9b), inc_frame_before)
        assert geom_map(sk_inc_9b)[inc_line]["reference_status"] == "Active"
        assert geom_map(sk_inc_9b)[inc_ref_line]["reference_status"] == "Reference"
        assert cons_map(sk_inc_9b)[inc_dim_id]["dimension_state"] == "Driving"
        summary["cases"].append({
            "case": "9-inclined-face-sketch-roundtrip",
            "ref_op": c9_ref_oid,
            "active_op": c9_act_oid,
            "checks_ref": c9_ref_checks,
            "checks_active": c9_act_checks,
            "checks_verified_count": len(c9_ref_checks),
            "checks_active_verified_count": len(c9_act_checks),
            "sketch_continuous_auto_dimensioning_before": nat9a["sketch_continuous_auto_dimensioning_before"],
            "continuous_auto_dimensioning_restored": (
                nat9a["continuous_auto_dimensioning_restored"] and nat9b["continuous_auto_dimensioning_restored"]
            ),
            "sketch_continuous_auto_dimensioning_before_active_op": nat9b["sketch_continuous_auto_dimensioning_before"],
            "revision_id": revision,
            "status": "PASS",
        })

        # === Check 10: Negative rejections (sk_negatives + standalone Point + cross-sketch + already-all-target) ===
        negative_cases = [
            ("c10-refd-driving-h-dim", sk_neg_id, [neg_dim("refd_driving_h_dim")], "reference", "UNSUPPORTED_DIMENSION_EXPRESSION"),
            ("c10-ref-v-formula-dim", sk_neg_id, [neg_dim("ref_v_formula_dim")], "active", "UNSUPPORTED_DIMENSION_EXPRESSION"),
            ("c10-create-as-ref-h-dim", sk_neg_id, [neg_dim("create_as_ref_h_dim")], "active", "UNSUPPORTED_DIMENSION"),
            ("c10-shared-h-dim-1", sk_neg_id, [neg_dim("shared_h_dim_1")], "reference", "UNSUPPORTED_DIMENSION_EXPRESSION"),
            ("c10-diameter-dim", sk_neg_id, [neg_dim("diameter_dim")], "reference", "UNSUPPORTED_DIMENSION"),
            ("c10-ellipse", sk_neg_id, [neg_curve("ellipse")], "reference", "UNSUPPORTED_GEOMETRY"),
            ("c10-spline", sk_neg_id, [neg_curve("spline")], "reference", "UNSUPPORTED_GEOMETRY"),
            ("c10-standalone-point", sk_neg_id, [neg_non_curve("standalone_point")], "reference", "OBJECT_NOT_FOUND"),
            ("c10-cross-sketch-object", sk_main_id, [other_curve("other_active_line")], "reference", "OBJECT_NOT_FOUND"),
            ("c10-all-already-ref", sk_main_id, [main_curve("ref_line"), main_dim("ref_h_dim")], "reference", "INVALID_ARGUMENT"),
            ("c10-all-already-active", sk_main_id, [main_curve("active_line_h"), drv_h], "active", "INVALID_ARGUMENT"),
        ]
        neg_summary = []
        for label, sid_arg, obj_ids, target_st, exp_code in negative_cases:
            neg_oid, neg_code, _, _, _ = operation(
                "nx_edit_sketch_reference_conversion",
                label,
                revision_id=revision,
                sketch_id=sid_arg,
                object_ids=obj_ids,
                target_state=target_st,
                failure=exp_code,
            )
            assert read("nx_inspect_part", **creds)["revision_id"] == revision
            neg_summary.append({"case": label, "operation_id": neg_oid, "error_code": neg_code})
        summary["cases"].append({
            "case": "10-negative-rejections",
            "rejected": neg_summary,
            "status": "PASS",
        })

        # === Check 10b: Live Spline ULP immunity in sk_negatives (convert neg_active_line alongside Spline + Ellipse + Point) ===
        sk_neg_before = inspect_sk(sk_neg_id)
        neg_line_id = neg_curve("neg_active_line")
        neg_spline_id = neg_curve("spline")
        neg_ellipse_id = neg_curve("ellipse")
        neg_active_before = {
            g["journal_id"] for g in sk_neg_before["geometry"] if g.get("reference_status") == "Active"
        }
        assert len(sk_neg_before["geometry"]) > len(neg_active_before), (
            "expected standalone non-curve Point in sk_negatives"
        )
        assert {neg_line_id, neg_spline_id, neg_ellipse_id} <= neg_active_before

        c10b_ref_oid, c10b_ref_res, _, c10b_ref_checks = edit_ref_conv(
            "c10b-neg-line-with-spline-to-ref",
            revision_id=revision,
            sketch_id=sk_neg_id,
            object_ids=[neg_line_id],
            target_state="reference",
        )
        revision = c10b_ref_res["revision_id"]
        cands_10b_ref = {c["curve_id"] for c in extract_contour_candidates_after(c10b_ref_res)}
        assert cands_10b_ref == neg_active_before - {neg_line_id}, (cands_10b_ref, neg_active_before)
        g_neg_10b_a = geom_map(inspect_sk(sk_neg_id))
        assert g_neg_10b_a[neg_line_id]["reference_status"] == "Reference"
        assert g_neg_10b_a[neg_spline_id]["reference_status"] == "Active"
        assert g_neg_10b_a[neg_ellipse_id]["reference_status"] == "Active"

        c10b_act_oid, c10b_act_res, _, c10b_act_checks = edit_ref_conv(
            "c10b-neg-line-with-spline-to-active",
            revision_id=revision,
            sketch_id=sk_neg_id,
            object_ids=[neg_line_id],
            target_state="active",
        )
        revision = c10b_act_res["revision_id"]
        cands_10b_act = {c["curve_id"] for c in extract_contour_candidates_after(c10b_act_res)}
        assert cands_10b_act == neg_active_before, (cands_10b_act, neg_active_before)
        g_neg_10b_b = geom_map(inspect_sk(sk_neg_id))
        assert g_neg_10b_b[neg_line_id]["reference_status"] == "Active"
        assert g_neg_10b_b[neg_spline_id]["reference_status"] == "Active"
        assert g_neg_10b_b[neg_ellipse_id]["reference_status"] == "Active"
        summary["cases"].append({
            "case": "10b-negatives-spline-ulp-immunity-roundtrip",
            "ref_op": c10b_ref_oid,
            "active_op": c10b_act_oid,
            "checks_ref": c10b_ref_checks,
            "checks_active": c10b_act_checks,
            "revision_id": revision,
            "status": "PASS",
        })

        # === Check 11: STALE_PLAN & nx_verify_part mismatch ===
        p11a_oid, p11a_res, _, _ = operation(
            "nx_prepare_sketch_reference_conversion",
            "c11-prep-plan-a",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[main_curve("active_line_h")],
            target_state="reference",
        )
        plan_a_id = p11a_res["plan"].get("plan_id") or p11a_res["plan_id"]
        p11b_oid, p11b_res, _, _ = operation(
            "nx_prepare_sketch_reference_conversion",
            "c11-prep-plan-b",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[main_curve("active_line_v")],
            target_state="reference",
        )
        plan_b_id = p11b_res["plan"].get("plan_id") or p11b_res["plan_id"]

        exec_a_oid, exec_a_res, _, _ = operation("nx_execute_plan", "c11-exec-plan-a", plan_id=plan_a_id)
        assert exec_a_res.get("mutation_state") == "APPLIED"
        revision = exec_a_res["revision_id"]
        ver_a_oid, ver_a_res, _, _ = operation(
            "nx_verify_part", "c11-verify-plan-a-initial", execute_operation_id=exec_a_oid
        )
        assert ver_a_res.get("verified") is True
        assert_all_checks_verified(ver_a_res.get("checks"), "c11-verify-plan-a-initial")

        stale_b_oid, stale_b_code, stale_b_res, stale_b_body, _ = operation(
            "nx_execute_plan",
            "c11-exec-plan-b-stale",
            plan_id=plan_b_id,
            failure="STALE_PLAN",
        )
        assert stale_b_body.get("state") == "FAILED", stale_b_body
        assert stale_b_res.get("mutation_state") in {None, "UNCHANGED"}, stale_b_res
        assert read("nx_inspect_part", **creds)["revision_id"] == revision

        # Mutate active_line_h back to active so exec_a_oid's target no longer matches.
        _, restore_a_res, _, _ = edit_ref_conv(
            "c11-mutate-plan-a-target-back",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[main_curve("active_line_h")],
            target_state="active",
        )
        revision = restore_a_res["revision_id"]

        ver_mis_oid, ver_mis_code, ver_mis_res, ver_mis_body, _ = operation(
            "nx_verify_part",
            "c11-verify-mismatch",
            execute_operation_id=exec_a_oid,
            allow_any_failure=True,
        )
        assert ver_mis_body.get("state") == "FAILED", ver_mis_body
        assert not ver_mis_body.get("outcome_unknown"), ver_mis_body
        assert ver_mis_res.get("verified") is False, ver_mis_res
        assert ver_mis_code not in {"OPERATION_OUTCOME_UNKNOWN", "M3_ANALYSIS_STATE_UNKNOWN"}, ver_mis_code
        summary["cases"].append({
            "case": "11-stale-plan-and-verify-mismatch",
            "plan_a_prepare_op": p11a_oid,
            "plan_b_prepare_op": p11b_oid,
            "plan_a_exec_op": exec_a_oid,
            "plan_a_verify_op": ver_a_oid,
            "plan_b_stale_exec_op": stale_b_oid,
            "stale_plan_error": stale_b_code,
            "verify_mismatch_op": ver_mis_oid,
            "verify_mismatch_error": ver_mis_code,
            "revision_id": revision,
            "status": "PASS",
        })

        # === Check 12: Overconstrained atomic rollback (sk_overcon) ===
        sk_overcon_before_12 = inspect_sk(sk_overcon_id)
        assert sk_overcon_before_12["status"] in CLEAN_SOLVER_STATUSES, sk_overcon_before_12["status"]
        assert cons_map(sk_overcon_before_12)[overcon_ref_dim_id]["dimension_state"] == "Reference"

        rb12_oid, rb12_code, rb12_res, rb12_body, _ = operation(
            "nx_edit_sketch_reference_conversion",
            "c12-overcon-rollback",
            revision_id=revision,
            sketch_id=sk_overcon_id,
            object_ids=[overcon_ref_dim_id],
            target_state="active",
            allow_any_failure=True,
        )
        assert rb12_body.get("state") == "FAILED", rb12_body
        assert rb12_res.get("mutation_state") == "ROLLED_BACK", rb12_res
        assert rb12_res.get("verified") is False, rb12_res
        rb12_evidence = extract_rollback_evidence(rb12_res, "c12-overcon-rollback")
        nat12 = rb12_res.get("native_operation")
        assert isinstance(nat12, dict), rb12_res
        assert isinstance(nat12.get("overconstrained_modal_alert_dismissed"), bool), nat12
        assert isinstance(nat12.get("overconstrained_modal_alert_dismissed_count"), int), nat12
        assert nat12.get("early_solver_status_reject") is True, nat12
        assert nat12.get("undo_mark_closed") is True, nat12

        sk_overcon_after_12 = inspect_sk(sk_overcon_id)
        assert cons_map(sk_overcon_after_12)[overcon_ref_dim_id]["dimension_state"] == "Reference"
        assert cons_map(sk_overcon_after_12)[overcon_drv_dim_id]["dimension_state"] == "Driving"
        assert sk_overcon_after_12["status"] in CLEAN_SOLVER_STATUSES, sk_overcon_after_12["status"]
        assert sk_overcon_after_12["status"] == sk_overcon_before_12["status"]
        assert_sketch_untouched(sk_overcon_before_12, sk_overcon_after_12, "c12-overcon-restored")
        revision = read("nx_inspect_part", **creds)["revision_id"]
        summary["cases"].append({
            "case": "12-overconstrained-atomic-rollback",
            "operation_id": rb12_oid,
            "error_code": rb12_code,
            "mutation_state": rb12_res.get("mutation_state"),
            "overconstrained_modal_alert_dismissed": nat12["overconstrained_modal_alert_dismissed"],
            "overconstrained_modal_alert_dismissed_count": nat12["overconstrained_modal_alert_dismissed_count"],
            "early_solver_status_reject": nat12["early_solver_status_reject"],
            "undo_mark_closed": nat12["undo_mark_closed"],
            "rollback_restored_flags": {
                k: rb12_evidence[k] for k in sorted(rb12_evidence) if k.endswith("_restored")
            },
            "revision_id": revision,
            "status": "PASS",
        })

        # === Check 13: Save-copy & reopen persistence + clean-part checks + post-reopen edit ===
        # Set persisted state:
        #   sk_main: ref_line -> active, cproj_pair_1 -> reference (cproj_pair_2 stays active),
        #            driving_v_dim -> reference, ref_h_dim_diverged already active (22 mm),
        #            cproj_driven_line already reference (26 mm).
        #   sk_inclined: inclined_ref_line -> active.
        _, s13a_res, _, _ = edit_ref_conv(
            "c13-persist-ref-line-active",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[main_curve("ref_line")],
            target_state="active",
        )
        revision = s13a_res["revision_id"]
        _, s13b_res, _, _ = edit_ref_conv(
            "c13-persist-cproj1-and-drv-v-ref",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[cproj_pair_1, drv_v],
            target_state="reference",
        )
        revision = s13b_res["revision_id"]
        _, s13c_res, _, _ = edit_ref_conv(
            "c13-persist-inclined-ref-active",
            revision_id=revision,
            sketch_id=sk_inc_id,
            object_ids=[inc_ref_line],
            target_state="active",
        )
        revision = s13c_res["revision_id"]

        part_pre_save = read("nx_inspect_part", **creds)
        cproj_before_save = [f for f in part_pre_save["features"] if f["feature_type"].upper() == "CPROJ"]
        assert len(cproj_before_save) == 2, cproj_before_save
        sk_main_pre_save = inspect_sk(sk_main_id)
        sk_inc_pre_save = inspect_sk(sk_inc_id)
        sk_overcon_pre_save = inspect_sk(sk_overcon_id)

        save_path.parent.mkdir(parents=True, exist_ok=True)
        save_oid, saved, _, _ = operation(
            "nx_save_copy", "c13-save-reopen", target_path=str(save_path), reopen=True
        )
        assert saved["saved"] is True and saved["reopened"] is True, redact_safe(saved)
        old_creds = creds
        creds = {
            "ownership_id": saved["new_ownership_id"],
            "binding_epoch": saved["new_binding_epoch"],
        }
        assert creds["ownership_id"] != old_creds["ownership_id"]
        assert creds["binding_epoch"] != old_creds["binding_epoch"]

        reopened = read("nx_inspect_part", **creds)
        assert reopened["read_effects"]["is_modified_before_read"] is False
        assert reopened["read_effects"]["is_modified_after_read"] is False
        revision = reopened["revision_id"]

        # Verify bodies, CPROJ features, expressions, and persisted states survived reopen.
        assert len(reopened["bodies"]) == len(part_pre_save["bodies"])
        assert _num_close(
            strip_session_tags(reopened["bodies"]),
            strip_session_tags(part_pre_save["bodies"]),
            1e-4,
        ), (
            reopened["bodies"],
            part_pre_save["bodies"],
        )
        cproj_after_save = [f for f in reopened["features"] if f["feature_type"].upper() == "CPROJ"]
        assert len(cproj_after_save) == len(cproj_before_save)
        assert feature_by_id(reopened, cproj_pair_feat_jid)["feature_type"].upper() == "CPROJ"
        assert feature_by_id(reopened, cproj_driven_feat_jid)["feature_type"].upper() == "CPROJ"
        assert abs(float(expr_by_name(reopened, div_expr_name)["value"]) - 22.0) <= 1e-6
        assert abs(float(expr_by_name(reopened, v_expr_name)["value"]) - 12.0) <= 1e-6
        src_expr_name = sk_source_m["constraints"]["src_len_dim"]["expression_name"]
        assert abs(float(expr_by_name(reopened, src_expr_name)["value"]) - 26.0) <= 1e-6

        sk_main_re = inspect_sk(sk_main_id)
        sk_inc_re = inspect_sk(sk_inc_id)
        sk_overcon_re = inspect_sk(sk_overcon_id)
        assert_sketch_untouched(sk_main_pre_save, sk_main_re, "c13-reopen-sk-main")
        assert_sketch_untouched(sk_inc_pre_save, sk_inc_re, "c13-reopen-sk-inclined")
        assert_sketch_untouched(sk_overcon_pre_save, sk_overcon_re, "c13-reopen-sk-overcon")

        g_main_re, c_main_re = geom_map(sk_main_re), cons_map(sk_main_re)
        assert g_main_re[main_curve("ref_line")]["reference_status"] == "Active"
        assert g_main_re[cproj_pair_1]["reference_status"] == "Reference"
        assert g_main_re[cproj_pair_2]["reference_status"] == "Active"
        assert g_main_re[cproj_driven]["reference_status"] == "Reference"
        assert abs(line_length(g_main_re[cproj_driven]) - 26.0) <= 1e-4
        assert c_main_re[drv_v]["dimension_state"] == "Reference"
        assert abs(float(c_main_re[drv_v]["computed_size"]) - 12.0) <= 1e-6
        assert abs(float(c_main_re[drv_v]["expression_value"]) - 12.0) <= 1e-6
        assert c_main_re[div_dim_id]["dimension_state"] == "Driving"
        assert abs(float(c_main_re[div_dim_id]["computed_size"]) - 22.0) <= 1e-6
        assert abs(float(c_main_re[div_dim_id]["expression_value"]) - 22.0) <= 1e-6
        assert abs(float(c_main_re[div_dim_id]["expression_rhs"].strip()) - 22.0) <= 1e-6
        re_main_expr_ids = set(feature_by_id(reopened, sk_main_feat_id)["expression_ids"])
        assert div_expr_name in re_main_expr_ids and v_expr_name not in re_main_expr_ids
        assert geom_map(sk_inc_re)[inc_ref_line]["reference_status"] == "Active"
        assert cons_map(sk_overcon_re)[overcon_ref_dim_id]["dimension_state"] == "Reference"
        assert sk_overcon_re["status"] in CLEAN_SOLVER_STATUSES

        # Clean reopened part: read-only nx_prepare_sketch_reference_conversion must keep IsModified == False.
        clean_prep_oid, clean_prep_res, _, _ = operation(
            "nx_prepare_sketch_reference_conversion",
            "c13-clean-reopen-prepare",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[cproj_pair_1],
            target_state="active",
        )
        assert clean_prep_res["plan"]["dirty_before"] is False
        after_clean_prep = read("nx_inspect_part", **creds)
        assert after_clean_prep["revision_id"] == revision
        assert after_clean_prep["read_effects"]["is_modified_before_read"] is False
        assert after_clean_prep["read_effects"]["is_modified_after_read"] is False

        # Clean reopened part: overconstrained rollback on sk_overcon must restore dirty_state -> IsModified == False.
        clean_rb_oid, clean_rb_code, clean_rb_res, clean_rb_body, _ = operation(
            "nx_edit_sketch_reference_conversion",
            "c13-clean-reopen-overcon-rollback",
            revision_id=revision,
            sketch_id=sk_overcon_id,
            object_ids=[overcon_ref_dim_id],
            target_state="active",
            allow_any_failure=True,
        )
        assert clean_rb_body.get("state") == "FAILED", clean_rb_body
        assert clean_rb_res.get("mutation_state") == "ROLLED_BACK", clean_rb_res
        clean_rb_ev = extract_rollback_evidence(clean_rb_res, "c13-clean-reopen-overcon-rollback")
        assert clean_rb_ev["dirty_state_restored"] is True, clean_rb_ev
        after_clean_rb = read("nx_inspect_part", **creds)
        assert after_clean_rb["read_effects"]["is_modified_before_read"] is False
        assert after_clean_rb["read_effects"]["is_modified_after_read"] is False
        revision = after_clean_rb["revision_id"]
        sk_overcon_clean_rb = inspect_sk(sk_overcon_id)
        assert cons_map(sk_overcon_clean_rb)[overcon_ref_dim_id]["dimension_state"] == "Reference"
        assert sk_overcon_clean_rb["status"] in CLEAN_SOLVER_STATUSES

        # Post-reopen edit: cproj_pair_1 -> active, then save_copy to <stem>-postreopen.prt with reopen=True.
        post_edit_oid, post_edit_res, _, post_edit_checks = edit_ref_conv(
            "c13-postreopen-cproj1-active",
            revision_id=revision,
            sketch_id=sk_main_id,
            object_ids=[cproj_pair_1],
            target_state="active",
        )
        assert extract_select_all_project_feature_curves(post_edit_res) is False
        revision = post_edit_res["revision_id"]
        g_post_edit = geom_map(inspect_sk(sk_main_id))
        assert g_post_edit[cproj_pair_1]["reference_status"] == "Active"
        assert g_post_edit[cproj_pair_2]["reference_status"] == "Active"

        save2_oid, saved2, _, _ = operation(
            "nx_save_copy", "c13-save-postreopen", target_path=str(postreopen_save_path), reopen=True
        )
        assert saved2["saved"] is True and saved2["reopened"] is True, redact_safe(saved2)
        creds = {
            "ownership_id": saved2["new_ownership_id"],
            "binding_epoch": saved2["new_binding_epoch"],
        }
        final_part = read("nx_inspect_part", **creds)
        assert final_part["read_effects"]["is_modified_before_read"] is False
        assert final_part["read_effects"]["is_modified_after_read"] is False
        final_main_g = geom_map(inspect_sk(sk_main_id))
        assert final_main_g[cproj_pair_1]["reference_status"] == "Active"
        assert final_main_g[cproj_pair_2]["reference_status"] == "Active"

        summary["cases"].append({
            "case": "13-save-reopen-clean-checks-and-postreopen-edit",
            "save_reopen_op": save_oid,
            "clean_prepare_op": clean_prep_oid,
            "clean_rollback_op": clean_rb_oid,
            "clean_rollback_error": clean_rb_code,
            "clean_rollback_dirty_restored": clean_rb_ev["dirty_state_restored"],
            "is_modified_after_clean_prepare": after_clean_prep["read_effects"]["is_modified_after_read"],
            "is_modified_after_clean_rollback": after_clean_rb["read_effects"]["is_modified_after_read"],
            "postreopen_edit_op": post_edit_oid,
            "postreopen_edit_checks": post_edit_checks,
            "save_postreopen_op": save2_oid,
            "status": "PASS",
        })
        summary["reopen_verified"] = True
    except Exception as exc:
        summary["error"] = repr(exc)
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
    print("V5_P3_T25_LIVE_PASS")


if __name__ == "__main__":
    main()
