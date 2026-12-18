"""V5 P4 T37 isolated UG11 11.0.0.33 F16 edge blend acceptance via STDIO."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import time
import uuid

from v5_p3_t22_t23_live import _num_close
from v5_p4_t36_live import (
    CORE_CHAMFER_CHECKS, CORE_EXTRUDE_CHECKS, CORE_SKETCH_CHECKS, SAVE_COPY_CHECKS,
    RedactingMcpClient, _extract_failure_diagnostics, _normalize_topo_jid,
    assert_bbox_close, assert_bystander_preserved, assert_checks_verified,
    assert_part_state_restored, assert_vol_close, body_bbox, body_by_id,
    extract_nx_error_code, redact_safe, resolve_mcp_json, safe_err_summary,
    strip_session_tags, ver_evidence, wait_op,
)


CORE_BLEND_CHECKS = (
    "edge_blend_definition", "model_preservation", "body_effect", "geometry",
    "bodies", "history", "support_associations",
)
UNSUPPORTED = "UNSUPPORTED_EDGE_BLEND_GEOMETRY"
FRONT = ("x_top_front",)


def by_journal(records, jid):
    hits = [item for item in records if item["journal_id"] == jid]
    assert len(hits) == 1, (jid, len(hits))
    return hits[0]


def build_verified_handoff(ret, end, expected_pid, expected_session_epoch):
    assert ret["ownership_state"] == "HUMAN_OWNED", ret["ownership_state"]
    assert ret["safe_for_human"] is True
    assert end["ownership_state"] == "HUMAN_OWNED", end["ownership_state"]
    assert end["pid"] == expected_pid
    assert end["session_epoch"] == expected_session_epoch
    assert end["writes_halted"] is False
    assert end["active_operations"] == 0
    return {
        "pid": end["pid"],
        "session_epoch": end["session_epoch"],
        "ownership_state": end["ownership_state"],
        "safe_for_human": ret["safe_for_human"],
        "writes_halted": end["writes_halted"],
        "active_operations": end["active_operations"],
    }


def assert_coverage_edges_distinct(coverage, expected_edge_count, expected_radius):
    rows = coverage["edges"]
    assert len(rows) == expected_edge_count, len(rows)
    for row in rows:
        assert row["matched_faces"] == 1
        assert row["face"]["face_id"]
        assert abs(row["face"]["radius_mm"] - expected_radius) < 1e-6
    face_ids = {row["face"]["face_id"] for row in rows}
    assert len(face_ids) == expected_edge_count, face_ids


def assert_fixture_build(fixture):
    assert fixture["build"] == "11.0.0.33", fixture["build"]


def verified_extrude_id(extrude, part, features):
    ext_fid = extrude["exec_res"]["feature_id"]
    assert extrude["ver_ev"]["feature_id"] == ext_fid
    assert ext_fid not in features, ext_fid
    feature_type = by_journal(part["features"], ext_fid)["feature_type"]
    assert feature_type == "EXTRUDE", feature_type
    return ext_fid


def check_blend(result, target, edges, radius, volume):
    assert result["kind"] == "create_edge_blend"
    assert result["target_body_id"] == result["body_id"] == target
    assert result["body_ids"] == [target] and len(result["bodies"]) == 1
    assert result["bodies"][0]["is_solid"] is True
    assert_vol_close(result["bodies"][0]["volume_mm3"], volume, target, tol=0.05)
    assert result["edge_ids"] == [edge["journal_id"] for edge in edges]
    native = result["native_definition"]
    assert native["chainset_count"] == 1 and native["setback_count"] == 0
    assert native["section"] == "Circular" and native["radius_units"] == "MilliMeter"
    assert sorted(native["edge_tags"]) == sorted(edge["tag"] for edge in edges)
    assert abs(native["radius_mm"] - radius) < 1e-6 and result["radius_mm"] == radius
    coverage = result["coverage"]
    graph = coverage["complete_boundary_graph"]
    assert graph["status"] == coverage["status"] == "VERIFIED", redact_safe(coverage)
    assert coverage["cylindrical_face_count"] == len(edges)
    assert coverage["planar_face_count"] == 6
    assert graph["actual_edge_count"] == graph["expected_edge_count"] == 12 + 3 * len(edges)
    assert sorted(row["input_edge_id"] for row in coverage["edges"]) == sorted(result["edge_ids"])
    assert_coverage_edges_distinct(coverage, len(edges), radius)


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
        raise RuntimeError("T37 acceptance requires Python assertions enabled")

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
            save_path = Path(args.output_dir) / "T37-EdgeBlend-final.prt"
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
        on_completed=None,
        **fields,
    ):
        oid = f"v5p4t37-{label}-{uuid.uuid4().hex[:12]}"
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
        required_checks: tuple[str, ...] = CORE_BLEND_CHECKS,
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

    def assert_capabilities_t37(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_adapter_scope"] == "ug11_direct", redact_safe(caps)
        assert caps["model_write_enabled"] is expected_write, redact_safe(caps)
        assert caps["model_edge_blend_adapter_available"] is True, redact_safe(caps)
        assert caps["model_edge_blend_write_enabled"] is expected_write, redact_safe(caps)
        assert "operation.prepare_edge_blend" in caps["available_operations"], redact_safe(caps["available_operations"])
        native = caps.get("model_native_geometry_support") or {}
        assert "operation.prepare_edge_blend" in (native.get("prepare_operations") or []), redact_safe(native)
        edge_blend_cap = native.get("edge_blend") or {}
        assert (edge_blend_cap.get("prepare_operation") or edge_blend_cap.get("operation")) == "operation.prepare_edge_blend", (
            redact_safe(edge_blend_cap)
        )
        assert edge_blend_cap.get("adapter_available") is True, redact_safe(edge_blend_cap)
        assert edge_blend_cap.get("write_enabled") is expected_write, redact_safe(edge_blend_cap)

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
        assert_fixture_build(fixture)
        assert fixture["modified_after_save"] is False

        # === Group 1: Clean read, capabilities & takeover ===
        st_pre = read("nx_bridge_status")
        assert st_pre["pid"] == args.pid and st_pre["session_epoch"] == args.session_epoch
        assert st_pre["ownership_state"] == "HUMAN_OWNED"
        assert st_pre["writes_halted"] is False
        assert st_pre["model_adapter_scope"] == "ug11_direct"
        assert st_pre["model_edge_blend_adapter_available"] is True
        assert st_pre["model_edge_blend_write_enabled"] is False
        summary["model_adapter_scope"] = st_pre["model_adapter_scope"]

        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t37(caps_pre, "HUMAN_OWNED", False)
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
        assert st_post["model_edge_blend_adapter_available"] is True
        assert st_post["model_edge_blend_write_enabled"] is True
        caps_post = read("nx_get_capabilities")
        assert_capabilities_t37(caps_post, "AI_OWNED", True)
        assert caps_post["model_save_copy_enabled"] is True

        part0 = read("nx_inspect_part", **creds)
        assert part0["read_effects"]["is_modified_before_read"] is False
        assert part0["read_effects"]["is_modified_after_read"] is False
        initial_revision = part0["revision_id"]

        part = part0
        oracles = fixture["oracles"]
        radius = oracles["blend_radius_mm"]
        m4_radius = oracles["m4_blend_radius_mm"]
        assert radius == 3.0 and m4_radius == 5.0
        blends = {}
        features = {}
        regenerated = False
        extrude_id = None
        extrude_bbox = [300, 1400, 0, 320, 1420, 15]

        def passed(case, **details):
            summary["cases"].append({"case": case, "status": "PASS", **details})

        def body(key):
            return body_by_id(part, fixture["bodies"][key]["body_journal_id"])

        def sketch_id(key):
            jid = fixture["sketches"][key]["sketch_journal_id"]
            return by_journal(part["sketches"], jid)["journal_id"]

        def edge(key, name):
            # Fixture names encode endpoints. Match normalized coordinate triples in
            # the journal identifiers and return only the current inventory record.
            live = body(key)["edges"]
            if name == "any_edge":
                return next((e for e in live if e["edge_type"] == "Linear"), live[0])
            expected = _normalize_topo_jid(fixture["bodies"][key]["edges"][name])
            hits = [e for e in live if _normalize_topo_jid(e["journal_id"]) == expected]
            assert len(hits) == 1 and hits[0]["edge_type"] == "Linear", (key, name, expected)
            return hits[0]

        def support(which):
            sid = sketch_id("sk_m4_" + which)
            sk = inspect_sk(sid)
            assert sk["journal_id"] == sid
            assoc = sk["support_association"]
            assert assoc["support_kind"] == "FACE_SELECTOR", redact_safe(assoc)
            assert assoc["support_body_id"] == body("box_m4_" + which)["journal_id"]
            for field in ("native", "selector_unique", "current_face_matches", "in_face_domain"):
                assert assoc[field] is True, (which, field, redact_safe(assoc))

        def unchanged(label):
            nonlocal part
            current = read("nx_inspect_part", **creds)
            assert current["revision_id"] == part["revision_id"], label
            assert_part_state_restored(part, current, label)
            assert current["read_effects"]["is_modified_before_read"] == part["read_effects"]["is_modified_after_read"]
            part = current

        def check_model(label):
            assert len(part["bodies"]) == 11 + int(extrude_id is not None), label
            assert_bystander_preserved(part, body("box_bystander")["journal_id"], label)
            support("safe")
            for fid, expected_type in features.items():
                assert by_journal(part["features"], fid)["feature_type"] == expected_type, (label, fid)
            for key, (count, volume) in blends.items():
                rec = body(key)
                bbox = fixture["bodies"][key]["bbox_mm"]
                if key == "box_single" and regenerated:
                    volume = oracles["box_single_t42_width50_volume_mm3"]
                    bbox = oracles["box_single_t42_width50_bbox_mm"]
                assert rec["is_solid"] is True
                assert_vol_close(rec["volume_mm3"], volume, label + key, tol=0.05)
                assert_bbox_close(body_bbox(rec), bbox, label + key)
                assert len(rec["edges"]) == 12 + 3 * count
                types = [face["face_type"] for face in rec["faces"]]
                assert len(types) == 6 + count and types.count("Cylindrical") == count, (key, types)
                assert types.count("Planar") == 6, (key, types)
            if "CHAMFER" in features.values():
                rec = body("box_cross_chamfer")
                assert_vol_close(rec["volume_mm3"], 23920.0, label, tol=0.05)
                assert len(rec["faces"]) == 7 and len(rec["edges"]) == 15
            if extrude_id is not None:
                rec = body_by_id(part, extrude_id)
                assert rec["is_solid"] is True
                assert_vol_close(rec["volume_mm3"], 6000.0, label, tol=0.05)
                assert_bbox_close(body_bbox(rec), extrude_bbox, label)

        assert len(part["bodies"]) == len(fixture["bodies"]) == 11
        for key, spec in fixture["bodies"].items():
            rec = body(key)
            assert rec["is_solid"] is spec["is_solid"], key
            assert_bbox_close(body_bbox(rec), spec["bbox_mm"], key, tol=1e-3)
            if spec["is_solid"]:
                assert_vol_close(rec["volume_mm3"], spec["expected_volume_mm3"], key, tol=0.05)
            else:
                assert rec["volume_mm3"] is None
        assert len({sketch_id(k) for k in fixture["sketches"]}) == len(part["sketches"]) == 13
        support("target")
        check_model("g1")
        passed("1a-clean-read-and-capabilities", initial_revision=initial_revision,
               body_count=len(part["bodies"]), sketch_count=len(part["sketches"]), build=fixture["build"])

        def reject(label, key, names=FRONT, expected=UNSUPPORTED, *, size=radius, source=None, stale=False):
            oid, code, res, _, _ = operation(
                "nx_prepare_edge_blend", label, failure=expected,
                revision_id="stale-rev-0" if stale else part["revision_id"],
                target_body_id=body(key)["journal_id"],
                edge_ids=[edge(source or key, name)["journal_id"] for name in names], radius_mm=size,
            )
            assert res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(res)
            unchanged(label)
            return {"probe": label, "operation_id": oid, "code": code}

        passed("2a-reject-sheet-cylinder-rotated", rejections=[
            reject("sheet", "sheet_body", ("any_edge",), "UNSUPPORTED_BODY"),
            reject("cylinder", "cyl_body", ("any_edge",)),
            reject("rotated", "rotated_box", ("any_edge",)),
        ])
        passed("2b-reject-nonparallel-oversize-foreign-stale", rejections=[
            reject("nonparallel", "box_single", ("x_top_front", "y_top_left")),
            reject("oversize", "box_single", size=10.0),
            reject("foreign", "box_single", source="box_multi_2"),
            reject("stale", "box_single", expected="STALE_REVISION", stale=True),
        ])

        def prepare(tool, label, **payload):
            oid, res, _, _ = operation(tool, label, revision_id=part["revision_id"], **payload)
            plan = res.get("plan") or res
            return oid, plan.get("plan_id") or res["plan_id"], plan

        def prepare_blend(label, key, names=FRONT, size=radius):
            edges = [edge(key, name) for name in names]
            payload = dict(target_body_id=body(key)["journal_id"],
                           edge_ids=[e["journal_id"] for e in edges], radius_mm=size)
            oid, pid, plan = prepare("nx_prepare_edge_blend", label, **payload)
            assert plan["kind"] == "create_edge_blend" and plan["revision_id"] == part["revision_id"]
            assert all(plan[k] == v for k, v in payload.items()), redact_safe(plan)
            return oid, pid, edges

        preview, _, _ = prepare_blend("preview", "box_rollback")
        unchanged("preview")
        passed("3a-prepare-preview-clean", prepare_op=preview, revision_id=part["revision_id"])

        sibling, sibling_plan, _ = prepare_blend("sibling", "box_rollback")
        prep, plan, _ = prepare_blend("m4-target", "box_m4_target", size=m4_radius)
        oid, code, rb, envelope, _ = operation(
            "nx_execute_plan", "rollback", plan_id=plan, failure="M3_OPERATION_ROLLED_BACK"
        )
        assert envelope["state"] == "FAILED" and rb["mutation_state"] == "ROLLED_BACK"
        assert rb["operation_exception_code"] == "F16_POSTCONDITION_FAILED", redact_safe(rb)
        diag = rb.get("operation_diagnostics")
        assert isinstance(diag, dict), "Missing operation_diagnostics"
        rollback = diag.get("rollback_verification")
        assert isinstance(rollback, dict), "Missing rollback_verification"
        assert rollback.get("executed") is True, redact_safe(rollback)
        assert rollback.get("verified") is True, redact_safe(rollback)
        associations = {a["sketch_id"]: a["status"] for a in diag["support_associations"]}
        assert associations[sketch_id("sk_m4_target")] == "MISMATCH", associations
        assert associations[sketch_id("sk_m4_safe")] == "VERIFIED", associations
        advance = rb["rollback_revision_advance"]
        assert advance["revision_advanced_past_prepared"] is True
        before = part
        part = read("nx_inspect_part", **creds)
        assert int(part["revision_id"]) > int(before["revision_id"])
        assert part["revision_id"] == advance["revision_id_after_rollback"]
        assert_part_state_restored(before, part, "rollback")
        assert_vol_close(body("box_m4_target")["volume_mm3"], 24000, "rollback", tol=0.05)
        support("target")
        stale_op, stale_code, stale_res, _, _ = operation(
            "nx_execute_plan", "sibling-stale", plan_id=sibling_plan, failure="STALE_PLAN"
        )
        assert stale_res.get("mutation_state") in (None, "UNCHANGED")
        unchanged("sibling-stale")
        passed("3b-m4-rollback-and-sibling-stale", prepare_op=prep, execute_op=oid,
               mutation_state=rb["mutation_state"], error_code=code, support_associations=associations,
               operation_exception_code=rb["operation_exception_code"], rollback_revision_advance=advance,
               rollback_verification={key: rollback[key] for key in ("executed", "verified")},
               sibling_prepare_op=sibling, sibling_stale_op=stale_op, sibling_stale_code=stale_code)

        def apply(label, pid, checks):
            nonlocal part
            run = execute_and_verify(label, pid, part["revision_id"], checks)
            part = read("nx_inspect_part", **creds)
            assert part["revision_id"] == run["revision_id"], label
            return run

        def evidence(prep_oid, run):
            return dict(prepare_op=prep_oid, execute_op=run["execute_op"],
                        verify_op=run["verify_op"], checks=run["checks"])

        def blend(case, key, names=FRONT, size=radius):
            prep_oid, pid, edges = prepare_blend(key, key, names, size)
            target = body(key)["journal_id"]
            volume = (24000 - 40 * size**2 * (1 - math.pi / 4)
                      if key == "box_m4_safe" else oracles[key + "_blend_volume_mm3"])
            run = apply(key, pid, CORE_BLEND_CHECKS)
            result = run["exec_res"]
            for item in (result, run["ver_ev"]):
                check_blend(item, target, edges, size, volume)
            effect = result["body_effect"]
            assert effect["status"] == "VERIFIED" and effect["bounding_box_matches"] is True
            for field in ("expected_volume_mm3", "actual_volume_mm3"):
                assert_vol_close(effect[field], volume, key + field, tol=0.05)
            assert_vol_close(effect["removed_volume_mm3"], 24000 - volume, key, tol=0.05)
            fid = result["feature_id"]
            assert fid == run["ver_ev"]["feature_id"] and fid not in features
            kind = by_journal(part["features"], fid)["feature_type"]
            assert kind.upper() in {"BLEND", "EDGE_BLEND", "EDGEBLEND"}, kind
            features[fid] = kind
            blends[key] = (len(edges), volume)
            check_model(key)
            coverage = result["coverage"]
            passed(case, **evidence(prep_oid, run), feature_id=fid, radius_mm=size,
                   volume_mm3=body(key)["volume_mm3"], edge_ids=result["edge_ids"],
                   cylindrical_face_count=coverage["cylindrical_face_count"],
                   planar_face_count=coverage["planar_face_count"],
                   actual_edge_count=coverage["complete_boundary_graph"]["actual_edge_count"])

        blend("3c-m4-safe-support-preserved", "box_m4_safe", size=m4_radius)
        blend("4a-single-x-apply-verify", "box_single")
        passed("4b-reject-second-blend-on-blended-box",
               rejection=reject("second", "box_single", ("any_edge",)))
        blend("5a-two-diagonal-z-edges", "box_multi_2", ("z_front_left", "z_back_right"))
        blend("5b-four-parallel-y-edges", "box_multi_4",
              ("y_top_left", "y_top_right", "y_bottom_left", "y_bottom_right"))

        def reopen(path, label):
            nonlocal part
            old = dict(creds)
            save_oid, saved, _, _ = operation(
                "nx_save_copy", label, target_path=str(path), reopen=True,
                on_completed=apply_rotated_creds,
            )
            assert saved["saved"] is True and saved["reopened"] is True
            # Reopen transfers ownership atomically. Only the rotated binding is valid.
            assert creds["ownership_id"] != old["ownership_id"]
            assert creds["binding_epoch"] > old["binding_epoch"]
            checks = assert_checks_verified(saved["checks"], label, SAVE_COPY_CHECKS)
            assert_capabilities_t37(read("nx_get_capabilities"), "AI_OWNED", True)
            prior = part
            part = read("nx_inspect_part", **creds)
            assert part["read_effects"]["is_modified_before_read"] is False
            assert part["read_effects"]["is_modified_after_read"] is False
            assert _num_close(strip_session_tags(prior["bodies"]),
                              strip_session_tags(part["bodies"]), 1e-3), label
            check_model(label)
            unchanged(label + "-second-read")
            return dict(save_op=save_oid, save_checks=checks, persisted_features=dict(features),
                        volumes_mm3={key: body(key)["volume_mm3"] for key in blends})

        save_path.parent.mkdir(parents=True, exist_ok=True)
        passed("6a-save-copy-reopen-round1", **reopen(save_path, "round1"))

        def width_dim(expected):
            sid = sketch_id("sketch_single")
            detail = inspect_sk(sid)
            assert detail["journal_id"] == sid
            width = fixture["sketches"]["sketch_single"]["constraints"]["width_dim"]
            dim = by_journal(detail["constraints"], width["journal_id"])
            assert dim["is_driving"] is True and abs(float(dim["value"]) - expected) < 1e-6
            return sid, dim["journal_id"]

        sid, cid = width_dim(40)
        prep, pid, _ = prepare("nx_prepare_operation", "width-prep", sketch_id=sid,
                               constraint_id=cid, value="50", unit="mm")
        edit = apply("width", pid, SAVE_COPY_CHECKS)
        regenerated = True
        width_dim(50)
        check_model("width")
        passed("6b-post-reopen-t42-upstream-edit", **evidence(prep, edit),
               regenerated_volume_mm3=body("box_single")["volume_mm3"],
               bbox_mm=body_bbox(body("box_single")))

        cross = "box_cross_chamfer"
        prep, pid, _ = prepare(
            "nx_prepare_chamfer", "chamfer-prep", target_body_id=body(cross)["journal_id"],
            edge_ids=[edge(cross, "x_top_front")["journal_id"]], mode="equal_distance",
            reference_axis="y", distance_mm=2.0,
        )
        chamfer = apply("chamfer", pid, CORE_CHAMFER_CHECKS)
        chamfer_id = chamfer["exec_res"]["feature_id"]
        assert chamfer["ver_ev"]["feature_id"] == chamfer_id
        assert chamfer["exec_res"]["body_id"] == body(cross)["journal_id"]
        features[chamfer_id] = "CHAMFER"
        check_model("chamfer")
        passed("6c-cross-feature-chamfer-with-blends", **evidence(prep, chamfer),
               feature_id=chamfer_id, volume_mm3=body(cross)["volume_mm3"])
        passed("6d-reject-blend-on-chamfered-box",
               rejection=reject("on-chamfer", cross, ("any_edge",)))

        sk_prep, pid, _ = prepare(
            "nx_prepare_sketch", "sketch-prep", plane="XY", origin_mm=[0.0, 0.0, 0.0],
            constraint_mode="legacy_driving",
            geometries=[dict(id="cross_rect", type="rectangle", corner_mm=[300.0, 1400.0],
                             width_mm=20.0, height_mm=20.0)],
        )
        sketch = apply("sketch", pid, CORE_SKETCH_CHECKS)
        check_model("sketch")
        sid = by_journal(part["sketches"], sketch["exec_res"]["sketch_id"])["journal_id"]
        assert inspect_sk(sid)["journal_id"] == sid
        prep, pid, _ = prepare(
            "nx_prepare_extrude", "extrude-prep", sketch_id=sid, mode="create",
            direction="positive", extent="finite", profile_output="solid",
            start_offset_mm=0.0, end_offset_mm=15.0,
        )
        extrude = apply("extrude", pid, CORE_EXTRUDE_CHECKS)
        ext = extrude["exec_res"]
        extrude_id = ext["body_id"]
        assert ext["body_ids"] == [extrude_id]
        assert_bbox_close(ext["bbox_mm"], extrude_bbox, "extrude")
        for payload in (ext, extrude["ver_ev"]):
            assert_vol_close(payload["volume_mm3"], 6000.0, "extrude", tol=0.05)
        ext_fid = verified_extrude_id(extrude, part, features)
        features[ext_fid] = "EXTRUDE"
        check_model("extrude")
        passed("6e-cross-feature-extrude-with-blends", sketch=evidence(sk_prep, sketch),
               extrude=evidence(prep, extrude), feature_id=ext_fid,
               body_id=extrude_id, volume_mm3=body_by_id(part, extrude_id)["volume_mm3"])

        round2 = reopen(postreopen_save_path, "round2")
        width_dim(50)
        passed("6f-save-copy-reopen-round2", **round2,
               final_volume_mm3=body("box_single")["volume_mm3"],
               chamfer_volume_mm3=body(cross)["volume_mm3"],
               extrude_volume_mm3=body_by_id(part, extrude_id)["volume_mm3"],
               bystander_volume_mm3=body("box_bystander")["volume_mm3"])
        summary["reopen_verified"] = True
        summary["verdict"] = "V5_P4_T37_LIVE_PASS"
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
                        summary["return_status"] = build_verified_handoff(
                            ret, end, args.pid, args.session_epoch
                        )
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
    assert not summary["halted"] and summary.get("verdict") == "V5_P4_T37_LIVE_PASS"
    print("V5_P4_T37_LIVE_PASS")


if __name__ == "__main__":
    main()
