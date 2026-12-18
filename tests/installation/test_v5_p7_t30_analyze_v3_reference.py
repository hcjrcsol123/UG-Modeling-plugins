"""Offline V5 P7 T30 UG11 V3 reference analysis (nx_analyze_v3_reference) tests."""

from copy import deepcopy
import math
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src"))

from nx_sketch_mcp.bridge import BridgeFailure
from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.server import McpServer, _UG11_DIRECT_TOOLS


TOOL = "nx_analyze_v3_reference"
OP = "model.inspect_reference"
OWNER = {"ownership_id": "owner-1", "binding_epoch": 1}
REQUEST = dict(OWNER, revision_id="2", snapshot_id="snap-1")
TOLERANCES = {"linear": 0.01, "angular": 0.001}
ARGS = REQUEST | TOLERANCES


def _call(server: McpServer, name: str, arguments: dict) -> dict:
    return server.handle_message({
        "jsonrpc": "2.0",
        "id": 2,
        "method": "tools/call",
        "params": {"name": name, "arguments": arguments},
    })


def _face(
    tag: str,
    journal_id: str,
    surface_type: str,
    uf_type: int,
    origin: list[float],
    direction: list[float],
    bounding_box: list[float],
    radius: float,
    radius_data: float,
    normal_sense: int,
    edge_tags: list[str],
) -> dict:
    return {
        "tag": tag,
        "journal_id": journal_id,
        "surface_type": surface_type,
        "edge_tags": edge_tags,
        "native_face_data": {
            "uf_type": uf_type,
            "origin": origin,
            "direction": direction,
            "bounding_box": bounding_box,
            "radius": radius,
            "radius_data": radius_data,
            "normal_sense": normal_sense,
        },
    }


def _ug11_snapshot(
    *,
    snapshot_id: str = "snap-1",
    body_id: str = "BODY_1",
    include_edges: bool = True,
) -> dict:
    """Build a realistic UG11-formatted v3-reference-inventory-v1 snapshot."""
    r_hole = 4.0
    pitch = 18.0
    holes = [
        ("405", "FACE_HOLE_0", pitch, 0.0, "504", "505"),
        ("406", "FACE_HOLE_120", -pitch * 0.5, pitch * math.sqrt(3.0) * 0.5, "506", "507"),
        ("407", "FACE_HOLE_240", -pitch * 0.5, -pitch * math.sqrt(3.0) * 0.5, "508", "509"),
    ]
    faces = [
        _face("401", "FACE_OUTER_CYL", "Cylindrical", 16, [0.0, 0.0, 0.0], [0.0, 0.0, 1.0],
              [-30.0, -30.0, 0.0, 30.0, 30.0, 10.0], 30.0, 0.0, 1, ["501", "502"]),
        _face("402", "FACE_OUTER_CONE", "Conical", 17, [0.0, 0.0, 10.0], [0.0, 0.0, 1.0],
              [-30.0, -30.0, 10.0, 30.0, 30.0, 15.0], 30.0, 0.25, 1, ["502", "503"]),
        _face("403", "FACE_TOP", "Planar", 22, [0.0, 0.0, 15.0], [0.0, 0.0, 1.0],
              [-30.0, -30.0, 15.0, 30.0, 30.0, 15.0], 0.0, 0.0, 1, ["503", "505", "507", "509"]),
        _face("404", "FACE_BOTTOM", "Planar", 22, [0.0, 0.0, 0.0], [0.0, 0.0, -1.0],
              [-30.0, -30.0, 0.0, 30.0, 30.0, 0.0], 0.0, 0.0, 1, ["501", "504", "506", "508"]),
    ]
    edges = [
        {"tag": "501", "journal_id": "EDGE_501", "edge_type": "Circular", "face_tags": ["401", "404"]},
        {"tag": "502", "journal_id": "EDGE_502", "edge_type": "Circular", "face_tags": ["401", "402"]},
        {"tag": "503", "journal_id": "EDGE_503", "edge_type": "Circular", "face_tags": ["402", "403"]},
    ]
    for tag, jid, hx, hy, e_bot, e_top in holes:
        faces.append(_face(
            tag, jid, "Cylindrical", 16, [hx, hy, 0.0], [0.0, 0.0, 1.0],
            [hx - r_hole, hy - r_hole, 0.0, hx + r_hole, hy + r_hole, 15.0],
            r_hole, 0.0, -1, [e_bot, e_top],
        ))
        edges.append({"tag": e_bot, "journal_id": f"EDGE_{e_bot}", "edge_type": "Circular", "face_tags": [tag, "404"]})
        edges.append({"tag": e_top, "journal_id": f"EDGE_{e_top}", "edge_type": "Circular", "face_tags": [tag, "403"]})
    if not include_edges:
        for face in faces:
            face["edge_tags"] = []
        edges = []
    return {
        "schema": "v3-reference-inventory-v1",
        "snapshot_id": snapshot_id,
        "binding_epoch": 1,
        "revision_id": "2",
        "ownership_state": "AI_OWNED",
        "writes_halted": False,
        "session_epoch": "sess-1",
        "load_instance_id": "load-1",
        "ok": True,
        "complete": True,
        "read_consistency_fault": False,
        "read_consistency_faults": [],
        "inventory_complete": True,
        "geometry_details_complete": False,
        "geometry_details_scope": "UF face data is partial; trimmed surfaces and full edge geometry are not represented",
        "verification_sample_errors": [],
        "guard_errors": [],
        "read_effects": {"is_modified_before": False, "is_modified_after": False, "unchanged": True},
        "revision_freshness": "cached_not_refreshed",
        "revision_matches_cached_before_and_after": True,
        "snapshot_consistency": {
            "two_native_samples_equal": True,
            "coverage": "reported identity, units, versions, features, body candidates, and selected body topology and face data only",
            "proves_full_geometry_unchanged": False,
        },
        "inventory": {
            "errors": [],
            "coordinate_system": "absolute_part_coordinates",
            "identifier_scope": "current_session_and_revision_only",
            "part_path": r"C:\parts\ref_copy.prt",
            "part_tag": "100",
            "units": "Millimeters",
            "load_state": "FullyLoaded",
            "is_read_only": False,
            "nx_running_full_release": "11.0.0.33",
            "last_modified_major_version_uf": 11,
            "minor_version_uf": 0,
            "uf_version_semantics": "part history version counters, not NX software release",
            "saved_by_nx_release": None,
            "saved_by_nx_release_status": "unknown",
            "original_source": "unknown",
            "features": [{"tag": "200", "journal_id": "IMPORT(1)", "feature_type": "BODY", "timestamp": 1, "suppressed": False}],
            "bodies": [{"tag": "300", "journal_id": body_id, "is_solid": True, "is_sheet": False}],
            "selection_resolved": True,
            "selection_required": False,
            "selection_error": None,
            "selected_body": {
                "tag": "300",
                "journal_id": body_id,
                "unknown_surface_tags": [],
                "faces": faces,
                "edges": edges,
            },
        },
    }


