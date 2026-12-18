"""V5 P7 T30 UG11 11.0.0.33 live V3 reference analysis via STDIO."""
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


TOOL = "nx_analyze_v3_reference"
EXPECTED_CANDIDATE_KINDS = {
    "coaxial_cylinder_cone_chain",
    "conical_transition_candidate",
    "cylinder_shoulder_addition_candidate",
    "possible_bounded_cylindrical_cut_region",
    "possible_equal_radius_relation",
    "possible_circular_axis_spacing",
}
EXPECTED_FINDING_CODES = {
    "open_item",
    "unexplained_face",
    "incomplete_geometry",
    "construction_order_unresolved",
    "planning_only",
}


def _strict_json_value(value):
    if isinstance(value, float) and not math.isfinite(value):
        return "<non-finite:NaN>" if math.isnan(value) else f"<non-finite:{value}>"
    if isinstance(value, dict):
        return {k: _strict_json_value(v) for k, v in value.items()}
    if isinstance(value, list):
        return [_strict_json_value(v) for v in value]
    return value


class T30McpClient(T38McpClient):
    def _record(self, event: str, **fields):
        args = fields.get("arguments")
        if isinstance(args, dict) and "snapshot_id" in args and args["snapshot_id"] == args.get("ownership_id"):
            fields = dict(fields, arguments=dict(args, snapshot_id="<redacted>"))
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


