"""T21 UG11 acceptance, using the T20 fixture, STDIO transport and transform oracle."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import time
import uuid

from v5_p3_t20_live import (
    McpClient, apply_transform_pt, build_oracle_positions, dot, find_line_by_world,
    local_to_world, pt_close, sketch_frame, verify_preview_oracle, wait_op, world_to_local,
)


CHECKS = ("pattern_instances", "source_curves", "sketch_constraints", "sketch_frames",
          "reference_status", "non_target_geometry", "history", "bodies", "sketch_solver_status")
AXIS = ((20., -5.), (26., 3.))
GEOMETRIES = [
    {"id": "ln", "type": "line", "start_mm": [0., 0.], "end_mm": [8., 2.]},
    {"id": "arc", "type": "arc", "center_mm": [0., 12.], "radius_mm": 4.,
     "start_angle_deg": 300., "sweep_deg": 120.},
    {"id": "cir", "type": "circle", "center_mm": [10., 10.], "diameter_mm": 6.},
    {"id": "ax", "type": "line", "start_mm": AXIS[0], "end_mm": AXIS[1]},
]


def inventory(sk):
    result = {g["journal_id"]: g for g in sk["geometry"]}
    assert len(result) == len(sk["geometry"])
    return result


def sweep(g):
    return float(g["end_angle_rad"]) - float(g["start_angle_rad"])


def matches(g, ref, frame, transform=None):
    """Compare measured geometry to a transformed *inspected* curve, independent of preview."""
    def point(key):
        if not transform:
            return ref[key]
        xy = world_to_local(ref[key], frame)
        return local_to_world(apply_transform_pt(xy, transform), frame)

    if g["kind"] != ref["kind"] or g["reference_status"] != ref["reference_status"]:
        return False
    forward = pt_close(g["start"], point("start")) and pt_close(g["end"], point("end"))
    reversed_ends = pt_close(g["start"], point("end")) and pt_close(g["end"], point("start"))
    if g["kind"] == "LINE":
        return forward or (reversed_ends and transform and transform["kind"] == "reflection")
    assert g["kind"] == "ARC"
    if (not pt_close(g["center"], point("center")) or
            abs(g["radius_mm"] - ref["radius_mm"]) > 1e-6 or abs(sweep(g) - sweep(ref)) > 1e-7):
        return False
    alignment = dot(g["normal"], ref["normal"])
    if abs(sweep(ref) - math.tau) < 1e-7:
        return abs(abs(alignment) - 1) < 1e-7
    if transform and transform["kind"] == "reflection":
        alignment = -alignment
    return (forward and abs(alignment - 1) < 1e-7) or (reversed_ends and abs(alignment + 1) < 1e-7)


def source_curves(sk):
    frame = sketch_frame(sk)
    g = sk["geometry"]
    line = find_line_by_world(g, local_to_world((0., 0.), frame), local_to_world((8., 2.), frame))
    axis = find_line_by_world(g, *(local_to_world(p, frame) for p in AXIS))
    arc, = [r for r in g if r["kind"] == "ARC" and abs(r["radius_mm"] - 4) < 1e-6 and pt_close(r["center"], local_to_world((0.,12.), frame))]
    circle, = [r for r in g if r["kind"] == "ARC" and abs(r["radius_mm"] - 3) < 1e-6 and pt_close(r["center"], local_to_world((10.,10.), frame))]
    assert pt_close(arc["center"], local_to_world((0., 12.), frame))
    assert pt_close(circle["center"], local_to_world((10., 10.), frame))
    for key, angle in (("start", 300), ("end", 420)):
        t = math.radians(angle)
        assert pt_close(arc[key], local_to_world((4*math.cos(t), 12 + 4*math.sin(t)), frame))
    assert abs(sweep(arc) - math.radians(120)) < 1e-7 and abs(sweep(circle) - math.tau) < 1e-7
    return [r["journal_id"] for r in (line, arc, circle)], axis["journal_id"]


def check_existing(before, after):
    old, new = inventory(before), inventory(after)
    frame = sketch_frame(before)
    for key in ("origin_mm", "x_axis_world", "y_axis_world", "normal_world"):
        assert pt_close(frame[key], sketch_frame(after)[key])
    # NX may renumber journal identifiers after any edit or reopen.
    remaining = set(new)
    for jid, geom in old.items():
        candidates = [k for k in remaining if matches(new[k], geom, frame)]
        assert len(candidates) == 1, (jid, candidates, geom["start"], geom["end"])
        remaining.remove(candidates[0])
    assert len(after["constraints"]) == len(before["constraints"])
    return remaining


def check_output(before, after, req, result, verification):
    checks = verification["checks"]
    assert verification["verified"] is True
    assert all(checks[k]["status"] == "VERIFIED" for k in CHECKS), list(checks)
    detail = checks["pattern_instances"]["detail"]
    mapping = detail["mapping"]
    assert detail["one_to_one_mapping"] and all(m["geometric_match"] for m in mapping)
    assert {m["output_curve_tag"] for m in mapping} == set(result["output_curve_tags"])
    ev = result["evidence"]
    factory = ev.get("evidence", ev)["native_operation"]["factory"]
    assert factory["geometry_only"] and factory["associative_pattern_feature_created"] is False
    assert not factory["create_constraint"] and not factory["create_spacing_expression"]
    old, new = inventory(before), inventory(after)
    remaining = check_existing(before, after)
    assert remaining == set(result["output_curve_ids"])
    frame = sketch_frame(before)
    positions = build_oracle_positions(req["mode"], req, AXIS)[1:]
    assert len(remaining) == len(mapping) == len(positions) * len(req["source_curve_ids"])
    by_tag = dict(zip(result["output_curve_tags"], result["output_curve_ids"], strict=True))
    by_key = {(m["source_curve_id"], m["position_index"]): by_tag[m["output_curve_tag"]] for m in mapping}
    for sid in req["source_curve_ids"]:
        for pos in positions:
            jid = by_key[sid, pos["position_index"]]
            assert matches(new[jid], old[sid], frame, pos["tf"]), (sid, pos["position_index"], jid)
            remaining.remove(jid)
    assert not remaining
    return {"outputs": len(mapping), "engine": factory["native_engine"],
            "checks": {k: checks[k]["status"] for k in CHECKS}}


def main():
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
        raise RuntimeError("T21 requires Python assertions")
    ev_dir = Path(args.evidence_dir)
    ev_dir.mkdir(parents=True, exist_ok=True)
    save_path = Path(args.save_part)
    assert not save_path.exists()
    reg = json.loads(Path(args.mcp_json).read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    client = McpClient([reg["command"], *reg["args"]], ev_dir / ("bootstrap.jsonl" if args.bootstrap_only else "events.jsonl"))
    summary = {"cases": [], "halted": False}
    creds = {}

    def read(name, **fields):
        err, body = client.call(name, fields)
        assert not err, (name, body.get("error"))
        return body

    def inspect(sid):
        return read("nx_inspect_sketch", **creds, sketch_id=sid)["sketch"]

    def operation(name, label, *, failure=None, **fields):
        oid = f"v5p3t21-{label}-{uuid.uuid4().hex[:12]}"
        summary["in_flight"] = oid
        err, body = client.call(name, dict(creds, operation_id=oid, **fields))
        if body.get("state") in {"QUEUED", "RUNNING"}:
            body = wait_op(client, oid)
        record = body.get("operation") or body
        res = record.get("result") or {}
        code = (body.get("error") or record.get("error") or {}).get("code")
        if (body.get("outcome_unknown") or body.get("state") in {"UNKNOWN", "UNKNOWN_FROZEN"} or
                record.get("writes_halted") or res.get("writes_halted") or
                (body.get("state") not in {"SUCCEEDED", "FAILED"} and not (err and code == failure))):
            raise RuntimeError(("Check original operation before further writes", oid, code))
        del summary["in_flight"]
        state = read("nx_bridge_status")
        if state["writes_halted"] or state["active_operations"]:
            summary["halted"] = True
            raise RuntimeError(("Unsafe bridge state", oid))
        if failure:
            assert err or body.get("state") == "FAILED", (label, body.get("state"))
            if failure == "ROLLED_BACK":
                assert res.get("mutation_state") == failure, (label, code, res.get("mutation_state"))
                ev = res["evidence"]
                rollback = ev["rollback"]
                summary["rollback"] = rollback
                assert rollback["native_operation_called"] and rollback["undo_to_mark_succeeded"]
                assert all(v for k, v in rollback.items() if k.endswith("_restored"))
                assert ev["failed_postcondition"]["checks"]["bodies"]["status"] == "MISMATCH"
            else:
                assert code == failure, (label, code)
            return oid, code
        if err or body.get("state") != "SUCCEEDED":
            ev = res.get("evidence") or {}
            summary["failure"] = dict(label=label, code=code, rollback=ev.get("rollback"),
                                      checks={k:v.get("status") for k,v in ev.get("failed_postcondition",{}).get("checks",{}).items()})
            raise AssertionError((label, code, res.get("mutation_state")))
        if name == "nx_edit_sketch_pattern":
            assert body["success"] and body["verified"]
        return oid, res

    def create(name, label, **request):
        _, prep = operation(name, "prep-" + label, revision_id=revision, **request)
        oid, result = operation("nx_execute_plan", "exec-" + label, plan_id=prep["plan"].get("plan_id") or prep["plan_id"])
        _, verification = operation("nx_verify_part", "verify-" + label, execute_operation_id=oid)
        assert verification["verified"]
        return result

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
        assert st["model_sketch_pattern_adapter_available"] and not st["model_sketch_pattern_write_enabled"]
        assert read("nx_get_capabilities")["model_sketch_pattern_adapter_available"]
        takeover = read("nx_takeover", expected_pid=args.pid, expected_session_epoch=args.session_epoch,
                        expected_part_path=args.part, artifact_scope="saved_independent_copy", authorize=True)
        creds = {k: takeover[k] for k in ("ownership_id", "binding_epoch")}
        status = read("nx_bridge_status")
        assert status["ownership_state"] == "AI_OWNED" and not status["writes_halted"]
        caps = read("nx_get_capabilities")
        assert caps["model_write_enabled"] and caps["model_sketch_pattern_write_enabled"]
        assert {"operation.prepare_sketch_pattern", "operation.edit_sketch_pattern"} <= set(caps["available_operations"])
        part = read("nx_inspect_part", **creds)
        revision = part["revision_id"]
        faces = read("nx_query_faces", **creds, revision_id=revision, selector="all_planar")
        face, = [f for f in faces["candidates"] if abs(f["normal_world"][0]) > .1 and abs(f["normal_world"][2]) > .1]
        sketches = []
        for plane, support in [
            ("xy", dict(plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only")),
            ("slope", dict(support_face_id=face["face_journal_id"], support_face_tag=face["face_tag"],
                           origin_mm=face["centroid_mm"], x_axis=[0., 1., 0.], constraint_mode="legacy_driving")),
        ]:
            result = create("nx_prepare_sketch", plane, geometries=GEOMETRIES, **support)
            sid, revision = result["sketch_id"], result["revision_id"]
            sketches.append(sid)
            initial = inspect(sid)
            source, axis = source_curves(initial)
            if plane == "slope":
                assert initial["constraints"] and abs(sketch_frame(initial)["normal_world"][0]) > .1
            for i, params in enumerate([
                dict(mode="linear", direction_xy=[3., 4.], spacing_mm=30., instance_count=3),
                dict(mode="rectangular", direction_x_xy=[-4., 3.], direction_y_xy=[-3., -4.],
                     spacing_x_mm=35., spacing_y_mm=40., count_x=2, count_y=2),
                dict(mode="circular", center_xy=[-20., -40.], angle_step_deg=70. if plane == "xy" else -70., instance_count=3),
                dict(mode="mirror", axis_curve_id=axis),
            ]):
                mode = params["mode"]
                label = f"{plane}-{mode}"
                before = inspect(sid)
                source, axis = source_curves(before)
                if mode == "mirror":
                    params["axis_curve_id"] = axis
                req = dict(sketch_id=sid, revision_id=revision, source_curve_ids=source, **params)
                case = {"case": label}
                if (i % 2 == 0) == (plane == "xy"):
                    case["edit_op"], res = operation("nx_edit_sketch_pattern", label, **req)
                    verification = res["verification"]
                else:
                    case["prepare_op"], prep = operation("nx_prepare_sketch_pattern", "prep-" + label, **req)
                    plan = prep["plan"]
                    verify_preview_oracle(plan, mode, req, sketch_frame(before), inventory(before), AXIS)
                    for item in plan["preview"]["source_curves"]:
                        g = inventory(before)[item["source_curve_id"]]
                        if g["kind"] == "ARC":
                            geo = item["geometry"]
                            assert pt_close(geo["start_mm"], g["start"]) and pt_close(geo["end_mm"], g["end"])
                            assert abs(float(geo["sweep_rad"]) - sweep(g)) < 1e-7
                    case["execute_op"], res = operation("nx_execute_plan", "exec-" + label, plan_id=plan.get("plan_id") or prep["plan_id"])
                    case["verify_op"], verification = operation("nx_verify_part", "verify-" + label,
                                                               execute_operation_id=case["execute_op"])
                assert res["revision_id"] != revision
                revision = res["revision_id"]
                case.update(check_output(before, inspect(sid), req, res, verification))
                summary["cases"].append(dict(case, revision_id=revision, status="PASS"))

            before = inspect(sid)
            source, axis = source_curves(before)
            oid, code = operation("nx_edit_sketch_pattern", plane + "-arc-axis",
                                  sketch_id=sid, revision_id=revision, source_curve_ids=source[:1],
                                  mode="mirror", axis_curve_id=source[1], failure="UNSUPPORTED_CURVE_TYPE")
            assert not check_existing(before, inspect(sid))
            assert read("nx_inspect_part", **creds)["revision_id"] == revision
            summary["cases"].append(dict(case=plane + "-arc-axis", operation_id=oid, expected_error=code, status="PASS"))

        # A second inner loop changes an existing solid if the extrude consumes
        # the complete sketch. The pattern transaction must then fail atomically.
        profile = create("nx_prepare_sketch", "profile", plane="XY", origin_mm=[0., 0., 0.],
                         constraint_mode="geometry_only", geometries=[
                             dict(id="outer", type="rectangle", corner_mm=[60., 0.], width_mm=24., height_mm=12.),
                             dict(id="bore", type="circle", center_mm=[66., 6.], diameter_mm=4.),
                         ])
        sid, revision = profile["sketch_id"], profile["revision_id"]
        sketches.append(sid)
        solid = create("nx_prepare_extrude", "solid", sketch_id=sid, mode="create",
                       direction="positive", extent="finite", depth_mm=5.)
        revision = solid["revision_id"]
        before = inspect(sid)
        bore, = [g for g in before["geometry"] if g["kind"] == "ARC"]
        baseline = read("nx_inspect_part", **creds)
        oid, code = operation("nx_edit_sketch_pattern", "rollback", sketch_id=sid, revision_id=revision,
                              source_curve_ids=[bore["journal_id"]], mode="linear", direction_xy=[1., 0.],
                              spacing_mm=12., instance_count=2, failure="ROLLED_BACK")
        assert not check_existing(before, inspect(sid))
        restored = read("nx_inspect_part", **creds)
        assert restored["bodies"] == baseline["bodies"]
        summary["cases"].append(dict(case="rollback", operation_id=oid, error_code=code,
                                     mutation_state="ROLLED_BACK", status="PASS"))

        snapshots = {sid: inspect(sid) for sid in sketches}
        save_path.parent.mkdir(parents=True, exist_ok=True)
        oid, saved = operation("nx_save_copy", "save", target_path=str(save_path), reopen=True)
        assert saved["saved"] and saved["reopened"]
        old_creds = creds
        creds = dict(ownership_id=saved["new_ownership_id"], binding_epoch=saved["new_binding_epoch"])
        assert all(creds[k] != old_creds[k] for k in creds)
        reopened = read("nx_inspect_part", **creds)
        assert len(reopened["sketches"]) == len(sketches) and len(reopened["bodies"]) == len(restored["bodies"])
        for sid, old in snapshots.items():
            assert not check_existing(old, inspect(sid))
        summary["cases"].append(dict(case="save-reopen", operation_id=oid,
                                     curve_counts=[len(s["geometry"]) for s in snapshots.values()], status="PASS"))
        summary["reopen_verified"] = True
    except Exception as exc:
        summary["error"] = str(exc)
        raise
    finally:
        try:
            if creds:
                state = read("nx_bridge_status")
                summary["halted"] = bool(summary.get("in_flight") or summary["halted"] or
                                         state["writes_halted"] or state["active_operations"])
                if not summary["halted"]:
                    ret = read("nx_return", **creds)
                    end = read("nx_bridge_status")
                    summary["return_status"] = dict(ownership_state=ret["ownership_state"],
                                                    safe_for_human=ret["safe_for_human"],
                                                    writes_halted=end["writes_halted"],
                                                    active_operations=end["active_operations"])
                    assert ret["ownership_state"] == "HUMAN_OWNED" and ret["safe_for_human"]
                    assert not end["writes_halted"] and end["active_operations"] == 0
        finally:
            if not args.bootstrap_only:
                (ev_dir / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
            client.close()
    assert not summary["halted"]
    print("V5_P3_T21_LIVE_PASS")


if __name__ == "__main__":
    main()
