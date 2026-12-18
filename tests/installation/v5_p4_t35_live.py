"""V5 P4 T35 isolated UG11 11.0.0.33 F18 feature pattern acceptance via STDIO."""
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
    CORE_EXTRUDE_CHECKS, SAVE_COPY_CHECKS,
    RedactingMcpClient, _extract_failure_diagnostics,
    assert_bbox_close, assert_bystander_preserved, assert_checks_verified,
    assert_part_state_restored, assert_vol_close, body_bbox, body_by_id,
    extract_nx_error_code, redact_safe, resolve_mcp_json, safe_err_summary,
    strip_session_tags, ver_evidence, wait_op,
)
from v5_p4_t37_live import (
    assert_fixture_build, build_verified_handoff, by_journal, verified_extrude_id,
)


CORE_PATTERN_CHECKS = (
    "pattern_definition",
    "pattern_instances",
    "model_preservation",
    "body_effect",
    "geometry",
    "bodies",
    "history",
    "support_associations",
)
PATTERN_FEATURE_TYPES = ("Pattern Feature", "PATTERN_FEATURE")


class T35McpClient(RedactingMcpClient):
    """Redacting MCP client with explicit JSON-RPC error inspection support."""

    def call_expect_rpc_error(self, name: str, arguments: dict) -> dict:
        self.req_id += 1
        self._record("call", tool=name, operation_id=arguments.get("operation_id"), arguments=arguments)
        resp = self._send({
            "jsonrpc": "2.0",
            "id": self.req_id,
            "method": "tools/call",
            "params": {"name": name, "arguments": arguments},
        })
        assert "error" in resp, (name, "expected JSON-RPC error", safe_err_summary(name, resp))
        self._record("rpc_error", tool=name, error=resp["error"])
        return resp["error"]


def _vec_close(actual, expected: list[float], label: str, tol: float = 1e-6) -> None:
    assert isinstance(actual, list) and len(actual) == len(expected), (label, actual, expected)
    for idx, (a, e) in enumerate(zip(actual, expected)):
        assert abs(float(a) - float(e)) <= tol, (label, idx, actual, expected)


def _rotate_axis(pt: list[float], origin: list[float], axis: list[float], angle_deg: float) -> list[float]:
    rad = math.radians(angle_deg)
    c = math.cos(rad)
    s = math.sin(rad)
    vx, vy, vz = pt[0] - origin[0], pt[1] - origin[1], pt[2] - origin[2]
    ax, ay, az = axis[0], axis[1], axis[2]
    dot = vx * ax + vy * ay + vz * az
    cx = ay * vz - az * vy
    cy = az * vx - ax * vz
    cz = ax * vy - ay * vx
    return [
        origin[0] + c * vx + s * cx + (1.0 - c) * dot * ax,
        origin[1] + c * vy + s * cy + (1.0 - c) * dot * ay,
        origin[2] + c * vz + s * cz + (1.0 - c) * dot * az,
    ]


def _box_corners(bbox: list[float]) -> list[list[float]]:
    return [
        [bbox[0 if (k & 1) == 0 else 3], bbox[1 if (k & 2) == 0 else 4], bbox[2 if (k & 4) == 0 else 5]]
        for k in range(8)
    ]


def _expected_corners_for_pattern(
    seed_bbox: list[float],
    mode: str,
    count1: int,
    *,
    direction1: list[float] | None = None,
    pitch1_mm: float | None = None,
    count2: int | None = None,
    direction2: list[float] | None = None,
    pitch2_mm: float | None = None,
    axis_origin_mm: list[float] | None = None,
    axis_direction: list[float] | None = None,
    angle_deg: float | None = None,
) -> list[list[list[float]]]:
    base_corners = _box_corners(seed_bbox)
    out: list[list[list[float]]] = []
    if mode == "circular":
        assert axis_origin_mm is not None and axis_direction is not None and angle_deg is not None
        for i in range(1, count1):
            out.append([_rotate_axis(c, axis_origin_mm, axis_direction, i * angle_deg) for c in base_corners])
        return out
    ny = count2 if mode == "rectangular" else 1
    assert direction1 is not None and pitch1_mm is not None and ny is not None
    for i in range(count1):
        for j in range(ny):
            if i == 0 and j == 0:
                continue
            dx = i * pitch1_mm * direction1[0] + (j * pitch2_mm * direction2[0] if mode == "rectangular" else 0.0)
            dy = i * pitch1_mm * direction1[1] + (j * pitch2_mm * direction2[1] if mode == "rectangular" else 0.0)
            dz = i * pitch1_mm * direction1[2] + (j * pitch2_mm * direction2[2] if mode == "rectangular" else 0.0)
            out.append([[c[0] + dx, c[1] + dy, c[2] + dz] for c in base_corners])
    return out


