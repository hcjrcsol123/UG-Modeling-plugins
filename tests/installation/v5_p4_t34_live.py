"""V5 P4 T34 isolated UG11 11.0.0.33 F19 feature mirror acceptance via STDIO."""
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
    CORE_EXTRUDE_CHECKS, CORE_SKETCH_CHECKS, SAVE_COPY_CHECKS,
    RedactingMcpClient, _extract_failure_diagnostics,
    assert_bbox_close, assert_bystander_preserved, assert_checks_verified,
    assert_part_state_restored, assert_vol_close, body_bbox, body_by_id,
    extract_nx_error_code, redact_safe, resolve_mcp_json, safe_err_summary,
    strip_session_tags, ver_evidence, wait_op,
)
from v5_p4_t37_live import (
    assert_fixture_build, build_verified_handoff, by_journal, verified_extrude_id,
)


CORE_MIRROR_CHECKS = (
    "mirror_definition", "mirror_geometry", "model_preservation",
    "body_effect", "geometry", "bodies", "history", "support_associations",
)
INV_SQRT2 = math.sqrt(0.5)


def assert_reflected_faces_outward(native_geometry: dict, label: str) -> None:
    faces = native_geometry["faces"]
    assert len(faces) == 6, (label, len(faces))
    assert len(native_geometry["edges"]) == 12, (label, len(native_geometry["edges"]))
    assert native_geometry["bounding_box_matches"] is True, label
    for face in faces:
        assert face["normal_matches"] is True, (label, redact_safe(face))
        assert face["face_center_matches"] is True, (label, redact_safe(face))
        assert face["plane_matches"] is True, (label, redact_safe(face))
        assert face["bounds_match"] is True, (label, redact_safe(face))
        actual_n = face["face_props_unit_normal"]
        expected_n = face["expected_outward_normal"]
        dot = sum(float(a) * float(b) for a, b in zip(actual_n, expected_n))
        norm = math.sqrt(sum(float(a) ** 2 for a in actual_n))
        assert norm > 0.0 and dot / norm > 1.0 - 1e-6, (label, dot, norm)


