"""V5 P4 T36 UG11 live F17 Solid Chamfer (nx_prepare_chamfer) acceptance via STDIO."""
from __future__ import annotations

import argparse
import json
import math
from pathlib import Path
import re
import time
import uuid

from v5_p3_t20_live import McpClient
from v5_p3_t22_t23_live import _num_close


CORE_CHAMFER_CHECKS = (
    "chamfer_definition",
    "model_preservation",
    "body_effect",
    "geometry",
    "bodies",
    "history",
    "support_associations",
)
CORE_SKETCH_CHECKS = ("geometry", "constraints", "history", "bodies", "non_target_bodies")
CORE_EXTRUDE_CHECKS = ("geometry", "constraints", "history", "bodies", "non_target_bodies")
SAVE_COPY_CHECKS = ("expression", "geometry", "history", "associations")
REDACTED_SECRET_KEYS = {"ownership_id", "new_ownership_id"}
_OWNERSHIP_QUOTED_RE = re.compile(
    r"""((?:\\?['"])?(?:new_)?ownership_id(?:\\?['"])?\s*[:=]\s*\\?['"])(?:[^'"\\]|\\[^'"])*(\\?['"])""",
    re.IGNORECASE,
)
_OWNERSHIP_BARE_RE = re.compile(
    r"""((?:\\?['"])?(?:new_)?ownership_id(?:\\?['"])?\s*[:=][ \t]*)(?!\\?['"]|<redacted>)(?:Bearer[ \t]+)?[^\s,'")}\]]+""",
    re.IGNORECASE,
)
_OWNERSHIP_CLI_FLAG_RE = re.compile(
    r"""((?<!\w)--?(?:new[_-])?ownership[_-]id[ \t]+)(?!<redacted>)(?:Bearer[ \t]+)?(?:\\?['"](?:[^'"\\]|\\[^'"])*\\?['"]|[^\s,'")}\]]+)""",
    re.IGNORECASE,
)
_AUTH_BEARER_RE = re.compile(
    r"""((?:\\?['"])?authorization(?:\\?['"])?\s*[:=][ \t]*)(?:\\?['"][ \t]*Bearer[ \t]+(?:[^'"\\]|\\[^'"])*\\?['"]|Bearer[ \t]+(?:\\?['"](?:[^'"\\]|\\[^'"])*\\?['"]|[^\s,'")}\]]+))""",
    re.IGNORECASE,
)
_TOKEN_KV_QUOTED_RE = re.compile(
    r"""(?:\\?['"])?[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*(?:\\?['"])?\s*[:=][ \t]*(?:Bearer[ \t]+)?\\?['"](?:[^'"\\]|\\[^'"])*\\?['"]""",
    re.IGNORECASE,
)
_TOKEN_KV_BARE_RE = re.compile(
    r"""(?:(?:\\?['"])[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*(?:\\?['"])|(?<!\w)(?:--?)?[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*)\s*[:=][ \t]*(?:Bearer[ \t]+)?[^\s,'")}\]]+""",
    re.IGNORECASE,
)
_TOKEN_CLI_FLAG_RE = re.compile(
    r"""(?<!\w)--?[A-Za-z0-9_.-]*token[A-Za-z0-9_.-]*[ \t]+(?:Bearer[ \t]+)?(?:\\?['"](?:[^'"\\]|\\[^'"])*\\?['"]|[^\s,'")}\]]+)""",
    re.IGNORECASE,
)


def _redact_text(text: str) -> str:
    out = _OWNERSHIP_QUOTED_RE.sub(r"\1<redacted>\2", text)
    out = _OWNERSHIP_BARE_RE.sub(r"\1<redacted>", out)
    out = _OWNERSHIP_CLI_FLAG_RE.sub(r"\1<redacted>", out)
    out = _AUTH_BEARER_RE.sub(r"\1<redacted>", out)
    out = _TOKEN_KV_QUOTED_RE.sub("<redacted_secret>=<redacted>", out)
    out = _TOKEN_KV_BARE_RE.sub("<redacted_secret>=<redacted>", out)
    out = _TOKEN_CLI_FLAG_RE.sub("<redacted_secret>=<redacted>", out)
    return out


def redact_safe(value):
    """Redact all ownership_id and token-like secrets before persisting logs/summaries."""
    if isinstance(value, dict):
        out = {}
        for k, v in value.items():
            kl = str(k).lower()
            if "token" in kl:
                out["<redacted_secret>"] = "<redacted>"
            elif kl in REDACTED_SECRET_KEYS or "ownership_id" in kl or kl == "authorization":
                out[k] = "<redacted>"
            else:
                out[k] = redact_safe(v)
        return out
    if isinstance(value, list):
        return [redact_safe(item) for item in value]
    if isinstance(value, tuple):
        return [redact_safe(item) for item in value]
    if isinstance(value, str):
        return _redact_text(value)
    return value


def extract_nx_error_code(res: dict, body: dict) -> str | None:
    ev = res.get("evidence") if isinstance(res.get("evidence"), dict) else {}
    diag = res.get("operation_diagnostics") if isinstance(res.get("operation_diagnostics"), dict) else {}
    for candidate in (
        res.get("nx_error_code"),
        ev.get("nx_error_code"),
        diag.get("nx_error_code"),
        (body.get("error") or {}).get("nx_error_code") if isinstance(body.get("error"), dict) else None,
    ):
        if candidate is not None and not isinstance(candidate, bool):
            text = str(candidate).strip()
            if text:
                return text
    return None


def extract_error_codes(code: str | None, res: dict, body: dict) -> set[str]:
    codes: set[str] = set()
    ev = res.get("evidence") if isinstance(res.get("evidence"), dict) else {}
    for candidate in (
        code,
        res.get("model_error_code"),
        res.get("operation_exception_code"),
        ev.get("model_error_code"),
        ev.get("operation_exception_code"),
        (body.get("error") or {}).get("code") if isinstance(body.get("error"), dict) else None,
    ):
        if isinstance(candidate, str) and candidate:
            codes.add(candidate)
    return codes


def _extract_failure_diagnostics(res, record, err_obj) -> dict:
    diag = {}
    if isinstance(err_obj, dict):
        if err_obj.get("message"):
            diag["error_message"] = err_obj.get("message")
        if err_obj.get("details") is not None:
            diag["error_details"] = err_obj.get("details")
    for src in (res, record):
        if not isinstance(src, dict):
            continue
        for key in (
            "model_error_code",
            "operation_exception_code",
            "details",
            "evidence",
            "failure_evidence",
            "operation_diagnostics",
        ):
            if key not in diag and src.get(key) is not None:
                diag[key] = src.get(key)
        checks = src.get("checks")
        if "failed_checks" not in diag and isinstance(checks, dict):
            failed = {
                k: v for k, v in checks.items()
                if not (isinstance(v, dict) and v.get("status") == "VERIFIED")
            }
            if failed:
                diag["failed_checks"] = failed
    return diag


def safe_err_summary(label: str, body) -> dict:
    if not isinstance(body, dict):
        return {"label": label, "value": redact_safe(body)}
    record = body.get("operation") if isinstance(body.get("operation"), dict) else body
    res = record.get("result") if isinstance(record.get("result"), dict) else body
    err_obj = body.get("error") or (record.get("error") if isinstance(record, dict) else None)
    err_code = err_obj.get("code") if isinstance(err_obj, dict) else body.get("error_code")
    out = {
        "label": label,
        "operation_id": body.get("operation_id") or (record.get("operation_id") if isinstance(record, dict) else None),
        "state": body.get("state") or (record.get("state") if isinstance(record, dict) else None),
        "error_code": err_code,
        "mutation_state": res.get("mutation_state") if isinstance(res, dict) else None,
        "nx_error_code": extract_nx_error_code(res if isinstance(res, dict) else {}, body),
        "operation_phase": res.get("operation_phase") if isinstance(res, dict) else None,
        "writes_halted": (
            body.get("writes_halted")
            if "writes_halted" in body
            else (res.get("writes_halted") if isinstance(res, dict) else None)
        ),
    }
    out.update(_extract_failure_diagnostics(res, record, err_obj))
    return redact_safe(out)


class RedactingMcpClient(McpClient):
    """McpClient subclass that redacts ownership_id and token-like secrets."""

    def _record(self, event: str, **fields):
        payload = redact_safe({"ts": time.time(), "event": event, **fields})
        self.log.write(json.dumps(payload, ensure_ascii=False) + "\n")
        self.log.flush()

    def _send(self, payload: dict) -> dict:
        try:
            return super()._send(payload)
        except Exception as exc:
            raise RuntimeError(redact_safe(str(exc))) from None

    def call(self, name: str, arguments: dict) -> tuple[bool, dict]:
        try:
            return super().call(name, arguments)
        except Exception as exc:
            raise RuntimeError(redact_safe(str(exc))) from None


def wait_op(client: McpClient, oid: str, timeout_s: float = 60.0, interval_s: float = 0.25) -> dict:
    deadline = time.monotonic() + max(5.0, float(timeout_s))
    while time.monotonic() < deadline:
        is_err, body = client.call("nx_get_operation", {"operation_id": oid})
        if is_err:
            return body
        if body.get("state") not in {"QUEUED", "RUNNING"}:
            return body
        time.sleep(interval_s)
    raise RuntimeError(f"Timed out waiting for operation {oid}")


def resolve_mcp_json(args: argparse.Namespace) -> Path:
    if args.mcp_json:
        return Path(args.mcp_json)
    if args.install_root:
        return (
            Path(args.install_root)
            / "app"
            / "codex-marketplace"
            / "plugins"
            / "nx-sketch-mcp"
            / "mcp.json"
        )
    raise ValueError("Either --mcp-json or --install-root must be provided")


_TOPO_JID_TRIPLE_RE = re.compile(
    r"\(([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?[0-9]+)?),"
    r"([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?[0-9]+)?),"
    r"([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?[0-9]+)?)\)"
)