def _corners_to_bbox(corners: list[list[float]]) -> list[float]:
    return [
        min(c[0] for c in corners),
        min(c[1] for c in corners),
        min(c[2] for c in corners),
        max(c[0] for c in corners),
        max(c[1] for c in corners),
        max(c[2] for c in corners),
    ]


def _assert_rotated_box_body(body_rec: dict, expected_corners: list[list[float]], expected_volume: float, label: str) -> None:
    assert body_rec["is_solid"] is True, label
    assert_vol_close(body_rec["volume_mm3"], expected_volume, f"{label}-vol", tol=0.05)
    assert_bbox_close(body_bbox(body_rec), _corners_to_bbox(expected_corners), f"{label}-bbox", tol=1e-3)
    faces = body_rec["faces"]
    edges = body_rec["edges"]
    assert len(faces) == 6 and len(edges) == 12, (label, len(faces), len(edges))
    assert all(f["face_type"] == "Planar" for f in faces), label
    assert all(e["edge_type"] == "Linear" for e in edges), label

    # Verify outward normals, plane offsets, and face enclosures of all 6 planar faces.
    matched_face_ids: set[str] = set()
    for axis in range(3):
        for side in (0, 1):
            face_corner_idx = [k for k in range(8) if ((k >> axis) & 1) == side]
            p0 = expected_corners[face_corner_idx[0]]
            u = (axis + 1) % 3
            v = (axis + 2) % 3
            p1 = expected_corners[face_corner_idx[0] ^ (1 << u)]
            p2 = expected_corners[face_corner_idx[0] ^ (1 << v)]
            a = [p1[k] - p0[k] for k in range(3)]
            b = [p2[k] - p0[k] for k in range(3)]
            n = [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]]
            f_center = [sum(expected_corners[k][c] for k in face_corner_idx) / 4.0 for c in range(3)]
            body_center = [sum(c[k] for c in expected_corners) / 8.0 for k in range(3)]
            if sum(n[k] * (f_center[k] - body_center[k]) for k in range(3)) < 0.0:
                n = [-n[k] for k in range(3)]
            n_len = math.sqrt(sum(val * val for val in n))
            n_unit = [val / n_len for val in n]
            exp_offset = sum(f_center[k] * n_unit[k] for k in range(3))
            exp_face_bbox = _corners_to_bbox([expected_corners[k] for k in face_corner_idx])
            matching_faces = []
            for f in faces:
                fn = f.get("normal_world")
                po = f.get("plane_offset_mm")
                fb = f.get("bbox_mm")
                if not fn or po is None or not fb or len(fb) != 6:
                    continue
                fn_len = math.sqrt(sum(float(x) ** 2 for x in fn))
                if fn_len == 0.0:
                    continue
                dot = sum((float(fn[k]) / fn_len) * n_unit[k] for k in range(3))
                offset_diff = abs(float(po) - exp_offset)
                bbox_ok = all(abs(float(actual_c) - exp_c) <= 1e-3 for actual_c, exp_c in zip(fb, exp_face_bbox))
                if dot > 1.0 - 1e-6 and offset_diff <= 1e-4 and bbox_ok:
                    matching_faces.append(f)
            assert len(matching_faces) == 1, (label, axis, side, len(matching_faces))
            matched_face_ids.add(matching_faces[0]["journal_id"])
    assert len(matched_face_ids) == 6, (label, matched_face_ids)


