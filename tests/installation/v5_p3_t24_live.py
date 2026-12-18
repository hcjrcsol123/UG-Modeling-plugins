"""V5 P3 T24 UG11 live read-only sketch reference conversion preview acceptance via STDIO."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import time
import uuid

from v5_p3_t20_live import McpClient, dot, pt_close, sketch_frame, wait_op
from v5_p3_t22_t23_live import ANG_TOL, POS_TOL, cross3, redact, vec3, vec_len


EXPECTED_DIM_FIELDS = [
    "dimension_state",
    "solver_participation",
    "computed_size",
    "expression_value",
    "expression_flags",
]
DIMENSION_ONLY_KEYS = {
    "associated_dimension_tag",
    "associated_dimension_journal_id",
    "computed_size_before",
    "computed_size_after",
    "computed_size_preserved",
    "expression_tag",
    "expression_journal_id",
    "expression_name",
    "expression_unit",
    "expression_right_hand_side_before",
    "expression_right_hand_side_after",
    "expression_value_before",
    "expression_value_after",
}
CONTOUR_BASIS = "UF reference status Active only; this is not NX Section/profile validation"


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


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--mcp-json", required=True)
    parser.add_argument("--part", required=True)
    parser.add_argument("--fixture-json")
    parser.add_argument("--evidence-dir", required=True)
    parser.add_argument("--bootstrap-only", action="store_true")
    parser.add_argument("--pid", type=int)
    parser.add_argument("--session-epoch")
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError("T24 acceptance requires Python assertions enabled")

    ev_dir = Path(args.evidence_dir)
    ev_dir.mkdir(parents=True, exist_ok=True)
    reg = json.loads(Path(args.mcp_json).read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    client = McpClient(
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

    def operation(name: str, label: str, *, failure: str | None = None, **fields):
        oid = f"v5p3t24-{label}-{uuid.uuid4().hex[:12]}"
        summary["in_flight"] = oid
        err, body = client.call(name, dict(creds, operation_id=oid, **fields))
        if body.get("state") in {"QUEUED", "RUNNING"}:
            body = wait_op(client, oid)
        record = body.get("operation") or body
        res = record.get("result") or {}
        code = (body.get("error") or record.get("error") or {}).get("code")
        if (
            body.get("outcome_unknown")
            or body.get("state") in {"UNKNOWN", "UNKNOWN_FROZEN"}
            or record.get("writes_halted")
            or res.get("writes_halted")
            or (body.get("state") not in {"SUCCEEDED", "FAILED"} and not (err and code == failure))
        ):
            summary["unknown_detail"] = {"label": label, "oid": oid, "state": body.get("state"), "code": code}
            raise RuntimeError(("Unexpected outcome", label, oid, code))
        del summary["in_flight"]
        st = read("nx_bridge_status")
        if st["writes_halted"] or st["active_operations"]:
            summary["halted"] = True
            raise RuntimeError(("Unsafe bridge state", label, oid))
        if failure:
            assert err or body.get("state") == "FAILED", (label, body.get("state"))
            assert code == failure, (label, code, failure, body)
            return oid, code, body, record
        assert not err and body.get("state") == "SUCCEEDED", (label, code, body)
        return oid, res, body, record

    def assert_clean_unchanged(expected_rev: str) -> None:
        snap = read("nx_inspect_part", **creds)
        assert snap["revision_id"] == expected_rev, (snap["revision_id"], expected_rev)
        re = snap["read_effects"]
        assert re["is_modified_before_read"] is False and re["is_modified_after_read"] is False, re

    def assert_capabilities_t24(caps: dict, expected_owner: str) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_sketch_reference_conversion_adapter_available"] is True
        assert caps["model_sketch_reference_conversion_write_enabled"] is False
        assert "operation.prepare_sketch_reference_conversion" in caps["available_operations"]
        assert "operation.edit_sketch_reference_conversion" not in caps["available_operations"]
        assert caps["read_support"]["sketch_dimension_fields"] == EXPECTED_DIM_FIELDS
        native = caps["model_native_geometry_support"]
        assert "operation.prepare_sketch_reference_conversion" in native["prepare_operations"]
        rc = native["sketch_reference_conversion"]
        assert rc["prepare_operation"] == "operation.prepare_sketch_reference_conversion"
        assert "edit_operation" not in rc
        assert rc["adapter_available"] is True
        assert rc["write_enabled"] is False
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

        fixture_path = Path(args.fixture_json) if args.fixture_json else (ev_dir / "fixture.json")
        fixture = json.loads(fixture_path.read_text(encoding="utf-8-sig"))
        assert fixture["modified_after_save"] is False

        # Pre-takeover bridge status & capabilities checks.
        st_pre = read("nx_bridge_status")
        assert st_pre["pid"] == args.pid and st_pre["session_epoch"] == args.session_epoch
        assert st_pre["ownership_state"] == "HUMAN_OWNED"
        assert st_pre["model_sketch_reference_conversion_adapter_available"] is True
        assert st_pre["model_sketch_reference_conversion_write_enabled"] is False
        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t24(caps_pre, "HUMAN_OWNED")
        summary["cases"].append({"case": "pre-takeover-capabilities", "status": "PASS"})

        # Takeover saved independent copy.
        takeover = read(
            "nx_takeover",
            expected_pid=args.pid,
            expected_session_epoch=args.session_epoch,
            expected_part_path=args.part,
            artifact_scope="saved_independent_copy",
            authorize=True,
        )
        creds = {k: takeover[k] for k in ("ownership_id", "binding_epoch")}

        # Post-takeover bridge status & capabilities checks.
        st_post = read("nx_bridge_status")
        assert st_post["ownership_state"] == "AI_OWNED"
        assert st_post["model_sketch_reference_conversion_adapter_available"] is True
        assert st_post["model_sketch_reference_conversion_write_enabled"] is False
        caps_post = read("nx_get_capabilities")
        assert_capabilities_t24(caps_post, "AI_OWNED")
        summary["cases"].append({"case": "post-takeover-capabilities", "status": "PASS"})

        # Clean baseline part inspection.
        part0 = read("nx_inspect_part", **creds)
        initial_revision = part0["revision_id"]
        assert_clean_unchanged(initial_revision)

        # Cross-verify every fixture role against live nx_inspect_sketch readback.
        live_sketches: dict[str, dict] = {}
        live_frames: dict[str, dict] = {}
        live_geom_by_id: dict[str, dict[str, dict]] = {}
        live_cons_by_id: dict[str, dict[str, dict]] = {}
        expected_active_curves: dict[str, set[str]] = {}

        for sk_key, sk_manifest in fixture["sketches"].items():
            sid = sk_manifest["sketch_journal_id"]
            sk_live = inspect_sk(sid)
            live_sketches[sk_key] = sk_live
            live_frames[sk_key] = sketch_frame(sk_live)
            g_map = {g["journal_id"]: g for g in sk_live["geometry"]}
            c_map = {c["journal_id"]: c for c in sk_live["constraints"]}
            live_geom_by_id[sk_key] = g_map
            live_cons_by_id[sk_key] = c_map
            expected_active_curves[sk_key] = {
                g["journal_id"]
                for g in sk_live["geometry"]
                if g.get("reference_status") == "Active"
            }
            for role, c_rec in sk_manifest["curves"].items():
                jid = c_rec["journal_id"]
                assert jid in g_map, (sk_key, role, jid)
                g_live = g_map[jid]
                assert g_live["reference_status"] == c_rec["reference_status"], (sk_key, role, g_live, c_rec)
                assert g_live["object_type"] == c_rec["object_type"], (sk_key, role, g_live, c_rec)
            for role, d_rec in sk_manifest["constraints"].items():
                jid = d_rec["journal_id"]
                assert jid in c_map, (sk_key, role, jid)
                d_live = c_map[jid]
                assert d_live["class"] == "DIMENSIONAL", (sk_key, role, d_live)
                assert d_live["dimension_state"] == d_rec["dimension_state"], (sk_key, role, d_live, d_rec)
                expected_solver = "DRIVES_GEOMETRY" if d_rec["dimension_state"] == "Driving" else "MEASUREMENT_ONLY"
                assert d_live["solver_participation"] == expected_solver, (sk_key, role, d_live)
                assert d_live["computed_size"] is not None
                assert abs(float(d_live["computed_size"]) - float(d_rec["computed_size"])) <= 1e-6, (sk_key, role, d_live, d_rec)
                if d_rec["expression_name"] is None:
                    assert d_live["expression_name"] is None
                    assert d_live["expression_value"] is None
                    assert "expression_flags" not in d_live
                else:
                    assert d_live["expression_name"] == d_rec["expression_name"], (sk_key, role, d_live, d_rec)
                    assert d_live["expression_rhs"] == d_rec["expression_rhs"], (sk_key, role, d_live, d_rec)
                    assert abs(float(d_live["expression_value"]) - float(d_rec["expression_value"])) <= 1e-6
                    assert isinstance(d_live.get("expression_flags"), dict)
        assert_clean_unchanged(initial_revision)
        # Compute exact baseline inventory counts from live part + sketch readbacks.
        all_sk_geom = sum(len(sk["geometry"]) for sk in part0["sketches"])
        all_sk_cons = sum(len(sk["constraints"]) for sk in part0["sketches"])
        all_sk_curves = sum(
            1 for sk in part0["sketches"] for g in sk["geometry"] if g.get("reference_status") is not None
        )
        all_features = len(part0["features"])
        all_bodies = len(part0["bodies"])
        assert all_sk_geom > all_sk_curves, "expected at least one non-curve geometry object (Point) in SK_MAIN"
        summary["cases"].append({"case": "fixture-live-readback-parity", "status": "PASS"})

        sk_main_m = fixture["sketches"]["sk_main"]
        sk_inc_m = fixture["sketches"]["sk_inclined"]
        sk_other_m = fixture["sketches"]["sk_other"]
        sk_main_id = sk_main_m["sketch_journal_id"]
        sk_inc_id = sk_inc_m["sketch_journal_id"]

        def main_curve(role: str) -> str:
            return sk_main_m["curves"][role]["journal_id"]

        def main_dim(role: str) -> str:
            return sk_main_m["constraints"][role]["journal_id"]

        # Verify nx_edit_sketch_reference_conversion is rejected on UG11 with UG11_OPERATION_UNSUPPORTED.
        edit_oid = f"v5p3t24-edit-blocked-{uuid.uuid4().hex[:12]}"
        edit_err, edit_body = client.call(
            "nx_edit_sketch_reference_conversion",
            dict(
                creds,
                operation_id=edit_oid,
                revision_id=initial_revision,
                sketch_id=sk_main_id,
                object_ids=[main_curve("active_line_h")],
                target_state="reference",
            ),
        )
        assert edit_err is True and (edit_body.get("error") or {}).get("code") == "UG11_OPERATION_UNSUPPORTED", edit_body
        assert_clean_unchanged(initial_revision)
        summary["cases"].append({"case": "edit-tool-rejected-ug11", "expected_error": "UG11_OPERATION_UNSUPPORTED", "status": "PASS"})

        def expected_curve_spec(sk_key: str, role: str, target_state: str) -> dict:
            rec = fixture["sketches"][sk_key]["curves"][role]
            cur = "active" if rec["reference_status"] == "Active" else "reference"
            return {
                "id": rec["journal_id"],
                "kind": "curve",
                "current_state": cur,
                "will_change": cur != target_state,
            }

        def expected_dim_spec(sk_key: str, role: str, target_state: str) -> dict:
            rec = fixture["sketches"][sk_key]["constraints"][role]
            live_c = live_cons_by_id[sk_key][rec["journal_id"]]
            cur = "active" if rec["dimension_state"] == "Driving" else "reference"
            return {
                "id": rec["journal_id"],
                "kind": "dimension",
                "current_state": cur,
                "will_change": cur != target_state,
                "constraint_type": rec["constraint_type"],
                "computed_size": float(live_c["computed_size"]),
                "expression_name": live_c["expression_name"],
                "expression_rhs": live_c["expression_rhs"],
                "expression_value": float(live_c["expression_value"]),
                "manifest_assoc_dim_id": rec["associated_dimension_journal_id"],
            }

        def verify_preview(prep: dict, sk_key: str, target_state: str, specs: list[dict]) -> dict:
            plan = prep["plan"]
            sk_m = fixture["sketches"][sk_key]
            assert isinstance(plan.get("plan_id"), str) and len(plan["plan_id"]) > 0
            assert plan["kind"] == "edit_sketch_reference_conversion"
            assert plan["revision_id"] == initial_revision
            assert plan["sketch_id"] == sk_m["sketch_journal_id"]
            assert isinstance(plan["sketch_tag"], str) and plan["sketch_tag"].isdigit()
            assert plan["target_feature_id"] == sk_m["feature_journal_id"]
            assert plan["target_state"] == target_state

            exp_changed = sum(1 for s in specs if s["will_change"])
            exp_already = len(specs) - exp_changed
            assert plan["changed_count"] == exp_changed, (plan["changed_count"], exp_changed)
            assert plan["already_target_count"] == exp_already, (plan["already_target_count"], exp_already)

            assert plan["contour_candidate_basis"] == CONTOUR_BASIS
            assert plan["contour_validation"] == "NOT_EVALUATED"
            cands = plan["contour_candidates_before"]
            assert isinstance(cands, list)
            for cand in cands:
                assert isinstance(cand["curve_id"], str) and len(cand["curve_id"]) > 0
                assert isinstance(cand["tag"], str) and cand["tag"].isdigit()
                assert cand["reference_status"] == "active"
                assert cand["reference_status_value"] == 1
                assert cand["candidate"] is True
                assert cand["assessment"] == "UF_STATUS_ONLY_NOT_SECTION_VALIDATION"
            assert {c["curve_id"] for c in cands} == expected_active_curves[sk_key]

            solver = plan["solver_prepare"]
            assert isinstance(solver["status"], str) and len(solver["status"]) > 0
            assert isinstance(solver["degrees_of_freedom"], int)
            assert solver["assessment"] in {"NOT_EVALUATED", "CACHED_STATUS_ONLY"}
            assert solver["calculate_status_called"] is False

            assert_orthonormal_frame(plan["target_sketch_frame"], live_frames[sk_key])
            assert plan["baseline_geometry_count"] == all_sk_geom, (plan["baseline_geometry_count"], all_sk_geom)
            assert plan["baseline_constraint_count"] == all_sk_cons, (plan["baseline_constraint_count"], all_sk_cons)
            assert plan["baseline_reference_curve_count"] == all_sk_curves, (plan["baseline_reference_curve_count"], all_sk_curves)
            assert plan["baseline_feature_count"] == all_features, (plan["baseline_feature_count"], all_features)
            assert plan["baseline_body_count"] == all_bodies, (plan["baseline_body_count"], all_bodies)
            assert plan["dirty_before"] is False

            objs = plan["objects"]
            assert len(objs) == len(specs), (len(objs), len(specs))
            for got, exp in zip(objs, specs, strict=True):
                assert got["object_id"] == exp["id"]
                assert got["journal_id"] == exp["id"]
                assert got["kind"] == exp["kind"]
                assert isinstance(got["tag"], str) and got["tag"].isdigit()
                assert got["current_state"] == exp["current_state"]
                assert got["requested_state"] == target_state
                assert got["expected_after"] == target_state
                assert got["will_change"] is exp["will_change"]
                if exp["kind"] == "curve":
                    assert DIMENSION_ONLY_KEYS.isdisjoint(got.keys()), (exp["id"], set(got.keys()) & DIMENSION_ONLY_KEYS)
                else:
                    assert "constraint_type" not in got, got
                    assert isinstance(got["associated_dimension_tag"], str) and got["associated_dimension_tag"].isdigit()
                    assert got["associated_dimension_journal_id"] == exp["manifest_assoc_dim_id"], (
                        got["associated_dimension_journal_id"], exp["manifest_assoc_dim_id"]
                    )
                    assert got["associated_dimension_journal_id"] != got["journal_id"]
                    assert math.isfinite(float(got["computed_size_before"]))
                    assert abs(float(got["computed_size_before"]) - exp["computed_size"]) <= 1e-6
                    assert got["computed_size_after"] is None
                    assert got["computed_size_preserved"] is False
                    assert isinstance(got["expression_tag"], str) and got["expression_tag"].isdigit()
                    assert isinstance(got["expression_journal_id"], str) and len(got["expression_journal_id"]) > 0
                    assert got["expression_name"] == exp["expression_name"]
                    assert got["expression_unit"] == "mm"
                    assert got["expression_right_hand_side_before"] == exp["expression_rhs"]
                    assert got["expression_right_hand_side_after"] == exp["expression_rhs"]
                    assert math.isfinite(float(got["expression_value_before"]))
                    assert abs(float(got["expression_value_before"]) - exp["expression_value"]) <= 1e-6
                    assert abs(float(got["expression_value_after"]) - exp["expression_value"]) <= 1e-6
            return plan

        # === Positive Case 1: Active curves (Line, partial Arc, full circle Arc) -> reference ===
        specs1 = [
            expected_curve_spec("sk_main", "active_line_h", "reference"),
            expected_curve_spec("sk_main", "active_partial_arc", "reference"),
            expected_curve_spec("sk_main", "active_full_circle", "reference"),
        ]
        oid1, res1, _, _ = operation(
            "nx_prepare_sketch_reference_conversion", "pos1-active-curves-to-ref",
            revision_id=initial_revision, sketch_id=sk_main_id,
            object_ids=[s["id"] for s in specs1], target_state="reference",
        )
        plan1 = verify_preview(res1, "sk_main", "reference", specs1)
        assert plan1["changed_count"] == 3 and plan1["already_target_count"] == 0
        # Verify operation_id idempotency and OPERATION_ID_CONFLICT on prepare.
        idem_err, idem_body = client.call(
            "nx_prepare_sketch_reference_conversion",
            dict(
                creds, operation_id=oid1, revision_id=initial_revision, sketch_id=sk_main_id,
                object_ids=[s["id"] for s in specs1], target_state="reference",
            ),
        )
        assert not idem_err and idem_body["result"]["plan"]["plan_id"] == plan1["plan_id"], idem_body
        conf_err, conf_body = client.call(
            "nx_prepare_sketch_reference_conversion",
            dict(
                creds, operation_id=oid1, revision_id=initial_revision, sketch_id=sk_main_id,
                object_ids=[main_curve("active_line_h")], target_state="reference",
            ),
        )
        assert conf_err and (conf_body.get("error") or {}).get("code") == "OPERATION_ID_CONFLICT", conf_body
        assert_clean_unchanged(initial_revision)
        summary["cases"].append({"case": "pos1-active-curves-to-ref", "operation_id": oid1, "status": "PASS"})

        # === Positive Case 2: Reference curves (Line, partial Arc, full circle Arc) -> active ===
        specs2 = [
            expected_curve_spec("sk_main", "ref_line", "active"),
            expected_curve_spec("sk_main", "ref_partial_arc", "active"),
            expected_curve_spec("sk_main", "ref_full_circle", "active"),
        ]
        oid2, res2, _, _ = operation(
            "nx_prepare_sketch_reference_conversion", "pos2-ref-curves-to-active",
            revision_id=initial_revision, sketch_id=sk_main_id,
            object_ids=[s["id"] for s in specs2], target_state="active",
        )
        plan2 = verify_preview(res2, "sk_main", "active", specs2)
        assert plan2["changed_count"] == 3 and plan2["already_target_count"] == 0
        assert_clean_unchanged(initial_revision)
        summary["cases"].append({"case": "pos2-ref-curves-to-active", "operation_id": oid2, "status": "PASS"})

        # === Positive Case 3: Driving H/V dimensions -> reference ===
        specs3 = [
            expected_dim_spec("sk_main", "driving_h_dim", "reference"),
            expected_dim_spec("sk_main", "driving_v_dim", "reference"),
        ]
        oid3, res3, _, _ = operation(
            "nx_prepare_sketch_reference_conversion", "pos3-driving-dims-to-ref",
            revision_id=initial_revision, sketch_id=sk_main_id,
            object_ids=[s["id"] for s in specs3], target_state="reference",
        )
        plan3 = verify_preview(res3, "sk_main", "reference", specs3)
        assert plan3["changed_count"] == 2 and plan3["already_target_count"] == 0
        live_assoc_dim_jid = plan3["objects"][0]["associated_dimension_journal_id"]
        assert_clean_unchanged(initial_revision)
        summary["cases"].append({"case": "pos3-driving-dims-to-ref", "operation_id": oid3, "status": "PASS"})

        # === Positive Case 4: Reference HorizontalDim (numeric literal mm expr) -> active ===
        specs4 = [expected_dim_spec("sk_main", "ref_h_dim", "active")]
        oid4, res4, _, _ = operation(
            "nx_prepare_sketch_reference_conversion", "pos4-ref-hdim-to-active",
            revision_id=initial_revision, sketch_id=sk_main_id,
            object_ids=[s["id"] for s in specs4], target_state="active",
        )
        plan4 = verify_preview(res4, "sk_main", "active", specs4)
        assert plan4["changed_count"] == 1 and plan4["already_target_count"] == 0
        assert_clean_unchanged(initial_revision)
        summary["cases"].append({"case": "pos4-ref-hdim-to-active", "operation_id": oid4, "status": "PASS"})

        # === Positive Case 5: Mixed curves + H/V dimensions + mixed states -> reference ===
        specs5 = [
            expected_curve_spec("sk_main", "active_line_v", "reference"),
            expected_curve_spec("sk_main", "ref_line", "reference"),
            expected_dim_spec("sk_main", "driving_h_dim", "reference"),
            expected_dim_spec("sk_main", "ref_h_dim", "reference"),
            expected_curve_spec("sk_main", "active_full_circle", "reference"),
            expected_curve_spec("sk_main", "ref_partial_arc", "reference"),
        ]
        oid5, res5, _, _ = operation(
            "nx_prepare_sketch_reference_conversion", "pos5-mixed-to-ref",
            revision_id=initial_revision, sketch_id=sk_main_id,
            object_ids=[s["id"] for s in specs5], target_state="reference",
        )
        plan5 = verify_preview(res5, "sk_main", "reference", specs5)
        assert plan5["changed_count"] == 3 and plan5["already_target_count"] == 3
        assert [o["will_change"] for o in plan5["objects"]] == [True, False, True, False, True, False]
        assert_clean_unchanged(initial_revision)
        summary["cases"].append({"case": "pos5-mixed-to-ref", "operation_id": oid5, "status": "PASS"})

        # === Positive Case 6: Mixed curves + H/V dimensions + mixed states -> active ===
        specs6 = [
            expected_curve_spec("sk_main", "ref_line", "active"),
            expected_curve_spec("sk_main", "active_line_h", "active"),
            expected_dim_spec("sk_main", "ref_h_dim", "active"),
            expected_dim_spec("sk_main", "driving_v_dim", "active"),
            expected_curve_spec("sk_main", "ref_full_circle", "active"),
        ]
        oid6, res6, _, _ = operation(
            "nx_prepare_sketch_reference_conversion", "pos6-mixed-to-active",
            revision_id=initial_revision, sketch_id=sk_main_id,
            object_ids=[s["id"] for s in specs6], target_state="active",
        )
        plan6 = verify_preview(res6, "sk_main", "active", specs6)
        assert plan6["changed_count"] == 3 and plan6["already_target_count"] == 2
        assert [o["will_change"] for o in plan6["objects"]] == [True, False, True, False, True]
        assert_clean_unchanged(initial_revision)
        summary["cases"].append({"case": "pos6-mixed-to-active", "operation_id": oid6, "status": "PASS"})

        # === Positive Case 7: Associative CPROJ projected curve in SK_MAIN -> reference ===
        specs7 = [expected_curve_spec("sk_main", "cproj_line", "reference")]
        oid7, res7, _, _ = operation(
            "nx_prepare_sketch_reference_conversion", "pos7-cproj-to-ref",
            revision_id=initial_revision, sketch_id=sk_main_id,
            object_ids=[s["id"] for s in specs7], target_state="reference",
        )
        plan7 = verify_preview(res7, "sk_main", "reference", specs7)
        assert plan7["changed_count"] == 1 and plan7["already_target_count"] == 0
        assert_clean_unchanged(initial_revision)
        summary["cases"].append({"case": "pos7-cproj-to-ref", "operation_id": oid7, "status": "PASS"})

        # === Positive Case 8: Inclined-face sketch SK_INCLINED (mixed curves + Driving H-dim) -> reference ===
        specs8 = [
            expected_curve_spec("sk_inclined", "inclined_active_line", "reference"),
            expected_curve_spec("sk_inclined", "inclined_ref_line", "reference"),
            expected_dim_spec("sk_inclined", "inclined_driving_h_dim", "reference"),
        ]
        oid8, res8, _, _ = operation(
            "nx_prepare_sketch_reference_conversion", "pos8-inclined-face-to-ref",
            revision_id=initial_revision, sketch_id=sk_inc_id,
            object_ids=[s["id"] for s in specs8], target_state="reference",
        )
        plan8 = verify_preview(res8, "sk_inclined", "reference", specs8)
        assert plan8["changed_count"] == 2 and plan8["already_target_count"] == 1
        inc_n = plan8["target_sketch_frame"]["normal_world"]
        assert abs(float(inc_n[0])) > 0.1 and abs(float(inc_n[2])) > 0.1, inc_n
        assert_clean_unchanged(initial_revision)
        summary["cases"].append({"case": "pos8-inclined-face-to-ref", "operation_id": oid8, "status": "PASS"})

        # === Execute prepared T24 plan via nx_execute_plan -> FAILED + UG11_OPERATION_UNSUPPORTED + UNCHANGED ===
        exec_oid, exec_code, exec_body, exec_rec = operation(
            "nx_execute_plan", "exec-t24-disabled",
            plan_id=plan1["plan_id"], failure="UG11_OPERATION_UNSUPPORTED",
        )
        assert exec_body.get("state") == "FAILED", exec_body
        exec_res = exec_rec.get("result") or {}
        assert exec_res.get("mutation_state") == "UNCHANGED", exec_rec
        assert_clean_unchanged(initial_revision)
        summary["cases"].append({
            "case": "execute-plan-disabled-until-t25",
            "operation_id": exec_oid,
            "expected_error": exec_code,
            "mutation_state": exec_res.get("mutation_state"),
            "status": "PASS",
        })

        # === Negative T24 rejections ===
        negative_cases = [
            ("neg1-all-already-ref", initial_revision, sk_main_id, [main_curve("ref_line"), main_dim("ref_h_dim")], "reference", "INVALID_ARGUMENT"),
            ("neg2-all-already-active", initial_revision, sk_main_id, [main_curve("active_line_h"), main_dim("driving_h_dim")], "active", "INVALID_ARGUMENT"),
            ("neg3a-ellipse", initial_revision, sk_main_id, [main_curve("ellipse")], "reference", "UNSUPPORTED_GEOMETRY"),
            ("neg3b-elliptical-arc", initial_revision, sk_main_id, [main_curve("elliptical_arc")], "reference", "UNSUPPORTED_GEOMETRY"),
            ("neg3c-spline", initial_revision, sk_main_id, [main_curve("spline")], "reference", "UNSUPPORTED_GEOMETRY"),
            ("neg4a-diameter-dim", initial_revision, sk_main_id, [main_dim("diameter_dim")], "reference", "UNSUPPORTED_DIMENSION"),
            ("neg4b-radius-dim", initial_revision, sk_main_id, [main_dim("radius_dim")], "reference", "UNSUPPORTED_DIMENSION"),
            ("neg4c-angular-dim", initial_revision, sk_main_id, [main_dim("angular_dim")], "reference", "UNSUPPORTED_DIMENSION"),
            ("neg5-create-as-ref-null-expr", initial_revision, sk_main_id, [main_dim("create_as_ref_h_dim")], "active", "UNSUPPORTED_DIMENSION"),
            ("neg6-formula-rhs-ref-to-active", initial_revision, sk_main_id, [main_dim("ref_v_formula_dim")], "active", "UNSUPPORTED_DIMENSION_EXPRESSION"),
            ("neg6b-formula-rhs-driving-to-ref", initial_revision, sk_main_id, [main_dim("driving_h_formula_dim")], "reference", "UNSUPPORTED_DIMENSION_EXPRESSION"),
            ("neg7-shared-expr-driving-to-ref", initial_revision, sk_main_id, [main_dim("shared_h_dim_1")], "reference", "UNSUPPORTED_DIMENSION_EXPRESSION"),
            ("neg8-annotation-dim-id", initial_revision, sk_main_id, [live_assoc_dim_jid], "reference", "OBJECT_NOT_FOUND"),
            ("neg9a-foreign-curve-sk-other", initial_revision, sk_main_id, [sk_other_m["curves"]["other_active_line"]["journal_id"]], "reference", "OBJECT_NOT_FOUND"),
            ("neg9b-foreign-dim-sk-other", initial_revision, sk_main_id, [sk_other_m["constraints"]["other_driving_h_dim"]["journal_id"]], "reference", "OBJECT_NOT_FOUND"),
            ("neg10-unknown-sketch-id", initial_revision, "SKETCH_NONEXISTENT_T24", [main_curve("active_line_h")], "reference", "SKETCH_NOT_FOUND"),
            ("neg11-stale-revision", "999999", sk_main_id, [main_curve("active_line_h")], "reference", "STALE_REVISION"),
        ]
        for label, rev_arg, sid_arg, obj_ids, target_st, exp_code in negative_cases:
            oid_r, code_r, _, _ = operation(
                "nx_prepare_sketch_reference_conversion", label,
                revision_id=rev_arg, sketch_id=sid_arg,
                object_ids=obj_ids, target_state=target_st,
                failure=exp_code,
            )
            assert_clean_unchanged(initial_revision)
            summary["cases"].append({
                "case": label, "operation_id": oid_r, "expected_error": code_r, "status": "PASS",
            })

        # Final clean readback check after all previews, rejections, and rejected execute_plan.
        assert_clean_unchanged(initial_revision)
        summary["clean_readonly_verified"] = True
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
                (ev_dir / "summary.json").write_text(json.dumps(redact(summary), indent=2), encoding="utf-8")
            client.close()
    assert not summary["halted"]
    print("V5_P3_T24_LIVE_PASS")


if __name__ == "__main__":
    main()
