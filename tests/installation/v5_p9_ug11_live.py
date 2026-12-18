"""V5 P9 installed UG11 acceptance and shared P9 STDIO workflow."""
import argparse
import json
import math
from pathlib import Path
import sys
import traceback
import uuid

_THIS_DIR = Path(__file__).resolve().parent
if str(_THIS_DIR) not in sys.path:
    sys.path.insert(0, str(_THIS_DIR))

from v5_p4_t36_live import SAVE_COPY_CHECKS, assert_checks_verified, safe_err_summary, wait_op
from v5_p4_t37_live import build_verified_handoff
from v5_p7_t09_live import check_native, detail_options
from v5_p7_t29_live import FRAME, _driven_edges
from v5_p8_t47_live import (
    T47McpClient, _assert_lines_match, _find_part_record, _poll_journal, _redact_profile,
)


CASES = (
    "case_1_public_entry_and_47_tools",
    "case_2_takeover_and_integrated_modeling",
    "case_3_save_reopen_and_v3_reference_analysis",
    "case_4_clean_return",
    "case_5_standalone_journal_and_readback",
)

JOURNAL = """import sys
import NXOpen

session = NXOpen.Session.GetSession()
part = session.Parts.NewDisplay(sys.argv[1], NXOpen.Part.Units.Millimeters)
part.Curves.CreateLine(NXOpen.Point3d(0.0, 0.0, 0.0), NXOpen.Point3d(40.0, 0.0, 0.0))
status = part.Save(NXOpen.BasePart.SaveComponents.TrueValue, NXOpen.BasePart.CloseAfterSave.FalseValue)
status.Dispose()
"""


def uid():
    return "p9-" + uuid.uuid4().hex[:16]


def blind_hole_volume(diameter_mm, depth_mm):
    radius = diameter_mm / 2.0
    tip_height = radius / math.tan(math.radians(59.0))
    return math.pi * radius * radius * depth_mm + (math.pi * radius * radius * tip_height) / 3.0


def check_idle(status, owner, scope=None):
    assert status["ownership_state"] == owner
    assert status["writes_halted"] is False and status["active_operations"] == 0
    if scope is not None:
        assert status["model_adapter_scope"] == scope


def compare_profiles(read):
    nodes, expressions, steps = [], [], []
    for name in ("first", "second"):
        edges, drivers = _driven_edges(name)
        expressions.extend(drivers)
        nodes.append({"id": name, "profile": name})
        steps.append({"kind": "extrude", "id": name, "frame": FRAME, "edges": edges})
    profiles = {node["profile"]: {"kind": "closed_profile"} for node in nodes}
    result = read("nx_v3_compare_design_options",
                  plan={"construction": {"profiles": profiles, "nodes": nodes}},
                  groups=[expressions, steps])
    assert result["schema"] == "v3-design-comparison/1" and result["execution_approved"] is False
    assert any(a["action"] == "keep_independent" for a in result["design_guidance"]["actions"])


