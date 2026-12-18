"""V5 P5 T40 isolated UG11 11.0.0.33 native helical groove acceptance via STDIO."""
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


GROOVE_CHECKS = ("geometry", "constraints", "history", "bodies", "non_target_bodies")
GROOVE_TOLERANCES = [0.001, 0.05, 0.001]


def _assert_groove_parameters(payload: dict, req: dict, label: str) -> None:
    assert payload["kind"] == "create_helical_groove", label
    assert payload["target_body_id"] == req["target_body_id"], label
    for key, value in req.items():
        if key != "target_body_id":
            assert _num_close(payload[key], value, 1e-6), (label, key, payload[key], value)


def _assert_groove_result(payload: dict, checks: dict, req: dict, fid: str, label: str) -> dict:
    statuses = assert_checks_verified(checks, label, required=GROOVE_CHECKS)
    _assert_groove_parameters(payload, req, label)
    assert payload["feature_id"] == fid and payload["body_id"] == req["target_body_id"], label
    assert payload["update_error_count"] == 0, label

    # The native definition describes the subtraction. Its parent sweep is in constraints.
    native = payload["native_definition"]
    assert native == checks["geometry"]["native_definition"], label
    assert native["journal_id"] == checks["history"]["feature_id"] == fid, label
    assert native["target_body_id"] == req["target_body_id"], label
    assert native["feature_type"] == "META" and native["feature_errors"] == [], label
    assert native["boolean_sign"] == "Negative", label
    assert native["retain_target"] is False and native["retain_tool"] is False, label

    constraints = checks["constraints"]
    assert constraints["native_parameters_match"] is True, label
    sweep = constraints["sweep_definition"]
    assert sweep["journal_id"] == checks["history"]["sweep_id"] in native["parent_ids"], label
    assert sweep["feature_type"] == "SKIN" and sweep["section_count"] == 1, label
    assert _num_close(sweep["tolerances"], GROOVE_TOLERANCES, 1e-9), (label, sweep["tolerances"])
    guides = constraints["guide_geometry"]
    assert len(guides) == sweep["guide_count"] == 3, label
    point_count = max(4, math.ceil(req["length_mm"] / req["lead_mm"] * 96) + 1)
    for guide in guides:
        assert guide["point_count"] == point_count and guide["interpolation_points_match_request"] is True, (label, guide)

    effect = checks["bodies"]["body_effect"]
    assert effect["volume_reduced"] is True and effect["body_consistency_fault_count"] == 0, (label, effect)
    return statuses


def _assert_bystander(part_snap: dict, spec: dict, label: str) -> None:
    b = body_by_id(part_snap, spec["body_id"])
    assert b["is_solid"] is True, (label, b.get("journal_id"))
    assert_vol_close(b["volume_mm3"], spec["expected_volume_mm3"], f"{label}-bystander-vol", tol=0.05)
    assert_bbox_close(body_bbox(b), spec["expected_bbox_mm"], f"{label}-bystander-bbox", tol=1e-3)


def groove_request(spec: dict, axis: str, origin: list[float], diameter: float, hand: str, phase: float) -> dict:
    root, ref, outer = diameter - 2.0, diameter, diameter + 2.0
    start, length, lead = 10.0, 12.0, 6.0
    width, angle = 2.0, 30.0
    slope = math.tan(math.radians(angle))
    w_root = (width + (root - ref) * slope) / 2
    w_outer = (width + (outer - ref) * slope) / 2
    i = "XYZ".index(axis)
    box = spec["expected_bbox_mm"]
    axial_start = origin[i] + start
    assert 0 < root < ref < outer and root < diameter < outer
    assert w_root > 0 and 2 * w_outer < lead
    assert box[i] <= axial_start - w_outer and axial_start + length + w_outer <= box[i + 3]
    return {
        "target_body_id": spec["body_id"], "axis": axis, "axis_origin_mm": origin,
        "start_mm": start, "length_mm": length, "handedness": hand, "phase_deg": phase,
        "root_diameter_mm": root, "reference_diameter_mm": ref, "outer_diameter_mm": outer,
        "lead_mm": lead, "space_width_mm": width, "flank_angle_deg": angle,
    }


