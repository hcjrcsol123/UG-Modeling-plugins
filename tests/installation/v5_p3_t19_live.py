from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import subprocess
import sys
import time
import uuid

REQUIRED_CHECKS = (
    "offset_geometry",
    "source_curves",
    "sketch_constraints",
    "sketch_frames",
    "reference_status",
    "non_target_geometry",
    "history",
    "bodies",
    "sketch_solver_status",
)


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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "v5-p3-t19", "version": "1"}},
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
        self._record("result", tool=name, is_error=is_err, state=body.get("state"),
                     verified=body.get("verified"), error=body.get("error"))
        return is_err, body

    def close(self):
        try:
            if self.proc.stdin:
                self.proc.stdin.close()
            self.proc.wait(timeout=8)
        finally:
            self.log.close()


def op_id(tag: str) -> str:
    return f"v5p3t19-{tag}-{uuid.uuid4().hex[:12]}"


def wait_op(client: McpClient, oid: str) -> tuple[bool, dict]:
    for _ in range(60):
        is_err, body = client.call("nx_get_operation", {"operation_id": oid})
        if body.get("state") not in {"QUEUED", "RUNNING"}:
            return is_err, body
        time.sleep(0.25)
    raise RuntimeError(f"Timed out waiting for operation {oid}")


def pt_close(a: list[float], b: list[float], tol: float = 1e-5) -> bool:
    return math.sqrt(sum((x - y) ** 2 for x, y in zip(a, b))) <= tol


def find_curve_dir(geoms: list[dict], kind: str, p1: list[float], p2: list[float]) -> tuple[str, str]:
    for g in geoms:
        if g.get("kind") != kind:
            continue
        s, e = g["start"], g["end"]
        if pt_close(s, p1) and pt_close(e, p2):
            return g["journal_id"], "forward"
        if pt_close(s, p2) and pt_close(e, p1):
            return g["journal_id"], "reverse"
    raise AssertionError(f"Curve {kind} with endpoints {p1} -> {p2} not found")


def order_closed_loop(lines: list[dict]) -> tuple[list[dict[str, str]], list[list[float]]]:
    remaining = list(lines)
    first = remaining.pop(0)
    chain = [{"curve_id": first["journal_id"], "direction": "forward"}]
    verts = [first["start"], first["end"]]
    cur_end = first["end"]
    while remaining:
        matched = None
        for idx, g in enumerate(remaining):
            if pt_close(g["start"], cur_end):
                chain.append({"curve_id": g["journal_id"], "direction": "forward"})
                cur_end = g["end"]
                verts.append(cur_end)
                matched = idx
                break
            if pt_close(g["end"], cur_end):
                chain.append({"curve_id": g["journal_id"], "direction": "reverse"})
                cur_end = g["start"]
                verts.append(cur_end)
                matched = idx
                break
        assert matched is not None, "Could not order closed loop"
        remaining.pop(matched)
    assert pt_close(cur_end, first["start"])
    return chain, verts[:-1]


def polygon_signed_area(verts: list[list[float]], normal: list[float]) -> float:
    p0 = verts[0]
    area = 0.0
    for i in range(1, len(verts) - 1):
        a = [verts[i][k] - p0[k] for k in range(3)]
        b = [verts[i + 1][k] - p0[k] for k in range(3)]
        cx = a[1] * b[2] - a[2] * b[1]
        cy = a[2] * b[0] - a[0] * b[2]
        cz = a[0] * b[1] - a[1] * b[0]
        area += 0.5 * (cx * normal[0] + cy * normal[1] + cz * normal[2])
    return area


def extract_op_result(body: dict) -> dict:
    if isinstance(body.get("operation"), dict):
        return body["operation"].get("result") or {}
    return body.get("result") or {}


def assert_no_unknown(body: dict, label: str):
    if body.get("state") == "UNKNOWN" or body.get("outcome_unknown") is True:
        raise RuntimeError(f"UNKNOWN_HALT on {label}: {json.dumps(body, ensure_ascii=False)}")