class Acceptance:
    def __init__(self, client, summary, cases):
        self.client = client
        self.summary = summary
        self.cases = cases
        self.creds = {}

    def passed(self, number, **details):
        row = dict(case=self.cases[number - 1], status="PASS", **details)
        self.summary["cases"].append(row)
        self.client.record_event("case", **row)

    def read(self, name, **args):
        error, result = self.client.call(name, args)
        assert not error, safe_err_summary(name, result)
        return result

    def operation(self, name, **args):
        oid = uid()
        self.summary["in_flight"] = oid
        record = self.read(name, operation_id=oid, **self.creds, **args)
        if record["state"] in ("QUEUED", "RUNNING") or (
                name == "nx_execute_plan" and record["state"] == "SUCCEEDED"):
            record = wait_op(self.client, oid, timeout_s=120)
        result = record.get("result") or {}
        if (record.get("state") not in ("SUCCEEDED", "FAILED") or record.get("outcome_unknown")
                or record.get("writes_halted") or result.get("writes_halted")
                or result.get("mutation_state") == "UNKNOWN"):
            raise RuntimeError(safe_err_summary(name, record))
        assert record["operation_id"] == oid
        if name == "nx_save_copy" and result.get("reopened"):
            self.creds = dict(ownership_id=result["new_ownership_id"], binding_epoch=result["new_binding_epoch"])
        check_idle(self.read("nx_bridge_status"), "AI_OWNED")
        del self.summary["in_flight"]
        if record["state"] == "FAILED":
            raise AssertionError(safe_err_summary(name, record))
        return oid, result

    def apply(self, tool, **fields):
        revision = self.part["revision_id"]
        _, prepared = self.operation(tool, revision_id=revision, **fields)
        plan = prepared.get("plan", prepared)
        oid, executed = self.operation("nx_execute_plan", plan_id=plan["plan_id"])
        assert executed["mutation_state"] == "APPLIED" and executed["revision_id"] != revision
        op_record = self.read("nx_get_operation", operation_id=oid)
        assert op_record["state"] == "SUCCEEDED" and op_record["operation_id"] == oid
        _, verified = self.operation("nx_verify_part", execute_operation_id=oid)
        assert verified["verified"] is True
        self.part = self.read("nx_inspect_part", **self.creds)
        assert self.part["revision_id"] == verified["revision_id"] == executed["revision_id"]
        self.client.record_event("verified", tool=tool, execute_operation_id=oid,
                                 revision_id=self.part["revision_id"], body_count=len(self.part["bodies"]))
        return executed

    def rectangle(self, x, y, width, height, driving=False, origin=None):
        result = self.apply("nx_prepare_sketch", plane="XY", origin_mm=origin or [0, 0, 0],
                            constraint_mode="legacy_driving" if driving else "geometry_only",
                            geometries=[dict(id="rect", type="rectangle", corner_mm=[x, y],
                                             width_mm=width, height_mm=height)])
        return result["sketch_id"]

    def box(self, x, width=40, height=30, depth=20):
        sketch = self.rectangle(x, 0, width, height, driving=x == 0)
        extrusion = self.apply("nx_prepare_extrude", sketch_id=sketch, mode="create",
                               direction="positive", extent="finite", depth_mm=depth, profile_output="solid")
        self.volume(extrusion["body_id"], width * height * depth)
        return sketch, extrusion

    def body(self, bid):
        return next(b for b in self.part["bodies"] if b["journal_id"] == bid)

    def volume(self, bid, expected):
        body = self.body(bid)
        assert body["is_solid"] is True
        actual = body["volume_mm3"]
        assert math.isclose(actual, expected, abs_tol=0.05), (bid, actual, expected)
        return actual

    def vertical_edge_id(self, bid):
        inv = self.read("nx_inspect_reference", **self.creds,
                        revision_id=self.part["revision_id"], snapshot_id=uid(), body_id=bid)
        selected = inv["inventory"]["selected_body"]
        horizontal_tags = {
            tag
            for face in selected["faces"]
            if abs(face["native_face_data"]["direction"][2]) > 0.9
            for tag in face["edge_tags"]
        }
        vertical_edges = [e["journal_id"] for e in selected["edges"] if e["tag"] not in horizontal_tags]
        assert len(vertical_edges) == 4, (bid, len(vertical_edges))
        return vertical_edges[0]

    def widen(self, sketch, bid, removed=0):
        def width(value):
            detail = self.read("nx_inspect_sketch", **self.creds, sketch_id=sketch)["sketch"]
            dim, = [c for c in detail["constraints"] if c["is_driving"]
                    and c["constraint_type"] == "HorizontalDim"
                    and math.isclose(float(c["value"]), value, abs_tol=1e-6)]
            return dim["journal_id"]

        before = self.volume(bid, 24000 - removed)
        constraint = width(40)
        self.apply("nx_prepare_operation", sketch_id=sketch, constraint_id=constraint, value="50", unit="mm")
        assert width(50) == constraint
        after = self.volume(bid, 30000 - removed)
        assert after > before
        return dict(volume_before_mm3=before, volume_after_mm3=after, volume_delta_mm3=after - before)

    def sweep(self, save_dir):
        sketch = self.rectangle(0, 0, 10, 10, origin=[0, 80, 0])
        self.save_copy_reopen(save_dir, "_pre_sweep.prt")
        guide = self.apply("nx_prepare_spatial_curve", curve_type="line",
                           start_mm=[0, 80, 0], end_mm=[0, 80, 40])
        swept = self.apply("nx_prepare_sweep", sketch_id=sketch, path_curve_ids=[guide["curve_id"]],
                           profile_output="solid", orientation_mode="transport", twist_angle_deg=0)
        return self.volume(swept["native_definition"]["body_id"], 4000)

    def clean_part(self, path):
        session = self.read("nx_get_session", **self.creds)
        assert Path(session["part_path"]).resolve() == path
        assert session["session_epoch"] == self.epoch and session["part_units"] == "Millimeters"
        self.part = self.read("nx_inspect_part", **self.creds)
        assert self.part["revision_id"] == session["revision_id"]
        effects = self.part["read_effects"]
        assert effects["is_modified_before_read"] is False and effects["is_modified_after_read"] is False

    def save_copy_reopen(self, directory, suffix=".prt"):
        directory.mkdir(parents=True, exist_ok=True)
        target = directory.resolve() / (uid() + suffix)
        assert not target.exists()
        old = self.creds
        count = len(self.part["bodies"])
        # Save rotates the binding. nx_verify_part only accepts executions under the current binding.
        oid, saved = self.operation("nx_save_copy", target_path=str(target), reopen=True)
        assert saved["saved"] is True and saved["reopened"] is True
        assert self.creds["ownership_id"] != old["ownership_id"] and self.creds["binding_epoch"] > old["binding_epoch"]
        assert_checks_verified(saved["checks"], "reopen", SAVE_COPY_CHECKS)
        self.clean_part(target)
        assert len(self.part["bodies"]) == count
        return oid, target, count

    def save_and_analyze(self, directory, box_id):
        oid, target, count = self.save_copy_reopen(directory)
        body = self.body(box_id)
        assert body["is_solid"]
        base = dict(self.creds, revision_id=self.part["revision_id"], body_id=body["journal_id"])
        inv = self.read("nx_inspect_reference", **base, snapshot_id=uid())
        assert inv["schema"] == "v3-reference-inventory-v1" and inv["inventory_complete"] is True
        selected = inv["inventory"]["selected_body"]
        assert selected["journal_id"] == base["body_id"]
        face = next(f for f in selected["faces"] if f["surface_type"] == "Planar" and len(f["edge_tags"]) == 4)
        native = face["native_face_data"]
        selector = dict(label="box-side", uf_type=native["uf_type"], surface_type=face["surface_type"],
                        bounding_box=native["bounding_box"], edge_count=len(face["edge_tags"]))
        detail = self.read("nx_inspect_reference", **base, snapshot_id=uid(), detail=detail_options(selector))
        assert detail["schema"] == "v3-reference-detail-v2"
        check_native(detail["detail"][0], selector)
        compare_profiles(self.read)
        analysis = self.read("nx_analyze_v3_reference", **base, snapshot_id=uid(), linear=0.05, angular=0.5)
        assert analysis["schema"] == "v3-reference-analysis-response/1" and analysis["status"] == "planning_only"
        assert analysis["read_provenance"]["selected_body_id"] == base["body_id"]
        self.clean_part(target)
        self.summary.update(reopen_verified=True, is_modified=False)
        self.passed(3, save_op=oid, target_path=str(target), body_count=count, is_modified=False,
                    inventory=inv["schema"], detail=detail["schema"], analysis=analysis["status"])

    def modeling(self, args, scope, build):
        tools = self.client.list_tools()
        assert len(tools) == len({t["name"] for t in tools}) == 47
        ready = self.read("nx_ensure_ready")
        assert ready["state"] == "READY" and ready["ready"] is True
        status = self.read("nx_bridge_status")
        check_idle(status, "HUMAN_OWNED", scope)
        self.epoch = status["session_epoch"]
        pid = status["pid"]
        assert self.epoch.startswith(str(pid) + ":") and ready["bridge_status"]["session_epoch"] == self.epoch
        nonce = uid()
        assert self.read("nx_bridge_ping", nonce=nonce)["nonce"] == nonce
        check_idle(self.read("nx_get_capabilities"), "HUMAN_OWNED", scope)
        path = args.work_part.resolve(strict=True)
        self.summary.update(pid=pid, session_epoch=self.epoch, model_adapter_scope=scope)
        takeover = self.read("nx_takeover", authorize=True, artifact_scope="saved_independent_copy",
                             expected_pid=pid, expected_session_epoch=self.epoch, expected_part_path=str(path))
        self.creds = {k: takeover[k] for k in ("ownership_id", "binding_epoch")}
        try:
            caps = self.read("nx_get_capabilities")
            check_idle(caps, "AI_OWNED", scope)
            assert caps["model_write_enabled"] is True
            # Complete the public read checks as soon as the bridge grants model access.
            self.clean_part(path)
            faces = self.read("nx_query_faces", **self.creds, revision_id=self.part["revision_id"], selector="all_planar")
            self.passed(1, tool_count=len(tools), initial_faces=faces["candidate_count"])
            self.apply("nx_prepare_datum_plane", origin_mm=[0, 0, 10], normal=[0, 0, 1], x_axis=[1, 0, 0])
            sketch, box = self.box(0)
            bid = box["body_id"]
            faces = self.read("nx_query_faces", **self.creds, revision_id=self.part["revision_id"],
                              selector="all_planar", body_id=bid)
            assert faces["candidate_count"] == 6
            measurements = build(self, sketch, bid)
            self.passed(2, **measurements, sweep_volume_mm3=self.sweep(args.save_dir))
            self.save_and_analyze(args.save_dir, bid)
        finally:
            if "in_flight" not in self.summary:
                current = self.read("nx_bridge_status")
                check_idle(current, "AI_OWNED")
                assert current["session_epoch"] == self.epoch
                returned = self.read("nx_return", **self.creds)
                end = self.read("nx_bridge_status")
                self.summary["return_status"] = build_verified_handoff(returned, end, pid, self.epoch)
                assert returned["writes_halted"] is False
        self.summary["halted"] = end["writes_halted"]
        self.passed(4, **self.summary["return_status"])

    def journal(self, directory):
        directory = directory.resolve()
        directory.mkdir(parents=True, exist_ok=True)
        oid = uid()
        script, part = directory / (oid + ".py"), directory / (oid + ".prt")
        script.write_text(JOURNAL, encoding="utf-8")
        submitted = self.read("nx_run_journal", operation_id=oid, language="python", script_path=str(script),
                              args=[str(part)], observation_root=str(directory), timeout_seconds=120)
        assert submitted["status"] == "STARTING"
        result = _poll_journal(self.client, oid, 150)
        assert result["status"] == "SUCCEEDED" and result["exit_code"] == 0, (oid, result["status"])
        files, model = result["file_observations"], result["model_observations"]
        assert files["status"] == model["status"] == "available"
        assert part.is_file() and part in [Path(p).resolve() for p in files["data"]["created"]]
        observed = _find_part_record(model["data"]["after"]["parts"], part)
        assert observed["part_units"] == "mm" and observed["dirty"] is False
        _assert_lines_match(observed, [([0, 0, 0], [40, 0, 0])])
        assert self.read("nx_get_journal", operation_id=oid) == result
        self.passed(5, operation_id=oid, journal_status=result["status"], file_observations=files["status"],
                    model_observations=model["status"], stable_readback=True)


