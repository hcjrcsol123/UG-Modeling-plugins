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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "v5-p3-t17", "version": "1"}},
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
    return f"v5p3t17-{tag}-{uuid.uuid4().hex[:12]}"


def wait_op(client: McpClient, oid: str) -> tuple[bool, dict]:
    for _ in range(60):
        is_err, body = client.call("nx_get_operation", {"operation_id": oid})
        if body.get("state") not in {"QUEUED", "RUNNING"}:
            return is_err, body
        time.sleep(0.25)
    raise RuntimeError(f"Timed out waiting for operation {oid}")


def pt_close(a: list[float], b: list[float], tol: float = 1e-5) -> bool:
    return math.sqrt(sum((x - y) ** 2 for x, y in zip(a, b))) <= tol


def find_curve_by_endpoints(geoms: list[dict], kind: str, p1: list[float], p2: list[float]) -> tuple[str, bool]:
    for g in geoms:
        if g.get("kind") != kind:
            continue
        s, e = g["start"], g["end"]
        if pt_close(s, p1) and pt_close(e, p2):
            return g["journal_id"], False
        if pt_close(s, p2) and pt_close(e, p1):
            return g["journal_id"], True
    raise AssertionError(f"Curve {kind} with endpoints {p1} <-> {p2} not found")


def extract_corner_op_result(body: dict) -> dict:
    if isinstance(body.get("operation"), dict):
        return body["operation"].get("result") or {}
    return body.get("result") or {}