def assert_all_checks_verified(checks: dict, label: str):
    for k in REQUIRED_CHECKS:
        assert isinstance(checks.get(k), dict) and checks[k].get("status") == "VERIFIED", f"{label} check {k}: {checks}"


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--mcp-json", required=True)
    parser.add_argument("--part", required=True)
    parser.add_argument("--save-part", required=True)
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
    summary: dict = {"cases": [], "halted": False}
    owner = None
    epoch = None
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

        err, st0 = client.call("nx_bridge_status", {})
        assert not err and st0["model_sketch_offset_adapter_available"] is True and st0["model_sketch_offset_write_enabled"] is False

        err, to = client.call("nx_takeover", {
            "expected_pid": args.pid,
            "expected_session_epoch": args.session_epoch,
            "expected_part_path": args.part,
            "artifact_scope": "saved_independent_copy",
            "authorize": True,
        })
        assert not err, to
        owner, epoch = to["ownership_id"], to["binding_epoch"]

        err, caps = client.call("nx_get_capabilities", {})
        assert not err
        assert caps["model_sketch_offset_adapter_available"] is True
        assert caps["model_sketch_offset_write_enabled"] is True
        assert "operation.prepare_sketch_offset" in caps["available_operations"]
        assert "operation.edit_sketch_offset" in caps["available_operations"]
        assert caps["model_native_geometry_support"]["sketch_offset"]["edit_operation"] == "operation.edit_sketch_offset"

        err, part = client.call("nx_inspect_part", {"ownership_id": owner, "binding_epoch": epoch})
        assert not err
        rev = part["revision_id"]

        err, faces = client.call("nx_query_faces", {
            "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev, "selector": "all_planar",
        })
        assert not err
        inclined = [f for f in faces["candidates"] if abs(f["normal_world"][0]) > 0.1 and abs(f["normal_world"][2]) > 0.1][0]

        def create_sketch(label: str, sketch_args: dict) -> tuple[str, str]:
            nonlocal rev
            p_oid = op_id(f"prep-{label}")
            e_err, prep = client.call("nx_prepare_sketch", {
                "operation_id": p_oid, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev, **sketch_args,
            })
            assert not e_err, prep
            if prep.get("state") in {"QUEUED", "RUNNING"}:
                _, prep = wait_op(client, p_oid)
            assert prep["state"] == "SUCCEEDED", prep
            pid_val = (prep["result"].get("plan") or {}).get("plan_id") or prep["result"].get("plan_id")

            e_oid = op_id(f"exec-{label}")
            e_err, ex = client.call("nx_execute_plan", {
                "operation_id": e_oid, "ownership_id": owner, "binding_epoch": epoch, "plan_id": pid_val,
            })
            assert not e_err, ex
            if ex.get("state") in {"QUEUED", "RUNNING"}:
                _, ex = wait_op(client, e_oid)
            assert_no_unknown(ex, f"exec-{label}")
            assert ex["state"] == "SUCCEEDED", ex
            rev = ex["result"]["revision_id"]
            return ex["result"]["sketch_id"], rev

        # Sketch 1: XY plane with open Line-Line chains, tangent Line-Arc-Line chain, full circle, and non-target line
        sk1_id, rev = create_sketch("sk1", {
            "plane": "XY", "origin_mm": [0.0, 0.0, 0.0], "constraint_mode": "geometry_only",
            "geometries": [
                {"id": "l1", "type": "line", "start_mm": [0.0, 0.0], "end_mm": [20.0, 0.0]},
                {"id": "l2", "type": "line", "start_mm": [20.0, 0.0], "end_mm": [20.0, 10.0]},
                {"id": "r1", "type": "line", "start_mm": [40.0, 0.0], "end_mm": [60.0, 0.0]},
                {"id": "r2", "type": "line", "start_mm": [60.0, 0.0], "end_mm": [60.0, 10.0]},
                {"id": "t1", "type": "line", "start_mm": [-20.0, 0.0], "end_mm": [-10.0, 0.0]},
                {"id": "ta", "type": "arc", "center_mm": [-10.0, 5.0], "radius_mm": 5.0, "start_angle_deg": 270.0, "sweep_deg": 90.0},
                {"id": "t2", "type": "line", "start_mm": [-5.0, 5.0], "end_mm": [-5.0, 15.0]},
                {"id": "c1", "type": "circle", "center_mm": [5.0, 5.0], "diameter_mm": 6.0},
                {"id": "lkeep", "type": "line", "start_mm": [0.0, -10.0], "end_mm": [15.0, -10.0]},
            ],
        })

        # Sketch 2: 3D inclined planar face with driving closed rectangle (8 x 6 mm)
        sk2_id, rev = create_sketch("sk2", {
            "support_face_id": inclined["face_journal_id"], "support_face_tag": inclined["face_tag"],
            "origin_mm": inclined["centroid_mm"], "x_axis": [0.0, 1.0, 0.0],
            "constraint_mode": "legacy_driving",
            "geometries": [
                {"id": "rect", "type": "rectangle", "corner_mm": [-4.0, -3.0], "width_mm": 8.0, "height_mm": 6.0},
            ],
        })

        def inspect_sketch(sk_id: str) -> dict:
            err_s, res = client.call("nx_inspect_sketch", {"ownership_id": owner, "binding_epoch": epoch, "sketch_id": sk_id})
            assert not err_s, res
            return res["sketch"]

        def run_edit(label: str, req: dict) -> dict:
            nonlocal rev
            oid = op_id(label)
            is_err, body = client.call("nx_edit_sketch_offset", {
                "operation_id": oid, "ownership_id": owner, "binding_epoch": epoch,
                "revision_id": rev, "retain_original": True, **req,
            })
            if body.get("state") in {"QUEUED", "RUNNING"}:
                is_err, body = wait_op(client, oid)
            assert_no_unknown(body, label)
            assert not is_err and body.get("state") == "SUCCEEDED" and body.get("success") is True and body.get("verified") is True, f"{label}: {body}"
            res = extract_op_result(body)
            checks = (res.get("verification") or {}).get("checks") or {}
            assert_all_checks_verified(checks, label)
            rev = res["revision_id"]
            summary["cases"].append({
                "case": label, "mode": "edit", "operation_id": oid, "revision_id": rev,
                "output_count": len(res.get("output_curve_ids") or []), "output_closed": res.get("output_closed"), "status": "PASS",
            })
            return res

        def run_prepare_exec_verify(label: str, req: dict) -> tuple[str, dict, dict]:
            nonlocal rev
            p_oid = op_id(f"prep-{label}")
            e_err, prep = client.call("nx_prepare_sketch_offset", {
                "operation_id": p_oid, "ownership_id": owner, "binding_epoch": epoch,
                "revision_id": rev, "retain_original": True, **req,
            })
            assert not e_err, prep
            if prep.get("state") in {"QUEUED", "RUNNING"}:
                _, prep = wait_op(client, p_oid)
            assert prep["state"] == "SUCCEEDED", prep
            pid_val = (prep["result"].get("plan") or {}).get("plan_id") or prep["result"].get("plan_id")

            e_oid = op_id(f"exec-{label}")
            e_err, ex = client.call("nx_execute_plan", {
                "operation_id": e_oid, "ownership_id": owner, "binding_epoch": epoch, "plan_id": pid_val,
            })
            assert not e_err, ex
            if ex.get("state") in {"QUEUED", "RUNNING"}:
                _, ex = wait_op(client, e_oid)
            assert_no_unknown(ex, f"exec-{label}")
            assert ex["state"] == "SUCCEEDED", ex
            rev = ex["result"]["revision_id"]

            v_oid = op_id(f"ver-{label}")
            v_err, ver = client.call("nx_verify_part", {
                "operation_id": v_oid, "ownership_id": owner, "binding_epoch": epoch, "execute_operation_id": e_oid,
            })
            assert not v_err, ver
            if ver.get("state") in {"QUEUED", "RUNNING"}:
                _, ver = wait_op(client, v_oid)
            assert_no_unknown(ver, f"ver-{label}")
            assert ver["state"] == "SUCCEEDED" and ver["result"]["verified"] is True, ver
            assert_all_checks_verified(ver["result"].get("checks") or {}, label)
            summary["cases"].append({
                "case": label, "mode": "prepare_execute_verify",
                "prepare_op": p_oid, "execute_op": e_oid, "verify_op": v_oid,
                "plan_id": pid_val, "revision_id": rev,
                "output_count": len(ex["result"].get("output_curve_ids") or []),
                "output_closed": ex["result"].get("output_closed"), "status": "PASS",
            })
            return e_oid, ex["result"], ver["result"]

        def find_circle(geoms: list[dict], center: list[float], radius: float) -> str:
            for g in geoms:
                if g.get("kind") == "ARC" and abs(g["radius_mm"] - radius) < 1e-4 and pt_close(g["center"], center):
                    return g["journal_id"]
            raise AssertionError(f"Circle center={center} r={radius} not found")

        def constraint_sig(sk: dict) -> list[tuple]:
            return sorted(
                (c.get("constraint_type"), c.get("class"), c.get("is_driving"),
                 c.get("expression_name"), c.get("expression_rhs"), c.get("value"))
                for c in sk.get("constraints") or []
            )

        sk1_init = inspect_sketch(sk1_id)
        flip = lambda d: "reverse" if d == "forward" else "forward"

        # 1. Open Line-Line left/extension via nx_edit_sketch_offset
        g1 = sk1_init["geometry"]
        l1_id, l1_fwd = find_curve_dir(g1, "LINE", [0, 0, 0], [20, 0, 0])
        l2_id, l2_fwd = find_curve_dir(g1, "LINE", [20, 0, 0], [20, 10, 0])
        res_ll_left = run_edit("open_ll_left_ext", {
            "sketch_id": sk1_id,
            "curve_chain": [{"curve_id": l1_id, "direction": l1_fwd}, {"curve_id": l2_id, "direction": l2_fwd}],
            "distance_mm": 2.0, "side": "left", "join_mode": "extension",
        })
        assert len(res_ll_left["output_curve_ids"]) == 2 and res_ll_left["output_closed"] is False

        # 2. Open Line-Line right/arc via prepare -> execute -> verify (9 checks)
        g1 = inspect_sketch(sk1_id)["geometry"]
        l1_id, l1_fwd = find_curve_dir(g1, "LINE", [0, 0, 0], [20, 0, 0])
        l2_id, l2_fwd = find_curve_dir(g1, "LINE", [20, 0, 0], [20, 10, 0])
        ll_arc_exec_oid, ex_ll_right, _ = run_prepare_exec_verify("open_ll_right_arc", {
            "sketch_id": sk1_id,
            "curve_chain": [{"curve_id": l1_id, "direction": l1_fwd}, {"curve_id": l2_id, "direction": l2_fwd}],
            "distance_mm": 1.5, "side": "right", "join_mode": "arc",
        })
        assert len(ex_ll_right["output_curve_ids"]) == 3 and ex_ll_right["output_closed"] is False

        # Prepare a plan BEFORE the next edit so we can verify STALE_PLAN rejection
        g1 = inspect_sketch(sk1_id)["geometry"]
        r1_id, r1_fwd = find_curve_dir(g1, "LINE", [40, 0, 0], [60, 0, 0])
        r2_id, r2_fwd = find_curve_dir(g1, "LINE", [60, 0, 0], [60, 10, 0])
        stale_prep_oid = op_id("prep-stale")
        e_err, stale_prep = client.call("nx_prepare_sketch_offset", {
            "operation_id": stale_prep_oid, "ownership_id": owner, "binding_epoch": epoch,
            "revision_id": rev, "retain_original": True, "sketch_id": sk1_id,
            "curve_chain": [{"curve_id": r1_id, "direction": r1_fwd}, {"curve_id": r2_id, "direction": r2_fwd}],
            "distance_mm": 1.0, "side": "left", "join_mode": "extension",
        })
        assert not e_err, stale_prep
        if stale_prep.get("state") in {"QUEUED", "RUNNING"}:
            _, stale_prep = wait_op(client, stale_prep_oid)
        assert stale_prep.get("state") == "SUCCEEDED", stale_prep
        stale_plan_id = (stale_prep["result"].get("plan") or {}).get("plan_id") or stale_prep["result"].get("plan_id")

        # 3. Reversed open chain swaps left/right: reversed r2->r1 with side="left" & arc -> outer arc at (60,0)
        res_rev = run_edit("open_ll_reversed_left_arc", {
            "sketch_id": sk1_id,
            "curve_chain": [{"curve_id": r2_id, "direction": flip(r2_fwd)}, {"curve_id": r1_id, "direction": flip(r1_fwd)}],
            "distance_mm": 1.5, "side": "left", "join_mode": "arc",
        })
        assert len(res_rev["output_curve_ids"]) == 3 and res_rev["output_closed"] is False

        # 4. Stale plan rejection (STALE_PLAN, no write halt) & Stale verify mismatch (verified=False)
        stale_exec_oid = op_id("exec-stale")
        _, stale_exec = client.call("nx_execute_plan", {
            "operation_id": stale_exec_oid, "ownership_id": owner, "binding_epoch": epoch, "plan_id": stale_plan_id,
        })
        if stale_exec.get("state") in {"QUEUED", "RUNNING"}:
            _, stale_exec = wait_op(client, stale_exec_oid)
        assert_no_unknown(stale_exec, "exec-stale")
        assert stale_exec.get("state") == "FAILED" and (stale_exec.get("error") or {}).get("code") == "STALE_PLAN", stale_exec
        summary["cases"].append({"case": "stale_plan_rejected", "operation_id": stale_exec_oid, "status": "PASS"})

        stale_ver_oid = op_id("ver-stale")
        _, stale_ver = client.call("nx_verify_part", {
            "operation_id": stale_ver_oid, "ownership_id": owner, "binding_epoch": epoch, "execute_operation_id": ll_arc_exec_oid,
        })
        if stale_ver.get("state") in {"QUEUED", "RUNNING"}:
            _, stale_ver = wait_op(client, stale_ver_oid)
        assert_no_unknown(stale_ver, "ver-stale")
        assert stale_ver.get("state") == "FAILED" and stale_ver.get("result", {}).get("verified") is False, stale_ver
        summary["cases"].append({"case": "stale_verify_mismatch", "operation_id": stale_ver_oid, "status": "PASS"})

        # 5. Open Line-Arc-Line chain via prepare -> execute -> verify
        g1 = inspect_sketch(sk1_id)["geometry"]
        t1_id, t1_fwd = find_curve_dir(g1, "LINE", [-20, 0, 0], [-10, 0, 0])
        ta_id, ta_fwd = find_curve_dir(g1, "ARC", [-10, 0, 0], [-5, 5, 0])
        t2_id, t2_fwd = find_curve_dir(g1, "LINE", [-5, 5, 0], [-5, 15, 0])
        _, ex_lal, _ = run_prepare_exec_verify("open_lal_left_ext", {
            "sketch_id": sk1_id,
            "curve_chain": [
                {"curve_id": t1_id, "direction": t1_fwd},
                {"curve_id": ta_id, "direction": ta_fwd},
                {"curve_id": t2_id, "direction": t2_fwd},
            ],
            "distance_mm": 1.5, "side": "left", "join_mode": "extension",
        })
        assert len(ex_lal["output_curve_ids"]) == 3 and ex_lal["output_closed"] is False

        # 6 & 7. Full circle outward (right) & inward (left)
        c1_id = find_circle(inspect_sketch(sk1_id)["geometry"], [5, 5, 0], 3.0)
        res_c_out = run_edit("circle_outward_ext", {
            "sketch_id": sk1_id,
            "curve_chain": [{"curve_id": c1_id, "direction": "forward"}],
            "distance_mm": 1.5, "side": "right", "join_mode": "extension",
        })
        assert len(res_c_out["output_curve_ids"]) == 1 and res_c_out["output_closed"] is True

        c1_id = find_circle(inspect_sketch(sk1_id)["geometry"], [5, 5, 0], 3.0)
        _, ex_c_in, _ = run_prepare_exec_verify("circle_inward_ext", {
            "sketch_id": sk1_id,
            "curve_chain": [{"curve_id": c1_id, "direction": "forward"}],
            "distance_mm": 1.5, "side": "left", "join_mode": "extension",
        })
        assert len(ex_c_in["output_curve_ids"]) == 1 and ex_c_in["output_closed"] is True

        # Verify sk1 source curves, non-target curve, and zero constraints preserved
        sk1_after = inspect_sketch(sk1_id)
        assert sk1_after["constraints"] == sk1_init["constraints"]
        find_curve_dir(sk1_after["geometry"], "LINE", [0, -10, 0], [15, -10, 0])
        find_curve_dir(sk1_after["geometry"], "LINE", [0, 0, 0], [20, 0, 0])

        # 8 & 9. 3D inclined face driving closed rectangle: outward (arc) and inward (extension)
        sk2_init = inspect_sketch(sk2_id)
        g2_lines = [g for g in sk2_init["geometry"] if g.get("kind") == "LINE"]
        rect_chain, rect_verts = order_closed_loop(g2_lines)
        area_sign = polygon_signed_area(rect_verts, sk2_init["support_frame"]["normal_world"])
        inward_side = "left" if area_sign > 0.0 else "right"
        outward_side = "right" if area_sign > 0.0 else "left"

        res_inc_out = run_edit("inclined_rect_outward_arc", {
            "sketch_id": sk2_id, "curve_chain": rect_chain,
            "distance_mm": 1.0, "side": outward_side, "join_mode": "arc",
        })
        assert len(res_inc_out["output_curve_ids"]) == 8 and res_inc_out["output_closed"] is True

        # Re-resolve original 4 rectangle edges after outward offset modified sketch JIDs
        g2_now = inspect_sketch(sk2_id)["geometry"]
        rect_chain_now = []
        for idx in range(len(rect_verts)):
            cid, cdir = find_curve_dir(g2_now, "LINE", rect_verts[idx], rect_verts[(idx + 1) % len(rect_verts)])
            rect_chain_now.append({"curve_id": cid, "direction": cdir})

        _, ex_inc_in, _ = run_prepare_exec_verify("inclined_rect_inward_ext", {
            "sketch_id": sk2_id, "curve_chain": rect_chain_now,
            "distance_mm": 1.0, "side": inward_side, "join_mode": "extension",
        })
        assert len(ex_inc_in["output_curve_ids"]) == 4 and ex_inc_in["output_closed"] is True

        sk2_after = inspect_sketch(sk2_id)
        assert len(sk2_init["constraints"]) > 0 and constraint_sig(sk2_after) == constraint_sig(sk2_init)

        # 10 & 11. Degenerate offset rollback recovery (circle oversized inward & inner-turn arc cap)
        def run_rollback_case(label: str, req: dict):
            nonlocal rev
            sk_before = inspect_sketch(req["sketch_id"])
            oid = op_id(label)
            is_err, body = client.call("nx_edit_sketch_offset", {
                "operation_id": oid, "ownership_id": owner, "binding_epoch": epoch,
                "revision_id": rev, "retain_original": True, **req,
            })
            if body.get("state") in {"QUEUED", "RUNNING"}:
                is_err, body = wait_op(client, oid)
            assert_no_unknown(body, label)
            res = extract_op_result(body)
            assert is_err and body.get("state") == "FAILED" and res.get("mutation_state") == "ROLLED_BACK", f"{label}: {body}"
            sk_after_rb = inspect_sketch(req["sketch_id"])
            assert sk_after_rb["geometry"] == sk_before["geometry"] and sk_after_rb["constraints"] == sk_before["constraints"]
            err_p, p_now = client.call("nx_inspect_part", {"ownership_id": owner, "binding_epoch": epoch})
            assert not err_p
            rev = p_now["revision_id"]
            _, st_rb = client.call("nx_bridge_status", {})
            assert st_rb["writes_halted"] is False
            summary["cases"].append({
                "case": label, "operation_id": oid,
                "error_code": (body.get("error") or {}).get("code"),
                "mutation_state": res.get("mutation_state"), "status": "PASS",
            })

        c1_id = find_circle(inspect_sketch(sk1_id)["geometry"], [5, 5, 0], 3.0)
        run_rollback_case("rollback_circle_oversized", {
            "sketch_id": sk1_id,
            "curve_chain": [{"curve_id": c1_id, "direction": "forward"}],
            "distance_mm": 5.0, "side": "left", "join_mode": "extension",
        })
        g1 = inspect_sketch(sk1_id)["geometry"]
        l1_id, l1_fwd = find_curve_dir(g1, "LINE", [0, 0, 0], [20, 0, 0])
        l2_id, l2_fwd = find_curve_dir(g1, "LINE", [20, 0, 0], [20, 10, 0])
        run_rollback_case("rollback_inner_arc_degenerate", {
            "sketch_id": sk1_id,
            "curve_chain": [{"curve_id": l1_id, "direction": l1_fwd}, {"curve_id": l2_id, "direction": l2_fwd}],
            "distance_mm": 2.0, "side": "left", "join_mode": "arc",
        })

        # 12. Save copy & reopen verification
        sk1_pre_save = inspect_sketch(sk1_id)
        sk2_pre_save = inspect_sketch(sk2_id)
        save_path = Path(args.save_part)
        save_path.parent.mkdir(parents=True, exist_ok=True)
        save_oid = op_id("save-reopen")
        s_err, saved = client.call("nx_save_copy", {
            "operation_id": save_oid, "ownership_id": owner, "binding_epoch": epoch,
            "target_path": str(save_path), "reopen": True,
        })
        assert not s_err, saved
        if saved.get("state") in {"QUEUED", "RUNNING"}:
            _, saved = wait_op(client, save_oid)
        assert_no_unknown(saved, "save-reopen")
        assert saved["state"] == "SUCCEEDED", saved
        save_res = saved["result"]
        assert save_res.get("saved") is True and save_res.get("reopened") is True, save_res
        assert save_res["new_ownership_id"] != owner and save_res["new_binding_epoch"] != epoch
        owner, epoch = save_res["new_ownership_id"], save_res["new_binding_epoch"]

        sk1_reopened = inspect_sketch(sk1_id)
        sk2_reopened = inspect_sketch(sk2_id)
        assert len(sk1_reopened["geometry"]) == len(sk1_pre_save["geometry"])
        assert len(sk2_reopened["geometry"]) == len(sk2_pre_save["geometry"]) == 16
        assert len(sk2_reopened["constraints"]) == len(sk2_init["constraints"])
        g1_re = sk1_reopened["geometry"]
        assert any(g.get("kind") == "ARC" and abs(g["radius_mm"] - 4.5) <= 1e-5 and pt_close(g["center"], [5, 5, 0]) for g in g1_re)
        assert any(g.get("kind") == "ARC" and abs(g["radius_mm"] - 1.5) <= 1e-5 and pt_close(g["center"], [5, 5, 0]) for g in g1_re)
        assert any(g.get("kind") == "ARC" and abs(g["radius_mm"] - 1.5) <= 1e-5 and pt_close(g["center"], [20, 0, 0]) for g in g1_re)
        assert any(g.get("kind") == "ARC" and abs(g["radius_mm"] - 1.5) <= 1e-5 and pt_close(g["center"], [60, 0, 0]) for g in g1_re)
        assert any(g.get("kind") == "ARC" and abs(g["radius_mm"] - 3.5) <= 1e-5 and pt_close(g["center"], [-10, 5, 0]) for g in g1_re)
        summary["cases"].append({"case": "save_copy_reopen", "operation_id": save_oid, "status": "PASS"})
        summary["reopen_verified"] = True
    except Exception as exc:
        if "UNKNOWN_HALT" in str(exc):
            summary["halted"] = True
        summary["error"] = str(exc)
        raise
    finally:
        if owner is not None and epoch is not None and not summary.get("halted"):
            _, ret = client.call("nx_return", {"ownership_id": owner, "binding_epoch": epoch})
            _, st_end = client.call("nx_bridge_status", {})
            summary["return_status"] = {
                "ownership_state": ret.get("ownership_state"),
                "safe_for_human": ret.get("safe_for_human"),
                "writes_halted": st_end.get("writes_halted"),
                "active_operations": st_end.get("active_operations"),
            }
            (ev_dir / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
            assert ret.get("ownership_state") == "HUMAN_OWNED" and ret.get("safe_for_human") is True
            assert st_end.get("writes_halted") is False and st_end.get("active_operations") == 0
        else:
            (ev_dir / "summary.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        client.close()

    print("V5_P3_T19_LIVE_PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())
