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
            "params": {"protocolVersion": "2025-11-25", "capabilities": {}, "clientInfo": {"name": "v5-p3-t18", "version": "1"}},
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
    return f"v5p3t18-{tag}-{uuid.uuid4().hex[:12]}"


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


def vec_dot(a: list[float], b: list[float]) -> float:
    return sum(x * y for x, y in zip(a, b))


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


def order_closed_loop(lines: list[dict]) -> list[dict[str, str]]:
    remaining = list(lines)
    first = remaining.pop(0)
    chain = [{"curve_id": first["journal_id"], "direction": "forward"}]
    cur_end = first["end"]
    while remaining:
        matched = None
        for idx, g in enumerate(remaining):
            if pt_close(g["start"], cur_end):
                chain.append({"curve_id": g["journal_id"], "direction": "forward"})
                cur_end = g["end"]
                matched = idx
                break
            if pt_close(g["end"], cur_end):
                chain.append({"curve_id": g["journal_id"], "direction": "reverse"})
                cur_end = g["start"]
                matched = idx
                break
        assert matched is not None, "Could not order closed loop"
        remaining.pop(matched)
    assert pt_close(cur_end, first["start"])
    return chain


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
        assert not err and st["model_sketch_offset_adapter_available"] is True and st["model_sketch_offset_write_enabled"] is False
        err, caps = client.call("nx_get_capabilities", {})
        assert not err
        assert caps["model_sketch_offset_adapter_available"] is True
        assert caps["model_sketch_offset_write_enabled"] is False
        assert "operation.prepare_sketch_offset" in caps["available_operations"]
        assert "operation.edit_sketch_offset" not in caps["available_operations"]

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

            # Sketch 1: XY plane with open Line-Line-Arc chain, full circle, ellipse, and separate line
            oid = op_id("prep-sk1")
            err, prep1 = client.call("nx_prepare_sketch", {
                "operation_id": oid, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev,
                "plane": "XY", "origin_mm": [0.0, 0.0, 0.0], "constraint_mode": "geometry_only",
                "geometries": [
                    {"id": "l1", "type": "line", "start_mm": [0.0, 0.0], "end_mm": [20.0, 0.0]},
                    {"id": "l2", "type": "line", "start_mm": [20.0, 0.0], "end_mm": [20.0, 10.0]},
                    {"id": "a1", "type": "arc", "center_mm": [20.0, 15.0], "radius_mm": 5.0, "start_angle_deg": 270.0, "sweep_deg": 90.0},
                    {"id": "c1", "type": "circle", "center_mm": [5.0, 5.0], "diameter_mm": 6.0},
                    {"id": "e1", "type": "ellipse", "center_mm": [-10.0, 5.0], "major_radius_mm": 3.0, "minor_radius_mm": 1.5, "rotation_deg": 0.0},
                    {"id": "ld", "type": "line", "start_mm": [0.0, 20.0], "end_mm": [10.0, 20.0]},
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

            # Sketch 2: inclined face with driving closed rectangle
            oid2 = op_id("prep-sk2")
            err, prep2 = client.call("nx_prepare_sketch", {
                "operation_id": oid2, "ownership_id": owner, "binding_epoch": epoch, "revision_id": rev,
                "support_face_id": inclined["face_journal_id"], "support_face_tag": inclined["face_tag"],
                "origin_mm": inclined["centroid_mm"], "x_axis": [0.0, 1.0, 0.0],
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

            # Snapshot before previews (on clean reopened part when --saved-base-part is set)
            err, sk1_before = client.call("nx_inspect_sketch", {"ownership_id": owner, "binding_epoch": epoch, "sketch_id": sk1_id})
            assert not err
            err, sk2_before = client.call("nx_inspect_sketch", {"ownership_id": owner, "binding_epoch": epoch, "sketch_id": sk2_id})
            assert not err
            err, part_before = client.call("nx_inspect_part", {"ownership_id": owner, "binding_epoch": epoch})
            assert not err
            rev_before = part_before["revision_id"]

            g1 = sk1_before["sketch"]["geometry"]
            l1_id, l1_fwd = find_curve_dir(g1, "LINE", [0, 0, 0], [20, 0, 0])
            l2_id, l2_fwd = find_curve_dir(g1, "LINE", [20, 0, 0], [20, 10, 0])
            a1_id, a1_fwd = find_curve_dir(g1, "ARC", [20, 10, 0], [25, 15, 0])
            ld_id, ld_fwd = find_curve_dir(g1, "LINE", [0, 20, 0], [10, 20, 0])
            c1_id = [g["journal_id"] for g in g1 if g.get("kind") == "ARC" and abs(g["radius_mm"] - 3.0) < 1e-4][0]
            e1_id = [g["journal_id"] for g in g1 if g.get("kind") == "ELLIPSE"][0]

            flip = lambda d: "reverse" if d == "forward" else "forward"
            g2_lines = [g for g in sk2_before["sketch"]["geometry"] if g.get("kind") == "LINE"]
            rect_chain = order_closed_loop(g2_lines)

            summary = {"cases": []}

            def run_preview(label: str, req: dict, expect_error: str | None = None) -> dict:
                oid_p = op_id(label)
                payload = {
                    "operation_id": oid_p, "ownership_id": owner, "binding_epoch": epoch,
                    "revision_id": rev_before, "retain_original": True, **req,
                }
                is_err, body = client.call("nx_prepare_sketch_offset", payload)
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
                summary["cases"].append({"case": label, "operation_id": oid_p, "plan_id": pid_val, "status": "PASS"})
                return res

            # 1. Open Line-Line left + extension
            r1 = run_preview("open_ll_left_ext", {
                "sketch_id": sk1_id,
                "curve_chain": [{"curve_id": l1_id, "direction": l1_fwd}, {"curve_id": l2_id, "direction": l2_fwd}],
                "distance_mm": 2.0, "side": "left", "join_mode": "extension",
            })
            p = r1["plan"]
            pv = p["preview"]
            assert p["source_chain_closed"] is False and p["join_mode"] == "extension" and pv["native_cap_type"] == "Extension"
            assert pt_close(pv["start_side_vector"], [0.0, 1.0, 0.0])
            assert pt_close(pv["expected_chain_start_mm"], [0.0, 2.0, 0.0])
            assert pt_close(pv["expected_chain_end_mm"], [18.0, 10.0, 0.0])
            sample_plan_id = p.get("plan_id") or r1.get("plan_id")

            # 2. Open Line-Line right + arc
            r2 = run_preview("open_ll_right_arc", {
                "sketch_id": sk1_id,
                "curve_chain": [{"curve_id": l1_id, "direction": l1_fwd}, {"curve_id": l2_id, "direction": l2_fwd}],
                "distance_mm": 1.5, "side": "right", "join_mode": "arc",
            })
            pv = r2["plan"]["preview"]
            assert pv["native_cap_type"] == "Arc"
            assert pt_close(pv["start_side_vector"], [0.0, -1.0, 0.0])
            assert pt_close(pv["expected_chain_start_mm"], [0.0, -1.5, 0.0])
            assert pt_close(pv["expected_chain_end_mm"], [21.5, 10.0, 0.0])

            # 3. Reversed open chain swaps left/right
            r3 = run_preview("open_ll_reversed_left", {
                "sketch_id": sk1_id,
                "curve_chain": [{"curve_id": l2_id, "direction": flip(l2_fwd)}, {"curve_id": l1_id, "direction": flip(l1_fwd)}],
                "distance_mm": 2.0, "side": "left", "join_mode": "extension",
            })
            pv = r3["plan"]["preview"]
            assert pt_close(pv["start_side_vector"], [1.0, 0.0, 0.0])
            assert pt_close(pv["expected_chain_start_mm"], [22.0, 10.0, 0.0])
            assert pt_close(pv["expected_chain_end_mm"], [0.0, -2.0, 0.0])

            # 4. Open Line-Line-Arc chain left + arc
            r4 = run_preview("open_la_left_arc", {
                "sketch_id": sk1_id,
                "curve_chain": [
                    {"curve_id": l1_id, "direction": l1_fwd},
                    {"curve_id": l2_id, "direction": l2_fwd},
                    {"curve_id": a1_id, "direction": a1_fwd},
                ],
                "distance_mm": 1.25, "side": "left", "join_mode": "arc",
            })
            pv = r4["plan"]["preview"]
            assert pv["source_chain"]["count"] == 3
            assert [c["object_type"] for c in pv["source_chain"]["curves"]] == ["Line", "Line", "Arc"]
            assert pt_close(pv["expected_chain_start_mm"], [0.0, 1.25, 0.0])
            assert pt_close(pv["expected_chain_end_mm"], [23.75, 15.0, 0.0])

            # 5 & 6. Full circle outward (right) & inward (left)
            r5 = run_preview("closed_circle_right", {
                "sketch_id": sk1_id,
                "curve_chain": [{"curve_id": c1_id, "direction": "forward"}],
                "distance_mm": 1.0, "side": "right", "join_mode": "extension",
            })
            pv5 = r5["plan"]["preview"]
            assert r5["plan"]["source_chain_closed"] is True
            c5 = pv5["expected_chain_start_mm"]
            assert abs(math.hypot(c5[0] - 5.0, c5[1] - 5.0) - 4.0) < 1e-5

            r6 = run_preview("closed_circle_left", {
                "sketch_id": sk1_id,
                "curve_chain": [{"curve_id": c1_id, "direction": "forward"}],
                "distance_mm": 1.0, "side": "left", "join_mode": "arc",
            })
            pv6 = r6["plan"]["preview"]
            assert r6["plan"]["source_chain_closed"] is True
            c6 = pv6["expected_chain_start_mm"]
            assert abs(math.hypot(c6[0] - 5.0, c6[1] - 5.0) - 2.0) < 1e-5

            # 7 & 8. Inclined 3D face closed driving rectangle (left/extension vs right/arc)
            r7 = run_preview("inclined_closed_left_ext", {
                "sketch_id": sk2_id, "curve_chain": rect_chain,
                "distance_mm": 1.0, "side": "left", "join_mode": "extension",
            })
            r8 = run_preview("inclined_closed_right_arc", {
                "sketch_id": sk2_id, "curve_chain": rect_chain,
                "distance_mm": 1.0, "side": "right", "join_mode": "arc",
            })
            assert r7["plan"]["source_chain_closed"] is True and r7["plan"]["baseline_constraint_count"] > 0
            v_left = r7["plan"]["preview"]["start_side_vector"]
            v_right = r8["plan"]["preview"]["start_side_vector"]
            assert abs(vec_dot(v_left, inclined["normal_world"])) < 1e-5
            assert vec_dot(v_left, v_right) < -1.0 + 1e-5

            # 9-13. Negative rejections
            run_preview("reject_disconnected_dir", {
                "sketch_id": sk1_id,
                "curve_chain": [{"curve_id": l1_id, "direction": flip(l1_fwd)}, {"curve_id": l2_id, "direction": l2_fwd}],
                "distance_mm": 1.0, "side": "left", "join_mode": "extension",
            }, expect_error="CURVE_CHAIN_DISCONNECTED")
            run_preview("reject_disconnected_gap", {
                "sketch_id": sk1_id,
                "curve_chain": [{"curve_id": l1_id, "direction": l1_fwd}, {"curve_id": ld_id, "direction": ld_fwd}],
                "distance_mm": 1.0, "side": "left", "join_mode": "extension",
            }, expect_error="CURVE_CHAIN_DISCONNECTED")
            run_preview("reject_ellipse", {
                "sketch_id": sk1_id,
                "curve_chain": [{"curve_id": e1_id, "direction": "forward"}],
                "distance_mm": 1.0, "side": "left", "join_mode": "extension",
            }, expect_error="UNSUPPORTED_CURVE_TYPE")
            run_preview("reject_wrong_sketch", {
                "sketch_id": sk1_id,
                "curve_chain": [rect_chain[0]],
                "distance_mm": 1.0, "side": "left", "join_mode": "extension",
            }, expect_error="CURVE_NOT_FOUND")
            run_preview("reject_stale_revision", {
                "revision_id": "0",
                "sketch_id": sk1_id,
                "curve_chain": [{"curve_id": l1_id, "direction": l1_fwd}],
                "distance_mm": 1.0, "side": "left", "join_mode": "extension",
            }, expect_error="STALE_REVISION")

            # Confirm T19 edit tool & execute_plan on offset plan remain cleanly gated without write halt
            err_edit, body_edit = client.call("nx_edit_sketch_offset", {})
            assert err_edit and body_edit["error"]["code"] == "UG11_OPERATION_UNSUPPORTED", body_edit
            ex_oid = op_id("exec-offset-gated")
            err_ex, body_ex = client.call("nx_execute_plan", {
                "operation_id": ex_oid, "ownership_id": owner, "binding_epoch": epoch, "plan_id": sample_plan_id,
            })
            if not err_ex and body_ex.get("state") in {"QUEUED", "RUNNING"}:
                body_ex = wait_op(client, ex_oid)
            assert body_ex.get("state") == "FAILED" and body_ex["error"]["code"] == "UG11_OPERATION_UNSUPPORTED", body_ex
            summary["t19_gating"] = {"edit_error": body_edit["error"]["code"], "execute_error": body_ex["error"]["code"], "execute_operation_id": ex_oid}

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

        print("V5_P3_T18_LIVE_PASS")
        return 0
    finally:
        client.close()


if __name__ == "__main__":
    sys.exit(main())
