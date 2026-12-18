"""V5 P7 T29 UG11 11.0.0.33 local-first design comparison via STDIO."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import time
import traceback

from v5_p4_t36_live import redact_safe, resolve_mcp_json, safe_err_summary
from v5_p5_t38_live import T38McpClient


TOOL = "nx_v3_compare_design_options"
FRAME = {"origin": [0.0, 0.0, 0.0], "x_axis": [1.0, 0.0, 0.0], "y_axis": [0.0, 1.0, 0.0]}


def _strict_json_value(value):
    if isinstance(value, float) and not math.isfinite(value):
        return "<non-finite:NaN>" if math.isnan(value) else f"<non-finite:{value}>"
    if isinstance(value, dict):
        return {k: _strict_json_value(v) for k, v in value.items()}
    if isinstance(value, list):
        return [_strict_json_value(v) for v in value]
    return value


class T29McpClient(T38McpClient):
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


def _driven_edges(prefix: str) -> tuple[list[dict], list[dict]]:
    expr_steps: list[dict] = []

    def row(tag: str) -> list[str]:
        names = [f"{prefix}_{tag}_{axis}" for axis in ("x", "y", "z")]
        expr_steps.extend({"kind": "expression", "name": name, "value": 0.0} for name in names)
        return names

    edges = [
        {
            "kind": "line",
            "start": [0.0, 0.0, 0.0],
            "end": [20.0, 0.0, 0.0],
            "point_expressions": [row("l0"), row("l1")],
        },
        {
            "kind": "arc",
            "start": [20.0, 0.0, 0.0],
            "mid": [25.0, 5.0, 0.0],
            "end": [20.0, 10.0, 0.0],
            "point_expressions": [row("a0"), row("a1"), row("a2")],
        },
        {
            "kind": "spline",
            "method": "by_poles",
            "order": 3,
            "knots": [0.0, 0.0, 0.0, 1.0, 1.0, 1.0],
            "poles": [[20.0, 10.0, 0.0], [10.0, 12.0, 0.0], [0.0, 0.0, 0.0]],
            "pole_expressions": [row("s0"), row("s1"), row("s2")],
        },
    ]
    return edges, expr_steps


def _combined_payload() -> tuple[dict, list[list[dict]]]:
    edges_shared, expr_shared = _driven_edges("shared")
    edges_other, expr_other = _driven_edges("other")
    faces = ["FACE_1", "FACE_2", "FACE_3"]
    plan = {
        "p1_snapshot_id": "p1-snap-t29",
        "construction": {
            "profiles": {"prof_shared": {"kind": "closed_profile"}, "prof_other": {"kind": "closed_profile"}},
            "nodes": [
                {"id": "op_s1", "profile": "prof_shared"},
                {"id": "op_s2", "profile": "prof_shared"},
                {"id": "op_ind", "profile": "prof_other"},
            ],
            "members": [{"member_index": i, "p1_cylinder_face": f} for i, f in enumerate(faces)],
        },
        "user_decisions": [
            {
                "path": "decisions/pattern.json",
                "record": {
                    "authority": "explicit user reply in this conversation",
                    "scope": {"equal_angular_spacing": True, "fixed_count": 3},
                    "observation_binding": {
                        "snapshot_id": "p1-snap-t29",
                        "analysis_path": "analysis/p1.json",
                        "source_face_ids": faces,
                    },
                },
            }
        ],
    }
    groups = [
        expr_shared + expr_other,
        [
            {"kind": "extrude", "id": "op_s1", "frame": FRAME, "edges": edges_shared},
            {"kind": "extrude", "id": "op_s2", "frame": FRAME, "edges": edges_shared},
            {"kind": "revolve", "id": "op_ind", "frame": FRAME, "edges": edges_other},
        ],
    ]
    return plan, groups


def _verify_tool_catalog_and_combined(client: T29McpClient) -> None:
    tools = client.list_tools()
    assert len(tools) == 47, len(tools)
    tool = next(t for t in tools if t["name"] == TOOL)
    schema = tool["inputSchema"]
    assert schema["required"] == ["plan", "groups"] and schema["additionalProperties"] is False
    assert tool["annotations"]["readOnlyHint"] is True and tool["annotations"]["idempotentHint"] is True

    plan, groups = _combined_payload()
    err, body = client.call(TOOL, {"plan": plan, "groups": groups})
    assert not err, safe_err_summary(TOOL, body)
    assert body["schema"] == "v3-design-comparison/1"
    assert body["input_scope"] == "client_supplied"
    assert body["execution_approved"] is False
    actions = body["design_guidance"]["actions"]
    kinds = [a["action"] for a in actions]
    assert "review_shared_profile" in kinds, kinds
    assert "keep_independent" in kinds, kinds
    assert "review_circular_pattern" in kinds, kinds
    shared = next(a for a in actions if a["action"] == "review_shared_profile")
    assert shared["applicable_to"] == ["op_s1", "op_s2"]
    assert shared["estimated_benefit"]["duplicate_profile_instances"] == 1
    assert shared["estimated_benefit"]["duplicate_curve_producing_features"] == 3


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--mcp-json")
    parser.add_argument("--install-root")
    parser.add_argument("--part-path", "--part", dest="part_path", required=True)
    parser.add_argument("--fixture-json", "--fixture-evidence", dest="fixture_json")
    parser.add_argument("--output-dir")
    parser.add_argument("--evidence-dir")
    parser.add_argument("--events-path")
    parser.add_argument("--summary-path")
    parser.add_argument("--bootstrap-only", action="store_true")
    parser.add_argument("--timeout", type=float, default=60.0)
    parser.add_argument("--pid", type=int)
    parser.add_argument("--session-epoch")
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError("T29 acceptance requires Python assertions enabled")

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
        events_path = Path(args.events_path) if args.events_path else ((ev_dir_opt or Path(args.summary_path).parent) / "events.jsonl")
        summary_path = Path(args.summary_path) if args.summary_path else ((ev_dir_opt or events_path.parent) / "summary.json")

    events_path.parent.mkdir(parents=True, exist_ok=True)
    summary_path.parent.mkdir(parents=True, exist_ok=True)
    identity_path = (ev_dir_opt if ev_dir_opt is not None else events_path.parent) / "bridge-identity.json"

    reg = json.loads(mcp_json_path.read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    client = T29McpClient([reg["command"], *reg["args"]], events_path)
    summary: dict = {
        "pid": args.pid,
        "session_epoch": args.session_epoch,
        "cases": [],
        "error": None,
        "halted": False,
        "verdict": "INCOMPLETE",
    }
    test_failed = False

    def read(name: str, **fields) -> dict:
        err, body = client.call(name, fields)
        assert not err, safe_err_summary(name, body)
        return body

    def reject(name: str, arguments: dict, code: str) -> None:
        err, body = client.call(name, arguments)
        assert err and body["error"]["code"] == code, safe_err_summary(name, body)

    def assert_human_unmodified_bridge() -> dict:
        st = read("nx_bridge_status")
        assert st["pid"] == args.pid and st["session_epoch"] == args.session_epoch
        assert st["ownership_state"] == "HUMAN_OWNED", redact_safe(st)
        assert st["model_adapter_scope"] == "ug11_direct", redact_safe(st)
        assert st["writes_halted"] is False, redact_safe(st)
        assert st["active_operations"] == 0, redact_safe(st)
        assert st.get("ownership_id") is None and st.get("binding_identity") is None, redact_safe(st)
        assert st.get("nx_api_calls") == 0, redact_safe(st)
        reject("nx_inspect_part", {"ownership_id": "unbound", "binding_epoch": 1}, "AUTHORIZATION_REQUIRED")
        return st

    try:
        client.initialize()
        if args.bootstrap_only:
            _verify_tool_catalog_and_combined(client)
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

        fixture_path = Path(args.fixture_json) if args.fixture_json else (summary_path.parent / "fixture.json")
        fixture = json.loads(fixture_path.read_text(encoding="utf-8-sig"))
        assert fixture["build"] == "11.0.0.33", fixture["build"]
        assert fixture["modified_after_save"] is False
        assert Path(fixture["part_path"]) == Path(args.part_path)
        summary["build"] = fixture["build"]

        def passed(case: str, **details) -> None:
            summary["cases"].append({"case": case, "status": "PASS", **details})

        _verify_tool_catalog_and_combined(client)
        passed("1-pre-nx-stdio-local")

        assert read("nx_ensure_ready")["ready"] is True
        st_start = assert_human_unmodified_bridge()
        caps = read("nx_get_capabilities")
        assert caps["bridge_family"] == "UG11" and caps["model_adapter_scope"] == "ug11_direct"
        assert caps["ownership_state"] == "HUMAN_OWNED" and caps["model_read_enabled"] is False
        assert caps["writes_halted"] is False
        summary["model_adapter_scope"] = st_start["model_adapter_scope"]
        passed("2-live-ug11-session-check")

        _verify_tool_catalog_and_combined(client)

        edges_a, expr_a = _driven_edges("solo")
        empty_plan = {
            "construction": {
                "profiles": {"prof_solo": {}},
                "nodes": [{"id": "op_solo", "profile": "prof_solo"}],
            }
        }
        err, empty_res = client.call(TOOL, {
            "plan": empty_plan,
            "groups": [expr_a, [{"kind": "extrude", "id": "op_solo", "frame": FRAME, "edges": edges_a}]],
        })
        assert not err and empty_res["execution_approved"] is False
        assert empty_res["design_guidance"]["actions"] == []
        assert len(empty_res["design_guidance"]["preferences"]) == 2
        assert len(empty_res["design_guidance"]["limitations"]) == 3

        plan_all, groups_all = _combined_payload()
        mismatch = {
            **plan_all,
            "user_decisions": [{
                **plan_all["user_decisions"][0],
                "record": {
                    **plan_all["user_decisions"][0]["record"],
                    "observation_binding": {
                        **plan_all["user_decisions"][0]["record"]["observation_binding"],
                        "snapshot_id": "other-snap",
                    },
                },
            }],
        }
        err, sup_res = client.call(TOOL, {"plan": mismatch, "groups": groups_all})
        assert not err
        assert "review_circular_pattern" not in [a["action"] for a in sup_res["design_guidance"]["actions"]]

        rpc_extra = client.call_expect_rpc_error(TOOL, {"plan": empty_plan, "groups": [], "extra": True})
        assert rpc_extra["code"] == -32602, redact_safe(rpc_extra)
        reject(TOOL, {"plan": {}, "groups": []}, "V3_DESIGN_COMPARISON_REJECTED")
        reject(TOOL, {"plan": empty_plan, "groups": [[] for _ in range(129)]}, "V3_DESIGN_COMPARISON_REJECTED")
        rpc_nan = client.call_expect_rpc_error(TOOL, {"plan": {**empty_plan, "nan": float("nan")}, "groups": []})
        assert rpc_nan["code"] == -32700, redact_safe(rpc_nan)
        passed("3-live-t29-matrix")

        st_end = assert_human_unmodified_bridge()
        summary["end_bridge_status"] = {
            "pid": st_end["pid"],
            "session_epoch": st_end["session_epoch"],
            "ownership_state": st_end["ownership_state"],
            "writes_halted": st_end["writes_halted"],
            "active_operations": st_end["active_operations"],
            "nx_api_calls": st_end["nx_api_calls"],
            "ownership_taken": st_end.get("ownership_id") is not None,
            "part_modified_at_stage": fixture["modified_after_save"],
        }
        passed("4-non-intrusion-clean-end-state")
        summary["verdict"] = "V5_P7_T29_LIVE_PASS"
    except Exception as exc:
        test_failed = True
        safe_msg = redact_safe(traceback.format_exc())
        summary["error"] = redact_safe(repr(exc))
        summary["verdict"] = "FAIL"
        raise RuntimeError(safe_msg) from None
    finally:
        if not args.bootstrap_only:
            summary_path.write_text(json.dumps(redact_safe(summary), indent=2), encoding="utf-8")
        client.close()
    assert not summary["halted"] and summary.get("verdict") == "V5_P7_T29_LIVE_PASS"
    print("V5_P7_T29_LIVE_PASS")


if __name__ == "__main__":
    main()
