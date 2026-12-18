"""V5 P6 T33 isolated UG11 11.0.0.33 F20 native spatial curve acceptance via STDIO."""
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
    SAVE_COPY_CHECKS,
    _extract_failure_diagnostics,
    assert_bbox_close,
    assert_checks_verified,
    assert_part_state_restored,
    assert_vol_close,
    body_bbox,
    body_by_id,
    extract_nx_error_code,
    redact_safe,
    resolve_mcp_json,
    safe_err_summary,
    strip_session_tags,
    ver_evidence,
    wait_op,
)
from v5_p4_t37_live import (
    assert_fixture_build,
    build_verified_handoff,
    by_journal,
)
from v5_p5_t38_live import T38McpClient


SPATIAL_CURVE_CHECKS = ("curve_geometry", "model_preservation")


def _vec3(vals) -> list[float]:
    assert isinstance(vals, list) and len(vals) == 3, vals
    return [float(v) for v in vals]


def _sub3(a: list[float], b: list[float]) -> list[float]:
    return [a[i] - b[i] for i in range(3)]


def _add3(a: list[float], b: list[float]) -> list[float]:
    return [a[i] + b[i] for i in range(3)]


def _scale3(a: list[float], s: float) -> list[float]:
    return [a[i] * s for i in range(3)]


def _dot3(a: list[float], b: list[float]) -> float:
    return sum(a[i] * b[i] for i in range(3))


def _cross3(a: list[float], b: list[float]) -> list[float]:
    return [
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    ]


def _norm3(a: list[float]) -> float:
    return math.sqrt(_dot3(a, a))


def _unit3(a: list[float]) -> list[float]:
    n = _norm3(a)
    assert n > 1e-12, a
    return [c / n for c in a]


def _assert_vec_close(actual, expected: list[float], label: str, tol: float = 1e-5) -> None:
    vec = _vec3(actual)
    assert math.dist(vec, expected) <= tol, (label, vec, expected, math.dist(vec, expected), tol)


def _circle_point(center: list[float], x_axis: list[float], y_axis: list[float], radius: float, angle_rad: float) -> list[float]:
    c = math.cos(angle_rad)
    s = math.sin(angle_rad)
    return [center[i] + radius * (x_axis[i] * c + y_axis[i] * s) for i in range(3)]


def _circumcircle_oracle(start: list[float], through: list[float], end: list[float]) -> dict:
    a = _sub3(through, start)
    b = _sub3(end, start)
    n = _cross3(a, b)
    nn = _norm3(n)
    assert nn > 1e-8 * _norm3(a) * _norm3(b), "collinear points"
    u = _cross3(b, n)
    v = _cross3(n, a)
    denom = 2.0 * nn * nn
    aa = _dot3(a, a)
    bb = _dot3(b, b)
    center = [start[i] + (aa * u[i] + bb * v[i]) / denom for i in range(3)]
    radius = math.dist(start, center)
    normal = _unit3(n)
    x_axis = _unit3(_sub3(start, center))
    y_axis = _cross3(normal, x_axis)
    end_rel = _sub3(end, center)
    mid_rel = _sub3(through, center)
    end_angle = math.atan2(_dot3(end_rel, y_axis), _dot3(end_rel, x_axis))
    if end_angle <= 0.0:
        end_angle += math.tau
    through_angle = math.atan2(_dot3(mid_rel, y_axis), _dot3(mid_rel, x_axis))
    if through_angle <= 0.0:
        through_angle += math.tau
    assert 0.0 < through_angle < end_angle < math.tau, (through_angle, end_angle)
    mid_pt = _circle_point(center, x_axis, y_axis, radius, 0.5 * end_angle)
    return {
        "center": center,
        "radius": radius,
        "normal": normal,
        "x_axis": x_axis,
        "y_axis": y_axis,
        "start": start,
        "through": through,
        "end": end,
        "mid": mid_pt,
        "through_rad": through_angle,
        "sweep_rad": end_angle,
        "length": radius * end_angle,
    }


def _assert_bystander_solid(part_snap: dict, spec: dict, label: str) -> None:
    assert len(part_snap["bodies"]) == 1, (label, len(part_snap["bodies"]))
    b = body_by_id(part_snap, spec["body_id"])
    assert b["is_solid"] is True, (label, b.get("journal_id"))
    assert_vol_close(b["volume_mm3"], spec["expected_volume_mm3"], f"{label}-bystander-vol", tol=0.05)
    assert_bbox_close(body_bbox(b), spec["expected_bbox_mm"], f"{label}-bystander-bbox", tol=1e-3)
    assert len(b.get("faces") or []) == 6, (label, len(b.get("faces") or []))
    assert len(b.get("edges") or []) == 12, (label, len(b.get("edges") or []))


