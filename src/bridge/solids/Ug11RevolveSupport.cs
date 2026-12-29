using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NXOpen;
using NXOpen.Features;
using NXOpen.GeometricUtilities;
using NxSketchMcp.M2;

internal static class Ug11RevolveSupport
{
    internal const double AxisPlaneToleranceMm = 1.0e-5;
    internal const double AxisDirectionTolerance = 1.0e-6;
    internal const double AngleToleranceDeg = 1.0e-9;
    internal const double MaximumAxisCoordinateMm = 1000000.0;
    private const double MachineEpsilon = 2.2204460492503131e-16;
    private const double StrictMeasureRoundoffMultiplier = 64.0;
    private const double CanonicalUvRoundoffMultiplier = 64.0;
    private const double CanonicalPointRoundoffMultiplier = 64.0;
    private const double CanonicalPointMaxDifferenceMm = 1.0e-7;
    private const double CanonicalNormalComponentRoundoffMultiplier = 64.0;
    private const double CanonicalNormalLengthRoundoffMultiplier = 64.0;
    private const double CanonicalNormalMaxAngleRad = 1.0e-12;
    private const int CanonicalMaxDetailedRoundoffDifferences = 512;
    private const int FingerprintCanonicalDiagnosticMaxSerializedUtf8Bytes = 512 * 1024;
    private const int FingerprintCanonicalDiagnosticEvidenceCopies = 2;
    private const int FingerprintCanonicalDiagnosticMaxChangedTags = 4;

    internal static M3RevolveRequest NormalizeAndValidateRequest(M3RevolveRequest request)
    {
        if (request == null)
            throw new M2ModelException("INVALID_REQUEST", "M3 Revolve request is required");
        if (String.IsNullOrWhiteSpace(request.RevisionId))
            throw new M2ModelException("INVALID_REQUEST", "revision_id is required");
        if (String.IsNullOrWhiteSpace(request.SketchId))
            throw new M2ModelException("INVALID_REQUEST", "M3 Revolve requires sketch_id");

        string mode = String.IsNullOrWhiteSpace(request.Mode) ? null : request.Mode.Trim();
        string profileOutput = String.IsNullOrWhiteSpace(request.ProfileOutput) ? "solid" : request.ProfileOutput.Trim();
        string targetBodyId = String.IsNullOrWhiteSpace(request.TargetBodyId) ? null : request.TargetBodyId.Trim();

        if (mode != "create" && mode != "unite" && mode != "subtract")
            throw new M2ModelException("INVALID_REQUEST", "mode must be create, unite, or subtract");
        if (profileOutput != "solid" && profileOutput != "sheet")
            throw new M2ModelException("INVALID_REQUEST", "profile_output must be solid or sheet");
        if (profileOutput == "sheet" && mode != "create")
            throw new M2ModelException("INVALID_REQUEST", "sheet output is supported only for create Revolve operations");
        if (mode == "create" && targetBodyId != null)
            throw new M2ModelException("INVALID_REQUEST", "create Revolve does not accept target_body_id");
        if (mode != "create" && targetBodyId == null)
            throw new M2ModelException("INVALID_REQUEST", "unite and subtract Revolve require target_body_id");
        if (request.AxisPointMm == null || request.AxisPointMm.Length != 3 ||
            request.AxisDirection == null || request.AxisDirection.Length != 3)
            throw new M2ModelException("INVALID_REQUEST", "axis_point_mm and axis_direction must each contain three values");

        double[] axisPoint = (double[])request.AxisPointMm.Clone();
        double[] axisDir = (double[])request.AxisDirection.Clone();
        for (int i = 0; i < 3; i++)
        {
            Ug11P2ReadSupport.EnsureFinite(axisPoint[i], "axis_point_mm");
            if (Math.Abs(axisPoint[i]) > MaximumAxisCoordinateMm)
                throw new M2ModelException("INVALID_REQUEST", "axis_point_mm coordinates must be within +/-1000000 mm");
            axisPoint[i] = Ug11P2ReadSupport.CleanZero(axisPoint[i]);
            Ug11P2ReadSupport.EnsureFinite(axisDir[i], "axis_direction");
        }
        double scale = Math.Max(Math.Abs(axisDir[0]),
            Math.Max(Math.Abs(axisDir[1]), Math.Abs(axisDir[2])));
        if (scale == 0.0)
            throw new M2ModelException("INVALID_REQUEST", "axis_direction must be nonzero");
        double x = axisDir[0] / scale;
        double y = axisDir[1] / scale;
        double z = axisDir[2] / scale;
        double length = Math.Sqrt(x * x + y * y + z * z);
        if (!Ug11P2ReadSupport.IsFinite(length) || length <= 0.0)
            throw new M2ModelException("INVALID_REQUEST", "axis_direction must be a finite nonzero vector");
        double[] unitDir = new double[]
        {
            Ug11P2ReadSupport.CleanZero(x / length),
            Ug11P2ReadSupport.CleanZero(y / length),
            Ug11P2ReadSupport.CleanZero(z / length)
        };

        Ug11P2ReadSupport.EnsureFinite(request.StartAngleDeg, "start_angle_deg");
        Ug11P2ReadSupport.EnsureFinite(request.EndAngleDeg, "end_angle_deg");
        double cleanStartAngle = Ug11P2ReadSupport.CleanZero(request.StartAngleDeg);
        double cleanEndAngle = Ug11P2ReadSupport.CleanZero(request.EndAngleDeg);
        if (cleanStartAngle < -360.0 || cleanStartAngle > 360.0 ||
            cleanEndAngle < -360.0 || cleanEndAngle > 360.0)
            throw new M2ModelException("INVALID_REQUEST", "start_angle_deg and end_angle_deg must be in [-360, 360]");
        double span = cleanEndAngle - cleanStartAngle;
        if (!Ug11P2ReadSupport.IsFinite(span) || Math.Abs(span) <= AngleToleranceDeg || Math.Abs(span) > 360.0)
            throw new M2ModelException("INVALID_REQUEST", "signed angle span must be nonzero and have magnitude at most 360 degrees");

        string[] curveIds = null;
        if (request.CurveIds != null)
        {
            if (request.CurveIds.Length == 0 || request.CurveIds.Length > 256)
                throw new M2ModelException("INVALID_REQUEST", "curve_ids must contain between 1 and 256 unique non-empty curve ids");
            curveIds = new string[request.CurveIds.Length];
            HashSet<string> seenCurveIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < request.CurveIds.Length; i++)
            {
                string rawCurveId = request.CurveIds[i];
                if (String.IsNullOrWhiteSpace(rawCurveId))
                    throw new M2ModelException("INVALID_REQUEST", "curve_ids entries must be non-empty strings");
                string trimmedCurveId = rawCurveId.Trim();
                if (!seenCurveIds.Add(trimmedCurveId))
                    throw new M2ModelException("INVALID_REQUEST", "curve_ids must contain unique curve ids");
                curveIds[i] = trimmedCurveId;
            }
        }

