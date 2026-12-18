"""Offline tests for optional UTF-8 Chinese feature_name and updated design guidance."""

from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "src"))

from nx_sketch_mcp.config import BridgeConfig, LaunchConfig
from nx_sketch_mcp.reference_rebuild.design_guidance import (
    NAMING_PREFERENCE,
    SKETCH_PREFERENCE,
    build_design_guidance,
    design_guidance_base,
)
from nx_sketch_mcp.server import McpServer, ToolValidationError, _optional_feature_name


CREATION_TOOLS_WITH_BRIDGE_OP = {
    "nx_prepare_datum_plane": (
        "operation.prepare_datum_plane",
        {
            "operation_id": "op-datum-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "origin_mm": [0, 0, 0],
            "normal": [0, 0, 1],
            "x_axis": [1, 0, 0],
        },
    ),
    "nx_prepare_sketch": (
        "operation.prepare_sketch",
        {
            "operation_id": "op-sketch-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "plane": "XY",
            "origin_mm": [0, 0, 0],
            "geometries": [],
        },
    ),
    "nx_prepare_extrude": (
        "operation.prepare_extrude",
        {
            "operation_id": "op-ext-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "sketch_id": "SKETCH_1",
            "mode": "create",
            "direction": "positive",
            "extent": "finite",
            "depth_mm": 10.0,
        },
    ),
    "nx_prepare_revolve": (
        "operation.prepare_revolve",
        {
            "operation_id": "op-rev-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "sketch_id": "SKETCH_1",
            "mode": "create",
            "axis_point_mm": [0, 0, 0],
            "axis_direction": [0, 1, 0],
            "start_angle_deg": 0,
            "end_angle_deg": 180,
        },
    ),
    "nx_prepare_sweep": (
        "operation.prepare_sweep",
        {
            "operation_id": "op-sweep-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "sketch_id": "SKETCH_1",
            "path_curve_ids": ["CURVE_1"],
            "profile_output": "solid",
            "orientation_mode": "transport",
            "twist_angle_deg": 0,
        },
    ),
    "nx_prepare_hole": (
        "operation.prepare_hole",
        {
            "operation_id": "op-hole-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "target_body_id": "BODY_1",
            "position_mm": [0, 0, 10],
            "direction": [0, 0, -1],
            "kind": "simple",
            "depth_mode": "through",
            "diameter_mm": 8.0,
        },
    ),
    "nx_prepare_chamfer": (
        "operation.prepare_chamfer",
        {
            "operation_id": "op-chamfer-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "target_body_id": "BODY_1",
            "edge_ids": ["EDGE_1"],
            "mode": "equal_distance",
            "reference_axis": "x",
            "distance_mm": 1.0,
        },
    ),
    "nx_prepare_edge_blend": (
        "operation.prepare_edge_blend",
        {
            "operation_id": "op-blend-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "target_body_id": "BODY_1",
            "edge_ids": ["EDGE_1"],
            "radius_mm": 2.0,
        },
    ),
    "nx_prepare_feature_mirror": (
        "operation.prepare_feature_mirror",
        {
            "operation_id": "op-mirror-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "seed_feature_id": "EXTRUDE_1",
            "plane_origin_mm": [0, 0, 0],
            "plane_normal": [1, 0, 0],
        },
    ),
    "nx_prepare_feature_pattern": (
        "operation.prepare_feature_pattern",
        {
            "operation_id": "op-pat-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "seed_feature_id": "HOLE_1",
            "mode": "linear",
            "count1": 3,
            "direction1": [1, 0, 0],
            "pitch1_mm": 15.0,
        },
    ),
    "nx_prepare_boolean": (
        "operation.prepare_boolean",
        {
            "operation_id": "op-bool-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "operation": "unite",
            "target_body_id": "BODY_1",
            "tool_body_ids": ["BODY_2"],
            "retain_tools": False,
        },
    ),
    "nx_prepare_spatial_curve": (
        "operation.prepare_spatial_curve",
        {
            "operation_id": "op-curve-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "curve_type": "line",
            "start_mm": [0, 0, 0],
            "end_mm": [10, 0, 0],
        },
    ),
    "nx_prepare_thread": (
        "operation.prepare_thread",
        {
            "operation_id": "op-thread-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "target_body_id": "BODY_1",
            "axis": "Z",
            "axis_origin_mm": [0, 0, 0],
            "start_mm": 0.0,
            "length_mm": 20.0,
            "handedness": "right",
            "direction": "positive",
            "major_diameter_mm": 10.0,
            "minor_diameter_mm": 8.376,
            "pitch_mm": 1.5,
        },
    ),
    "nx_prepare_helical_groove": (
        "operation.prepare_helical_groove",
        {
            "operation_id": "op-groove-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "target_body_id": "BODY_1",
            "axis": "Z",
            "axis_origin_mm": [0, 0, 0],
            "start_mm": 0.0,
            "length_mm": 20.0,
            "handedness": "right",
            "lead_mm": 5.0,
            "root_diameter_mm": 8.0,
            "reference_diameter_mm": 9.0,
            "outer_diameter_mm": 10.0,
            "space_width_mm": 2.0,
            "flank_angle_deg": 15.0,
            "phase_deg": 0.0,
        },
    ),
}


