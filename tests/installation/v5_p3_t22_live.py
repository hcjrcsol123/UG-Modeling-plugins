"""V5 P3 T22 UG11 live read-only preview acceptance (Situation 1 + Situation 2) via STDIO."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import time
import uuid

from v5_p3_t20_live import (
    McpClient, dot, find_line_by_world, local_to_world, pt_close, sketch_frame, wait_op,
)
from v5_p3_t22_t23_live import (
    ANG_TOL, POS_TOL, arc_point_world, cross3, dist3, norm3, normals_parallel,
    project_pt, redact, sweep_rad, vec3,
)


def plane_dist(pt: list[float], frame: dict) -> float:
    p = vec3(pt)
    o = vec3(frame["origin_mm"])
    n = norm3(frame["normal_world"])
    return abs(dot([p[i] - o[i] for i in range(3)], n))


def line_endpoints_match(out: dict, a: list[float], b: list[float], tol: float = POS_TOL) -> bool:
    s, e = out["start_world_mm"], out["end_world_mm"]
    return (pt_close(s, a, tol) and pt_close(e, b, tol)) or (pt_close(s, b, tol) and pt_close(e, a, tol))


def verify_sample_points_on_plane(pts: list[list[float]], frame: dict) -> None:
    assert len(pts) == 17, len(pts)
    for p in pts:
        assert plane_dist(p, frame) <= POS_TOL, (p, plane_dist(p, frame))


def verify_samples_on_ellipse(out: dict, frame: dict, tol: float = 1e-5) -> None:
    pts = out["sample_points_world_mm"]
    verify_sample_points_on_plane(pts, frame)
    c = vec3(out["center_world_mm"])
    a = float(out["major_radius_mm"])
    b = float(out["minor_radius_mm"])
    ux = norm3(out["major_axis_world"])
    uy = norm3(out["minor_axis_world"])
    for p in pts:
        d = [p[i] - c[i] for i in range(3)]
        x = dot(d, ux) / a
        y = dot(d, uy) / b
        assert abs(x * x + y * y - 1.0) <= tol, (p, x * x + y * y)


def oracle_projected_circle_length(radius: float, start_rad: float, sweep: float, src_x: list[float], src_y: list[float], target_n: list[float]) -> float:
    # Independent 2048-panel Simpson integration of ||Proj(dP/dt)||.
    n = norm3(target_n)
    ux, uy = norm3(src_x), norm3(src_y)
    panels = 2048
    h = 1.0 / panels
    total = 0.0
    abs_sw = abs(sweep)
    for i in range(panels + 1):
        ang = start_rad + sweep * (i * h)
        s, c = math.sin(ang), math.cos(ang)
        v = [radius * abs_sw * (-s * ux[k] + c * uy[k]) for k in range(3)]
        vn = dot(v, n)
        vp = [v[k] - vn * n[k] for k in range(3)]
        spd = math.sqrt(sum(q * q for q in vp))
        w = 1.0 if i in (0, panels) else (4.0 if i % 2 == 1 else 2.0)
        total += w * spd
    return total * h / 3.0


def oracle_projected_ellipse_params(a: float, axis_x: list[float], b: float, axis_y: list[float], target_frame: dict) -> tuple[float, float, list[float], float]:
    # Independent dense sampling of projected ellipse to measure exact semi-axes & full perimeter.
    n = norm3(target_frame["normal_world"])
    ux, uy = norm3(axis_x), norm3(axis_y)
    ap = [a * ux[k] - a * dot(ux, n) * n[k] for k in range(3)]
    bp = [b * uy[k] - b * dot(uy, n) * n[k] for k in range(3)]
    # 2x2 SVD with determinant identity (no cancellation).
    tx, ty = norm3(target_frame["x_axis_world"]), norm3(target_frame["y_axis_world"])
    ax, ay = dot(ap, tx), dot(ap, ty)
    bx, by = dot(bp, tx), dot(bp, ty)
    g11, g22, g12 = ax * ax + bx * bx, ay * ay + by * by, ax * ay + bx * by
    half = 0.5 * (g11 + g22)
    disc = math.sqrt(max(0.0, 0.25 * (g11 - g22) ** 2 + g12 * g12))
    s1 = math.sqrt(max(0.0, half + disc))
    s2 = abs(ax * by - ay * bx) / s1 if s1 > 0 else 0.0
    alpha = 0.5 * math.atan2(2.0 * g12, g11 - g22)
    u_maj = norm3([math.cos(alpha) * tx[k] + math.sin(alpha) * ty[k] for k in range(3)])
    # Full perimeter via 2048-panel Simpson on projected speed.
    panels = 2048
    h = math.tau / panels
    total = 0.0
    for i in range(panels + 1):
        t = i * h
        s, c = math.sin(t), math.cos(t)
        vp = [-s * ap[k] + c * bp[k] for k in range(3)]
        spd = math.sqrt(sum(q * q for q in vp))
        w = 1.0 if i in (0, panels) else (4.0 if i % 2 == 1 else 2.0)
        total += w * spd
    return s1, s2, u_maj, total * h / 3.0


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--mcp-json", required=True)
    parser.add_argument("--part", required=True)
    parser.add_argument("--clean-part", required=True)
    parser.add_argument("--evidence-dir", required=True)
    parser.add_argument("--bootstrap-only", action="store_true")
    parser.add_argument("--pid", type=int)
    parser.add_argument("--session-epoch")
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError("T22 acceptance requires Python assertions enabled")

    ev_dir = Path(args.evidence_dir)
    ev_dir.mkdir(parents=True, exist_ok=True)
    clean_path = Path(args.clean_part)
    assert not clean_path.exists(), f"clean-part already exists: {clean_path}"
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
        oid = f"v5p3t22-{label}-{uuid.uuid4().hex[:12]}"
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
            raise RuntimeError(("Unexpected outcome", label, oid, code))
        del summary["in_flight"]
        st = read("nx_bridge_status")
        if st["writes_halted"] or st["active_operations"]:
            summary["halted"] = True
            raise RuntimeError(("Unsafe bridge state", label, oid))
        if failure:
            assert err or body.get("state") == "FAILED", (label, body.get("state"))
            assert code == failure, (label, code, failure, body)
            return oid, code
        assert not err and body.get("state") == "SUCCEEDED", (label, code, body)
        return oid, res

    def create(name: str, label: str, **request) -> dict:
        _, prep = operation(name, "prep-" + label, revision_id=revision, **request)
        pid = prep["plan"].get("plan_id") or prep["plan_id"]
        oid, res = operation("nx_execute_plan", "exec-" + label, plan_id=pid)
        _, ver = operation("nx_verify_part", "verify-" + label, execute_operation_id=oid)
        assert ver["verified"], (label, ver)
        return res

    def assert_clean_unchanged(expected_rev: str) -> None:
        snap = read("nx_inspect_part", **creds)
        assert snap["revision_id"] == expected_rev, (snap["revision_id"], expected_rev)
        re = snap["read_effects"]
        assert re["is_modified_before_read"] is False and re["is_modified_after_read"] is False, re

    def assert_preview_envelope(prep: dict, expected_count: int, target_frame: dict) -> dict:
        plan = prep["plan"]
        assert plan["kind"] == "edit_sketch_projection"
        pv = plan["preview"]
        assert pv["preview_type"] == "orthogonal_projection_to_sketch_plane"
        assert pv["native_output_count"] == expected_count
        assert pv["numeric_preview_tolerance_mm"] == POS_TOL
        assert pv["numeric_preview_angle_tolerance_rad"] == ANG_TOL
        assert pv["source_snapshot"]["count"] == expected_count
        tf = pv["target_frame"]
        for k in ("origin_mm", "x_axis_world", "y_axis_world", "normal_world"):
            assert pt_close(tf[k], target_frame[k], POS_TOL), (k, tf[k], target_frame[k])
        outs = pv["expected_output_geometry"]
        assert len(outs) == expected_count
        by_id = {item["source_id"]: item for item in outs}
        assert len(by_id) == expected_count
        return by_id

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
        proj_sources_text = " ".join(caps["model_native_geometry_support"]["sketch_projection"]["prepare_supported_sources"]).lower()
        assert "trimmed circular" in proj_sources_text and "ellipse" in proj_sources_text and "spline" in proj_sources_text

        part0 = read("nx_inspect_part", **creds)
        revision = part0["revision_id"]
        faces = read("nx_query_faces", **creds, revision_id=revision, selector="all_planar")
        inclined_face, = [f for f in faces["candidates"] if abs(f["normal_world"][0]) > 0.1 and abs(f["normal_world"][2]) > 0.1]
        inc_n = norm3(inclined_face["normal_world"])
        cos_tilt = abs(dot([0., 0., 1.], inc_n))
        # Direction in XY plane that foreshortens by cos_tilt onto inclined_face (perpendicular to Z x inc_n).
        maj_on_slope = norm3(cross3([0., 0., 1.], inc_n))
        foreshorten_xy = norm3(cross3([0., 0., 1.], maj_on_slope))
        ell_to_circ_rot_deg = math.degrees(math.atan2(foreshorten_xy[1], foreshorten_xy[0])) % 360.0

        # === Fixture Construction (using verified P2/P3 tools, then save/reopen clean) ===
        res = create(
            "nx_prepare_sketch", "src-xy", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only",
            geometries=[
                {"id": "ln1", "type": "line", "start_mm": [2., 2.], "end_mm": [10., 6.]},
                {"id": "arc180", "type": "arc", "center_mm": [-16., 4.], "radius_mm": 3., "start_angle_deg": 270., "sweep_deg": 180.},
                {"id": "arc_neg", "type": "arc", "center_mm": [-26., 4.], "radius_mm": 3.5, "start_angle_deg": 60., "sweep_deg": -120.},
                {"id": "cir1", "type": "circle", "center_mm": [20., 18.], "diameter_mm": 6.},
                {"id": "ell1", "type": "ellipse", "center_mm": [-16., 16.], "major_radius_mm": 5., "minor_radius_mm": 3., "rotation_deg": 20.},
                {"id": "earc1", "type": "elliptical_arc", "center_mm": [-30., 16.], "major_radius_mm": 6., "minor_radius_mm": 3.5,
                 "rotation_deg": 15., "start_angle_deg": 20., "sweep_deg": 150.},
                # Tilted ellipse whose foreshortening onto inclined_face yields an exact circle of radius 5.0 mm!
                {"id": "ell_to_circ", "type": "ellipse", "center_mm": [-45., 0.],
                 "major_radius_mm": 5.0 / cos_tilt, "minor_radius_mm": 5.0, "rotation_deg": ell_to_circ_rot_deg},
                {"id": "spl1", "type": "spline", "interpolation_points_mm": [[0., -10.], [5., -7.], [10., -13.], [15., -9.]],
                 "degree": 3, "endpoint_condition": "unconstrained"},
            ],
        )
        src_xy_id, revision = res["sketch_id"], res["revision_id"]

        # XZ sketch strictly perpendicular (90 deg) to XY, including large 220 mm ellipse (tests sigma2 zero-cancellation)
        # and non-periodic elliptical arc whose apex at 0 deg lies inside the first sample interval [0, 1]!
        res = create(
            "nx_prepare_sketch", "src-xz", plane="XZ", origin_mm=[0., 0., 10.], constraint_mode="geometry_only",
            geometries=[
                {"id": "xz_cir", "type": "circle", "center_mm": [0., 0.], "diameter_mm": 8.},
                {"id": "xz_arc_fold", "type": "arc", "center_mm": [20., 0.], "radius_mm": 4., "start_angle_deg": 30., "sweep_deg": 180.},
                {"id": "xz_arc_mono", "type": "arc", "center_mm": [-20., 0.], "radius_mm": 4., "start_angle_deg": 20., "sweep_deg": 50.},
                {"id": "xz_ell", "type": "ellipse", "center_mm": [40., 0.], "major_radius_mm": 5., "minor_radius_mm": 2., "rotation_deg": 25.},
                {"id": "xz_big_ell", "type": "ellipse", "center_mm": [0., 60.], "major_radius_mm": 220., "minor_radius_mm": 40., "rotation_deg": 35.},
                {"id": "xz_earc_apex", "type": "elliptical_arc", "center_mm": [-60., 0.], "major_radius_mm": 20., "minor_radius_mm": 8.,
                 "rotation_deg": 0., "start_angle_deg": 358., "sweep_deg": 170.},
            ],
        )
        src_xz_id, revision = res["sketch_id"], res["revision_id"]

        # Solid bodies: D-shape (180-deg trimmed circular edge), rounded corner (90-deg fillet edge),
        # full cylinder, elliptic cylinder, closed spline body, and box.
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

        res = create(
            "nx_prepare_sketch", "cyl-sk", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only",
            geometries=[{"id": "cylc", "type": "circle", "center_mm": [45., 10.], "diameter_mm": 10.}],
        )
        cyl_sk_id, revision = res["sketch_id"], res["revision_id"]
        res = create("nx_prepare_extrude", "cyl-ext", sketch_id=cyl_sk_id, mode="create", direction="positive", extent="finite", depth_mm=8.)
        cyl_body_id, revision = res["body_id"], res["revision_id"]

        res = create(
            "nx_prepare_sketch", "ell-sk", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only",
            geometries=[{"id": "ell_solid", "type": "ellipse", "center_mm": [70., 10.], "major_radius_mm": 6., "minor_radius_mm": 3.5, "rotation_deg": 30.}],
        )
        ell_sk_id, revision = res["sketch_id"], res["revision_id"]
        res = create("nx_prepare_extrude", "ell-ext", sketch_id=ell_sk_id, mode="create", direction="positive", extent="finite", depth_mm=6.)
        ell_body_id, revision = res["body_id"], res["revision_id"]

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

        res = create(
            "nx_prepare_sketch", "box-sk", plane="XY", origin_mm=[0., 0., 0.], constraint_mode="geometry_only",
            geometries=[{"id": "boxr", "type": "rectangle", "corner_mm": [40., -20.], "width_mm": 10., "height_mm": 6.}],
        )
        box_sk_id, revision = res["sketch_id"], res["revision_id"]
        res = create("nx_prepare_extrude", "box-ext", sketch_id=box_sk_id, mode="create", direction="positive", extent="finite", depth_mm=7.)
        box_body_id, revision = res["body_id"], res["revision_id"]

        # Target sketches: XY offset (z=22), rotated-frame XY (z=24, x_axis=[0.6,0.8,0] for g12!=0 test), and 3D inclined planar face.
        res = create(
            "nx_prepare_sketch", "tgt-xy", plane="XY", origin_mm=[0., 0., 22.], constraint_mode="geometry_only",
            geometries=[{"id": "base", "type": "line", "start_mm": [-30., -10.], "end_mm": [-20., -10.]}],
        )
        tgt_xy_id, revision = res["sketch_id"], res["revision_id"]

        res = create(
            "nx_prepare_sketch", "tgt-xy-rot", origin_mm=[0., 0., 24.], normal=[0., 0., 1.], x_axis=[0.6, 0.8, 0.],
            constraint_mode="geometry_only", geometries=[],
        )
        tgt_xy_rot_id, revision = res["sketch_id"], res["revision_id"]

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

        # Save & reopen clean part so ALL T22 preview checks run with IsModified == False!
        clean_path.parent.mkdir(parents=True, exist_ok=True)
        _, saved = operation("nx_save_copy", "save-clean", target_path=str(clean_path), reopen=True)
        assert saved["saved"] and saved["reopened"]
        creds = {"ownership_id": saved["new_ownership_id"], "binding_epoch": saved["new_binding_epoch"]}

        part = read("nx_inspect_part", **creds)
        revision = part["revision_id"]
        assert_clean_unchanged(revision)

        d_body, = [b for b in part["bodies"] if b["journal_id"] == d_body_id]
        fillet_body, = [b for b in part["bodies"] if b["journal_id"] == fillet_body_id]
        cyl_body, = [b for b in part["bodies"] if b["journal_id"] == cyl_body_id]
        ell_body, = [b for b in part["bodies"] if b["journal_id"] == ell_body_id]
        spl_body, = [b for b in part["bodies"] if b["journal_id"] == spl_body_id]
        box_body, = [b for b in part["bodies"] if b["journal_id"] == box_body_id]

        d_arc_edge = [e["journal_id"] for e in d_body["edges"] if e["edge_type"] == "Circular"][0]
        fillet_arc_edge = [e["journal_id"] for e in fillet_body["edges"] if e["edge_type"] == "Circular"][0]
        cyl_circ_edge = [e["journal_id"] for e in cyl_body["edges"] if e["edge_type"] == "Circular"][0]
        ell_solid_edge = [e["journal_id"] for e in ell_body["edges"] if e["edge_type"] == "Elliptical"][0]
        spl_solid_edge = [e["journal_id"] for e in spl_body["edges"] if e["edge_type"] == "Spline"][0]

        src_xy = inspect_sk(src_xy_id)
        src_xy_f = sketch_frame(src_xy)
        ln1 = find_line_by_world(src_xy["geometry"], local_to_world((2., 2.), src_xy_f), local_to_world((10., 6.), src_xy_f))
        arc180, = [g for g in src_xy["geometry"] if g["kind"] == "ARC" and pt_close(g["center"], [-16., 4., 0.], POS_TOL)]
        arc_neg, = [g for g in src_xy["geometry"] if g["kind"] == "ARC" and pt_close(g["center"], [-26., 4., 0.], POS_TOL)]
        cir1, = [g for g in src_xy["geometry"] if g["kind"] == "ARC" and pt_close(g["center"], [20., 18., 0.], POS_TOL)]
        ell1, = [g for g in src_xy["geometry"] if g["kind"] == "ELLIPSE" and pt_close(g["center"], [-16., 16., 0.], POS_TOL)]
        ell_to_circ, = [g for g in src_xy["geometry"] if g["kind"] == "ELLIPSE" and pt_close(g["center"], [-45., 0., 0.], POS_TOL)]
        earc1, = [g for g in src_xy["geometry"] if g["kind"] == "ELLIPTICAL_ARC"]
        spl1, = [g for g in src_xy["geometry"] if g["kind"] == "SPLINE"]

        src_xz = inspect_sk(src_xz_id)
        xz_cir, = [g for g in src_xz["geometry"] if g["kind"] == "ARC" and abs(sweep_rad(g) - math.tau) <= ANG_TOL]
        xz_arc_fold, = [g for g in src_xz["geometry"] if g["kind"] == "ARC" and abs(sweep_rad(g) - math.pi) <= 1e-4]
        xz_arc_mono, = [g for g in src_xz["geometry"] if g["kind"] == "ARC" and abs(sweep_rad(g) - math.radians(50.)) <= 1e-4]
        xz_ell, = [g for g in src_xz["geometry"] if g["kind"] == "ELLIPSE" and abs(float(g["major_radius_mm"]) - 5.0) <= 1e-4]
        xz_big_ell, = [g for g in src_xz["geometry"] if g["kind"] == "ELLIPSE" and abs(float(g["major_radius_mm"]) - 220.0) <= 1e-4]
        xz_earc_apex, = [g for g in src_xz["geometry"] if g["kind"] == "ELLIPTICAL_ARC"]

        tgt_xy = inspect_sk(tgt_xy_id)
        tgt_xy_f = sketch_frame(tgt_xy)
        tgt_xy_base, = tgt_xy["geometry"]
        tgt_xy_rot_f = sketch_frame(inspect_sk(tgt_xy_rot_id))
        tgt_slope_f = sketch_frame(inspect_sk(tgt_slope_id))
        slope_n = norm3(tgt_slope_f["normal_world"])

        # === Case 1 (Situation 1): Parallel Trimmed Circular Solid Edges (180-deg D-shape & 90-deg Fillet) + Positive Line & Negative-Sweep Arc ===
        oid1, prep1 = operation(
            "nx_prepare_sketch_projection", "sit1-trimmed-circ-edges-parallel",
            revision_id=revision, sketch_id=tgt_xy_id,
            source_curve_ids=[d_arc_edge, fillet_arc_edge, ln1["journal_id"], arc_neg["journal_id"]],
            direction_xyz=[0., 0., 1.], associative=True,
        )
        outs1 = assert_preview_envelope(prep1, 4, tgt_xy_f)
        # 180-deg D-shape trimmed circular edge: verify endpoints, length, AND midpoint [50, -40, 22]!
        d_out = outs1[d_arc_edge]
        assert d_out["output_type"] == "Arc" and d_out["periodic"] is False
        assert pt_close(d_out["center_world_mm"], [45., -40., 22.], POS_TOL)
        assert abs(float(d_out["radius_mm"]) - 5.0) <= POS_TOL and abs(float(d_out["sweep_rad"]) - math.pi) <= ANG_TOL
        assert abs(float(d_out["length_mm"]) - 5.0 * math.pi) <= POS_TOL
        assert line_endpoints_match(d_out, [45., -45., 22.], [45., -35., 22.])
        d_mid_ang = float(d_out["start_angle_rad"]) + 0.5 * float(d_out["directed_sweep_rad"])
        d_c, d_ux, d_uy = vec3(d_out["center_world_mm"]), norm3(d_out["axis_x_world"]), norm3(d_out["axis_y_world"])
        d_mid = [d_c[k] + 5.0 * (math.cos(d_mid_ang) * d_ux[k] + math.sin(d_mid_ang) * d_uy[k]) for k in range(3)]
        assert pt_close(d_mid, [50., -40., 22.], POS_TOL), d_mid
        # 90-deg fillet edge: verify endpoints, length, AND midpoint [69 + 3*cos45, -38 + 3*sin45, 22]!
        f_out = outs1[fillet_arc_edge]
        assert f_out["output_type"] == "Arc" and f_out["periodic"] is False
        assert pt_close(f_out["center_world_mm"], [69., -38., 22.], POS_TOL)
        assert abs(float(f_out["radius_mm"]) - 3.0) <= POS_TOL and abs(float(f_out["sweep_rad"]) - math.pi / 2.0) <= ANG_TOL
        assert abs(float(f_out["length_mm"]) - 1.5 * math.pi) <= POS_TOL
        assert line_endpoints_match(f_out, [72., -38., 22.], [69., -35., 22.])
        f_mid_ang = float(f_out["start_angle_rad"]) + 0.5 * float(f_out["directed_sweep_rad"])
        f_c, f_ux, f_uy = vec3(f_out["center_world_mm"]), norm3(f_out["axis_x_world"]), norm3(f_out["axis_y_world"])
        f_mid = [f_c[k] + 3.0 * (math.cos(f_mid_ang) * f_ux[k] + math.sin(f_mid_ang) * f_uy[k]) for k in range(3)]
        assert pt_close(f_mid, [69. + 3. * math.sqrt(0.5), -38. + 3. * math.sqrt(0.5), 22.], POS_TOL), f_mid
        # Positive Line & negative-sweep arc check
        ln_out = outs1[ln1["journal_id"]]
        assert ln_out["output_type"] == "Line" and line_endpoints_match(ln_out, [2., 2., 22.], [10., 6., 22.])
        assert abs(float(ln_out["length_mm"]) - math.hypot(8.0, 4.0)) <= POS_TOL
        an_out = outs1[arc_neg["journal_id"]]
        assert an_out["output_type"] == "Arc" and abs(float(an_out["sweep_rad"]) - math.radians(120.)) <= ANG_TOL
        assert_clean_unchanged(revision)
        summary["cases"].append({"case": "sit1-trimmed-circ-edges-parallel", "operation_id": oid1, "status": "PASS"})

        # === Case 2 (Situation 2a): Tilted Circles, Arcs & Trimmed/Full Circular Solid Edges -> Exact Analytic Ellipse ===
        expected_maj_axis = norm3(cross3([0., 0., 1.], slope_n))
        tilted_circ_sources = [
            (cir1["journal_id"], 3.0, True, [20., 18., 0.], 0.0, math.tau),
            (arc180["journal_id"], 3.0, False, [-16., 4., 0.], math.radians(270.), math.pi),
            (d_arc_edge, 5.0, False, [45., -40., None], math.radians(270.), math.pi),
            (fillet_arc_edge, 3.0, False, [69., -38., None], 0.0, math.pi / 2.0),
            (cyl_circ_edge, 5.0, True, [45., 10., None], 0.0, math.tau),
        ]
        oid2, prep2 = operation(
            "nx_prepare_sketch_projection", "sit2a-tilted-circles-and-arcs",
            revision_id=revision, sketch_id=tgt_slope_id,
            source_curve_ids=[s[0] for s in tilted_circ_sources],
            direction_xyz=slope_n, associative=True,
        )
        outs2 = assert_preview_envelope(prep2, len(tilted_circ_sources), tgt_slope_f)
        for sid, rad, is_per, c_xy, s_ang, sw in tilted_circ_sources:
            out = outs2[sid]
            assert out["output_type"] == "Ellipse", (sid, out)
            assert bool(out["periodic"]) is is_per
            assert abs(float(out["major_radius_mm"]) - rad) <= POS_TOL
            assert abs(float(out["minor_radius_mm"]) - rad * cos_tilt) <= POS_TOL
            assert normals_parallel(out["major_axis_world"], expected_maj_axis)
            assert normals_parallel(out["plane_normal_world"], slope_n)
            verify_samples_on_ellipse(out, tgt_slope_f)
            exp_len = oracle_projected_circle_length(rad, s_ang, sw, [1., 0., 0.], [0., 1., 0.], slope_n)
            assert abs(float(out["length_mm"]) - exp_len) <= 1e-5, (sid, out["length_mm"], exp_len)
            if c_xy[2] is not None:
                exp_c = project_pt(c_xy, tgt_slope_f["origin_mm"], slope_n, slope_n)
                assert pt_close(out["center_world_mm"], exp_c, POS_TOL)
            else:
                # Solid edge lies on either z=0 or top face z=6/8 -> verify center matches one of the two projected centers.
                z_top = 8.0 if sid == cyl_circ_edge else 6.0
                c0 = project_pt([c_xy[0], c_xy[1], 0.0], tgt_slope_f["origin_mm"], slope_n, slope_n)
                c1 = project_pt([c_xy[0], c_xy[1], z_top], tgt_slope_f["origin_mm"], slope_n, slope_n)
                assert pt_close(out["center_world_mm"], c0, POS_TOL) or pt_close(out["center_world_mm"], c1, POS_TOL), (sid, out["center_world_mm"])
        arc180_mid_exp = project_pt(arc_point_world(arc180, 0.5), tgt_slope_f["origin_mm"], slope_n, slope_n)
        assert pt_close(outs2[arc180["journal_id"]]["sample_points_world_mm"][8], arc180_mid_exp, POS_TOL)
        assert_clean_unchanged(revision)
        summary["cases"].append({"case": "sit2a-tilted-circles-and-arcs", "operation_id": oid2, "count": len(tilted_circ_sources), "status": "PASS"})

        # === Case 3 (Situation 2b): Perpendicular (90-deg Edge-On) Circles, Arcs, Rotated Large Ellipse & Boundary-Apex Elliptical Arc -> Exact Line ===
        oid3, prep3 = operation(
            "nx_prepare_sketch_projection", "sit2b-edgeon-xz-to-xy",
            revision_id=revision, sketch_id=tgt_xy_id,
            source_curve_ids=[
                xz_cir["journal_id"], xz_arc_fold["journal_id"], xz_arc_mono["journal_id"],
                xz_ell["journal_id"], xz_earc_apex["journal_id"],
            ],
            direction_xyz=[0., 0., -2.], associative=False,
        )
        outs3 = assert_preview_envelope(prep3, 5, tgt_xy_f)
        oc = outs3[xz_cir["journal_id"]]
        assert oc["output_type"] == "Line" and oc.get("folded_edge_on") is True and abs(float(oc["length_mm"]) - 8.0) <= POS_TOL
        assert line_endpoints_match(oc, [-4., 0., 22.], [4., 0., 22.])

        of = outs3[xz_arc_fold["journal_id"]]
        x_f0, x_f1 = 20.0 - 4.0, 20.0 + 4.0 * math.cos(math.radians(30.))
        assert of["output_type"] == "Line" and of.get("folded_edge_on") is True and abs(float(of["length_mm"]) - (x_f1 - x_f0)) <= POS_TOL
        assert line_endpoints_match(of, [x_f0, 0., 22.], [x_f1, 0., 22.])

        om = outs3[xz_arc_mono["journal_id"]]
        x_m0, x_m1 = -20.0 + 4.0 * math.cos(math.radians(70.)), -20.0 + 4.0 * math.cos(math.radians(20.))
        assert om["output_type"] == "Line" and not om.get("folded_edge_on") and abs(float(om["length_mm"]) - (x_m1 - x_m0)) <= POS_TOL
        assert line_endpoints_match(om, [x_m0, 0., 22.], [x_m1, 0., 22.])

        oe = outs3[xz_ell["journal_id"]]
        half_w = math.sqrt((5.0 * math.cos(math.radians(25.))) ** 2 + (2.0 * math.sin(math.radians(25.))) ** 2)
        assert oe["output_type"] == "Line" and oe.get("folded_edge_on") is True and abs(float(oe["length_mm"]) - 2.0 * half_w) <= POS_TOL
        assert line_endpoints_match(oe, [40.0 - half_w, 0., 22.], [40.0 + half_w, 0., 22.])

        # Boundary-interval apex test: xz_earc_apex (start=358 deg, sweep=170 deg, a=20, center x=-60)
        # Apex at 0 deg (+20 -> x=-40) sits inside first sample interval [0, 1]; end at 168 deg -> x=-60 + 20*cos(168 deg).
        oa = outs3[xz_earc_apex["journal_id"]]
        x_a0 = -60.0 + 20.0 * math.cos(math.radians(168.))
        x_a1 = -60.0 + 20.0  # exact apex at theta = 0 deg!
        assert oa["output_type"] == "Line" and oa.get("folded_edge_on") is True and abs(float(oa["length_mm"]) - (x_a1 - x_a0)) <= POS_TOL, (oa, x_a1 - x_a0)
        assert line_endpoints_match(oa, [x_a0, 0., 22.], [x_a1, 0., 22.])

        # Large edge-on ellipse (major=220 mm) onto rotated-frame XY target sketch (x_axis=[0.6,0.8,0], g12 != 0): proves zero sigma2 cancellation!
        oid3b, prep3b = operation(
            "nx_prepare_sketch_projection", "sit2b-edgeon-big-ell-rotated-frame",
            revision_id=revision, sketch_id=tgt_xy_rot_id,
            source_curve_ids=[xz_big_ell["journal_id"]],
            direction_xyz=[0., 0., 1.], associative=False,
        )
        outs3b = assert_preview_envelope(prep3b, 1, tgt_xy_rot_f)
        ob = outs3b[xz_big_ell["journal_id"]]
        big_hw = math.sqrt((220.0 * math.cos(math.radians(35.))) ** 2 + (40.0 * math.sin(math.radians(35.))) ** 2)
        assert ob["output_type"] == "Line" and ob.get("folded_edge_on") is True and abs(float(ob["length_mm"]) - 2.0 * big_hw) <= POS_TOL, ob
        assert line_endpoints_match(ob, [-big_hw, 0., 24.], [big_hw, 0., 24.])
        assert_clean_unchanged(revision)
        summary["cases"].append({"case": "sit2b-edgeon-xz-to-xy", "operation_id": oid3, "rotated_big_ell_op": oid3b, "status": "PASS"})

        # === Case 4 (Situation 2c): Ellipses, Elliptical Arcs, Elliptical Solid Edge (Parallel & Tilted) + Tilted Ellipse -> Exact Circle ===
        oid4p, prep4p = operation(
            "nx_prepare_sketch_projection", "sit2c-ellipses-parallel",
            revision_id=revision, sketch_id=tgt_xy_id,
            source_curve_ids=[ell1["journal_id"], earc1["journal_id"], ell_solid_edge],
            direction_xyz=[0., 0., 1.], associative=True,
        )
        outs4p = assert_preview_envelope(prep4p, 3, tgt_xy_f)
        for sid, a, b, rot_deg, is_per, exp_c in [
            (ell1["journal_id"], 5.0, 3.0, 20.0, True, [-16., 16., 22.]),
            (earc1["journal_id"], 6.0, 3.5, 15.0, False, [-30., 16., 22.]),
            (ell_solid_edge, 6.0, 3.5, 30.0, True, [70., 10., 22.]),
        ]:
            out = outs4p[sid]
            assert out["output_type"] == "Ellipse" and bool(out["periodic"]) is is_per
            assert pt_close(out["center_world_mm"], exp_c, POS_TOL)
            assert abs(float(out["major_radius_mm"]) - a) <= POS_TOL and abs(float(out["minor_radius_mm"]) - b) <= POS_TOL
            th = math.radians(rot_deg)
            assert normals_parallel(out["major_axis_world"], [math.cos(th), math.sin(th), 0.])
            verify_samples_on_ellipse(out, tgt_xy_f)
            if is_per:
                _, _, _, perim = oracle_projected_ellipse_params(a, [math.cos(th), math.sin(th), 0.], b, [-math.sin(th), math.cos(th), 0.], tgt_xy_f)
                assert abs(float(out["length_mm"]) - perim) <= 1e-5, (sid, out["length_mm"], perim)

        oid4t, prep4t = operation(
            "nx_prepare_sketch_projection", "sit2c-ellipses-tilted",
            revision_id=revision, sketch_id=tgt_slope_id,
            source_curve_ids=[ell1["journal_id"], earc1["journal_id"], ell_solid_edge, ell_to_circ["journal_id"]],
            direction_xyz=slope_n, associative=True,
        )
        outs4t = assert_preview_envelope(prep4t, 4, tgt_slope_f)
        for sid, a, b, rot_deg, is_per in [
            (ell1["journal_id"], 5.0, 3.0, 20.0, True),
            (earc1["journal_id"], 6.0, 3.5, 15.0, False),
            (ell_solid_edge, 6.0, 3.5, 30.0, True),
        ]:
            th = math.radians(rot_deg)
            ax = [math.cos(th), math.sin(th), 0.]
            ay = [-math.sin(th), math.cos(th), 0.]
            s1, s2, u_maj, perim = oracle_projected_ellipse_params(a, ax, b, ay, tgt_slope_f)
            out = outs4t[sid]
            assert out["output_type"] == "Ellipse" and bool(out["periodic"]) is is_per
            assert abs(float(out["major_radius_mm"]) - s1) <= POS_TOL, (sid, out["major_radius_mm"], s1)
            assert abs(float(out["minor_radius_mm"]) - s2) <= POS_TOL, (sid, out["minor_radius_mm"], s2)
            assert normals_parallel(out["major_axis_world"], u_maj)
            verify_samples_on_ellipse(out, tgt_slope_f)
            if is_per:
                assert abs(float(out["length_mm"]) - perim) <= 1e-5, (sid, out["length_mm"], perim)

        # Tilted ellipse projecting to exact circle (radius=5.0, length=10*pi)!
        ec_out = outs4t[ell_to_circ["journal_id"]]
        assert ec_out["output_type"] == "Arc" and ec_out["periodic"] is True, ec_out
        assert abs(float(ec_out["radius_mm"]) - 5.0) <= POS_TOL
        assert abs(float(ec_out["length_mm"]) - 10.0 * math.pi) <= 1e-5
        assert_clean_unchanged(revision)
        summary["cases"].append({"case": "sit2c-ellipses-parallel-and-tilted", "parallel_op": oid4p, "tilted_op": oid4t, "status": "PASS"})

        # === Case 5 (Situation 2d): Sketch Splines & Solid Spline Edges (Parallel & Tilted) ===
        oid5p, prep5p = operation(
            "nx_prepare_sketch_projection", "sit2d-splines-parallel",
            revision_id=revision, sketch_id=tgt_xy_id,
            source_curve_ids=[spl1["journal_id"], spl_solid_edge],
            direction_xyz=[0., 0., 1.], associative=True,
        )
        outs5p = assert_preview_envelope(prep5p, 2, tgt_xy_f)
        snap5p = {s["journal_id"]: s for s in prep5p["plan"]["preview"]["source_snapshot"]["sources"]}
        for sid in (spl1["journal_id"], spl_solid_edge):
            out = outs5p[sid]
            assert out["output_type"] == "Spline"
            # Parallel planar spline projected length MUST equal exact native source length!
            assert abs(float(out["length_mm"]) - float(snap5p[sid]["length_mm"])) <= POS_TOL
            verify_sample_points_on_plane(out["sample_points_world_mm"], tgt_xy_f)
        s1_out = outs5p[spl1["journal_id"]]
        assert line_endpoints_match(s1_out, [0., -10., 22.], [15., -9., 22.])

        oid5t, prep5t = operation(
            "nx_prepare_sketch_projection", "sit2d-splines-tilted",
            revision_id=revision, sketch_id=tgt_slope_id,
            source_curve_ids=[spl1["journal_id"], spl_solid_edge],
            direction_xyz=slope_n, associative=False,
        )
        outs5t = assert_preview_envelope(prep5t, 2, tgt_slope_f)
        snap5t = {s["journal_id"]: s for s in prep5t["plan"]["preview"]["source_snapshot"]["sources"]}
        for sid in (spl1["journal_id"], spl_solid_edge):
            out = outs5t[sid]
            assert out["output_type"] == "Spline"
            chord = dist3(out["start_world_mm"], out["end_world_mm"])
            assert chord < float(out["length_mm"]) < float(snap5t[sid]["length_mm"]), (sid, chord, out["length_mm"], snap5t[sid]["length_mm"])
            verify_sample_points_on_plane(out["sample_points_world_mm"], tgt_slope_f)
        e0 = project_pt([0., -10., 0.], tgt_slope_f["origin_mm"], slope_n, slope_n)
        e1 = project_pt([15., -9., 0.], tgt_slope_f["origin_mm"], slope_n, slope_n)
        assert line_endpoints_match(outs5t[spl1["journal_id"]], e0, e1)
        assert_clean_unchanged(revision)
        summary["cases"].append({"case": "sit2d-splines-parallel-and-tilted", "parallel_op": oid5p, "tilted_op": oid5t, "status": "PASS"})

        # === Case 6: Rejections & Zero Dirty State ===
        vert_edge = None
        for idx, edge_rec in enumerate(box_body["edges"]):
            if edge_rec["edge_type"] != "Linear":
                continue
            eid = edge_rec["journal_id"]
            oid_p = f"v5p3t22-probe-{idx}-{uuid.uuid4().hex[:8]}"
            err, body = client.call(
                "nx_prepare_sketch_projection",
                dict(creds, operation_id=oid_p, revision_id=revision, sketch_id=tgt_xy_id,
                     source_curve_ids=[eid], direction_xyz=[0., 0., 1.], associative=False),
            )
            if body.get("state") in {"QUEUED", "RUNNING"}:
                body = wait_op(client, oid_p)
            code = (body.get("error") or (body.get("operation") or {}).get("error") or {}).get("code")
            if code == "DEGENERATE_PROJECTION":
                vert_edge = eid
                break
        assert vert_edge is not None

        for label, sid, sids, dvec, exp_code in [
            ("reject-direction", tgt_xy_id, [ln1["journal_id"]], [1., 0., 1.], "UNSUPPORTED_DIRECTION"),
            ("reject-same-sketch", tgt_xy_id, [tgt_xy_base["journal_id"]], [0., 0., 1.], "SKETCH_SOURCE_TARGET_MISMATCH"),
            ("reject-degenerate-vert-edge", tgt_xy_id, [vert_edge], [0., 0., 1.], "DEGENERATE_PROJECTION"),
            ("reject-missing-source", tgt_xy_id, ["MISSING_999"], [0., 0., 1.], "SOURCE_NOT_FOUND"),
        ]:
            oid_r, code_r = operation(
                "nx_prepare_sketch_projection", label,
                revision_id=revision, sketch_id=sid, source_curve_ids=sids,
                direction_xyz=dvec, associative=False, failure=exp_code,
            )
            assert_clean_unchanged(revision)
            summary["cases"].append({"case": label, "operation_id": oid_r, "expected_error": code_r, "status": "PASS"})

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
    print("V5_P3_T22_LIVE_PASS")


if __name__ == "__main__":
    main()