def _normalize_topo_jid(text: str) -> str:
    if "{" not in text or "}" not in text:
        return text
    open_idx = text.find("{")
    close_idx = text.rfind("}")
    if close_idx <= open_idx:
        return text
    inner = text[open_idx + 1 : close_idx]

    def _round_triple(match: re.Match) -> str:
        vals = [round(float(match.group(i)), 5) for i in (1, 2, 3)]
        vals = [0.0 if v == 0.0 else v for v in vals]
        return f"({vals[0]:.5f},{vals[1]:.5f},{vals[2]:.5f})"

    return text[: open_idx + 1] + _TOPO_JID_TRIPLE_RE.sub(_round_triple, inner) + text[close_idx:]


def strip_session_tags(value):
    if isinstance(value, dict):
        out = {k: strip_session_tags(v) for k, v in value.items() if k != "tag"}
        if isinstance(out.get("faces"), list) and "is_solid" in out:
            out["faces"] = sorted(
                out["faces"],
                key=lambda f: (
                    str(f.get("journal_id", "")),
                    str(f.get("face_type", "")),
                )
                if isinstance(f, dict)
                else ("", ""),
            )
        if isinstance(out.get("edges"), list) and "is_solid" in out:
            out["edges"] = sorted(
                out["edges"],
                key=lambda e: (
                    str(e.get("journal_id", "")),
                    str(e.get("edge_type", "")),
                )
                if isinstance(e, dict)
                else ("", ""),
            )
        if isinstance(out.get("edge_ids"), list) and "is_solid" in out:
            out["edge_ids"] = sorted(str(eid) for eid in out["edge_ids"])
        return out
    if isinstance(value, list):
        return [strip_session_tags(item) for item in value]
    if isinstance(value, str) and (value.startswith("FACE ") or value.startswith("EDGE ")):
        return _normalize_topo_jid(value)
    return value


def body_by_id(part_snap: dict, body_jid: str) -> dict:
    hits = [b for b in part_snap["bodies"] if b.get("journal_id") == body_jid]
    assert len(hits) == 1, (body_jid, [b.get("journal_id") for b in part_snap["bodies"]])
    return hits[0]


def live_edge_tag(part_snap: dict, body_jid: str, edge_jid: str) -> str:
    body = body_by_id(part_snap, body_jid)
    hits = [
        e.get("tag")
        for e in (body.get("edges") or [])
        if isinstance(e, dict) and e.get("journal_id") == edge_jid
    ]
    assert len(hits) == 1 and isinstance(hits[0], str) and hits[0].strip(), (
        body_jid,
        edge_jid,
        redact_safe(body.get("edges")),
    )
    return hits[0]


def body_bbox(rec: dict) -> list[float]:
    raw = rec.get("bbox_mm")
    if raw is None:
        raw = rec.get("wcs_box_enclosure_absolute_mm")
    assert isinstance(raw, list) and len(raw) == 6, redact_safe(rec)
    return [float(x) for x in raw]


def assert_bbox_close(actual, expected: list[float], label: str, tol: float = 1e-2) -> None:
    assert isinstance(actual, list) and len(actual) == 6, (label, actual)
    for idx, (a, e) in enumerate(zip(actual, expected)):
        assert abs(float(a) - float(e)) <= tol, (label, idx, actual, expected)


def assert_vol_close(actual, expected: float, label: str, tol: float | None = None) -> None:
    assert actual is not None and not isinstance(actual, bool), (label, actual)
    val = float(actual)
    limit = tol if tol is not None else max(0.05, abs(expected) * 1e-4)
    assert math.isfinite(val) and abs(val - expected) <= limit, (label, val, expected, limit)


def assert_checks_verified(
    checks: dict,
    label: str,
    required: tuple[str, ...] = CORE_CHAMFER_CHECKS,
) -> dict[str, str]:
    assert isinstance(checks, dict) and checks, (label, redact_safe(checks))
    statuses: dict[str, str] = {}
    for name in required:
        item = checks.get(name)
        assert isinstance(item, dict) and item.get("status") == "VERIFIED", (label, name, redact_safe(item))
    for name, item in checks.items():
        assert isinstance(item, dict) and item.get("status") == "VERIFIED", (label, name, redact_safe(item))
        statuses[name] = item["status"]
    return statuses


def ver_evidence(ver_res: dict) -> dict:
    ev = ver_res.get("evidence")
    return ev if isinstance(ev, dict) else ver_res


def assert_bystander_preserved(part_snap: dict, bystander_id: str, label: str) -> None:
    b = body_by_id(part_snap, bystander_id)
    assert b["is_solid"] is True, (label, b.get("journal_id"), b.get("is_solid"))
    assert_vol_close(b["volume_mm3"], 11250.0, f"{label}-bystander-vol", tol=0.05)
    assert_bbox_close(body_bbox(b), [0.0, 1200.0, 0.0, 30.0, 1225.0, 15.0], f"{label}-bystander-bbox", tol=1e-3)
    assert len(b.get("faces") or []) == 6, (label, len(b.get("faces") or []))
    assert len(b.get("edges") or []) == 12, (label, len(b.get("edges") or []))


def assert_part_state_restored(before: dict, after: dict, label: str) -> None:
    assert len(before["bodies"]) == len(after["bodies"]), (label, len(before["bodies"]), len(after["bodies"]))
    assert _num_close(
        strip_session_tags(before["bodies"]),
        strip_session_tags(after["bodies"]),
        1e-4,
    ), (label, "bodies differ after rollback")
    assert len(before["features"]) == len(after["features"]), (
        label,
        len(before["features"]),
        len(after["features"]),
    )
    assert _num_close(
        strip_session_tags(before["features"]),
        strip_session_tags(after["features"]),
        1e-6,
    ), (label, "features differ after rollback")
    assert len(before["expressions"]) == len(after["expressions"]), (
        label,
        len(before["expressions"]),
        len(after["expressions"]),
    )
    assert _num_close(
        strip_session_tags(before["expressions"]),
        strip_session_tags(after["expressions"]),
        1e-6,
    ), (label, "expressions differ after rollback")
    assert len(before["sketches"]) == len(after["sketches"]), (
        label,
        len(before["sketches"]),
        len(after["sketches"]),
    )
    assert _num_close(
        strip_session_tags(before["sketches"]),
        strip_session_tags(after["sketches"]),
        1e-6,
    ), (label, "sketches differ after rollback")
    assert before.get("curve_ids") == after.get("curve_ids"), (
        label,
        "curve_ids differ after rollback",
        len(before.get("curve_ids") or []),
        len(after.get("curve_ids") or []),
    )
    before_mod = (before.get("read_effects") or {}).get("is_modified_after_read")
    after_mod = (after.get("read_effects") or {}).get("is_modified_after_read")
    assert before_mod == after_mod, (label, "is_modified differs after rollback", before_mod, after_mod)