def integrated_modeling(run, sketch, bid):
    run.apply("nx_prepare_hole", target_body_id=bid, position_mm=[20, 15, 20], direction=[0, 0, -1],
              kind="simple", depth_mode="blind", diameter_mm=6, hole_depth_mm=10)
    measurements = run.widen(sketch, bid, removed=blind_hole_volume(6, 10))
    _, second = run.box(80)
    run.apply("nx_prepare_chamfer", target_body_id=second["body_id"],
              edge_ids=[run.vertical_edge_id(second["body_id"])],
              mode="equal_distance", reference_axis="x", distance_mm=2.0)
    run.volume(second["body_id"], 24000 - 40)
    _, third = run.box(160)
    run.apply("nx_prepare_edge_blend", target_body_id=third["body_id"],
              edge_ids=[run.vertical_edge_id(third["body_id"])], radius_mm=2.0)
    run.volume(third["body_id"], 24000 - (4.0 - math.pi) * 20.0)
    _, fourth = run.box(240, 20, 20, 15)
    mirrored = run.apply("nx_prepare_feature_mirror", seed_feature_id=fourth["feature_id"],
                         plane_origin_mm=[270, 0, 0], plane_normal=[1, 0, 0])
    run.volume(mirrored["body_id"], 6000)
    # Both UG11 factories require a childless seed at prepare time.
    _, fifth = run.box(320, 20, 20, 15)
    patterned = run.apply("nx_prepare_feature_pattern", seed_feature_id=fifth["feature_id"], mode="linear",
                          count1=2, direction1=[0, 1, 0], pitch1_mm=30)
    assert len(patterned["body_ids"]) == 1
    run.volume(patterned["body_ids"][0], 6000)
    assert run.body(patterned["body_ids"][0])["bbox_mm"][1] - run.body(fifth["body_id"])["bbox_mm"][4] > 1e-6
    return measurements


