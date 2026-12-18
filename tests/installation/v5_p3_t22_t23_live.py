"""V5 P3 T22 & T23 UG11 live acceptance (Baseline + Situation 1 + Situation 2) via STDIO."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import time
import uuid

from v5_p3_t20_live import (
    McpClient, dot, find_line_by_world, local_to_world, pt_close, sketch_frame, vec_f, wait_op,
)


CHECKS = (
    "projection_geometry", "source_curves", "sketch_constraints", "sketch_frames",
    "reference_status", "non_target_geometry", "history", "bodies", "sketch_solver_status",
)
ROLLBACK_RESTORED_KEYS = {
    "active_sketch_restored", "dirty_state_restored", "object_tags_restored",
    "features_restored", "semantic_state_restored", "expressions_restored",
    "bodies_restored", "geometry_restored", "constraints_restored",
    "frames_restored", "reference_status_restored", "part_helpers_restored",
    "sources_restored", "curve_inventory_restored",
}
POS_TOL = 1e-6
GEN_TOL = 2e-3
ANG_TOL = 1e-7
INTERIOR_FRACS = (0.25, 0.5, 0.75)
REDACTED_KEYS = {"ownership_id", "new_ownership_id", "session_token", "token"}


def redact(value):
    if isinstance(value, dict):
        out = {}
        for k, v in value.items():
            kl = str(k).lower()
            if kl in REDACTED_KEYS or "token" in kl:
                out[k] = "<redacted>"
            else:
                out[k] = redact(v)
        return out
    if isinstance(value, list):
        return [redact(item) for item in value]
    return value


def vec3(v: list[float]) -> list[float]:
    vals = vec_f(v)
    assert len(vals) == 3, vals
    return vals


def vec_len(v: list[float]) -> float:
    p = vec3(v)
    return math.sqrt(sum(c * c for c in p))


def dist3(a: list[float], b: list[float]) -> float:
    pa, pb = vec3(a), vec3(b)
    return math.sqrt(sum((x - y) ** 2 for x, y in zip(pa, pb)))


def cross3(a: list[float], b: list[float]) -> list[float]:
    pa, pb = vec3(a), vec3(b)
    return [
        pa[1] * pb[2] - pa[2] * pb[1],
        pa[2] * pb[0] - pa[0] * pb[2],
        pa[0] * pb[1] - pa[1] * pb[0],
    ]


def norm3(v: list[float]) -> list[float]:
    p = vec3(v)
    length = math.sqrt(sum(c * c for c in p))
    assert length > 1e-12
    return [c / length for c in p]


def normals_parallel(a: list[float], b: list[float], tol: float = ANG_TOL) -> bool:
    return vec_len(cross3(norm3(a), norm3(b))) <= math.sin(tol)


def project_pt(pt: list[float], origin: list[float], normal: list[float], direction: list[float]) -> list[float]:
    p = vec3(pt)
    o = vec3(origin)
    n = norm3(normal)
    d = norm3(direction)
    denom = dot(d, n)
    assert abs(denom) > ANG_TOL
    t = dot([o[i] - p[i] for i in range(3)], n) / denom
    return [p[i] + t * d[i] for i in range(3)]


def sweep_rad(g: dict) -> float:
    raw = float(g["end_angle_rad"]) - float(g["start_angle_rad"])
    if abs(abs(raw) - math.tau) <= ANG_TOL:
        return math.tau
    sw = raw % math.tau
    return math.tau if abs(sw) <= ANG_TOL or abs(sw - math.tau) <= ANG_TOL else sw


def arc_point_world(curve: dict, frac: float) -> list[float]:
    c = vec3(curve["center"])
    r = float(curve["radius_mm"])
    n = norm3(curve["normal"])
    s = vec3(curve["start"])
    e = vec3(curve["end"])
    sw = sweep_rad(curve)
    u = norm3([s[i] - c[i] for i in range(3)])
    v = norm3(cross3(n, u))
    end_check = [c[i] + r * (math.cos(sw) * u[i] + math.sin(sw) * v[i]) for i in range(3)]
    assert pt_close(end_check, e, POS_TOL), (curve, end_check, e)
    ang = sw * frac
    return [c[i] + r * (math.cos(ang) * u[i] + math.sin(ang) * v[i]) for i in range(3)]


def geom_map(sk: dict) -> dict[str, dict]:
    items = {g["journal_id"]: g for g in sk["geometry"]}
    assert len(items) == len(sk["geometry"])
    return items


def _strip_jid(d: dict) -> dict:
    return {k: v for k, v in d.items() if k != "journal_id"}


def _num_close(a, b, tol: float = 1e-4) -> bool:
    if isinstance(a, (int, float)) and isinstance(b, (int, float)):
        return abs(float(a) - float(b)) <= tol
    if isinstance(a, str) and isinstance(b, str):
        if a == b:
            return True
        try:
            return abs(float(a) - float(b)) <= tol
        except ValueError:
            return False
    if isinstance(a, list) and isinstance(b, list):
        return len(a) == len(b) and all(_num_close(x, y, tol) for x, y in zip(a, b))
    if isinstance(a, dict) and isinstance(b, dict):
        return set(a) == set(b) and all(_num_close(a[k], b[k], tol) for k in a)
    return a == b


def curve_same(a: dict, b: dict) -> bool:
    if a["kind"] != b["kind"] or a.get("reference_status") != b.get("reference_status"):
        return False
    if a["kind"] == "LINE":
        fwd = pt_close(a["start"], b["start"], POS_TOL) and pt_close(a["end"], b["end"], POS_TOL)
        rev = pt_close(a["start"], b["end"], POS_TOL) and pt_close(a["end"], b["start"], POS_TOL)
        return fwd or rev
    if a["kind"] == "ARC":
        if (not pt_close(a["center"], b["center"], POS_TOL)
                or abs(float(a["radius_mm"]) - float(b["radius_mm"])) > POS_TOL
                or abs(sweep_rad(a) - sweep_rad(b)) > ANG_TOL
                or not normals_parallel(a["normal"], b["normal"])):
            return False
        if abs(sweep_rad(a) - math.tau) <= ANG_TOL:
            return True
        fwd = (
            pt_close(a["start"], b["start"], POS_TOL)
            and pt_close(a["end"], b["end"], POS_TOL)
            and all(pt_close(arc_point_world(a, f), arc_point_world(b, f), POS_TOL) for f in INTERIOR_FRACS)
        )
        rev = (
            pt_close(a["start"], b["end"], POS_TOL)
            and pt_close(a["end"], b["start"], POS_TOL)
            and all(pt_close(arc_point_world(a, f), arc_point_world(b, 1.0 - f), POS_TOL) for f in INTERIOR_FRACS)
        )
        return fwd or rev
    if a["kind"] in {"ELLIPSE", "ELLIPTICAL_ARC"}:
        if (not pt_close(a["center"], b["center"], 1e-4)
                or abs(float(a["major_radius_mm"]) - float(b["major_radius_mm"])) > 1e-4
                or abs(float(a["minor_radius_mm"]) - float(b["minor_radius_mm"])) > 1e-4
                or not normals_parallel(a["normal"], b["normal"], 1e-4)
                or not normals_parallel(a["major_axis_direction"], b["major_axis_direction"], 1e-4)):
            return False
        if a["kind"] == "ELLIPSE":
            return True
        if abs(sweep_rad(a) - sweep_rad(b)) > 1e-4:
            return False
        fwd = pt_close(a["start"], b["start"], 1e-4) and pt_close(a["end"], b["end"], 1e-4)
        rev = pt_close(a["start"], b["end"], 1e-4) and pt_close(a["end"], b["start"], 1e-4)
        return fwd or rev
    if a["kind"] == "SPLINE":
        na, nb = a.get("nurbs_definition") or {}, b.get("nurbs_definition") or {}
        return _num_close(na, nb, 1e-4)
    return _num_close(_strip_jid(a), _strip_jid(b), 1e-4)


def diff_existing(before: dict, after: dict) -> set[str]:
    old, new = geom_map(before), geom_map(after)
    bf, af = sketch_frame(before), sketch_frame(after)
    for key in ("origin_mm", "x_axis_world", "y_axis_world", "normal_world"):
        assert pt_close(bf[key], af[key], POS_TOL), (key, bf[key], af[key])
    remaining = set(new)
    for jid, geom in old.items():
        hits = [k for k in remaining if curve_same(new[k], geom)]
        assert len(hits) >= 1, (jid, geom["kind"], hits)
        # Prefer exact JID when multiple overlapping curves exist.
        chosen = jid if jid in hits else hits[0]
        remaining.remove(chosen)
    return remaining


def oracle_expected_for_sketch_curve(curve: dict, target_frame: dict, direction: list[float]) -> dict:
    o = target_frame["origin_mm"]
    n = norm3(target_frame["normal_world"])
    if curve["kind"] == "LINE":
        s = project_pt(curve["start"], o, n, direction)
        e = project_pt(curve["end"], o, n, direction)
        return {"output_type": "Line", "start_world_mm": s, "end_world_mm": e, "length_mm": dist3(s, e)}
    assert curve["kind"] == "ARC"
    c = project_pt(curve["center"], o, n, direction)
    s = project_pt(curve["start"], o, n, direction)
    e = project_pt(curve["end"], o, n, direction)
    sw = sweep_rad(curve)
    periodic = abs(sw - math.tau) <= ANG_TOL
    interior = [] if periodic else [project_pt(arc_point_world(curve, f), o, n, direction) for f in INTERIOR_FRACS]
    return {
        "output_type": "Arc",
        "center_world_mm": c,
        "start_world_mm": s,
        "end_world_mm": e,
        "normal_world": n,
        "radius_mm": float(curve["radius_mm"]),
        "sweep_rad": sw,
        "periodic": periodic,
        "interior_world_mm": interior,
    }


def matches_expected_geom(actual_curve: dict, exp: dict) -> bool:
    if exp["output_type"] == "Line":
        if actual_curve["kind"] != "LINE":
            return False
        fwd = pt_close(actual_curve["start"], exp["start_world_mm"], POS_TOL) and pt_close(actual_curve["end"], exp["end_world_mm"], POS_TOL)
        rev = pt_close(actual_curve["start"], exp["end_world_mm"], POS_TOL) and pt_close(actual_curve["end"], exp["start_world_mm"], POS_TOL)
        return fwd or rev
    if actual_curve["kind"] != "ARC":
        return False
    if (not pt_close(actual_curve["center"], exp["center_world_mm"], POS_TOL)
            or abs(float(actual_curve["radius_mm"]) - float(exp["radius_mm"])) > POS_TOL
            or abs(sweep_rad(actual_curve) - float(exp["sweep_rad"])) > ANG_TOL
            or not normals_parallel(actual_curve["normal"], exp["normal_world"])):
        return False
    if exp["periodic"]:
        return abs(sweep_rad(actual_curve) - math.tau) <= ANG_TOL
    fwd = (
        pt_close(actual_curve["start"], exp["start_world_mm"], POS_TOL)
        and pt_close(actual_curve["end"], exp["end_world_mm"], POS_TOL)
        and all(
            pt_close(arc_point_world(actual_curve, f), exp["interior_world_mm"][i], POS_TOL)
            for i, f in enumerate(INTERIOR_FRACS)
        )
    )
    rev = (
        pt_close(actual_curve["start"], exp["end_world_mm"], POS_TOL)
        and pt_close(actual_curve["end"], exp["start_world_mm"], POS_TOL)
        and all(
            pt_close(arc_point_world(actual_curve, 1.0 - f), exp["interior_world_mm"][i], POS_TOL)
            for i, f in enumerate(INTERIOR_FRACS)
        )
    )
    return fwd or rev


def verify_preview_matches_oracle(plan: dict, expected_by_id: dict[str, dict], direction: list[float], associative: bool) -> None:
    assert plan["kind"] == "edit_sketch_projection"
    assert plan["associative"] is associative
    preview = plan["preview"]
    assert preview["preview_type"] == "orthogonal_projection_to_sketch_plane"
    assert pt_close(preview["direction_xyz_normalized"], norm3(direction), ANG_TOL)
    items = preview["expected_output_geometry"]
    assert len(items) == len(expected_by_id) == preview["native_output_count"]
    source_ids = [item["source_id"] for item in items]
    assert len(source_ids) == len(set(source_ids)), source_ids
    assert set(source_ids) == set(expected_by_id), (source_ids, list(expected_by_id))
    for item in items:
        exp = expected_by_id[item["source_id"]]
        assert item["output_type"] == exp["output_type"]
        if exp["output_type"] == "Line":
            fwd = pt_close(item["start_world_mm"], exp["start_world_mm"], POS_TOL) and pt_close(item["end_world_mm"], exp["end_world_mm"], POS_TOL)
            rev = pt_close(item["start_world_mm"], exp["end_world_mm"], POS_TOL) and pt_close(item["end_world_mm"], exp["start_world_mm"], POS_TOL)
            assert fwd or rev, (item, exp)
            assert abs(float(item["length_mm"]) - exp["length_mm"]) <= POS_TOL
        else:
            assert pt_close(item["center_world_mm"], exp["center_world_mm"], POS_TOL)
            assert abs(float(item["radius_mm"]) - exp["radius_mm"]) <= POS_TOL
            assert abs(float(item["sweep_rad"]) - exp["sweep_rad"]) <= ANG_TOL
            assert bool(item["periodic"]) is bool(exp["periodic"])
            if not exp["periodic"]:
                fwd = pt_close(item["start_world_mm"], exp["start_world_mm"], POS_TOL) and pt_close(item["end_world_mm"], exp["end_world_mm"], POS_TOL)
                rev = pt_close(item["start_world_mm"], exp["end_world_mm"], POS_TOL) and pt_close(item["end_world_mm"], exp["start_world_mm"], POS_TOL)
                assert fwd or rev, (item, exp)


def check_projection_output(
    before_sk: dict,
    after_sk: dict,
    expected_list: list[dict] | None,
    associative: bool,
    result: dict,
    verification: dict,
    *,
    min_outputs: int | None = None,
) -> dict:
    assert verification["verified"] is True
    checks = verification["checks"]
    assert all(checks[name]["status"] == "VERIFIED" for name in CHECKS), {k: v.get("status") for k, v in checks.items()}
    rel = checks["reference_status"]["detail"]["native_relation"]
    assert rel["associative"] is associative and rel["verified"] is True
    if associative:
        assert rel["new_feature_count"] == 1
        assert rel["projection_feature_tag"]
        assert rel["associativity"] is True
        assert rel["project_as_dumb_fixed_curves"] is False
        assert rel["section_sources_match"] is True
        assert rel["section_output_geometry_matches_sources"] is True
    else:
        assert rel["new_feature_count"] == 0
        assert rel["projection_feature_tag"] is None

    remaining = diff_existing(before_sk, after_sk)
    receipt_ids = result["output_curve_ids"]
    assert len(receipt_ids) == len(set(receipt_ids)), receipt_ids
    assert remaining == set(receipt_ids), (remaining, receipt_ids)
    after_map = geom_map(after_sk)
    for jid in remaining:
        assert after_map[jid]["reference_status"] == "Active"
    if expected_list is not None:
        assert len(remaining) == len(expected_list), (len(remaining), len(expected_list))
        unmatched = list(remaining)
        for exp in expected_list:
            hits = [jid for jid in unmatched if matches_expected_geom(after_map[jid], exp)]
            assert len(hits) == 1, (exp, hits, [after_map[j] for j in unmatched])
            unmatched.remove(hits[0])
        assert not unmatched
    else:
        assert min_outputs is not None and len(remaining) >= min_outputs
    return {
        "outputs": len(remaining),
        "output_types": sorted(result.get("output_curve_types") or []),
        "associative": associative,
        "new_feature_count": rel["new_feature_count"],
        "checks": {name: checks[name]["status"] for name in CHECKS},
    }


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--mcp-json", required=True)
    parser.add_argument("--part", required=True)
    parser.add_argument("--save-part", required=True)
    parser.add_argument("--evidence-dir", required=True)
    parser.add_argument("--bootstrap-only", action="store_true")
    parser.add_argument("--pid", type=int)
    parser.add_argument("--session-epoch")
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError("T22/T23 acceptance requires Python assertions enabled")

    ev_dir = Path(args.evidence_dir)
    ev_dir.mkdir(parents=True, exist_ok=True)
    save_path = Path(args.save_part)
    postreopen_save_path = save_path.with_name(save_path.stem.replace("-final", "") + "-postreopen" + save_path.suffix)
    assert not save_path.exists(), f"save-part already exists: {save_path}"
    assert not postreopen_save_path.exists(), f"postreopen save-part already exists: {postreopen_save_path}"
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

    def check_safe_bridge(label: str, oid: str) -> None:
        st = read("nx_bridge_status")
        if st["writes_halted"] or st["active_operations"]:
            summary["halted"] = True
            raise RuntimeError(("Unsafe bridge state", label, oid))

    def probe_prepare_projection(label: str, *, revision_id: str, sketch_id: str, source_curve_ids: list[str],
                                 direction_xyz: list[float], associative: bool) -> tuple[str, dict | None, str | None]:
        oid = f"v5p3t23-{label}-{uuid.uuid4().hex[:10]}"
        summary["in_flight"] = oid
        err, body = client.call(
            "nx_prepare_sketch_projection",
            dict(creds, operation_id=oid, revision_id=revision_id, sketch_id=sketch_id,
                 source_curve_ids=source_curve_ids, direction_xyz=direction_xyz, associative=associative),
        )
        if body.get("state") in {"QUEUED", "RUNNING"}:
            body = wait_op(client, oid)
        record = body.get("operation") or body
        res = record.get("result") or {}
        code = (body.get("error") or record.get("error") or {}).get("code")
        if (body.get("outcome_unknown") or body.get("state") in {"UNKNOWN", "UNKNOWN_FROZEN"}
                or record.get("writes_halted") or res.get("writes_halted")
                or body.get("state") not in {"SUCCEEDED", "FAILED"}):
            summary["unknown_detail"] = {"label": label, "oid": oid, "state": body.get("state"), "code": code}
            raise RuntimeError(("Unexpected probe outcome", label, oid, body.get("state"), code))
        del summary["in_flight"]
        check_safe_bridge(label, oid)
        if not err and body.get("state") == "SUCCEEDED":
            return oid, res, None
        return oid, None, code

    def operation(name: str, label: str, *, failure: str | None = None, **fields):
        oid = f"v5p3t23-{label}-{uuid.uuid4().hex[:12]}"
        summary["in_flight"] = oid
        err, body = client.call(name, dict(creds, operation_id=oid, **fields))
        if body.get("state") in {"QUEUED", "RUNNING"}:
            body = wait_op(client, oid)
        record = body.get("operation") or body
        res = record.get("result") or {}
        code = (body.get("error") or record.get("error") or {}).get("code")
        if (body.get("outcome_unknown") or body.get("state") in {"UNKNOWN", "UNKNOWN_FROZEN"}
                or record.get("writes_halted") or res.get("writes_halted")
                or (body.get("state") not in {"SUCCEEDED", "FAILED"} and not (err and code == failure))):
            summary["unknown_detail"] = {"label": label, "oid": oid, "state": body.get("state"), "code": code}
            raise RuntimeError(("Check original operation before further writes", label, oid, code))
        del summary["in_flight"]
        check_safe_bridge(label, oid)
        if failure:
            assert err or body.get("state") == "FAILED", (label, body.get("state"))
            if failure in {"ROLLED_BACK", "ROLLED_BACK_NATIVE"}:
                assert res.get("mutation_state") == "ROLLED_BACK", (label, code, res.get("mutation_state"), res)
                ev = res["evidence"]
                rollback = ev["rollback"]
                summary.setdefault("rollbacks", {})[label] = rollback
                assert rollback["native_operation_called"] and rollback["undo_to_mark_succeeded"]
                restored_keys = {k for k in rollback if k.endswith("_restored")}
                assert restored_keys == ROLLBACK_RESTORED_KEYS, (restored_keys, ROLLBACK_RESTORED_KEYS)
                assert all(rollback[k] is True for k in ROLLBACK_RESTORED_KEYS), rollback
                if failure == "ROLLED_BACK":
                    assert code == "PROJECTION_VERIFY_FAILED", (label, code)
                    assert ev["failed_postcondition"]["checks"]["bodies"]["status"] == "MISMATCH"
                else:
                    assert code == "NATIVE_PROJECTION_FAILED", (label, code)
                    assert rollback["exception_type"] == "NXOpen.NXException", rollback
            else:
                assert code == failure, (label, code, failure, body)
            return oid, code
        if err or body.get("state") != "SUCCEEDED":
            ev = res.get("evidence") or {}
            failed_checks = ev.get("failed_postcondition", {}).get("checks") or ev.get("checks") or {}
            summary["failure"] = {
                "label": label,
                "code": code,
                "mutation_state": res.get("mutation_state"),
                "message": (body.get("error") or record.get("error") or {}).get("message"),
                "rollback": ev.get("rollback"),
                "checks": failed_checks,
            }
            raise AssertionError((label, code, res.get("mutation_state"), {k: v.get("status") for k, v in failed_checks.items()}))
        if name == "nx_edit_sketch_projection":
            assert body["success"] and body["verified"]
        return oid, res

    def create(name: str, label: str, **request) -> dict:
        _, prep = operation(name, "prep-" + label, revision_id=revision, **request)
        pid = prep["plan"].get("plan_id") or prep["plan_id"]
        oid, res = operation("nx_execute_plan", "exec-" + label, plan_id=pid)
        _, ver = operation("nx_verify_part", "verify-" + label, execute_operation_id=oid)
        assert ver["verified"], (label, ver)
        return res

    try:
        client.initialize()
        if args.bootstrap_only:
            for _ in range(20):
                ready = read("nx_ensure_ready")
                if ready.get("ready"):
                    st = read("nx_bridge_status")
                    ident = {k: st[k] for k in ("pid", "session_epoch", "load_instance_id", "ownership_state", "model_adapter_scope")}
                    (ev_dir / "bridge-identity.json").write_text(json.dumps(ident, indent=2), encoding="utf-8")
                    return
                assert ready.get("state") == "STARTING", ready.get("state")
                time.sleep(1.5)
            raise RuntimeError("nx_ensure_ready timed out")

        st = read("nx_bridge_status")
        assert st["pid"] == args.pid and st["session_epoch"] == args.session_epoch
        assert st["model_sketch_projection_adapter_available"] and not st["model_sketch_projection_write_enabled"]
        pre_caps = read("nx_get_capabilities")
        assert pre_caps["model_sketch_projection_adapter_available"] and not pre_caps["model_sketch_projection_write_enabled"]

        takeover = read(
            "nx_takeover",
            expected_pid=args.pid,
            expected_session_epoch=args.session_epoch,
            expected_part_path=args.part,
            artifact_scope="saved_independent_copy",
            authorize=True,
        )
        creds = {k: takeover[k] for k in ("ownership_id", "binding_epoch")}
        caps = read("nx_get_capabilities")
        assert caps["model_write_enabled"] and caps["model_sketch_projection_write_enabled"]
        assert {"operation.prepare_sketch_projection", "operation.edit_sketch_projection"} <= set(caps["available_operations"])
        assert "sketch_projection" in caps["model_native_geometry_support"]

        part0 = read("nx_inspect_part", **creds)
        assert "curve_ids" in part0
        assert all("edge_ids" in b for b in part0["bodies"])
        revision = part0["revision_id"]

        faces = read("nx_query_faces", **creds, revision_id=revision, selector="all_planar")
        inclined_face, = [f for f in faces["candidates"] if abs(f["normal_world"][0]) > 0.1 and abs(f["normal_world"][2]) > 0.1]
        inc_n = norm3(inclined_face["normal_world"])
        cos_tilt = abs(dot([0., 0., 1.], inc_n))
        maj_on_slope = norm3(cross3([0., 0., 1.], inc_n))
        foreshorten_xy = norm3(cross3([0., 0., 1.], maj_on_slope))
        ell_to_circ_rot_deg = math.degrees(math.atan2(foreshorten_xy[1], foreshorten_xy[0])) % 360.0

        # 1. Create source sketches & solid bodies covering Baseline + Situation 1 + Situation 2.
        res = create(
            "nx_prepare_sketch", "src-xy", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only",
            geometries=[
                {"id": "ln1", "type": "line", "start_mm": [2., 2.], "end_mm": [10., 6.]},
                {"id": "ln2", "type": "line", "start_mm": [14., 2.], "end_mm": [22., 4.]},
                {"id": "arc1", "type": "arc", "center_mm": [0., 16.], "radius_mm": 4., "start_angle_deg": 300., "sweep_deg": 120.},
                {"id": "arc180", "type": "arc", "center_mm": [-16., 4.], "radius_mm": 3., "start_angle_deg": 270., "sweep_deg": 180.},
                {"id": "arc_neg", "type": "arc", "center_mm": [-26., 4.], "radius_mm": 3.5, "start_angle_deg": 60., "sweep_deg": -120.},
                {"id": "ell1", "type": "ellipse", "center_mm": [-16., 16.], "major_radius_mm": 5., "minor_radius_mm": 3., "rotation_deg": 20.},
                {"id": "earc1", "type": "elliptical_arc", "center_mm": [-30., 16.], "major_radius_mm": 6., "minor_radius_mm": 3.5,
                 "rotation_deg": 15., "start_angle_deg": 20., "sweep_deg": 150.},
                {"id": "ell_to_circ", "type": "ellipse", "center_mm": [-45., 0.],
                 "major_radius_mm": 5.0 / cos_tilt, "minor_radius_mm": 5.0, "rotation_deg": ell_to_circ_rot_deg},
                {"id": "spl1", "type": "spline", "interpolation_points_mm": [[0., -10.], [5., -7.], [10., -13.], [15., -9.]],
                 "degree": 3, "endpoint_condition": "unconstrained"},
            ],
        )
        src_xy_id, revision = res["sketch_id"], res["revision_id"]

        res = create(
            "nx_prepare_sketch", "src-xy2", plane="XY", origin_mm=[0., 0., 10.], constraint_mode="geometry_only",
            geometries=[{"id": "ln3", "type": "line", "start_mm": [-10., -20.], "end_mm": [-2., -16.]}],
        )
        src_xy2_id, revision = res["sketch_id"], res["revision_id"]

        # XZ sketch strictly perpendicular (90 deg) to XY for edge-on circle/arc/ellipse execution (incl. folded arc & apex elliptical arc).
        res = create(
            "nx_prepare_sketch", "src-xz", plane="XZ", origin_mm=[0., 0., 10.], constraint_mode="geometry_only",
            geometries=[
                {"id": "xz_cir", "type": "circle", "center_mm": [0., 0.], "diameter_mm": 8.},
                {"id": "xz_arc_fold", "type": "arc", "center_mm": [20., 0.], "radius_mm": 4., "start_angle_deg": 30., "sweep_deg": 180.},
                {"id": "xz_arc_mono", "type": "arc", "center_mm": [-20., 0.], "radius_mm": 4., "start_angle_deg": 20., "sweep_deg": 50.},
                {"id": "xz_ell", "type": "ellipse", "center_mm": [40., 0.], "major_radius_mm": 5., "minor_radius_mm": 2., "rotation_deg": 25.},
                {"id": "xz_earc_apex", "type": "elliptical_arc", "center_mm": [-60., 0.], "major_radius_mm": 20., "minor_radius_mm": 8.,
                 "rotation_deg": 0., "start_angle_deg": 358., "sweep_deg": 170.},
            ],
        )
        src_xz_id, revision = res["sketch_id"], res["revision_id"]

        res = create(
            "nx_prepare_sketch", "src-circle", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="legacy_driving",
            geometries=[{"id": "cir1", "type": "circle", "center_mm": [20., 18.], "diameter_mm": 6.}],
        )
        src_cir_id, revision = res["sketch_id"], res["revision_id"]

        res = create(
            "nx_prepare_sketch", "cyl-sk", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only",
            geometries=[{"id": "cylc", "type": "circle", "center_mm": [45., 10.], "diameter_mm": 10.}],
        )
        cyl_sk_id, revision = res["sketch_id"], res["revision_id"]
        res = create("nx_prepare_extrude", "cyl-ext", sketch_id=cyl_sk_id, mode="create", direction="positive", extent="finite", depth_mm=8.)
        cyl_body_id, revision = res["body_id"], res["revision_id"]

        res = create(
            "nx_prepare_sketch", "box-sk", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only",
            geometries=[{"id": "boxr", "type": "rectangle", "corner_mm": [40., -20.], "width_mm": 10., "height_mm": 6.}],
        )
        box_sk_id, revision = res["sketch_id"], res["revision_id"]
        res = create("nx_prepare_extrude", "box-ext", sketch_id=box_sk_id, mode="create", direction="positive", extent="finite", depth_mm=7.)
        box_body_id, revision = res["body_id"], res["revision_id"]

        # D-shape body (180-deg trimmed circular solid edge)
        res = create(
            "nx_prepare_sketch", "d-sk", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only",
            geometries=[
                {"id": "d_arc", "type": "arc", "center_mm": [45., -40.], "radius_mm": 5., "start_angle_deg": 270., "sweep_deg": 180.},
                {"id": "d_line", "type": "line", "start_mm": [45., -35.], "end_mm": [45., -45.]},
            ],
        )
        d_sk_id, revision = res["sketch_id"], res["revision_id"]
        res = create("nx_prepare_extrude", "d-ext", sketch_id=d_sk_id, mode="create", direction="positive", extent="finite", depth_mm=6.)
        d_body_id, revision = res["body_id"], res["revision_id"]

        # Rounded-corner body (90-deg fillet trimmed circular solid edge)
        res = create(
            "nx_prepare_sketch", "fillet-sk", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only",
            geometries=[
                {"id": "f1", "type": "line", "start_mm": [60., -45.], "end_mm": [72., -45.]},
                {"id": "f2", "type": "line", "start_mm": [72., -45.], "end_mm": [72., -38.]},
                {"id": "f_arc", "type": "arc", "center_mm": [69., -38.], "radius_mm": 3., "start_angle_deg": 0., "sweep_deg": 90.},
                {"id": "f3", "type": "line", "start_mm": [69., -35.], "end_mm": [60., -35.]},
                {"id": "f4", "type": "line", "start_mm": [60., -35.], "end_mm": [60., -45.]},
            ],
        )
        fillet_sk_id, revision = res["sketch_id"], res["revision_id"]
        res = create("nx_prepare_extrude", "fillet-ext", sketch_id=fillet_sk_id, mode="create", direction="positive", extent="finite", depth_mm=6.)
        fillet_body_id, revision = res["body_id"], res["revision_id"]

        # Elliptic cylinder body (Elliptical solid edge)
        res = create(
            "nx_prepare_sketch", "ell-sk", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only",
            geometries=[{"id": "ell_solid", "type": "ellipse", "center_mm": [70., 10.], "major_radius_mm": 6., "minor_radius_mm": 3.5, "rotation_deg": 30.}],
        )
        ell_sk_id, revision = res["sketch_id"], res["revision_id"]
        res = create("nx_prepare_extrude", "ell-ext", sketch_id=ell_sk_id, mode="create", direction="positive", extent="finite", depth_mm=6.)
        ell_body_id, revision = res["body_id"], res["revision_id"]

        # Extruded spline body (Spline solid edge)
        res = create(
            "nx_prepare_sketch", "spl-sk", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only",
            geometries=[
                {"id": "sp_curve", "type": "spline", "interpolation_points_mm": [[60., -15.], [65., -10.], [70., -12.], [75., -15.]],
                 "degree": 3, "endpoint_condition": "unconstrained"},
                {"id": "sp_close", "type": "line", "start_mm": [75., -15.], "end_mm": [60., -15.]},
            ],
        )
        spl_sk_id, revision = res["sketch_id"], res["revision_id"]
        res = create("nx_prepare_extrude", "spl-ext", sketch_id=spl_sk_id, mode="create", direction="positive", extent="finite", depth_mm=6.)
        spl_body_id, revision = res["body_id"], res["revision_id"]

        # Target XY sketches: tgt_xy (main), tgt_xy_gen (Situation 2 XY), tgt_nonassoc (constrained non-downstream)
        res = create(
            "nx_prepare_sketch", "tgt-xy", plane="XY", origin_mm=[0., 0., 22.], constraint_mode="geometry_only",
            geometries=[{"id": "base", "type": "line", "start_mm": [-30., -10.], "end_mm": [-20., -10.]}],
        )
        tgt_xy_id, revision = res["sketch_id"], res["revision_id"]

        res = create(
            "nx_prepare_sketch", "tgt-xy-gen", plane="XY", origin_mm=[0., 0., 25.], constraint_mode="geometry_only",
            geometries=[],
        )
        tgt_xy_gen_id, revision = res["sketch_id"], res["revision_id"]

        res = create(
            "nx_prepare_sketch", "tgt-nonassoc", plane="XY", origin_mm=[0., 0., 28.], constraint_mode="legacy_driving",
            geometries=[{"id": "na_ref", "type": "circle", "center_mm": [-25., -20.], "diameter_mm": 8.}],
        )
        tgt_nonassoc_id, revision = res["sketch_id"], res["revision_id"]

        # 3D inclined parallel datum + source sketch + target face sketch.
        res = create(
            "nx_prepare_datum_plane", "slope-datum",
            support_face_id=inclined_face["face_journal_id"],
            support_face_tag=inclined_face["face_tag"],
            distance_mm=10.,
        )
        slope_datum_id, revision = res["feature_id"], res["revision_id"]

        res = create(
            "nx_prepare_sketch", "src-slope",
            support_datum_plane_id=slope_datum_id, x_axis=[0., 1., 0.], constraint_mode="geometry_only",
            geometries=[
                {"id": "sl1", "type": "line", "start_mm": [0., 0.], "end_mm": [7., 3.]},
                {"id": "sl2", "type": "line", "start_mm": [-6., -2.], "end_mm": [-1., -6.]},
                {"id": "sa1", "type": "arc", "center_mm": [0., 10.], "radius_mm": 3.5, "start_angle_deg": 310., "sweep_deg": 100.},
                {"id": "sc1", "type": "circle", "center_mm": [9., 9.], "diameter_mm": 5.},
            ],
        )
        src_slope_id, revision = res["sketch_id"], res["revision_id"]

        res = create(
            "nx_prepare_sketch", "tgt-slope",
            support_face_id=inclined_face["face_journal_id"],
            support_face_tag=inclined_face["face_tag"],
            origin_mm=inclined_face["centroid_mm"],
            x_axis=[0., 1., 0.],
            constraint_mode="geometry_only",
            geometries=[{"id": "sbase", "type": "line", "start_mm": [20., 0.], "end_mm": [25., 0.]}],
        )
        tgt_slope_id, revision = res["sketch_id"], res["revision_id"]

        # Inspect bodies and sources.
        part = read("nx_inspect_part", **creds)
        assert part["revision_id"] == revision
        cyl_body, = [b for b in part["bodies"] if b["journal_id"] == cyl_body_id]
        box_body, = [b for b in part["bodies"] if b["journal_id"] == box_body_id]
        d_body, = [b for b in part["bodies"] if b["journal_id"] == d_body_id]
        fillet_body, = [b for b in part["bodies"] if b["journal_id"] == fillet_body_id]
        ell_body, = [b for b in part["bodies"] if b["journal_id"] == ell_body_id]
        spl_body, = [b for b in part["bodies"] if b["journal_id"] == spl_body_id]

        cyl_edge_id = [e["journal_id"] for e in cyl_body["edges"] if e["edge_type"] == "Circular"][0]
        d_arc_edge_id = [e["journal_id"] for e in d_body["edges"] if e["edge_type"] == "Circular"][0]
        fillet_arc_edge_id = [e["journal_id"] for e in fillet_body["edges"] if e["edge_type"] == "Circular"][0]
        ell_solid_edge_id = [e["journal_id"] for e in ell_body["edges"] if e["edge_type"] == "Elliptical"][0]
        spl_solid_edge_id = [e["journal_id"] for e in spl_body["edges"] if e["edge_type"] == "Spline"][0]

        # Independently classify all 12 box linear edges: 8 horizontal (2 per side) + 4 vertical (DEGENERATE_PROJECTION).
        expected_box_sides = [
            ([40., -20., 22.], [50., -20., 22.]),
            ([50., -20., 22.], [50., -14., 22.]),
            ([50., -14., 22.], [40., -14., 22.]),
            ([40., -14., 22.], [40., -20., 22.]),
        ]
        box_linear_edges = [e for e in box_body["edges"] if e["edge_type"] == "Linear"]
        assert len(box_linear_edges) == 12
        horiz_matches: list[tuple[str, dict]] = []
        vert_edges: list[str] = []
        side_counts = [0, 0, 0, 0]
        for idx, edge_rec in enumerate(box_linear_edges):
            eid = edge_rec["journal_id"]
            _, prep_res, err_code = probe_prepare_projection(
                f"probe-box-{idx}", revision_id=revision, sketch_id=tgt_xy_id,
                source_curve_ids=[eid], direction_xyz=[0., 0., 1.], associative=False,
            )
            if prep_res is not None:
                out_geom, = prep_res["plan"]["preview"]["expected_output_geometry"]
                matched_side = -1
                for side_i, (sa, sb) in enumerate(expected_box_sides):
                    if (pt_close(out_geom["start_world_mm"], sa, POS_TOL) and pt_close(out_geom["end_world_mm"], sb, POS_TOL)) or (
                        pt_close(out_geom["start_world_mm"], sb, POS_TOL) and pt_close(out_geom["end_world_mm"], sa, POS_TOL)
                    ):
                        matched_side = side_i
                        break
                assert matched_side >= 0, (eid, out_geom)
                side_counts[matched_side] += 1
                sa, sb = expected_box_sides[matched_side]
                horiz_matches.append((eid, {"output_type": "Line", "start_world_mm": sa, "end_world_mm": sb, "length_mm": dist3(sa, sb)}))
            else:
                assert err_code == "DEGENERATE_PROJECTION", (eid, err_code)
                vert_edges.append(eid)
        assert len(horiz_matches) == 8 and len(vert_edges) == 4 and side_counts == [2, 2, 2, 2]
        horiz_edge_id, horiz_expected = horiz_matches[0]
        vert_edge_id = vert_edges[0]

        src_xy = inspect_sk(src_xy_id)
        src_xy_f = sketch_frame(src_xy)
        ln1 = find_line_by_world(src_xy["geometry"], local_to_world((2., 2.), src_xy_f), local_to_world((10., 6.), src_xy_f))
        arc1, = [g for g in src_xy["geometry"] if g["kind"] == "ARC" and pt_close(g["center"], [0., 16., 0.], POS_TOL)]
        arc180, = [g for g in src_xy["geometry"] if g["kind"] == "ARC" and pt_close(g["center"], [-16., 4., 0.], POS_TOL)]
        arc_neg, = [g for g in src_xy["geometry"] if g["kind"] == "ARC" and pt_close(g["center"], [-26., 4., 0.], POS_TOL)]
        ell1, = [g for g in src_xy["geometry"] if g["kind"] == "ELLIPSE" and pt_close(g["center"], [-16., 16., 0.], POS_TOL)]
        ell_to_circ, = [g for g in src_xy["geometry"] if g["kind"] == "ELLIPSE" and pt_close(g["center"], [-45., 0., 0.], POS_TOL)]
        earc1, = [g for g in src_xy["geometry"] if g["kind"] == "ELLIPTICAL_ARC"]
        spl1, = [g for g in src_xy["geometry"] if g["kind"] == "SPLINE"]
        src_cir = inspect_sk(src_cir_id)
        cir1, = [g for g in src_cir["geometry"] if g["kind"] == "ARC"]
        tgt_xy_before = inspect_sk(tgt_xy_id)
        tgt_xy_f = sketch_frame(tgt_xy_before)
        tgt_xy_base, = tgt_xy_before["geometry"]

        # === T22/T23-1 (Baseline + Situation 1): Prepare, Execute & Verify mixed XY + 180-deg D-edge + 90-deg Fillet edge ===
        mixed_ids = [
            ln1["journal_id"], arc1["journal_id"], arc180["journal_id"], arc_neg["journal_id"],
            cir1["journal_id"], horiz_edge_id, cyl_edge_id, d_arc_edge_id, fillet_arc_edge_id,
        ]
        t22_oid, prep_assoc = operation(
            "nx_prepare_sketch_projection", "t22-xy-assoc-sit1",
            revision_id=revision, sketch_id=tgt_xy_id, source_curve_ids=mixed_ids,
            direction_xyz=[0., 0., 5.], associative=True,
        )
        plan_assoc = prep_assoc["plan"]
        expected_by_id = {
            ln1["journal_id"]: oracle_expected_for_sketch_curve(ln1, tgt_xy_f, [0., 0., 1.]),
            arc1["journal_id"]: oracle_expected_for_sketch_curve(arc1, tgt_xy_f, [0., 0., 1.]),
            arc180["journal_id"]: oracle_expected_for_sketch_curve(arc180, tgt_xy_f, [0., 0., 1.]),
            arc_neg["journal_id"]: oracle_expected_for_sketch_curve(arc_neg, tgt_xy_f, [0., 0., 1.]),
            cir1["journal_id"]: oracle_expected_for_sketch_curve(cir1, tgt_xy_f, [0., 0., 1.]),
            horiz_edge_id: horiz_expected,
            cyl_edge_id: {
                "output_type": "Arc", "center_world_mm": [45., 10., 22.], "start_world_mm": [50., 10., 22.],
                "end_world_mm": [50., 10., 22.], "normal_world": [0., 0., 1.],
                "radius_mm": 5.0, "sweep_rad": math.tau, "periodic": True, "interior_world_mm": [],
            },
            d_arc_edge_id: {
                "output_type": "Arc", "center_world_mm": [45., -40., 22.],
                "start_world_mm": [45., -45., 22.], "end_world_mm": [45., -35., 22.],
                "normal_world": [0., 0., 1.], "radius_mm": 5.0, "sweep_rad": math.pi, "periodic": False,
                "interior_world_mm": [
                    [45. + 5. * math.cos(math.radians(-45.)), -40. + 5. * math.sin(math.radians(-45.)), 22.],
                    [50., -40., 22.],
                    [45. + 5. * math.cos(math.radians(45.)), -40. + 5. * math.sin(math.radians(45.)), 22.],
                ],
            },
            fillet_arc_edge_id: {
                "output_type": "Arc", "center_world_mm": [69., -38., 22.],
                "start_world_mm": [72., -38., 22.], "end_world_mm": [69., -35., 22.],
                "normal_world": [0., 0., 1.], "radius_mm": 3.0, "sweep_rad": math.pi / 2.0, "periodic": False,
                "interior_world_mm": [
                    [69. + 3. * math.cos(math.radians(22.5)), -38. + 3. * math.sin(math.radians(22.5)), 22.],
                    [69. + 3. * math.cos(math.radians(45.0)), -38. + 3. * math.sin(math.radians(45.0)), 22.],
                    [69. + 3. * math.cos(math.radians(67.5)), -38. + 3. * math.sin(math.radians(67.5)), 22.],
                ],
            },
        }
        verify_preview_matches_oracle(plan_assoc, expected_by_id, [0., 0., 5.], True)

        # Prepare a second plan at this revision to test STALE_PLAN after execute.
        t22_oid2, prep_nonassoc = operation(
            "nx_prepare_sketch_projection", "t22-xy-nonassoc",
            revision_id=revision, sketch_id=tgt_xy_id, source_curve_ids=[ln1["journal_id"], arc180["journal_id"]],
            direction_xyz=[0., 0., -3.], associative=False,
        )

        # Read-only rejections
        for label, sid, sids, dvec, expected_code in [
            ("t22-reject-direction", tgt_xy_id, [ln1["journal_id"]], [1., 0., 1.], "UNSUPPORTED_DIRECTION"),
            ("t22-reject-same-sketch", tgt_xy_id, [tgt_xy_base["journal_id"]], [0., 0., 1.], "SKETCH_SOURCE_TARGET_MISMATCH"),
            ("t22-reject-degenerate-line", tgt_xy_id, [vert_edge_id], [0., 0., 1.], "DEGENERATE_PROJECTION"),
            ("t22-reject-missing-source", tgt_xy_id, ["MISSING_SOURCE_999"], [0., 0., 1.], "SOURCE_NOT_FOUND"),
        ]:
            oid, code = operation(
                "nx_prepare_sketch_projection", label,
                revision_id=revision, sketch_id=sid, source_curve_ids=sids,
                direction_xyz=dvec, associative=False, failure=expected_code,
            )
            assert read("nx_inspect_part", **creds)["revision_id"] == revision
            summary["cases"].append({"case": label, "operation_id": oid, "expected_error": code, "status": "PASS"})

        # Execute & Verify the 9-source mixed + Situation 1 trimmed circular solid edges plan!
        exec_oid, exec_res = operation("nx_execute_plan", "t23-xy-assoc-sit1-exec", plan_id=plan_assoc.get("plan_id") or prep_assoc["plan_id"])
        ver_oid, ver_res = operation("nx_verify_part", "t23-xy-assoc-sit1-verify", execute_operation_id=exec_oid)
        assert exec_res["revision_id"] != revision
        revision = exec_res["revision_id"]
        t23_1 = check_projection_output(
            tgt_xy_before, inspect_sk(tgt_xy_id), list(expected_by_id.values()), True, exec_res, ver_res,
        )
        summary["cases"].append(dict(case="t23-xy-assoc-sit1-trimmed-edges", prepare_op=t22_oid, execute_op=exec_oid, verify_op=ver_oid, revision_id=revision, status="PASS", **t23_1))

        # Stale plan rejection
        stale_oid, stale_code = operation(
            "nx_execute_plan", "t23-stale-plan",
            plan_id=prep_nonassoc["plan"].get("plan_id") or prep_nonassoc["plan_id"],
            failure="STALE_PLAN",
        )
        assert read("nx_inspect_part", **creds)["revision_id"] == revision
        summary["cases"].append({"case": "t23-reject-stale-plan", "operation_id": stale_oid, "expected_error": stale_code, "status": "PASS"})

        # Direct non-associative edit & 2nd sequential associative CPROJ on tgt_xy
        tgt_xy_mid = inspect_sk(tgt_xy_id)
        src_xy_now = inspect_sk(src_xy_id)
        ln2_now = find_line_by_world(src_xy_now["geometry"], local_to_world((14., 2.), src_xy_f), local_to_world((22., 4.), src_xy_f))
        exp_ln2 = oracle_expected_for_sketch_curve(ln2_now, tgt_xy_f, [0., 0., -4.])
        edit_oid, edit_res = operation(
            "nx_edit_sketch_projection", "t23-xy-nonassoc-edit",
            revision_id=revision, sketch_id=tgt_xy_id, source_curve_ids=[ln2_now["journal_id"]],
            direction_xyz=[0., 0., -4.], associative=False,
        )
        revision = edit_res["revision_id"]
        t23_2 = check_projection_output(tgt_xy_mid, inspect_sk(tgt_xy_id), [exp_ln2], False, edit_res, edit_res["verification"])
        summary["cases"].append(dict(case="t23-xy-nonassoc-direct-edit", edit_op=edit_oid, revision_id=revision, status="PASS", **t23_2))

        tgt_xy_seq = inspect_sk(tgt_xy_id)
        src_xy2_now = inspect_sk(src_xy2_id)
        src_xy2_f = sketch_frame(src_xy2_now)
        ln3_now = find_line_by_world(src_xy2_now["geometry"], local_to_world((-10., -20.), src_xy2_f), local_to_world((-2., -16.), src_xy2_f))
        exp_ln3 = oracle_expected_for_sketch_curve(ln3_now, tgt_xy_f, [0., 0., 1.])
        seq_oid, seq_res = operation(
            "nx_edit_sketch_projection", "t23-xy-second-assoc",
            revision_id=revision, sketch_id=tgt_xy_id, source_curve_ids=[ln3_now["journal_id"]],
            direction_xyz=[0., 0., 1.], associative=True,
        )
        revision = seq_res["revision_id"]
        t23_2b = check_projection_output(tgt_xy_seq, inspect_sk(tgt_xy_id), [exp_ln3], True, seq_res, seq_res["verification"])
        summary["cases"].append(dict(case="t23-xy-second-sequential-assoc", edit_op=seq_oid, revision_id=revision, status="PASS", **t23_2b))

        # Project cir1 non-associatively into constrained tgt_nonassoc_id.
        tgt_na_before = inspect_sk(tgt_nonassoc_id)
        tgt_na_f = sketch_frame(tgt_na_before)
        cir1_now, = [g for g in inspect_sk(src_cir_id)["geometry"] if g["kind"] == "ARC"]
        exp_cir_na = oracle_expected_for_sketch_curve(cir1_now, tgt_na_f, [0., 0., 1.])
        edit_oid_na, edit_res_na = operation(
            "nx_edit_sketch_projection", "t23-cir-nonassoc",
            revision_id=revision, sketch_id=tgt_nonassoc_id, source_curve_ids=[cir1_now["journal_id"]],
            direction_xyz=[0., 0., 1.], associative=False,
        )
        revision = edit_res_na["revision_id"]
        t23_na = check_projection_output(tgt_na_before, inspect_sk(tgt_nonassoc_id), [exp_cir_na], False, edit_res_na, edit_res_na["verification"])
        summary["cases"].append(dict(case="t23-circle-nonassoc", edit_op=edit_oid_na, revision_id=revision, status="PASS", **t23_na))

        # === T23-3 & T23-4: 3D Inclined Plane parallel associative=True & associative=False ===
        src_sl = inspect_sk(src_slope_id)
        src_sl_f = sketch_frame(src_sl)
        tgt_sl_before = inspect_sk(tgt_slope_id)
        tgt_sl_f = sketch_frame(tgt_sl_before)
        sl1 = find_line_by_world(src_sl["geometry"], local_to_world((0., 0.), src_sl_f), local_to_world((7., 3.), src_sl_f))
        sa1, = [g for g in src_sl["geometry"] if g["kind"] == "ARC" and abs(float(g["radius_mm"]) - 3.5) < 1e-4]
        sc1, = [g for g in src_sl["geometry"] if g["kind"] == "ARC" and abs(float(g["radius_mm"]) - 2.5) < 1e-4]
        neg_n = [-c for c in inc_n]
        exp_sl_assoc = [
            oracle_expected_for_sketch_curve(sl1, tgt_sl_f, neg_n),
            oracle_expected_for_sketch_curve(sa1, tgt_sl_f, neg_n),
            oracle_expected_for_sketch_curve(sc1, tgt_sl_f, neg_n),
        ]
        oid_sla, res_sla = operation(
            "nx_edit_sketch_projection", "t23-slope-assoc-edit",
            revision_id=revision, sketch_id=tgt_slope_id,
            source_curve_ids=[sl1["journal_id"], sa1["journal_id"], sc1["journal_id"]],
            direction_xyz=neg_n, associative=True,
        )
        revision = res_sla["revision_id"]
        t23_3 = check_projection_output(tgt_sl_before, inspect_sk(tgt_slope_id), exp_sl_assoc, True, res_sla, res_sla["verification"])
        summary["cases"].append(dict(case="t23-slope-assoc-direct-edit", edit_op=oid_sla, revision_id=revision, status="PASS", **t23_3))

        # T23-4: 3D Inclined Plane parallel associative=False (prepare->exec->verify)
        tgt_sl_mid = inspect_sk(tgt_slope_id)
        src_sl_now = inspect_sk(src_slope_id)
        sl2_now = find_line_by_world(src_sl_now["geometry"], local_to_world((-6., -2.), src_sl_f), local_to_world((-1., -6.), src_sl_f))
        exp_sl2 = oracle_expected_for_sketch_curve(sl2_now, tgt_sl_f, inc_n)
        p_sl4, prep_sl4 = operation(
            "nx_prepare_sketch_projection", "t23-slope-nonassoc-prep",
            revision_id=revision, sketch_id=tgt_slope_id, source_curve_ids=[sl2_now["journal_id"]],
            direction_xyz=inc_n, associative=False,
        )
        verify_preview_matches_oracle(prep_sl4["plan"], {sl2_now["journal_id"]: exp_sl2}, inc_n, False)
        e_sl4, exec_sl4 = operation("nx_execute_plan", "t23-slope-nonassoc-exec", plan_id=prep_sl4["plan"].get("plan_id") or prep_sl4["plan_id"])
        v_sl4, ver_sl4 = operation("nx_verify_part", "t23-slope-nonassoc-verify", execute_operation_id=e_sl4)
        revision = exec_sl4["revision_id"]
        t23_4 = check_projection_output(tgt_sl_mid, inspect_sk(tgt_slope_id), [exp_sl2], False, exec_sl4, ver_sl4)
        summary["cases"].append(dict(case="t23-slope-nonassoc-prepare-exec-verify", prepare_op=p_sl4, execute_op=e_sl4, verify_op=v_sl4, revision_id=revision, status="PASS", **t23_4))

        # Independent Situation 2 Python oracle helpers (do NOT rely solely on bridge verified=True!).
        def plane_residual(pt: list[float], frame: dict) -> float:
            p, o, n = vec3(pt), vec3(frame["origin_mm"]), norm3(frame["normal_world"])
            return abs(dot([p[k] - o[k] for k in range(3)], n))

        def svd_expected_ellipse(a: float, rot_deg: float, b: float, frame: dict) -> tuple[float, float, list[float]]:
            th = math.radians(rot_deg)
            ux, uy = [math.cos(th), math.sin(th), 0.], [-math.sin(th), math.cos(th), 0.]
            tx, ty = norm3(frame["x_axis_world"]), norm3(frame["y_axis_world"])
            ax, ay = a * dot(ux, tx), a * dot(ux, ty)
            bx, by = b * dot(uy, tx), b * dot(uy, ty)
            g11, g22, g12 = ax * ax + bx * bx, ay * ay + by * by, ax * ay + bx * by
            half = 0.5 * (g11 + g22)
            disc = math.sqrt(max(0.0, 0.25 * (g11 - g22) ** 2 + g12 * g12))
            s1 = math.sqrt(max(0.0, half + disc))
            s2 = abs(ax * by - ay * bx) / s1 if s1 > 0 else 0.0
            alpha = 0.5 * math.atan2(2.0 * g12, g11 - g22)
            u_maj = norm3([math.cos(alpha) * tx[k] + math.sin(alpha) * ty[k] for k in range(3)])
            return s1, s2, u_maj

        def verify_ellipse_set(added_curves: list[dict], specs: list[tuple[str, float, float, list[float], list[float] | None]], frame: dict) -> None:
            # Each spec: (expected_kind, major_mm, minor_mm, major_axis_world, optional_center_world_or_None)
            unmatched = list(added_curves)
            for exp_kind, exp_a, exp_b, exp_u, exp_c in specs:
                hits = []
                for idx, g in enumerate(unmatched):
                    if g["kind"] != exp_kind:
                        continue
                    if exp_kind == "ARC":
                        if (abs(float(g["radius_mm"]) - exp_a) <= GEN_TOL
                                and normals_parallel(g["normal"], frame["normal_world"], 1e-4)
                                and (exp_c is None or pt_close(g["center"], exp_c, GEN_TOL))):
                            hits.append(idx)
                    else:
                        if (abs(float(g["major_radius_mm"]) - exp_a) <= GEN_TOL
                                and abs(float(g["minor_radius_mm"]) - exp_b) <= GEN_TOL
                                and normals_parallel(g["normal"], frame["normal_world"], 1e-4)
                                and normals_parallel(g["major_axis_direction"], exp_u, 1e-4)
                                and plane_residual(g["center"], frame) <= 1e-4
                                and (exp_c is None or pt_close(g["center"], exp_c, GEN_TOL))):
                            hits.append(idx)
                assert len(hits) == 1, (exp_kind, exp_a, exp_b, exp_c, hits, unmatched)
                unmatched.pop(hits[0])
            assert not unmatched, unmatched

        # === T23-Sit2a: Tilted Circles, Arcs & Trimmed Circular Solid Edges (XY -> 3D Inclined tgt_slope, associative=True!) ===
        tgt_sl_before_tilt = inspect_sk(tgt_slope_id)
        part_now = read("nx_inspect_part", **creds)
        d_body_now, = [b for b in part_now["bodies"] if b["journal_id"] == d_body_id]
        fillet_body_now, = [b for b in part_now["bodies"] if b["journal_id"] == fillet_body_id]
        d_arc_now = [e["journal_id"] for e in d_body_now["edges"] if e["edge_type"] == "Circular"][0]
        fillet_arc_now = [e["journal_id"] for e in fillet_body_now["edges"] if e["edge_type"] == "Circular"][0]
        cir1_now, = [g for g in inspect_sk(src_cir_id)["geometry"] if g["kind"] == "ARC"]
        arc180_now, = [g for g in inspect_sk(src_xy_id)["geometry"] if g["kind"] == "ARC" and pt_close(g["center"], [-16., 4., 0.], POS_TOL)]
        oid_s2a, res_s2a = operation(
            "nx_edit_sketch_projection", "t23-sit2a-tilted-circles-assoc",
            revision_id=revision, sketch_id=tgt_slope_id,
            source_curve_ids=[cir1_now["journal_id"], arc180_now["journal_id"], d_arc_now, fillet_arc_now],
            direction_xyz=inc_n, associative=True,
        )
        revision = res_s2a["revision_id"]
        tgt_sl_after_tilt = inspect_sk(tgt_slope_id)
        t23_s2a = check_projection_output(tgt_sl_before_tilt, tgt_sl_after_tilt, None, True, res_s2a, res_s2a["verification"], min_outputs=4)
        added_s2a = [geom_map(tgt_sl_after_tilt)[jid] for jid in res_s2a["output_curve_ids"]]
        verify_ellipse_set(added_s2a, [
            ("ELLIPSE", 3.0, 3.0 * cos_tilt, maj_on_slope, project_pt([20., 18., 0.], tgt_sl_f["origin_mm"], inc_n, inc_n)),
            ("ELLIPTICAL_ARC", 3.0, 3.0 * cos_tilt, maj_on_slope, project_pt([-16., 4., 0.], tgt_sl_f["origin_mm"], inc_n, inc_n)),
            ("ELLIPTICAL_ARC", 5.0, 5.0 * cos_tilt, maj_on_slope, None),
            ("ELLIPTICAL_ARC", 3.0, 3.0 * cos_tilt, maj_on_slope, None),
        ], tgt_sl_f)
        summary["cases"].append(dict(case="t23-sit2a-tilted-circles-and-trimmed-edges-assoc", edit_op=oid_s2a, revision_id=revision, status="PASS", **t23_s2a))

        # === T23-Sit2b: Perpendicular (90-deg Edge-On) XZ Curves -> XY tgt_xy_gen (BOTH associative=False AND associative=True CPROJ!) ===
        src_xz_now = inspect_sk(src_xz_id)
        xz_cir_now, = [g for g in src_xz_now["geometry"] if g["kind"] == "ARC" and abs(sweep_rad(g) - math.tau) <= ANG_TOL]
        xz_fold_now, = [g for g in src_xz_now["geometry"] if g["kind"] == "ARC" and abs(sweep_rad(g) - math.pi) <= 1e-4]
        xz_mono_now, = [g for g in src_xz_now["geometry"] if g["kind"] == "ARC" and abs(sweep_rad(g) - math.radians(50.)) <= 1e-4]
        xz_ell_now, = [g for g in src_xz_now["geometry"] if g["kind"] == "ELLIPSE"]
        xz_apex_now, = [g for g in src_xz_now["geometry"] if g["kind"] == "ELLIPTICAL_ARC"]

        tgt_gen_b0 = inspect_sk(tgt_xy_gen_id)
        tgt_gen_f = sketch_frame(tgt_gen_b0)
        ell_hw = math.sqrt((5.0 * math.cos(math.radians(25.))) ** 2 + (2.0 * math.sin(math.radians(25.))) ** 2)
        exp_s2b_nonassoc = [
            {"output_type": "Line", "start_world_mm": [-4., 0., 25.], "end_world_mm": [4., 0., 25.], "length_mm": 8.0},
            {"output_type": "Line", "start_world_mm": [-20. + 4. * math.cos(math.radians(70.)), 0., 25.],
             "end_world_mm": [-20. + 4. * math.cos(math.radians(20.)), 0., 25.], "length_mm": 4. * (math.cos(math.radians(20.)) - math.cos(math.radians(70.)))},
            {"output_type": "Line", "start_world_mm": [40. - ell_hw, 0., 25.], "end_world_mm": [40. + ell_hw, 0., 25.], "length_mm": 2. * ell_hw},
        ]
        oid_s2b, res_s2b = operation(
            "nx_edit_sketch_projection", "t23-sit2b-edgeon-nonassoc",
            revision_id=revision, sketch_id=tgt_xy_gen_id,
            source_curve_ids=[xz_cir_now["journal_id"], xz_mono_now["journal_id"], xz_ell_now["journal_id"]],
            direction_xyz=[0., 0., 1.], associative=False,
        )
        revision = res_s2b["revision_id"]
        t23_s2b = check_projection_output(tgt_gen_b0, inspect_sk(tgt_xy_gen_id), exp_s2b_nonassoc, False, res_s2b, res_s2b["verification"])
        summary["cases"].append(dict(case="t23-sit2b-edgeon-nonassoc", edit_op=oid_s2b, revision_id=revision, status="PASS", **t23_s2b))

        # Edge-on associative=True (CPROJ) on folded 180-deg arc + boundary-apex non-periodic elliptical arc!
        tgt_gen_b0b = inspect_sk(tgt_xy_gen_id)
        src_xz_now = inspect_sk(src_xz_id)
        xz_fold_now, = [g for g in src_xz_now["geometry"] if g["kind"] == "ARC" and abs(sweep_rad(g) - math.pi) <= 1e-4]
        xz_apex_now, = [g for g in src_xz_now["geometry"] if g["kind"] == "ELLIPTICAL_ARC"]
        exp_s2b_assoc = [
            {"output_type": "Line", "start_world_mm": [16., 0., 25.], "end_world_mm": [20. + 4. * math.cos(math.radians(30.)), 0., 25.],
             "length_mm": 4. * (1. + math.cos(math.radians(30.)))},
            {"output_type": "Line", "start_world_mm": [-60. + 20. * math.cos(math.radians(168.)), 0., 25.], "end_world_mm": [-40., 0., 25.],
             "length_mm": 20. * (1. - math.cos(math.radians(168.)))},
        ]
        oid_s2ba, res_s2ba = operation(
            "nx_edit_sketch_projection", "t23-sit2b-edgeon-assoc",
            revision_id=revision, sketch_id=tgt_xy_gen_id,
            source_curve_ids=[xz_fold_now["journal_id"], xz_apex_now["journal_id"]],
            direction_xyz=[0., 0., 1.], associative=True,
        )
        revision = res_s2ba["revision_id"]
        t23_s2ba = check_projection_output(tgt_gen_b0b, inspect_sk(tgt_xy_gen_id), exp_s2b_assoc, True, res_s2ba, res_s2ba["verification"])
        summary["cases"].append(dict(case="t23-sit2b-edgeon-folded-and-apex-assoc", edit_op=oid_s2ba, revision_id=revision, status="PASS", **t23_s2ba))

        # === T23-Sit2c: Ellipses, Elliptical Arcs & Elliptical Solid Edges (Parallel associative + Tilted non-associative incl. Ellipse->Circle) ===
        src_xy_now = inspect_sk(src_xy_id)
        ell1_now, = [g for g in src_xy_now["geometry"] if g["kind"] == "ELLIPSE" and pt_close(g["center"], [-16., 16., 0.], POS_TOL)]
        earc1_now, = [g for g in src_xy_now["geometry"] if g["kind"] == "ELLIPTICAL_ARC"]
        part_now = read("nx_inspect_part", **creds)
        ell_body_now, = [b for b in part_now["bodies"] if b["journal_id"] == ell_body_id]
        ell_edge_now = [e["journal_id"] for e in ell_body_now["edges"] if e["edge_type"] == "Elliptical"][0]

        tgt_gen_b1 = inspect_sk(tgt_xy_gen_id)
        oid_s2c_p, res_s2c_p = operation(
            "nx_edit_sketch_projection", "t23-sit2c-ellipses-parallel-assoc",
            revision_id=revision, sketch_id=tgt_xy_gen_id,
            source_curve_ids=[ell1_now["journal_id"], earc1_now["journal_id"], ell_edge_now],
            direction_xyz=[0., 0., 1.], associative=True,
        )
        revision = res_s2c_p["revision_id"]
        tgt_gen_after_ell = inspect_sk(tgt_xy_gen_id)
        t23_s2c_p = check_projection_output(tgt_gen_b1, tgt_gen_after_ell, None, True, res_s2c_p, res_s2c_p["verification"], min_outputs=3)
        added_s2c_p = [geom_map(tgt_gen_after_ell)[jid] for jid in res_s2c_p["output_curve_ids"]]
        verify_ellipse_set(added_s2c_p, [
            ("ELLIPSE", 5.0, 3.0, [math.cos(math.radians(20.)), math.sin(math.radians(20.)), 0.], [-16., 16., 25.]),
            ("ELLIPTICAL_ARC", 6.0, 3.5, [math.cos(math.radians(15.)), math.sin(math.radians(15.)), 0.], [-30., 16., 25.]),
            ("ELLIPSE", 6.0, 3.5, [math.cos(math.radians(30.)), math.sin(math.radians(30.)), 0.], [70., 10., 25.]),
        ], tgt_gen_f)
        summary["cases"].append(dict(case="t23-sit2c-ellipses-parallel-assoc", edit_op=oid_s2c_p, revision_id=revision, status="PASS", **t23_s2c_p))

        tgt_sl_b2 = inspect_sk(tgt_slope_id)
        src_xy_now = inspect_sk(src_xy_id)
        ell1_now, = [g for g in src_xy_now["geometry"] if g["kind"] == "ELLIPSE" and pt_close(g["center"], [-16., 16., 0.], POS_TOL)]
        ell_to_circ_now, = [g for g in src_xy_now["geometry"] if g["kind"] == "ELLIPSE" and pt_close(g["center"], [-45., 0., 0.], POS_TOL)]
        earc1_now, = [g for g in src_xy_now["geometry"] if g["kind"] == "ELLIPTICAL_ARC"]
        part_now = read("nx_inspect_part", **creds)
        ell_body_now, = [b for b in part_now["bodies"] if b["journal_id"] == ell_body_id]
        ell_edge_now = [e["journal_id"] for e in ell_body_now["edges"] if e["edge_type"] == "Elliptical"][0]
        oid_s2c_t, res_s2c_t = operation(
            "nx_edit_sketch_projection", "t23-sit2c-ellipses-tilted-nonassoc",
            revision_id=revision, sketch_id=tgt_slope_id,
            source_curve_ids=[ell1_now["journal_id"], earc1_now["journal_id"], ell_edge_now, ell_to_circ_now["journal_id"]],
            direction_xyz=inc_n, associative=False,
        )
        revision = res_s2c_t["revision_id"]
        tgt_sl_after_ell = inspect_sk(tgt_slope_id)
        t23_s2c_t = check_projection_output(tgt_sl_b2, tgt_sl_after_ell, None, False, res_s2c_t, res_s2c_t["verification"], min_outputs=4)
        added_s2c_t = [geom_map(tgt_sl_after_ell)[jid] for jid in res_s2c_t["output_curve_ids"]]
        s1_e1, s2_e1, u_e1 = svd_expected_ellipse(5.0, 20.0, 3.0, tgt_sl_f)
        s1_ea, s2_ea, u_ea = svd_expected_ellipse(6.0, 15.0, 3.5, tgt_sl_f)
        s1_es, s2_es, u_es = svd_expected_ellipse(6.0, 30.0, 3.5, tgt_sl_f)
        verify_ellipse_set(added_s2c_t, [
            ("ELLIPSE", s1_e1, s2_e1, u_e1, project_pt([-16., 16., 0.], tgt_sl_f["origin_mm"], inc_n, inc_n)),
            ("ELLIPTICAL_ARC", s1_ea, s2_ea, u_ea, project_pt([-30., 16., 0.], tgt_sl_f["origin_mm"], inc_n, inc_n)),
            ("ELLIPSE", s1_es, s2_es, u_es, None),
            ("ARC", 5.0, 5.0, maj_on_slope, project_pt([-45., 0., 0.], tgt_sl_f["origin_mm"], inc_n, inc_n)),
        ], tgt_sl_f)
        summary["cases"].append(dict(case="t23-sit2c-ellipses-tilted-nonassoc", edit_op=oid_s2c_t, revision_id=revision, status="PASS", **t23_s2c_t))

        # === T23-Sit2d: Sketch Spline & Solid Spline Edge (Parallel associative + Tilted prepare->exec->verify non-associative) ===
        def verify_spline_outputs(added_curves: list[dict], expected_end_pairs: list[tuple[list[float], list[float]]], frame: dict) -> None:
            assert len(added_curves) == len(expected_end_pairs)
            unmatched = list(added_curves)
            for g in unmatched:
                assert g["kind"] == "SPLINE"
                poles = g["nurbs_definition"]["poles"]
                assert len(poles) >= 4
                for pole in poles:
                    w = float(pole[3]) if len(pole) > 3 else 1.0
                    pt = [float(pole[k]) / w for k in range(3)]
                    assert plane_residual(pt, frame) <= 1e-3, (pt, plane_residual(pt, frame))
            for ea, eb in expected_end_pairs:
                hits = [
                    i for i, g in enumerate(unmatched)
                    if (pt_close(g["start"], ea, GEN_TOL) and pt_close(g["end"], eb, GEN_TOL))
                    or (pt_close(g["start"], eb, GEN_TOL) and pt_close(g["end"], ea, GEN_TOL))
                ]
                assert len(hits) == 1, (ea, eb, hits, unmatched)
                unmatched.pop(hits[0])
            assert not unmatched

        tgt_gen_b2 = inspect_sk(tgt_xy_gen_id)
        spl1_now, = [g for g in inspect_sk(src_xy_id)["geometry"] if g["kind"] == "SPLINE"]
        part_now = read("nx_inspect_part", **creds)
        spl_body_now, = [b for b in part_now["bodies"] if b["journal_id"] == spl_body_id]
        spl_edge_now = [e["journal_id"] for e in spl_body_now["edges"] if e["edge_type"] == "Spline"][0]
        oid_s2d_p, res_s2d_p = operation(
            "nx_edit_sketch_projection", "t23-sit2d-splines-parallel-assoc",
            revision_id=revision, sketch_id=tgt_xy_gen_id,
            source_curve_ids=[spl1_now["journal_id"], spl_edge_now],
            direction_xyz=[0., 0., 1.], associative=True,
        )
        revision = res_s2d_p["revision_id"]
        tgt_gen_after_spl = inspect_sk(tgt_xy_gen_id)
        t23_s2d_p = check_projection_output(tgt_gen_b2, tgt_gen_after_spl, None, True, res_s2d_p, res_s2d_p["verification"], min_outputs=2)
        verify_spline_outputs(
            [geom_map(tgt_gen_after_spl)[jid] for jid in res_s2d_p["output_curve_ids"]],
            [([0., -10., 25.], [15., -9., 25.]), ([60., -15., 25.], [75., -15., 25.])],
            tgt_gen_f,
        )
        summary["cases"].append(dict(case="t23-sit2d-splines-parallel-assoc", edit_op=oid_s2d_p, revision_id=revision, status="PASS", **t23_s2d_p))

        tgt_sl_b3 = inspect_sk(tgt_slope_id)
        spl1_now, = [g for g in inspect_sk(src_xy_id)["geometry"] if g["kind"] == "SPLINE"]
        part_now = read("nx_inspect_part", **creds)
        spl_body_now, = [b for b in part_now["bodies"] if b["journal_id"] == spl_body_id]
        spl_edge_now = [e["journal_id"] for e in spl_body_now["edges"] if e["edge_type"] == "Spline"][0]
        p_s2d, prep_s2d = operation(
            "nx_prepare_sketch_projection", "t23-sit2d-splines-tilted-prep",
            revision_id=revision, sketch_id=tgt_slope_id,
            source_curve_ids=[spl1_now["journal_id"], spl_edge_now],
            direction_xyz=inc_n, associative=False,
        )
        pv_s2d = prep_s2d["plan"]["preview"]["expected_output_geometry"]
        assert len(pv_s2d) == 2 and all(item["output_type"] == "Spline" and len(item["sample_points_world_mm"]) == 17 for item in pv_s2d)
        e_s2d, exec_s2d = operation("nx_execute_plan", "t23-sit2d-splines-tilted-exec", plan_id=prep_s2d["plan"].get("plan_id") or prep_s2d["plan_id"])
        v_s2d, ver_s2d = operation("nx_verify_part", "t23-sit2d-splines-tilted-verify", execute_operation_id=e_s2d)
        revision = exec_s2d["revision_id"]
        tgt_sl_after_spl = inspect_sk(tgt_slope_id)
        t23_s2d_t = check_projection_output(tgt_sl_b3, tgt_sl_after_spl, None, False, exec_s2d, ver_s2d, min_outputs=2)
        pv_pairs = [(item["start_world_mm"], item["end_world_mm"]) for item in pv_s2d]
        verify_spline_outputs(
            [geom_map(tgt_sl_after_spl)[jid] for jid in exec_s2d["output_curve_ids"]],
            pv_pairs,
            tgt_sl_f,
        )
        summary["cases"].append(dict(case="t23-sit2d-splines-tilted-prepare-exec-verify", prepare_op=p_s2d, execute_op=e_s2d, verify_op=v_s2d, revision_id=revision, status="PASS", **t23_s2d_t))

        # === T23-5: Real Associative Propagation (BOTH Parallel tgt_xy AND 3D Tilted tgt_slope!) vs Non-Associative tgt_nonassoc ===
        tilted_cir1_center = project_pt([20., 18., 0.], tgt_sl_f["origin_mm"], inc_n, inc_n)

        def verify_circle_propagation(target_diam_mm: float, label: str) -> dict:
            nonlocal revision
            src_cir_now = inspect_sk(src_cir_id)
            dim, = [c for c in src_cir_now["constraints"] if c.get("constraint_type") == "DiameterDim"]
            op_res = create(
                "nx_prepare_operation", label,
                sketch_id=src_cir_id, constraint_id=dim["journal_id"], value=f"{target_diam_mm:g}", unit="mm",
            )
            revision = op_res["revision_id"]
            expected_r = target_diam_mm / 2.0

            src_arc, = [g for g in inspect_sk(src_cir_id)["geometry"] if g["kind"] == "ARC"]
            assert abs(float(src_arc["radius_mm"]) - expected_r) <= POS_TOL and abs(sweep_rad(src_arc) - math.tau) <= ANG_TOL

            # 1) Parallel associative circle in tgt_xy
            assoc_circles = [
                g for g in inspect_sk(tgt_xy_id)["geometry"]
                if g["kind"] == "ARC" and pt_close(g["center"], [20., 18., 22.], POS_TOL)
            ]
            assert len(assoc_circles) == 1 and abs(float(assoc_circles[0]["radius_mm"]) - expected_r) <= POS_TOL
            assert abs(sweep_rad(assoc_circles[0]) - math.tau) <= ANG_TOL

            # 2) 3D tilted associative projection of cir1 in tgt_slope (strict unique Ellipse orientation + semi-axes check)
            tgt_sl_after = inspect_sk(tgt_slope_id)
            tilted_ell = [
                g for g in tgt_sl_after["geometry"]
                if g["kind"] == "ELLIPSE" and pt_close(g["center"], tilted_cir1_center, 1e-3)
            ]
            assert len(tilted_ell) == 1, tilted_ell
            e = tilted_ell[0]
            assert abs(float(e["major_radius_mm"]) - expected_r) <= GEN_TOL, e
            assert abs(float(e["minor_radius_mm"]) - expected_r * cos_tilt) <= GEN_TOL, e
            assert normals_parallel(e["normal"], inc_n, 1e-4), e
            assert normals_parallel(e["major_axis_direction"], maj_on_slope, 1e-4), e
            tilted_measured = {
                "tilted_kind": "ELLIPSE",
                "tilted_major_mm": float(e["major_radius_mm"]),
                "tilted_minor_mm": float(e["minor_radius_mm"]),
            }

            # 3) Non-associative circle & constrained ref circle in tgt_nonassoc
            tgt_na_after = inspect_sk(tgt_nonassoc_id)
            nonassoc_circles = [
                g for g in tgt_na_after["geometry"]
                if g["kind"] == "ARC" and pt_close(g["center"], [20., 18., 28.], POS_TOL)
            ]
            assert len(nonassoc_circles) == 1 and abs(float(nonassoc_circles[0]["radius_mm"]) - 3.0) <= POS_TOL
            na_ref_circles = [
                g for g in tgt_na_after["geometry"]
                if g["kind"] == "ARC" and pt_close(g["center"], [-25., -20., 28.], POS_TOL)
            ]
            assert len(na_ref_circles) == 1 and abs(float(na_ref_circles[0]["radius_mm"]) - 4.0) <= POS_TOL
            return {
                "source_diameter_measured_mm": float(src_arc["radius_mm"]) * 2.0,
                "associative_projected_radius_mm": float(assoc_circles[0]["radius_mm"]),
                "nonassociative_projected_radius_mm": float(nonassoc_circles[0]["radius_mm"]),
                **tilted_measured,
                "revision_id": revision,
            }

        prop1 = verify_circle_propagation(10.0, "edit-cir-diam-10")
        summary["cases"].append(dict(case="t23-associative-parallel-and-tilted-propagation", status="PASS", **prop1))

        # === T23-6: Atomic Rollback (body-change & native timestamp-violation) ===
        rb_src_before = create(
            "nx_prepare_sketch", "rb-src-before", plane="XY", origin_mm=[0., 0., 15.], constraint_mode="geometry_only",
            geometries=[{"id": "hole_prior", "type": "circle", "center_mm": [80., 6.], "diameter_mm": 4.}],
        )
        rb_src_before_id, revision = rb_src_before["sketch_id"], rb_src_before["revision_id"]
        rb_sk = create(
            "nx_prepare_sketch", "rb-target", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only",
            geometries=[{"id": "outer", "type": "rectangle", "corner_mm": [70., 0.], "width_mm": 20., "height_mm": 12.}],
        )
        rb_sk_id, revision = rb_sk["sketch_id"], rb_sk["revision_id"]
        rb_ext = create("nx_prepare_extrude", "rb-solid", sketch_id=rb_sk_id, mode="create", direction="positive", extent="finite", depth_mm=5.)
        revision = rb_ext["revision_id"]
        rb_src_after = create(
            "nx_prepare_sketch", "rb-src-after", plane="XY", origin_mm=[0., 0., 18.], constraint_mode="geometry_only",
            geometries=[
                {"id": "hole_future", "type": "circle", "center_mm": [76., 6.], "diameter_mm": 3.},
                {"id": "spline_future", "type": "spline", "interpolation_points_mm": [[72., -12.], [76., -9.], [82., -11.], [88., -8.]],
                 "degree": 3, "endpoint_condition": "unconstrained"},
            ],
        )
        rb_src_after_id, revision = rb_src_after["sketch_id"], rb_src_after["revision_id"]

        rb_prior_circle, = [g for g in inspect_sk(rb_src_before_id)["geometry"] if g["kind"] == "ARC"]
        rb_before_sk = inspect_sk(rb_sk_id)
        rb_baseline_part = read("nx_inspect_part", **creds)
        rb_oid, rb_code = operation(
            "nx_edit_sketch_projection", "t23-rollback-body",
            revision_id=revision, sketch_id=rb_sk_id, source_curve_ids=[rb_prior_circle["journal_id"]],
            direction_xyz=[0., 0., -1.], associative=True, failure="ROLLED_BACK",
        )
        assert not diff_existing(rb_before_sk, inspect_sk(rb_sk_id))
        rb_restored_part = read("nx_inspect_part", **creds)
        assert _num_close(rb_restored_part["bodies"], rb_baseline_part["bodies"], 1e-4), (
            [(a["journal_id"], [(k, a[k], b[k]) for k in a if not _num_close(a[k], b[k], 1e-4)])
             for a, b in zip(rb_baseline_part["bodies"], rb_restored_part["bodies"]) if not _num_close(a, b, 1e-4)]
        )
        assert len(rb_restored_part["features"]) == len(rb_baseline_part["features"])
        revision = rb_restored_part["revision_id"]
        summary["cases"].append({"case": "t23-rollback-body-change", "operation_id": rb_oid, "error_code": rb_code, "mutation_state": "ROLLED_BACK", "status": "PASS"})

        rb_future_circle, = [g for g in inspect_sk(rb_src_after_id)["geometry"] if g["kind"] == "ARC"]
        rb_oid2, rb_code2 = operation(
            "nx_edit_sketch_projection", "t23-rollback-native",
            revision_id=revision, sketch_id=rb_sk_id, source_curve_ids=[rb_future_circle["journal_id"]],
            direction_xyz=[0., 0., -1.], associative=True, failure="ROLLED_BACK_NATIVE",
        )
        assert not diff_existing(rb_before_sk, inspect_sk(rb_sk_id))
        rb_restored_part = read("nx_inspect_part", **creds)
        assert _num_close(rb_restored_part["bodies"], rb_baseline_part["bodies"], 1e-4), (
            [(a["journal_id"], [(k, a[k], b[k]) for k in a if not _num_close(a[k], b[k], 1e-4)])
             for a, b in zip(rb_baseline_part["bodies"], rb_restored_part["bodies"]) if not _num_close(a, b, 1e-4)]
        )
        assert len(rb_restored_part["features"]) == len(rb_baseline_part["features"])
        revision = rb_restored_part["revision_id"]
        summary["cases"].append({"case": "t23-rollback-native-timestamp", "operation_id": rb_oid2, "error_code": rb_code2, "mutation_state": "ROLLED_BACK", "status": "PASS"})

        # Situation 2 Spline rollback: future-timestamp spline associatively projected -> NATIVE_PROJECTION_FAILED + 14/14 restored!
        rb_future_spline, = [g for g in inspect_sk(rb_src_after_id)["geometry"] if g["kind"] == "SPLINE"]
        rb_oid3, rb_code3 = operation(
            "nx_edit_sketch_projection", "t23-rollback-sit2-spline",
            revision_id=revision, sketch_id=rb_sk_id, source_curve_ids=[rb_future_spline["journal_id"]],
            direction_xyz=[0., 0., -1.], associative=True, failure="ROLLED_BACK_NATIVE",
        )
        assert not diff_existing(rb_before_sk, inspect_sk(rb_sk_id))
        rb_restored_part = read("nx_inspect_part", **creds)
        assert len(rb_restored_part["features"]) == len(rb_baseline_part["features"])
        revision = rb_restored_part["revision_id"]
        summary["cases"].append({"case": "t23-rollback-sit2-spline-native", "operation_id": rb_oid3, "error_code": rb_code3, "mutation_state": "ROLLED_BACK", "status": "PASS"})

        # === T23-7: Save-Copy, Reopen, Clean-Part T22 Read-Only & Clean Rollback Check, & Post-Reopen Parallel + Tilted Associativity ===
        tracked_sketches = [tgt_xy_id, tgt_xy_gen_id, tgt_nonassoc_id, tgt_slope_id, rb_sk_id]
        snapshots = {sid: inspect_sk(sid) for sid in tracked_sketches}
        cproj_before_save = [f for f in rb_restored_part["features"] if f["feature_type"].upper() == "CPROJ"]
        assert len(cproj_before_save) == 7, cproj_before_save
        save_path.parent.mkdir(parents=True, exist_ok=True)
        save_oid, saved = operation("nx_save_copy", "save-reopen", target_path=str(save_path), reopen=True)
        assert saved["saved"] and saved["reopened"]
        old_creds = creds
        creds = {"ownership_id": saved["new_ownership_id"], "binding_epoch": saved["new_binding_epoch"]}
        assert all(creds[k] != old_creds[k] for k in creds)
        reopened = read("nx_inspect_part", **creds)
        revision = reopened["revision_id"]
        cproj_after_save = [f for f in reopened["features"] if f["feature_type"].upper() == "CPROJ"]
        assert len(cproj_after_save) == len(cproj_before_save)
        assert len(reopened["bodies"]) == len(rb_restored_part["bodies"])
        for sid, old_sk in snapshots.items():
            assert not diff_existing(old_sk, inspect_sk(sid))
        summary["cases"].append({
            "case": "t23-save-reopen",
            "operation_id": save_oid,
            "cproj_count": len(cproj_after_save),
            "tracked_curve_counts": [len(s["geometry"]) for s in snapshots.values()],
            "status": "PASS",
        })

        # Clean reopened part T22 read-only dirty-state verification.
        assert reopened["read_effects"]["is_modified_before_read"] is False and reopened["read_effects"]["is_modified_after_read"] is False
        src_xy_re = inspect_sk(src_xy_id)
        ln1_re = find_line_by_world(src_xy_re["geometry"], local_to_world((2., 2.), src_xy_f), local_to_world((10., 6.), src_xy_f))
        clean_oid, _ = operation(
            "nx_prepare_sketch_projection", "t22-clean-reopen-preview",
            revision_id=revision, sketch_id=tgt_xy_id, source_curve_ids=[ln1_re["journal_id"]],
            direction_xyz=[0., 0., 1.], associative=False,
        )
        after_clean_preview = read("nx_inspect_part", **creds)
        assert after_clean_preview["revision_id"] == revision
        assert after_clean_preview["read_effects"]["is_modified_before_read"] is False and after_clean_preview["read_effects"]["is_modified_after_read"] is False
        clean_rej_oid, clean_rej_code = operation(
            "nx_prepare_sketch_projection", "t22-clean-reopen-reject",
            revision_id=revision, sketch_id=tgt_xy_id, source_curve_ids=[ln1_re["journal_id"]],
            direction_xyz=[1., 1., 1.], associative=False, failure="UNSUPPORTED_DIRECTION",
        )
        after_clean_reject = read("nx_inspect_part", **creds)
        assert after_clean_reject["revision_id"] == revision
        assert after_clean_reject["read_effects"]["is_modified_before_read"] is False and after_clean_reject["read_effects"]["is_modified_after_read"] is False
        summary["cases"].append({
            "case": "t22-clean-reopen-readonly",
            "preview_op": clean_oid,
            "reject_op": clean_rej_oid,
            "reject_code": clean_rej_code,
            "is_modified_after_preview": after_clean_preview["read_effects"]["is_modified_after_read"],
            "is_modified_after_reject": after_clean_reject["read_effects"]["is_modified_after_read"],
            "status": "PASS",
        })

        # Clean-part rollback test: dirty_state_restored must prove IsModified returns to False after Undo!
        rb_future_spl_re, = [g for g in inspect_sk(rb_src_after_id)["geometry"] if g["kind"] == "SPLINE"]
        clean_rb_oid, clean_rb_code = operation(
            "nx_edit_sketch_projection", "t23-clean-reopen-rollback",
            revision_id=revision, sketch_id=rb_sk_id, source_curve_ids=[rb_future_spl_re["journal_id"]],
            direction_xyz=[0., 0., -1.], associative=True, failure="ROLLED_BACK_NATIVE",
        )
        after_clean_rb = read("nx_inspect_part", **creds)
        assert after_clean_rb["read_effects"]["is_modified_before_read"] is False and after_clean_rb["read_effects"]["is_modified_after_read"] is False
        revision = after_clean_rb["revision_id"]
        summary["cases"].append({
            "case": "t23-clean-reopen-rollback-dirty-false",
            "operation_id": clean_rb_oid,
            "error_code": clean_rb_code,
            "is_modified_after_rollback": after_clean_rb["read_effects"]["is_modified_after_read"],
            "status": "PASS",
        })

        # Post-reopen associative propagation edit: src_cir diameter 10 -> 12 mm (parallel + 3D tilted!)
        prop2 = verify_circle_propagation(12.0, "edit-cir-diam-12-postreopen")
        summary["cases"].append(dict(case="t23-postreopen-parallel-and-tilted-propagation", status="PASS", **prop2))

        save_oid2, saved2 = operation("nx_save_copy", "save-postreopen-clean", target_path=str(postreopen_save_path), reopen=True)
        assert saved2["saved"] and saved2["reopened"]
        creds = {"ownership_id": saved2["new_ownership_id"], "binding_epoch": saved2["new_binding_epoch"]}
        summary["cases"].append({"case": "t23-save-postreopen-clean", "operation_id": save_oid2, "status": "PASS"})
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
                (ev_dir / "summary.json").write_text(json.dumps(redact(summary), indent=2), encoding="utf-8")
            client.close()
    assert not summary["halted"]
    print("V5_P3_T22_T23_LIVE_PASS")


if __name__ == "__main__":
    main()