def assert_chamfer_result(
    exec_res: dict,
    ver_res: dict,
    *,
    mode: str,
    target_body_id: str,
    edge_id: str,
    reference_axis: str,
    expected_second_axis: str,
    distance_mm: float,
    expected_second_offset_mm: float,
    expected_offset_j_mm: float,
    expected_offset_k_mm: float,
    expected_volume_mm3: float,
    angle_deg: float | None = None,
    expected_edge_tag: str | None = None,
    label: str,
) -> tuple[str, float]:
    fid = exec_res.get("feature_id")
    assert isinstance(fid, str) and fid.strip(), (label, fid)
    assert exec_res.get("kind") == "create_chamfer", (label, exec_res.get("kind"))
    assert exec_res.get("target_body_id") == target_body_id, (label, exec_res.get("target_body_id"))
    assert list(exec_res.get("edge_ids") or []) == [edge_id], (label, exec_res.get("edge_ids"), edge_id)
    assert exec_res.get("mode") == mode, (label, exec_res.get("mode"))
    assert exec_res.get("reference_axis") == reference_axis, (label, exec_res.get("reference_axis"))
    assert exec_res.get("second_axis") == expected_second_axis, (label, exec_res.get("second_axis"))
    assert abs(float(exec_res["distance_mm"]) - distance_mm) <= 1e-6, (label, exec_res.get("distance_mm"))
    assert abs(float(exec_res["second_offset_mm"]) - expected_second_offset_mm) <= 1e-5, (
        label,
        exec_res.get("second_offset_mm"),
        expected_second_offset_mm,
    )
    assert abs(float(exec_res["offset_j_mm"]) - expected_offset_j_mm) <= 1e-5, (
        label,
        exec_res.get("offset_j_mm"),
        expected_offset_j_mm,
    )
    assert abs(float(exec_res["offset_k_mm"]) - expected_offset_k_mm) <= 1e-5, (
        label,
        exec_res.get("offset_k_mm"),
        expected_offset_k_mm,
    )
    assert exec_res.get("body_id") == target_body_id, (label, exec_res.get("body_id"))
    assert list(exec_res.get("body_ids") or []) == [target_body_id], (label, exec_res.get("body_ids"))

    bodies = list(exec_res.get("bodies") or [])
    assert len(bodies) == 1 and bodies[0].get("is_solid") is True, (label, redact_safe(bodies))
    vol = float(bodies[0]["volume_mm3"])
    assert_vol_close(vol, expected_volume_mm3, f"{label}-exec-vol")

    body_effect = exec_res.get("body_effect") or {}
    assert body_effect.get("status") == "VERIFIED", (label, redact_safe(body_effect))
    assert_vol_close(body_effect.get("expected_volume_mm3"), expected_volume_mm3, f"{label}-effect-expected-vol")
    assert_vol_close(body_effect.get("actual_volume_mm3"), expected_volume_mm3, f"{label}-effect-actual-vol")

    cov = exec_res.get("coverage") or {}
    assert cov.get("status") == "VERIFIED", (label, redact_safe(cov))

    pres = exec_res.get("model_preservation") or {}
    assert pres.get("status") == "VERIFIED", (label, redact_safe(pres))

    expected_option = {
        "equal_distance": "SymmetricOffsets",
        "two_distances": "TwoOffsets",
        "distance_angle": "OffsetAndAngle",
    }[mode]
    native_def = exec_res.get("native_definition") or {}
    assert native_def.get("feature_id") == fid, (label, redact_safe(native_def))
    assert native_def.get("option") == expected_option, (label, redact_safe(native_def))
    assert native_def.get("method") == "EdgesAlongFaces", (label, redact_safe(native_def))
    assert native_def.get("all_instances") is False, (label, redact_safe(native_def))
    native_edge_ids = list(native_def.get("edge_ids") or [])
    assert len(native_edge_ids) == 1 and native_edge_ids[0] in (edge_id, edge_id.split(" {", 1)[0]), (
        label,
        redact_safe(native_def),
        edge_id,
    )
    native_edge_tags = native_def.get("edge_tags")
    rule_edge_tags = native_def.get("rule_edge_tags")
    assert (
        isinstance(native_edge_tags, list)
        and len(native_edge_tags) == 1
        and isinstance(native_edge_tags[0], str)
        and bool(native_edge_tags[0].strip())
        and native_edge_tags == rule_edge_tags
    ), (label, redact_safe(native_def))
    if expected_edge_tag is not None:
        assert native_edge_tags[0] == expected_edge_tag, (
            label,
            native_edge_tags,
            expected_edge_tag,
            redact_safe(native_def),
        )
    assert abs(float((native_def.get("first_offset") or {})["value"]) - distance_mm) <= 1e-6, (
        label,
        redact_safe(native_def),
    )
    assert abs(float((native_def.get("second_offset") or {})["value"]) - expected_second_offset_mm) <= 1e-5, (
        label,
        redact_safe(native_def),
    )
    if angle_deg is not None:
        assert abs(float((native_def.get("angle") or {})["value"]) - angle_deg) <= 1e-5, (
            label,
            redact_safe(native_def),
        )

    assert isinstance(exec_res.get("direction_corrected"), bool), (label, exec_res.get("direction_corrected"))
    assert exec_res.get("reverse_before") is False, (label, exec_res.get("reverse_before"))
    assert exec_res.get("reverse_after") is exec_res["direction_corrected"], (
        label,
        exec_res.get("reverse_after"),
        exec_res["direction_corrected"],
    )
    assert native_def.get("reverse_offsets") is exec_res["reverse_after"], (
        label,
        native_def.get("reverse_offsets"),
        exec_res.get("reverse_after"),
    )
    assert exec_res.get("correction_count") == (1 if exec_res["direction_corrected"] else 0), (
        label,
        exec_res.get("correction_count"),
    )
    if exec_res["direction_corrected"]:
        assert exec_res.get("pre_correction_geometry") is not None, (label, "missing pre_correction_geometry")
        assert exec_res.get("pre_correction_definition") is not None, (label, "missing pre_correction_definition")
        assert exec_res.get("swapped_pre_correction_coverage") is not None, (
            label,
            "missing swapped_pre_correction_coverage",
        )
    else:
        assert exec_res.get("pre_correction_geometry") is None, (label, "unexpected pre_correction_geometry")
        assert exec_res.get("pre_correction_definition") is None, (label, "unexpected pre_correction_definition")
        assert exec_res.get("swapped_pre_correction_coverage") is None, (
            label,
            "unexpected swapped_pre_correction_coverage",
        )

    rg_bodies = (exec_res.get("result_geometry") or {}).get("bodies") or []
    assert len(rg_bodies) == 1, (label, len(rg_bodies))
    assert rg_bodies[0].get("consistency_fault_count") == 0, (label, redact_safe(rg_bodies[0]))

    ver_ev = ver_evidence(ver_res)
    assert ver_ev.get("feature_id") == fid, (label, redact_safe(ver_ev))
    ver_bodies = list(ver_ev.get("bodies") or [])
    if ver_bodies:
        assert len(ver_bodies) == 1, (label, len(ver_bodies))
        assert_vol_close(ver_bodies[0]["volume_mm3"], expected_volume_mm3, f"{label}-ver-vol")
    assert ver_ev.get("correction_count") == exec_res["correction_count"], (label, redact_safe(ver_ev))
    assert ver_ev.get("reverse_before") is exec_res["reverse_before"], (label, redact_safe(ver_ev))
    assert ver_ev.get("reverse_after") is exec_res["reverse_after"], (label, redact_safe(ver_ev))
    if exec_res["direction_corrected"]:
        assert ver_ev.get("pre_correction_geometry") is not None, (label, "ver missing pre_correction_geometry")
        assert ver_ev.get("pre_correction_definition") is not None, (label, "ver missing pre_correction_definition")
        assert ver_ev.get("swapped_pre_correction_coverage") is not None, (
            label,
            "ver missing swapped_pre_correction_coverage",
        )

    return fid, vol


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
        raise RuntimeError("T36 acceptance requires Python assertions enabled")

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
            save_path = Path(args.output_dir) / "T36-Chamfer-final.prt"
        else:
            raise ValueError("--output-dir or --save-part is required unless --bootstrap-only is specified")
        postreopen_save_path = save_path.with_name(f"{save_path.stem}-postreopen{save_path.suffix}")
        assert not save_path.exists(), f"save-part already exists: {save_path}"
        assert not postreopen_save_path.exists(), f"postreopen save-part already exists: {postreopen_save_path}"

    reg = json.loads(mcp_json_path.read_text(encoding="utf-8-sig"))["mcpServers"]["nx-sketch-mcp"]
    client = RedactingMcpClient([reg["command"], *reg["args"]], events_path)
    summary: dict = {
        "pid": args.pid,
        "session_epoch": args.session_epoch,
        "cases": [],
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
        failure: str | None = None,
        allow_any_failure: bool = False,
        on_completed=None,
        **fields,
    ):
        oid = f"v5p4t36-{label}-{uuid.uuid4().hex[:12]}"
        summary["in_flight"] = oid
        err, body = client.call(name, dict(creds, operation_id=oid, **fields))
        if body.get("state") in {"QUEUED", "RUNNING"}:
            body = wait_op(client, oid, timeout_s=args.timeout)
        record = body.get("operation") or body
        res = record.get("result") or {}
        if on_completed is not None:
            on_completed(res)
        code = (body.get("error") or record.get("error") or {}).get("code")
        expect_fail = failure is not None or allow_any_failure
        if (
            body.get("outcome_unknown")
            or body.get("state") in {"UNKNOWN", "UNKNOWN_FROZEN"}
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
            if failure is not None:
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
        required_checks: tuple[str, ...] = CORE_CHAMFER_CHECKS,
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

    def apply_chamfer(
        label: str,
        *,
        revision_id: str,
        target_body_id: str,
        edge_id: str,
        mode: str,
        reference_axis: str,
        distance_mm: float,
        second_distance_mm: float | None = None,
        angle_deg: float | None = None,
    ) -> dict:
        extra: dict = {}
        if second_distance_mm is not None:
            extra["second_distance_mm"] = second_distance_mm
        if angle_deg is not None:
            extra["angle_deg"] = angle_deg
        prep_oid, prep_res, _, _ = operation(
            "nx_prepare_chamfer",
            f"{label}-prep",
            revision_id=revision_id,
            target_body_id=target_body_id,
            edge_ids=[edge_id],
            mode=mode,
            reference_axis=reference_axis,
            distance_mm=distance_mm,
            **extra,
        )
        plan_view = prep_res.get("plan") or prep_res
        plan_id = plan_view.get("plan_id") or prep_res["plan_id"]
        run = execute_and_verify(label, plan_id, revision_id, required_checks=CORE_CHAMFER_CHECKS)
        run["prepare_op"] = prep_oid
        run["plan_view"] = plan_view
        return run

    def assert_capabilities_t36(caps: dict, expected_owner: str, expected_write: bool) -> None:
        assert caps["ownership_state"] == expected_owner, caps["ownership_state"]
        assert caps["model_adapter_scope"] == "ug11_direct", redact_safe(caps)
        assert caps["model_write_enabled"] is expected_write, redact_safe(caps)
        assert caps["model_chamfer_adapter_available"] is True, redact_safe(caps)
        assert caps["model_chamfer_write_enabled"] is expected_write, redact_safe(caps)
        assert "operation.prepare_chamfer" in caps["available_operations"], redact_safe(caps["available_operations"])
        native = caps.get("model_native_geometry_support") or {}
        assert "operation.prepare_chamfer" in (native.get("prepare_operations") or []), redact_safe(native)
        chamfer_cap = native.get("chamfer") or {}
        assert (chamfer_cap.get("prepare_operation") or chamfer_cap.get("operation")) == "operation.prepare_chamfer", (
            redact_safe(chamfer_cap)
        )
        assert chamfer_cap.get("adapter_available") is True, redact_safe(chamfer_cap)
        assert chamfer_cap.get("write_enabled") is expected_write, redact_safe(chamfer_cap)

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
        assert isinstance(fixture.get("build"), str) and fixture["build"].strip(), fixture.get("build")
        assert fixture["modified_after_save"] is False

        def b_id(key: str) -> str:
            return fixture["bodies"][key]["body_journal_id"]

        def edge_id(body_key: str, edge_key: str) -> str:
            return fixture["bodies"][body_key]["edges"][edge_key]

        def sk_id(key: str) -> str:
            return fixture["sketches"][key]["sketch_journal_id"]

        bystander_id = b_id("box_bystander")
        m4_safe_body_id = b_id("box_m4_safe")
        m4_safe_sk_id = sk_id("sk_m4_safe")
        m4_target_body_id = b_id("box_m4_target")
        m4_target_sk_id = sk_id("sk_m4_target")

        def assert_m4_safe_preserved(part_snap: dict, label: str) -> None:
            safe_b = body_by_id(part_snap, m4_safe_body_id)
            assert safe_b["is_solid"] is True, (label, safe_b.get("is_solid"))
            assert_vol_close(safe_b["volume_mm3"], 24000.0, f"{label}-m4-safe-vol", tol=0.05)
            assert_bbox_close(body_bbox(safe_b), [100.0, 800.0, 0.0, 140.0, 830.0, 20.0], f"{label}-m4-safe-bbox", tol=1e-3)
            assert len(safe_b.get("faces") or []) == 6, (label, len(safe_b.get("faces") or []))
            assert len(safe_b.get("edges") or []) == 12, (label, len(safe_b.get("edges") or []))
            sk = inspect_sk(m4_safe_sk_id)
            sup = sk.get("support_association") or {}
            assert sup.get("support_kind") == "FACE_SELECTOR", (label, redact_safe(sup))
            assert sup.get("native") is True, (label, redact_safe(sup))
            assert sup.get("selector_unique") is True, (label, redact_safe(sup))
            assert sup.get("current_face_matches") is True, (label, redact_safe(sup))
            assert sup.get("in_face_domain") is True, (label, redact_safe(sup))
            assert sup.get("support_body_id") == m4_safe_body_id, (label, redact_safe(sup))

        # === Group 1: Clean read, capabilities & takeover ===
        st_pre = read("nx_bridge_status")
        assert st_pre["pid"] == args.pid and st_pre["session_epoch"] == args.session_epoch
        assert st_pre["ownership_state"] == "HUMAN_OWNED"
        assert st_pre["writes_halted"] is False
        assert st_pre["model_adapter_scope"] == "ug11_direct"
        assert st_pre["model_chamfer_adapter_available"] is True
        assert st_pre["model_chamfer_write_enabled"] is False
        summary["model_adapter_scope"] = st_pre["model_adapter_scope"]

        caps_pre = read("nx_get_capabilities")
        assert_capabilities_t36(caps_pre, "HUMAN_OWNED", False)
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
        assert st_post["model_chamfer_adapter_available"] is True
        assert st_post["model_chamfer_write_enabled"] is True
        caps_post = read("nx_get_capabilities")
        assert_capabilities_t36(caps_post, "AI_OWNED", True)
        assert caps_post["model_save_copy_enabled"] is True

        part0 = read("nx_inspect_part", **creds)
        assert part0["read_effects"]["is_modified_before_read"] is False
        assert part0["read_effects"]["is_modified_after_read"] is False
        initial_revision = part0["revision_id"]
        revision = initial_revision

        assert len(part0["bodies"]) == len(fixture["bodies"]) == 12, len(part0["bodies"])
        for b_key, b_rec in fixture["bodies"].items():
            live_b = body_by_id(part0, b_rec["body_journal_id"])
            assert live_b["is_solid"] is b_rec["is_solid"], (b_key, live_b.get("is_solid"), b_rec["is_solid"])
            if b_rec["is_solid"]:
                assert_vol_close(live_b["volume_mm3"], float(b_rec["expected_volume_mm3"]), f"g1-{b_key}-vol", tol=0.05)
            else:
                assert live_b.get("volume_mm3") is None, (b_key, live_b.get("volume_mm3"))
            assert_bbox_close(live_b.get("bbox_mm"), b_rec["bbox_mm"], f"g1-{b_key}-bbox", tol=1e-3)
            if not b_rec.get("is_axis_aligned"):
                assert_bbox_close(
                    live_b.get("wcs_box_enclosure_absolute_mm"),
                    b_rec["wcs_box_enclosure_absolute_mm"],
                    f"g1-{b_key}-enclosure",
                    tol=1e-3,
                )

        m4_tgt0 = inspect_sk(m4_target_sk_id).get("support_association") or {}
        assert m4_tgt0.get("support_kind") == "FACE_SELECTOR", redact_safe(m4_tgt0)
        assert m4_tgt0.get("native") is True, redact_safe(m4_tgt0)
        assert m4_tgt0.get("selector_unique") is True, redact_safe(m4_tgt0)
        assert m4_tgt0.get("current_face_matches") is True, redact_safe(m4_tgt0)
        assert m4_tgt0.get("in_face_domain") is True, redact_safe(m4_tgt0)
        assert m4_tgt0.get("support_body_id") == m4_target_body_id, redact_safe(m4_tgt0)
        assert_m4_safe_preserved(part0, "g1")
        assert_bystander_preserved(part0, bystander_id, "g1")

        summary["cases"].append({
            "case": "1a-clean-read-and-capabilities",
            "initial_revision": initial_revision,
            "body_count": len(part0["bodies"]),
            "status": "PASS",
        })

        # === Group 2: Deterministic rejections (non-halting, clean part preserved) ===
        g2a_cases = [
            ("sheet-body", "UNSUPPORTED_BODY", {
                "target_body_id": b_id("sheet_body"),
                "edge_ids": [edge_id("sheet_body", "any_edge")],
                "mode": "equal_distance",
                "reference_axis": "y",
                "distance_mm": 2.0,
            }),
            ("cylinder-body", "UNSUPPORTED_EDGE_BLEND_GEOMETRY", {
                "target_body_id": b_id("cyl_body"),
                "edge_ids": [edge_id("cyl_body", "any_edge")],
                "mode": "equal_distance",
                "reference_axis": "y",
                "distance_mm": 2.0,
            }),
            ("rotated-box", "UNSUPPORTED_EDGE_BLEND_GEOMETRY", {
                "target_body_id": b_id("rotated_box"),
                "edge_ids": [edge_id("rotated_box", "any_edge")],
                "mode": "equal_distance",
                "reference_axis": "y",
                "distance_mm": 2.0,
            }),
        ]
        g2a_results = []
        for tag, exp_code, payload in g2a_cases:
            rej_oid, rej_code, _, _, _ = operation(
                "nx_prepare_chamfer", f"g2a-{tag}", failure=exp_code, revision_id=revision, **payload
            )
            st_now = read("nx_bridge_status")
            assert st_now["writes_halted"] is False and st_now["model_chamfer_write_enabled"] is True
            snap_now = read("nx_inspect_part", **creds)
            assert snap_now["revision_id"] == revision
            assert snap_now["read_effects"]["is_modified_before_read"] is False
            assert snap_now["read_effects"]["is_modified_after_read"] is False
            g2a_results.append({"case": tag, "operation_id": rej_oid, "code": rej_code})

        summary["cases"].append({
            "case": "2a-reject-sheet-cylinder-rotated",
            "rejections": g2a_results,
            "status": "PASS",
        })

        stale_rev_probe = "stale-rev-0" if revision != "stale-rev-0" else "stale-rev-1"
        g2b_cases = [
            ("axis-parallel-to-edge", "INVALID_REQUEST", revision, {
                "target_body_id": b_id("box_equal"),
                "edge_ids": [edge_id("box_equal", "x_top_front")],
                "mode": "equal_distance",
                "reference_axis": "x",
                "distance_mm": 3.0,
            }),
            ("oversized-offset", "UNSUPPORTED_EDGE_BLEND_GEOMETRY", revision, {
                "target_body_id": b_id("box_equal"),
                "edge_ids": [edge_id("box_equal", "x_top_front")],
                "mode": "equal_distance",
                "reference_axis": "y",
                "distance_mm": 10.0,
            }),
            ("foreign-edge", "UNSUPPORTED_EDGE_BLEND_GEOMETRY", revision, {
                "target_body_id": b_id("box_equal"),
                "edge_ids": [edge_id("box_two_a", "x_top_front")],
                "mode": "equal_distance",
                "reference_axis": "y",
                "distance_mm": 3.0,
            }),
            ("stale-revision", "STALE_REVISION", stale_rev_probe, {
                "target_body_id": b_id("box_equal"),
                "edge_ids": [edge_id("box_equal", "x_top_front")],
                "mode": "equal_distance",
                "reference_axis": "y",
                "distance_mm": 3.0,
            }),
        ]
        g2b_results = []
        for tag, exp_code, req_rev, payload in g2b_cases:
            rej_oid, rej_code, _, _, _ = operation(
                "nx_prepare_chamfer", f"g2b-{tag}", failure=exp_code, revision_id=req_rev, **payload
            )
            st_now = read("nx_bridge_status")
            assert st_now["writes_halted"] is False and st_now["model_chamfer_write_enabled"] is True
            snap_now = read("nx_inspect_part", **creds)
            assert snap_now["revision_id"] == revision
            assert snap_now["read_effects"]["is_modified_before_read"] is False
            assert snap_now["read_effects"]["is_modified_after_read"] is False
            g2b_results.append({"case": tag, "operation_id": rej_oid, "code": rej_code})

        summary["cases"].append({
            "case": "2b-reject-axis-oversize-foreign-stale",
            "rejections": g2b_results,
            "status": "PASS",
        })

        # === Group 3: Clean preview & M4-triggered verified rollback + sibling STALE_PLAN ===
        g3a_prep_oid, g3a_prep_res, _, _ = operation(
            "nx_prepare_chamfer",
            "g3a-preview-box-equal",
            revision_id=revision,
            target_body_id=b_id("box_equal"),
            edge_ids=[edge_id("box_equal", "x_top_front")],
            mode="equal_distance",
            reference_axis="y",
            distance_mm=3.0,
        )
        g3a_plan = g3a_prep_res.get("plan") or g3a_prep_res
        assert g3a_plan.get("kind") == "create_chamfer", redact_safe(g3a_plan)
        assert g3a_plan.get("revision_id") == revision, redact_safe(g3a_plan)
        assert g3a_plan.get("target_body_id") == b_id("box_equal"), redact_safe(g3a_plan)
        assert list(g3a_plan.get("edge_ids") or []) == [edge_id("box_equal", "x_top_front")], redact_safe(g3a_plan)
        assert g3a_plan.get("mode") == "equal_distance", redact_safe(g3a_plan)
        assert g3a_plan.get("reference_axis") == "y", redact_safe(g3a_plan)
        assert g3a_plan.get("second_axis") == "z", redact_safe(g3a_plan)
        assert abs(float(g3a_plan["distance_mm"]) - 3.0) <= 1e-6, redact_safe(g3a_plan)
        assert abs(float(g3a_plan["second_offset_mm"]) - 3.0) <= 1e-6, redact_safe(g3a_plan)
        assert abs(float(g3a_plan["offset_j_mm"]) - 3.0) <= 1e-6, redact_safe(g3a_plan)
        assert abs(float(g3a_plan["offset_k_mm"]) - 3.0) <= 1e-6, redact_safe(g3a_plan)

        part_after_g3a = read("nx_inspect_part", **creds)
        assert part_after_g3a["revision_id"] == revision
        assert part_after_g3a["read_effects"]["is_modified_before_read"] is False
        assert part_after_g3a["read_effects"]["is_modified_after_read"] is False
        summary["cases"].append({
            "case": "3a-prepare-preview-clean",
            "preview_op": g3a_prep_oid,
            "plan_id": g3a_plan.get("plan_id") or g3a_prep_res["plan_id"],
            "revision_id": revision,
            "status": "PASS",
        })

        # 3b: Prepare sibling plan on box_rollback + M4-violating chamfer on box_m4_target
        pre_3b_rev = revision
        sib_prep_oid, sib_prep_res, _, _ = operation(
            "nx_prepare_chamfer",
            "g3b-sibling-box-rollback",
            revision_id=pre_3b_rev,
            target_body_id=b_id("box_rollback"),
            edge_ids=[edge_id("box_rollback", "x_top_front")],
            mode="equal_distance",
            reference_axis="y",
            distance_mm=3.0,
        )
        sib_plan_id = (sib_prep_res.get("plan") or sib_prep_res).get("plan_id") or sib_prep_res["plan_id"]

        m4_rb_p_oid, m4_rb_p_res, _, _ = operation(
            "nx_prepare_chamfer",
            "g3b-m4-rollback-prep",
            revision_id=pre_3b_rev,
            target_body_id=m4_target_body_id,
            edge_ids=[edge_id("box_m4_target", "x_top_front")],
            mode="equal_distance",
            reference_axis="y",
            distance_mm=5.0,
        )
        m4_rb_plan_id = (m4_rb_p_res.get("plan") or m4_rb_p_res).get("plan_id") or m4_rb_p_res["plan_id"]

        m4_rb_e_oid, m4_rb_code, m4_rb_res, m4_rb_body, _ = operation(
            "nx_execute_plan", "g3b-m4-rollback-exec", plan_id=m4_rb_plan_id, allow_any_failure=True
        )
        assert m4_rb_body.get("state") == "FAILED", safe_err_summary("g3b-m4-rollback", m4_rb_body)
        assert m4_rb_res.get("mutation_state") == "ROLLED_BACK", safe_err_summary("g3b-m4-rollback", m4_rb_res)
        assert m4_rb_code in {"M3_OPERATION_ROLLED_BACK", "M4_OPERATION_ROLLED_BACK"}, (
            safe_err_summary("g3b-m4-rollback", m4_rb_res)
        )
        m4_rb_codes = extract_error_codes(m4_rb_code, m4_rb_res, m4_rb_body)
        assert "F17_POSTCONDITION_FAILED" in m4_rb_codes or m4_rb_code in {
            "M3_OPERATION_ROLLED_BACK",
            "M4_OPERATION_ROLLED_BACK",
        }, (m4_rb_codes, safe_err_summary("g3b-m4-rollback", m4_rb_res))

        m4_rb_diag = m4_rb_res.get("operation_diagnostics")
        assert isinstance(m4_rb_diag, dict) and "support_associations" in m4_rb_diag, (
            safe_err_summary("g3b-m4-rollback", m4_rb_res)
        )
        sup_diag = m4_rb_diag["support_associations"]
        if isinstance(sup_diag, dict):
            assert sup_diag.get("status") != "VERIFIED" or sup_diag.get("all_valid") is False, redact_safe(sup_diag)
            items = sup_diag.get("associations")
            if isinstance(items, list):
                assert any(
                    isinstance(it, dict)
                    and it.get("sketch_id") == m4_target_sk_id
                    and it.get("status") != "VERIFIED"
                    for it in items
                ), redact_safe(sup_diag)
        else:
            assert isinstance(sup_diag, list) and sup_diag, redact_safe(sup_diag)
            tgt_hits = [
                it for it in sup_diag
                if isinstance(it, dict) and it.get("sketch_id") == m4_target_sk_id
            ]
            assert len(tgt_hits) == 1 and tgt_hits[0].get("status") != "VERIFIED", redact_safe(sup_diag)

        m4_rb_adv = m4_rb_res.get("rollback_revision_advance") or {}
        assert m4_rb_adv.get("revision_advanced_past_prepared") is True, redact_safe(m4_rb_adv)

        part_after_3b = read("nx_inspect_part", **creds)
        assert int(part_after_3b["revision_id"]) > int(pre_3b_rev), (pre_3b_rev, part_after_3b["revision_id"])
        assert part_after_3b["read_effects"]["is_modified_before_read"] is False
        assert part_after_3b["read_effects"]["is_modified_after_read"] is False
        assert_part_state_restored(part_after_g3a, part_after_3b, "g3b-m4-rollback")
        revision = part_after_3b["revision_id"]

        sib_oid, sib_code, sib_res, sib_body, _ = operation(
            "nx_execute_plan", "g3b-sibling-stale", plan_id=sib_plan_id, failure="STALE_PLAN"
        )
        assert sib_body.get("state") == "FAILED", safe_err_summary("g3b-sibling-stale", sib_body)
        assert sib_res.get("mutation_state") in {None, "UNCHANGED"}, safe_err_summary("g3b-sibling-stale", sib_res)
        st_3b = read("nx_bridge_status")
        assert st_3b["writes_halted"] is False
        assert read("nx_inspect_part", **creds)["revision_id"] == revision
        assert_m4_safe_preserved(part_after_3b, "g3b")
        assert_bystander_preserved(part_after_3b, bystander_id, "g3b")

        summary["cases"].append({
            "case": "3b-m4-rollback-and-sibling-stale",
            "prepare_op": m4_rb_p_oid,
            "execute_op": m4_rb_e_oid,
            "error_code": m4_rb_code,
            "error_codes": sorted(m4_rb_codes),
            "mutation_state": m4_rb_res.get("mutation_state"),
            "revision_before": pre_3b_rev,
            "revision_after": revision,
            "sibling_prepare_op": sib_prep_oid,
            "sibling_stale_op": sib_oid,
            "sibling_stale_code": sib_code,
            "status": "PASS",
        })

        # === Group 4: Equal distance (equal_distance) + second-chamfer rejection ===
        box_equal_id = b_id("box_equal")
        box_equal_edge = edge_id("box_equal", "x_top_front")
        g4a = apply_chamfer(
            "g4a-equal-distance",
            revision_id=revision,
            target_body_id=box_equal_id,
            edge_id=box_equal_edge,
            mode="equal_distance",
            reference_axis="y",
            distance_mm=3.0,
        )
        revision = g4a["revision_id"]
        g4a_fid, g4a_vol = assert_chamfer_result(
            g4a["exec_res"],
            g4a["ver_res"],
            mode="equal_distance",
            target_body_id=box_equal_id,
            edge_id=box_equal_edge,
            reference_axis="y",
            expected_second_axis="z",
            distance_mm=3.0,
            expected_second_offset_mm=3.0,
            expected_offset_j_mm=3.0,
            expected_offset_k_mm=3.0,
            expected_volume_mm3=23820.0,
            expected_edge_tag=live_edge_tag(part_after_3b, box_equal_id, box_equal_edge),
            label="g4a-equal-distance",
        )
        assert g4a["exec_res"]["direction_corrected"] is False
        assert g4a["exec_res"]["native_definition"]["option"] == "SymmetricOffsets"

        p_g4a = read("nx_inspect_part", **creds)
        live_box_equal = body_by_id(p_g4a, box_equal_id)
        assert_vol_close(live_box_equal["volume_mm3"], 23820.0, "g4a-live-vol")
        assert_bbox_close(body_bbox(live_box_equal), [0.0, 0.0, 0.0, 40.0, 30.0, 20.0], "g4a-live-bbox")
        assert len(live_box_equal.get("faces") or []) == 7
        assert len(live_box_equal.get("edges") or []) == 15
        assert_bystander_preserved(p_g4a, bystander_id, "g4a")
        assert_m4_safe_preserved(p_g4a, "g4a")

        summary["cases"].append({
            "case": "4a-equal-distance-apply-verify",
            "prepare_op": g4a["prepare_op"],
            "execute_op": g4a["execute_op"],
            "verify_op": g4a["verify_op"],
            "feature_id": g4a_fid,
            "volume_mm3": g4a_vol,
            "direction_corrected": g4a["exec_res"]["direction_corrected"],
            "checks": g4a["checks"],
            "status": "PASS",
        })

        # 4b: Second chamfer on already-chamfered box_equal must be rejected cleanly
        surviving_edge = sorted(live_box_equal["edge_ids"])[0]
        g4b_oid, g4b_code, _, _, _ = operation(
            "nx_prepare_chamfer",
            "g4b-second-chamfer-reject",
            failure="UNSUPPORTED_EDGE_BLEND_GEOMETRY",
            revision_id=revision,
            target_body_id=box_equal_id,
            edge_ids=[surviving_edge],
            mode="equal_distance",
            reference_axis="y",
            distance_mm=2.0,
        )
        st_4b = read("nx_bridge_status")
        assert st_4b["writes_halted"] is False and st_4b["model_chamfer_write_enabled"] is True
        assert read("nx_inspect_part", **creds)["revision_id"] == revision
        summary["cases"].append({
            "case": "4b-reject-second-chamfer-on-chamfered-box",
            "operation_id": g4b_oid,
            "code": g4b_code,
            "status": "PASS",
        })

        # === Group 5: Two distances (two_distances) covering BOTH non-flipped & flipped directions ===
        box_two_a_id = b_id("box_two_a")
        box_two_a_edge = edge_id("box_two_a", "x_top_front")
        g5a = apply_chamfer(
            "g5a-two-distances-y",
            revision_id=revision,
            target_body_id=box_two_a_id,
            edge_id=box_two_a_edge,
            mode="two_distances",
            reference_axis="y",
            distance_mm=3.0,
            second_distance_mm=7.0,
        )
        revision = g5a["revision_id"]
        g5a_fid, g5a_vol = assert_chamfer_result(
            g5a["exec_res"],
            g5a["ver_res"],
            mode="two_distances",
            target_body_id=box_two_a_id,
            edge_id=box_two_a_edge,
            reference_axis="y",
            expected_second_axis="z",
            distance_mm=3.0,
            expected_second_offset_mm=7.0,
            expected_offset_j_mm=3.0,
            expected_offset_k_mm=7.0,
            expected_volume_mm3=23580.0,
            expected_edge_tag=live_edge_tag(p_g4a, box_two_a_id, box_two_a_edge),
            label="g5a-two-distances-y",
        )
        p_g5a = read("nx_inspect_part", **creds)
        assert_vol_close(body_by_id(p_g5a, box_two_a_id)["volume_mm3"], 23580.0, "g5a-live-vol")
        assert_bystander_preserved(p_g5a, bystander_id, "g5a")
        assert_m4_safe_preserved(p_g5a, "g5a")
        summary["cases"].append({
            "case": "5a-two-distances-axis-y",
            "prepare_op": g5a["prepare_op"],
            "execute_op": g5a["execute_op"],
            "verify_op": g5a["verify_op"],
            "feature_id": g5a_fid,
            "volume_mm3": g5a_vol,
            "direction_corrected": g5a["exec_res"]["direction_corrected"],
            "correction_count": g5a["exec_res"]["correction_count"],
            "reverse_before": g5a["exec_res"]["reverse_before"],
            "reverse_after": g5a["exec_res"]["reverse_after"],
            "checks": g5a["checks"],
            "status": "PASS",
        })

        box_two_b_id = b_id("box_two_b")
        box_two_b_edge = edge_id("box_two_b", "x_top_front")
        g5b = apply_chamfer(
            "g5b-two-distances-z",
            revision_id=revision,
            target_body_id=box_two_b_id,
            edge_id=box_two_b_edge,
            mode="two_distances",
            reference_axis="z",
            distance_mm=3.0,
            second_distance_mm=7.0,
        )
        revision = g5b["revision_id"]
        g5b_fid, g5b_vol = assert_chamfer_result(
            g5b["exec_res"],
            g5b["ver_res"],
            mode="two_distances",
            target_body_id=box_two_b_id,
            edge_id=box_two_b_edge,
            reference_axis="z",
            expected_second_axis="y",
            distance_mm=3.0,
            expected_second_offset_mm=7.0,
            expected_offset_j_mm=7.0,
            expected_offset_k_mm=3.0,
            expected_volume_mm3=23580.0,
            expected_edge_tag=live_edge_tag(p_g5a, box_two_b_id, box_two_b_edge),
            label="g5b-two-distances-z",
        )
        p_g5b = read("nx_inspect_part", **creds)
        assert_vol_close(body_by_id(p_g5b, box_two_b_id)["volume_mm3"], 23580.0, "g5b-live-vol")
        assert_bystander_preserved(p_g5b, bystander_id, "g5b")
        assert_m4_safe_preserved(p_g5b, "g5b")
        summary["cases"].append({
            "case": "5b-two-distances-axis-z",
            "prepare_op": g5b["prepare_op"],
            "execute_op": g5b["execute_op"],
            "verify_op": g5b["verify_op"],
            "feature_id": g5b_fid,
            "volume_mm3": g5b_vol,
            "direction_corrected": g5b["exec_res"]["direction_corrected"],
            "correction_count": g5b["exec_res"]["correction_count"],
            "reverse_before": g5b["exec_res"]["reverse_before"],
            "reverse_after": g5b["exec_res"]["reverse_after"],
            "checks": g5b["checks"],
            "status": "PASS",
        })

        # 5c: Prove exactly one of {5a, 5b} did NOT flip and exactly one DID flip
        two_pair = [g5a["exec_res"], g5b["exec_res"]]
        two_non_flipped = [r for r in two_pair if r["direction_corrected"] is False]
        two_flipped = [r for r in two_pair if r["direction_corrected"] is True]
        assert len(two_non_flipped) == 1 and len(two_flipped) == 1, (
            "Expected exactly one non-flipped and one flipped two_distances chamfer",
            [r.get("direction_corrected") for r in two_pair],
        )
        assert two_non_flipped[0]["correction_count"] == 0
        assert two_non_flipped[0]["reverse_after"] is False
        assert two_flipped[0]["correction_count"] == 1
        assert two_flipped[0]["reverse_before"] is False
        assert two_flipped[0]["reverse_after"] is True
        assert two_flipped[0]["pre_correction_geometry"] is not None
        assert two_flipped[0]["pre_correction_definition"] is not None
        assert two_flipped[0]["swapped_pre_correction_coverage"] is not None
        summary["cases"].append({
            "case": "5c-two-distances-flip-proven",
            "non_corrected_axis": two_non_flipped[0]["reference_axis"],
            "corrected_axis": two_flipped[0]["reference_axis"],
            "status": "PASS",
        })

        # === Group 6: Distance + angle (distance_angle) covering BOTH non-flipped & flipped directions ===
        angle_second_offset = 4.0 * math.tan(math.radians(30.0))
        angle_expected_vol = 24000.0 - 0.5 * 4.0 * angle_second_offset * 40.0

        box_angle_a_id = b_id("box_angle_a")
        box_angle_a_edge = edge_id("box_angle_a", "x_top_front")
        g6a = apply_chamfer(
            "g6a-distance-angle-y",
            revision_id=revision,
            target_body_id=box_angle_a_id,
            edge_id=box_angle_a_edge,
            mode="distance_angle",
            reference_axis="y",
            distance_mm=4.0,
            angle_deg=30.0,
        )
        revision = g6a["revision_id"]
        g6a_fid, g6a_vol = assert_chamfer_result(
            g6a["exec_res"],
            g6a["ver_res"],
            mode="distance_angle",
            target_body_id=box_angle_a_id,
            edge_id=box_angle_a_edge,
            reference_axis="y",
            expected_second_axis="z",
            distance_mm=4.0,
            expected_second_offset_mm=angle_second_offset,
            expected_offset_j_mm=4.0,
            expected_offset_k_mm=angle_second_offset,
            expected_volume_mm3=angle_expected_vol,
            angle_deg=30.0,
            expected_edge_tag=live_edge_tag(p_g5b, box_angle_a_id, box_angle_a_edge),
            label="g6a-distance-angle-y",
        )
        p_g6a = read("nx_inspect_part", **creds)
        assert_vol_close(body_by_id(p_g6a, box_angle_a_id)["volume_mm3"], angle_expected_vol, "g6a-live-vol")
        assert_bystander_preserved(p_g6a, bystander_id, "g6a")
        assert_m4_safe_preserved(p_g6a, "g6a")
        summary["cases"].append({
            "case": "6a-distance-angle-axis-y",
            "prepare_op": g6a["prepare_op"],
            "execute_op": g6a["execute_op"],
            "verify_op": g6a["verify_op"],
            "feature_id": g6a_fid,
            "volume_mm3": g6a_vol,
            "direction_corrected": g6a["exec_res"]["direction_corrected"],
            "correction_count": g6a["exec_res"]["correction_count"],
            "reverse_before": g6a["exec_res"]["reverse_before"],
            "reverse_after": g6a["exec_res"]["reverse_after"],
            "checks": g6a["checks"],
            "status": "PASS",
        })

        box_angle_b_id = b_id("box_angle_b")
        box_angle_b_edge = edge_id("box_angle_b", "x_top_front")
        g6b = apply_chamfer(
            "g6b-distance-angle-z",
            revision_id=revision,
            target_body_id=box_angle_b_id,
            edge_id=box_angle_b_edge,
            mode="distance_angle",
            reference_axis="z",
            distance_mm=4.0,
            angle_deg=30.0,
        )
        revision = g6b["revision_id"]
        g6b_fid, g6b_vol = assert_chamfer_result(
            g6b["exec_res"],
            g6b["ver_res"],
            mode="distance_angle",
            target_body_id=box_angle_b_id,
            edge_id=box_angle_b_edge,
            reference_axis="z",
            expected_second_axis="y",
            distance_mm=4.0,
            expected_second_offset_mm=angle_second_offset,
            expected_offset_j_mm=angle_second_offset,
            expected_offset_k_mm=4.0,
            expected_volume_mm3=angle_expected_vol,
            angle_deg=30.0,
            expected_edge_tag=live_edge_tag(p_g6a, box_angle_b_id, box_angle_b_edge),
            label="g6b-distance-angle-z",
        )
        p_g6b = read("nx_inspect_part", **creds)
        assert_vol_close(body_by_id(p_g6b, box_angle_b_id)["volume_mm3"], angle_expected_vol, "g6b-live-vol")
        assert_bystander_preserved(p_g6b, bystander_id, "g6b")
        assert_m4_safe_preserved(p_g6b, "g6b")
        summary["cases"].append({
            "case": "6b-distance-angle-axis-z",
            "prepare_op": g6b["prepare_op"],
            "execute_op": g6b["execute_op"],
            "verify_op": g6b["verify_op"],
            "feature_id": g6b_fid,
            "volume_mm3": g6b_vol,
            "direction_corrected": g6b["exec_res"]["direction_corrected"],
            "correction_count": g6b["exec_res"]["correction_count"],
            "reverse_before": g6b["exec_res"]["reverse_before"],
            "reverse_after": g6b["exec_res"]["reverse_after"],
            "checks": g6b["checks"],
            "status": "PASS",
        })

        # 6c: Prove exactly one of {6a, 6b} did NOT flip and exactly one DID flip
        angle_pair = [g6a["exec_res"], g6b["exec_res"]]
        angle_non_flipped = [r for r in angle_pair if r["direction_corrected"] is False]
        angle_flipped = [r for r in angle_pair if r["direction_corrected"] is True]
        assert len(angle_non_flipped) == 1 and len(angle_flipped) == 1, (
            "Expected exactly one non-flipped and one flipped distance_angle chamfer",
            [r.get("direction_corrected") for r in angle_pair],
        )
        assert angle_non_flipped[0]["correction_count"] == 0
        assert angle_non_flipped[0]["reverse_after"] is False
        assert angle_flipped[0]["correction_count"] == 1
        assert angle_flipped[0]["reverse_before"] is False
        assert angle_flipped[0]["reverse_after"] is True
        assert angle_flipped[0]["pre_correction_geometry"] is not None
        assert angle_flipped[0]["pre_correction_definition"] is not None
        assert angle_flipped[0]["swapped_pre_correction_coverage"] is not None
        summary["cases"].append({
            "case": "6c-distance-angle-flip-proven",
            "non_corrected_axis": angle_non_flipped[0]["reference_axis"],
            "corrected_axis": angle_flipped[0]["reference_axis"],
            "status": "PASS",
        })

        # === Group 7: 2-round nx_save_copy(reopen=True) + post-reopen T42 upstream regeneration ===
        applied_chamfer_fids = (g4a_fid, g5a_fid, g5b_fid, g6a_fid, g6b_fid)
        part_pre_save1 = read("nx_inspect_part", **creds)

        save_path.parent.mkdir(parents=True, exist_ok=True)
        old_creds1 = dict(creds)
        save1_oid, saved1, _, _ = operation(
            "nx_save_copy",
            "g7a-save-reopen-1",
            target_path=str(save_path),
            reopen=True,
            on_completed=apply_rotated_creds,
        )
        assert saved1["saved"] is True and saved1["reopened"] is True, safe_err_summary("g7a-save-reopen-1", saved1)
        assert isinstance(saved1.get("new_ownership_id"), str) and saved1["new_ownership_id"]
        assert isinstance(saved1.get("new_binding_epoch"), int) and not isinstance(saved1.get("new_binding_epoch"), bool)
        assert creds["ownership_id"] != old_creds1["ownership_id"]
        assert creds["binding_epoch"] > old_creds1["binding_epoch"]
        save1_checks = assert_checks_verified(saved1.get("checks"), "g7a-save-reopen-1", required=SAVE_COPY_CHECKS)

        reopened = read("nx_inspect_part", **creds)
        assert reopened["read_effects"]["is_modified_before_read"] is False
        assert reopened["read_effects"]["is_modified_after_read"] is False
        revision = reopened["revision_id"]
        assert len(reopened["bodies"]) == len(part_pre_save1["bodies"]) == 12
        assert _num_close(
            strip_session_tags(reopened["bodies"]),
            strip_session_tags(part_pre_save1["bodies"]),
            1e-3,
        ), "bodies changed across Round 1 save/reopen"

        reopened_chamfers = {
            f.get("journal_id"): f.get("feature_type")
            for f in reopened["features"]
            if f.get("journal_id") in applied_chamfer_fids
        }
        assert len(reopened_chamfers) == 5, (reopened_chamfers, applied_chamfer_fids)
        for cfid in applied_chamfer_fids:
            assert reopened_chamfers.get(cfid) == "CHAMFER", (cfid, reopened_chamfers)

        assert_vol_close(body_by_id(reopened, box_equal_id)["volume_mm3"], 23820.0, "g7a-reopen-box-equal", tol=0.2)
        assert_vol_close(body_by_id(reopened, box_two_a_id)["volume_mm3"], 23580.0, "g7a-reopen-box-two-a", tol=0.2)
        assert_vol_close(body_by_id(reopened, box_two_b_id)["volume_mm3"], 23580.0, "g7a-reopen-box-two-b", tol=0.2)
        assert_vol_close(body_by_id(reopened, box_angle_a_id)["volume_mm3"], angle_expected_vol, "g7a-reopen-box-angle-a", tol=0.2)
        assert_vol_close(body_by_id(reopened, box_angle_b_id)["volume_mm3"], angle_expected_vol, "g7a-reopen-box-angle-b", tol=0.2)
        assert_bystander_preserved(reopened, bystander_id, "g7a-reopen")
        assert_m4_safe_preserved(reopened, "g7a-reopen")

        reopened_second_read = read("nx_inspect_part", **creds)
        assert reopened_second_read["read_effects"]["is_modified_before_read"] is False
        assert reopened_second_read["read_effects"]["is_modified_after_read"] is False
        assert reopened_second_read["revision_id"] == revision

        summary["cases"].append({
            "case": "7a-save-copy-reopen-round1",
            "save1_op": save1_oid,
            "save1_checks": save1_checks,
            "persisted_chamfer_features": list(applied_chamfer_fids),
            "status": "PASS",
        })

        # 7b: Post-reopen T42 upstream driving-dimension edit on Sketch_Equal width 40 -> 50 mm
        sketch_equal_id = sk_id("sketch_equal")
        sketch_equal_width_cid = fixture["sketches"]["sketch_equal"]["constraints"]["width_dim"]["journal_id"]
        g7b_p_oid, g7b_p_res, _, _ = operation(
            "nx_prepare_operation",
            "g7b-prep-sketch-equal-width-50",
            revision_id=revision,
            sketch_id=sketch_equal_id,
            constraint_id=sketch_equal_width_cid,
            value="50",
            unit="mm",
        )
        g7b_plan_id = (g7b_p_res.get("plan") or {}).get("plan_id") or g7b_p_res["plan_id"]
        g7b_e_oid, g7b_e_res, _, _ = operation(
            "nx_execute_plan", "g7b-exec-sketch-equal-width-50", plan_id=g7b_plan_id
        )
        assert g7b_e_res.get("mutation_state") == "APPLIED", safe_err_summary("g7b-exec", g7b_e_res)
        revision = g7b_e_res["revision_id"]
        g7b_v_oid, g7b_v_res, _, _ = operation(
            "nx_verify_part", "g7b-verify-sketch-equal-width-50", execute_operation_id=g7b_e_oid
        )
        assert g7b_v_res.get("verified") is True, safe_err_summary("g7b-verify", g7b_v_res)
        g7b_checks = assert_checks_verified(
            g7b_v_res.get("checks"), "g7b-verify", required=SAVE_COPY_CHECKS
        )

        pre_save2 = read("nx_inspect_part", **creds)
        box_equal_after_t42 = body_by_id(pre_save2, box_equal_id)
        # 50*30*20 - 0.5*3*3*50 = 30000 - 225 = 29775 mm3
        assert_vol_close(box_equal_after_t42["volume_mm3"], 29775.0, "g7b-regen-box-equal-vol", tol=0.2)
        assert_bbox_close(body_bbox(box_equal_after_t42), [0.0, 0.0, 0.0, 50.0, 30.0, 20.0], "g7b-regen-box-equal-bbox")
        assert len(box_equal_after_t42.get("faces") or []) == 7
        assert len(box_equal_after_t42.get("edges") or []) == 15

        assert_vol_close(body_by_id(pre_save2, box_two_a_id)["volume_mm3"], 23580.0, "g7b-untouched-two-a", tol=0.2)
        assert_vol_close(body_by_id(pre_save2, box_two_b_id)["volume_mm3"], 23580.0, "g7b-untouched-two-b", tol=0.2)
        assert_vol_close(body_by_id(pre_save2, box_angle_a_id)["volume_mm3"], angle_expected_vol, "g7b-untouched-angle-a", tol=0.2)
        assert_vol_close(body_by_id(pre_save2, box_angle_b_id)["volume_mm3"], angle_expected_vol, "g7b-untouched-angle-b", tol=0.2)
        assert_bystander_preserved(pre_save2, bystander_id, "g7b")
        assert_m4_safe_preserved(pre_save2, "g7b")

        summary["cases"].append({
            "case": "7b-post-reopen-t42-upstream-edit",
            "param_prepare_op": g7b_p_oid,
            "param_exec_op": g7b_e_oid,
            "param_verify_op": g7b_v_oid,
            "param_checks": g7b_checks,
            "regenerated_volume_mm3": box_equal_after_t42["volume_mm3"],
            "status": "PASS",
        })

        # 7d: Cross-feature verification: standalone sketch + solid extrude alongside 5 pre-existing CHAMFER features
        g7d_sk_prep_oid, g7d_sk_prep_res, _, _ = operation(
            "nx_prepare_sketch",
            "g7d-prep-sketch",
            revision_id=revision,
            plane="XY",
            origin_mm=[0.0, 0.0, 0.0],
            constraint_mode="legacy_driving",
            geometries=[
                {
                    "id": "cross_rect",
                    "type": "rectangle",
                    "corner_mm": [500.0, 1200.0],
                    "width_mm": 20.0,
                    "height_mm": 20.0,
                },
            ],
        )
        g7d_sk_plan_id = (g7d_sk_prep_res.get("plan") or {}).get("plan_id") or g7d_sk_prep_res["plan_id"]
        g7d_sk = execute_and_verify(
            "g7d-sketch",
            g7d_sk_plan_id,
            revision,
            required_checks=CORE_SKETCH_CHECKS,
        )
        revision = g7d_sk["revision_id"]
        g7d_sketch_id = g7d_sk["exec_res"]["sketch_id"]

        g7d_ext_prep_oid, g7d_ext_prep_res, _, _ = operation(
            "nx_prepare_extrude",
            "g7d-prep-extrude",
            revision_id=revision,
            sketch_id=g7d_sketch_id,
            mode="create",
            direction="positive",
            extent="finite",
            profile_output="solid",
            start_offset_mm=0.0,
            end_offset_mm=15.0,
        )
        g7d_ext_plan_id = (g7d_ext_prep_res.get("plan") or {}).get("plan_id") or g7d_ext_prep_res["plan_id"]
        g7d_ext = execute_and_verify(
            "g7d-extrude",
            g7d_ext_plan_id,
            revision,
            required_checks=CORE_EXTRUDE_CHECKS,
        )
        revision = g7d_ext["revision_id"]
        g7d_ext_exec = g7d_ext["exec_res"]
        assert len(g7d_ext_exec.get("body_ids") or []) == 1, redact_safe(g7d_ext_exec)
        assert len(g7d_ext_exec.get("bodies") or []) == 1 and g7d_ext_exec["bodies"][0]["is_solid"] is True, (
            redact_safe(g7d_ext_exec)
        )
        g7d_ext_body_id = g7d_ext_exec["body_id"]
        g7d_ext_feature_id = g7d_ext_exec["feature_id"]
        assert_vol_close(g7d_ext_exec["volume_mm3"], 6000.0, "g7d-extrude-exec-vol")
        assert_bbox_close(
            g7d_ext_exec["bbox_mm"],
            [500.0, 1200.0, 0.0, 520.0, 1220.0, 15.0],
            "g7d-extrude-exec-bbox",
        )
        assert_vol_close(g7d_ext["ver_ev"]["volume_mm3"], 6000.0, "g7d-extrude-ver-vol")

        post_g7d = read("nx_inspect_part", **creds)
        assert post_g7d["revision_id"] == revision
        g7d_solids = [b for b in post_g7d["bodies"] if b["is_solid"] is True]
        g7d_sheets = [b for b in post_g7d["bodies"] if b["is_solid"] is False]
        assert len(g7d_solids) == 12 and len(g7d_sheets) == 1, (len(g7d_solids), len(g7d_sheets))
        assert len(post_g7d["bodies"]) == len(pre_save2["bodies"]) + 1 == 13

        g7d_features = {f.get("journal_id"): f.get("feature_type") for f in post_g7d["features"]}
        for cfid in applied_chamfer_fids:
            assert g7d_features.get(cfid) == "CHAMFER", (cfid, g7d_features)
        assert g7d_ext_feature_id in g7d_features, (g7d_ext_feature_id, g7d_features)

        g7d_live_ext = body_by_id(post_g7d, g7d_ext_body_id)
        assert g7d_live_ext["is_solid"] is True, redact_safe(g7d_live_ext)
        assert_vol_close(g7d_live_ext["volume_mm3"], 6000.0, "g7d-live-extrude-vol", tol=0.05)
        assert_bbox_close(
            body_bbox(g7d_live_ext),
            [500.0, 1200.0, 0.0, 520.0, 1220.0, 15.0],
            "g7d-live-extrude-bbox",
        )

        g7d_box_equal = body_by_id(post_g7d, box_equal_id)
        assert_vol_close(g7d_box_equal["volume_mm3"], 29775.0, "g7d-box-equal-vol", tol=0.2)
        assert_bbox_close(body_bbox(g7d_box_equal), [0.0, 0.0, 0.0, 50.0, 30.0, 20.0], "g7d-box-equal-bbox")
        assert len(g7d_box_equal.get("faces") or []) == 7
        assert len(g7d_box_equal.get("edges") or []) == 15

        assert_vol_close(body_by_id(post_g7d, box_two_a_id)["volume_mm3"], 23580.0, "g7d-untouched-two-a", tol=0.2)
        assert_vol_close(body_by_id(post_g7d, box_two_b_id)["volume_mm3"], 23580.0, "g7d-untouched-two-b", tol=0.2)
        assert_vol_close(body_by_id(post_g7d, box_angle_a_id)["volume_mm3"], angle_expected_vol, "g7d-untouched-angle-a", tol=0.2)
        assert_vol_close(body_by_id(post_g7d, box_angle_b_id)["volume_mm3"], angle_expected_vol, "g7d-untouched-angle-b", tol=0.2)
        assert_bystander_preserved(post_g7d, bystander_id, "g7d")
        assert_m4_safe_preserved(post_g7d, "g7d")

        summary["cases"].append({
            "case": "7d-cross-feature-extrude-with-chamfers",
            "sketch_prepare_op": g7d_sk_prep_oid,
            "sketch_exec_op": g7d_sk["execute_op"],
            "sketch_verify_op": g7d_sk["verify_op"],
            "sketch_id": g7d_sketch_id,
            "sketch_checks": g7d_sk["checks"],
            "extrude_prepare_op": g7d_ext_prep_oid,
            "extrude_exec_op": g7d_ext["execute_op"],
            "extrude_verify_op": g7d_ext["verify_op"],
            "extrude_feature_id": g7d_ext_feature_id,
            "extrude_body_id": g7d_ext_body_id,
            "extrude_volume_mm3": g7d_live_ext["volume_mm3"],
            "extrude_checks": g7d_ext["checks"],
            "persisted_chamfer_features": list(applied_chamfer_fids),
            "solid_count_before": 11,
            "solid_count_after": len(g7d_solids),
            "sheet_count": len(g7d_sheets),
            "status": "PASS",
        })

        # 7c: Round 2 Save/Reopen verifying persisted regenerated chamfered solid, new extrude & clean is_modified == False
        old_creds2 = dict(creds)
        save2_oid, saved2, _, _ = operation(
            "nx_save_copy",
            "g7c-save-reopen-2",
            target_path=str(postreopen_save_path),
            reopen=True,
            on_completed=apply_rotated_creds,
        )
        assert saved2["saved"] is True and saved2["reopened"] is True, safe_err_summary("g7c-save-reopen-2", saved2)
        assert isinstance(saved2.get("new_ownership_id"), str) and saved2["new_ownership_id"]
        assert isinstance(saved2.get("new_binding_epoch"), int) and not isinstance(saved2.get("new_binding_epoch"), bool)
        assert creds["ownership_id"] != old_creds2["ownership_id"]
        assert creds["binding_epoch"] > old_creds2["binding_epoch"]
        save2_checks = assert_checks_verified(saved2.get("checks"), "g7c-save-reopen-2", required=SAVE_COPY_CHECKS)

        final_part = read("nx_inspect_part", **creds)
        assert final_part["read_effects"]["is_modified_before_read"] is False
        assert final_part["read_effects"]["is_modified_after_read"] is False
        final_solids = [b for b in final_part["bodies"] if b["is_solid"] is True]
        final_sheets = [b for b in final_part["bodies"] if b["is_solid"] is False]
        assert len(final_solids) == 12 and len(final_sheets) == 1, (len(final_solids), len(final_sheets))
        assert len(final_part["bodies"]) == len(post_g7d["bodies"]) == 13
        assert _num_close(
            strip_session_tags(final_part["bodies"]),
            strip_session_tags(post_g7d["bodies"]),
            1e-3,
        ), "bodies changed across Round 2 save/reopen"

        final_features = {f.get("journal_id"): f.get("feature_type") for f in final_part["features"]}
        for cfid in applied_chamfer_fids:
            assert final_features.get(cfid) == "CHAMFER", ("persisted CHAMFER missing after Round 2 reopen", cfid, final_features)
        assert g7d_ext_feature_id in final_features, ("persisted cross-feature EXTRUDE missing after Round 2 reopen", g7d_ext_feature_id)

        final_box_equal = body_by_id(final_part, box_equal_id)
        assert_vol_close(final_box_equal["volume_mm3"], 29775.0, "g7c-final-box-equal-vol", tol=0.2)
        assert_bbox_close(body_bbox(final_box_equal), [0.0, 0.0, 0.0, 50.0, 30.0, 20.0], "g7c-final-box-equal-bbox")
        final_ext_body = body_by_id(final_part, g7d_ext_body_id)
        assert_vol_close(final_ext_body["volume_mm3"], 6000.0, "g7c-final-extrude-vol", tol=0.05)
        assert_bbox_close(body_bbox(final_ext_body), [500.0, 1200.0, 0.0, 520.0, 1220.0, 15.0], "g7c-final-extrude-bbox")
        assert_bystander_preserved(final_part, bystander_id, "g7c-final")
        assert_m4_safe_preserved(final_part, "g7c-final")

        summary["cases"].append({
            "case": "7c-save-copy-reopen-round2",
            "save2_op": save2_oid,
            "save2_checks": save2_checks,
            "final_volume_mm3": final_box_equal["volume_mm3"],
            "final_solid_count": len(final_solids),
            "final_sheet_count": len(final_sheets),
            "status": "PASS",
        })
        summary["reopen_verified"] = True
        summary["verdict"] = "V5_P4_T36_LIVE_PASS"
    except Exception as exc:
        test_failed = True
        safe_msg = redact_safe(repr(exc))
        summary["error"] = safe_msg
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
                        summary["return_status"] = {
                            "pid": end["pid"],
                            "session_epoch": end["session_epoch"],
                            "ownership_state": ret["ownership_state"],
                            "safe_for_human": ret["safe_for_human"],
                            "writes_halted": end["writes_halted"],
                            "active_operations": end["active_operations"],
                        }
                        assert ret["ownership_state"] == "HUMAN_OWNED" and ret["safe_for_human"]
                        assert not end["writes_halted"] and end["active_operations"] == 0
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
    assert not summary["halted"] and summary.get("verdict") == "V5_P4_T36_LIVE_PASS"
    print("V5_P4_T36_LIVE_PASS")


if __name__ == "__main__":
    main()