def _expected_cut_volume_mm3(req: dict, spec: dict) -> float:
    # Cavalieri: integrate axial groove width times radius over the swept angle.
    transverse = ("XYZ".index(req["axis"]) + 1) % 3
    box = spec["expected_bbox_mm"]
    r0 = req["root_diameter_mm"] / 2
    r1 = (box[transverse + 3] - box[transverse]) / 2
    r_ref = req["reference_diameter_mm"] / 2
    tan_a = math.tan(math.radians(req["flank_angle_deg"]))
    c0 = req["space_width_mm"] - 2 * r_ref * tan_a
    c1 = 2 * tan_a
    return 2 * math.pi * (req["length_mm"] / req["lead_mm"]) * (
        0.5 * c0 * (r1**2 - r0**2) + (c1 / 3.0) * (r1**3 - r0**3)
    )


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
        raise RuntimeError("T40 acceptance requires Python assertions enabled")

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
            save_path = Path(args.output_dir) / "T40-HelicalGroove-final.prt"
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
        oid = f"v5p5t40-{label}-{uuid.uuid4().hex[:12]}"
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

    def assert_capabilities_t40(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_adapter_scope"] == "ug11_direct", redact_safe(caps)
        assert caps["model_helical_adapter_available"] is True, redact_safe(caps)
        assert caps["model_helical_write_enabled"] is expected_write, redact_safe(caps)
        op = "operation.prepare_helical_groove"
        native = caps["model_native_geometry_support"]
        assert op in caps["available_operations"] and op in native["prepare_operations"]
        assert native["helical_groove"]["prepare_operation"] == op
        assert native["helical_groove"]["write_enabled"] is expected_write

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

        # === 1. Read-only capabilities & takeover ===
        st_pre = read("nx_bridge_status")
        assert st_pre["pid"] == args.pid and st_pre["session_epoch"] == args.session_epoch
        assert st_pre["ownership_state"] == "HUMAN_OWNED"
        assert st_pre["writes_halted"] is False
        assert st_pre["model_adapter_scope"] == "ug11_direct"
        assert st_pre["model_helical_adapter_available"] is True
        assert st_pre["model_helical_write_enabled"] is False
        summary["model_adapter_scope"] = st_pre["model_adapter_scope"]

        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t40(caps_pre, "HUMAN_OWNED", False)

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
        assert st_post["model_helical_adapter_available"] is True
        assert st_post["model_helical_write_enabled"] is True

        caps_post = read("nx_get_capabilities")
        assert_capabilities_t40(caps_post, "AI_OWNED", True)

        part = read("nx_inspect_part", **creds)
        assert part["read_effects"]["is_modified_before_read"] is False
        assert part["read_effects"]["is_modified_after_read"] is False
        assert len(part["bodies"]) == 4
        specs = fixture["bodies"]
        assert set(specs) == {"cyl_z", "cyl_x", "cyl_y", "bystander_box"}
        assert len({spec["body_id"] for spec in specs.values()}) == 4
        for spec in specs.values():
            assert spec["body_consistency_fault_count"] == 0
            rec = body_by_id(part, spec["body_id"])
            assert rec["is_solid"] is True
            assert_vol_close(rec["volume_mm3"], spec["expected_volume_mm3"], spec["name"], tol=0.05)
            assert_bbox_close(body_bbox(rec), spec["expected_bbox_mm"], spec["name"], tol=1e-3)

        def passed(case: str, **details) -> None:
            summary["cases"].append({"case": case, "status": "PASS", **details})

        def unchanged(label: str) -> None:
            nonlocal part
            current = read("nx_inspect_part", **creds)
            assert current["revision_id"] == part["revision_id"], label
            assert_part_state_restored(part, current, label)
            assert current["read_effects"]["is_modified_before_read"] == part["read_effects"]["is_modified_after_read"], label
            assert current["read_effects"]["is_modified_after_read"] == current["read_effects"]["is_modified_before_read"], label
            part = current

        passed("1-read-only-capabilities", initial_revision=part["revision_id"], body_count=len(part["bodies"]))

        z = groove_request(specs["cyl_z"], "Z", [0.0, 0.0, 0.0], 40.0, "right", 0.0)
        x = groove_request(specs["cyl_x"], "X", [120.0, 20.0, 15.0], 30.0, "left", 45.0)
        y = groove_request(specs["cyl_y"], "Y", [0.0, 100.0, 10.0], 32.0, "right", -60.0)
        tool = "nx_prepare_helical_groove"

        schema_invalid = {
            "root-equals-reference": {"root_diameter_mm": z["reference_diameter_mm"]},
            "reference-equals-outer": {"outer_diameter_mm": z["reference_diameter_mm"]},
            "flank-at-limit": {"flank_angle_deg": 45.0},
            "over-50-turns": {"length_mm": 51 * z["lead_mm"]},
            "tooth-space-overlap": {"space_width_mm": 5.0},
        }
        for tag, overrides in schema_invalid.items():
            rpc_err = client.call_expect_rpc_error(
                tool, dict(creds, operation_id=f"v5p5t40-{tag}-{uuid.uuid4().hex[:10]}",
                           revision_id=part["revision_id"], **{**z, **overrides}),
            )
            assert rpc_err["code"] == -32602, (tag, redact_safe(rpc_err))
        unchanged("schema-rejections")

        bridge_rejections = {}
        for tag, overrides, expected in (
            ("past-end", {"start_mm": 55.0}, "GEOMETRY_OUT_OF_RANGE"),
            ("missing-body", {"target_body_id": "T40_MISSING_BODY"}, "BODY_NOT_FOUND"),
        ):
            _, code, res, _, _ = operation(
                tool, tag, failure=expected, revision_id=part["revision_id"], **{**z, **overrides},
            )
            assert res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(res)
            unchanged(tag)
            bridge_rejections[tag] = code
        passed("2-negative-rejections", schema_rejections=list(schema_invalid), bridge_rejections=bridge_rejections)

        def prepare(label: str, req: dict) -> tuple[str, str]:
            oid, res, _, _ = operation(tool, label, revision_id=part["revision_id"], **req)
            plan = res["plan"]
            _assert_groove_parameters(plan, req, label)
            assert plan["revision_id"] == part["revision_id"], label
            assert plan["native_mode"] == "independent solid three-guide sweep followed by explicit target subtract", label
            assert plan["guide_count"] == 3 and plan["guide_samples_per_turn"] == 96
            assert plan["spline_degree"] == 3 and plan["section_vertex_count"] == 4
            assert plan["tolerances"] == GROOVE_TOLERANCES
            return oid, plan["plan_id"]

        _, preview_plan_id = prepare("preview-z", z)
        unchanged("3-clean-preview")
        passed("3-clean-preview", plan_id=preview_plan_id, revision_id=part["revision_id"])

        groove_features: dict[str, str] = {}

        def run_groove_case(label: str, req: dict) -> str:
            nonlocal part
            before = part
            target = req["target_body_id"]
            prep_oid, plan_id = prepare(f"{label}-prep", req)
            assert plan_id != preview_plan_id
            exec_oid, executed, _, _ = operation("nx_execute_plan", f"{label}-exec", plan_id=plan_id)
            assert executed["mutation_state"] == "APPLIED", redact_safe(executed)
            assert executed["revision_id"] != before["revision_id"]
            fid = executed["feature_id"]
            assert fid not in groove_features
            _assert_groove_result(executed, executed["verification_checks"], req, fid, f"{label}-execute")
            ver_oid, verified, _, _ = operation("nx_verify_part", f"{label}-verify", execute_operation_id=exec_oid)
            assert verified["verified"] is True, redact_safe(verified)
            evidence = ver_evidence(verified)
            checks = _assert_groove_result(evidence, verified["checks"], req, fid, f"{label}-verify")
            assert evidence["native_definition"] == executed["native_definition"], label
            assert evidence["revision_id"] == verified["revision_id"] == executed["revision_id"], label
            effect = verified["checks"]["bodies"]["body_effect"]

            part = read("nx_inspect_part", **creds)
            assert part["revision_id"] == verified["revision_id"]
            assert len(part["bodies"]) == 4 and all(b["is_solid"] for b in part["bodies"])
            before_vol = body_by_id(before, target)["volume_mm3"]
            after_vol = body_by_id(part, target)["volume_mm3"]
            assert after_vol < before_vol - 1e-3, (label, before_vol, after_vol)
            spec = next(s for s in specs.values() if s["body_id"] == target)
            expected_cut_vol = _expected_cut_volume_mm3(req, spec)
            actual_cut_vol = before_vol - after_vol
            assert abs(actual_cut_vol - expected_cut_vol) / expected_cut_vol <= 0.015, (
                label, actual_cut_vol, expected_cut_vol
            )
            for body in before["bodies"]:
                jid = body["journal_id"]
                if jid != target:
                    current = body_by_id(part, jid)
                    assert _num_close(strip_session_tags(body), strip_session_tags(current), 1e-4), (label, jid)
            groove_features[fid] = by_journal(part["features"], fid)["feature_type"]
            passed(label, plan_id=plan_id, prepare_op=prep_oid, execute_op=exec_oid, verify_op=ver_oid,
                   feature_id=fid, feature_type=groove_features[fid], parameters=req, checks=checks,
                   volume_before_mm3=before_vol, volume_after_mm3=after_vol,
                   expected_cut_volume_mm3=expected_cut_vol, actual_cut_volume_mm3=actual_cut_vol,
                   body_consistency_fault_count=effect["body_consistency_fault_count"])
            return plan_id

        executed_z_plan = run_groove_case("4-groove-rh-z", z)
        run_groove_case("5-groove-lh-x-phased", x)
        run_groove_case("6-groove-rh-y-neg-phase", y)

        # === 7. Plan reuse and stale plan ===
        reuse_oid, reuse_code, reuse_res, _, _ = operation(
            "nx_execute_plan", "plan-reuse", plan_id=executed_z_plan, failure="PLAN_ALREADY_USED",
        )
        assert reuse_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(reuse_res)
        unchanged("plan-reuse")

        stale_oid, stale_code, stale_res, _, _ = operation(
            "nx_execute_plan", "plan-stale", plan_id=preview_plan_id, failure="STALE_PLAN",
        )
        assert stale_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(stale_res)
        unchanged("plan-stale")
        passed("7-plan-reuse-and-stale",
               reuse_op=reuse_oid, reuse_code=reuse_code,
               stale_op=stale_oid, stale_code=stale_code)

        # === 8. Save copy + reopen + return ownership ===
        save_path.parent.mkdir(parents=True, exist_ok=True)
        old_creds = dict(creds)
        save_oid, saved, _, _ = operation(
            "nx_save_copy", "save-copy-reopen", target_path=str(save_path), reopen=True,
            on_completed=apply_rotated_creds,
        )
        assert saved["saved"] is True and saved["reopened"] is True, redact_safe(saved)
        assert creds["ownership_id"] != old_creds["ownership_id"]
        assert creds["binding_epoch"] > old_creds["binding_epoch"]
        save_checks = assert_checks_verified(saved["checks"], "save-copy-reopen", SAVE_COPY_CHECKS)
        save_evidence = saved["evidence"]
        comparison = save_evidence["reopen_comparison"]
        assert comparison["groove_definitions"] is True, redact_safe(comparison)
        assert save_evidence["groove_definitions_verified"] is True, redact_safe(comparison)

        reopened = read("nx_inspect_part", **creds)
        assert reopened["read_effects"]["is_modified_before_read"] is False
        assert reopened["read_effects"]["is_modified_after_read"] is False
        assert len(reopened["bodies"]) == 4
        assert all(b["is_solid"] is True for b in reopened["bodies"])
        assert _num_close(strip_session_tags(part["bodies"]), strip_session_tags(reopened["bodies"]), 1e-3)
        # Save/reopen body capture rejects any nonzero UF consistency fault count.
        assert comparison["bodies"] is True and len(groove_features) == 3
        for fid, ftype in groove_features.items():
            assert by_journal(reopened["features"], fid)["feature_type"] == ftype, (fid, ftype)
        _assert_bystander(reopened, specs["bystander_box"], "reopened")
        summary["reopen_verified"] = True

        ret = read("nx_return", **creds)
        creds.clear()
        end = read("nx_bridge_status")
        summary["return_status"] = build_verified_handoff(ret, end, args.pid, args.session_epoch)
        passed("8-save-copy-reopen-and-return",
               save_op=save_oid, save_checks=save_checks,
               groove_definitions_verified=save_evidence["groove_definitions_verified"],
               persisted_groove_features=sorted(groove_features.keys()))
        summary["verdict"] = "V5_P5_T40_LIVE_PASS"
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
    assert not summary["halted"] and summary.get("verdict") == "V5_P5_T40_LIVE_PASS"
    print("V5_P5_T40_LIVE_PASS")


if __name__ == "__main__":
    main()
