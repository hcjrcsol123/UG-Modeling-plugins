from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import subprocess
import sys
import time
import uuid


class McpClient:
    def __init__(self, command: list[str], log_path: Path):
        self.proc = subprocess.Popen(
            command,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
            bufsize=1,
        )
        self.req_id = 0
        self.log = log_path.open("a", encoding="utf-8")

    def _record(self, event: str, **fields):
        def scrub(v):
            if isinstance(v, dict):
                return {k: ("<redacted>" if "ownership_id" in k else scrub(val)) for k, val in v.items()}
            if isinstance(v, list):
                return [scrub(x) for x in v]
            return v
        self.log.write(json.dumps(scrub({"ts": time.time(), "event": event, **fields}), ensure_ascii=False) + "\n")
        self.log.flush()

    def _send(self, payload: dict) -> dict:
        assert self.proc.stdin and self.proc.stdout
        self.proc.stdin.write(json.dumps(payload, ensure_ascii=False) + "\n")
        self.proc.stdin.flush()
        line = self.proc.stdout.readline()
        if not line:
            err = self.proc.stderr.read() if self.proc.stderr else ""
            raise RuntimeError(f"MCP EOF; stderr={err}")
        return json.loads(line)

    def initialize(self):
        self.req_id += 1
        resp = self._send({
            "jsonrpc": "2.0", "id": self.req_id, "method": "initialize",
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "v5-p3-t20", "version": "1"}},
        })
        assert resp["result"]["protocolVersion"] == "2025-11-25"
        assert self.proc.stdin
        self.proc.stdin.write(json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}}) + "\n")
        self.proc.stdin.flush()

    def call(self, name: str, arguments: dict) -> tuple[bool, dict]:
        self.req_id += 1
        self._record("call", tool=name, operation_id=arguments.get("operation_id"), arguments=arguments)
        resp = self._send({
            "jsonrpc": "2.0", "id": self.req_id, "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })
        if "error" in resp:
            self._record("rpc_error", tool=name, error=resp["error"])
            raise RuntimeError(f"JSON-RPC error on {name}: {resp['error']}")
        res = resp["result"]
        is_err = bool(res.get("isError"))
        body = res.get("structuredContent", {})
        self._record("result", tool=name, is_error=is_err, state=body.get("state"), error=body.get("error"))
        return is_err, body

    def close(self):
        try:
            if self.proc.stdin:
                self.proc.stdin.close()
            self.proc.wait(timeout=8)
        finally:
            self.log.close()


def op_id(tag: str) -> str:
    return f"v5p3t20-{tag}-{uuid.uuid4().hex[:12]}"


def wait_op(client: McpClient, oid: str) -> dict:
    for _ in range(40):
        is_err, body = client.call("nx_get_operation", {"operation_id": oid})
        if is_err:
            return body
        if body.get("state") not in {"QUEUED", "RUNNING"}:
            return body
        time.sleep(0.25)
    raise RuntimeError(f"Timed out waiting for operation {oid}")


def fval(v) -> float:
    return float(v)


def vec_f(seq) -> list[float]:
    return [float(x) for x in seq]


def dist(a: list[float], b: list[float]) -> float:
    return math.sqrt(sum((x - y) ** 2 for x, y in zip(a, b)))


def pt_close(a: list[float], b: list[float], tol: float = 1e-6) -> bool:
    return dist(vec_f(a), vec_f(b)) <= tol


def dot(a: list[float], b: list[float]) -> float:
    return sum(x * y for x, y in zip(a, b))


def world_to_local(pt: list[float], frame: dict) -> tuple[float, float]:
    o = vec_f(frame["origin_mm"])
    x = vec_f(frame["x_axis_world"])
    y = vec_f(frame["y_axis_world"])
    n = vec_f(frame["normal_world"])
    d = [pt[i] - o[i] for i in range(3)]
    assert abs(dot(d, n)) <= 1e-5, f"point {pt} off sketch plane"
    return dot(d, x), dot(d, y)


def local_to_world(xy: tuple[float, float], frame: dict) -> list[float]:
    o = vec_f(frame["origin_mm"])
    x = vec_f(frame["x_axis_world"])
    y = vec_f(frame["y_axis_world"])
    return [o[i] + xy[0] * x[i] + xy[1] * y[i] for i in range(3)]


def apply_transform_pt(xy: tuple[float, float], tf: dict) -> tuple[float, float]:
    px, py = xy
    kind = tf["kind"]
    if kind == "translation" or kind == "identity":
        tx, ty = tf["tx"], tf["ty"]
        return px + tx, py + ty
    if kind == "rotation":
        cx, cy = tf["cx"], tf["cy"]
        ang = tf["angle_rad"]
        c, s = math.cos(ang), math.sin(ang)
        rx, ry = px - cx, py - cy
        return cx + c * rx - s * ry, cy + s * rx + c * ry
    if kind == "reflection":
        ax, ay = tf["ax"], tf["ay"]
        dx, dy = tf["dx"], tf["dy"]
        vx, vy = px - ax, py - ay
        proj = vx * dx + vy * dy
        return ax + 2.0 * proj * dx - vx, ay + 2.0 * proj * dy - vy
    raise AssertionError(f"Unknown transform kind {kind}")


def find_line_by_world(geoms: list[dict], p1: list[float], p2: list[float]) -> dict:
    for g in geoms:
        if g.get("kind") != "LINE":
            continue
        if (pt_close(g["start"], p1, 1e-4) and pt_close(g["end"], p2, 1e-4)) or (
            pt_close(g["start"], p2, 1e-4) and pt_close(g["end"], p1, 1e-4)
        ):
            return g
    raise AssertionError(f"Line {p1}->{p2} not found")


def build_oracle_positions(mode: str, req: dict, axis_local: tuple[tuple[float, float], tuple[float, float]] | None) -> list[dict]:
    positions: list[dict] = []
    if mode == "linear":
        dx, dy = req["direction_xy"]
        nrm = math.hypot(dx, dy)
        ux, uy = dx / nrm, dy / nrm
        for i in range(req["instance_count"]):
            positions.append({
                "position_index": i, "x_idx": None, "y_idx": None,
                "tf": {"kind": "translation", "m": [[1, 0], [0, 1]], "tx": ux * req["spacing_mm"] * i, "ty": uy * req["spacing_mm"] * i},
            })
    elif mode == "rectangular":
        dx0, dy0 = req["direction_x_xy"]
        nx0 = math.hypot(dx0, dy0)
        ux, uy = dx0 / nx0, dy0 / nx0
        dx1, dy1 = req["direction_y_xy"]
        nx1 = math.hypot(dx1, dy1)
        vx, vy = dx1 / nx1, dy1 / nx1
        for y in range(req["count_y"]):
            for x in range(req["count_x"]):
                positions.append({
                    "position_index": y * req["count_x"] + x, "x_idx": x, "y_idx": y,
                    "tf": {
                        "kind": "translation", "m": [[1, 0], [0, 1]],
                        "tx": ux * req["spacing_x_mm"] * x + vx * req["spacing_y_mm"] * y,
                        "ty": uy * req["spacing_x_mm"] * x + vy * req["spacing_y_mm"] * y,
                    },
                })
    elif mode == "circular":
        cx, cy = req["center_xy"]
        for i in range(req["instance_count"]):
            ang = math.radians(req["angle_step_deg"] * i)
            c, s = math.cos(ang), math.sin(ang)
            positions.append({
                "position_index": i, "x_idx": None, "y_idx": None,
                "tf": {"kind": "rotation", "m": [[c, -s], [s, c]], "tx": 0.0, "ty": 0.0, "cx": cx, "cy": cy, "angle_rad": ang, "angle_deg": req["angle_step_deg"] * i},
            })
    elif mode == "mirror":
        assert axis_local is not None
        (ax0, ay0), (ax1, ay1) = axis_local
        nrm = math.hypot(ax1 - ax0, ay1 - ay0)
        dx, dy = (ax1 - ax0) / nrm, (ay1 - ay0) / nrm
        positions.append({
            "position_index": 0, "x_idx": None, "y_idx": None,
            "tf": {"kind": "identity", "m": [[1, 0], [0, 1]], "tx": 0.0, "ty": 0.0},
        })
        positions.append({
            "position_index": 1, "x_idx": None, "y_idx": None,
            "tf": {
                "kind": "reflection",
                "m": [[2 * dx * dx - 1, 2 * dx * dy], [2 * dx * dy, 2 * dy * dy - 1]],
                "tx": 0.0, "ty": 0.0,
                "ax": ax0, "ay": ay0, "ax1": ax1, "ay1": ay1, "dx": dx, "dy": dy,
            },
        })
    else:
        raise AssertionError(f"Unsupported mode {mode}")
    return positions


def verify_preview_oracle(
    plan: dict,
    mode: str,
    req: dict,
    frame: dict,
    source_records_by_id: dict[str, dict],
    axis_local: tuple[tuple[float, float], tuple[float, float]] | None,
) -> None:
    positions = build_oracle_positions(mode, req, axis_local)
    source_ids = req["source_curve_ids"]
    expected_pos_count = len(positions)
    expected_out_count = (expected_pos_count - 1) * len(source_ids)

    assert plan["kind"] == "edit_sketch_pattern"
    assert plan["mode"] == mode
    assert plan["source_curve_ids"] == source_ids
    assert plan["axis_curve_id"] == (req["axis_curve_id"] if mode == "mirror" else None)
    assert plan["expected_pattern_instance_count"] == expected_pos_count
    assert plan["expected_output_curve_count"] == expected_out_count

    pv = plan["preview"]
    assert pv["preview_type"] == "explicit_source_geometry_and_pattern_transforms"
    assert pv["native_geometry_evaluation"] == "deferred_until_atomic_execute"
    assert pv["expected_pattern_instance_count"] == expected_pos_count
    assert pv["expected_output_curve_count"] == expected_out_count
    assert pv["mirror_axis_curve_id"] == (req["axis_curve_id"] if mode == "mirror" else None)
    assert len(pv["source_curves"]) == len(source_ids)

    instances = plan["expected_instances"]
    assert len(instances) == expected_pos_count * len(source_ids)
    assert len(pv["expected_instances"]) == len(instances)

    # Index preview source geometries (which already come from live NX readback)
    pv_src = {item["source_curve_id"]: item for item in pv["source_curves"]}
    idx = 0
    for sid in source_ids:
        src_item = pv_src[sid]
        src_geom = src_item["geometry"]
        insp = source_records_by_id[sid]
        if insp["kind"] == "LINE":
            assert src_item["object_type"] == "Line"
            assert pt_close(src_geom["start_mm"], insp["start"], 1e-6)
            assert pt_close(src_geom["end_mm"], insp["end"], 1e-6)
        else:
            assert src_item["object_type"] == "Arc"
            assert pt_close(src_geom["center_mm"], insp["center"], 1e-6)
            assert abs(fval(src_geom["radius_mm"]) - float(insp["radius_mm"])) <= 1e-6

        s_xy = (fval(src_geom["start_xy_mm"][0]), fval(src_geom["start_xy_mm"][1]))
        e_xy = (fval(src_geom["end_xy_mm"][0]), fval(src_geom["end_xy_mm"][1]))
        is_arc = src_item["object_type"] == "Arc"
        if is_arc:
            c_xy = (fval(src_geom["center_xy_mm"][0]), fval(src_geom["center_xy_mm"][1]))
            m_xy = (fval(src_geom["midpoint_xy_mm"][0]), fval(src_geom["midpoint_xy_mm"][1]))
            src_normal = vec_f(src_geom["plane_normal_world"])

        for pos in positions:
            inst = instances[idx]
            idx += 1
            assert inst["source_curve_id"] == sid
            assert inst["position_index"] == pos["position_index"]
            assert inst["position_x_index"] == pos["x_idx"]
            assert inst["position_y_index"] == pos["y_idx"]
            assert inst["is_source_instance"] == (pos["position_index"] == 0)

            got_tf = inst["transform"]
            exp_tf = pos["tf"]
            assert got_tf["kind"] == exp_tf["kind"]
            for r in range(2):
                for c in range(2):
                    assert abs(fval(got_tf["matrix_2x2"][r][c]) - exp_tf["m"][r][c]) <= 1e-7
            assert pt_close(got_tf["translation_xy_mm"], [exp_tf["tx"], exp_tf["ty"]], 1e-6)
            if exp_tf["kind"] == "rotation":
                assert pt_close(got_tf["center_xy_mm"], [exp_tf["cx"], exp_tf["cy"]], 1e-6)
                assert abs(fval(got_tf["angle_rad"]) - exp_tf["angle_rad"]) <= 1e-7
                assert abs(fval(got_tf["angle_deg"]) - exp_tf["angle_deg"]) <= 1e-6
            elif exp_tf["kind"] == "reflection":
                assert pt_close(got_tf["axis_start_xy_mm"], [exp_tf["ax"], exp_tf["ay"]], 1e-6)
                assert pt_close(got_tf["axis_end_xy_mm"], [exp_tf["ax1"], exp_tf["ay1"]], 1e-6)
                assert pt_close(got_tf["axis_direction_xy"], [exp_tf["dx"], exp_tf["dy"]], 1e-7)

            rec = inst["expected_curve_record"]
            exp_s_xy = apply_transform_pt(s_xy, exp_tf)
            exp_e_xy = apply_transform_pt(e_xy, exp_tf)
            assert pt_close(rec["start_xy_mm"], list(exp_s_xy), 1e-6)
            assert pt_close(rec["end_xy_mm"], list(exp_e_xy), 1e-6)
            assert pt_close(rec["start_mm"], local_to_world(exp_s_xy, frame), 1e-6)
            assert pt_close(rec["end_mm"], local_to_world(exp_e_xy, frame), 1e-6)
            assert abs(fval(rec["length_mm"]) - fval(src_geom["length_mm"])) <= 1e-6

            if is_arc:
                exp_c_xy = apply_transform_pt(c_xy, exp_tf)
                exp_m_xy = apply_transform_pt(m_xy, exp_tf)
                assert pt_close(rec["center_xy_mm"], list(exp_c_xy), 1e-6)
                assert pt_close(rec["center_mm"], local_to_world(exp_c_xy, frame), 1e-6)
                assert pt_close(rec["midpoint_xy_mm"], list(exp_m_xy), 1e-6)
                assert pt_close(rec["midpoint_mm"], local_to_world(exp_m_xy, frame), 1e-6)
                assert abs(fval(rec["radius_mm"]) - fval(src_geom["radius_mm"])) <= 1e-6
                assert abs(fval(rec["sweep_rad"]) - fval(src_geom["sweep_rad"])) <= 1e-7
                assert rec["full_circle"] is src_geom["full_circle"]
                got_normal = vec_f(rec["plane_normal_world"])
                expected_sign = -1.0 if exp_tf["kind"] == "reflection" else 1.0
                assert abs(dot(got_normal, src_normal) - expected_sign) <= 1e-7


def sketch_frame(sk: dict) -> dict:
    sf = sk.get("support_frame")
    if isinstance(sf, dict) and all(k in sf for k in ("origin_mm", "x_axis_world", "y_axis_world", "normal_world")):
        return sf
    return {
        "origin_mm": sk["origin"],
        "x_axis_world": sk["x_axis"],
        "y_axis_world": sk["y_axis"],
        "normal_world": sk["normal"],
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--mcp-json", required=True)
    parser.add_argument("--part", required=True)
    parser.add_argument("--saved-base-part")
    parser.add_argument("--evidence-dir", required=True)
    parser.add_argument("--bootstrap-only", action="store_true")
    parser.add_argument("--pid", type=int)
    parser.add_argument("--session-epoch")
    args = parser.parse_args()

    ev_dir = Path(args.evidence_dir)
    ev_dir.mkdir(parents=True, exist_ok=True)
    reg = json.loads(Path(args.mcp_json).read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    cmd = [reg["command"], *reg["args"]]

    client = McpClient(cmd, ev_dir / ("bootstrap.jsonl" if args.bootstrap_only else "events.jsonl"))
    try:
        client.initialize()
        if args.bootstrap_only:
            for _ in range(10):
                _, ready = client.call("nx_ensure_ready", {})
                if ready.get("ready"):
                    _, st = client.call("nx_bridge_status", {})
                    ident = {k: st[k] for k in ("pid", "session_epoch", "load_instance_id", "ownership_state", "model_adapter_scope")}
                    (ev_dir / "bridge-identity.json").write_text(json.dumps(ident, indent=2), encoding="utf-8")
                    return 0
                if ready.get("state") != "STARTING":
                    raise RuntimeError(f"nx_ensure_ready failed: {ready}")
                time.sleep(1.5)
            raise RuntimeError("nx_ensure_ready timed out")

        # Pre-takeover status & capabilities check
        err, st = client.call("nx_bridge_status", {})
        assert not err and st["model_sketch_pattern_adapter_available"] is True and st["model_sketch_pattern_write_enabled"] is False, st
        err, caps = client.call("nx_get_capabilities", {})
        assert not err, caps
        assert caps["model_sketch_pattern_adapter_available"] is True
        assert caps["model_sketch_pattern_write_enabled"] is False
        assert "operation.prepare_sketch_pattern" in caps["available_operations"]
        assert "operation.edit_sketch_pattern" not in caps["available_operations"]
        assert "operation.prepare_sketch_pattern" in caps["model_native_geometry_support"]["prepare_operations"]
        assert caps["model_native_geometry_support"]["sketch_pattern"]["write_enabled"] is False

        err, to = client.call("nx_takeover", {
            "expected_pid": args.pid,
            "expected_session_epoch": args.session_epoch,
            "expected_part_path": args.part,
            "artifact_scope": "saved_independent_copy",
            "authorize": True,
        })
        assert not err, to
        owner, epoch = to["ownership_id"], to["binding_epoch"]
        summary = {"cases": [], "capabilities_checked": True}

        try:
            # Post-takeover capabilities check: write_enabled for sketch_pattern MUST remain False in T20!
            err, st_ai = client.call("nx_bridge_status", {})
            assert not err and st_ai["ownership_state"] == "AI_OWNED"
            assert st_ai["model_sketch_pattern_adapter_available"] is True
            assert st_ai["model_sketch_pattern_write_enabled"] is False
            err, caps_ai = client.call("nx_get_capabilities", {})
            assert not err
            assert caps_ai["model_write_enabled"] is True
            assert caps_ai["model_sketch_pattern_adapter_available"] is True
            assert caps_ai["model_sketch_pattern_write_enabled"] is False
            assert "operation.edit_sketch_pattern" not in caps_ai["available_operations"]

            err, part = client.call("nx_inspect_part", {"ownership_id": owner, "binding_epoch": epoch})
            assert not err
            rev = part["revision_id"]

            err, faces = client.call("nx_query_faces", {
                "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev, "selector": "all_planar",
            })
            assert not err
            inclined = [f for f in faces["candidates"] if abs(f["normal_world"][0]) > 0.1 and abs(f["normal_world"][2]) > 0.1][0]

            # Sketch 1: XY plane with Line, partial Arc, wrap-around partial Arc, full Circle, oblique mirror axis Line, Ellipse, Spline
            oid1 = op_id("prep-sk1")
            err, prep1 = client.call("nx_prepare_sketch", {
                "operation_id": oid1, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev,
                "plane": "XY", "origin_mm": [0.0, 0.0, 0.0], "constraint_mode": "geometry_only",
                "geometries": [
                    {"id": "l1", "type": "line", "start_mm": [0.0, 0.0], "end_mm": [10.0, 0.0]},
                    {"id": "a1", "type": "arc", "center_mm": [10.0, 5.0], "radius_mm": 5.0, "start_angle_deg": 270.0, "sweep_deg": 90.0},
                    {"id": "a2", "type": "arc", "center_mm": [0.0, 15.0], "radius_mm": 4.0, "start_angle_deg": 300.0, "sweep_deg": 120.0},
                    {"id": "c1", "type": "circle", "center_mm": [5.0, 5.0], "diameter_mm": 6.0},
                    {"id": "ax1", "type": "line", "start_mm": [20.0, -5.0], "end_mm": [26.0, 3.0]},
                    {"id": "e1", "type": "ellipse", "center_mm": [-10.0, 5.0], "major_radius_mm": 3.0, "minor_radius_mm": 1.5, "rotation_deg": 0.0},
                    {
                        "id": "sp1", "type": "spline", "degree": 3, "endpoint_condition": "unconstrained",
                        "interpolation_points_mm": [[-15.0, 0.0], [-12.0, 3.0], [-9.0, 1.0], [-6.0, 4.0]],
                    },
                ],
            })
            assert not err, prep1
            prep1 = wait_op(client, oid1) if prep1.get("state") in {"QUEUED", "RUNNING"} else prep1
            assert prep1["state"] == "SUCCEEDED", prep1
            plan1_id = (prep1["result"].get("plan") or {}).get("plan_id") or prep1["result"].get("plan_id")

            eoid1 = op_id("exec-sk1")
            err, ex1 = client.call("nx_execute_plan", {
                "operation_id": eoid1, "ownership_id": owner, "binding_epoch": epoch, "plan_id": plan1_id,
            })
            assert not err, ex1
            ex1 = wait_op(client, eoid1) if ex1.get("state") in {"QUEUED", "RUNNING"} else ex1
            assert ex1["state"] == "SUCCEEDED", ex1
            sk1_id = ex1["result"]["sketch_id"]
            rev = ex1["result"]["revision_id"]

            # Sketch 2: 3D inclined face with legacy_driving closed rectangle + mirror axis line
            oid2 = op_id("prep-sk2")
            err, prep2 = client.call("nx_prepare_sketch", {
                "operation_id": oid2, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev,
                "support_face_id": inclined["face_journal_id"], "support_face_tag": inclined["face_tag"],
                "origin_mm": inclined["centroid_mm"], "x_axis": [0.0, 1.0, 0.0],
                "constraint_mode": "legacy_driving",
                "geometries": [
                    {"id": "r1", "type": "rectangle", "corner_mm": [-4.0, -3.0], "width_mm": 8.0, "height_mm": 6.0},
                    {"id": "ax2", "type": "line", "start_mm": [6.0, -4.0], "end_mm": [6.0, 4.0]},
                ],
            })
            assert not err, prep2
            prep2 = wait_op(client, oid2) if prep2.get("state") in {"QUEUED", "RUNNING"} else prep2
            assert prep2["state"] == "SUCCEEDED", prep2
            plan2_id = (prep2["result"].get("plan") or {}).get("plan_id") or prep2["result"].get("plan_id")

            eoid2 = op_id("exec-sk2")
            err, ex2 = client.call("nx_execute_plan", {
                "operation_id": eoid2, "ownership_id": owner, "binding_epoch": epoch, "plan_id": plan2_id,
            })
            assert not err, ex2
            ex2 = wait_op(client, eoid2) if ex2.get("state") in {"QUEUED", "RUNNING"} else ex2
            assert ex2["state"] == "SUCCEEDED", ex2
            sk2_id = ex2["result"]["sketch_id"]
            rev = ex2["result"]["revision_id"]

            if args.saved_base_part:
                save_path = Path(args.saved_base_part)
                save_path.parent.mkdir(parents=True, exist_ok=True)
                save_oid = op_id("save-base")
                s_err, saved = client.call("nx_save_copy", {
                    "operation_id": save_oid, "ownership_id": owner, "binding_epoch": epoch,
                    "target_path": str(save_path), "reopen": True,
                })
                assert not s_err, saved
                if saved.get("state") in {"QUEUED", "RUNNING"}:
                    saved = wait_op(client, save_oid)
                assert saved["state"] == "SUCCEEDED", saved
                s_res = saved["result"]
                assert s_res.get("saved") is True and s_res.get("reopened") is True, s_res
                owner, epoch = s_res["new_ownership_id"], s_res["new_binding_epoch"]

            # Clean pre-preview baselines
            err, sk1_before = client.call("nx_inspect_sketch", {"ownership_id": owner, "binding_epoch": epoch, "sketch_id": sk1_id})
            assert not err
            err, sk2_before = client.call("nx_inspect_sketch", {"ownership_id": owner, "binding_epoch": epoch, "sketch_id": sk2_id})
            assert not err
            err, part_before = client.call("nx_inspect_part", {"ownership_id": owner, "binding_epoch": epoch})
            assert not err
            rev_before = part_before["revision_id"]

            sk1_frame = sketch_frame(sk1_before["sketch"])
            sk2_frame = sketch_frame(sk2_before["sketch"])
            g1 = sk1_before["sketch"]["geometry"]
            g2 = sk2_before["sketch"]["geometry"]
            g1_by_id = {g["journal_id"]: g for g in g1 if "journal_id" in g}
            g2_by_id = {g["journal_id"]: g for g in g2 if "journal_id" in g}

            l1 = find_line_by_world(g1, [0.0, 0.0, 0.0], [10.0, 0.0, 0.0])
            ax1 = find_line_by_world(g1, [20.0, -5.0, 0.0], [26.0, 3.0, 0.0])
            a1 = [g for g in g1 if g.get("kind") == "ARC" and abs(g["radius_mm"] - 5.0) < 1e-4][0]
            a2 = [g for g in g1 if g.get("kind") == "ARC" and abs(g["radius_mm"] - 4.0) < 1e-4][0]
            c1 = [g for g in g1 if g.get("kind") == "ARC" and abs(g["radius_mm"] - 3.0) < 1e-4][0]
            e1 = [g for g in g1 if g.get("kind") == "ELLIPSE"][0]
            sp1 = [g for g in g1 if g.get("kind") == "SPLINE"][0]

            l1_id, ax1_id, a1_id, a2_id, c1_id, e1_id, sp1_id = (
                l1["journal_id"], ax1["journal_id"], a1["journal_id"], a2["journal_id"],
                c1["journal_id"], e1["journal_id"], sp1["journal_id"],
            )
            ax1_local = (world_to_local(ax1["start"], sk1_frame), world_to_local(ax1["end"], sk1_frame))

            ax2_p1 = local_to_world((6.0, -4.0), sk2_frame)
            ax2_p2 = local_to_world((6.0, 4.0), sk2_frame)
            ax2 = find_line_by_world(g2, ax2_p1, ax2_p2)
            ax2_id = ax2["journal_id"]
            ax2_local = (world_to_local(ax2["start"], sk2_frame), world_to_local(ax2["end"], sk2_frame))
            sk2_rect_lines = [g["journal_id"] for g in g2 if g.get("kind") == "LINE" and g["journal_id"] != ax2_id]
            assert len(sk2_rect_lines) == 4, sk2_rect_lines

            def run_preview(label: str, req: dict, expect_error: str | None = None) -> dict:
                oid_p = op_id(label)
                payload = {
                    "operation_id": oid_p, "ownership_id": owner, "binding_epoch": epoch,
                    "revision_id": rev_before, **req,
                }
                is_err, body = client.call("nx_prepare_sketch_pattern", payload)
                if not is_err and body.get("state") in {"QUEUED", "RUNNING"}:
                    body = wait_op(client, oid_p)
                assert body.get("state") != "UNKNOWN" and body.get("outcome_unknown") is not True, f"{label}: UNKNOWN {body}"
                if expect_error is not None:
                    code = (body.get("error") or {}).get("code")
                    assert is_err or body.get("state") == "FAILED", f"{label}: expected failure {expect_error}, got {body}"
                    assert code == expect_error, f"{label}: expected {expect_error}, got {code} ({body})"
                    summary["cases"].append({"case": label, "operation_id": oid_p, "expected_error": expect_error, "status": "PASS"})
                    return body
                assert not is_err and body.get("state") == "SUCCEEDED", f"{label}: failed {body}"
                res = body["result"]
                pid_val = (res.get("plan") or {}).get("plan_id") or res.get("plan_id")
                summary["cases"].append({
                    "case": label, "operation_id": oid_p, "plan_id": pid_val,
                    "mode": req["mode"],
                    "expected_pattern_instance_count": res["plan"]["expected_pattern_instance_count"],
                    "expected_output_curve_count": res["plan"]["expected_output_curve_count"],
                    "status": "PASS",
                })
                return res

            # 1. Linear multi-source (Line + partial Arc + full Circle, oblique direction)
            req_lin = {
                "sketch_id": sk1_id, "source_curve_ids": [l1_id, a1_id, c1_id], "mode": "linear",
                "direction_xy": [3.0, 4.0], "spacing_mm": 5.0, "instance_count": 3,
            }
            r1 = run_preview("linear_xy_multi", req_lin)
            verify_preview_oracle(r1["plan"], "linear", req_lin, sk1_frame, g1_by_id, None)
            sample_plan_id = r1["plan"].get("plan_id") or r1.get("plan_id")

            # 2. Rectangular multi-source (Line + full Circle, oblique orthogonal axes)
            req_rect = {
                "sketch_id": sk1_id, "source_curve_ids": [l1_id, c1_id], "mode": "rectangular",
                "direction_x_xy": [3.0, 4.0], "direction_y_xy": [-4.0, 3.0],
                "spacing_x_mm": 6.0, "spacing_y_mm": 4.0, "count_x": 3, "count_y": 2,
            }
            r2 = run_preview("rectangular_xy_oblique", req_rect)
            verify_preview_oracle(r2["plan"], "rectangular", req_rect, sk1_frame, g1_by_id, None)

            # 3. Circular positive step (Line + partial Arc + wrap-around partial Arc)
            req_cpos = {
                "sketch_id": sk1_id, "source_curve_ids": [l1_id, a1_id, a2_id], "mode": "circular",
                "center_xy": [10.0, 5.0], "angle_step_deg": 60.0, "instance_count": 4,
            }
            r3 = run_preview("circular_xy_pos", req_cpos)
            verify_preview_oracle(r3["plan"], "circular", req_cpos, sk1_frame, g1_by_id, None)

            # 4. Circular negative step (partial Arc + full Circle)
            req_cneg = {
                "sketch_id": sk1_id, "source_curve_ids": [a1_id, c1_id], "mode": "circular",
                "center_xy": [0.0, 0.0], "angle_step_deg": -90.0, "instance_count": 3,
            }
            r4 = run_preview("circular_xy_neg", req_cneg)
            verify_preview_oracle(r4["plan"], "circular", req_cneg, sk1_frame, g1_by_id, None)

            # 5. Mirror oblique axis (Line + partial Arc + full Circle)
            req_mir = {
                "sketch_id": sk1_id, "source_curve_ids": [l1_id, a1_id, c1_id], "mode": "mirror",
                "axis_curve_id": ax1_id,
            }
            r5 = run_preview("mirror_xy_oblique", req_mir)
            verify_preview_oracle(r5["plan"], "mirror", req_mir, sk1_frame, g1_by_id, ax1_local)

            # 6-9. 3D inclined face driving sketch: all 4 modes
            req_inc_lin = {
                "sketch_id": sk2_id, "source_curve_ids": sk2_rect_lines[:2], "mode": "linear",
                "direction_xy": [1.0, 0.0], "spacing_mm": 12.0, "instance_count": 3,
            }
            r6 = run_preview("inclined_linear", req_inc_lin)
            assert r6["plan"]["baseline_constraint_count"] > 0
            verify_preview_oracle(r6["plan"], "linear", req_inc_lin, sk2_frame, g2_by_id, None)

            req_inc_rect = {
                "sketch_id": sk2_id, "source_curve_ids": sk2_rect_lines[:1], "mode": "rectangular",
                "direction_x_xy": [1.0, 0.0], "direction_y_xy": [0.0, 1.0],
                "spacing_x_mm": 10.0, "spacing_y_mm": 8.0, "count_x": 2, "count_y": 2,
            }
            r7 = run_preview("inclined_rectangular", req_inc_rect)
            verify_preview_oracle(r7["plan"], "rectangular", req_inc_rect, sk2_frame, g2_by_id, None)

            req_inc_circ = {
                "sketch_id": sk2_id, "source_curve_ids": sk2_rect_lines[:2], "mode": "circular",
                "center_xy": [0.0, 0.0], "angle_step_deg": 90.0, "instance_count": 4,
            }
            r8 = run_preview("inclined_circular", req_inc_circ)
            verify_preview_oracle(r8["plan"], "circular", req_inc_circ, sk2_frame, g2_by_id, None)

            req_inc_mir = {
                "sketch_id": sk2_id, "source_curve_ids": sk2_rect_lines[:2], "mode": "mirror",
                "axis_curve_id": ax2_id,
            }
            r9 = run_preview("inclined_mirror", req_inc_mir)
            verify_preview_oracle(r9["plan"], "mirror", req_inc_mir, sk2_frame, g2_by_id, ax2_local)

            # 10-16. Negative rejections
            run_preview("reject_ellipse_source", {
                "sketch_id": sk1_id, "source_curve_ids": [e1_id], "mode": "linear",
                "direction_xy": [1.0, 0.0], "spacing_mm": 5.0, "instance_count": 2,
            }, expect_error="UNSUPPORTED_CURVE_TYPE")
            run_preview("reject_spline_source", {
                "sketch_id": sk1_id, "source_curve_ids": [sp1_id], "mode": "linear",
                "direction_xy": [1.0, 0.0], "spacing_mm": 5.0, "instance_count": 2,
            }, expect_error="UNSUPPORTED_CURVE_TYPE")
            run_preview("reject_arc_mirror_axis", {
                "sketch_id": sk1_id, "source_curve_ids": [l1_id], "mode": "mirror",
                "axis_curve_id": a1_id,
            }, expect_error="UNSUPPORTED_CURVE_TYPE")
            run_preview("reject_wrong_sketch_source", {
                "sketch_id": sk1_id, "source_curve_ids": [sk2_rect_lines[0]], "mode": "linear",
                "direction_xy": [1.0, 0.0], "spacing_mm": 5.0, "instance_count": 2,
            }, expect_error="CURVE_NOT_FOUND")
            run_preview("reject_wrong_sketch_axis", {
                "sketch_id": sk1_id, "source_curve_ids": [l1_id], "mode": "mirror",
                "axis_curve_id": ax2_id,
            }, expect_error="CURVE_NOT_FOUND")
            run_preview("reject_unknown_sketch", {
                "sketch_id": "SKETCH_DOES_NOT_EXIST", "source_curve_ids": [l1_id], "mode": "linear",
                "direction_xy": [1.0, 0.0], "spacing_mm": 5.0, "instance_count": 2,
            }, expect_error="SKETCH_NOT_FOUND")
            run_preview("reject_stale_revision", {
                "revision_id": "0",
                "sketch_id": sk1_id, "source_curve_ids": [l1_id], "mode": "linear",
                "direction_xy": [1.0, 0.0], "spacing_mm": 5.0, "instance_count": 2,
            }, expect_error="STALE_REVISION")

            # Confirm T21 edit tool & execute_plan on pattern plan remain cleanly gated without write halt
            err_edit, body_edit = client.call("nx_edit_sketch_pattern", {})
            assert err_edit and body_edit["error"]["code"] == "UG11_OPERATION_UNSUPPORTED", body_edit
            ex_oid = op_id("exec-pattern-gated")
            err_ex, body_ex = client.call("nx_execute_plan", {
                "operation_id": ex_oid, "ownership_id": owner, "binding_epoch": epoch, "plan_id": sample_plan_id,
            })
            if not err_ex and body_ex.get("state") in {"QUEUED", "RUNNING"}:
                body_ex = wait_op(client, ex_oid)
            assert body_ex.get("state") == "FAILED" and body_ex["error"]["code"] == "UG11_OPERATION_UNSUPPORTED", body_ex
            err_st_after_gate, st_after_gate = client.call("nx_bridge_status", {})
            assert not err_st_after_gate and st_after_gate["writes_halted"] is False, st_after_gate
            summary["t21_gating"] = {
                "edit_error": body_edit["error"]["code"],
                "execute_error": body_ex["error"]["code"],
                "execute_operation_id": ex_oid,
                "writes_halted_after_gate": st_after_gate["writes_halted"],
            }

            # Post-preview check: original sketches, constraints, and part revision must be unchanged with dirty_changed_by_read=false
            err, sk1_after = client.call("nx_inspect_sketch", {"ownership_id": owner, "binding_epoch": epoch, "sketch_id": sk1_id})
            assert not err and sk1_after["sketch"] == sk1_before["sketch"] and sk1_after["read_effects"]["dirty_changed_by_read"] is False
            err, sk2_after = client.call("nx_inspect_sketch", {"ownership_id": owner, "binding_epoch": epoch, "sketch_id": sk2_id})
            assert not err and sk2_after["sketch"] == sk2_before["sketch"] and sk2_after["read_effects"]["dirty_changed_by_read"] is False
            err, part_after = client.call("nx_inspect_part", {"ownership_id": owner, "binding_epoch": epoch})
            assert not err and part_after["revision_id"] == rev_before and part_after["read_effects"]["dirty_changed_by_read"] is False
            summary["post_preview_unchanged"] = True
            summary["revision_id"] = rev_before
            summary["total_cases"] = len(summary["cases"])
        finally:
            _, ret = client.call("nx_return", {"ownership_id": owner, "binding_epoch": epoch})
            _, st_end = client.call("nx_bridge_status", {})
            summary_return = {
                "ownership_state": ret.get("ownership_state"),
                "safe_for_human": ret.get("safe_for_human"),
                "writes_halted": st_end.get("writes_halted"),
                "active_operations": st_end.get("active_operations"),
            }
            if "summary" in locals():
                summary["return_status"] = summary_return
                (ev_dir / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
            assert ret.get("ownership_state") == "HUMAN_OWNED" and ret.get("safe_for_human") is True
            assert st_end.get("writes_halted") is False and st_end.get("active_operations") == 0

        print("V5_P3_T20_LIVE_PASS")
        return 0
    finally:
        client.close()


if __name__ == "__main__":
    sys.exit(main())
