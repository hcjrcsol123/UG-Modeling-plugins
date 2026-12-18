"""V5 P7 T09 UG11 11.0.0.33 live reference inspection via STDIO."""
from __future__ import annotations

import argparse
from collections import Counter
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


REFERENCE = "nx_inspect_reference"


class T09McpClient(T38McpClient):
    def _record(self, event: str, **fields):
        # The credential collision test sends the owner value under a second key.
        args = fields.get("arguments")
        if args and "snapshot_id" in args and args["snapshot_id"] == args.get("ownership_id"):
            fields["arguments"] = dict(args, snapshot_id="<redacted>")
        super()._record(event, **fields)


def check_topology(body, face_count, edge_count):
    faces, edges = body["faces"], body["edges"]
    assert len(faces) == len({f["tag"] for f in faces}) == face_count
    assert len(edges) == len({e["tag"] for e in edges}) == edge_count
    assert all(f["edge_tags"] for f in faces) and all(e["face_tags"] for e in edges)
    forward = {(f["tag"], tag) for f in faces for tag in f["edge_tags"]}
    reverse = {(tag, e["tag"]) for e in edges for tag in e["face_tags"]}
    assert forward == reverse, forward ^ reverse


def check_fixture(body, fixture):
    assert body["journal_id"] == fixture["journal_identifier"]
    check_topology(body, fixture["face_count"], fixture["edge_count"])
    faces = body["faces"]
    assert Counter(f["surface_type"] for f in faces) == fixture["face_breakdown"]
    types = {"Planar": 22, "Cylindrical": 16, "Conical": 17}
    for face in faces:
        native = face["native_face_data"]
        assert native["uf_type"] == types[face["surface_type"]]
        if native["uf_type"] == 16:
            assert math.isclose(native["radius"], 8.0, abs_tol=1e-6)


def selector(face, label):
    return {key: face[key] for key in ("surface_type", "uf_type", "bounding_box", "edge_count")} | {"label": label}


def detail_options(*selectors):
    return dict(match_linear=1e-6, curve_tolerance=0.001, surface_tolerance=0.001,
                selectors=list(selectors))


def native_edges(node):
    if "edge_class" in node:
        yield str(node["tag"]), node["geometry"]
    for link in node["children"]:
        yield from native_edges(link["child"])