def check_pattern_result(
    result: dict,
    seed_fid: str,
    mode: str,
    count1: int,
    expected_new_count: int,
    label: str,
    *,
    direction1: list[float] | None = None,
    pitch1_mm: float | None = None,
    count2: int | None = None,
    direction2: list[float] | None = None,
    pitch2_mm: float | None = None,
    axis_origin_mm: list[float] | None = None,
    axis_direction: list[float] | None = None,
    angle_deg: float | None = None,
) -> None:
    assert result["kind"] == "create_feature_pattern", label
    assert result["seed_feature_id"] == seed_fid, label
    body_ids = list(result["body_ids"])
    assert len(body_ids) == expected_new_count and len(set(body_ids)) == expected_new_count, (label, body_ids)

    native = result["native_definition"]
    assert native["feature_id"] == result["feature_id"], label
    assert native["seed_feature_id"] == seed_fid, label
    assert native["method"] == "Simple", label
    assert native["output_option"] == "PatternFeature", label
    assert native["expression_option"] == "CreateNew", label
    assert native["seed_only"] is False and native["frame_only"] is False, label
    assert native["stagger"] == "None", label
    assert native["reference_inferred"] is True, label
    assert isinstance(native["reference_point_mm"], list) and len(native["reference_point_mm"]) == 3, label

    instances = native["instances"]
    assert len(instances) == expected_new_count, (label, len(instances))
    assert {row["body_id"] for row in instances} == set(body_ids), (label, instances, body_ids)
    for row in instances:
        assert row["instance_id"] and row["output_feature_id"] and row["body_id"], (label, row)

    if mode in ("linear", "rectangular"):
        assert native["pattern_type"] == "Linear", label
        assert native["orientation"] == "Fixed", label
        assert native["use_y"] is (mode == "rectangular"), label
        assert native["x_flip"] is False and native["x_symmetry"] is False, label
        assert native["x_space_type"] == "Offset", label
        assert abs(float(native["x_count"]) - count1) <= 1e-6, label
        assert abs(float(native["x_pitch"]) - float(pitch1_mm)) <= 1e-6, label
        _vec_close(native["x_direction"], direction1, f"{label}-x_dir")
        assert native["x_count_expression"]["units"] is None, label
        assert native["x_pitch_expression"]["units"] == "MilliMeter", label
        if mode == "rectangular":
            assert native["y_flip"] is False and native["y_symmetry"] is False, label
            assert native["y_space_type"] == "Offset", label
            assert abs(float(native["y_count"]) - float(count2)) <= 1e-6, label
            assert abs(float(native["y_pitch"]) - float(pitch2_mm)) <= 1e-6, label
            _vec_close(native["y_direction"], direction2, f"{label}-y_dir")
            assert native["y_count_expression"]["units"] is None, label
            assert native["y_pitch_expression"]["units"] == "MilliMeter", label
    else:
        assert native["pattern_type"] == "Circular", label
        assert native["orientation"] == "FollowPattern", label
        assert native["include_seed"] is True and native["flip"] is False and native["use_radial"] is False, label
        assert native["space_type"] == "Offset" and native["pitch_option"] == "Angle", label
        assert abs(float(native["count"]) - count1) <= 1e-6, label
        assert abs(float(native["angle"]) - float(angle_deg)) <= 1e-6, label
        assert native["count_expression"]["units"] is None, label
        assert native["angle_expression"]["units"] == "Degrees", label
        _vec_close(native["axis_origin"], axis_origin_mm, f"{label}-axis_origin")
        _vec_close(native["axis_direction"], axis_direction, f"{label}-axis_dir")

    geom = result["geometry"]
    assert geom["status"] == "VERIFIED", (label, redact_safe(geom))
    assert geom["matches"] is True, (label, redact_safe(geom))
    assert geom["seed_feature_id"] == seed_fid, label
    assert geom["count_includes_seed"] is True, label
    geom_instances = geom["instances"]
    assert len(geom_instances) == expected_new_count, (label, len(geom_instances))
    assert {row["body_id"] for row in geom_instances} == set(body_ids), (label, geom_instances, body_ids)
    for row in geom_instances:
        ng = row["native_geometry"]
        assert ng["bounding_box_matches"] is True, (label, row["body_id"])
        assert len(ng["faces"]) == 6 and len(ng["edges"]) == 12, (label, row["body_id"])
        for face in ng["faces"]:
            assert face["normal_matches"] is True and face["face_center_matches"] is True, (label, row["body_id"])
            assert face["plane_matches"] is True and face["bounds_match"] is True, (label, row["body_id"])
        for edge in ng["edges"]:
            assert len(edge["endpoints_mm"]) == 2, (label, row["body_id"])

    pres = result["model_preservation"]
    assert pres["status"] == "VERIFIED", (label, redact_safe(pres))
    assert pres["body_count_matches"] is True, (label, redact_safe(pres))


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
        raise RuntimeError("T35 acceptance requires Python assertions enabled")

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
            save_path = Path(args.output_dir) / "T35-FeaturePattern-final.prt"
        else:
            raise ValueError("--output-dir or --save-part is required unless --bootstrap-only is specified")
        postreopen_save_path = save_path.with_name(f"{save_path.stem}-postreopen{save_path.suffix}")
        assert not save_path.exists(), f"save-part already exists: {save_path}"
        assert not postreopen_save_path.exists(), f"postreopen save-part already exists: {postreopen_save_path}"

    reg = json.loads(mcp_json_path.read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    client = T35McpClient([reg["command"], *reg["args"]], events_path)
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
        failure: str | tuple[str, ...] | None = None,
        on_completed=None,
        **fields,
    ):
        oid = f"v5p4t35-{label}-{uuid.uuid4().hex[:12]}"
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
            allowed = (failure,) if isinstance(failure, str) else tuple(failure)
            assert code in allowed, (allowed, safe_err_summary(label, body))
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
        required_checks: tuple[str, ...] = CORE_PATTERN_CHECKS,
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

    def assert_capabilities_t35(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_adapter_scope"] == "ug11_direct", redact_safe(caps)
        assert caps["model_write_enabled"] is expected_write, redact_safe(caps)
        assert caps["model_feature_pattern_adapter_available"] is True, redact_safe(caps)
        assert caps["model_feature_pattern_write_enabled"] is expected_write, redact_safe(caps)
        assert "operation.prepare_feature_pattern" in caps["available_operations"], redact_safe(caps["available_operations"])
        native = caps.get("model_native_geometry_support") or {}
        assert "operation.prepare_feature_pattern" in (native.get("prepare_operations") or []), redact_safe(native)
        pat_cap = native.get("feature_pattern") or {}
        assert pat_cap.get("prepare_operation") == "operation.prepare_feature_pattern", redact_safe(pat_cap)
        assert pat_cap.get("adapter_available") is True, redact_safe(pat_cap)
        assert pat_cap.get("write_enabled") is expected_write, redact_safe(pat_cap)
        assert pat_cap.get("modes") == ["linear", "rectangular", "circular"], redact_safe(pat_cap)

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
        assert st_pre["model_feature_pattern_adapter_available"] is True
        assert st_pre["model_feature_pattern_write_enabled"] is False
        summary["model_adapter_scope"] = st_pre["model_adapter_scope"]

        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t35(caps_pre, "HUMAN_OWNED", False)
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
        assert st_post["model_feature_pattern_adapter_available"] is True
        assert st_post["model_feature_pattern_write_enabled"] is True
        caps_post = read("nx_get_capabilities")
        assert_capabilities_t35(caps_post, "AI_OWNED", True)
        assert caps_post["model_save_copy_enabled"] is True

        part0 = read("nx_inspect_part", **creds)
        assert part0["read_effects"]["is_modified_before_read"] is False
        assert part0["read_effects"]["is_modified_after_read"] is False
        initial_revision = part0["revision_id"]

        part = part0
        oracles = fixture["oracles"]
        patterns: dict[str, dict] = {}
        features: dict[str, str] = {}
        regenerated = False
        extrude_id: str | None = None
        extrude_bbox = oracles["cross_extrude_bbox_mm"]

        def passed(case: str, **details) -> None:
            summary["cases"].append({"case": case, "status": "PASS", **details})

        def body(key: str) -> dict:
            return body_by_id(part, fixture["bodies"][key]["body_journal_id"])

        def seed_fid(key: str) -> str:
            return by_journal(part["features"], fixture["bodies"][key]["feature_journal_id"])["journal_id"]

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
            new_pattern_bodies = sum(len(p["body_ids"]) for p in patterns.values())
            expected_bodies = len(fixture["bodies"]) + new_pattern_bodies + int(extrude_id is not None)
            assert len(part["bodies"]) == expected_bodies, (label, len(part["bodies"]), expected_bodies)
            assert_bystander_preserved(part, body("box_bystander")["journal_id"], label)
            support_safe()
            for fid, allowed_types in features.items():
                actual_type = by_journal(part["features"], fid)["feature_type"]
                assert actual_type in allowed_types, (label, fid, actual_type, allowed_types)
            for key, pat in patterns.items():
                vol = pat["volume_mm3"]
                seed_body_key = pat["seed_key"]
                expected_corners_list = pat["expected_corners"]
                if key == "linear" and regenerated:
                    vol = oracles["t42_width55_volume_mm3"]
                    t42_boxes = oracles["t42_width55_linear_bboxes_mm"]
                    seed_rec = body(seed_body_key)
                    assert_vol_close(seed_rec["volume_mm3"], vol, f"{label}-seed-{key}", tol=0.05)
                    assert_bbox_close(body_bbox(seed_rec), t42_boxes[0], f"{label}-seed-{key}", tol=1e-3)
                    expected_corners_list = [_box_corners(b) for b in t42_boxes[1:]]
                # Order-independent matching of instance bodies to expected boxes
                used_bids: set[str] = set()
                for idx, exp_corners in enumerate(expected_corners_list):
                    matches = []
                    exp_bbox = _corners_to_bbox(exp_corners)
                    for bid in pat["body_ids"]:
                        if bid in used_bids:
                            continue
                        rec = body_by_id(part, bid)
                        actual_box = body_bbox(rec)
                        if all(abs(actual_box[c] - exp_bbox[c]) <= 1e-2 for c in range(6)):
                            matches.append((bid, rec))
                    assert len(matches) == 1, (label, key, idx, exp_bbox, [m[0] for m in matches])
                    bid, rec = matches[0]
                    used_bids.add(bid)
                    _assert_rotated_box_body(rec, exp_corners, vol, f"{label}-{key}-{idx}")
                seed_feat = by_journal(part["features"], pat["seed_fid"])
                assert pat["feature_id"] in (seed_feat.get("child_ids") or []), (label, key, seed_feat)
            if extrude_id is not None:
                rec = body_by_id(part, extrude_id)
                assert rec["is_solid"] is True
                assert_vol_close(rec["volume_mm3"], oracles["cross_extrude_volume_mm3"], label, tol=0.05)
                assert_bbox_close(body_bbox(rec), extrude_bbox, label, tol=1e-3)

        assert len(part["bodies"]) == len(fixture["bodies"]) == 9
        for key, spec in fixture["bodies"].items():
            rec = body(key)
            assert rec["is_solid"] is True, key
            assert_bbox_close(body_bbox(rec), spec["bbox_mm"], key, tol=1e-3)
            assert_vol_close(rec["volume_mm3"], spec["expected_volume_mm3"], key, tol=0.05)
        assert len({sketch_id(k) for k in fixture["sketches"]}) == len(part["sketches"]) == 11
        check_model("g1")
        passed("1a-clean-read-and-capabilities", initial_revision=initial_revision,
               body_count=len(part["bodies"]), sketch_count=len(part["sketches"]), build=fixture["build"])

        # === Group 2: Negative rejections (MCP schema + bridge rejections) ===
        linear_seed_fid = seed_fid("box_extrude_linear")
        schema_invalid_cases = [
            ("invalid-mode", {
                "seed_feature_id": linear_seed_fid, "mode": "helix", "count1": 2,
                "direction1": [1.0, 0.0, 0.0], "pitch1_mm": 60.0,
            }),
            ("count1-below-2", {
                "seed_feature_id": linear_seed_fid, "mode": "linear", "count1": 1,
                "direction1": [1.0, 0.0, 0.0], "pitch1_mm": 60.0,
            }),
            ("count1-above-32", {
                "seed_feature_id": linear_seed_fid, "mode": "linear", "count1": 33,
                "direction1": [1.0, 0.0, 0.0], "pitch1_mm": 60.0,
            }),
            ("count1-bool", {
                "seed_feature_id": linear_seed_fid, "mode": "linear", "count1": True,
                "direction1": [1.0, 0.0, 0.0], "pitch1_mm": 60.0,
            }),
            ("non-unit-direction1", {
                "seed_feature_id": linear_seed_fid, "mode": "linear", "count1": 2,
                "direction1": [2.0, 0.0, 0.0], "pitch1_mm": 60.0,
            }),
            ("linear-with-count2", {
                "seed_feature_id": linear_seed_fid, "mode": "linear", "count1": 2, "count2": 2,
                "direction1": [1.0, 0.0, 0.0], "pitch1_mm": 60.0,
            }),
            ("rect-non-orthogonal", {
                "seed_feature_id": seed_fid("box_block_rect"), "mode": "rectangular", "count1": 2, "count2": 2,
                "direction1": [1.0, 0.0, 0.0], "pitch1_mm": 60.0,
                "direction2": [0.1, math.sqrt(1.0 - 0.01), 0.0], "pitch2_mm": 50.0,
            }),
            ("rect-product-over-32", {
                "seed_feature_id": seed_fid("box_block_rect"), "mode": "rectangular", "count1": 6, "count2": 6,
                "direction1": [1.0, 0.0, 0.0], "pitch1_mm": 60.0,
                "direction2": [0.0, 1.0, 0.0], "pitch2_mm": 50.0,
            }),
            ("circular-zero-angle", {
                "seed_feature_id": seed_fid("box_extrude_circular"), "mode": "circular", "count1": 3,
                "axis_origin_mm": [0.0, 600.0, 0.0], "axis_direction": [0.0, 0.0, 1.0], "angle_deg": 0.0,
            }),
            ("circular-span-360", {
                "seed_feature_id": seed_fid("box_extrude_circular"), "mode": "circular", "count1": 5,
                "axis_origin_mm": [0.0, 600.0, 0.0], "axis_direction": [0.0, 0.0, 1.0], "angle_deg": 90.0,
            }),
            ("circular-negative-span-360", {
                "seed_feature_id": seed_fid("box_extrude_circular"), "mode": "circular", "count1": 4,
                "axis_origin_mm": [0.0, 600.0, 0.0], "axis_direction": [0.0, 0.0, 1.0], "angle_deg": -120.0,
            }),
        ]
        schema_rejections = []
        for tag, payload in schema_invalid_cases:
            rpc_err = client.call_expect_rpc_error(
                "nx_prepare_feature_pattern",
                dict(creds, operation_id=f"v5p4t35-{tag}-{uuid.uuid4().hex[:10]}",
                     revision_id=part["revision_id"], **payload),
            )
            assert rpc_err.get("code") == -32602, (tag, redact_safe(rpc_err))
            schema_rejections.append({"probe": tag, "code": rpc_err["code"]})
        unchanged("schema-rejections")

        def reject(label: str, seed: str, expected: str | tuple[str, ...], *, stale: bool = False, **pat_args) -> dict:
            oid, code, res, _, _ = operation(
                "nx_prepare_feature_pattern", label, failure=expected,
                revision_id="stale-rev-0" if stale else part["revision_id"],
                seed_feature_id=seed, **pat_args,
            )
            assert res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(res)
            unchanged(label)
            return {"probe": label, "operation_id": oid, "code": code}

        bridge_rejections = [
            reject("missing-feature", "EXTRUDE(999999)", "FEATURE_NOT_FOUND",
                   mode="linear", count1=2, direction1=[1.0, 0.0, 0.0], pitch1_mm=60.0),
            reject("cylinder", seed_fid("cyl_body"), "UNSUPPORTED_PATTERN_GEOMETRY",
                   mode="linear", count1=2, direction1=[1.0, 0.0, 0.0], pitch1_mm=60.0),
            reject("out-of-range-coord", seed_fid("box_bystander"), "UNSUPPORTED_PATTERN_GEOMETRY",
                   mode="linear", count1=2, direction1=[1.0, 0.0, 0.0], pitch1_mm=1.0e9),
            reject("unite-seed", fixture["unite_boss_feature_id"], "UNSUPPORTED_PATTERN_SEED",
                   mode="linear", count1=2, direction1=[1.0, 0.0, 0.0], pitch1_mm=60.0),
            reject("host-with-child", seed_fid("box_unite_host"),
                   "UNSUPPORTED_PATTERN_GEOMETRY",
                   mode="linear", count1=2, direction1=[1.0, 0.0, 0.0], pitch1_mm=60.0),
            reject("overlap-blocker", seed_fid("box_clearance_seed"), "UNSUPPORTED_PATTERN_OVERLAP",
                   mode="linear", count1=2, direction1=[1.0, 0.0, 0.0], pitch1_mm=60.0),
            reject("overlap-self", seed_fid("box_clearance_seed"), "UNSUPPORTED_PATTERN_OVERLAP",
                   mode="linear", count1=2, direction1=[1.0, 0.0, 0.0], pitch1_mm=20.0),
            reject("overlap-zero-clearance", seed_fid("box_clearance_seed"), "UNSUPPORTED_PATTERN_OVERLAP",
                   mode="linear", count1=2, direction1=[1.0, 0.0, 0.0], pitch1_mm=40.0),
            reject("stale-revision", linear_seed_fid, "STALE_REVISION",
                   stale=True, mode="linear", count1=3, direction1=[1.0, 0.0, 0.0], pitch1_mm=60.0),
        ]
        passed("2a-reject-schema-and-bridge-invalid",
               schema_rejections=schema_rejections, bridge_rejections=bridge_rejections)

        def prepare(tool: str, label: str, **payload):
            oid, res, _, _ = operation(tool, label, revision_id=part["revision_id"], **payload)
            plan = res.get("plan") or res
            return oid, plan.get("plan_id") or res["plan_id"], plan

        def prepare_pattern(label: str, key: str, expected_boxes: list[list[float]], **pat_args):
            sfid = seed_fid(key)
            oid, pid, plan = prepare("nx_prepare_feature_pattern", label, seed_feature_id=sfid, **pat_args)
            assert plan["kind"] == "create_feature_pattern" and plan["revision_id"] == part["revision_id"]
            assert plan["seed_feature_id"] == sfid
            assert plan["seed_body_id"] == body(key)["journal_id"]
            assert plan["count_includes_seed"] is True
            assert_bbox_close(plan["seed_bounds_mm"], expected_boxes[0], f"{label}-seed-bounds", tol=1e-4)
            preview = plan["preview"]
            assert isinstance(preview, dict), (label, redact_safe(plan))
            assert_bbox_close(preview["seed_bounds_mm"], expected_boxes[0], f"{label}-prev-seed", tol=1e-4)
            assert preview["expected_instance_count"] == len(expected_boxes) - 1, label
            assert preview["expected_total_bodies"] == len(part["bodies"]) + len(expected_boxes) - 1, label
            prev_bounds = preview["expected_instance_bounds_mm"]
            assert len(prev_bounds) == len(expected_boxes) - 1, label
            for idx, (act_b, exp_b) in enumerate(zip(prev_bounds, expected_boxes[1:])):
                assert_bbox_close(act_b, exp_b, f"{label}-prev-inst-{idx}", tol=1e-3)
            return oid, pid, sfid, plan

        # === Group 3: Clean preview + Linear EXTRUDE pattern + STALE_PLAN & re-pattern rejection ===
        bystander_bbox = oracles["box_bystander_bbox_mm"]
        bystander_preview_boxes = [
            bystander_bbox,
            [bystander_bbox[0] + 50.0, bystander_bbox[1], bystander_bbox[2],
             bystander_bbox[3] + 50.0, bystander_bbox[4], bystander_bbox[5]],
        ]
        preview_oid, _, _, preview_plan = prepare_pattern(
            "preview-bystander", "box_bystander", bystander_preview_boxes,
            mode="linear", count1=2, direction1=[1.0, 0.0, 0.0], pitch1_mm=50.0,
        )
        assert preview_plan["mode"] == "linear"
        unchanged("preview-bystander")
        passed("3a-prepare-preview-clean", prepare_op=preview_oid, revision_id=part["revision_id"])

        sibling_prep, sibling_plan, _, _ = prepare_pattern(
            "sibling-bystander", "box_bystander", bystander_preview_boxes,
            mode="linear", count1=2, direction1=[1.0, 0.0, 0.0], pitch1_mm=50.0,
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

        def do_pattern(
            case: str,
            pat_key: str,
            body_key: str,
            seed_type: str,
            expected_boxes: list[list[float]],
            *,
            mode: str,
            count1: int,
            **pat_args,
        ) -> None:
            prep_oid, pid, sfid, plan = prepare_pattern(pat_key, body_key, expected_boxes, mode=mode, count1=count1, **pat_args)
            assert plan["mode"] == mode
            expected_new = len(expected_boxes) - 1
            run = apply(pat_key, pid, CORE_PATTERN_CHECKS)
            for payload in (run["exec_res"], run["ver_ev"]):
                check_pattern_result(payload, sfid, mode, count1, expected_new,
                                     f"{pat_key}-{payload is run['ver_ev']}", **pat_args)
            res = run["exec_res"]
            fid = res["feature_id"]
            assert fid == run["ver_ev"]["feature_id"] and fid not in features
            assert by_journal(part["features"], fid)["feature_type"] in PATTERN_FEATURE_TYPES
            assert by_journal(part["features"], sfid)["feature_type"] == seed_type
            features[fid] = PATTERN_FEATURE_TYPES

            inst_rows = res["native_definition"]["instances"]
            for row in inst_rows:
                ofid = row["output_feature_id"]
                assert ofid not in features
                features[ofid] = ("IDENTICAL INSTANCE OUTPUT",)

            exp_corners = _expected_corners_for_pattern(
                fixture["bodies"][body_key]["bbox_mm"], mode, count1, **pat_args
            )
            vol = oracles["box_volume_mm3"]
            patterns[pat_key] = {
                "feature_id": fid,
                "body_ids": list(res["body_ids"]),
                "seed_key": body_key,
                "seed_fid": sfid,
                "seed_type": seed_type,
                "mode": mode,
                "expected_corners": exp_corners,
                "volume_mm3": vol,
            }
            check_model(pat_key)
            passed(case, **evidence(prep_oid, run), feature_id=fid, mode=mode,
                   seed_feature_type=seed_type, body_ids=list(res["body_ids"]),
                   instance_count=expected_new)

        do_pattern(
            "3b-linear-extrude-pattern",
            "linear", "box_extrude_linear", "EXTRUDE", oracles["linear_expected_bboxes_mm"],
            mode="linear", count1=3, direction1=[1.0, 0.0, 0.0], pitch1_mm=60.0,
        )

        stale_op, stale_code, stale_res, _, _ = operation(
            "nx_execute_plan", "sibling-stale", plan_id=sibling_plan, failure="STALE_PLAN"
        )
        assert stale_res.get("mutation_state") in (None, "UNCHANGED")
        unchanged("sibling-stale")
        repattern_rej = reject(
            "repattern-linear-seed", seed_fid("box_extrude_linear"), "UNSUPPORTED_PATTERN_SEED",
            mode="linear", count1=2, direction1=[0.0, -1.0, 0.0], pitch1_mm=50.0,
        )
        passed("3c-sibling-stale-and-repattern-seed", sibling_prepare_op=sibling_prep,
               sibling_stale_op=stale_op, sibling_stale_code=stale_code,
               repattern_seed_rejection=repattern_rej)

        # === Group 4: Rectangular BLOCK pattern + Circular EXTRUDE pattern ===
        do_pattern(
            "4a-rectangular-block-pattern",
            "rectangular", "box_block_rect", "BLOCK", oracles["rect_expected_bboxes_mm"],
            mode="rectangular", count1=2, direction1=[1.0, 0.0, 0.0], pitch1_mm=60.0,
            count2=3, direction2=[0.0, 1.0, 0.0], pitch2_mm=50.0,
        )
        do_pattern(
            "4b-circular-extrude-pattern",
            "circular", "box_extrude_circular", "EXTRUDE", oracles["circular_expected_bboxes_mm"],
            mode="circular", count1=4, axis_origin_mm=[0.0, 600.0, 0.0],
            axis_direction=[0.0, 0.0, 1.0], angle_deg=-45.0,
        )

        # === Group 5: Cross-feature EXTRUDE coexistence with all 3 patterns + M4 protection ===
        cross_sid = sketch_id("sk_cross_ready")
        assert inspect_sk(cross_sid)["journal_id"] == cross_sid
        prep, pid, _ = prepare(
            "nx_prepare_extrude", "cross-extrude-prep", sketch_id=cross_sid, mode="create",
            direction="positive", extent="finite", profile_output="solid",
            start_offset_mm=0.0, end_offset_mm=15.0,
        )
        extrude = apply("cross-extrude", pid, CORE_EXTRUDE_CHECKS)
        ext = extrude["exec_res"]
        extrude_id = ext["body_id"]
        assert ext["body_ids"] == [extrude_id]
        assert_bbox_close(ext["bbox_mm"], extrude_bbox, "cross-extrude", tol=1e-3)
        for payload in (ext, extrude["ver_ev"]):
            assert_vol_close(payload["volume_mm3"], oracles["cross_extrude_volume_mm3"], "cross-extrude", tol=0.05)
        ext_fid = verified_extrude_id(extrude, part, features)
        features[ext_fid] = ("EXTRUDE",)
        check_model("cross-extrude")
        passed("5a-cross-feature-extrude-with-patterns",
               extrude=evidence(prep, extrude), feature_id=ext_fid,
               body_id=extrude_id, volume_mm3=body_by_id(part, extrude_id)["volume_mm3"])

        # === Group 6: SaveCopy reopen round 1 -> T42 associative pattern regen -> SaveCopy reopen round 2 ===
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
            assert_capabilities_t35(read("nx_get_capabilities"), "AI_OWNED", True)
            prior = part
            part = read("nx_inspect_part", **creds)
            assert part["read_effects"]["is_modified_before_read"] is False
            assert part["read_effects"]["is_modified_after_read"] is False
            assert _num_close(strip_session_tags(prior["bodies"]),
                              strip_session_tags(part["bodies"]), 1e-3), label
            check_model(label)
            unchanged(label + "-second-read")
            return dict(
                save_op=save_oid,
                save_checks=checks,
                persisted_features=sorted(features.keys()),
                pattern_volumes_mm3={
                    k: [body_by_id(part, bid)["volume_mm3"] for bid in p["body_ids"]]
                    for k, p in patterns.items()
                },
            )

        save_path.parent.mkdir(parents=True, exist_ok=True)
        passed("6a-save-copy-reopen-round1", **reopen(save_path, "round1"))

        def width_dim(expected: float) -> tuple[str, str]:
            sid_lin = sketch_id("sk_extrude_linear")
            detail = inspect_sk(sid_lin)
            assert detail["journal_id"] == sid_lin
            width = fixture["sketches"]["sk_extrude_linear"]["constraints"]["width_dim"]
            dim = by_journal(detail["constraints"], width["journal_id"])
            assert dim["is_driving"] is True and abs(float(dim["value"]) - expected) < 1e-6
            return sid_lin, dim["journal_id"]

        sid_lin, cid_lin = width_dim(40.0)
        prep, pid, _ = prepare("nx_prepare_operation", "width-prep", sketch_id=sid_lin,
                               constraint_id=cid_lin, value="55", unit="mm")
        edit = apply("width", pid, SAVE_COPY_CHECKS)
        regenerated = True
        width_dim(55.0)
        check_model("width")
        lin_bodies = [body_by_id(part, bid) for bid in patterns["linear"]["body_ids"]]
        passed("6b-post-reopen-t42-upstream-edit", **evidence(prep, edit),
               regenerated_seed_volume_mm3=body("box_extrude_linear")["volume_mm3"],
               regenerated_linear_volumes_mm3=[b["volume_mm3"] for b in lin_bodies],
               regenerated_linear_bboxes_mm=[body_bbox(b) for b in lin_bodies])

        round2 = reopen(postreopen_save_path, "round2")
        width_dim(55.0)
        passed("6c-save-copy-reopen-round2", **round2,
               final_linear_bboxes_mm=[body_bbox(body_by_id(part, bid)) for bid in patterns["linear"]["body_ids"]],
               extrude_volume_mm3=body_by_id(part, extrude_id)["volume_mm3"],
               bystander_volume_mm3=body("box_bystander")["volume_mm3"])
        summary["reopen_verified"] = True
        summary["verdict"] = "V5_P4_T35_LIVE_PASS"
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
    assert not summary["halted"] and summary.get("verdict") == "V5_P4_T35_LIVE_PASS"
    print("V5_P4_T35_LIVE_PASS")


if __name__ == "__main__":
    main()