def check_mirror(
    result: dict,
    seed_fid: str,
    seed_type: str,
    plane_mode: str,
    origin: list[float],
    normal: list[float],
    datum_id: str | None,
    expected_volume: float,
    label: str,
) -> None:
    assert result["kind"] == "create_feature_mirror", label
    assert result["seed_feature_id"] == seed_fid, label
    assert result["body_ids"] == [result["body_id"]], label
    native = result["native_definition"]
    assert native["feature_id"] == result["feature_id"], label
    assert native["feature_type"] == "MIRROR_SET", label
    assert native["container_tag"] is None and native["container_id"] is None, label
    assert native["seed_feature_id"] == seed_fid, label
    assert native["seed_feature_type"] == seed_type, label
    assert native["output_feature_id"] == result["output_feature_id"], label
    assert native["output_feature_type"] == seed_type, label
    assert native["body_id"] == result["body_id"], label
    assert native["plane_mode"] == plane_mode, label
    assert native["datum_plane_id"] == datum_id, label
    for a, b in zip(native["plane_origin_mm"], origin):
        assert abs(float(a) - float(b)) <= 1e-6, (label, native["plane_origin_mm"], origin)
    for a, b in zip(native["plane_normal"], normal):
        assert abs(float(a) - float(b)) <= 1e-6, (label, native["plane_normal"], normal)
    expected_parents = [seed_fid] if datum_id is None else sorted([seed_fid, datum_id])
    assert sorted(native["parent_ids"]) == expected_parents, (label, native["parent_ids"], expected_parents)

    geom = result["geometry"]
    assert geom["status"] == "VERIFIED" and geom["matches"] is True, (label, redact_safe(geom))
    assert geom["seed_feature_id"] == seed_fid, label
    assert len(geom["instances"]) == 1, label
    inst = geom["instances"][0]
    assert inst["body_id"] == result["body_id"], label
    assert inst["output_feature_id"] == result["output_feature_id"], label
    native_geom = inst["native_geometry"]
    assert_vol_close(native_geom["volume_mm3"], expected_volume, f"{label}-vol", tol=0.05)
    assert_reflected_faces_outward(native_geom, label)

    pres = result["model_preservation"]
    assert pres["status"] == "VERIFIED", (label, redact_safe(pres))
    ev = pres.get("evidence") if isinstance(pres.get("evidence"), dict) else pres
    assert ev["body_count_matches"] is True, label
    assert ev["feature_history_preserved"] is True, label
    assert ev["mirrors_preserved"] is True, label
    expr = ev["expression_sharing"]
    assert expr["status"] == "VERIFIED" and len(expr["changes"]) >= 1, (label, redact_safe(expr))
    for ch in expr["changes"]:
        assert ch["allowed_shared_seed_expression"] is True, (label, redact_safe(ch))
        assert ch["output_references_same_expression"] is True, (label, redact_safe(ch))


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
        raise RuntimeError("T34 acceptance requires Python assertions enabled")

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
            save_path = Path(args.output_dir) / "T34-FeatureMirror-final.prt"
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
        oid = f"v5p4t34-{label}-{uuid.uuid4().hex[:12]}"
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
        required_checks: tuple[str, ...] = CORE_MIRROR_CHECKS,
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

    def assert_capabilities_t34(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_adapter_scope"] == "ug11_direct", redact_safe(caps)
        assert caps["model_write_enabled"] is expected_write, redact_safe(caps)
        assert caps["model_feature_mirror_adapter_available"] is True, redact_safe(caps)
        assert caps["model_feature_mirror_write_enabled"] is expected_write, redact_safe(caps)
        assert "operation.prepare_feature_mirror" in caps["available_operations"], redact_safe(caps["available_operations"])
        native = caps.get("model_native_geometry_support") or {}
        assert "operation.prepare_feature_mirror" in (native.get("prepare_operations") or []), redact_safe(native)
        mirror_cap = native.get("feature_mirror") or {}
        assert mirror_cap.get("prepare_operation") == "operation.prepare_feature_mirror", redact_safe(mirror_cap)
        assert mirror_cap.get("adapter_available") is True, redact_safe(mirror_cap)
        assert mirror_cap.get("write_enabled") is expected_write, redact_safe(mirror_cap)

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
        assert st_pre["model_feature_mirror_adapter_available"] is True
        assert st_pre["model_feature_mirror_write_enabled"] is False
        summary["model_adapter_scope"] = st_pre["model_adapter_scope"]

        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t34(caps_pre, "HUMAN_OWNED", False)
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
        assert st_post["model_feature_mirror_adapter_available"] is True
        assert st_post["model_feature_mirror_write_enabled"] is True
        caps_post = read("nx_get_capabilities")
        assert_capabilities_t34(caps_post, "AI_OWNED", True)
        assert caps_post["model_save_copy_enabled"] is True

        part0 = read("nx_inspect_part", **creds)
        assert part0["read_effects"]["is_modified_before_read"] is False
        assert part0["read_effects"]["is_modified_after_read"] is False
        initial_revision = part0["revision_id"]

        part = part0
        oracles = fixture["oracles"]
        mirrors: dict[str, dict] = {}
        features: dict[str, str] = {}
        regenerated = False
        extrude_id: str | None = None
        extrude_bbox = [300.0, 1200.0, 0.0, 320.0, 1220.0, 15.0]

        def passed(case: str, **details) -> None:
            summary["cases"].append({"case": case, "status": "PASS", **details})

        def body(key: str) -> dict:
            return body_by_id(part, fixture["bodies"][key]["body_journal_id"])

        def seed_fid(key: str) -> str:
            return by_journal(part["features"], fixture["bodies"][key]["feature_journal_id"])["journal_id"]

        def datum_id(key: str) -> str:
            return by_journal(part["features"], fixture["datums"][key]["feature_journal_id"])["journal_id"]

        def sketch_id(key: str) -> str:
            jid = fixture["sketches"][key]["sketch_journal_id"]
            return by_journal(part["sketches"], jid)["journal_id"]

        def support_safe() -> None:
            sid = sketch_id("sk_m4_safe")
            sk = inspect_sk(sid)
            assert sk["journal_id"] == sid
            assoc = sk["support_association"]
            assert assoc["support_kind"] == "FACE_SELECTOR", redact_safe(assoc)
            assert assoc["support_body_id"] == body("box_m4_safe")["journal_id"]
            for field in ("native", "selector_unique", "current_face_matches", "in_face_domain"):
                assert assoc[field] is True, (field, redact_safe(assoc))

        def unchanged(label: str) -> None:
            nonlocal part
            current = read("nx_inspect_part", **creds)
            assert current["revision_id"] == part["revision_id"], label
            assert_part_state_restored(part, current, label)
            assert current["read_effects"]["is_modified_before_read"] == part["read_effects"]["is_modified_after_read"]
            part = current

        def check_model(label: str) -> None:
            expected_bodies = len(fixture["bodies"]) + len(mirrors) + int(extrude_id is not None)
            assert len(part["bodies"]) == expected_bodies, (label, len(part["bodies"]), expected_bodies)
            assert_bystander_preserved(part, body("box_bystander")["journal_id"], label)
            support_safe()
            for fid, expected_type in features.items():
                assert by_journal(part["features"], fid)["feature_type"] == expected_type, (label, fid)
            for key, m in mirrors.items():
                bbox = m["bbox_mm"]
                vol = m["volume_mm3"]
                seed_body_key = m["seed_key"]
                if key == "offset" and regenerated:
                    bbox = oracles["t42_width55_reflected_bbox_mm"]
                    vol = oracles["t42_width55_volume_mm3"]
                    seed_rec = body(seed_body_key)
                    assert_vol_close(seed_rec["volume_mm3"], vol, f"{label}-seed-{key}", tol=0.05)
                    assert_bbox_close(body_bbox(seed_rec), oracles["t42_width55_seed_bbox_mm"], f"{label}-seed-{key}")
                rec = body_by_id(part, m["body_id"])
                assert rec["is_solid"] is True
                assert_vol_close(rec["volume_mm3"], vol, f"{label}-{key}", tol=0.05)
                assert_bbox_close(body_bbox(rec), bbox, f"{label}-{key}")
                assert len(rec["faces"]) == 6 and len(rec["edges"]) == 12
                assert all(f["face_type"] == "Planar" for f in rec["faces"]), (label, key)
                seed_feat = by_journal(part["features"], m["seed_fid"])
                assert m["feature_id"] in (seed_feat.get("child_ids") or []), (label, key, seed_feat)
                if m["datum_id"] is not None:
                    d_feat = by_journal(part["features"], m["datum_id"])
                    assert m["feature_id"] in (d_feat.get("child_ids") or []), (label, key, d_feat)
            if extrude_id is not None:
                rec = body_by_id(part, extrude_id)
                assert rec["is_solid"] is True
                assert_vol_close(rec["volume_mm3"], 6000.0, label, tol=0.05)
                assert_bbox_close(body_bbox(rec), extrude_bbox, label)

        assert len(part["bodies"]) == len(fixture["bodies"]) == 10
        for key, spec in fixture["bodies"].items():
            rec = body(key)
            assert rec["is_solid"] is True, key
            assert_bbox_close(body_bbox(rec), spec["bbox_mm"], key, tol=1e-3)
            assert_vol_close(rec["volume_mm3"], spec["expected_volume_mm3"], key, tol=0.05)
        assert len({sketch_id(k) for k in fixture["sketches"]}) == len(part["sketches"]) == 11
        check_model("g1")
        passed("1a-clean-read-and-capabilities", initial_revision=initial_revision,
               body_count=len(part["bodies"]), sketch_count=len(part["sketches"]), build=fixture["build"])

        # === Group 2: Negative rejections ===
        def reject(label: str, seed: str, expected: str, *, stale: bool = False, **plane_args) -> dict:
            oid, code, res, _, _ = operation(
                "nx_prepare_feature_mirror", label, failure=expected,
                revision_id="stale-rev-0" if stale else part["revision_id"],
                seed_feature_id=seed, **plane_args,
            )
            assert res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(res)
            unchanged(label)
            return {"probe": label, "operation_id": oid, "code": code}

        passed("2a-reject-cylinder-unite-child-datum-overlap-stale", rejections=[
            reject("cylinder", seed_fid("cyl_body"), "UNSUPPORTED_MIRROR_GEOMETRY",
                   plane_origin_mm=[60.0, 800.0, 0.0], plane_normal=[1.0, 0.0, 0.0]),
            reject("unite-seed", fixture["unite_boss_feature_id"], "UNSUPPORTED_MIRROR_SEED",
                   plane_origin_mm=[160.0, 800.0, 0.0], plane_normal=[1.0, 0.0, 0.0]),
            reject("host-with-child", seed_fid("box_unite_host"), "UNSUPPORTED_MIRROR_GEOMETRY",
                   plane_origin_mm=[160.0, 800.0, 0.0], plane_normal=[1.0, 0.0, 0.0]),
            reject("missing-datum", seed_fid("box_extrude_datum"), "FEATURE_NOT_FOUND",
                   datum_plane_id="DATUM_PLANE(999999)"),
            reject("non-datum-feature", seed_fid("box_extrude_datum"), "INVALID_DATUM_PLANE",
                   datum_plane_id=seed_fid("box_extrude_offset")),
            reject("overlap-blocker", seed_fid("box_clearance_seed"), "UNSUPPORTED_PATTERN_OVERLAP",
                   plane_origin_mm=[250.0, 800.0, 0.0], plane_normal=[1.0, 0.0, 0.0]),
            reject("overlap-self", seed_fid("box_clearance_seed"), "UNSUPPORTED_PATTERN_OVERLAP",
                   plane_origin_mm=[240.0, 800.0, 0.0], plane_normal=[1.0, 0.0, 0.0]),
            reject("stale-revision", seed_fid("box_extrude_offset"), "STALE_REVISION",
                   stale=True, plane_origin_mm=[60.0, 0.0, 0.0], plane_normal=[1.0, 0.0, 0.0]),
        ])

        def prepare(tool: str, label: str, **payload):
            oid, res, _, _ = operation(tool, label, revision_id=part["revision_id"], **payload)
            plan = res.get("plan") or res
            return oid, plan.get("plan_id") or res["plan_id"], plan

        def prepare_mirror(label: str, key: str, expected_bbox: list[float], **plane_args):
            sfid = seed_fid(key)
            oid, pid, plan = prepare("nx_prepare_feature_mirror", label, seed_feature_id=sfid, **plane_args)
            assert plan["kind"] == "create_feature_mirror" and plan["revision_id"] == part["revision_id"]
            assert plan["seed_feature_id"] == sfid
            assert_bbox_close(plan["expected_reflected_bounds_mm"], expected_bbox, f"{label}-preview-bbox", tol=1e-4)
            return oid, pid, sfid, plan

        # === Group 3: Clean preview + first commit + sibling STALE_PLAN ===
        preview_oid, _, _, preview_plan = prepare_mirror(
            "preview-bystander", "box_bystander", [70.0, 1200.0, 0.0, 100.0, 1225.0, 15.0],
            plane_origin_mm=[50.0, 1200.0, 0.0], plane_normal=[1.0, 0.0, 0.0],
        )
        assert preview_plan["plane_mode"] == "numeric"
        unchanged("preview-bystander")
        passed("3a-prepare-preview-clean", prepare_op=preview_oid, revision_id=part["revision_id"])

        sibling_prep, sibling_plan, _, _ = prepare_mirror(
            "sibling-bystander", "box_bystander", [70.0, 1200.0, 0.0, 100.0, 1225.0, 15.0],
            plane_origin_mm=[50.0, 1200.0, 0.0], plane_normal=[1.0, 0.0, 0.0],
        )

        def apply(label: str, pid: str, checks: tuple[str, ...]) -> dict:
            nonlocal part
            run = execute_and_verify(label, pid, part["revision_id"], checks)
            part = read("nx_inspect_part", **creds)
            assert part["revision_id"] == run["revision_id"], label
            return run

        def evidence(prep_oid: str, run: dict) -> dict:
            return dict(prepare_op=prep_oid, execute_op=run["execute_op"],
                        verify_op=run["verify_op"], checks=run["checks"])

        def do_mirror(
            case: str,
            mirror_key: str,
            body_key: str,
            seed_type: str,
            plane_mode: str,
            origin: list[float],
            normal: list[float],
            expected_bbox: list[float],
            datum_key: str | None = None,
        ) -> None:
            d_id = datum_id(datum_key) if datum_key else None
            plane_args = {"datum_plane_id": d_id} if d_id else {
                "plane_origin_mm": origin,
                "plane_normal": normal,
            }
            prep_oid, pid, sfid, plan = prepare_mirror(mirror_key, body_key, expected_bbox, **plane_args)
            assert plan["plane_mode"] == plane_mode
            run = apply(mirror_key, pid, CORE_MIRROR_CHECKS)
            vol = oracles["box_volume_mm3"]
            for payload in (run["exec_res"], run["ver_ev"]):
                check_mirror(payload, sfid, seed_type, plane_mode, origin, normal, d_id, vol,
                             f"{mirror_key}-{payload is run['ver_ev']}")
            res = run["exec_res"]
            fid = res["feature_id"]
            out_fid = res["output_feature_id"]
            mirrored_bid = res["body_id"]
            assert fid == run["ver_ev"]["feature_id"] and fid not in features
            assert out_fid == run["ver_ev"]["output_feature_id"] and out_fid not in features
            assert by_journal(part["features"], fid)["feature_type"] == "MIRROR_SET"
            assert by_journal(part["features"], out_fid)["feature_type"] == seed_type
            features[fid] = "MIRROR_SET"
            features[out_fid] = seed_type
            mirrors[mirror_key] = {
                "feature_id": fid,
                "output_feature_id": out_fid,
                "body_id": mirrored_bid,
                "seed_key": body_key,
                "seed_fid": sfid,
                "seed_type": seed_type,
                "datum_id": d_id,
                "bbox_mm": expected_bbox,
                "volume_mm3": vol,
            }
            check_model(mirror_key)
            passed(case, **evidence(prep_oid, run), feature_id=fid, output_feature_id=out_fid,
                   body_id=mirrored_bid, plane_mode=plane_mode, seed_feature_type=seed_type,
                   volume_mm3=body_by_id(part, mirrored_bid)["volume_mm3"],
                   bbox_mm=body_bbox(body_by_id(part, mirrored_bid)))

        do_mirror(
            "3b-numeric-offset-extrude-mirror",
            "offset", "box_extrude_offset", "EXTRUDE", "numeric",
            [60.0, 0.0, 0.0], [1.0, 0.0, 0.0], oracles["offset_reflected_bbox_mm"],
        )

        stale_op, stale_code, stale_res, _, _ = operation(
            "nx_execute_plan", "sibling-stale", plan_id=sibling_plan, failure="STALE_PLAN"
        )
        assert stale_res.get("mutation_state") in (None, "UNCHANGED")
        unchanged("sibling-stale")
        seeded_child_rej = reject(
            "seed-with-mirror-child", seed_fid("box_extrude_offset"), "UNSUPPORTED_MIRROR_SEED",
            plane_origin_mm=[-50.0, 0.0, 0.0], plane_normal=[1.0, 0.0, 0.0],
        )
        passed("3c-sibling-stale-after-mirror-commit", sibling_prepare_op=sibling_prep,
               sibling_stale_op=stale_op, sibling_stale_code=stale_code,
               seeded_child_rejection=seeded_child_rej)

        # === Group 4: Tilted plane, datum plane, and BLOCK seed mirrors ===
        do_mirror(
            "4a-numeric-tilted-extrude-mirror",
            "tilted", "box_extrude_tilted", "EXTRUDE", "numeric",
            [0.0, 300.0, 0.0], [INV_SQRT2, INV_SQRT2, 0.0], oracles["tilted_reflected_bbox_mm"],
        )
        do_mirror(
            "4b-datum-plane-extrude-mirror",
            "datum", "box_extrude_datum", "EXTRUDE", "datum",
            fixture["datums"]["datum_mirror"]["origin_mm"],
            fixture["datums"]["datum_mirror"]["normal"],
            oracles["datum_reflected_bbox_mm"],
            datum_key="datum_mirror",
        )
        do_mirror(
            "4c-numeric-block-seed-mirror",
            "block", "box_block_seed", "BLOCK", "numeric",
            [0.0, 600.0, 35.0], [0.0, 0.0, 1.0], oracles["block_reflected_bbox_mm"],
        )

        # === Group 5: Cross-feature coexistence with active mirrors ===
        sk_prep, pid, _ = prepare(
            "nx_prepare_sketch", "cross-sketch-prep", plane="XY", origin_mm=[0.0, 0.0, 0.0],
            constraint_mode="legacy_driving",
            geometries=[dict(id="cross_rect", type="rectangle", corner_mm=[300.0, 1200.0],
                             width_mm=20.0, height_mm=20.0)],
        )
        sketch = apply("cross-sketch", pid, CORE_SKETCH_CHECKS)
        check_model("cross-sketch")
        sid = by_journal(part["sketches"], sketch["exec_res"]["sketch_id"])["journal_id"]
        assert inspect_sk(sid)["journal_id"] == sid
        prep, pid, _ = prepare(
            "nx_prepare_extrude", "cross-extrude-prep", sketch_id=sid, mode="create",
            direction="positive", extent="finite", profile_output="solid",
            start_offset_mm=0.0, end_offset_mm=15.0,
        )
        extrude = apply("cross-extrude", pid, CORE_EXTRUDE_CHECKS)
        ext = extrude["exec_res"]
        extrude_id = ext["body_id"]
        assert ext["body_ids"] == [extrude_id]
        assert_bbox_close(ext["bbox_mm"], extrude_bbox, "cross-extrude")
        for payload in (ext, extrude["ver_ev"]):
            assert_vol_close(payload["volume_mm3"], 6000.0, "cross-extrude", tol=0.05)
        ext_fid = verified_extrude_id(extrude, part, features)
        features[ext_fid] = "EXTRUDE"
        check_model("cross-extrude")
        passed("5a-cross-feature-extrude-with-mirrors", sketch=evidence(sk_prep, sketch),
               extrude=evidence(prep, extrude), feature_id=ext_fid,
               body_id=extrude_id, volume_mm3=body_by_id(part, extrude_id)["volume_mm3"])

        # === Group 6: SaveCopy reopen round 1 -> T42 associative mirror regen -> SaveCopy reopen round 2 ===
        def reopen(path: Path, label: str) -> dict:
            nonlocal part
            old = dict(creds)
            save_oid, saved, _, _ = operation(
                "nx_save_copy", label, target_path=str(path), reopen=True,
                on_completed=apply_rotated_creds,
            )
            assert saved["saved"] is True and saved["reopened"] is True
            assert creds["ownership_id"] != old["ownership_id"]
            assert creds["binding_epoch"] > old["binding_epoch"]
            checks = assert_checks_verified(saved["checks"], label, SAVE_COPY_CHECKS)
            assert_capabilities_t34(read("nx_get_capabilities"), "AI_OWNED", True)
            prior = part
            part = read("nx_inspect_part", **creds)
            assert part["read_effects"]["is_modified_before_read"] is False
            assert part["read_effects"]["is_modified_after_read"] is False
            assert _num_close(strip_session_tags(prior["bodies"]),
                              strip_session_tags(part["bodies"]), 1e-3), label
            check_model(label)
            unchanged(label + "-second-read")
            return dict(save_op=save_oid, save_checks=checks, persisted_features=dict(features),
                        mirror_volumes_mm3={k: body_by_id(part, m["body_id"])["volume_mm3"] for k, m in mirrors.items()})

        save_path.parent.mkdir(parents=True, exist_ok=True)
        passed("6a-save-copy-reopen-round1", **reopen(save_path, "round1"))

        def width_dim(expected: float) -> tuple[str, str]:
            sid_offset = sketch_id("sk_extrude_offset")
            detail = inspect_sk(sid_offset)
            assert detail["journal_id"] == sid_offset
            width = fixture["sketches"]["sk_extrude_offset"]["constraints"]["width_dim"]
            dim = by_journal(detail["constraints"], width["journal_id"])
            assert dim["is_driving"] is True and abs(float(dim["value"]) - expected) < 1e-6
            return sid_offset, dim["journal_id"]

        sid_off, cid_off = width_dim(40.0)
        prep, pid, _ = prepare("nx_prepare_operation", "width-prep", sketch_id=sid_off,
                               constraint_id=cid_off, value="55", unit="mm")
        edit = apply("width", pid, SAVE_COPY_CHECKS)
        regenerated = True
        width_dim(55.0)
        check_model("width")
        offset_mirrored_body = body_by_id(part, mirrors["offset"]["body_id"])
        passed("6b-post-reopen-t42-upstream-edit", **evidence(prep, edit),
               regenerated_seed_volume_mm3=body("box_extrude_offset")["volume_mm3"],
               regenerated_mirror_volume_mm3=offset_mirrored_body["volume_mm3"],
               regenerated_mirror_bbox_mm=body_bbox(offset_mirrored_body))

        round2 = reopen(postreopen_save_path, "round2")
        width_dim(55.0)
        passed("6c-save-copy-reopen-round2", **round2,
               final_mirror_bbox_mm=body_bbox(body_by_id(part, mirrors["offset"]["body_id"])),
               extrude_volume_mm3=body_by_id(part, extrude_id)["volume_mm3"],
               bystander_volume_mm3=body("box_bystander")["volume_mm3"])
        summary["reopen_verified"] = True
        summary["verdict"] = "V5_P4_T34_LIVE_PASS"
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
    assert not summary["halted"] and summary.get("verdict") == "V5_P4_T34_LIVE_PASS"
    print("V5_P4_T34_LIVE_PASS")


if __name__ == "__main__":
    main()
