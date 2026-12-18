"""V5 P7 T31 UG11 11.0.0.33 live V3 composition via STDIO."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import time
import traceback
import uuid

from v5_p4_t36_live import (
    SAVE_COPY_CHECKS, assert_checks_verified, redact_safe, resolve_mcp_json,
    safe_err_summary, wait_op,
)
from v5_p4_t37_live import assert_fixture_build, build_verified_handoff
from v5_p5_t38_live import T38McpClient


TOOL = "nx_prepare_v3_composition"
OP = "operation.prepare_v3_composition"
CHECKS = ("bindings", "geometry", "history", "non_target_preservation")
XY = dict(origin=[0, 0, 0], x_axis=[1, 0, 0], y_axis=[0, 1, 0])
Z = [0, 0, 1]


def expression(name, formula, unit="mm"):
    return dict(kind="expression", id=name, name=name, formula=str(formula), unit=unit)


def prism(key, origin, lengths):
    return dict(XY, kind="prism", id=key, origin=origin, lengths=lengths)


def boolean(key, operation, target, tool, retain=False):
    return dict(kind="boolean", id=key, operation=operation, target=target, tools=[tool], retain_tools=retain)


def extrude(key, edges, start, end, **fields):
    return dict(kind="extrude", id=key, frame=XY, edges=edges, direction=Z, start=start, end=end, **fields)


def core_steps():
    boss = dict(kind="circle", center=[0, 0], radius=12, radius_expression="v3_boss_r")
    cut = dict(boss, radius=5, radius_expression="v3_cut_r")
    return [
        expression("v3_boss_r", 12), expression("v3_boss_h", 20),
        expression("v3_top_h", "v3_boss_h + 10"), expression("v3_cut_r", 5),
        expression("v3_scale", 1, "1"), expression("v3_ang", 0.5, "rad"),
        extrude("boss_cyl", [boss], 0, 20, end_formula="v3_boss_h"),
        prism("base_block", [-20, -20, -10], [40, 40, 10]),
        extrude("cut_cyl", [cut], -12, 30, end_formula="v3_top_h"),
        boolean("united_body", "unite", "base_block", "boss_cyl"),
        boolean("holed_body", "subtract", "united_body", "cut_cyl", True),
    ]


def driven_steps():
    coords = dict(dx0=40, dx1=60, dy0=0, dy1=10, dy2=20, dz0=0, arc_mx=65, arc_my=10,
                  fx0=-60, fx1=-55, fx2=-45, fx3=-40, fy=15,
                  ax0=0, ay0=60, az0=0, ax1=0, ay1=60, az1=20)
    steps = [expression("v3_" + name, value) for name, value in coords.items()]

    def point(x, y):
        return ["v3_" + x, "v3_" + y, "v3_dz0"]

    def xy(row):
        return [coords[name[3:]] for name in row[:2]]

    def lines(rows):
        return [dict(kind="line", start=xy(a), end=xy(b), point_expressions=[a, b])
                for a, b in zip(rows, rows[1:])]

    tab = [point("dx1", "dy2"), point("dx0", "dy2"), point("dx0", "dy0"), point("dx1", "dy0")]
    mid = point("arc_mx", "arc_my")
    arc = dict(kind="arc", start=xy(tab[-1]), mid=xy(mid), end=xy(tab[0]),
               point_expressions=[tab[-1], mid, tab[0]])
    steps.append(extrude("driven_tab", lines(tab) + [arc], 0, 8))

    poles = [point("fx0", "dy1"), point("fx1", "fy"), point("fx2", "fy"), point("fx3", "dy1")]
    spline = dict(kind="spline", method="studio", order=4, knots=[0, 0, 0, 0, 1, 1, 1, 1],
                  poles=[[*xy(p), 1] for p in poles], pole_expressions=poles)
    closing = lines([poles[-1], point("fx3", "dy0"), point("fx0", "dy0"), poles[0]])
    steps.append(extrude("spline_fin", [spline, *closing], 0, 6))

    rect = [[8, 0], [12, 0], [12, 10], [8, 10], [8, 0]]
    steps.append(dict(
        kind="revolve", id="revolve_ring", frame=dict(XY, origin=[0, 60, 0], y_axis=Z),
        edges=[dict(kind="line", start=a, end=b) for a, b in zip(rect, rect[1:])],
        axis_point=[0, 60, 0], axis_direction=Z,
        axis_points_expressions=[["v3_ax0", "v3_ay0", "v3_az0"], ["v3_ax1", "v3_ay1", "v3_az1"]],
        start_degrees=0, end_degrees=180, end_formula="180",
    ))
    return steps


def volumes(part):
    return {b["journal_id"]: b["volume_mm3"] for b in part["bodies"]}


def expressions(part):
    return {e["name"]: e for e in part["expressions"]}


def check_tolerances(tol):
    assert tol["verified"] is True
    assert math.isclose(tol["distance_mm"], 0.00025, abs_tol=1e-10)
    assert math.isclose(tol["angle_degrees"], 0.01, abs_tol=1e-10)


def check_volume(actual, expected):
    assert math.isclose(actual, expected, abs_tol=0.05), (actual, expected)


def holed_volume(radius):
    return 16000 + math.pi * radius**2 * 20 - math.pi * 5**2 * 30


def _strict_json_value(value):
    if isinstance(value, float) and not math.isfinite(value):
        return "<non-finite:NaN>" if math.isnan(value) else f"<non-finite:{value}>"
    if isinstance(value, dict):
        return {k: _strict_json_value(v) for k, v in value.items()}
    if isinstance(value, list):
        return [_strict_json_value(v) for v in value]
    return value


class T31McpClient(T38McpClient):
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
        raise RuntimeError("T31 acceptance requires Python assertions enabled")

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
            save_path = Path(args.output_dir) / "T31-Composition-final.prt"
        else:
            raise ValueError("--output-dir or --save-part is required unless --bootstrap-only is specified")
        continued_path = save_path.with_name(save_path.stem + "-continued.prt")
        assert not continued_path.exists()
        assert not save_path.exists(), f"save-part already exists: {save_path}"

    reg = json.loads(mcp_json_path.read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    cmd = [reg["command"], *reg["args"]]
    client = T31McpClient(cmd, events_path)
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
        oid = f"v5p7t31-{label}-{uuid.uuid4().hex[:12]}"
        summary["in_flight"] = oid
        err, body = client.call(name, dict(creds, operation_id=oid, **fields))
        if body.get("state") in {"QUEUED", "RUNNING"}:
            body = wait_op(client, oid, timeout_s=args.timeout)
        record = body.get("operation") or body
        result = record.get("result") or {}
        code = (body.get("error") or record.get("error") or {}).get("code")
        direct_rejection = err and failure and code in failure and body.get("state") is None
        if ((body.get("state") not in {"SUCCEEDED", "FAILED"} and not direct_rejection)
                or body.get("outcome_unknown")
                or result.get("mutation_state") == "UNKNOWN"
                or any(item.get("writes_halted") for item in (body, record, result))):
            summary["halted"] = True
            raise RuntimeError(safe_err_summary(label, body))
        del summary["in_flight"]
        if name == "nx_save_copy" and result.get("reopened"):
            creds.update(ownership_id=result["new_ownership_id"], binding_epoch=result["new_binding_epoch"])
        assert_safe_bridge(label, oid)
        if failure:
            assert direct_rejection or body.get("state") == "FAILED", safe_err_summary(label, body)
            assert code in failure, safe_err_summary(label, body)
            if code != "COMPOSITION_FAILED":
                assert result.get("mutation_state") in (None, "UNCHANGED")
            return oid, result
        assert not err and body["state"] == "SUCCEEDED", safe_err_summary(label, body)
        return oid, result

    def inspect(dirty: bool) -> dict:
        part = read("nx_inspect_part", **creds)
        assert part["read_effects"]["is_modified_before_read"] is dirty
        assert part["read_effects"]["is_modified_after_read"] is dirty
        return part

    def prepare(label, current, tool=TOOL, **fields):
        _, result = operation(tool, label + "-prep", revision_id=current["revision_id"], **fields)
        return (result.get("plan") or result)["plan_id"]

    def apply(label, current, tool=TOOL, **fields):
        plan_id = prepare(label, current, tool, **fields)
        oid, result = operation("nx_execute_plan", label, plan_id=plan_id)
        assert result["mutation_state"] == "APPLIED"
        _, verified = operation("nx_verify_part", label + "-verify", execute_operation_id=oid)
        assert verified["verified"] is True
        assert_checks_verified(verified["checks"], label, CHECKS if tool == TOOL else SAVE_COPY_CHECKS)
        updated = inspect(True)
        assert updated["revision_id"] == verified["revision_id"] == result["revision_id"]
        if tool == TOOL:
            ev = result["evidence"]
            assert ev["readback_verified"] is True and ev["preservation_verified"] is True
            check_tolerances(ev["modeling_tolerances"])
            return updated, plan_id, ev["outputs"]
        return updated, plan_id, None

    def reopen(label, current, target):
        previous = creds.copy()
        _, saved = operation("nx_save_copy", label, target_path=str(target), reopen=True)
        assert saved["saved"] is True and saved["reopened"] is True
        assert creds["ownership_id"] != previous["ownership_id"]
        assert creds["binding_epoch"] > previous["binding_epoch"]
        assert_checks_verified(saved["checks"], label, SAVE_COPY_CHECKS)
        ev = saved["evidence"]
        assert ev["modified_before_reopen_analysis"] is False
        assert ev["modified_after_reopen_analysis"] is False
        comparison = ev["reopen_comparison"]
        assert ev.get("composition_metadata_verified", comparison.get("composition_metadata")) is True
        assert comparison["spatial_curves_verified"] is True
        assert comparison["expressions"] is True and comparison["bodies"] is True
        session = read("nx_get_session", **creds)
        assert Path(session["part_path"]).resolve() == target.resolve()
        fresh = inspect(False)
        assert fresh["revision_id"] == session["revision_id"] == saved["revision_id"]
        before, after = volumes(current), volumes(fresh)
        assert before.keys() == after.keys()
        for key, volume in before.items():
            check_volume(after[key], volume)
        assert expressions(current).keys() == expressions(fresh).keys()
        assert len(fresh["spatial_curves"]) == len(current["spatial_curves"]) >= 8
        return fresh

    def blank():
        current = inspect(False)
        for key in ("features", "bodies", "expressions", "sketches", "spatial_curves"):
            assert current[key] == [], key
        return current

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

        assert save_path is not None
        fixture_path = Path(args.fixture_json) if args.fixture_json else (summary_path.parent / "fixture.json")
        fixture = json.loads(fixture_path.read_text(encoding="utf-8-sig"))
        assert_fixture_build(fixture)
        assert fixture["modified_after_save"] is False
        assert fixture["part_path"] == Path(args.part_path).name == "T31-Composition-Blank.prt"
        assert fixture["units"] == "Millimeters"
        for item in ("feature", "body", "curve", "sketch", "expression"):
            assert fixture[item + "_count"] == 0
        summary["build"] = fixture["build"]

        def passed(case: str, **details) -> None:
            summary["cases"].append({"case": case, "status": "PASS", **details})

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
        assert caps_human["model_v3_composition_adapter_available"] is True
        assert caps_human["model_v3_composition_write_enabled"] is False
        assert caps_human["model_v3_composition_write_support"]["operation"] == OP
        assert caps_human["ownership_state"] == "HUMAN_OWNED"
        summary["model_adapter_scope"] = st_human["model_adapter_scope"]
        probe = expression("v3_probe", 1)
        operation(TOOL, "unbound", failure=("AUTHORIZATION_REQUIRED", "OWNERSHIP_REQUIRED"),
                  ownership_id="unbound", binding_epoch=1, revision_id="1", steps=[probe])
        passed("readonly_and_capabilities")

        takeover = read("nx_takeover", expected_pid=args.pid, expected_session_epoch=args.session_epoch,
                        expected_part_path=args.part_path, artifact_scope="saved_independent_copy", authorize=True)
        creds.update({k: takeover[k] for k in ("ownership_id", "binding_epoch")})
        assert assert_safe_bridge("takeover", None)["ownership_state"] == "AI_OWNED"
        caps = read("nx_get_capabilities")
        assert caps["model_v3_composition_write_enabled"] is True
        session = read("nx_get_session", **creds)
        assert session["nxopen_assembly_version"] == fixture["build"]
        part = blank()
        rev = part["revision_id"]
        assert session["revision_id"] == rev
        valid = dict(creds, operation_id="t31-schema", revision_id=rev, steps=[probe])
        bad = [{k: v for k, v in valid.items() if k != missing} for missing in valid]
        bad.extend([dict(valid, extra=True), dict(valid, steps=[]),
                    dict(valid, steps=[dict(probe, kind="unknown")]), dict(valid, steps=[probe, probe])])
        for fields in bad:
            assert client.call_expect_rpc_error(TOOL, fields)["code"] == -32602
        nan = dict(valid, steps=[prism("nan", [0, 0, 0], [1, 1, float("nan")])])
        assert client.call_expect_rpc_error(TOOL, nan)["code"] == -32700
        operation(TOOL, "stale", failure=("STALE_REVISION",), revision_id="stale", steps=[probe])
        for label, step in [
            ("bad-name", expression("bad-name", 1)),
            ("unknown-operand", expression("v3_probe", "v3_unknown + 1")),
            ("missing-target", boolean("bad", "subtract", "absent", "tool")),
        ]:
            operation(TOOL, label, failure=("INVALID_COMPOSITION",), revision_id=rev, steps=[step])
        part = blank()
        assert part["revision_id"] == rev
        passed("takeover_and_negative_validation", schema_rejections=len(bad), nan_rpc=-32700)

        part, consumed, first = apply("batch1", part, steps=core_steps())
        expr = expressions(part)
        for name, value in (("v3_boss_r", 12), ("v3_boss_h", 20), ("v3_top_h", 30),
                            ("v3_cut_r", 5), ("v3_scale", 1)):
            assert float(expr[name]["value"]) == value
        assert expr["v3_scale"]["unit"] in (None, "", "1")
        assert expr["v3_ang"]["unit"] in ("rad", "radians", "弧度"), repr(expr["v3_ang"])
        assert math.isclose(float(expr["v3_ang"]["value"]), math.degrees(0.5), abs_tol=1e-6), repr(expr["v3_ang"])
        assert expr["v3_ang"]["right_hand_side"].strip() == "0.5"
        assert "v3_boss_h" in expr["v3_top_h"]["right_hand_side"]
        for key, radius, height in (("boss_cyl", "v3_boss_r", "v3_boss_h"),
                                    ("cut_cyl", "v3_cut_r", "v3_top_h")):
            solid = first[key]
            assert solid["sketch_status"] == "WellConstrained" and solid["sketch_dof"] == 0
            assert solid["native_limits"]["end_rhs"] == height
            dimension, = solid["driving_dimensions"]
            assert dimension["expression"] == radius and dimension["constraint_id"]
        boss = first["boss_cyl"]
        sketch_id = boss["sketch_id"]
        constraint_id = boss["driving_dimensions"][0]["constraint_id"]
        def find_constraint_id(current_part, target_sketch_id, expr_name):
            sk = next(s for s in current_part["sketches"] if s["journal_id"] == target_sketch_id)
            dim = next(c for c in sk["constraints"] if c.get("expression_name") == expr_name)
            assert dim["is_driving"] is True and dim["constraint_type"] == "RadiusDim", dim
            return dim["journal_id"]
        assert find_constraint_id(part, sketch_id, "v3_boss_r") == constraint_id
        assert first["united_body"]["retain_tools"] is False
        assert first["holed_body"]["retain_tools"] is True
        hole, = first["holed_body"]["body_ids"]
        cutter, = first["cut_cyl"]["body_ids"]
        core = volumes(part)
        assert len(part["bodies"]) == 2 and set(core) == {hole, cutter}
        check_volume(core[hole], holed_volume(12))
        check_volume(core[cutter], math.pi * 5**2 * 42)
        operation("nx_execute_plan", "replay", failure=("PLAN_ALREADY_USED", "STALE_PLAN"), plan_id=consumed)
        passed("batch1_core_composition_and_verify", sketch_id=sketch_id, constraint_id=constraint_id,
               volumes_mm3=core, expected_united_mm3=16000 + math.pi * 12**2 * 20)

        part, _, second = apply("batch2", part, steps=driven_steps())
        curves = second["driven_tab"]["driven_curves"]
        assert len(curves) == 4
        for curve, count in zip(curves, [2, 2, 2, 3]):
            users = curve["direct_expression_users"]
            assert len(users) == count
            assert all(len(row) == 3 and all(flag is True for flag in row) for row in users)
        spline, = second["spline_fin"]["studio_splines"]
        assert spline["pole_count"] == 4 and spline["named_coordinate_inputs"] is True
        tab, = second["driven_tab"]["body_ids"]
        fin, = second["spline_fin"]["body_ids"]
        ring, = second["revolve_ring"]["body_ids"]
        before = volumes(part)
        assert len(before) == 5 and set(before) == {hole, cutter, tab, fin, ring}
        assert all(before[k] == v for k, v in core.items())
        arc_theta = 2 * math.asin(10.0 / 12.5)
        expected_tab = (20.0 * 20.0 + 0.5 * 12.5**2 * (arc_theta - math.sin(arc_theta))) * 8.0
        check_volume(before[tab], expected_tab)
        check_volume(before[fin], 1515.0)
        check_volume(before[ring], math.pi * (12**2 - 8**2) * 10 / 2)
        passed("batch2_driven_curves_spline_revolve", volumes_mm3=before)

        disjoint = boolean("disjoint", "intersect", "driven_tab", "spline_fin")
        plan = prepare("disjoint", part, steps=[disjoint])
        _, failed = operation("nx_execute_plan", "disjoint", failure=("COMPOSITION_FAILED",), plan_id=plan)
        assert failed["mutation_state"] == "ROLLED_BACK"
        ev = failed["evidence"]
        assert ev["failed_step"] == "disjoint" and ev["rollback_readback_verified"] is True
        check_tolerances(ev["rollback_modeling_tolerances"])
        restored = inspect(True)
        assert len(restored["features"]) == len(part["features"])
        assert len(restored["bodies"]) == len(part["bodies"])
        assert volumes(restored) == before
        for key in (tab, fin):
            assert next(b for b in restored["bodies"] if b["journal_id"] == key) == next(
                b for b in part["bodies"] if b["journal_id"] == key)
        passed("rollback_on_execution_failure", feature_count=len(restored["features"]), body_count=len(before))

        assert float(expressions(restored)["v3_boss_r"]["value"]) == 12
        live_constraint_id = find_constraint_id(restored, sketch_id, "v3_boss_r")
        edited, _, _ = apply("t42", restored, "nx_prepare_operation", sketch_id=sketch_id,
                             constraint_id=live_constraint_id, value="15", unit="mm")
        assert float(expressions(edited)["v3_boss_r"]["value"]) == 15
        after = volumes(edited)
        assert after.keys() == before.keys()
        check_volume(after[hole], holed_volume(15))
        for key in (tab, fin, ring, cutter):
            assert after[key] == before[key], key
        passed("t42_driving_parameter_edit", before_mm3=before[hole], after_mm3=after[hole])

        reopened = reopen("save-copy", edited, save_path)
        extended, _, third = apply("batch3", reopened, steps=[
            expression("v3_post_w", 10), prism("post_reopen_prism", [80, -10, 0], [10, 10, 5]),
        ])
        post, = third["post_reopen_prism"]["body_ids"]
        assert len(extended["bodies"]) == 6
        assert float(expressions(extended)["v3_post_w"]["value"]) == 10
        check_volume(volumes(extended)[post], 500)
        # Persist the continuation separately so Close never discards Batch 3.
        final = reopen("save-continued", extended, continued_path)
        summary["is_modified"] = final["read_effects"]["is_modified_after_read"]
        summary["reopen_verified"] = True
        passed("save_copy_reopen_and_continue", volumes_mm3=volumes(final))

        handoff = creds.copy()
        creds.clear()
        ret = read("nx_return", **handoff)
        end = read("nx_bridge_status")
        summary["return_status"] = build_verified_handoff(ret, end, args.pid, args.session_epoch)
        passed("return_and_final_state")
        assert len(summary["cases"]) == 8
        summary["verdict"] = "V5_P7_T31_LIVE_PASS"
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
    assert not summary["halted"] and summary.get("verdict") == "V5_P7_T31_LIVE_PASS"
    print("V5_P7_T31_LIVE_PASS")


if __name__ == "__main__":
    main()
