#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;
using ReadSupport = Ug11P2ReadSupport;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace M2NxBridge
{
    internal sealed class Ug11HoleBaseline
    {
        internal SortedDictionary<string, Map> PersistentDefinitions;
        internal Dictionary<string, string> FeatureTags;
    }

    internal sealed class Ug11HoleState
    {
        internal M2ModelBinding Binding;
        internal M3HoleRequest Request;
        internal F14ThreadStandardResult ThreadStandard;
        internal Map EntryCheck;
        internal Map TargetBodyBefore;
        internal List<object> NonTargetBodiesBefore;
        internal Tag CreatedFeatureTag;
        internal string CreatedFeatureId;
        internal Map NativeDefinition;
        internal Map Failure;
        internal string RollbackRevision;
    }

    internal static class Ug11HoleSupport
    {
        private const double MaxCoordinateMm = 1000000.0;
        private const double LinearToleranceMm = 1e-6;
        private const double VectorAndAngleTolerance = 1e-8;
        private const double PitchToleranceMm = 1e-9;
        private const double EntryWitnessOffsetMm = 0.01;
        private const double NormalDotTolerance = 1e-9;
        private const double DefaultTipAngleDeg = 118.0;

        private static readonly string[] PersistentHoleScalarKeys = new string[]
        {
            "feature_id", "kind", "depth_mode", "position_mm", "direction", "native_depth_option",
            "native_depth_limit", "native_type", "native_form", "boolean_type", "direction_method",
            "point_coordinates_mm", "section_source_point_coordinates_mm", "projection_direction",
            "projection_direction_origin_mm", "rule_types", "target_body_ids", "diameter_mm", "hole_depth_mm",
            "tip_angle_deg", "counterbore_diameter_mm", "counterbore_depth_mm", "countersink_diameter_mm",
            "countersink_angle_deg", "thread_type", "thread_internal", "thread_standard", "thread_size",
            "radial_engage", "hand", "pitch_mm", "pitch_expression_value_mm", "thread_starts",
            "thread_major_diameter_mm", "thread_minor_diameter_mm", "thread_angle_deg", "thread_tapered",
            "thread_depth_mm", "tap_drill_diameter_mm", "thread_length_option",
            "threaded_start_chamfer_enabled", "threaded_end_chamfer_enabled", "threaded_relief_enabled",
            "relief_chamfer_enabled", "package_thread_standard", "package_thread_size",
            "package_radial_engage", "package_thread_rotation", "package_thread_depth_mm",
            "thread_symbol_geometry"
        };

        internal static M3HoleRequest NormalizeAndValidateRequest(M3HoleRequest request)
        {
            if (request == null ||
                String.IsNullOrWhiteSpace(request.RevisionId) || request.RevisionId.Length > 128 ||
                String.IsNullOrWhiteSpace(request.TargetBodyId) || request.TargetBodyId.Length > 4096 ||
                (request.Kind != "simple" && request.Kind != "counterbore" &&
                    request.Kind != "countersink" && request.Kind != "threaded") ||
                (request.DepthMode != "blind" && request.DepthMode != "through") ||
                request.PositionMm == null || request.PositionMm.Length != 3 ||
                request.Direction == null || request.Direction.Length != 3)
            {
                throw new M2ModelException("INVALID_REQUEST",
                    "invalid hole request identity, kind, depth or world vectors");
            }

            double[] point = (double[])request.PositionMm.Clone();
            double[] rawDirection = (double[])request.Direction.Clone();
            for (int i = 0; i < 3; i++)
            {
                if (!ReadSupport.IsFinite(point[i]) || Math.Abs(point[i]) > MaxCoordinateMm ||
                    !ReadSupport.IsFinite(rawDirection[i]))
                {
                    throw new M2ModelException("INVALID_REQUEST", "hole world point or direction is invalid");
                }
                point[i] = ReadSupport.CleanZero(point[i]);
            }

            double scale = Math.Max(Math.Abs(rawDirection[0]),
                Math.Max(Math.Abs(rawDirection[1]), Math.Abs(rawDirection[2])));
            if (scale == 0.0)
                throw new M2ModelException("INVALID_REQUEST", "hole direction must be nonzero");

            double x = rawDirection[0] / scale;
            double y = rawDirection[1] / scale;
            double z = rawDirection[2] / scale;
            double length = Math.Sqrt(x * x + y * y + z * z);
            if (!ReadSupport.IsFinite(length) || length == 0.0)
                throw new M2ModelException("INVALID_REQUEST", "hole direction must be nonzero");

            double[] direction = new double[]
            {
                ReadSupport.CleanZero(x / length),
                ReadSupport.CleanZero(y / length),
                ReadSupport.CleanZero(z / length)
            };

            if ((request.DepthMode == "blind" && !PositiveMm(request.HoleDepthMm)) ||
                (request.Kind != "threaded" && !PositiveMm(request.DiameterMm)))
            {
                throw new M2ModelException("INVALID_REQUEST", "hole depth or diameter is invalid");
            }

            if (request.TipAngleDeg.HasValue)
            {
                if (request.DepthMode == "through")
                {
                    throw new M2ModelException("INVALID_REQUEST",
                        "tip_angle_deg is only supported for blind holes");
                }
                double tip = request.TipAngleDeg.Value;
                if (!ReadSupport.IsFinite(tip) || tip < 0.0 || tip >= 180.0)
                {
                    throw new M2ModelException("INVALID_REQUEST",
                        "hole tip_angle_deg must be finite and in [0, 180)");
                }
            }

            if (request.Kind == "counterbore" &&
                (!PositiveMm(request.CounterboreDiameterMm) || !PositiveMm(request.CounterboreDepthMm) ||
                 request.CounterboreDiameterMm <= request.DiameterMm ||
                 (request.DepthMode == "blind" && request.CounterboreDepthMm >= request.HoleDepthMm)))
            {
                throw new M2ModelException("INVALID_REQUEST", "counterbore dimensions are invalid");
            }

            if (request.Kind == "countersink" &&
                (!PositiveMm(request.CountersinkDiameterMm) ||
                 request.CountersinkDiameterMm <= request.DiameterMm ||
                 !ReadSupport.IsFinite(request.CountersinkAngleDeg) ||
                 request.CountersinkAngleDeg <= 0.0 || request.CountersinkAngleDeg >= 180.0 ||
                 (request.DepthMode == "blind" &&
                  Math.Atan2(request.CountersinkDiameterMm / 2.0 - request.DiameterMm / 2.0, request.HoleDepthMm) >=
                  request.CountersinkAngleDeg * Math.PI / 360.0)))
            {
                throw new M2ModelException("INVALID_REQUEST", "countersink dimensions or included angle are invalid");
            }

            if (request.Kind == "threaded" &&
                (String.IsNullOrWhiteSpace(request.ThreadStandard) ||
                 String.IsNullOrWhiteSpace(request.ThreadSize) ||
                 String.IsNullOrWhiteSpace(request.RadialEngage) ||
                 request.ThreadStandard.Length > 128 ||
                 request.ThreadSize.Length > 128 ||
                 request.RadialEngage.Length > 128 ||
                 (request.Hand != "left" && request.Hand != "right") ||
                 !PositiveMm(request.PitchMm) ||
                 !PositiveMm(request.ThreadDepthMm) ||
                 (request.DepthMode == "blind" && request.ThreadDepthMm > request.HoleDepthMm)))
            {
                throw new M2ModelException("INVALID_REQUEST",
                    "thread standard, size, engagement, pitch, hand or depth is invalid");
            }

            double? tipAngleDeg = request.TipAngleDeg.HasValue
                ? (double?)ReadSupport.CleanZero(request.TipAngleDeg.Value)
                : null;

            return new M3HoleRequest
            {
                RevisionId = request.RevisionId,
                TargetBodyId = request.TargetBodyId,
                Kind = request.Kind,
                DepthMode = request.DepthMode,
                PositionMm = point,
                Direction = direction,
                DiameterMm = request.DiameterMm,
                HoleDepthMm = request.HoleDepthMm,
                TipAngleDeg = tipAngleDeg,
                CounterboreDiameterMm = request.CounterboreDiameterMm,
                CounterboreDepthMm = request.CounterboreDepthMm,
                CountersinkDiameterMm = request.CountersinkDiameterMm,
                CountersinkAngleDeg = request.CountersinkAngleDeg,
                ThreadStandard = request.ThreadStandard,
                ThreadSize = request.ThreadSize,
                RadialEngage = request.RadialEngage,
                PitchMm = request.PitchMm,
                Hand = request.Hand,
                ThreadDepthMm = request.ThreadDepthMm,
                FeatureName = request.FeatureName
            };
        }

        internal static string ResolveThreadStandardDirectory()
        {
            return ResolveThreadStandardDirectory(null);
        }

        internal static string ResolveThreadStandardDirectory(Session session)
        {
            string directory = TryGetEnvironmentValue(session, "UGII_THREADED_HOLE_STANDARD_DIR");
            if (String.IsNullOrWhiteSpace(directory))
            {
                string baseDir = TryGetEnvironmentValue(session, "UGII_BASE_DIR");
                if (!String.IsNullOrWhiteSpace(baseDir))
                    directory = Path.Combine(baseDir, "UGII", "modeling_standards");
            }

            if (String.IsNullOrWhiteSpace(directory))
            {
                throw new M2ModelException("THREAD_STANDARD_UNAVAILABLE",
                    "neither UGII_THREADED_HOLE_STANDARD_DIR nor UGII_BASE_DIR is configured");
            }

            return directory;
        }

        internal static F14ThreadStandardResult ReadThreadStandard(M3HoleRequest request)
        {
            return ReadThreadStandard(null, request);
        }

        internal static F14ThreadStandardResult ReadThreadStandard(Session session, M3HoleRequest request)
        {
            try
            {
                string directory = ResolveThreadStandardDirectory(session);
                return F14ThreadStandard.Read(directory, request.ThreadStandard, request.ThreadSize,
                    request.RadialEngage, request.PitchMm);
            }
            catch (Exception ex)
            {
                throw new M2ModelException("THREAD_STANDARD_UNAVAILABLE",
                    "the effective NX thread standard row could not be uniquely validated (" + ex.GetType().Name + ")");
            }
        }

        internal static Map StandardEvidence(F14ThreadStandardResult row)
        {
            string fileName = Path.GetFileName(row.FilePath);
            return new Map(StringComparer.Ordinal)
            {
                { "source", "NX effective UGII_THREADED_HOLE_STANDARD_DIR/" + fileName },
                { "file_path", row.FilePath },
                { "standard", row.Standard },
                { "size", row.Size },
                { "radial_engage", row.RadialEngage },
                { "table_unit", row.Unit },
                { "raw_pitch", row.RawPitch },
                { "pitch_mm", row.PitchMm },
                { "tap_drill_diameter_mm", row.TapDrillDiameterMm },
                { "major_diameter_mm", row.MajorDiameterMm },
                { "minor_diameter_mm", row.MinorDiameterMm },
                { "angle_deg", row.AngleDeg },
                { "num_starts", row.NumStarts },
                { "tapered", row.Tapered },
                { "evidence_kind", "configuration_table_not_native_feature_readback" }
            };
        }

        internal static bool StandardsEqual(F14ThreadStandardResult a, F14ThreadStandardResult b)
        {
            return a != null && b != null &&
                String.Equals(a.FilePath, b.FilePath, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(a.Standard, b.Standard, StringComparison.Ordinal) &&
                String.Equals(a.Size, b.Size, StringComparison.Ordinal) &&
                String.Equals(a.RadialEngage, b.RadialEngage, StringComparison.Ordinal) &&
                String.Equals(a.Unit, b.Unit, StringComparison.Ordinal) &&
                a.RawPitch == b.RawPitch &&
                a.PitchMm == b.PitchMm &&
                a.TapDrillDiameterMm == b.TapDrillDiameterMm &&
                a.MajorDiameterMm == b.MajorDiameterMm &&
                a.MinorDiameterMm == b.MinorDiameterMm &&
                a.AngleDeg == b.AngleDeg &&
                a.NumStarts == b.NumStarts &&
                a.Tapered == b.Tapered;
        }

        internal static Map VerifyEntryEvidence(UFSession uf, Body targetBody, M3HoleRequest request)
        {
            if (uf == null || targetBody == null || request == null ||
                request.PositionMm == null || request.PositionMm.Length != 3 ||
                request.Direction == null || request.Direction.Length != 3)
            {
                throw new M2ModelException("INVALID_HOLE_ENTRY", "target body and normalized hole axis are required");
            }

            double[] p = request.PositionMm;
            double[] plus = new double[3];
            double[] minus = new double[3];
            for (int i = 0; i < 3; i++)
            {
                plus[i] = p[i] + EntryWitnessOffsetMm * request.Direction[i];
                minus[i] = p[i] - EntryWitnessOffsetMm * request.Direction[i];
            }

            int onBody, inward, outward;
            uf.Modl.AskPointContainment(p, targetBody.Tag, out onBody);
            uf.Modl.AskPointContainment(plus, targetBody.Tag, out inward);
            uf.Modl.AskPointContainment(minus, targetBody.Tag, out outward);

            List<string> interiorFaceTags = new List<string>();
            Face entryFace = null;
            foreach (Face face in targetBody.GetFaces())
            {
                int status;
                uf.Modl.AskPointContainment(p, face.Tag, out status);
                if (status == 1)
                {
                    interiorFaceTags.Add(face.Tag.ToString());
                    entryFace = face;
                }
            }

            if (onBody != 3 || inward != 1 || outward != 2 || interiorFaceTags.Count != 1)
            {
                throw new M2ModelException("INVALID_HOLE_ENTRY",
                    "hole position must lie inside one target face, with the world direction entering the solid at a 0.01 mm witness offset");
            }

            int faceType, normalSense;
            double radius, radiusData;
            double[] facePoint = new double[3];
            double[] faceDirection = new double[3];
            double[] box = new double[6];
            uf.Modl.AskFaceData(entryFace.Tag, out faceType, facePoint, faceDirection, box,
                out radius, out radiusData, out normalSense);

            double normalLength = Math.Sqrt(faceDirection[0] * faceDirection[0] +
                faceDirection[1] * faceDirection[1] + faceDirection[2] * faceDirection[2]);
            double normalDot = normalLength == 0.0 ? 0.0
                : Math.Abs((faceDirection[0] * request.Direction[0] +
                    faceDirection[1] * request.Direction[1] +
                    faceDirection[2] * request.Direction[2]) / normalLength);
            if (faceType != UFConstants.UF_MODL_PLANAR_FACE ||
                !ReadSupport.IsFinite(normalDot) || normalDot < 1.0 - NormalDotTolerance)
            {
                throw new M2ModelException("INVALID_HOLE_ENTRY",
                    "hole entry must be planar with its direction normal to the face");
            }

            return new Map(StringComparer.Ordinal)
            {
                { "status", "VERIFIED" },
                { "body_containment_at_entry", onBody },
                { "body_containment_inward", inward },
                { "body_containment_outward", outward },
                { "witness_offset_mm", EntryWitnessOffsetMm },
                { "interior_face_tags", ReadSupport.ObjectStrings(interiorFaceTags) },
                { "entry_face_type", "planar" },
                { "absolute_axis_normal_dot", normalDot },
                { "normal_dot_tolerance", NormalDotTolerance }
            };
        }

        internal static Map VerifyDefinitionMatches(
            M3HoleRequest request,
            F14ThreadStandardResult threadStandard,
            Map nativeDef,
            out List<string> failedFields)
        {
            failedFields = new List<string>();
            if (request == null || nativeDef == null)
            {
                failedFields.Add("native_definition");
                return BuildDefinitionEvidence(request, nativeDef, failedFields);
            }

            RequireValue(nativeDef, "kind", request.Kind, failedFields);
            RequireValue(nativeDef, "depth_mode", request.DepthMode, failedFields);
            RequireValue(nativeDef, "native_depth_option", "ToCylinderBottom", failedFields);
            RequireValue(nativeDef, "boolean_type", "Subtract", failedFields);
            RequireValue(nativeDef, "direction_method", "Vector", failedFields);
            RequireVector(nativeDef, "position_mm", request.PositionMm, LinearToleranceMm, failedFields);
            RequireVector(nativeDef, "point_coordinates_mm", request.PositionMm, LinearToleranceMm, failedFields);
            RequireVector(nativeDef, "section_source_point_coordinates_mm", request.PositionMm, LinearToleranceMm, failedFields);
            RequireVector(nativeDef, "direction", request.Direction, VectorAndAngleTolerance, failedFields);
            RequireVector(nativeDef, "projection_direction", request.Direction, VectorAndAngleTolerance, failedFields);
            RequireVector(nativeDef, "projection_direction_origin_mm", request.PositionMm, LinearToleranceMm, failedFields);
            RequireValue(nativeDef, "section_association_verified", true, failedFields);

            List<string> targetIds = ReadStringSequence(nativeDef, "target_body_ids");
            if (targetIds == null || targetIds.Count != 1 ||
                !String.Equals(targetIds[0], request.TargetBodyId, StringComparison.Ordinal))
            {
                failedFields.Add("target_body_id");
            }

            Map holeOwnership = GetMap(nativeDef, "hole_ownership");
            if (holeOwnership == null ||
                !Object.Equals(GetValue(holeOwnership, "is_internal"), true) ||
                String.IsNullOrEmpty(ReadString(holeOwnership, "id")))
            {
                failedFields.Add("hole_ownership");
            }

            if (request.DepthMode == "blind")
            {
                double expectedTipAngleDeg = request.TipAngleDeg.HasValue
                    ? request.TipAngleDeg.Value : DefaultTipAngleDeg;
                RequireNumber(nativeDef, "tip_angle_deg", expectedTipAngleDeg, VectorAndAngleTolerance, failedFields);
                RequireNumber(nativeDef, "hole_depth_mm", request.HoleDepthMm, LinearToleranceMm, failedFields);
            }
            if (request.Kind != "threaded")
                RequireNumber(nativeDef, "diameter_mm", request.DiameterMm, LinearToleranceMm, failedFields);

            if (request.Kind == "counterbore")
            {
                RequireNumber(nativeDef, "counterbore_diameter_mm", request.CounterboreDiameterMm, LinearToleranceMm, failedFields);
                RequireNumber(nativeDef, "counterbore_depth_mm", request.CounterboreDepthMm, LinearToleranceMm, failedFields);
            }
            if (request.Kind == "countersink")
            {
                RequireNumber(nativeDef, "countersink_diameter_mm", request.CountersinkDiameterMm, LinearToleranceMm, failedFields);
                RequireNumber(nativeDef, "countersink_angle_deg", request.CountersinkAngleDeg, VectorAndAngleTolerance, failedFields);
            }

            if (request.Kind == "threaded")
            {
                if (threadStandard == null) failedFields.Add("thread_standard_table");
                RequireValue(nativeDef, "thread_standard", request.ThreadStandard, failedFields);
                RequireValue(nativeDef, "thread_size", request.ThreadSize, failedFields);
                RequireValue(nativeDef, "radial_engage", request.RadialEngage, failedFields);
                RequireValue(nativeDef, "hand", request.Hand, failedFields);
                RequireValue(nativeDef, "thread_type", "Symbolic", failedFields);
                RequireValue(nativeDef, "thread_internal", true, failedFields);
                RequireValue(nativeDef, "thread_length_option", "Custom", failedFields);
                RequireValue(nativeDef, "threaded_start_chamfer_enabled", false, failedFields);
                RequireValue(nativeDef, "threaded_end_chamfer_enabled", false, failedFields);
                RequireValue(nativeDef, "threaded_relief_enabled", false, failedFields);
                RequireValue(nativeDef, "relief_chamfer_enabled", false, failedFields);
                RequireValue(nativeDef, "package_thread_standard", request.ThreadStandard, failedFields);
                RequireValue(nativeDef, "package_thread_size", request.ThreadSize, failedFields);
                RequireValue(nativeDef, "package_radial_engage", request.RadialEngage, failedFields);
                RequireValue(nativeDef, "package_thread_rotation",
                    request.Hand == "right" ? "Right" : "Left", failedFields);
                RequireNumber(nativeDef, "pitch_mm", request.PitchMm, PitchToleranceMm, failedFields);
                if (nativeDef.ContainsKey("pitch_expression_value_mm"))
                {
                    RequireNumber(nativeDef, "pitch_expression_value_mm",
                        request.PitchMm, PitchToleranceMm, failedFields);
                }
                RequireNumber(nativeDef, "thread_depth_mm", request.ThreadDepthMm, LinearToleranceMm, failedFields);
                RequireNumber(nativeDef, "package_thread_depth_mm", request.ThreadDepthMm, LinearToleranceMm, failedFields);

                if (threadStandard != null)
                {
                    RequireNumber(nativeDef, "tap_drill_diameter_mm", threadStandard.TapDrillDiameterMm, LinearToleranceMm, failedFields);
                    RequireNumber(nativeDef, "diameter_mm", threadStandard.TapDrillDiameterMm, LinearToleranceMm, failedFields);
                    RequireNumber(nativeDef, "thread_major_diameter_mm", threadStandard.MajorDiameterMm, LinearToleranceMm, failedFields);
                    RequireNumber(nativeDef, "thread_minor_diameter_mm", threadStandard.MinorDiameterMm, LinearToleranceMm, failedFields);
                    RequireNumber(nativeDef, "thread_angle_deg", threadStandard.AngleDeg, VectorAndAngleTolerance, failedFields);
                    RequireValue(nativeDef, "thread_starts", threadStandard.NumStarts, failedFields);
                    RequireValue(nativeDef, "thread_tapered", threadStandard.Tapered, failedFields);
                }

                Map threadOwnership = GetMap(nativeDef, "thread_ownership");
                if (threadOwnership == null ||
                    !Object.Equals(GetValue(threadOwnership, "is_internal"), true) ||
                    !String.Equals(ReadString(threadOwnership, "feature_type"), "SYMBOLIC_THREAD", StringComparison.Ordinal) ||
                    String.IsNullOrEmpty(ReadString(threadOwnership, "id")))
                {
                    failedFields.Add("thread_ownership");
                }

                Map cylFace = GetMap(nativeDef, "thread_cylindrical_face");
                string cylTag = ReadString(cylFace, "tag");
                if (cylFace == null || String.IsNullOrEmpty(cylTag) ||
                    !String.Equals(ReadString(cylFace, "body_id"), request.TargetBodyId, StringComparison.Ordinal))
                {
                    failedFields.Add("thread_cylindrical_face");
                }

                Map startObj = GetMap(nativeDef, "thread_start_object");
                double[] planeOrigin, planeNormal;
                if (startObj == null ||
                    !TryGetDoubleArray(startObj, "origin_mm", 3, out planeOrigin) ||
                    !TryGetDoubleArray(startObj, "normal", 3, out planeNormal) ||
                    !PlaneMatches(planeOrigin, planeNormal, request.PositionMm, request.Direction))
                {
                    failedFields.Add("thread_start_plane");
                }

                List<string> symbolTags = ReadStringSequence(nativeDef, "thread_symbol_curve_tags");
                HashSet<string> uniqueSymbolTags = symbolTags == null
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : new HashSet<string>(symbolTags, StringComparer.Ordinal);
                IList symbolEntities = nativeDef.ContainsKey("thread_symbol_entities")
                    ? nativeDef["thread_symbol_entities"] as IList : null;
                if (symbolTags == null || symbolTags.Count != 2 || uniqueSymbolTags.Count != 2 ||
                    symbolEntities == null || symbolEntities.Count != 2)
                {
                    failedFields.Add("thread_symbol_arcs");
                }
            }

            return BuildDefinitionEvidence(request, nativeDef, failedFields);
        }

        internal static bool VerifyThreadWallAssociation(
            M3HoleRequest request,
            string targetBodyTag,
            Map nativeDef,
            Map holeCoverage)
        {
            if (request == null || request.Kind != "threaded") return true;
            Map wall = GetMap(holeCoverage, "main_wall");
            Map selected = GetMap(nativeDef, "thread_cylindrical_face");
            string wallFaceTag = ReadString(wall, "face_tag");
            string selectedFaceTag = ReadString(selected, "tag");
            string selectedBodyTag = ReadString(selected, "body_tag");
            return !String.IsNullOrEmpty(wallFaceTag) &&
                String.Equals(wallFaceTag, selectedFaceTag, StringComparison.Ordinal) &&
                !String.IsNullOrEmpty(targetBodyTag) &&
                String.Equals(selectedBodyTag, targetBodyTag, StringComparison.Ordinal);
        }

        internal static bool NativeIdentitiesMatch(Map before, Map after, bool threaded)
        {
            if (before == null || after == null) return false;
            string[] keys = new string[] { "feature_tag", "point_tag", "section_source_point_tag", "direction_tag" };
            foreach (string key in keys)
            {
                if (!before.ContainsKey(key) || !after.ContainsKey(key) ||
                    !Object.Equals(before[key], after[key]))
                    return false;
            }
            Map priorHole = GetMap(before, "hole_ownership");
            Map currentHole = GetMap(after, "hole_ownership");
            if (priorHole == null || currentHole == null ||
                !priorHole.ContainsKey("tag") || !currentHole.ContainsKey("tag") ||
                !Object.Equals(priorHole["tag"], currentHole["tag"]))
                return false;
            return !threaded ||
                (before.ContainsKey("thread_tag") && after.ContainsKey("thread_tag") &&
                 Object.Equals(before["thread_tag"], after["thread_tag"]));
        }

        internal static List<Map> CaptureCurveInventory(Part workPart, UFSession uf)
        {
            if (workPart == null || uf == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Work Part or UFSession is unavailable for curve inventory capture");

            HashSet<Tag> sketchCurveTags = new HashSet<Tag>();
            Sketch[] sketches = workPart.Sketches.ToArray();
            if (sketches == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Sketches.ToArray returned null during curve inventory capture");
            foreach (Sketch sketch in sketches)
            {
                if (sketch == null)
                    throw new M2ModelException("MODEL_READ_FAILED", "Sketches collection contains null");
                NXObject[] geometry = sketch.GetAllGeometry();
                if (geometry == null) continue;
                foreach (NXObject item in geometry)
                {
                    if (item != null) sketchCurveTags.Add(item.Tag);
                }
            }

            Curve[] curves = workPart.Curves.ToArray();
            if (curves == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Part.Curves returned null during curve inventory capture");

            HashSet<string> seenTags = new HashSet<string>(StringComparer.Ordinal);
            List<Map> records = new List<Map>(curves.Length);
            foreach (Curve curve in curves)
            {
                if (curve == null)
                    throw new M2ModelException("UNSUPPORTED_MODEL", "Part.Curves contains null during curve inventory capture");
                string tag = curve.Tag.ToString();
                if (String.IsNullOrEmpty(tag) || !seenTags.Add(tag))
                    throw new M2ModelException("MODEL_READ_FAILED", "Part.Curves contains an empty or duplicate Tag");

                List<object> built = ReadSupport.BuildSketchGeometry(null, new NXObject[] { curve }, "mm");
                if (built == null || built.Count != 1)
                    throw new M2ModelException("MODEL_READ_FAILED", "Part.Curves geometry readback returned no unique record");
                Map geomRecord = built[0] as Map;
                if (geomRecord == null)
                    throw new M2ModelException("MODEL_READ_FAILED", "Part.Curves geometry readback returned an invalid record");
                string detailStatus = ReadString(geomRecord, "detail_status");
                if (!String.Equals(detailStatus, "SUPPORTED", StringComparison.Ordinal))
                {
                    throw new M2ModelException("UNSUPPORTED_PART_GEOMETRY",
                        "Hole curve inventory requires complete native geometry readback for every Part.Curves object; unsupported type " +
                        curve.GetType().Name);
                }
                geomRecord.Remove("journal_id");
                geomRecord["tag"] = tag;
                geomRecord["length_mm"] = ReadSupport.CleanZero(curve.GetLength());

                Feature owningThread;
                bool hasThreadOwner = Ug11HoleFactory.TryGetOwningSymbolicThreadFeature(workPart, uf, curve.Tag, out owningThread);

                Map entry = new Map(StringComparer.Ordinal)
                {
                    { "tag", tag },
                    { "id", ReadSupport.RequiredJournalId(curve, "Part curve") },
                    { "type", curve.GetType().Name },
                    { "native_geometry_record", M2Json.CanonicalText(geomRecord) },
                    { "in_sketch", sketchCurveTags.Contains(curve.Tag) },
                    { "owner_thread_tag", hasThreadOwner && owningThread != null ? owningThread.Tag.ToString() : null }
                };
                records.Add(entry);
            }

            records.Sort(delegate(Map left, Map right)
            {
                return String.CompareOrdinal(ReadString(left, "tag"), ReadString(right, "tag"));
            });
            return records;
        }

        internal static Map VerifyCurveInventory(
            List<Map> before,
            List<Map> after,
            bool isThreaded,
            List<Tag> expectedThreadArcTags,
            out bool matched)
        {
            List<object> priorRows = new List<object>();
            List<object> afterRows = new List<object>();
            List<string> violations = new List<string>();
            HashSet<string> added = new HashSet<string>(StringComparer.Ordinal);

            Dictionary<string, Map> beforeByTag = IndexCurveInventory(before, priorRows, violations, "before");
            Dictionary<string, Map> afterByTag = IndexCurveInventory(after, afterRows, violations, "after");

            foreach (KeyValuePair<string, Map> pair in beforeByTag)
            {
                Map current;
                if (!afterByTag.TryGetValue(pair.Key, out current) ||
                    !String.Equals(ReadString(pair.Value, "native_geometry_record"),
                        ReadString(current, "native_geometry_record"), StringComparison.Ordinal))
                {
                    violations.Add("existing_curve_changed:" + pair.Key);
                }
            }

            foreach (string tag in afterByTag.Keys)
            {
                if (!beforeByTag.ContainsKey(tag)) added.Add(tag);
            }

            HashSet<string> expected = new HashSet<string>(StringComparer.Ordinal);
            bool uniqueExpected = true;
            if (isThreaded)
            {
                if (expectedThreadArcTags == null || expectedThreadArcTags.Count != 2)
                {
                    uniqueExpected = false;
                }
                else
                {
                    foreach (Tag arcTag in expectedThreadArcTags)
                    {
                        string text = arcTag.ToString();
                        if (arcTag == Tag.Null || !expected.Add(text))
                            uniqueExpected = false;
                    }
                }
            }
            else if (expectedThreadArcTags != null && expectedThreadArcTags.Count != 0)
            {
                uniqueExpected = false;
            }

            if (!uniqueExpected || !added.SetEquals(expected))
                violations.Add("new_curve_set_differs_from_native_thread_symbols");

            foreach (string tag in expected)
            {
                Map item;
                if (!afterByTag.TryGetValue(tag, out item) ||
                    !String.Equals(ReadString(item, "type"), "Arc", StringComparison.Ordinal))
                {
                    violations.Add("symbol_not_an_inventory_arc:" + tag);
                    continue;
                }
                if (item.ContainsKey("in_sketch") && Object.Equals(item["in_sketch"], true))
                    violations.Add("symbol_entered_sketch:" + tag);
                if (isThreaded && item.ContainsKey("owner_thread_tag") &&
                    String.IsNullOrEmpty(ReadString(item, "owner_thread_tag")))
                {
                    violations.Add("symbol_missing_thread_owner:" + tag);
                }
            }

            List<string> addedSorted = Ug11ExtrudeSupport.SortedStrings(added);
            List<string> expectedSorted = Ug11ExtrudeSupport.SortedStrings(expected);
            matched = violations.Count == 0;
            return new Map(StringComparer.Ordinal)
            {
                { "status", matched ? "VERIFIED" : "MISMATCH" },
                { "violations", ReadSupport.ObjectStrings(violations) },
                { "before", priorRows },
                { "after", afterRows },
                { "added_tags", ReadSupport.ObjectStrings(addedSorted) },
                { "expected_native_thread_symbol_tags", ReadSupport.ObjectStrings(expectedSorted) }
            };
        }

        internal static bool CurveInventoriesEqual(List<Map> before, List<Map> after)
        {
            return before != null && after != null &&
                String.Equals(M2Json.CanonicalText(before), M2Json.CanonicalText(after), StringComparison.Ordinal);
        }

        internal static Exception TranslateHoleBaselineReadFailure(Exception ex)
        {
            if (ex is Ug11HoleBuilderCleanupException ||
                ReadSupport.IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN"))
            {
                return ex;
            }
            M2ModelException mex = ex as M2ModelException;
            if (mex != null)
            {
                if (String.Equals(mex.Code, "MODEL_READ_FAILED", StringComparison.Ordinal))
                {
                    return new M2ModelException("UNSUPPORTED_HOLE_PRESERVATION",
                        "existing HolePackage cannot be uniquely read (" + mex.Message + ")",
                        mex.Diagnostics);
                }
                return mex;
            }
            return new M2ModelException("UNSUPPORTED_HOLE_PRESERVATION",
                "existing HolePackage cannot be uniquely read (" + (ex == null ? "Unknown" : ex.GetType().Name) + ")");
        }

        internal static Ug11HoleBaseline CaptureHoleBaseline(Session session, UFSession uf, Part workPart, string excludeFeatureId = null)
        {
            if (session == null || uf == null || workPart == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Session, UFSession, or Work Part is unavailable for hole baseline capture");

            SortedDictionary<string, Map> records = new SortedDictionary<string, Map>(StringComparer.Ordinal);
            Dictionary<string, string> featureTags = new Dictionary<string, string>(StringComparer.Ordinal);
            Feature[] features = workPart.Features.GetFeatures();
            if (features == null)
                throw new M2ModelException("MODEL_READ_FAILED", "feature history returned null while capturing holes");

            HashSet<Tag> containedPatternTags = CollectContainedPatternTags(features);

            foreach (Feature feature in features)
            {
                HolePackage hole = feature as HolePackage;
                if (hole == null) continue;
                string holeId = hole.JournalIdentifier;
                if (String.IsNullOrEmpty(holeId) ||
                    (!String.IsNullOrEmpty(excludeFeatureId) &&
                     String.Equals(holeId, excludeFeatureId, StringComparison.Ordinal)))
                    continue;

                bool isNonStandalone = false;
                try
                {
                    if (hole.IsInternal || hole.ContainerFeature != null || containedPatternTags.Contains(hole.Tag))
                    {
                        isNonStandalone = true;
                    }
                    else
                    {
                        Feature[] parents = hole.GetParents();
                        if (parents == null || parents.Length == 0)
                            isNonStandalone = true;
                    }
                }
                catch (Exception)
                {
                    isNonStandalone = true;
                }
                if (isNonStandalone)
                {
                    if (records.ContainsKey(holeId))
                    {
                        throw new M2ModelException("UNSUPPORTED_HOLE_PRESERVATION",
                            "existing hole identities are not unique");
                    }
                    records.Add(holeId, BuildLightHoleDefinition(hole, "non_standalone_or_derived"));
                    featureTags[holeId] = hole.Tag.ToString();
                    continue;
                }

                Map actual = null;
                bool readFailed = false;
                try
                {
                    actual = Ug11HoleFactory.Read(session, uf, workPart, hole);
                }
                catch (Exception ex)
                {
                    if (ex is Ug11HoleBuilderCleanupException ||
                        ReadSupport.IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN"))
                    {
                        throw;
                    }
                    readFailed = true;
                }

                if (readFailed || actual == null || !Object.Equals(GetValue(actual, "section_association_verified"), true))
                {
                    if (records.ContainsKey(holeId))
                    {
                        throw new M2ModelException("UNSUPPORTED_HOLE_PRESERVATION",
                            "existing hole identities are not unique");
                    }
                    records.Add(holeId, BuildLightHoleDefinition(hole, "manual_or_non_strict_hole"));
                    featureTags[holeId] = hole.Tag.ToString();
                    continue;
                }

                List<string> relationFailures = new List<string>();
                double[] origin, axis;
                if (!TryGetDoubleArray(actual, "position_mm", 3, out origin) ||
                    !TryGetDoubleArray(actual, "direction", 3, out axis))
                {
                    relationFailures.Add("native_frame");
                }
                else
                {
                    RequireVector(actual, "point_coordinates_mm", origin, LinearToleranceMm, relationFailures);
                    RequireVector(actual, "section_source_point_coordinates_mm", origin, LinearToleranceMm, relationFailures);
                    RequireVector(actual, "projection_direction_origin_mm", origin, LinearToleranceMm, relationFailures);
                    RequireVector(actual, "projection_direction", axis, VectorAndAngleTolerance, relationFailures);
                }
                RequireValue(actual, "boolean_type", "Subtract", relationFailures);
                RequireValue(actual, "direction_method", "Vector", relationFailures);
                if (relationFailures.Count != 0)
                {
                    if (records.ContainsKey(holeId))
                    {
                        throw new M2ModelException("UNSUPPORTED_HOLE_PRESERVATION",
                            "existing hole identities are not unique");
                    }
                    records.Add(holeId, BuildLightHoleDefinition(hole, "manual_or_non_strict_hole"));
                    featureTags[holeId] = hole.Tag.ToString();
                    continue;
                }

                string id = ReadString(actual, "feature_id");
                if (String.IsNullOrEmpty(id) || records.ContainsKey(id))
                {
                    throw new M2ModelException("UNSUPPORTED_HOLE_PRESERVATION",
                        "existing hole identities are not unique");
                }

                Map stable = BuildPersistentHoleDefinition(actual);
                records.Add(id, stable);
                featureTags[id] = hole.Tag.ToString();
            }

            return new Ug11HoleBaseline
            {
                PersistentDefinitions = records,
                FeatureTags = featureTags
            };
        }

        private static HashSet<Tag> CollectContainedPatternTags(Feature[] features)
        {
            HashSet<Tag> tags = new HashSet<Tag>();
            if (features == null) return tags;
            foreach (Feature feature in features)
            {
                if (feature == null) continue;
                try
                {
                    Feature[] contained = null;
                    PatternFeature pattern = feature as PatternFeature;
                    if (pattern != null)
                    {
                        contained = pattern.GetAllContainedFeatures();
                    }
                    else
                    {
                        InstanceFeature instance = feature as InstanceFeature;
                        if (instance != null)
                            contained = instance.GetAllContainedFeatures();
                    }
                    if (contained == null) continue;
                    foreach (Feature item in contained)
                    {
                        if (item == null) continue;
                        try
                        {
                            if (item.Tag != Tag.Null)
                                tags.Add(item.Tag);
                        }
                        catch (Exception) { }
                    }
                }
                catch (Exception) { }
            }
            return tags;
        }

        private static Feature[] TryGetParents(Feature feature)
        {
            if (feature == null) return null;
            try
            {
                return feature.GetParents();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static Body[] TryGetHoleBodies(HolePackage hole)
        {
            if (hole == null) return new Body[0];
            try
            {
                return SimpleFeatureVerification.GetFeatureBodies(hole);
            }
            catch (Exception)
            {
                return new Body[0];
            }
        }

        private static List<object> CollectSortedJournalIds(IEnumerable<NXObject> objects)
        {
            List<string> ids = new List<string>();
            if (objects != null)
            {
                foreach (NXObject item in objects)
                {
                    if (item == null) continue;
                    try
                    {
                        string jid = item.JournalIdentifier;
                        if (!String.IsNullOrEmpty(jid)) ids.Add(jid);
                    }
                    catch (Exception) { }
                }
            }
            ids.Sort(StringComparer.Ordinal);
            return ReadSupport.ObjectStrings(ids);
        }

        private static Map BuildLightHoleDefinition(HolePackage hole, string category)
        {
            string featureType = null;
            object isInternal = null;
            bool suppressed = false;
            string containerFeatureId = null;
            try { featureType = hole.FeatureType; }
            catch (Exception) { }
            try { isInternal = hole.IsInternal; }
            catch (Exception) { }
            try { suppressed = hole.Suppressed; }
            catch (Exception) { }
            try
            {
                NXObject container = hole.ContainerFeature as NXObject;
                if (container != null && !String.IsNullOrEmpty(container.JournalIdentifier))
                    containerFeatureId = container.JournalIdentifier;
            }
            catch (Exception) { }

            Map light = new Map(StringComparer.Ordinal)
            {
                { "snapshot_mode", "light" },
                { "category", category },
                { "feature_id", hole.JournalIdentifier },
                { "feature_type", featureType },
                { "is_internal", isInternal },
                { "suppressed", suppressed },
                { "container_feature_id", containerFeatureId },
                { "parent_ids", CollectSortedJournalIds(TryGetParents(hole)) },
                { "body_ids", CollectSortedJournalIds(TryGetHoleBodies(hole)) }
            };

            try
            {
                Point3d[] origins;
                hole.GetOrigins(out origins);
                light["origin_count"] = origins == null ? 0 : origins.Length;
            }
            catch (Exception) { }

            try
            {
                Vector3d[] directions;
                hole.GetDirections(out directions);
                light["direction_count"] = directions == null ? 0 : directions.Length;
            }
            catch (Exception) { }

            return light;
        }

        internal static bool HoleBaselinesEqual(
            Ug11HoleBaseline before,
            Ug11HoleBaseline after,
            string excludeFeatureId,
            out string reason)
        {
            if (before == null || after == null ||
                before.PersistentDefinitions == null || after.PersistentDefinitions == null)
            {
                reason = "hole baseline is unavailable";
                return false;
            }
            SortedDictionary<string, Map> filteredAfter = after.PersistentDefinitions;
            if (!String.IsNullOrEmpty(excludeFeatureId))
            {
                filteredAfter = new SortedDictionary<string, Map>(after.PersistentDefinitions, StringComparer.Ordinal);
                filteredAfter.Remove(excludeFeatureId);
            }
            return PersistentDefinitionsEqual(before.PersistentDefinitions, filteredAfter, out reason);
        }

        internal static bool PersistentDefinitionsEqual(
            SortedDictionary<string, Map> before,
            SortedDictionary<string, Map> after,
            out string reason)
        {
            reason = null;
            if (before == null || after == null)
            {
                reason = "persistent hole definitions are unavailable";
                return false;
            }
            if (before.Count != after.Count)
            {
                reason = "hole feature count changed from " +
                    before.Count.ToString(CultureInfo.InvariantCulture) + " to " +
                    after.Count.ToString(CultureInfo.InvariantCulture);
                return false;
            }
            foreach (KeyValuePair<string, Map> entry in before)
            {
                Map other;
                if (!after.TryGetValue(entry.Key, out other))
                {
                    reason = "existing hole feature missing: " + entry.Key;
                    return false;
                }
                if (!String.Equals(M2Json.CanonicalText(entry.Value),
                    M2Json.CanonicalText(other), StringComparison.Ordinal))
                {
                    reason = "existing hole definition changed: " + entry.Key;
                    return false;
                }
            }
            return true;
        }

        internal static Map ToBodyMeasurementRecord(Ug11BodyMeasure m)
        {
            if (m == null) return null;
            if (m.PublicRecord != null)
            {
                Map copy = new Map(StringComparer.Ordinal);
                foreach (KeyValuePair<string, object> kv in m.PublicRecord)
                {
                    List<object> list = kv.Value as List<object>;
                    copy.Add(kv.Key, list != null ? (object)new List<object>(list) : kv.Value);
                }
                return copy;
            }
            return new Map(StringComparer.Ordinal)
            {
                { "journal_id", m.Id },
                { "is_solid", m.IsSolid },
                { "volume_mm3", m.VolumeMm3.HasValue ? (object)m.VolumeMm3.Value : null },
                { "bbox_mm", ReadSupport.NumberList(m.BboxMm) },
                { "measurement_status", "MEASURED" }
            };
        }

        internal static List<object> ToBodyMeasurementRecords(List<Ug11BodyMeasure> bodies, string omitBodyId)
        {
            List<object> records = new List<object>();
            if (bodies == null) return records;
            foreach (Ug11BodyMeasure body in bodies)
            {
                if (body == null) continue;
                if (omitBodyId == null || !String.Equals(body.Id, omitBodyId, StringComparison.Ordinal))
                    records.Add(ToBodyMeasurementRecord(body));
            }
            return records;
        }

        internal static bool VerifyBodyEffect(
            List<Ug11BodyMeasure> bodiesBefore,
            string targetBodyId,
            string targetBodyTag,
            List<Ug11BodyMeasure> affected,
            List<Ug11BodyMeasure> bodiesAfter,
            Dictionary<string, string> fingerprintsBefore,
            Dictionary<string, string> fingerprintsAfter,
            out Map evidence)
        {
            return VerifyBodyEffect(bodiesBefore, targetBodyId, targetBodyTag, affected, bodiesAfter,
                fingerprintsBefore, fingerprintsAfter, null, null, out evidence);
        }

        internal static bool VerifyBodyEffect(
            List<Ug11BodyMeasure> bodiesBefore,
            string targetBodyId,
            string targetBodyTag,
            List<Ug11BodyMeasure> affected,
            List<Ug11BodyMeasure> bodiesAfter,
            Dictionary<string, string> fingerprintsBefore,
            Dictionary<string, string> fingerprintsAfter,
            Dictionary<string, string> sessionSigsBefore,
            Dictionary<string, string> sessionSigsAfter,
            out Map evidence)
        {
            Ug11BodyMeasure prior = FindBodyMeasureOrNull(bodiesBefore, targetBodyId);
            double? volume = Ug11ExtrudeSupport.AggregateBodyVolume(affected);
            bool oneSolid = affected != null && affected.Count == 1 && affected[0] != null &&
                affected[0].IsSolid && !String.IsNullOrEmpty(targetBodyTag) &&
                String.Equals(affected[0].TagText, targetBodyTag, StringComparison.Ordinal);
            bool reduced = prior != null && prior.VolumeMm3.HasValue && volume.HasValue && volume.Value > 0.0 &&
                volume.Value < prior.VolumeMm3.Value - Ug11ExtrudeSupport.ValueTolerance(volume.Value, prior.VolumeMm3.Value);

            Map otherBodies;
            bool nonTarget;
            if (sessionSigsBefore != null && sessionSigsAfter != null)
            {
                nonTarget = Ug11ExtrudeSupport.NonTargetBodiesMatch(
                    fingerprintsBefore, fingerprintsAfter, sessionSigsBefore, sessionSigsAfter,
                    targetBodyTag, affected, out otherBodies);
            }
            else
            {
                nonTarget = VerifyNonTargetFingerprints(
                    fingerprintsBefore, fingerprintsAfter, targetBodyTag, affected, out otherBodies);
            }

            bool count = bodiesBefore != null && bodiesAfter != null && bodiesAfter.Count == bodiesBefore.Count;
            bool match = oneSolid && reduced && nonTarget && count;
            evidence = new Map(StringComparer.Ordinal)
            {
                { "status", match ? "VERIFIED" : "MISMATCH" },
                { "one_target_solid", oneSolid },
                { "target_volume_before_mm3", prior == null ? null : (object)prior.VolumeMm3 },
                { "target_volume_after_mm3", volume.HasValue ? (object)volume.Value : null },
                { "target_volume_reduced", reduced },
                { "body_count_preserved", count },
                { "non_target_bodies", otherBodies }
            };
            return match;
        }

        internal static Dictionary<string, double[]> CapturePoints(Part workPart)
        {
            if (workPart == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Work Part is unavailable for point capture");
            Dictionary<string, double[]> result = new Dictionary<string, double[]>(StringComparer.Ordinal);
            NXOpen.Point[] points = workPart.Points.ToArray();
            if (points == null) return result;
            foreach (NXOpen.Point p in points)
            {
                if (p == null) continue;
                Point3d c = p.Coordinates;
                result[p.Tag.ToString()] = new double[]
                {
                    ReadSupport.CleanZero(c.X),
                    ReadSupport.CleanZero(c.Y),
                    ReadSupport.CleanZero(c.Z)
                };
            }
            return result;
        }

        internal static HashSet<string> CaptureDirectionTags(Part workPart)
        {
            if (workPart == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Work Part is unavailable for direction capture");
            HashSet<string> result = new HashSet<string>(StringComparer.Ordinal);
            NXOpen.Direction[] directions = workPart.Directions.ToArray();
            if (directions == null) return result;
            foreach (NXOpen.Direction d in directions)
            {
                if (d != null) result.Add(d.Tag.ToString());
            }
            return result;
        }

        internal static bool HelpersMatch(
            Dictionary<string, double[]> pointsBefore,
            Dictionary<string, double[]> pointsAfter,
            HashSet<string> directionsBefore,
            HashSet<string> directionsAfter,
            string allowedPointTag,
            string allowedSourcePointTag,
            string allowedDirectionTag)
        {
            if (pointsBefore == null || pointsAfter == null ||
                directionsBefore == null || directionsAfter == null)
                return false;

            foreach (KeyValuePair<string, double[]> row in pointsBefore)
            {
                double[] actual;
                if (!pointsAfter.TryGetValue(row.Key, out actual) ||
                    row.Value == null || actual == null ||
                    row.Value.Length != 3 || actual.Length != 3 ||
                    row.Value[0] != actual[0] || row.Value[1] != actual[1] || row.Value[2] != actual[2])
                {
                    return false;
                }
            }

            foreach (string key in pointsAfter.Keys)
            {
                if (!pointsBefore.ContainsKey(key) &&
                    !String.Equals(key, allowedPointTag, StringComparison.Ordinal) &&
                    !String.Equals(key, allowedSourcePointTag, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            foreach (string dirTag in directionsBefore)
            {
                if (!directionsAfter.Contains(dirTag)) return false;
            }
            foreach (string dirTag in directionsAfter)
            {
                if (!directionsBefore.Contains(dirTag) &&
                    !String.Equals(dirTag, allowedDirectionTag, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private static bool PositiveMm(double value)
        {
            return ReadSupport.IsFinite(value) && value > 0.0 && value <= MaxCoordinateMm;
        }

        private static string TryGetEnvironmentValue(Session session, string name)
        {
            if (session != null)
            {
                try
                {
                    string sessionValue = session.GetEnvironmentVariableValue(name);
                    if (!String.IsNullOrWhiteSpace(sessionValue)) return sessionValue;
                }
                catch { }
            }
            return Environment.GetEnvironmentVariable(name);
        }

        private static Map BuildDefinitionEvidence(M3HoleRequest request, Map nativeDef, List<string> failedFields)
        {
            return new Map(StringComparer.Ordinal)
            {
                { "status", failedFields.Count == 0 ? "VERIFIED" : "MISMATCH" },
                { "failed_fields", ReadSupport.ObjectStrings(failedFields) },
                { "native_definition", nativeDef },
                { "thread_geometry", request != null && request.Kind == "threaded"
                    ? "symbolic; no physical thread geometry" : null }
            };
        }

        private static void RequireValue(Map data, string key, object expected, List<string> failures)
        {
            object actual;
            if (data == null || !data.TryGetValue(key, out actual) || !Object.Equals(actual, expected))
                failures.Add(key);
        }

        private static void RequireNumber(Map data, string key, double expected, double tolerance, List<string> failures)
        {
            object raw;
            double actual;
            if (data == null || !data.TryGetValue(key, out raw) ||
                !Ug11ExtrudeSupport.TryFiniteNumber(raw, out actual) ||
                Math.Abs(actual - expected) > tolerance)
            {
                failures.Add(key);
            }
        }

        private static void RequireVector(Map data, string key, double[] expected, double tolerance, List<string> failures)
        {
            double[] actual;
            if (!TryGetDoubleArray(data, key, 3, out actual) ||
                expected == null || expected.Length != 3 ||
                Math.Abs(actual[0] - expected[0]) > tolerance ||
                Math.Abs(actual[1] - expected[1]) > tolerance ||
                Math.Abs(actual[2] - expected[2]) > tolerance)
            {
                failures.Add(key);
            }
        }

        private static bool PlaneMatches(double[] origin, double[] normal, double[] expectedPoint, double[] axis)
        {
            if (origin == null || origin.Length != 3 || normal == null || normal.Length != 3 ||
                expectedPoint == null || expectedPoint.Length != 3 || axis == null || axis.Length != 3)
                return false;
            double n = Math.Sqrt(normal[0] * normal[0] + normal[1] * normal[1] + normal[2] * normal[2]);
            if (!ReadSupport.IsFinite(n) || n <= 1e-12) return false;
            double dot = (normal[0] * axis[0] + normal[1] * axis[1] + normal[2] * axis[2]) / n;
            double offset = ((origin[0] - expectedPoint[0]) * normal[0] +
                (origin[1] - expectedPoint[1]) * normal[1] +
                (origin[2] - expectedPoint[2]) * normal[2]) / n;
            return ReadSupport.IsFinite(dot) && ReadSupport.IsFinite(offset) &&
                Math.Abs(dot) >= 1.0 - NormalDotTolerance && Math.Abs(offset) <= LinearToleranceMm;
        }

        private static Dictionary<string, Map> IndexCurveInventory(
            List<Map> rows,
            List<object> publicRows,
            List<string> violations,
            string label)
        {
            Dictionary<string, Map> byTag = new Dictionary<string, Map>(StringComparer.Ordinal);
            if (rows == null)
            {
                violations.Add("missing_curve_inventory:" + label);
                return byTag;
            }
            foreach (Map row in rows)
            {
                if (row == null)
                {
                    violations.Add("null_curve_entry:" + label);
                    continue;
                }
                string tag = ReadString(row, "tag");
                if (String.IsNullOrEmpty(tag) || byTag.ContainsKey(tag))
                {
                    violations.Add("duplicate_or_empty_curve_tag:" + label);
                    continue;
                }
                byTag.Add(tag, row);
                publicRows.Add(new Map(StringComparer.Ordinal)
                {
                    { "tag", tag },
                    { "id", ReadString(row, "id") },
                    { "type", ReadString(row, "type") },
                    { "native_geometry_record", ReadString(row, "native_geometry_record") }
                });
            }
            return byTag;
        }

        private static Map BuildPersistentHoleDefinition(Map actual)
        {
            Map stable = new Map(StringComparer.Ordinal);
            foreach (string key in PersistentHoleScalarKeys)
            {
                if (actual.ContainsKey(key))
                    stable.Add(key, StripTransientTags(actual[key]));
            }

            foreach (string key in new string[] { "thread_cylindrical_face", "thread_start_object" })
            {
                if (!actual.ContainsKey(key)) continue;
                Map selected = GetMap(actual, key);
                if (selected == null)
                {
                    stable.Add(key, null);
                    continue;
                }
                Map stableSelection = new Map(StringComparer.Ordinal);
                foreach (string member in new string[] { "type", "origin_mm", "normal", "body_id" })
                {
                    if (selected.ContainsKey(member))
                        stableSelection.Add(member, StripTransientTags(selected[member]));
                }
                stable.Add(key, stableSelection);
            }

            Map faceDefinition = GetMap(actual, "thread_face_definition");
            if (faceDefinition != null)
            {
                Map stableFace = new Map(StringComparer.Ordinal);
                foreach (string member in new string[]
                {
                    "axis_point_mm", "axis_direction", "bbox_mm", "radius_mm",
                    "coaxial_tap_cylinder_count", "listed_by_internal_hole"
                })
                {
                    if (faceDefinition.ContainsKey(member))
                        stableFace.Add(member, StripTransientTags(faceDefinition[member]));
                }
                stable.Add("thread_face_definition", stableFace);
            }

            foreach (string key in new string[] { "hole_ownership", "thread_ownership" })
            {
                Map ownership = GetMap(actual, key);
                if (ownership == null) continue;
                Map stableOwnership = new Map(StringComparer.Ordinal);
                foreach (string member in new string[]
                {
                    "id", "is_internal", "feature_type", "timestamp", "parent_ids", "body_ids"
                })
                {
                    if (ownership.ContainsKey(member))
                        stableOwnership.Add(member, StripTransientTags(ownership[member]));
                }
                stable.Add(key, stableOwnership);
            }

            return stable;
        }

        private static object StripTransientTags(object value)
        {
            if (value == null) return null;
            IDictionary dict = value as IDictionary;
            if (dict != null)
            {
                Map copy = new Map(StringComparer.Ordinal);
                foreach (DictionaryEntry entry in dict)
                {
                    string key = entry.Key as string;
                    if (key == null) continue;
                    if (key.EndsWith("_tag", StringComparison.Ordinal) ||
                        key.EndsWith("_tags", StringComparison.Ordinal))
                        continue;
                    copy[key] = StripTransientTags(entry.Value);
                }
                return copy;
            }
            if (value is double[]) return ((double[])value).Clone();
            if (value is int[]) return ((int[])value).Clone();
            if (value is string[]) return ((string[])value).Clone();
            IList list = value as IList;
            if (list != null)
            {
                List<object> copy = new List<object>(list.Count);
                foreach (object item in list) copy.Add(StripTransientTags(item));
                return copy;
            }
            return value;
        }

        private static bool VerifyNonTargetFingerprints(
            Dictionary<string, string> fingerprintsBefore,
            Dictionary<string, string> fingerprintsAfter,
            string targetBodyTag,
            List<Ug11BodyMeasure> affectedBodies,
            out Map evidence)
        {
            evidence = new Map(StringComparer.Ordinal);
            if (fingerprintsBefore == null || fingerprintsAfter == null || affectedBodies == null)
            {
                evidence.Add("status", "MISMATCH");
                evidence.Add("reason", "before/after body fingerprints or affected bodies are unavailable");
                return false;
            }

            HashSet<string> excludedBefore = new HashSet<string>(StringComparer.Ordinal);
            if (!String.IsNullOrEmpty(targetBodyTag)) excludedBefore.Add(targetBodyTag);
            HashSet<string> excludedAfter = new HashSet<string>(StringComparer.Ordinal);
            foreach (Ug11BodyMeasure body in affectedBodies)
            {
                if (body != null && !String.IsNullOrEmpty(body.TagText))
                    excludedAfter.Add(body.TagText);
            }

            Dictionary<string, string> beforeOther = Ug11BooleanSupport.FilterMap(fingerprintsBefore, excludedBefore);
            Dictionary<string, string> afterOther = Ug11BooleanSupport.FilterMap(fingerprintsAfter, excludedAfter);
            Map comparison;
            bool same = Ug11ExtrudeSupport.BodyFingerprintsEqual(beforeOther, afterOther, out comparison);

            evidence.Add("status", same ? "VERIFIED" : "MISMATCH");
            evidence.Add("comparison", comparison);
            evidence.Add("excluded_target_tag", String.IsNullOrEmpty(targetBodyTag) ? null : (object)targetBodyTag);
            evidence.Add("excluded_feature_output_tags", ReadSupport.ObjectStrings(Ug11ExtrudeSupport.SortedStrings(excludedAfter)));
            evidence.Add("compared_tags", ReadSupport.ObjectStrings(Ug11ExtrudeSupport.SortedStrings(beforeOther.Keys)));
            return same;
        }

        private static Ug11BodyMeasure FindBodyMeasureOrNull(List<Ug11BodyMeasure> bodies, string bodyId)
        {
            if (bodies == null || String.IsNullOrEmpty(bodyId)) return null;
            Ug11BodyMeasure found = null;
            foreach (Ug11BodyMeasure body in bodies)
            {
                if (body == null || !String.Equals(body.Id, bodyId, StringComparison.Ordinal)) continue;
                if (found != null) return null;
                found = body;
            }
            return found;
        }

        private static object GetValue(Map map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) ? value : null;
        }

        private static Map GetMap(Map map, string key)
        {
            return GetValue(map, key) as Map;
        }

        private static string ReadString(Map map, string key)
        {
            return GetValue(map, key) as string;
        }

        private static List<string> ReadStringSequence(Map map, string key)
        {
            object raw = GetValue(map, key);
            if (raw == null) return null;
            IList list = raw as IList;
            if (list == null) return null;
            List<string> result = new List<string>(list.Count);
            foreach (object item in list)
            {
                string s = item as string;
                if (s == null) return null;
                result.Add(s);
            }
            return result;
        }

        private static bool TryGetDoubleArray(Map map, string key, int expectedLength, out double[] values)
        {
            values = null;
            object raw = GetValue(map, key);
            if (raw == null) return false;
            double[] direct = raw as double[];
            if (direct != null)
            {
                if (direct.Length != expectedLength) return false;
                for (int i = 0; i < direct.Length; i++)
                {
                    if (!ReadSupport.IsFinite(direct[i])) return false;
                }
                values = direct;
                return true;
            }
            IList list = raw as IList;
            if (list == null || list.Count != expectedLength) return false;
            double[] parsed = new double[expectedLength];
            for (int i = 0; i < expectedLength; i++)
            {
                if (!Ug11ExtrudeSupport.TryFiniteNumber(list[i], out parsed[i])) return false;
            }
            values = parsed;
            return true;
        }
    }
}
#endif