def _assert_bystander_sketch(part_snap: dict, sketch_detail: dict, baseline_sketch: dict, spec: dict, label: str, expected_clean: bool = True) -> None:
    assert len(part_snap["sketches"]) == 1, (label, len(part_snap["sketches"]))
    sk_row = by_journal(part_snap["sketches"], spec["sketch_journal_id"])
    assert len(sk_row["geometry"]) == spec["curve_count"], (label, sk_row)
    if expected_clean:
        assert sketch_detail["read_effects"]["is_modified_before_read"] is False, label
        assert sketch_detail["read_effects"]["is_modified_after_read"] is False, label
    else:
        assert sketch_detail["read_effects"]["is_modified_after_read"] == sketch_detail["read_effects"]["is_modified_before_read"], label
    sk_obj = sketch_detail["sketch"]
    assert len(sk_obj["geometry"]) == spec["curve_count"], (label, len(sk_obj["geometry"]))
    assert _num_close(strip_session_tags(sk_obj["geometry"]),
                      strip_session_tags(baseline_sketch["sketch"]["geometry"]), 1e-6), f"{label}-sketch-geom"
    assert _num_close(strip_session_tags(sk_obj["constraints"]),
                      strip_session_tags(baseline_sketch["sketch"]["constraints"]), 1e-6), f"{label}-sketch-constraints"


def _assert_preservation(pres: dict, expected_prior_count: int, expected_curve_id: str, label: str) -> list[dict]:
    assert isinstance(pres, dict) and pres.get("status") == "VERIFIED", (label, redact_safe(pres))
    assert pres["prior_curves"] is True, (label, redact_safe(pres))
    assert pres["unique_new_curve"] is True, (label, redact_safe(pres))
    assert pres["independent_of_sketch"] is True, (label, redact_safe(pres))
    assert pres["prior_curve_differences"] == [], (label, redact_safe(pres))
    assert pres["current_curve_ids_unique"] is True, (label, redact_safe(pres))
    assert pres["other_semantic_state"] is True, (label, redact_safe(pres))
    assert pres["inventory"] is True, (label, redact_safe(pres))
    assert pres["body_geometry"] is True, (label, redact_safe(pres))
    assert pres["sketch_geometry"] is True, (label, redact_safe(pres))
    prior_map = pres["prior_curve_identity_map"]
    assert isinstance(prior_map, list) and len(prior_map) == expected_prior_count, (label, len(prior_map), expected_prior_count)
    for row in prior_map:
        assert row["same_native_object"] is True, (label, row)
        assert row["same_native_signature"] is True, (label, row)
        assert isinstance(row["after_id"], str) and row["after_id"], (label, row)
    assert isinstance(expected_curve_id, str) and expected_curve_id, label
    return prior_map


