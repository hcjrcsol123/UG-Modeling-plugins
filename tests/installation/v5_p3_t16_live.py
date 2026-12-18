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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "v5-p3-t16", "version": "1"}},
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
    return f"v5p3t16-{tag}-{uuid.uuid4().hex[:12]}"


def wait_op(client: McpClient, oid: str) -> dict:
    for _ in range(40):
        is_err, body = client.call("nx_get_operation", {"operation_id": oid})
        if is_err:
            return body
        if body.get("state") not in {"QUEUED", "RUNNING"}:
            return body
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


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--mcp-json", required=True)
    parser.add_argument("--part", required=True)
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
            for _ in range(8):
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

        err, st = client.call("nx_bridge_status", {})
        assert not err and st["model_sketch_corner_adapter_available"] is True
        err, caps = client.call("nx_get_capabilities", {})
        assert not err
        assert caps["model_sketch_corner_adapter_available"] is True
        assert "operation.prepare_sketch_corner" in caps["available_operations"]
        assert "operation.edit_sketch_corner" not in caps["available_operations"]

        err, to = client.call("nx_takeover", {
            "expected_pid": args.pid,
            "expected_session_epoch": args.session_epoch,
            "expected_part_path": args.part,
            "artifact_scope": "saved_independent_copy",
            "authorize": True,
        })
        assert not err, to
        owner, epoch = to["ownership_id"], to["binding_epoch"]

        try:
            err, part = client.call("nx_inspect_part", {"ownership_id": owner, "binding_epoch": epoch})
            assert not err
            rev = part["revision_id"]

            err, faces = client.call("nx_query_faces", {
                "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev, "selector": "all_planar",
            })
            assert not err
            inclined = [f for f in faces["candidates"] if abs(f["normal_world"][0]) > 0.1 and abs(f["normal_world"][2]) > 0.1][0]

            # Sketch 1: XY plane with Line-Line, Line-Arc, Arc-Arc corners + Circle
            oid = op_id("prep-sk1")
            err, prep1 = client.call("nx_prepare_sketch", {
                "operation_id": oid, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev,
                "plane": "XY", "origin_mm": [0.0, 0.0, 0.0], "constraint_mode": "geometry_only",
                "geometries": [
                    {"id": "l1", "type": "line", "start_mm": [0.0, 0.0], "end_mm": [20.0, 0.0]},
                    {"id": "l2", "type": "line", "start_mm": [20.0, 0.0], "end_mm": [20.0, 10.0]},
                    {"id": "a1", "type": "arc", "center_mm": [20.0, 15.0], "radius_mm": 5.0, "start_angle_deg": 270.0, "sweep_deg": 90.0},
                    {"id": "a2", "type": "arc", "center_mm": [25.0, 20.0], "radius_mm": 5.0, "start_angle_deg": 270.0, "sweep_deg": 90.0},
                    {"id": "c1", "type": "circle", "center_mm": [5.0, 5.0], "diameter_mm": 4.0},
                ],
            })
            assert not err, prep1
            prep1 = wait_op(client, oid) if prep1.get("state") in {"QUEUED", "RUNNING"} else prep1
            assert prep1["state"] == "SUCCEEDED", prep1
            plan1_id = (prep1["result"].get("plan") or {}).get("plan_id") or prep1["result"].get("plan_id")

            eoid = op_id("exec-sk1")
            err, ex1 = client.call("nx_execute_plan", {
                "operation_id": eoid, "ownership_id": owner, "binding_epoch": epoch, "plan_id": plan1_id,
            })
            assert not err, ex1
            ex1 = wait_op(client, eoid) if ex1.get("state") in {"QUEUED", "RUNNING"} else ex1
            assert ex1["state"] == "SUCCEEDED", ex1
            sk1_id = ex1["result"]["sketch_id"]
            rev = ex1["result"]["revision_id"]

            # Sketch 2: inclined face with driving rectangle
            x_ax = [0.0, 1.0, 0.0]
            oid2 = op_id("prep-sk2")
            err, prep2 = client.call("nx_prepare_sketch", {
                "operation_id": oid2, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev,
                "support_face_id": inclined["face_journal_id"], "support_face_tag": inclined["face_tag"],
                "origin_mm": inclined["centroid_mm"], "x_axis": x_ax,
                "constraint_mode": "legacy_driving",
                "geometries": [
                    {"id": "r1", "type": "rectangle", "corner_mm": [-4.0, -3.0], "width_mm": 8.0, "height_mm": 6.0},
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

            # Snapshot before previews
            err, sk1_before = client.call("nx_inspect_sketch", {"ownership_id": owner, "binding_epoch": epoch, "sketch_id": sk1_id})
            assert not err
            err, sk2_before = client.call("nx_inspect_sketch", {"ownership_id": owner, "binding_epoch": epoch, "sketch_id": sk2_id})
            assert not err
            err, part_before = client.call("nx_inspect_part", {"ownership_id": owner, "binding_epoch": epoch})
            assert not err
            rev_before = part_before["revision_id"]

            g1 = sk1_before["sketch"]["geometry"]
            l1_id, l1_rev = find_curve_by_endpoints(g1, "LINE", [0, 0, 0], [20, 0, 0])
            l2_id, l2_rev = find_curve_by_endpoints(g1, "LINE", [20, 0, 0], [20, 10, 0])
            a1_id, a1_rev = find_curve_by_endpoints(g1, "ARC", [20, 10, 0], [25, 15, 0])
            a2_id, a2_rev = find_curve_by_endpoints(g1, "ARC", [25, 15, 0], [30, 20, 0])
            c1_id = [g["journal_id"] for g in g1 if g.get("kind") == "ARC" and abs(g["radius_mm"] - 2.0) < 1e-4][0]

            l1_at_20_0 = "start" if l1_rev else "end"
            l1_at_0_0 = "end" if l1_rev else "start"
            l2_at_20_0 = "end" if l2_rev else "start"
            l2_at_20_10 = "start" if l2_rev else "end"
            a1_at_20_10 = "end" if a1_rev else "start"
            a1_at_25_15 = "start" if a1_rev else "end"
            a2_at_25_15 = "end" if a2_rev else "start"

            summary = {"cases": []}

            def run_preview(label: str, req: dict, expect_error: str | None = None) -> dict:
                oid_p = op_id(label)
                payload = {"operation_id": oid_p, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev_before, **req}
                is_err, body = client.call("nx_prepare_sketch_corner", payload)
                if not is_err and body.get("state") in {"QUEUED", "RUNNING"}:
                    body = wait_op(client, oid_p)
                if expect_error is not None:
                    code = (body.get("error") or {}).get("code")
                    assert is_err or body.get("state") == "FAILED", f"{label}: expected failure {expect_error}, got {body}"
                    assert code == expect_error, f"{label}: expected {expect_error}, got {code} ({body})"
                    summary["cases"].append({"case": label, "expected_error": expect_error, "status": "PASS"})
                    return body
                assert not is_err and body.get("state") == "SUCCEEDED", f"{label}: failed {body}"
                res = body["result"]
                pid_val = (res.get("plan") or {}).get("plan_id") or res.get("plan_id")
                summary["cases"].append({"case": label, "plan_id": pid_val, "status": "PASS"})
                return res

            # 1. Fillet Line-Line
            r1 = run_preview("fillet_ll", {
                "sketch_id": sk1_id, "kind": "fillet", "curve1_id": l1_id, "curve1_end": l1_at_20_0,
                "curve2_id": l2_id, "curve2_end": l2_at_20_0, "radius_mm": 2.0,
            })
            p = r1["plan"]
            assert p["requested_definition"] == "fillet" and p["native_mode"] == "Sketch.Fillet"
            assert pt_close(p["corner_mm"], [20.0, 0.0, 0.0]) and abs(p["interior_angle_deg"] - 90.0) < 1e-5
            sample_plan_id = (r1.get("plan") or {}).get("plan_id") or r1.get("plan_id")

            # 2. Fillet Line-Arc
            r2 = run_preview("fillet_la", {
                "sketch_id": sk1_id, "kind": "fillet", "curve1_id": l2_id, "curve1_end": l2_at_20_10,
                "curve2_id": a1_id, "curve2_end": a1_at_20_10, "radius_mm": 1.5,
            })
            p = r2["plan"]
            assert p["curve1_type"] == "Line" and p["curve2_type"] == "Arc"
            assert pt_close(p["corner_mm"], [20.0, 10.0, 0.0]) and abs(p["interior_angle_deg"] - 90.0) < 1e-5

            # 3. Fillet Arc-Arc
            r3 = run_preview("fillet_aa", {
                "sketch_id": sk1_id, "kind": "fillet", "curve1_id": a1_id, "curve1_end": a1_at_25_15,
                "curve2_id": a2_id, "curve2_end": a2_at_25_15, "radius_mm": 1.0,
            })
            p = r3["plan"]
            assert p["curve1_type"] == "Arc" and p["curve2_type"] == "Arc"
            assert pt_close(p["corner_mm"], [25.0, 15.0, 0.0]) and abs(p["interior_angle_deg"] - 90.0) < 1e-5

            # 4. Chamfer equal_distance
            r4 = run_preview("chamfer_eq", {
                "sketch_id": sk1_id, "kind": "chamfer", "curve1_id": l1_id, "curve1_end": l1_at_20_0,
                "curve2_id": l2_id, "curve2_end": l2_at_20_0, "distance1_mm": 3.0, "distance2_mm": 3.0,
            })
            p = r4["plan"]
            assert p["requested_definition"] == "equal_distance" and p["native_mode"] == "Symmetric"
            assert pt_close(p["expected_cut_point1_mm"], [17.0, 0.0, 0.0]) and pt_close(p["expected_cut_point2_mm"], [20.0, 3.0, 0.0])

            # 5. Chamfer two_distances
            r5 = run_preview("chamfer_2d", {
                "sketch_id": sk1_id, "kind": "chamfer", "curve1_id": l1_id, "curve1_end": l1_at_20_0,
                "curve2_id": l2_id, "curve2_end": l2_at_20_0, "distance1_mm": 4.0, "distance2_mm": 2.0,
            })
            p = r5["plan"]
            assert p["requested_definition"] == "two_distances" and p["native_mode"] == "Asymmetric"
            assert pt_close(p["expected_cut_point1_mm"], [16.0, 0.0, 0.0]) and pt_close(p["expected_cut_point2_mm"], [20.0, 2.0, 0.0])

            # 6. Chamfer distance_angle (overview.md reference case: d1=4, delta=30 -> d2=4*tan(30)=2.3094010768)
            r6 = run_preview("chamfer_da", {
                "sketch_id": sk1_id, "kind": "chamfer", "curve1_id": l1_id, "curve1_end": l1_at_20_0,
                "curve2_id": l2_id, "curve2_end": l2_at_20_0, "distance1_mm": 4.0, "angle_deg": 30.0,
            })
            p = r6["plan"]
            expected_d2 = 4.0 * math.sin(math.radians(30.0)) / math.sin(math.radians(120.0))
            assert p["requested_definition"] == "distance_angle" and p["native_mode"] == "Asymmetric"
            assert abs(p["derived_distance2_mm"] - expected_d2) < 1e-6
            assert pt_close(p["expected_cut_point1_mm"], [16.0, 0.0, 0.0])
            assert pt_close(p["expected_cut_point2_mm"], [20.0, expected_d2, 0.0])

            # 7. Inclined face driving rectangle corner preview
            g2 = [g for g in sk2_before["sketch"]["geometry"] if g.get("kind") == "LINE"]
            pair = None
            for i in range(len(g2)):
                for j in range(i + 1, len(g2)):
                    for e1 in ("start", "end"):
                        for e2 in ("start", "end"):
                            if pt_close(g2[i][e1], g2[j][e2]):
                                pair = (g2[i]["journal_id"], e1, g2[j]["journal_id"], e2)
                                break
                        if pair:
                            break
                    if pair:
                        break
                if pair:
                    break
            assert pair is not None
            r7 = run_preview("inclined_driving_fillet", {
                "sketch_id": sk2_id, "kind": "fillet", "curve1_id": pair[0], "curve1_end": pair[1],
                "curve2_id": pair[2], "curve2_end": pair[3], "radius_mm": 1.0,
            })
            p7 = r7["plan"]
            assert abs(p7["interior_angle_deg"] - 90.0) < 1e-4
            assert len(p7["existing_constraints_before"]) > 0
            assert len(p7["selected_curve_constraints_before"]) > 0
            assert any(c.get("expression_unit") == "mm" for c in p7["existing_constraints_before"] if c.get("is_driving"))

            # 8. Negative rejections
            run_preview("reject_disconnected", {
                "sketch_id": sk1_id, "kind": "fillet", "curve1_id": l1_id, "curve1_end": l1_at_0_0,
                "curve2_id": l2_id, "curve2_end": l2_at_20_10, "radius_mm": 2.0,
            }, expect_error="CORNER_ENDPOINTS_NOT_CONNECTED")
            run_preview("reject_chamfer_arc", {
                "sketch_id": sk1_id, "kind": "chamfer", "curve1_id": l2_id, "curve1_end": l2_at_20_10,
                "curve2_id": a1_id, "curve2_end": a1_at_20_10, "distance1_mm": 1.0, "distance2_mm": 1.0,
            }, expect_error="UNSUPPORTED_CURVE_TYPE")
            run_preview("reject_circle", {
                "sketch_id": sk1_id, "kind": "fillet", "curve1_id": l1_id, "curve1_end": l1_at_20_0,
                "curve2_id": c1_id, "curve2_end": "start", "radius_mm": 1.0,
            }, expect_error="UNSUPPORTED_CURVE_TYPE")
            run_preview("reject_exceeds_curve", {
                "sketch_id": sk1_id, "kind": "chamfer", "curve1_id": l1_id, "curve1_end": l1_at_20_0,
                "curve2_id": l2_id, "curve2_end": l2_at_20_0, "distance1_mm": 25.0, "distance2_mm": 2.0,
            }, expect_error="DIMENSION_EXCEEDS_CURVE")
            run_preview("reject_angle", {
                "sketch_id": sk1_id, "kind": "chamfer", "curve1_id": l1_id, "curve1_end": l1_at_20_0,
                "curve2_id": l2_id, "curve2_end": l2_at_20_0, "distance1_mm": 4.0, "angle_deg": 90.0,
            }, expect_error="INVALID_CHAMFER_ANGLE")

            # Confirm T17 edit tool & execute_plan on corner plan remain cleanly gated (no write halt)
            err_edit, body_edit = client.call("nx_edit_sketch_corner", {})
            assert err_edit and body_edit["error"]["code"] == "UG11_OPERATION_UNSUPPORTED"
            ex_oid = op_id("exec-corner-gated")
            err_ex, body_ex = client.call("nx_execute_plan", {
                "operation_id": ex_oid, "ownership_id": owner, "binding_epoch": epoch, "plan_id": sample_plan_id,
            })
            if not err_ex and body_ex.get("state") in {"QUEUED", "RUNNING"}:
                body_ex = wait_op(client, ex_oid)
            assert body_ex.get("state") == "FAILED" and body_ex["error"]["code"] == "UG11_OPERATION_UNSUPPORTED", body_ex

            # Post-preview check: original sketches and part revision must be unchanged
            err, sk1_after = client.call("nx_inspect_sketch", {"ownership_id": owner, "binding_epoch": epoch, "sketch_id": sk1_id})
            assert not err and sk1_after["sketch"] == sk1_before["sketch"] and sk1_after["read_effects"]["dirty_changed_by_read"] is False
            err, sk2_after = client.call("nx_inspect_sketch", {"ownership_id": owner, "binding_epoch": epoch, "sketch_id": sk2_id})
            assert not err and sk2_after["sketch"] == sk2_before["sketch"] and sk2_after["read_effects"]["dirty_changed_by_read"] is False
            err, part_after = client.call("nx_inspect_part", {"ownership_id": owner, "binding_epoch": epoch})
            assert not err and part_after["revision_id"] == rev_before and part_after["read_effects"]["dirty_changed_by_read"] is False
            summary["post_preview_unchanged"] = True
            summary["revision_id"] = rev_before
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

        print("V5_P3_T16_LIVE_PASS")
        return 0
    finally:
        client.close()


if __name__ == "__main__":
    sys.exit(main())
