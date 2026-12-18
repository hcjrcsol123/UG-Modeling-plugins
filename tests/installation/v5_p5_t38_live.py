"""V5 P5 T38 isolated UG11 11.0.0.33 F14 native hole acceptance via STDIO."""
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
    assert_bbox_close, assert_checks_verified,
    assert_part_state_restored, assert_vol_close, body_bbox, body_by_id,
    extract_nx_error_code, redact_safe, resolve_mcp_json, safe_err_summary,
    strip_session_tags, ver_evidence, wait_op,
)
from v5_p4_t37_live import (
    assert_fixture_build, build_verified_handoff, by_journal, verified_extrude_id,
)


CORE_HOLE_CHECKS = (
    "hole_definition",
    "hole_coverage",
    "model_preservation",
    "body_effect",
    "geometry",
    "bodies",
    "history",
    "support_associations",
)
HOLE_FEATURE_TYPES = ("HOLE PACKAGE",)


class T38McpClient(RedactingMcpClient):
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


def _assert_t38_bystander_preserved(part_snap: dict, bystander_id: str, expected_bbox: list[float], expected_vol: float, label: str) -> None:
    b = body_by_id(part_snap, bystander_id)
    assert b["is_solid"] is True, (label, b.get("journal_id"), b.get("is_solid"))
    assert_vol_close(b["volume_mm3"], expected_vol, f"{label}-bystander-vol", tol=0.05)
    assert_bbox_close(body_bbox(b), expected_bbox, f"{label}-bystander-bbox", tol=1e-3)
    assert len(b.get("faces") or []) == 6, (label, len(b.get("faces") or []))
    assert len(b.get("edges") or []) == 12, (label, len(b.get("edges") or []))