def run_acceptance(platform, scope, cases, build):
    parser = argparse.ArgumentParser()
    parser.add_argument("--start-mcp", required=True)
    parser.add_argument("--phase", choices=("modeling", "journal"), required=True)
    parser.add_argument("--work-part", type=Path)
    parser.add_argument("--save-dir", type=Path)
    parser.add_argument("--journal-dir", type=Path)
    parser.add_argument("--events", type=Path, required=True)
    parser.add_argument("--summary", type=Path, required=True)
    args = parser.parse_args()
    if not __debug__:
        parser.error("Live acceptance requires assertions enabled")
    modeling = args.phase == "modeling"
    if modeling and not (args.work_part and args.save_dir):
        parser.error("modeling requires --work-part and --save-dir")
    if not modeling and not args.journal_dir:
        parser.error("journal requires --journal-dir")
    args.events.parent.mkdir(parents=True, exist_ok=True)
    args.summary.parent.mkdir(parents=True, exist_ok=True)
    if modeling:
        args.events.write_text("", encoding="utf-8")
    command = ["pwsh.exe", "-NoProfile", "-NonInteractive", "-File", args.start_mcp]
    summary = dict(platform=platform, phase=args.phase, cases=[], verdict="FAIL")
    try:
        client = T47McpClient(command, args.events, platform)
        try:
            client.initialize()
            client.record_event("initialize", phase=args.phase)
            run = Acceptance(client, summary, cases)
            if modeling:
                run.modeling(args, scope, build)
            else:
                run.journal(args.journal_dir)
        finally:
            client.close()
        summary["verdict"] = f"V5_P9_{platform}_{args.phase.upper()}_PASS"
    except Exception as exc:
        frame = traceback.extract_tb(exc.__traceback__)[-1]
        summary["error"] = _redact_profile(f"{exc!r} in {frame.name} at line {frame.lineno}")
        raise RuntimeError(summary["error"]) from None
    finally:
        args.summary.write_text(json.dumps(_redact_profile(summary), indent=2, allow_nan=False), encoding="utf-8")
    print(summary["verdict"])


if __name__ == "__main__":
    run_acceptance("UG11", "ug11_direct", CASES, integrated_modeling)
