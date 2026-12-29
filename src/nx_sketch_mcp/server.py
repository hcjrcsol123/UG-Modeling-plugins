"""UG-Modeling-plugins V2 MCP 2025-11-25 stdio server for local NX modeling and bridge control."""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import re
import sys
import time
import unicodedata
from typing import Any

from . import __version__
from .bridge import BridgeFailure, JsonlBridge
from .diagnostics import bridge_diagnostic, bridge_error_message, operation_diagnostic, sanitize_operation_failure
from .config import BridgeConfig, ConfigError, load_config
from .jsonutil import dumps_line, loads_unique
from . import journal
from .readiness import NxReadiness
from .reference_rebuild.design_guidance import SKETCH_PREFERENCE, NAMING_PREFERENCE


PROTOCOL_VERSION = "2025-11-25"
SERVER_NAME = "nx-sketch-mcp"
MAX_MCP_LINE_BYTES = 1_048_576
_UG11_TRANSPORT_OPERATIONS = ("bridge.status", "bridge.dispatch_probe", "ownership.unfreeze", "operation.get", "operation.cancel")
_UNKNOWN_BRIDGE_FAILURE_CODES = frozenset({
    "M3_ANALYSIS_STATE_UNKNOWN",
    "PARAMETER_ANALYSIS_STATE_UNKNOWN",
    "REFERENCE_ANALYSIS_STATE_UNKNOWN",
    "ROLLBACK_UNVERIFIED",
    "SAVE_RESULT_UNKNOWN",
    "OPERATION_OUTCOME_UNKNOWN",
})
_READ_ONLY_TOOLS = frozenset({
    "nx_get_capabilities",
    "nx_bridge_status",
    "nx_bridge_ping",
    "nx_get_session",
    "nx_inspect_part",
    "nx_inspect_reference",
    "nx_analyze_v3_reference",
    "nx_query_faces",
    "nx_inspect_sketch",
    "nx_get_journal",
    "nx_v3_compare_design_options",
})
_TERMINAL_OPERATION_STATES = frozenset({
    "SUCCEEDED",
    "FAILED",
    "CANCELLED",
    "UNKNOWN",
    "UNKNOWN_FROZEN",
})
_PENDING_OPERATION_STATES = frozenset({
    "QUEUED",
    "RUNNING",
    "PENDING",
    "STARTING",
})
_UG11_READ_OPERATIONS = ("ownership.takeover", "ownership.return", "model.get_session", "model.inspect_part", "model.inspect_sketch")
_UG11_FEATURE_OPERATIONS = ("operation.prepare_sketch", "operation.prepare_extrude")
_UG11_REFERENCE_CONVERSION_SOLVER = (
    "UG11 activates the sketch with continuous auto-dimensioning and update alerts suppressed "
    "and a scoped guard for overconstrained modal alerts. It runs ConvertToFromReferenceBuilder.Commit() "
    "and checks Sketch.GetStatus. An overconstrained, inconsistent, unevaluated, or worsened status "
    "triggers atomic rollback before model-level deactivation. Otherwise, UG11 deactivates the sketch "
    "with UpdateLevel.Model, runs UpdateManager.DoUpdate, and re-reads Sketch.GetStatus. "
    "UG11 lacks Sketch.CalculateStatus, SketchWorkRegionBuilder, and FindMovableObjects."
)
_UG11_DIRECT_TOOLS = {
    "nx_ensure_ready", "nx_get_capabilities", "nx_bridge_status", "nx_bridge_ping",
    "nx_takeover", "nx_return", "nx_unfreeze", "nx_get_session", "nx_inspect_part", "nx_inspect_reference", "nx_inspect_sketch", "nx_query_faces",
    "nx_get_operation", "nx_cancel_operation", "nx_prepare_datum_plane", "nx_prepare_sketch",
    "nx_prepare_sketch_corner", "nx_edit_sketch_corner", "nx_prepare_sketch_offset", "nx_edit_sketch_offset",
    "nx_prepare_sketch_pattern", "nx_edit_sketch_pattern",
    "nx_prepare_sketch_projection", "nx_edit_sketch_projection",
    "nx_prepare_sketch_reference_conversion", "nx_edit_sketch_reference_conversion",
    "nx_prepare_extrude", "nx_prepare_revolve", "nx_prepare_boolean", "nx_prepare_chamfer",
    "nx_prepare_edge_blend", "nx_prepare_feature_mirror", "nx_prepare_feature_pattern",
    "nx_prepare_hole", "nx_prepare_thread", "nx_prepare_helical_groove", "nx_prepare_spatial_curve", "nx_prepare_sweep",
    "nx_prepare_operation", "nx_execute_plan", "nx_verify_part", "nx_save_copy",
    "nx_run_journal", "nx_get_journal", "nx_terminate_journal", "nx_v3_compare_design_options", "nx_analyze_v3_reference",
    "nx_prepare_v3_composition",
}
_OPERATION_ID_SCHEMA = {"type": "string", "minLength": 1, "maxLength": 128}
_EXECUTE_SCHEMA = {
    "type": "boolean",
    "default": False,
    "description": (
        "When true, immediately executes the prepared plan, waits for terminal completion, and "
        "refreshes the live NX viewport (RefreshViews) in a single step (equivalent to calling "
        "nx_execute_plan with wait=true). When false (default), returns only the prepared plan "
        "without modifying the model."
    ),
}
_FEATURE_NAME_SCHEMA = {
    "type": "string",
    "minLength": 1,
    "maxLength": 128,
    "description": "Optional NX feature-tree display name (Chinese semantic name preferred, e.g. '主体底座拉伸').",
}
_POSITIVE_INTEGER_SCHEMA = {"type": "integer", "minimum": 1}
_NONEMPTY_STRING_SCHEMA = {"type": "string", "minLength": 1}
_NUMBER_SCHEMA = {"type": "number"}
_POINT_2_SCHEMA = {"type": "array", "items": _NUMBER_SCHEMA, "minItems": 2, "maxItems": 2}
_ORIGIN_3_SCHEMA = {"type": "array", "items": _NUMBER_SCHEMA, "minItems": 3, "maxItems": 3}
_VECTOR_3_SCHEMA = {"type": "array", "items": _NUMBER_SCHEMA, "minItems": 3, "maxItems": 3}
_AXIS_SCHEMA = {"type": "string", "enum": ["X", "Y", "Z"]}
_HANDEDNESS_SCHEMA = {"type": "string", "enum": ["right", "left"]}
_HELICAL_IDENTIFIER_SCHEMA = {"type": "string", "minLength": 1, "maxLength": 128}
_HELICAL_TARGET_BODY_SCHEMA = {"type": "string", "minLength": 1, "maxLength": 4096}
_HELICAL_COORDINATE_SCHEMA = {"type": "number", "minimum": -1_000_000, "maximum": 1_000_000}
_HELICAL_POSITIVE_MM_SCHEMA = {"type": "number", "exclusiveMinimum": 0, "maximum": 1_000_000}
_HELICAL_ORIGIN_3_SCHEMA = {
    "type": "array", "items": _HELICAL_COORDINATE_SCHEMA, "minItems": 3, "maxItems": 3,
}
_REVOLVE_ANGLE_SCHEMA = {"type": "number", "minimum": -360, "maximum": 360}
_DECIMAL_PATTERN = r"^[+-]?(?:(?:0|[1-9][0-9]*)(?:\.[0-9]+)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$"
_FINITE_DECIMAL = re.compile(_DECIMAL_PATTERN, re.ASCII)

_NATIVE_GEOMETRY_SCHEMA = {
    "anyOf": [
        {
            "type": "object",
            "properties": {
                "id": {"type": "string", "minLength": 1, "maxLength": 128},
                "type": {"const": "line"},
                "start_mm": dict(_POINT_2_SCHEMA),
                "end_mm": dict(_POINT_2_SCHEMA),
                "is_reference": {"type": "boolean", "default": False},
            },
            "required": ["id", "type", "start_mm", "end_mm"],
            "additionalProperties": False,
        },
        {
            "type": "object",
            "properties": {
                "id": {"type": "string", "minLength": 1, "maxLength": 128},
                "type": {"const": "rectangle"},
                "corner_mm": dict(_POINT_2_SCHEMA),
                "width_mm": {"type": "number", "exclusiveMinimum": 0},
                "height_mm": {"type": "number", "exclusiveMinimum": 0},
                "is_reference": {"type": "boolean", "default": False},
            },
            "required": ["id", "type", "corner_mm", "width_mm", "height_mm"],
            "additionalProperties": False,
        },
        {
            "type": "object",
            "properties": {
                "id": {"type": "string", "minLength": 1, "maxLength": 128},
                "type": {"const": "circle"},
                "center_mm": dict(_POINT_2_SCHEMA),
                "diameter_mm": {"type": "number", "exclusiveMinimum": 0},
                "is_reference": {"type": "boolean", "default": False},
            },
            "required": ["id", "type", "center_mm", "diameter_mm"],
            "additionalProperties": False,
        },
        {
            "type": "object",
            "properties": {
                "id": {"type": "string", "minLength": 1, "maxLength": 128},
                "type": {"const": "arc"},
                "center_mm": dict(_POINT_2_SCHEMA),
                "radius_mm": {"type": "number", "exclusiveMinimum": 0},
                "start_angle_deg": {"type": "number", "minimum": 0, "exclusiveMaximum": 360},
                "sweep_deg": {"type": "number", "exclusiveMinimum": -360, "exclusiveMaximum": 360, "not": {"const": 0}},
                "is_reference": {"type": "boolean", "default": False},
            },
            "required": ["id", "type", "center_mm", "radius_mm", "start_angle_deg", "sweep_deg"],
            "additionalProperties": False,
        },
        {
            "type": "object",
            "properties": {
                "id": {"type": "string", "minLength": 1, "maxLength": 128},
                "type": {"const": "ellipse"},
                "center_mm": dict(_POINT_2_SCHEMA),
                "major_radius_mm": {"type": "number", "exclusiveMinimum": 0},
                "minor_radius_mm": {"type": "number", "exclusiveMinimum": 0},
                "rotation_deg": {"type": "number", "minimum": 0, "exclusiveMaximum": 360},
                "is_reference": {"type": "boolean", "default": False},
            },
            "required": ["id", "type", "center_mm", "major_radius_mm", "minor_radius_mm", "rotation_deg"],
            "additionalProperties": False,
        },
        {
            "type": "object",
            "properties": {
                "id": {"type": "string", "minLength": 1, "maxLength": 128},
                "type": {"const": "elliptical_arc"},
                "center_mm": dict(_POINT_2_SCHEMA),
                "major_radius_mm": {"type": "number", "exclusiveMinimum": 0},
                "minor_radius_mm": {"type": "number", "exclusiveMinimum": 0},
                "rotation_deg": {"type": "number", "minimum": 0, "exclusiveMaximum": 360},
                "start_angle_deg": {"type": "number", "minimum": 0, "exclusiveMaximum": 360},
                "sweep_deg": {"type": "number", "exclusiveMinimum": -360, "exclusiveMaximum": 360, "not": {"const": 0}},
                "is_reference": {"type": "boolean", "default": False},
            },
            "required": ["id", "type", "center_mm", "major_radius_mm", "minor_radius_mm", "rotation_deg", "start_angle_deg", "sweep_deg"],
            "additionalProperties": False,
        },
        {
            "type": "object",
            "properties": {
                "id": {"type": "string", "minLength": 1, "maxLength": 128},
                "type": {"const": "spline"},
                "interpolation_points_mm": {
                    "type": "array", "items": dict(_POINT_2_SCHEMA), "minItems": 4, "maxItems": 256,
                },
                "degree": {"const": 3},
                "endpoint_condition": {"const": "unconstrained"},
                "is_reference": {"type": "boolean", "default": False},
            },
            "required": ["id", "type", "interpolation_points_mm", "degree", "endpoint_condition"],
            "additionalProperties": False,
        },
    ]
}


class _InvalidToolArguments(ValueError):
    """An MCP tool argument did not satisfy its strict input contract."""


ToolValidationError = _InvalidToolArguments


def _optional_feature_name(arguments: dict[str, Any]) -> str | None:
    if "feature_name" not in arguments or arguments["feature_name"] is None:
        return None
    raw = arguments["feature_name"]
    if not isinstance(raw, str):
        raise ToolValidationError("feature_name must be a string")
    if any(ch in ("\\", ":", "*") or ord(ch) < 0x20 for ch in raw):
        raise ToolValidationError("feature_name must not contain '\\', ':', '*', or control characters")
    try:
        raw.encode("utf-8", errors="strict")
    except UnicodeEncodeError as exc:
        raise ToolValidationError("feature_name must contain valid Unicode text") from exc
    normalized = unicodedata.normalize("NFC", raw.strip())
    if not 1 <= len(normalized) <= 128:
        raise ToolValidationError("feature_name must be 1 through 128 characters after trimming")
    try:
        normalized.encode("utf-8", errors="strict")
    except UnicodeEncodeError as exc:
        raise ToolValidationError("feature_name must contain valid Unicode text") from exc
    return normalized


def _empty_schema() -> dict[str, Any]:
    return {"type": "object", "properties": {}, "additionalProperties": False}


def _standalone_journal_support() -> dict[str, Any]:
    return {
        "implemented_languages": ["python"],
        "execution": "independent NX batch; existing NX/helper blocks dispatch",
        "tools": ["nx_run_journal", "nx_get_journal", "nx_terminate_journal"],
        "availability": "determined at dispatch by shared gate, persistent marker, processes, and local NX runner",
        "model_observation": "bounded open-part and Curves/Bodies/Features inventory at two instants",
        "unknown": "stale markers are cleaned automatically; use nx_terminate_journal to stop stuck run_journal.exe/supervisor subprocesses without touching ugraf.exe"
    }


def _helical_groove_support() -> dict[str, Any]:
    return {
        "operation": "operation.prepare_helical_groove",
        "availability_requires": ["model_helical_adapter_available", "model_helical_write_enabled"],
        "axis_choices": ["X", "Y", "Z"],
        "custom_axis_direction": "optional non-zero 3D world vector axis_direction (mutually exclusive with axis; normalized to unit vector)",
        "start_mm_definition": "signed axial offset from axis_origin_mm",
        "explicit_inputs": [
            "root_diameter_mm", "reference_diameter_mm", "outer_diameter_mm", "space_width_mm",
        ],
        "diameter_order": "0 < root_diameter_mm < reference_diameter_mm < outer_diameter_mm",
        "space_width_definition": "axial groove width at reference_diameter_mm",
        "half_width_profile": "w(r)=space_width_mm/2+(r-reference_diameter_mm/2)*tan(flank_angle_deg)",
        "flank_angle_range_deg": "[0, 45); 0 produces a straight-walled rectangular groove",
        "axis_direction": "positive selected axis or custom axis_direction; handedness determines angular travel sign",
        "maximum_length_to_lead_ratio": 50,
        "linear_dimensions_absolute_limit_mm": 1000000,
        "samples_per_turn": 96,
        "interpolation": "interpolated spline",
        "distance_tolerance_mm": 0.001,
        "profile_constraints": [
            "w(root_diameter_mm/2) > 0",
            "2*w(outer_diameter_mm/2) < lead_mm",
        ],
        "phase_range_deg": [-360, 360],
        "compatibility": "no NX2506 M4 exclusion and no UG11 upstream parameter-edit lockout",
    }


def _hole_schema() -> dict[str, Any]:
    # Each variant has its own properties so additionalProperties excludes fields
    # belonging to other kinds and depth modes.
    identifier = {"type": "string", "minLength": 1, "maxLength": 128, "pattern": r"\S"}
    positive = dict(_HELICAL_POSITIVE_MM_SCHEMA)
    common = {
        "operation_id": dict(_OPERATION_ID_SCHEMA), "ownership_id": identifier,
        "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA), "revision_id": identifier,
        "target_body_id": {"type": "string", "minLength": 1, "maxLength": 4096, "pattern": r"\S"},
        "position_mm": dict(_HELICAL_ORIGIN_3_SCHEMA),
        "direction": {**_VECTOR_3_SCHEMA, "not": {"const": [0, 0, 0]}},
    }
    kinds = {
        "simple": {"diameter_mm": positive},
        "counterbore": {"diameter_mm": positive, "counterbore_diameter_mm": positive, "counterbore_depth_mm": positive},
        "countersink": {"diameter_mm": positive, "countersink_diameter_mm": positive,
                        "countersink_angle_deg": {"type": "number", "exclusiveMinimum": 0, "exclusiveMaximum": 180}},
        "threaded": {"thread_standard": identifier, "thread_size": identifier, "radial_engage": identifier, "pitch_mm": positive,
                     "hand": dict(_HANDEDNESS_SCHEMA), "thread_depth_mm": positive},
    }
    variants = []
    for kind, fields in kinds.items():
        for depth_mode in ("blind", "through"):
            properties = {**common, "kind": {"const": kind}, "depth_mode": {"const": depth_mode}, **fields}
            if depth_mode == "blind":
                properties["hole_depth_mm"] = positive
            required = list(properties)
            if depth_mode == "blind":
                properties["tip_angle_deg"] = {
                    "anyOf": [{"type": "number", "minimum": 0, "exclusiveMaximum": 180}, {"type": "null"}],
                    "description": (
                        "Optional blind-hole tip angle in [0, 180) degrees (0 = flat-bottom blind hole, "
                        "default 118; null or omitted uses default). Forbidden on through holes."
                    ),
                }
            properties["feature_name"] = dict(_FEATURE_NAME_SCHEMA)
            variants.append({"type": "object", "properties": properties,
                             "required": required, "additionalProperties": False})
    return {"type": "object", "oneOf": variants}


def _v3_composition_step_schema() -> dict[str, Any]:
    frame_schema = {
        "type": "object",
        "properties": {
            "origin": dict(_ORIGIN_3_SCHEMA),
            "x_axis": dict(_VECTOR_3_SCHEMA),
            "y_axis": dict(_VECTOR_3_SCHEMA),
        },
        "required": ["origin", "x_axis", "y_axis"],
    }
    nullable_formula = {"anyOf": [{"type": "string", "minLength": 1, "maxLength": 200}, {"type": "null"}]}
    nullable_feature_name = {"anyOf": [dict(_FEATURE_NAME_SCHEMA), {"type": "null"}]}
    point_expr_row = {"type": "array", "minItems": 3, "maxItems": 3, "items": dict(_NONEMPTY_STRING_SCHEMA)}
    step_id_schema = {"type": "string", "minLength": 1, "maxLength": 128}
    edge_schema = {
        "type": "object",
        "oneOf": [
            {
                "properties": {
                    "kind": {"const": "line"},
                    "start": dict(_POINT_2_SCHEMA),
                    "end": dict(_POINT_2_SCHEMA),
                    "point_expressions": {
                        "anyOf": [{"type": "array", "minItems": 2, "maxItems": 2, "items": dict(point_expr_row)}, {"type": "null"}],
                    },
                },
                "required": ["kind", "start", "end"],
            },
            {
                "properties": {
                    "kind": {"const": "arc"},
                    "start": dict(_POINT_2_SCHEMA),
                    "mid": dict(_POINT_2_SCHEMA),
                    "end": dict(_POINT_2_SCHEMA),
                    "point_expressions": {
                        "anyOf": [{"type": "array", "minItems": 3, "maxItems": 3, "items": dict(point_expr_row)}, {"type": "null"}],
                    },
                },
                "required": ["kind", "start", "mid", "end"],
            },
            {
                "properties": {
                    "kind": {"const": "circle"},
                    "center": dict(_POINT_2_SCHEMA),
                    "radius": {"type": "number", "exclusiveMinimum": 0},
                    "radius_expression": {"anyOf": [dict(_NONEMPTY_STRING_SCHEMA), {"type": "null"}]},
                },
                "required": ["kind", "center", "radius"],
            },
            {
                "properties": {
                    "kind": {"const": "spline"},
                    "order": {"type": "integer", "minimum": 2},
                    "knots": {"type": "array", "minItems": 1, "items": dict(_NUMBER_SCHEMA)},
                    "poles": {
                        "type": "array",
                        "minItems": 1,
                        "items": {"type": "array", "minItems": 3, "maxItems": 3, "items": dict(_NUMBER_SCHEMA)},
                    },
                    "active_range": {
                        "anyOf": [{"type": "array", "minItems": 2, "maxItems": 2, "items": dict(_NUMBER_SCHEMA)}, {"type": "null"}],
                    },
                    "method": {"anyOf": [{"type": "string", "minLength": 1}, {"type": "null"}]},
                    "pole_expressions": {
                        "anyOf": [{"type": "array", "minItems": 1, "items": dict(point_expr_row)}, {"type": "null"}],
                    },
                },
                "required": ["kind", "order", "knots", "poles"],
            },
        ],
    }
    return {
        "type": "object",
        "oneOf": [
            {
                "properties": {
                    "id": dict(step_id_schema),
                    "kind": {"const": "expression"},
                    "name": {"type": "string", "minLength": 1, "maxLength": 128},
                    "formula": {"type": "string", "minLength": 1, "maxLength": 200},
                    "unit": {"anyOf": [{"type": "string", "enum": ["mm", "rad", "1"]}, {"type": "null"}]},
                },
                "required": ["id", "kind", "name", "formula"],
            },
            {
                "properties": {
                    "id": dict(step_id_schema),
                    "kind": {"const": "extrude"},
                    "feature_name": dict(nullable_feature_name),
                    "frame": dict(frame_schema),
                    "edges": {"type": "array", "minItems": 1, "items": dict(edge_schema)},
                    "direction": dict(_VECTOR_3_SCHEMA),
                    "start": dict(_NUMBER_SCHEMA),
                    "end": dict(_NUMBER_SCHEMA),
                    "start_formula": dict(nullable_formula),
                    "end_formula": dict(nullable_formula),
                },
                "required": ["id", "kind", "frame", "edges", "direction", "start", "end"],
            },
            {
                "properties": {
                    "id": dict(step_id_schema),
                    "kind": {"const": "revolve"},
                    "feature_name": dict(nullable_feature_name),
                    "frame": dict(frame_schema),
                    "edges": {"type": "array", "minItems": 1, "items": dict(edge_schema)},
                    "axis_point": dict(_ORIGIN_3_SCHEMA),
                    "axis_direction": dict(_VECTOR_3_SCHEMA),
                    "start_degrees": dict(_NUMBER_SCHEMA),
                    "end_degrees": dict(_NUMBER_SCHEMA),
                    "axis_points_expressions": {
                        "anyOf": [{"type": "array", "minItems": 2, "maxItems": 2, "items": dict(point_expr_row)}, {"type": "null"}],
                    },
                    "start_formula": dict(nullable_formula),
                    "end_formula": dict(nullable_formula),
                },
                "required": ["id", "kind", "frame", "edges", "axis_point", "axis_direction", "start_degrees", "end_degrees"],
            },
            {
                "properties": {
                    "id": dict(step_id_schema),
                    "kind": {"const": "prism"},
                    "feature_name": dict(nullable_feature_name),
                    "origin": dict(_ORIGIN_3_SCHEMA),
                    "x_axis": dict(_VECTOR_3_SCHEMA),
                    "y_axis": dict(_VECTOR_3_SCHEMA),
                    "lengths": {
                        "type": "array",
                        "minItems": 3,
                        "maxItems": 3,
                        "items": {"type": "number", "exclusiveMinimum": 0},
                    },
                },
                "required": ["id", "kind", "origin", "x_axis", "y_axis", "lengths"],
            },
            {
                "properties": {
                    "id": dict(step_id_schema),
                    "kind": {"const": "boolean"},
                    "feature_name": dict(nullable_feature_name),
                    "operation": {"type": "string", "enum": ["unite", "subtract", "intersect"]},
                    "target": dict(step_id_schema),
                    "tools": {"type": "array", "minItems": 1, "items": dict(step_id_schema)},
                    "retain_tools": {"type": "boolean"},
                },
                "required": ["id", "kind", "operation", "target", "tools", "retain_tools"],
            },
        ],
    }


def _sketch_corner_schema() -> dict[str, Any]:
    return {
        "type": "object",
        "properties": {
            "operation_id": dict(_OPERATION_ID_SCHEMA),
            "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
            "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
            "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
            "sketch_id": dict(_NONEMPTY_STRING_SCHEMA),
            "kind": {"type": "string", "enum": ["fillet", "chamfer"]},
            "curve1_id": {"type": "string", "minLength": 1, "maxLength": 128},
            "curve2_id": {"type": "string", "minLength": 1, "maxLength": 128},
            "curve1_end": {"type": "string", "enum": ["start", "end"]},
            "curve2_end": {"type": "string", "enum": ["start", "end"]},
            "radius_mm": {"type": "number", "exclusiveMinimum": 0},
            "distance1_mm": {"type": "number", "exclusiveMinimum": 0},
            "distance2_mm": {"type": "number", "exclusiveMinimum": 0},
            "angle_deg": {"type": "number", "exclusiveMinimum": 0, "exclusiveMaximum": 180},
        },
        "required": [
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
            "kind", "curve1_id", "curve2_id", "curve1_end", "curve2_end",
        ],
        "allOf": [
            {
                "if": {"properties": {"kind": {"const": "fillet"}}, "required": ["kind"]},
                "then": {
                    "required": ["radius_mm"],
                    "not": {"anyOf": [
                        {"required": ["distance1_mm"]},
                        {"required": ["distance2_mm"]},
                        {"required": ["angle_deg"]},
                    ]},
                },
            },
            {
                "if": {"properties": {"kind": {"const": "chamfer"}}, "required": ["kind"]},
                "then": {
                    "required": ["distance1_mm"],
                    "oneOf": [
                        {"required": ["distance2_mm"], "not": {"required": ["angle_deg"]}},
                        {"required": ["angle_deg"], "not": {"required": ["distance2_mm"]}},
                    ],
                    "not": {"required": ["radius_mm"]},
                },
            },
        ],
        "additionalProperties": False,
    }


def _sketch_offset_schema() -> dict[str, Any]:
    return {
        "type": "object",
        "properties": {
            "operation_id": dict(_OPERATION_ID_SCHEMA),
            "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
            "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
            "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
            "sketch_id": dict(_NONEMPTY_STRING_SCHEMA),
            "curve_chain": {
                "type": "array",
                "minItems": 1,
                "maxItems": 256,
                "items": {
                    "type": "object",
                    "properties": {
                        "curve_id": {"type": "string", "minLength": 1, "maxLength": 4096},
                        "direction": {"type": "string", "enum": ["forward", "reverse"]},
                    },
                    "required": ["curve_id", "direction"],
                    "additionalProperties": False,
                },
            },
            "distance_mm": {"type": "number", "exclusiveMinimum": 0},
            "side": {"type": "string", "enum": ["left", "right"]},
            "retain_original": {"type": "boolean", "const": True},
            "join_mode": {"type": "string", "enum": ["extension", "arc"]},
            "copy_count": {
                "type": "integer",
                "minimum": 1,
                "maximum": 64,
                "default": 1,
                "description": "Optional number of offset copies (1 to 64, default 1).",
            },
            "symmetric": {
                "type": "boolean",
                "default": False,
                "description": "When true, offsets symmetrically to both sides of the curve chain (default false).",
            },
        },
        "required": [
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
            "curve_chain", "distance_mm", "side", "retain_original", "join_mode",
        ],
        "additionalProperties": False,
    }


def _sketch_pattern_schema() -> dict[str, Any]:
    mode_fields = {
        "linear": ["direction_xy", "spacing_mm", "instance_count"],
        "rectangular": ["direction_x_xy", "direction_y_xy", "spacing_x_mm", "spacing_y_mm", "count_x", "count_y"],
        "circular": ["center_xy", "angle_step_deg", "instance_count"],
        "mirror": ["axis_curve_id", "axis_origin_xy", "axis_direction_xy"],
    }
    all_mode_fields = {field for fields in mode_fields.values() for field in fields}
    properties: dict[str, Any] = {
        "operation_id": dict(_OPERATION_ID_SCHEMA),
        "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
        "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
        "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
        "sketch_id": dict(_NONEMPTY_STRING_SCHEMA),
        "source_curve_ids": {
            "type": "array", "minItems": 1, "maxItems": 256,
            "items": {"type": "string", "minLength": 1, "maxLength": 4096},
            "uniqueItems": True,
        },
        "mode": {"type": "string", "enum": list(mode_fields)},
        "direction_xy": dict(_POINT_2_SCHEMA),
        "spacing_mm": {"type": "number", "exclusiveMinimum": 0},
        "instance_count": {"type": "integer", "minimum": 2, "maximum": 256},
        "direction_x_xy": dict(_POINT_2_SCHEMA),
        "direction_y_xy": dict(_POINT_2_SCHEMA),
        "spacing_x_mm": {"type": "number", "exclusiveMinimum": 0},
        "spacing_y_mm": {"type": "number", "exclusiveMinimum": 0},
        "count_x": {"type": "integer", "minimum": 1, "maximum": 256},
        "count_y": {"type": "integer", "minimum": 1, "maximum": 256},
        "center_xy": dict(_POINT_2_SCHEMA),
        "angle_step_deg": {
            "type": "number", "exclusiveMinimum": -360, "exclusiveMaximum": 360,
            "not": {"const": 0},
        },
        "axis_curve_id": {
            "type": "string",
            "minLength": 1,
            "maxLength": 4096,
            "description": "Sketch curve ID used as mirror axis (mutually exclusive with axis_origin_xy/axis_direction_xy).",
        },
        "axis_origin_xy": {
            **dict(_POINT_2_SCHEMA),
            "description": "Custom mirror axis origin [x, y] in sketch-local mm (paired with axis_direction_xy; mutually exclusive with axis_curve_id).",
        },
        "axis_direction_xy": {
            **dict(_POINT_2_SCHEMA),
            "description": "Custom nonzero mirror axis direction [dx, dy] in sketch-local coordinates (norm > 1e-9; mutually exclusive with axis_curve_id).",
        },
    }
    all_of: list[dict[str, Any]] = []
    for mode, fields in mode_fields.items():
        unused_fields = sorted(all_mode_fields - set(fields))
        if mode == "mirror":
            all_of.append({
                "if": {"properties": {"mode": {"const": "mirror"}}, "required": ["mode"]},
                "then": {
                    "oneOf": [
                        {
                            "required": ["axis_curve_id"],
                            "not": {"anyOf": [{"required": ["axis_origin_xy"]}, {"required": ["axis_direction_xy"]}]},
                        },
                        {
                            "required": ["axis_origin_xy", "axis_direction_xy"],
                            "not": {"required": ["axis_curve_id"]},
                        },
                    ],
                    "not": {"anyOf": [{"required": [field]} for field in unused_fields]},
                },
            })
        else:
            all_of.append({
                "if": {"properties": {"mode": {"const": mode}}, "required": ["mode"]},
                "then": {
                    "required": fields,
                    "not": {"anyOf": [{"required": [field]} for field in unused_fields]},
                },
            })
    return {
        "type": "object",
        "properties": properties,
        "required": [
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
            "source_curve_ids", "mode",
        ],
        "allOf": all_of,
        "additionalProperties": False,
    }


def _sketch_projection_schema() -> dict[str, Any]:
    return {
        "type": "object",
        "properties": {
            "operation_id": dict(_OPERATION_ID_SCHEMA),
            "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
            "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
            "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
            "sketch_id": dict(_NONEMPTY_STRING_SCHEMA),
            "source_curve_ids": {
                "type": "array", "minItems": 1, "maxItems": 256,
                "items": dict(_NONEMPTY_STRING_SCHEMA),
                "uniqueItems": True,
            },
            "direction_xyz": dict(_VECTOR_3_SCHEMA),
            "associative": {"type": "boolean"},
        },
        "required": [
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
            "source_curve_ids", "direction_xyz", "associative",
        ],
        "additionalProperties": False,
    }


def _sketch_reference_conversion_schema() -> dict[str, Any]:
    return {
        "type": "object",
        "properties": {
            "operation_id": dict(_OPERATION_ID_SCHEMA),
            "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
            "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
            "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
            "sketch_id": dict(_NONEMPTY_STRING_SCHEMA),
            "object_ids": {
                "type": "array", "minItems": 1, "maxItems": 256,
                "items": dict(_NONEMPTY_STRING_SCHEMA),
                "uniqueItems": True,
            },
            "target_state": {"type": "string", "enum": ["reference", "active"]},
        },
        "required": [
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
            "object_ids", "target_state",
        ],
        "additionalProperties": False,
    }


TOOLS: list[dict[str, Any]] = [
    {
        "name": "nx_ensure_ready",
        "title": "Prepare NX connection",
        "description": (
            "Explicitly prepares the configured NX connection with a startup/probe budget up to "
            "30 seconds, plus bounded helper cleanup. "
            "Reuses a connected NX session; otherwise (when allow_launch is true, the default) the "
            "optional launch profile starts a dedicated NX GUI with the installed startup bridge. "
            "Pass allow_launch=false for a probe-only check without launching NX. "
            "Returns READY, STARTING, NEEDS_MANUAL_ACTION, or FAILED. Existing user NX sessions "
            "and license dialogs are never closed. This does not take ownership, open a model, or "
            "replay model writes. Call before nx_takeover."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "allow_launch": {
                    "type": "boolean",
                    "default": True,
                    "description": "When true (default), automatically launches the configured NX startup profile if no live bridge is connected. Pass false for a probe-only check.",
                },
            },
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": False,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_get_capabilities",
        "title": "NX bridge capabilities",
        "description": (
            "Returns UG-Modeling-plugins V2 bridge capabilities, active-operation count, and write-halt state. "
            "Model writes require model_write_enabled=true for an AI_OWNED session with writes_halted=false; "
            "supported operations, geometry, units, and constraints are listed in model_write_support, "
            "model_native_geometry_support, model_v3_composition_write_support, and model_save_copy_support. "
            "Per-family *_adapter_available and *_write_enabled flags report live support for datum planes, "
            "sketches, sketch edits (corner, offset, pattern, projection, reference_conversion), extrude, "
            "revolve, sweep, boolean, chamfer, edge_blend, feature_mirror, feature_pattern, hole, helical "
            "thread/groove, spatial_curve, v3_composition, and save options. "
            "Use nx_takeover (defaults to authorize=true and artifact_scope='current_work_part' with PID/"
            "session_epoch guard) to take ownership, and nx_unfreeze to clear a write halt. Read-only calls "
            "never freeze writes."
        ),
        "inputSchema": _empty_schema(),
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_bridge_status",
        "title": "Local bridge status",
        "description": (
            "Returns cached local bridge status only, including pid, session_epoch, model_write_enabled, "
            "writes_halted, write_halt_reason, and active_operations so write freezes and unknown outcomes "
            "are visible. Read-only errors do not freeze writes; call nx_unfreeze to clear any write halt. "
            "It does not read or change NX model data."
        ),
        "inputSchema": _empty_schema(),
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_bridge_ping",
        "title": "Local bridge diagnostic ping",
        "description": (
            "Sends a diagnostic ping with the caller-provided nonce. The ping does not read or "
            "change NX model data. Nonce length must be 1 through 128 characters."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "nonce": {"type": "string", "minLength": 1, "maxLength": 128},
            },
            "required": ["nonce"],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_takeover",
        "title": "Take NX session ownership",
        "description": (
            "Requests AI ownership of the connected NX session. All parameters are optional: "
            "authorize defaults to true (explicit false is rejected), artifact_scope defaults to "
            "current_work_part (both current_work_part and saved_independent_copy support full "
            "modeling writes when the work part is writable), expected_part_path defaults to '' "
            "(required non-empty only for saved_independent_copy), and omitted expected_pid / "
            "expected_session_epoch are automatically bound from the live bridge status. "
            "When expected_pid or expected_session_epoch is explicitly supplied, it is strictly "
            "validated against the live NX process to prevent targeting the wrong window."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "expected_pid": {
                    "type": "integer",
                    "minimum": 1,
                    "description": "Optional NX process ID; auto-queried from live bridge status when omitted.",
                },
                "expected_session_epoch": {
                    "type": "string",
                    "minLength": 3,
                    "maxLength": 40,
                    "pattern": "^[1-9][0-9]*:[1-9][0-9]*$",
                    "description": "Optional canonical pid:UTC-start-ticks process generation; auto-filled from live bridge status when omitted.",
                },
                "expected_part_path": {
                    "type": "string",
                    "maxLength": 4096,
                    "default": "",
                    "description": "Optional part file path; defaults to '' and is required non-empty only when artifact_scope is saved_independent_copy.",
                },
                "artifact_scope": {
                    "type": "string",
                    "enum": ["current_work_part", "saved_independent_copy"],
                    "default": "current_work_part",
                    "description": "Target scope (defaults to current_work_part; both scopes support modeling writes when writable).",
                },
                "authorize": {
                    "type": "boolean",
                    "default": True,
                    "description": "Takeover authorization flag (defaults to true; explicit false is rejected).",
                },
            },
            "required": [],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_return",
        "title": "Return NX session ownership",
        "description": "Returns AI ownership of the NX session identified by ownership_id and binding_epoch. Always executes cleanly even if writes were halted.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "ownership_id": {"type": "string", "minLength": 1},
                "binding_epoch": {"type": "integer", "minimum": 1},
            },
            "required": ["ownership_id", "binding_epoch"],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_unfreeze",
        "title": "Unfreeze NX bridge writes",
        "description": (
            "Clears bridge write-halt / UNKNOWN_FROZEN state and local client unknown-operation "
            "locks so modeling writes can resume cleanly after investigating a timeout or error. "
            "Does not close NX or drop session ownership."
        ),
        "inputSchema": _empty_schema(),
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": False,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_get_session",
        "title": "Get NX session",
        "description": "Reads session metadata (NX version, session_epoch, load instance, and active Work Part identity) for ownership_id and binding_epoch. Read-only; enabled while the session is AI_OWNED and never triggers a write halt.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "ownership_id": {"type": "string", "minLength": 1},
                "binding_epoch": {"type": "integer", "minimum": 1},
            },
            "required": ["ownership_id", "binding_epoch"],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_inspect_part",
        "title": "Inspect NX part",
        "description": "Reads the owned NX part inventory (units, bodies, faces, edges, features, datum planes, sketches, curves, and expressions) for ownership_id and binding_epoch. Read-only; enabled while the session is AI_OWNED and never triggers a write halt.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "ownership_id": {"type": "string", "minLength": 1},
                "binding_epoch": {"type": "integer", "minimum": 1},
            },
            "required": ["ownership_id", "binding_epoch"],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_inspect_reference",
        "title": "Inspect reference inventory",
        "description": "Read the owned part and selected body with two native samples. The revision is cached and is not refreshed; equality covers only reported fields, not full geometry. Identifiers are session-local. Multiple bodies require explicit selection. Read-only errors return normal errors without freezing writes or locking nx_return.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
                "snapshot_id": dict(_NONEMPTY_STRING_SCHEMA),
                "body_id": dict(_NONEMPTY_STRING_SCHEMA),
                "detail": {
                    "type": "object",
                    "description": "Optional bounded analytic and selected complex face read by semantic descriptors; settings are not design tolerances.",
                    "properties": {
                        "match_linear": {"type": "number", "exclusiveMinimum": 0},
                        "curve_tolerance": {"type": "number", "exclusiveMinimum": 0},
                        "surface_tolerance": {"type": "number", "exclusiveMinimum": 0},
                        "selectors": {"type": "array", "minItems": 1, "maxItems": 2, "items": {
                            "type": "object", "properties": {
                                "label": {"type": "string", "minLength": 1, "maxLength": 128},
                                "uf_type": {"type": "integer", "enum": [16, 17, 18, 19, 20, 22]},
                                "surface_type": {"type": "string", "enum": ["Cylindrical", "Conical", "Spherical", "SurfaceOfRevolution", "Swept", "Planar"]},
                                "bounding_box": {"type": "array", "minItems": 6, "maxItems": 6, "items": {"type": "number"}},
                                "edge_count": {"type": "integer", "minimum": 0}},
                            "required": ["label", "uf_type", "surface_type", "bounding_box", "edge_count"],
                            "additionalProperties": False}},
                    },
                    "required": ["match_linear", "curve_tolerance", "surface_tolerance", "selectors"],
                    "additionalProperties": False,
                },
            },
            "required": ["ownership_id", "binding_epoch", "revision_id", "snapshot_id"],
            "additionalProperties": False,
        },
        "annotations": {"readOnlyHint": True, "destructiveHint": False, "idempotentHint": True, "openWorldHint": False},
    },
    {
        "name": "nx_query_faces",
        "title": "Query NX faces",
        "description": (
            "Searches faces in the owned NX part across solid and sheet bodies using a natural-language "
            "directional planar selector, or pass an exact enumeration selector: 'all_planar', "
            "'all_cylindrical', 'all_conical', or 'all_faces'. Enumeration returns candidate records "
            "including surface_type, origin_mm, normal_world, axis_world, radius_mm, half_angle_rad, "
            "half_angle_deg, bbox_mm, face_id (and face_journal_id), current-session face_tag, body_id, "
            "and body_type ('solid' or 'sheet') for explicit support-face selection in nx_prepare_sketch "
            "and nx_prepare_datum_plane. When a JournalIdentifier repeats, pass both as support_face_id "
            "and support_face_tag in the same session and revision; face_tag is not persistent across "
            "reopen. Other selectors are passed to the model query unchanged; ambiguous and unsupported "
            "selectors are reported by the backend for clarification. Optional body_id scopes the search "
            "to one solid or sheet body. This is a read-only model query and never triggers a write halt."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
                "selector": {
                    **dict(_NONEMPTY_STRING_SCHEMA),
                    "description": (
                        "Directional planar selector or exact enumeration selector: "
                        "'all_planar', 'all_cylindrical', 'all_conical', or 'all_faces'."
                    ),
                },
                "body_id": {
                    **dict(_NONEMPTY_STRING_SCHEMA),
                    "description": "Optional solid or sheet body JournalIdentifier to scope the face query.",
                },
            },
            "required": ["ownership_id", "binding_epoch", "revision_id", "selector"],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_inspect_sketch",
        "title": "Inspect NX sketch",
        "description": "Reads sketch_id (curves, constraints, dimensions, reference states, and solver status) from the owned NX part identified by ownership_id and binding_epoch. Read-only; enabled while the session is AI_OWNED and never triggers a write halt.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "ownership_id": {"type": "string", "minLength": 1},
                "binding_epoch": {"type": "integer", "minimum": 1},
                "sketch_id": {"type": "string", "minLength": 1},
            },
            "required": ["ownership_id", "binding_epoch", "sketch_id"],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_get_operation",
        "title": "Get NX operation",
        "description": "Returns the current record for a caller-supplied operation_id, including terminal or unknown status.",
        "inputSchema": {
            "type": "object",
            "properties": {"operation_id": dict(_OPERATION_ID_SCHEMA)},
            "required": ["operation_id"],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_cancel_operation",
        "title": "Cancel NX operation",
        "description": "Requests cancellation of a queued cancellable operation by operation_id and returns its operation record.",
        "inputSchema": {
            "type": "object",
            "properties": {"operation_id": dict(_OPERATION_ID_SCHEMA)},
            "required": ["operation_id"],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": False,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_prepare_datum_plane",
        "title": "Prepare NX datum plane",
        "description": (
            "Prepares a reusable datum plane from the legacy world-coordinate origin_mm, normal, and "
            "x_axis frame or as an associative signed offset from exactly one support_datum_plane_id "
            "(standalone DatumPlane or DATUM_CSYS internal plane via plane JID, '<csys_id>:<plane_id>', "
            "or '<csys_id>:<XY|YZ|XZ>') or planar support_face_id (on a solid or sheet body). "
            "support_face_tag may be paired with support_face_id to disambiguate a repeated face "
            "JournalIdentifier in the current NX session; it is session-scoped and must not be reused "
            "after reopening the part. Offset distance_mm is signed millimeters along the reference's "
            "native normal; zero and negative distances are allowed. It can also create an associative "
            "angle plane from exactly one support datum plane (including DATUM_CSYS internal planes) or "
            "solid/sheet planar face, using axis_line_id to identify a native NX Line or a solid/sheet "
            "linear Edge (edge JID or 'tag:<edge_tag>') and angle_deg as a signed angle in degrees. The "
            "axis line or linear edge must lie in the reference plane; positive angles follow the "
            "right-hand rule around Line.StartPoint to Line.EndPoint (or Edge.GetVertices first to "
            "second vertex). Angle values from -180 through 180 degrees, including zero, are accepted. "
            "It can also create an associative plane from exactly two current-part native NX Lines or "
            "solid/sheet linear Edges selected by line1_id and line2_id (JID or 'tag:<edge_tag>'). "
            "Nonparallel lines/edges must intersect as infinite lines; parallel ones are accepted only "
            "when distinct and coplanar. Repeated, coincident, degenerate, skew, or non-linear objects "
            "are rejected. Fixed, offset, angle, and two-line inputs cannot be mixed. "
            "Dimensions use plain numeric-constant native NX expressions (p#=<num>) by default, and "
            "optional feature_name sets a semantic Chinese feature-tree name. "
            "When execute=false (default), returns a preview plan without modifying the model (execute "
            "with nx_execute_plan, where wait=true by default). Pass execute=true to prepare, execute, "
            "wait for completion, and refresh the live NX viewport (RefreshViews) in one step."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
                "origin_mm": dict(_ORIGIN_3_SCHEMA),
                "normal": dict(_VECTOR_3_SCHEMA),
                "x_axis": dict(_VECTOR_3_SCHEMA),
                "support_datum_plane_id": {
                    **dict(_NONEMPTY_STRING_SCHEMA),
                    "description": (
                        "DatumPlane JournalIdentifier or DATUM_CSYS internal plane identifier "
                        "(plane JID, '<csys_id>:<plane_id>', or '<csys_id>:<XY|YZ|XZ>')."
                    ),
                },
                "support_face_id": {
                    **dict(_NONEMPTY_STRING_SCHEMA),
                    "description": "Planar face JournalIdentifier on a solid or sheet body.",
                },
                "support_face_tag": dict(_NONEMPTY_STRING_SCHEMA),
                "distance_mm": dict(_NUMBER_SCHEMA),
                "axis_line_id": {
                    **dict(_NONEMPTY_STRING_SCHEMA),
                    "description": "Native NX Line JID or solid/sheet linear Edge identifier (edge JID or 'tag:<edge_tag>').",
                },
                "angle_deg": dict(_NUMBER_SCHEMA),
                "line1_id": {
                    **dict(_NONEMPTY_STRING_SCHEMA),
                    "description": "First native NX Line JID or solid/sheet linear Edge identifier (edge JID or 'tag:<edge_tag>').",
                },
                "line2_id": {
                    **dict(_NONEMPTY_STRING_SCHEMA),
                    "description": "Second native NX Line JID or solid/sheet linear Edge identifier (edge JID or 'tag:<edge_tag>').",
                },
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": ["operation_id", "ownership_id", "binding_epoch", "revision_id"],
            "oneOf": [
                {
                    "required": ["origin_mm", "normal", "x_axis"],
                    "not": {"anyOf": [
                        {"required": ["support_datum_plane_id"]},
                        {"required": ["support_face_id"]},
                        {"required": ["support_face_tag"]},
                        {"required": ["distance_mm"]},
                        {"required": ["axis_line_id"]},
                        {"required": ["angle_deg"]},
                        {"required": ["line1_id"]},
                        {"required": ["line2_id"]},
                    ]},
                },
                {
                    "required": ["support_datum_plane_id", "distance_mm"],
                    "not": {"anyOf": [
                        {"required": ["support_face_id"]},
                        {"required": ["support_face_tag"]},
                        {"required": ["origin_mm"]},
                        {"required": ["normal"]},
                        {"required": ["x_axis"]},
                        {"required": ["axis_line_id"]},
                        {"required": ["angle_deg"]},
                        {"required": ["line1_id"]},
                        {"required": ["line2_id"]},
                    ]},
                },
                {
                    "required": ["support_face_id", "distance_mm"],
                    "not": {"anyOf": [
                        {"required": ["support_datum_plane_id"]},
                        {"required": ["origin_mm"]},
                        {"required": ["normal"]},
                        {"required": ["x_axis"]},
                        {"required": ["axis_line_id"]},
                        {"required": ["angle_deg"]},
                        {"required": ["line1_id"]},
                        {"required": ["line2_id"]},
                    ]},
                },
                {
                    "required": ["support_datum_plane_id", "axis_line_id", "angle_deg"],
                    "not": {"anyOf": [
                        {"required": ["support_face_id"]},
                        {"required": ["support_face_tag"]},
                        {"required": ["distance_mm"]},
                        {"required": ["origin_mm"]},
                        {"required": ["normal"]},
                        {"required": ["x_axis"]},
                        {"required": ["line1_id"]},
                        {"required": ["line2_id"]},
                    ]},
                },
                {
                    "required": ["support_face_id", "axis_line_id", "angle_deg"],
                    "not": {"anyOf": [
                        {"required": ["support_datum_plane_id"]},
                        {"required": ["distance_mm"]},
                        {"required": ["origin_mm"]},
                        {"required": ["normal"]},
                        {"required": ["x_axis"]},
                        {"required": ["line1_id"]},
                        {"required": ["line2_id"]},
                    ]},
                },
                {
                    "required": ["line1_id", "line2_id"],
                    "not": {"anyOf": [
                        {"required": ["origin_mm"]},
                        {"required": ["normal"]},
                        {"required": ["x_axis"]},
                        {"required": ["support_datum_plane_id"]},
                        {"required": ["support_face_id"]},
                        {"required": ["support_face_tag"]},
                        {"required": ["distance_mm"]},
                        {"required": ["axis_line_id"]},
                        {"required": ["angle_deg"]},
                    ]},
                },
            ],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_prepare_sketch",
        "title": "Prepare NX native sketch",
        "description": (
            "Prepares a sketch in a free frame, on an explicitly identified solid or sheet planar support "
            "face, or on an identified datum plane (standalone DatumPlane or DATUM_CSYS internal plane) "
            "using local millimeter coordinates. A free frame uses origin_mm, "
            "normal, and x_axis. Explicit face support (face_frame) uses support_face_id, origin_mm, and "
            "x_axis, with optional support_face_tag to disambiguate a repeated face JournalIdentifier in "
            "the current NX session; the tag is session-scoped and must not be reused after reopening the "
            "part. Its normal comes from the face, may be scoped by support_body_id, and origin_mm is "
            "automatically projected onto the face plane (origins outside the face boundary or at a hole "
            "center are allowed). Datum support uses support_datum_plane_id (DatumPlane or DATUM_CSYS "
            "internal plane) and x_axis; its normal comes "
            "from the datum, and optional origin_mm defaults to the datum origin. Legacy XY/XZ/YZ plus "
            "origin_mm and selector-based support_face_selector modes remain available, including "
            "face_origin_offset_mm; selector_face supports general non-box planar faces with zero edge "
            "margin. geometries may be omitted or empty to prepare an empty sketch; up to 256 geometry "
            "records are supported, including line segments, rectangles, circles, circular arcs, "
            "ellipses, elliptical arcs, and cubic interpolating splines. Every geometry record accepts "
            "optional is_reference (boolean, default false) to create construction/reference geometry; "
            "intersecting reference lines (is_reference=true) are allowed and excluded from active "
            "profile checks. Arc angles use the sketch-local +X axis and signed counterclockwise sweep; "
            "ellipse angles use the ellipse parameter angle. Spline input contains 4 through 256 "
            "interpolation points, uses a nonperiodic degree-3 chord-length fit, and uses "
            "endpoint_condition='unconstrained' with no endpoint tangent or curvature condition. Multiple "
            "closed contours can select constraint_mode='geometry_only' to create native geometry without "
            "Sketch constraints; the default 'legacy_driving' mode creates Driving dimensions for lines, "
            "rectangles, and circles using native NX numeric-constant system expressions (p#=<num>, "
            "without renaming to custom expression names or formula links) so dimensions stay directly "
            "double-click editable in NX; named or formula expressions are opt-in only when parametric "
            "linkage is explicitly requested. Optional feature_name sets a semantic Chinese feature-tree name. "
            "NX solver errors and OverConstrained sketches are always rejected. Multiple closed contours, "
            "holes, and open sketch geometry are checked against NX geometry and section behavior after "
            "execution; adding curves alone does not claim a valid region. "
            "When execute=false (default), returns a preview plan without modifying the model (execute "
            "with nx_execute_plan). Pass execute=true to prepare, execute, wait for completion, and "
            "refresh the live NX viewport (RefreshViews) in one step."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
                "plane": {"type": "string", "enum": ["XY", "XZ", "YZ"]},
                "origin_mm": dict(_ORIGIN_3_SCHEMA),
                "normal": dict(_VECTOR_3_SCHEMA),
                "x_axis": dict(_VECTOR_3_SCHEMA),
                "support_face_selector": dict(_NONEMPTY_STRING_SCHEMA),
                "support_face_id": dict(_NONEMPTY_STRING_SCHEMA),
                "support_face_tag": dict(_NONEMPTY_STRING_SCHEMA),
                "support_datum_plane_id": dict(_NONEMPTY_STRING_SCHEMA),
                "support_body_id": dict(_NONEMPTY_STRING_SCHEMA),
                "face_origin_offset_mm": {**dict(_POINT_2_SCHEMA), "default": [0, 0]},
                "constraint_mode": {"type": "string", "enum": ["legacy_driving", "geometry_only"], "default": "legacy_driving"},
                "geometries": {
                    "type": "array",
                    "items": _NATIVE_GEOMETRY_SCHEMA,
                    "minItems": 0,
                    "maxItems": 256,
                },
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": [
                "operation_id", "ownership_id", "binding_epoch", "revision_id",
            ],
            "oneOf": [
                {
                    "required": ["plane", "origin_mm"],
                    "not": {"anyOf": [
                        {"required": ["normal"]},
                        {"required": ["x_axis"]},
                        {"required": ["support_face_selector"]},
                        {"required": ["support_face_id"]},
                        {"required": ["support_face_tag"]},
                        {"required": ["support_datum_plane_id"]},
                        {"required": ["face_origin_offset_mm"]},
                        {"required": ["support_body_id"]},
                    ]},
                },
                {
                    "required": ["support_face_selector"],
                    "not": {"anyOf": [
                        {"required": ["plane"]},
                        {"required": ["origin_mm"]},
                        {"required": ["normal"]},
                        {"required": ["x_axis"]},
                        {"required": ["support_face_id"]},
                        {"required": ["support_face_tag"]},
                        {"required": ["support_datum_plane_id"]},
                    ]},
                },
                {
                    "required": ["origin_mm", "normal", "x_axis"],
                    "not": {"anyOf": [
                        {"required": ["plane"]},
                        {"required": ["support_face_selector"]},
                        {"required": ["support_face_id"]},
                        {"required": ["support_face_tag"]},
                        {"required": ["support_datum_plane_id"]},
                        {"required": ["support_body_id"]},
                        {"required": ["face_origin_offset_mm"]},
                    ]},
                },
                {
                    "required": ["support_face_id", "origin_mm", "x_axis"],
                    "not": {"anyOf": [
                        {"required": ["plane"]},
                        {"required": ["support_face_selector"]},
                        {"required": ["support_datum_plane_id"]},
                        {"required": ["normal"]},
                        {"required": ["face_origin_offset_mm"]},
                    ]},
                },
                {
                    "required": ["support_datum_plane_id", "x_axis"],
                    "not": {"anyOf": [
                        {"required": ["plane"]},
                        {"required": ["support_face_selector"]},
                        {"required": ["support_face_id"]},
                        {"required": ["support_face_tag"]},
                        {"required": ["support_body_id"]},
                        {"required": ["normal"]},
                        {"required": ["face_origin_offset_mm"]},
                    ]},
                },
            ],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_prepare_sketch_corner",
        "title": "Prepare NX sketch fillet or chamfer",
        "description": (
            "Prepares a preview plan for a fillet or chamfer between two explicitly selected sketch curves. "
            "Use curve IDs from nx_inspect_sketch and select each curve's start or end explicitly. "
            "Fillets use radius_mm. Chamfers use distance1_mm and exactly one of distance2_mm or angle_deg; "
            "native NX sketch fillet and chamfer builders validate supported open sketch curve pairs "
            "(Line, Arc, Ellipse/EllipticalArc, Spline where supported by NX). "
            "The angle is measured at the first trim point between A→C and A→B, where C is the original "
            "corner and A and B are the two trim points. Linear values are millimeters and angles are degrees. "
            "When execute=false (default), returns a preview plan without modifying the model (execute with "
            "nx_execute_plan or use nx_edit_sketch_corner). Pass execute=true to prepare, execute, wait for "
            "completion, and refresh the live NX viewport (RefreshViews) in one step."
        ),
        "inputSchema": _sketch_corner_schema(),
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_edit_sketch_corner",
        "title": "Edit and verify NX sketch fillet or chamfer",
        "description": (
            "Runs prepare, execute, S01 lightweight verification (NX update, sketch solver status, "
            "and native geometry/body consistency), and live viewport refresh (RefreshViews) for the selected "
            "sketch corner under one operation_id. "
            "The returned operation record is successful only when state is SUCCEEDED and verified is true. "
            "If the outcome is UNKNOWN, query it with nx_get_operation (and use nx_unfreeze if writes remain "
            "halted after investigation) before making another write; this tool never replays an uncertain "
            "operation. Fillets use radius_mm. Chamfers use distance1_mm and "
            "exactly one of distance2_mm or angle_deg, measured at the first trim point between A→C and A→B. "
            "Linear values are millimeters and angles are degrees."
        ),
        "inputSchema": _sketch_corner_schema(),
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": True,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_prepare_sketch_offset",
        "title": "Prepare NX sketch offset",
        "description": (
            "Prepares a read-only preview for an explicitly ordered chain of 1 to 256 sketch curves "
            "(Line, Arc, Ellipse, Spline where supported by NX) in one sketch. Each curve entry gives its "
            "traversal direction. distance_mm is positive; side is left or right in the sketch plane relative "
            "to that traversal. retain_original must be true. join_mode selects the native SketchOffsetBuilder "
            "extension or arc cap. Optional copy_count (1 to 64, default 1) creates multiple offset copies, "
            "and optional symmetric (boolean, default false) offsets symmetrically to both sides. "
            "When execute=false (default), returns a preview without editing the model (execute with "
            "nx_execute_plan or use nx_edit_sketch_offset). Pass execute=true to prepare, execute, wait "
            "for completion, and refresh the live NX viewport (RefreshViews) in one step."
        ),
        "inputSchema": _sketch_offset_schema(),
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_edit_sketch_offset",
        "title": "Offset and verify NX sketch curves",
        "description": (
            "Runs native prepare, offset execution, S01 lightweight verification, and live viewport refresh "
            "(RefreshViews) under one operation_id "
            "for an ordered chain of 1 to 256 sketch curves. The result retains the source curves and supports "
            "optional copy_count (1 to 64, default 1) and symmetric (boolean, default false). "
            "Success requires state=SUCCEEDED and verified=true. If the outcome is UNKNOWN, query nx_get_operation "
            "(and use nx_unfreeze if writes remain halted after investigation) before another write; this tool "
            "never replays an uncertain operation. distance_mm is positive and "
            "side is relative to the ordered curve traversal in the sketch plane. join_mode is extension or arc."
        ),
        "inputSchema": _sketch_offset_schema(),
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": True,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_prepare_sketch_pattern",
        "title": "Prepare NX sketch pattern",
        "description": (
            "Prepares a read-only preview for copying explicitly selected sketch curves (Line, Arc/Circle, "
            "Ellipse/EllipticalArc, Spline where supported by NX) in one sketch. Modes are linear, rectangular, "
            "circular, and mirror. Counts include the source position; linear and rectangular directions are "
            "sketch-local vectors (rectangular directions must be non-collinear with |cross|/(|dx|*|dy|) > 1e-6 "
            "and count_x >= 1, count_y >= 1 with 2 <= count_x * count_y <= 256), circular angle steps are "
            "signed degrees, and mirror accepts either axis_curve_id or a custom axis (axis_origin_xy and "
            "nonzero axis_direction_xy, mutually exclusive with axis_curve_id). The preview reports expected "
            "instances and transforms. Linear, rectangular, and circular edits create independent geometry-only "
            "curves; mirror uses NX's sketch mirror builder or geometric reflection. "
            "When execute=false (default), returns a preview without editing the model (execute with "
            "nx_execute_plan or use nx_edit_sketch_pattern). Pass execute=true to prepare, execute, wait "
            "for completion, and refresh the live NX viewport (RefreshViews) in one step."
        ),
        "inputSchema": _sketch_pattern_schema(),
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_edit_sketch_pattern",
        "title": "Pattern and verify NX sketch curves",
        "description": (
            "Runs pattern preparation, execution, S01 lightweight verification, and live viewport refresh "
            "(RefreshViews) under one operation_id. "
            "Success requires state=SUCCEEDED and verified=true. If the outcome is UNKNOWN, query "
            "nx_get_operation (and use nx_unfreeze if writes remain halted after investigation) before another "
            "write; this tool never replays an uncertain operation. "
            "Counts include the source position; rectangular mode accepts non-collinear directions and "
            "count_x >= 1, count_y >= 1 with 2 <= count_x * count_y <= 256; mirror accepts either "
            "axis_curve_id or custom axis_origin_xy + axis_direction_xy. Linear, rectangular, and circular "
            "outputs are independent geometry-only curves, not an associative SketchPattern feature."
        ),
        "inputSchema": _sketch_pattern_schema(),
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": True,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_prepare_sketch_projection",
        "title": "Prepare NX sketch projection",
        "description": (
            "Prepares a read-only plan to project 1 to 256 explicitly selected source curves or solid/sheet "
            "edges (general model curves, sketch curves, and solid or sheet body edges) into the target sketch. "
            "direction_xyz is a nonzero world XYZ vector normalized by the server and validated by the NX adapter. "
            "associative selects whether the projected geometry maintains an associative relationship to its "
            "source. When execute=false (default), returns a preview without editing the model (execute with "
            "nx_execute_plan or use nx_edit_sketch_projection). Pass execute=true to prepare, execute, wait "
            "for completion, and refresh the live NX viewport (RefreshViews) in one step."
        ),
        "inputSchema": _sketch_projection_schema(),
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_edit_sketch_projection",
        "title": "Project and verify NX sketch curves",
        "description": (
            "Runs sketch projection preparation, execution, S01 lightweight verification, and live viewport "
            "refresh (RefreshViews) under one "
            "operation_id for 1 to 256 source curves or solid/sheet edges. "
            "Success requires state=SUCCEEDED and verified=true. If the outcome is UNKNOWN, query "
            "nx_get_operation (and use nx_unfreeze if writes remain halted after investigation) before another "
            "write; this tool never replays an uncertain operation. "
            "direction_xyz is a nonzero world XYZ vector normalized by the server and validated by the NX "
            "adapter. associative selects whether the projected geometry maintains an associative relationship "
            "to its source."
        ),
        "inputSchema": _sketch_projection_schema(),
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": True,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_prepare_sketch_reference_conversion",
        "title": "Prepare NX sketch reference conversion",
        "description": (
            "Prepares a read-only plan for 1 to 256 explicitly selected sketch curves (Line, Arc/Circle, "
            "Ellipse, EllipticalArc, Spline) and sketch dimensional constraints (linear, angular, radial, "
            "diameter, etc.) in one sketch. "
            "target_state='reference' makes curves reference geometry and dimensions reference dimensions; "
            "target_state='active' maps to active curves and Driving dimensions (the NX 'Convert from Reference' behavior). "
            "Reference curves may still participate in geometric constraints on other sketch geometry. "
            "Use current object IDs from nx_inspect_sketch. When execute=false (default), returns a preview "
            "without executing the conversion (execute with nx_execute_plan or use "
            "nx_edit_sketch_reference_conversion). Pass execute=true to prepare, execute, wait for completion, "
            "and refresh the live NX viewport (RefreshViews) in one step."
        ),
        "inputSchema": _sketch_reference_conversion_schema(),
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_edit_sketch_reference_conversion",
        "title": "Convert NX sketch reference states",
        "description": (
            "Runs sketch curve (Line, Arc/Circle, Ellipse, EllipticalArc, Spline) or sketch dimensional "
            "constraint reference-state conversion and S01 lightweight verification under one operation_id. "
            "The only target_state values are reference and active; active makes dimensions Driving. "
            "NX controls whether newly Driving dimensions remain consistent with other sketch constraints; if the "
            "solver reports a new overconstrained or inconsistent state, the edit is undone and verified. "
            f"{_UG11_REFERENCE_CONVERSION_SOLVER} "
            "On NX2506, the edit sets the Sketch work-region scope to EntireSketch; a prior local "
            "selected-object work-region UI preference is not guaranteed to be restored. The edit also temporarily "
            "enables NX's FindMovableObjects sketch preference for CalculateStatus, then restores and verifies its "
            "original session value; it does not save user preferences. "
            "Existing source associations and unselected constraints are preserved, and the live NX viewport "
            "is refreshed (RefreshViews) on commit. If the outcome is UNKNOWN, "
            "query nx_get_operation (and use nx_unfreeze if writes remain halted after investigation) before "
            "another write; this tool never replays an uncertain operation."
        ),
        "inputSchema": _sketch_reference_conversion_schema(),
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": True,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_prepare_extrude",
        "title": "Prepare NX extrusion",
        "description": (
            "Prepares a finite or through-all create, unite, or subtract extrusion from an existing "
            "explicit Sketch. By default the profile uses all valid active non-reference Line, Arc, "
            "Ellipse, and Spline curves in that Sketch; pass optional curve_ids (1 to 256 unique sketch "
            "curve IDs) to extrude a selected subset. Finite limits accept either legacy depth_mm or a "
            "signed start_offset_mm/end_offset_mm axial pair. Optional draft_angle_deg in (-90, 90) "
            "degrees adds taper draft; optional offset_start_mm and offset_end_mm apply thin-wall/profile "
            "offsets (when both are set, |offset_end_mm - offset_start_mm| must exceed 1e-6 mm). "
            "Open curves can produce a solid (profile_output='solid') only when a nonzero thin-wall offset "
            "(offset_start_mm and/or offset_end_mm) is supplied so NX thickens the open chain into a "
            "thin-wall solid (subject to NX native non-degenerate wall validation); without thin-wall offset, "
            "open geometry cannot be extruded as a solid and must request profile_output='sheet' (mode='create', "
            "extent='finite'). "
            "Through-all is limited to solid Boolean operations with an explicit target body. "
            "Feature parameters are created as plain numeric-constant native NX expressions (p#=<num>), "
            "optional feature_name sets a semantic Chinese feature-tree name, and commits use S01 lightweight "
            "verification with live viewport refresh (RefreshViews). "
            "When execute=false (default), returns a preview plan without modifying the model (execute with "
            "nx_execute_plan). Pass execute=true to prepare, execute, and wait in one step."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
                "sketch_id": dict(_NONEMPTY_STRING_SCHEMA),
                "mode": {"type": "string", "enum": ["create", "unite", "subtract"]},
                "direction": {"type": "string", "enum": ["positive", "negative"]},
                "extent": {"type": "string", "enum": ["finite", "through_all"]},
                "profile_output": {"type": "string", "enum": ["solid", "sheet"], "default": "solid"},
                "depth_mm": {"type": "number", "exclusiveMinimum": 0},
                "start_offset_mm": {"type": "number"},
                "end_offset_mm": {"type": "number"},
                "draft_angle_deg": {
                    "type": "number",
                    "exclusiveMinimum": -90,
                    "exclusiveMaximum": 90,
                    "description": "Optional finite taper draft angle strictly in (-90, 90) degrees.",
                },
                "offset_start_mm": {
                    "type": "number",
                    "description": "Optional thin-wall/profile start offset in mm (enables thin-wall solid extrusion on open curves when nonzero).",
                },
                "offset_end_mm": {
                    "type": "number",
                    "description": "Optional thin-wall/profile end offset in mm (when paired with offset_start_mm, |offset_end_mm - offset_start_mm| must exceed 1e-6 mm).",
                },
                "curve_ids": {
                    "type": "array",
                    "minItems": 1,
                    "maxItems": 256,
                    "uniqueItems": True,
                    "items": {"type": "string", "minLength": 1, "maxLength": 4096},
                    "description": "Optional 1 to 256 unique active sketch curve IDs to extrude a selected subset/local loop.",
                },
                "target_body_id": dict(_NONEMPTY_STRING_SCHEMA),
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": [
                "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
                "mode", "direction", "extent",
            ],
            "allOf": [
                {
                    "if": {"properties": {"mode": {"const": "create"}}},
                    "then": {
                        "properties": {"extent": {"const": "finite"}},
                        "not": {"required": ["target_body_id"]},
                    },
                },
                {
                    "if": {"properties": {"mode": {"enum": ["unite", "subtract"]}}},
                    "then": {"required": ["target_body_id"]},
                },
                {
                    "if": {"properties": {"extent": {"const": "finite"}}},
                    "then": {
                        "oneOf": [
                            {
                                "required": ["depth_mm"],
                                "not": {"anyOf": [{"required": ["start_offset_mm"]}, {"required": ["end_offset_mm"]}]},
                            },
                            {
                                "required": ["start_offset_mm", "end_offset_mm"],
                                "not": {"required": ["depth_mm"]},
                            },
                        ]
                    },
                    "else": {
                        "not": {"anyOf": [{"required": ["depth_mm"]}, {"required": ["end_offset_mm"]}]},
                    },
                },
                {
                    "if": {
                        "properties": {"profile_output": {"const": "sheet"}},
                        "required": ["profile_output"],
                    },
                    "then": {
                        "properties": {
                            "mode": {"const": "create"},
                            "extent": {"const": "finite"},
                        }
                    },
                },
            ],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_prepare_sweep",
        "title": "Prepare NX sweep",
        "description": (
            "Prepares a solid or sheet sweep from an explicit Sketch section (supporting Line, Arc, Circle, "
            "Ellipse, and Spline profiles as well as centered sections) along ordered path_curve_ids (1 to 64 "
            "unique spatial curves or sketch curves). "
            "mode defaults to 'create' and also supports solid Boolean 'unite', 'subtract', and 'intersect' "
            "with an explicit target_body_id (target_body_id is forbidden for create; sheet profile_output "
            "supports create only). transport uses native Fixed orientation and requires twist_angle_deg=0. "
            "linear_twist uses native ByAngularLaw Linear for the requested right-hand end angle in "
            "[-3600, 3600] degrees. Optional feature_name sets a semantic Chinese feature-tree name. "
            "Verified via S01 lightweight verification (NX update status, body consistency, live viewport "
            "refresh via RefreshViews, and native sweep readback); sweeps do not block subsequent modeling "
            "writes on the part. Pass execute=true to prepare, execute, and wait in one step, or execute "
            "the returned plan with nx_execute_plan."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA), "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA), "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
                "sketch_id": dict(_NONEMPTY_STRING_SCHEMA),
                "path_curve_ids": {"type": "array", "minItems": 1, "maxItems": 64, "uniqueItems": True, "items": dict(_NONEMPTY_STRING_SCHEMA)},
                "profile_output": {"type": "string", "enum": ["solid", "sheet"]},
                "orientation_mode": {"type": "string", "enum": ["transport", "linear_twist"]},
                "twist_angle_deg": {"type": "number", "minimum": -3600, "maximum": 3600},
                "mode": {"type": "string", "enum": ["create", "unite", "subtract", "intersect"], "default": "create"},
                "target_body_id": dict(_NONEMPTY_STRING_SCHEMA),
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": ["operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id", "path_curve_ids", "profile_output", "orientation_mode", "twist_angle_deg"],
            "allOf": [
                {
                    "if": {"properties": {"orientation_mode": {"const": "transport"}}, "required": ["orientation_mode"]},
                    "then": {"properties": {"twist_angle_deg": {"const": 0}}},
                },
                {
                    "if": {
                        "anyOf": [
                            {"not": {"required": ["mode"]}},
                            {"properties": {"mode": {"const": "create"}}, "required": ["mode"]},
                        ]
                    },
                    "then": {"not": {"required": ["target_body_id"]}},
                },
                {
                    "if": {"properties": {"mode": {"enum": ["unite", "subtract", "intersect"]}}, "required": ["mode"]},
                    "then": {"required": ["target_body_id"]},
                },
                {
                    "if": {"properties": {"profile_output": {"const": "sheet"}}, "required": ["profile_output"]},
                    "then": {"properties": {"mode": {"const": "create"}}},
                },
            ],
            "additionalProperties": False,
        },
        "annotations": {"readOnlyHint": True, "destructiveHint": False, "idempotentHint": False, "openWorldHint": False},
    },
    {
        "name": "nx_prepare_revolve",
        "title": "Prepare NX revolve",
        "description": (
            "Prepares a solid or sheet revolve from an explicit Sketch. By default the profile uses the "
            "complete active-curve Section of the Sketch; pass optional curve_ids (1 to 256 unique sketch "
            "curve IDs) to revolve a selected subset. "
            "axis_point_mm and axis_direction describe a world-space line in millimeters and XYZ; the line must "
            "lie in the Sketch plane, so arbitrarily oriented Sketches and in-plane axes are supported while "
            "off-plane axes are rejected. start_angle_deg and end_angle_deg are signed right-hand-rule endpoints "
            "about axis_direction; each is in [-360, 360], the signed span satisfies 1e-9 < |end_angle_deg - start_angle_deg| <= 360 degrees, "
            "and negative spans are preserved by reversing the native axis direction. Solid output requires "
            "valid closed regions; sheet output is explicit, create-only, and must pass NX native "
            "builder validation. Unite and subtract require one explicit solid target body. "
            "Feature parameters are created as plain numeric-constant native NX expressions (p#=<num>), "
            "optional feature_name sets a semantic Chinese feature-tree name, and commits use S01 lightweight "
            "verification with live viewport refresh (RefreshViews). "
            "When execute=false (default), prepares a plan only (execute with nx_execute_plan). Pass "
            "execute=true to prepare, execute, and wait in one step."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
                "sketch_id": dict(_NONEMPTY_STRING_SCHEMA),
                "mode": {"type": "string", "enum": ["create", "unite", "subtract"]},
                "profile_output": {"type": "string", "enum": ["solid", "sheet"], "default": "solid"},
                "axis_point_mm": dict(_HELICAL_ORIGIN_3_SCHEMA),
                "axis_direction": dict(_VECTOR_3_SCHEMA),
                "start_angle_deg": dict(_REVOLVE_ANGLE_SCHEMA),
                "end_angle_deg": dict(_REVOLVE_ANGLE_SCHEMA),
                "curve_ids": {
                    "type": "array",
                    "minItems": 1,
                    "maxItems": 256,
                    "uniqueItems": True,
                    "items": {"type": "string", "minLength": 1, "maxLength": 4096},
                    "description": "Optional 1 to 256 unique active sketch curve IDs to revolve a selected subset/local loop.",
                },
                "target_body_id": dict(_NONEMPTY_STRING_SCHEMA),
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": [
                "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id", "mode",
                "axis_point_mm", "axis_direction", "start_angle_deg", "end_angle_deg",
            ],
            "allOf": [
                {
                    "if": {"properties": {"mode": {"const": "create"}}, "required": ["mode"]},
                    "then": {"not": {"required": ["target_body_id"]}},
                },
                {
                    "if": {"properties": {"mode": {"enum": ["unite", "subtract"]}}, "required": ["mode"]},
                    "then": {"required": ["target_body_id"]},
                },
                {
                    "if": {"properties": {"profile_output": {"const": "sheet"}}, "required": ["profile_output"]},
                    "then": {"properties": {"mode": {"const": "create"}}},
                },
            ],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_v3_compare_design_options",
        "title": "Compare profile design relationships",
        "description": "Evaluate client-supplied construction and profile steps using V3 advisory guidance (supporting both plain numeric-constant edges and named-driver edges). Equal geometry with different driver or profile identities is classified as keep_independent. Read-only and advisory; does not authorize execution or freeze writes.",
        "inputSchema": {"type": "object", "properties": {"plan": {"type": "object"}, "groups": {"type": "array"}},
                        "required": ["plan", "groups"], "additionalProperties": False},
        "annotations": {"readOnlyHint": True, "destructiveHint": False, "idempotentHint": True, "openWorldHint": False},
    },
    {
        "name": "nx_analyze_v3_reference",
        "title": "Analyze the current reference for V3 planning",
        "description": "Read the currently owned reference through the consistency gate and recognize snapshot-scoped candidates using the caller's linear (reference units) and angular (radians) tolerances (without hard 1e-12 parallelism rejection). The report is advisory, does not prove full trimmed geometry, and does not authorize model creation. Logical face IDs are local to this read. Read-only errors never freeze writes or lock nx_return.",
        "inputSchema": {
            "type": "object", "properties": {
                "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
                "snapshot_id": dict(_NONEMPTY_STRING_SCHEMA),
                "body_id": dict(_NONEMPTY_STRING_SCHEMA),
                "linear": {"type": "number", "exclusiveMinimum": 0},
                "angular": {"type": "number", "exclusiveMinimum": 0},
            },
            "required": ["ownership_id", "binding_epoch", "revision_id", "snapshot_id", "linear", "angular"],
            "additionalProperties": False,
        },
        "annotations": {"readOnlyHint": True, "destructiveHint": False, "idempotentHint": False, "openWorldHint": False},
    },
    {
        "name": "nx_prepare_v3_composition",
        "title": "Prepare bounded V3 composition",
        "description": (
            "Prepare a bounded native composition (expression, extrude, revolve, prism, and boolean steps; "
            "up to 512 steps and 262144 bytes / 256 KB UTF-8 JSON payload) on the currently owned work part, "
            "including non-blank incremental work parts while preserving the active work part's modeling "
            "tolerance. Named 'expression' steps accept standard NX identifiers (no v3_ prefix lock; avoid "
            "auto-generated names matching ^p[0-9]+$ on non-blank parts to prevent collisions). Default "
            "modeling uses plain numeric-constant native NX expressions (p#=<num>) for direct double-click "
            "editing in NX; include named 'expression' steps or formula links only when parametric linkage "
            "is explicitly requested. Optional per-step feature_name sets semantic Chinese feature-tree names, "
            "and commits refresh the live NX viewport (RefreshViews). Pass execute=true to prepare, execute, "
            "and wait in one step, or execute the returned plan with nx_execute_plan."
        ),
        "inputSchema": {
            "type": "object", "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA), "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA), "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
                "steps": {"type": "array", "minItems": 1, "maxItems": 512, "items": _v3_composition_step_schema()},
            },
            "required": ["operation_id", "ownership_id", "binding_epoch", "revision_id", "steps"],
            "additionalProperties": False,
        },
        "annotations": {"readOnlyHint": True, "destructiveHint": False, "idempotentHint": False, "openWorldHint": False},
    },
    {
        "name": "nx_prepare_boolean",
        "title": "Prepare solid Boolean",
        "description": (
            "Prepare a native Boolean on one explicit target and 1 to 32 distinct tool solid bodies. "
            "Intersect computes the target intersected with the union of all tools. retain_tools is mandatory; "
            "empty results are rejected, while equal-volume or zero-net-volume results are accepted when NX "
            "update succeeds and bodies are consistent (S01 lightweight verification with RefreshViews). "
            "Optional feature_name sets a semantic Chinese feature-tree name. Pass execute=true to prepare, "
            "execute, and wait in one step, or execute the returned plan with nx_execute_plan."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA), "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA), "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
                "operation": {"type": "string", "enum": ["unite", "subtract", "intersect"]},
                "target_body_id": dict(_NONEMPTY_STRING_SCHEMA),
                "tool_body_ids": {"type": "array", "minItems": 1, "maxItems": 32, "uniqueItems": True, "items": dict(_NONEMPTY_STRING_SCHEMA)},
                "retain_tools": {"type": "boolean"},
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": ["operation_id", "ownership_id", "binding_epoch", "revision_id", "operation", "target_body_id", "tool_body_ids", "retain_tools"],
            "additionalProperties": False,
        },
        "annotations": {"readOnlyHint": True, "destructiveHint": False, "idempotentHint": False, "openWorldHint": False},
    },
    {
        "name": "nx_prepare_spatial_curve",
        "title": "Prepare spatial curve",
        "description": (
            "Prepare a native world XYZ spatial line, circular arc, full circle, 3D spline, or helix, "
            "independent of any sketch. Coordinates, radius, and pitch are mm; angles are degrees, with "
            "signed sweep end minus start in the right-handed normal/x_axis frame. Non-zero normal is "
            "auto-normalized and non-collinear x_axis is auto-orthogonalized via Gram-Schmidt; x_axis is "
            "optional on circle and helix. Spline interpolates 2 to 256 3D points (optional degree 1 to 5, "
            "clamped by point count minus one). Helix takes center_mm, normal, radius_mm, pitch_mm, turns "
            "(0 < turns <= 200), and optional x_axis and handedness ('right' default or 'left'). "
            "Optional feature_name sets a semantic Chinese feature-tree name, and commits refresh the live "
            "NX viewport (RefreshViews). Pass execute=true to prepare, execute, and wait in one step, or "
            "execute the returned plan with nx_execute_plan."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA), "ownership_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA), "revision_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "curve_type": {"type": "string", "enum": ["line", "arc", "circle", "spline", "helix"]},
                "definition_mode": {"type": "string", "enum": ["center", "three_points"]},
                "start_mm": dict(_VECTOR_3_SCHEMA), "through_mm": dict(_VECTOR_3_SCHEMA), "end_mm": dict(_VECTOR_3_SCHEMA),
                "center_mm": dict(_VECTOR_3_SCHEMA), "normal": dict(_VECTOR_3_SCHEMA),
                "x_axis": {"anyOf": [dict(_VECTOR_3_SCHEMA), {"type": "null"}]},
                "radius_mm": {"type": "number", "exclusiveMinimum": 0},
                "start_angle_deg": {"type": "number"}, "end_angle_deg": {"type": "number"},
                "points_mm": {"type": "array", "minItems": 2, "maxItems": 256, "items": dict(_VECTOR_3_SCHEMA)},
                "degree": {"anyOf": [{"type": "integer", "minimum": 1, "maximum": 5}, {"type": "null"}]},
                "pitch_mm": {"type": "number", "exclusiveMinimum": 0},
                "turns": {"type": "number", "exclusiveMinimum": 0, "maximum": 200},
                "handedness": {"anyOf": [{"type": "string", "enum": ["right", "left"]}, {"type": "null"}]},
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": ["operation_id", "ownership_id", "binding_epoch", "revision_id", "curve_type"],
            "oneOf": [
                {"properties": {"curve_type": {"const": "line"}}, "required": ["start_mm", "end_mm"], "not": {"anyOf": [{"required": [k]} for k in ("definition_mode", "through_mm", "center_mm", "normal", "x_axis", "radius_mm", "start_angle_deg", "end_angle_deg", "points_mm", "degree", "pitch_mm", "turns", "handedness")]}},
                {"properties": {"curve_type": {"const": "arc"}, "definition_mode": {"const": "three_points"}}, "required": ["definition_mode", "start_mm", "through_mm", "end_mm"], "not": {"anyOf": [{"required": [k]} for k in ("center_mm", "normal", "x_axis", "radius_mm", "start_angle_deg", "end_angle_deg", "points_mm", "degree", "pitch_mm", "turns", "handedness")]}},
                {"properties": {"curve_type": {"const": "arc"}, "definition_mode": {"const": "center"}, "x_axis": dict(_VECTOR_3_SCHEMA)}, "required": ["definition_mode", "center_mm", "normal", "x_axis", "radius_mm", "start_angle_deg", "end_angle_deg"], "not": {"anyOf": [{"required": [k]} for k in ("start_mm", "through_mm", "end_mm", "points_mm", "degree", "pitch_mm", "turns", "handedness")]}},
                {"properties": {"curve_type": {"const": "circle"}}, "required": ["center_mm", "normal", "radius_mm"], "not": {"anyOf": [{"required": [k]} for k in ("definition_mode", "start_mm", "through_mm", "end_mm", "start_angle_deg", "end_angle_deg", "points_mm", "degree", "pitch_mm", "turns", "handedness")]}},
                {"properties": {"curve_type": {"const": "spline"}}, "required": ["points_mm"], "not": {"anyOf": [{"required": [k]} for k in ("definition_mode", "start_mm", "through_mm", "end_mm", "center_mm", "normal", "x_axis", "radius_mm", "start_angle_deg", "end_angle_deg", "pitch_mm", "turns", "handedness")]}},
                {"properties": {"curve_type": {"const": "helix"}}, "required": ["center_mm", "normal", "radius_mm", "pitch_mm", "turns"], "not": {"anyOf": [{"required": [k]} for k in ("definition_mode", "start_mm", "through_mm", "end_mm", "start_angle_deg", "end_angle_deg", "points_mm", "degree")]}},
            ], "additionalProperties": False,
        },
        "annotations": {"readOnlyHint": True, "destructiveHint": False, "idempotentHint": False, "openWorldHint": False},
    },
    {
        "name": "nx_prepare_feature_mirror",
        "title": "Prepare feature mirror",
        "description": (
            "Prepare a native feature mirror for any work-part seed feature (holes, bosses/cuts, "
            "revolves, chamfers, blends, etc.), including flush/parent-body mirrors, using either "
            "a mathematical plane (origin in mm and normal of unit length within 1e-9; not "
            "normalized automatically) or datum_plane_id accepting datum planes, DATUM_CSYS "
            "internal planes, or planar faces (face_id). Verified via S01 lightweight verification "
            "(NX update status, body consistency, live viewport refresh via RefreshViews, and native "
            "MirrorFeature readback). Optional feature_name sets a semantic Chinese feature-tree name. "
            "When execute=false (default), prepare does not modify the part (execute with nx_execute_plan). "
            "Pass execute=true to prepare, execute, and wait in one step."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "seed_feature_id": dict(_HELICAL_TARGET_BODY_SCHEMA),
                "plane_origin_mm": dict(_ORIGIN_3_SCHEMA),
                "plane_normal": {**_VECTOR_3_SCHEMA, "not": {"const": [0, 0, 0]}},
                "datum_plane_id": dict(_HELICAL_TARGET_BODY_SCHEMA),
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": ["operation_id", "ownership_id", "binding_epoch", "revision_id", "seed_feature_id"],
            "oneOf": [
                {"required": ["plane_origin_mm", "plane_normal"], "not": {"required": ["datum_plane_id"]}},
                {"required": ["datum_plane_id"], "not": {"anyOf": [{"required": ["plane_origin_mm"]}, {"required": ["plane_normal"]}]}},
            ],
            "additionalProperties": False,
        },
        "annotations": {"readOnlyHint": True, "destructiveHint": False, "idempotentHint": False, "openWorldHint": False},
    },
    {
        "name": "nx_prepare_feature_pattern",
        "title": "Prepare feature pattern",
        "description": (
            "Prepare a linear, rectangular or circular native feature pattern for holes, bosses, "
            "cuts, or other work-part features directly on a parent body. Directions must be unit "
            "vectors within 1e-9 and rectangular directions orthogonal within 1e-9. Each count is "
            "2 to 32 and the rectangular count product is at most 32. Circular angle_deg is the signed step; "
            "its magnitude times count1 minus one must be less than 360 degrees. Verified via S01 "
            "lightweight verification (NX update status, body consistency, live viewport refresh via "
            "RefreshViews, and native PatternFeature readback). Optional feature_name sets a semantic "
            "Chinese feature-tree name. When execute=false (default), prepare does not modify the part "
            "(execute with nx_execute_plan). Pass execute=true to prepare, execute, and wait in one step."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "seed_feature_id": dict(_HELICAL_TARGET_BODY_SCHEMA),
                "mode": {"type": "string", "enum": ["linear", "rectangular", "circular"]},
                "count1": {"type": "integer", "minimum": 2, "maximum": 32},
                "count2": {"type": "integer", "minimum": 2, "maximum": 32},
                "direction1": dict(_VECTOR_3_SCHEMA),
                "direction2": dict(_VECTOR_3_SCHEMA),
                "pitch1_mm": {"type": "number", "exclusiveMinimum": 0},
                "pitch2_mm": {"type": "number", "exclusiveMinimum": 0},
                "axis_origin_mm": dict(_VECTOR_3_SCHEMA),
                "axis_direction": dict(_VECTOR_3_SCHEMA),
                "angle_deg": {"type": "number", "not": {"const": 0}},
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": ["operation_id", "ownership_id", "binding_epoch", "revision_id", "seed_feature_id", "mode", "count1"],
            "oneOf": [
                {"properties": {"mode": {"const": "linear"}}, "required": ["direction1", "pitch1_mm"],
                 "not": {"anyOf": [{"required": [field]} for field in ("direction2", "pitch2_mm", "count2", "axis_origin_mm", "axis_direction", "angle_deg")]}},
                {"properties": {"mode": {"const": "rectangular"}}, "required": ["direction1", "pitch1_mm", "direction2", "pitch2_mm", "count2"],
                 "not": {"anyOf": [{"required": [field]} for field in ("axis_origin_mm", "axis_direction", "angle_deg")]}},
                {"properties": {"mode": {"const": "circular"}}, "required": ["axis_origin_mm", "axis_direction", "angle_deg"],
                 "not": {"anyOf": [{"required": [field]} for field in ("direction1", "pitch1_mm", "direction2", "pitch2_mm", "count2")]}},
            ],
            "additionalProperties": False,
        },
        "annotations": {"readOnlyHint": True, "destructiveHint": False, "idempotentHint": False, "openWorldHint": False},
    },
    {
        "name": "nx_prepare_chamfer",
        "title": "Prepare solid chamfer",
        "description": (
            "Prepare a native chamfer on 1 to 32 distinct edge IDs of an arbitrary solid body, "
            "including sequential/chained chamfers. reference_axis (x, y or z) is optional and "
            "retained for backwards compatibility. equal_distance uses equal offsets; "
            "two_distances requires second_distance_mm; distance_angle requires angle_deg strictly "
            "between 0 and 90 degrees. Dimensions use plain numeric-constant native NX expressions (p#=<num>), "
            "optional feature_name sets a semantic Chinese feature-tree name, and commits use S01 lightweight "
            "verification (NX update status, body consistency, live viewport refresh via RefreshViews, and "
            "native ChamferBuilder readback). When execute=false (default), prepare does not modify the part "
            "(execute with nx_execute_plan). Pass execute=true to prepare, execute, and wait in one step."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "target_body_id": dict(_HELICAL_TARGET_BODY_SCHEMA),
                "edge_ids": {"type": "array", "minItems": 1, "maxItems": 32, "uniqueItems": True,
                             "items": dict(_HELICAL_TARGET_BODY_SCHEMA)},
                "mode": {"type": "string", "enum": ["equal_distance", "two_distances", "distance_angle"]},
                "reference_axis": {"anyOf": [{"type": "string", "enum": ["x", "y", "z"]}, {"type": "null"}]},
                "distance_mm": {"type": "number", "exclusiveMinimum": 0},
                "second_distance_mm": {"type": "number", "exclusiveMinimum": 0},
                "angle_deg": {"type": "number", "exclusiveMinimum": 0, "exclusiveMaximum": 90},
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": ["operation_id", "ownership_id", "binding_epoch", "revision_id", "target_body_id",
                         "edge_ids", "mode", "distance_mm"],
            "oneOf": [
                {"properties": {"mode": {"const": "equal_distance"}}, "not": {"anyOf": [{"required": ["second_distance_mm"]}, {"required": ["angle_deg"]}]}},
                {"properties": {"mode": {"const": "two_distances"}}, "required": ["second_distance_mm"], "not": {"required": ["angle_deg"]}},
                {"properties": {"mode": {"const": "distance_angle"}}, "required": ["angle_deg"], "not": {"required": ["second_distance_mm"]}},
            ],
            "additionalProperties": False,
        },
        "annotations": {"readOnlyHint": True, "destructiveHint": False, "idempotentHint": False, "openWorldHint": False},
    },
    {
        "name": "nx_prepare_edge_blend",
        "title": "Prepare edge blend",
        "description": (
            "Prepares a constant-radius edge blend on an explicit target solid body and 1 to 32 "
            "distinct edge IDs from the current revision, including intersecting or spherical "
            "corners, circular hole rims, L-shape inner edges, and sequential/chained blends. "
            "Availability and write enablement are reported by model_edge_blend_adapter_available "
            "and model_edge_blend_write_enabled. Radius uses a plain numeric-constant native NX expression "
            "(p#=<num>), optional feature_name sets a semantic Chinese feature-tree name, and commits use "
            "S01 lightweight verification (NX update status, body consistency, live viewport refresh via "
            "RefreshViews, and native EdgeBlendBuilder readback). When execute=false (default), prepares a "
            "plan only (execute with nx_execute_plan). Pass execute=true to prepare, execute, and wait in "
            "one step."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "target_body_id": dict(_HELICAL_TARGET_BODY_SCHEMA),
                "edge_ids": {"type": "array", "minItems": 1, "maxItems": 32, "uniqueItems": True,
                             "items": dict(_HELICAL_TARGET_BODY_SCHEMA)},
                "radius_mm": {"type": "number", "exclusiveMinimum": 0},
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": ["operation_id", "ownership_id", "binding_epoch", "revision_id",
                         "target_body_id", "edge_ids", "radius_mm"],
            "additionalProperties": False,
        },
        "annotations": {"readOnlyHint": True, "destructiveHint": False,
                        "idempotentHint": False, "openWorldHint": False},
    },
    {
        "name": "nx_prepare_hole",
        "title": "Prepare hole",
        "description": (
            "Prepares a hole plan only when the bridge reports that its hole adapter is available "
            "and writes are enabled. position_mm is a world XYZ point; direction is a nonzero "
            "world vector pointing into the target body and is normalized. The position must lie "
            "inside one planar face, and direction must be normal to that face. "
            "Exit-plane overhang, split-wall, and intersecting-hole proof restrictions have been "
            "removed; hole commits are verified via NX update and body consistency. "
            "Position coordinates are limited to +/-1000000 mm and positive linear dimensions to 1000000 mm. "
            "Blind hole_depth_mm measures to the cylindrical bottom; through holes exclude it. "
            "Blind holes also accept optional tip_angle_deg in [0, 180) degrees (0 = flat-bottom blind hole, "
            "default 118 degrees); through holes forbid tip_angle_deg. "
            "Counterbore and countersink diameters must exceed diameter_mm; their "
            "depth must be less than the blind hole depth. Countersink angle is included angle "
            "in degrees, strictly between 0 and 180. Threaded holes specify thread metadata, "
            "including the required radial_engage string, and "
            "thread_depth_mm, which must not exceed blind hole depth; no physical thread geometry "
            "is created or promised. All numbers must be finite and all linear dimensions positive. "
            "Hole parameters use plain numeric-constant native NX expressions (p#=<num>), optional "
            "feature_name sets a semantic Chinese feature-tree name, and commits refresh the live NX "
            "viewport (RefreshViews). When execute=false (default), prepares a plan only (execute with "
            "nx_execute_plan). Pass execute=true to prepare, execute, and wait in one step."
        ),
        "inputSchema": _hole_schema(),
        "annotations": {"readOnlyHint": True, "destructiveHint": False,
                        "idempotentHint": False, "openWorldHint": False},
    },
    {
        "name": "nx_prepare_thread",
        "title": "Prepare external solid thread",
        "description": (
            "Prepares a single-start, external solid thread with a fixed 60-degree profile on an "
            "existing target body when model_helical_adapter_available and "
            "model_helical_write_enabled are true. The caller must provide the "
            "major diameter, minor diameter, and pitch explicitly because no drawing or model "
            "assumptions are made. Provide either axis ('X', 'Y', or 'Z') OR custom nonzero 3D "
            "axis_direction (normalized to a unit vector; mutually exclusive with axis); axis_origin_mm "
            "is a world XYZ point and start_mm is the signed axial offset from it. direction selects "
            "the positive or negative axis, and handedness selects the helix sense. Linear inputs are "
            "limited to an absolute value of 1,000,000 mm. length_mm / pitch_mm must not exceed 500. "
            "NX2506 M4 exclusion and UG11 upstream parameter-edit lockout have been removed. "
            "Optional feature_name sets a semantic Chinese feature-tree name, and commits refresh the live "
            "NX viewport (RefreshViews). Pass execute=true to prepare, execute, and wait in one step, or "
            "execute the returned plan with nx_execute_plan."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "target_body_id": dict(_HELICAL_TARGET_BODY_SCHEMA),
                "axis": dict(_AXIS_SCHEMA),
                "axis_direction": {**_VECTOR_3_SCHEMA, "not": {"const": [0, 0, 0]}},
                "axis_origin_mm": dict(_HELICAL_ORIGIN_3_SCHEMA),
                "start_mm": dict(_HELICAL_COORDINATE_SCHEMA),
                "length_mm": dict(_HELICAL_POSITIVE_MM_SCHEMA),
                "handedness": dict(_HANDEDNESS_SCHEMA),
                "direction": {"type": "string", "enum": ["positive", "negative"]},
                "major_diameter_mm": dict(_HELICAL_POSITIVE_MM_SCHEMA),
                "minor_diameter_mm": dict(_HELICAL_POSITIVE_MM_SCHEMA),
                "pitch_mm": dict(_HELICAL_POSITIVE_MM_SCHEMA),
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": [
                "operation_id", "ownership_id", "binding_epoch", "revision_id", "target_body_id",
                "axis_origin_mm", "start_mm", "length_mm", "handedness", "direction",
                "major_diameter_mm", "minor_diameter_mm", "pitch_mm",
            ],
            "oneOf": [
                {"required": ["axis"], "not": {"required": ["axis_direction"]}},
                {"required": ["axis_direction"], "not": {"required": ["axis"]}},
            ],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_prepare_helical_groove",
        "title": "Prepare helical groove",
        "description": (
            "Prepares a subtractive helical groove whose axis advances along either the positive "
            "selected axis ('X', 'Y', or 'Z') OR a custom nonzero 3D axis_direction (normalized to "
            "a unit vector; mutually exclusive with axis); axis_origin_mm is a world XYZ point and "
            "start_mm is its signed axial offset. handedness determines the sign of angular travel. "
            "The operation requires model_helical_adapter_available and model_helical_write_enabled "
            "to be true. The caller must provide the root, reference, and outer diameters and the "
            "groove space width explicitly; no drawing assumptions are made. space_width_mm is the "
            "axial groove width at the reference diameter. The flank half-width varies linearly with "
            "radius using flank_angle_deg in [0, 45) degrees (0 = straight-walled rectangular groove). "
            "length_mm / lead_mm must not exceed 50. The prepared profile uses a fixed 96-point-per- "
            "turn interpolated spline and 0.001 mm distance tolerance; linear inputs are limited to "
            "an absolute value of 1,000,000 mm. The profile must remain positive at the root and avoid "
            "overlap between adjacent turns. NX2506 M4 exclusion and UG11 upstream parameter-edit "
            "lockout have been removed. Optional feature_name sets a semantic Chinese feature-tree name, "
            "and commits refresh the live NX viewport (RefreshViews). Pass execute=true to prepare, "
            "execute, and wait in one step, or execute the returned plan with nx_execute_plan."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_HELICAL_IDENTIFIER_SCHEMA),
                "target_body_id": dict(_HELICAL_TARGET_BODY_SCHEMA),
                "axis": dict(_AXIS_SCHEMA),
                "axis_direction": {**_VECTOR_3_SCHEMA, "not": {"const": [0, 0, 0]}},
                "axis_origin_mm": dict(_HELICAL_ORIGIN_3_SCHEMA),
                "start_mm": dict(_HELICAL_COORDINATE_SCHEMA),
                "length_mm": dict(_HELICAL_POSITIVE_MM_SCHEMA),
                "handedness": dict(_HANDEDNESS_SCHEMA),
                "lead_mm": dict(_HELICAL_POSITIVE_MM_SCHEMA),
                "root_diameter_mm": dict(_HELICAL_POSITIVE_MM_SCHEMA),
                "reference_diameter_mm": dict(_HELICAL_POSITIVE_MM_SCHEMA),
                "outer_diameter_mm": dict(_HELICAL_POSITIVE_MM_SCHEMA),
                "space_width_mm": dict(_HELICAL_POSITIVE_MM_SCHEMA),
                "flank_angle_deg": {"type": "number", "minimum": 0, "exclusiveMaximum": 45},
                "phase_deg": {"type": "number", "minimum": -360, "maximum": 360},
                "feature_name": dict(_FEATURE_NAME_SCHEMA),
            },
            "required": [
                "operation_id", "ownership_id", "binding_epoch", "revision_id", "target_body_id",
                "axis_origin_mm", "start_mm", "length_mm", "handedness", "lead_mm",
                "root_diameter_mm", "reference_diameter_mm", "outer_diameter_mm", "space_width_mm",
                "flank_angle_deg", "phase_deg",
            ],
            "oneOf": [
                {"required": ["axis"], "not": {"required": ["axis_direction"]}},
                {"required": ["axis_direction"], "not": {"required": ["axis"]}},
            ],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_prepare_operation",
        "title": "Prepare NX parameter or dimension edit",
        "description": (
            "Prepares an immutable plan to update a finite numeric constant value (plain numeric decimal literal, "
            "no formula) on either: (1) a sketch Driving dimensional constraint (sketch_id + constraint_id + "
            "non-empty unit such as 'mm', 'deg', or 'rad'), or (2) a 3D feature or standalone expression "
            "(feature_id and/or expression_name, with optional unit; empty or omitted unit adopts the expression's "
            "native unit or allows unitless). The two target modes are mutually exclusive. Default modeling uses "
            "plain numeric-constant native NX expressions (p#=<num>) for direct double-click editing in NX, "
            "and commits refresh the live NX viewport (RefreshViews). "
            "Pass execute=true to prepare, execute, and wait in one step, or execute the returned plan with "
            "nx_execute_plan."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "revision_id": dict(_NONEMPTY_STRING_SCHEMA),
                "sketch_id": dict(_NONEMPTY_STRING_SCHEMA),
                "constraint_id": dict(_NONEMPTY_STRING_SCHEMA),
                "feature_id": {
                    "type": "string",
                    "minLength": 1,
                    "maxLength": 4096,
                    "description": "Target 3D feature JournalIdentifier for 3D feature parameter edit mode (mutually exclusive with sketch_id/constraint_id).",
                },
                "expression_name": {
                    "type": "string",
                    "minLength": 1,
                    "maxLength": 256,
                    "description": "Target expression name (e.g. 'p12') for 3D feature or standalone expression edit mode (mutually exclusive with sketch_id/constraint_id).",
                },
                "value": {
                    "type": "string",
                    "minLength": 1,
                    "maxLength": 128,
                    "pattern": _DECIMAL_PATTERN,
                    "description": "Finite numeric decimal literal string (plain constant, no formula).",
                },
                "unit": {
                    "type": "string",
                    "description": "Expression unit (required non-empty such as 'mm', 'deg', 'rad' in sketch mode; optional or '' in feature/expression mode to adopt the expression's native unit).",
                },
            },
            "required": ["operation_id", "ownership_id", "binding_epoch", "revision_id", "value"],
            "oneOf": [
                {
                    "required": ["sketch_id", "constraint_id", "unit"],
                    "properties": {"unit": dict(_NONEMPTY_STRING_SCHEMA)},
                    "not": {"anyOf": [{"required": ["feature_id"]}, {"required": ["expression_name"]}]},
                },
                {
                    "anyOf": [{"required": ["feature_id"]}, {"required": ["expression_name"]}],
                    "not": {"anyOf": [{"required": ["sketch_id"]}, {"required": ["constraint_id"]}]},
                },
            ],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_execute_plan",
        "title": "Execute NX plan",
        "description": (
            "Enqueues a previously prepared datum, sketch, 3D feature, composition, or parameter-edit plan "
            "when model_write_enabled is true and writes are not halted. When wait=true (default), "
            "synchronously polls operation.get until the operation reaches a terminal state "
            "(SUCCEEDED, FAILED, CANCELLED, UNKNOWN, UNKNOWN_FROZEN) or times out, returning the "
            "final result directly. Pass wait=false to return immediately after enqueueing. "
            "Successful model commits refresh the live NX viewport (RefreshViews); failed single-feature "
            "commits roll back automatically via UndoToMark."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "plan_id": dict(_NONEMPTY_STRING_SCHEMA),
                "wait": {
                    "type": "boolean",
                    "default": True,
                    "description": (
                        "When true (default), synchronously polls operation.get until a terminal "
                        "state is reached or timeout expires. When false, returns immediately."
                    ),
                },
            },
            "required": ["operation_id", "ownership_id", "binding_epoch", "plan_id"],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": True,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_verify_part",
        "title": "Verify NX executed operation",
        "description": (
            "Performs a fresh native NX readback for a succeeded nx_execute_plan operation (datums, "
            "sketches, 3D features, sweeps, holes, threads, compositions, or parameter edits), checking "
            "live expressions, geometry/body consistency, feature history, and associations. "
            "The verification itself is queryable and deduplicated by operation_id."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "execute_operation_id": dict(_OPERATION_ID_SCHEMA),
            },
            "required": ["operation_id", "ownership_id", "binding_epoch", "execute_operation_id"],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": True,
            "destructiveHint": False,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_save_copy",
        "title": "Save NX part or copy",
        "description": (
            "Saves the currently owned Work Part either as a copy (in_place=false, default) or in place "
            "(in_place=true). When in_place=false, target_path is required (absolute .prt path; existing "
            "targets require allow_overwrite=true and cannot be the source part or open in another NX part). "
            "When in_place=true, target_path is optional/empty (defaults to the active work part path). "
            "When reopen=true (default), performs a save-and-reopen verification round trip and rotates "
            "ownership_id and binding_epoch (use the returned credentials for later calls). When "
            "reopen=false, skips reopening, but in_place=false, reopen=false still changes the active Work "
            "Part path via NX SaveAs and therefore rotates ownership_id and binding_epoch "
            "(plans_invalidated=true). Only in_place=true, reopen=false (when the active part tag/path are "
            "unchanged) preserves ownership_id and binding_epoch with plans_invalidated=false (though "
            "callers must still use the current revision_id for subsequent writes)."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": dict(_OPERATION_ID_SCHEMA),
                "ownership_id": dict(_NONEMPTY_STRING_SCHEMA),
                "binding_epoch": dict(_POSITIVE_INTEGER_SCHEMA),
                "target_path": {
                    "type": "string",
                    "maxLength": 4096,
                    "description": "Absolute .prt output path (required non-empty when in_place=false; optional/empty when in_place=true).",
                },
                "reopen": {
                    "type": "boolean",
                    "default": True,
                    "description": "When true (default), performs save-and-reopen verification and rotates credentials; pass false to skip reopening.",
                },
                "allow_overwrite": {
                    "type": "boolean",
                    "default": False,
                    "description": "When true, permits atomically overwriting an existing unopened non-source .prt target (default false).",
                },
                "in_place": {
                    "type": "boolean",
                    "default": False,
                    "description": "When true, saves the active work part in place instead of saving a copy (default false).",
                },
            },
            "required": ["operation_id", "ownership_id", "binding_epoch"],
            "allOf": [
                {
                    "if": {
                        "anyOf": [
                            {"not": {"required": ["in_place"]}},
                            {"properties": {"in_place": {"const": False}}, "required": ["in_place"]},
                        ]
                    },
                    "then": {
                        "required": ["target_path"],
                        "properties": {"target_path": {"type": "string", "minLength": 1, "maxLength": 4096}},
                    },
                },
            ],
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": True,
            "idempotentHint": False,
            "openWorldHint": False,
        },
    },
    {
        "name": "nx_run_journal",
        "title": "Run standalone NX Python journal",
        "description": (
            "Start an explicitly supplied local Python Journal in a separate NX batch session. A running NX or bridge helper blocks it; "
            "this does not attach to the bridge work part. It executes arbitrary user code with external side effects that NX Undo cannot guarantee. "
            "For default modeling, use plain numeric-constant native NX expressions (p#=<num>) without creating unnecessary named expressions, "
            "formula links, or calling Expressions.Rename so dimensions remain directly double-click editable in NX (use named or formula expressions "
            "only when parametric linkage is explicitly requested), assign semantic Chinese names via SetName where appropriate, and call Views.Refresh() "
            "when running interactive display updates. Poll nx_get_journal; dead-PID stale active.json locks are cleaned automatically, and "
            "nx_terminate_journal stops stuck run_journal.exe/supervisor subprocesses without touching ugraf.exe (UNKNOWN runs are never auto-replayed)."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "operation_id": {"type": "string", "pattern": "^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$"},
                "language": {"const": "python"},
                "script_path": {"type": "string", "minLength": 1},
                "script_content": {"type": "string"},
                "args": {"type": "array", "items": {"type": "string"}},
                "observation_root": {"type": "string", "minLength": 1},
                "timeout_seconds": {"type": "number", "minimum": 1, "maximum": 86400}
            },
            "required": ["operation_id", "language", "args", "observation_root", "timeout_seconds"],
            "oneOf": [{"required": ["script_path"]}, {"required": ["script_content"]}],
            "additionalProperties": False
        },
        "annotations": {"readOnlyHint": False, "destructiveHint": True, "idempotentHint": False, "openWorldHint": True}
    },
    {
        "name": "nx_get_journal",
        "title": "Get NX journal status",
        "description": "Read the last durable Journal state, real stdout/stderr and bounded model and file observations. Stale active.json locks are cleaned automatically; use nx_terminate_journal to stop a stuck run_journal.exe/supervisor subprocess without touching ugraf.exe.",
        "inputSchema": {"type": "object", "properties": {"operation_id": {"type": "string", "pattern": "^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$"}}, "required": ["operation_id"], "additionalProperties": False},
        "annotations": {"readOnlyHint": True, "destructiveHint": False, "idempotentHint": True, "openWorldHint": False}
    },
    {
        "name": "nx_terminate_journal",
        "title": "Terminate stuck NX journal process",
        "description": (
            "Terminates an active or stuck standalone NX journal subprocess (run_journal.exe and its "
            "detached supervisor) recorded in active.json and clears the active.json lock marker. "
            "ONLY terminates stuck run_journal.exe/supervisor subprocesses and clears active.json; "
            "NEVER touches ugraf.exe or the MCP server process."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "force": {
                    "type": "boolean",
                    "default": True,
                    "description": (
                        "When true (default), forcefully terminates the recorded stuck "
                        "run_journal.exe/supervisor subprocess tree (never touching ugraf.exe)."
                    ),
                },
            },
            "additionalProperties": False,
        },
        "annotations": {
            "readOnlyHint": False,
            "destructiveHint": True,
            "idempotentHint": True,
            "openWorldHint": False,
        },
    },
]


def _inject_execute_option(schema: dict[str, Any]) -> dict[str, Any]:
    updated = dict(schema)
    if isinstance(updated.get("properties"), dict):
        updated["properties"] = {**updated["properties"], "execute": dict(_EXECUTE_SCHEMA)}
    if isinstance(updated.get("oneOf"), list):
        new_variants: list[Any] = []
        for variant in updated["oneOf"]:
            if isinstance(variant, dict) and isinstance(variant.get("properties"), dict):
                variant_copy = dict(variant)
                variant_copy["properties"] = {**variant_copy["properties"], "execute": dict(_EXECUTE_SCHEMA)}
                new_variants.append(variant_copy)
            else:
                new_variants.append(variant)
        updated["oneOf"] = new_variants
        if "properties" not in updated:
            updated["properties"] = {"execute": dict(_EXECUTE_SCHEMA)}
    return updated


for _tool in TOOLS:
    if isinstance(_tool.get("name"), str) and _tool["name"].startswith("nx_prepare_"):
        _tool["inputSchema"] = _inject_execute_option(_tool["inputSchema"])


class McpServer:
    def __init__(self, config: BridgeConfig) -> None:
        self._config = config
        self._bridge = JsonlBridge(config)
        self._unknown_operation_ids: set[str] = set()
        self._initialization_started = False
        self._initialized = False

    def close(self) -> None:
        self._bridge.close()

    def handle_message(self, message: Any) -> dict[str, Any] | None:
        if not isinstance(message, dict):
            return self._error(None, -32600, "Invalid Request")

        request_id = message.get("id")
        valid_id = "id" not in message or self._valid_id(request_id)
        if message.get("jsonrpc") != "2.0" or not isinstance(message.get("method"), str):
            return self._error(request_id if valid_id else None, -32600, "Invalid Request")
        if set(message) - {"jsonrpc", "id", "method", "params"}:
            return self._error(request_id if valid_id else None, -32600, "Invalid Request")
        if not valid_id:
            return self._error(None, -32600, "Invalid Request")

        # A notification has no id and never receives a JSON-RPC response.
        if "id" not in message:
            self._handle_notification(message)
            return None

        method = message["method"]
        params = message.get("params", {})
        if not isinstance(params, dict):
            return self._error(request_id, -32602, "Invalid params")

        if method == "ping":
            if params:
                return self._error(request_id, -32602, "Invalid params")
            return self._result(request_id, {})
        if method == "initialize":
            return self._initialize(request_id, params)
        if method.startswith("notifications/"):
            return self._error(request_id, -32600, "Notifications must not include an id")
        if not self._initialized:
            return self._error(request_id, -32002, "Server not initialized")
        if method == "tools/list":
            return self._tools_list(request_id, params)
        if method == "tools/call":
            return self._tools_call(request_id, params)
        return self._error(request_id, -32601, "Method not found")

    @staticmethod
    def _valid_id(value: Any) -> bool:
        if isinstance(value, bool):
            return False
        if isinstance(value, str):
            return True
        if isinstance(value, int):
            return True
        if isinstance(value, float):
            return math.isfinite(value)
        return False

    def _handle_notification(self, message: dict[str, Any]) -> None:
        if message.get("jsonrpc") != "2.0" or not isinstance(message.get("method"), str):
            return
        method = message["method"]
        if method == "notifications/initialized":
            params = message.get("params", {})
            if self._initialization_started and isinstance(params, dict) and not params:
                self._initialized = True
                return
        # Other notifications are intentionally ignored. JSON-RPC notifications have no response.

    def _initialize(self, request_id: Any, params: dict[str, Any]) -> dict[str, Any]:
        if self._initialization_started:
            return self._error(request_id, -32600, "Already initialized")
        protocol_version = params.get("protocolVersion")
        if not isinstance(protocol_version, str) or not protocol_version:
            return self._error(request_id, -32602, "Invalid params")
        if not isinstance(params.get("capabilities"), dict):
            return self._error(request_id, -32602, "Invalid params")
        client_info = params.get("clientInfo")
        if (
            not isinstance(client_info, dict)
            or not isinstance(client_info.get("name"), str)
            or not isinstance(client_info.get("version"), str)
        ):
            return self._error(request_id, -32602, "Invalid params")
        self._initialization_started = True
        return self._result(
            request_id,
            {
                "protocolVersion": PROTOCOL_VERSION,
                "capabilities": {"tools": {}},
                "serverInfo": {"name": SERVER_NAME, "version": __version__},
                "instructions": (
                    "UG-Modeling-plugins V2 (NX2506 & UG11 direct bridges). "
                    "Call nx_ensure_ready to prepare or reuse the NX connection (allow_launch defaults to true); "
                    "STARTING means retry after NX startup or resolving a license dialog. This does not take ownership. "
                    "Bridge status and diagnostic ping use local bridge data without launching NX. Model reads require "
                    "AI_OWNED session state and read-only errors never freeze writes. Call nx_takeover (all parameters "
                    "optional; defaults to authorize=true, artifact_scope='current_work_part', auto-binding live PID "
                    "and session_epoch while strictly validating explicit values to guard against targeting the wrong "
                    "NX window). Both current_work_part and saved_independent_copy support full modeling writes when writable. "
                    "One-step workflow: pass execute=true on any nx_prepare_* tool to prepare, execute, wait for "
                    "completion, and refresh the live NX viewport (RefreshViews) in one call, or call nx_execute_plan "
                    "(wait=true by default) on a prepared plan. "
                    "Use nx_query_faces ('all_planar', 'all_cylindrical', 'all_conical', 'all_faces', or directional "
                    "planar selectors across solid and sheet bodies), nx_prepare_datum_plane (fixed/offset/angle/two-line "
                    "with DATUM_CSYS planes, solid/sheet faces, and linear edges), nx_prepare_sketch (up to 256 primitives, "
                    "reference lines, auto-projected face_frame, non-box selector_face), and the 5 sketch edit pairs "
                    "(corner, offset with copy_count/symmetric, pattern with custom mirror axis, projection, "
                    "reference_conversion). Create 3D features with nx_prepare_extrude (draft, thin-wall offset including "
                    "open-curve thin-wall solids, curve_ids), nx_prepare_revolve (curve_ids), nx_prepare_sweep (circle/arc/"
                    "spline/centered sections, sketch/spatial paths, booleans), nx_prepare_hole (blind flat-bottom "
                    "tip_angle_deg=0, intersecting/overhanging holes), nx_prepare_boolean, nx_prepare_chamfer and "
                    "nx_prepare_edge_blend (1..32 edges, sequential), nx_prepare_feature_mirror and "
                    "nx_prepare_feature_pattern (direct parent-body features), nx_prepare_spatial_curve (line, arc, "
                    "circle, 3D spline, helix), nx_prepare_thread and nx_prepare_helical_groove (custom axis_direction, "
                    "rectangular groove flank_angle_deg=0), and nx_prepare_v3_composition (non-blank incremental, 256 KB). "
                    "Edit sketch Driving dimensions (sketch_id+constraint_id+unit) or 3D feature/standalone numeric "
                    "expressions (feature_id and/or expression_name, optional unit) with nx_prepare_operation (plain "
                    "numeric constants p#=<num> by default). Save with nx_save_copy (reopen, allow_overwrite, in_place). "
                    "Writes require an AI_OWNED session and an unhalted write gate; if writes are frozen, use nx_unfreeze "
                    "to recover cleanly. nx_return always returns ownership even if writes were halted. Use operation_id "
                    "to query or cancel queued work, nx_verify_part for independent fresh native readback, and "
                    "nx_terminate_journal if a standalone run_journal.exe batch is stuck (never touches ugraf.exe)."
                    " " + SKETCH_PREFERENCE + " " + NAMING_PREFERENCE +
                    " During V3 planning, consider sharing a profile only when source identity, frame, "
                    "curves and drivers match and the consumers are intended to change together. "
                    "Keep independent features when drivers are independent even if their values match. "
                    "Equal angular spacing only prompts a circular pattern review: confirm complete "
                    "features, cut depth, target, edit intent and target-version capability. When available, "
                    "read design_guidance in the analysis, explain edit "
                    "impacts and relationships needing confirmation, and validate candidates before adoption."
                ),
            },
        )

    def _tools_list(self, request_id: Any, params: dict[str, Any]) -> dict[str, Any]:
        if set(params) - {"cursor", "_meta"}:
            return self._error(request_id, -32602, "Invalid params")
        if "cursor" in params:
            return self._error(request_id, -32602, "Pagination is not supported")
        return self._result(request_id, {"tools": TOOLS})

    def _tools_call(self, request_id: Any, params: dict[str, Any]) -> dict[str, Any]:
        if set(params) - {"name", "arguments", "_meta"}:
            return self._error(request_id, -32602, "Invalid params")
        name = params.get("name")
        arguments = params.get("arguments", {})
        if not isinstance(name, str) or not isinstance(arguments, dict):
            return self._error(request_id, -32602, "Invalid params")

        if (self._config.launch and self._config.launch.bridge_family == "UG11"
                and name not in _UG11_DIRECT_TOOLS and any(tool["name"] == name for tool in TOOLS)):
            reason = "This operation has no direct adapter for the selected UG11 bridge."
            return self._result(request_id, self._tool_error("UG11_OPERATION_UNSUPPORTED", reason))

        is_prepare_tool = name.startswith("nx_prepare_")
        execute_in_one_step = False
        if is_prepare_tool and "execute" in arguments:
            raw_execute = arguments["execute"]
            if not isinstance(raw_execute, bool):
                return self._error(request_id, -32602, "execute must be a boolean")
            execute_in_one_step = raw_execute
            arguments = {key: value for key, value in arguments.items() if key != "execute"}

        if is_prepare_tool and execute_in_one_step and self._unknown_operation_ids:
            return self._result(
                request_id,
                self._tool_error(
                    "CLIENT_OUTCOME_UNKNOWN",
                    "A previous operation outcome is unknown; call nx_get_operation or nx_unfreeze before executing another write.",
                ),
            )

        request: dict[str, Any] | None = None
        try:
            if name == "nx_run_journal":
                try:
                    launch = self._config.launch
                    result = journal.submit(arguments, nx_executable=launch.nx_executable if launch else None)
                except (ValueError, OSError) as exc:
                    return self._error(request_id, -32602, str(exc))
            elif name == "nx_get_journal":
                if set(arguments) != {"operation_id"}:
                    return self._error(request_id, -32602, "nx_get_journal requires only operation_id")
                try:
                    result = journal.get(arguments["operation_id"])
                except ValueError as exc:
                    return self._error(request_id, -32602, str(exc))
            elif name == "nx_terminate_journal":
                if set(arguments) - {"force"}:
                    return self._error(request_id, -32602, "nx_terminate_journal accepts only optional boolean force")
                force = arguments.get("force", True)
                if not isinstance(force, bool):
                    return self._error(request_id, -32602, "force must be a boolean")
                try:
                    journal_root = journal._root()
                    result = journal.terminate_active_journal(journal_root, force=force)
                except (ValueError, OSError) as exc:
                    return self._result(request_id, self._tool_error("JOURNAL_TERMINATE_FAILED", str(exc)))
            elif name == "nx_ensure_ready":
                if set(arguments) - {"allow_launch"}:
                    return self._error(request_id, -32602, "nx_ensure_ready accepts only optional boolean allow_launch")
                allow_launch = arguments.get("allow_launch", True)
                if not isinstance(allow_launch, bool):
                    return self._error(request_id, -32602, "allow_launch must be a boolean")
                result = NxReadiness(self._config, self._bridge).ensure_ready(allow_launch=allow_launch)
                if isinstance(result.get("bridge_status"), dict):
                    result = {**result, "bridge_status": self._with_local_write_halt(result["bridge_status"])}
            elif name == "nx_get_capabilities":
                if arguments:
                    return self._error(request_id, -32602, "nx_get_capabilities accepts no arguments")
                result = self._capabilities()
            elif name == "nx_bridge_status":
                if arguments:
                    return self._error(request_id, -32602, "nx_bridge_status accepts no arguments")
                result = self._with_local_write_halt(self._bridge.call("bridge.status", {}))
            elif name == "nx_bridge_ping":
                if set(arguments) != {"nonce"}:
                    return self._error(request_id, -32602, "nx_bridge_ping requires only nonce")
                nonce = arguments["nonce"]
                if not isinstance(nonce, str) or not (1 <= len(nonce) <= 128):
                    return self._error(request_id, -32602, "nonce must be a string of length 1 through 128")
                try:
                    nonce.encode("utf-8", errors="strict")
                except UnicodeEncodeError:
                    return self._error(request_id, -32602, "nonce must contain valid Unicode text")
                result = self._bridge.call("bridge.dispatch_probe", {"nonce": nonce})
            elif name == "nx_takeover":
                allowed = {"expected_pid", "expected_part_path", "artifact_scope", "authorize", "expected_session_epoch"}
                if set(arguments) - allowed:
                    return self._error(
                        request_id,
                        -32602,
                        "nx_takeover supports only optional expected_pid, expected_session_epoch, expected_part_path, artifact_scope, and authorize",
                    )
                authorize = arguments.get("authorize", True)
                if authorize is not True:
                    return self._error(request_id, -32602, "authorize must be true to take session ownership")
                artifact_scope = arguments.get("artifact_scope", "current_work_part")
                if artifact_scope not in ("saved_independent_copy", "current_work_part"):
                    return self._error(request_id, -32602, "artifact_scope must be saved_independent_copy or current_work_part")
                expected_part_path = arguments.get("expected_part_path", "")
                if not isinstance(expected_part_path, str) or len(expected_part_path) > 4096:
                    return self._error(request_id, -32602, "expected_part_path must be a string of at most 4096 characters")
                if not expected_part_path.strip() and artifact_scope != "current_work_part":
                    return self._error(request_id, -32602, "expected_part_path may be empty only for current_work_part")

                pid_provided = "expected_pid" in arguments
                epoch_provided = "expected_session_epoch" in arguments
                expected_pid: int | None = None
                session_epoch: str | None = None

                if pid_provided:
                    raw_pid = arguments["expected_pid"]
                    if isinstance(raw_pid, bool) or not isinstance(raw_pid, int) or raw_pid <= 0:
                        return self._error(request_id, -32602, "expected_pid must be a positive integer")
                    expected_pid = raw_pid
                if epoch_provided:
                    raw_epoch = arguments["expected_session_epoch"]
                    if (not isinstance(raw_epoch, str) or len(raw_epoch) > 40
                            or re.fullmatch(r"[1-9][0-9]*:[1-9][0-9]*", raw_epoch, re.ASCII) is None
                            or int(raw_epoch.split(":", 1)[1]) > 3155378975999999999):
                        return self._error(request_id, -32602, "expected_session_epoch must be canonical expected_pid:UTC-start-ticks")
                    epoch_pid = int(raw_epoch.split(":", 1)[0])
                    if pid_provided and epoch_pid != expected_pid:
                        return self._error(request_id, -32602, "expected_session_epoch must match expected_pid:UTC-start-ticks")
                    if not pid_provided:
                        expected_pid = epoch_pid
                        pid_provided = True
                    session_epoch = raw_epoch

                if not pid_provided or not epoch_provided:
                    live_status = self._bridge.call("bridge.status", {})
                    live_pid = live_status.get("pid")
                    live_epoch = live_status.get("session_epoch")
                    if not pid_provided:
                        if isinstance(live_pid, bool) or not isinstance(live_pid, int) or live_pid <= 0:
                            return self._result(
                                request_id,
                                self._tool_error("BRIDGE_PID_UNAVAILABLE", "Live bridge status did not report a valid NX PID."),
                            )
                        expected_pid = live_pid
                    if (not epoch_provided and isinstance(live_epoch, str)
                            and re.fullmatch(r"[1-9][0-9]*:[1-9][0-9]*", live_epoch, re.ASCII) is not None
                            and live_epoch.startswith(str(expected_pid) + ":")):
                        session_epoch = live_epoch

                assert expected_pid is not None
                wire_arguments: dict[str, Any] = {
                    "expected_pid": expected_pid,
                    "expected_part_path": expected_part_path,
                    "artifact_scope": artifact_scope,
                    "authorize": True,
                }
                if session_epoch is not None:
                    wire_command = "ownership.takeover_if_session"
                    wire_arguments["expected_session_epoch"] = session_epoch
                else:
                    wire_command = "ownership.takeover"
                result = self._bridge.call(wire_command, wire_arguments)
            elif name == "nx_return":
                if set(arguments) != {"ownership_id", "binding_epoch"}:
                    return self._error(request_id, -32602, "nx_return requires ownership_id and binding_epoch")
                ownership_id = arguments["ownership_id"]
                binding_epoch = arguments["binding_epoch"]
                if not isinstance(ownership_id, str) or not ownership_id.strip():
                    return self._error(request_id, -32602, "ownership_id must be a non-empty string")
                if isinstance(binding_epoch, bool) or not isinstance(binding_epoch, int) or binding_epoch < 1:
                    return self._error(request_id, -32602, "binding_epoch must be a positive integer")
                result = self._bridge.call("ownership.return", {
                    "ownership_id": ownership_id,
                    "binding_epoch": binding_epoch,
                })
                if isinstance(result, dict) and (
                    result.get("cleared_write_halt") is True
                    or (result.get("ownership_state") == "HUMAN_OWNED" and result.get("writes_halted") is False)
                ):
                    self._unknown_operation_ids.clear()
            elif name == "nx_unfreeze":
                if arguments:
                    return self._error(request_id, -32602, "nx_unfreeze accepts no arguments")
                cleared_local = sorted(self._unknown_operation_ids)
                result = self._bridge.call("ownership.unfreeze", {})
                self._unknown_operation_ids.clear()
                if cleared_local:
                    result = {**result, "cleared_local_unknown_operation_ids": cleared_local}
            elif name == "nx_get_session":
                if set(arguments) != {"ownership_id", "binding_epoch"}:
                    return self._error(request_id, -32602, "nx_get_session requires ownership_id and binding_epoch")
                ownership_id = arguments["ownership_id"]
                binding_epoch = arguments["binding_epoch"]
                if not isinstance(ownership_id, str) or not ownership_id.strip():
                    return self._error(request_id, -32602, "ownership_id must be a non-empty string")
                if isinstance(binding_epoch, bool) or not isinstance(binding_epoch, int) or binding_epoch < 1:
                    return self._error(request_id, -32602, "binding_epoch must be a positive integer")
                result = self._bridge.call("model.get_session", {
                    "ownership_id": ownership_id,
                    "binding_epoch": binding_epoch,
                })
            elif name == "nx_inspect_part":
                if set(arguments) != {"ownership_id", "binding_epoch"}:
                    return self._error(request_id, -32602, "nx_inspect_part requires ownership_id and binding_epoch")
                ownership_id = arguments["ownership_id"]
                binding_epoch = arguments["binding_epoch"]
                if not isinstance(ownership_id, str) or not ownership_id.strip():
                    return self._error(request_id, -32602, "ownership_id must be a non-empty string")
                if isinstance(binding_epoch, bool) or not isinstance(binding_epoch, int) or binding_epoch < 1:
                    return self._error(request_id, -32602, "binding_epoch must be a positive integer")
                result = self._bridge.call("model.inspect_part", {
                    "ownership_id": ownership_id,
                    "binding_epoch": binding_epoch,
                })
            elif name == "nx_v3_compare_design_options":
                if set(arguments) != {"plan", "groups"}:
                    raise _InvalidToolArguments("nx_v3_compare_design_options requires plan and groups")
                from .reference_rebuild.service import compare_design_options
                try:
                    result = compare_design_options(arguments["plan"], arguments["groups"])
                except ValueError as exc:
                    return self._result(request_id, self._tool_error("V3_DESIGN_COMPARISON_REJECTED", str(exc)))
            elif name == "nx_analyze_v3_reference":
                required = {"ownership_id", "binding_epoch", "revision_id", "snapshot_id", "linear", "angular"}
                if not required <= set(arguments) or not set(arguments) <= required | {"body_id"}:
                    raise _InvalidToolArguments("nx_analyze_v3_reference received missing or unsupported fields")
                request = {
                    "ownership_id": self._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
                    "binding_epoch": self._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
                    "revision_id": self._validated_nonempty_string(arguments["revision_id"], "revision_id"),
                    "snapshot_id": self._validated_nonempty_string(arguments["snapshot_id"], "snapshot_id"),
                }
                if "body_id" in arguments:
                    request["body_id"] = self._validated_nonempty_string(arguments["body_id"], "body_id")
                thresholds = {key: self._validated_positive_number(arguments[key], key) for key in ("linear", "angular")}
                from .reference_rebuild.service import analyze_current_reference, ReferenceBindingError
                try:
                    snapshot = self._bridge.call("model.inspect_reference", request)
                    result = analyze_current_reference(snapshot, request=request, tolerances=thresholds)
                except ReferenceBindingError as exc:
                    return self._result(request_id, self._tool_error("REFERENCE_READ_ERROR", str(exc)))
                except (ValueError, OSError) as exc:
                    return self._result(request_id, self._tool_error("V3_REFERENCE_REJECTED", str(exc)))
            elif name == "nx_inspect_reference":
                expected = {"ownership_id", "binding_epoch", "revision_id", "snapshot_id"}
                if not expected <= set(arguments) or not set(arguments) <= expected | {"body_id", "detail"}:
                    return self._error(request_id, -32602, "nx_inspect_reference requires ownership_id, binding_epoch, revision_id, snapshot_id, and optional body_id and detail")
                request = {
                    "ownership_id": self._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
                    "binding_epoch": self._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
                    "revision_id": self._validated_nonempty_string(arguments["revision_id"], "revision_id"),
                    "snapshot_id": self._validated_nonempty_string(arguments["snapshot_id"], "snapshot_id"),
                }
                if "body_id" in arguments:
                    request["body_id"] = self._validated_nonempty_string(arguments["body_id"], "body_id")
                if "detail" in arguments:
                    request["detail"] = self._validated_reference_detail(arguments["detail"])
                result = self._bridge.call("model.inspect_reference", request)
            elif name == "nx_query_faces":
                expected = {"ownership_id", "binding_epoch", "revision_id", "selector"}
                if set(arguments) not in (expected, expected | {"body_id"}):
                    return self._error(request_id, -32602, "nx_query_faces requires ownership_id, binding_epoch, revision_id, selector, and optional body_id")
                request = {
                    "ownership_id": self._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
                    "binding_epoch": self._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
                    "revision_id": self._validated_nonempty_string(arguments["revision_id"], "revision_id"),
                    "selector": self._validated_nonempty_string(arguments["selector"], "selector"),
                }
                if "body_id" in arguments:
                    request["body_id"] = self._validated_nonempty_string(arguments["body_id"], "body_id")
                result = self._bridge.call("model.query_faces", request)
            elif name == "nx_inspect_sketch":
                if set(arguments) != {"ownership_id", "binding_epoch", "sketch_id"}:
                    return self._error(request_id, -32602, "nx_inspect_sketch requires ownership_id, binding_epoch, and sketch_id")
                ownership_id = arguments["ownership_id"]
                binding_epoch = arguments["binding_epoch"]
                sketch_id = arguments["sketch_id"]
                if not isinstance(ownership_id, str) or not ownership_id.strip():
                    return self._error(request_id, -32602, "ownership_id must be a non-empty string")
                if isinstance(binding_epoch, bool) or not isinstance(binding_epoch, int) or binding_epoch < 1:
                    return self._error(request_id, -32602, "binding_epoch must be a positive integer")
                if not isinstance(sketch_id, str) or not sketch_id.strip():
                    return self._error(request_id, -32602, "sketch_id must be a non-empty string")
                result = self._bridge.call("model.inspect_sketch", {
                    "ownership_id": ownership_id,
                    "binding_epoch": binding_epoch,
                    "sketch_id": sketch_id,
                })
            elif name == "nx_get_operation":
                if set(arguments) != {"operation_id"}:
                    return self._error(request_id, -32602, "nx_get_operation requires only operation_id")
                operation_id = self._validated_operation_id(arguments["operation_id"])
                try:
                    result = self._bridge.call("operation.get", {"operation_id": operation_id})
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(operation_id)
                    raise
                operation_state = result.get("state") if isinstance(result, dict) else None
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(operation_id)
                operation_kind = result.get("kind") if isinstance(result, dict) else None
                operation_result = result.get("result") if isinstance(result, dict) else None
                combined_edit = isinstance(operation_result, dict) and operation_result.get("combined_edit") is True
                is_sketch_corner_operation = (
                    operation_kind == "edit_sketch_corner"
                    or operation_kind == "execute_edit_sketch_corner" and (
                        operation_state in {"QUEUED", "RUNNING", "FAILED", "UNKNOWN"} or combined_edit
                    )
                )
                is_sketch_offset_operation = (
                    operation_kind == "edit_sketch_offset"
                    or operation_kind == "execute_edit_sketch_offset" and (
                        operation_state in {"QUEUED", "RUNNING", "FAILED", "UNKNOWN"} or combined_edit
                    )
                )
                is_sketch_pattern_operation = (
                    operation_kind == "edit_sketch_pattern"
                    or operation_kind == "execute_edit_sketch_pattern" and (
                        operation_state in {"QUEUED", "RUNNING", "FAILED", "UNKNOWN"} or combined_edit
                    )
                )
                is_sketch_projection_operation = (
                    operation_kind == "edit_sketch_projection"
                    or operation_kind == "execute_edit_sketch_projection" and (
                        operation_state in {"QUEUED", "RUNNING", "FAILED", "UNKNOWN"} or combined_edit
                    )
                )
                is_sketch_reference_conversion_operation = (
                    operation_kind == "edit_sketch_reference_conversion"
                    or operation_kind == "execute_edit_sketch_reference_conversion" and (
                        operation_state in {"QUEUED", "RUNNING", "FAILED", "UNKNOWN", "CANCELLED"} or combined_edit
                    )
                )
                if (
                    isinstance(result, dict)
                    and (
                        is_sketch_corner_operation or is_sketch_offset_operation
                        or is_sketch_pattern_operation or is_sketch_projection_operation
                        or is_sketch_reference_conversion_operation
                    )
                ):
                    status_reader = (
                        self._sketch_reference_conversion_operation_status if is_sketch_reference_conversion_operation
                        else self._sketch_projection_operation_status if is_sketch_projection_operation
                        else self._sketch_pattern_operation_status if is_sketch_pattern_operation
                        else self._sketch_offset_operation_status if is_sketch_offset_operation
                        else self._sketch_corner_operation_status
                    )
                    operation_status = status_reader(operation_id, result)
                    if operation_status["structuredContent"].get("outcome_unknown") is True:
                        self._unknown_operation_ids.add(operation_id)
                    return self._result(request_id, operation_status)
            elif name == "nx_cancel_operation":
                if set(arguments) != {"operation_id"}:
                    return self._error(request_id, -32602, "nx_cancel_operation requires only operation_id")
                operation_id = self._validated_operation_id(arguments["operation_id"])
                try:
                    result = self._bridge.call("operation.cancel", {"operation_id": operation_id})
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(operation_id)
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(operation_id)
            elif name == "nx_prepare_sketch":
                request = self._validate_prepare_sketch(arguments)
                result = self._bridge.call("operation.prepare_sketch", request)
            elif name == "nx_prepare_sketch_corner":
                request = self._validate_prepare_sketch_corner(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_sketch_corner", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_edit_sketch_corner":
                request = self._validate_prepare_sketch_corner(arguments)
                if self._unknown_operation_ids:
                    return self._result(
                        request_id,
                        self._tool_error(
                            "CLIENT_OUTCOME_UNKNOWN",
                            "A previous write outcome is unknown; query its operation_id before submitting another write.",
                        ),
                    )
                try:
                    result = self._bridge.call("operation.edit_sketch_corner", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                        return self._result(
                            request_id,
                            self._sketch_corner_operation_status(
                                request["operation_id"], None, bridge_failure=exc,
                            ),
                        )
                    raise
                operation_status = self._sketch_corner_operation_status(request["operation_id"], result)
                if operation_status["structuredContent"].get("outcome_unknown") is True:
                    self._unknown_operation_ids.add(request["operation_id"])
                return self._result(request_id, operation_status)
            elif name == "nx_prepare_sketch_offset":
                request = self._validate_prepare_sketch_offset(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_sketch_offset", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_edit_sketch_offset":
                request = self._validate_prepare_sketch_offset(arguments)
                if self._unknown_operation_ids:
                    return self._result(
                        request_id,
                        self._tool_error(
                            "CLIENT_OUTCOME_UNKNOWN",
                            "A previous write outcome is unknown; query its operation_id before submitting another write.",
                        ),
                    )
                try:
                    result = self._bridge.call("operation.edit_sketch_offset", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                        return self._result(
                            request_id,
                            self._sketch_offset_operation_status(
                                request["operation_id"], None, bridge_failure=exc,
                            ),
                        )
                    raise
                operation_status = self._sketch_offset_operation_status(request["operation_id"], result)
                if operation_status["structuredContent"].get("outcome_unknown") is True:
                    self._unknown_operation_ids.add(request["operation_id"])
                return self._result(request_id, operation_status)
            elif name == "nx_prepare_sketch_pattern":
                request = self._validate_prepare_sketch_pattern(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_sketch_pattern", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_edit_sketch_pattern":
                request = self._validate_prepare_sketch_pattern(arguments)
                if self._unknown_operation_ids:
                    return self._result(
                        request_id,
                        self._tool_error(
                            "CLIENT_OUTCOME_UNKNOWN",
                            "A previous write outcome is unknown; query its operation_id before submitting another write.",
                        ),
                    )
                try:
                    result = self._bridge.call("operation.edit_sketch_pattern", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                        return self._result(
                            request_id,
                            self._sketch_pattern_operation_status(
                                request["operation_id"], None, bridge_failure=exc,
                            ),
                        )
                    raise
                operation_status = self._sketch_pattern_operation_status(request["operation_id"], result)
                if operation_status["structuredContent"].get("outcome_unknown") is True:
                    self._unknown_operation_ids.add(request["operation_id"])
                return self._result(request_id, operation_status)
            elif name == "nx_prepare_sketch_projection":
                request = self._validate_prepare_sketch_projection(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_sketch_projection", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_edit_sketch_projection":
                request = self._validate_prepare_sketch_projection(arguments)
                if self._unknown_operation_ids:
                    return self._result(
                        request_id,
                        self._tool_error(
                            "CLIENT_OUTCOME_UNKNOWN",
                            "A previous write outcome is unknown; query its operation_id before submitting another write.",
                        ),
                    )
                try:
                    result = self._bridge.call("operation.edit_sketch_projection", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                        return self._result(
                            request_id,
                            self._sketch_projection_operation_status(
                                request["operation_id"], None, bridge_failure=exc,
                            ),
                        )
                    raise
                operation_status = self._sketch_projection_operation_status(request["operation_id"], result)
                if operation_status["structuredContent"].get("outcome_unknown") is True:
                    self._unknown_operation_ids.add(request["operation_id"])
                return self._result(request_id, operation_status)
            elif name == "nx_prepare_sketch_reference_conversion":
                request = self._validate_prepare_sketch_reference_conversion(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown. Query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_sketch_reference_conversion", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_edit_sketch_reference_conversion":
                request = self._validate_prepare_sketch_reference_conversion(arguments)
                if self._unknown_operation_ids:
                    return self._result(
                        request_id,
                        self._tool_error(
                            "CLIENT_OUTCOME_UNKNOWN",
                            "A previous write outcome is unknown; query its operation_id before submitting another write.",
                        ),
                    )
                try:
                    result = self._bridge.call("operation.edit_sketch_reference_conversion", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                        return self._result(
                            request_id,
                            self._sketch_reference_conversion_operation_status(
                                request["operation_id"], None, bridge_failure=exc,
                            ),
                        )
                    raise
                operation_status = self._sketch_reference_conversion_operation_status(request["operation_id"], result)
                if operation_status["structuredContent"].get("outcome_unknown") is True:
                    self._unknown_operation_ids.add(request["operation_id"])
                return self._result(request_id, operation_status)
            elif name == "nx_prepare_datum_plane":
                request = self._validate_prepare_datum_plane(arguments)
                result = self._bridge.call("operation.prepare_datum_plane", request)
            elif name == "nx_prepare_extrude":
                request = self._validate_prepare_extrude(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_extrude", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_sweep":
                request = self._validate_prepare_sweep(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_sweep", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_revolve":
                request = self._validate_prepare_revolve(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_revolve", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_v3_composition":
                request = self._validate_prepare_v3_composition(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error("CLIENT_OUTCOME_UNKNOWN", "A previous operation outcome is unknown; query its operation_id before submitting another write."))
                try:
                    result = self._bridge.call("operation.prepare_v3_composition", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_boolean":
                request = self._validate_prepare_boolean(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_boolean", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_spatial_curve":
                request = self._validate_prepare_spatial_curve(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error("CLIENT_OUTCOME_UNKNOWN", "A previous operation outcome is unknown; query its operation_id before submitting another write."))
                try:
                    result = self._bridge.call("operation.prepare_spatial_curve", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_feature_mirror":
                request = self._validate_prepare_feature_mirror(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_feature_mirror", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_feature_pattern":
                request = self._validate_prepare_feature_pattern(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_feature_pattern", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_chamfer":
                request = self._validate_prepare_chamfer(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_chamfer", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_edge_blend":
                request = self._validate_prepare_edge_blend(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_edge_blend", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_hole":
                request = self._validate_prepare_hole(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_hole", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_thread":
                request = self._validate_prepare_thread(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_thread", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_helical_groove":
                request = self._validate_prepare_helical_groove(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare_helical_groove", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_prepare_operation":
                required_common = {"operation_id", "ownership_id", "binding_epoch", "revision_id", "value"}
                allowed = required_common | {"sketch_id", "constraint_id", "feature_id", "expression_name", "unit"}
                if not required_common <= set(arguments) <= allowed:
                    return self._error(
                        request_id,
                        -32602,
                        "nx_prepare_operation requires operation_id, ownership_id, binding_epoch, revision_id, value, and either (sketch_id, constraint_id, unit) or feature_id/expression_name with optional unit",
                    )
                request = self._validate_operation_prepare(arguments)
                if self._unknown_operation_ids:
                    return self._result(request_id, self._tool_error(
                        "CLIENT_OUTCOME_UNKNOWN",
                        "A previous operation outcome is unknown; query its operation_id before submitting another write.",
                    ))
                try:
                    result = self._bridge.call("operation.prepare", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_execute_plan":
                expected = {"operation_id", "ownership_id", "binding_epoch", "plan_id"}
                if not expected <= set(arguments) or not set(arguments) <= expected | {"wait"}:
                    return self._error(
                        request_id,
                        -32602,
                        "nx_execute_plan requires operation_id, ownership_id, binding_epoch, plan_id, and optional boolean wait",
                    )
                wait = arguments.get("wait", True)
                if not isinstance(wait, bool):
                    return self._error(request_id, -32602, "wait must be a boolean")
                request = self._validate_operation_execute(arguments)
                if self._unknown_operation_ids:
                    return self._result(
                        request_id,
                        self._tool_error(
                            "CLIENT_OUTCOME_UNKNOWN",
                            "A previous execute_plan outcome is unknown; query its operation_id or call nx_unfreeze before submitting more writes.",
                        ),
                    )
                result = self._execute_plan_internal(request, wait=wait)
            elif name == "nx_verify_part":
                expected = {"operation_id", "ownership_id", "binding_epoch", "execute_operation_id"}
                if set(arguments) != expected:
                    return self._error(request_id, -32602, "nx_verify_part requires exactly operation_id, ownership_id, binding_epoch, and execute_operation_id")
                request = self._validate_operation_verify(arguments)
                try:
                    result = self._bridge.call("operation.verify_part", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            elif name == "nx_save_copy":
                required = {"operation_id", "ownership_id", "binding_epoch"}
                allowed = required | {"target_path", "reopen", "allow_overwrite", "in_place"}
                if not required <= set(arguments) <= allowed:
                    return self._error(
                        request_id,
                        -32602,
                        "nx_save_copy requires operation_id, ownership_id, binding_epoch, target_path (required when in_place is false), and optional boolean reopen, allow_overwrite, in_place",
                    )
                request = self._validate_save_copy(arguments)
                if self._unknown_operation_ids:
                    return self._result(
                        request_id,
                        self._tool_error(
                            "CLIENT_OUTCOME_UNKNOWN",
                            "A previous write or save outcome is unknown; query its operation_id or call nx_unfreeze before submitting another write.",
                        ),
                    )
                try:
                    result = self._bridge.call("operation.save_copy", request)
                except BridgeFailure as exc:
                    if exc.outcome_unknown:
                        self._unknown_operation_ids.add(request["operation_id"])
                    raise
                if self._is_uncertain_operation_result(result):
                    self._unknown_operation_ids.add(request["operation_id"])
            else:
                return self._error(request_id, -32602, f"Unknown tool: {name}")

            if is_prepare_tool and execute_in_one_step:
                assert request is not None
                result = self._finish_one_step_prepare_execute(result, request)
        except _InvalidToolArguments as exc:
            return self._error(request_id, -32602, str(exc))
        except BridgeFailure as exc:
            is_non_freezing_tool = name in _READ_ONLY_TOOLS or name in {"nx_return", "nx_unfreeze", "nx_terminate_journal"}
            details = getattr(exc, "details", None)
            details_uncertain = isinstance(details, dict) and (
                details.get("writes_halted") is True or details.get("outcome_unknown") is True
            )
            failure_uncertain = (
                not is_non_freezing_tool
                and (
                    exc.outcome_unknown
                    or exc.code in _UNKNOWN_BRIDGE_FAILURE_CODES
                    or details_uncertain
                )
            )
            if failure_uncertain:
                operation_id = arguments.get("operation_id")
                if not (isinstance(operation_id, str) and 1 <= len(operation_id) <= 128):
                    details_op_id = details.get("operation_id") if isinstance(details, dict) else None
                    if isinstance(details_op_id, str) and 1 <= len(details_op_id) <= 128:
                        operation_id = details_op_id
                    else:
                        operation_id = f"{name}:{exc.code}"
                self._unknown_operation_ids.add(operation_id)
            response = self._tool_error(exc.code, bridge_error_message(exc.message))
            if isinstance(details, dict) and details:
                response["structuredContent"]["details"] = sanitize_operation_failure(details)
            has_operation_id = isinstance(arguments.get("operation_id"), str) and bool(arguments["operation_id"])
            response["structuredContent"]["diagnostic"] = bridge_diagnostic(
                exc.code, exc.message, outcome_unknown=failure_uncertain, operation_id_available=has_operation_id,
                native_code=exc.native_code)
            response["content"][0]["text"] += "\n" + response["structuredContent"]["diagnostic"]["next_step"]
            return self._result(request_id, response)
        except Exception as exc:  # Keep protocol output safe; diagnostic details go only to stderr.
            print(f"bridge call failed ({type(exc).__name__})", file=sys.stderr, flush=True)
            return self._result(
                request_id,
                self._tool_error("BRIDGE_INTERNAL_ERROR", "The local bridge request failed."),
            )
        response = self._tool_success(result)
        if name == "nx_inspect_reference" and result.get("ok") is not True:
            response["isError"] = True
        return self._result(request_id, response)

    def _poll_operation_until_terminal(
        self,
        operation_id: str,
        initial_result: dict[str, Any],
        *,
        timeout_seconds: float | None = None,
    ) -> dict[str, Any]:
        result = initial_result
        state = result.get("state") if isinstance(result, dict) else None
        if not isinstance(state, str) or state in _TERMINAL_OPERATION_STATES or state not in _PENDING_OPERATION_STATES:
            return result
        budget = timeout_seconds if timeout_seconds is not None else max(30.0, float(self._config.timeout_seconds))
        deadline = time.monotonic() + budget
        delay = 0.05
        while time.monotonic() < deadline:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
            time.sleep(min(delay, remaining))
            delay = min(delay * 1.5, 0.25)
            remaining_after_sleep = deadline - time.monotonic()
            if remaining_after_sleep <= 0:
                break
            polled = self._bridge.call(
                "operation.get",
                {"operation_id": operation_id},
                timeout_seconds=min(float(self._config.timeout_seconds), max(1.0, remaining_after_sleep)),
            )
            result = polled
            state = result.get("state") if isinstance(result, dict) else None
            if not isinstance(state, str) or state in _TERMINAL_OPERATION_STATES or state not in _PENDING_OPERATION_STATES:
                return result
        if isinstance(result, dict):
            return {
                **result,
                "wait_timed_out": True,
                "wait_timeout_seconds": budget,
            }
        return result

    def _execute_plan_internal(self, request: dict[str, Any], *, wait: bool = True) -> dict[str, Any]:
        try:
            result = self._bridge.call("operation.execute_plan", request)
        except BridgeFailure as exc:
            if exc.outcome_unknown:
                self._unknown_operation_ids.add(request["operation_id"])
            raise
        if self._is_uncertain_operation_result(result):
            self._unknown_operation_ids.add(request["operation_id"])
            return result
        if wait:
            try:
                result = self._poll_operation_until_terminal(request["operation_id"], result)
            except BridgeFailure as exc:
                if exc.outcome_unknown:
                    self._unknown_operation_ids.add(request["operation_id"])
                raise
            if self._is_uncertain_operation_result(result):
                self._unknown_operation_ids.add(request["operation_id"])
        return result

    @staticmethod
    def _extract_plan_info(prepared: dict[str, Any]) -> tuple[str | None, str | None]:
        plan_id: str | None = None
        plan_hash: str | None = None
        nested = prepared.get("result")
        plan_obj = nested.get("plan") if isinstance(nested, dict) else None
        for container in (plan_obj, nested, prepared):
            if isinstance(container, dict):
                if plan_id is None and isinstance(container.get("plan_id"), str) and container["plan_id"].strip():
                    plan_id = container["plan_id"]
                if plan_hash is None and isinstance(container.get("plan_hash"), str) and container["plan_hash"].strip():
                    plan_hash = container["plan_hash"]
        return plan_id, plan_hash

    @staticmethod
    def _derive_execute_operation_id(prepare_operation_id: str) -> str:
        candidate = f"{prepare_operation_id}-exec"
        if len(candidate) <= 128:
            return candidate
        digest = hashlib.sha256(prepare_operation_id.encode("utf-8")).hexdigest()[:12]
        return f"{prepare_operation_id[:110]}-exec-{digest}"

    def _finish_one_step_prepare_execute(
        self,
        prepare_result: dict[str, Any],
        prepare_request: dict[str, Any],
    ) -> dict[str, Any]:
        prepare_op_id = (
            prepare_result.get("operation_id")
            if isinstance(prepare_result, dict) and isinstance(prepare_result.get("operation_id"), str)
            else prepare_request["operation_id"]
        )
        prepared = prepare_result
        if isinstance(prepared, dict) and prepared.get("state") in _PENDING_OPERATION_STATES:
            try:
                prepared = self._poll_operation_until_terminal(prepare_op_id, prepared)
            except BridgeFailure as exc:
                if exc.outcome_unknown:
                    self._unknown_operation_ids.add(prepare_op_id)
                raise
            if self._is_uncertain_operation_result(prepared):
                self._unknown_operation_ids.add(prepare_op_id)
                return prepared

        if not isinstance(prepared, dict):
            return prepared
        state = prepared.get("state")
        if prepared.get("ok") is False or prepared.get("error") is not None:
            return prepared
        if state is not None and state != "SUCCEEDED":
            return prepared

        plan_id, plan_hash = self._extract_plan_info(prepared)
        if not plan_id:
            return prepared

        exec_op_id = self._derive_execute_operation_id(prepare_op_id)
        exec_request = {
            "operation_id": exec_op_id,
            "ownership_id": prepare_request["ownership_id"],
            "binding_epoch": prepare_request["binding_epoch"],
            "plan_id": plan_id,
        }
        exec_result = self._execute_plan_internal(exec_request, wait=True)
        prepared_summary: dict[str, Any] = {
            "operation_id": prepare_op_id,
            "plan_id": plan_id,
            "executed_in_one_step": True,
        }
        if plan_hash is not None:
            prepared_summary["plan_hash"] = plan_hash
        if isinstance(prepared.get("kind"), str):
            prepared_summary["kind"] = prepared["kind"]
        if isinstance(state, str):
            prepared_summary["state"] = state
        return {
            **exec_result,
            "executed_in_one_step": True,
            "prepared": prepared_summary,
        }

    def _capabilities(self) -> dict[str, Any]:
        state = "UNKNOWN"
        read_enabled = False
        status: dict[str, Any] = {}
        unavailable_reason: dict[str, str] | None = None
        if not self._config.configured:
            unavailable_reason = {
                "code": "BRIDGE_UNCONFIGURED",
                "message": "No NX bridge session is configured.",
            }
        else:
            try:
                cached_status = self._with_local_write_halt(self._bridge.call("bridge.status", {}))
                status = cached_status
                state_value = cached_status.get("ownership_state")
                if isinstance(state_value, str):
                    state = state_value
                read_enabled = cached_status.get("model_read_available") is True
                if not read_enabled:
                    if cached_status.get("model_adapter_scope") == "transport_only":
                        code = "UG11_MODEL_ADAPTER_UNAVAILABLE"
                        message = "The loaded UG11 bridge implements transport and the dispatch probe."
                    elif state == "HUMAN_OWNED":
                        code = "OWNERSHIP_REQUIRED"
                        message = "Model reads require an active AI_OWNED session (call nx_takeover)."
                    else:
                        code = "MODEL_READ_UNAVAILABLE"
                        message = f"Model reads are unavailable while ownership state is {state}."
                    unavailable_reason = {"code": code, "message": message}
            except BridgeFailure as exc:
                unavailable_reason = {"code": exc.code, "message": bridge_error_message(exc.message)}
        status = self._with_local_write_halt(status)
        launch = self._config.launch
        if ((launch and launch.bridge_family == "UG11") or
                status.get("model_adapter_scope") in {"transport_only", "ug11_direct"}):
            return self._ug11_capabilities(status, state, read_enabled, unavailable_reason)
        binding_identity = status.get("binding_identity")
        if not isinstance(binding_identity, dict):
            binding_identity = {}
        artifact_scope = binding_identity.get("artifact_scope")
        write_enabled = (
            status.get("model_write_enabled") is True
            and state == "AI_OWNED"
            and status.get("writes_halted") is False
        )
        helical_adapter_available = status.get("model_helical_adapter_available") is True
        helical_write_enabled = (
            status.get("model_helical_write_enabled") is True
            and helical_adapter_available
            and state == "AI_OWNED"
            and status.get("writes_halted") is False
            and not self._unknown_operation_ids
        )
        datum_plane_adapter_available = status.get("model_datum_plane_adapter_available") is True
        datum_plane_write_enabled = (
            datum_plane_adapter_available
            and write_enabled
            and not self._unknown_operation_ids
        )
        sketch_offset_adapter_available = status.get("model_sketch_offset_adapter_available") is True
        sketch_offset_write_enabled = (
            sketch_offset_adapter_available
            and write_enabled
            and not self._unknown_operation_ids
        )
        sketch_pattern_adapter_available = status.get("model_sketch_pattern_adapter_available") is True
        sketch_pattern_write_enabled = (
            sketch_pattern_adapter_available
            and write_enabled
            and not self._unknown_operation_ids
        )
        sketch_projection_adapter_available = status.get("model_sketch_projection_adapter_available") is True
        sketch_projection_write_enabled = (
            sketch_projection_adapter_available
            and write_enabled
            and not self._unknown_operation_ids
        )
        sketch_reference_conversion_adapter_available = status.get("model_sketch_reference_conversion_adapter_available") is True
        sketch_reference_conversion_write_enabled = (
            sketch_reference_conversion_adapter_available
            and write_enabled
            and status.get("model_sketch_reference_conversion_write_enabled") is not False
            and not self._unknown_operation_ids
        )
        sweep_adapter_available = status.get("model_sweep_adapter_available") is True
        sweep_write_enabled = (status.get("model_sweep_write_enabled") is True and sweep_adapter_available and write_enabled and not self._unknown_operation_ids)
        revolve_adapter_available = status.get("model_revolve_adapter_available") is True
        revolve_write_enabled = (
            status.get("model_revolve_write_enabled") is True
            and revolve_adapter_available
            and write_enabled
            and not self._unknown_operation_ids
        )
        boolean_adapter_available = status.get("model_boolean_adapter_available") is True
        boolean_write_enabled = (status.get("model_boolean_write_enabled") is True and boolean_adapter_available and write_enabled and not self._unknown_operation_ids)
        feature_pattern_adapter_available = status.get("model_feature_pattern_adapter_available") is True
        feature_pattern_write_enabled = (status.get("model_feature_pattern_write_enabled") is True and
                                         feature_pattern_adapter_available and write_enabled and not self._unknown_operation_ids)
        feature_mirror_adapter_available = status.get("model_feature_mirror_adapter_available") is True
        feature_mirror_write_enabled = (status.get("model_feature_mirror_write_enabled") is True and
                                        feature_mirror_adapter_available and write_enabled and not self._unknown_operation_ids)
        spatial_curve_adapter_available = status.get("model_spatial_curve_adapter_available") is True
        spatial_curve_write_enabled = (status.get("model_spatial_curve_write_enabled") is True and
                                       spatial_curve_adapter_available and write_enabled and not self._unknown_operation_ids)
        chamfer_adapter_available = status.get("model_chamfer_adapter_available") is True
        chamfer_write_enabled = (status.get("model_chamfer_write_enabled") is True and
                                  chamfer_adapter_available and write_enabled and not self._unknown_operation_ids)
        edge_blend_adapter_available = status.get("model_edge_blend_adapter_available") is True
        edge_blend_write_enabled = (status.get("model_edge_blend_write_enabled") is True and
                                    edge_blend_adapter_available and write_enabled and not self._unknown_operation_ids)
        hole_adapter_available = status.get("model_hole_adapter_available") is True
        hole_write_enabled = (
            status.get("model_hole_write_enabled") is True
            and hole_adapter_available and write_enabled and not self._unknown_operation_ids
        )
        v3_composition_adapter_available = status.get("model_v3_composition_adapter_available") is True
        v3_composition_write_enabled = (
            status.get("model_v3_composition_write_enabled") is True
            and v3_composition_adapter_available and write_enabled and not self._unknown_operation_ids
        )
        save_options_adapter_available = status.get("model_save_options_adapter_available") is True
        capabilities = {
            "protocol_version": PROTOCOL_VERSION,
            "bridge_configured": self._config.configured,
            "connection_preparation": {
                "tool": "nx_ensure_ready",
                "automatic_launch_configured": self._config.launch is not None,
                "startup_probe_budget_seconds": self._config.launch.ready_timeout_seconds if self._config.launch else 2.0,
                "bounded_helper_cleanup_additional": True,
                "changes_ownership": False,
                "diagnostics_launch_nx": False,
            },
            "available_operations": [
                "bridge.status", "bridge.dispatch_probe", "ownership.takeover", "ownership.return", "ownership.unfreeze",
                "model.get_session", "model.inspect_part", "model.inspect_reference", "model.inspect_sketch", "model.query_faces",
                "operation.get", "operation.cancel", "operation.prepare", "operation.prepare_sketch",
                "operation.prepare_sketch_corner", "operation.edit_sketch_corner",
                "operation.prepare_sketch_offset", "operation.edit_sketch_offset",
                "operation.prepare_sketch_pattern", "operation.edit_sketch_pattern",
                "operation.prepare_sketch_projection", "operation.edit_sketch_projection",
                "operation.prepare_sketch_reference_conversion", "operation.edit_sketch_reference_conversion",
                "operation.prepare_datum_plane",
                "operation.prepare_extrude", "operation.prepare_revolve", "operation.prepare_thread", "operation.prepare_helical_groove",
                "operation.execute_plan",
                "operation.verify_part", "operation.save_copy",
            ],
            "standalone_journal": _standalone_journal_support(),
            "ownership_state": state,
            "model_access": {"read": read_enabled, "write": write_enabled, "control": False},
            "model_read_implemented": True,
            "model_read_enabled": read_enabled,
            "model_read_available": read_enabled,
            "model_helical_adapter_available": helical_adapter_available,
            "model_helical_write_enabled": helical_write_enabled,
            "model_datum_plane_adapter_available": datum_plane_adapter_available,
            "model_datum_plane_write_enabled": datum_plane_write_enabled,
            "model_sketch_offset_adapter_available": sketch_offset_adapter_available,
            "model_sketch_offset_write_enabled": sketch_offset_write_enabled,
            "model_sketch_pattern_adapter_available": sketch_pattern_adapter_available,
            "model_sketch_pattern_write_enabled": sketch_pattern_write_enabled,
            "model_sketch_projection_adapter_available": sketch_projection_adapter_available,
            "model_sketch_projection_write_enabled": sketch_projection_write_enabled,
            "model_sketch_reference_conversion_adapter_available": sketch_reference_conversion_adapter_available,
            "model_sketch_reference_conversion_write_enabled": sketch_reference_conversion_write_enabled,
            "model_sweep_adapter_available": sweep_adapter_available,
            "model_sweep_write_enabled": sweep_write_enabled,
            "model_revolve_adapter_available": revolve_adapter_available,
            "model_revolve_write_enabled": revolve_write_enabled,
            "model_boolean_adapter_available": boolean_adapter_available,
            "model_boolean_write_enabled": boolean_write_enabled,
            "model_feature_pattern_adapter_available": feature_pattern_adapter_available,
            "model_feature_pattern_write_enabled": feature_pattern_write_enabled,
            "model_feature_mirror_adapter_available": feature_mirror_adapter_available,
            "model_feature_mirror_write_enabled": feature_mirror_write_enabled,
            "model_spatial_curve_adapter_available": spatial_curve_adapter_available,
            "model_spatial_curve_write_enabled": spatial_curve_write_enabled,
            "model_chamfer_adapter_available": chamfer_adapter_available,
            "model_chamfer_write_enabled": chamfer_write_enabled,
            "model_edge_blend_adapter_available": edge_blend_adapter_available,
            "model_edge_blend_write_enabled": edge_blend_write_enabled,
            "model_hole_adapter_available": hole_adapter_available,
            "model_hole_write_enabled": hole_write_enabled,
            "model_v3_composition_adapter_available": v3_composition_adapter_available,
            "model_v3_composition_write_enabled": v3_composition_write_enabled,
            "model_save_options_adapter_available": save_options_adapter_available,
            "model_read_requires": ["AI_OWNED", "ownership_id", "binding_epoch"],
            "artifact_scope": artifact_scope,
            "default_artifact_scope": "current_work_part",
            "supported_artifact_scopes": ["current_work_part", "saved_independent_copy"],
            "revision_schema": "m2-semantic-v1",
            "revision_source": "monotonic revision_id with canonical semantic snapshot comparison; not a digest",
            "read_support": {
                "session": ["NX_FULL_VERSION", "Session epoch", "load instance", "active Work Part identity"],
                "part": ["units", "part inventory", "body/face/edge identities", "feature graph", "sketches", "expressions", "dependencies"],
                "sketch_geometry_detail": ["LINE", "ARC", "ELLIPSE", "ELLIPTICAL_ARC", "SPLINE"],
                "sketch_geometry_reference_fields": ["reference_status", "reference_status_value", "reference_curve_solver_semantics"],
                "sketch_dimension_fields": ["dimension_state", "solver_participation", "computed_size", "expression_value", "expression_flags"],
                "arc_geometry_fields": ["center", "radius_mm", "start_angle_rad", "end_angle_rad", "start", "end", "normal"],
                "ellipse_geometry_fields": ["center", "major_radius_mm", "minor_radius_mm", "major_axis_direction", "start_angle_rad", "end_angle_rad", "start", "end", "normal"],
                "spline_geometry_fields": ["degree", "periodic", "interpolation_point_count", "interpolation_points", "interpolation_parameters", "start", "end"],
                "spline_nurbs_definition_fields": ["degree", "order", "pole_count", "rational", "knots", "poles", "weights", "start_parameter", "end_parameter"],
                "feature_parameters": "metadata and created expressions; type-specific parameters are reported unsupported unless implemented",
            },
            "model_native_geometry_support": {
                "prepare_operations": [
                    "operation.prepare_datum_plane", "operation.prepare_sketch", "operation.prepare_extrude", "operation.prepare_revolve",
                    "operation.prepare_sketch_corner", "operation.prepare_sketch_offset", "operation.prepare_sketch_pattern",
                    "operation.prepare_sketch_projection", "operation.prepare_sketch_reference_conversion",
                    "operation.prepare_thread", "operation.prepare_helical_groove",
                ],
                "sweep": {
                    "prepare_operation": "operation.prepare_sweep",
                    "adapter_available": sweep_adapter_available,
                    "write_enabled": sweep_write_enabled,
                    "sections": "closed or open sketch profiles (Line, Arc, Circle, Ellipse, EllipticalArc, Spline) including centered sections",
                    "path_sources": "spatial curves and sketch curves (1 to 64 unique curve IDs)",
                    "modes": ["create", "unite", "subtract", "intersect"],
                    "boolean_target": "explicit target_body_id required for unite, subtract, and intersect; forbidden for create; sheet output requires mode='create'",
                    "path_curve_count": "1 to 64 unique curve IDs",
                    "orientation_modes": {
                        "transport": "zero twist; native Fixed orientation",
                        "linear_twist": "native ByAngularLaw Linear for the requested right-hand end angle",
                    },
                    "twist_angle_deg": "explicit finite angle in [-3600, 3600]; transport requires zero",
                    "verification": "S01 lightweight verification (NX update status, body consistency, RefreshViews, and native sweep readback); sweeps do not block subsequent writes",
                },
                "boolean": {
                    "prepare_operation": "operation.prepare_boolean",
                    "adapter_available": boolean_adapter_available,
                    "write_enabled": boolean_write_enabled,
                    "operations": ["unite", "subtract", "intersect"],
                    "intersect_semantics": "target intersected with the union of all tools",
                    "tool_count": "1 to 32 distinct solid bodies; explicit retain_tools boolean",
                    "unchanged_or_empty_result": "empty results are rejected and rolled back; equal-volume or zero-net-volume results are accepted when NX update succeeds and bodies are consistent",
                },
                "feature_mirror": {
                    "prepare_operation": "operation.prepare_feature_mirror",
                    "adapter_available": feature_mirror_adapter_available,
                    "write_enabled": feature_mirror_write_enabled,
                    "seed_scope": "arbitrary work-part seed features (holes, bosses/cuts, revolves, chamfers, blends, etc.), including flush/parent-body mirrors",
                    "plane_inputs": ["plane_origin_mm and plane_normal (unit length within 1e-9)", "datum_plane_id (datum plane, DATUM_CSYS internal plane, or planar face_id)"],
                    "verification": "S01 lightweight verification (NX update status, body consistency, and MirrorFeature readback)",
                },
                "spatial_curve": {
                    "prepare_operation": "operation.prepare_spatial_curve",
                    "adapter_available": spatial_curve_adapter_available,
                    "write_enabled": spatial_curve_write_enabled,
                    "types": ["line", "arc", "circle", "spline", "helix"],
                    "frame": "world XYZ; mm; arc angles in degrees; auto-normalized normal and Gram-Schmidt auto-orthogonalized x_axis (optional on circle and helix); spline interpolates 2..256 points (optional degree 1..5); helix supports pitch_mm, turns <= 200, and optional handedness",
                },
                "feature_pattern": {
                    "prepare_operation": "operation.prepare_feature_pattern",
                    "adapter_available": feature_pattern_adapter_available,
                    "write_enabled": feature_pattern_write_enabled,
                    "seed_scope": "holes, bosses, cuts, and other work-part features directly on a parent body",
                    "modes": ["linear", "rectangular", "circular"],
                    "instance_count": "each count 2 to 32; rectangular product at most 32",
                    "directions": "unit vectors within 1e-9; rectangular directions orthogonal within 1e-9",
                    "circular_angle": "signed nonzero step; absolute step times count1 minus one strictly less than 360 degrees",
                    "verification": "S01 lightweight verification (NX update status, body consistency, and PatternFeature readback)",
                },
                "chamfer": {
                    "prepare_operation": "operation.prepare_chamfer",
                    "adapter_available": chamfer_adapter_available,
                    "write_enabled": chamfer_write_enabled,
                    "edge_count": "1 to 32 distinct edge IDs",
                    "geometry_scope": "arbitrary solid body; supports sequential/chained chamfers",
                    "reference_axis": "optional (x, y or z) for backwards compatibility",
                    "angle": "strictly between 0 and 90 degrees in distance_angle mode (atan2(second offset, first offset))",
                    "verification": "S01 lightweight verification (NX update status, body consistency, and ChamferBuilder readback)",
                },
                "edge_blend": {
                    "prepare_operation": "operation.prepare_edge_blend",
                    "adapter_available": edge_blend_adapter_available,
                    "write_enabled": edge_blend_write_enabled,
                    "edge_count": "1 to 32 distinct edge IDs",
                    "radius": "positive finite number in mm",
                    "geometry_scope": "arbitrary solid body; supports intersecting/spherical corners, circular hole rims, L-shape inner edges, and sequential/chained blends",
                    "verification": "S01 lightweight verification (NX update status, body consistency, and EdgeBlendBuilder readback)",
                },
                "hole": {
                    "prepare_operation": "operation.prepare_hole",
                    "adapter_available": hole_adapter_available,
                    "write_enabled": hole_write_enabled,
                    "entry_scope": "one planar face interior with an inward normal world direction",
                    "tip_angle_deg": "optional on blind holes in [0, 180) degrees (0 = flat-bottom, default 118)",
                    "coverage_scope": "verified via NX update and body consistency; exit-plane overhang, split-wall, and intersecting-hole restrictions removed",
                    "thread_geometry": "thread metadata only; no physical thread geometry",
                },
                "sketch_corner": {
                    "prepare_operation": "operation.prepare_sketch_corner",
                    "edit_operation": "operation.edit_sketch_corner",
                    "selection": "curve IDs from nx_inspect_sketch with an explicit start or end for each curve",
                    "fillet_curve_types": ["LINE", "ARC", "ELLIPSE", "ELLIPTICAL_ARC", "SPLINE"],
                    "chamfer_curve_types": ["LINE", "ARC", "ELLIPSE", "ELLIPTICAL_ARC", "SPLINE"],
                    "fillet_radius_unit": "mm",
                    "closed_curves": "unsupported because they do not have one unique selected start/end",
                    "distance_angle_definition": {
                        "distance1_unit": "mm",
                        "distance2_unit": "mm",
                        "angle_unit": "deg",
                        "vertex_angle": "angle(A→C, A→B)",
                        "native_mapping": "distance2_mm = distance1_mm * sin(angle_deg) / sin(interior_angle + angle_deg); native chamfer mode Asymmetric; no native angle dimension is stored",
                    },
                    "verification": "S01 lightweight verification (NX update status, sketch solver status, and native geometry/body consistency)",
                    "execution": {
                        "prepare": "preview plan (or pass execute=true for one-step prepare+execute+wait); otherwise execute with nx_execute_plan (wait=true default)",
                        "edit": "prepare, execute, S01 verify, and RefreshViews under one operation_id",
                        "success_requires": "state=SUCCEEDED and verified=true",
                        "unknown_outcome": "query with nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                    "whole_profile_validity": "NOT_CLAIMED; sketch corner verification checks local corner geometry and its sketch relationships",
                },
                "sketch_offset": {
                    "availability_requires": [
                        "model_sketch_offset_adapter_available", "model_sketch_offset_write_enabled",
                    ],
                    "prepare_operation": "operation.prepare_sketch_offset",
                    "edit_operation": "operation.edit_sketch_offset",
                    "selection": "an explicitly ordered curve_chain of 1 to 256 IDs in one Sketch; each entry specifies forward or reverse traversal",
                    "supported_curve_types": ["LINE", "ARC", "ELLIPSE", "ELLIPTICAL_ARC", "SPLINE"],
                    "distance_unit": "mm; positive finite only",
                    "side": "left or right relative to sketch-plane normal crossed with the requested traversal tangent",
                    "retain_original": "must be true; source curves are not deleted or converted to reference geometry",
                    "copy_count": "optional integer 1 to 64 (default 1)",
                    "symmetric": "optional boolean (default false) to offset symmetrically to both sides",
                    "join_modes": {
                        "extension": "native SketchOffset.CapType.Extension",
                        "arc": "native SketchOffset.CapType.Arc; degenerate native connector arcs are rejected",
                    },
                    "native_builder": "SketchOffsetBuilder; ConvertToReference, CreateConstraint, and CreateDimension are false",
                    "verification": "S01 lightweight verification (NX update status, sketch solver status, and native offset/body consistency)",
                    "execution": {
                        "prepare": "read-only chain preview (or pass execute=true for one-step prepare+execute+wait); otherwise execute with nx_execute_plan (wait=true default)",
                        "edit": "prepare, execute, S01 verify, and RefreshViews under one operation_id",
                        "success_requires": "state=SUCCEEDED and verified=true",
                        "unknown_outcome": "query with nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                },
                "sketch_pattern": {
                    "availability_requires": [
                        "model_sketch_pattern_adapter_available", "model_sketch_pattern_write_enabled",
                    ],
                    "prepare_operation": "operation.prepare_sketch_pattern",
                    "edit_operation": "operation.edit_sketch_pattern",
                    "selection": "unique explicit source_curve_ids (1 to 256) in one sketch; mirror accepts either a separate axis_curve_id or custom axis_origin_xy + axis_direction_xy",
                    "supported_curve_types": ["LINE", "ARC", "ELLIPSE", "ELLIPTICAL_ARC", "SPLINE"],
                    "arc_scope": "partial arcs and full circles",
                    "modes": ["linear", "rectangular", "circular", "mirror"],
                    "local_frame": "directions, center, and custom mirror axis are expressed in the sketch local XY frame",
                    "rectangular_directions": "non-collinear 2D vectors with |cross|/(|dx|*|dy|) > 1e-6; count_x >= 1, count_y >= 1 with 2 <= count_x * count_y <= 256",
                    "mirror_axis": "mutually exclusive axis_curve_id OR (axis_origin_xy + nonzero axis_direction_xy with norm > 1e-9)",
                    "native_engine": {
                        "linear_rectangular_circular": "independent geometry-only sketch curve copies",
                        "mirror": "NXOpen.SketchMirrorPatternBuilder or geometric reflection with constraint and source-reference conversion disabled",
                        "associativity": "geometry-only; no associative SketchPattern feature, pattern constraints, or spacing expressions are created",
                    },
                    "counts": "linear instance_count, circular instance_count, and rectangular count_x * count_y are total positions including the source position; mirror has two positions",
                    "angle_step": "signed degrees with 0 < abs(angle_step_deg) < 360; negative steps are allowed and duplicate circular positions are rejected",
                    "limits": {
                        "source_curves": 256,
                        "total_positions": 256,
                        "total_positions_times_source_curves": 4096,
                    },
                    "preview": ["expected_pattern_instance_count", "expected_output_curve_count", "expected_instances with transforms"],
                    "verification": "S01 lightweight verification (NX update status, sketch solver status, and native geometry/body consistency)",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait); otherwise execute with nx_execute_plan (wait=true default)",
                        "edit": "prepare, execute, S01 verify, and RefreshViews under one operation_id",
                        "success_requires": "state=SUCCEEDED and verified=true",
                        "unknown_outcome": "query with nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                },
                "sketch_projection": {
                    "availability_requires": [
                        "model_sketch_projection_adapter_available", "model_sketch_projection_write_enabled",
                    ],
                    "prepare_operation": "operation.prepare_sketch_projection",
                    "edit_operation": "operation.edit_sketch_projection",
                    "request_fields": [
                        "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
                        "source_curve_ids", "direction_xyz", "associative",
                    ],
                    "selection": "1 through 256 unique explicit source curve or solid/sheet edge IDs",
                    "supported_sources": [
                        "general model and sketch curves (Line, Arc, Circle, Ellipse, EllipticalArc, Spline)",
                        "solid and sheet body edges",
                    ],
                    "direction": "finite nonzero world XYZ vector normalized by the server and validated by the NX adapter",
                    "associative": "boolean request selecting whether projected geometry maintains an associative relationship to its source",
                    "verification": "S01 lightweight verification (NX update status, sketch solver status, and native projection/body consistency)",
                    "execution": {
                        "prepare": "read-only preview plan (or pass execute=true for one-step prepare+execute+wait)",
                        "edit": "prepare, execute, S01 verify, and RefreshViews under one operation_id",
                        "success_requires": "state=SUCCEEDED and verified=true",
                        "unknown_outcome": "query with nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                },
                "sketch_reference_conversion": {
                    "availability_requires": [
                        "model_sketch_reference_conversion_adapter_available",
                        "model_sketch_reference_conversion_write_enabled",
                    ],
                    "prepare_operation": "operation.prepare_sketch_reference_conversion",
                    "edit_operation": "operation.edit_sketch_reference_conversion",
                    "request_fields": [
                        "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
                        "object_ids", "target_state",
                    ],
                    "selection": "1 through 256 unique current Journal IDs from one Sketch; curve IDs come from geometry[].journal_id and dimensions from constraints[].journal_id in nx_inspect_sketch",
                    "supported_dimension_types": "sketch dimensional constraints (HorizontalDim, VerticalDim, Parallel, Perpendicular, Angular, Radial, Diameter, etc.)",
                    "supported_curve_types": ["Line", "Arc", "Ellipse", "EllipticalArc", "Spline"],
                    "full_circle_arc": "supported",
                    "target_state": {
                        "reference": {
                            "curve": "NX UF Sketch reference status Reference (0)",
                            "dimension": "SketchDimensionalConstraint.DimensionState Reference; measurement only, not driving",
                        },
                        "active": {
                            "curve": "NX UF Sketch reference status Active (1)",
                            "dimension": "SketchDimensionalConstraint.DimensionState Driving",
                        },
                    },
                    "curve_semantics": "Reference curves may still participate in geometric constraints on other sketch geometry; reference status does not by itself mean the curve is outside the solver.",
                    "dimension_semantics": "Reference dimensions do not drive geometry; report ComputedSize separately from any associated expression value because the expression may not equal the measured size. Converting a reference dimension to Driving may normalize its own numeric expression RHS/value to its current ComputedSize while preserving other expressions.",
                    "association_preservation": "Existing source associations and feature history are preserved; this conversion does not delete or recreate projected curves.",
                    "profile_candidates": "NX whole-sketch Section selection filters reference curves when allow-reference-curves is false. Product prepare reports a UF-status-based candidate set and does not create a Section.",
                    "mixed_state_selection": "Already-target objects are no-ops; other selected objects convert. A request in which every object is already at target_state is rejected before a write transaction.",
                    "solver_state": "Prepare records cached GetStatus (which may be NotEvaluated and is not a solve result). Edit evaluates sketch status and rolls back on overconstrained, inconsistent, or failed solver state.",
                    "verification": "S01 lightweight verification (NX update status, sketch solver status, and native reference-state readback)",
                    "execution": {
                        "prepare": "read-only state and transaction plan (or pass execute=true for one-step prepare+execute+wait)",
                        "edit": "prepare, native conversion, S01 verification, RefreshViews, and real-Undo recovery under one operation_id",
                        "success_requires": "state=SUCCEEDED and verified=true",
                        "unknown_outcome": "query with nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                },
                "datum_plane": {
                    "operation": "operation.prepare_datum_plane",
                    "availability_requires": [
                        "model_datum_plane_adapter_available", "model_datum_plane_write_enabled",
                    ],
                    "modes": {
                        "fixed": {
                            "required": ["origin_mm", "normal", "x_axis"],
                            "origin": "world-coordinate XYZ millimeters",
                            "orientation_arguments": ["normal", "x_axis"],
                        },
                        "offset": {
                            "required": ["distance_mm", "support_datum_plane_id OR support_face_id"],
                            "distance": "signed millimeters along the native reference normal; finite values including zero are accepted",
                            "reference_normal": "read from the native DatumPlane (including DATUM_CSYS internal planes via plane JID, '<csys_id>:<plane_id>', or '<csys_id>:<XY|YZ|XZ>') or solid/sheet planar Face",
                            "definition_readback": [
                                "mode", "distance_mm", "support_kind", "support_datum_plane_id or support_face_id",
                                "reference_normal", "native_method", "native_parent_ids",
                            ],
                        },
                        "angle": {
                            "required": ["angle_deg", "axis_line_id", "support_datum_plane_id OR support_face_id"],
                            "axis_line_id": "journal ID of a native NX Line, or a solid/sheet linear Edge (edge JID or 'tag:<edge_tag>'); Line.StartPoint->EndPoint or Edge first->second vertex defines the positive rotation axis",
                            "axis_validation": "the nondegenerate Line or linear Edge must lie in the support plane",
                            "angle": "signed degrees in the closed interval [-180, 180]; positive follows the right-hand rule around the axis Line or linear Edge",
                            "reference_geometry": "one native DatumPlane (including DATUM_CSYS internal planes) or solid/sheet planar Face plus the selected native Line or linear Edge",
                            "definition_readback": [
                                "mode", "requested_angle_deg", "angle_deg", "native_expression_angle_deg",
                                "native_angle_expression", "support_kind", "support_datum_plane_id or support_face_id",
                                "axis_line_id", "native_method", "native_reference_geometry", "native_parent_ids",
                                "axis_in_result_plane", "axis_start_result_plane_residual_mm", "axis_end_result_plane_residual_mm",
                            ],
                        },
                        "two_lines": {
                            "required": ["line1_id", "line2_id"],
                            "line_ids": "identifiers of two distinct native NX Lines or solid/sheet linear Edges (edge JID or 'tag:<edge_tag>') in the current Work Part; use nx_inspect_sketch geometry IDs or part edge IDs/tags",
                            "geometry": "nonparallel infinite lines must intersect; parallel lines must be distinct and coplanar",
                            "units": "endpoints and residuals in millimeters; directions are dimensionless",
                            "tolerances": {
                                "minimum_line_length_mm": 1e-6,
                                "parallel_unit_direction_cross_norm": 1e-10,
                                "coplanarity_mm": 1e-6,
                                "normal_unit_component_error": 1e-7,
                            },
                            "definition_readback": [
                                "mode", "line1_id", "line2_id", "native_method", "native_alternate",
                                "native_reference_geometry", "native_geometry_line_ids", "line1_start_mm",
                                "line1_end_mm", "line2_start_mm", "line2_end_mm",
                                "line1_source_feature_ids", "line2_source_feature_ids", "parent_reference_matches",
                                "x_axis_source",
                                "line1_endpoint_plane_residuals_mm", "line2_endpoint_plane_residuals_mm",
                                "normal_matches_plane_unoriented",
                            ],
                        },
                    },
                    "execution": "preview plan by default; pass execute=true for one-step prepare+execute+wait+RefreshViews, or execute with nx_execute_plan (wait=true default)",
                },
                "sketch": {
                    "constraint_modes": {
                        "legacy_driving": "default; creates Driving dimensions for line, rectangle, and circle geometry with native numeric-constant expressions (p#=<num>)",
                        "geometry_only": "creates requested native geometry without Driving dimensions or inferred Sketch constraints",
                    },
                    "frame_modes": {
                        "free": ["origin_mm", "normal", "x_axis"],
                        "support_face": {
                            "required": ["support_face_id", "origin_mm", "x_axis"],
                            "optional": ["support_body_id", "support_face_tag"],
                            "origin_behavior": "auto-projected onto the selected face plane; allowed outside the face boundary or at a hole center",
                            "normal_source": "selected face",
                        },
                        "support_datum_plane": {
                            "required": ["support_datum_plane_id", "x_axis"],
                            "optional": ["origin_mm"],
                            "origin_default": "native datum plane origin",
                            "normal_source": "native datum plane",
                        },
                        "legacy_principal_plane": ["plane", "origin_mm"],
                        "legacy_selector_face": ["support_face_selector"],
                    },
                    "planar_face_enumeration": (
                        "nx_query_faces supports 'all_planar', 'all_cylindrical', 'all_conical', and 'all_faces' "
                        "across solid and sheet bodies, returning surface_type, origin_mm, normal_world, axis_world, "
                        "radius_mm, half_angle_rad, half_angle_deg, bbox_mm, face_id/face_journal_id, face_tag, "
                        "body_id, and body_type"
                    ),
                    "empty_sketch": (
                        "geometries may be omitted or an empty array; up to 256 supported geometry records are "
                        "accepted, each with optional is_reference boolean (intersecting reference lines are allowed)"
                    ),
                    "profile_analysis": {
                        "result_field": "profile_analysis",
                        "statuses": ["EMPTY", "OPEN_GEOMETRY", "VALID_CLOSED_PROFILES", "INVALID_SELF_INTERSECTION", "INVALID_DEGENERATE", "ANALYSIS_UNAVAILABLE"],
                        "checks": {
                            "native_intersection_check": ["VERIFIED", "FAILED", "UNAVAILABLE", "NOT_REQUIRED"],
                            "spline_self_intersection_check": ["VERIFIED", "FAILED", "UNAVAILABLE", "NOT_APPLICABLE"],
                        },
                        "counts": ["curve_count", "open_chain_count", "closed_loop_count", "outer_loop_count", "inner_loop_count", "section_loop_count"],
                        "validity_rule": "Only verified native intersections, spline self-intersection checks, a closed endpoint graph, and successful NX section classification may report VALID_CLOSED_PROFILES. Section loop count alone does not prove profile validity.",
                    },
                    "planes": ["XY", "XZ", "YZ"],
                    "face_mode": {
                        "argument": "support_face_selector",
                        "optional_arguments": ["support_body_id", "face_origin_offset_mm"],
                        "selection": "unique planar Face selected by top/bottom, signed X/Y/Z direction, outermost, or an explicit axis coordinate in millimeters",
                        "local_frame": "2D millimeter coordinates on the selected face; optional [u,v] origin offset defaults to [0,0]",
                        "profile_domain": (
                            "general non-box planar faces supported with zero edge margin (0.001 mm boundary chord "
                            "tolerance, no forced clearance inset); intersecting reference curves (is_reference=true) "
                            "are allowed and excluded from active profile checks"
                        ),
                    },
                    "local_coordinates": "2D millimeter coordinates on the selected plane",
                    "origin": "world-coordinate XYZ millimeters",
                    "geometries": [
                        {
                            "type": "line",
                            "allowed_orientation": "any nonzero 2D segment",
                            "measured_length": "Euclidean distance between endpoints",
                            "driving_dimensions": [
                                "HorizontalDim for the endpoint horizontal projection",
                                "VerticalDim for the endpoint vertical projection",
                            ],
                            "parameter_edit_limit": "edits one projected component per operation; it does not set Euclidean line length directly",
                        },
                        {"type": "rectangle", "constraints": ["driving width", "driving height"]},
                        {"type": "circle", "constraint": "driving diameter"},
                        {"type": "arc", "parameters": ["center_mm", "radius_mm", "start_angle_deg", "sweep_deg"], "sweep": "signed; positive counterclockwise from sketch-local +X; magnitude strictly between 0 and 360 degrees"},
                        {"type": "ellipse", "parameters": ["center_mm", "major_radius_mm", "minor_radius_mm", "rotation_deg"], "rotation": "major-axis direction in degrees in [0,360) relative to sketch-local +X, counterclockwise"},
                        {"type": "elliptical_arc", "parameters": ["center_mm", "major_radius_mm", "minor_radius_mm", "rotation_deg", "start_angle_deg", "sweep_deg"], "angles": "rotation_deg is in [0,360); start and sweep are ellipse parameter angles with signed sweep magnitude strictly between 0 and 360 degrees"},
                        {"type": "spline", "parameters": ["interpolation_points_mm", "degree", "endpoint_condition"], "interpolation": "4 through 256 points, nonperiodic cubic, normalized chord-length parameters; endpoint_condition='unconstrained' leaves endpoint slope and curvature unset"},
                    ],
                    "reference_geometry": "optional is_reference boolean (default false) on every geometry record; intersecting reference lines are allowed",
                    "driving_constraint_units": "mm",
                },
                "extrude": {
                    "supported_profiles": [
                        "valid closed whole-sketch or curve_ids-selected domains from non-reference Line, Arc, Ellipse, and Spline curves",
                        "valid open curve domains with nonzero thin-wall offset (offset_start_mm and/or offset_end_mm) for solid output",
                        "valid open or closed curve domains with explicit finite create sheet output",
                    ],
                    "profiles_per_sketch": "all valid closed regions and nested loops for solid output; open curves with nonzero thin-wall offset for thin-wall solid output; all valid active open/closed curve domains for explicit sheet output; optional curve_ids selects a subset of 1 to 256 curves",
                    "unsupported_profile_error": "UNSUPPORTED_PROFILE",
                    "native_acceptance_status": "V2 S01 lightweight verification (NX update status, body consistency, RefreshViews, and native ExtrudeBuilder readback)",
                    "section_selection": "whole-sketch native curve feature rule with reference curves excluded by default, or explicit curve_ids (1 to 256 unique sketch curve IDs)",
                    "draft_angle_deg": "optional finite draft angle strictly in (-90, 90) degrees",
                    "profile_offset": "optional finite thin-wall/profile offset_start_mm and offset_end_mm (enables thin-wall solid extrusion on open curves when nonzero; when both are set, |offset_end_mm - offset_start_mm| > 1e-6 mm)",
                    "curve_ids": "optional 1 to 256 unique sketch curve IDs for sub-curve section selection",
                    "profile_output": {
                        "values": ["solid", "sheet"],
                        "default": "solid",
                        "sheet_requires": "mode='create' and extent='finite' for both open and closed profiles",
                        "sheet_native_verification": "finite create returns native sheet bodies and verifies surface area and geometry; all sheet output (open or closed) requires mode='create' and extent='finite'; open profiles without nonzero thin-wall offset require explicit sheet output",
                    },
                    "modes": ["create", "unite", "subtract"],
                    "directions": ["positive", "negative"],
                    "extents": ["finite", "through_all"],
                    "through_all_modes": ["unite", "subtract"],
                    "finite_limits": "legacy depth_mm means [0, depth]; alternatively provide signed start_offset_mm and end_offset_mm with end > start; forms are mutually exclusive",
                    "through_all_start": "optional signed start_offset_mm, default 0; depth_mm and end_offset_mm are forbidden",
                    "through_all_dependency_boundary": "native limit dependencies must be provable from the source Sketch and explicit target body lineage; additional unproven limit parents cause rejection and verified rollback",
                    "boolean_target": "explicit target_body_id required for unite and subtract",
                },
                "revolve": {
                    "availability_requires": ["model_revolve_adapter_available", "model_revolve_write_enabled"],
                    "operation": "operation.prepare_revolve",
                    "native_engine": "NXOpen.Features.RevolveBuilder with an explicit Sketch Section and point-direction Axis",
                    "section_selection": "all active non-reference curves from the explicit Sketch by default, or explicit curve_ids (1 to 256 unique sketch curve IDs)",
                    "curve_ids": "optional 1 to 256 unique sketch curve IDs for sub-curve section selection",
                    "axis_point_mm": "world-space point on the requested axis, millimeters",
                    "axis_direction": "finite nonzero world XYZ vector; normalized before dispatch; positive angles follow the right-hand rule",
                    "axis_plane_rule": "the axis line must lie in the Sketch plane; an arbitrarily oriented Sketch and any compatible in-plane world axis are supported; off-plane axis is rejected",
                    "signed_angle_interval": "start_angle_deg and end_angle_deg are each in [-360,360]; signed span satisfies 1e-9 < |end_angle_deg - start_angle_deg| <= 360 degrees; negative spans reverse the native axis and negate native endpoints to preserve the requested right-hand geometry",
                    "profile_output": {"values": ["solid", "sheet"], "default": "solid", "sheet_mode": "create only; NX native builder must accept the selected curve Section"},
                    "solid_profile": "valid closed sketch regions; branches, self-intersections, invalid or ambiguous Section domains are rejected",
                    "modes": ["create", "unite", "subtract"],
                    "boolean_target": "one explicit solid target_body_id required for unite and subtract; create forbids a target; intersection is unsupported",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait+RefreshViews); otherwise execute with nx_execute_plan (wait=true default)",
                        "verify": "call nx_verify_part for a fresh native RevolveBuilder/Axis/limits readback, output body geometry, feature history and non-target preservation",
                        "unknown_outcome": "query nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                },
                "thread": {
                    "operation": "operation.prepare_thread",
                    "availability_requires": ["model_helical_adapter_available", "model_helical_write_enabled"],
                    "supported_profile": "external solid, single-start, 60-degree thread",
                    "axis_choices": ["X", "Y", "Z"],
                    "custom_axis_direction": "optional non-zero 3D world vector axis_direction (mutually exclusive with axis; normalized to unit vector)",
                    "start_mm_definition": "signed axial offset from axis_origin_mm",
                    "explicit_inputs": ["major_diameter_mm", "minor_diameter_mm", "pitch_mm"],
                    "minor_diameter_requirement": "positive and less than major_diameter_mm",
                    "maximum_length_to_pitch_ratio": 500,
                    "linear_dimensions_absolute_limit_mm": 1000000,
                    "axis_direction": "positive or negative selected axis (or custom axis_direction)",
                    "handedness": ["right", "left"],
                    "compatibility": "no NX2506 M4 exclusion and no UG11 upstream parameter-edit lockout",
                },
                "helical_groove": _helical_groove_support(),
                "limitations": [
                    "a line segment must have distinct endpoints",
                    "open profiles without a nonzero thin-wall offset (offset_start_mm/offset_end_mm) cannot be extruded as solid profiles; either supply a nonzero thin-wall offset for a thickened solid (subject to NX native validation) or request profile_output='sheet' with mode='create' and extent='finite'",
                    "closed profiles must form valid whole-sketch or curve_ids-selected regions; branches, self-intersections, degenerate or ambiguous Section geometry return UNSUPPORTED_PROFILE",
                    "reference curves are excluded from extrusion Section input",
                    "face mode requires a unique planar support Face (general non-box solid/sheet faces supported; face_frame auto-projects origin_mm onto the face plane)",
                    "with M4 support markers present, Driving edits to any source Sketch of an existing Subtract targeting the same M4 support body return M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                ],
            },
            "model_write_enabled": write_enabled,
            "model_save_copy_enabled": status.get("model_save_copy_available") is True and state == "AI_OWNED" and
                status.get("writes_halted") is False and artifact_scope in ("current_work_part", "saved_independent_copy") and
                binding_identity.get("is_read_only") is not True,
            "writes_halted": status.get("writes_halted"),
            "write_halt_reason": status.get("write_halt_reason"),
            "active_operations": status.get("active_operations", 0),
            "model_write_support": {
                "operation": "set_driving_dimension_value | set_feature_expression_value",
                "availability_requires": [
                    "ownership_state=AI_OWNED", "parameter-edit adapter loaded", "writes_halted=false",
                ],
                "target_modes": {
                    "sketch": "sketch_id + constraint_id + non-empty unit (any valid expression unit, not restricted to mm)",
                    "feature_or_expression": "feature_id and/or expression_name + optional unit (empty/omitted adopts native unit or unitless)",
                },
                "requested_value": "finite numeric decimal literal string (no formulas; plain numeric constants p#=<num> default; adapters enforce >0 where geometry requires)",
                "validation": "Modes are mutually exclusive. Prepare resolves the live target, expression unit, and value; execute verifies readback and expression/geometry change.",
            },
            "model_datum_plane_write_support": {
                "operation": "operation.prepare_datum_plane",
                "availability_requires": [
                    "model_datum_plane_adapter_available", "ownership_state=AI_OWNED", "writes_halted=false",
                ],
                "request_fields": [
                    "origin_mm, normal, x_axis",
                    "support_datum_plane_id (DatumPlane or DATUM_CSYS internal plane JID / '<csys_id>:<plane_id>' / '<csys_id>:<XY|YZ|XZ>') or support_face_id (solid/sheet planar Face), distance_mm",
                    "support_datum_plane_id or support_face_id, axis_line_id (native Line or solid/sheet linear Edge JID / 'tag:<edge_tag>'), angle_deg",
                    "line1_id, line2_id (native Lines or solid/sheet linear Edges via JID or 'tag:<edge_tag>')",
                ],
                "execution": "preview plan by default; pass execute=true for one-step prepare+execute+wait+RefreshViews, or execute with nx_execute_plan (wait=true default)",
            },
            "model_verify_support": {
                "operation": "verify_executed_operation",
                "checks": ["expression_rhs_and_value", "measured_geometry", "feature_history", "dimension_associations"],
                "operation_id_requires": "any SUCCEEDED nx_execute_plan operation in this bridge load",
            },
            "model_save_copy_support": {
                "operation": "nxopen_save_copy_or_in_place",
                "target_requires": "absolute .prt path when in_place=false (allow_overwrite=true permits replacing an existing unopened non-source .prt); optional/empty when in_place=true",
                "reopen_default": True,
                "options": ["reopen (default true)", "allow_overwrite (default false)", "in_place (default false)"],
                "current_work_part": "SUPPORTED_WHEN_WRITABLE",
                "checks": ["expressions", "sketch_geometry", "feature_history", "dimension_associations"],
                "rotation_semantics": "reopen=true or path/tag change rotates ownership_id and binding_epoch and invalidates plans; reopen=false with in_place=true and unchanged tag/path preserves credentials",
            },
            "model_control_enabled": False,
            "unavailable_reason": unavailable_reason,
        }
        if sweep_adapter_available:
            capabilities["available_operations"].append("operation.prepare_sweep")
            capabilities["model_native_geometry_support"]["prepare_operations"].append("operation.prepare_sweep")
        if boolean_adapter_available:
            capabilities["available_operations"].append("operation.prepare_boolean")
            capabilities["model_native_geometry_support"]["prepare_operations"].append("operation.prepare_boolean")
        if feature_pattern_adapter_available:
            capabilities["available_operations"].append("operation.prepare_feature_pattern")
            capabilities["model_native_geometry_support"]["prepare_operations"].append("operation.prepare_feature_pattern")
        if feature_mirror_adapter_available:
            capabilities["available_operations"].append("operation.prepare_feature_mirror")
            capabilities["model_native_geometry_support"]["prepare_operations"].append("operation.prepare_feature_mirror")
        if spatial_curve_adapter_available:
            capabilities["available_operations"].append("operation.prepare_spatial_curve")
            capabilities["model_native_geometry_support"]["prepare_operations"].append("operation.prepare_spatial_curve")
        if chamfer_adapter_available:
            capabilities["available_operations"].append("operation.prepare_chamfer")
            capabilities["model_native_geometry_support"]["prepare_operations"].append("operation.prepare_chamfer")
        if edge_blend_adapter_available:
            capabilities["available_operations"].append("operation.prepare_edge_blend")
            capabilities["model_native_geometry_support"]["prepare_operations"].append("operation.prepare_edge_blend")
        if hole_adapter_available:
            capabilities["available_operations"].append("operation.prepare_hole")
            capabilities["model_native_geometry_support"]["prepare_operations"].append("operation.prepare_hole")
        if v3_composition_adapter_available:
            capabilities["available_operations"].append("operation.prepare_v3_composition")
            capabilities["model_native_geometry_support"]["prepare_operations"].append("operation.prepare_v3_composition")
            capabilities["model_v3_composition_write_support"] = {
                "operation": "operation.prepare_v3_composition",
                "step_kinds": ["expression", "extrude", "revolve", "prism", "boolean"],
                "max_steps": 512,
                "max_payload_bytes": 262_144,
                "incremental_non_blank_parts": True,
                "expression_prefix_lock": None,
                "default_expression_style": "plain numeric constants (p#=<num>); named expression steps/formulas only when requested",
                "artifact_scope": "current_work_part",
                "supported_artifact_scopes": ["current_work_part", "saved_independent_copy"],
                "execution": "preview plan by default; pass execute=true for one-step prepare+execute+wait+RefreshViews, or execute with nx_execute_plan (wait=true default)",
            }
        if "unknown_operation_ids" in status:
            capabilities["unknown_operation_ids"] = status["unknown_operation_ids"]
        return capabilities

    def _ug11_capabilities(self, status: dict[str, Any], state: str, read_enabled: bool,
                           unavailable_reason: dict[str, str] | None) -> dict[str, Any]:
        scope = status.get("model_adapter_scope")
        takeover = scope == "ug11_direct" and status.get("model_takeover_available") is True
        reference = takeover and status.get("model_reference_adapter_available") is True
        reference_detail = reference and status.get("model_reference_detail_adapter_available") is True
        face_query = takeover and status.get("model_face_query_adapter_available") is True
        datum_plane = takeover and status.get("model_datum_plane_adapter_available") is True
        v3_composition = takeover and status.get("model_v3_composition_adapter_available") is True
        sketch_corner = takeover and status.get("model_sketch_corner_adapter_available") is True
        sketch_offset = takeover and status.get("model_sketch_offset_adapter_available") is True
        sketch_pattern = takeover and status.get("model_sketch_pattern_adapter_available") is True
        sketch_projection = takeover and status.get("model_sketch_projection_adapter_available") is True
        sketch_reference_conversion = takeover and status.get("model_sketch_reference_conversion_adapter_available") is True
        sketch_reference_conversion_edit_allowed = "nx_edit_sketch_reference_conversion" in _UG11_DIRECT_TOOLS
        feature_plans = takeover and status.get("model_feature_plan_adapter_available") is True
        revolve = takeover and status.get("model_revolve_adapter_available") is True
        boolean = takeover and status.get("model_boolean_adapter_available") is True
        chamfer = takeover and status.get("model_chamfer_adapter_available") is True
        edge_blend = takeover and status.get("model_edge_blend_adapter_available") is True
        feature_mirror = takeover and status.get("model_feature_mirror_adapter_available") is True
        feature_pattern = takeover and status.get("model_feature_pattern_adapter_available") is True
        hole = takeover and status.get("model_hole_adapter_available") is True
        helical = takeover and status.get("model_helical_adapter_available") is True
        spatial_curve = takeover and status.get("model_spatial_curve_adapter_available") is True
        sweep = takeover and status.get("model_sweep_adapter_available") is True
        parameter_edits = takeover and status.get("model_parameter_edit_adapter_available") is True
        save_copy = takeover and status.get("model_save_copy_available") is True
        save_options = save_copy and status.get("model_save_options_adapter_available") is True
        operations = list(_UG11_TRANSPORT_OPERATIONS) if scope else []
        if takeover:
            operations.extend(_UG11_READ_OPERATIONS)
        if reference:
            operations.append("model.inspect_reference")
        if face_query:
            operations.append("model.query_faces")
        if datum_plane:
            operations.append("operation.prepare_datum_plane")
        if v3_composition:
            operations.append("operation.prepare_v3_composition")
        if sketch_corner:
            operations.extend(("operation.prepare_sketch_corner", "operation.edit_sketch_corner"))
        if sketch_offset:
            operations.extend(("operation.prepare_sketch_offset", "operation.edit_sketch_offset"))
        if sketch_pattern:
            operations.extend(("operation.prepare_sketch_pattern", "operation.edit_sketch_pattern"))
        if sketch_projection:
            operations.extend(("operation.prepare_sketch_projection", "operation.edit_sketch_projection"))
        if sketch_reference_conversion:
            operations.append("operation.prepare_sketch_reference_conversion")
            if sketch_reference_conversion_edit_allowed:
                operations.append("operation.edit_sketch_reference_conversion")
        if feature_plans:
            operations.extend(_UG11_FEATURE_OPERATIONS)
        if revolve:
            operations.append("operation.prepare_revolve")
        if boolean:
            operations.append("operation.prepare_boolean")
        if chamfer:
            operations.append("operation.prepare_chamfer")
        if edge_blend:
            operations.append("operation.prepare_edge_blend")
        if feature_mirror:
            operations.append("operation.prepare_feature_mirror")
        if feature_pattern:
            operations.append("operation.prepare_feature_pattern")
        if hole:
            operations.append("operation.prepare_hole")
        if helical:
            operations.extend(("operation.prepare_thread", "operation.prepare_helical_groove"))
        if spatial_curve:
            operations.append("operation.prepare_spatial_curve")
        if sweep:
            operations.append("operation.prepare_sweep")
        if parameter_edits:
            operations.append("operation.prepare")
        if (datum_plane or v3_composition or sketch_corner or sketch_offset or sketch_pattern
                or sketch_projection
                or (sketch_reference_conversion and sketch_reference_conversion_edit_allowed)
                or feature_plans or revolve or boolean or chamfer or edge_blend or feature_mirror or feature_pattern or hole or helical or spatial_curve or sweep or parameter_edits):
            operations.extend(("operation.execute_plan", "operation.verify_part"))
        if save_copy:
            operations.append("operation.save_copy")
        write_enabled = (
            takeover
            and state == "AI_OWNED"
            and status.get("model_write_enabled") is True
            and status.get("writes_halted") is False
            and not bool(self._unknown_operation_ids)
        )
        datum_plane_write_enabled = datum_plane and write_enabled
        v3_composition_write_enabled = (
            v3_composition and write_enabled and status.get("model_v3_composition_write_enabled") is True
        )
        sketch_corner_write_enabled = (
            sketch_corner and write_enabled and status.get("model_sketch_corner_write_enabled") is not False
        )
        sketch_offset_write_enabled = (
            sketch_offset and write_enabled and status.get("model_sketch_offset_write_enabled") is not False
        )
        sketch_pattern_write_enabled = (
            sketch_pattern and write_enabled and status.get("model_sketch_pattern_write_enabled") is True
        )
        sketch_projection_write_enabled = (
            sketch_projection and write_enabled and status.get("model_sketch_projection_write_enabled") is True
        )
        sketch_reference_conversion_write_enabled = (
            sketch_reference_conversion
            and sketch_reference_conversion_edit_allowed
            and write_enabled
            and status.get("model_sketch_reference_conversion_write_enabled") is True
        )
        revolve_write_enabled = (
            revolve and write_enabled and status.get("model_revolve_write_enabled") is True
        )
        boolean_write_enabled = (
            boolean and write_enabled and status.get("model_boolean_write_enabled") is True
        )
        chamfer_write_enabled = (
            chamfer and write_enabled and status.get("model_chamfer_write_enabled") is True
        )
        edge_blend_write_enabled = (
            edge_blend and write_enabled and status.get("model_edge_blend_write_enabled") is True
        )
        feature_mirror_write_enabled = (
            feature_mirror and write_enabled and status.get("model_feature_mirror_write_enabled") is True
        )
        feature_pattern_write_enabled = (
            feature_pattern and write_enabled and status.get("model_feature_pattern_write_enabled") is True
        )
        hole_write_enabled = (
            hole and write_enabled and status.get("model_hole_write_enabled") is True
        )
        helical_write_enabled = (
            helical and write_enabled and status.get("model_helical_write_enabled") is True
        )
        spatial_curve_write_enabled = (
            spatial_curve and write_enabled and status.get("model_spatial_curve_write_enabled") is True
        )
        sweep_write_enabled = (
            sweep and write_enabled and status.get("model_sweep_write_enabled") is True
        )
        identity = status.get("binding_identity") or {}
        capabilities: dict[str, Any] = {
            "protocol_version": PROTOCOL_VERSION,
            "bridge_configured": self._config.configured,
            "bridge_family": "UG11",
            "model_adapter_scope": scope,
            "available_operations": operations,
            "standalone_journal": _standalone_journal_support(),
            "ownership_state": state,
            "model_access": {"read": takeover and read_enabled, "write": write_enabled, "control": False},
            "model_read_implemented": takeover,
            "model_read_enabled": takeover and read_enabled,
            "model_read_available": takeover and read_enabled,
            "model_reference_adapter_available": reference,
            "model_reference_detail_adapter_available": reference_detail,
            "model_face_query_adapter_available": face_query,
            "model_datum_plane_adapter_available": datum_plane,
            "model_datum_plane_write_enabled": datum_plane_write_enabled,
            "model_v3_composition_adapter_available": v3_composition,
            "model_v3_composition_write_enabled": v3_composition_write_enabled,
            "model_sketch_corner_adapter_available": sketch_corner,
            "model_sketch_corner_write_enabled": sketch_corner_write_enabled,
            "model_sketch_offset_adapter_available": sketch_offset,
            "model_sketch_offset_write_enabled": sketch_offset_write_enabled,
            "model_sketch_pattern_adapter_available": sketch_pattern,
            "model_sketch_pattern_write_enabled": sketch_pattern_write_enabled,
            "model_sketch_projection_adapter_available": sketch_projection,
            "model_sketch_projection_write_enabled": sketch_projection_write_enabled,
            "model_sketch_reference_conversion_adapter_available": sketch_reference_conversion,
            "model_sketch_reference_conversion_write_enabled": sketch_reference_conversion_write_enabled,
            "model_revolve_adapter_available": revolve,
            "model_revolve_write_enabled": revolve_write_enabled,
            "model_boolean_adapter_available": boolean,
            "model_boolean_write_enabled": boolean_write_enabled,
            "model_chamfer_adapter_available": chamfer,
            "model_chamfer_write_enabled": chamfer_write_enabled,
            "model_edge_blend_adapter_available": edge_blend,
            "model_edge_blend_write_enabled": edge_blend_write_enabled,
            "model_feature_mirror_adapter_available": feature_mirror,
            "model_feature_mirror_write_enabled": feature_mirror_write_enabled,
            "model_feature_pattern_adapter_available": feature_pattern,
            "model_feature_pattern_write_enabled": feature_pattern_write_enabled,
            "model_hole_adapter_available": hole,
            "model_hole_write_enabled": hole_write_enabled,
            "model_helical_adapter_available": helical,
            "model_helical_write_enabled": helical_write_enabled,
            "model_spatial_curve_adapter_available": spatial_curve,
            "model_spatial_curve_write_enabled": spatial_curve_write_enabled,
            "model_sweep_adapter_available": sweep,
            "model_sweep_write_enabled": sweep_write_enabled,
            "model_write_enabled": write_enabled,
            "model_feature_plan_adapter_available": feature_plans,
            "model_parameter_edit_adapter_available": parameter_edits,
            "model_save_options_adapter_available": save_options,
            "model_save_copy_enabled": (save_copy and state == "AI_OWNED" and status.get("writes_halted") is False
                                        and not bool(self._unknown_operation_ids)
                                        and identity.get("artifact_scope") in ("current_work_part", "saved_independent_copy")
                                        and identity.get("is_read_only") is not True),
            "artifact_scope": identity.get("artifact_scope"),
            "default_artifact_scope": "current_work_part",
            "supported_artifact_scopes": ["current_work_part", "saved_independent_copy"],
            "active_operations": status.get("active_operations", 0),
            "writes_halted": status.get("writes_halted"),
            "write_halt_reason": status.get("write_halt_reason"),
            "unavailable_reason": unavailable_reason,
        }
        if takeover:
            capabilities["read_support"] = {
                "session": ["NX_FULL_VERSION", "Session epoch", "load instance", "active Work Part identity"],
                "part": ["units", "bodies", "features", "datum_plane definitions", "sketches", "expressions", "curve_ids", "edge_ids", "spatial_curves"],
                "sketch_geometry_detail": [
                    "LINE", "ARC", "ELLIPSE", "ELLIPTICAL_ARC", "SPLINE", "POINT", "SKETCH_VIRTUAL_POINT",
                ],
                "sketch_geometry_reference_fields": [
                    "reference_status", "reference_status_value", "reference_curve_solver_semantics",
                ],
                "sketch_dimension_fields": [
                    "dimension_state", "solver_participation", "computed_size", "expression_value", "expression_flags",
                ],
                "sketch_constraint_classes": ["DIMENSIONAL", "GEOMETRIC"],
                "sketch_support_kinds": ["WORLD_FRAME", "FACE", "FACE_SELECTOR", "DATUM_PLANE"],
            }
        if face_query:
            capabilities["model_face_query_support"] = {
                "operation": "model.query_faces",
                "model_scope": "native standalone millimeter work part across solid and sheet bodies",
                "surface_type": "planar, cylindrical, conical, all",
                "surface_types": ["planar", "cylindrical", "conical", "all"],
                "selectors": (
                    "directional planar selectors plus 'all_planar', 'all_cylindrical', 'all_conical', "
                    "and 'all_faces' across solid and sheet bodies"
                ),
                "returned_fields": [
                    "surface_type", "origin_mm", "normal_world", "axis_world",
                    "radius_mm", "half_angle_rad", "half_angle_deg", "bbox_mm",
                    "face_id", "face_journal_id", "face_tag", "body_id", "body_type",
                ],
                "body_id": "optional solid or sheet body scope",
                "read_enabled": read_enabled,
            }
        if datum_plane:
            capabilities["model_datum_plane_write_support"] = {
                "operation": "operation.prepare_datum_plane",
                "availability_requires": [
                    "model_datum_plane_adapter_available", "ownership_state=AI_OWNED", "writes_halted=false",
                ],
                "modes": ["fixed", "offset", "angle", "two_lines"],
                "supported_references": [
                    "DatumPlane and DATUM_CSYS internal planes (plane JID, '<csys_id>:<plane_id>', '<csys_id>:<XY|YZ|XZ>')",
                    "solid and sheet body planar Faces",
                    "native NX Lines and solid/sheet linear Edges (edge JID or 'tag:<edge_tag>')",
                ],
                "execution": "preview plan by default; pass execute=true for one-step prepare+execute+wait+RefreshViews, or execute with nx_execute_plan (wait=true default)",
            }
        if v3_composition:
            capabilities["model_v3_composition_write_support"] = {
                "operation": "operation.prepare_v3_composition",
                "step_kinds": ["expression", "extrude", "revolve", "prism", "boolean"],
                "max_steps": 512,
                "max_payload_bytes": 262_144,
                "incremental_non_blank_parts": True,
                "expression_prefix_lock": None,
                "default_expression_style": "plain numeric constants (p#=<num>); named expression steps/formulas only when requested",
                "artifact_scope": "current_work_part",
                "supported_artifact_scopes": ["current_work_part", "saved_independent_copy"],
                "execution": "preview plan by default; pass execute=true for one-step prepare+execute+wait+RefreshViews, or execute with nx_execute_plan (wait=true default)",
            }
        if feature_plans or revolve or boolean or chamfer or edge_blend or feature_mirror or feature_pattern or hole or helical or spatial_curve or sweep or v3_composition:
            prepare_ops: list[str] = []
            if feature_plans:
                if datum_plane:
                    prepare_ops.append("operation.prepare_datum_plane")
                prepare_ops.extend(("operation.prepare_sketch", "operation.prepare_extrude"))
            if revolve:
                prepare_ops.append("operation.prepare_revolve")
            if boolean:
                prepare_ops.append("operation.prepare_boolean")
            if chamfer:
                prepare_ops.append("operation.prepare_chamfer")
            if edge_blend:
                prepare_ops.append("operation.prepare_edge_blend")
            if feature_mirror:
                prepare_ops.append("operation.prepare_feature_mirror")
            if feature_pattern:
                prepare_ops.append("operation.prepare_feature_pattern")
            if hole:
                prepare_ops.append("operation.prepare_hole")
            if helical:
                prepare_ops.extend(("operation.prepare_thread", "operation.prepare_helical_groove"))
            if spatial_curve:
                prepare_ops.append("operation.prepare_spatial_curve")
            if sweep:
                prepare_ops.append("operation.prepare_sweep")
            if v3_composition:
                prepare_ops.append("operation.prepare_v3_composition")
            if feature_plans:
                if sketch_corner:
                    prepare_ops.append("operation.prepare_sketch_corner")
                if sketch_offset:
                    prepare_ops.append("operation.prepare_sketch_offset")
                if sketch_pattern:
                    prepare_ops.append("operation.prepare_sketch_pattern")
                if sketch_projection:
                    prepare_ops.append("operation.prepare_sketch_projection")
                if sketch_reference_conversion:
                    prepare_ops.append("operation.prepare_sketch_reference_conversion")
            native_support: dict[str, Any] = {
                "prepare_operations": prepare_ops,
            }
            if feature_plans:
                native_support["sketch"] = {
                    "operation": "operation.prepare_sketch",
                    "placement_modes": ["principal", "free_frame", "face_frame", "selector_face", "datum_frame"],
                    "primitives": ["line", "rectangle", "circle", "arc", "ellipse", "elliptical_arc", "spline"],
                    "empty_sketch": True,
                    "max_geometries": 256,
                    "spline_max_points": 256,
                    "reference_geometry": "optional is_reference boolean on each geometry item; intersecting reference lines are allowed",
                    "face_frame_origin": "auto-projected onto the selected face plane; allowed outside face boundary or at hole center",
                    "selector_face": "general non-box planar faces supported with zero edge margin",
                    "constraint_modes": ["legacy_driving", "geometry_only"],
                }
                native_support["extrude"] = {
                    "operation": "operation.prepare_extrude",
                    "supported_profiles": [
                        "valid closed whole-sketch or curve_ids-selected domains from non-reference Line, Arc, Ellipse, and Spline curves",
                        "valid open curve domains with nonzero thin-wall offset (offset_start_mm and/or offset_end_mm) for solid output",
                        "valid open or closed curve domains with explicit finite create sheet output",
                    ],
                    "profiles_per_sketch": "all valid closed regions and nested loops for solid output; open curves with nonzero thin-wall offset for thin-wall solid output; all valid active open/closed curve domains for explicit sheet output; optional curve_ids selects a subset of 1 to 256 curves",
                    "unsupported_profile_error": "UNSUPPORTED_PROFILE",
                    "section_selection": "whole-sketch native curve feature rule with reference curves excluded by default, or explicit curve_ids (1 to 256 unique sketch curve IDs)",
                    "draft_angle_deg": "optional finite draft angle strictly in (-90, 90) degrees",
                    "profile_offset": "optional finite thin-wall/profile offset_start_mm and offset_end_mm (enables thin-wall solid extrusion on open curves when nonzero; when both are set, |offset_end_mm - offset_start_mm| > 1e-6 mm)",
                    "curve_ids": "optional 1 to 256 unique sketch curve IDs for sub-curve section selection",
                    "profile_output": {
                        "values": ["solid", "sheet"],
                        "default": "solid",
                        "sheet_requires": "mode='create' and extent='finite' for both open and closed profiles",
                        "sheet_native_verification": "finite create returns native sheet bodies and verifies surface area and geometry; all sheet output (open or closed) requires mode='create' and extent='finite'; open profiles without nonzero thin-wall offset require explicit sheet output",
                    },
                    "modes": ["create", "unite", "subtract"],
                    "directions": ["positive", "negative"],
                    "extents": ["finite", "through_all"],
                    "through_all_modes": ["unite", "subtract"],
                    "finite_limits": "legacy depth_mm means [0, depth]; alternatively provide signed start_offset_mm and end_offset_mm with end > start; forms are mutually exclusive",
                    "through_all_start": "optional signed start_offset_mm, default 0; depth_mm and end_offset_mm are forbidden",
                    "through_all_dependency_boundary": "native limit dependencies must be provable from the source Sketch and explicit target body lineage; additional unproven limit parents cause rejection and verified rollback",
                    "boolean_target": "explicit target_body_id required for unite and subtract",
                }
                native_support["limitations"] = [
                    "a line segment must have distinct endpoints",
                    "open profiles without a nonzero thin-wall offset (offset_start_mm/offset_end_mm) cannot be extruded as solid profiles; either supply a nonzero thin-wall offset for a thickened solid (subject to NX native validation) or request profile_output='sheet' with mode='create' and extent='finite'",
                    "closed profiles must form valid whole-sketch or curve_ids-selected regions; branches, self-intersections, degenerate or ambiguous Section geometry return UNSUPPORTED_PROFILE",
                    "reference curves are excluded from extrusion Section input",
                    "face mode requires a unique planar support Face (general non-box solid/sheet faces supported; face_frame auto-projects origin_mm onto the face plane)",
                    "with M4 support markers present, Driving parameter edits to any source Sketch that drives an existing subtract Extrude, subtract Revolve, or Boolean subtract/intersect tool body acting on an M4 FACE_SELECTOR support body return M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                ]
            if revolve:
                native_support["revolve"] = {
                    "availability_requires": ["model_revolve_adapter_available", "model_revolve_write_enabled"],
                    "operation": "operation.prepare_revolve",
                    "native_engine": "NXOpen.Features.RevolveBuilder with an explicit Sketch Section and point-direction Axis",
                    "section_selection": "all active non-reference curves from the explicit Sketch by default, or explicit curve_ids (1 to 256 unique sketch curve IDs)",
                    "curve_ids": "optional 1 to 256 unique sketch curve IDs for sub-curve section selection",
                    "axis_point_mm": "world-space point on the requested axis, millimeters",
                    "axis_direction": "finite nonzero world XYZ vector; normalized before dispatch; positive angles follow the right-hand rule",
                    "axis_plane_rule": "the axis line must lie in the Sketch plane; an arbitrarily oriented Sketch and any compatible in-plane world axis are supported; off-plane axis is rejected",
                    "signed_angle_interval": "start_angle_deg and end_angle_deg are each in [-360,360]; signed span satisfies 1e-9 < |end_angle_deg - start_angle_deg| <= 360 degrees; negative spans reverse the native axis and negate native endpoints to preserve the requested right-hand geometry",
                    "profile_output": {"values": ["solid", "sheet"], "default": "solid", "sheet_mode": "create only; NX native builder must accept the selected curve Section"},
                    "solid_profile": "valid closed sketch regions; branches, self-intersections, invalid or ambiguous Section domains are rejected",
                    "modes": ["create", "unite", "subtract"],
                    "boolean_target": "one explicit solid target_body_id required for unite and subtract; create forbids a target; intersection is unsupported",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait+RefreshViews); otherwise execute with nx_execute_plan (wait=true default)",
                        "verify": "call nx_verify_part for a fresh native RevolveBuilder/Axis/limits readback, output body geometry, feature history and non-target preservation",
                        "unknown_outcome": "query nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            if boolean:
                native_support["boolean"] = {
                    "prepare_operation": "operation.prepare_boolean",
                    "adapter_available": boolean,
                    "write_enabled": boolean_write_enabled,
                    "operations": ["unite", "subtract", "intersect"],
                    "intersect_semantics": "target intersected with the union of all tools",
                    "tool_count": "1 to 32 distinct solid bodies; explicit retain_tools boolean",
                    "unchanged_or_empty_result": "empty results are rejected and rolled back; equal-volume or zero-net-volume results are accepted when NX update succeeds and bodies are consistent",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait+RefreshViews); otherwise execute with nx_execute_plan (wait=true default)",
                        "verify": "call nx_verify_part for a fresh native BooleanBuilder definition, output body geometry, retained/consumed tool and non-participating body preservation, feature history, and M4 support associations",
                        "unknown_outcome": "query nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            if chamfer:
                native_support["chamfer"] = {
                    "prepare_operation": "operation.prepare_chamfer",
                    "adapter_available": chamfer,
                    "write_enabled": chamfer_write_enabled,
                    "edge_count": "1 to 32 distinct edge IDs",
                    "geometry_scope": "arbitrary solid body; supports sequential/chained chamfers",
                    "reference_axis": "optional (x, y or z) for backwards compatibility",
                    "angle": "strictly between 0 and 90 degrees in distance_angle mode (atan2(second offset, first offset))",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait+RefreshViews); otherwise execute with nx_execute_plan (wait=true default)",
                        "verify": "call nx_verify_part for S01 lightweight verification (NX update status, body consistency, and fresh native ChamferBuilder readback)",
                        "unknown_outcome": "query nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            if edge_blend:
                native_support["edge_blend"] = {
                    "prepare_operation": "operation.prepare_edge_blend",
                    "adapter_available": edge_blend,
                    "write_enabled": edge_blend_write_enabled,
                    "edge_count": "1 to 32 distinct edge IDs",
                    "radius": "positive finite number in mm",
                    "geometry_scope": "arbitrary solid body; supports intersecting/spherical corners, circular hole rims, L-shape inner edges, and sequential/chained blends",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait+RefreshViews); otherwise execute with nx_execute_plan (wait=true default)",
                        "verify": "call nx_verify_part for S01 lightweight verification (NX update status, body consistency, and fresh native EdgeBlendBuilder readback)",
                        "unknown_outcome": "query nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            if feature_mirror:
                native_support["feature_mirror"] = {
                    "prepare_operation": "operation.prepare_feature_mirror",
                    "adapter_available": feature_mirror,
                    "write_enabled": feature_mirror_write_enabled,
                    "seed_scope": "arbitrary work-part seed features (holes, bosses/cuts, revolves, chamfers, blends, etc.), including flush/parent-body mirrors",
                    "plane_inputs": ["plane_origin_mm and plane_normal (unit length within 1e-9)", "datum_plane_id (datum plane, DATUM_CSYS internal plane, or planar face_id)"],
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait+RefreshViews); otherwise execute with nx_execute_plan (wait=true default)",
                        "verify": "call nx_verify_part for S01 lightweight verification (NX update status, body consistency, and fresh native MirrorFeature readback)",
                        "unknown_outcome": "query nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            if feature_pattern:
                native_support["feature_pattern"] = {
                    "prepare_operation": "operation.prepare_feature_pattern",
                    "adapter_available": feature_pattern,
                    "write_enabled": feature_pattern_write_enabled,
                    "seed_scope": "holes, bosses, cuts, and other work-part features directly on a parent body",
                    "modes": ["linear", "rectangular", "circular"],
                    "instance_count": "each count 2 to 32; rectangular product at most 32",
                    "directions": "unit vectors within 1e-9; rectangular directions orthogonal within 1e-9",
                    "circular_angle": "signed nonzero step; absolute step times count1 minus one strictly less than 360 degrees",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait+RefreshViews); otherwise execute with nx_execute_plan (wait=true default)",
                        "verify": "call nx_verify_part for S01 lightweight verification (NX update status, body consistency, and fresh native PatternFeature readback)",
                        "unknown_outcome": "query nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            if hole:
                native_support["hole"] = {
                    "prepare_operation": "operation.prepare_hole",
                    "adapter_available": hole,
                    "write_enabled": hole_write_enabled,
                    "entry_scope": "one planar face interior with an inward normal world direction",
                    "tip_angle_deg": "optional on blind holes in [0, 180) degrees (0 = flat-bottom, default 118)",
                    "coverage_scope": "verified via NX update and body consistency; exit-plane overhang, split-wall, and intersecting-hole restrictions removed",
                    "thread_geometry": "thread metadata only; no physical thread geometry",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait+RefreshViews); otherwise execute with nx_execute_plan (wait=true default)",
                        "verify": "call nx_verify_part for a fresh native HolePackage and symbolic thread readback, body consistency, non-target body preservation, and feature history",
                        "unknown_outcome": "query nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            if helical:
                native_support["thread"] = {
                    "prepare_operation": "operation.prepare_thread",
                    "operation": "operation.prepare_thread",
                    "adapter_available": helical,
                    "write_enabled": helical_write_enabled,
                    "availability_requires": ["model_helical_adapter_available", "model_helical_write_enabled"],
                    "supported_profile": "external solid, single-start, 60-degree thread",
                    "axis_choices": ["X", "Y", "Z"],
                    "custom_axis_direction": "optional non-zero 3D world vector axis_direction (mutually exclusive with axis; normalized to unit vector)",
                    "start_mm_definition": "signed axial offset from axis_origin_mm",
                    "explicit_inputs": ["major_diameter_mm", "minor_diameter_mm", "pitch_mm"],
                    "minor_diameter_requirement": "positive and less than major_diameter_mm",
                    "maximum_length_to_pitch_ratio": 500,
                    "linear_dimensions_absolute_limit_mm": 1000000,
                    "axis_direction": "positive or negative selected axis (or custom axis_direction)",
                    "handedness": ["right", "left"],
                    "compatibility": "no NX2506 M4 exclusion and no UG11 upstream parameter-edit lockout",
                    "ug11_native_construction": "three-guide helical spline sweep and explicit target subtraction (UG11 lacks ThreadBuilder)",
                    "helical_groove_status": "nx_prepare_helical_groove is supported",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait+RefreshViews); otherwise execute with nx_execute_plan (wait=true default)",
                        "verify": "call nx_verify_part for a fresh native helical feature readback, thread geometry, non-target body preservation, and feature history",
                        "unknown_outcome": "query nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
                native_support["helical_groove_status"] = native_support["thread"]["helical_groove_status"]
                native_support["helical_groove"] = {
                    **_helical_groove_support(),
                    "prepare_operation": "operation.prepare_helical_groove",
                    "adapter_available": helical,
                    "write_enabled": helical_write_enabled,
                    "ug11_native_construction": "three-guide helical spline sweep at 96 points per turn and explicit target subtraction",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait+RefreshViews); otherwise execute with nx_execute_plan (wait=true default)",
                        "verify": "call nx_verify_part to read back the groove geometry and feature history",
                        "save_copy": "use nx_save_copy (reopen=true by default for round-trip verification; reopen=false, allow_overwrite, and in_place supported when available)",
                        "unknown_outcome": "query nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            if spatial_curve:
                native_support["spatial_curve"] = {
                    "prepare_operation": "operation.prepare_spatial_curve",
                    "adapter_available": spatial_curve,
                    "write_enabled": spatial_curve_write_enabled,
                    "types": ["line", "arc", "circle", "spline", "helix"],
                    "frame": "world XYZ; mm; arc angles in degrees; auto-normalized normal and Gram-Schmidt auto-orthogonalized x_axis (optional on circle and helix); spline interpolates 2..256 points (optional degree 1..5); helix supports pitch_mm, turns <= 200, and optional handedness",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait+RefreshViews); otherwise execute with nx_execute_plan (wait=true default)",
                        "verify": "call nx_verify_part to read back the new curve and confirm prior curves are preserved",
                        "unknown_outcome": "query nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            if sweep:
                native_support["sweep"] = {
                    "prepare_operation": "operation.prepare_sweep",
                    "adapter_available": sweep,
                    "write_enabled": sweep_write_enabled,
                    "sections": "closed or open sketch profiles (Line, Arc, Circle, Ellipse, EllipticalArc, Spline) including centered sections",
                    "path_sources": "spatial curves and sketch curves (1 to 64 unique curve IDs)",
                    "modes": ["create", "unite", "subtract", "intersect"],
                    "boolean_target": "explicit target_body_id required for unite, subtract, and intersect; forbidden for create; sheet output requires mode='create'",
                    "path_curve_count": "1 to 64 unique curve IDs",
                    "orientation_modes": {
                        "transport": "zero twist; native Fixed orientation",
                        "linear_twist": "native ByAngularLaw Linear for the requested right-hand end angle",
                    },
                    "twist_angle_deg": "explicit finite angle in [-3600, 3600]; transport requires zero",
                    "verification": "S01 lightweight verification (NX update status, body consistency, RefreshViews, and native sweep readback); sweeps do not block subsequent writes",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait+RefreshViews); otherwise execute with nx_execute_plan (wait=true default)",
                        "verify": "call nx_verify_part to read back the new sweep",
                        "unknown_outcome": "query nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            if feature_plans and sketch_corner:
                native_support["sketch_corner"] = {
                    "prepare_operation": "operation.prepare_sketch_corner",
                    "edit_operation": "operation.edit_sketch_corner",
                    "adapter_available": sketch_corner,
                    "write_enabled": sketch_corner_write_enabled,
                    "fillet_curve_types": ["LINE", "ARC", "ELLIPSE", "ELLIPTICAL_ARC", "SPLINE"],
                    "chamfer_curve_types": ["LINE", "ARC", "ELLIPSE", "ELLIPTICAL_ARC", "SPLINE"],
                    "distance_angle_definition": {
                        "vertex_angle": "angle(A→C, A→B)",
                        "native_mapping": "distance2_mm = distance1_mm * sin(angle_deg) / sin(interior_angle + angle_deg); native chamfer mode Asymmetric",
                    },
                    "verification": "S01 lightweight verification (NX update status, sketch solver status, and native geometry/body consistency)",
                    "execution": {
                        "prepare": "preview plan (or pass execute=true for one-step prepare+execute+wait); otherwise execute with nx_execute_plan (wait=true default)",
                        "edit": "prepare, execute, S01 verify, and RefreshViews under one operation_id",
                        "success_requires": "state=SUCCEEDED and verified=true",
                    },
                }
            if feature_plans and sketch_offset:
                native_support["sketch_offset"] = {
                    "prepare_operation": "operation.prepare_sketch_offset",
                    "edit_operation": "operation.edit_sketch_offset",
                    "adapter_available": sketch_offset,
                    "write_enabled": sketch_offset_write_enabled,
                    "selection": "1 through 256 ordered curves in one Sketch",
                    "supported_curve_types": ["LINE", "ARC", "ELLIPSE", "ELLIPTICAL_ARC", "SPLINE"],
                    "distance_unit": "mm; positive finite only",
                    "side": "left or right relative to sketch-plane normal crossed with traversal tangent",
                    "retain_original": "must be true",
                    "copy_count": "optional integer 1 to 64 (default 1)",
                    "symmetric": "optional boolean (default false) to offset symmetrically to both sides",
                    "join_modes": {
                        "extension": "native SketchOffset.CapType.Extension",
                        "arc": "native SketchOffset.CapType.Arc; degenerate native connector arcs are rejected",
                    },
                    "verification": "S01 lightweight verification (NX update status, sketch solver status, and native offset/body consistency)",
                    "execution": {
                        "prepare": "read-only chain preview (or pass execute=true for one-step prepare+execute+wait); otherwise execute with nx_execute_plan (wait=true default)",
                        "edit": "prepare, execute, S01 verify, and RefreshViews under one operation_id",
                        "success_requires": "state=SUCCEEDED and verified=true",
                    },
                }
            if feature_plans and sketch_pattern:
                native_support["sketch_pattern"] = {
                    "prepare_operation": "operation.prepare_sketch_pattern",
                    "edit_operation": "operation.edit_sketch_pattern",
                    "adapter_available": sketch_pattern,
                    "write_enabled": sketch_pattern_write_enabled,
                    "selection": "unique explicit source_curve_ids (1 to 256) in one sketch; mirror accepts either a separate axis_curve_id or custom axis_origin_xy + axis_direction_xy",
                    "associativity": "geometry-only copies; no associative pattern constraints or spacing expressions",
                    "supported_curve_types": ["LINE", "ARC", "ELLIPSE", "ELLIPTICAL_ARC", "SPLINE"],
                    "arc_scope": "partial arcs and full circles",
                    "modes": ["linear", "rectangular", "circular", "mirror"],
                    "local_frame": "directions, center, and custom mirror axis are expressed in the sketch local XY frame",
                    "rectangular_directions": "non-collinear 2D vectors with |cross|/(|dx|*|dy|) > 1e-6; count_x >= 1, count_y >= 1 with 2 <= count_x * count_y <= 256",
                    "mirror_axis": "mutually exclusive axis_curve_id OR (axis_origin_xy + nonzero axis_direction_xy with norm > 1e-9)",
                    "counts": "linear instance_count, circular instance_count, and rectangular count_x * count_y are total positions including the source position; mirror has two positions",
                    "angle_step": "signed degrees with 0 < abs(angle_step_deg) < 360; negative steps are allowed and duplicate circular positions are rejected",
                    "limits": {
                        "source_curves": 256,
                        "total_positions": 256,
                        "total_positions_times_source_curves": 4096,
                    },
                    "preview": ["expected_pattern_instance_count", "expected_output_curve_count", "expected_instances with transforms"],
                    "verification": "S01 lightweight verification (NX update status, sketch solver status, and native geometry/body consistency)",
                    "execution": {
                        "prepare": "read-only preview (or pass execute=true for one-step prepare+execute+wait); otherwise execute with nx_execute_plan (wait=true default)",
                        "edit": "prepare, execute, S01 verify, and RefreshViews under one operation_id",
                        "success_requires": "state=SUCCEEDED and verified=true",
                        "unknown_outcome": "query with nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            if feature_plans and sketch_projection:
                native_support["sketch_projection"] = {
                    "prepare_operation": "operation.prepare_sketch_projection",
                    "edit_operation": "operation.edit_sketch_projection",
                    "adapter_available": sketch_projection,
                    "write_enabled": sketch_projection_write_enabled,
                    "request_fields": [
                        "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
                        "source_curve_ids", "direction_xyz", "associative",
                    ],
                    "selection": "1 through 256 unique explicit same-part model/sketch curve_ids or solid/sheet edge_ids from nx_inspect_part",
                    "supported_sources": [
                        "general model and sketch curves (Line, circular Arc, full Circle, Ellipse, EllipticalArc, Spline)",
                        "solid and sheet body edges (linear, circular, elliptical, spline/freeform)",
                    ],
                    "direction": "finite nonzero world XYZ vector normalized by the server and validated by the NX adapter",
                    "associative": "boolean; true creates an embedded associative ProjectCurve (CPROJ) with persistent source Section, false creates independent native sketch curves",
                    "verification": "S01 lightweight verification (NX update status, sketch solver status, and native projection/body consistency)",
                    "execution": {
                        "prepare": "read-only preview plan (or pass execute=true for one-step prepare+execute+wait); otherwise execute with nx_execute_plan (wait=true default)",
                        "edit": "prepare, execute, S01 verify, and RefreshViews under one operation_id",
                        "success_requires": "state=SUCCEEDED and verified=true",
                        "unknown_outcome": "query with nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            if feature_plans and sketch_reference_conversion:
                native_support["sketch_reference_conversion"] = {
                    "availability_requires": [
                        "model_sketch_reference_conversion_adapter_available",
                        "model_sketch_reference_conversion_write_enabled",
                    ],
                    "prepare_operation": "operation.prepare_sketch_reference_conversion",
                    "edit_operation": "operation.edit_sketch_reference_conversion",
                    "adapter_available": sketch_reference_conversion,
                    "write_enabled": sketch_reference_conversion_write_enabled,
                    "request_fields": [
                        "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
                        "object_ids", "target_state",
                    ],
                    "selection": "1 through 256 unique current Journal IDs from one Sketch; curve IDs come from geometry[].journal_id and dimensions from constraints[].journal_id in nx_inspect_sketch",
                    "supported_curve_types": ["Line", "Arc", "Ellipse", "EllipticalArc", "Spline"],
                    "full_circle_arc": "supported",
                    "supported_dimension_types": "sketch dimensional constraints (HorizontalDim, VerticalDim, Parallel, Perpendicular, Angular, Radial, Diameter, etc.)",
                    "target_state": {
                        "reference": {
                            "curve": "NX UF Sketch reference status Reference (0)",
                            "dimension": "SketchDimensionalConstraint.DimensionState Reference; measurement only, not driving",
                        },
                        "active": {
                            "curve": "NX UF Sketch reference status Active (1)",
                            "dimension": "SketchDimensionalConstraint.DimensionState Driving",
                        },
                    },
                    "mixed_state_selection": "Already-target objects are no-ops; other selected objects convert. A request in which every object is already at target_state is rejected before a write transaction.",
                    "profile_candidates": "Prepare reports UF-status-based active curve candidates and does not create an NX Section or perform profile validation.",
                    "solver_state": (
                        "Read-only prepare reads cached Sketch.GetStatus without activating or solving the sketch. "
                        f"{_UG11_REFERENCE_CONVERSION_SOLVER}"
                    ),
                    "verification": "S01 lightweight verification (NX update status, sketch solver status, and native reference-state readback)",
                    "execution": {
                        "prepare": "read-only preview plan (or pass execute=true for one-step prepare+execute+wait); otherwise execute with nx_execute_plan (wait=true default)",
                        "edit": "prepare, execute, S01 verify, and RefreshViews under one operation_id",
                        "success_requires": "state=SUCCEEDED and verified=true",
                        "unknown_outcome": "query with nx_get_operation (and use nx_unfreeze after investigation if halted); do not replay",
                    },
                }
            capabilities["model_native_geometry_support"] = native_support
        if parameter_edits:
            capabilities["model_write_support"] = {
                "operation": "set_driving_dimension_value | set_feature_expression_value",
                "availability_requires": [
                    "ownership_state=AI_OWNED", "model_parameter_edit_adapter_available", "writes_halted=false",
                ],
                "target_modes": {
                    "sketch": "sketch_id + constraint_id + non-empty unit (any valid expression unit, not restricted to mm)",
                    "feature_or_expression": "feature_id and/or expression_name + optional unit (empty/omitted adopts native unit or unitless)",
                },
                "requested_value": "finite numeric decimal literal string (no formulas; plain numeric constants p#=<num> default; adapters enforce >0 where geometry requires)",
                "validation": "Modes are mutually exclusive. Prepare resolves the live target, expression unit, and value; execute verifies readback and expression/geometry change.",
            }
        if save_copy:
            capabilities["model_save_copy_support"] = {
                "operation": "nxopen_save_copy_or_in_place",
                "reopen_default": True,
                "options": ["reopen (default true)", "allow_overwrite (default false)", "in_place (default false)"],
                "checks": ["expression", "geometry", "history", "associations"],
                "rotation_semantics": "reopen=true or path/tag change rotates ownership_id and binding_epoch and invalidates plans; reopen=false with in_place=true and unchanged tag/path preserves credentials",
            }
        if "unknown_operation_ids" in status:
            capabilities["unknown_operation_ids"] = status["unknown_operation_ids"]
        return capabilities

    @staticmethod
    def _is_uncertain_operation_result(result: Any) -> bool:
        if not isinstance(result, dict):
            return False
        if (
            result.get("state") in {"UNKNOWN", "UNKNOWN_FROZEN"}
            or result.get("preparation_state") in {"UNKNOWN", "UNKNOWN_FROZEN"}
            or result.get("writes_halted") is True
            or result.get("outcome_unknown") is True
        ):
            return True
        nested = result.get("result")
        return isinstance(nested, dict) and (
            nested.get("state") in {"UNKNOWN", "UNKNOWN_FROZEN"}
            or nested.get("preparation_state") in {"UNKNOWN", "UNKNOWN_FROZEN"}
            or nested.get("writes_halted") is True
            or nested.get("outcome_unknown") is True
        )

    def _with_local_write_halt(self, status: dict[str, Any]) -> dict[str, Any]:
        if isinstance(status.get("write_halt_diagnostics"), dict):
            status = {**status, "write_halt_diagnostics": sanitize_operation_failure(status["write_halt_diagnostics"])}
        if not self._unknown_operation_ids:
            return status
        result = dict(status)
        result["model_write_enabled"] = False
        result["model_datum_plane_write_enabled"] = False
        result["model_sketch_corner_write_enabled"] = False
        result["model_sketch_offset_write_enabled"] = False
        result["model_sketch_pattern_write_enabled"] = False
        result["model_sketch_projection_write_enabled"] = False
        result["model_sketch_reference_conversion_write_enabled"] = False
        result["model_revolve_write_enabled"] = False
        result["model_boolean_write_enabled"] = False
        result["model_hole_write_enabled"] = False
        result["model_helical_write_enabled"] = False
        result["model_feature_pattern_write_enabled"] = False
        result["model_feature_mirror_write_enabled"] = False
        result["model_spatial_curve_write_enabled"] = False
        result["model_sweep_write_enabled"] = False
        result["model_chamfer_write_enabled"] = False
        result["model_edge_blend_write_enabled"] = False
        result["model_v3_composition_write_enabled"] = False
        result["writes_halted"] = True
        if not (isinstance(result.get("write_halt_reason"), str) and result["write_halt_reason"].strip()):
            result["write_halt_reason"] = "CLIENT_OUTCOME_UNKNOWN"
        if self._unknown_operation_ids:
            bridge_unknown = result.get("unknown_operation_ids")
            combined_unknown = set(self._unknown_operation_ids)
            if isinstance(bridge_unknown, list):
                combined_unknown.update(op_id for op_id in bridge_unknown if isinstance(op_id, str) and op_id)
            result["unknown_operation_ids"] = sorted(combined_unknown)
        return result

    @staticmethod
    def _validated_operation_id(value: Any) -> str:
        if not isinstance(value, str) or not 1 <= len(value) <= 128:
            raise _InvalidToolArguments("operation_id must be a string of length 1 through 128")
        try:
            value.encode("utf-8", errors="strict")
        except UnicodeEncodeError as exc:
            raise _InvalidToolArguments("operation_id must contain valid Unicode text") from exc
        return value

    @classmethod
    def _validate_operation_prepare(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        has_sketch_id = "sketch_id" in arguments
        has_constraint_id = "constraint_id" in arguments
        has_feature_id = "feature_id" in arguments
        has_expression_name = "expression_name" in arguments
        has_sketch_mode = has_sketch_id or has_constraint_id
        has_feature_mode = has_feature_id or has_expression_name
        if has_sketch_mode and has_feature_mode:
            raise _InvalidToolArguments(
                "nx_prepare_operation target modes are mutually exclusive: pass either (sketch_id, constraint_id) or feature_id/expression_name"
            )
        if not has_sketch_mode and not has_feature_mode:
            raise _InvalidToolArguments(
                "nx_prepare_operation requires either (sketch_id, constraint_id) or at least one of feature_id, expression_name"
            )
        request: dict[str, Any] = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_nonempty_string(arguments["revision_id"], "revision_id"),
            "value": cls._validated_decimal_string(arguments["value"]),
        }
        if has_sketch_mode:
            if not (has_sketch_id and has_constraint_id):
                raise _InvalidToolArguments("sketch mode requires both sketch_id and constraint_id")
            if "unit" not in arguments:
                raise _InvalidToolArguments("sketch mode requires a non-empty unit")
            request["sketch_id"] = cls._validated_nonempty_string(arguments["sketch_id"], "sketch_id")
            request["constraint_id"] = cls._validated_nonempty_string(arguments["constraint_id"], "constraint_id")
            request["unit"] = cls._validated_unit_symbol(arguments["unit"])
        else:
            if has_feature_id:
                request["feature_id"] = cls._validated_bounded_nonempty_string(arguments["feature_id"], "feature_id", 4096)
            if has_expression_name:
                request["expression_name"] = cls._validated_bounded_nonempty_string(
                    arguments["expression_name"], "expression_name", 256
                )
            raw_unit = arguments.get("unit", "")
            if not isinstance(raw_unit, str):
                raise _InvalidToolArguments("unit must be a string")
            if raw_unit == "":
                request["unit"] = ""
            else:
                request["unit"] = cls._validated_unit_symbol(raw_unit)
        return request

    @classmethod
    def _validate_prepare_datum_plane(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        common = {"operation_id", "ownership_id", "binding_epoch", "revision_id"}
        fixed = {"origin_mm", "normal", "x_axis"}
        datum_offset = {"support_datum_plane_id", "distance_mm"}
        face_offset = {"support_face_id", "distance_mm"}
        datum_angle = {"support_datum_plane_id", "axis_line_id", "angle_deg"}
        face_angle = {"support_face_id", "axis_line_id", "angle_deg"}
        two_lines = {"line1_id", "line2_id"}
        keys = set(arguments) - {"feature_name"}
        if not common <= keys:
            raise _InvalidToolArguments("nx_prepare_datum_plane requires operation_id, ownership_id, binding_epoch, and revision_id")
        if keys == common | fixed:
            mode = "fixed"
        elif keys == common | datum_offset:
            mode = "offset_datum"
        elif (common | face_offset) <= keys <= (common | face_offset | {"support_face_tag"}):
            mode = "offset_face"
        elif keys == common | datum_angle:
            mode = "angle_datum"
        elif (common | face_angle) <= keys <= (common | face_angle | {"support_face_tag"}):
            mode = "angle_face"
        elif keys == common | two_lines:
            mode = "two_lines"
        else:
            raise _InvalidToolArguments(
                "nx_prepare_datum_plane requires exactly one fixed frame, offset reference and distance, "
                "angle reference with axis_line_id and angle_deg, or line1_id and line2_id; modes cannot be mixed"
            )
        request = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_nonempty_string(arguments["revision_id"], "revision_id"),
        }
        if mode == "fixed":
            request.update({
                "origin_mm": cls._validated_number_array(arguments["origin_mm"], 3, "origin_mm"),
                "normal": cls._validated_number_array(arguments["normal"], 3, "normal"),
                "x_axis": cls._validated_number_array(arguments["x_axis"], 3, "x_axis"),
            })
        elif mode.startswith("offset_"):
            reference_key = "support_datum_plane_id" if mode == "offset_datum" else "support_face_id"
            request[reference_key] = cls._validated_nonempty_string(arguments[reference_key], reference_key)
            if mode == "offset_face" and "support_face_tag" in arguments:
                request["support_face_tag"] = cls._validated_nonempty_string(
                    arguments["support_face_tag"], "support_face_tag",
                )
            request["distance_mm"] = cls._validated_finite_number(arguments["distance_mm"], "distance_mm")
        elif mode == "two_lines":
            request["line1_id"] = cls._validated_nonempty_string(arguments["line1_id"], "line1_id")
            request["line2_id"] = cls._validated_nonempty_string(arguments["line2_id"], "line2_id")
            if request["line1_id"] == request["line2_id"]:
                raise _InvalidToolArguments("line1_id and line2_id must identify distinct native Lines or linear Edges")
        else:
            reference_key = "support_datum_plane_id" if mode == "angle_datum" else "support_face_id"
            request[reference_key] = cls._validated_nonempty_string(arguments[reference_key], reference_key)
            if mode == "angle_face" and "support_face_tag" in arguments:
                request["support_face_tag"] = cls._validated_nonempty_string(
                    arguments["support_face_tag"], "support_face_tag",
                )
            request["axis_line_id"] = cls._validated_nonempty_string(arguments["axis_line_id"], "axis_line_id")
            angle = cls._validated_finite_number(arguments["angle_deg"], "angle_deg")
            if not -180 <= angle <= 180:
                raise _InvalidToolArguments("angle_deg must be between -180 and 180 degrees, inclusive")
            request["angle_deg"] = angle
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_sketch(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        required_base = {"operation_id", "ownership_id", "binding_epoch", "revision_id"}
        argument_keys = set(arguments)
        mode_keys = argument_keys - {"geometries", "constraint_mode", "feature_name"}
        if not required_base <= mode_keys:
            raise _InvalidToolArguments("nx_prepare_sketch requires operation_id, ownership_id, binding_epoch, and revision_id")
        constraint_mode = arguments.get("constraint_mode", "legacy_driving")
        if not isinstance(constraint_mode, str) or constraint_mode not in {"legacy_driving", "geometry_only"}:
            raise _InvalidToolArguments("constraint_mode must be legacy_driving or geometry_only")

        principal_keys = required_base | {"plane", "origin_mm"}
        selector_keys = required_base | {"support_face_selector"}
        free_frame_keys = required_base | {"origin_mm", "normal", "x_axis"}
        face_frame_keys = required_base | {"support_face_id", "origin_mm", "x_axis"}
        datum_frame_keys = required_base | {"support_datum_plane_id", "x_axis"}

        if mode_keys == principal_keys:
            mode = "principal"
        elif selector_keys <= mode_keys <= selector_keys | {"face_origin_offset_mm", "support_body_id"}:
            mode = "selector_face"
        elif mode_keys == free_frame_keys:
            mode = "free_frame"
        elif face_frame_keys <= mode_keys <= face_frame_keys | {"support_body_id", "support_face_tag"}:
            mode = "face_frame"
        elif mode_keys == datum_frame_keys or mode_keys == datum_frame_keys | {"origin_mm"}:
            mode = "datum_frame"
        else:
            raise _InvalidToolArguments(
                "nx_prepare_sketch requires a legacy principal plane, legacy face selector, free frame, "
                "explicit support face frame, or datum-plane frame"
            )

        common = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_nonempty_string(arguments["revision_id"], "revision_id"),
        }
        if mode == "principal":
            plane = arguments["plane"]
            if not isinstance(plane, str) or plane not in {"XY", "XZ", "YZ"}:
                raise _InvalidToolArguments("plane must be XY, XZ, or YZ")
            origin = cls._validated_number_array(arguments["origin_mm"], 3, "origin_mm")
        elif mode == "selector_face":
            selector = cls._validated_nonempty_string(arguments["support_face_selector"], "support_face_selector")
            face_origin_offset = cls._validated_number_array(
                arguments.get("face_origin_offset_mm", [0, 0]), 2, "face_origin_offset_mm",
            )
            support_body_id = None
            if "support_body_id" in arguments:
                support_body_id = cls._validated_nonempty_string(arguments["support_body_id"], "support_body_id")
        elif mode == "free_frame":
            origin = cls._validated_number_array(arguments["origin_mm"], 3, "origin_mm")
            normal = cls._validated_number_array(arguments["normal"], 3, "normal")
            x_axis = cls._validated_number_array(arguments["x_axis"], 3, "x_axis")
        elif mode == "face_frame":
            origin = cls._validated_number_array(arguments["origin_mm"], 3, "origin_mm")
            x_axis = cls._validated_number_array(arguments["x_axis"], 3, "x_axis")
            support_body_id = None
            if "support_body_id" in arguments:
                support_body_id = cls._validated_nonempty_string(arguments["support_body_id"], "support_body_id")
        else:
            x_axis = cls._validated_number_array(arguments["x_axis"], 3, "x_axis")
            origin = None
            if "origin_mm" in arguments:
                origin = cls._validated_number_array(arguments["origin_mm"], 3, "origin_mm")

        geometries = arguments.get("geometries", [])
        if not isinstance(geometries, list) or len(geometries) > 256:
            raise _InvalidToolArguments("geometries must contain between 0 and 256 geometry records")

        normalized_geometries: list[dict[str, Any]] = []
        seen_ids: set[str] = set()
        for index, geometry in enumerate(geometries):
            if not isinstance(geometry, dict):
                raise _InvalidToolArguments(f"geometries[{index}] must be an object")
            geometry_type = geometry.get("type")
            geometry_id = cls._validated_geometry_id(geometry.get("id"))
            if geometry_id in seen_ids:
                raise _InvalidToolArguments("geometry ids must be unique within the sketch request")
            seen_ids.add(geometry_id)

            is_reference: bool | None = None
            if "is_reference" in geometry:
                raw_is_reference = geometry["is_reference"]
                if not isinstance(raw_is_reference, bool):
                    raise _InvalidToolArguments("is_reference must be a boolean")
                is_reference = raw_is_reference
            geometry_keys = set(geometry) - {"is_reference"}

            if geometry_type == "line":
                if geometry_keys != {"id", "type", "start_mm", "end_mm"}:
                    raise _InvalidToolArguments("line geometry requires id, type, start_mm, and end_mm (plus optional is_reference)")
                start = cls._validated_number_array(geometry["start_mm"], 2, "start_mm")
                end = cls._validated_number_array(geometry["end_mm"], 2, "end_mm")
                if start == end:
                    raise _InvalidToolArguments("line start_mm and end_mm must differ")
                normalized: dict[str, Any] = {"id": geometry_id, "type": "line", "start_mm": start, "end_mm": end}
            elif geometry_type == "rectangle":
                if geometry_keys != {"id", "type", "corner_mm", "width_mm", "height_mm"}:
                    raise _InvalidToolArguments("rectangle geometry requires id, type, corner_mm, width_mm, and height_mm (plus optional is_reference)")
                normalized = {
                    "id": geometry_id,
                    "type": "rectangle",
                    "corner_mm": cls._validated_number_array(geometry["corner_mm"], 2, "corner_mm"),
                    "width_mm": cls._validated_positive_number(geometry["width_mm"], "width_mm"),
                    "height_mm": cls._validated_positive_number(geometry["height_mm"], "height_mm"),
                }
            elif geometry_type == "circle":
                if geometry_keys != {"id", "type", "center_mm", "diameter_mm"}:
                    raise _InvalidToolArguments("circle geometry requires id, type, center_mm, and diameter_mm (plus optional is_reference)")
                normalized = {
                    "id": geometry_id,
                    "type": "circle",
                    "center_mm": cls._validated_number_array(geometry["center_mm"], 2, "center_mm"),
                    "diameter_mm": cls._validated_positive_number(geometry["diameter_mm"], "diameter_mm"),
                }
            elif geometry_type == "arc":
                if geometry_keys != {"id", "type", "center_mm", "radius_mm", "start_angle_deg", "sweep_deg"}:
                    raise _InvalidToolArguments("arc geometry requires id, type, center_mm, radius_mm, start_angle_deg, and sweep_deg (plus optional is_reference)")
                start_angle = cls._validated_finite_number(geometry["start_angle_deg"], "start_angle_deg")
                sweep = cls._validated_finite_number(geometry["sweep_deg"], "sweep_deg")
                cls._validate_arc_angles(start_angle, sweep, "arc")
                normalized = {
                    "id": geometry_id,
                    "type": "arc",
                    "center_mm": cls._validated_number_array(geometry["center_mm"], 2, "center_mm"),
                    "radius_mm": cls._validated_positive_number(geometry["radius_mm"], "radius_mm"),
                    "start_angle_deg": start_angle,
                    "sweep_deg": sweep,
                }
            elif geometry_type == "ellipse" or geometry_type == "elliptical_arc":
                base = {"id", "type", "center_mm", "major_radius_mm", "minor_radius_mm", "rotation_deg"}
                expected = base if geometry_type == "ellipse" else base | {"start_angle_deg", "sweep_deg"}
                if geometry_keys != expected:
                    raise _InvalidToolArguments(f"{geometry_type} geometry requires its documented fields (plus optional is_reference)")
                major = cls._validated_positive_number(geometry["major_radius_mm"], "major_radius_mm")
                minor = cls._validated_positive_number(geometry["minor_radius_mm"], "minor_radius_mm")
                rotation = cls._validated_finite_number(geometry["rotation_deg"], "rotation_deg")
                if major < minor:
                    raise _InvalidToolArguments("major_radius_mm must be greater than or equal to minor_radius_mm")
                if not 0.0 <= rotation < 360.0:
                    raise _InvalidToolArguments("rotation_deg must be in [0, 360)")
                normalized = {
                    "id": geometry_id,
                    "type": geometry_type,
                    "center_mm": cls._validated_number_array(geometry["center_mm"], 2, "center_mm"),
                    "major_radius_mm": major,
                    "minor_radius_mm": minor,
                    "rotation_deg": rotation,
                }
                if geometry_type == "elliptical_arc":
                    start_angle = cls._validated_finite_number(geometry["start_angle_deg"], "start_angle_deg")
                    sweep = cls._validated_finite_number(geometry["sweep_deg"], "sweep_deg")
                    cls._validate_arc_angles(start_angle, sweep, "elliptical_arc")
                    normalized.update({"start_angle_deg": start_angle, "sweep_deg": sweep})
            elif geometry_type == "spline":
                if geometry_keys != {"id", "type", "interpolation_points_mm", "degree", "endpoint_condition"}:
                    raise _InvalidToolArguments("spline geometry requires id, type, interpolation_points_mm, degree, and endpoint_condition (plus optional is_reference)")
                points = geometry["interpolation_points_mm"]
                if not isinstance(points, list) or not 4 <= len(points) <= 256:
                    raise _InvalidToolArguments("spline interpolation_points_mm must contain 4 through 256 points")
                degree = geometry["degree"]
                if isinstance(degree, bool) or degree != 3:
                    raise _InvalidToolArguments("spline degree must be 3")
                if geometry["endpoint_condition"] != "unconstrained":
                    raise _InvalidToolArguments("spline endpoint_condition must be unconstrained")
                normalized_points = [
                    cls._validated_number_array(point, 2, f"interpolation_points_mm[{point_index}]")
                    for point_index, point in enumerate(points)
                ]
                if any(math.dist(left, right) <= 1e-9 for left, right in zip(normalized_points, normalized_points[1:])):
                    raise _InvalidToolArguments("consecutive spline interpolation points must differ")
                normalized = {
                    "id": geometry_id,
                    "type": "spline",
                    "interpolation_points_mm": normalized_points,
                    "degree": 3,
                    "endpoint_condition": "unconstrained",
                }
            else:
                raise _InvalidToolArguments("geometry type must be line, rectangle, circle, arc, ellipse, elliptical_arc, or spline")
            if is_reference is not None:
                normalized["is_reference"] = is_reference
            normalized_geometries.append(normalized)

        request = {**common, "geometries": normalized_geometries}
        if constraint_mode == "geometry_only":
            request["constraint_mode"] = constraint_mode
        if mode == "principal":
            request.update({"plane": plane, "origin_mm": origin})
        elif mode == "selector_face":
            request.update({
                "support_face_selector": selector,
                "face_origin_offset_mm": face_origin_offset,
            })
            if support_body_id is not None:
                request["support_body_id"] = support_body_id
        elif mode == "free_frame":
            request.update({"origin_mm": origin, "normal": normal, "x_axis": x_axis})
        elif mode == "face_frame":
            request.update({
                "support_face_id": cls._validated_nonempty_string(arguments["support_face_id"], "support_face_id"),
                "origin_mm": origin,
                "x_axis": x_axis,
            })
            if "support_face_tag" in arguments:
                request["support_face_tag"] = cls._validated_nonempty_string(
                    arguments["support_face_tag"], "support_face_tag",
                )
            if support_body_id is not None:
                request["support_body_id"] = support_body_id
        else:
            request.update({
                "support_datum_plane_id": cls._validated_nonempty_string(
                    arguments["support_datum_plane_id"], "support_datum_plane_id",
                ),
                "x_axis": x_axis,
            })
            if origin is not None:
                request["origin_mm"] = origin
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_sketch_corner(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        common = {
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id", "kind",
            "curve1_id", "curve2_id", "curve1_end", "curve2_end",
        }
        kind = arguments.get("kind")
        if kind == "fillet":
            expected = common | {"radius_mm"}
        elif kind == "chamfer":
            has_distance2 = "distance2_mm" in arguments
            has_angle = "angle_deg" in arguments
            if has_distance2 == has_angle:
                raise _InvalidToolArguments(
                    "chamfer requires distance1_mm and exactly one of distance2_mm or angle_deg"
                )
            expected = common | {"distance1_mm", "distance2_mm" if has_distance2 else "angle_deg"}
        else:
            raise _InvalidToolArguments("kind must be fillet or chamfer")
        if set(arguments) != expected:
            if kind == "fillet":
                raise _InvalidToolArguments("fillet requires exactly its common fields and radius_mm")
            raise _InvalidToolArguments(
                "chamfer requires exactly its common fields, distance1_mm, and one of distance2_mm or angle_deg"
            )

        curve1_id = cls._validated_bounded_nonempty_string(arguments["curve1_id"], "curve1_id", 128)
        curve2_id = cls._validated_bounded_nonempty_string(arguments["curve2_id"], "curve2_id", 128)
        if curve1_id == curve2_id:
            raise _InvalidToolArguments("curve1_id and curve2_id must identify different sketch curves")
        curve1_end = arguments["curve1_end"]
        curve2_end = arguments["curve2_end"]
        if not isinstance(curve1_end, str) or curve1_end not in {"start", "end"}:
            raise _InvalidToolArguments("curve1_end must be exactly start or end")
        if not isinstance(curve2_end, str) or curve2_end not in {"start", "end"}:
            raise _InvalidToolArguments("curve2_end must be exactly start or end")

        request: dict[str, Any] = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_nonempty_string(arguments["revision_id"], "revision_id"),
            "sketch_id": cls._validated_nonempty_string(arguments["sketch_id"], "sketch_id"),
            "kind": kind,
            "curve1_id": curve1_id,
            "curve2_id": curve2_id,
            "curve1_end": curve1_end,
            "curve2_end": curve2_end,
        }
        if kind == "fillet":
            request["radius_mm"] = cls._validated_positive_number(arguments["radius_mm"], "radius_mm")
        else:
            request["distance1_mm"] = cls._validated_positive_number(arguments["distance1_mm"], "distance1_mm")
            if "distance2_mm" in arguments:
                request["distance2_mm"] = cls._validated_positive_number(arguments["distance2_mm"], "distance2_mm")
            else:
                angle = cls._validated_finite_number(arguments["angle_deg"], "angle_deg")
                if not 0 < angle < 180:
                    raise _InvalidToolArguments("angle_deg must be greater than 0 and less than 180 degrees")
                request["angle_deg"] = angle
        return request

    @classmethod
    def _validate_prepare_sketch_offset(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        required = {
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
            "curve_chain", "distance_mm", "side", "retain_original", "join_mode",
        }
        allowed = required | {"copy_count", "symmetric"}
        if not required.issubset(arguments) or not set(arguments).issubset(allowed):
            raise _InvalidToolArguments("sketch offset requires the documented operation, chain, distance, side, retention, and join fields (plus optional copy_count and symmetric)")
        if arguments["retain_original"] is not True:
            raise _InvalidToolArguments("retain_original must be the boolean true")
        side = arguments["side"]
        if not isinstance(side, str) or side not in {"left", "right"}:
            raise _InvalidToolArguments("side must be exactly left or right")
        join_mode = arguments["join_mode"]
        if not isinstance(join_mode, str) or join_mode not in {"extension", "arc"}:
            raise _InvalidToolArguments("join_mode must be exactly extension or arc")
        raw_chain = arguments["curve_chain"]
        if not isinstance(raw_chain, list) or not 1 <= len(raw_chain) <= 256:
            raise _InvalidToolArguments("curve_chain must contain 1 through 256 ordered curves")
        chain: list[dict[str, str]] = []
        seen_ids: set[str] = set()
        for index, item in enumerate(raw_chain):
            if not isinstance(item, dict) or set(item) != {"curve_id", "direction"}:
                raise _InvalidToolArguments(f"curve_chain[{index}] requires exactly curve_id and direction")
            curve_id = cls._validated_bounded_nonempty_string(item["curve_id"], f"curve_chain[{index}].curve_id", 4096)
            direction = item["direction"]
            if not isinstance(direction, str) or direction not in {"forward", "reverse"}:
                raise _InvalidToolArguments(f"curve_chain[{index}].direction must be exactly forward or reverse")
            if curve_id in seen_ids:
                raise _InvalidToolArguments("curve_chain cannot contain duplicate curve_id values")
            seen_ids.add(curve_id)
            chain.append({"curve_id": curve_id, "direction": direction})
        request: dict[str, Any] = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_nonempty_string(arguments["revision_id"], "revision_id"),
            "sketch_id": cls._validated_nonempty_string(arguments["sketch_id"], "sketch_id"),
            "curve_chain": chain,
            "distance_mm": cls._validated_positive_number(arguments["distance_mm"], "distance_mm"),
            "side": side,
            "retain_original": True,
            "join_mode": join_mode,
        }
        if "copy_count" in arguments:
            copy_count = cls._validated_positive_int(arguments["copy_count"], "copy_count")
            if copy_count > 64:
                raise _InvalidToolArguments("copy_count must be an integer from 1 through 64")
            request["copy_count"] = copy_count
        if "symmetric" in arguments:
            symmetric = arguments["symmetric"]
            if not isinstance(symmetric, bool):
                raise _InvalidToolArguments("symmetric must be a boolean")
            request["symmetric"] = symmetric
        return request

    @classmethod
    def _validate_prepare_sketch_pattern(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        common = {
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
            "source_curve_ids", "mode",
        }
        mode_fields = {
            "linear": {"direction_xy", "spacing_mm", "instance_count"},
            "rectangular": {
                "direction_x_xy", "direction_y_xy", "spacing_x_mm", "spacing_y_mm", "count_x", "count_y",
            },
            "circular": {"center_xy", "angle_step_deg", "instance_count"},
        }
        mode = arguments.get("mode")
        if not isinstance(mode, str) or mode not in {"linear", "rectangular", "circular", "mirror"}:
            raise _InvalidToolArguments("mode must be linear, rectangular, circular, or mirror")
        if mode == "mirror":
            arg_keys = set(arguments)
            if arg_keys not in (common | {"axis_curve_id"}, common | {"axis_origin_xy", "axis_direction_xy"}):
                raise _InvalidToolArguments(
                    "mirror sketch pattern requires either axis_curve_id or both axis_origin_xy and axis_direction_xy"
                )
        elif set(arguments) != common | mode_fields[mode]:
            raise _InvalidToolArguments(f"{mode} sketch pattern requires exactly its documented fields")

        source_ids = arguments["source_curve_ids"]
        if not isinstance(source_ids, list) or not 1 <= len(source_ids) <= 256:
            raise _InvalidToolArguments("source_curve_ids must contain 1 through 256 explicit curve IDs")
        checked_source_ids = [
            cls._validated_bounded_nonempty_string(value, f"source_curve_ids[{index}]", 4096)
            for index, value in enumerate(source_ids)
        ]
        if len(set(checked_source_ids)) != len(checked_source_ids):
            raise _InvalidToolArguments("source_curve_ids must be unique")

        request: dict[str, Any] = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_nonempty_string(arguments["revision_id"], "revision_id"),
            "sketch_id": cls._validated_nonempty_string(arguments["sketch_id"], "sketch_id"),
            "source_curve_ids": checked_source_ids,
            "mode": mode,
        }
        if mode == "linear":
            direction = cls._validated_number_array(arguments["direction_xy"], 2, "direction_xy")
            if direction[0] == 0 and direction[1] == 0:
                raise _InvalidToolArguments("direction_xy must be nonzero")
            request["direction_xy"] = direction
            request["spacing_mm"] = cls._validated_positive_number(arguments["spacing_mm"], "spacing_mm")
            count = cls._validated_positive_int(arguments["instance_count"], "instance_count")
            if not 2 <= count <= 256:
                raise _InvalidToolArguments("instance_count must be between 2 and 256, including the source position")
            request["instance_count"] = count
            total_positions = count
        elif mode == "rectangular":
            direction_x = cls._validated_number_array(arguments["direction_x_xy"], 2, "direction_x_xy")
            direction_y = cls._validated_number_array(arguments["direction_y_xy"], 2, "direction_y_xy")
            if direction_x[0] == 0 and direction_x[1] == 0:
                raise _InvalidToolArguments("direction_x_xy must be nonzero")
            if direction_y[0] == 0 and direction_y[1] == 0:
                raise _InvalidToolArguments("direction_y_xy must be nonzero")
            scale_x = max(abs(direction_x[0]), abs(direction_x[1]))
            scale_y = max(abs(direction_y[0]), abs(direction_y[1]))
            scaled_x = (direction_x[0] / scale_x, direction_x[1] / scale_x)
            scaled_y = (direction_y[0] / scale_y, direction_y[1] / scale_y)
            norm_x = math.hypot(*scaled_x)
            norm_y = math.hypot(*scaled_y)
            normalized_cross = abs(
                (scaled_x[0] / norm_x) * (scaled_y[1] / norm_y)
                - (scaled_x[1] / norm_x) * (scaled_y[0] / norm_y)
            )
            if not math.isfinite(normalized_cross) or normalized_cross <= 1e-6:
                raise _InvalidToolArguments("direction_x_xy and direction_y_xy must be non-collinear")
            request["direction_x_xy"] = direction_x
            request["direction_y_xy"] = direction_y
            request["spacing_x_mm"] = cls._validated_positive_number(arguments["spacing_x_mm"], "spacing_x_mm")
            request["spacing_y_mm"] = cls._validated_positive_number(arguments["spacing_y_mm"], "spacing_y_mm")
            count_x = cls._validated_positive_int(arguments["count_x"], "count_x")
            count_y = cls._validated_positive_int(arguments["count_y"], "count_y")
            total_positions = count_x * count_y
            if total_positions < 2 or total_positions > 256:
                raise _InvalidToolArguments("count_x * count_y must be between 2 and 256 total positions")
            request["count_x"] = count_x
            request["count_y"] = count_y
        elif mode == "circular":
            request["center_xy"] = cls._validated_number_array(arguments["center_xy"], 2, "center_xy")
            angle_step = cls._validated_finite_number(arguments["angle_step_deg"], "angle_step_deg")
            if angle_step == 0:
                raise _InvalidToolArguments("angle_step_deg must be nonzero")
            if abs(angle_step) >= 360.0:
                raise _InvalidToolArguments("angle_step_deg must satisfy 0 < abs(angle_step_deg) < 360 degrees")
            count = cls._validated_positive_int(arguments["instance_count"], "instance_count")
            if not 2 <= count <= 256:
                raise _InvalidToolArguments("instance_count must be between 2 and 256, including the source position")
            normalized_step = angle_step % 360.0
            seen_angles: list[float] = []
            for index in range(count):
                angle = (normalized_step * index) % 360.0
                if any(min(abs(angle - seen), 360.0 - abs(angle - seen)) <= 1e-9 for seen in seen_angles):
                    raise _InvalidToolArguments("angle_step_deg and instance_count produce duplicate circular positions")
                seen_angles.append(angle)
            request["angle_step_deg"] = angle_step
            request["instance_count"] = count
            total_positions = count
        else:
            if "axis_curve_id" in arguments:
                axis_curve_id = cls._validated_bounded_nonempty_string(arguments["axis_curve_id"], "axis_curve_id", 4096)
                if axis_curve_id in checked_source_ids:
                    raise _InvalidToolArguments("axis_curve_id must not occur among source_curve_ids")
                request["axis_curve_id"] = axis_curve_id
            else:
                axis_origin = cls._validated_number_array(arguments["axis_origin_xy"], 2, "axis_origin_xy")
                axis_direction = cls._validated_number_array(arguments["axis_direction_xy"], 2, "axis_direction_xy")
                dir_norm = math.hypot(axis_direction[0], axis_direction[1])
                if not math.isfinite(dir_norm) or dir_norm <= 1e-9:
                    raise _InvalidToolArguments("axis_direction_xy must be nonzero with norm > 1e-9")
                request["axis_origin_xy"] = axis_origin
                request["axis_direction_xy"] = axis_direction
            total_positions = 2

        if total_positions * len(checked_source_ids) > 4096:
            raise _InvalidToolArguments("total pattern positions times source_curve_ids count must not exceed 4096")
        return request

    @classmethod
    def _validate_prepare_sketch_projection(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        expected = {
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
            "source_curve_ids", "direction_xyz", "associative",
        }
        if set(arguments) != expected:
            raise _InvalidToolArguments(
                "sketch projection requires exactly operation_id, ownership_id, binding_epoch, revision_id, "
                "sketch_id, source_curve_ids, direction_xyz, and associative"
            )

        source_ids = arguments["source_curve_ids"]
        if not isinstance(source_ids, list) or not 1 <= len(source_ids) <= 256:
            raise _InvalidToolArguments("source_curve_ids must contain 1 through 256 explicit curve IDs")
        checked_source_ids = [
            cls._validated_nonempty_string(value, f"source_curve_ids[{index}]")
            for index, value in enumerate(source_ids)
        ]
        if len(set(checked_source_ids)) != len(checked_source_ids):
            raise _InvalidToolArguments("source_curve_ids must be unique")

        direction = cls._validated_number_array(arguments["direction_xyz"], 3, "direction_xyz")
        scale = max(abs(component) for component in direction)
        if scale == 0:
            raise _InvalidToolArguments("direction_xyz must be nonzero")
        scaled_direction = [component / scale for component in direction]
        scaled_norm = math.hypot(*scaled_direction)
        normalized_direction = [component / scaled_norm for component in scaled_direction]

        associative = arguments["associative"]
        if not isinstance(associative, bool):
            raise _InvalidToolArguments("associative must be a boolean")

        return {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_nonempty_string(arguments["revision_id"], "revision_id"),
            "sketch_id": cls._validated_nonempty_string(arguments["sketch_id"], "sketch_id"),
            "source_curve_ids": checked_source_ids,
            "direction_xyz": normalized_direction,
            "associative": associative,
        }

    @classmethod
    def _validate_prepare_sketch_reference_conversion(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        expected = {
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
            "object_ids", "target_state",
        }
        if set(arguments) != expected:
            raise _InvalidToolArguments(
                "sketch reference conversion requires exactly operation_id, ownership_id, binding_epoch, "
                "revision_id, sketch_id, object_ids, and target_state"
            )
        object_ids = arguments["object_ids"]
        if not isinstance(object_ids, list) or not 1 <= len(object_ids) <= 256:
            raise _InvalidToolArguments("object_ids must contain 1 through 256 explicit curve or dimension IDs")
        checked_object_ids = [
            cls._validated_bounded_nonempty_string(value, f"object_ids[{index}]", 4096)
            for index, value in enumerate(object_ids)
        ]
        if len(set(checked_object_ids)) != len(checked_object_ids):
            raise _InvalidToolArguments("object_ids must be unique")
        target_state = cls._validated_nonempty_string(arguments["target_state"], "target_state")
        if target_state not in {"reference", "active"}:
            raise _InvalidToolArguments("target_state must be reference or active")
        return {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_nonempty_string(arguments["revision_id"], "revision_id"),
            "sketch_id": cls._validated_bounded_nonempty_string(arguments["sketch_id"], "sketch_id", 4096),
            "object_ids": checked_object_ids,
            "target_state": target_state,
        }

    @classmethod
    def _validate_prepare_extrude(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        mode = arguments.get("mode")
        direction = arguments.get("direction")
        extent = arguments.get("extent")
        profile_output = arguments.get("profile_output", "solid")
        if not isinstance(mode, str) or mode not in {"create", "unite", "subtract"}:
            raise _InvalidToolArguments("mode must be create, unite, or subtract")
        if not isinstance(direction, str) or direction not in {"positive", "negative"}:
            raise _InvalidToolArguments("direction must be positive or negative")
        if not isinstance(extent, str) or extent not in {"finite", "through_all"}:
            raise _InvalidToolArguments("extent must be finite or through_all")
        if not isinstance(profile_output, str) or profile_output not in {"solid", "sheet"}:
            raise _InvalidToolArguments("profile_output must be solid or sheet")
        if mode == "create" and extent != "finite":
            raise _InvalidToolArguments("create extrusion supports only finite extent")
        if profile_output == "sheet" and (mode != "create" or extent != "finite"):
            raise _InvalidToolArguments("sheet output is supported only for finite create extrusion")

        base_fields = {
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
            "mode", "direction", "extent",
        }
        allowed_fields = set(base_fields)
        if "profile_output" in arguments:
            allowed_fields.add("profile_output")
        has_depth = "depth_mm" in arguments
        has_start = "start_offset_mm" in arguments
        has_end = "end_offset_mm" in arguments
        if has_depth:
            allowed_fields.add("depth_mm")
        if has_start:
            allowed_fields.add("start_offset_mm")
        if has_end:
            allowed_fields.add("end_offset_mm")
        if "draft_angle_deg" in arguments:
            allowed_fields.add("draft_angle_deg")
        if "offset_start_mm" in arguments:
            allowed_fields.add("offset_start_mm")
        if "offset_end_mm" in arguments:
            allowed_fields.add("offset_end_mm")
        if "curve_ids" in arguments:
            allowed_fields.add("curve_ids")
        if mode != "create":
            allowed_fields.add("target_body_id")
        if "feature_name" in arguments:
            allowed_fields.add("feature_name")
        feature_name = _optional_feature_name(arguments)
        if not base_fields.issubset(arguments) or not set(arguments).issubset(allowed_fields):
            raise _InvalidToolArguments("nx_prepare_extrude received missing or unsupported fields")
        if mode != "create" and "target_body_id" not in arguments:
            raise _InvalidToolArguments("target_body_id is required for unite and subtract")
        if mode == "create" and "target_body_id" in arguments:
            raise _InvalidToolArguments("target_body_id is not allowed for create")

        if extent == "finite":
            if has_depth and (has_start or has_end):
                raise _InvalidToolArguments("depth_mm cannot be combined with start_offset_mm or end_offset_mm")
            if has_depth:
                start_mm = 0
                end_mm = cls._validated_positive_number(arguments["depth_mm"], "depth_mm")
            elif has_start and has_end:
                start_mm = cls._validated_finite_number(arguments["start_offset_mm"], "start_offset_mm")
                end_mm = cls._validated_finite_number(arguments["end_offset_mm"], "end_offset_mm")
                span_mm = end_mm - start_mm
                if not math.isfinite(span_mm) or span_mm <= 0:
                    raise _InvalidToolArguments("end_offset_mm must be greater than start_offset_mm with a finite span")
            else:
                raise _InvalidToolArguments("finite extent requires depth_mm or both start_offset_mm and end_offset_mm")
        else:
            if has_depth or has_end:
                raise _InvalidToolArguments("through_all extent does not accept depth_mm or end_offset_mm")
            if profile_output != "solid":
                raise _InvalidToolArguments("through_all extent supports solid output only")
            start_mm = (cls._validated_finite_number(arguments["start_offset_mm"], "start_offset_mm")
                        if has_start else 0)

        draft_angle_deg: int | float | None = None
        if "draft_angle_deg" in arguments:
            draft_angle_deg = cls._validated_finite_number(arguments["draft_angle_deg"], "draft_angle_deg")
            if not -90 < draft_angle_deg < 90:
                raise _InvalidToolArguments("draft_angle_deg must be strictly between -90 and 90 degrees")

        offset_start_mm: int | float | None = None
        offset_end_mm: int | float | None = None
        if "offset_start_mm" in arguments:
            offset_start_mm = cls._validated_finite_number(arguments["offset_start_mm"], "offset_start_mm")
        if "offset_end_mm" in arguments:
            offset_end_mm = cls._validated_finite_number(arguments["offset_end_mm"], "offset_end_mm")
        if offset_start_mm is not None and offset_end_mm is not None:
            offset_span = offset_end_mm - offset_start_mm
            if not math.isfinite(offset_span) or abs(offset_span) <= 1e-6:
                raise _InvalidToolArguments("offset_start_mm and offset_end_mm must differ by more than 1e-6 mm")

        curve_ids: list[str] | None = None
        if "curve_ids" in arguments:
            raw_curve_ids = arguments["curve_ids"]
            if not isinstance(raw_curve_ids, list) or not 1 <= len(raw_curve_ids) <= 256:
                raise _InvalidToolArguments("curve_ids must contain 1 through 256 unique curve IDs")
            curve_ids = [
                cls._validated_bounded_nonempty_string(value, f"curve_ids[{index}]", 4096)
                for index, value in enumerate(raw_curve_ids)
            ]
            if len(set(curve_ids)) != len(curve_ids):
                raise _InvalidToolArguments("curve_ids must be unique")

        request: dict[str, Any] = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_nonempty_string(arguments["revision_id"], "revision_id"),
            "sketch_id": cls._validated_nonempty_string(arguments["sketch_id"], "sketch_id"),
            "mode": mode,
            "direction": direction,
            "extent": extent,
            "profile_output": profile_output,
            "start_offset_mm": start_mm,
        }
        if extent == "finite":
            request["end_offset_mm"] = end_mm
        if draft_angle_deg is not None:
            request["draft_angle_deg"] = draft_angle_deg
        if offset_start_mm is not None:
            request["offset_start_mm"] = offset_start_mm
        if offset_end_mm is not None:
            request["offset_end_mm"] = offset_end_mm
        if curve_ids is not None:
            request["curve_ids"] = curve_ids
        if mode != "create":
            request["target_body_id"] = cls._validated_nonempty_string(arguments["target_body_id"], "target_body_id")
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_sweep(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        required = {"operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id",
                    "path_curve_ids", "profile_output", "orientation_mode", "twist_angle_deg"}
        allowed = required | {"mode", "target_body_id", "feature_name"}
        if not required.issubset(arguments) or not set(arguments).issubset(allowed):
            raise _InvalidToolArguments("nx_prepare_sweep received missing or unsupported fields")
        mode = arguments.get("mode", "create")
        if not isinstance(mode, str) or mode not in {"create", "unite", "subtract", "intersect"}:
            raise _InvalidToolArguments("mode must be create, unite, subtract, or intersect")
        raw = arguments["path_curve_ids"]
        if not isinstance(raw, list) or not 1 <= len(raw) <= 64:
            raise _InvalidToolArguments("path_curve_ids must contain 1 to 64 curve IDs")
        ids = [cls._validated_bounded_nonempty_string(value, f"path_curve_ids[{index}]", 4096)
               for index, value in enumerate(raw)]
        if len(set(ids)) != len(ids):
            raise _InvalidToolArguments("path_curve_ids must be unique")
        profile = arguments["profile_output"]
        if not isinstance(profile, str) or profile not in {"solid", "sheet"}:
            raise _InvalidToolArguments("profile_output must be solid or sheet")
        if profile == "sheet" and mode != "create":
            raise _InvalidToolArguments("sheet output is supported only for create sweep operations")
        if mode == "create" and "target_body_id" in arguments:
            raise _InvalidToolArguments("target_body_id is not allowed for create mode")
        if mode != "create" and "target_body_id" not in arguments:
            raise _InvalidToolArguments("target_body_id is required for unite, subtract, and intersect")
        orientation = arguments["orientation_mode"]
        if not isinstance(orientation, str) or orientation not in {"transport", "linear_twist"}:
            raise _InvalidToolArguments("orientation_mode must be transport or linear_twist")
        twist = cls._validated_finite_number(arguments["twist_angle_deg"], "twist_angle_deg")
        if not -3600 <= twist <= 3600:
            raise _InvalidToolArguments("twist_angle_deg must be in [-3600, 3600]")
        if orientation == "transport" and twist != 0:
            raise _InvalidToolArguments("transport orientation requires twist_angle_deg to be zero")
        request: dict[str, Any] = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_bounded_nonempty_string(arguments["ownership_id"], "ownership_id", 128),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_bounded_nonempty_string(arguments["revision_id"], "revision_id", 128),
            "sketch_id": cls._validated_bounded_nonempty_string(arguments["sketch_id"], "sketch_id", 4096),
            "path_curve_ids": ids, "profile_output": profile, "orientation_mode": orientation,
            "twist_angle_deg": twist,
        }
        if "mode" in arguments:
            request["mode"] = mode
        if mode != "create":
            request["target_body_id"] = cls._validated_bounded_nonempty_string(
                arguments["target_body_id"], "target_body_id", 4096,
            )
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_revolve(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        required = {
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "sketch_id", "mode",
            "axis_point_mm", "axis_direction", "start_angle_deg", "end_angle_deg",
        }
        allowed = set(required) | {"profile_output", "target_body_id", "curve_ids", "feature_name"}
        if not required.issubset(arguments) or not set(arguments).issubset(allowed):
            raise _InvalidToolArguments("nx_prepare_revolve received missing or unsupported fields")

        mode = arguments["mode"]
        if not isinstance(mode, str) or mode not in {"create", "unite", "subtract"}:
            raise _InvalidToolArguments("mode must be create, unite, or subtract")
        profile_output = arguments.get("profile_output", "solid")
        if not isinstance(profile_output, str) or profile_output not in {"solid", "sheet"}:
            raise _InvalidToolArguments("profile_output must be solid or sheet")
        if profile_output == "sheet" and mode != "create":
            raise _InvalidToolArguments("sheet output is supported only for create revolve operations")
        if mode == "create" and "target_body_id" in arguments:
            raise _InvalidToolArguments("target_body_id is not allowed for create mode")
        if mode != "create" and "target_body_id" not in arguments:
            raise _InvalidToolArguments("target_body_id is required for unite and subtract")

        curve_ids: list[str] | None = None
        if "curve_ids" in arguments:
            raw_curve_ids = arguments["curve_ids"]
            if not isinstance(raw_curve_ids, list) or not 1 <= len(raw_curve_ids) <= 256:
                raise _InvalidToolArguments("curve_ids must contain 1 through 256 unique curve IDs")
            curve_ids = [
                cls._validated_bounded_nonempty_string(value, f"curve_ids[{index}]", 4096)
                for index, value in enumerate(raw_curve_ids)
            ]
            if len(set(curve_ids)) != len(curve_ids):
                raise _InvalidToolArguments("curve_ids must be unique")

        raw_point = arguments["axis_point_mm"]
        if not isinstance(raw_point, list) or len(raw_point) != 3:
            raise _InvalidToolArguments("axis_point_mm must contain exactly 3 finite coordinates")
        point = [cls._validated_finite_number(value, f"axis_point_mm[{index}]") for index, value in enumerate(raw_point)]
        if any(abs(value) > 1_000_000 for value in point):
            raise _InvalidToolArguments("axis_point_mm coordinates must be within ±1000000 mm")

        raw_direction = arguments["axis_direction"]
        if not isinstance(raw_direction, list) or len(raw_direction) != 3:
            raise _InvalidToolArguments("axis_direction must contain exactly 3 finite numbers")
        vector = [cls._validated_finite_number(value, f"axis_direction[{index}]") for index, value in enumerate(raw_direction)]
        scale = max(abs(value) for value in vector)
        if scale == 0:
            raise _InvalidToolArguments("axis_direction must be nonzero")
        scaled = [value / scale for value in vector]
        length = math.sqrt(sum(value * value for value in scaled))
        if not math.isfinite(length) or length <= 0:
            raise _InvalidToolArguments("axis_direction must be a finite nonzero world vector")
        direction = [value / length for value in scaled]

        start = cls._validated_finite_number(arguments["start_angle_deg"], "start_angle_deg")
        end = cls._validated_finite_number(arguments["end_angle_deg"], "end_angle_deg")
        if not -360 <= start <= 360 or not -360 <= end <= 360:
            raise _InvalidToolArguments("start_angle_deg and end_angle_deg must be in [-360, 360]")
        span = end - start
        if not math.isfinite(span) or abs(span) <= 1e-9 or abs(span) > 360:
            raise _InvalidToolArguments("signed angle span must satisfy 1e-9 < |end_angle_deg - start_angle_deg| <= 360 degrees")

        request: dict[str, Any] = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_nonempty_string(arguments["revision_id"], "revision_id"),
            "sketch_id": cls._validated_bounded_nonempty_string(arguments["sketch_id"], "sketch_id", 4096),
            "mode": mode,
            "profile_output": profile_output,
            "axis_point_mm": point,
            "axis_direction": direction,
            "start_angle_deg": start,
            "end_angle_deg": end,
        }
        if curve_ids is not None:
            request["curve_ids"] = curve_ids
        if mode != "create":
            request["target_body_id"] = cls._validated_bounded_nonempty_string(
                arguments["target_body_id"], "target_body_id", 4096,
            )
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_spatial_curve(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        kind, mode = arguments.get("curve_type"), arguments.get("definition_mode")
        common = {"operation_id", "ownership_id", "binding_epoch", "revision_id", "curve_type"}
        if kind == "line":
            required_fields = {"start_mm", "end_mm"}
            optional_fields: set[str] = set()
        elif kind == "arc" and mode == "three_points":
            required_fields = {"definition_mode", "start_mm", "through_mm", "end_mm"}
            optional_fields = set()
        elif kind == "arc" and mode == "center":
            required_fields = {"definition_mode", "center_mm", "normal", "x_axis", "radius_mm", "start_angle_deg", "end_angle_deg"}
            optional_fields = set()
        elif kind == "circle":
            required_fields = {"center_mm", "normal", "radius_mm"}
            optional_fields = {"x_axis"}
        elif kind == "spline":
            required_fields = {"points_mm"}
            optional_fields = {"degree"}
        elif kind == "helix":
            required_fields = {"center_mm", "normal", "radius_mm", "pitch_mm", "turns"}
            optional_fields = {"x_axis", "handedness"}
        else:
            raise _InvalidToolArguments("unsupported spatial curve type or definition mode")

        provided = set(arguments) - {"feature_name"}
        if not (common | required_fields) <= provided <= (common | required_fields | optional_fields):
            raise _InvalidToolArguments("spatial curve received missing, conflicting or unsupported fields")

        request: dict[str, Any] = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_bounded_nonempty_string(arguments["ownership_id"], "ownership_id", 128),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_bounded_nonempty_string(arguments["revision_id"], "revision_id", 128),
            "curve_type": kind,
        }
        if "definition_mode" in required_fields:
            request["definition_mode"] = mode

        for key in required_fields & {"start_mm", "through_mm", "end_mm", "center_mm"}:
            coord = cls._validated_number_array(arguments[key], 3, key)
            if any(abs(v) > 1e9 for v in coord):
                raise _InvalidToolArguments("coordinates must be within +/-1e9 mm")
            request[key] = coord

        if "normal" in required_fields:
            n_raw = cls._validated_number_array(arguments["normal"], 3, "normal")
            n_max = max(abs(v) for v in n_raw)
            if n_max == 0.0:
                raise _InvalidToolArguments("normal must be a nonzero vector with norm > 1e-9")
            n_scaled = [v / n_max for v in n_raw]
            n_scaled_norm = math.sqrt(sum(v * v for v in n_scaled))
            n_norm = n_max * n_scaled_norm
            if math.isnan(n_norm) or not n_norm > 1e-9:
                raise _InvalidToolArguments("normal must be a nonzero vector with norm > 1e-9")
            normal = n_raw if math.isfinite(n_norm) and abs(n_norm - 1.0) <= 1e-12 else [v / n_scaled_norm for v in n_scaled]
            request["normal"] = normal

            x_present = "x_axis" in arguments and arguments["x_axis"] is not None
            if "x_axis" in required_fields or x_present:
                x_raw = cls._validated_number_array(arguments["x_axis"], 3, "x_axis")
                x_max = max(abs(v) for v in x_raw)
                if x_max == 0.0:
                    raise _InvalidToolArguments("x_axis must be a nonzero vector with norm > 1e-9")
                x_scaled = [v / x_max for v in x_raw]
                x_scaled_norm = math.sqrt(sum(v * v for v in x_scaled))
                x_norm = x_max * x_scaled_norm
                if math.isnan(x_norm) or not x_norm > 1e-9:
                    raise _InvalidToolArguments("x_axis must be a nonzero vector with norm > 1e-9")
                n_dot_n = sum(v * v for v in normal)
                scaled_dot = sum(a * b for a, b in zip(x_scaled, normal))
                coeff = scaled_dot / n_dot_n
                xp = [a - coeff * b for a, b in zip(x_scaled, normal)]
                xp_norm = math.sqrt(sum(v * v for v in xp))
                if math.isnan(xp_norm) or not xp_norm > 1e-9 * x_scaled_norm:
                    raise _InvalidToolArguments("x_axis must not be collinear with normal")
                raw_dot = x_max * scaled_dot
                if math.isfinite(x_norm) and math.isfinite(raw_dot) and abs(x_norm - 1.0) <= 1e-12 and abs(raw_dot) <= 1e-12:
                    request["x_axis"] = x_raw
                else:
                    re_coeff = sum(a * b for a, b in zip(xp, normal)) / n_dot_n
                    xp = [a - re_coeff * b for a, b in zip(xp, normal)]
                    xp_norm = math.sqrt(sum(v * v for v in xp))
                    if math.isnan(xp_norm) or not xp_norm > 1e-9 * x_scaled_norm:
                        raise _InvalidToolArguments("x_axis must not be collinear with normal")
                    request["x_axis"] = [v / xp_norm for v in xp]

        if "radius_mm" in required_fields:
            radius = cls._validated_finite_number(arguments["radius_mm"], "radius_mm")
            if not 1e-6 < radius <= 1e9:
                raise _InvalidToolArguments("radius_mm must be greater than 1e-6 and at most 1e9 mm")
            request["radius_mm"] = radius

        if "start_angle_deg" in required_fields:
            start = cls._validated_finite_number(arguments["start_angle_deg"], "start_angle_deg")
            end = cls._validated_finite_number(arguments["end_angle_deg"], "end_angle_deg")
            if abs(start) > 1e9 or abs(end) > 1e9 or not 1e-7 < abs(end - start) < 360:
                raise _InvalidToolArguments("angles must be within +/-1e9 degrees and sweep magnitude greater than 1e-7 and less than 360 degrees")
            request["start_angle_deg"] = start
            request["end_angle_deg"] = end

        if "start_mm" in required_fields:
            p, q = request["start_mm"], request["end_mm"]
            if math.dist(p, q) <= 1e-6:
                raise _InvalidToolArguments("curve endpoints must be more than 1e-6 mm apart")
            if "through_mm" in required_fields:
                m = request["through_mm"]
                a = [m[i] - p[i] for i in range(3)]
                b = [q[i] - p[i] for i in range(3)]
                cross = [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]]
                if math.dist(m, p) <= 1e-6 or math.dist(m, q) <= 1e-6 or math.hypot(*cross) <= 1e-8 * math.hypot(*a) * math.hypot(*b):
                    raise _InvalidToolArguments("three points must be distinct and not nearly collinear")

        if kind == "spline":
            raw_points = arguments["points_mm"]
            if not isinstance(raw_points, list) or not 2 <= len(raw_points) <= 256:
                raise _InvalidToolArguments("points_mm must contain between 2 and 256 3D points")
            points: list[list[int | float]] = []
            for idx, pt in enumerate(raw_points):
                coord = cls._validated_number_array(pt, 3, f"points_mm[{idx}]")
                if any(abs(v) > 1e9 for v in coord):
                    raise _InvalidToolArguments("coordinates must be within +/-1e9 mm")
                if points and math.dist(points[-1], coord) <= 1e-6:
                    raise _InvalidToolArguments("consecutive spline points must be more than 1e-6 mm apart")
                points.append(coord)
            request["points_mm"] = points
            if "degree" in arguments and arguments["degree"] is not None:
                deg = arguments["degree"]
                max_deg = min(5, len(points) - 1)
                if isinstance(deg, bool) or not isinstance(deg, int) or not 1 <= deg <= max_deg:
                    raise _InvalidToolArguments(f"degree must be an integer in [1, {max_deg}]")
                request["degree"] = deg

        if kind == "helix":
            pitch = cls._validated_finite_number(arguments["pitch_mm"], "pitch_mm")
            if not 1e-6 < pitch <= 1e9:
                raise _InvalidToolArguments("pitch_mm must be greater than 1e-6 and at most 1e9 mm")
            turns = cls._validated_finite_number(arguments["turns"], "turns")
            if not 0 < turns <= 200:
                raise _InvalidToolArguments("turns must be greater than 0 and at most 200")
            total_height = pitch * turns
            if not math.isfinite(total_height) or total_height > 1e9:
                raise _InvalidToolArguments("pitch_mm * turns must not exceed 1e9 mm")
            request["pitch_mm"] = pitch
            request["turns"] = turns
            if "handedness" in arguments and arguments["handedness"] is not None:
                handedness = arguments["handedness"]
                if not isinstance(handedness, str) or handedness not in {"right", "left"}:
                    raise _InvalidToolArguments("handedness must be right or left")
                request["handedness"] = handedness

        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_feature_mirror(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        common = {"operation_id", "ownership_id", "binding_epoch", "revision_id", "seed_feature_id"}
        fields = set(arguments) - {"feature_name"}
        if fields not in (common | {"plane_origin_mm", "plane_normal"}, common | {"datum_plane_id"}):
            raise _InvalidToolArguments("nx_prepare_feature_mirror received missing, conflicting or unsupported fields")
        request = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_bounded_nonempty_string(arguments["ownership_id"], "ownership_id", 128),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_bounded_nonempty_string(arguments["revision_id"], "revision_id", 128),
            "seed_feature_id": cls._validated_bounded_nonempty_string(arguments["seed_feature_id"], "seed_feature_id", 4096),
        }
        if "datum_plane_id" in fields:
            request["datum_plane_id"] = cls._validated_bounded_nonempty_string(arguments["datum_plane_id"], "datum_plane_id", 4096)
        else:
            request["plane_origin_mm"] = cls._validated_number_array(arguments["plane_origin_mm"], 3, "plane_origin_mm")
            normal = cls._validated_number_array(arguments["plane_normal"], 3, "plane_normal")
            if abs(math.hypot(*normal) - 1.0) > 1e-9:
                raise _InvalidToolArguments("plane_normal must be a unit vector within 1e-9")
            request["plane_normal"] = normal
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_feature_pattern(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        mode = arguments.get("mode")
        mode_fields = {
            "linear": {"direction1", "pitch1_mm"},
            "rectangular": {"direction1", "pitch1_mm", "direction2", "pitch2_mm", "count2"},
            "circular": {"axis_origin_mm", "axis_direction", "angle_deg"},
        }
        if not isinstance(mode, str) or mode not in mode_fields:
            raise _InvalidToolArguments("unsupported feature pattern mode")
        common = {"operation_id", "ownership_id", "binding_epoch", "revision_id", "seed_feature_id", "mode", "count1"}
        if set(arguments) - {"feature_name"} != common | mode_fields[mode]:
            raise _InvalidToolArguments("nx_prepare_feature_pattern received missing or unsupported fields")

        def count(field: str) -> int:
            value = arguments[field]
            if isinstance(value, bool) or not isinstance(value, int) or not 2 <= value <= 32:
                raise _InvalidToolArguments(f"{field} must be an integer from 2 through 32")
            return value

        def vector(field: str, unit: bool = False) -> list[int | float]:
            value = arguments[field]
            if not isinstance(value, list) or len(value) != 3:
                raise _InvalidToolArguments(f"{field} must contain exactly 3 finite numbers")
            result = [cls._validated_finite_number(item, f"{field}[{i}]") for i, item in enumerate(value)]
            if unit and abs(math.hypot(*result) - 1.0) > 1e-9:
                raise _InvalidToolArguments(f"{field} must be a unit vector within 1e-9")
            return result

        request = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_bounded_nonempty_string(arguments["ownership_id"], "ownership_id", 128),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_bounded_nonempty_string(arguments["revision_id"], "revision_id", 128),
            "seed_feature_id": cls._validated_bounded_nonempty_string(arguments["seed_feature_id"], "seed_feature_id", 4096),
            "mode": mode, "count1": count("count1"),
        }
        if mode in ("linear", "rectangular"):
            request["direction1"] = vector("direction1", unit=True)
            request["pitch1_mm"] = cls._validated_positive_number(arguments["pitch1_mm"], "pitch1_mm")
        if mode == "rectangular":
            request["direction2"] = vector("direction2", unit=True)
            request["pitch2_mm"] = cls._validated_positive_number(arguments["pitch2_mm"], "pitch2_mm")
            request["count2"] = count("count2")
            if request["count1"] * request["count2"] > 32:
                raise _InvalidToolArguments("rectangular count product must be at most 32")
            if abs(sum(a * b for a, b in zip(request["direction1"], request["direction2"]))) > 1e-9:
                raise _InvalidToolArguments("rectangular directions must be orthogonal within 1e-9")
        elif mode == "circular":
            request["axis_origin_mm"] = vector("axis_origin_mm")
            request["axis_direction"] = vector("axis_direction", unit=True)
            angle = cls._validated_finite_number(arguments["angle_deg"], "angle_deg")
            if angle == 0 or abs(angle) * (request["count1"] - 1) >= 360:
                raise _InvalidToolArguments("angle_deg must be nonzero with total span strictly less than 360 degrees")
            request["angle_deg"] = angle
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_chamfer(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        mode = arguments.get("mode")
        fields = {"operation_id", "ownership_id", "binding_epoch", "revision_id", "target_body_id",
                  "edge_ids", "mode", "distance_mm"}
        if mode == "two_distances":
            fields.add("second_distance_mm")
        elif mode == "distance_angle":
            fields.add("angle_deg")
        elif mode != "equal_distance":
            raise _InvalidToolArguments("unsupported chamfer mode")
        if set(arguments) - {"feature_name", "reference_axis"} != fields:
            raise _InvalidToolArguments("nx_prepare_chamfer received missing or unsupported fields")
        raw = arguments["edge_ids"]
        if not isinstance(raw, list) or not 1 <= len(raw) <= 32:
            raise _InvalidToolArguments("edge_ids must contain 1 to 32 IDs")
        ids = [cls._validated_bounded_nonempty_string(value, "edge_ids", 4096) for value in raw]
        if len(set(ids)) != len(ids):
            raise _InvalidToolArguments("edge_ids must be unique")
        axis = None
        if "reference_axis" in arguments and arguments["reference_axis"] is not None:
            axis = arguments["reference_axis"]
            if not isinstance(axis, str) or axis not in ("x", "y", "z"):
                raise _InvalidToolArguments("reference_axis must be x, y or z")
        request = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_bounded_nonempty_string(arguments["ownership_id"], "ownership_id", 128),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_bounded_nonempty_string(arguments["revision_id"], "revision_id", 128),
            "target_body_id": cls._validated_bounded_nonempty_string(arguments["target_body_id"], "target_body_id", 4096),
            "edge_ids": ids,
            "mode": mode,
            "distance_mm": cls._validated_positive_number(arguments["distance_mm"], "distance_mm"),
        }
        if axis is not None:
            request["reference_axis"] = axis
        if mode == "two_distances":
            request["second_distance_mm"] = cls._validated_positive_number(arguments["second_distance_mm"], "second_distance_mm")
        elif mode == "distance_angle":
            angle = cls._validated_positive_number(arguments["angle_deg"], "angle_deg")
            if angle >= 90:
                raise _InvalidToolArguments("angle_deg must be strictly less than 90")
            request["angle_deg"] = angle
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_edge_blend(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        fields = {"operation_id", "ownership_id", "binding_epoch", "revision_id",
                  "target_body_id", "edge_ids", "radius_mm"}
        if set(arguments) - {"feature_name"} != fields:
            raise _InvalidToolArguments("nx_prepare_edge_blend received missing or unsupported fields")
        raw = arguments["edge_ids"]
        if not isinstance(raw, list) or not 1 <= len(raw) <= 32:
            raise _InvalidToolArguments("edge_ids must contain 1 to 32 IDs")
        ids = [cls._validated_bounded_nonempty_string(value, "edge_ids", 4096) for value in raw]
        if len(set(ids)) != len(ids):
            raise _InvalidToolArguments("edge_ids must be unique")
        request = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_bounded_nonempty_string(arguments["ownership_id"], "ownership_id", 128),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_bounded_nonempty_string(arguments["revision_id"], "revision_id", 128),
            "target_body_id": cls._validated_bounded_nonempty_string(arguments["target_body_id"], "target_body_id", 4096),
            "edge_ids": ids,
            "radius_mm": cls._validated_positive_number(arguments["radius_mm"], "radius_mm"),
        }
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_v3_composition(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        if set(arguments) != {"operation_id", "ownership_id", "binding_epoch", "revision_id", "steps"}:
            raise _InvalidToolArguments("nx_prepare_v3_composition received missing or unsupported fields")
        steps = arguments["steps"]
        if not isinstance(steps, list) or not 1 <= len(steps) <= 512:
            raise _InvalidToolArguments("steps must contain 1 to 512 operations")
        ids = []
        normalized_steps = []
        for step in steps:
            if not isinstance(step, dict) or not isinstance(step.get("kind"), str) or step["kind"] not in {"extrude", "revolve", "prism", "boolean", "expression"}:
                raise _InvalidToolArguments("invalid composition step")
            ids.append(cls._validated_bounded_nonempty_string(step.get("id"), "step id", 128))
            if step["kind"] in {"extrude", "revolve", "prism", "boolean"} and "feature_name" in step:
                normalized_step = dict(step)
                feature_name = _optional_feature_name(normalized_step)
                if feature_name is None:
                    normalized_step.pop("feature_name", None)
                else:
                    normalized_step["feature_name"] = feature_name
                normalized_steps.append(normalized_step)
            else:
                normalized_steps.append(step)
        if len(set(ids)) != len(ids):
            raise _InvalidToolArguments("composition step IDs must be unique")
        request = {"operation_id": cls._validated_operation_id(arguments["operation_id"]),
                   "ownership_id": cls._validated_bounded_nonempty_string(arguments["ownership_id"], "ownership_id", 128),
                   "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
                   "revision_id": cls._validated_bounded_nonempty_string(arguments["revision_id"], "revision_id", 128),
                   "steps": normalized_steps}
        try:
            encoded = json.dumps(request, ensure_ascii=False, allow_nan=False, separators=(",", ":")).encode("utf-8")
        except (TypeError, ValueError, OverflowError, UnicodeError) as exc:
            raise _InvalidToolArguments("composition steps must contain finite JSON values") from exc
        if len(encoded) > 262_144:
            raise _InvalidToolArguments("composition request exceeds 262144 bytes")
        return request

    @classmethod
    def _validate_prepare_boolean(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        fields = {"operation_id", "ownership_id", "binding_epoch", "revision_id", "operation", "target_body_id", "tool_body_ids", "retain_tools"}
        if set(arguments) - {"feature_name"} != fields:
            raise _InvalidToolArguments("nx_prepare_boolean received missing or unsupported fields")
        operation = arguments["operation"]
        if not isinstance(operation, str) or operation not in {"unite", "subtract", "intersect"}:
            raise _InvalidToolArguments("operation must be unite, subtract or intersect")
        target = cls._validated_bounded_nonempty_string(arguments["target_body_id"], "target_body_id", 4096)
        raw = arguments["tool_body_ids"]
        if not isinstance(raw, list) or not 1 <= len(raw) <= 32:
            raise _InvalidToolArguments("tool_body_ids must contain 1 to 32 IDs")
        ids = [cls._validated_bounded_nonempty_string(value, "tool_body_ids", 4096) for value in raw]
        if len(set(ids)) != len(ids) or target in ids:
            raise _InvalidToolArguments("tool body IDs must be unique and distinct from target")
        if not isinstance(arguments["retain_tools"], bool):
            raise _InvalidToolArguments("retain_tools must be a boolean")
        request = {"operation_id": cls._validated_operation_id(arguments["operation_id"]),
                   "ownership_id": cls._validated_bounded_nonempty_string(arguments["ownership_id"], "ownership_id", 128),
                   "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
                   "revision_id": cls._validated_bounded_nonempty_string(arguments["revision_id"], "revision_id", 128),
                   "operation": operation, "target_body_id": target, "tool_body_ids": ids, "retain_tools": arguments["retain_tools"]}
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_hole(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        common = {"operation_id", "ownership_id", "binding_epoch", "revision_id", "target_body_id",
                  "position_mm", "direction", "kind", "depth_mode"}
        kind = arguments.get("kind")
        depth_mode = arguments.get("depth_mode")
        fields = {
            "simple": {"diameter_mm"},
            "counterbore": {"diameter_mm", "counterbore_diameter_mm", "counterbore_depth_mm"},
            "countersink": {"diameter_mm", "countersink_diameter_mm", "countersink_angle_deg"},
            "threaded": {"thread_standard", "thread_size", "radial_engage", "pitch_mm", "hand", "thread_depth_mm"},
        }
        if not isinstance(kind, str) or kind not in fields:
            raise _InvalidToolArguments("kind must be simple, counterbore, countersink, or threaded")
        if not isinstance(depth_mode, str) or depth_mode not in {"blind", "through"}:
            raise _InvalidToolArguments("depth_mode must be blind or through")
        expected = common | fields[kind] | ({"hole_depth_mm"} if depth_mode == "blind" else set())
        optional = {"feature_name"} | ({"tip_angle_deg"} if depth_mode == "blind" else set())
        if set(arguments) - optional != expected:
            raise _InvalidToolArguments("nx_prepare_hole received missing or unsupported fields for kind and depth_mode")

        vector = cls._validated_number_array(arguments["direction"], 3, "direction")
        scale = max(abs(value) for value in vector)
        if not scale:
            raise _InvalidToolArguments("direction must be nonzero")
        scaled = [value / scale for value in vector]
        length = math.sqrt(sum(value * value for value in scaled))
        request: dict[str, Any] = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_bounded_nonempty_string(arguments["ownership_id"], "ownership_id", 128),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_bounded_nonempty_string(arguments["revision_id"], "revision_id", 128),
            "target_body_id": cls._validated_bounded_nonempty_string(arguments["target_body_id"], "target_body_id", 4096),
            "position_mm": cls._validated_bounded_number_array(arguments["position_mm"], 3, "position_mm"),
            "direction": [value / length for value in scaled], "kind": kind, "depth_mode": depth_mode,
        }
        numeric = fields[kind] - {"thread_standard", "thread_size", "radial_engage", "hand"}
        if depth_mode == "blind":
            numeric = numeric | {"hole_depth_mm"}
        for field in numeric:
            request[field] = (cls._validated_positive_number(arguments[field], field)
                              if field == "countersink_angle_deg"
                              else cls._validated_bounded_positive_mm(arguments[field], field))
        if depth_mode == "blind" and "tip_angle_deg" in arguments and arguments["tip_angle_deg"] is not None:
            tip_angle = cls._validated_finite_number(arguments["tip_angle_deg"], "tip_angle_deg")
            if not 0 <= tip_angle < 180:
                raise _InvalidToolArguments("tip_angle_deg must be in [0, 180)")
            request["tip_angle_deg"] = tip_angle
        if kind == "threaded":
            for field in ("thread_standard", "thread_size", "radial_engage"):
                request[field] = cls._validated_bounded_nonempty_string(arguments[field], field, 128)
            hand = arguments["hand"]
            if not isinstance(hand, str) or hand not in {"right", "left"}:
                raise _InvalidToolArguments("hand must be right or left")
            request["hand"] = hand
            if depth_mode == "blind" and request["thread_depth_mm"] > request["hole_depth_mm"]:
                raise _InvalidToolArguments("thread_depth_mm must not exceed hole_depth_mm")
        elif kind == "counterbore":
            if request["counterbore_diameter_mm"] <= request["diameter_mm"]:
                raise _InvalidToolArguments("counterbore_diameter_mm must exceed diameter_mm")
            if depth_mode == "blind" and request["counterbore_depth_mm"] >= request["hole_depth_mm"]:
                raise _InvalidToolArguments("counterbore_depth_mm must be less than hole_depth_mm")
        elif kind == "countersink":
            if request["countersink_diameter_mm"] <= request["diameter_mm"]:
                raise _InvalidToolArguments("countersink_diameter_mm must exceed diameter_mm")
            angle = request["countersink_angle_deg"]
            if angle >= 180:
                raise _InvalidToolArguments("countersink_angle_deg must be less than 180")
            # atan2 compares cone depth without a division by a nearly-zero tangent.
            if depth_mode == "blind" and math.atan2(
                request["countersink_diameter_mm"] / 2 - request["diameter_mm"] / 2,
                request["hole_depth_mm"],
            ) >= math.radians(angle) / 2:
                raise _InvalidToolArguments("countersink depth must be less than hole_depth_mm")
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_thread(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        base = {
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "target_body_id",
            "axis_origin_mm", "start_mm", "length_mm", "handedness", "direction",
            "major_diameter_mm", "minor_diameter_mm", "pitch_mm",
        }
        keys = set(arguments) - {"feature_name"}
        has_axis = "axis" in keys
        has_axis_dir = "axis_direction" in keys
        if has_axis == has_axis_dir:
            raise _InvalidToolArguments("nx_prepare_thread requires exactly one of axis or axis_direction")
        expected = base | ({"axis"} if has_axis else {"axis_direction"})
        if keys != expected:
            raise _InvalidToolArguments("nx_prepare_thread requires exactly its documented fields")

        if has_axis:
            axis = arguments["axis"]
            if not isinstance(axis, str) or axis not in {"X", "Y", "Z"}:
                raise _InvalidToolArguments("axis must be X, Y, or Z")
            axis_direction = None
        else:
            axis = None
            vector = cls._validated_number_array(arguments["axis_direction"], 3, "axis_direction")
            scale = max(abs(value) for value in vector)
            if scale == 0:
                raise _InvalidToolArguments("axis_direction must be nonzero")
            scaled = [value / scale for value in vector]
            length_vec = math.sqrt(sum(value * value for value in scaled))
            if not math.isfinite(length_vec) or length_vec <= 0:
                raise _InvalidToolArguments("axis_direction must be a finite nonzero world vector")
            axis_direction = [0.0 if v == 0.0 else v for v in (value / length_vec for value in scaled)]

        handedness = arguments["handedness"]
        direction = arguments["direction"]
        if not isinstance(handedness, str) or handedness not in {"right", "left"}:
            raise _InvalidToolArguments("handedness must be right or left")
        if not isinstance(direction, str) or direction not in {"positive", "negative"}:
            raise _InvalidToolArguments("direction must be positive or negative")

        major_diameter = cls._validated_bounded_positive_mm(arguments["major_diameter_mm"], "major_diameter_mm")
        minor_diameter = cls._validated_bounded_positive_mm(arguments["minor_diameter_mm"], "minor_diameter_mm")
        pitch = cls._validated_bounded_positive_mm(arguments["pitch_mm"], "pitch_mm")
        if minor_diameter >= major_diameter:
            raise _InvalidToolArguments("minor_diameter_mm must be less than major_diameter_mm")
        length = cls._validated_bounded_positive_mm(arguments["length_mm"], "length_mm")
        if length > 500 * pitch:
            raise _InvalidToolArguments("length_mm / pitch_mm must not exceed 500")

        request: dict[str, Any] = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_bounded_nonempty_string(arguments["ownership_id"], "ownership_id", 128),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_bounded_nonempty_string(arguments["revision_id"], "revision_id", 128),
            "target_body_id": cls._validated_bounded_nonempty_string(arguments["target_body_id"], "target_body_id", 4096),
            "axis_origin_mm": cls._validated_bounded_number_array(arguments["axis_origin_mm"], 3, "axis_origin_mm"),
            "start_mm": cls._validated_bounded_finite_mm(arguments["start_mm"], "start_mm"),
            "length_mm": length,
            "handedness": handedness,
            "direction": direction,
            "major_diameter_mm": major_diameter,
            "minor_diameter_mm": minor_diameter,
            "pitch_mm": pitch,
        }
        if axis is not None:
            request["axis"] = axis
        else:
            request["axis_direction"] = axis_direction
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validate_prepare_helical_groove(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        feature_name = _optional_feature_name(arguments)
        base = {
            "operation_id", "ownership_id", "binding_epoch", "revision_id", "target_body_id",
            "axis_origin_mm", "start_mm", "length_mm", "handedness", "lead_mm",
            "root_diameter_mm", "reference_diameter_mm", "outer_diameter_mm", "space_width_mm",
            "flank_angle_deg", "phase_deg",
        }
        keys = set(arguments) - {"feature_name"}
        has_axis = "axis" in keys
        has_axis_dir = "axis_direction" in keys
        if has_axis == has_axis_dir:
            raise _InvalidToolArguments("nx_prepare_helical_groove requires exactly one of axis or axis_direction")
        expected = base | ({"axis"} if has_axis else {"axis_direction"})
        if keys != expected:
            raise _InvalidToolArguments("nx_prepare_helical_groove requires exactly its documented fields")

        if has_axis:
            axis = arguments["axis"]
            if not isinstance(axis, str) or axis not in {"X", "Y", "Z"}:
                raise _InvalidToolArguments("axis must be X, Y, or Z")
            axis_direction = None
        else:
            axis = None
            vector = cls._validated_number_array(arguments["axis_direction"], 3, "axis_direction")
            scale = max(abs(value) for value in vector)
            if scale == 0:
                raise _InvalidToolArguments("axis_direction must be nonzero")
            scaled = [value / scale for value in vector]
            length_vec = math.sqrt(sum(value * value for value in scaled))
            if not math.isfinite(length_vec) or length_vec <= 0:
                raise _InvalidToolArguments("axis_direction must be a finite nonzero world vector")
            axis_direction = [0.0 if v == 0.0 else v for v in (value / length_vec for value in scaled)]

        handedness = arguments["handedness"]
        if not isinstance(handedness, str) or handedness not in {"right", "left"}:
            raise _InvalidToolArguments("handedness must be right or left")

        lead = cls._validated_bounded_positive_mm(arguments["lead_mm"], "lead_mm")
        length = cls._validated_bounded_positive_mm(arguments["length_mm"], "length_mm")
        if length > 50 * lead:
            raise _InvalidToolArguments("length_mm / lead_mm must not exceed 50")
        root_diameter = cls._validated_bounded_positive_mm(arguments["root_diameter_mm"], "root_diameter_mm")
        reference_diameter = cls._validated_bounded_positive_mm(
            arguments["reference_diameter_mm"], "reference_diameter_mm",
        )
        outer_diameter = cls._validated_bounded_positive_mm(arguments["outer_diameter_mm"], "outer_diameter_mm")
        if not root_diameter < reference_diameter < outer_diameter:
            raise _InvalidToolArguments(
                "diameters must satisfy root_diameter_mm < reference_diameter_mm < outer_diameter_mm"
            )
        space_width = cls._validated_bounded_positive_mm(arguments["space_width_mm"], "space_width_mm")
        flank_angle = cls._validated_finite_number(arguments["flank_angle_deg"], "flank_angle_deg")
        if not 0 <= flank_angle < 45:
            raise _InvalidToolArguments("flank_angle_deg must be in [0, 45) degrees")
        phase = cls._validated_finite_number(arguments["phase_deg"], "phase_deg")
        if not -360 <= phase <= 360:
            raise _InvalidToolArguments("phase_deg must be between -360 and 360 degrees")

        half_width_at_reference = space_width / 2
        flank_slope = math.tan(math.radians(flank_angle))
        root_half_width = half_width_at_reference + (root_diameter - reference_diameter) / 2 * flank_slope
        outer_half_width = half_width_at_reference + (outer_diameter - reference_diameter) / 2 * flank_slope
        if not math.isfinite(root_half_width) or root_half_width <= 0:
            raise _InvalidToolArguments("groove half-width at the root diameter must be positive and finite")
        if not math.isfinite(outer_half_width) or 2 * outer_half_width >= lead:
            raise _InvalidToolArguments("groove width at outer_diameter_mm must be less than lead_mm")

        request: dict[str, Any] = {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_bounded_nonempty_string(arguments["ownership_id"], "ownership_id", 128),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "revision_id": cls._validated_bounded_nonempty_string(arguments["revision_id"], "revision_id", 128),
            "target_body_id": cls._validated_bounded_nonempty_string(arguments["target_body_id"], "target_body_id", 4096),
            "axis_origin_mm": cls._validated_bounded_number_array(arguments["axis_origin_mm"], 3, "axis_origin_mm"),
            "start_mm": cls._validated_bounded_finite_mm(arguments["start_mm"], "start_mm"),
            "length_mm": length,
            "handedness": handedness,
            "lead_mm": lead,
            "root_diameter_mm": root_diameter,
            "reference_diameter_mm": reference_diameter,
            "outer_diameter_mm": outer_diameter,
            "space_width_mm": space_width,
            "flank_angle_deg": flank_angle,
            "phase_deg": phase,
        }
        if axis is not None:
            request["axis"] = axis
        else:
            request["axis_direction"] = axis_direction
        if feature_name is not None:
            request["feature_name"] = feature_name
        return request

    @classmethod
    def _validated_reference_detail(cls, value: Any) -> dict[str, Any]:
        if not isinstance(value, dict) or set(value) != {"match_linear", "curve_tolerance", "surface_tolerance", "selectors"}:
            raise _InvalidToolArguments("detail requires exactly three tolerances and selectors")
        result = {key: cls._validated_positive_number(value[key], "detail." + key)
                  for key in ("match_linear", "curve_tolerance", "surface_tolerance")}
        selectors = value["selectors"]
        if not isinstance(selectors, list) or not 1 <= len(selectors) <= 2:
            raise _InvalidToolArguments("detail requires one or two selectors")
        normalized = []
        for selector in selectors:
            if not isinstance(selector, dict) or set(selector) != {"label", "uf_type", "surface_type", "bounding_box", "edge_count"}:
                raise _InvalidToolArguments("detail selector has missing or unsupported fields")
            label = cls._validated_bounded_nonempty_string(selector["label"], "label", 128)
            uf, surface, count = selector["uf_type"], selector["surface_type"], selector["edge_count"]
            if type(uf) is not int or (uf, surface) not in ((16, "Cylindrical"), (17, "Conical"), (18, "Spherical"), (19, "SurfaceOfRevolution"), (20, "Swept"), (22, "Planar")):
                raise _InvalidToolArguments("detail selector UF and surface type mismatch")
            if type(count) is not int or count < 0 or count > 2147483647:
                raise _InvalidToolArguments("detail edge_count must be a nonnegative 32-bit integer")
            box = cls._validated_number_array(selector["bounding_box"], 6, "detail bounding_box")
            if any(box[i] > box[i + 3] for i in range(3)):
                raise _InvalidToolArguments("detail bounding_box minimum exceeds maximum")
            normalized.append({"label": label, "uf_type": uf, "surface_type": surface,
                               "bounding_box": box, "edge_count": count})
        if len(normalized) == 2:
            a, b = normalized
            if (a["label"] == b["label"] or
                    all(a[key] == b[key] for key in ("uf_type", "surface_type", "bounding_box", "edge_count"))):
                raise _InvalidToolArguments("detail selectors require distinct labels and distinct semantic descriptors")
        result["selectors"] = normalized
        return result

    @classmethod
    def _validated_geometry_id(cls, value: Any) -> str:
        geometry_id = cls._validated_nonempty_string(value, "geometry id")
        if len(geometry_id) > 128:
            raise _InvalidToolArguments("geometry id must be at most 128 characters")
        return geometry_id

    @classmethod
    def _validated_number_array(cls, value: Any, length: int, field: str) -> list[int | float]:
        if not isinstance(value, list) or len(value) != length:
            raise _InvalidToolArguments(f"{field} must be an array of exactly {length} finite numbers")
        return [cls._validated_finite_number(item, field) for item in value]

    @classmethod
    def _validated_bounded_number_array(cls, value: Any, length: int, field: str) -> list[int | float]:
        if not isinstance(value, list) or len(value) != length:
            raise _InvalidToolArguments(f"{field} must be an array of exactly {length} bounded finite numbers")
        return [cls._validated_bounded_finite_mm(item, field) for item in value]

    @classmethod
    def _validated_bounded_finite_mm(cls, value: Any, field: str) -> int | float:
        number = cls._validated_finite_number(value, field)
        if abs(number) > 1_000_000:
            raise _InvalidToolArguments(f"{field} absolute value must not exceed 1000000 mm")
        return number

    @classmethod
    def _validated_bounded_positive_mm(cls, value: Any, field: str) -> int | float:
        number = cls._validated_positive_number(value, field)
        if number > 1_000_000:
            raise _InvalidToolArguments(f"{field} must not exceed 1000000 mm")
        return number

    @classmethod
    def _validated_positive_number(cls, value: Any, field: str) -> int | float:
        number = cls._validated_finite_number(value, field)
        if number <= 0:
            raise _InvalidToolArguments(f"{field} must be a positive finite number")
        return number

    @staticmethod
    def _validated_finite_number(value: Any, field: str) -> int | float:
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            raise _InvalidToolArguments(f"{field} must be a finite JSON number")
        try:
            finite = math.isfinite(value)
        except (OverflowError, TypeError, ValueError):
            finite = False
        if not finite:
            raise _InvalidToolArguments(f"{field} must be a finite JSON number")
        return value

    @staticmethod
    def _validate_arc_angles(start_angle_deg: float, sweep_deg: float, field: str) -> None:
        if not 0.0 <= start_angle_deg < 360.0:
            raise _InvalidToolArguments(f"{field} start_angle_deg must be in [0, 360)")
        if abs(sweep_deg) <= 1e-9 or abs(sweep_deg) >= 360.0:
            raise _InvalidToolArguments(f"{field} sweep_deg must be nonzero and have magnitude less than 360 degrees")

    @classmethod
    def _validate_operation_execute(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        return {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "plan_id": cls._validated_nonempty_string(arguments["plan_id"], "plan_id"),
        }

    @classmethod
    def _validate_operation_verify(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        return {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "execute_operation_id": cls._validated_operation_id(arguments["execute_operation_id"]),
        }

    @classmethod
    def _validate_save_copy(cls, arguments: dict[str, Any]) -> dict[str, Any]:
        reopen = arguments.get("reopen", True)
        if not isinstance(reopen, bool):
            raise _InvalidToolArguments("reopen must be a boolean")
        allow_overwrite = arguments.get("allow_overwrite", False)
        if not isinstance(allow_overwrite, bool):
            raise _InvalidToolArguments("allow_overwrite must be a boolean")
        in_place = arguments.get("in_place", False)
        if not isinstance(in_place, bool):
            raise _InvalidToolArguments("in_place must be a boolean")
        if in_place:
            raw_target = arguments.get("target_path", "")
            if not isinstance(raw_target, str):
                raise _InvalidToolArguments("target_path must be a string")
            target_path = "" if raw_target == "" else cls._validated_bounded_nonempty_string(raw_target, "target_path", 4096)
        else:
            if "target_path" not in arguments:
                raise _InvalidToolArguments("target_path is required when in_place is false")
            target_path = cls._validated_bounded_nonempty_string(arguments["target_path"], "target_path", 4096)
        return {
            "operation_id": cls._validated_operation_id(arguments["operation_id"]),
            "ownership_id": cls._validated_nonempty_string(arguments["ownership_id"], "ownership_id"),
            "binding_epoch": cls._validated_positive_int(arguments["binding_epoch"], "binding_epoch"),
            "target_path": target_path,
            "reopen": reopen,
            "allow_overwrite": allow_overwrite,
            "in_place": in_place,
        }

    @staticmethod
    def _validated_nonempty_string(value: Any, field: str) -> str:
        if not isinstance(value, str) or not value.strip():
            raise _InvalidToolArguments(f"{field} must be a non-empty string")
        try:
            value.encode("utf-8", errors="strict")
        except UnicodeEncodeError as exc:
            raise _InvalidToolArguments(f"{field} must contain valid Unicode text") from exc
        return value

    @classmethod
    def _validated_bounded_nonempty_string(cls, value: Any, field: str, maximum: int) -> str:
        string = cls._validated_nonempty_string(value, field)
        if len(string) > maximum:
            raise _InvalidToolArguments(f"{field} must be at most {maximum} characters")
        return string

    @staticmethod
    def _validated_positive_int(value: Any, field: str) -> int:
        if isinstance(value, bool) or not isinstance(value, int) or value < 1:
            raise _InvalidToolArguments(f"{field} must be a positive integer")
        return value

    @staticmethod
    def _validated_decimal_string(value: Any) -> str:
        if not isinstance(value, str) or not 1 <= len(value) <= 128 or not _FINITE_DECIMAL.fullmatch(value):
            raise _InvalidToolArguments("value must be a finite decimal string of at most 128 characters")
        try:
            numeric = float(value)
        except (OverflowError, ValueError) as exc:
            raise _InvalidToolArguments("value must be a finite decimal string") from exc
        if not math.isfinite(numeric):
            raise _InvalidToolArguments("value must be a finite decimal string")
        return value

    @classmethod
    def _validated_unit_symbol(cls, value: Any) -> str:
        return cls._validated_nonempty_string(value, "unit")

    @classmethod
    def _sketch_corner_operation_status(
        cls,
        operation_id: str,
        operation: Any,
        *,
        bridge_failure: BridgeFailure | None = None,
        operation_label: str = "sketch corner",
    ) -> dict[str, Any]:
        record = operation if isinstance(operation, dict) else None
        nested_result = record.get("result") if record is not None else None
        nested_result = nested_result if isinstance(nested_result, dict) else None
        state = record.get("state") if record is not None else None
        verified_value = record.get("verified") if record is not None else None
        if verified_value is None and nested_result is not None:
            verified_value = nested_result.get("verified")
        verified = verified_value if isinstance(verified_value, bool) else None

        status: dict[str, Any] = {
            "operation_id": operation_id,
            "state": state if isinstance(state, str) else "UNKNOWN",
            "success": False,
            "verified": verified,
            "outcome_unknown": False,
        }
        if record is not None:
            status["operation"] = record
        evidence = record.get("evidence") if record is not None else None
        if evidence is None and nested_result is not None:
            evidence = nested_result.get("evidence")

        is_error = False
        if bridge_failure is not None:
            status.update({
                "state": "UNKNOWN",
                "outcome_unknown": True,
                "next_action": "nx_get_operation",
                "error": {"code": bridge_failure.code, "message": bridge_failure.message[:1000]},
            })
        elif status["state"] == "SUCCEEDED":
            status["success"] = verified is True
            if verified is not True:
                is_error = True
                status["error"] = {
                    "code": "OPERATION_UNVERIFIED",
                    "message": "The operation state is SUCCEEDED but verified is not true; the edit is not accepted as successful.",
                }
                status["evidence"] = evidence if evidence is not None else []
        elif status["state"] == "FAILED":
            is_error = True
            raw_error = record.get("error") if record is not None else None
            if isinstance(raw_error, dict):
                status["error"] = raw_error
            else:
                code = record.get("error_code") if record is not None else None
                message = record.get("error_message") if record is not None else None
                if isinstance(raw_error, str) and raw_error:
                    message = raw_error
                status["error"] = {
                    "code": code if isinstance(code, str) and code else "OPERATION_FAILED",
                    "message": message if isinstance(message, str) and message else f"The {operation_label} operation failed.",
                }
            status["evidence"] = evidence if evidence is not None else []
        elif status["state"] == "UNKNOWN":
            status["outcome_unknown"] = True
            status["next_action"] = "nx_get_operation"
            if evidence is not None:
                status["evidence"] = evidence
            if not isinstance(status.get("error"), dict):
                raw_error = record.get("error") if record is not None else None
                if isinstance(raw_error, dict):
                    status["error"] = raw_error
                else:
                    status["error"] = {
                        "code": "OPERATION_OUTCOME_UNKNOWN",
                        "message": "The operation outcome is unknown; query operation_id before any retry.",
                    }
        elif status["state"] in {"QUEUED", "RUNNING"}:
            status["next_action"] = "nx_get_operation"
        elif status["state"] == "CANCELLED":
            is_error = True
            status["error"] = {
                "code": "OPERATION_CANCELLED",
                "message": f"The {operation_label} operation was cancelled before verified completion.",
            }
            status["evidence"] = evidence if evidence is not None else []
        else:
            status.update({
                "state": "UNKNOWN",
                "outcome_unknown": True,
                "next_action": "nx_get_operation",
                "error": {
                    "code": "OPERATION_STATUS_INVALID",
                    "message": "The bridge returned an unrecognized operation state; query operation_id before any retry.",
                },
            })

        tool_response = cls._tool_success(status)
        tool_response["isError"] = is_error
        return tool_response

    @classmethod
    def _sketch_offset_operation_status(
        cls,
        operation_id: str,
        operation: Any,
        *,
        bridge_failure: BridgeFailure | None = None,
    ) -> dict[str, Any]:
        return cls._sketch_corner_operation_status(
            operation_id, operation, bridge_failure=bridge_failure, operation_label="sketch offset",
        )

    @classmethod
    def _sketch_pattern_operation_status(
        cls,
        operation_id: str,
        operation: Any,
        *,
        bridge_failure: BridgeFailure | None = None,
    ) -> dict[str, Any]:
        return cls._sketch_corner_operation_status(
            operation_id, operation, bridge_failure=bridge_failure, operation_label="sketch pattern",
        )

    @classmethod
    def _sketch_projection_operation_status(
        cls,
        operation_id: str,
        operation: Any,
        *,
        bridge_failure: BridgeFailure | None = None,
    ) -> dict[str, Any]:
        return cls._sketch_corner_operation_status(
            operation_id, operation, bridge_failure=bridge_failure, operation_label="sketch projection",
        )

    @classmethod
    def _sketch_reference_conversion_operation_status(
        cls,
        operation_id: str,
        operation: Any,
        *,
        bridge_failure: BridgeFailure | None = None,
    ) -> dict[str, Any]:
        return cls._sketch_corner_operation_status(
            operation_id, operation, bridge_failure=bridge_failure,
            operation_label="sketch reference conversion",
        )

    @staticmethod
    def _tool_success(value: dict[str, Any]) -> dict[str, Any]:
        diagnostic = operation_diagnostic(value) if "error" in value and "diagnostic" not in value else None
        if diagnostic is not None:
            value = {**sanitize_operation_failure(value), "diagnostic": diagnostic}
        text = json.dumps(value, ensure_ascii=False, allow_nan=False, separators=(",", ":"))
        return {
            "content": [{"type": "text", "text": text}],
            "structuredContent": value,
            "isError": False,
        }

    @staticmethod
    def _tool_error(code: str, message: str) -> dict[str, Any]:
        safe_message = message[:1000]
        text = f"{code}: {safe_message}"
        return {
            "content": [{"type": "text", "text": text}],
            "structuredContent": {"error": {"code": code, "message": safe_message}},
            "isError": True,
        }

    @staticmethod
    def _result(request_id: Any, value: dict[str, Any]) -> dict[str, Any]:
        return {"jsonrpc": "2.0", "id": request_id, "result": value}

    @staticmethod
    def _error(
        request_id: Any,
        code: int,
        message: str,
        data: Any | None = None,
    ) -> dict[str, Any]:
        error: dict[str, Any] = {"code": code, "message": message}
        if data is not None:
            error["data"] = data
        return {"jsonrpc": "2.0", "id": request_id, "error": error}


def _serve(config: BridgeConfig) -> int:
    server = McpServer(config)
    try:
        source = sys.stdin.buffer
        destination = sys.stdout.buffer
        while True:
            raw = source.readline(MAX_MCP_LINE_BYTES + 1)
            if not raw:
                return 0
            if len(raw) > MAX_MCP_LINE_BYTES:
                destination.write(dumps_line(server._error(None, -32700, "Parse error: message too large")))
                destination.flush()
                print("MCP input line exceeded the size limit", file=sys.stderr, flush=True)
                return 1
            if raw.endswith(b"\n"):
                raw = raw[:-1]
            if raw.endswith(b"\r"):
                raw = raw[:-1]
            try:
                message = loads_unique(raw.decode("utf-8", errors="strict"))
            except (ValueError, UnicodeError):
                response = server._error(None, -32700, "Parse error")
            else:
                try:
                    response = server.handle_message(message)
                except Exception as exc:
                    print(f"MCP request failed ({type(exc).__name__})", file=sys.stderr, flush=True)
                    if isinstance(message, dict) and "id" not in message:
                        response = None
                    else:
                        fallback_id = message.get("id") if isinstance(message, dict) else None
                        if not server._valid_id(fallback_id):
                            fallback_id = None
                        response = server._error(fallback_id, -32603, "Internal error")
            if response is not None:
                try:
                    destination.write(dumps_line(response))
                    destination.flush()
                except (BrokenPipeError, OSError):
                    return 0
    finally:
        server.close()


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="UG-Modeling-plugins V2 local stdio host")
    parser.add_argument("--config", required=True, help="absolute or working-directory-relative local JSON config")
    args = parser.parse_args(argv)
    try:
        config = load_config(args.config)
    except ConfigError as exc:
        print(f"configuration error: {exc}", file=sys.stderr, flush=True)
        return 2
    except Exception as exc:
        print(f"configuration error ({type(exc).__name__})", file=sys.stderr, flush=True)
        return 2
    return _serve(config)
