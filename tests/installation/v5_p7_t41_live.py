"""V5 P7 T41 UG11 11.0.0.33 live V3 block binding via STDIO."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import time
import traceback
import uuid

from v5_p4_t36_live import (
    CORE_EXTRUDE_CHECKS, CORE_SKETCH_CHECKS, SAVE_COPY_CHECKS,
    assert_bbox_close, assert_checks_verified, assert_vol_close,
    body_bbox, body_by_id, redact_safe, resolve_mcp_json, safe_err_summary,
    wait_op,
)
from v5_p4_t37_live import assert_fixture_build, build_verified_handoff
from v5_p5_t38_live import T38McpClient


TOOL = "nx_prepare_block_binding"
OP = "operation.prepare_block_binding"
BLOCK_CHECKS = ("bindings", "geometry", "history", "non_target_preservation")
ROLES = ("x", "y", "width", "height", "depth")


def _strict_json_value(value):
    if isinstance(value, float) and not math.isfinite(value):
        return "<non-finite:NaN>" if math.isnan(value) else f"<non-finite:{value}>"
    if isinstance(value, dict):
        return {k: _strict_json_value(v) for k, v in value.items()}
    if isinstance(value, list):
        return [_strict_json_value(v) for v in value]
    return value


class T41McpClient(T38McpClient):
    def _record(self, event: str, **fields):
        payload = redact_safe({"ts": time.time(), "event": event, **_strict_json_value(fields)})
        self.log.write(json.dumps(payload, ensure_ascii=False, allow_nan=False) + "\n")
        self.log.flush()

    def list_tools(self) -> list[dict]:
        self.req_id += 1
        resp = self._send({"jsonrpc": "2.0", "id": self.req_id, "method": "tools/list", "params": {}})
        assert "result" in resp, safe_err_summary("tools/list", resp)
        tools = resp["result"]["tools"]
        self._record("tools_list", count=len(tools))
        return tools


def expressions_map(part: dict) -> dict[str, dict]:
    return {e["name"]: e for e in part["expressions"]}


def resolve_rectangle_constraints(sketch: dict, x: float, y: float, width: float, height: float) -> dict[str, str]:
    geometry = sketch.get("geometry")
    constraints = sketch.get("constraints")
    assert isinstance(geometry, list) and isinstance(constraints, list), redact_safe(sketch)
    lines = [g for g in geometry if isinstance(g, dict) and g.get("kind") == "LINE"]
    assert len(lines) == 4, len(lines)
    assert len({g["journal_id"] for g in lines if isinstance(g.get("journal_id"), str) and g["journal_id"]}) == 4

    def at(actual, expected) -> bool:
        return (
            isinstance(actual, list)
            and len(actual) == 3
            and all(math.isfinite(float(a)) and abs(float(a) - b) <= 1e-6 for a, b in zip(actual, expected))
        )

    def find_line(start, end) -> str:
        matches = [g for g in lines if at(g.get("start"), start) and at(g.get("end"), end)]
        assert len(matches) == 1, (start, end, redact_safe(lines))
        return matches[0]["journal_id"]

    bottom = find_line([x, y, 0.0], [x + width, y, 0.0])
    left = find_line([x, y + height, 0.0], [x, y, 0.0])
    find_line([x + width, y, 0.0], [x + width, y + height, 0.0])
    find_line([x + width, y + height, 0.0], [x, y + height, 0.0])

    def choose(kind: str, required, coordinate: bool = False) -> str:
        found = []
        for c in constraints:
            if (
                not isinstance(c, dict)
                or c.get("class") != "DIMENSIONAL"
                or c.get("is_driving") is not True
                or c.get("constraint_type") != kind
            ):
                continue
            refs = c.get("geometry_refs")
            if not isinstance(refs, list) or len(refs) != 2 or not all(isinstance(r, str) for r in refs):
                continue
            if coordinate:
                valid = required in refs and sum(
                    (r.endswith(":None") or r.endswith(":Midpoint")) and r != required for r in refs
                ) == 1
            else:
                valid = sorted(refs) == sorted(required)
            if valid and isinstance(c.get("journal_id"), str) and c["journal_id"]:
                found.append(c["journal_id"])
        assert len(found) == 1, (kind, required, found, redact_safe(constraints))
        return found[0]

    mapping = {
        "x": choose("HorizontalDim", f"{bottom}:StartPoint", coordinate=True),
        "y": choose("VerticalDim", f"{bottom}:StartPoint", coordinate=True),
        "width": choose("HorizontalDim", [f"{bottom}:StartPoint", f"{bottom}:EndPoint"]),
        "height": choose("VerticalDim", [f"{left}:StartPoint", f"{left}:EndPoint"]),
    }
    assert len(set(mapping.values())) == 4, mapping
    return mapping


def find_block_identities(part: dict) -> dict[str, str]:
    sketches = part.get("sketches") or []
    bodies = part.get("bodies") or []
    features = part.get("features") or []
    assert len(sketches) == 1 and len(bodies) == 1, (len(sketches), len(bodies))
    ext_features = [f for f in features if str(f.get("feature_type", "")).upper() == "EXTRUDE"]
    assert len(ext_features) == 1, redact_safe(features)
    return {
        "sketch_id": sketches[0]["journal_id"],
        "extrude_feature_id": ext_features[0]["journal_id"],
        "body_id": bodies[0]["journal_id"],
    }


def check_block_reading(
    reading: dict,
    block: dict[str, str],
    cids: dict[str, str],
    x: float,
    y: float,
    width: float,
    height: float,
    depth: float,
    *,
    bound: bool,
    label: str,
) -> None:
    assert reading.get("sketch_id") == block["sketch_id"], (label, redact_safe(reading))
    assert reading.get("extrude_id") == block["extrude_feature_id"], (label, redact_safe(reading))
    assert reading.get("body_id") == block["body_id"], (label, redact_safe(reading))
    assert reading.get("body_consistency_fault_count") == 0, (label, redact_safe(reading))
    expected_bbox = [x, y, 0.0, x + width, y + height, depth]
    expected_vol = width * height * depth
    assert_bbox_close(reading.get("bbox_mm"), expected_bbox, f"{label}-bbox", tol=1e-4)
    assert_vol_close(reading.get("volume_mm3"), expected_vol, f"{label}-vol", tol=1e-2)

    params = reading.get("parameters")
    assert isinstance(params, list) and len(params) == 5, (label, redact_safe(params))
    expected_vals = (x, y, width, height, depth)
    for role, expected_val, item in zip(ROLES, expected_vals, params):
        assert item.get("unit") == "mm", (label, role, redact_safe(item))
        assert abs(float(item["value"]) - expected_val) <= 1e-4, (label, role, item["value"], expected_val)
        if bound:
            assert item.get("name") == f"v3_{role}", (label, role, redact_safe(item))
        if role == "depth":
            assert item.get("kind") == "extrude_end", (label, redact_safe(item))
            assert item.get("consumer_id") == block["extrude_feature_id"], (label, redact_safe(item))
            assert block["extrude_feature_id"] in (item.get("using_features") or []), (label, redact_safe(item))
        else:
            assert item.get("kind") == "driving_dimension", (label, role, redact_safe(item))
            assert item.get("consumer_id") == cids[role], (label, role, redact_safe(item))
            assert item.get("geometry"), (label, role, redact_safe(item))
    if bound:
        assert "".join(str(params[3].get("formula", "")).split()) == "v3_width*2/3", (label, redact_safe(params[3]))
        assert "v3_height" in (params[2].get("referencing_expressions") or []), (label, redact_safe(params[2]))


def check_part_block_state(
    part: dict,
    block: dict[str, str],
    x: float,
    y: float,
    width: float,
    height: float,
    depth: float,
    label: str,
) -> None:
    assert len(part.get("bodies") or []) == 1, (label, len(part.get("bodies") or []))
    assert len(part.get("sketches") or []) == 1, (label, len(part.get("sketches") or []))
    body = body_by_id(part, block["body_id"])
    assert body["is_solid"] is True, (label, redact_safe(body))
    assert_bbox_close(body_bbox(body), [x, y, 0.0, x + width, y + height, depth], f"{label}-part-bbox", tol=1e-4)
    assert_vol_close(body["volume_mm3"], width * height * depth, f"{label}-part-vol", tol=1e-2)
    exprs = expressions_map(part)
    for role, expected_val in zip(ROLES, (x, y, width, height, depth)):
        name = f"v3_{role}"
        assert name in exprs, (label, name, list(exprs))
        assert abs(float(exprs[name]["value"]) - expected_val) <= 1e-4, (label, name, exprs[name])
    assert "".join(str(exprs["v3_height"]["right_hand_side"]).split()) == "v3_width*2/3", (label, exprs["v3_height"])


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
        raise RuntimeError("T41 acceptance requires Python assertions enabled")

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
    continued_path: Path | None = None
    if not args.bootstrap_only:
        if args.save_part:
            save_path = Path(args.save_part)
        elif args.output_dir:
            save_path = Path(args.output_dir) / "T41-BlockBinding-final.prt"
        else:
            raise ValueError("--output-dir or --save-part is required unless --bootstrap-only is specified")
        continued_path = save_path.with_name(save_path.stem + "-continued.prt")
        assert not continued_path.exists(), f"continued save-part already exists: {continued_path}"
        assert not save_path.exists(), f"save-part already exists: {save_path}"

    reg = json.loads(mcp_json_path.read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    cmd = [reg["command"], *reg["args"]]
    client = T41McpClient(cmd, events_path)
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

    def assert_safe_bridge(label: str, oid: str | None) -> dict:
        st = read("nx_bridge_status")
        if st["writes_halted"] or st["active_operations"]:
            summary["halted"] = True
            raise RuntimeError(("Unsafe bridge state", label, oid, safe_err_summary(label, st)))
        return st

    def operation(name: str, label: str, failure=(), **fields):
        oid = f"v5p7t41-{label}-{uuid.uuid4().hex[:12]}"
        summary["in_flight"] = oid
        err, body = client.call(name, dict(creds, operation_id=oid, **fields))
        if body.get("state") in {"QUEUED", "RUNNING"}:
            body = wait_op(client, oid, timeout_s=args.timeout)
        record = body.get("operation") or body
        result = record.get("result") or {}
        code = (body.get("error") or record.get("error") or {}).get("code")
        direct_rejection = err and failure and code in failure and body.get("state") is None
        if (
            (body.get("state") not in {"SUCCEEDED", "FAILED"} and not direct_rejection)
            or body.get("outcome_unknown")
            or result.get("mutation_state") == "UNKNOWN"
            or any(item.get("writes_halted") for item in (body, record, result) if isinstance(item, dict))
        ):
            summary["halted"] = True
            raise RuntimeError(safe_err_summary(label, body))
        del summary["in_flight"]
        if name == "nx_save_copy" and result.get("reopened"):
            creds.update(ownership_id=result["new_ownership_id"], binding_epoch=result["new_binding_epoch"])
        assert_safe_bridge(label, oid)
        if failure:
            assert direct_rejection or body.get("state") == "FAILED", safe_err_summary(label, body)
            assert code in failure, (label, code, failure, safe_err_summary(label, body))
            assert result.get("mutation_state") in (None, "UNCHANGED", "ROLLED_BACK"), safe_err_summary(label, body)
            return oid, result, code
        assert not err and body["state"] == "SUCCEEDED", safe_err_summary(label, body)
        return oid, result, None

    def inspect(dirty: bool) -> dict:
        part = read("nx_inspect_part", **creds)
        assert part["read_effects"]["is_modified_before_read"] is dirty, redact_safe(part["read_effects"])
        assert part["read_effects"]["is_modified_after_read"] is dirty, redact_safe(part["read_effects"])
        return part

    def blank() -> dict:
        current = inspect(False)
        for key in ("features", "bodies", "expressions", "sketches", "spatial_curves"):
            assert current[key] == [], (key, redact_safe(current[key]))
        return current

    def prepare(label: str, tool: str, revision_id: str, **fields):
        _, result, _ = operation(tool, f"{label}-prep", revision_id=revision_id, **fields)
        plan = result.get("plan") or result
        return plan["plan_id"], plan

    def apply(label: str, tool: str, revision_id: str, required_checks=(), **fields):
        plan_id, plan = prepare(label, tool, revision_id, **fields)
        oid, exec_res, _ = operation("nx_execute_plan", label, plan_id=plan_id)
        assert exec_res["mutation_state"] == "APPLIED", redact_safe(exec_res)
        _, verified, _ = operation("nx_verify_part", f"{label}-verify", execute_operation_id=oid)
        assert verified["verified"] is True, redact_safe(verified)
        assert_checks_verified(verified["checks"], label, required_checks)
        updated = inspect(True)
        assert updated["revision_id"] == verified["revision_id"] == exec_res["revision_id"], (
            updated["revision_id"], verified["revision_id"], exec_res["revision_id"],
        )
        return updated, plan_id, plan, exec_res, verified

    def binding_fields(block: dict[str, str], cids: dict[str, str], action: str, value: str | None = None) -> dict:
        fields = {
            "sketch_id": block["sketch_id"],
            "x_constraint_id": cids["x"],
            "y_constraint_id": cids["y"],
            "width_constraint_id": cids["width"],
            "height_constraint_id": cids["height"],
            "extrude_feature_id": block["extrude_feature_id"],
            "body_id": block["body_id"],
            "action": action,
        }
        if value is not None:
            fields["value"] = value
        return fields

    def apply_block_binding(
        label: str,
        revision_id: str,
        block: dict[str, str],
        cids: dict[str, str],
        action: str,
        x: float,
        y: float,
        width: float,
        height: float,
        depth: float,
        value: str | None = None,
    ):
        fields = binding_fields(block, cids, action, value)
        updated, plan_id, plan, exec_res, verified = apply(
            label, TOOL, revision_id, required_checks=BLOCK_CHECKS, **fields,
        )
        assert plan.get("action") == action, redact_safe(plan)
        ev = exec_res["evidence"]
        assert ev["readback_verified"] is True and ev["preservation_verified"] is True, redact_safe(ev)
        check_block_reading(ev["after"], block, cids, x, y, width, height, depth, bound=True, label=f"{label}-exec")
        reads = []
        for check_key in BLOCK_CHECKS:
            item = verified["checks"][check_key]
            detail = item.get("detail") or item.get("evidence")
            assert isinstance(detail, dict) and detail.get("matches_execute") is True, (check_key, redact_safe(item))
            reads.append(detail["fresh_native_readback"])
        assert all(r == reads[0] for r in reads[1:]), "verify checks returned inconsistent native readbacks"
        check_block_reading(reads[0], block, cids, x, y, width, height, depth, bound=True, label=f"{label}-verify")
        check_part_block_state(updated, block, x, y, width, height, depth, label=f"{label}-part")
        return updated, plan_id, exec_res, verified

    def reopen_part(label: str, current: dict, target: Path, expected_bbox: list[float], expected_vol: float) -> dict:
        previous = creds.copy()
        _, saved, _ = operation("nx_save_copy", label, target_path=str(target), reopen=True)
        assert saved["saved"] is True and saved["reopened"] is True, redact_safe(saved)
        assert creds["ownership_id"] != previous["ownership_id"]
        assert creds["binding_epoch"] > previous["binding_epoch"]
        assert_checks_verified(saved["checks"], label, SAVE_COPY_CHECKS)
        ev = saved["evidence"]
        assert ev["modified_before_reopen_analysis"] is False
        assert ev["modified_after_reopen_analysis"] is False
        comp = ev["reopen_comparison"]
        assert comp["expressions"] is True and comp["bodies"] is True, redact_safe(comp)
        session = read("nx_get_session", **creds)
        assert Path(session["part_path"]).resolve() == target.resolve()
        fresh = inspect(False)
        assert fresh["revision_id"] == session["revision_id"] == saved["revision_id"]
        assert len(fresh["bodies"]) == 1
        b = fresh["bodies"][0]
        assert_bbox_close(body_bbox(b), expected_bbox, f"{label}-reopen-bbox", tol=1e-4)
        assert_vol_close(b["volume_mm3"], expected_vol, f"{label}-reopen-vol", tol=1e-2)
        assert expressions_map(current).keys() == expressions_map(fresh).keys()
        return fresh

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
                    identity_path.write_text(json.dumps(redact_safe(ident), indent=2, allow_nan=False), encoding="utf-8")
                    return
                assert ready.get("state") == "STARTING", redact_safe(ready)
                time.sleep(1.5)
            raise RuntimeError("nx_ensure_ready timed out")

        assert save_path is not None and continued_path is not None
        fixture_path = Path(args.fixture_json) if args.fixture_json else (summary_path.parent / "fixture.json")
        fixture = json.loads(fixture_path.read_text(encoding="utf-8-sig"))
        assert_fixture_build(fixture)
        assert fixture["modified_after_save"] is False
        assert fixture["part_path"] == Path(args.part_path).name == "T41-BlockBinding-Blank.prt"
        assert fixture["units"] == "Millimeters"
        for item in ("feature", "body", "curve", "sketch", "expression"):
            assert fixture[item + "_count"] == 0
        summary["build"] = fixture["build"]

        def passed(case: str, **details) -> None:
            summary["cases"].append({"case": case, "status": "PASS", **details})

        # 1. Read-only & capability alignment
        tools = client.list_tools()
        assert len(tools) == 47, len(tools)
        tool_spec = next(t for t in tools if t["name"] == TOOL)
        assert tool_spec["annotations"]["readOnlyHint"] is True
        assert tool_spec["inputSchema"]["additionalProperties"] is False
        assert read("nx_ensure_ready")["ready"] is True
        st_human = assert_safe_bridge("HUMAN_OWNED", None)
        assert st_human["pid"] == args.pid and st_human["session_epoch"] == args.session_epoch
        assert st_human["ownership_state"] == "HUMAN_OWNED"
        assert st_human["model_adapter_scope"] == "ug11_direct"
        caps_human = read("nx_get_capabilities")
        assert caps_human["model_adapter_scope"] == "ug11_direct"
        assert OP in caps_human["available_operations"]
        assert OP in caps_human["model_native_geometry_support"]["prepare_operations"]
        assert caps_human["model_v3_block_binding_adapter_available"] is True
        assert caps_human["model_v3_block_binding_write_enabled"] is False
        assert caps_human["ownership_state"] == "HUMAN_OWNED"
        summary["model_adapter_scope"] = st_human["model_adapter_scope"]

        dummy_ids = {
            "sketch_id": "dummy-sketch",
            "x_constraint_id": "cx",
            "y_constraint_id": "cy",
            "width_constraint_id": "cw",
            "height_constraint_id": "ch",
            "extrude_feature_id": "dummy-ext",
            "body_id": "dummy-body",
        }
        operation(
            TOOL,
            "unbound",
            failure=("AUTHORIZATION_REQUIRED", "OWNERSHIP_REQUIRED"),
            ownership_id="unbound",
            binding_epoch=1,
            revision_id="1",
            action="bind",
            **dummy_ids,
        )
        passed("readonly_and_capabilities")

        # 2. Takeover & clean-part read-only negative checks
        takeover = read(
            "nx_takeover",
            expected_pid=args.pid,
            expected_session_epoch=args.session_epoch,
            expected_part_path=args.part_path,
            artifact_scope="saved_independent_copy",
            authorize=True,
        )
        creds.update({k: takeover[k] for k in ("ownership_id", "binding_epoch")})
        assert assert_safe_bridge("takeover", None)["ownership_state"] == "AI_OWNED"
        caps = read("nx_get_capabilities")
        assert caps["model_v3_block_binding_adapter_available"] is True
        assert caps["model_v3_block_binding_write_enabled"] is True
        assert caps["ownership_state"] == "AI_OWNED"
        session = read("nx_get_session", **creds)
        assert session["nxopen_assembly_version"] == fixture["build"]
        part = blank()
        rev = part["revision_id"]
        assert session["revision_id"] == rev

        valid = dict(creds, operation_id="t41-schema", revision_id=rev, action="bind", **dummy_ids)
        bad_schemas = [{k: v for k, v in valid.items() if k != missing} for missing in valid]
        bad_schemas.extend([
            dict(valid, extra=True),
            dict(valid, binding_epoch=0),
            dict(valid, sketch_id=""),
            dict(valid, height_constraint_id=valid["x_constraint_id"]),
            dict(valid, action="edit_height", value="10"),
            dict(valid, value="1"),
            dict(valid, action="edit_width"),
            dict(valid, action="edit_x"),
            dict(valid, action="edit_width", value="0"),
            dict(valid, action="edit_x", value="-1"),
            dict(valid, action="edit_x", value="5 mm"),
            dict(valid, action="edit_width", value=5),
        ])
        for fields in bad_schemas:
            assert client.call_expect_rpc_error(TOOL, fields)["code"] == -32602, redact_safe(fields)

        for nan_payload in (
            dict(valid, action="edit_width", value=float("nan")),
            dict(valid, extra=float("nan")),
        ):
            assert client.call_expect_rpc_error(TOOL, nan_payload)["code"] == -32700

        operation(TOOL, "stale-rev-clean", failure=("STALE_REVISION",), revision_id="stale", action="bind", **dummy_ids)
        operation(
            TOOL,
            "bind-missing-block",
            failure=("UNSUPPORTED_MODEL", "MODEL_READ_FAILED", "INVALID_REQUEST"),
            revision_id=rev,
            action="bind",
            **dummy_ids,
        )
        part = blank()
        assert part["revision_id"] == rev
        passed("takeover_and_clean_negative_checks", schema_rejections=len(bad_schemas), nan_rpc=-32700)

        # 3. Build native block (datum plane + legacy_driving rectangle sketch + finite solid extrude)
        x0, y0, w0, h0, d0 = 10.0, 5.0, 30.0, 20.0, 15.0
        part, _, _, dp_exec, _ = apply(
            "block-datum",
            "nx_prepare_datum_plane",
            part["revision_id"],
            origin_mm=[0.0, 0.0, 0.0],
            normal=[0.0, 0.0, 1.0],
            x_axis=[1.0, 0.0, 0.0],
        )
        datum_plane_id = dp_exec["datum_plane_id"]

        part, _, _, sk_exec, _ = apply(
            "block-sketch",
            "nx_prepare_sketch",
            part["revision_id"],
            required_checks=CORE_SKETCH_CHECKS,
            support_datum_plane_id=datum_plane_id,
            x_axis=[1.0, 0.0, 0.0],
            constraint_mode="legacy_driving",
            geometries=[{
                "id": "t41_rect",
                "type": "rectangle",
                "corner_mm": [x0, y0],
                "width_mm": w0,
                "height_mm": h0,
            }],
        )
        sketch_id = sk_exec["sketch_id"]

        part, _, _, ext_exec, _ = apply(
            "block-extrude",
            "nx_prepare_extrude",
            part["revision_id"],
            required_checks=CORE_EXTRUDE_CHECKS,
            sketch_id=sketch_id,
            mode="create",
            direction="positive",
            extent="finite",
            depth_mm=d0,
        )
        block = {
            "sketch_id": sketch_id,
            "extrude_feature_id": ext_exec["feature_id"],
            "body_id": ext_exec["body_ids"][0],
        }
        assert find_block_identities(part) == block
        sk_inspected = read("nx_inspect_sketch", **creds, sketch_id=sketch_id)
        assert sk_inspected["read_effects"]["dirty_changed_by_read"] is False
        cids = resolve_rectangle_constraints(sk_inspected["sketch"], x0, y0, w0, h0)
        passed("create_native_block_and_resolve_constraints", block=block, constraint_ids=cids)

        # 4. bind -> execute -> verify, PLAN_ALREADY_USED & STALE_REVISION checks
        pre_bind_rev = part["revision_id"]
        bind_plan_id, bind_plan = prepare("bind-preview", TOOL, pre_bind_rev, **binding_fields(block, cids, "bind"))
        assert bind_plan.get("action") == "bind"
        check_block_reading(bind_plan["before"], block, cids, x0, y0, w0, h0, d0, bound=False, label="bind-preview")
        assert inspect(True)["revision_id"] == pre_bind_rev

        bind_exec_oid, bind_exec_res, _ = operation("nx_execute_plan", "bind-exec", plan_id=bind_plan_id)
        assert bind_exec_res["mutation_state"] == "APPLIED"
        assert bind_exec_res["evidence"]["readback_verified"] is True
        assert bind_exec_res["evidence"]["preservation_verified"] is True
        check_block_reading(bind_exec_res["evidence"]["after"], block, cids, x0, y0, w0, h0, d0, bound=True, label="bind-exec")
        _, bind_ver, _ = operation("nx_verify_part", "bind-verify", execute_operation_id=bind_exec_oid)
        assert bind_ver["verified"] is True
        assert_checks_verified(bind_ver["checks"], "bind-verify", BLOCK_CHECKS)
        for check_key in BLOCK_CHECKS:
            detail = bind_ver["checks"][check_key].get("detail") or bind_ver["checks"][check_key].get("evidence")
            assert detail["matches_execute"] is True
            check_block_reading(detail["fresh_native_readback"], block, cids, x0, y0, w0, h0, d0, bound=True, label=f"bind-{check_key}")
        part = inspect(True)
        assert part["revision_id"] == bind_ver["revision_id"] == bind_exec_res["revision_id"]
        check_part_block_state(part, block, x0, y0, w0, h0, d0, label="bind-part")

        operation("nx_execute_plan", "bind-replay", failure=("PLAN_ALREADY_USED", "STALE_PLAN"), plan_id=bind_plan_id)
        if part["revision_id"] != pre_bind_rev:
            operation(
                TOOL,
                "stale-rev-post-bind",
                failure=("STALE_REVISION",),
                revision_id=pre_bind_rev,
                **binding_fields(block, cids, "edit_width", "36"),
            )
        passed("bind_and_plan_replay_checks", revision_id=part["revision_id"])

        # 5. edit_width (30 -> 36, height follows v3_width*2/3 -> 24)
        w1, h1 = 36.0, 24.0
        part, _, _, _ = apply_block_binding(
            "edit-width", part["revision_id"], block, cids, "edit_width", x0, y0, w1, h1, d0, value="36",
        )
        passed("edit_width_and_verify", width_mm=w1, height_mm=h1, volume_mm3=w1 * h1 * d0)

        # 6. edit_x (10 -> 14)
        x1 = 14.0
        part, _, _, _ = apply_block_binding(
            "edit-x", part["revision_id"], block, cids, "edit_x", x1, y0, w1, h1, d0, value="14",
        )
        passed("edit_x_and_verify", x_mm=x1, bbox_mm=[x1, y0, 0.0, x1 + w1, y0 + h1, d0], volume_mm3=w1 * h1 * d0)

        # 7. Negative / conflicting / stale-plan rejection without corrupting block
        operation(
            TOOL,
            "rebind-conflict",
            failure=("UNSUPPORTED_PARAMETER",),
            revision_id=part["revision_id"],
            **binding_fields(block, cids, "bind"),
        )
        operation(
            TOOL,
            "noop-edit-x",
            failure=("INVALID_VALUE",),
            revision_id=part["revision_id"],
            **binding_fields(block, cids, "edit_x", "14"),
        )
        for bad_val in ("0", "-5", "v3_width*2/3"):
            assert client.call_expect_rpc_error(
                TOOL,
                dict(creds, operation_id=f"t41-badval-{uuid.uuid4().hex[:8]}", revision_id=part["revision_id"],
                     **binding_fields(block, cids, "edit_width", bad_val)),
            )["code"] == -32602

        stale_plan_id, _ = prepare(
            "stale-edit-prep", TOOL, part["revision_id"], **binding_fields(block, cids, "edit_width", "42"),
        )
        part, _, _, _ = apply_block_binding(
            "advance-x-15", part["revision_id"], block, cids, "edit_x", 15.0, y0, w1, h1, d0, value="15",
        )
        operation(
            "nx_execute_plan",
            "execute-stale-plan",
            failure=("STALE_PLAN", "STALE_REVISION", "STALE_BINDING"),
            plan_id=stale_plan_id,
        )
        part, _, _, _ = apply_block_binding(
            "restore-x-14", part["revision_id"], block, cids, "edit_x", x1, y0, w1, h1, d0, value="14",
        )
        passed("failure_and_stale_plan_rejection", volume_mm3=w1 * h1 * d0)

        # 8. nx_save_copy(reopen=True), post-reopen read-only preview & edit_width, final clean save
        reopened = reopen_part("save-copy", part, save_path, [x1, y0, 0.0, x1 + w1, y0 + h1, d0], w1 * h1 * d0)
        reopened_block = find_block_identities(reopened)
        reopened_sk = read("nx_inspect_sketch", **creds, sketch_id=reopened_block["sketch_id"])
        assert reopened_sk["read_effects"]["is_modified_after_read"] is False
        reopened_cids = resolve_rectangle_constraints(reopened_sk["sketch"], x1, y0, w1, h1)

        # Clean reopened negative bind & read-only preview preserve is_modified=False
        operation(
            TOOL,
            "post-reopen-rebind-reject",
            failure=("UNSUPPORTED_PARAMETER",),
            revision_id=reopened["revision_id"],
            **binding_fields(reopened_block, reopened_cids, "bind"),
        )
        w2, h2 = 39.0, 26.0
        post_plan_id, post_plan = prepare(
            "post-reopen-preview",
            TOOL,
            reopened["revision_id"],
            **binding_fields(reopened_block, reopened_cids, "edit_width", "39"),
        )
        check_block_reading(
            post_plan["before"], reopened_block, reopened_cids, x1, y0, w1, h1, d0, bound=True, label="post-reopen-preview",
        )
        assert inspect(False)["revision_id"] == reopened["revision_id"]

        post_exec_oid, post_exec_res, _ = operation("nx_execute_plan", "post-reopen-exec", plan_id=post_plan_id)
        assert post_exec_res["mutation_state"] == "APPLIED"
        check_block_reading(
            post_exec_res["evidence"]["after"], reopened_block, reopened_cids, x1, y0, w2, h2, d0, bound=True, label="post-reopen-exec",
        )
        _, post_ver, _ = operation("nx_verify_part", "post-reopen-verify", execute_operation_id=post_exec_oid)
        assert post_ver["verified"] is True
        assert_checks_verified(post_ver["checks"], "post-reopen-verify", BLOCK_CHECKS)
        edited_reopened = inspect(True)
        assert edited_reopened["revision_id"] == post_ver["revision_id"] == post_exec_res["revision_id"]
        check_part_block_state(edited_reopened, reopened_block, x1, y0, w2, h2, d0, label="post-reopen-part")

        final = reopen_part("save-continued", edited_reopened, continued_path, [x1, y0, 0.0, x1 + w2, y0 + h2, d0], w2 * h2 * d0)
        summary["is_modified"] = final["read_effects"]["is_modified_after_read"]
        summary["reopen_verified"] = True
        passed("save_copy_reopen_and_post_reopen_binding", width_mm=w2, height_mm=h2, volume_mm3=w2 * h2 * d0)

        # 9. nx_return -> HUMAN_OWNED safe handoff
        handoff = creds.copy()
        creds.clear()
        ret = read("nx_return", **handoff)
        end = read("nx_bridge_status")
        summary["return_status"] = build_verified_handoff(ret, end, args.pid, args.session_epoch)
        passed("return_and_final_state")
        assert len(summary["cases"]) == 9
        summary["verdict"] = "V5_P7_T41_LIVE_PASS"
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
        finally:
            if not args.bootstrap_only:
                summary_path.write_text(json.dumps(redact_safe(_strict_json_value(summary)), indent=2, allow_nan=False), encoding="utf-8")
            client.close()
    assert not summary["halted"] and summary.get("verdict") == "V5_P7_T41_LIVE_PASS"
    print("V5_P7_T41_LIVE_PASS")


if __name__ == "__main__":
    main()
