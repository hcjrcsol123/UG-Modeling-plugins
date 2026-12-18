"""V5 P5 T39 isolated UG11 11.0.0.33 native external thread acceptance via STDIO."""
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


THREAD_CHECKS = ("geometry", "constraints", "history", "bodies", "non_target_bodies")


def _assert_bystander(part_snap: dict, spec: dict, label: str) -> None:
    b = body_by_id(part_snap, spec["body_journal_id"])
    assert b["is_solid"] is True, (label, b.get("journal_id"))
    assert_vol_close(b["volume_mm3"], spec["expected_volume_mm3"], f"{label}-bystander-vol", tol=0.05)
    assert_bbox_close(body_bbox(b), spec["expected_bbox_mm"], f"{label}-bystander-bbox", tol=1e-3)


def _assert_thread_payload(
    payload: dict,
    body_effect: dict,
    target_body_id: str,
    req: dict,
    label: str,
) -> None:
    assert payload.get("kind") == "create_thread", (label, redact_safe(payload))
    assert payload.get("target_body_id") == target_body_id, (label, redact_safe(payload))
    assert payload.get("body_id") == target_body_id, (label, redact_safe(payload))

    assert abs(float(payload["major_diameter_mm"]) - req["major_diameter_mm"]) <= 1e-6, label
    assert abs(float(payload["minor_diameter_mm"]) - req["minor_diameter_mm"]) <= 1e-6, label
    assert abs(float(payload["pitch_mm"]) - req["pitch_mm"]) <= 1e-6, label
    assert abs(float(payload["length_mm"]) - req["length_mm"]) <= 1e-6, label
    assert payload.get("handedness") == req["handedness"], (label, payload.get("handedness"))
    assert payload.get("direction") == req["direction"], (label, payload.get("direction"))

    native_def = payload.get("native_definition")
    assert isinstance(native_def, dict), (label, redact_safe(payload))
    thread_def = native_def.get("thread") if isinstance(native_def.get("thread"), dict) else native_def
    angle_val = (
        thread_def["angle"].get("value")
        if isinstance(thread_def.get("angle"), dict)
        else thread_def.get("angle_deg")
    )
    assert abs(float(angle_val) - 60.0) <= 1e-6, (label, redact_safe(thread_def))

    assert isinstance(body_effect, dict), (label, redact_safe(body_effect))
    assert body_effect.get("volume_reduced") is True, (label, redact_safe(body_effect))
    assert body_effect.get("body_consistency_fault_count") == 0, (label, redact_safe(body_effect))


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
        raise RuntimeError("T39 acceptance requires Python assertions enabled")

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
            save_path = Path(args.output_dir) / "T39-Thread-final.prt"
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
        failure: str | tuple[str, ...] | None = None,
        on_completed=None,
        **fields,
    ):
        oid = f"v5p5t39-{label}-{uuid.uuid4().hex[:12]}"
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
            if failure != "*":
                allowed = (failure,) if isinstance(failure, str) else tuple(failure)
                assert code in allowed, (allowed, safe_err_summary(label, body))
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

    def assert_capabilities_t39(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_adapter_scope"] == "ug11_direct", redact_safe(caps)
        assert caps["model_helical_adapter_available"] is True, redact_safe(caps)
        assert caps["model_helical_write_enabled"] is expected_write, redact_safe(caps)
        assert "operation.prepare_thread" in caps["available_operations"], redact_safe(caps["available_operations"])
        assert "operation.prepare_helical_groove" not in caps["available_operations"], redact_safe(caps["available_operations"])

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
        assert_capabilities_t39(caps_pre, "HUMAN_OWNED", False)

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
        assert_capabilities_t39(caps_post, "AI_OWNED", True)

        groove_err, groove_body = client.call("nx_prepare_helical_groove", {})
        assert groove_err and (groove_body.get("error") or {}).get("code") == "UG11_OPERATION_UNSUPPORTED", redact_safe(groove_body)

        part = read("nx_inspect_part", **creds)
        assert part["read_effects"]["is_modified_before_read"] is False
        assert part["read_effects"]["is_modified_after_read"] is False
        assert len(part["bodies"]) == 4
        for spec in fixture["bodies"].values():
            rec = body_by_id(part, spec["body_journal_id"])
            assert rec["is_solid"] is True
            assert_vol_close(rec["volume_mm3"], spec["expected_volume_mm3"], spec["name"], tol=0.05)
            assert_bbox_close(body_bbox(rec), spec["expected_bbox_mm"], spec["name"], tol=1e-3)

        def passed(case: str, **details) -> None:
            summary["cases"].append({"case": case, "status": "PASS", **details})

        def body_id(key: str) -> str:
            return fixture["bodies"][key]["body_journal_id"]

        def unchanged(label: str) -> None:
            nonlocal part
            current = read("nx_inspect_part", **creds)
            assert current["revision_id"] == part["revision_id"], label
            assert_part_state_restored(part, current, label)
            assert current["read_effects"]["is_modified_before_read"] == part["read_effects"]["is_modified_after_read"], label
            assert current["read_effects"]["is_modified_after_read"] == current["read_effects"]["is_modified_before_read"], label
            part = current

        bystander_spec = fixture["bodies"]["bystander_box"]
        thread_features: dict[str, str] = {}

        passed("1-read-only-capabilities", initial_revision=part["revision_id"], body_count=len(part["bodies"]))

        # === 2. Negative rejections ===
        cyl_plain_z_id = body_id("cyl_plain_z")
        cyl_chamfer_z_id = body_id("cyl_chamfer_z")
        cyl_plain_x_id = body_id("cyl_plain_x")

        base_z_thread = {
            "target_body_id": cyl_plain_z_id,
            "axis": "Z",
            "axis_origin_mm": [0.0, 0.0, 0.0],
            "start_mm": 100.0,
            "length_mm": 30.0,
            "direction": "negative",
            "handedness": "right",
            "major_diameter_mm": 40.0,
            "minor_diameter_mm": 37.546262,
            "pitch_mm": 2.0,
        }

        schema_invalid = [
            ("minor-ge-major", {**base_z_thread, "minor_diameter_mm": 40.0}),
            ("turns-gt-500", {**base_z_thread, "length_mm": 1002.0, "pitch_mm": 2.0}),
            ("bad-axis", {**base_z_thread, "axis": "W"}),
            ("bad-direction", {**base_z_thread, "direction": "up"}),
            ("bad-handedness", {**base_z_thread, "handedness": "clockwise"}),
        ]
        for tag, payload in schema_invalid:
            rpc_err = client.call_expect_rpc_error(
                "nx_prepare_thread",
                dict(creds, operation_id=f"v5p5t39-{tag}-{uuid.uuid4().hex[:10]}",
                     revision_id=part["revision_id"], **payload),
            )
            assert rpc_err.get("code") == -32602, (tag, redact_safe(rpc_err))
        unchanged("schema-rejections")

        def reject_prepare(label: str, expected_code: str, **thread_args) -> str:
            oid, code, res, _, _ = operation(
                "nx_prepare_thread", label, failure=expected_code,
                revision_id=part["revision_id"], **thread_args,
            )
            assert res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(res)
            unchanged(label)
            return f"{oid}:{code}"

        bridge_rejections = [
            reject_prepare("wrong-diameter", "AMBIGUOUS_THREAD_FACES",
                           **{**base_z_thread, "major_diameter_mm": 30.0, "minor_diameter_mm": 27.5}),
            reject_prepare("out-of-body", "GEOMETRY_OUT_OF_RANGE",
                           **{**base_z_thread, "length_mm": 120.0}),
            reject_prepare("far-end-past-cylinder", "THREAD_COVERAGE_MISMATCH",
                           target_body_id=cyl_chamfer_z_id, axis="Z", axis_origin_mm=[80.0, 0.0, 0.0],
                           start_mm=0.0, length_mm=80.0, direction="positive", handedness="right",
                           major_diameter_mm=40.0, minor_diameter_mm=37.546262, pitch_mm=2.0),
        ]

        # Overlapping 60-degree tooth depth (> pitch): rejected cleanly at prepare or rolled back on execute.
        prep_oid_ov = f"v5p5t39-overlap-prep-{uuid.uuid4().hex[:10]}"
        ov_err, ov_body = client.call(
            "nx_prepare_thread",
            dict(creds, operation_id=prep_oid_ov, revision_id=part["revision_id"],
                 **{**base_z_thread, "minor_diameter_mm": 34.0, "pitch_mm": 2.0}),
        )
        if ov_body.get("state") in {"QUEUED", "RUNNING"}:
            ov_body = wait_op(client, prep_oid_ov, timeout_s=args.timeout)
        ov_rec = ov_body.get("operation") or ov_body
        ov_res = ov_rec.get("result") or {}
        assert not ov_body.get("outcome_unknown") and not ov_body.get("writes_halted"), redact_safe(ov_body)
        if ov_err or ov_body.get("state") == "FAILED":
            overlap_reject = f"prepare:{(ov_body.get('error') or ov_rec.get('error') or {}).get('code')}"
        else:
            ov_plan_id = (ov_res.get("plan") or ov_res)["plan_id"]
            _, ex_code, ex_res, _, _ = operation(
                "nx_execute_plan", "overlap-depth-exec", failure="*", plan_id=ov_plan_id,
            )
            assert ex_res.get("mutation_state") in (None, "UNCHANGED", "ROLLED_BACK"), redact_safe(ex_res)
            overlap_reject = f"execute:{ex_code}"
        unchanged("overlap-60deg-depth")

        passed("2-negative-rejections", bridge_rejections=bridge_rejections, overlap_rejection=overlap_reject)

        # === 3. Clean read-only preview ===
        _, preview_res, _, _ = operation(
            "nx_prepare_thread", "preview-plain-z",
            revision_id=part["revision_id"], **base_z_thread,
        )
        preview_plan = preview_res.get("plan") or preview_res
        preview_plan_id = preview_plan["plan_id"]
        assert preview_plan.get("kind") == "create_thread"
        assert preview_plan.get("cylindrical_face_id"), redact_safe(preview_plan)
        assert preview_plan.get("start_face_id"), redact_safe(preview_plan)
        cov = preview_plan.get("axial_coverage") or {}
        assert cov.get("cylinder_covers_full_interval") is True, redact_safe(cov)
        assert cov.get("conical_start_lead_id") is None, redact_safe(cov)
        unchanged("3-clean-preview")
        passed("3-clean-preview", plan_id=preview_plan_id, revision_id=part["revision_id"])

        def run_thread_case(label: str, req: dict, expect_chamfer_lead: bool) -> dict:
            nonlocal part
            before_vol = body_by_id(part, req["target_body_id"])["volume_mm3"]
            prep_oid, prep_res, _, _ = operation(
                "nx_prepare_thread", f"{label}-prep",
                revision_id=part["revision_id"], **req,
            )
            plan = prep_res.get("plan") or prep_res
            plan_id = plan["plan_id"]
            cov_map = plan.get("axial_coverage") or {}
            if expect_chamfer_lead:
                assert cov_map.get("cylinder_covers_full_interval") is False, redact_safe(cov_map)
                assert cov_map.get("conical_start_lead_id"), redact_safe(cov_map)
            else:
                assert cov_map.get("cylinder_covers_full_interval") is True, redact_safe(cov_map)
                assert cov_map.get("conical_start_lead_id") is None, redact_safe(cov_map)

            exec_oid, exec_res, _, _ = operation("nx_execute_plan", f"{label}-exec", plan_id=plan_id)
            assert exec_res.get("mutation_state") == "APPLIED", redact_safe(exec_res)
            new_rev = exec_res["revision_id"]
            assert new_rev != part["revision_id"], (label, part["revision_id"], new_rev)

            ver_oid, ver_res, _, _ = operation("nx_verify_part", f"{label}-verify", execute_operation_id=exec_oid)
            assert ver_res.get("verified") is True, redact_safe(ver_res)
            checks = assert_checks_verified(ver_res.get("checks"), f"{label}-verify", required=THREAD_CHECKS)
            assert checks["non_target_bodies"] == "VERIFIED", redact_safe(checks)

            body_effect = ver_res["checks"]["bodies"]["body_effect"]
            _assert_thread_payload(exec_res, body_effect, req["target_body_id"], req, f"{label}-exec")
            _assert_thread_payload(ver_evidence(ver_res), body_effect, req["target_body_id"], req, f"{label}-verify")

            fid = exec_res["feature_id"]
            assert fid == ver_evidence(ver_res)["feature_id"], (label, fid)
            part = read("nx_inspect_part", **creds)
            assert part["revision_id"] == (ver_res.get("revision_id") or new_rev), label
            after_vol = body_by_id(part, req["target_body_id"])["volume_mm3"]
            assert after_vol < before_vol - 1e-3, (label, before_vol, after_vol)
            _assert_bystander(part, bystander_spec, label)
            feat_rec = by_journal(part["features"], fid)
            thread_features[fid] = feat_rec["feature_type"]

            return {
                "plan_id": plan_id,
                "prepare_op": prep_oid,
                "execute_op": exec_oid,
                "verify_op": ver_oid,
                "feature_id": fid,
                "feature_type": feat_rec["feature_type"],
                "volume_before_mm3": before_vol,
                "volume_after_mm3": after_vol,
                "axial_coverage": cov_map,
            }

        # === 4. Right-hand negative-Z external thread on CYL_PLAIN_Z ===
        c4 = run_thread_case("thread-rh-neg-z", base_z_thread, expect_chamfer_lead=False)
        passed("4-thread-rh-neg-z", **c4)

        # === 5. Left-hand positive-X external thread on CYL_PLAIN_X ===
        c5_req = {
            "target_body_id": cyl_plain_x_id,
            "axis": "X",
            "axis_origin_mm": [0.0, 80.0, 0.0],
            "start_mm": 0.0,
            "length_mm": 20.0,
            "direction": "positive",
            "handedness": "left",
            "major_diameter_mm": 24.0,
            "minor_diameter_mm": 21.546262,
            "pitch_mm": 2.0,
        }
        c5 = run_thread_case("thread-lh-pos-x", c5_req, expect_chamfer_lead=False)
        passed("5-thread-lh-pos-x", **c5)

        # === 6. Right-hand negative-Z external thread with conical chamfer lead on CYL_CHAMFER_Z ===
        c6_req = {
            "target_body_id": cyl_chamfer_z_id,
            "axis": "Z",
            "axis_origin_mm": [80.0, 0.0, 0.0],
            "start_mm": 80.0,
            "length_mm": 24.0,
            "direction": "negative",
            "handedness": "right",
            "major_diameter_mm": 40.0,
            "minor_diameter_mm": 37.546262,
            "pitch_mm": 2.0,
        }
        c6 = run_thread_case("thread-chamfer-lead-z", c6_req, expect_chamfer_lead=True)
        passed("6-thread-chamfer-lead-z", **c6)

        # === 7. Plan reuse and stale plan ===
        reuse_oid, reuse_code, reuse_res, _, _ = operation(
            "nx_execute_plan", "plan-reuse", plan_id=c6["plan_id"], failure="PLAN_ALREADY_USED",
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
        comparison = saved["evidence"]["reopen_comparison"]
        assert comparison.get("thread_definitions") is True, redact_safe(comparison)

        reopened = read("nx_inspect_part", **creds)
        assert reopened["read_effects"]["is_modified_before_read"] is False
        assert reopened["read_effects"]["is_modified_after_read"] is False
        assert len(reopened["bodies"]) == 4
        assert all(b["is_solid"] is True for b in reopened["bodies"])
        assert _num_close(strip_session_tags(part["bodies"]), strip_session_tags(reopened["bodies"]), 1e-3)
        for fid, ftype in thread_features.items():
            assert by_journal(reopened["features"], fid)["feature_type"] == ftype, (fid, ftype)
        _assert_bystander(reopened, bystander_spec, "reopened")
        summary["reopen_verified"] = True

        ret = read("nx_return", **creds)
        creds.clear()
        end = read("nx_bridge_status")
        summary["return_status"] = build_verified_handoff(ret, end, args.pid, args.session_epoch)
        passed("8-save-copy-reopen-and-return",
               save_op=save_oid, save_checks=save_checks,
               thread_definitions_verified=comparison["thread_definitions"],
               persisted_thread_features=sorted(thread_features.keys()))
        summary["verdict"] = "V5_P5_T39_LIVE_PASS"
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
    assert not summary["halted"] and summary.get("verdict") == "V5_P5_T39_LIVE_PASS"
    print("V5_P5_T39_LIVE_PASS")


if __name__ == "__main__":
    main()