def _spatial_curve_matches(a: dict, b: dict, tol: float = 1e-5, ang_tol: float = 1e-7) -> bool:
    if a.get("kind") != b.get("kind") or a.get("native_type") != b.get("native_type"):
        return False
    if a.get("detail_status") != "SUPPORTED" or b.get("detail_status") != "SUPPORTED":
        return False
    if math.dist(_vec3(a["start"]), _vec3(b["start"])) > tol:
        return False
    if math.dist(_vec3(a["end"]), _vec3(b["end"])) > tol:
        return False
    if a["kind"] == "LINE":
        return True
    if a["kind"] == "ARC":
        if math.dist(_vec3(a["center"]), _vec3(b["center"])) > tol:
            return False
        if abs(float(a["radius_mm"]) - float(b["radius_mm"])) > tol:
            return False
        if math.dist(_vec3(a["normal"]), _vec3(b["normal"])) > ang_tol:
            return False
        sweep_a = float(a["end_angle_rad"]) - float(a["start_angle_rad"])
        sweep_b = float(b["end_angle_rad"]) - float(b["start_angle_rad"])
        return abs(sweep_a - sweep_b) <= ang_tol
    return False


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
        raise RuntimeError("T33 acceptance requires Python assertions enabled")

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
    if not args.bootstrap_only:
        if args.save_part:
            save_path = Path(args.save_part)
        elif args.output_dir:
            save_path = Path(args.output_dir) / "T33-SpatialCurves-final.prt"
        else:
            raise ValueError("--output-dir or --save-part is required unless --bootstrap-only is specified")
        assert not save_path.exists(), f"save-part already exists: {save_path}"

    reg = json.loads(mcp_json_path.read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    client = T38McpClient([reg["command"], *reg["args"]], events_path)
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

    def assert_safe_bridge(label: str, oid: str) -> dict:
        st = read("nx_bridge_status")
        if st["writes_halted"] or st["active_operations"]:
            summary["halted"] = True
            raise RuntimeError(("Unsafe bridge state", label, oid, safe_err_summary(label, st)))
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
        oid = f"v5p6t33-{label}-{uuid.uuid4().hex[:12]}"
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
                "message": err_obj.get("message") if isinstance(err_obj, dict) else None,
            }
            failure_info.update(_extract_failure_diagnostics(res, record, err_obj))
            summary["failure"] = redact_safe(failure_info)
            raise AssertionError(safe_err_summary(label, body))
        return oid, res, body, record

    def assert_capabilities_t33(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_adapter_scope"] == "ug11_direct", redact_safe(caps)
        assert caps["model_spatial_curve_adapter_available"] is True, redact_safe(caps)
        assert caps["model_spatial_curve_write_enabled"] is expected_write, redact_safe(caps)
        op = "operation.prepare_spatial_curve"
        native = caps["model_native_geometry_support"]
        assert op in caps["available_operations"] and op in native["prepare_operations"], redact_safe(caps)
        sc_cap = native["spatial_curve"]
        assert sc_cap["prepare_operation"] == op, redact_safe(sc_cap)
        assert sc_cap["adapter_available"] is True, redact_safe(sc_cap)
        assert sc_cap["write_enabled"] is expected_write, redact_safe(sc_cap)
        assert sc_cap["types"] == ["line", "arc", "circle"], redact_safe(sc_cap)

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

        assert save_path is not None
        fixture_path = Path(args.fixture_json) if args.fixture_json else (summary_path.parent / "fixture.json")
        fixture = json.loads(fixture_path.read_text(encoding="utf-8-sig"))
        assert_fixture_build(fixture)
        assert fixture["modified_after_save"] is False

        def passed(case: str, **details) -> None:
            summary["cases"].append({"case": case, "status": "PASS", **details})

        # === 1. Read-only capabilities & takeover ===
        st_pre = read("nx_bridge_status")
        assert st_pre["pid"] == args.pid and st_pre["session_epoch"] == args.session_epoch
        assert st_pre["ownership_state"] == "HUMAN_OWNED"
        assert st_pre["writes_halted"] is False
        assert st_pre["model_adapter_scope"] == "ug11_direct"
        assert st_pre["model_spatial_curve_adapter_available"] is True
        assert st_pre["model_spatial_curve_write_enabled"] is False
        summary["model_adapter_scope"] = st_pre["model_adapter_scope"]

        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t33(caps_pre, "HUMAN_OWNED", False)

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
        assert st_post["model_spatial_curve_adapter_available"] is True
        assert st_post["model_spatial_curve_write_enabled"] is True

        caps_post = read("nx_get_capabilities")
        assert_capabilities_t33(caps_post, "AI_OWNED", True)

        part = read("nx_inspect_part", **creds)
        journal_err, journal_body = client.call("nx_run_journal", {})
        assert journal_err is True and journal_body["error"]["code"] == "UG11_OPERATION_UNSUPPORTED", redact_safe(journal_body)

        assert part["read_effects"]["is_modified_before_read"] is False
        assert part["read_effects"]["is_modified_after_read"] is False
        assert part["spatial_curves"] == [], redact_safe(part.get("spatial_curves"))

        body_spec = fixture["bodies"]["bystander_box"]
        sketch_spec = fixture["sketches"]["sk_bystander"]
        _assert_bystander_solid(part, body_spec, "1-baseline")
        baseline_sketch = read("nx_inspect_sketch", sketch_id=sketch_spec["sketch_journal_id"], **creds)
        _assert_bystander_sketch(part, baseline_sketch, baseline_sketch, sketch_spec, "1-baseline")

        def unchanged(label: str, expected_clean: bool = True) -> None:
            nonlocal part
            current = read("nx_inspect_part", **creds)
            assert current["revision_id"] == part["revision_id"], label
            assert_part_state_restored(part, current, label)
            assert _num_close(
                strip_session_tags(part["spatial_curves"]),
                strip_session_tags(current["spatial_curves"]),
                1e-6,
            ), label
            if expected_clean:
                assert current["read_effects"]["is_modified_before_read"] is False, label
                assert current["read_effects"]["is_modified_after_read"] is False, label
            else:
                assert current["read_effects"]["is_modified_after_read"] == current["read_effects"]["is_modified_before_read"], label
            part = current

        passed(
            "1-read-only-capabilities",
            initial_revision=part["revision_id"],
            body_count=len(part["bodies"]),
            sketch_count=len(part["sketches"]),
            spatial_curve_count=len(part["spatial_curves"]),
        )

        # === 2. Negative rejections ===
        tool = "nx_prepare_spatial_curve"
        schema_invalid = {
            "coincident-line-endpoints": {
                "curve_type": "line",
                "start_mm": [10.0, 20.0, 30.0],
                "end_mm": [10.0, 20.0, 30.0],
            },
            "non-unit-normal": {
                "curve_type": "circle",
                "center_mm": [0.0, 0.0, 0.0],
                "normal": [0.0, 0.0, 1.001],
                "x_axis": [1.0, 0.0, 0.0],
                "radius_mm": 10.0,
            },
            "non-orthogonal-axes": {
                "curve_type": "arc",
                "definition_mode": "center",
                "center_mm": [0.0, 0.0, 0.0],
                "normal": [0.0, 0.0, 1.0],
                "x_axis": [math.cos(0.01), 0.0, math.sin(0.01)],
                "radius_mm": 10.0,
                "start_angle_deg": 0.0,
                "end_angle_deg": 45.0,
            },
            "collinear-three-points-arc": {
                "curve_type": "arc",
                "definition_mode": "three_points",
                "start_mm": [0.0, 0.0, 0.0],
                "through_mm": [10.0, 20.0, 30.0],
                "end_mm": [20.0, 40.0, 60.0],
            },
            "invalid-sweep-ge-360": {
                "curve_type": "arc",
                "definition_mode": "center",
                "center_mm": [0.0, 0.0, 0.0],
                "normal": [0.0, 0.0, 1.0],
                "x_axis": [1.0, 0.0, 0.0],
                "radius_mm": 10.0,
                "start_angle_deg": 0.0,
                "end_angle_deg": 360.0,
            },
            "extra-field": {
                "curve_type": "line",
                "start_mm": [50.0, 10.0, 5.0],
                "end_mm": [75.0, 25.0, 20.0],
                "unexpected_extra": 1,
            },
        }
        for tag, payload in schema_invalid.items():
            rpc_err = client.call_expect_rpc_error(
                tool,
                dict(
                    creds,
                    operation_id=f"v5p6t33-{tag}-{uuid.uuid4().hex[:10]}",
                    revision_id=part["revision_id"],
                    **payload,
                ),
            )
            assert rpc_err["code"] == -32602, (tag, redact_safe(rpc_err))
        unchanged("schema-rejections")

        _, stale_rev_code, stale_rev_res, _, _ = operation(
            tool,
            "stale-revision",
            failure="STALE_REVISION",
            revision_id=f"{part['revision_id']}-stale",
            curve_type="line",
            start_mm=[50.0, 10.0, 5.0],
            end_mm=[80.0, 30.0, 25.0],
        )
        assert stale_rev_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(stale_rev_res)
        unchanged("stale-revision")
        passed(
            "2-negative-rejections",
            schema_rejections=list(schema_invalid),
            bridge_rejections={"stale-revision": stale_rev_code},
        )

        # === 3. Clean preview (prepare without execute) ===
        def prepare_curve(label: str, req: dict) -> tuple[str, dict]:
            oid, res, _, _ = operation(tool, label, revision_id=part["revision_id"], **req)
            plan = res["plan"]
            assert plan["kind"] == "create_spatial_curve", redact_safe(plan)
            assert plan["curve_type"] == req["curve_type"], redact_safe(plan)
            assert plan.get("definition_mode") == req.get("definition_mode"), redact_safe(plan)
            assert plan["revision_id"] == part["revision_id"], redact_safe(plan)
            return oid, plan

        _, preview_plan = prepare_curve(
            "preview-line",
            {
                "curve_type": "line",
                "start_mm": [60.0, 15.0, 10.0],
                "end_mm": [105.0, 55.0, 35.0],
            },
        )
        preview_plan_id = preview_plan["plan_id"]
        unchanged("3-clean-preview")
        passed("3-clean-preview", plan_id=preview_plan_id, revision_id=part["revision_id"])

        created_curves_count = 0

        def execute_and_verify(label: str, req: dict) -> tuple[str, str, dict, dict, dict]:
            nonlocal part, created_curves_count
            before = part
            prep_oid, plan = prepare_curve(f"{label}-prep", req)
            plan_id = plan["plan_id"]
            assert plan_id != preview_plan_id

            exec_oid, executed, _, _ = operation("nx_execute_plan", f"{label}-exec", plan_id=plan_id)
            assert executed["mutation_state"] == "APPLIED", redact_safe(executed)
            assert executed["kind"] == "create_spatial_curve", redact_safe(executed)
            assert executed["revision_id"] != before["revision_id"], redact_safe(executed)
            curve_id = executed["curve_id"]
            assert isinstance(curve_id, str) and curve_id, redact_safe(executed)

            op_rec = read("nx_get_operation", operation_id=exec_oid)
            assert op_rec["state"] == "SUCCEEDED", redact_safe(op_rec)
            assert op_rec["result"]["curve_id"] == curve_id, redact_safe(op_rec)

            ver_oid, verified, _, _ = operation("nx_verify_part", f"{label}-verify", execute_operation_id=exec_oid)
            assert verified["verified"] is True, redact_safe(verified)
            assert verified["revision_id"] == executed["revision_id"], redact_safe(verified)
            checks = assert_checks_verified(verified["checks"], label, required=SPATIAL_CURVE_CHECKS)
            evidence = ver_evidence(verified)
            assert evidence["curve_id"] == curve_id, redact_safe(evidence)
            assert evidence["geometry"] == executed["geometry"], label
            assert evidence["model_preservation"] == executed["model_preservation"], label
            prior_map = _assert_preservation(executed["model_preservation"], created_curves_count, curve_id, label)

            part = read("nx_inspect_part", **creds)
            assert part["revision_id"] == verified["revision_id"], label
            assert part["read_effects"]["is_modified_after_read"] == part["read_effects"]["is_modified_before_read"], label
            created_curves_count += 1
            assert len(part["spatial_curves"]) == created_curves_count, (label, len(part["spatial_curves"]), created_curves_count)
            inspect_row = by_journal(part["spatial_curves"], curve_id)
            meta = {
                "plan_id": plan_id,
                "prepare_op": prep_oid,
                "execute_op": exec_oid,
                "verify_op": ver_oid,
                "curve_id": curve_id,
                "checks": checks,
                "prior_curve_count": len(prior_map),
            }
            return plan_id, curve_id, executed, inspect_row, meta

        # === 4. Spatial line ===
        line_start = [65.0, 10.0, 5.0]
        line_end = [110.0, 52.0, 33.0]
        line_req = {"curve_type": "line", "start_mm": line_start, "end_mm": line_end}
        _, line_id, line_exec, line_row, line_meta = execute_and_verify("4-spatial-line", line_req)
        assert line_exec["native_curve_type"] == "Line", redact_safe(line_exec)
        lg = line_exec["geometry"]
        assert lg["status"] == "VERIFIED" and lg["native_curve_type"] == "Line", redact_safe(lg)
        _assert_vec_close(lg["start_mm"], line_start, "4-line-start", tol=1e-5)
        _assert_vec_close(lg["end_mm"], line_end, "4-line-end", tol=1e-5)
        expected_line_len = math.dist(line_start, line_end)
        assert abs(float(lg["native_length_mm"]) - expected_line_len) <= 1e-5, (lg["native_length_mm"], expected_line_len)
        assert line_row["kind"] == "LINE" and line_row["native_type"] == "Line" and line_row["detail_status"] == "SUPPORTED"
        _assert_vec_close(line_row["start"], line_start, "4-line-inspect-start", tol=1e-5)
        _assert_vec_close(line_row["end"], line_end, "4-line-inspect-end", tol=1e-5)
        passed(
            "4-spatial-line",
            **line_meta,
            expected_length_mm=expected_line_len,
            native_length_mm=lg["native_length_mm"],
        )

        # === 5. Spatial arc (center: positive and negative sweep) ===
        def assert_arc_geometry(g: dict, row: dict, center: list[float], requested_normal: list[float],
                                x_axis: list[float], radius: float, start_deg: float, end_deg: float,
                                label: str) -> dict:
            y_axis = _cross3(requested_normal, x_axis)
            start_rad = math.radians(start_deg % 360.0)
            sweep_deg = end_deg - start_deg
            signed_sweep_rad = math.radians(sweep_deg)
            exp_start = _circle_point(center, x_axis, y_axis, radius, start_rad)
            exp_mid = _circle_point(center, x_axis, y_axis, radius, start_rad + 0.5 * signed_sweep_rad)
            exp_end = _circle_point(center, x_axis, y_axis, radius, start_rad + signed_sweep_rad)
            exp_len = radius * abs(signed_sweep_rad)
            exp_mapping = "reversed_native_normal_for_negative_sweep" if sweep_deg < 0 else "same_normal"
            exp_native_normal = _scale3(requested_normal, -1.0 if sweep_deg < 0 else 1.0)

            assert g["status"] == "VERIFIED" and g["native_curve_type"] == "Arc", redact_safe(g)
            assert g["curve_type"] == "arc", redact_safe(g)
            assert g["native_direction_mapping"] == exp_mapping, redact_safe(g)
            _assert_vec_close(g["center_mm"], center, f"{label}-center", tol=1e-5)
            assert abs(float(g["radius_mm"]) - radius) <= 1e-5, (label, g["radius_mm"], radius)
            _assert_vec_close(g["start_mm"], exp_start, f"{label}-start", tol=1e-5)
            _assert_vec_close(g["mid_mm"], exp_mid, f"{label}-mid", tol=1e-5)
            _assert_vec_close(g["end_mm"], exp_end, f"{label}-end", tol=1e-5)
            _assert_vec_close(g["native_normal"], exp_native_normal, f"{label}-native-normal", tol=1e-7)
            _assert_vec_close(g["requested_normal"], requested_normal, f"{label}-req-normal", tol=1e-7)
            assert abs(float(g["native_sweep_rad"]) - abs(signed_sweep_rad)) <= 1e-7, (label, g["native_sweep_rad"])
            assert abs(float(g["requested_signed_sweep_rad"]) - signed_sweep_rad) <= 1e-7, (label, g["requested_signed_sweep_rad"])
            assert abs(float(g["native_length_mm"]) - exp_len) <= 1e-5, (label, g["native_length_mm"], exp_len)

            assert row["kind"] == "ARC" and row["native_type"] == "Arc" and row["detail_status"] == "SUPPORTED"
            _assert_vec_close(row["center"], center, f"{label}-inspect-center", tol=1e-5)
            assert abs(float(row["radius_mm"]) - radius) <= 1e-5, label
            _assert_vec_close(row["start"], exp_start, f"{label}-inspect-start", tol=1e-5)
            _assert_vec_close(row["end"], exp_end, f"{label}-inspect-end", tol=1e-5)
            _assert_vec_close(row["normal"], exp_native_normal, f"{label}-inspect-normal", tol=1e-7)
            assert abs((float(row["end_angle_rad"]) - float(row["start_angle_rad"])) - abs(signed_sweep_rad)) <= 1e-7, label
            return {
                "expected_length_mm": exp_len,
                "native_length_mm": g["native_length_mm"],
                "native_direction_mapping": g["native_direction_mapping"],
            }

        arc_pos_frame_n = [2.0 / 7.0, 3.0 / 7.0, 6.0 / 7.0]
        arc_pos_frame_x = [6.0 / 7.0, 2.0 / 7.0, -3.0 / 7.0]
        arc_pos_req = {
            "curve_type": "arc",
            "definition_mode": "center",
            "center_mm": [90.0, 40.0, 35.0],
            "normal": arc_pos_frame_n,
            "x_axis": arc_pos_frame_x,
            "radius_mm": 18.0,
            "start_angle_deg": 30.0,
            "end_angle_deg": 140.0,
        }
        _, _, arc_pos_exec, arc_pos_row, arc_pos_meta = execute_and_verify("5a-arc-center-pos", arc_pos_req)
        arc_pos_metrics = assert_arc_geometry(
            arc_pos_exec["geometry"], arc_pos_row,
            [90.0, 40.0, 35.0], arc_pos_frame_n, arc_pos_frame_x, 18.0, 30.0, 140.0, "5a-arc-pos",
        )

        arc_neg_frame_n = [1.0 / 9.0, -4.0 / 9.0, 8.0 / 9.0]
        arc_neg_frame_x = [8.0 / 9.0, 4.0 / 9.0, 1.0 / 9.0]
        arc_neg_req = {
            "curve_type": "arc",
            "definition_mode": "center",
            "center_mm": [130.0, 75.0, 50.0],
            "normal": arc_neg_frame_n,
            "x_axis": arc_neg_frame_x,
            "radius_mm": 22.0,
            "start_angle_deg": 120.0,
            "end_angle_deg": -35.0,
        }
        _, _, arc_neg_exec, arc_neg_row, arc_neg_meta = execute_and_verify("5b-arc-center-neg", arc_neg_req)
        arc_neg_metrics = assert_arc_geometry(
            arc_neg_exec["geometry"], arc_neg_row,
            [130.0, 75.0, 50.0], arc_neg_frame_n, arc_neg_frame_x, 22.0, 120.0, -35.0, "5b-arc-neg",
        )
        passed(
            "5-spatial-arc-center-pos-and-neg",
            positive_arc={**arc_pos_meta, **arc_pos_metrics},
            negative_arc={**arc_neg_meta, **arc_neg_metrics},
        )

        # === 6. Spatial arc (three_points, major arc > 180 deg) ===
        tp_gen_center = [160.0, 30.0, 45.0]
        tp_gen_n = [-2.0 / 7.0, 6.0 / 7.0, 3.0 / 7.0]
        tp_gen_x = [6.0 / 7.0, 3.0 / 7.0, -2.0 / 7.0]
        tp_gen_y = _cross3(tp_gen_n, tp_gen_x)
        tp_start = [round(v, 6) for v in _circle_point(tp_gen_center, tp_gen_x, tp_gen_y, 15.0, math.radians(15.0))]
        tp_through = [round(v, 6) for v in _circle_point(tp_gen_center, tp_gen_x, tp_gen_y, 15.0, math.radians(145.0))]
        tp_end = [round(v, 6) for v in _circle_point(tp_gen_center, tp_gen_x, tp_gen_y, 15.0, math.radians(255.0))]
        tp_oracle = _circumcircle_oracle(tp_start, tp_through, tp_end)
        assert tp_oracle["sweep_rad"] > math.pi, tp_oracle["sweep_rad"]

        tp_req = {
            "curve_type": "arc",
            "definition_mode": "three_points",
            "start_mm": tp_start,
            "through_mm": tp_through,
            "end_mm": tp_end,
        }
        _, _, tp_exec, tp_row, tp_meta = execute_and_verify("6-spatial-arc-three-points", tp_req)
        tpg = tp_exec["geometry"]
        assert tpg["status"] == "VERIFIED" and tpg["native_curve_type"] == "Arc", redact_safe(tpg)
        assert tpg["curve_type"] == "arc", redact_safe(tpg)
        _assert_vec_close(tpg["center_mm"], tp_oracle["center"], "6-tp-center", tol=1e-5)
        assert abs(float(tpg["radius_mm"]) - tp_oracle["radius"]) <= 1e-5, (tpg["radius_mm"], tp_oracle["radius"])
        _assert_vec_close(tpg["start_mm"], tp_oracle["start"], "6-tp-start", tol=1e-5)
        _assert_vec_close(tpg["mid_mm"], tp_oracle["mid"], "6-tp-mid", tol=1e-5)
        _assert_vec_close(tpg["end_mm"], tp_oracle["end"], "6-tp-end", tol=1e-5)
        _assert_vec_close(tpg["through_mm"], tp_oracle["through"], "6-tp-through", tol=1e-5)
        _assert_vec_close(tpg["requested_through_mm"], tp_through, "6-tp-req-through", tol=1e-6)
        _assert_vec_close(tpg["native_normal"], tp_oracle["normal"], "6-tp-normal", tol=1e-7)
        assert abs(float(tpg["native_sweep_rad"]) - tp_oracle["sweep_rad"]) <= 1e-7, tpg["native_sweep_rad"]
        assert abs(float(tpg["native_length_mm"]) - tp_oracle["length"]) <= 1e-5, tpg["native_length_mm"]
        through_param = float(tpg["through_parameter_rad"])
        assert float(tp_row["start_angle_rad"]) < through_param < float(tp_row["end_angle_rad"]), (
            tp_row["start_angle_rad"], through_param, tp_row["end_angle_rad"],
        )
        assert abs((through_param - float(tp_row["start_angle_rad"])) - tp_oracle["through_rad"]) <= 1e-6, (
            through_param, tp_row["start_angle_rad"], tp_oracle["through_rad"],
        )
        _assert_vec_close(tp_row["center"], tp_oracle["center"], "6-tp-inspect-center", tol=1e-5)
        assert abs(float(tp_row["radius_mm"]) - tp_oracle["radius"]) <= 1e-5
        passed(
            "6-spatial-arc-three-points",
            **tp_meta,
            oracle_radius_mm=tp_oracle["radius"],
            oracle_sweep_rad=tp_oracle["sweep_rad"],
            oracle_length_mm=tp_oracle["length"],
            native_length_mm=tpg["native_length_mm"],
        )

        # === 7. Spatial full circle & bystander preservation ===
        cir_center = [200.0, 90.0, 60.0]
        cir_n = [1.0 / 9.0, -8.0 / 9.0, 4.0 / 9.0]
        cir_x = [4.0 / 9.0, 4.0 / 9.0, 7.0 / 9.0]
        cir_y = _cross3(cir_n, cir_x)
        cir_r = 12.5
        cir_req = {
            "curve_type": "circle",
            "center_mm": cir_center,
            "normal": cir_n,
            "x_axis": cir_x,
            "radius_mm": cir_r,
        }
        cir_plan_id, _, cir_exec, cir_row, cir_meta = execute_and_verify("7-spatial-circle", cir_req)
        cg = cir_exec["geometry"]
        assert cg["status"] == "VERIFIED" and cg["native_curve_type"] == "Arc", redact_safe(cg)
        assert cg["curve_type"] == "circle", redact_safe(cg)
        _assert_vec_close(cg["center_mm"], cir_center, "7-circle-center", tol=1e-5)
        assert abs(float(cg["radius_mm"]) - cir_r) <= 1e-5, cg["radius_mm"]
        _assert_vec_close(cg["native_normal"], cir_n, "7-circle-normal", tol=1e-7)
        exp_cir_start = _add3(cir_center, _scale3(cir_x, cir_r))
        exp_cir_mid = _sub3(cir_center, _scale3(cir_x, cir_r))
        _assert_vec_close(cg["start_mm"], exp_cir_start, "7-circle-start", tol=1e-5)
        _assert_vec_close(cg["end_mm"], exp_cir_start, "7-circle-end", tol=1e-5)
        _assert_vec_close(cg["mid_mm"], exp_cir_mid, "7-circle-mid", tol=1e-5)
        assert abs(float(cg["native_sweep_rad"]) - math.tau) <= 1e-7, cg["native_sweep_rad"]
        assert abs(float(cg["native_length_mm"]) - math.tau * cir_r) <= 1e-5, cg["native_length_mm"]
        assert cir_row["kind"] == "ARC" and cir_row["native_type"] == "Arc" and cir_row["detail_status"] == "SUPPORTED"
        _assert_vec_close(cir_row["center"], cir_center, "7-circle-inspect-center", tol=1e-5)
        assert abs(float(cir_row["radius_mm"]) - cir_r) <= 1e-5

        _assert_bystander_solid(part, body_spec, "7-circle-after")
        sketch_after_7 = read("nx_inspect_sketch", sketch_id=sketch_spec["sketch_journal_id"], **creds)
        _assert_bystander_sketch(part, sketch_after_7, baseline_sketch, sketch_spec, "7-circle-after", expected_clean=False)
        assert _num_close(cir_y, _cross3(cir_n, cir_x), 1e-12)
        passed(
            "7-spatial-circle",
            **cir_meta,
            expected_length_mm=math.tau * cir_r,
            native_length_mm=cg["native_length_mm"],
            bystander_solid_intact=True,
            bystander_sketch_intact=True,
        )

        # === 8. Plan reuse and stale plan ===
        reuse_oid, reuse_code, reuse_res, _, _ = operation(
            "nx_execute_plan", "plan-reuse", plan_id=cir_plan_id, failure="PLAN_ALREADY_USED",
        )
        assert reuse_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(reuse_res)
        unchanged("plan-reuse", expected_clean=False)

        stale_oid, stale_code, stale_res, _, _ = operation(
            "nx_execute_plan", "plan-stale", plan_id=preview_plan_id, failure="STALE_PLAN",
        )
        assert stale_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(stale_res)
        unchanged("plan-stale", expected_clean=False)
        passed(
            "8-plan-reuse-and-stale",
            reuse_op=reuse_oid,
            reuse_code=reuse_code,
            stale_op=stale_oid,
            stale_code=stale_code,
        )

        # === 9. Save copy + reopen + return ownership ===
        save_path.parent.mkdir(parents=True, exist_ok=True)
        pre_save_curves = list(part["spatial_curves"])
        assert len(pre_save_curves) == 5, len(pre_save_curves)
        old_creds = dict(creds)

        save_oid, saved, _, _ = operation(
            "nx_save_copy",
            "save-copy-reopen",
            target_path=str(save_path),
            reopen=True,
            on_completed=apply_rotated_creds,
        )
        assert saved["saved"] is True and saved["reopened"] is True, redact_safe(saved)
        assert creds["ownership_id"] != old_creds["ownership_id"]
        assert creds["binding_epoch"] > old_creds["binding_epoch"]
        save_checks = assert_checks_verified(saved["checks"], "save-copy-reopen", SAVE_COPY_CHECKS)
        comparison = saved["evidence"]["reopen_comparison"]
        assert comparison["bodies"] is True and comparison["sketch_geometry"] is True, redact_safe(comparison)
        assert comparison["dirty_state_stable"] is True, redact_safe(comparison)
        assert all(v is True for v in comparison.values() if isinstance(v, bool)), redact_safe(comparison)

        reopened = read("nx_inspect_part", **creds)
        assert reopened["read_effects"]["is_modified_before_read"] is False
        assert reopened["read_effects"]["is_modified_after_read"] is False
        reopened_curves = list(reopened["spatial_curves"])
        assert len(reopened_curves) == 5, (len(reopened_curves), redact_safe(reopened_curves))

        consumed_reopen = [False] * len(reopened_curves)
        reopen_id_map = []
        for before_curve in pre_save_curves:
            hits = [
                idx for idx, after_curve in enumerate(reopened_curves)
                if not consumed_reopen[idx] and _spatial_curve_matches(before_curve, after_curve)
            ]
            assert len(hits) == 1, (before_curve.get("journal_id"), hits, redact_safe(reopened_curves))
            match_idx = hits[0]
            consumed_reopen[match_idx] = True
            reopen_id_map.append({
                "before_id": before_curve["journal_id"],
                "after_id": reopened_curves[match_idx]["journal_id"],
                "kind": before_curve["kind"],
            })
        assert all(consumed_reopen), consumed_reopen

        _assert_bystander_solid(reopened, body_spec, "9-reopened")
        assert _num_close(strip_session_tags(part["bodies"]), strip_session_tags(reopened["bodies"]), 1e-3)
        assert _num_close(strip_session_tags(part["sketches"]), strip_session_tags(reopened["sketches"]), 1e-6)
        reopened_sketch = read("nx_inspect_sketch", sketch_id=sketch_spec["sketch_journal_id"], **creds)
        _assert_bystander_sketch(reopened, reopened_sketch, baseline_sketch, sketch_spec, "9-reopened")
        summary["reopen_verified"] = True

        ret = read("nx_return", **creds)
        creds.clear()
        end = read("nx_bridge_status")
        summary["return_status"] = build_verified_handoff(ret, end, args.pid, args.session_epoch)
        passed(
            "9-save-copy-reopen-and-return",
            save_op=save_oid,
            save_checks=save_checks,
            persisted_spatial_curve_count=len(reopened_curves),
            reopen_spatial_curves_matched=True,
            reopen_id_map=reopen_id_map,
        )
        summary["verdict"] = "V5_P6_T33_LIVE_PASS"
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
                        summary["return_status"] = build_verified_handoff(ret, end, args.pid, args.session_epoch)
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
    assert not summary["halted"] and summary.get("verdict") == "V5_P6_T33_LIVE_PASS"
    print("V5_P6_T33_LIVE_PASS")


if __name__ == "__main__":
    main()