def _assert_clean_analysis(
    res: dict,
    *,
    sid: str,
    part_path: Path,
    body_id: str,
    binding_epoch: int,
    revision_id: str,
    session_epoch: str,
    load_instance_id: str,
    face_count: int,
    expect_candidates: bool,
) -> None:
    assert res["schema"] == "v3-reference-analysis-response/1", res.get("schema")
    assert res["status"] == "planning_only", res.get("status")
    assert res["execution_approved"] is False, res.get("execution_approved")
    assert res["snapshot_id"] == sid, res.get("snapshot_id")

    prov = res["read_provenance"]
    assert prov["session_epoch"] == session_epoch
    assert prov["load_instance_id"] == load_instance_id
    assert prov["binding_epoch"] == binding_epoch
    assert prov["revision_id"] == revision_id
    assert prov["snapshot_id"] == sid
    assert Path(prov["source_path"]).resolve() == part_path.resolve(), prov["source_path"]
    assert prov["selected_body_id"] == body_id
    assert prov["units"] == "Millimeters"
    assert prov["load_state"] == "FullyLoaded"
    assert prov["inventory_complete"] is True
    assert prov["read_effects"] == {
        "is_modified_before": False,
        "is_modified_after": False,
        "unchanged": True,
    }

    analysis = res["analysis"]
    assert analysis["schema"] == "p3-analysis-plan/0.1"
    assert analysis["snapshot_id"] == sid
    assert analysis["unit"] == "mm"
    assert analysis["tolerances"] == {"linear": 0.05, "angular": 0.5}
    assert analysis["execution_approved"] is False
    assert analysis["construction_order"]["status"] == "unresolved"

    cov = analysis["coverage"]
    assert cov["total_faces"] == face_count, (cov["total_faces"], face_count)
    assert cov["explained_faces"] == 0, cov["explained_faces"]
    assert cov["explained_face_ids"] == []
    assert len(cov["unexplained_face_ids"]) == face_count

    findings = analysis["findings"]
    finding_codes = {f["code"] for f in findings}
    if expect_candidates:
        assert EXPECTED_FINDING_CODES <= finding_codes, finding_codes
        assert len(cov["candidate_overlaps"]) > 0, cov
        candidates = analysis["candidates"]
        kinds = {c["kind"] for c in candidates}
        assert EXPECTED_CANDIDATE_KINDS <= kinds, kinds
        for cand in candidates:
            assert cand["confirmed"] is False
            assert cand["confirmation"]["status"] == "unconfirmed"
            assert len(cand["open_items"]) > 0
        circ = next(c for c in candidates if c["kind"] == "possible_circular_axis_spacing")
        params = {p["id"]: p["value"] for p in circ["parameters"]}
        assert abs(params["pitch_circle_radius"] - 34.0) < 0.05, params
        assert params["point_count"] == 4, params
        assert abs(params["pitch"] - (math.pi / 2.0)) < 1e-3, params
        eq_r = next(c for c in candidates if c["kind"] == "possible_equal_radius_relation")
        assert len(eq_r["source_faces"]) == 4, eq_r["source_faces"]
        assert all(abs(p["value"] - 4.0) < 0.05 for p in eq_r["parameters"]), eq_r["parameters"]
    else:
        assert {"unexplained_face", "incomplete_geometry", "construction_order_unresolved", "planning_only"} <= finding_codes
        assert analysis["candidates"] == []

    assert res["design_guidance"]["actions"] == []
    assert len(res["blockers"]) >= 2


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
        raise RuntimeError("T30 acceptance requires Python assertions enabled")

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
            save_path = Path(args.output_dir) / "T30-Analyze-final.prt"
        else:
            raise ValueError("--output-dir or --save-part is required unless --bootstrap-only is specified")
        assert not save_path.exists(), f"save-part already exists: {save_path}"

    reg = json.loads(mcp_json_path.read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    cmd = [reg["command"], *reg["args"]]
    client = T30McpClient(cmd, events_path)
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

    def operation(name: str, label: str, **fields):
        oid = f"v5p7t30-{label}-{uuid.uuid4().hex[:12]}"
        summary["in_flight"] = oid
        err, body = client.call(name, dict(creds, operation_id=oid, **fields))
        if body.get("state") in {"QUEUED", "RUNNING"}:
            body = wait_op(client, oid, timeout_s=args.timeout)
        record = body.get("operation") or body
        result = record.get("result") or {}
        if (body.get("state") not in {"SUCCEEDED", "FAILED"} or body.get("outcome_unknown")
                or result.get("mutation_state") == "UNKNOWN"
                or any(item.get("writes_halted") for item in (body, record, result))):
            summary["halted"] = True
            raise RuntimeError(safe_err_summary(label, body))
        del summary["in_flight"]
        if name == "nx_save_copy" and result.get("reopened"):
            creds.update(ownership_id=result["new_ownership_id"], binding_epoch=result["new_binding_epoch"])
        assert_safe_bridge(label, oid)
        assert not err and body["state"] == "SUCCEEDED", safe_err_summary(label, body)
        return oid, result

    def inspect(dirty: bool) -> dict:
        part = read("nx_inspect_part", **creds)
        assert part["read_effects"]["is_modified_before_read"] is dirty
        assert part["read_effects"]["is_modified_after_read"] is dirty
        return part

    def reject(target_client: T30McpClient, name: str, arguments: dict, code: str) -> None:
        err, body = target_client.call(name, arguments)
        assert err and body["error"]["code"] == code, safe_err_summary(name, body)

    def create(part: dict, tool: str, label: str, **fields):
        _, prepared = operation(tool, label + "-prep", revision_id=part["revision_id"], **fields)
        plan = prepared.get("plan") or prepared
        oid, result = operation("nx_execute_plan", label, plan_id=plan["plan_id"])
        assert result["mutation_state"] == "APPLIED"
        _, verified = operation("nx_verify_part", label + "-verify", execute_operation_id=oid)
        assert verified["verified"] is True
        updated = inspect(True)
        assert updated["revision_id"] == result["revision_id"]
        return updated, result

    def spawn_secondary_latch_probe(label: str, request_args: dict) -> None:
        sec = T30McpClient(cmd, events_path)
        try:
            sec.initialize()
            reject(sec, TOOL, request_args, "REFERENCE_READ_CONSISTENCY_UNKNOWN")
            err, caps = sec.call("nx_get_capabilities", {})
            assert not err, safe_err_summary(f"{label}-caps", caps)
            assert caps.get("reference_read_outcome_unknown") is True, redact_safe(caps)
            assert caps.get("writes_halted") is True, redact_safe(caps)
            reject(
                sec,
                "nx_v3_compare_design_options",
                {"plan": {"construction": {"profiles": {}, "nodes": []}}, "groups": []},
                "REFERENCE_READ_CONSISTENCY_UNKNOWN",
            )
        finally:
            sec.close()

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
                    identity_path.write_text(json.dumps(redact_safe(ident), indent=2), encoding="utf-8")
                    return
                assert ready.get("state") == "STARTING", redact_safe(ready)
                time.sleep(1.5)
            raise RuntimeError("nx_ensure_ready timed out")

        assert save_path is not None
        fixture_path = Path(args.fixture_json) if args.fixture_json else (summary_path.parent / "fixture.json")
        fixture = json.loads(fixture_path.read_text(encoding="utf-8-sig"))
        assert_fixture_build(fixture)
        assert fixture["modified_after_save"] is False
        assert Path(fixture["part_path"]) == Path(args.part_path)
        summary["build"] = fixture["build"]

        def passed(case: str, **details) -> None:
            summary["cases"].append({"case": case, "status": "PASS", **details})

        # 1-read-only-capabilities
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
        assert caps_human["model_reference_adapter_available"] is True
        assert "model.inspect_reference" in caps_human["available_operations"]
        assert caps_human["model_read_enabled"] is False
        summary["model_adapter_scope"] = st_human["model_adapter_scope"]
        reject(client, TOOL, {
            "ownership_id": "unbound", "binding_epoch": 1, "revision_id": "1",
            "snapshot_id": "t30-unbound", "linear": 0.05, "angular": 0.5,
        }, "AUTHORIZATION_REQUIRED")
        assert_safe_bridge("after-unbound", None)
        assert not read("nx_get_capabilities").get("reference_read_outcome_unknown")
        passed("1-read-only-capabilities")

        # 2-takeover
        takeover = read(
            "nx_takeover",
            expected_pid=args.pid,
            expected_session_epoch=args.session_epoch,
            expected_part_path=args.part_path,
            artifact_scope="saved_independent_copy",
            authorize=True,
        )
        creds.update({k: takeover[k] for k in ("ownership_id", "binding_epoch")})
        st_ai = assert_safe_bridge("AI_OWNED", None)
        assert st_ai["ownership_state"] == "AI_OWNED" and st_ai["writes_halted"] is False
        caps_ai = read("nx_get_capabilities")
        assert caps_ai["ownership_state"] == "AI_OWNED" and caps_ai["model_read_enabled"] is True
        session = read("nx_get_session", **creds)
        assert session["nxopen_assembly_version"] == fixture["build"]
        part = inspect(False)
        assert session["revision_id"] == part["revision_id"]
        assert len(part["bodies"]) == fixture["body_count"] == 1
        original = part["bodies"][0]["journal_id"]
        assert original == fixture["body_id"]
        assert any(f.get("journal_id") == "UNPARAMETERIZED_FEATURE(0)" for f in part["features"])
        passed("2-takeover", body_id=original)

        # 3-negative-rejections
        base = dict(creds, revision_id=part["revision_id"])
        valid = dict(base, snapshot_id="t30-neg", linear=0.05, angular=0.5)
        schema_bad = [
            dict(base, snapshot_id="t30-missing-ang", linear=0.05),
            dict(base, snapshot_id="t30-missing-lin", angular=0.5),
            dict(valid, extra=True),
            dict(valid, linear=0),
            dict(valid, linear=-0.05),
            dict(valid, angular=0),
            dict(valid, angular=-0.5),
            dict(valid, linear=True),
            dict(valid, angular=False),
            dict(valid, snapshot_id=""),
        ]
        for bad_args in schema_bad:
            rpc = client.call_expect_rpc_error(TOOL, bad_args)
            assert rpc["code"] == -32602, redact_safe(rpc)
        nan_rpc = client.call_expect_rpc_error(TOOL, dict(valid, linear=float("nan")))
        assert nan_rpc["code"] == -32700, redact_safe(nan_rpc)
        reject(client, TOOL, dict(valid, revision_id="stale"), "STALE_REVISION")
        reject(client, TOOL, dict(valid, snapshot_id=creds["ownership_id"]), "INVALID_REQUEST")
        spawn_secondary_latch_probe(
            "missing-body",
            dict(base, snapshot_id="t30-missing-body", body_id="T30-missing-body", linear=0.05, angular=0.5),
        )
        assert_safe_bridge("after-negative", None)
        assert not read("nx_get_capabilities").get("reference_read_outcome_unknown")
        passed("3-negative-rejections", schema_rejections=len(schema_bad),
               bridge_codes=["STALE_REVISION", "INVALID_REQUEST"],
               missing_body_isolated="REFERENCE_READ_CONSISTENCY_UNKNOWN")

        # 4-clean-single-body-analysis
        analyzed_kinds: list[str] = []
        overlap_count = 0
        for extra in ({}, {"body_id": original}):
            sid = "t30-clean-" + uuid.uuid4().hex[:12]
            err, res = client.call(TOOL, dict(base, snapshot_id=sid, linear=0.05, angular=0.5, **extra))
            assert not err, safe_err_summary(sid, res)
            _assert_clean_analysis(
                res,
                sid=sid,
                part_path=Path(args.part_path),
                body_id=original,
                binding_epoch=creds["binding_epoch"],
                revision_id=part["revision_id"],
                session_epoch=args.session_epoch,
                load_instance_id=session["load_instance_id"],
                face_count=fixture["face_count"],
                expect_candidates=True,
            )
            analyzed_kinds = sorted({c["kind"] for c in res["analysis"]["candidates"]})
            overlap_count = len(res["analysis"]["coverage"]["candidate_overlaps"])
        assert inspect(False)["revision_id"] == part["revision_id"]
        passed("4-clean-single-body-analysis", face_count=fixture["face_count"],
               candidate_kinds=analyzed_kinds, overlap_faces=overlap_count)

        # 5-dirty-binding-latch-isolated
        part, sketch = create(
            part, "nx_prepare_sketch", "extra-box-sketch",
            plane="XY", origin_mm=[0, 0, 0], constraint_mode="legacy_driving",
            geometries=[{"id": "box2", "type": "rectangle", "corner_mm": [70, -15], "width_mm": 25, "height_mm": 30}],
        )
        part, ext_res = create(
            part, "nx_prepare_extrude", "extra-box",
            sketch_id=sketch["sketch_id"], mode="create", profile_output="solid",
            direction="positive", extent="finite", depth_mm=15.0,
        )
        box_id = ext_res["body_id"]
        assert len(part["bodies"]) == 2
        spawn_secondary_latch_probe(
            "dirty-part",
            dict(creds, revision_id=part["revision_id"], snapshot_id="t30-dirty-probe",
                 body_id=original, linear=0.05, angular=0.5),
        )
        assert_safe_bridge("after-dirty-secondary", None)
        passed("5-dirty-binding-latch-isolated", body_count=2, secondary_box=box_id)

        # 6-save-copy-reopen-multi-body
        previous = creds.copy()
        save_oid, saved = operation("nx_save_copy", "save-copy-reopen", target_path=str(save_path), reopen=True)
        assert saved["saved"] is True and saved["reopened"] is True
        assert creds["ownership_id"] != previous["ownership_id"]
        assert creds["binding_epoch"] > previous["binding_epoch"]
        assert_checks_verified(saved["checks"], "save-copy-reopen", SAVE_COPY_CHECKS)
        reopen_session = read("nx_get_session", **creds)
        assert Path(reopen_session["part_path"]).resolve() == save_path.resolve()
        reopened = inspect(False)
        assert len(reopened["bodies"]) == 2
        assert {b["journal_id"] for b in reopened["bodies"]} == {original, box_id}

        spawn_secondary_latch_probe(
            "multi-body-omitted",
            dict(creds, revision_id=reopened["revision_id"], snapshot_id="t30-multi-omit",
                 linear=0.05, angular=0.5),
        )
        assert_safe_bridge("after-multi-secondary", None)

        for target_id, expected_faces, has_cands in ((original, fixture["face_count"], True), (box_id, 6, False)):
            sid = "t30-reopen-" + uuid.uuid4().hex[:12]
            err, res = client.call(
                TOOL,
                dict(creds, revision_id=reopened["revision_id"], snapshot_id=sid,
                     body_id=target_id, linear=0.05, angular=0.5),
            )
            assert not err, safe_err_summary(sid, res)
            _assert_clean_analysis(
                res,
                sid=sid,
                part_path=save_path,
                body_id=target_id,
                binding_epoch=creds["binding_epoch"],
                revision_id=reopened["revision_id"],
                session_epoch=reopen_session["session_epoch"],
                load_instance_id=reopen_session["load_instance_id"],
                face_count=expected_faces,
                expect_candidates=has_cands,
            )

        summary["is_modified"] = inspect(False)["read_effects"]["is_modified_after_read"]
        assert summary["is_modified"] is False
        summary["reopen_verified"] = True
        passed("6-save-copy-reopen-multi-body", save_op=save_oid, body_count=2, is_modified=summary["is_modified"])

        # 7-return
        handoff = creds.copy()
        creds.clear()
        ret = read("nx_return", **handoff)
        end = read("nx_bridge_status")
        summary["return_status"] = build_verified_handoff(ret, end, args.pid, args.session_epoch)
        passed("7-return")
        summary["verdict"] = "V5_P7_T30_LIVE_PASS"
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
                summary_path.write_text(json.dumps(redact_safe(summary), indent=2), encoding="utf-8")
            client.close()
    assert not summary["halted"] and summary.get("verdict") == "V5_P7_T30_LIVE_PASS"
    print("V5_P7_T30_LIVE_PASS")


if __name__ == "__main__":
    main()