class Ug11P7T30AnalyzeV3ReferenceTests(unittest.TestCase):
    def _server(self) -> McpServer:
        temp = tempfile.TemporaryDirectory(prefix="ug11-p7-t30-")
        self.addCleanup(temp.cleanup)
        base = Path(temp.name)
        server = McpServer(BridgeConfig(
            pipe_name="UG11-t30-offline",
            token_file=base / "bridge.token",
            helper_path=base / "M2JsonlHelper.exe",
            launch=LaunchConfig(
                nx_executable=base / "NXBIN" / "ugraf.exe",
                startup_directory=base / "startup",
                bridge_family="UG11",
                nxopen_version="11.0.0.33",
            ),
        ))
        self.addCleanup(server.close)
        server.handle_message({
            "jsonrpc": "2.0",
            "id": 1,
            "method": "initialize",
            "params": {
                "protocolVersion": "2025-11-25",
                "capabilities": {},
                "clientInfo": {"name": "t30", "version": "1"},
            },
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server

    def test_direct_tool_catalog_schema_and_annotations(self):
        tools = self._server().handle_message({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})["result"]["tools"]
        self.assertEqual(len(tools), 47)
        self.assertIn(TOOL, _UG11_DIRECT_TOOLS)
        self.assertEqual(len(_UG11_DIRECT_TOOLS), 47)
        self.assertEqual(_UG11_DIRECT_TOOLS, {tool["name"] for tool in tools})
        tool = next(item for item in tools if item["name"] == TOOL)
        schema = tool["inputSchema"]
        self.assertEqual(
            schema["required"],
            ["ownership_id", "binding_epoch", "revision_id", "snapshot_id", "linear", "angular"],
        )
        self.assertIs(schema["additionalProperties"], False)
        self.assertEqual(
            set(schema["properties"]),
            {"ownership_id", "binding_epoch", "revision_id", "snapshot_id", "body_id", "linear", "angular"},
        )
        self.assertEqual(
            tool["annotations"],
            {
                "readOnlyHint": True,
                "destructiveHint": False,
                "idempotentHint": False,
                "openWorldHint": False,
            },
        )

    def test_invalid_arguments_never_reach_bridge(self):
        server = self._server()
        invalid_cases = [
            {},
            dict(REQUEST, linear=0.01),
            dict(ARGS, extra=True),
            dict(ARGS, ownership_id=""),
            dict(ARGS, ownership_id="   "),
            dict(ARGS, revision_id=""),
            dict(ARGS, snapshot_id=""),
            dict(ARGS, body_id=""),
            dict(ARGS, binding_epoch=0),
            dict(ARGS, binding_epoch=-1),
            dict(ARGS, binding_epoch=True),
            dict(ARGS, linear=0),
            dict(ARGS, linear=-0.5),
            dict(ARGS, linear=True),
            dict(ARGS, linear="0.01"),
            dict(ARGS, linear=math.nan),
            dict(ARGS, linear=math.inf),
            dict(ARGS, angular=0),
            dict(ARGS, angular=-1e-4),
            dict(ARGS, angular=False),
            dict(ARGS, angular="bad"),
            dict(ARGS, angular=math.nan),
            dict(ARGS, angular=-math.inf),
        ]
        with patch.object(server._bridge, "call") as send:
            for args in invalid_cases:
                with self.subTest(args=args):
                    self.assertEqual(_call(server, TOOL, args)["error"]["code"], -32602)
            send.assert_not_called()

    def test_positive_ug11_snapshot_recognition_and_diagnostics(self):
        server = self._server()
        for extra in ({}, {"body_id": "BODY_1"}):
            args = ARGS | extra
            expected_bridge_req = REQUEST | extra
            snapshot = _ug11_snapshot(body_id=extra.get("body_id", "BODY_1"))
            with self.subTest(extra=extra), patch.object(server._bridge, "call", return_value=snapshot) as send:
                reply = _call(server, TOOL, args)["result"]
                send.assert_called_once_with(OP, expected_bridge_req)
                self.assertNotIn("linear", send.call_args[0][1])
                self.assertNotIn("angular", send.call_args[0][1])
                self.assertFalse(reply["isError"])
                body = reply["structuredContent"]
                self.assertEqual(body["schema"], "v3-reference-analysis-response/1")
                self.assertEqual(body["status"], "planning_only")
                self.assertIs(body["execution_approved"], False)
                self.assertEqual(body["snapshot_id"], "snap-1")
                self.assertEqual(body["read_provenance"]["selected_body_id"], "BODY_1")
                self.assertEqual(body["read_provenance"]["units"], "Millimeters")
                self.assertEqual(body["read_provenance"]["load_state"], "FullyLoaded")
                self.assertEqual(
                    body["read_provenance"]["read_effects"],
                    {"is_modified_before": False, "is_modified_after": False, "unchanged": True},
                )
                self.assertEqual(body["design_guidance"]["schema"], "v3-design-guidance/1")
                self.assertEqual(body["design_guidance"]["status"], "advisory_only")
                self.assertIs(body["design_guidance"]["execution_approved"], False)
                self.assertTrue(body["blockers"])

                analysis = body["analysis"]
                self.assertEqual(analysis["schema"], "p3-analysis-plan/0.1")
                self.assertIs(analysis["execution_approved"], False)
                kinds = {c["kind"] for c in analysis["candidates"]}
                self.assertIn("coaxial_cylinder_cone_chain", kinds)
                self.assertIn("conical_transition_candidate", kinds)
                self.assertIn("possible_bounded_cylindrical_cut_region", kinds)
                self.assertIn("possible_circular_axis_spacing", kinds)
                self.assertTrue(all(c["confirmed"] is False for c in analysis["candidates"]))

                coverage = analysis["coverage"]
                self.assertEqual(coverage["total_faces"], 7)
                self.assertEqual(coverage["explained_faces"], 0)
                self.assertEqual(len(coverage["unexplained_face_ids"]), 7)
                self.assertTrue(coverage["candidate_overlaps"])

                finding_codes = {f["code"] for f in analysis["findings"]}
                self.assertIn("incomplete_geometry", finding_codes)
                self.assertIn("construction_order_unresolved", finding_codes)
                self.assertIn("open_item", finding_codes)
                self.assertIn("unconfirmed_candidate", finding_codes)
                self.assertFalse(server._unknown_reference_read)

    def test_inventory_error_returns_v3_reference_rejected_without_latching(self):
        server = self._server()
        zero_edge_snapshot = _ug11_snapshot(include_edges=False)
        with patch.object(server._bridge, "call", return_value=zero_edge_snapshot) as send:
            reply = _call(server, TOOL, ARGS)["result"]
            send.assert_called_once_with(OP, REQUEST)
            self.assertTrue(reply["isError"])
            self.assertEqual(reply["structuredContent"]["error"]["code"], "V3_REFERENCE_REJECTED")
            self.assertFalse(server._unknown_reference_read)

            send.return_value = {"writes_halted": False}
            caps = _call(server, "nx_get_capabilities", {})["result"]["structuredContent"]
            self.assertNotIn("reference_read_outcome_unknown", caps)

            send.return_value = {"ok": True, "ownership_state": "HUMAN_OWNED", "safe_for_human": True}
            ret = _call(server, "nx_return", OWNER)["result"]
            self.assertFalse(ret["isError"])

    def test_fail_closed_latches_unknown_reference_read(self):
        dirty_before = _ug11_snapshot()
        dirty_before["read_effects"] = {"is_modified_before": True, "is_modified_after": True, "unchanged": True}

        dirty_after = _ug11_snapshot()
        dirty_after["read_effects"] = {"is_modified_before": False, "is_modified_after": True, "unchanged": False}

        multibody_unselected = _ug11_snapshot()
        multibody_unselected["ok"] = False
        multibody_unselected["complete"] = False
        multibody_unselected["inventory_complete"] = False
        multibody_unselected["inventory"]["selection_resolved"] = False
        multibody_unselected["inventory"]["selection_required"] = True
        multibody_unselected["inventory"]["selected_body"] = None
        multibody_unselected["inventory"]["bodies"].append({"tag": "301", "journal_id": "BODY_2", "is_solid": True, "is_sheet": False})

        cases = [
            ("read_consistency_fault", {"ok": False, "read_consistency_fault": True}),
            ("writes_halted", dict(_ug11_snapshot(), writes_halted=True)),
            ("dirty_before", dirty_before),
            ("dirty_after", dirty_after),
            ("multibody_unselected", multibody_unselected),
            ("bridge_outcome_unknown", BridgeFailure("BRIDGE_TIMEOUT", "Read timed out", outcome_unknown=True)),
            ("m3_analysis_state_unknown", BridgeFailure(
                "M3_ANALYSIS_STATE_UNKNOWN",
                "Work part dirty state changed or could not be confirmed during binding check.",
            )),
            ("reference_read_consistency_unknown_bridge", BridgeFailure(
                "REFERENCE_READ_CONSISTENCY_UNKNOWN",
                "Reference read consistency could not be established.",
                outcome_unknown=False,
            )),
        ]
        for label, outcome in cases:
            server = self._server()
            effect = deepcopy(outcome) if isinstance(outcome, dict) else outcome
            expected_initial = outcome.code if isinstance(outcome, BridgeFailure) else "REFERENCE_READ_CONSISTENCY_UNKNOWN"
            with self.subTest(case=label), patch.object(server._bridge, "call", side_effect=[effect]) as send:
                reply = _call(server, TOOL, ARGS)["result"]
                self.assertTrue(reply["isError"])
                self.assertTrue(server._unknown_reference_read)
                self.assertEqual(reply["structuredContent"]["error"]["code"], expected_initial)

                for blocked in (TOOL, "nx_inspect_part", "nx_return"):
                    blocked_args = ARGS if blocked == TOOL else OWNER
                    gated = _call(server, blocked, blocked_args)["result"]
                    self.assertTrue(gated["isError"])
                    self.assertEqual(gated["structuredContent"]["error"]["code"], "REFERENCE_READ_CONSISTENCY_UNKNOWN")
                send.assert_called_once_with(OP, REQUEST)

                send.side_effect = None
                send.return_value = {"writes_halted": False}
                caps = _call(server, "nx_get_capabilities", {})["result"]["structuredContent"]
                self.assertIs(caps["writes_halted"], True)
                self.assertIs(caps["reference_read_outcome_unknown"], True)
                self.assertEqual(caps["reference_read_gate_scope"], "current_server_process_only")

    def test_non_uncertain_bridge_failures_do_not_latch_unknown(self):
        for code in ("BODY_NOT_FOUND", "STALE_REVISION", "AUTHORIZATION_REQUIRED"):
            server = self._server()
            failure = BridgeFailure(code, f"Rejected: {code}")
            with self.subTest(code=code), patch.object(server._bridge, "call", side_effect=failure) as send:
                reply = _call(server, TOOL, ARGS)["result"]
                send.assert_called_once_with(OP, REQUEST)
                self.assertTrue(reply["isError"])
                self.assertEqual(reply["structuredContent"]["error"]["code"], code)
                self.assertFalse(server._unknown_reference_read)

                send.side_effect = None
                send.return_value = {"writes_halted": False}
                caps = _call(server, "nx_get_capabilities", {})["result"]["structuredContent"]
                self.assertNotIn("reference_read_outcome_unknown", caps)


if __name__ == "__main__":
    unittest.main()