def _check_hole_result(
    payload: dict,
    body_effect: dict,
    target_body_id: str,
    kind: str,
    depth_mode: str,
    position_mm: list[float],
    direction: list[float],
    label: str,
    *,
    diameter_mm: float | None = None,
    hole_depth_mm: float | None = None,
    counterbore_diameter_mm: float | None = None,
    counterbore_depth_mm: float | None = None,
    countersink_diameter_mm: float | None = None,
    countersink_angle_deg: float | None = None,
    thread_standard: str | None = None,
    thread_size: str | None = None,
    radial_engage: str | None = None,
    pitch_mm: float | None = None,
    hand: str | None = None,
    thread_depth_mm: float | None = None,
    expected_tap_drill_mm: float | None = None,
    expected_major_mm: float | None = None,
    expected_minor_mm: float | None = None,
) -> None:
    assert payload.get("kind") == "create_hole", (label, redact_safe(payload))
    assert payload.get("target_body_id") == target_body_id, (label, redact_safe(payload))
    assert payload.get("body_id") == target_body_id, (label, redact_safe(payload))
    assert payload.get("body_ids") == [target_body_id], (label, redact_safe(payload))
    assert payload.get("hole_kind") == kind, (label, redact_safe(payload))
    assert payload.get("depth_mode") == depth_mode, (label, redact_safe(payload))
    assert payload.get("physical_thread_geometry") is False, (label, redact_safe(payload))

    defn = payload.get("native_definition")
    assert isinstance(defn, dict), (label, redact_safe(payload))
    assert defn.get("kind") == kind, (label, redact_safe(defn))
    assert defn.get("depth_mode") == depth_mode, (label, redact_safe(defn))
    _vec_close(defn.get("position_mm"), position_mm, f"{label}-pos", tol=1e-5)
    _vec_close(defn.get("direction"), direction, f"{label}-dir", tol=1e-6)
    if depth_mode == "blind":
        assert abs(float(defn["hole_depth_mm"]) - float(hole_depth_mm)) <= 1e-5, (label, defn.get("hole_depth_mm"))
    if kind != "threaded":
        assert abs(float(defn["diameter_mm"]) - float(diameter_mm)) <= 1e-5, (label, defn.get("diameter_mm"))
    if kind == "counterbore":
        assert abs(float(defn["counterbore_diameter_mm"]) - float(counterbore_diameter_mm)) <= 1e-5, label
        assert abs(float(defn["counterbore_depth_mm"]) - float(counterbore_depth_mm)) <= 1e-5, label
    if kind == "countersink":
        assert abs(float(defn["countersink_diameter_mm"]) - float(countersink_diameter_mm)) <= 1e-5, label
        assert abs(float(defn["countersink_angle_deg"]) - float(countersink_angle_deg)) <= 1e-5, label
    if kind == "threaded":
        assert defn.get("thread_readback_source") == "uf_modl_ask_symb_thread_parms", (label, redact_safe(defn))
        assert defn.get("thread_standard") == thread_standard, (label, defn.get("thread_standard"))
        assert defn.get("thread_size") == thread_size, (label, defn.get("thread_size"))
        assert defn.get("radial_engage") == radial_engage, (label, defn.get("radial_engage"))
        assert defn.get("hand") == hand, (label, defn.get("hand"))
        assert abs(float(defn["pitch_mm"]) - float(pitch_mm)) <= 1e-6, (label, defn.get("pitch_mm"))
        assert abs(float(defn["thread_depth_mm"]) - float(thread_depth_mm)) <= 1e-5, (label, defn.get("thread_depth_mm"))
        assert abs(float(defn["tap_drill_diameter_mm"]) - float(expected_tap_drill_mm)) <= 1e-4, (label, defn.get("tap_drill_diameter_mm"))
        assert abs(float(defn["thread_major_diameter_mm"]) - float(expected_major_mm)) <= 1e-4, (label, defn.get("thread_major_diameter_mm"))
        assert abs(float(defn["thread_minor_diameter_mm"]) - float(expected_minor_mm)) <= 1e-4, (label, defn.get("thread_minor_diameter_mm"))
        entities = defn.get("thread_symbol_entities")
        assert isinstance(entities, list) and len(entities) == 2, (label, redact_safe(entities))
        for ent in entities:
            assert isinstance(ent, dict) and "Arc" in str(ent.get("type")), (label, redact_safe(ent))
            assert ent.get("id") and ent.get("tag"), (label, redact_safe(ent))
        assert len({ent["id"] for ent in entities}) == 2, (label, redact_safe(entities))

    assert isinstance(body_effect, dict), (label, redact_safe(body_effect))
    assert body_effect["status"] == "VERIFIED", (label, redact_safe(body_effect))
    assert body_effect["one_target_solid"] is True, (label, redact_safe(body_effect))
    assert body_effect["target_volume_reduced"] is True, (label, redact_safe(body_effect))
    assert body_effect["body_count_preserved"] is True, (label, redact_safe(body_effect))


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
        raise RuntimeError("T38 acceptance requires Python assertions enabled")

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
            save_path = Path(args.output_dir) / "T38-Hole-final.prt"
        else:
            raise ValueError("--output-dir or --save-part is required unless --bootstrap-only is specified")
        postreopen_save_path = save_path.with_name(f"{save_path.stem}-postreopen{save_path.suffix}")
        assert not save_path.exists(), f"save-part already exists: {save_path}"
        assert not postreopen_save_path.exists(), f"postreopen save-part already exists: {postreopen_save_path}"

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
        oid = f"v5p5t38-{label}-{uuid.uuid4().hex[:12]}"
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
        required_checks: tuple[str, ...] = CORE_HOLE_CHECKS,
    ) -> dict:
        exec_oid, exec_res, _, _ = operation("nx_execute_plan", f"{label}-exec", plan_id=plan_id)
        assert exec_res.get("mutation_state") == "APPLIED", safe_err_summary(f"{label}-exec", exec_res)
        new_rev = exec_res["revision_id"]
        assert new_rev != prev_revision, (label, prev_revision, new_rev)
        get_op = read("nx_get_operation", operation_id=exec_oid)
        assert get_op.get("operation_id") == exec_oid, safe_err_summary(f"{label}-get-op", get_op)
        assert get_op.get("state") == "SUCCEEDED", safe_err_summary(f"{label}-get-op", get_op)
        ver_oid, ver_res, _, _ = operation(
            "nx_verify_part", f"{label}-verify", execute_operation_id=exec_oid
        )
        assert ver_res.get("verified") is True, safe_err_summary(f"{label}-verify", ver_res)
        checks = assert_checks_verified(ver_res.get("checks"), f"{label}-verify", required=required_checks)
        return {
            "plan_id": plan_id,
            "execute_op": exec_oid,
            "get_op": get_op["operation_id"],
            "verify_op": ver_oid,
            "exec_res": exec_res,
            "ver_res": ver_res,
            "ver_ev": ver_evidence(ver_res),
            "checks": checks,
            "revision_id": ver_res.get("revision_id") or new_rev,
        }

    def assert_capabilities_t38(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_adapter_scope"] == "ug11_direct", redact_safe(caps)
        assert caps["model_write_enabled"] is expected_write, redact_safe(caps)
        assert caps["model_hole_adapter_available"] is True, redact_safe(caps)
        assert caps["model_hole_write_enabled"] is expected_write, redact_safe(caps)
        assert "operation.prepare_hole" in caps["available_operations"], redact_safe(caps["available_operations"])
        native = caps.get("model_native_geometry_support") or {}
        assert "operation.prepare_hole" in (native.get("prepare_operations") or []), redact_safe(native)
        hole_cap = native.get("hole") or {}
        assert hole_cap.get("prepare_operation") == "operation.prepare_hole", redact_safe(hole_cap)
        assert hole_cap.get("adapter_available") is True, redact_safe(hole_cap)
        assert hole_cap.get("write_enabled") is expected_write, redact_safe(hole_cap)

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
        assert st_pre["model_hole_adapter_available"] is True
        assert st_pre["model_hole_write_enabled"] is False
        summary["model_adapter_scope"] = st_pre["model_adapter_scope"]

        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t38(caps_pre, "HUMAN_OWNED", False)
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
        assert st_post["model_hole_adapter_available"] is True
        assert st_post["model_hole_write_enabled"] is True
        caps_post = read("nx_get_capabilities")
        assert_capabilities_t38(caps_post, "AI_OWNED", True)
        assert caps_post["model_save_copy_enabled"] is True

        part0 = read("nx_inspect_part", **creds)
        assert part0["read_effects"]["is_modified_before_read"] is False
        assert part0["read_effects"]["is_modified_after_read"] is False
        initial_revision = part0["revision_id"]

        part = part0
        oracles = fixture["oracles"]
        expected_volumes = {
            key: spec["expected_volume_mm3"]
            for key, spec in fixture["bodies"].items()
            if spec["is_solid"]
        }
        hole_features: dict[str, str] = {}
        other_features: dict[str, tuple[str, ...]] = {}
        regenerated_t42 = False
        extrude_id: str | None = None
        extrude_bbox = oracles["cross_extrude_bbox_mm"]

        def passed(case: str, **details) -> None:
            summary["cases"].append({"case": case, "status": "PASS", **details})

        def body(key: str) -> dict:
            return body_by_id(part, fixture["bodies"][key]["body_journal_id"])

        def sketch_id(key: str) -> str:
            jid = fixture["sketches"][key]["sketch_journal_id"]
            return by_journal(part["sketches"], jid)["journal_id"]

        def support_safe() -> None:
            sid = sketch_id("sk_m4_safe")
            sk = inspect_sk(sid)
            assert sk["journal_id"] == sid
            assoc = sk["support_association"]
            assert assoc["support_kind"] == "FACE_SELECTOR", redact_safe(assoc)
            assert assoc["support_body_id"] == body("blk_m4")["journal_id"]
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
            expected_bodies = len(fixture["bodies"]) + int(extrude_id is not None)
            assert len(part["bodies"]) == expected_bodies, (label, len(part["bodies"]), expected_bodies)
            _assert_t38_bystander_preserved(
                part,
                body("blk_bystander")["journal_id"],
                oracles["blk_bystander_bbox_mm"],
                oracles["blk_bystander_volume_mm3"],
                label,
            )
            support_safe()
            for fid, expected_type in hole_features.items():
                actual_type = by_journal(part["features"], fid)["feature_type"]
                assert actual_type in HOLE_FEATURE_TYPES and actual_type == expected_type, (label, fid, actual_type)
            for fid, allowed_types in other_features.items():
                actual_type = by_journal(part["features"], fid)["feature_type"]
                assert actual_type in allowed_types, (label, fid, actual_type, allowed_types)
            for bkey, exp_vol in expected_volumes.items():
                rec = body(bkey)
                assert rec["is_solid"] is True, (label, bkey)
                assert_vol_close(rec["volume_mm3"], exp_vol, f"{label}-{bkey}-vol", tol=0.05)
                exp_bbox = oracles["t42_width55_bbox_mm"] if (bkey == "extrude_t42" and regenerated_t42) else fixture["bodies"][bkey]["bbox_mm"]
                assert_bbox_close(body_bbox(rec), exp_bbox, f"{label}-{bkey}-bbox", tol=1e-3)
            if extrude_id is not None:
                rec = body_by_id(part, extrude_id)
                assert rec["is_solid"] is True
                assert_vol_close(rec["volume_mm3"], oracles["cross_extrude_volume_mm3"], label, tol=0.05)
                assert_bbox_close(body_bbox(rec), extrude_bbox, label, tol=1e-3)

        assert len(part["bodies"]) == len(fixture["bodies"]) == 9
        for key, spec in fixture["bodies"].items():
            rec = body(key)
            assert rec["is_solid"] is spec["is_solid"], key
            assert_bbox_close(body_bbox(rec), spec["bbox_mm"], key, tol=1e-3)
            if spec["is_solid"]:
                assert_vol_close(rec["volume_mm3"], spec["expected_volume_mm3"], key, tol=0.05)
            else:
                assert rec["volume_mm3"] is None
        assert len({sketch_id(k) for k in fixture["sketches"]}) == len(part["sketches"]) == 4
        check_model("g1")
        passed("1a-clean-read-and-capabilities", initial_revision=initial_revision,
               body_count=len(part["bodies"]), sketch_count=len(part["sketches"]), build=fixture["build"])

        # === Group 2: Negative rejections (MCP schema -32602 + bridge rejections) ===
        simple_jid = body("blk_simple")["journal_id"]
        thread_metric_jid = body("blk_thread_metric")["journal_id"]
        sheet_jid = body("sheet_unsupported")["journal_id"]

        base_simple = {
            "target_body_id": simple_jid,
            "kind": "simple",
            "depth_mode": "blind",
            "position_mm": [15.0, 20.0, 20.0],
            "direction": [0.0, 0.0, -1.0],
            "diameter_mm": 6.0,
            "hole_depth_mm": 12.0,
        }
        base_cbore = {
            "target_body_id": body("blk_cbore")["journal_id"],
            "kind": "counterbore",
            "depth_mode": "blind",
            "position_mm": [95.0, 20.0, 20.0],
            "direction": [0.0, 0.0, -1.0],
            "diameter_mm": 6.0,
            "hole_depth_mm": 14.0,
            "counterbore_diameter_mm": 11.0,
            "counterbore_depth_mm": 4.0,
        }
        base_csink = {
            "target_body_id": body("blk_csink")["journal_id"],
            "kind": "countersink",
            "depth_mode": "blind",
            "position_mm": [175.0, 20.0, 20.0],
            "direction": [0.0, 0.0, -1.0],
            "diameter_mm": 6.0,
            "hole_depth_mm": 14.0,
            "countersink_diameter_mm": 12.0,
            "countersink_angle_deg": 90.0,
        }
        base_thread = {
            "target_body_id": thread_metric_jid,
            "kind": "threaded",
            "depth_mode": "blind",
            "position_mm": [15.0, 100.0, 20.0],
            "direction": [0.0, 0.0, -1.0],
            "hole_depth_mm": 14.0,
            "thread_standard": "Metric Coarse",
            "thread_size": "M5 x 0.8",
            "radial_engage": "0.75",
            "pitch_mm": 0.8,
            "hand": "right",
            "thread_depth_mm": 10.0,
        }

        schema_invalid_cases = [
            ("missing-diameter-mm", {k: v for k, v in base_simple.items() if k != "diameter_mm"}),
            ("missing-hole-depth-blind", {k: v for k, v in base_simple.items() if k != "hole_depth_mm"}),
            ("missing-radial-engage", {k: v for k, v in base_thread.items() if k != "radial_engage"}),
            ("through-with-hole-depth", {
                "target_body_id": simple_jid, "kind": "simple", "depth_mode": "through",
                "position_mm": [35.0, 20.0, 20.0], "direction": [0.0, 0.0, -1.0],
                "diameter_mm": 6.0, "hole_depth_mm": 10.0,
            }),
            ("invalid-depth-zero", {**base_simple, "hole_depth_mm": 0.0}),
            ("invalid-diameter-negative", {**base_simple, "diameter_mm": -6.0}),
            ("cbore-diameter-le-bore", {**base_cbore, "counterbore_diameter_mm": 6.0}),
            ("cbore-depth-ge-bore", {**base_cbore, "counterbore_depth_mm": 14.0}),
            ("csink-diameter-le-bore", {**base_csink, "countersink_diameter_mm": 5.0}),
            ("csink-angle-180", {**base_csink, "countersink_angle_deg": 180.0}),
            ("csink-angle-zero", {**base_csink, "countersink_angle_deg": 0.0}),
            ("thread-bad-hand", {**base_thread, "hand": "clockwise"}),
            ("thread-depth-gt-bore", {**base_thread, "thread_depth_mm": 15.0}),
        ]
        schema_rejections = []
        for tag, payload in schema_invalid_cases:
            rpc_err = client.call_expect_rpc_error(
                "nx_prepare_hole",
                dict(creds, operation_id=f"v5p5t38-{tag}-{uuid.uuid4().hex[:10]}",
                     revision_id=part["revision_id"], **payload),
            )
            assert rpc_err.get("code") == -32602, (tag, redact_safe(rpc_err))
            schema_rejections.append({"probe": tag, "code": rpc_err["code"]})
        unchanged("schema-rejections")

        def reject(label: str, expected: str | tuple[str, ...], *, stale: bool = False, **hole_args) -> dict:
            oid, code, res, _, _ = operation(
                "nx_prepare_hole", label, failure=expected,
                revision_id="stale-rev-0" if stale else part["revision_id"],
                **hole_args,
            )
            assert res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(res)
            unchanged(label)
            return {"probe": label, "operation_id": oid, "code": code}

        bridge_rejections = [
            reject("entry-off-face", "INVALID_HOLE_ENTRY",
                   **{**base_simple, "position_mm": [500.0, 500.0, 20.0]}),
            reject("entry-wrong-direction", "INVALID_HOLE_ENTRY",
                   **{**base_simple, "direction": [0.0, 0.0, 1.0]}),
            reject("entry-non-normal", "INVALID_HOLE_ENTRY",
                   **{**base_simple, "direction": [1.0, 0.0, -1.0]}),
            reject("thread-unknown-standard", "THREAD_STANDARD_UNAVAILABLE",
                   **{**base_thread, "thread_standard": "UnknownStandard"}),
            reject("thread-wrong-pitch", "THREAD_STANDARD_UNAVAILABLE",
                   **{**base_thread, "pitch_mm": 1.0}),
            reject("unsupported-sheet-body", "UNSUPPORTED_BODY",
                   **{**base_simple, "target_body_id": sheet_jid,
                      "position_mm": [90.0, 200.0, 7.5], "direction": [0.0, 1.0, 0.0]}),
            reject("stale-revision", "STALE_REVISION", stale=True, **base_simple),
        ]
        passed("2a-reject-schema-and-bridge-invalid",
               schema_rejections=schema_rejections, bridge_rejections=bridge_rejections)

        def prepare(tool: str, label: str, **payload):
            oid, res, _, _ = operation(tool, label, revision_id=part["revision_id"], **payload)
            plan = res.get("plan") or res
            return oid, plan.get("plan_id") or res["plan_id"], plan

        def apply(label: str, pid: str, checks: tuple[str, ...]) -> dict:
            nonlocal part
            run = execute_and_verify(label, pid, part["revision_id"], checks)
            part = read("nx_inspect_part", **creds)
            assert part["revision_id"] == run["revision_id"], label
            return run

        def evidence(prep_oid: str, run: dict) -> dict:
            return dict(prepare_op=prep_oid, execute_op=run["execute_op"],
                        get_op=run["get_op"], verify_op=run["verify_op"], checks=run["checks"])

        def do_hole(label: str, body_key: str, removed_mm3: float, **hole_args) -> dict:
            target_jid = body(body_key)["journal_id"]
            prep_oid, pid, plan = prepare("nx_prepare_hole", f"{label}-prep", target_body_id=target_jid, **hole_args)
            assert plan["kind"] == "create_hole" and plan["revision_id"] == part["revision_id"], label
            assert plan["target_body_id"] == target_jid, label
            assert plan["physical_thread_geometry"] is False, label
            assert plan["entry_check"]["status"] == "VERIFIED", redact_safe(plan)

            run = apply(label, pid, CORE_HOLE_CHECKS)
            exec_res = run["exec_res"]
            ver_res = run["ver_res"]
            ver_ev = run["ver_ev"]
            check_kwargs = {
                k: v for k, v in hole_args.items()
                if k in (
                    "diameter_mm", "hole_depth_mm",
                    "counterbore_diameter_mm", "counterbore_depth_mm",
                    "countersink_diameter_mm", "countersink_angle_deg",
                    "thread_standard", "thread_size", "radial_engage",
                    "pitch_mm", "hand", "thread_depth_mm",
                )
            }
            if hole_args["kind"] == "threaded":
                assert isinstance(plan.get("thread_standard_table"), dict), redact_safe(plan)
                tbl = plan["thread_standard_table"]
                check_kwargs["expected_tap_drill_mm"] = tbl["tap_drill_diameter_mm"]
                check_kwargs["expected_major_mm"] = tbl["major_diameter_mm"]
                check_kwargs["expected_minor_mm"] = tbl["minor_diameter_mm"]
            for payload, body_effect in (
                (exec_res, exec_res["body_effect"]),
                (ver_ev, ver_res["checks"]["body_effect"]["evidence"]),
            ):
                _check_hole_result(
                    payload, body_effect, target_jid, hole_args["kind"], hole_args["depth_mode"],
                    hole_args["position_mm"], hole_args["direction"], f"{label}-{payload is ver_ev}",
                    **check_kwargs,
                )

            fid = exec_res["feature_id"]
            assert fid == ver_ev["feature_id"] and fid not in hole_features, (label, fid)
            assert by_journal(part["features"], fid)["feature_type"] in HOLE_FEATURE_TYPES, label
            hole_features[fid] = by_journal(part["features"], fid)["feature_type"]

            expected_volumes[body_key] -= removed_mm3
            check_model(label)
            return {**evidence(prep_oid, run), "feature_id": fid, "body_volume_mm3": body(body_key)["volume_mm3"]}

        # === Group 3: Clean read-only preview does NOT modify work part ===
        preview_oid, _, preview_plan = prepare(
            "nx_prepare_hole", "preview-simple",
            target_body_id=simple_jid, kind="simple", depth_mode="blind",
            position_mm=[15.0, 20.0, 20.0], direction=[0.0, 0.0, -1.0],
            diameter_mm=6.0, hole_depth_mm=12.0,
        )
        assert preview_plan["kind"] == "create_hole"
        unchanged("preview-simple")
        passed("3a-prepare-preview-clean", prepare_op=preview_oid, revision_id=part["revision_id"])

        # === Group 4: Simple blind, simple through, and side +X planar face simple blind ===
        g4_blind = do_hole(
            "simple-blind", "blk_simple", oracles["simple_blind_removed_mm3"],
            kind="simple", depth_mode="blind",
            position_mm=[15.0, 20.0, 20.0], direction=[0.0, 0.0, -1.0],
            diameter_mm=6.0, hole_depth_mm=12.0,
        )
        g4_through = do_hole(
            "simple-through", "blk_simple", oracles["simple_through_removed_mm3"],
            kind="simple", depth_mode="through",
            position_mm=[35.0, 20.0, 20.0], direction=[0.0, 0.0, -1.0],
            diameter_mm=6.0,
        )
        g4_side_x = do_hole(
            "simple-side-x", "blk_simple", oracles["simple_side_x_removed_mm3"],
            kind="simple", depth_mode="blind",
            position_mm=[60.0, 20.0, 10.0], direction=[-1.0, 0.0, 0.0],
            diameter_mm=5.0, hole_depth_mm=10.0,
        )
        passed("4a-simple-blind-through-and-side-x", blind=g4_blind, through=g4_through, side_x=g4_side_x)

        # === Group 5: Counterbore blind & counterbore through ===
        g5_blind = do_hole(
            "cbore-blind", "blk_cbore", oracles["cbore_blind_removed_mm3"],
            kind="counterbore", depth_mode="blind",
            position_mm=[95.0, 20.0, 20.0], direction=[0.0, 0.0, -1.0],
            diameter_mm=6.0, hole_depth_mm=14.0,
            counterbore_diameter_mm=11.0, counterbore_depth_mm=4.0,
        )
        g5_through = do_hole(
            "cbore-through", "blk_cbore", oracles["cbore_through_removed_mm3"],
            kind="counterbore", depth_mode="through",
            position_mm=[125.0, 20.0, 20.0], direction=[0.0, 0.0, -1.0],
            diameter_mm=6.0,
            counterbore_diameter_mm=11.0, counterbore_depth_mm=4.0,
        )
        passed("5a-counterbore-blind-and-through", blind=g5_blind, through=g5_through)

        # === Group 6: Countersink blind & countersink through ===
        g6_blind = do_hole(
            "csink-blind", "blk_csink", oracles["csink_blind_removed_mm3"],
            kind="countersink", depth_mode="blind",
            position_mm=[175.0, 20.0, 20.0], direction=[0.0, 0.0, -1.0],
            diameter_mm=6.0, hole_depth_mm=14.0,
            countersink_diameter_mm=12.0, countersink_angle_deg=90.0,
        )
        g6_through = do_hole(
            "csink-through", "blk_csink", oracles["csink_through_removed_mm3"],
            kind="countersink", depth_mode="through",
            position_mm=[205.0, 20.0, 20.0], direction=[0.0, 0.0, -1.0],
            diameter_mm=6.0,
            countersink_diameter_mm=12.0, countersink_angle_deg=90.0,
        )
        passed("6a-countersink-blind-and-through", blind=g6_blind, through=g6_through)

        # === Group 7: Standard threaded holes (Metric Coarse M5 x 0.8 + Inch UNC 1/4-20) ===
        g7_metric_blind = do_hole(
            "thread-metric-blind", "blk_thread_metric", oracles["thread_metric_blind_removed_mm3"],
            kind="threaded", depth_mode="blind",
            position_mm=[15.0, 100.0, 20.0], direction=[0.0, 0.0, -1.0],
            hole_depth_mm=14.0, thread_standard="Metric Coarse", thread_size="M5 x 0.8",
            radial_engage="0.75", pitch_mm=0.8, hand="right", thread_depth_mm=10.0,
        )
        g7_metric_through = do_hole(
            "thread-metric-through", "blk_thread_metric", oracles["thread_metric_through_removed_mm3"],
            kind="threaded", depth_mode="through",
            position_mm=[45.0, 100.0, 20.0], direction=[0.0, 0.0, -1.0],
            thread_standard="Metric Coarse", thread_size="M5 x 0.8",
            radial_engage="0.75", pitch_mm=0.8, hand="left", thread_depth_mm=12.0,
        )
        g7_inch_blind = do_hole(
            "thread-inch-blind", "blk_thread_inch", oracles["thread_inch_blind_removed_mm3"],
            kind="threaded", depth_mode="blind",
            position_mm=[105.0, 100.0, 20.0], direction=[0.0, 0.0, -1.0],
            hole_depth_mm=14.0, thread_standard="Inch UNC", thread_size="1/4-20",
            radial_engage="0.75", pitch_mm=1.27, hand="right", thread_depth_mm=10.0,
        )
        passed("7a-threaded-metric-and-inch",
               metric_blind=g7_metric_blind, metric_through=g7_metric_through, inch_blind=g7_inch_blind)

        # === Group 8: M4 FACE_SELECTOR safety (safe hole + intrusive rollback + STALE_PLAN replay) ===
        g8_safe = do_hole(
            "m4-safe-hole", "blk_m4", oracles["m4_safe_removed_mm3"],
            kind="simple", depth_mode="blind",
            position_mm=[460.0, 25.0, 20.0], direction=[0.0, 0.0, -1.0],
            diameter_mm=6.0, hole_depth_mm=12.0,
        )
        sibling_prep, sibling_plan, _ = prepare(
            "nx_prepare_hole", "m4-sibling-prep",
            target_body_id=body("blk_simple")["journal_id"],
            kind="simple", depth_mode="blind",
            position_mm=[25.0, 10.0, 20.0], direction=[0.0, 0.0, -1.0],
            diameter_mm=4.0, hole_depth_mm=8.0,
        )
        m4_prep, m4_intrusive_plan, _ = prepare(
            "nx_prepare_hole", "m4-intrusive-prep",
            target_body_id=body("blk_m4")["journal_id"],
            kind="simple", depth_mode="blind",
            position_mm=[415.0, 25.0, 20.0], direction=[0.0, 0.0, -1.0],
            diameter_mm=6.0, hole_depth_mm=12.0,
        )
        rb_oid, rb_code, rb_res, rb_env, _ = operation(
            "nx_execute_plan", "m4-intrusive-exec",
            plan_id=m4_intrusive_plan, failure="M3_OPERATION_ROLLED_BACK",
        )
        assert rb_env.get("state") == "FAILED" and rb_res.get("mutation_state") == "ROLLED_BACK", redact_safe(rb_res)
        assert rb_res.get("operation_exception_code") in (
            "F14_POSTCONDITION_FAILED", "F14_PRESERVATION_FAILED",
            "M4_SUPPORT_ASSOCIATION_FAILED", "M4_FACE_ASSOCIATION_INVALID",
        ), redact_safe(rb_res)
        diag = rb_res.get("operation_diagnostics")
        assert isinstance(diag, dict), ("Missing operation_diagnostics", redact_safe(rb_res))
        rb_ver = diag.get("rollback_verification")
        assert isinstance(rb_ver, dict) and rb_ver.get("executed") is True and rb_ver.get("verified") is True, redact_safe(rb_ver)
        support = diag["support_associations"]
        assert support["status"] == "MISMATCH", redact_safe(support)
        associations = support["evidence"]["associations"]
        assoc_map = {item["sketch_id"]: item["status"] for item in associations}
        assert assoc_map[sketch_id("sk_m4_safe")] == "MISMATCH", redact_safe(associations)
        advance = rb_res.get("rollback_revision_advance")
        assert isinstance(advance, dict) and advance.get("revision_advanced_past_prepared") is True, redact_safe(rb_res)

        before_rb = part
        part = read("nx_inspect_part", **creds)
        assert int(part["revision_id"]) > int(before_rb["revision_id"]), (before_rb["revision_id"], part["revision_id"])
        assert part["revision_id"] == advance["revision_id_after_rollback"], (part["revision_id"], advance)
        assert_part_state_restored(before_rb, part, "m4-intrusive-rollback")
        check_model("m4-intrusive-rollback")

        replay_oid, replay_code, replay_res, _, _ = operation(
            "nx_execute_plan", "m4-same-plan-replay",
            plan_id=m4_intrusive_plan, failure=("PLAN_ALREADY_USED", "STALE_PLAN"),
        )
        assert replay_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(replay_res)
        unchanged("m4-same-plan-replay")

        stale_oid, stale_code, stale_res, _, _ = operation(
            "nx_execute_plan", "m4-sibling-stale",
            plan_id=sibling_plan, failure="STALE_PLAN",
        )
        assert stale_res.get("mutation_state") in (None, "UNCHANGED"), redact_safe(stale_res)
        unchanged("m4-sibling-stale")
        passed("8a-m4-safe-and-intrusive-rollback-stale",
               safe_hole=g8_safe, intrusive_prepare_op=m4_prep, intrusive_execute_op=rb_oid,
               rollback_code=rb_code, rollback_verification={k: rb_ver[k] for k in ("executed", "verified")},
               rollback_revision_advance=advance,
               support_check_status=support["status"],
               sk_m4_safe_status=assoc_map[sketch_id("sk_m4_safe")],
               same_plan_replay_op=replay_oid, same_plan_replay_code=replay_code,
               sibling_prepare_op=sibling_prep, sibling_stale_op=stale_oid, sibling_stale_code=stale_code)

        # === Group 9: Cross-feature coexistence on EXTRUDE_T42 + independent EXTRUDE ===
        g9_t42_simple = do_hole(
            "t42-simple", "extrude_t42", oracles["t42_simple_removed_mm3"],
            kind="simple", depth_mode="blind",
            position_mm=[315.0, 15.0, 20.0], direction=[0.0, 0.0, -1.0],
            diameter_mm=6.0, hole_depth_mm=12.0,
        )
        g9_t42_thread = do_hole(
            "t42-thread", "extrude_t42", oracles["t42_thread_removed_mm3"],
            kind="threaded", depth_mode="blind",
            position_mm=[328.0, 15.0, 20.0], direction=[0.0, 0.0, -1.0],
            hole_depth_mm=14.0, thread_standard="Metric Coarse", thread_size="M5 x 0.8",
            radial_engage="0.75", pitch_mm=0.8, hand="right", thread_depth_mm=10.0,
        )
        cross_sid = sketch_id("sk_cross_ready")
        assert inspect_sk(cross_sid)["journal_id"] == cross_sid
        cross_prep, cross_pid, _ = prepare(
            "nx_prepare_extrude", "cross-extrude-prep", sketch_id=cross_sid, mode="create",
            direction="positive", extent="finite", profile_output="solid",
            start_offset_mm=0.0, end_offset_mm=15.0,
        )
        cross_run = apply("cross-extrude", cross_pid, CORE_EXTRUDE_CHECKS)
        ext_res = cross_run["exec_res"]
        extrude_id = ext_res["body_id"]
        assert ext_res["body_ids"] == [extrude_id]
        assert_bbox_close(ext_res["bbox_mm"], extrude_bbox, "cross-extrude", tol=1e-3)
        for payload in (ext_res, cross_run["ver_ev"]):
            assert_vol_close(payload["volume_mm3"], oracles["cross_extrude_volume_mm3"], "cross-extrude", tol=0.05)
        ext_fid = verified_extrude_id(cross_run, part, other_features)
        other_features[ext_fid] = ("EXTRUDE",)
        check_model("cross-extrude")
        passed("9a-cross-feature-extrude-with-holes",
               t42_simple=g9_t42_simple, t42_thread=g9_t42_thread,
               cross_extrude=evidence(cross_prep, cross_run),
               cross_feature_id=ext_fid, cross_body_id=extrude_id)

        # === Group 10: Two rounds of nx_save_copy(reopen=True) + T42 width 40->55 mm edit ===
        def reopen(path: Path, label: str) -> dict:
            nonlocal part
            old = dict(creds)
            save_oid, saved, _, _ = operation(
                "nx_save_copy", label, target_path=str(path), reopen=True,
                on_completed=apply_rotated_creds,
            )
            assert saved["saved"] is True and saved["reopened"] is True, redact_safe(saved)
            assert creds["ownership_id"] != old["ownership_id"]
            assert creds["binding_epoch"] > old["binding_epoch"]
            checks = assert_checks_verified(saved["checks"], label, SAVE_COPY_CHECKS)
            comparison = saved["evidence"]["reopen_comparison"]
            assert comparison["hole_definitions"] is True, redact_safe(comparison)
            assert_capabilities_t38(read("nx_get_capabilities"), "AI_OWNED", True)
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
                hole_definitions_verified=comparison["hole_definitions"],
                persisted_hole_features=sorted(hole_features.keys()),
                body_volumes_mm3={k: body(k)["volume_mm3"] for k in expected_volumes},
            )

        save_path.parent.mkdir(parents=True, exist_ok=True)
        passed("10a-save-copy-reopen-round1", **reopen(save_path, "round1"))

        def t42_width_dim(expected: float) -> tuple[str, str]:
            sid_t42 = sketch_id("sk_t42")
            detail = inspect_sk(sid_t42)
            assert detail["journal_id"] == sid_t42
            width = fixture["sketches"]["sk_t42"]["constraints"]["width_dim"]
            dim = by_journal(detail["constraints"], width["journal_id"])
            assert dim["is_driving"] is True and abs(float(dim["value"]) - expected) < 1e-6
            return sid_t42, dim["journal_id"]

        sid_t42, cid_t42 = t42_width_dim(40.0)
        vol_before_t42 = body("extrude_t42")["volume_mm3"]
        t42_prep, t42_pid, _ = prepare(
            "nx_prepare_operation", "t42-width-prep",
            sketch_id=sid_t42, constraint_id=cid_t42, value="55", unit="mm",
        )
        t42_edit = apply("t42-width", t42_pid, SAVE_COPY_CHECKS)
        regenerated_t42 = True
        expected_volumes["extrude_t42"] += oracles["t42_width55_delta_mm3"]
        t42_width_dim(55.0)
        check_model("t42-width")
        vol_after_t42 = body("extrude_t42")["volume_mm3"]
        assert_vol_close(vol_after_t42 - vol_before_t42, oracles["t42_width55_delta_mm3"], "t42-delta", tol=0.05)
        passed("10b-post-reopen-t42-upstream-edit", **evidence(t42_prep, t42_edit),
               volume_before_mm3=vol_before_t42, volume_after_mm3=vol_after_t42,
               volume_delta_mm3=vol_after_t42 - vol_before_t42)

        round2 = reopen(postreopen_save_path, "round2")
        t42_width_dim(55.0)
        passed("10c-save-copy-reopen-round2", **round2,
               extrude_volume_mm3=body_by_id(part, extrude_id)["volume_mm3"],
               bystander_volume_mm3=body("blk_bystander")["volume_mm3"])
        summary["reopen_verified"] = True
        summary["verdict"] = "V5_P5_T38_LIVE_PASS"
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
    assert not summary["halted"] and summary.get("verdict") == "V5_P5_T38_LIVE_PASS"
    print("V5_P5_T38_LIVE_PASS")


if __name__ == "__main__":
    main()