def _call(server: McpServer, name: str, arguments: dict) -> dict:
    return server.handle_message({
        "jsonrpc": "2.0",
        "id": 2,
        "method": "tools/call",
        "params": {"name": name, "arguments": arguments},
    })


class FeatureNameUtf8Tests(unittest.TestCase):
    def _server(self) -> McpServer:
        temp = tempfile.TemporaryDirectory(prefix="ug11-feature-name-")
        self.addCleanup(temp.cleanup)
        base = Path(temp.name)
        server = McpServer(BridgeConfig(
            pipe_name="UG11-feature-name-offline",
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
                "clientInfo": {"name": "feature-name-test", "version": "1"},
            },
        })
        server.handle_message({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        return server

    def test_schema_presence_on_all_14_creation_tools(self):
        tools = self._server().handle_message({"jsonrpc": "2.0", "id": 2, "method": "tools/list"})["result"]["tools"]
        by_name = {tool["name"]: tool for tool in tools}
        self.assertEqual(len(CREATION_TOOLS_WITH_BRIDGE_OP), 14)

        for tool_name in CREATION_TOOLS_WITH_BRIDGE_OP:
            schema = by_name[tool_name]["inputSchema"]
            if tool_name == "nx_prepare_hole":
                for variant in schema["oneOf"]:
                    self.assertIn("feature_name", variant["properties"])
                    self.assertNotIn("feature_name", variant["required"])
                    prop = variant["properties"]["feature_name"]
                    self.assertEqual(prop["type"], "string")
                    self.assertEqual(prop["minLength"], 1)
                    self.assertEqual(prop["maxLength"], 128)
            else:
                self.assertIn("feature_name", schema["properties"], tool_name)
                self.assertNotIn("feature_name", schema["required"], tool_name)
                prop = schema["properties"]["feature_name"]
                self.assertEqual(prop["type"], "string")
                self.assertEqual(prop["minLength"], 1)
                self.assertEqual(prop["maxLength"], 128)

    def test_valid_utf8_names_and_omitted_feature_name_across_14_tools(self):
        server = self._server()
        valid_names = ["底座轮廓草图", "主安装孔 1", "孔(Φ10).1", "模" * 128]
        for valid in valid_names:
            self.assertEqual(_optional_feature_name({"feature_name": f"  {valid}  "}), valid)

        self.assertIsNone(_optional_feature_name({}))
        self.assertIsNone(_optional_feature_name({"feature_name": None}))

        for tool_name, (op, base_args) in CREATION_TOOLS_WITH_BRIDGE_OP.items():
            with self.subTest(tool=tool_name, case="omitted"), patch.object(
                server._bridge, "call", return_value={"operation_id": base_args["operation_id"], "preparation_state": "PREPARED"}
            ) as send:
                resp = _call(server, tool_name, dict(base_args))
                self.assertIn("result", resp, tool_name)
                self.assertFalse(resp["result"]["isError"], tool_name)
                forwarded = send.call_args.args[1]
                self.assertEqual(send.call_args.args[0], op)
                self.assertNotIn("feature_name", forwarded)

            with self.subTest(tool=tool_name, case="none"), patch.object(
                server._bridge, "call", return_value={"operation_id": base_args["operation_id"], "preparation_state": "PREPARED"}
            ) as send:
                resp = _call(server, tool_name, dict(base_args, feature_name=None))
                self.assertIn("result", resp, tool_name)
                self.assertFalse(resp["result"]["isError"], tool_name)
                forwarded = send.call_args.args[1]
                self.assertNotIn("feature_name", forwarded)

            with self.subTest(tool=tool_name, case="chinese"), patch.object(
                server._bridge, "call", return_value={"operation_id": base_args["operation_id"], "preparation_state": "PREPARED"}
            ) as send:
                resp = _call(server, tool_name, dict(base_args, feature_name="  底座轮廓草图  "))
                self.assertIn("result", resp, tool_name)
                self.assertFalse(resp["result"]["isError"], tool_name)
                forwarded = send.call_args.args[1]
                self.assertEqual(forwarded["feature_name"], "底座轮廓草图")

        for extra_name in ("主安装孔 1", "孔(Φ10).1", "模" * 128):
            with self.subTest(name=extra_name), patch.object(
                server._bridge, "call", return_value={"operation_id": "op-hole-1", "preparation_state": "PREPARED"}
            ) as send:
                op, base_args = CREATION_TOOLS_WITH_BRIDGE_OP["nx_prepare_hole"]
                resp = _call(server, "nx_prepare_hole", dict(base_args, feature_name=extra_name))
                self.assertFalse(resp["result"]["isError"])
                self.assertEqual(send.call_args.args[0], op)
                self.assertEqual(send.call_args.args[1]["feature_name"], extra_name)

    def test_invalid_feature_names_raise_validation_error(self):
        invalid_names = [
            "",
            "   ",
            "a:b",
            "a\\b",
            "a*b",
            "a\nb",
            "\t底座",
            "底座\r",
            "模" * 129,
            123,
        ]
        for bad in invalid_names:
            with self.subTest(bad=bad), self.assertRaises(ToolValidationError):
                _optional_feature_name({"feature_name": bad})

        server = self._server()
        _, hole_args = CREATION_TOOLS_WITH_BRIDGE_OP["nx_prepare_hole"]
        with patch.object(server._bridge, "call") as send:
            for bad in invalid_names:
                with self.subTest(rpc_bad=bad):
                    resp = _call(server, "nx_prepare_hole", dict(hole_args, feature_name=bad))
                    self.assertEqual(resp["error"]["code"], -32602)
            send.assert_not_called()

    def test_v3_composition_solid_step_feature_name_validation(self):
        server = self._server()
        frame = {"origin": [0, 0, 0], "x_axis": [1, 0, 0], "y_axis": [0, 1, 0]}
        base_args = {
            "operation_id": "op-comp-1",
            "ownership_id": "owner-1",
            "binding_epoch": 1,
            "revision_id": "rev-1",
            "steps": [
                {"kind": "expression", "id": "r", "name": "v3_r", "formula": "5", "unit": "mm"},
                {
                    "kind": "extrude",
                    "id": "base",
                    "frame": frame,
                    "direction": [0, 0, 1],
                    "edges": [{"kind": "circle", "center": [0, 0], "radius": 5.0}],
                    "start": 0,
                    "end": 10,
                    "feature_name": " 主体底座拉伸 ",
                },
                {
                    "kind": "revolve",
                    "id": "ring",
                    "frame": frame,
                    "axis_point": [0, 0, 0],
                    "axis_direction": [0, 1, 0],
                    "edges": [{"kind": "circle", "center": [12, 0], "radius": 2.0}],
                    "start_degrees": 0,
                    "end_degrees": 360,
                    "feature_name": None,
                },
                {**frame, "kind": "prism", "id": "clip", "lengths": [3, 4, 12], "feature_name": "定位凸台"},
                {
                    "kind": "boolean",
                    "id": "cut",
                    "operation": "subtract",
                    "target": "base",
                    "tools": ["clip"],
                    "retain_tools": False,
                    "feature_name": "减切布尔",
                },
            ],
        }
        with patch.object(
            server._bridge, "call", return_value={"operation_id": "op-comp-1", "preparation_state": "PREPARED"}
        ) as send:
            resp = _call(server, "nx_prepare_v3_composition", base_args)
            self.assertFalse(resp["result"]["isError"])
            forwarded_steps = send.call_args.args[1]["steps"]
            self.assertEqual(forwarded_steps[1]["feature_name"], "主体底座拉伸")
            self.assertNotIn("feature_name", forwarded_steps[2])
            self.assertEqual(forwarded_steps[3]["feature_name"], "定位凸台")
            self.assertEqual(forwarded_steps[4]["feature_name"], "减切布尔")

        bad_args = dict(
            base_args,
            steps=[dict(base_args["steps"][1], feature_name="bad:name")],
        )
        with patch.object(server._bridge, "call") as send:
            resp = _call(server, "nx_prepare_v3_composition", bad_args)
            self.assertEqual(resp["error"]["code"], -32602)
            send.assert_not_called()

    def test_design_guidance_base_contract_and_updated_wording(self):
        base = design_guidance_base()
        self.assertEqual(base["schema"], "v3-design-guidance/1")
        self.assertEqual(base["status"], "advisory_only")
        self.assertIs(base["execution_approved"], False)
        self.assertEqual(
            [pref["id"] for pref in base["preferences"]],
            ["prefer_native_parametric_sketch", "name_sketches_and_features_by_purpose"],
        )

        full = build_design_guidance({"construction": {"profiles": {}, "nodes": []}}, [])
        self.assertEqual(len(full["limitations"]), 3)

        self.assertIn("manual engineering modeling habits", SKETCH_PREFERENCE)
        self.assertIn("not limited to sketches", SKETCH_PREFERENCE)
        self.assertIn("nx_run_journal", SKETCH_PREFERENCE)

        for keyword in ("部件导航器", "顶面基准面", "底座轮廓草图", "主体底座拉伸", "feature_name", "SetName"):
            self.assertIn(keyword, NAMING_PREFERENCE)


if __name__ == "__main__":
    unittest.main()