def check_native(row, target):
    assert row["label"] == target["label"]
    assert row["status"] == "MATCHED" and row["matching_count"] == 1
    face = row["observed_face"]
    assert face["surface_type"] == target["surface_type"]
    diagnostic = row["diagnostic"]
    assert diagnostic["outcome"] == "CLEAN_TRACE" and diagnostic["edge_coverage_complete"] is True
    tree = diagnostic["topology"]
    assert str(tree["tag"]) == face["tag"]
    edges = dict(native_edges(tree))
    assert set(edges) == set(face["edge_tags"]) and all(edges.values())
    surface = tree["geometry"]
    if target["uf_type"] == 16:
        assert math.isclose(surface["radius"], 8.0, abs_tol=1e-6)
        assert all(e["type"] == "circular_evaluator" and math.isclose(e["radius"], 8.0, abs_tol=1e-6)
                   for e in edges.values())
    else:
        assert len(surface["normal"]) == 3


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
        raise RuntimeError("T09 acceptance requires Python assertions enabled")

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
            save_path = Path(args.output_dir) / "T09-Reference-final.prt"
        else:
            raise ValueError("--output-dir or --save-part is required unless --bootstrap-only is specified")
        assert not save_path.exists(), f"save-part already exists: {save_path}"

    reg = json.loads(mcp_json_path.read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    client = T09McpClient([reg["command"], *reg["args"]], events_path)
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

    def operation(name, label, **fields):
        oid = f"v5p7t09-{label}-{uuid.uuid4().hex[:12]}"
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

    def inspect(dirty):
        part = read("nx_inspect_part", **creds)
        # UG11 reports modification state in read_effects.
        assert part["read_effects"]["is_modified_before_read"] is dirty
        assert part["read_effects"]["is_modified_after_read"] is dirty
        return part

    def capabilities(owner):
        status = assert_safe_bridge(owner, None)
        assert status["pid"] == args.pid and status["session_epoch"] == args.session_epoch
        caps = read("nx_get_capabilities")
        for item in (status, caps):
            assert item["ownership_state"] == owner
            assert item["model_adapter_scope"] == "ug11_direct"
            assert item["model_reference_adapter_available"] is True
            assert item["model_reference_detail_adapter_available"] is True
        assert "model.inspect_reference" in caps["available_operations"]
        assert caps["model_read_enabled"] is (owner == "AI_OWNED")
        summary["model_adapter_scope"] = status["model_adapter_scope"]

    def reject(name, arguments, code):
        err, body = client.call(name, arguments)
        assert err and body["error"]["code"] == code, safe_err_summary(name, body)

    def snapshot(part, *, ok=True, **fields):
        sid = "t09-" + uuid.uuid4().hex
        request = dict(creds, revision_id=part["revision_id"], snapshot_id=sid, **fields)
        err, result = client.call(REFERENCE, request)
        assert result.get("read_consistency_fault") is False, safe_err_summary(sid, result)
        assert result["writes_halted"] is False
        assert result["snapshot_id"] == sid
        assert result["ok"] is ok and err is (not ok)
        assert result["revision_freshness"] == "cached_not_refreshed"
        assert result["snapshot_consistency"]["two_native_samples_equal"] is True
        if not ok:
            assert_safe_bridge("incomplete", sid)
        return result

    def inventory(part, *, ok=True, **fields):
        result = snapshot(part, ok=ok, **fields)
        assert result["schema"] == "v3-reference-inventory-v1"
        assert result["complete"] is ok and result["inventory_complete"] is ok
        assert result["geometry_details_complete"] is False
        assert result["read_consistency_faults"] == []
        assert result["revision_matches_cached_before_and_after"] is True
        dirty = part["read_effects"]["is_modified_after_read"]
        assert result["read_effects"] == {
            "is_modified_before": dirty, "is_modified_after": dirty, "unchanged": True,
        }
        inv = result["inventory"]
        assert inv["units"] == "Millimeters" and inv["load_state"] == "FullyLoaded"
        assert "11.0.0.33" in inv["nx_running_full_release"]
        assert inv["selection_resolved"] is ok and inv["errors"] == []
        assert len(inv["bodies"]) == len(part["bodies"])
        if ok and "body_id" in fields:
            assert inv["selected_body"]["journal_id"] == fields["body_id"]
        return inv

    def detail(part, body_id, *targets, ok=True):
        assert part["read_effects"]["is_modified_after_read"] is False
        result = snapshot(part, ok=ok, body_id=body_id, detail=detail_options(*targets))
        assert result["schema"] == "v3-reference-detail-v2"
        assert result["inventory"]["selected_body"]["journal_id"] == body_id
        rows = result["detail"]
        assert len(rows) == len(targets)
        if ok:
            for row, target in zip(rows, targets):
                check_native(row, target)
        else:
            assert rows[0]["status"] == "INCONCLUSIVE" and rows[0]["matching_count"] == 0
        assert inspect(False)["revision_id"] == part["revision_id"]

    def create(part, tool, label, **fields):
        _, prepared = operation(tool, label + "-prep", revision_id=part["revision_id"], **fields)
        plan = prepared.get("plan") or prepared
        oid, result = operation("nx_execute_plan", label, plan_id=plan["plan_id"])
        assert result["mutation_state"] == "APPLIED"
        _, verified = operation("nx_verify_part", label + "-verify", execute_operation_id=oid)
        assert verified["verified"] is True
        updated = inspect(True)
        assert updated["revision_id"] == result["revision_id"]
        return updated, result

    def extrude(part, output, geometry):
        part, sketch = create(part, "nx_prepare_sketch", output + "-sketch", plane="XY",
                              origin_mm=[0, 0, 0], constraint_mode="legacy_driving", geometries=[geometry])
        part, result = create(part, "nx_prepare_extrude", output, sketch_id=sketch["sketch_id"],
                              mode="create", profile_output=output, direction="positive",
                              extent="finite", depth_mm=10.0)
        return part, result["body_id"]

    def check_multi(part, expected):
        assert len(part["bodies"]) == 3
        assert {row["journal_id"] for row in part["bodies"]} == set(expected)
        for body_id, (solid, faces, edges) in expected.items():
            inv = inventory(part, body_id=body_id)
            candidate = next(b for b in inv["bodies"] if b["journal_id"] == body_id)
            assert candidate["is_solid"] is solid and candidate["is_sheet"] is (not solid)
            assert candidate["tag"] == inv["selected_body"]["tag"]
            check_topology(inv["selected_body"], faces, edges)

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

        assert Path(fixture["part_path"]) == Path(args.part_path)
        summary["build"] = fixture["build"]
        assert read("nx_ensure_ready")["ready"] is True
        capabilities("HUMAN_OWNED")
        nonce = uuid.uuid4().hex
        ping = read("nx_bridge_ping", nonce=nonce)
        assert ping["ok"] is True and ping["nonce"] == nonce and ping["on_main_thread"] is True
        # Both model reads require a current AI binding even in read-only use.
        for tool in ("nx_get_session", "nx_inspect_part"):
            reject(tool, dict(ownership_id="unbound", binding_epoch=1), "AUTHORIZATION_REQUIRED")
        reject("nx_run_journal", {}, "UG11_OPERATION_UNSUPPORTED")
        passed("1-read-only-capabilities")

        takeover = read("nx_takeover", expected_pid=args.pid, expected_session_epoch=args.session_epoch,
                        expected_part_path=args.part_path, artifact_scope="saved_independent_copy",
                        authorize=True)
        creds.update({k: takeover[k] for k in ("ownership_id", "binding_epoch")})
        capabilities("AI_OWNED")
        session = read("nx_get_session", **creds)
        assert session["nxopen_assembly_version"] == fixture["build"]
        part = inspect(False)
        assert session["revision_id"] == part["revision_id"]
        assert len(part["bodies"]) == fixture["body_count"] == 1
        original = part["bodies"][0]["journal_id"]
        assert original == fixture["journal_identifier"]
        passed("2-takeover", body_id=original)

        hole = selector(next(f for f in fixture["faces"] if f["uf_type"] == 16), "hole")
        plane = selector(next(f for f in fixture["faces"] if f["uf_type"] == 22 and f["edge_count"] == 4),
                         "side")
        base = dict(creds, revision_id=part["revision_id"])
        valid = dict(base, snapshot_id="t09-schema")
        options = detail_options(hole)
        invalid = [base, dict(valid, extra=True)]
        for key in ("match_linear", "curve_tolerance", "surface_tolerance"):
            invalid.append(dict(valid, detail=dict(options, **{key: 0})))
        for selectors in ([], [hole, hole], [dict(hole, uf_type=22)], [hole, plane, hole]):
            invalid.append(dict(valid, detail=detail_options(*selectors)))
        for args_bad in invalid:
            rpc = client.call_expect_rpc_error(REFERENCE, args_bad)
            assert rpc["code"] == -32602, redact_safe(rpc)
        reject(REFERENCE, dict(valid, revision_id="stale"), "STALE_REVISION")
        reject(REFERENCE, dict(base, snapshot_id=creds["ownership_id"]), "INVALID_REQUEST")
        missing = inventory(part, ok=False, body_id="T09-missing-body")
        assert missing["selection_error"] == "BODY_NOT_FOUND"
        passed("3-negative-rejections", schema_rejections=len(invalid),
               bridge_codes=["STALE_REVISION", "INVALID_REQUEST", missing["selection_error"]])

        for selection in ({}, {"body_id": original}):
            inv = inventory(part, **selection)
            assert inv["bodies"][0]["is_solid"] is True
            check_fixture(inv["selected_body"], fixture)
        assert inspect(False)["revision_id"] == part["revision_id"]
        passed("4-inventory", face_count=fixture["face_count"], edge_count=fixture["edge_count"],
               face_breakdown=fixture["face_breakdown"], cylinder_radius_mm=8.0)

        detail(part, original, hole)
        detail(part, original, plane, hole)
        detail(part, original, dict(hole, edge_count=0), ok=False)
        passed("5-clean-detail", matched=[1, 2], unmatched="INCONCLUSIVE")

        part, block = extrude(part, "solid", dict(id="box", type="rectangle", corner_mm=[80, 10],
                                                 width_mm=20, height_mm=15))
        part, sheet = extrude(part, "sheet", dict(id="line1", type="line", start_mm=[120, 10],
                                                 end_mm=[140, 10]))
        expected = {original: (True, fixture["face_count"], fixture["edge_count"]),
                    block: (True, 6, 12), sheet: (False, 1, 4)}
        multi = inventory(part, ok=False)
        assert multi["selection_required"] is True and multi["selected_body"] is None
        assert {b["journal_id"] for b in multi["bodies"]} == set(expected)
        check_multi(part, expected)
        inspect(True)
        passed("6-dirty-multi-body", solids=2, sheets=1, selection_required=True)

        previous = creds.copy()
        save_oid, saved = operation("nx_save_copy", "save-copy-reopen", target_path=str(save_path), reopen=True)
        assert saved["saved"] is True and saved["reopened"] is True
        assert creds["ownership_id"] != previous["ownership_id"]
        assert creds["binding_epoch"] > previous["binding_epoch"]
        assert_checks_verified(saved["checks"], "save-copy-reopen", SAVE_COPY_CHECKS)
        assert Path(read("nx_get_session", **creds)["part_path"]) == save_path.resolve()
        reopened = inspect(False)
        check_multi(reopened, expected)
        detail(reopened, original, hole)
        summary["is_modified"] = inspect(False)["read_effects"]["is_modified_after_read"]
        summary["reopen_verified"] = True
        passed("7-save-copy-reopen", save_op=save_oid, body_count=3, is_modified=summary["is_modified"])

        # Do not retry a return whose outcome is unknown.
        handoff = creds.copy()
        creds.clear()
        ret = read("nx_return", **handoff)
        end = read("nx_bridge_status")
        summary["return_status"] = build_verified_handoff(ret, end, args.pid, args.session_epoch)
        passed("8-return")
        summary["verdict"] = "V5_P7_T09_LIVE_PASS"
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
    assert not summary["halted"] and summary.get("verdict") == "V5_P7_T09_LIVE_PASS"
    print("V5_P7_T09_LIVE_PASS")


if __name__ == "__main__":
    main()
