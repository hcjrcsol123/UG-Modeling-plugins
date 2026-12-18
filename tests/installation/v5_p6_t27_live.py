"""V5 P6 T27 isolated UG11 11.0.0.33 F21 native sweep acceptance via STDIO."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import time
import traceback
import uuid

from v5_p3_t22_t23_live import _num_close
from v5_p4_t36_live import (
    SAVE_COPY_CHECKS,
    _extract_failure_diagnostics,
    assert_bbox_close,
    assert_checks_verified,
    assert_part_state_restored,
    assert_vol_close,
    body_bbox,
    body_by_id,
    extract_nx_error_code,
    redact_safe,
    resolve_mcp_json,
    safe_err_summary,
    strip_session_tags,
    ver_evidence,
    wait_op,
)
from v5_p4_t37_live import (
    assert_fixture_build,
    build_verified_handoff,
    by_journal,
)
from v5_p5_t38_live import T38McpClient


SWEEP_CHECKS = (
    "sweep_definition",
    "sweep_geometry",
    "model_preservation",
    "body_effect",
    "geometry",
    "bodies",
    "history",
    "support_associations",
)


def _assert_rel_close(actual: float, expected: float, rel_tol: float, label: str) -> None:
    val = float(actual)
    assert math.isfinite(val), (label, actual)
    err = abs(val - expected)
    assert err <= abs(expected) * rel_tol, (label, val, expected, err, rel_tol)


def _assert_bystander_solid(part_snap: dict, spec: dict, label: str) -> None:
    b = body_by_id(part_snap, spec["body_id"])
    assert b["is_solid"] is True, (label, b.get("journal_id"))
    assert_vol_close(b["volume_mm3"], spec["expected_volume_mm3"], f"{label}-bystander-vol", tol=0.05)
    assert_bbox_close(body_bbox(b), spec["expected_bbox_mm"], f"{label}-bystander-bbox", tol=1e-3)
    assert len(b.get("faces") or []) == 6, (label, len(b.get("faces") or []))
    assert len(b.get("edges") or []) == 12, (label, len(b.get("edges") or []))


def _planar_axis_sheet_area_mm2(body_row: dict, label: str) -> float:
    faces = body_row.get("faces") or []
    assert faces, (label, "missing faces")
    total = 0.0
    for idx, face in enumerate(faces):
        bbox = face.get("bbox_mm")
        assert isinstance(bbox, list) and len(bbox) == 6, (label, idx, face)
        dx = float(bbox[3]) - float(bbox[0])
        dy = float(bbox[4]) - float(bbox[1])
        dz = float(bbox[5]) - float(bbox[2])
        dims = sorted([abs(dx), abs(dy), abs(dz)])
        assert dims[0] <= 1e-5 and dims[1] > 1e-3 and dims[2] > 1e-3, (label, idx, dims)
        total += dims[1] * dims[2]
    return total


def _assert_body_consistency_zero(body_row: dict, verified: dict, label: str) -> None:
    if "body_consistency_fault_count" in body_row:
        assert body_row["body_consistency_fault_count"] == 0, (label, body_row["body_consistency_fault_count"])
    checks = verified.get("checks") or {}
    for key in ("body_effect", "bodies"):
        ev = (checks.get(key) or {}).get("evidence") or {}
        if "body_consistency_fault_count" in ev:
            assert ev["body_consistency_fault_count"] == 0, (label, key, ev["body_consistency_fault_count"])
        be = ev.get("body_effect") if isinstance(ev.get("body_effect"), dict) else {}
        if "body_consistency_fault_count" in be:
            assert be["body_consistency_fault_count"] == 0, (label, key, be["body_consistency_fault_count"])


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
        raise RuntimeError("T27 acceptance requires Python assertions enabled")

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
    if not args.bootstrap_only:
        if args.save_part:
            save_path = Path(args.save_part)
        elif args.output_dir:
            save_path = Path(args.output_dir) / "T27-Sweep-final.prt"
        else:
            raise ValueError("--output-dir or --save-part is required unless --bootstrap-only is specified")
        assert not save_path.exists(), f"save-part already exists: {save_path}"

    reg = json.loads(mcp_json_path.read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    client = T38McpClient([reg["command"], *reg["args"]], events_path)
    summary: dict = {
        "pid": args.pid,
        "session_epoch": args.session_epoch,
        "cases": [],
        "error": None,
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

    def assert_safe_bridge(label: str, oid: str) -> dict:
        st = read("nx_bridge_status")
        if st["writes_halted"] or st["active_operations"]:
            summary["halted"] = True
            raise RuntimeError(("Unsafe bridge state", label, oid, safe_err_summary(label, st)))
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
        on_completed=None,
        **fields,
    ):
        oid = f"v5p6t27-{label}-{uuid.uuid4().hex[:12]}"
        summary["in_flight"] = oid
        err, body = client.call(name, dict(creds, operation_id=oid, **fields))
        if body.get("state") in {"QUEUED", "RUNNING"}:
            body = wait_op(client, oid, timeout_s=args.timeout)
        record = body.get("operation") or body
        res = record.get("result") or {}
        if on_completed is not None:
            on_completed(res)
        code = (body.get("error") or record.get("error") or {}).get("code")
        expect_fail = failure is not None
        if (
            body.get("outcome_unknown")
            or body.get("state") in {"UNKNOWN", "UNKNOWN_FROZEN"}
            or body.get("writes_halted")
            or res.get("mutation_state") == "UNKNOWN"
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
                "message": err_obj.get("message") if isinstance(err_obj, dict) else None,
            }
            failure_info.update(_extract_failure_diagnostics(res, record, err_obj))
            summary["failure"] = redact_safe(failure_info)
            raise AssertionError(safe_err_summary(label, body))
        return oid, res, body, record

    def assert_capabilities_t27(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_adapter_scope"] == "ug11_direct", redact_safe(caps)
        assert caps["model_sweep_adapter_available"] is True, redact_safe(caps)
        assert caps["model_sweep_write_enabled"] is expected_write, redact_safe(caps)
        op = "operation.prepare_sweep"
        native = caps["model_native_geometry_support"]
        assert op in caps["available_operations"] and op in native["prepare_operations"], redact_safe(caps)
        sw_cap = native["sweep"]
        assert sw_cap["prepare_operation"] == op, redact_safe(sw_cap)
        assert sw_cap["adapter_available"] is True, redact_safe(sw_cap)
        assert sw_cap["write_enabled"] is expected_write, redact_safe(sw_cap)
        assert "transport" in sw_cap["orientation_modes"], redact_safe(sw_cap)
        assert "linear_twist" in sw_cap["orientation_modes"], redact_safe(sw_cap)
        assert "twist_angle_deg" in sw_cap, redact_safe(sw_cap)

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

        assert save_path is not None
        fixture_path = Path(args.fixture_json) if args.fixture_json else (summary_path.parent / "fixture.json")
        fixture = json.loads(fixture_path.read_text(encoding="utf-8-sig"))
        assert_fixture_build(fixture)
        assert fixture["modified_after_save"] is False

        def passed(case: str, **details) -> None:
            summary["cases"].append({"case": case, "status": "PASS", **details})

        # === 1. Read-only capabilities & takeover ===
        st_pre = read("nx_bridge_status")
        assert st_pre["pid"] == args.pid and st_pre["session_epoch"] == args.session_epoch
        assert st_pre["ownership_state"] == "HUMAN_OWNED"
        assert st_pre["writes_halted"] is False
        assert st_pre["model_adapter_scope"] == "ug11_direct"
        assert st_pre["model_sweep_adapter_available"] is True
        assert st_pre["model_sweep_write_enabled"] is False
        summary["model_adapter_scope"] = st_pre["model_adapter_scope"]

        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t27(caps_pre, "HUMAN_OWNED", False)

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
        assert st_post["model_sweep_adapter_available"] is True
        assert st_post["model_sweep_write_enabled"] is True

        caps_post = read("nx_get_capabilities")
        assert_capabilities_t27(caps_post, "AI_OWNED", True)

        jrn_err, jrn_body = client.call("nx_run_journal", {})
        assert jrn_err is True and jrn_body["error"]["code"] == "UG11_OPERATION_UNSUPPORTED", redact_safe(jrn_body)

        part = read("nx_inspect_part", **creds)
        assert part["read_effects"]["is_modified_before_read"] is False
        assert part["read_effects"]["is_modified_after_read"] is False
        assert len(part["bodies"]) == 1, redact_safe(part["bodies"])

        body_spec = fixture["bodies"]["bystander_box"]
        _assert_bystander_solid(part, body_spec, "1-baseline")

        sk_specs = fixture["sketches"]
        curve_specs = fixture["path_curves"]
        oracles = fixture["oracles"]
        assert len(part["sketches"]) == len(sk_specs), (len(part["sketches"]), len(sk_specs))
        for sk_key, sk_spec in sk_specs.items():
            sk_row = by_journal(part["sketches"], sk_spec["sketch_journal_id"])
            assert len(sk_row["geometry"]) == sk_spec["curve_count"], (sk_key, sk_row)

        sk_straight_detail = read(
            "nx_inspect_sketch",
            sketch_id=sk_specs["sk_rect_straight"]["sketch_journal_id"],
            **creds,
        )
        assert sk_straight_detail["read_effects"]["is_modified_before_read"] is False
        assert sk_straight_detail["read_effects"]["is_modified_after_read"] is False
        assert len(sk_straight_detail["sketch"]["geometry"]) == sk_specs["sk_rect_straight"]["curve_count"]

        def unchanged(label: str, expected_clean: bool = True) -> None:
            nonlocal part
            current = read("nx_inspect_part", **creds)
            assert current["revision_id"] == part["revision_id"], label
            assert_part_state_restored(part, current, label)
            if expected_clean:
                assert current["read_effects"]["is_modified_before_read"] is False, label
                assert current["read_effects"]["is_modified_after_read"] is False, label
            else:
                assert current["read_effects"]["is_modified_after_read"] == current["read_effects"]["is_modified_before_read"], label
            part = current

        passed(
            "1-read-only-capabilities",
            initial_revision=part["revision_id"],
            body_count=len(part["bodies"]),
            sketch_count=len(part["sketches"]),
            blocked_journal_code=jrn_body["error"]["code"],
        )

        # === 2. Negative rejections ===
        tool = "nx_prepare_sweep"
        sk_straight_id = sk_specs["sk_rect_straight"]["sketch_journal_id"]
        sk_multi_id = sk_specs["sk_rect_multi"]["sketch_journal_id"]
        sk_open_id = sk_specs["sk_open_sheet"]["sketch_journal_id"]
        sk_twist_pos_id = sk_specs["sk_twist_pos"]["sketch_journal_id"]
        sk_twist_neg_id = sk_specs["sk_twist_neg"]["sketch_journal_id"]
        sk_neg_open_id = sk_specs["sk_neg_open"]["sketch_journal_id"]

        p_straight_id = curve_specs["p_straight"]["journal_id"]
        p_m1_id = curve_specs["p_m1"]["journal_id"]
        p_m2_id = curve_specs["p_m2"]["journal_id"]
        p_m3_id = curve_specs["p_m3"]["journal_id"]
        p_sheet_id = curve_specs["p_sheet"]["journal_id"]
        p_twist_pos_id = curve_specs["p_twist_pos"]["journal_id"]
        p_twist_neg_id = curve_specs["p_twist_neg"]["journal_id"]
        p_bad_1_id = curve_specs["p_bad_1"]["journal_id"]
        p_bad_2_id = curve_specs["p_bad_2"]["journal_id"]

        schema_invalid = {
            "transport-nonzero-twist": {
                "sketch_id": sk_straight_id,
                "path_curve_ids": [p_straight_id],
                "profile_output": "solid",
                "orientation_mode": "transport",
                "twist_angle_deg": 15.0,
            },
            "twist-gt-90": {
                "sketch_id": sk_straight_id,
                "path_curve_ids": [p_straight_id],
                "profile_output": "solid",
                "orientation_mode": "linear_twist",
                "twist_angle_deg": 91.0,
            },
            "empty-path-curve-ids": {
                "sketch_id": sk_straight_id,
                "path_curve_ids": [],
                "profile_output": "solid",
                "orientation_mode": "transport",
                "twist_angle_deg": 0.0,
            },
            "duplicate-path-curve-ids": {
                "sketch_id": sk_straight_id,
                "path_curve_ids": [p_straight_id, p_straight_id],
                "profile_output": "solid",
                "orientation_mode": "transport",
                "twist_angle_deg": 0.0,
            },
            "invalid-profile-output": {
                "sketch_id": sk_straight_id,
                "path_curve_ids": [p_straight_id],
                "profile_output": "wireframe",
                "orientation_mode": "transport",
                "twist_angle_deg": 0.0,
            },
            "extra-field": {
                "sketch_id": sk_straight_id,
                "path_curve_ids": [p_straight_id],
                "profile_output": "solid",
                "orientation_mode": "transport",
                "twist_angle_deg": 0.0,
                "unexpected_extra": 1,
            },
        }
        for tag, payload in schema_invalid.items():
            rpc_err = client.call_expect_rpc_error(
                tool,
                dict(
                    creds,
                    operation_id=f"v5p6t27-{tag}-{uuid.uuid4().hex[:10]}",
                    revision_id=part["revision_id"],
                    **payload,
                ),
            )
            assert rpc_err["code"] == -32602, (tag, redact_safe(rpc_err))
        unchanged("schema-rejections")

        _, open_solid_code, open_solid_res, _, _ = operation(
            tool,
            "open-chain-solid",
            failure="UNSUPPORTED_PROFILE",
            revision_id=part["revision_id"],
            sketch_id=sk_neg_open_id,
            path_curve_ids=[p_bad_1_id],
            profile_output="solid",
            orientation_mode="transport",
            twist_angle_deg=0.0,
        )
        assert open_solid_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(open_solid_res)
        unchanged("open-chain-solid")

        _, kink_path_code, kink_path_res, _, _ = operation(
            tool,
            "non-tangent-path",
            failure="UNSUPPORTED_SWEEP_PATH",
            revision_id=part["revision_id"],
            sketch_id=sk_neg_open_id,
            path_curve_ids=[p_bad_1_id, p_bad_2_id],
            profile_output="sheet",
            orientation_mode="transport",
            twist_angle_deg=0.0,
        )
        assert kink_path_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(kink_path_res)
        unchanged("non-tangent-path")

        _, stale_rev_code, stale_rev_res, _, _ = operation(
            tool,
            "stale-revision",
            failure="STALE_REVISION",
            revision_id=f"{part['revision_id']}-stale",
            sketch_id=sk_straight_id,
            path_curve_ids=[p_straight_id],
            profile_output="solid",
            orientation_mode="transport",
            twist_angle_deg=0.0,
        )
        assert stale_rev_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(stale_rev_res)
        unchanged("stale-revision")

        passed(
            "2-negative-rejections",
            schema_rejections=list(schema_invalid),
            bridge_rejections={
                "open-chain-solid": open_solid_code,
                "non-tangent-path": kink_path_code,
                "stale-revision": stale_rev_code,
            },
        )

        # === 3. Clean preview (prepare without execute) ===
        def prepare_sweep(label: str, req: dict) -> tuple[str, dict]:
            oid, res, _, _ = operation(tool, label, revision_id=part["revision_id"], **req)
            plan = res["plan"]
            assert plan["kind"] == "create_sweep", redact_safe(plan)
            assert plan["revision_id"] == part["revision_id"], redact_safe(plan)
            assert plan["sketch_id"] == req["sketch_id"], redact_safe(plan)
            assert plan["path_curve_ids"] == req["path_curve_ids"], redact_safe(plan)
            assert plan["profile_output"] == req["profile_output"], redact_safe(plan)
            assert plan["orientation_mode"] == req["orientation_mode"], redact_safe(plan)
            assert abs(float(plan["twist_angle_deg"]) - float(req["twist_angle_deg"])) <= 1e-9, redact_safe(plan)
            return oid, plan

        _, preview_plan = prepare_sweep(
            "preview-straight",
            {
                "sketch_id": sk_straight_id,
                "path_curve_ids": [p_straight_id],
                "profile_output": "solid",
                "orientation_mode": "transport",
                "twist_angle_deg": 0.0,
            },
        )
        preview_plan_id = preview_plan["plan_id"]
        unchanged("3-clean-preview")
        passed("3-clean-preview", plan_id=preview_plan_id, revision_id=part["revision_id"])

        created_sweeps: list[dict] = []

        def execute_and_verify(label: str, req: dict) -> dict:
            nonlocal part
            before = part
            before_body_ids = {b["journal_id"] for b in before["bodies"]}
            prep_oid, plan = prepare_sweep(f"{label}-prep", req)
            plan_id = plan["plan_id"]
            assert plan_id != preview_plan_id

            exec_oid, executed, _, _ = operation("nx_execute_plan", f"{label}-exec", plan_id=plan_id)
            assert executed["mutation_state"] == "APPLIED", redact_safe(executed)
            assert executed["kind"] == "create_sweep", redact_safe(executed)
            assert executed["revision_id"] != before["revision_id"], redact_safe(executed)
            feature_id = executed["feature_id"]
            assert isinstance(feature_id, str) and feature_id, redact_safe(executed)
            native_def = executed["native_definition"]
            geom_ev = executed["geometry"]
            assert native_def["feature_id"] == feature_id, redact_safe(native_def)
            assert native_def["feature_type"] == "SKIN", redact_safe(native_def)
            assert native_def["profile_output"] == req["profile_output"], redact_safe(native_def)
            assert native_def["orientation_mode"] == req["orientation_mode"], redact_safe(native_def)
            assert native_def["path_curve_ids"] == req["path_curve_ids"], redact_safe(native_def)
            assert geom_ev["status"] == "SAMPLED_GEOMETRY_AND_TOPOLOGY_MATCH", redact_safe(geom_ev)
            body_id = native_def["body_id"]
            assert isinstance(body_id, str) and body_id and body_id not in before_body_ids, redact_safe(native_def)

            op_rec = read("nx_get_operation", operation_id=exec_oid)
            assert op_rec["state"] == "SUCCEEDED", redact_safe(op_rec)
            assert op_rec["result"]["feature_id"] == feature_id, redact_safe(op_rec)

            ver_oid, verified, _, _ = operation("nx_verify_part", f"{label}-verify", execute_operation_id=exec_oid)
            assert verified["verified"] is True, redact_safe(verified)
            assert verified["revision_id"] == executed["revision_id"], redact_safe(verified)
            checks = assert_checks_verified(verified["checks"], label, required=SWEEP_CHECKS)
            evidence = ver_evidence(verified)
            assert evidence["kind"] == "create_sweep", redact_safe(evidence)
            assert evidence["feature_id"] == feature_id, redact_safe(evidence)
            assert evidence["native_definition"]["body_id"] == body_id, redact_safe(evidence)
            assert evidence["geometry"]["status"] == "SAMPLED_GEOMETRY_AND_TOPOLOGY_MATCH", redact_safe(evidence)

            part = read("nx_inspect_part", **creds)
            assert part["revision_id"] == verified["revision_id"], label
            assert part["read_effects"]["is_modified_after_read"] == part["read_effects"]["is_modified_before_read"], label
            expected_count = 1 + len(created_sweeps) + 1
            assert len(part["bodies"]) == expected_count, (label, len(part["bodies"]), expected_count)
            body_row = body_by_id(part, body_id)
            _assert_body_consistency_zero(body_row, verified, label)
            created_sweeps.append({
                "label": label,
                "plan_id": plan_id,
                "prepare_op": prep_oid,
                "execute_op": exec_oid,
                "verify_op": ver_oid,
                "feature_id": feature_id,
                "body_id": body_id,
                "profile_output": req["profile_output"],
                "orientation_mode": req["orientation_mode"],
                "twist_angle_deg": req["twist_angle_deg"],
                "checks": checks,
                "executed": executed,
                "verified": verified,
                "body_row": body_row,
            })
            return created_sweeps[-1]

        # === 4. Solid straight transport sweep ===
        s4 = execute_and_verify(
            "4-sweep-solid-straight-transport",
            {
                "sketch_id": sk_straight_id,
                "path_curve_ids": [p_straight_id],
                "profile_output": "solid",
                "orientation_mode": "transport",
                "twist_angle_deg": 0.0,
            },
        )
        b4 = s4["body_row"]
        assert b4["is_solid"] is True, redact_safe(b4)
        exp4_vol = float(oracles["straight_solid"]["expected_volume_mm3"])
        _assert_rel_close(b4["volume_mm3"], exp4_vol, 0.001, "4-straight-vol")
        assert_bbox_close(body_bbox(b4), oracles["straight_solid"]["expected_bbox_mm"], "4-straight-bbox", tol=1e-2)
        nd4 = s4["executed"]["native_definition"]
        g4 = s4["executed"]["geometry"]
        assert nd4["native_orientation_option"] == "Fixed", redact_safe(nd4)
        assert abs(float(nd4["requested_twist_deg"]) - 0.0) <= 1e-9, redact_safe(nd4)
        assert g4["profile_vertex_count"] == 4 and g4["profile_edge_count"] == 4, redact_safe(g4)
        assert g4["path_segment_count"] == 1, redact_safe(g4)
        assert abs(float(g4["total_path_arc_length_mm"]) - 50.0) <= 1e-4, redact_safe(g4)
        passed(
            "4-sweep-solid-straight-transport",
            plan_id=s4["plan_id"],
            prepare_op=s4["prepare_op"],
            execute_op=s4["execute_op"],
            verify_op=s4["verify_op"],
            feature_id=s4["feature_id"],
            body_id=s4["body_id"],
            checks=s4["checks"],
            expected_volume_mm3=exp4_vol,
            actual_volume_mm3=b4["volume_mm3"],
        )

        # === 5. Solid multi-segment tangent-continuous path sweep ===
        s5 = execute_and_verify(
            "5-sweep-solid-multi-segment-path",
            {
                "sketch_id": sk_multi_id,
                "path_curve_ids": [p_m1_id, p_m2_id, p_m3_id],
                "profile_output": "solid",
                "orientation_mode": "transport",
                "twist_angle_deg": 0.0,
            },
        )
        b5 = s5["body_row"]
        assert b5["is_solid"] is True, redact_safe(b5)
        exp5_vol = float(oracles["multi_solid"]["expected_volume_mm3"])
        _assert_rel_close(b5["volume_mm3"], exp5_vol, 0.005, "5-multi-vol")
        nd5 = s5["executed"]["native_definition"]
        g5 = s5["executed"]["geometry"]
        assert nd5["native_orientation_option"] == "Fixed", redact_safe(nd5)
        assert g5["path_segment_count"] == 3, redact_safe(g5)
        exp5_path_len = 60.0 + float(oracles["multi_solid"]["bend_radius_mm"]) * 0.5 * math.pi
        assert abs(float(g5["total_path_arc_length_mm"]) - exp5_path_len) <= 1e-3, redact_safe(g5)
        passed(
            "5-sweep-solid-multi-segment-path",
            plan_id=s5["plan_id"],
            prepare_op=s5["prepare_op"],
            execute_op=s5["execute_op"],
            verify_op=s5["verify_op"],
            feature_id=s5["feature_id"],
            body_id=s5["body_id"],
            checks=s5["checks"],
            expected_volume_mm3=exp5_vol,
            actual_volume_mm3=b5["volume_mm3"],
            total_path_arc_length_mm=g5["total_path_arc_length_mm"],
        )

        # === 6. Open-profile sheet sweep ===
        s6 = execute_and_verify(
            "6-sweep-sheet-open-profile",
            {
                "sketch_id": sk_open_id,
                "path_curve_ids": [p_sheet_id],
                "profile_output": "sheet",
                "orientation_mode": "transport",
                "twist_angle_deg": 0.0,
            },
        )
        b6 = s6["body_row"]
        assert b6["is_solid"] is False and b6.get("volume_mm3") is None, redact_safe(b6)
        assert len(b6.get("faces") or []) == 2 and len(b6.get("edges") or []) == 7, redact_safe(b6)
        exp6_area = float(oracles["open_sheet"]["expected_area_mm2"])
        actual6_area = _planar_axis_sheet_area_mm2(b6, "6-sheet-area")
        _assert_rel_close(actual6_area, exp6_area, 0.005, "6-sheet-planar-area")
        for container in (s6["executed"], ver_evidence(s6["verified"]), b6):
            if "surface_area_mm2" in container and container["surface_area_mm2"] is not None:
                _assert_rel_close(container["surface_area_mm2"], exp6_area, 0.005, "6-sheet-reported-area")
        g6 = s6["executed"]["geometry"]
        assert g6["profile_vertex_count"] == 3 and g6["profile_edge_count"] == 2, redact_safe(g6)
        assert abs(float(g6["total_path_arc_length_mm"]) - 40.0) <= 1e-4, redact_safe(g6)
        passed(
            "6-sweep-sheet-open-profile",
            plan_id=s6["plan_id"],
            prepare_op=s6["prepare_op"],
            execute_op=s6["execute_op"],
            verify_op=s6["verify_op"],
            feature_id=s6["feature_id"],
            body_id=s6["body_id"],
            checks=s6["checks"],
            expected_area_mm2=exp6_area,
            actual_area_mm2=actual6_area,
        )

        # === 7. Solid linear twist (+45 deg and -60 deg) ===
        def check_twist_case(rec: dict, expected_twist_deg: float, expected_vol_mm3: float, tag: str) -> dict:
            b = rec["body_row"]
            assert b["is_solid"] is True, (tag, redact_safe(b))
            _assert_rel_close(b["volume_mm3"], expected_vol_mm3, 0.01, f"{tag}-vol")
            nd = rec["executed"]["native_definition"]
            assert nd["orientation_mode"] == "linear_twist", redact_safe(nd)
            assert nd["native_orientation_option"] == "ByAngularLaw", redact_safe(nd)
            assert nd["native_law_type"] == "Linear", redact_safe(nd)
            assert abs(float(nd["law_start_value"]) - 0.0) <= 1e-9, redact_safe(nd)
            assert abs(float(nd["law_end_value"]) - (-expected_twist_deg)) <= 1e-9, redact_safe(nd)
            assert abs(float(nd["native_end_deg"]) - (-expected_twist_deg)) <= 1e-9, redact_safe(nd)
            assert abs(float(nd["requested_twist_deg"]) - expected_twist_deg) <= 1e-9, redact_safe(nd)
            return {
                "plan_id": rec["plan_id"],
                "feature_id": rec["feature_id"],
                "body_id": rec["body_id"],
                "requested_twist_deg": nd["requested_twist_deg"],
                "native_end_deg": nd["native_end_deg"],
                "expected_volume_mm3": expected_vol_mm3,
                "actual_volume_mm3": b["volume_mm3"],
                "checks": rec["checks"],
            }

        s7_pos = execute_and_verify(
            "7a-sweep-twist-pos",
            {
                "sketch_id": sk_twist_pos_id,
                "path_curve_ids": [p_twist_pos_id],
                "profile_output": "solid",
                "orientation_mode": "linear_twist",
                "twist_angle_deg": 45.0,
            },
        )
        m7_pos = check_twist_case(
            s7_pos, 45.0, float(oracles["twist_pos"]["expected_volume_mm3"]), "7a-twist-pos",
        )

        s7_neg = execute_and_verify(
            "7b-sweep-twist-neg",
            {
                "sketch_id": sk_twist_neg_id,
                "path_curve_ids": [p_twist_neg_id],
                "profile_output": "solid",
                "orientation_mode": "linear_twist",
                "twist_angle_deg": -60.0,
            },
        )
        m7_neg = check_twist_case(
            s7_neg, -60.0, float(oracles["twist_neg"]["expected_volume_mm3"]), "7b-twist-neg",
        )

        _assert_bystander_solid(part, body_spec, "7-after-twists")
        passed(
            "7-sweep-solid-linear-twist-pos-and-neg",
            positive_twist=m7_pos,
            negative_twist=m7_neg,
            bystander_solid_intact=True,
        )

        # === 8. Plan reuse, stale plan, and swept write-scope gate ===
        reuse_oid, reuse_code, reuse_res, _, _ = operation(
            "nx_execute_plan", "plan-reuse", plan_id=s7_neg["plan_id"], failure="PLAN_ALREADY_USED",
        )
        assert reuse_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(reuse_res)
        unchanged("plan-reuse", expected_clean=False)

        stale_oid, stale_code, stale_res, _, _ = operation(
            "nx_execute_plan", "plan-stale", plan_id=preview_plan_id, failure="STALE_PLAN",
        )
        assert stale_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(stale_res)
        unchanged("plan-stale", expected_clean=False)

        sc_gate_oid, sc_gate_code, sc_gate_res, _, _ = operation(
            "nx_prepare_spatial_curve",
            "legacy-write-spatial-curve-gate",
            failure="UNSUPPORTED_SWEEP_PRESERVATION",
            revision_id=part["revision_id"],
            curve_type="line",
            start_mm=[350.0, 0.0, 0.0],
            end_mm=[370.0, 0.0, 0.0],
        )
        assert sc_gate_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(sc_gate_res)
        unchanged("legacy-write-spatial-curve-gate", expected_clean=False)

        ext_gate_oid, ext_gate_code, ext_gate_res, _, _ = operation(
            "nx_prepare_extrude",
            "legacy-write-extrude-gate",
            failure="UNSUPPORTED_SWEEP_PRESERVATION",
            revision_id=part["revision_id"],
            sketch_id=sk_straight_id,
            mode="create",
            profile_output="solid",
            direction="positive",
            extent="finite",
            depth_mm=10.0,
        )
        assert ext_gate_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(ext_gate_res)
        unchanged("legacy-write-extrude-gate", expected_clean=False)

        passed(
            "8-plan-reuse-stale-and-write-scope-gate",
            reuse_op=reuse_oid,
            reuse_code=reuse_code,
            stale_op=stale_oid,
            stale_code=stale_code,
            spatial_curve_gate_op=sc_gate_oid,
            spatial_curve_gate_code=sc_gate_code,
            extrude_gate_op=ext_gate_oid,
            extrude_gate_code=ext_gate_code,
        )

        # === 9. Save copy + reopen + return ownership ===
        save_path.parent.mkdir(parents=True, exist_ok=True)
        assert len(created_sweeps) == 5, len(created_sweeps)
        assert len(part["bodies"]) == 6, len(part["bodies"])
        old_creds = dict(creds)

        save_oid, saved, _, _ = operation(
            "nx_save_copy",
            "save-copy-reopen",
            target_path=str(save_path),
            reopen=True,
            on_completed=apply_rotated_creds,
        )
        assert saved["saved"] is True and saved["reopened"] is True, redact_safe(saved)
        assert creds["ownership_id"] != old_creds["ownership_id"]
        assert creds["binding_epoch"] > old_creds["binding_epoch"]
        save_checks = assert_checks_verified(saved["checks"], "save-copy-reopen", SAVE_COPY_CHECKS)
        comparison = saved["evidence"]["reopen_comparison"]
        assert comparison["swept_definitions"] is True, redact_safe(comparison)
        assert comparison["bodies"] is True and comparison["sketch_geometry"] is True, redact_safe(comparison)
        assert comparison["dirty_state_stable"] is True, redact_safe(comparison)
        assert all(v is True for v in comparison.values() if isinstance(v, bool)), redact_safe(comparison)

        reopened = read("nx_inspect_part", **creds)
        assert reopened["read_effects"]["is_modified_before_read"] is False
        assert reopened["read_effects"]["is_modified_after_read"] is False
        assert len(reopened["bodies"]) == 6, (len(reopened["bodies"]), redact_safe(reopened["bodies"]))
        _assert_bystander_solid(reopened, body_spec, "9-reopened")

        reopened_solids = [b for b in reopened["bodies"] if b["is_solid"] is True]
        reopened_sheets = [b for b in reopened["bodies"] if b["is_solid"] is False]
        assert len(reopened_solids) == 5 and len(reopened_sheets) == 1, (len(reopened_solids), len(reopened_sheets))

        reopened_sweep_checks = [
            (s4["body_id"], True, float(oracles["straight_solid"]["expected_volume_mm3"]), 0.001),
            (s5["body_id"], True, float(oracles["multi_solid"]["expected_volume_mm3"]), 0.005),
            (s6["body_id"], False, float(oracles["open_sheet"]["expected_area_mm2"]), 0.005),
            (s7_pos["body_id"], True, float(oracles["twist_pos"]["expected_volume_mm3"]), 0.01),
            (s7_neg["body_id"], True, float(oracles["twist_neg"]["expected_volume_mm3"]), 0.01),
        ]
        for bid, is_solid, oracle_val, rel_tol in reopened_sweep_checks:
            rb = body_by_id(reopened, bid)
            assert rb["is_solid"] is is_solid, (bid, rb["is_solid"])
            if is_solid:
                _assert_rel_close(rb["volume_mm3"], oracle_val, rel_tol, f"9-reopened-{bid}-vol")
            else:
                assert rb.get("volume_mm3") is None, redact_safe(rb)
                assert len(rb.get("faces") or []) == 2 and len(rb.get("edges") or []) == 7, redact_safe(rb)
                _assert_rel_close(_planar_axis_sheet_area_mm2(rb, f"9-reopened-{bid}-area"), oracle_val, rel_tol, f"9-reopened-{bid}-area")

        assert _num_close(strip_session_tags(part["bodies"]), strip_session_tags(reopened["bodies"]), 1e-3)
        assert _num_close(strip_session_tags(part["sketches"]), strip_session_tags(reopened["sketches"]), 1e-6)
        summary["reopen_verified"] = True

        ret = read("nx_return", **creds)
        creds.clear()
        end = read("nx_bridge_status")
        summary["return_status"] = build_verified_handoff(ret, end, args.pid, args.session_epoch)
        passed(
            "9-save-copy-reopen-and-return",
            save_op=save_oid,
            save_checks=save_checks,
            persisted_sweep_count=len(reopened_sweep_checks),
            reopen_sweeps_matched=True,
            swept_definitions_verified=comparison["swept_definitions"],
        )
        summary["verdict"] = "V5_P6_T27_LIVE_PASS"
    except Exception as exc:
        test_failed = True
        safe_msg = redact_safe(traceback.format_exc())
        summary["error"] = redact_safe(repr(exc))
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
                        summary["return_status"] = build_verified_handoff(ret, end, args.pid, args.session_epoch)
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
    assert not summary["halted"] and summary.get("verdict") == "V5_P6_T27_LIVE_PASS"
    print("V5_P6_T27_LIVE_PASS")


if __name__ == "__main__":
    main()