def assert_no_unknown(body: dict, label: str):
    if body.get("state") == "UNKNOWN" or body.get("outcome_unknown") is True:
        raise RuntimeError(f"UNKNOWN_HALT on {label}: {json.dumps(body, ensure_ascii=False)}")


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
        assert not err and st0["model_sketch_corner_adapter_available"] is True and st0["model_sketch_corner_write_enabled"] is False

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
        assert caps["model_sketch_corner_adapter_available"] is True
        assert caps["model_sketch_corner_write_enabled"] is True
        assert "operation.prepare_sketch_corner" in caps["available_operations"]
        assert "operation.edit_sketch_corner" in caps["available_operations"]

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

        # Sketch 1: Fillet Line-Line, Line-Arc, Arc-Arc + non-targets
        sk1_id, rev = create_sketch("sk1", {
            "plane": "XY", "origin_mm": [0.0, 0.0, 0.0], "constraint_mode": "geometry_only",
            "geometries": [
                {"id": "l1", "type": "line", "start_mm": [0.0, 0.0], "end_mm": [20.0, 0.0]},
                {"id": "l2", "type": "line", "start_mm": [20.0, 0.0], "end_mm": [20.0, 10.0]},
                {"id": "l3", "type": "line", "start_mm": [10.0, 10.0], "end_mm": [10.0, 20.0]},
                {"id": "a1", "type": "arc", "center_mm": [10.0, 25.0], "radius_mm": 5.0, "start_angle_deg": 270.0, "sweep_deg": 90.0},
                {"id": "a2", "type": "arc", "center_mm": [30.0, 25.0], "radius_mm": 5.0, "start_angle_deg": 270.0, "sweep_deg": 90.0},
                {"id": "a3", "type": "arc", "center_mm": [35.0, 30.0], "radius_mm": 5.0, "start_angle_deg": 270.0, "sweep_deg": 90.0},
                {"id": "c1", "type": "circle", "center_mm": [5.0, 5.0], "diameter_mm": 4.0},
                {"id": "lkeep", "type": "line", "start_mm": [0.0, -5.0], "end_mm": [10.0, -5.0]},
            ],
        })

        # Sketch 2: Chamfer equal_distance, two_distances, distance_angle + rollback oversized corner + non-target
        sk2_id, rev = create_sketch("sk2", {
            "plane": "XY", "origin_mm": [0.0, 0.0, 0.0], "constraint_mode": "geometry_only",
            "geometries": [
                {"id": "dl1", "type": "line", "start_mm": [0.0, 0.0], "end_mm": [20.0, 0.0]},
                {"id": "dl2", "type": "line", "start_mm": [20.0, 0.0], "end_mm": [20.0, 10.0]},
                {"id": "el1", "type": "line", "start_mm": [30.0, 0.0], "end_mm": [50.0, 0.0]},
                {"id": "el2", "type": "line", "start_mm": [50.0, 0.0], "end_mm": [50.0, 10.0]},
                {"id": "fl1", "type": "line", "start_mm": [60.0, 0.0], "end_mm": [80.0, 0.0]},
                {"id": "fl2", "type": "line", "start_mm": [80.0, 0.0], "end_mm": [80.0, 10.0]},
                {"id": "gl1", "type": "line", "start_mm": [90.0, 0.0], "end_mm": [100.0, 0.0]},
                {"id": "gl2", "type": "line", "start_mm": [100.0, 0.0], "end_mm": [100.0, 10.0]},
                {"id": "s2keep", "type": "line", "start_mm": [0.0, -10.0], "end_mm": [15.0, -10.0]},
            ],
        })

        # Sketch 3: Inclined planar face corner
        sk3_id, rev = create_sketch("sk3", {
            "support_face_id": inclined["face_journal_id"], "support_face_tag": inclined["face_tag"],
            "origin_mm": inclined["centroid_mm"], "x_axis": [0.0, 1.0, 0.0],
            "constraint_mode": "geometry_only",
            "geometries": [
                {"id": "il1", "type": "line", "start_mm": [-3.0, -2.0], "end_mm": [3.0, -2.0]},
                {"id": "il2", "type": "line", "start_mm": [3.0, -2.0], "end_mm": [3.0, 2.0]},
            ],
        })

        # Sketch 4: Driving rectangle for constraint-conflict rollback check
        sk4_id, rev = create_sketch("sk4", {
            "plane": "XY", "origin_mm": [0.0, 0.0, 0.0], "constraint_mode": "legacy_driving",
            "geometries": [
                {"id": "r1", "type": "rectangle", "corner_mm": [0.0, 40.0], "width_mm": 20.0, "height_mm": 10.0},
            ],
        })

        def inspect_sketch(sk_id: str) -> dict:
            err_s, res = client.call("nx_inspect_sketch", {"ownership_id": owner, "binding_epoch": epoch, "sketch_id": sk_id})
            assert not err_s, res
            return res["sketch"]

        def run_edit(label: str, req: dict) -> dict:
            nonlocal rev
            oid = op_id(label)
            is_err, body = client.call("nx_edit_sketch_corner", {
                "operation_id": oid, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev, **req,
            })
            if body.get("state") in {"QUEUED", "RUNNING"}:
                is_err, body = wait_op(client, oid)
            assert_no_unknown(body, label)
            assert not is_err and body.get("state") == "SUCCEEDED" and body.get("success") is True and body.get("verified") is True, f"{label}: {body}"
            res = extract_corner_op_result(body)
            rev = res["revision_id"]
            summary["cases"].append({"case": label, "mode": "edit", "operation_id": oid, "revision_id": rev, "status": "PASS"})
            return res

        def run_prepare_exec_verify(label: str, req: dict) -> tuple[str, dict, dict]:
            nonlocal rev
            p_oid = op_id(f"prep-{label}")
            e_err, prep = client.call("nx_prepare_sketch_corner", {
                "operation_id": p_oid, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev, **req,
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
            checks = ver["result"].get("checks") or {}
            for k in ("geometry", "sketch_solver_status", "constraints", "sketch_ownership", "non_target_geometry", "history", "bodies"):
                assert isinstance(checks.get(k), dict) and checks[k].get("status") == "VERIFIED", f"{label} check {k}: {checks}"
            summary["cases"].append({
                "case": label, "mode": "prepare_execute_verify",
                "prepare_op": p_oid, "execute_op": e_oid, "verify_op": v_oid,
                "plan_id": pid_val, "revision_id": rev, "status": "PASS",
            })
            return e_oid, ex["result"], ver["result"]

        # --- 1. Sketch 1 Fillets ---
        g1 = inspect_sketch(sk1_id)["geometry"]
        l1_id, l1_rev = find_curve_by_endpoints(g1, "LINE", [0, 0, 0], [20, 0, 0])
        l2_id, l2_rev = find_curve_by_endpoints(g1, "LINE", [20, 0, 0], [20, 10, 0])
        res_ll = run_edit("fillet_ll", {
            "sketch_id": sk1_id, "kind": "fillet",
            "curve1_id": l1_id, "curve1_end": "start" if l1_rev else "end",
            "curve2_id": l2_id, "curve2_end": "end" if l2_rev else "start",
            "radius_mm": 2.0,
        })
        m = res_ll["measured_geometry"]
        assert abs(m["radius_mm"] - 2.0) <= 1e-6 and m["tangent_match"] is True and m["fillet_endpoints_connected"] is True
        assert pt_close(m["curve1_endpoint_after_mm"], [18.0, 0.0, 0.0]) and pt_close(m["curve2_endpoint_after_mm"], [20.0, 2.0, 0.0])

        # Re-inspect Sketch 1 for Line-Arc (prepare -> execute -> verify)
        g1 = inspect_sketch(sk1_id)["geometry"]
        l3_id, l3_rev = find_curve_by_endpoints(g1, "LINE", [10, 10, 0], [10, 20, 0])
        a1_id, a1_rev = find_curve_by_endpoints(g1, "ARC", [10, 20, 0], [15, 25, 0])
        la_plan_id, ex_la, ver_la = run_prepare_exec_verify("fillet_la", {
            "sketch_id": sk1_id, "kind": "fillet",
            "curve1_id": l3_id, "curve1_end": "start" if l3_rev else "end",
            "curve2_id": a1_id, "curve2_end": "end" if a1_rev else "start",
            "radius_mm": 1.5,
        })
        m_la = ex_la["measured_geometry"]
        assert abs(m_la["radius_mm"] - 1.5) <= 1e-6 and m_la["tangent_match"] is True and m_la["fillet_endpoints_connected"] is True

        # Re-inspect Sketch 1 for Arc-Arc (nx_edit_sketch_corner)
        g1 = inspect_sketch(sk1_id)["geometry"]
        a2_id, a2_rev = find_curve_by_endpoints(g1, "ARC", [30, 20, 0], [35, 25, 0])
        a3_id, a3_rev = find_curve_by_endpoints(g1, "ARC", [35, 25, 0], [40, 30, 0])
        res_aa = run_edit("fillet_aa", {
            "sketch_id": sk1_id, "kind": "fillet",
            "curve1_id": a2_id, "curve1_end": "start" if a2_rev else "end",
            "curve2_id": a3_id, "curve2_end": "end" if a3_rev else "start",
            "radius_mm": 1.0,
        })
        m_aa = res_aa["measured_geometry"]
        assert abs(m_aa["radius_mm"] - 1.0) <= 1e-6 and m_aa["tangent_match"] is True and m_aa["fillet_endpoints_connected"] is True

        # Verify non-target curves in Sketch 1 untouched
        g1_after = inspect_sketch(sk1_id)["geometry"]
        find_curve_by_endpoints(g1_after, "LINE", [0, -5, 0], [10, -5, 0])
        assert any(g.get("kind") == "ARC" and abs(g["radius_mm"] - 2.0) < 1e-6 and pt_close(g["center"], [5, 5, 0]) for g in g1_after)

        # --- 2. Sketch 2 Chamfers + Stale Plan & Stale Verify ---
        g2 = inspect_sketch(sk2_id)["geometry"]
        dl1_id, dl1_rev = find_curve_by_endpoints(g2, "LINE", [0, 0, 0], [20, 0, 0])
        dl2_id, dl2_rev = find_curve_by_endpoints(g2, "LINE", [20, 0, 0], [20, 10, 0])
        eq_exec_oid, ex_eq, _ = run_prepare_exec_verify("chamfer_eq", {
            "sketch_id": sk2_id, "kind": "chamfer",
            "curve1_id": dl1_id, "curve1_end": "start" if dl1_rev else "end",
            "curve2_id": dl2_id, "curve2_end": "end" if dl2_rev else "start",
            "distance1_mm": 3.0, "distance2_mm": 3.0,
        })
        m_eq = ex_eq["measured_geometry"]
        assert ex_eq["native_mode"] == "Symmetric" and ex_eq["requested_definition"] == "equal_distance"
        assert abs(m_eq["distance1_mm"] - 3.0) <= 1e-6 and abs(m_eq["distance2_mm"] - 3.0) <= 1e-6
        assert pt_close(m_eq["curve1_cut_point_mm"], [17.0, 0.0, 0.0]) and pt_close(m_eq["curve2_cut_point_mm"], [20.0, 3.0, 0.0])

        # Prepare a plan on Corner F BEFORE editing Corner E, to verify STALE_PLAN rejection
        g2 = inspect_sketch(sk2_id)["geometry"]
        fl1_id, fl1_rev = find_curve_by_endpoints(g2, "LINE", [60, 0, 0], [80, 0, 0])
        fl2_id, fl2_rev = find_curve_by_endpoints(g2, "LINE", [80, 0, 0], [80, 10, 0])
        stale_prep_oid = op_id("prep-stale")
        e_err, stale_prep = client.call("nx_prepare_sketch_corner", {
            "operation_id": stale_prep_oid, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev,
            "sketch_id": sk2_id, "kind": "chamfer",
            "curve1_id": fl1_id, "curve1_end": "start" if fl1_rev else "end",
            "curve2_id": fl2_id, "curve2_end": "end" if fl2_rev else "start",
            "distance1_mm": 4.0, "angle_deg": 30.0,
        })
        assert not e_err
        if stale_prep.get("state") in {"QUEUED", "RUNNING"}:
            _, stale_prep = wait_op(client, stale_prep_oid)
        stale_plan_id = (stale_prep["result"].get("plan") or {}).get("plan_id") or stale_prep["result"].get("plan_id")

        # Corner E: two_distances (4.0, 2.0)
        el1_id, el1_rev = find_curve_by_endpoints(g2, "LINE", [30, 0, 0], [50, 0, 0])
        el2_id, el2_rev = find_curve_by_endpoints(g2, "LINE", [50, 0, 0], [50, 10, 0])
        res_2d = run_edit("chamfer_2d", {
            "sketch_id": sk2_id, "kind": "chamfer",
            "curve1_id": el1_id, "curve1_end": "start" if el1_rev else "end",
            "curve2_id": el2_id, "curve2_end": "end" if el2_rev else "start",
            "distance1_mm": 4.0, "distance2_mm": 2.0,
        })
        m_2d = res_2d["measured_geometry"]
        assert res_2d["native_mode"] == "Asymmetric" and res_2d["requested_definition"] == "two_distances"
        assert abs(m_2d["distance1_mm"] - 4.0) <= 1e-6 and abs(m_2d["distance2_mm"] - 2.0) <= 1e-6
        assert pt_close(m_2d["curve1_cut_point_mm"], [46.0, 0.0, 0.0]) and pt_close(m_2d["curve2_cut_point_mm"], [50.0, 2.0, 0.0])

        # Stale plan execute must fail with STALE_PLAN and no write halt
        stale_exec_oid = op_id("exec-stale")
        _, stale_exec = client.call("nx_execute_plan", {
            "operation_id": stale_exec_oid, "ownership_id": owner, "binding_epoch": epoch, "plan_id": stale_plan_id,
        })
        if stale_exec.get("state") in {"QUEUED", "RUNNING"}:
            _, stale_exec = wait_op(client, stale_exec_oid)
        assert_no_unknown(stale_exec, "exec-stale")
        assert stale_exec.get("state") == "FAILED" and (stale_exec.get("error") or {}).get("code") == "STALE_PLAN", stale_exec
        summary["cases"].append({"case": "stale_plan_rejected", "operation_id": stale_exec_oid, "status": "PASS"})

        # Stale verify on earlier eq_exec_oid must report verified=False (not UNKNOWN)
        stale_ver_oid = op_id("ver-stale")
        _, stale_ver = client.call("nx_verify_part", {
            "operation_id": stale_ver_oid, "ownership_id": owner, "binding_epoch": epoch, "execute_operation_id": eq_exec_oid,
        })
        if stale_ver.get("state") in {"QUEUED", "RUNNING"}:
            _, stale_ver = wait_op(client, stale_ver_oid)
        assert_no_unknown(stale_ver, "ver-stale")
        assert stale_ver.get("state") == "FAILED" and stale_ver.get("result", {}).get("verified") is False, stale_ver
        summary["cases"].append({"case": "stale_verify_mismatch", "operation_id": stale_ver_oid, "status": "PASS"})

        # Corner F: distance_angle (d1=4.0, angle_deg=30.0 -> d2=2.3094010768)
        g2 = inspect_sketch(sk2_id)["geometry"]
        fl1_id, fl1_rev = find_curve_by_endpoints(g2, "LINE", [60, 0, 0], [80, 0, 0])
        fl2_id, fl2_rev = find_curve_by_endpoints(g2, "LINE", [80, 0, 0], [80, 10, 0])
        res_da = run_edit("chamfer_da", {
            "sketch_id": sk2_id, "kind": "chamfer",
            "curve1_id": fl1_id, "curve1_end": "start" if fl1_rev else "end",
            "curve2_id": fl2_id, "curve2_end": "end" if fl2_rev else "start",
            "distance1_mm": 4.0, "angle_deg": 30.0,
        })
        m_da = res_da["measured_geometry"]
        expected_d2 = 4.0 * math.sin(math.radians(30.0)) / math.sin(math.radians(120.0))
        assert res_da["requested_definition"] == "distance_angle" and res_da["native_mode"] == "Asymmetric"
        assert abs(m_da["distance1_mm"] - 4.0) <= 1e-6 and abs(m_da["distance2_mm"] - expected_d2) <= 1e-6
        assert abs(m_da["angle_deg"] - 30.0) <= 1e-6
        assert pt_close(m_da["curve1_cut_point_mm"], [76.0, 0.0, 0.0]) and pt_close(m_da["curve2_cut_point_mm"], [80.0, expected_d2, 0.0])

        # Verify non-target line in Sketch 2 untouched
        find_curve_by_endpoints(inspect_sketch(sk2_id)["geometry"], "LINE", [0, -10, 0], [15, -10, 0])

        # --- 3. Sketch 3 Inclined Face Fillet ---
        g3 = [g for g in inspect_sketch(sk3_id)["geometry"] if g.get("kind") == "LINE"]
        assert len(g3) == 2
        i_pair = None
        for e1 in ("start", "end"):
            for e2 in ("start", "end"):
                if pt_close(g3[0][e1], g3[1][e2]):
                    i_pair = (g3[0]["journal_id"], e1, g3[1]["journal_id"], e2)
                    break
            if i_pair:
                break
        assert i_pair is not None
        res_inc = run_edit("inclined_fillet", {
            "sketch_id": sk3_id, "kind": "fillet",
            "curve1_id": i_pair[0], "curve1_end": i_pair[1],
            "curve2_id": i_pair[2], "curve2_end": i_pair[3],
            "radius_mm": 1.0,
        })
        m_inc = res_inc["measured_geometry"]
        assert abs(m_inc["radius_mm"] - 1.0) <= 1e-6 and m_inc["tangent_match"] is True and m_inc["fillet_endpoints_connected"] is True

        # --- 4. Failure Rollback Recovery ---
        # 4a. Oversized fillet on 10x10 Corner G -> must fail & ROLL_BACK cleanly
        sk2_before_rb = inspect_sketch(sk2_id)
        g2 = sk2_before_rb["geometry"]
        gl1_id, gl1_rev = find_curve_by_endpoints(g2, "LINE", [90, 0, 0], [100, 0, 0])
        gl2_id, gl2_rev = find_curve_by_endpoints(g2, "LINE", [100, 0, 0], [100, 10, 0])
        rb1_oid = op_id("rollback-oversized")
        rb1_err, rb1 = client.call("nx_edit_sketch_corner", {
            "operation_id": rb1_oid, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev,
            "sketch_id": sk2_id, "kind": "fillet",
            "curve1_id": gl1_id, "curve1_end": "start" if gl1_rev else "end",
            "curve2_id": gl2_id, "curve2_end": "end" if gl2_rev else "start",
            "radius_mm": 50.0,
        })
        if rb1.get("state") in {"QUEUED", "RUNNING"}:
            rb1_err, rb1 = wait_op(client, rb1_oid)
        assert_no_unknown(rb1, "rollback-oversized")
        rb1_res = extract_corner_op_result(rb1)
        assert rb1_err and rb1.get("state") == "FAILED" and rb1_res.get("mutation_state") == "ROLLED_BACK", rb1
        sk2_after_rb = inspect_sketch(sk2_id)
        assert sk2_after_rb["geometry"] == sk2_before_rb["geometry"] and sk2_after_rb["constraints"] == sk2_before_rb["constraints"]
        err_p, p_after_rb = client.call("nx_inspect_part", {"ownership_id": owner, "binding_epoch": epoch})
        assert not err_p
        rev = p_after_rb["revision_id"]
        _, st_rb1 = client.call("nx_bridge_status", {})
        assert st_rb1["writes_halted"] is False
        summary["cases"].append({
            "case": "rollback_oversized_fillet", "operation_id": rb1_oid,
            "error_code": (rb1.get("error") or {}).get("code"), "mutation_state": rb1_res.get("mutation_state"), "status": "PASS",
        })

        # 4b. Driving-dimension conflict on Sketch 4 rectangle -> must roll back & restore constraints identically
        sk4_before_rb = inspect_sketch(sk4_id)
        g4 = [g for g in sk4_before_rb["geometry"] if g.get("kind") == "LINE"]
        r_pair = None
        for i in range(len(g4)):
            for j in range(i + 1, len(g4)):
                for e1 in ("start", "end"):
                    for e2 in ("start", "end"):
                        if pt_close(g4[i][e1], g4[j][e2]):
                            r_pair = (g4[i]["journal_id"], e1, g4[j]["journal_id"], e2)
                            break
                    if r_pair:
                        break
                if r_pair:
                    break
            if r_pair:
                break
        assert r_pair is not None
        rb2_oid = op_id("rollback-driving")
        rb2_err, rb2 = client.call("nx_edit_sketch_corner", {
            "operation_id": rb2_oid, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev,
            "sketch_id": sk4_id, "kind": "fillet",
            "curve1_id": r_pair[0], "curve1_end": r_pair[1],
            "curve2_id": r_pair[2], "curve2_end": r_pair[3],
            "radius_mm": 2.0,
        })
        if rb2.get("state") in {"QUEUED", "RUNNING"}:
            rb2_err, rb2 = wait_op(client, rb2_oid)
        assert_no_unknown(rb2, "rollback-driving")
        rb2_res = extract_corner_op_result(rb2)
        assert rb2_err and rb2.get("state") == "FAILED" and rb2_res.get("mutation_state") == "ROLLED_BACK", rb2
        sk4_after_rb = inspect_sketch(sk4_id)
        assert sk4_after_rb["geometry"] == sk4_before_rb["geometry"] and sk4_after_rb["constraints"] == sk4_before_rb["constraints"]
        err_p, p_after_rb2 = client.call("nx_inspect_part", {"ownership_id": owner, "binding_epoch": epoch})
        assert not err_p
        rev = p_after_rb2["revision_id"]
        _, st_rb2 = client.call("nx_bridge_status", {})
        assert st_rb2["writes_halted"] is False
        summary["cases"].append({
            "case": "rollback_driving_conflict", "operation_id": rb2_oid,
            "error_code": (rb2.get("error") or {}).get("code"), "mutation_state": rb2_res.get("mutation_state"), "status": "PASS",
        })

        # --- 5. Save Copy & Reopen Verification ---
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
        owner = save_res["new_ownership_id"]
        epoch = save_res["new_binding_epoch"]

        # Re-read edited sketches after reopen
        sk1_reopened = inspect_sketch(sk1_id)
        sk2_reopened = inspect_sketch(sk2_id)
        assert len(sk1_reopened["geometry"]) == len(sk1_pre_save["geometry"])
        assert len(sk2_reopened["geometry"]) == len(sk2_pre_save["geometry"])
        assert any(g.get("kind") == "ARC" and abs(g["radius_mm"] - 2.0) <= 1e-5 and pt_close(g["center"], [18.0, 2.0, 0.0]) for g in sk1_reopened["geometry"])
        assert any(g.get("kind") == "LINE" and (
            (pt_close(g["start"], [76.0, 0.0, 0.0]) and pt_close(g["end"], [80.0, expected_d2, 0.0])) or
            (pt_close(g["end"], [76.0, 0.0, 0.0]) and pt_close(g["start"], [80.0, expected_d2, 0.0]))
        ) for g in sk2_reopened["geometry"])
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

    print("V5_P3_T17_LIVE_PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())