        return new M3RevolveRequest
        {
            RevisionId = request.RevisionId,
            SketchId = request.SketchId.Trim(),
            Mode = mode,
            ProfileOutput = profileOutput,
            AxisPointMm = axisPoint,
            AxisDirection = unitDir,
            StartAngleDeg = cleanStartAngle,
            EndAngleDeg = cleanEndAngle,
            CurveIds = curveIds,
            TargetBodyId = targetBodyId,
            FeatureName = request.FeatureName
        };
    }

    internal static M3RevolveRequest CloneRequest(M3RevolveRequest request)
    {
        if (request == null) return null;
        return new M3RevolveRequest
        {
            RevisionId = request.RevisionId,
            SketchId = request.SketchId,
            Mode = request.Mode,
            ProfileOutput = request.ProfileOutput,
            AxisPointMm = request.AxisPointMm == null ? null : (double[])request.AxisPointMm.Clone(),
            AxisDirection = request.AxisDirection == null ? null : (double[])request.AxisDirection.Clone(),
            StartAngleDeg = request.StartAngleDeg,
            EndAngleDeg = request.EndAngleDeg,
            CurveIds = request.CurveIds == null ? null : (string[])request.CurveIds.Clone(),
            TargetBodyId = request.TargetBodyId,
            FeatureName = request.FeatureName
        };
    }

    internal static void ComputeNativeAngles(M3RevolveRequest request, out double start, out double end)
    {
        if (request.EndAngleDeg > request.StartAngleDeg)
        {
            start = Ug11P2ReadSupport.CleanZero(request.StartAngleDeg);
            end = Ug11P2ReadSupport.CleanZero(request.EndAngleDeg);
        }
        else
        {
            start = Ug11P2ReadSupport.CleanZero(-request.StartAngleDeg);
            end = Ug11P2ReadSupport.CleanZero(-request.EndAngleDeg);
        }
    }

    internal static double[] ComputeNativeDirection(M3RevolveRequest request)
    {
        double sign = request.EndAngleDeg > request.StartAngleDeg ? 1.0 : -1.0;
        return new double[]
        {
            Ug11P2ReadSupport.CleanZero(request.AxisDirection[0] * sign),
            Ug11P2ReadSupport.CleanZero(request.AxisDirection[1] * sign),
            Ug11P2ReadSupport.CleanZero(request.AxisDirection[2] * sign)
        };
    }

    internal static bool ExactRevolveBodyMeasuresEqual(List<Ug11BodyMeasure> expected, List<Ug11BodyMeasure> actual)
    {
        Dictionary<string, object> ignored;
        return ExactRevolveBodyMeasuresEqual(expected, actual, out ignored);
    }

    internal static bool ExactRevolveBodyMeasuresEqual(List<Ug11BodyMeasure> expected, List<Ug11BodyMeasure> actual,
        out Dictionary<string, object> evidence)
    {
        List<object> beforeRecs = Ug11ExtrudeSupport.BodyMeasureRecords(expected, null);
        List<object> afterRecs = Ug11ExtrudeSupport.BodyMeasureRecords(actual, null);
        Dictionary<string, object> firstMismatch = null;
        bool same = expected != null && actual != null && expected.Count == actual.Count;
        if (!same)
        {
            firstMismatch = new Dictionary<string, object>(StringComparer.Ordinal);
            firstMismatch.Add("field", "body_count");
            firstMismatch.Add("expected", expected == null ? (object)null : expected.Count);
            firstMismatch.Add("actual", actual == null ? (object)null : actual.Count);
        }
        else
        {
            for (int i = 0; i < expected.Count; i++)
            {
                Ug11BodyMeasure left = expected[i];
                Ug11BodyMeasure right = actual[i];
                if (left == null || right == null)
                {
                    same = false;
                    firstMismatch = BuildMeasureMismatch(i, left == null ? null : left.Id,
                        left == null ? null : left.TagText, "body_record",
                        left == null ? "null" : "present", right == null ? "null" : "present", null, null);
                    break;
                }
                if (!String.Equals(left.Id, right.Id, StringComparison.Ordinal))
                {
                    same = false;
                    firstMismatch = BuildMeasureMismatch(i, left.Id, left.TagText, "journal_id",
                        left.Id, right.Id, null, null);
                    break;
                }
                if (!String.Equals(left.TagText, right.TagText, StringComparison.Ordinal))
                {
                    same = false;
                    firstMismatch = BuildMeasureMismatch(i, left.Id, left.TagText, "tag",
                        left.TagText, right.TagText, null, null);
                    break;
                }
                if (left.IsSolid != right.IsSolid)
                {
                    same = false;
                    firstMismatch = BuildMeasureMismatch(i, left.Id, left.TagText, "is_solid",
                        left.IsSolid, right.IsSolid, null, null);
                    break;
                }
                string leftStatus = ReadMeasurementStatus(left.PublicRecord);
                string rightStatus = ReadMeasurementStatus(right.PublicRecord);
                if (!String.Equals(leftStatus, rightStatus, StringComparison.Ordinal))
                {
                    same = false;
                    firstMismatch = BuildMeasureMismatch(i, left.Id, left.TagText, "measurement_status",
                        leftStatus, rightStatus, null, null);
                    break;
                }
                double volDelta, volTol;
                if (!StrictNullableDoubleEqual(left.VolumeMm3, right.VolumeMm3, out volDelta, out volTol))
                {
                    same = false;
                    firstMismatch = BuildMeasureMismatch(i, left.Id, left.TagText, "volume_mm3",
                        left.VolumeMm3.HasValue ? (object)left.VolumeMm3.Value : null,
                        right.VolumeMm3.HasValue ? (object)right.VolumeMm3.Value : null,
                        Ug11P2ReadSupport.IsFinite(volDelta) ? (object)volDelta : null,
                        Ug11P2ReadSupport.IsFinite(volTol) ? (object)volTol : null);
                    break;
                }
                int badBoxIndex;
                double boxDelta, boxTol;
                if (!StrictBboxEqual(left.BboxMm, right.BboxMm, out badBoxIndex, out boxDelta, out boxTol))
                {
                    same = false;
                    string fieldName = badBoxIndex >= 0
                        ? "bbox_mm[" + badBoxIndex.ToString(CultureInfo.InvariantCulture) + "]"
                        : "bbox_mm";
                    object expectedBoxVal = badBoxIndex >= 0 && left.BboxMm != null && badBoxIndex < left.BboxMm.Length
                        ? (object)left.BboxMm[badBoxIndex] : (left.BboxMm == null ? (object)null : left.BboxMm.Length);
                    object actualBoxVal = badBoxIndex >= 0 && right.BboxMm != null && badBoxIndex < right.BboxMm.Length
                        ? (object)right.BboxMm[badBoxIndex] : (right.BboxMm == null ? (object)null : right.BboxMm.Length);
                    firstMismatch = BuildMeasureMismatch(i, left.Id, left.TagText, fieldName,
                        expectedBoxVal, actualBoxVal,
                        Ug11P2ReadSupport.IsFinite(boxDelta) ? (object)boxDelta : null,
                        Ug11P2ReadSupport.IsFinite(boxTol) ? (object)boxTol : null);
                    break;
                }
            }
        }
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence.Add("status", same ? "VERIFIED" : "MISMATCH");
        evidence.Add("before", beforeRecs);
        evidence.Add("after", afterRecs);
        evidence.Add("body_count_before", expected == null ? 0 : expected.Count);
        evidence.Add("body_count_after", actual == null ? 0 : actual.Count);
        evidence.Add("machine_epsilon", MachineEpsilon);
        evidence.Add("roundoff_multiplier", StrictMeasureRoundoffMultiplier);
        evidence.Add("tolerance", "64 * 2^-52 * max(1, |expected|, |actual|) machine-roundoff bound on volume_mm3 and bbox_mm; exact identity/type/status");
        if (firstMismatch != null)
            evidence.Add("first_mismatch", firstMismatch);
        return same;
    }

    private static Dictionary<string, object> BuildMeasureMismatch(int bodyIndex, string bodyId, string bodyTag,
        string field, object expectedValue, object actualValue, object delta, object tolerance)
    {
        Dictionary<string, object> mismatch = new Dictionary<string, object>(StringComparer.Ordinal);
        mismatch.Add("body_index", bodyIndex);
        mismatch.Add("body_id", bodyId);
        mismatch.Add("body_tag", bodyTag);
        mismatch.Add("field", field);
        mismatch.Add("expected", expectedValue);
        mismatch.Add("actual", actualValue);
        if (delta != null) mismatch.Add("delta", delta);
        if (tolerance != null) mismatch.Add("tolerance", tolerance);
        return mismatch;
    }

    private static string ReadMeasurementStatus(Dictionary<string, object> record)
    {
        object value;
        return record != null && record.TryGetValue("measurement_status", out value) && value != null
            ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
    }

    private static bool WithinStrictMeasureRoundoff(double left, double right, out double delta, out double tolerance)
    {
        delta = Double.NaN;
        tolerance = Double.NaN;
        if (!Ug11P2ReadSupport.IsFinite(left) || !Ug11P2ReadSupport.IsFinite(right)) return false;
        delta = Math.Abs(left - right);
        double scale = Math.Max(1.0, Math.Max(Math.Abs(left), Math.Abs(right)));
        tolerance = StrictMeasureRoundoffMultiplier * MachineEpsilon * scale;
        return Ug11P2ReadSupport.IsFinite(delta) && Ug11P2ReadSupport.IsFinite(tolerance) && delta <= tolerance;
    }

    private static bool StrictNullableDoubleEqual(double? left, double? right, out double delta, out double tolerance)
    {
        delta = Double.NaN;
        tolerance = Double.NaN;
        if (left.HasValue != right.HasValue) return false;
        if (!left.HasValue) return true;
        return WithinStrictMeasureRoundoff(left.Value, right.Value, out delta, out tolerance);
    }

    private static bool StrictBboxEqual(double[] left, double[] right, out int mismatchIndex,
        out double delta, out double tolerance)
    {
        mismatchIndex = -1;
        delta = Double.NaN;
        tolerance = Double.NaN;
        if (left == null || right == null) return left == null && right == null;
        if (left.Length != right.Length) return false;
        for (int i = 0; i < left.Length; i++)
        {
            if (!WithinStrictMeasureRoundoff(left[i], right[i], out delta, out tolerance))
            {
                mismatchIndex = i;
                return false;
            }
        }
        return true;
    }

    internal static bool AxisInSketchPlane(Sketch sketch, M3RevolveRequest request,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (sketch == null || request == null || request.AxisPointMm == null || request.AxisDirection == null)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "Sketch or world axis input is unavailable");
            return false;
        }
        Point3d origin = sketch.Origin;
        Matrix3x3 orientation = sketch.Orientation.Element;
        double[] normal = new double[] { orientation.Zx, orientation.Zy, orientation.Zz };
        Ug11P2ReadSupport.Normalize3(normal);
        double[] point = request.AxisPointMm;
        double[] direction = request.AxisDirection;
        double residual = (point[0] - origin.X) * normal[0] +
            (point[1] - origin.Y) * normal[1] + (point[2] - origin.Z) * normal[2];
        double normalDot = direction[0] * normal[0] + direction[1] * normal[1] + direction[2] * normal[2];
        bool matches = Ug11P2ReadSupport.IsFinite(residual) &&
            Math.Abs(residual) <= AxisPlaneToleranceMm &&
            Ug11P2ReadSupport.IsFinite(normalDot) &&
            Math.Abs(normalDot) <= AxisDirectionTolerance;
        evidence.Add("status", matches ? "VERIFIED" : "MISMATCH");
        evidence.Add("sketch_origin_mm", Ug11P2ReadSupport.PointList(origin));
        evidence.Add("sketch_normal", Ug11P2ReadSupport.NumberList(normal));
        evidence.Add("axis_point_mm", Ug11P2ReadSupport.NumberList(point));
        evidence.Add("axis_direction", Ug11P2ReadSupport.NumberList(direction));
        evidence.Add("axis_plane_residual_mm", Ug11P2ReadSupport.CleanZero(residual));
        evidence.Add("axis_direction_normal_dot", Ug11P2ReadSupport.CleanZero(normalDot));
        evidence.Add("point_tolerance_mm", AxisPlaneToleranceMm);
        evidence.Add("direction_tolerance", AxisDirectionTolerance);
        evidence.Add("geometric_rule", "The complete world axis line lies in the selected Sketch plane.");
        return matches;
    }

    internal static double ReadFiniteDouble(Dictionary<string, object> record, string name)
    {
        object value;
        double result;
        if (record == null || !record.TryGetValue(name, out value) ||
            !Ug11ExtrudeSupport.TryFiniteNumber(value, out result))
            throw new M2ModelException("MODEL_READ_FAILED", "F13 axis evidence has no finite " + name);
        return result;
    }

    private static bool IsDegreeUnit(Unit degreeUnit, Unit unit)
    {
        // NX 11 localizes both Unit.Abbreviation and Unit.Name via nat110 under non-English
        // UGII_LANG (e.g. simpl_chinese: "度" / "度数"); native Tag identity and JournalIdentifier
        // ("Degrees") remain locale-invariant.
        return degreeUnit != null && unit != null &&
            unit.Tag == degreeUnit.Tag &&
            String.Equals(unit.JournalIdentifier, "Degrees", StringComparison.Ordinal);
    }

    internal static bool DegreeExpressionMatches(Part part, Expression expression, double expected)
    {
        if (part == null || expression == null || expression.Units == null ||
            !Ug11P2ReadSupport.IsFinite(expected) || !Ug11P2ReadSupport.IsFinite(expression.Value))
            return false;
        Unit degreeUnit = part.UnitCollection.FindObject("Degrees");
        if (!IsDegreeUnit(degreeUnit, expression.Units))
            return false;
        double rhs;
        if (!Double.TryParse(expression.RightHandSide, NumberStyles.Float, CultureInfo.InvariantCulture, out rhs) ||
            !Ug11P2ReadSupport.IsFinite(rhs))
            return false;
        double canonicalExpected = expected == 0.0 ? 0.0 : expected;
        double canonicalRhs = rhs == 0.0 ? 0.0 : rhs;
        double canonicalValue = expression.Value == 0.0 ? 0.0 : expression.Value;
        return Ug11ExtrudeSupport.NearlyEqual(canonicalExpected, canonicalRhs) &&
            Ug11ExtrudeSupport.NearlyEqual(canonicalExpected, canonicalValue);
    }

    internal static Dictionary<string, object> InactiveExpressionDiagnostic(Expression expression)
    {
        if (expression == null)
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "available", false },
                { "role", "inactive NoOffset default; not a persistent feature parameter" }
            };
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "available", true },
            { "name", expression.Name },
            { "right_hand_side", expression.RightHandSide },
            { "value", expression.Value == 0.0 ? 0.0 : expression.Value },
            { "unit", expression.Units == null ? null : expression.Units.Abbreviation },
            { "role", "inactive NoOffset default; diagnostic only, not a persistent feature parameter" }
        };
    }

    private sealed class RevolveBuilderReadback
    {
        internal bool BuilderAvailable;
        internal bool AxisAvailable;
        internal Dictionary<string, object> SectionEvidence;
        internal Point3d ActualAxisPoint;
        internal double[] ActualAxisDirection;
        internal string AxisTag;
        internal string AxisPointTag;
        internal string AxisDirectionTag;
        internal string StartTrimType;
        internal string EndTrimType;
        internal string StartExpressionName;
        internal string EndExpressionName;
        internal double StartValue;
        internal double EndValue;
        internal string StartUnitAbbreviation;
        internal string EndUnitAbbreviation;
        internal bool StartUnitIsDegrees;
        internal bool EndUnitIsDegrees;
        internal bool SymmetricOption;
        internal double Tolerance;
        internal string ActualOffsetOption;
        internal Dictionary<string, object> InactiveOffsetStartDiag;
        internal Dictionary<string, object> InactiveOffsetEndDiag;
        internal string ActualBodyType;
        internal string ActualBooleanType;
        internal List<string> TargetBodyIds;
        internal List<string> TargetBodyTags;
        internal bool TargetsContainNull;
    }

    internal static bool RevolveDefinitionMatches(
        Part part,
        Feature revolveFeature,
        Sketch sketch,
        M3RevolveRequest request,
        Body expectedTargetBody,
        string expectedTargetBodyId,
        string expectedAxisTag,
        string expectedAxisPointTag,
        string expectedAxisDirectionTag,
        Dictionary<string, object> expectedProfileAnalysis,
        List<object> expressionsAfter,
        string cleanupErrorCode,
        out Dictionary<string, object> evidence,
        out List<object> expectedNewExpressionRecords,
        out HashSet<string> expectedNewExpressionNames)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        expectedNewExpressionRecords = new List<object>();
        expectedNewExpressionNames = new HashSet<string>(StringComparer.Ordinal);
        if (part == null || revolveFeature == null || sketch == null || request == null)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "retained F13 request, committed Revolve feature, or sketch is unavailable");
            return false;
        }

        bool hasCurveSubset = request.CurveIds != null && request.CurveIds.Length > 0;

        // Read committed feature parents and persistent expressions BEFORE opening
        // RevolveBuilder so builder-local dormant expressions cannot pollute membership.
        Feature[] parents = revolveFeature.GetParents();
        if (parents == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Revolve parent feature list returned null");
        List<object> parentIds = new List<object>(parents.Length);
        bool sketchParent = false;
        foreach (Feature parent in parents)
        {
            if (parent == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Revolve parent feature list contains null");
            string parentId = Ug11P2ReadSupport.RequiredJournalId(parent, "Revolve parent feature");
            parentIds.Add(parentId);
            if (sketch.Feature != null && parent.Tag.Equals(sketch.Feature.Tag))
                sketchParent = true;
        }

        Expression[] nativeFeatureExpressions = revolveFeature.GetExpressions();
        if (nativeFeatureExpressions == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Revolve.GetExpressions returned null");
        Dictionary<string, Expression> nativeByName = new Dictionary<string, Expression>(StringComparer.Ordinal);
        bool featureExpressionListClean = true;
        foreach (Expression expr in nativeFeatureExpressions)
        {
            if (expr == null || String.IsNullOrEmpty(expr.Name))
            {
                featureExpressionListClean = false;
                continue;
            }
            string normalizedName = expr.Name.Normalize(NormalizationForm.FormC);
            if (nativeByName.ContainsKey(normalizedName)) featureExpressionListClean = false;
            else nativeByName.Add(normalizedName, expr);
        }

        Unit degreeUnit = part.UnitCollection.FindObject("Degrees");
        RevolveBuilderReadback rb = Ug11P2ReadSupport.ReadWithUndoMark(part, cleanupErrorCode, delegate
        {
            RevolveBuilderReadback data = new RevolveBuilderReadback();
            data.TargetBodyIds = new List<string>();
            data.TargetBodyTags = new List<string>();
            RevolveBuilder builder = null;
            try
            {
                builder = part.Features.CreateRevolveBuilder(revolveFeature);
                if (builder == null || builder.Section == null ||
                    builder.Limits == null || builder.FeatureOptions == null || builder.BooleanOperation == null)
                {
                    data.BuilderAvailable = false;
                    return data;
                }
                data.BuilderAvailable = true;
                try
                {
                    data.SectionEvidence = hasCurveSubset
                        ? V2SketchProfileAnalyzer.AnalyzeF12SectionDomain(part, sketch, builder.Section, request.CurveIds)
                        : V2SketchProfileAnalyzer.AnalyzeF12SectionDomain(part, sketch, builder.Section);
                }
                catch (V2SketchProfileAnalyzer.SectionCleanupException ex)
                {
                    throw Ug11ExtrudeSupport.AnalysisStateUnknown(
                        "NX Revolve Section verification could not prove temporary Section cleanup restored the Work Part", ex);
                }
                catch (Exception)
                {
                    data.SectionEvidence = null;
                }

                Axis axis = builder.Axis;
                if (axis == null || axis.Point == null || axis.Direction == null)
                {
                    data.AxisAvailable = false;
                    return data;
                }
                data.AxisAvailable = true;
                data.ActualAxisPoint = axis.Point.Coordinates;
                Vector3d vec = axis.Direction.Vector;
                data.ActualAxisDirection = new double[] { vec.X, vec.Y, vec.Z };
                data.AxisTag = axis.Tag.ToString();
                data.AxisPointTag = axis.Point.Tag.ToString();
                data.AxisDirectionTag = axis.Direction.Tag.ToString();

                Limits limits = builder.Limits;
                Extend start = limits.StartExtend;
                Extend end = limits.EndExtend;
                data.SymmetricOption = limits.SymmetricOption;
                data.StartTrimType = start == null ? null : start.TrimType.ToString();
                data.EndTrimType = end == null ? null : end.TrimType.ToString();
                Expression startExpr = start != null && start.TrimType == Extend.ExtendType.Value ? start.Value : null;
                Expression endExpr = end != null && end.TrimType == Extend.ExtendType.Value ? end.Value : null;
                data.StartExpressionName = startExpr == null || String.IsNullOrEmpty(startExpr.Name)
                    ? null : startExpr.Name.Normalize(NormalizationForm.FormC);
                data.EndExpressionName = endExpr == null || String.IsNullOrEmpty(endExpr.Name)
                    ? null : endExpr.Name.Normalize(NormalizationForm.FormC);
                data.StartValue = startExpr == null ? Double.NaN : startExpr.Value;
                data.EndValue = endExpr == null ? Double.NaN : endExpr.Value;
                data.StartUnitAbbreviation = startExpr == null || startExpr.Units == null ? null : startExpr.Units.Abbreviation;
                data.EndUnitAbbreviation = endExpr == null || endExpr.Units == null ? null : endExpr.Units.Abbreviation;
                data.StartUnitIsDegrees = startExpr != null && IsDegreeUnit(degreeUnit, startExpr.Units);
                data.EndUnitIsDegrees = endExpr != null && IsDegreeUnit(degreeUnit, endExpr.Units);

                data.Tolerance = builder.Tolerance;
                FeatureOffset offset = builder.Offset;
                data.ActualOffsetOption = offset == null ? null : offset.Option.ToString();
                data.InactiveOffsetStartDiag = InactiveExpressionDiagnostic(offset == null ? null : offset.StartOffset);
                data.InactiveOffsetEndDiag = InactiveExpressionDiagnostic(offset == null ? null : offset.EndOffset);

                data.ActualBodyType = builder.FeatureOptions.BodyType.ToString();
                data.ActualBooleanType = builder.BooleanOperation.Type.ToString();
                Body[] targetBodies = builder.BooleanOperation.GetTargetBodies();
                if (targetBodies != null)
                {
                    foreach (Body target in targetBodies)
                    {
                        if (target == null)
                        {
                            data.TargetsContainNull = true;
                            continue;
                        }
                        data.TargetBodyIds.Add(Ug11P2ReadSupport.RequiredJournalId(target, "Revolve Boolean target"));
                        data.TargetBodyTags.Add(target.Tag.ToString());
                    }
                }
                return data;
            }
            catch (V2SketchProfileAnalyzer.SectionCleanupException ex)
            {
                throw Ug11ExtrudeSupport.AnalysisStateUnknown(
                    "NX Revolve Section verification could not prove temporary Section cleanup restored the Work Part", ex);
            }
            finally
            {
                if (builder != null)
                {
                    try { builder.Destroy(); }
                    catch (Exception ex)
                    {
                        throw Ug11ExtrudeSupport.AnalysisStateUnknown(
                            "NX Revolve readback builder cleanup could not be verified", ex);
                    }
                }
            }
        });

        if (!rb.BuilderAvailable || !rb.AxisAvailable || rb.TargetsContainNull)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", rb.TargetsContainNull
                ? "NX Revolve returned a null Boolean target"
                : !rb.BuilderAvailable
                    ? "Revolve builder readback was incomplete"
                    : "NX Revolve returned no point-direction Axis");
            return false;
        }

        Dictionary<string, object> sectionComparisonEvidence;
        bool sectionMatches = false;
        if (expectedProfileAnalysis != null && rb.SectionEvidence != null)
        {
            sectionMatches = PreparedProfileSectionMatches(expectedProfileAnalysis,
                rb.SectionEvidence, out sectionComparisonEvidence);
        }
        else
        {
            sectionComparisonEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
            sectionComparisonEvidence.Add("status", "SKIPPED_S01");
            sectionComparisonEvidence.Add("expected_input_domain_fingerprint", null);
            sectionComparisonEvidence.Add("actual_input_domain_fingerprint", null);
            sectionComparisonEvidence.Add("expected_section_output_domain_fingerprint", null);
            sectionComparisonEvidence.Add("actual_section_output_domain_fingerprint", null);
            sectionComparisonEvidence.Add("output_domain_fingerprint_matches_prepare", false);
        }

        double[] actualDirection = (double[])rb.ActualAxisDirection.Clone();
        Ug11P2ReadSupport.Normalize3(actualDirection);
        double[] expectedDirection = ComputeNativeDirection(request);
        bool axisPointMatches = Ug11P2ReadSupport.PointNearArray(rb.ActualAxisPoint, request.AxisPointMm, AxisPlaneToleranceMm);
        bool axisDirectionMatches = Ug11P2ReadSupport.VectorNearArray(actualDirection, expectedDirection, AxisDirectionTolerance);
        bool helperIdentityProvided = !String.IsNullOrEmpty(expectedAxisTag) ||
            !String.IsNullOrEmpty(expectedAxisPointTag) || !String.IsNullOrEmpty(expectedAxisDirectionTag);
        bool helperIdentityMatches = !String.IsNullOrEmpty(expectedAxisTag) &&
            !String.IsNullOrEmpty(expectedAxisPointTag) && !String.IsNullOrEmpty(expectedAxisDirectionTag) &&
            String.Equals(rb.AxisTag, expectedAxisTag, StringComparison.Ordinal) &&
            String.Equals(rb.AxisPointTag, expectedAxisPointTag, StringComparison.Ordinal) &&
            String.Equals(rb.AxisDirectionTag, expectedAxisDirectionTag, StringComparison.Ordinal);
        bool helperIdentityOk = !helperIdentityProvided || helperIdentityMatches;

        double expectedNativeStart, expectedNativeEnd;
        ComputeNativeAngles(request, out expectedNativeStart, out expectedNativeEnd);

        if (!String.IsNullOrEmpty(rb.StartExpressionName))
            expectedNewExpressionNames.Add(rb.StartExpressionName);
        if (!String.IsNullOrEmpty(rb.EndExpressionName))
            expectedNewExpressionNames.Add(rb.EndExpressionName);

        Expression persistentStartExpr = null;
        Expression persistentEndExpr = null;
        if (!String.IsNullOrEmpty(rb.StartExpressionName))
            nativeByName.TryGetValue(rb.StartExpressionName, out persistentStartExpr);
        if (!String.IsNullOrEmpty(rb.EndExpressionName))
            nativeByName.TryGetValue(rb.EndExpressionName, out persistentEndExpr);

        bool startMatches = String.Equals(rb.StartTrimType, "Value", StringComparison.Ordinal) &&
            rb.StartUnitIsDegrees &&
            Ug11ExtrudeSupport.NearlyEqual(rb.StartValue, expectedNativeStart) &&
            (persistentStartExpr == null || DegreeExpressionMatches(part, persistentStartExpr, expectedNativeStart));
        bool endMatches = String.Equals(rb.EndTrimType, "Value", StringComparison.Ordinal) &&
            rb.EndUnitIsDegrees &&
            Ug11ExtrudeSupport.NearlyEqual(rb.EndValue, expectedNativeEnd) &&
            (persistentEndExpr == null || DegreeExpressionMatches(part, persistentEndExpr, expectedNativeEnd));

        bool expressionMembershipMatches = featureExpressionListClean &&
            expectedNewExpressionNames.Count == 2 &&
            nativeByName.Count == 2 &&
            Ug11ExtrudeSupport.SetEquals(new HashSet<string>(nativeByName.Keys, StringComparer.Ordinal), expectedNewExpressionNames);

        bool snapshotRowsMatch = true;
        Dictionary<string, Dictionary<string, object>> snapshotByName = null;
        if (expressionsAfter != null)
        {
            snapshotByName = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
            foreach (object item in expressionsAfter)
            {
                Dictionary<string, object> row = item as Dictionary<string, object>;
                object rawName;
                if (row == null || !row.TryGetValue("name", out rawName) || rawName == null)
                {
                    snapshotRowsMatch = false;
                    continue;
                }
                string normalizedName = Convert.ToString(rawName, CultureInfo.InvariantCulture).Normalize(NormalizationForm.FormC);
                if (snapshotByName.ContainsKey(normalizedName)) snapshotRowsMatch = false;
                else snapshotByName.Add(normalizedName, row);
            }
        }

        List<string> orderedNames = Ug11ExtrudeSupport.SortedStrings(expectedNewExpressionNames);
        foreach (string name in orderedNames)
        {
            Expression expr;
            if (!nativeByName.TryGetValue(name, out expr))
            {
                snapshotRowsMatch = false;
                continue;
            }
            Dictionary<string, object> record = Ug11ExtrudeSupport.BuildNumberExpressionRecord(expr);
            expectedNewExpressionRecords.Add(record);
            if (snapshotByName != null)
            {
                Dictionary<string, object> snapRow;
                if (!snapshotByName.TryGetValue(name, out snapRow) ||
                    !String.Equals(M2Json.CanonicalText(record), M2Json.CanonicalText(snapRow), StringComparison.Ordinal))
                    snapshotRowsMatch = false;
            }
        }

        bool symmetricMatches = !rb.SymmetricOption;
        bool toleranceMatches = Ug11P2ReadSupport.IsFinite(rb.Tolerance) && rb.Tolerance > 0.0;
        bool offsetMatches = String.Equals(rb.ActualOffsetOption, "NoOffset", StringComparison.Ordinal);

        string expectedBodyType = String.Equals(request.ProfileOutput, "sheet", StringComparison.Ordinal) ? "Sheet" : "Solid";
        bool bodyTypeMatches = String.Equals(expectedBodyType, rb.ActualBodyType, StringComparison.Ordinal);

        string expectedBoolean = request.Mode == "create" ? "Create" : request.Mode == "unite" ? "Unite" : "Subtract";
        bool booleanMatches = String.Equals(expectedBoolean, rb.ActualBooleanType, StringComparison.Ordinal);

        bool targetsMatch;
        if (request.Mode == "create")
        {
            targetsMatch = rb.TargetBodyIds.Count == 0;
        }
        else
        {
            targetsMatch = expectedTargetBody != null && !String.IsNullOrEmpty(expectedTargetBodyId) &&
                rb.TargetBodyIds.Count == 1 && rb.TargetBodyTags.Count == 1 &&
                String.Equals(rb.TargetBodyTags[0], expectedTargetBody.Tag.ToString(), StringComparison.Ordinal) &&
                String.Equals(rb.TargetBodyIds[0], expectedTargetBodyId, StringComparison.Ordinal);
        }

        Dictionary<string, object> axisPlane;
        bool axisInPlane = AxisInSketchPlane(sketch, request, out axisPlane);

        // S01 light verification: whole-sketch section domain match, rigid expression count == 2,
        // canonical snapshot row matching, and exact 0.001 tolerance are diagnostic only.
        bool matched = axisPointMatches && axisDirectionMatches && helperIdentityOk &&
            startMatches && endMatches &&
            symmetricMatches && toleranceMatches && offsetMatches &&
            bodyTypeMatches && booleanMatches && targetsMatch && sketchParent && axisInPlane;

        evidence.Add("status", matched ? "VERIFIED" : "MISMATCH");
        evidence.Add("verification_mode", "S01_light");
        evidence.Add("section_domain_lock_skipped", true);
        evidence.Add("expression_count_lock_skipped", true);
        evidence.Add("exact_tolerance_lock_skipped", true);
        evidence.Add("curve_ids", hasCurveSubset ? Ug11P2ReadSupport.ObjectStrings(request.CurveIds) : null);
        evidence.Add("feature_id", Ug11P2ReadSupport.RequiredJournalId(revolveFeature, "Revolve feature"));
        evidence.Add("native_feature_type", revolveFeature.FeatureType);
        evidence.Add("section_domain", rb.SectionEvidence);
        evidence.Add("section_domain_comparison", sectionComparisonEvidence);
        evidence.Add("section_domain_matches_prepare", sectionMatches);
        evidence.Add("expected_input_domain_fingerprint", sectionComparisonEvidence["expected_input_domain_fingerprint"]);
        evidence.Add("actual_input_domain_fingerprint", sectionComparisonEvidence["actual_input_domain_fingerprint"]);
        evidence.Add("expected_section_output_domain_fingerprint", sectionComparisonEvidence["expected_section_output_domain_fingerprint"]);
        evidence.Add("actual_section_output_domain_fingerprint", sectionComparisonEvidence["actual_section_output_domain_fingerprint"]);
        evidence.Add("section_output_domain_fingerprint_matches_prepare_diagnostic_only",
            sectionComparisonEvidence["output_domain_fingerprint_matches_prepare"]);
        evidence.Add("axis_point_mm", Ug11P2ReadSupport.PointList(rb.ActualAxisPoint));
        evidence.Add("expected_axis_point_mm", Ug11P2ReadSupport.NumberList(request.AxisPointMm));
        evidence.Add("axis_direction", Ug11P2ReadSupport.NumberList(actualDirection));
        evidence.Add("expected_native_axis_direction", Ug11P2ReadSupport.NumberList(expectedDirection));
        evidence.Add("axis_point_matches", axisPointMatches);
        evidence.Add("axis_direction_matches", axisDirectionMatches);
        evidence.Add("axis_tag", rb.AxisTag);
        evidence.Add("axis_point_tag", rb.AxisPointTag);
        evidence.Add("axis_direction_tag", rb.AxisDirectionTag);
        evidence.Add("axis_helpers_match_committed_feature", helperIdentityMatches);
        evidence.Add("requested_start_angle_deg", Ug11P2ReadSupport.CleanZero(request.StartAngleDeg));
        evidence.Add("requested_end_angle_deg", Ug11P2ReadSupport.CleanZero(request.EndAngleDeg));
        evidence.Add("requested_signed_span_deg", Ug11P2ReadSupport.CleanZero(request.EndAngleDeg - request.StartAngleDeg));
        evidence.Add("expected_native_start_angle_deg", Ug11P2ReadSupport.CleanZero(expectedNativeStart));
        evidence.Add("expected_native_end_angle_deg", Ug11P2ReadSupport.CleanZero(expectedNativeEnd));
        evidence.Add("actual_native_start_angle_deg", Ug11P2ReadSupport.IsFinite(rb.StartValue) ? (object)Ug11P2ReadSupport.CleanZero(rb.StartValue) : null);
        evidence.Add("actual_native_end_angle_deg", Ug11P2ReadSupport.IsFinite(rb.EndValue) ? (object)Ug11P2ReadSupport.CleanZero(rb.EndValue) : null);
        evidence.Add("start_angle_expression_unit", rb.StartUnitAbbreviation);
        evidence.Add("end_angle_expression_unit", rb.EndUnitAbbreviation);
        evidence.Add("start_limit_matches_request", startMatches);
        evidence.Add("end_limit_matches_request", endMatches);
        evidence.Add("expected_active_expression_names", Ug11P2ReadSupport.ObjectStrings(Ug11ExtrudeSupport.SortedStrings(expectedNewExpressionNames)));
        evidence.Add("native_feature_expression_names", Ug11P2ReadSupport.ObjectStrings(Ug11ExtrudeSupport.SortedStrings(nativeByName.Keys)));
        evidence.Add("exactly_two_angle_expressions_owned_by_revolve", expressionMembershipMatches);
        evidence.Add("snapshot_expression_rows_match_native", snapshotRowsMatch);
        evidence.Add("symmetric_option_is_disabled", symmetricMatches);
        evidence.Add("revolve_tolerance", Ug11P2ReadSupport.IsFinite(rb.Tolerance) ? (object)rb.Tolerance : null);
        evidence.Add("revolve_tolerance_matches", toleranceMatches);
        evidence.Add("offset_option_is_disabled", offsetMatches);
        evidence.Add("inactive_offset_start_expression_diagnostic", rb.InactiveOffsetStartDiag);
        evidence.Add("inactive_offset_end_expression_diagnostic", rb.InactiveOffsetEndDiag);
        evidence.Add("requested_profile_output", request.ProfileOutput);
        evidence.Add("actual_body_type", rb.ActualBodyType);
        evidence.Add("body_type_matches", bodyTypeMatches);
        evidence.Add("requested_boolean_mode", request.Mode);
        evidence.Add("actual_boolean_mode", rb.ActualBooleanType);
        evidence.Add("boolean_mode_matches", booleanMatches);
        evidence.Add("target_body_ids", Ug11P2ReadSupport.ObjectStrings(rb.TargetBodyIds));
        evidence.Add("target_body_matches", targetsMatch);
        evidence.Add("parent_feature_ids", parentIds);
        evidence.Add("source_sketch_is_feature_parent", sketchParent);
        evidence.Add("axis_in_sketch_plane", axisInPlane);
        evidence.Add("axis_plane_evidence", axisPlane);
        return matched;
    }

    internal static bool PreparedProfileSectionMatches(Dictionary<string, object> expected,
        Dictionary<string, object> actual, out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        string expectedInput, expectedOutput, actualInput, actualOutput;
        bool expectedInputPresent = TryProfileFingerprint(expected, "input_geometry_domain_fingerprint", out expectedInput);
        bool expectedOutputPresent = TryProfileFingerprint(expected, "section_output_domain_fingerprint", out expectedOutput);
        bool actualInputPresent = TryProfileFingerprint(actual, "input_geometry_domain_fingerprint", out actualInput);
        bool actualOutputPresent = TryProfileFingerprint(actual, "section_output_domain_fingerprint", out actualOutput);

        Dictionary<string, object> expectedInternalEvidence;
        Dictionary<string, object> actualInternalEvidence;
        bool expectedSectionVerified = SectionAnalysisInternallyVerified(expected, expectedInput,
            out expectedInternalEvidence);
        bool actualSectionVerified = SectionAnalysisInternallyVerified(actual, expectedInput,
            out actualInternalEvidence);
        bool inputFingerprintMatches = expectedInputPresent && actualInputPresent &&
            String.Equals(expectedInput, actualInput, StringComparison.Ordinal);

        string[] topologyFields = new string[]
        {
            "open_component_count", "valid_closed_component_count", "section_loop_count"
        };
        Dictionary<string, object> topologyEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        bool topologyMatches = expected != null && actual != null &&
            Ug11ExtrudeSupport.SectionTopologyMatches(expected, actual);
        foreach (string field in topologyFields)
        {
            object expectedValue = null, actualValue = null;
            bool hasExpected = expected != null && expected.TryGetValue(field, out expectedValue);
            bool hasActual = actual != null && actual.TryGetValue(field, out actualValue);
            bool present = hasExpected && hasActual && expectedValue != null && actualValue != null;
            bool fieldMatches = present && String.Equals(M2Json.CanonicalText(expectedValue),
                M2Json.CanonicalText(actualValue), StringComparison.Ordinal);
            topologyEvidence.Add(field, new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "expected", hasExpected ? expectedValue : null },
                { "actual", hasActual ? actualValue : null },
                { "matches", fieldMatches }
            });
            topologyMatches = topologyMatches && fieldMatches;
        }

        bool outputFingerprintMatches = expectedOutputPresent && actualOutputPresent &&
            String.Equals(expectedOutput, actualOutput, StringComparison.Ordinal);
        bool matchesPreparedSource = expectedSectionVerified && actualSectionVerified &&
            inputFingerprintMatches && topologyMatches;
        evidence.Add("status", matchesPreparedSource ? "VERIFIED" : "MISMATCH");
        evidence.Add("expected_profile_f12_section_verified", expectedSectionVerified);
        evidence.Add("actual_profile_f12_section_verified", actualSectionVerified);
        evidence.Add("expected_input_domain_fingerprint", expectedInput);
        evidence.Add("actual_input_domain_fingerprint", actualInput);
        evidence.Add("input_domain_fingerprint_matches_prepare", inputFingerprintMatches);
        evidence.Add("expected_section_output_domain_fingerprint", expectedOutput);
        evidence.Add("actual_section_output_domain_fingerprint", actualOutput);
        evidence.Add("output_domain_fingerprint_matches_prepare", outputFingerprintMatches);
        evidence.Add("output_fingerprint_equality_is_diagnostic_only", true);
        evidence.Add("topology_fields", topologyEvidence);
        evidence.Add("expected_section_internal_evidence", expectedInternalEvidence);
        evidence.Add("actual_section_internal_evidence", actualInternalEvidence);
        return matchesPreparedSource;
    }

    private static bool SectionAnalysisInternallyVerified(Dictionary<string, object> analysis,
        string expectedInputFingerprint, out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        string inputFingerprint, outputFingerprint;
        bool inputPresent = TryProfileFingerprint(analysis, "input_geometry_domain_fingerprint", out inputFingerprint);
        bool outputPresent = TryProfileFingerprint(analysis, "section_output_domain_fingerprint", out outputFingerprint);
        object matchValue = null;
        Dictionary<string, object> domainMatch = analysis != null &&
            analysis.TryGetValue("section_domain_match", out matchValue)
            ? matchValue as Dictionary<string, object> : null;
        object matchStatusValue = null, matchInputValue = null, matchOutputValue = null;
        string matchInput = domainMatch != null && domainMatch.TryGetValue("input_domain_fingerprint", out matchInputValue)
            ? Convert.ToString(matchInputValue, CultureInfo.InvariantCulture) : null;
        string matchOutput = domainMatch != null && domainMatch.TryGetValue("output_domain_fingerprint", out matchOutputValue)
            ? Convert.ToString(matchOutputValue, CultureInfo.InvariantCulture) : null;
        bool matchStatusVerified = domainMatch != null && domainMatch.TryGetValue("status", out matchStatusValue) &&
            String.Equals(Convert.ToString(matchStatusValue, CultureInfo.InvariantCulture), "MATCHED", StringComparison.Ordinal);
        bool f12StatusVerified = Ug11ExtrudeSupport.IsWholeSketchSectionVerified(analysis);
        bool matchInputIsTopLevel = inputPresent && !String.IsNullOrEmpty(matchInput) &&
            String.Equals(inputFingerprint, matchInput, StringComparison.Ordinal);
        bool matchOutputIsTopLevel = outputPresent && !String.IsNullOrEmpty(matchOutput) &&
            String.Equals(outputFingerprint, matchOutput, StringComparison.Ordinal);
        bool inputIsExpected = inputPresent && !String.IsNullOrEmpty(expectedInputFingerprint) &&
            String.Equals(inputFingerprint, expectedInputFingerprint, StringComparison.Ordinal);
        bool verified = f12StatusVerified && matchStatusVerified && matchInputIsTopLevel &&
            matchOutputIsTopLevel && inputIsExpected;
        evidence.Add("status", verified ? "VERIFIED" : "MISMATCH");
        evidence.Add("f12_section_analysis_verified", f12StatusVerified);
        evidence.Add("section_domain_match_status_verified", matchStatusVerified);
        evidence.Add("input_domain_fingerprint", inputFingerprint);
        evidence.Add("match_input_domain_fingerprint", matchInput);
        evidence.Add("match_input_fingerprint_matches_top_level", matchInputIsTopLevel);
        evidence.Add("expected_input_domain_fingerprint", expectedInputFingerprint);
        evidence.Add("input_fingerprint_matches_prepared_source", inputIsExpected);
        evidence.Add("section_output_domain_fingerprint", outputFingerprint);
        evidence.Add("match_output_domain_fingerprint", matchOutput);
        evidence.Add("match_output_fingerprint_matches_top_level", matchOutputIsTopLevel);
        return verified;
    }

    private static bool TryProfileFingerprint(Dictionary<string, object> analysis,
        string key, out string fingerprint)
    {
        object value = null;
        fingerprint = analysis != null && analysis.TryGetValue(key, out value)
            ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
        return !String.IsNullOrWhiteSpace(fingerprint);
    }

    internal static Dictionary<string, object> CaptureF13RevolveOutputGeometry(Part work,
        List<Ug11BodyMeasure> bodies)
    {
        if (work == null || bodies == null || bodies.Count == 0)
            throw new M2ModelException("M3_BODY_READ_FAILED", "F13 Revolve output geometry input is unavailable");
        List<object> resultBodies = new List<object>();
        foreach (Ug11BodyMeasure measure in bodies)
        {
            if (measure == null || measure.Body == null)
                throw new M2ModelException("M3_BODY_READ_FAILED", "F13 Revolve output body is missing");
            Dictionary<string, object> nativeGeometry = Ug11ExtrudeSupport.CaptureAuditedBodyGeometry(work, measure.Body);
            object faultCountValue;
            if (!nativeGeometry.TryGetValue("consistency_fault_count", out faultCountValue) ||
                !(faultCountValue is int) || (int)faultCountValue != 0)
                throw new M2ModelException("M3_BODY_READ_FAILED",
                    "NX UF reported a body-consistency fault for a Revolve result body");
            int faultCount = (int)faultCountValue;
            List<object> faces = nativeGeometry["faces"] as List<object>;
            List<object> edges = nativeGeometry["edges"] as List<object>;
            if (faces == null || faces.Count == 0 || edges == null)
                throw new M2ModelException("M3_BODY_READ_FAILED", "F13 Revolve output lacks complete face/edge geometry");
            List<object> faceRecords = new List<object>();
            double area = 0.0;
            foreach (object value in faces)
            {
                Dictionary<string, object> face = value as Dictionary<string, object>;
                if (face == null)
                    throw new M2ModelException("M3_BODY_READ_FAILED", "F12 face record is unavailable");
                object areaValue;
                double faceArea;
                if (!face.TryGetValue("area_mm2", out areaValue) ||
                    !Ug11ExtrudeSupport.TryFiniteNumber(areaValue, out faceArea) || faceArea <= 0.0)
                    throw new M2ModelException("M3_BODY_READ_FAILED", "F13 Revolve result face has no positive native area");
                area += faceArea;
                faceRecords.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "tag", face.ContainsKey("tag") ? face["tag"] : null },
                    { "face_type", face.ContainsKey("face_type") ? face["face_type"] : null },
                    { "native_type", face.ContainsKey("native_type") ? face["native_type"] : null },
                    { "edge_tags", face.ContainsKey("edge_tags") ? face["edge_tags"] : null },
                    { "box_mm", face.ContainsKey("box_mm") ? face["box_mm"] : null },
                    { "direction", face.ContainsKey("direction") ? face["direction"] : null },
                    { "radius_mm", face.ContainsKey("radius_mm") ? face["radius_mm"] : null },
                    { "normal_sense", face.ContainsKey("normal_sense") ? face["normal_sense"] : null },
                    { "uv_limits", face.ContainsKey("uv_limits") ? face["uv_limits"] : null },
                    { "area_mm2", faceArea }
                });
            }
            if (!Ug11P2ReadSupport.IsFinite(area) || area <= 0.0)
                throw new M2ModelException("M3_BODY_READ_FAILED", "F13 Revolve result body surface area is non-positive or non-finite");

            List<object> edgeRecords = new List<object>();
            foreach (object value in edges)
            {
                Dictionary<string, object> edge = value as Dictionary<string, object>;
                if (edge == null)
                    throw new M2ModelException("M3_BODY_READ_FAILED", "F12 edge record is unavailable");
                edgeRecords.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "tag", edge.ContainsKey("tag") ? edge["tag"] : null },
                    { "edge_type", edge.ContainsKey("edge_type") ? edge["edge_type"] : null },
                    { "face_tags", edge.ContainsKey("face_tags") ? edge["face_tags"] : null },
                    { "parameter_limits", edge.ContainsKey("parameter_limits") ? edge["parameter_limits"] : null },
                    { "native_definition", edge.ContainsKey("native_definition") ? edge["native_definition"] : null }
                });
            }
            resultBodies.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "body_id", measure.Id },
                { "body_tag", measure.TagText },
                { "solid", measure.IsSolid },
                { "volume_mm3", measure.VolumeMm3.HasValue ? (object)measure.VolumeMm3.Value : null },
                { "bbox_mm", measure.BboxMm == null ? null : Ug11P2ReadSupport.NumberList(measure.BboxMm) },
                { "consistency_fault_count", faultCount },
                { "face_count", faceRecords.Count },
                { "edge_count", edgeRecords.Count },
                { "surface_area_mm2", area },
                { "faces", faceRecords },
                { "edges", edgeRecords }
            });
        }
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", "VERIFIED" },
            { "geometry_source", "NXOpen/UF direct face, edge, topology, analytic parameters, areas, exact boxes, and UV signatures" },
            { "bodies", resultBodies }
        };
    }

    internal static bool F13RevolveOutputGeometryUsable(Dictionary<string, object> geometry,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        object statusValue, bodiesValue;
        List<object> bodies = geometry != null && geometry.TryGetValue("bodies", out bodiesValue)
            ? bodiesValue as List<object> : null;
        bool valid = geometry != null && geometry.TryGetValue("status", out statusValue) &&
            String.Equals(Convert.ToString(statusValue, CultureInfo.InvariantCulture), "VERIFIED", StringComparison.Ordinal) &&
            bodies != null && bodies.Count > 0;
        List<object> counts = new List<object>();
        if (bodies != null)
        {
            foreach (object item in bodies)
            {
                Dictionary<string, object> body = item as Dictionary<string, object>;
                object facesValue, edgesValue, faceCountValue, faultCountValue;
                List<object> faces = body != null && body.TryGetValue("faces", out facesValue) ? facesValue as List<object> : null;
                List<object> edges = body != null && body.TryGetValue("edges", out edgesValue) ? edgesValue as List<object> : null;
                int faceCount = body != null && body.TryGetValue("face_count", out faceCountValue) && faceCountValue is int
                    ? (int)faceCountValue : -1;
                bool noConsistencyFaults = body != null && body.TryGetValue("consistency_fault_count", out faultCountValue) &&
                    faultCountValue is int && (int)faultCountValue == 0;
                bool itemValid = body != null && faces != null && edges != null && faces.Count > 0 &&
                    faceCount == faces.Count && noConsistencyFaults;
                valid = valid && itemValid;
                counts.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "body_id", body == null || !body.ContainsKey("body_id") ? null : body["body_id"] },
                    { "face_count", faceCount },
                    { "edge_count", edges == null ? -1 : edges.Count },
                    { "consistency_fault_count", body != null && body.ContainsKey("consistency_fault_count")
                        ? body["consistency_fault_count"] : null },
                    { "face_edge_geometry_available", itemValid }
                });
            }
        }
        evidence.Add("status", valid ? "VERIFIED" : "MISMATCH");
        evidence.Add("body_count", bodies == null ? 0 : bodies.Count);
        evidence.Add("direct_face_edge_readback", counts);
        return valid;
    }

    internal static double? F13RevolveAggregateSurfaceArea(Dictionary<string, object> geometry)
    {
        object bodyValue;
        List<object> bodies = geometry != null && geometry.TryGetValue("bodies", out bodyValue)
            ? bodyValue as List<object> : null;
        if (bodies == null || bodies.Count == 0) return null;
        double total = 0.0;
        foreach (object value in bodies)
        {
            Dictionary<string, object> body = value as Dictionary<string, object>;
            object areaValue;
            double area;
            if (body == null || !body.TryGetValue("surface_area_mm2", out areaValue) ||
                !Ug11ExtrudeSupport.TryFiniteNumber(areaValue, out area))
                return null;
            total += area;
            if (!Ug11P2ReadSupport.IsFinite(total)) return null;
        }
        return total;
    }

    internal static bool BodyEffectMatches(
        M3RevolveRequest request,
        List<Ug11BodyMeasure> bodiesBefore,
        string targetBodyId,
        string targetBodyTag,
        List<Ug11BodyMeasure> affected,
        List<string> affectedBodyIds,
        List<Ug11BodyMeasure> bodiesAfter,
        Dictionary<string, object> actualGeometry,
        Dictionary<string, string> fingerprintsBefore,
        Dictionary<string, string> fingerprintsAfter,
        Dictionary<string, string> sessionSigsBefore,
        Dictionary<string, string> sessionSigsAfter,
        out bool nonTargetsMatched,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        nonTargetsMatched = false;
        bool matches = request != null && bodiesBefore != null && affected != null && affected.Count > 0 &&
            bodiesAfter != null && actualGeometry != null;
        Ug11BodyMeasure beforeTarget = matches && request.Mode != "create"
            ? Ug11ExtrudeSupport.FindBodyMeasure(bodiesBefore, targetBodyId) : null;

        HashSet<string> beforeTags = new HashSet<string>(StringComparer.Ordinal);
        if (bodiesBefore != null)
            foreach (Ug11BodyMeasure body in bodiesBefore) beforeTags.Add(body.TagText);

        bool outputIdentityMatches = matches;
        foreach (Ug11BodyMeasure body in affected ?? new List<Ug11BodyMeasure>())
        {
            bool existedBefore = beforeTags.Contains(body.TagText);
            if (request != null && request.Mode == "create" && existedBefore) outputIdentityMatches = false;
            if (request != null && request.ProfileOutput == "solid" &&
                (!body.IsSolid || !body.VolumeMm3.HasValue || body.VolumeMm3.Value <= 0.0)) outputIdentityMatches = false;
            if (request != null && request.ProfileOutput == "sheet" && body.IsSolid) outputIdentityMatches = false;
            if (request != null && request.Mode != "create" && !body.IsSolid) outputIdentityMatches = false;
            if (body.BboxMm == null || body.BboxMm.Length != 6) outputIdentityMatches = false;
        }

        int expectedBodyCount = request == null || bodiesBefore == null || affected == null ? -1
            : request.Mode == "create"
                ? bodiesBefore.Count + affected.Count
                : bodiesBefore.Count - 1 + affected.Count;
        bool bodyCountMatches = bodiesAfter != null && bodiesAfter.Count == expectedBodyCount;

        double? beforeVolume = request == null || request.Mode == "create"
            ? (double?)0.0
            : (beforeTarget == null ? null : beforeTarget.VolumeMm3);
        double? afterVolume = Ug11ExtrudeSupport.AggregateBodyVolume(affected);
        bool volumeEffectMatches;
        if (request == null) volumeEffectMatches = false;
        else if (request.Mode == "create")
            volumeEffectMatches = request.ProfileOutput == "sheet"
                ? affected != null && affected.Count > 0 && affected.TrueForAll(delegate(Ug11BodyMeasure item) { return !item.IsSolid; })
                : afterVolume.HasValue && afterVolume.Value > 0.0;
        else if (!beforeVolume.HasValue || !afterVolume.HasValue) volumeEffectMatches = false;
        else if (request.Mode == "unite")
            volumeEffectMatches = afterVolume.Value > beforeVolume.Value + Ug11ExtrudeSupport.ValueTolerance(afterVolume.Value, beforeVolume.Value);
        else
            volumeEffectMatches = afterVolume.Value > 0.0 &&
                afterVolume.Value < beforeVolume.Value - Ug11ExtrudeSupport.ValueTolerance(afterVolume.Value, beforeVolume.Value);

        Dictionary<string, object> nonTargetEvidence;
        nonTargetsMatched = Ug11ExtrudeSupport.NonTargetBodiesMatch(
            fingerprintsBefore, fingerprintsAfter, sessionSigsBefore, sessionSigsAfter,
            targetBodyTag, affected, out nonTargetEvidence);
        Dictionary<string, object> geometryEvidence;
        bool geometryUsable = F13RevolveOutputGeometryUsable(actualGeometry, out geometryEvidence);

        matches = matches && outputIdentityMatches && bodyCountMatches && volumeEffectMatches &&
            nonTargetsMatched && geometryUsable;

        evidence.Add("status", matches ? "VERIFIED" : "MISMATCH");
        evidence.Add("mode", request == null ? null : request.Mode);
        evidence.Add("profile_output", request == null ? null : request.ProfileOutput);
        evidence.Add("target_body_id_before", targetBodyId);
        evidence.Add("affected_body_ids_after", Ug11P2ReadSupport.ObjectStrings(affectedBodyIds ?? new List<string>()));
        evidence.Add("output_body_identity_matches_feature", outputIdentityMatches);
        evidence.Add("body_count_before", bodiesBefore == null ? 0 : bodiesBefore.Count);
        evidence.Add("body_count_after", bodiesAfter == null ? 0 : bodiesAfter.Count);
        evidence.Add("body_count_expected_after", expectedBodyCount);
        evidence.Add("body_count_matches_mode", bodyCountMatches);
        evidence.Add("target_volume_before_mm3", beforeVolume.HasValue ? (object)beforeVolume.Value : null);
        evidence.Add("revolve_output_volume_mm3", afterVolume.HasValue ? (object)afterVolume.Value : null);
        evidence.Add("volume_effect_matches_mode", volumeEffectMatches);
        evidence.Add("non_target_body_geometry", nonTargetEvidence);
        evidence.Add("result_geometry_usable", geometryEvidence);
        evidence.Add("actual_result_geometry", actualGeometry);
        return matches;
    }

    internal static bool F13AffectedBodyFingerprintsMatch(
        Dictionary<string, string> expected,
        Dictionary<string, string> actual,
        List<Ug11BodyMeasure> expectedAffected,
        List<Ug11BodyMeasure> actualAffected,
        out Dictionary<string, object> evidence,
        out bool exactMapMatch,
        out List<string> roundoffAcceptedBodyTags,
        out List<object> acceptedRoundoffDiffs,
        out int acceptedRoundoffDiffCount,
        out int omittedAcceptedRoundoffDiffCount)
    {
        HashSet<string> eligibleTags = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> expectedAffectedTags = BodyMeasureTags(expectedAffected);
        HashSet<string> actualAffectedTags = BodyMeasureTags(actualAffected);
        foreach (string tag in expectedAffectedTags)
            if (actualAffectedTags.Contains(tag)) eligibleTags.Add(tag);

        bool matches = expected != null && actual != null && expected.Count == actual.Count;
        List<string> missing = new List<string>();
        List<string> added = new List<string>();
        List<string> rawChanged = new List<string>();
        List<string> unacceptedChanged = new List<string>();
        List<string> notEligible = new List<string>();
        List<string> toleratedTags = new List<string>();
        List<object> failedCanonicalComparisons = new List<object>();
        roundoffAcceptedBodyTags = new List<string>();
        acceptedRoundoffDiffs = new List<object>();
        acceptedRoundoffDiffCount = 0;
        omittedAcceptedRoundoffDiffCount = 0;

        if (expected != null)
        {
            List<string> expectedTags = new List<string>(expected.Keys);
            expectedTags.Sort(StringComparer.Ordinal);
            foreach (string tag in expectedTags)
            {
                string current;
                if (actual == null || !actual.TryGetValue(tag, out current))
                {
                    missing.Add(tag);
                    continue;
                }
                string expectedCanonical = expected[tag];
                if (String.Equals(expectedCanonical, current, StringComparison.Ordinal)) continue;
                rawChanged.Add(tag);
                if (!eligibleTags.Contains(tag))
                {
                    unacceptedChanged.Add(tag);
                    notEligible.Add(tag);
                    continue;
                }

                Dictionary<string, object> canonicalEvidence;
                if (F13BodyGeometryCanonicalMatches(expectedCanonical, current, out canonicalEvidence))
                {
                    toleratedTags.Add(tag);
                    object countValue;
                    int bodyDiffCount = canonicalEvidence.TryGetValue("accepted_roundoff_difference_count", out countValue) &&
                        countValue is int ? (int)countValue : 0;
                    acceptedRoundoffDiffCount += bodyDiffCount;
                    object listValue;
                    List<object> bodyDiffs = canonicalEvidence.TryGetValue("accepted_roundoff_differences", out listValue)
                        ? listValue as List<object> : null;
                    if (bodyDiffs != null)
                    {
                        foreach (object bodyDiffValue in bodyDiffs)
                        {
                            Dictionary<string, object> bodyDiff = bodyDiffValue as Dictionary<string, object>;
                            if (bodyDiff == null) continue;
                            if (acceptedRoundoffDiffs.Count < CanonicalMaxDetailedRoundoffDifferences)
                                acceptedRoundoffDiffs.Add(RoundoffDifferenceWithBodyTag(tag, bodyDiff));
                            else omittedAcceptedRoundoffDiffCount++;
                        }
                    }
                    object omittedValue;
                    if (canonicalEvidence.TryGetValue("omitted_accepted_roundoff_difference_count", out omittedValue) &&
                        omittedValue is int) omittedAcceptedRoundoffDiffCount += (int)omittedValue;
                }
                else
                {
                    unacceptedChanged.Add(tag);
                    object failure;
                    canonicalEvidence.TryGetValue("comparison_failure", out failure);
                    failedCanonicalComparisons.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "body_tag", tag },
                        { "failure", failure }
                    });
                }
            }
        }
        if (actual != null)
        {
            List<string> actualTags = new List<string>(actual.Keys);
            actualTags.Sort(StringComparer.Ordinal);
            foreach (string tag in actualTags)
                if (expected == null || !expected.ContainsKey(tag)) added.Add(tag);
        }
        missing.Sort(StringComparer.Ordinal);
        added.Sort(StringComparer.Ordinal);
        rawChanged.Sort(StringComparer.Ordinal);
        unacceptedChanged.Sort(StringComparer.Ordinal);
        notEligible.Sort(StringComparer.Ordinal);
        toleratedTags.Sort(StringComparer.Ordinal);
        roundoffAcceptedBodyTags.AddRange(toleratedTags);

        exactMapMatch = expected != null && actual != null && expected.Count == actual.Count &&
            missing.Count == 0 && added.Count == 0 && rawChanged.Count == 0;
        matches = matches && missing.Count == 0 && added.Count == 0 && unacceptedChanged.Count == 0;
        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", matches ? "VERIFIED" : "MISMATCH" },
            { "body_count_before", expected == null ? 0 : expected.Count },
            { "body_count_after", actual == null ? 0 : actual.Count },
            { "missing_body_tags", Ug11P2ReadSupport.ObjectStrings(missing) },
            { "added_body_tags", Ug11P2ReadSupport.ObjectStrings(added) },
            { "changed_geometry_body_tags", Ug11P2ReadSupport.ObjectStrings(rawChanged) },
            { "roundoff_tolerated_body_tags", Ug11P2ReadSupport.ObjectStrings(toleratedTags) },
            { "effective_mismatch_body_tags", Ug11P2ReadSupport.ObjectStrings(unacceptedChanged) },
            { "roundoff_not_eligible_body_tags", Ug11P2ReadSupport.ObjectStrings(notEligible) },
            { "canonical_comparison_failures", failedCanonicalComparisons },
            { "raw_canonical_map_exact_match", exactMapMatch },
            { "comparison", "F13 fresh Verify affected-result body Tags use a path-whitelisted machine-roundoff canonical comparison; all other bodies require exact F12 canonical equality" }
        };
        return matches;
    }

    internal static void AddF13FingerprintCanonicalDiffEvidence(
        Dictionary<string, string> before, Dictionary<string, string> after,
        List<string> roundoffAcceptedBodyTags, List<object> acceptedRoundoffDiffs,
        int acceptedRoundoffDiffCount, int omittedAcceptedRoundoffDiffCount,
        Dictionary<string, object> evidence)
    {
        List<string> changedTags = new List<string>();
        if (before != null && after != null)
        {
            foreach (KeyValuePair<string, string> pair in before)
            {
                string current;
                if (after.TryGetValue(pair.Key, out current) &&
                    !String.Equals(pair.Value, current, StringComparison.Ordinal))
                    changedTags.Add(pair.Key);
            }
        }
        changedTags.Sort(StringComparer.Ordinal);

        HashSet<string> includedCanonicalTags = new HashSet<string>(StringComparer.Ordinal);
        int maxIncludedTags = Math.Min(changedTags.Count, FingerprintCanonicalDiagnosticMaxChangedTags);
        for (int i = 0; i < maxIncludedTags; i++) includedCanonicalTags.Add(changedTags[i]);
        List<string> acceptedBodyTags = new List<string>();
        int roundoffAcceptedBodyTagCount = roundoffAcceptedBodyTags == null ? 0 : roundoffAcceptedBodyTags.Count;
        if (roundoffAcceptedBodyTags != null)
        {
            foreach (string tag in roundoffAcceptedBodyTags)
                if (includedCanonicalTags.Contains(tag)) acceptedBodyTags.Add(tag);
        }
        acceptedBodyTags.Sort(StringComparer.Ordinal);
        List<object> selectedAcceptedDiffs = new List<object>();
        if (acceptedRoundoffDiffs != null)
        {
            foreach (object value in acceptedRoundoffDiffs)
            {
                Dictionary<string, object> diff = value as Dictionary<string, object>;
                object tagValue;
                if (diff != null && diff.TryGetValue("body_tag", out tagValue) &&
                    includedCanonicalTags.Contains(Convert.ToString(tagValue, CultureInfo.InvariantCulture)) &&
                    selectedAcceptedDiffs.Count < CanonicalMaxDetailedRoundoffDifferences)
                    selectedAcceptedDiffs.Add(value);
            }
        }

        List<object> canonicalDiffs = new List<object>();
        bool anyIncompleteCanonical = false;
        for (int i = 0; i < maxIncludedTags; i++)
        {
            string tag = changedTags[i];
            string beforeCanonical = before[tag];
            string afterCanonical = after[tag];
            int beforeLength = beforeCanonical == null ? 0 : beforeCanonical.Length;
            int afterLength = afterCanonical == null ? 0 : afterCanonical.Length;

            bool addedCanonical = false;
            while (!addedCanonical)
            {
                Dictionary<string, object> fullDiff = FingerprintCanonicalDiffRecord(tag,
                    beforeCanonical, afterCanonical, beforeLength, afterLength);
                bool hasMissingCanonical = beforeCanonical == null || afterCanonical == null;
                int fullTrialBytes = Int32.MaxValue;
                if ((long)beforeLength + afterLength <= FingerprintCanonicalDiagnosticBytesPerOccurrence())
                {
                    List<object> fullTrial = new List<object>(canonicalDiffs);
                    fullTrial.Add(fullDiff);
                    BuildFingerprintCanonicalDiagnostic(fullTrial, changedTags.Count,
                        anyIncompleteCanonical || hasMissingCanonical, acceptedBodyTags,
                        roundoffAcceptedBodyTagCount, selectedAcceptedDiffs,
                        acceptedRoundoffDiffCount, omittedAcceptedRoundoffDiffCount, out fullTrialBytes);
                    if (fullTrialBytes <= FingerprintCanonicalDiagnosticBytesPerOccurrence())
                    {
                        canonicalDiffs.Add(fullDiff);
                        anyIncompleteCanonical = anyIncompleteCanonical || hasMissingCanonical;
                        addedCanonical = true;
                        break;
                    }
                }

                if (selectedAcceptedDiffs.Count > 0)
                {
                    selectedAcceptedDiffs = new List<object>(selectedAcceptedDiffs.GetRange(0,
                        selectedAcceptedDiffs.Count / 2));
                    omittedAcceptedRoundoffDiffCount = Math.Max(omittedAcceptedRoundoffDiffCount,
                        acceptedRoundoffDiffCount - selectedAcceptedDiffs.Count);
                    continue;
                }

                int maxPrefixLength = Math.Min(Math.Max(beforeLength, afterLength),
                    FingerprintCanonicalDiagnosticBytesPerOccurrence());
                int low = 0;
                int high = maxPrefixLength;
                int bestPrefixLength = -1;
                Dictionary<string, object> bestDiff = null;
                while (low <= high)
                {
                    int prefixLength = low + (high - low) / 2;
                    Dictionary<string, object> candidate = FingerprintCanonicalDiffRecord(tag,
                        beforeCanonical, afterCanonical, prefixLength, prefixLength);
                    List<object> trial = new List<object>(canonicalDiffs);
                    trial.Add(candidate);
                    int trialBytes;
                    BuildFingerprintCanonicalDiagnostic(trial, changedTags.Count,
                        true, acceptedBodyTags, roundoffAcceptedBodyTagCount, selectedAcceptedDiffs,
                        acceptedRoundoffDiffCount, omittedAcceptedRoundoffDiffCount, out trialBytes);
                    if (trialBytes <= FingerprintCanonicalDiagnosticBytesPerOccurrence())
                    {
                        bestPrefixLength = prefixLength;
                        bestDiff = candidate;
                        low = prefixLength + 1;
                    }
                    else high = prefixLength - 1;
                }

                if (bestPrefixLength >= 0)
                {
                    canonicalDiffs.Add(bestDiff);
                    anyIncompleteCanonical = true;
                    addedCanonical = true;
                    break;
                }
                break;
            }
            if (!addedCanonical) break;
            if (anyIncompleteCanonical) break;
        }

        int serializedDiagnosticBytes;
        Dictionary<string, object> diagnostic = BuildFingerprintCanonicalDiagnostic(
            canonicalDiffs, changedTags.Count, anyIncompleteCanonical, acceptedBodyTags,
            roundoffAcceptedBodyTagCount, selectedAcceptedDiffs, acceptedRoundoffDiffCount,
            omittedAcceptedRoundoffDiffCount, out serializedDiagnosticBytes);
        if ((long)serializedDiagnosticBytes * FingerprintCanonicalDiagnosticEvidenceCopies >
            FingerprintCanonicalDiagnosticMaxSerializedUtf8Bytes)
        {
            canonicalDiffs.Clear();
            diagnostic = BuildFingerprintCanonicalDiagnostic(canonicalDiffs,
                changedTags.Count, changedTags.Count != 0, acceptedBodyTags,
                roundoffAcceptedBodyTagCount, new List<object>(), acceptedRoundoffDiffCount,
                acceptedRoundoffDiffCount, out serializedDiagnosticBytes);
        }
        evidence["changed_geometry_body_fingerprint_canonical_diagnostic"] = diagnostic;
    }

    internal static bool F13BodyGeometryCanonicalMatches(string expected, string actual,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        List<object> acceptedDifferences = new List<object>();
        int acceptedDifferenceCount = 0;
        int omittedAcceptedDifferenceCount = 0;
        Dictionary<string, object> failure = null;
        bool matches = false;
        if (expected != null && actual != null)
        {
            try
            {
                CanonicalBodyFingerprintComparer comparer = new CanonicalBodyFingerprintComparer(expected, actual);
                matches = comparer.Compare();
                acceptedDifferences = comparer.AcceptedDifferences;
                acceptedDifferenceCount = comparer.AcceptedDifferenceCount;
                omittedAcceptedDifferenceCount = comparer.OmittedAcceptedDifferenceCount;
                failure = comparer.Failure;
            }
            catch (Exception ex)
            {
                failure = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "path", "" },
                    { "reason", "canonical_parser_exception" },
                    { "exception_type", ex.GetType().Name }
                };
            }
        }
        else
        {
            failure = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "path", "" },
                { "reason", "canonical_fingerprint_missing" }
            };
        }

        bool exact = expected != null && actual != null &&
            String.Equals(expected, actual, StringComparison.Ordinal);
        evidence.Add("status", matches ? "VERIFIED" : "MISMATCH");
        evidence.Add("canonical_exact_match", exact);
        evidence.Add("roundoff_only_match", matches && !exact);
        evidence.Add("accepted_roundoff_difference_count", acceptedDifferenceCount);
        evidence.Add("accepted_roundoff_differences", acceptedDifferences);
        evidence.Add("omitted_accepted_roundoff_difference_count", omittedAcceptedDifferenceCount);
        evidence.Add("comparison_failure", failure);
        evidence.Add("tolerance_policy", CanonicalRoundoffPolicy());
        return matches;
    }

    internal static bool F13RevolveOutputGeometryEqual(Dictionary<string, object> expected,
        Dictionary<string, object> actual, bool allowFreshVerifyRoundoff, out Dictionary<string, object> evidence)
    {
        List<object> acceptedUvDifferences = new List<object>();
        int acceptedUvDifferenceCount = 0;
        string failure = null;
        bool matches = expected != null && actual != null && expected.Count == actual.Count;
        object expectedBodiesValue, actualBodiesValue;
        if (matches && (!expected.TryGetValue("bodies", out expectedBodiesValue) ||
            !actual.TryGetValue("bodies", out actualBodiesValue) ||
            !RevolveBodyGeometryRecordsEqual(expectedBodiesValue, actualBodiesValue,
                allowFreshVerifyRoundoff, acceptedUvDifferences, ref acceptedUvDifferenceCount, out failure))) matches = false;
        if (!matches && failure == null) failure = "top_level_geometry_record_shape_mismatch";
        if (matches)
        {
            foreach (KeyValuePair<string, object> item in expected)
            {
                if (String.Equals(item.Key, "bodies", StringComparison.Ordinal)) continue;
                object value;
                if (!actual.TryGetValue(item.Key, out value) ||
                    !RevolveGeometryValueEqual(item.Value, value))
                {
                    failure = "top_level_value_mismatch:" + item.Key;
                    matches = false;
                    break;
                }
            }
        }

        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", matches ? "VERIFIED" : "MISMATCH" },
            { "roundoff_allowance_enabled", allowFreshVerifyRoundoff },
            { "raw_geometry_equal_without_uv_roundoff", matches && acceptedUvDifferenceCount == 0 },
            { "accepted_uv_roundoff_difference_count", acceptedUvDifferenceCount },
            { "included_accepted_uv_roundoff_difference_count", acceptedUvDifferences.Count },
            { "omitted_accepted_uv_roundoff_difference_count", acceptedUvDifferenceCount - acceptedUvDifferences.Count },
            { "accepted_uv_roundoff_differences", acceptedUvDifferences },
            { "machine_epsilon", MachineEpsilon },
            { "uv_parameter_multiplier", CanonicalUvRoundoffMultiplier },
            { "uv_parameter_rule", allowFreshVerifyRoundoff
                ? "abs(delta) <= 64 * 2^-52 * max(1, abs(expected), abs(actual)); only result faces[].uv_limits[]"
                : "exact equality (immediate commit verification; roundoff allowance disabled)" },
            { "non_allowlisted_geometry", "exact equality" },
            { "failure", failure }
        };
        return matches;
    }

    private static HashSet<string> BodyMeasureTags(List<Ug11BodyMeasure> bodies)
    {
        HashSet<string> tags = new HashSet<string>(StringComparer.Ordinal);
        if (bodies != null)
            foreach (Ug11BodyMeasure body in bodies)
                if (body != null && !String.IsNullOrEmpty(body.TagText)) tags.Add(body.TagText);
        return tags;
    }

    private static Dictionary<string, object> RoundoffDifferenceWithBodyTag(string tag,
        Dictionary<string, object> difference)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("body_tag", tag);
        if (difference != null)
            foreach (KeyValuePair<string, object> pair in difference)
                if (!String.Equals(pair.Key, "body_tag", StringComparison.Ordinal)) result.Add(pair.Key, pair.Value);
        return result;
    }

    private static Dictionary<string, object> CanonicalRoundoffPolicy()
    {
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "scope", "fresh F13 Verify affected-result body fingerprints only" },
            { "machine_epsilon", MachineEpsilon },
            { "uv_parameter_rule", "abs(delta) <= 64 * epsilon * max(1, abs(expected), abs(actual))" },
            { "point_mm_rule", "scale = max(1, abs(each expected component), abs(each actual component)); 3D Euclidean delta <= min(64 * epsilon * scale, 1e-7 mm)" },
            { "normal_rule", "when numerically changed: each finite component delta <= 64 * epsilon * max(1, abs(expected component), abs(actual component)); both vector norms are unit within 64 * epsilon; atan2(|cross|, dot) <= 1e-12 rad" },
            { "allowlisted_paths", new List<object>
                {
                    "faces[i].uv_limits[j] (rank 1, lower bound 0, length 4)",
                    "faces[i].surface_samples[k].uv[j] (rank 1, lower bound 0, length 2)",
                    "faces[i].surface_samples[k].point_mm[j] (rank 1, lower bound 0, length 3)",
                    "faces[i].surface_samples[k].normal[j] (rank 1, lower bound 0, length 3)"
                } },
            { "non_allowlisted_values", "exact canonical token equality" },
            { "array_rank_shape_and_lower_bounds", "exact" }
        };
    }

    private static Dictionary<string, object> FingerprintCanonicalDiffRecord(string tag,
        string beforeCanonical, string afterCanonical, int beforePrefixChars, int afterPrefixChars)
    {
        bool beforePresent = beforeCanonical != null;
        bool afterPresent = afterCanonical != null;
        int beforeLength = beforePresent ? beforeCanonical.Length : -1;
        int afterLength = afterPresent ? afterCanonical.Length : -1;
        int beforeIncludedChars = beforePresent ? Math.Min(beforePrefixChars, beforeLength) : 0;
        int afterIncludedChars = afterPresent ? Math.Min(afterPrefixChars, afterLength) : 0;
        bool beforeTruncated = beforePresent && beforeIncludedChars < beforeLength;
        bool afterTruncated = afterPresent && afterIncludedChars < afterLength;
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "body_tag", tag },
            { "before_canonical_original_length_chars", beforeLength },
            { "before_canonical_original_utf8_bytes", beforePresent ? Encoding.UTF8.GetByteCount(beforeCanonical) : -1 },
            { "before_canonical_present", beforePresent },
            { "before_canonical_truncated", beforeTruncated },
            { "before_canonical", beforePresent ? beforeCanonical.Substring(0, beforeIncludedChars) : null },
            { "after_canonical_original_length_chars", afterLength },
            { "after_canonical_original_utf8_bytes", afterPresent ? Encoding.UTF8.GetByteCount(afterCanonical) : -1 },
            { "after_canonical_present", afterPresent },
            { "after_canonical_truncated", afterTruncated },
            { "after_canonical", afterPresent ? afterCanonical.Substring(0, afterIncludedChars) : null }
        };
    }

    private static int FingerprintCanonicalDiagnosticBytesPerOccurrence()
    {
        return FingerprintCanonicalDiagnosticMaxSerializedUtf8Bytes /
            FingerprintCanonicalDiagnosticEvidenceCopies;
    }

    private static Dictionary<string, object> BuildFingerprintCanonicalDiagnostic(
        List<object> canonicalDiffs, int changedTagCount, bool anyTruncatedOrMissing,
        List<string> roundoffAcceptedBodyTags, int roundoffAcceptedBodyTagCount,
        List<object> acceptedRoundoffDiffs,
        int acceptedRoundoffDiffCount, int omittedAcceptedRoundoffDiffCount,
        out int serializedBytes)
    {
        int includedTagCount = canonicalDiffs == null ? 0 : canonicalDiffs.Count;
        int omittedTagCount = Math.Max(0, changedTagCount - includedTagCount);
        int includedRoundoffTagCount = roundoffAcceptedBodyTags == null ? 0 : roundoffAcceptedBodyTags.Count;
        int omittedRoundoffTagCount = Math.Max(0, roundoffAcceptedBodyTagCount - includedRoundoffTagCount);
        int includedRoundoffDiffCount = acceptedRoundoffDiffs == null ? 0 : acceptedRoundoffDiffs.Count;
        int effectiveOmittedRoundoffDiffCount = Math.Max(omittedAcceptedRoundoffDiffCount,
            acceptedRoundoffDiffCount - includedRoundoffDiffCount);
        Dictionary<string, object> diagnostic = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "changed_body_fingerprint_canonical_diffs", canonicalDiffs ?? new List<object>() },
            { "changed_body_tag_count", changedTagCount },
            { "included_changed_body_tag_count", includedTagCount },
            { "omitted_changed_body_tag_count", omittedTagCount },
            { "max_changed_body_tags", FingerprintCanonicalDiagnosticMaxChangedTags },
            { "changed_tag_canonicals_complete", omittedTagCount == 0 && !anyTruncatedOrMissing },
            { "roundoff_tolerated_body_tags", Ug11P2ReadSupport.ObjectStrings(roundoffAcceptedBodyTags ?? new List<string>()) },
            { "omitted_roundoff_tolerated_body_tag_count", omittedRoundoffTagCount },
            { "accepted_roundoff_difference_count", acceptedRoundoffDiffCount },
            { "included_accepted_roundoff_difference_detail_count", includedRoundoffDiffCount },
            { "omitted_accepted_roundoff_difference_detail_count", effectiveOmittedRoundoffDiffCount },
            { "accepted_roundoff_difference_details_complete", effectiveOmittedRoundoffDiffCount == 0 },
            { "accepted_roundoff_differences", acceptedRoundoffDiffs ?? new List<object>() },
            { "tolerance_policy", CanonicalRoundoffPolicy() },
            { "serialized_utf8_byte_budget_per_container", FingerprintCanonicalDiagnosticBytesPerOccurrence() },
            { "serialized_utf8_byte_budget_across_geometry_and_bodies", FingerprintCanonicalDiagnosticMaxSerializedUtf8Bytes },
            { "serialized_utf8_container_occurrences_in_checks", FingerprintCanonicalDiagnosticEvidenceCopies },
            { "serialized_utf8_bytes_per_container", 0 },
            { "serialized_utf8_bytes_across_checks", 0 }
        };
        Dictionary<string, object> wrapper = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "changed_geometry_body_fingerprint_canonical_diagnostic", diagnostic }
        };

        int estimate = 0;
        for (int iteration = 0; iteration < 4; iteration++)
        {
            diagnostic["serialized_utf8_bytes_per_container"] = estimate;
            diagnostic["serialized_utf8_bytes_across_checks"] = estimate * FingerprintCanonicalDiagnosticEvidenceCopies;
            int measured = Encoding.UTF8.GetByteCount(M2Json.CanonicalText(wrapper));
            if (measured == estimate) break;
            estimate = measured;
        }
        diagnostic["serialized_utf8_bytes_per_container"] = estimate;
        diagnostic["serialized_utf8_bytes_across_checks"] = estimate * FingerprintCanonicalDiagnosticEvidenceCopies;
        serializedBytes = Encoding.UTF8.GetByteCount(M2Json.CanonicalText(wrapper));
        return diagnostic;
    }

    private static bool RevolveBodyGeometryRecordsEqual(object expected, object actual,
        bool allowFreshVerifyRoundoff, List<object> acceptedUvDifferences, ref int acceptedUvDifferenceCount,
        out string failure)
    {
        failure = null;
        IList expectedBodies = expected as IList;
        IList actualBodies = actual as IList;
        if (expectedBodies == null || actualBodies == null || expectedBodies.Count != actualBodies.Count)
        { failure = "body_list_shape_mismatch"; return false; }
        for (int i = 0; i < expectedBodies.Count; i++)
        {
            Dictionary<string, object> expectedBody = expectedBodies[i] as Dictionary<string, object>;
            Dictionary<string, object> actualBody = actualBodies[i] as Dictionary<string, object>;
            if (expectedBody == null || actualBody == null || expectedBody.Count != actualBody.Count)
            { failure = "body_record_shape_mismatch:" + i.ToString(CultureInfo.InvariantCulture); return false; }
            object expectedVolume, actualVolume, expectedArea, actualArea, expectedFaces, actualFaces;
            if (!expectedBody.TryGetValue("volume_mm3", out expectedVolume) ||
                !actualBody.TryGetValue("volume_mm3", out actualVolume) ||
                !expectedBody.TryGetValue("surface_area_mm2", out expectedArea) ||
                !actualBody.TryGetValue("surface_area_mm2", out actualArea) ||
                !expectedBody.TryGetValue("faces", out expectedFaces) ||
                !actualBody.TryGetValue("faces", out actualFaces) ||
                !(allowFreshVerifyRoundoff
                    ? Ug11ExtrudeSupport.NullableNumberEqual(expectedVolume, actualVolume)
                    : ExactNullableObjectNumberEqual(expectedVolume, actualVolume)) ||
                !(allowFreshVerifyRoundoff
                    ? MeasuredAreaEqual(expectedArea, actualArea)
                    : ExactObjectNumberEqual(expectedArea, actualArea)) ||
                !RevolveFaceGeometryRecordsEqual(expectedFaces, actualFaces, i,
                    allowFreshVerifyRoundoff, acceptedUvDifferences, ref acceptedUvDifferenceCount, out failure))
            {
                if (failure == null) failure = "body_measurement_or_face_geometry_mismatch:" + i.ToString(CultureInfo.InvariantCulture);
                return false;
            }

            foreach (KeyValuePair<string, object> item in expectedBody)
            {
                if (String.Equals(item.Key, "volume_mm3", StringComparison.Ordinal) ||
                    String.Equals(item.Key, "surface_area_mm2", StringComparison.Ordinal) ||
                    String.Equals(item.Key, "faces", StringComparison.Ordinal)) continue;
                object value;
                if (!actualBody.TryGetValue(item.Key, out value) ||
                    !RevolveGeometryValueEqual(item.Value, value))
                { failure = "body_value_mismatch:" + i.ToString(CultureInfo.InvariantCulture) + "." + item.Key; return false; }
            }
        }
        return true;
    }

    private static bool RevolveFaceGeometryRecordsEqual(object expected, object actual, int bodyIndex,
        bool allowFreshVerifyRoundoff, List<object> acceptedUvDifferences, ref int acceptedUvDifferenceCount,
        out string failure)
    {
        failure = null;
        IList expectedFaces = expected as IList;
        IList actualFaces = actual as IList;
        if (expectedFaces == null || actualFaces == null || expectedFaces.Count != actualFaces.Count)
        { failure = "face_list_shape_mismatch:" + bodyIndex.ToString(CultureInfo.InvariantCulture); return false; }
        for (int i = 0; i < expectedFaces.Count; i++)
        {
            Dictionary<string, object> expectedFace = expectedFaces[i] as Dictionary<string, object>;
            Dictionary<string, object> actualFace = actualFaces[i] as Dictionary<string, object>;
            object expectedArea, actualArea, expectedUv, actualUv;
            if (expectedFace == null || actualFace == null || expectedFace.Count != actualFace.Count ||
                !expectedFace.TryGetValue("area_mm2", out expectedArea) ||
                !actualFace.TryGetValue("area_mm2", out actualArea) ||
                !(allowFreshVerifyRoundoff
                    ? MeasuredAreaEqual(expectedArea, actualArea)
                    : ExactObjectNumberEqual(expectedArea, actualArea)))
            { failure = "face_record_or_area_mismatch:" + bodyIndex.ToString(CultureInfo.InvariantCulture) + "." + i.ToString(CultureInfo.InvariantCulture); return false; }
            if (!expectedFace.TryGetValue("uv_limits", out expectedUv) ||
                !actualFace.TryGetValue("uv_limits", out actualUv) ||
                !RevolveUvLimitsEqual(expectedUv, actualUv, bodyIndex, i, allowFreshVerifyRoundoff,
                    acceptedUvDifferences, ref acceptedUvDifferenceCount))
            { failure = "face_uv_limits_mismatch:" + bodyIndex.ToString(CultureInfo.InvariantCulture) + "." + i.ToString(CultureInfo.InvariantCulture); return false; }
            foreach (KeyValuePair<string, object> item in expectedFace)
            {
                if (String.Equals(item.Key, "area_mm2", StringComparison.Ordinal) ||
                    String.Equals(item.Key, "uv_limits", StringComparison.Ordinal)) continue;
                object value;
                if (!actualFace.TryGetValue(item.Key, out value) ||
                    !RevolveGeometryValueEqual(item.Value, value))
                { failure = "face_value_mismatch:" + bodyIndex.ToString(CultureInfo.InvariantCulture) + "." + i.ToString(CultureInfo.InvariantCulture) + "." + item.Key; return false; }
            }
        }
        return true;
    }

    private static bool RevolveUvLimitsEqual(object expected, object actual, int bodyIndex,
        int faceIndex, bool allowFreshVerifyRoundoff, List<object> acceptedDifferences,
        ref int acceptedDifferenceCount)
    {
        Array expectedArray = expected as Array;
        Array actualArray = actual as Array;
        if (expectedArray == null || actualArray == null || expectedArray.Rank != 1 || actualArray.Rank != 1 ||
            expectedArray.GetLowerBound(0) != 0 || actualArray.GetLowerBound(0) != 0 ||
            expectedArray.GetLength(0) != 4 || actualArray.GetLength(0) != 4) return false;
        for (int i = 0; i < 4; i++)
        {
            object expectedValueRaw = expectedArray.GetValue(i);
            object actualValueRaw = actualArray.GetValue(i);
            if (!(expectedValueRaw is double) || !(actualValueRaw is double)) return false;
            double expectedValue = (double)expectedValueRaw;
            double actualValue = (double)actualValueRaw;
            if (!Ug11P2ReadSupport.IsFinite(expectedValue) || !Ug11P2ReadSupport.IsFinite(actualValue)) return false;
            bool rawTokenMatches = String.Equals(expectedValue.ToString("R", CultureInfo.InvariantCulture),
                actualValue.ToString("R", CultureInfo.InvariantCulture), StringComparison.Ordinal);
            if (!allowFreshVerifyRoundoff)
            {
                if (expectedValue != actualValue || !rawTokenMatches) return false;
                continue;
            }
            double difference = Math.Abs(expectedValue - actualValue);
            double tolerance = CanonicalUvRoundoffMultiplier * MachineEpsilon *
                Math.Max(1.0, Math.Max(Math.Abs(expectedValue), Math.Abs(actualValue)));
            if (!Ug11P2ReadSupport.IsFinite(difference) || difference > tolerance) return false;
            if (!rawTokenMatches && acceptedDifferenceCount < Int32.MaxValue)
            {
                acceptedDifferenceCount++;
                if (acceptedDifferences.Count < CanonicalMaxDetailedRoundoffDifferences)
                {
                    acceptedDifferences.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "path", "bodies[" + bodyIndex.ToString(CultureInfo.InvariantCulture) + "].faces[" + faceIndex.ToString(CultureInfo.InvariantCulture) + "].uv_limits[" + i.ToString(CultureInfo.InvariantCulture) + "]" },
                        { "expected_value", expectedValue },
                        { "actual_value", actualValue },
                        { "absolute_difference", difference },
                        { "maximum_allowed_difference", tolerance }
                    });
                }
            }
        }
        return true;
    }

    private static bool ExactNullableObjectNumberEqual(object expected, object actual)
    {
        if (expected == null || actual == null) return expected == null && actual == null;
        double expectedValue, actualValue, delta, tol;
        return Ug11ExtrudeSupport.TryFiniteNumber(expected, out expectedValue) &&
            Ug11ExtrudeSupport.TryFiniteNumber(actual, out actualValue) &&
            WithinStrictMeasureRoundoff(expectedValue, actualValue, out delta, out tol);
    }

    private static bool ExactObjectNumberEqual(object expected, object actual)
    {
        double expectedValue, actualValue;
        return Ug11ExtrudeSupport.TryFiniteNumber(expected, out expectedValue) &&
            Ug11ExtrudeSupport.TryFiniteNumber(actual, out actualValue) &&
            expectedValue == actualValue;
    }

    private static bool MeasuredAreaEqual(object expected, object actual)
    {
        double expectedValue, actualValue;
        return Ug11ExtrudeSupport.TryFiniteNumber(expected, out expectedValue) &&
            Ug11ExtrudeSupport.TryFiniteNumber(actual, out actualValue) &&
            Ug11ExtrudeSupport.NearlyEqual(expectedValue, actualValue);
    }

    private static bool RevolveGeometryValueEqual(object expected, object actual)
    {
        if (expected == null || actual == null) return expected == null && actual == null;
        Dictionary<string, object> expectedMap = expected as Dictionary<string, object>;
        Dictionary<string, object> actualMap = actual as Dictionary<string, object>;
        if (expectedMap != null || actualMap != null)
        {
            if (expectedMap == null || actualMap == null || expectedMap.Count != actualMap.Count) return false;
            foreach (KeyValuePair<string, object> item in expectedMap)
            {
                object value;
                if (!actualMap.TryGetValue(item.Key, out value) ||
                    !RevolveGeometryValueEqual(item.Value, value)) return false;
            }
            return true;
        }
        Array expectedArray = expected as Array;
        Array actualArray = actual as Array;
        if (expectedArray != null || actualArray != null)
        {
            if (expectedArray == null || actualArray == null || expectedArray.Rank != actualArray.Rank) return false;
            for (int dimension = 0; dimension < expectedArray.Rank; dimension++)
                if (expectedArray.GetLength(dimension) != actualArray.GetLength(dimension) ||
                    expectedArray.GetLowerBound(dimension) != actualArray.GetLowerBound(dimension)) return false;
            IEnumerator expectedElements = expectedArray.GetEnumerator();
            IEnumerator actualElements = actualArray.GetEnumerator();
            while (true)
            {
                bool expectedHasValue = expectedElements.MoveNext();
                bool actualHasValue = actualElements.MoveNext();
                if (expectedHasValue != actualHasValue) return false;
                if (!expectedHasValue) return true;
                if (!RevolveGeometryValueEqual(expectedElements.Current, actualElements.Current)) return false;
            }
        }
        IList expectedList = expected as IList;
        IList actualList = actual as IList;
        if (expectedList != null || actualList != null)
        {
            if (expectedList == null || actualList == null || expectedList.Count != actualList.Count) return false;
            for (int i = 0; i < expectedList.Count; i++)
                if (!RevolveGeometryValueEqual(expectedList[i], actualList[i])) return false;
            return true;
        }
        return Object.Equals(expected, actual);
    }

    private sealed class CanonicalPathSegment
    {
        internal readonly string Key;
        internal readonly int Index;
        internal readonly bool IsIndex;

        private CanonicalPathSegment(string key, int index, bool isIndex)
        {
            Key = key;
            Index = index;
            IsIndex = isIndex;
        }

        internal static CanonicalPathSegment ForKey(string key)
        {
            return new CanonicalPathSegment(key, -1, false);
        }

        internal static CanonicalPathSegment ForIndex(int index)
        {
            return new CanonicalPathSegment(null, index, true);
        }
    }

    private sealed class CanonicalCursor
    {
        internal readonly string Text;
        internal int Position;

        internal CanonicalCursor(string text)
        {
            Text = text;
            Position = 0;
        }

        internal bool AtEnd { get { return Position == Text.Length; } }

        internal bool Peek(char value)
        {
            return Position < Text.Length && Text[Position] == value;
        }

        internal bool StartsWith(string value)
        {
            return Position <= Text.Length - value.Length &&
                String.CompareOrdinal(Text, Position, value, 0, value.Length) == 0;
        }

        internal bool TryConsume(char value)
        {
            if (!Peek(value)) return false;
            Position++;
            return true;
        }

        internal bool TryConsume(string value)
        {
            if (!StartsWith(value)) return false;
            Position += value.Length;
            return true;
        }

        internal bool LooksLikeEncodedString()
        {
            if (Position >= Text.Length || Text[Position] < '0' || Text[Position] > '9') return false;
            int cursor = Position;
            while (cursor < Text.Length && Text[cursor] >= '0' && Text[cursor] <= '9') cursor++;
            return cursor < Text.Length && Text[cursor] == ':';
        }

        internal bool TryReadEncodedString(out string value)
        {
            value = null;
            if (!LooksLikeEncodedString()) return false;
            int colon = Text.IndexOf(':', Position);
            if (colon < 0) return false;
            int length;
            string lengthToken = Text.Substring(Position, colon - Position);
            if (!Int32.TryParse(lengthToken, NumberStyles.None,
                CultureInfo.InvariantCulture, out length) || length < 0 ||
                !String.Equals(lengthToken, length.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)) return false;
            int valueStart = colon + 1;
            if (length > Text.Length - valueStart) return false;
            value = Text.Substring(valueStart, length);
            Position = valueStart + length;
            return true;
        }

        internal bool TryReadIntegerUntil(char delimiter, out int value)
        {
            value = 0;
            int end = Text.IndexOf(delimiter, Position);
            if (end < 0 || end == Position) return false;
            string token = Text.Substring(Position, end - Position);
            if (!Int32.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
                return false;
            if (!String.Equals(token, value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                return false;
            Position = end + 1;
            return true;
        }

        internal bool TryReadScalarToken(out string raw)
        {
            raw = null;
            int end = Text.IndexOf(';', Position);
            if (end < 0 || end == Position) return false;
            raw = Text.Substring(Position, end + 1 - Position);
            Position = end + 1;
            return true;
        }
    }

    private sealed class CanonicalBodyFingerprintComparer
    {
        private readonly CanonicalCursor _expected;
        private readonly CanonicalCursor _actual;
        private readonly List<CanonicalPathSegment> _path = new List<CanonicalPathSegment>();
        private int _depth;

        internal readonly List<object> AcceptedDifferences = new List<object>();
        internal int AcceptedDifferenceCount;
        internal int OmittedAcceptedDifferenceCount;
        internal Dictionary<string, object> Failure;

        internal CanonicalBodyFingerprintComparer(string expected, string actual)
        {
            _expected = new CanonicalCursor(expected);
            _actual = new CanonicalCursor(actual);
        }

        internal bool Compare()
        {
            if (!CompareValue()) return false;
            if (!_expected.AtEnd || !_actual.AtEnd)
                return Fail("trailing_canonical_data");
            return true;
        }

        private bool CompareValue()
        {
            if (_depth >= 64) return Fail("canonical_nesting_depth_exceeded");
            _depth++;
            try { return CompareValueCore(); }
            finally { _depth--; }
        }

        private bool CompareValueCore()
        {
            string targetArrayKind = TargetArrayKind(_path);
            if (targetArrayKind != null) return CompareTargetArray(targetArrayKind);

            bool expectedMap = _expected.Peek('{');
            bool actualMap = _actual.Peek('{');
            if (expectedMap || actualMap)
                return expectedMap && actualMap ? CompareMap() : Fail("canonical_value_kind_mismatch");

            bool expectedList = _expected.Peek('[');
            bool actualList = _actual.Peek('[');
            if (expectedList || actualList)
                return expectedList && actualList ? CompareList() : Fail("canonical_value_kind_mismatch");

            bool expectedArray = _expected.StartsWith("array(");
            bool actualArray = _actual.StartsWith("array(");
            if (expectedArray || actualArray)
                return expectedArray && actualArray ? CompareArray() : Fail("canonical_value_kind_mismatch");

            bool expectedNull = _expected.StartsWith("null;");
            bool actualNull = _actual.StartsWith("null;");
            if (expectedNull || actualNull)
            {
                if (!expectedNull || !actualNull) return Fail("canonical_value_kind_mismatch");
                return _expected.TryConsume("null;") && _actual.TryConsume("null;") ||
                    Fail("invalid_null_token");
            }

            bool expectedString = _expected.LooksLikeEncodedString();
            bool actualString = _actual.LooksLikeEncodedString();
            if (expectedString || actualString)
            {
                string expectedValue, actualValue;
                if (!expectedString || !actualString ||
                    !_expected.TryReadEncodedString(out expectedValue) ||
                    !_actual.TryReadEncodedString(out actualValue)) return Fail("invalid_or_mismatched_string_token");
                return String.Equals(expectedValue, actualValue, StringComparison.Ordinal) ||
                    Fail("canonical_string_value_mismatch");
            }

            return CompareScalarExact();
        }

        private bool CompareMap()
        {
            if (!_expected.TryConsume('{') || !_actual.TryConsume('{')) return Fail("invalid_map_start");
            string previousKey = null;
            while (true)
            {
                bool expectedEnd = _expected.Peek('}');
                bool actualEnd = _actual.Peek('}');
                if (expectedEnd || actualEnd)
                {
                    if (!expectedEnd || !actualEnd) return Fail("map_key_set_mismatch");
                    _expected.TryConsume('}');
                    _actual.TryConsume('}');
                    return true;
                }

                string expectedKey, actualKey;
                if (!_expected.TryReadEncodedString(out expectedKey) ||
                    !_actual.TryReadEncodedString(out actualKey)) return Fail("invalid_map_key");
                if (!String.Equals(expectedKey, actualKey, StringComparison.Ordinal))
                    return Fail("map_key_mismatch");
                if (previousKey != null && StringComparer.Ordinal.Compare(previousKey, expectedKey) >= 0)
                    return Fail("noncanonical_map_key_order");
                previousKey = expectedKey;
                _path.Add(CanonicalPathSegment.ForKey(expectedKey));
                bool childMatches = CompareValue();
                _path.RemoveAt(_path.Count - 1);
                if (!childMatches) return false;
            }
        }

        private bool CompareList()
        {
            if (!_expected.TryConsume('[') || !_actual.TryConsume('[')) return Fail("invalid_list_start");
            int index = 0;
            while (true)
            {
                bool expectedEnd = _expected.Peek(']');
                bool actualEnd = _actual.Peek(']');
                if (expectedEnd || actualEnd)
                {
                    if (!expectedEnd || !actualEnd) return Fail("list_length_mismatch");
                    _expected.TryConsume(']');
                    _actual.TryConsume(']');
                    return true;
                }

                _path.Add(CanonicalPathSegment.ForIndex(index));
                bool childMatches = CompareValue();
                _path.RemoveAt(_path.Count - 1);
                if (!childMatches) return false;
                index++;
            }
        }

        private bool CompareArray()
        {
            int[] expectedLowerBounds, expectedLengths, actualLowerBounds, actualLengths;
            int expectedElementCount, actualElementCount;
            if (!TryReadArrayHeader(_expected, out expectedLowerBounds, out expectedLengths, out expectedElementCount) ||
                !TryReadArrayHeader(_actual, out actualLowerBounds, out actualLengths, out actualElementCount))
                return Fail("invalid_array_shape_header");
            if (!IntArrayEqual(expectedLowerBounds, actualLowerBounds) ||
                !IntArrayEqual(expectedLengths, actualLengths) || expectedElementCount != actualElementCount)
                return Fail("array_rank_shape_or_lower_bound_mismatch");
            for (int i = 0; i < expectedElementCount; i++)
            {
                _path.Add(CanonicalPathSegment.ForIndex(i));
                bool childMatches = CompareValue();
                _path.RemoveAt(_path.Count - 1);
                if (!childMatches) return false;
            }
            if (!_expected.TryConsume(']') || !_actual.TryConsume(']')) return Fail("array_element_count_mismatch");
            return true;
        }

        private bool CompareTargetArray(string kind)
        {
            int expectedLength = kind == "uv_limits" ? 4 : kind == "surface_uv" ? 2 : 3;
            int[] expectedLowerBounds, expectedLengths, actualLowerBounds, actualLengths;
            int expectedElementCount, actualElementCount;
            if (!TryReadArrayHeader(_expected, out expectedLowerBounds, out expectedLengths, out expectedElementCount) ||
                !TryReadArrayHeader(_actual, out actualLowerBounds, out actualLengths, out actualElementCount))
                return Fail("invalid_allowlisted_array_header");
            if (!IsExpectedTargetArrayShape(expectedLowerBounds, expectedLengths, expectedElementCount, expectedLength) ||
                !IsExpectedTargetArrayShape(actualLowerBounds, actualLengths, actualElementCount, expectedLength) ||
                !IntArrayEqual(expectedLowerBounds, actualLowerBounds) ||
                !IntArrayEqual(expectedLengths, actualLengths))
                return Fail("allowlisted_array_rank_shape_or_lower_bound_mismatch");

            if (kind == "point_mm") return ComparePointVector(expectedLength);
            if (kind == "normal") return CompareNormalVector(expectedLength);

            for (int i = 0; i < expectedLength; i++)
            {
                _path.Add(CanonicalPathSegment.ForIndex(i));
                string expectedRaw, actualRaw;
                double expectedValue, actualValue;
                if (!TryReadFiniteNumber(_expected, out expectedRaw, out expectedValue) ||
                    !TryReadFiniteNumber(_actual, out actualRaw, out actualValue))
                {
                    bool failed = Fail("allowlisted_value_is_not_finite_numeric");
                    _path.RemoveAt(_path.Count - 1);
                    return failed;
                }
                double difference = Math.Abs(expectedValue - actualValue);
                double tolerance = CanonicalUvRoundoffMultiplier * MachineEpsilon *
                    Math.Max(1.0, Math.Max(Math.Abs(expectedValue), Math.Abs(actualValue)));
                if (Double.IsNaN(difference) || Double.IsInfinity(difference) || difference > tolerance)
                {
                    bool failed = FailNumeric("uv_parameter_roundoff_exceeded", expectedRaw,
                        actualRaw, expectedValue, actualValue, difference, tolerance);
                    _path.RemoveAt(_path.Count - 1);
                    return failed;
                }
                if (!String.Equals(expectedRaw, actualRaw, StringComparison.Ordinal))
                {
                    AddAcceptedDifference(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "path", PathText(_path) },
                        { "category", "uv_parameter" },
                        { "expected_canonical_token", expectedRaw },
                        { "actual_canonical_token", actualRaw },
                        { "expected_value", expectedValue },
                        { "actual_value", actualValue },
                        { "absolute_difference", difference },
                        { "maximum_allowed_difference", tolerance }
                    });
                }
                _path.RemoveAt(_path.Count - 1);
            }
            if (!_expected.TryConsume(']') || !_actual.TryConsume(']')) return Fail("allowlisted_array_element_count_mismatch");
            return true;
        }

        private bool ComparePointVector(int length)
        {
            double[] expectedValues, actualValues;
            string[] expectedTokens, actualTokens;
            if (!ReadFiniteVector(length, out expectedValues, out expectedTokens, out actualValues, out actualTokens))
                return false;
            if (!_expected.TryConsume(']') || !_actual.TryConsume(']')) return Fail("point_vector_element_count_mismatch");
            if (VectorNumericValuesEqual(expectedValues, actualValues)) return true;

            double difference = EuclideanDifference(expectedValues, actualValues);
            double scale = MaxAbs(expectedValues, actualValues);
            double tolerance = Math.Min(CanonicalPointRoundoffMultiplier * MachineEpsilon *
                Math.Max(1.0, scale), CanonicalPointMaxDifferenceMm);
            if (Double.IsNaN(difference) || Double.IsInfinity(difference) || difference > tolerance)
                return FailVector("point_mm_roundoff_exceeded", "sample_point_euclidean_mm",
                    expectedTokens, actualTokens, expectedValues, actualValues, difference, tolerance);
            AddAcceptedDifference(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "path", PathText(_path) },
                { "category", "sample_point_mm" },
                { "expected_canonical_tokens", StringArrayAsObjects(expectedTokens) },
                { "actual_canonical_tokens", StringArrayAsObjects(actualTokens) },
                { "expected_values_mm", NumberArrayAsObjects(expectedValues) },
                { "actual_values_mm", NumberArrayAsObjects(actualValues) },
                { "euclidean_difference_mm", difference },
                { "maximum_allowed_difference_mm", tolerance }
            });
            return true;
        }

        private bool CompareNormalVector(int length)
        {
            double[] expectedValues, actualValues;
            string[] expectedTokens, actualTokens;
            if (!ReadFiniteVector(length, out expectedValues, out expectedTokens, out actualValues, out actualTokens))
                return false;
            if (!_expected.TryConsume(']') || !_actual.TryConsume(']')) return Fail("normal_vector_element_count_mismatch");
            if (VectorNumericValuesEqual(expectedValues, actualValues)) return true;

            double maximumComponentDifference = 0.0;
            double maximumComponentTolerance = 0.0;
            for (int i = 0; i < length; i++)
            {
                _path.Add(CanonicalPathSegment.ForIndex(i));
                double difference = Math.Abs(expectedValues[i] - actualValues[i]);
                double tolerance = CanonicalNormalComponentRoundoffMultiplier * MachineEpsilon *
                    Math.Max(1.0, Math.Max(Math.Abs(expectedValues[i]), Math.Abs(actualValues[i])));
                maximumComponentDifference = Math.Max(maximumComponentDifference, difference);
                maximumComponentTolerance = Math.Max(maximumComponentTolerance, tolerance);
                if (Double.IsNaN(difference) || Double.IsInfinity(difference) || difference > tolerance)
                {
                    bool failed = FailNumeric("normal_component_roundoff_exceeded", expectedTokens[i],
                        actualTokens[i], expectedValues[i], actualValues[i], difference, tolerance);
                    _path.RemoveAt(_path.Count - 1);
                    return failed;
                }
                _path.RemoveAt(_path.Count - 1);
            }

            double expectedLength = VectorLength(expectedValues);
            double actualLength = VectorLength(actualValues);
            double normTolerance = CanonicalNormalLengthRoundoffMultiplier * MachineEpsilon *
                Math.Max(1.0, Math.Max(expectedLength, actualLength));
            if (Double.IsNaN(expectedLength) || Double.IsInfinity(expectedLength) ||
                Double.IsNaN(actualLength) || Double.IsInfinity(actualLength) ||
                Math.Abs(expectedLength - 1.0) > normTolerance ||
                Math.Abs(actualLength - 1.0) > normTolerance)
                return FailVector("normal_vector_not_unit_within_machine_roundoff", "normal_unit_norm",
                    expectedTokens, actualTokens, expectedValues, actualValues,
                    Math.Abs(expectedLength - actualLength), normTolerance);

            double angle = VectorAngle(expectedValues, actualValues, expectedLength, actualLength);
            if (Double.IsNaN(angle) || Double.IsInfinity(angle) || angle > CanonicalNormalMaxAngleRad)
                return FailVector("normal_vector_angle_exceeded", "normal_angle_rad",
                    expectedTokens, actualTokens, expectedValues, actualValues, angle,
                    CanonicalNormalMaxAngleRad);
            AddAcceptedDifference(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "path", PathText(_path) },
                { "category", "sample_normal" },
                { "expected_canonical_tokens", StringArrayAsObjects(expectedTokens) },
                { "actual_canonical_tokens", StringArrayAsObjects(actualTokens) },
                { "expected_values", NumberArrayAsObjects(expectedValues) },
                { "actual_values", NumberArrayAsObjects(actualValues) },
                { "maximum_component_difference", maximumComponentDifference },
                { "maximum_allowed_component_difference", maximumComponentTolerance },
                { "expected_unit_norm", expectedLength },
                { "actual_unit_norm", actualLength },
                { "unit_norm_tolerance", normTolerance },
                { "angle_difference_rad", angle },
                { "maximum_allowed_angle_rad", CanonicalNormalMaxAngleRad }
            });
            return true;
        }

        private bool ReadFiniteVector(int length, out double[] expectedValues, out string[] expectedTokens,
            out double[] actualValues, out string[] actualTokens)
        {
            expectedValues = new double[length];
            actualValues = new double[length];
            expectedTokens = new string[length];
            actualTokens = new string[length];
            for (int i = 0; i < length; i++)
            {
                _path.Add(CanonicalPathSegment.ForIndex(i));
                if (!TryReadFiniteNumber(_expected, out expectedTokens[i], out expectedValues[i]) ||
                    !TryReadFiniteNumber(_actual, out actualTokens[i], out actualValues[i]))
                {
                    bool failed = Fail("allowlisted_vector_value_is_not_finite_numeric");
                    _path.RemoveAt(_path.Count - 1);
                    return failed;
                }
                _path.RemoveAt(_path.Count - 1);
            }
            return true;
        }

        private bool CompareScalarExact()
        {
            string expectedRaw, actualRaw;
            if (!_expected.TryReadScalarToken(out expectedRaw) || !_actual.TryReadScalarToken(out actualRaw))
                return Fail("invalid_scalar_token");
            bool expectedBoolean = expectedRaw == "True;" || expectedRaw == "False;";
            bool actualBoolean = actualRaw == "True;" || actualRaw == "False;";
            if (expectedBoolean || actualBoolean)
                return expectedBoolean && actualBoolean && String.Equals(expectedRaw, actualRaw, StringComparison.Ordinal) ||
                    Fail("canonical_boolean_mismatch");

            double expectedValue, actualValue;
            if (!TryParseFiniteNumberToken(expectedRaw, out expectedValue) ||
                !TryParseFiniteNumberToken(actualRaw, out actualValue))
                return Fail("nonfinite_or_invalid_canonical_number");
            return String.Equals(expectedRaw, actualRaw, StringComparison.Ordinal) ||
                Fail("non_allowlisted_numeric_token_mismatch");
        }

        private bool TryReadArrayHeader(CanonicalCursor cursor, out int[] lowerBounds,
            out int[] lengths, out int elementCount)
        {
            lowerBounds = null;
            lengths = null;
            elementCount = 0;
            if (!cursor.TryConsume("array(")) return false;
            int rank;
            if (!cursor.TryReadIntegerUntil(':', out rank) || rank < 1 || rank > 32) return false;
            lowerBounds = new int[rank];
            lengths = new int[rank];
            long total = 1;
            for (int i = 0; i < rank; i++)
            {
                if (!cursor.TryReadIntegerUntil(',', out lowerBounds[i]) ||
                    !cursor.TryReadIntegerUntil(';', out lengths[i]) || lengths[i] < 0) return false;
                total *= lengths[i];
                if (total > Int32.MaxValue) return false;
            }
            if (!cursor.TryConsume(")[")) return false;
            elementCount = (int)total;
            return true;
        }

        private bool TryReadFiniteNumber(CanonicalCursor cursor, out string raw, out double value)
        {
            raw = null;
            value = 0.0;
            if (!cursor.TryReadScalarToken(out raw) || !TryParseFiniteNumberToken(raw, out value))
                return Fail("nonfinite_or_invalid_allowlisted_number");
            return true;
        }

        private static bool TryParseFiniteNumberToken(string raw, out double value)
        {
            value = 0.0;
            if (String.IsNullOrEmpty(raw) || raw[raw.Length - 1] != ';') return false;
            string token = raw.Substring(0, raw.Length - 1);
            return Double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                !Double.IsNaN(value) && !Double.IsInfinity(value);
        }

        private bool Fail(string reason)
        {
            if (Failure == null)
            {
                Failure = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "path", PathText(_path) },
                    { "reason", reason },
                    { "expected_position", _expected.Position },
                    { "actual_position", _actual.Position }
                };
            }
            return false;
        }

        private bool FailNumeric(string reason, string expectedRaw, string actualRaw,
            double expectedValue, double actualValue, double difference, double tolerance)
        {
            if (Failure == null)
            {
                Failure = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "path", PathText(_path) },
                    { "reason", reason },
                    { "expected_canonical_token", expectedRaw },
                    { "actual_canonical_token", actualRaw },
                    { "expected_value", expectedValue },
                    { "actual_value", actualValue },
                    { "difference", FiniteOrNull(difference) },
                    { "difference_is_finite", IsFinite(difference) },
                    { "maximum_allowed_difference", FiniteOrNull(tolerance) },
                    { "maximum_allowed_difference_is_finite", IsFinite(tolerance) }
                };
            }
            return false;
        }

        private bool FailVector(string reason, string metric, string[] expectedTokens,
            string[] actualTokens, double[] expectedValues, double[] actualValues,
            double difference, double tolerance)
        {
            if (Failure == null)
            {
                Failure = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "path", PathText(_path) },
                    { "reason", reason },
                    { "metric", metric },
                    { "expected_canonical_tokens", StringArrayAsObjects(expectedTokens) },
                    { "actual_canonical_tokens", StringArrayAsObjects(actualTokens) },
                    { "expected_values", NumberArrayAsObjects(expectedValues) },
                    { "actual_values", NumberArrayAsObjects(actualValues) },
                    { "difference", FiniteOrNull(difference) },
                    { "difference_is_finite", IsFinite(difference) },
                    { "maximum_allowed_difference", FiniteOrNull(tolerance) },
                    { "maximum_allowed_difference_is_finite", IsFinite(tolerance) }
                };
            }
            return false;
        }

        private static bool IsFinite(double value)
        {
            return !Double.IsNaN(value) && !Double.IsInfinity(value);
        }

        private static object FiniteOrNull(double value)
        {
            return IsFinite(value) ? (object)value : null;
        }

        private void AddAcceptedDifference(Dictionary<string, object> difference)
        {
            AcceptedDifferenceCount++;
            if (AcceptedDifferences.Count < CanonicalMaxDetailedRoundoffDifferences)
                AcceptedDifferences.Add(difference);
            else OmittedAcceptedDifferenceCount++;
        }

        private static string TargetArrayKind(List<CanonicalPathSegment> path)
        {
            if (path.Count == 3 && PathKey(path, 0, "faces") && PathIndex(path, 1) &&
                PathKey(path, 2, "uv_limits")) return "uv_limits";
            if (path.Count == 5 && PathKey(path, 0, "faces") && PathIndex(path, 1) &&
                PathKey(path, 2, "surface_samples") && PathIndex(path, 3))
            {
                if (PathKey(path, 4, "uv")) return "surface_uv";
                if (PathKey(path, 4, "point_mm")) return "point_mm";
                if (PathKey(path, 4, "normal")) return "normal";
            }
            return null;
        }

        private static bool PathKey(List<CanonicalPathSegment> path, int index, string key)
        {
            return index < path.Count && !path[index].IsIndex &&
                String.Equals(path[index].Key, key, StringComparison.Ordinal);
        }

        private static bool PathIndex(List<CanonicalPathSegment> path, int index)
        {
            return index < path.Count && path[index].IsIndex;
        }

        private static bool IsExpectedTargetArrayShape(int[] lowerBounds, int[] lengths,
            int elementCount, int expectedLength)
        {
            return lowerBounds != null && lengths != null && lowerBounds.Length == 1 && lengths.Length == 1 &&
                lowerBounds[0] == 0 && lengths[0] == expectedLength && elementCount == expectedLength;
        }

        private static bool IntArrayEqual(int[] left, int[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }

        private static bool VectorNumericValuesEqual(double[] left, double[] right)
        {
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }

        private static double VectorLength(double[] vector)
        {
            double scale = 0.0;
            for (int i = 0; i < vector.Length; i++) scale = Math.Max(scale, Math.Abs(vector[i]));
            if (scale == 0.0) return 0.0;
            double sum = 0.0;
            for (int i = 0; i < vector.Length; i++)
            {
                double component = vector[i] / scale;
                sum += component * component;
            }
            return scale * Math.Sqrt(sum);
        }

        private static double VectorAngle(double[] left, double[] right, double leftLength, double rightLength)
        {
            double ax = left[0] / leftLength, ay = left[1] / leftLength, az = left[2] / leftLength;
            double bx = right[0] / rightLength, by = right[1] / rightLength, bz = right[2] / rightLength;
            double cx = ay * bz - az * by;
            double cy = az * bx - ax * bz;
            double cz = ax * by - ay * bx;
            double crossLength = Math.Sqrt(cx * cx + cy * cy + cz * cz);
            double dot = ax * bx + ay * by + az * bz;
            return Math.Atan2(crossLength, dot);
        }

        private static double EuclideanDifference(double[] left, double[] right)
        {
            double[] delta = new double[left.Length];
            for (int i = 0; i < left.Length; i++) delta[i] = left[i] - right[i];
            return VectorLength(delta);
        }

        private static double MaxAbs(double[] left, double[] right)
        {
            double result = 0.0;
            for (int i = 0; i < left.Length; i++) result = Math.Max(result, Math.Abs(left[i]));
            for (int i = 0; i < right.Length; i++) result = Math.Max(result, Math.Abs(right[i]));
            return result;
        }

        private static List<object> NumberArrayAsObjects(double[] values)
        {
            List<object> result = new List<object>();
            if (values != null) foreach (double value in values) result.Add(value);
            return result;
        }

        private static List<object> StringArrayAsObjects(string[] values)
        {
            List<object> result = new List<object>();
            if (values != null) foreach (string value in values) result.Add(value);
            return result;
        }

        private static string PathText(List<CanonicalPathSegment> path)
        {
            StringBuilder result = new StringBuilder();
            foreach (CanonicalPathSegment segment in path)
            {
                if (segment.IsIndex) result.Append('[').Append(segment.Index).Append(']');
                else
                {
                    if (result.Length > 0) result.Append('.');
                    result.Append(segment.Key);
                }
            }
            return result.ToString();
        }
    }
}
