using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NXOpen.Utilities;
using NxSketchMcp.M2;

internal sealed class Ug11ResolvedFace
{
    internal Body Body;
    internal string BodyId;
    internal string BodyTag;
    internal Face Face;
    internal string FaceId;
    internal string FaceTag;
    internal double[] Point;
    internal double[] Origin;
    internal double[] Normal;
    internal double[] XAxis;
    internal double[] YAxis;
    internal double[] Bounds;
    internal double PlaneOffset;
    internal double PlaneCoordinate;
    internal double AreaMm2;
    internal int EdgeCount;
    internal List<string> BoundaryTypes;
    internal bool BoundarySupported;
    internal string BoundaryReason;
    internal List<List<double[]>> Loops;
}

internal sealed class Ug11PlaneReadback
{
    internal bool Exists;
    internal PlaneTypes.MethodType Method;
    internal string MethodText;
    internal string JournalId;
    internal Point3d Origin;
    internal Vector3d Normal;
    internal NXObject[] Geometry;
}

internal sealed class Ug11LinearReference
{
    public NXObject Object;
    public Line AsLine;
    public Edge AsEdge;
    public Point3d Start;
    public Point3d End;
    public string Id;
    public bool IsEdge;
}

internal static class Ug11P2ReadSupport
{
    internal const double VectorTolerance = 1e-7;
    internal const double FrameToleranceMm = 1e-4;
    internal const double AngleToleranceDeg = 1e-4;
    internal const double DatumLineLengthToleranceMm = 1e-6;
    internal const double DatumLineParallelTolerance = 1e-10;
    internal const double DatumLinePlaneToleranceMm = 1e-6;
    internal const double DatumLineDirectionTolerance = 1e-7;
    internal const double FaceNormalDotTolerance = 0.999;
    internal const double BoundaryChordToleranceMm = 0.001;
    internal const double DomainClearanceMm = 0.0;

    internal const string M4SelectorAttribute = "NX_SKETCH_MCP_M4_SELECTOR";
    internal const string M4BodyAttribute = "NX_SKETCH_MCP_M4_BODY";
    internal const string M4DomainAttribute = "NX_SKETCH_MCP_M4_IN_DOMAIN";
    internal const string M4BoundaryMethodAttribute = "NX_SKETCH_MCP_M4_BOUNDARY_METHOD";
    internal const string M4CutFeatureAttribute = "M4_SUPPORT_OWN_CUT_FEATURE_IDS";

    internal static double CleanZero(double value)
    {
        if (Double.IsNaN(value) || Double.IsInfinity(value))
            throw new M2ModelException("MODEL_READ_FAILED", "NX returned a non-finite numeric value");
        return value == 0.0 ? 0.0 : value;
    }

    internal static bool IsFinite(double value)
    {
        return !Double.IsNaN(value) && !Double.IsInfinity(value);
    }

    internal static void EnsureFinite(double value, string field)
    {
        if (Double.IsNaN(value) || Double.IsInfinity(value))
            throw new M2ModelException("INVALID_REQUEST", field + " must be finite");
    }

    internal static string NumberText(double value)
    {
        if (Double.IsNaN(value) || Double.IsInfinity(value))
            throw new M2ModelException("MODEL_READ_FAILED", "NX returned a non-finite numeric value");
        if (value == 0.0) return "0";
        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    internal static List<object> PointList(Point3d point)
    {
        return new List<object> { CleanZero(point.X), CleanZero(point.Y), CleanZero(point.Z) };
    }

    internal static List<object> VectorList(double x, double y, double z)
    {
        return new List<object> { CleanZero(x), CleanZero(y), CleanZero(z) };
    }

    internal static List<object> NumberList(double[] values)
    {
        if (values == null) return null;
        List<object> result = new List<object>(values.Length);
        for (int i = 0; i < values.Length; i++) result.Add(CleanZero(values[i]));
        return result;
    }

    internal static List<object> NumberTextList(double[] values)
    {
        if (values == null) throw new M2ModelException("MODEL_READ_FAILED", "numeric array is null");
        List<object> result = new List<object>(values.Length);
        for (int i = 0; i < values.Length; i++) result.Add(NumberText(values[i]));
        return result;
    }

    internal static List<object> ObjectStrings(IEnumerable<string> values)
    {
        List<object> result = new List<object>();
        if (values != null)
            foreach (string item in values) result.Add(item);
        return result;
    }

    internal static string RequiredJournalId(NXObject value, string subject)
    {
        if (value == null) throw new M2ModelException("MODEL_READ_FAILED", subject + " is null");
        string id = value.JournalIdentifier;
        if (String.IsNullOrEmpty(id))
            throw new M2ModelException("MODEL_READ_FAILED", subject + " has no native journal identity");
        return id;
    }

    internal static string SafeObjectId(NXObject value)
    {
        if (value == null) return "tag:0";
        string id = null;
        try { id = value.JournalIdentifier; }
        catch { id = null; }
        return !String.IsNullOrEmpty(id) ? id : ("tag:" + value.Tag.ToString());
    }

    internal static double ValueTolerance(double left, double right)
    {
        double scale = Math.Max(Math.Abs(left), Math.Abs(right));
        return Math.Max(1e-6, scale * 1e-9);
    }

    internal static bool NearlyEqual(double left, double right)
    {
        if (!IsFinite(left) || !IsFinite(right)) return false;
        return Math.Abs(left - right) <= ValueTolerance(left, right);
    }

    internal static bool NearlyEqualTol(double left, double right, double tolerance)
    {
        if (!IsFinite(left) || !IsFinite(right)) return false;
        return Math.Abs(left - right) <= tolerance;
    }

    internal static double Length3(double[] value)
    {
        return Math.Sqrt(value[0] * value[0] + value[1] * value[1] + value[2] * value[2]);
    }

    internal static double Dot3(double[] left, double[] right)
    {
        return left[0] * right[0] + left[1] * right[1] + left[2] * right[2];
    }

    internal static double[] Cross3(double[] left, double[] right)
    {
        return new double[] {
            left[1] * right[2] - left[2] * right[1],
            left[2] * right[0] - left[0] * right[2],
            left[0] * right[1] - left[1] * right[0]
        };
    }

    internal static Vector3d Cross(Vector3d left, Vector3d right)
    {
        return new Vector3d(
            left.Y * right.Z - left.Z * right.Y,
            left.Z * right.X - left.X * right.Z,
            left.X * right.Y - left.Y * right.X);
    }

    internal static void Normalize3(double[] value)
    {
        if (value == null || value.Length != 3)
            throw new M2ModelException("INVALID_REQUEST", "3D vector is required");
        EnsureFinite(value[0], "vector X");
        EnsureFinite(value[1], "vector Y");
        EnsureFinite(value[2], "vector Z");
        double length = Length3(value);
        if (!IsFinite(length) || length <= 1e-12)
            throw new M2ModelException("INVALID_REQUEST", "direction vector must be nonzero");
        value[0] /= length;
        value[1] /= length;
        value[2] /= length;
    }

    internal static bool VectorNearArray(double[] left, double[] right, double tolerance)
    {
        if (left == null || right == null || left.Length != right.Length) return false;
        for (int i = 0; i < left.Length; i++)
        {
            if (!IsFinite(left[i]) || !IsFinite(right[i])) return false;
            if (Math.Abs(left[i] - right[i]) > tolerance) return false;
        }
        return true;
    }

    internal static bool PointNearArray(Point3d left, double[] right, double tolerance)
    {
        if (right == null || right.Length != 3) return false;
        double dx = left.X - right[0];
        double dy = left.Y - right[1];
        double dz = left.Z - right[2];
        if (!IsFinite(dx) || !IsFinite(dy) || !IsFinite(dz)) return false;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz) <= tolerance;
    }

    internal static bool PointNearlyEqual(Point3d left, Point3d right)
    {
        double dx = left.X - right.X;
        double dy = left.Y - right.Y;
        double dz = left.Z - right.Z;
        if (!IsFinite(dx) || !IsFinite(dy) || !IsFinite(dz)) return false;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz) <= 1e-5;
    }

    internal static bool UnitVectorsNearUnoriented(double[] left, double[] right, double tolerance)
    {
        if (left == null || right == null || left.Length != 3 || right.Length != 3) return false;
        double leftLength = Length3(left);
        double rightLength = Length3(right);
        if (!IsFinite(leftLength) || !IsFinite(rightLength) || leftLength <= 1e-12 || rightLength <= 1e-12)
            return false;
        double[] unitLeft = new double[] { left[0] / leftLength, left[1] / leftLength, left[2] / leftLength };
        double[] unitRight = new double[] { right[0] / rightLength, right[1] / rightLength, right[2] / rightLength };
        if (Dot3(unitLeft, unitRight) < 0.0)
        {
            unitRight[0] = -unitRight[0];
            unitRight[1] = -unitRight[1];
            unitRight[2] = -unitRight[2];
        }
        return VectorNearArray(unitLeft, unitRight, tolerance);
    }

    internal static double[] RotateVectorAroundAxis(double[] vector, double[] axis, double angleRadians)
    {
        double axisLength = Length3(axis);
        if (!IsFinite(axisLength) || axisLength <= VectorTolerance)
            throw new M2ModelException("INVALID_REQUEST", "angle axis must be nondegenerate");
        double[] unitAxis = new double[] { axis[0] / axisLength, axis[1] / axisLength, axis[2] / axisLength };
        double cosine = Math.Cos(angleRadians);
        double sine = Math.Sin(angleRadians);
        double[] cross = Cross3(unitAxis, vector);
        double along = Dot3(unitAxis, vector) * (1.0 - cosine);
        double[] result = new double[] {
            vector[0] * cosine + cross[0] * sine + unitAxis[0] * along,
            vector[1] * cosine + cross[1] * sine + unitAxis[1] * along,
            vector[2] * cosine + cross[2] * sine + unitAxis[2] * along
        };
        Normalize3(result);
        return result;
    }

    internal static double SignedAngleDeg(double[] fromNormal, double[] toNormal, double[] axis)
    {
        double sine = Dot3(axis, Cross3(fromNormal, toNormal));
        double cosine = Dot3(fromNormal, toNormal);
        if (cosine > 1.0) cosine = 1.0;
        else if (cosine < -1.0) cosine = -1.0;
        return Math.Atan2(sine, cosine) * 180.0 / Math.PI;
    }

    internal static double CircularAngleDifferenceDeg(double left, double right)
    {
        double difference = (left - right) % 360.0;
        if (difference > 180.0) difference -= 360.0;
        else if (difference < -180.0) difference += 360.0;
        return Math.Abs(difference);
    }

    internal static Dictionary<string, object> FrameRecord(double[] origin, double[] xAxis, double[] yAxis, double[] normal)
    {
        Dictionary<string, object> record = new Dictionary<string, object>(StringComparer.Ordinal);
        record.Add("origin_mm", NumberList(origin));
        record.Add("x_axis_world", NumberList(xAxis));
        record.Add("y_axis_world", NumberList(yAxis));
        record.Add("normal_world", NumberList(normal));
        return record;
    }

    internal static Dictionary<string, object> SketchFrameRecord(Sketch sketch)
    {
        Point3d origin = sketch.Origin;
        Matrix3x3 axes = sketch.Orientation.Element;
        return FrameRecord(
            new double[] { origin.X, origin.Y, origin.Z },
            new double[] { axes.Xx, axes.Xy, axes.Xz },
            new double[] { axes.Yx, axes.Yy, axes.Yz },
            new double[] { axes.Zx, axes.Zy, axes.Zz });
    }

    internal static HashSet<Tag> SnapshotPartObjectTags(Part part, UFSession uf)
    {
        HashSet<Tag> tags = new HashSet<Tag>();
        Tag current = Tag.Null;
        int count = 0;
        while (true)
        {
            current = uf.Obj.CycleAll(part.Tag, current);
            if (current == Tag.Null) break;
            tags.Add(current);
            count++;
            if (count > 500000)
                throw new M2ModelException("MODEL_READ_FAILED", "part object inventory exceeded safety bound");
        }
        return tags;
    }

    internal static bool SameTagSets(HashSet<Tag> first, HashSet<Tag> second)
    {
        if (first == null || second == null || first.Count != second.Count) return false;
        foreach (Tag tag in first)
            if (!second.Contains(tag)) return false;
        return true;
    }

    internal static bool IsUnknownClassError(Exception ex, string unknownCode)
    {
        if (ex == null) return false;
        M2ModelException mex = ex as M2ModelException;
        if (mex != null)
        {
            if ((!String.IsNullOrEmpty(unknownCode) && String.Equals(mex.Code, unknownCode, StringComparison.Ordinal)) ||
                String.Equals(mex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                String.Equals(mex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                String.Equals(mex.Code, "SAVE_RESULT_UNKNOWN", StringComparison.Ordinal) ||
                String.Equals(mex.Code, "UNDO_CLEANUP_UNKNOWN", StringComparison.Ordinal) ||
                String.Equals(mex.Code, "OPERATION_OUTCOME_UNKNOWN", StringComparison.Ordinal))
                return true;
        }
        string typeName = ex.GetType().Name;
        return String.Equals(typeName, "SectionCleanupException", StringComparison.Ordinal) ||
            String.Equals(typeName, "CleanupException", StringComparison.Ordinal) ||
            String.Equals(typeName, "ReadStateUnknownException", StringComparison.Ordinal) ||
            String.Equals(typeName, "Ug11BooleanBuilderCleanupException", StringComparison.Ordinal) ||
            String.Equals(typeName, "Ug11ChamferBuilderCleanupException", StringComparison.Ordinal) ||
            String.Equals(typeName, "Ug11EdgeBlendBuilderCleanupException", StringComparison.Ordinal) ||
            String.Equals(typeName, "Ug11FeatureMirrorBuilderCleanupException", StringComparison.Ordinal) ||
            String.Equals(typeName, "Ug11FeaturePatternBuilderCleanupException", StringComparison.Ordinal) ||
            String.Equals(typeName, "Ug11HoleBuilderCleanupException", StringComparison.Ordinal);
    }

    internal static M2ModelException NativeCleanupUnknownException(string cleanupErrorCode,
        string operation, Exception cleanupEx, Exception outerError)
    {
        string unknownCode = String.IsNullOrEmpty(cleanupErrorCode) ? "M3_ANALYSIS_STATE_UNKNOWN" : cleanupErrorCode;
        Dictionary<string, object> diagnostics = new Dictionary<string, object>(StringComparer.Ordinal);
        diagnostics.Add("cleanup_operation", operation);
        diagnostics.Add("cleanup_exception_type", cleanupEx == null ? null : cleanupEx.GetType().Name);
        diagnostics.Add("cleanup_exception_message", cleanupEx == null ? null : cleanupEx.Message);
        string message = "UG11 native cleanup failed during " + operation + " (" +
            (cleanupEx == null ? "unknown" : cleanupEx.GetType().Name) + ")";
        if (outerError != null)
        {
            diagnostics.Add("original_exception_type", outerError.GetType().Name);
            diagnostics.Add("original_exception_message", outerError.Message);
            M2ModelException outerModel = outerError as M2ModelException;
            if (outerModel != null) diagnostics.Add("original_error_code", outerModel.Code);
            message += "; original error (" + outerError.GetType().Name + "): " + outerError.Message;
        }
        return new M2ModelException(unknownCode, message, diagnostics);
    }

    private static M2ModelException PreservePrimaryUnknownError(Exception primaryUnknown,
        string unknownCode, string secondaryContext, Exception secondaryEx)
    {
        M2ModelException primaryModel = primaryUnknown as M2ModelException;
        string code = primaryModel != null ? primaryModel.Code : unknownCode;
        Dictionary<string, object> diagnostics = primaryModel != null && primaryModel.Diagnostics != null
            ? new Dictionary<string, object>(primaryModel.Diagnostics, StringComparer.Ordinal)
            : new Dictionary<string, object>(StringComparer.Ordinal);
        if (primaryModel == null && primaryUnknown != null)
        {
            diagnostics["primary_exception_type"] = primaryUnknown.GetType().Name;
            diagnostics["primary_exception_message"] = primaryUnknown.Message;
        }
        if (!String.IsNullOrEmpty(secondaryContext))
            diagnostics["secondary_post_undo_failure"] = secondaryContext;
        if (secondaryEx != null)
        {
            diagnostics["secondary_exception_type"] = secondaryEx.GetType().Name;
            diagnostics["secondary_exception_message"] = secondaryEx.Message;
        }
        string baseMessage = primaryModel != null
            ? primaryModel.Message
            : (primaryUnknown == null ? "unknown analysis state" : primaryUnknown.GetType().Name + ": " + primaryUnknown.Message);
        string message = String.IsNullOrEmpty(secondaryContext)
            ? baseMessage
            : baseMessage + " [post-undo: " + secondaryContext + "]";
        return new M2ModelException(code, message, diagnostics);
    }

    // Creating a DatumPlaneBuilder, SketchInPlaceBuilder2, or ExtrudeBuilder on a
    // clean saved NX 11 part marks UF.Part.IsModified true unless enclosed in an
    // invisible UndoMark that is undone and deleted after builder.Destroy().
    internal static T ReadWithUndoMark<T>(Part part, string cleanupErrorCode, Func<T> action)
    {
        string unknownCode = String.IsNullOrEmpty(cleanupErrorCode) ? "M3_ANALYSIS_STATE_UNKNOWN" : cleanupErrorCode;
        if (part == null) throw new M2ModelException("MODEL_READ_FAILED", "work part is null");
        Session session = Session.GetSession();
        UFSession uf = UFSession.GetUFSession();
        if (session == null || uf == null)
            throw new M2ModelException("MODEL_READ_FAILED", "NX session is unavailable");

        bool dirtyBefore;
        HashSet<Tag> objectsBefore;
        try
        {
            dirtyBefore = uf.Part.IsModified(part.Tag);
            objectsBefore = SnapshotPartObjectTags(part, uf);
        }
        catch (Exception ex)
        {
            Dictionary<string, object> diag = new Dictionary<string, object>(StringComparer.Ordinal);
            diag.Add("stage", "pre_read_baseline");
            diag.Add("exception_type", ex.GetType().Name);
            diag.Add("exception_message", ex.Message);
            M2ModelException mex = ex as M2ModelException;
            if (mex != null) diag.Add("original_error_code", mex.Code);
            throw new M2ModelException(unknownCode,
                "UG11 builder readback could not establish pre-read part modified state or object inventory (" + ex.GetType().Name + ")",
                diag);
        }

        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "UG11 readback");
        bool undone = false;
        Exception actionError = null;
        Exception cleanupError = null;
        T result = default(T);
        try
        {
            result = action();
        }
        catch (Exception ex)
        {
            actionError = ex;
        }
        finally
        {
            try
            {
                session.UndoToMark(mark, null);
                undone = true;
            }
            catch (Exception ex)
            {
                cleanupError = ex;
            }
            if (undone)
            {
                try { session.DeleteUndoMark(mark, null); }
                catch (Exception ex) { if (cleanupError == null) cleanupError = ex; }
            }
        }

        bool actionErrorIsUnknown = IsUnknownClassError(actionError, unknownCode);
        if (!undone || cleanupError != null)
        {
            string secondaryDetail = "UG11 builder readback cleanup/undo failed (" +
                (cleanupError == null ? "undo unavailable" : cleanupError.GetType().Name) + ")";
            if (actionErrorIsUnknown)
                throw PreservePrimaryUnknownError(actionError, unknownCode, secondaryDetail, cleanupError);
            Dictionary<string, object> diag = new Dictionary<string, object>(StringComparer.Ordinal);
            if (cleanupError != null)
            {
                diag.Add("cleanup_exception_type", cleanupError.GetType().Name);
                diag.Add("cleanup_exception_message", cleanupError.Message);
            }
            if (actionError != null)
            {
                diag.Add("action_exception_type", actionError.GetType().Name);
                diag.Add("action_exception_message", actionError.Message);
            }
            throw new M2ModelException(unknownCode, secondaryDetail, diag);
        }

        bool dirtyAfter;
        HashSet<Tag> objectsAfter;
        try
        {
            dirtyAfter = uf.Part.IsModified(part.Tag);
            objectsAfter = SnapshotPartObjectTags(part, uf);
        }
        catch (Exception verifyEx)
        {
            string secondaryDetail = "UG11 builder readback could not verify post-undo part modified state or object inventory (" +
                verifyEx.GetType().Name + ")";
            if (actionErrorIsUnknown)
                throw PreservePrimaryUnknownError(actionError, unknownCode, secondaryDetail, verifyEx);
            Dictionary<string, object> diag = new Dictionary<string, object>(StringComparer.Ordinal);
            diag.Add("stage", "post_undo_verification");
            diag.Add("exception_type", verifyEx.GetType().Name);
            diag.Add("exception_message", verifyEx.Message);
            M2ModelException vmex = verifyEx as M2ModelException;
            if (vmex != null) diag.Add("original_error_code", vmex.Code);
            if (actionError != null)
            {
                diag.Add("action_exception_type", actionError.GetType().Name);
                diag.Add("action_exception_message", actionError.Message);
            }
            throw new M2ModelException(unknownCode, secondaryDetail, diag);
        }

        if (dirtyAfter != dirtyBefore || !SameTagSets(objectsBefore, objectsAfter))
        {
            string secondaryDetail = "UG11 builder readback did not restore part inventory and modified state";
            if (actionErrorIsUnknown)
                throw PreservePrimaryUnknownError(actionError, unknownCode, secondaryDetail, null);
            throw new M2ModelException(unknownCode, secondaryDetail);
        }

        if (actionError != null)
        {
            M2ModelException modelEx = actionError as M2ModelException;
            if (modelEx != null) throw modelEx;
            if (actionErrorIsUnknown)
                throw PreservePrimaryUnknownError(actionError, unknownCode, null, null);
            throw new M2ModelException("MODEL_READ_FAILED",
                "UG11 builder readback failed (" + actionError.GetType().Name + ")");
        }
        return result;
    }

    internal static DatumPlane TryGetDatumPlane(Feature feature)
    {
        DatumPlaneFeature datumFeature = feature as DatumPlaneFeature;
        return datumFeature == null ? null : datumFeature.DatumPlane;
    }

    internal static bool IsEdgeBlendFeature(Feature feature)
    {
        return feature != null && (feature is EdgeBlend || IsEdgeBlendType(feature.FeatureType));
    }

    private static bool IsEdgeBlendType(string type)
    {
        return String.Equals(type, "BLEND", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(type, "EDGE_BLEND", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(type, "EdgeBlend", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsMirrorFeature(Feature feature)
    {
        return feature != null && (feature is MirrorFeature ||
            String.Equals(feature.FeatureType, "MIRROR_SET", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsPatternFeature(Feature feature)
    {
        return feature != null && (feature is PatternFeature || feature is InstanceFeature ||
            IsPatternFeatureType(feature.FeatureType));
    }

    private static bool IsPatternFeatureType(string type)
    {
        return String.Equals(type, "Pattern Feature", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(type, "PATTERN_FEATURE", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(type, "IDENTICAL INSTANCE OUTPUT", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(type, "MASTER SNAPSHOT BODY", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsHoleFeature(Feature feature)
    {
        if (feature == null) return false;
        if (feature is HolePackage || String.Equals(feature.FeatureType, "HOLE PACKAGE", StringComparison.Ordinal))
            return true;
        return feature.IsInternal && IsInternalHoleFeatureType(feature.FeatureType);
    }

    private static bool IsInternalHoleFeatureType(string type)
    {
        return String.Equals(type, "SIMPLE HOLE", StringComparison.Ordinal) ||
            String.Equals(type, "CBORE_HOLE", StringComparison.Ordinal) ||
            String.Equals(type, "CSUNK_HOLE", StringComparison.Ordinal) ||
            String.Equals(type, "SYMBOLIC_THREAD", StringComparison.Ordinal);
    }

    private static bool IsHoleFeatureType(string type)
    {
        return String.Equals(type, "HOLE PACKAGE", StringComparison.Ordinal) ||
            IsInternalHoleFeatureType(type);
    }

    internal static bool IsHelicalThreadFeature(Feature feature)
    {
        if (feature == null) return false;
        string type = feature.FeatureType;
        if (!String.Equals(type, "SKIN", StringComparison.OrdinalIgnoreCase) &&
            !String.Equals(type, "META", StringComparison.OrdinalIgnoreCase))
            return false;
        return feature.HasUserAttribute("M7_NATIVE_EXTERNAL_THREAD", NXObject.AttributeType.String, -1) ||
            feature.HasUserAttribute("M7_NATIVE_HELICAL_SWEEP", NXObject.AttributeType.String, -1) ||
            feature.HasUserAttribute("M7_NATIVE_HELICAL_BOOLEAN", NXObject.AttributeType.String, -1);
    }

    internal static bool IsV3CompositionCurveFeature(Feature feature)
    {
        return (feature is AssociativeLine || feature is AssociativeArc || feature is StudioSpline) &&
            feature.HasUserAttribute("NX_SKETCH_MCP_V3_SHARED_COORDINATES", NXObject.AttributeType.String, 0);
    }

    internal static bool IsSupportedFeatureType(Feature feature)
    {
        if (feature == null) return false;
        string type = feature.FeatureType ?? String.Empty;
        return IsV3CompositionCurveFeature(feature) || type == "DATUM_CSYS" || type == "BREP" || type == "SKETCH" || type == "EXTRUDE" ||
            String.Equals(type, "BLOCK", StringComparison.OrdinalIgnoreCase) || (feature is Block) ||
            type == "SWP104" || type == "REVOLVE" || (feature is Revolve) ||
            type == "UNITE" || type == "SUBTRACT" || type == "INTERSECT" || type == "BOOLEAN" || (feature is BooleanFeature) ||
            String.Equals(type, "CHAMFER", StringComparison.OrdinalIgnoreCase) || (feature is Chamfer) ||
            IsEdgeBlendFeature(feature) ||
            IsMirrorFeature(feature) ||
            IsPatternFeature(feature) ||
            IsHoleFeature(feature) ||
            IsHelicalThreadFeature(feature) ||
            (String.Equals(type, "SKIN", StringComparison.Ordinal) && feature is Swept) ||
            type == "DATUM_PLANE" || type == "ABSOLUTE_DATUM_PLANE" || (feature is DatumPlaneFeature) ||
            String.Equals(type, "CPROJ", StringComparison.OrdinalIgnoreCase) || (feature is ProjectCurve);
    }

    internal static bool FeaturePresent(Part part, string featureId)
    {
        if (part == null || String.IsNullOrWhiteSpace(featureId)) return false;
        Feature[] features = part.Features.GetFeatures();
        if (features == null) throw new M2ModelException("MODEL_READ_FAILED", "feature history returned null");
        int matches = 0;
        foreach (Feature feature in features)
            if (feature != null && String.Equals(RequiredJournalId(feature, "feature"), featureId, StringComparison.Ordinal))
                matches++;
        return matches == 1;
    }

    internal static Feature FindFeature(Part part, string featureId)
    {
        if (part == null || String.IsNullOrWhiteSpace(featureId))
            throw new M2ModelException("FEATURE_NOT_FOUND", "feature_id is required");
        Feature[] features = part.Features.GetFeatures();
        if (features == null) throw new M2ModelException("MODEL_READ_FAILED", "feature history returned null");
        Feature found = null;
        int matches = 0;
        foreach (Feature feature in features)
        {
            if (feature != null && String.Equals(RequiredJournalId(feature, "feature"), featureId, StringComparison.Ordinal))
            {
                found = feature;
                matches++;
            }
        }
        if (matches != 1 || found == null)
            throw new M2ModelException(matches == 0 ? "FEATURE_NOT_FOUND" : "AMBIGUOUS_FEATURE",
                "feature_id must identify exactly one feature");
        return found;
    }

    internal static Sketch FindSketch(Part part, string sketchId)
    {
        if (part == null || String.IsNullOrWhiteSpace(sketchId))
            throw new M2ModelException("SKETCH_NOT_FOUND", "sketch_id is required");
        Sketch[] sketches = part.Sketches.ToArray();
        if (sketches == null) throw new M2ModelException("MODEL_READ_FAILED", "Sketches.ToArray returned null");
        Sketch found = null;
        int matches = 0;
        foreach (Sketch sketch in sketches)
        {
            if (sketch != null && String.Equals(RequiredJournalId(sketch, "sketch"), sketchId, StringComparison.Ordinal))
            {
                found = sketch;
                matches++;
            }
        }
        if (matches != 1 || found == null)
            throw new M2ModelException(matches == 0 ? "SKETCH_NOT_FOUND" : "AMBIGUOUS_SKETCH",
                "sketch_id must identify exactly one Sketch in the work part");
        return found;
    }

    internal static Body FindBody(Part part, string bodyId)
    {
        if (part == null || String.IsNullOrWhiteSpace(bodyId))
            throw new M2ModelException("BODY_NOT_FOUND", "target_body_id is required");
        Body[] bodies = part.Bodies.ToArray();
        if (bodies == null) throw new M2ModelException("MODEL_READ_FAILED", "Bodies.ToArray returned null");
        Body found = null;
        int matches = 0;
        foreach (Body body in bodies)
        {
            if (body != null && String.Equals(RequiredJournalId(body, "body"), bodyId, StringComparison.Ordinal))
            {
                found = body;
                matches++;
            }
        }
        if (matches != 1 || found == null)
            throw new M2ModelException(matches == 0 ? "BODY_NOT_FOUND" : "AMBIGUOUS_BODY",
                "target_body_id must identify exactly one Body in the work part");
        return found;
    }

    private static List<DatumPlane> GetDatumCsysInternalPlanes(DatumCsys csysFeature,
        out CartesianCoordinateSystem csysObj, out List<DatumAxis> csysAxes)
    {
        csysObj = null;
        csysAxes = new List<DatumAxis>();
        List<DatumPlane> planes = new List<DatumPlane>();
        if (csysFeature == null) return planes;
        try
        {
            UFSession uf = UFSession.GetUFSession();
            Tag csysTag, originTag;
            Tag[] axisTags, planeTags;
            uf.Modl.AskDatumCsysComponents(csysFeature.Tag, out csysTag, out originTag, out axisTags, out planeTags);
            if (csysTag != Tag.Null)
                csysObj = NXObjectManager.Get(csysTag) as CartesianCoordinateSystem;
            if (axisTags != null)
            {
                for (int i = 0; i < axisTags.Length; i++)
                {
                    if (axisTags[i] == Tag.Null) continue;
                    DatumAxis axis = NXObjectManager.Get(axisTags[i]) as DatumAxis;
                    if (axis != null) csysAxes.Add(axis);
                }
            }
            if (planeTags != null)
            {
                for (int i = 0; i < planeTags.Length; i++)
                {
                    if (planeTags[i] == Tag.Null) continue;
                    DatumPlane plane = NXObjectManager.Get(planeTags[i]) as DatumPlane;
                    if (plane != null) planes.Add(plane);
                }
            }
        }
        catch
        {
            try
            {
                NXObject[] entities = csysFeature.GetEntities();
                if (entities != null)
                {
                    foreach (NXObject entity in entities)
                    {
                        DatumPlane dp = entity as DatumPlane;
                        if (dp != null && !planes.Contains(dp)) planes.Add(dp);
                        else if (csysObj == null && entity is CartesianCoordinateSystem)
                            csysObj = (CartesianCoordinateSystem)entity;
                    }
                }
            }
            catch { }
        }
        return planes;
    }

    internal static string TryGetDatumCsysPlaneAlias(DatumCsys csysFeature, DatumPlane plane)
    {
        if (csysFeature == null || plane == null) return null;
        CartesianCoordinateSystem csysObj;
        List<DatumAxis> csysAxes;
        GetDatumCsysInternalPlanes(csysFeature, out csysObj, out csysAxes);
        double[] xAxis = new double[] { 1.0, 0.0, 0.0 };
        double[] yAxis = new double[] { 0.0, 1.0, 0.0 };
        double[] zAxis = new double[] { 0.0, 0.0, 1.0 };
        if (csysObj != null)
        {
            Matrix3x3 m = csysObj.Orientation.Element;
            xAxis = new double[] { m.Xx, m.Xy, m.Xz };
            yAxis = new double[] { m.Yx, m.Yy, m.Yz };
            zAxis = new double[] { m.Zx, m.Zy, m.Zz };
        }
        Vector3d rawNormal = plane.Normal;
        double[] n = new double[] { rawNormal.X, rawNormal.Y, rawNormal.Z };
        double len = Length3(n);
        if (!IsFinite(len) || len <= VectorTolerance) return null;
        n[0] /= len; n[1] /= len; n[2] /= len;
        if (UnitVectorsNearUnoriented(n, zAxis, 1e-4)) return "XY";
        if (UnitVectorsNearUnoriented(n, xAxis, 1e-4)) return "YZ";
        if (UnitVectorsNearUnoriented(n, yAxis, 1e-4)) return "XZ";
        return null;
    }

    private static bool MatchesCsysPlaneAlias(string canonicalAlias, string requestedSuffix)
    {
        if (String.IsNullOrEmpty(canonicalAlias) || String.IsNullOrWhiteSpace(requestedSuffix)) return false;
        string s = requestedSuffix.Trim();
        if (String.Equals(canonicalAlias, "XY", StringComparison.Ordinal))
            return String.Equals(s, "XY", StringComparison.OrdinalIgnoreCase) || String.Equals(s, "YX", StringComparison.OrdinalIgnoreCase);
        if (String.Equals(canonicalAlias, "YZ", StringComparison.Ordinal))
            return String.Equals(s, "YZ", StringComparison.OrdinalIgnoreCase) || String.Equals(s, "ZY", StringComparison.OrdinalIgnoreCase);
        if (String.Equals(canonicalAlias, "XZ", StringComparison.Ordinal))
            return String.Equals(s, "XZ", StringComparison.OrdinalIgnoreCase) || String.Equals(s, "ZX", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    internal static string FormatDatumPlaneReferenceId(DatumPlane datum, Feature parentFeature)
    {
        if (datum == null || parentFeature == null)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "DatumPlane or parent feature is unavailable");
        DatumCsys csys = parentFeature as DatumCsys;
        if (csys != null)
        {
            string csysId = RequiredJournalId(csys, "support DatumCsys feature");
            string planeId = datum.JournalIdentifier;
            if (!String.IsNullOrEmpty(planeId))
                return csysId + ":" + planeId;
            string alias = TryGetDatumCsysPlaneAlias(csys, datum);
            if (!String.IsNullOrEmpty(alias))
                return csysId + ":" + alias;
            return csysId + ":tag:" + datum.Tag.ToString();
        }
        return RequiredJournalId(parentFeature, "support DatumPlane feature");
    }

    internal static bool DatumPlaneReferenceIdMatches(DatumPlane datum, Feature parentFeature,
        string requestedId, string readbackId)
    {
        if (String.IsNullOrWhiteSpace(requestedId)) return false;
        if (String.Equals(readbackId, requestedId, StringComparison.Ordinal)) return true;
        if (datum == null || parentFeature == null) return false;
        DatumCsys csys = parentFeature as DatumCsys;
        if (csys == null)
        {
            string featJid = parentFeature.JournalIdentifier;
            string planeJid = datum.JournalIdentifier;
            return (!String.IsNullOrEmpty(featJid) && String.Equals(featJid, requestedId, StringComparison.Ordinal)) ||
                (!String.IsNullOrEmpty(planeJid) && String.Equals(planeJid, requestedId, StringComparison.Ordinal));
        }
        string csysJid = csys.JournalIdentifier;
        string pJid = datum.JournalIdentifier;
        if (!String.IsNullOrEmpty(pJid) && String.Equals(pJid, requestedId, StringComparison.Ordinal))
            return true;
        if (!String.IsNullOrEmpty(csysJid) && requestedId.StartsWith(csysJid + ":", StringComparison.Ordinal))
        {
            string suffix = requestedId.Substring(csysJid.Length + 1);
            if (!String.IsNullOrEmpty(pJid) && String.Equals(pJid, suffix, StringComparison.Ordinal))
                return true;
            if (String.Equals("tag:" + datum.Tag.ToString(), suffix, StringComparison.OrdinalIgnoreCase))
                return true;
            string alias = TryGetDatumCsysPlaneAlias(csys, datum);
            if (MatchesCsysPlaneAlias(alias, suffix))
                return true;
        }
        return false;
    }

    internal static DatumPlane FindDatumPlane(Part work, string datumPlaneId, out Feature feature)
    {
        if (work == null || String.IsNullOrWhiteSpace(datumPlaneId))
            throw new M2ModelException("INVALID_REQUEST", "support_datum_plane_id is required");
        Feature[] features = work.Features.GetFeatures();
        if (features == null)
            throw new M2ModelException("MODEL_READ_FAILED", "feature history returned null");

        DatumPlane foundPlane = null;
        Feature foundFeature = null;
        int matches = 0;
        bool matchedNonDatumFeature = false;

        foreach (Feature candidate in features)
        {
            if (candidate == null) continue;
            string candidateId = null;
            try { candidateId = candidate.JournalIdentifier; }
            catch { candidateId = null; }
            DatumPlane standalone = TryGetDatumPlane(candidate);
            if (standalone != null)
            {
                if (!String.IsNullOrEmpty(candidateId) && String.Equals(candidateId, datumPlaneId, StringComparison.Ordinal))
                {
                    foundPlane = standalone;
                    foundFeature = candidate;
                    matches++;
                    continue;
                }
                string standalonePlaneJid = standalone.JournalIdentifier;
                if (!String.IsNullOrEmpty(standalonePlaneJid) && String.Equals(standalonePlaneJid, datumPlaneId, StringComparison.Ordinal))
                {
                    foundPlane = standalone;
                    foundFeature = candidate;
                    matches++;
                    continue;
                }
            }
            else if (!String.IsNullOrEmpty(candidateId) && String.Equals(candidateId, datumPlaneId, StringComparison.Ordinal))
            {
                matchedNonDatumFeature = true;
            }

            DatumCsys csys = candidate as DatumCsys;
            if (csys != null && !csys.IsInternal)
            {
                string csysPrefix = !String.IsNullOrEmpty(candidateId) ? candidateId + ":" : null;
                bool hasCsysPrefix = csysPrefix != null && datumPlaneId.StartsWith(csysPrefix, StringComparison.Ordinal);
                string suffix = hasCsysPrefix ? datumPlaneId.Substring(csysPrefix.Length) : null;

                CartesianCoordinateSystem csysObj;
                List<DatumAxis> csysAxes;
                List<DatumPlane> internalPlanes = GetDatumCsysInternalPlanes(csys, out csysObj, out csysAxes);
                foreach (DatumPlane internalPlane in internalPlanes)
                {
                    if (internalPlane == null) continue;
                    string planeJid = internalPlane.JournalIdentifier;
                    bool matched = false;
                    if (!String.IsNullOrEmpty(planeJid) && String.Equals(planeJid, datumPlaneId, StringComparison.Ordinal))
                    {
                        matched = true;
                    }
                    else if (hasCsysPrefix && !String.IsNullOrWhiteSpace(suffix))
                    {
                        if (!String.IsNullOrEmpty(planeJid) && String.Equals(planeJid, suffix, StringComparison.Ordinal))
                            matched = true;
                        else if (String.Equals("tag:" + internalPlane.Tag.ToString(), suffix, StringComparison.OrdinalIgnoreCase))
                            matched = true;
                        else
                        {
                            string alias = TryGetDatumCsysPlaneAlias(csys, internalPlane);
                            if (MatchesCsysPlaneAlias(alias, suffix))
                                matched = true;
                        }
                    }
                    if (matched)
                    {
                        foundPlane = internalPlane;
                        foundFeature = csys;
                        matches++;
                    }
                }
            }
        }

        if (matches == 1 && foundPlane != null && foundFeature != null)
        {
            feature = foundFeature;
            return foundPlane;
        }
        if (matches > 1)
            throw new M2ModelException("AMBIGUOUS_FEATURE",
                "support_datum_plane_id matches more than one DatumPlane; qualify with <csys_jid>:<plane_jid> or <csys_jid>:<XY|YZ|XZ>");
        if (matchedNonDatumFeature)
            throw new M2ModelException("SUPPORT_NOT_FOUND",
                "support_datum_plane_id must identify a native DatumPlane feature or a DatumCsys internal plane (<csys_jid>:<plane_jid> or <csys_jid>:<XY|YZ|XZ>)");
        throw new M2ModelException("FEATURE_NOT_FOUND",
            "support_datum_plane_id does not identify a DatumPlane feature or DatumCsys internal plane");
    }

    internal static Ug11LinearReference TryCreateLinearReference(NXObject item)
    {
        if (item == null) return null;
        Line line = item as Line;
        if (line != null)
        {
            return new Ug11LinearReference
            {
                Object = line,
                AsLine = line,
                AsEdge = null,
                Start = line.StartPoint,
                End = line.EndPoint,
                Id = SafeObjectId(line),
                IsEdge = false
            };
        }
        Edge edge = item as Edge;
        if (edge != null)
        {
            if (edge.SolidEdgeType != Edge.EdgeType.Linear) return null;
            Point3d first, second;
            edge.GetVertices(out first, out second);
            return new Ug11LinearReference
            {
                Object = edge,
                AsLine = null,
                AsEdge = edge,
                Start = first,
                End = second,
                Id = SafeObjectId(edge),
                IsEdge = true
            };
        }
        return null;
    }

    internal static Ug11LinearReference FindLinearReferenceById(Part part, string id, string missingCode)
    {
        if (part == null || String.IsNullOrWhiteSpace(id))
            throw new M2ModelException("INVALID_REQUEST", "linear reference id is required");
        string notFoundCode = !String.IsNullOrWhiteSpace(missingCode) &&
            String.Equals(missingCode, missingCode.ToUpperInvariant(), StringComparison.Ordinal)
            ? missingCode
            : "AXIS_LINE_NOT_FOUND";
        string label = !String.IsNullOrWhiteSpace(missingCode) ? missingCode : "linear reference";

        bool byTag = id.StartsWith("tag:", StringComparison.OrdinalIgnoreCase);
        string requestedTag = byTag ? id.Substring(4).Trim() : null;
        if (byTag && String.IsNullOrEmpty(requestedTag))
            throw new M2ModelException("INVALID_REQUEST", "tag:<tag> linear reference requires a non-empty tag");

        List<Ug11LinearReference> matches = new List<Ug11LinearReference>();
        Curve[] curves = part.Curves.ToArray();
        if (curves == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Part.Curves returned null while resolving " + label);
        for (int i = 0; i < curves.Length; i++)
        {
            Curve curve = curves[i];
            if (curve == null) continue;
            bool matched = byTag
                ? String.Equals(curve.Tag.ToString(), requestedTag, StringComparison.Ordinal)
                : (!String.IsNullOrEmpty(curve.JournalIdentifier) && String.Equals(curve.JournalIdentifier, id, StringComparison.Ordinal));
            if (!matched) continue;
            Line line = curve as Line;
            if (line == null)
                throw new M2ModelException("UNSUPPORTED_AXIS",
                    label + " must identify a native NX Line or linear Edge; other curve types are not supported");
            matches.Add(new Ug11LinearReference
            {
                Object = line,
                AsLine = line,
                AsEdge = null,
                Start = line.StartPoint,
                End = line.EndPoint,
                Id = SafeObjectId(line),
                IsEdge = false
            });
        }

        Body[] bodies = part.Bodies.ToArray();
        if (bodies == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Part.Bodies returned null while resolving " + label);
        HashSet<Tag> seenEdgeTags = new HashSet<Tag>();
        for (int b = 0; b < bodies.Length; b++)
        {
            Body body = bodies[b];
            if (body == null) continue;
            Edge[] edges = body.GetEdges();
            if (edges == null) continue;
            for (int e = 0; e < edges.Length; e++)
            {
                Edge edge = edges[e];
                if (edge == null || !seenEdgeTags.Add(edge.Tag)) continue;
                bool matched = byTag
                    ? String.Equals(edge.Tag.ToString(), requestedTag, StringComparison.Ordinal)
                    : (!String.IsNullOrEmpty(edge.JournalIdentifier) && String.Equals(edge.JournalIdentifier, id, StringComparison.Ordinal));
                if (!matched) continue;
                if (edge.SolidEdgeType != Edge.EdgeType.Linear)
                    throw new M2ModelException("UNSUPPORTED_AXIS",
                        label + " must identify a native NX Line or linear Edge; Edge type " + edge.SolidEdgeType.ToString() + " is not supported");
                Point3d first, second;
                edge.GetVertices(out first, out second);
                matches.Add(new Ug11LinearReference
                {
                    Object = edge,
                    AsLine = null,
                    AsEdge = edge,
                    Start = first,
                    End = second,
                    Id = SafeObjectId(edge),
                    IsEdge = true
                });
            }
        }

        if (matches.Count == 0)
            throw new M2ModelException(notFoundCode,
                label + " does not identify a native Line or linear Edge in the active Work Part");
        if (matches.Count != 1)
            throw new M2ModelException("AXIS_LINE_AMBIGUOUS",
                label + " identifies more than one Line or linear Edge in the active Work Part; use tag:<tag> to disambiguate");
        return matches[0];
    }

    internal static Line FindLineById(Part work, string lineId, string fieldName)
    {
        if (work == null || String.IsNullOrWhiteSpace(lineId))
            throw new M2ModelException("INVALID_REQUEST", fieldName + " is required");
        Curve[] curves = work.Curves.ToArray();
        if (curves == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Part.Curves returned null while resolving " + fieldName);
        Line found = null;
        int matches = 0;
        for (int i = 0; i < curves.Length; i++)
        {
            Curve curve = curves[i];
            if (curve == null) continue;
            if (!String.Equals(SafeObjectId(curve), lineId, StringComparison.Ordinal))
                continue;
            matches++;
            found = curve as Line;
            if (found == null)
                throw new M2ModelException("UNSUPPORTED_AXIS",
                    fieldName + " must identify a native NX Line; other curve types are not supported");
        }
        if (matches == 0)
            throw new M2ModelException("AXIS_LINE_NOT_FOUND", fieldName + " does not identify a curve in the active Work Part");
        if (matches != 1)
            throw new M2ModelException("AXIS_LINE_AMBIGUOUS", fieldName + " identifies more than one curve in the active Work Part");
        return found;
    }

    internal static List<string> LinearReferenceSourceFeatureIds(Part part, Ug11LinearReference reference)
    {
        if (part == null || reference == null || reference.Object == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Work Part or linear reference is unavailable");
        if (!reference.IsEdge && reference.AsLine != null)
            return LineSourceFeatureIds(part, reference.AsLine);
        if (reference.IsEdge && reference.AsEdge != null)
            return EdgeSourceFeatureIds(part, reference.AsEdge);
        return new List<string>();
    }

    internal static List<string> EdgeSourceFeatureIds(Part work, Edge edge)
    {
        if (work == null || edge == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Work Part or native Edge is unavailable");
        Feature[] features = work.Features.GetFeatures();
        if (features == null)
            throw new M2ModelException("MODEL_READ_FAILED", "feature history is unavailable");
        Dictionary<Tag, string> featureIdsByTag = new Dictionary<Tag, string>();
        foreach (Feature candidate in features)
        {
            if (candidate == null) continue;
            featureIdsByTag[candidate.Tag] = SafeObjectId(candidate);
        }
        HashSet<string> parentIds = new HashSet<string>(StringComparer.Ordinal);
        UFSession uf = UFSession.GetUFSession();
        try
        {
            Tag[] edgeFeats;
            uf.Modl.AskEdgeFeats(edge.Tag, out edgeFeats);
            if (edgeFeats != null)
            {
                foreach (Tag featTag in edgeFeats)
                {
                    string featId;
                    if (featureIdsByTag.TryGetValue(featTag, out featId))
                        parentIds.Add(featId);
                }
            }
        }
        catch { }

        if (parentIds.Count == 0)
        {
            foreach (Feature candidate in features)
            {
                BodyFeature bodyFeature = candidate as BodyFeature;
                if (bodyFeature == null) continue;
                try
                {
                    Edge[] candidateEdges = bodyFeature.GetEdges();
                    if (candidateEdges != null)
                    {
                        foreach (Edge candidateEdge in candidateEdges)
                        {
                            if (candidateEdge != null && candidateEdge.Tag.Equals(edge.Tag))
                            {
                                string featId;
                                if (featureIdsByTag.TryGetValue(candidate.Tag, out featId))
                                    parentIds.Add(featId);
                            }
                        }
                    }
                }
                catch { }
            }
        }

        if (parentIds.Count == 0)
        {
            Body body = null;
            try { body = edge.GetBody(); }
            catch { body = null; }
            if (body != null)
            {
                try
                {
                    Tag[] bodyFeats;
                    uf.Modl.AskBodyFeats(body.Tag, out bodyFeats);
                    if (bodyFeats != null)
                    {
                        foreach (Tag featTag in bodyFeats)
                        {
                            string featId;
                            if (featureIdsByTag.TryGetValue(featTag, out featId))
                                parentIds.Add(featId);
                        }
                    }
                }
                catch { }
            }
        }

        List<string> ordered = new List<string>(parentIds);
        ordered.Sort(StringComparer.Ordinal);
        return ordered;
    }

    internal static List<string> LineSourceFeatureIds(Part work, Line line)
    {
        if (work == null || line == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Work Part or native Line is unavailable");
        Sketch[] sketches = work.Sketches.ToArray();
        if (sketches == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Sketches.ToArray returned null");
        HashSet<string> featureIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (Sketch sketch in sketches)
        {
            if (sketch == null) throw new M2ModelException("MODEL_READ_FAILED", "sketch collection contains null");
            NXObject[] geometry = sketch.GetAllGeometry();
            if (geometry == null) throw new M2ModelException("MODEL_READ_FAILED", "Sketch.GetAllGeometry returned null");
            bool containsLine = false;
            foreach (NXObject item in geometry)
            {
                if (item == null) throw new M2ModelException("MODEL_READ_FAILED", "Sketch geometry contains null");
                if (item.Tag.Equals(line.Tag)) containsLine = true;
            }
            if (!containsLine) continue;
            if (sketch.Feature == null || sketch.Feature.IsOccurrence ||
                sketch.Feature.OwningPart == null || sketch.Feature.OwningPart.Tag != work.Tag)
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "selected Line belongs to a Sketch without native Work Part feature history");
            featureIds.Add(RequiredJournalId(sketch.Feature, "Line source sketch feature"));
        }
        List<string> ordered = new List<string>(featureIds);
        ordered.Sort(StringComparer.Ordinal);
        return ordered;
    }

    internal static List<string> FaceParentFeatureIds(Part work, Face face)
    {
        if (work == null || face == null)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "Work Part or Face is unavailable");
        Feature[] features = work.Features.GetFeatures();
        if (features == null)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "feature history is unavailable");
        Dictionary<Tag, string> featureIdsByTag = new Dictionary<Tag, string>();
        HashSet<string> parentIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (Feature candidate in features)
        {
            if (candidate == null)
                throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "feature history contains null");
            string candidateId = RequiredJournalId(candidate, "feature");
            featureIdsByTag[candidate.Tag] = candidateId;
            BodyFeature bodyFeature = candidate as BodyFeature;
            if (bodyFeature != null)
            {
                Face[] candidateFaces = bodyFeature.GetFaces();
                if (candidateFaces != null)
                {
                    foreach (Face candidateFace in candidateFaces)
                        if (candidateFace != null && candidateFace.Tag.Equals(face.Tag))
                            parentIds.Add(candidateId);
                }
            }
        }
        UFSession uf = UFSession.GetUFSession();
        try
        {
            Tag[] faceFeats;
            uf.Modl.AskFaceFeats(face.Tag, out faceFeats);
            if (faceFeats != null)
            {
                foreach (Tag featTag in faceFeats)
                {
                    string featId;
                    if (featureIdsByTag.TryGetValue(featTag, out featId))
                        parentIds.Add(featId);
                }
            }
        }
        catch { }
        Body body = face.GetBody();
        if (body != null && parentIds.Count == 0)
        {
            try
            {
                Tag[] bodyFeats;
                uf.Modl.AskBodyFeats(body.Tag, out bodyFeats);
                if (bodyFeats != null)
                {
                    foreach (Tag featTag in bodyFeats)
                    {
                        string featId;
                        if (featureIdsByTag.TryGetValue(featTag, out featId))
                            parentIds.Add(featId);
                    }
                }
            }
            catch { }
        }
        List<string> ordered = new List<string>(parentIds);
        ordered.Sort(StringComparer.Ordinal);
        return ordered;
    }

    internal static void ReadPlanarFaceReference(Face face, out double[] origin, out double[] normal)
    {
        int type;
        double[] point = new double[3];
        double[] direction = new double[3];
        double[] box = new double[6];
        double radius;
        double radiusData;
        int normalDirection;
        UFSession.GetUFSession().Modl.AskFaceData(face.Tag, out type, point, direction,
            box, out radius, out radiusData, out normalDirection);
        if (type != UFConstants.UF_MODL_PLANAR_FACE)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "reference Face is not planar");
        double length = Length3(direction);
        if (!IsFinite(length) || length <= VectorTolerance)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "reference Face returned an invalid normal");
        normal = new double[] { direction[0] / length, direction[1] / length, direction[2] / length };
        double planeOffset = Dot3(normal, point);
        origin = new double[] { normal[0] * planeOffset, normal[1] * planeOffset, normal[2] * planeOffset };
    }

    internal static void ValidateTwoLineDatumPlane(Line line1, Line line2,
        out double[] line1Start, out double[] line1End,
        out double[] line2Start, out double[] line2End,
        out double[] planeOrigin, out double[] planeNormal)
    {
        if (line1 == null || line2 == null)
            throw new M2ModelException("INVALID_REQUEST", "two-line datum plane requires two native NX Lines or linear Edges");
        ValidateTwoLineDatumPlane(TryCreateLinearReference(line1), TryCreateLinearReference(line2),
            out line1Start, out line1End, out line2Start, out line2End, out planeOrigin, out planeNormal);
    }

    internal static void ValidateTwoLineDatumPlane(Ug11LinearReference line1, Ug11LinearReference line2,
        out double[] line1Start, out double[] line1End,
        out double[] line2Start, out double[] line2End,
        out double[] planeOrigin, out double[] planeNormal)
    {
        if (line1 == null || line2 == null || line1.Object == null || line2.Object == null)
            throw new M2ModelException("INVALID_REQUEST", "two-line datum plane requires two native NX Lines or linear Edges");
        if (line1.Object.Tag.Equals(line2.Object.Tag))
            throw new M2ModelException("INVALID_REQUEST", "line1_id and line2_id resolve to the same native Line or Edge");
        Point3d firstStart = line1.Start;
        Point3d firstEnd = line1.End;
        Point3d secondStart = line2.Start;
        Point3d secondEnd = line2.End;
        line1Start = LinePointArray(firstStart, "line1 start point");
        line1End = LinePointArray(firstEnd, "line1 end point");
        line2Start = LinePointArray(secondStart, "line2 start point");
        line2End = LinePointArray(secondEnd, "line2 end point");

        double[] direction1 = new double[] {
            line1End[0] - line1Start[0], line1End[1] - line1Start[1], line1End[2] - line1Start[2] };
        double[] direction2 = new double[] {
            line2End[0] - line2Start[0], line2End[1] - line2Start[1], line2End[2] - line2Start[2] };
        double length1 = Length3(direction1);
        double length2 = Length3(direction2);
        if (!IsFinite(length1) || !IsFinite(length2) ||
            length1 <= DatumLineLengthToleranceMm || length2 <= DatumLineLengthToleranceMm)
            throw new M2ModelException("INVALID_REQUEST", "two-line datum plane does not accept a degenerate Line or Edge of length <= 1e-6 mm");
        direction1[0] /= length1; direction1[1] /= length1; direction1[2] /= length1;
        direction2[0] /= length2; direction2[1] /= length2; direction2[2] /= length2;

        planeOrigin = (double[])line1Start.Clone();
        double[] betweenStarts = new double[] {
            line2Start[0] - line1Start[0], line2Start[1] - line1Start[1], line2Start[2] - line1Start[2] };
        double[] directionCross = Cross3(direction1, direction2);
        double crossLength = Length3(directionCross);
        if (!IsFinite(crossLength))
            throw new M2ModelException("INVALID_REQUEST", "line directions do not define a finite plane");

        if (crossLength <= DatumLineParallelTolerance)
        {
            double along = Dot3(betweenStarts, direction1);
            double[] separation = new double[] {
                betweenStarts[0] - along * direction1[0],
                betweenStarts[1] - along * direction1[1],
                betweenStarts[2] - along * direction1[2]
            };
            double separationLength = Length3(separation);
            if (!IsFinite(separationLength) || separationLength <= DatumLinePlaneToleranceMm)
                throw new M2ModelException("INVALID_REQUEST", "two-line datum plane does not accept coincident or collinear Lines/Edges");
            planeNormal = Cross3(direction1, separation);
            double normalLength = Length3(planeNormal);
            if (!IsFinite(normalLength) || normalLength <= DatumLinePlaneToleranceMm)
                throw new M2ModelException("INVALID_REQUEST", "parallel Lines/Edges do not define a stable common plane");
            planeNormal[0] /= normalLength; planeNormal[1] /= normalLength; planeNormal[2] /= normalLength;
        }
        else
        {
            planeNormal = new double[] {
                directionCross[0] / crossLength,
                directionCross[1] / crossLength,
                directionCross[2] / crossLength
            };
        }

        double[] residuals = new double[] {
            Dot3(new double[] { line1Start[0] - planeOrigin[0], line1Start[1] - planeOrigin[1], line1Start[2] - planeOrigin[2] }, planeNormal),
            Dot3(new double[] { line1End[0] - planeOrigin[0], line1End[1] - planeOrigin[1], line1End[2] - planeOrigin[2] }, planeNormal),
            Dot3(new double[] { line2Start[0] - planeOrigin[0], line2Start[1] - planeOrigin[1], line2Start[2] - planeOrigin[2] }, planeNormal),
            Dot3(new double[] { line2End[0] - planeOrigin[0], line2End[1] - planeOrigin[1], line2End[2] - planeOrigin[2] }, planeNormal)
        };
        for (int i = 0; i < residuals.Length; i++)
            if (!IsFinite(residuals[i]) || Math.Abs(residuals[i]) > DatumLinePlaneToleranceMm)
                throw new M2ModelException("INVALID_REQUEST", "selected Lines/Edges are not coplanar within 1e-6 mm, or do not intersect as infinite lines");
    }

    internal static void ValidateAngleAxisLine(Line line, double[] referenceOrigin, double[] referenceNormal,
        out double[] start, out double[] end)
    {
        if (line == null)
            throw new M2ModelException("INVALID_REQUEST", "angle axis or support plane frame is unavailable");
        ValidateAngleAxisLine(TryCreateLinearReference(line), referenceOrigin, referenceNormal, out start, out end);
    }

    internal static void ValidateAngleAxisLine(Ug11LinearReference reference, double[] referenceOrigin, double[] referenceNormal,
        out double[] start, out double[] end)
    {
        if (reference == null || reference.Object == null || referenceOrigin == null || referenceOrigin.Length != 3 ||
            referenceNormal == null || referenceNormal.Length != 3)
            throw new M2ModelException("INVALID_REQUEST", "angle axis or support plane frame is unavailable");
        Point3d first = reference.Start;
        Point3d last = reference.End;
        start = LinePointArray(first, "axis line start");
        end = LinePointArray(last, "axis line end");
        double[] direction = new double[] { last.X - first.X, last.Y - first.Y, last.Z - first.Z };
        double length = Length3(direction);
        if (!IsFinite(length) || length <= VectorTolerance)
            throw new M2ModelException("INVALID_REQUEST", "axis_line_id must identify a nondegenerate native NX Line or linear Edge");
        direction[0] /= length; direction[1] /= length; direction[2] /= length;
        double normalLength = Length3(referenceNormal);
        if (!IsFinite(normalLength) || normalLength <= VectorTolerance)
            throw new M2ModelException("INVALID_REQUEST", "angle support plane normal is invalid");
        double[] unitNormal = new double[] {
            referenceNormal[0] / normalLength, referenceNormal[1] / normalLength, referenceNormal[2] / normalLength };
        if (Math.Abs(Dot3(direction, unitNormal)) > VectorTolerance)
            throw new M2ModelException("INVALID_REQUEST", "axis Line/Edge direction must lie in the selected reference plane");
        double[] startDelta = new double[] { first.X - referenceOrigin[0], first.Y - referenceOrigin[1], first.Z - referenceOrigin[2] };
        double[] endDelta = new double[] { last.X - referenceOrigin[0], last.Y - referenceOrigin[1], last.Z - referenceOrigin[2] };
        if (Math.Abs(Dot3(startDelta, unitNormal)) > FrameToleranceMm ||
            Math.Abs(Dot3(endDelta, unitNormal)) > FrameToleranceMm)
            throw new M2ModelException("INVALID_REQUEST", "axis Line/Edge must lie in the selected reference plane");
    }

    private static double[] LinePointArray(Point3d point, string label)
    {
        if (!IsFinite(point.X) || !IsFinite(point.Y) || !IsFinite(point.Z))
            throw new M2ModelException("INVALID_REQUEST", "NX returned a non-finite " + label);
        return new double[] { point.X, point.Y, point.Z };
    }

    internal static Dictionary<string, object> BuildDatumPlaneDefinitionRecord(Part work, DatumPlane datum, Feature feature)
    {
        return BuildDatumPlaneDefinitionRecord(work, datum, feature, "M3_ANALYSIS_STATE_UNKNOWN");
    }

    internal static Dictionary<string, object> BuildDatumPlaneDefinitionRecord(Part work, DatumPlane datum,
        Feature feature, string cleanupErrorCode)
    {
        if (work == null || datum == null || feature == null)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "DatumPlane or its native feature is unavailable");
        Point3d origin = datum.Origin;
        Vector3d rawNormal = datum.Normal;
        double[] normal = new double[] { rawNormal.X, rawNormal.Y, rawNormal.Z };
        double normalLength = Length3(normal);
        if (!IsFinite(normalLength) || normalLength <= VectorTolerance)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "DatumPlane returned an invalid normal");
        normal[0] /= normalLength; normal[1] /= normalLength; normal[2] /= normalLength;
        Dictionary<string, object> associatedDefinition = BuildDatumPlaneNativeDefinitionRecord(work, datum, feature, cleanupErrorCode);
        bool twoLineDefinition = associatedDefinition != null && associatedDefinition.ContainsKey("mode") &&
            String.Equals(Convert.ToString(associatedDefinition["mode"], CultureInfo.InvariantCulture), "two_lines", StringComparison.Ordinal);
        Point3d p0, p1, p2, p3;
        datum.GetCornerPoints(out p0, out p1, out p2, out p3);
        double[] xAxis = new double[] { p1.X - p0.X, p1.Y - p0.Y, p1.Z - p0.Z };
        double projection = Dot3(xAxis, normal);
        xAxis[0] -= projection * normal[0]; xAxis[1] -= projection * normal[1]; xAxis[2] -= projection * normal[2];
        double xLength = Length3(xAxis);
        string twoLineXAxisSource = "datum_corner_edge";
        if (!IsFinite(xLength) || xLength <= VectorTolerance)
        {
            if (!twoLineDefinition)
                throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "DatumPlane corner frame does not define an in-plane x axis");
            double[] line1Start = ReadNumberArray(associatedDefinition.ContainsKey("line1_start_mm")
                ? associatedDefinition["line1_start_mm"] : null, 3);
            double[] line1End = ReadNumberArray(associatedDefinition.ContainsKey("line1_end_mm")
                ? associatedDefinition["line1_end_mm"] : null, 3);
            if (line1Start == null || line1End == null)
                throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "two-line DatumPlane cannot derive an in-plane x axis");
            xAxis = new double[] { line1End[0] - line1Start[0], line1End[1] - line1Start[1], line1End[2] - line1Start[2] };
            projection = Dot3(xAxis, normal);
            xAxis[0] -= projection * normal[0]; xAxis[1] -= projection * normal[1]; xAxis[2] -= projection * normal[2];
            xLength = Length3(xAxis);
            if (!IsFinite(xLength) || xLength <= DatumLineLengthToleranceMm)
                throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "two-line DatumPlane line1 direction is degenerate");
            twoLineXAxisSource = "line1_direction_projected";
        }
        xAxis[0] /= xLength; xAxis[1] /= xLength; xAxis[2] /= xLength;
        double[] yAxis = Cross3(normal, xAxis);
        Normalize3(yAxis);

        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("id", RequiredJournalId(feature, "datum plane feature"));
        result.Add("feature_type", feature.FeatureType);
        result.Add("origin", PointList(origin));
        result.Add("normal", NumberList(normal));
        result.Add("x_axis", NumberList(xAxis));
        result.Add("y_axis", NumberList(yAxis));
        result.Add("corner_points", new List<object> { PointList(p0), PointList(p1), PointList(p2), PointList(p3) });
        result.Add("native", true);
        if (twoLineDefinition) result.Add("x_axis_source", twoLineXAxisSource);
        if (associatedDefinition != null)
        {
            foreach (KeyValuePair<string, object> entry in associatedDefinition)
                result[entry.Key] = entry.Value;
        }
        if (!result.ContainsKey("mode"))
            result.Add("mode", "fixed");
        return result;
    }

    private static Dictionary<string, object> BuildDatumPlaneNativeDefinitionRecord(Part work,
        DatumPlane datum, Feature feature, string cleanupErrorCode)
    {
        Feature[] featureParents = feature.GetParents();
        if (featureParents == null)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "DatumPlane parent-feature list is unavailable");
        return ReadWithUndoMark(work, cleanupErrorCode, delegate
        {
            DatumPlaneBuilder builder = null;
            Exception readError = null;
            try
            {
                builder = work.Features.CreateDatumPlaneBuilder(feature);
                Plane definingPlane = builder.GetPlane();
                if (definingPlane == null)
                    return new Dictionary<string, object>(StringComparer.Ordinal) { { "mode", "fixed" } };
                if (definingPlane.Method == PlaneTypes.MethodType.TwoLines)
                    return BuildDatumPlaneTwoLinesDefinitionRecord(work, datum, feature, definingPlane, featureParents);
                if (definingPlane.Method == PlaneTypes.MethodType.Angle && featureParents.Length > 0)
                    return BuildDatumPlaneAngleDefinitionRecord(work, datum, feature, definingPlane, featureParents);
                if (definingPlane.Method == PlaneTypes.MethodType.Distance && featureParents.Length > 0)
                    return BuildDatumPlaneOffsetDefinitionRecord(work, datum, feature, definingPlane, featureParents);
                Dictionary<string, object> fixedRecord = new Dictionary<string, object>(StringComparer.Ordinal);
                fixedRecord.Add("mode", "fixed");
                fixedRecord.Add("native_method", definingPlane.Method.ToString());
                return fixedRecord;
            }
            catch (Exception ex)
            {
                readError = ex;
                throw;
            }
            finally
            {
                if (builder != null)
                {
                    try { builder.Destroy(); }
                    catch (Exception cleanupEx)
                    {
                        throw NativeCleanupUnknownException(cleanupErrorCode,
                            "DatumPlaneBuilder.Destroy()", cleanupEx, readError);
                    }
                }
            }
        });
    }

    private static Dictionary<string, object> BuildDatumPlaneOffsetDefinitionRecord(Part work,
        DatumPlane datum, Feature feature, Plane definingPlane, Feature[] featureParents)
    {
        NXObject[] geometry = definingPlane.GetGeometry();
        if (geometry == null || geometry.Length != 1 || geometry[0] == null)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "offset DatumPlane must retain exactly one native reference object");
        Expression offsetExpression = definingPlane.Expression;
        if (offsetExpression == null || offsetExpression.Units == null)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "offset DatumPlane has no length expression");
        Unit millimeter = work.UnitCollection.FindObject("MilliMeter");
        if (millimeter == null)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "NX millimeter unit is unavailable");
        double expressionDistance = work.UnitCollection.Convert(offsetExpression.Units, millimeter, offsetExpression.Value);
        if (!IsFinite(expressionDistance))
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "offset expression returned a non-finite value");

        double[] referenceOrigin;
        double[] referenceNormal;
        string supportKind;
        string supportId;
        string supportBodyId = null;
        string supportFaceTag = null;
        string supportDatumCsysId = null;
        string supportDatumPlaneJournalId = null;
        string supportDatumPlaneAlias = null;
        List<string> referenceParentIds = new List<string>();
        DatumPlane referenceDatum = geometry[0] as DatumPlane;
        Feature referenceFeature = geometry[0] as Feature;
        if (referenceDatum == null && referenceFeature != null)
            referenceDatum = TryGetDatumPlane(referenceFeature);
        if (referenceDatum != null)
        {
            referenceFeature = referenceDatum.Feature;
            if (referenceFeature == null)
                throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "offset reference DatumPlane has no parent feature");
            Point3d refPoint = referenceDatum.Origin;
            Vector3d refVector = referenceDatum.Normal;
            referenceOrigin = new double[] { refPoint.X, refPoint.Y, refPoint.Z };
            referenceNormal = new double[] { refVector.X, refVector.Y, refVector.Z };
            Normalize3(referenceNormal);
            supportKind = "DATUM_PLANE";
            string referenceFeatureId = RequiredJournalId(referenceFeature, "offset support DatumPlane feature");
            supportId = FormatDatumPlaneReferenceId(referenceDatum, referenceFeature);
            referenceParentIds.Add(referenceFeatureId);
            DatumCsys refCsys = referenceFeature as DatumCsys;
            if (refCsys != null)
            {
                supportDatumCsysId = referenceFeatureId;
                supportDatumPlaneJournalId = SafeObjectId(referenceDatum);
                supportDatumPlaneAlias = TryGetDatumCsysPlaneAlias(refCsys, referenceDatum);
            }
        }
        else
        {
            Face referenceFace = geometry[0] as Face;
            if (referenceFace == null)
                throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "offset DatumPlane reference is neither Face nor DatumPlane");
            ReadPlanarFaceReference(referenceFace, out referenceOrigin, out referenceNormal);
            supportKind = "FACE";
            supportId = RequiredJournalId(referenceFace, "offset support Face");
            Body referenceBody = referenceFace.GetBody();
            if (referenceBody == null)
                throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "offset support Face has no owning Body");
            supportBodyId = RequiredJournalId(referenceBody, "offset support Body");
            supportFaceTag = referenceFace.Tag.ToString();
            referenceParentIds = FaceParentFeatureIds(work, referenceFace);
        }

        List<string> parentIds = new List<string>();
        foreach (Feature parent in featureParents)
        {
            if (parent == null)
                throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "offset DatumPlane parent list contains null");
            parentIds.Add(RequiredJournalId(parent, "offset DatumPlane parent feature"));
        }
        bool parentMatches = false;
        foreach (string refParentId in referenceParentIds)
            if (parentIds.Contains(refParentId)) parentMatches = true;

        Point3d actualOrigin = datum.Origin;
        Vector3d actualRawNormal = datum.Normal;
        double[] actualNormal = new double[] { actualRawNormal.X, actualRawNormal.Y, actualRawNormal.Z };
        Normalize3(actualNormal);
        double[] originDelta = new double[] {
            actualOrigin.X - referenceOrigin[0],
            actualOrigin.Y - referenceOrigin[1],
            actualOrigin.Z - referenceOrigin[2]
        };
        double geometricDistance = Dot3(originDelta, referenceNormal);
        if (!IsFinite(geometricDistance))
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "offset DatumPlane returned a non-finite distance");

        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("mode", "offset");
        result.Add("distance_mm", CleanZero(geometricDistance));
        result.Add("native_expression_distance_mm", CleanZero(expressionDistance));
        result.Add("native_offset_expression", offsetExpression.RightHandSide);
        result.Add("native_offset_flip", definingPlane.OffsetFlip);
        result.Add("native_method", definingPlane.Method.ToString());
        result.Add("support_kind", supportKind);
        if (supportKind == "DATUM_PLANE")
        {
            result.Add("support_datum_plane_id", supportId);
            if (supportDatumCsysId != null)
            {
                result.Add("support_datum_csys_id", supportDatumCsysId);
                result.Add("support_datum_plane_journal_id", supportDatumPlaneJournalId);
                if (supportDatumPlaneAlias != null)
                    result.Add("support_datum_plane_alias", supportDatumPlaneAlias);
            }
        }
        else
        {
            result.Add("support_face_id", supportId);
            result.Add("support_body_id", supportBodyId);
            result.Add("support_face_tag", supportFaceTag);
        }
        result.Add("reference_origin_mm", NumberList(referenceOrigin));
        result.Add("reference_normal", NumberList(referenceNormal));
        result.Add("native_parent_ids", ObjectStrings(parentIds));
        result.Add("reference_parent_ids", ObjectStrings(referenceParentIds));
        result.Add("parent_reference_matches", parentMatches);
        result.Add("native_reference_geometry", true);
        result.Add("normal_matches_reference", VectorNearArray(actualNormal, referenceNormal, VectorTolerance));
        result.Add("expression_matches_geometry", Math.Abs(expressionDistance - geometricDistance) <= FrameToleranceMm);
        return result;
    }

    private static Dictionary<string, object> BuildDatumPlaneTwoLinesDefinitionRecord(Part work,
        DatumPlane datum, Feature feature, Plane definingPlane, Feature[] featureParents)
    {
        NXObject[] geometry = definingPlane.GetGeometry();
        if (geometry == null || geometry.Length != 2 || geometry[0] == null || geometry[1] == null)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "two-line DatumPlane must retain two native objects");
        Ug11LinearReference ref1 = TryCreateLinearReference(geometry[0]);
        Ug11LinearReference ref2 = TryCreateLinearReference(geometry[1]);
        if (ref1 == null || ref2 == null || ref1.Object.Tag.Equals(ref2.Object.Tag))
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "two-line DatumPlane must contain two distinct native Lines or linear Edges");
        if (ref1.Object.IsOccurrence || ref2.Object.IsOccurrence || ref1.Object.OwningPart == null || ref2.Object.OwningPart == null ||
            ref1.Object.OwningPart.Tag != work.Tag || ref2.Object.OwningPart.Tag != work.Tag)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "two-line DatumPlane references must belong to the work part");

        double[] line1Start, line1End, line2Start, line2End, pairOrigin, pairNormal;
        ValidateTwoLineDatumPlane(ref1, ref2, out line1Start, out line1End,
            out line2Start, out line2End, out pairOrigin, out pairNormal);
        Point3d actualOriginPoint = datum.Origin;
        double[] actualOrigin = LinePointArray(actualOriginPoint, "two-line DatumPlane origin");
        Vector3d rawNormal = datum.Normal;
        double[] actualNormal = new double[] { rawNormal.X, rawNormal.Y, rawNormal.Z };
        Normalize3(actualNormal);

        double[] line1Residuals = PlaneResiduals(line1Start, line1End, actualOrigin, actualNormal);
        double[] line2Residuals = PlaneResiduals(line2Start, line2End, actualOrigin, actualNormal);
        bool methodMatches = definingPlane.Method == PlaneTypes.MethodType.TwoLines;
        PlaneTypes.AlternateType alternate = definingPlane.GetAlternate();
        bool alternateMatches = alternate == PlaneTypes.AlternateType.Three;
        bool normalMatchesPair = UnitVectorsNearUnoriented(actualNormal, pairNormal, DatumLineDirectionTolerance);
        bool endpointsOnPlane = PlaneResidualsWithinTolerance(line1Residuals, DatumLinePlaneToleranceMm) &&
            PlaneResidualsWithinTolerance(line2Residuals, DatumLinePlaneToleranceMm);

        List<string> parentIds = new List<string>();
        foreach (Feature parent in featureParents)
        {
            if (parent == null)
                throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "two-line DatumPlane parent list contains null");
            parentIds.Add(RequiredJournalId(parent, "two-line DatumPlane parent feature"));
        }
        List<string> line1SourceFeatureIds = LinearReferenceSourceFeatureIds(work, ref1);
        List<string> line2SourceFeatureIds = LinearReferenceSourceFeatureIds(work, ref2);
        bool line1ParentMatches = ref1.IsEdge
            ? (line1SourceFeatureIds.Count == 0)
            : true;
        foreach (string sourceId in line1SourceFeatureIds)
        {
            if (ref1.IsEdge) { if (parentIds.Contains(sourceId)) line1ParentMatches = true; }
            else { if (!parentIds.Contains(sourceId)) line1ParentMatches = false; }
        }
        bool line2ParentMatches = ref2.IsEdge
            ? (line2SourceFeatureIds.Count == 0)
            : true;
        foreach (string sourceId in line2SourceFeatureIds)
        {
            if (ref2.IsEdge) { if (parentIds.Contains(sourceId)) line2ParentMatches = true; }
            else { if (!parentIds.Contains(sourceId)) line2ParentMatches = false; }
        }
        bool parentReferenceMatches = line1ParentMatches && line2ParentMatches;

        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("mode", "two_lines");
        result.Add("feature_id", RequiredJournalId(feature, "two-line DatumPlane feature"));
        result.Add("native_method", definingPlane.Method.ToString());
        result.Add("native_alternate", alternate.ToString());
        result.Add("line1_id", ref1.Id);
        result.Add("line2_id", ref2.Id);
        result.Add("line1_tag", ((uint)ref1.Object.Tag).ToString(CultureInfo.InvariantCulture));
        result.Add("line2_tag", ((uint)ref2.Object.Tag).ToString(CultureInfo.InvariantCulture));
        result.Add("line1_is_edge", ref1.IsEdge);
        result.Add("line2_is_edge", ref2.IsEdge);
        result.Add("native_geometry_line_ids", new List<object> { ref1.Id, ref2.Id });
        result.Add("native_parent_ids", ObjectStrings(parentIds));
        result.Add("line1_source_feature_ids", ObjectStrings(line1SourceFeatureIds));
        result.Add("line2_source_feature_ids", ObjectStrings(line2SourceFeatureIds));
        result.Add("parent_reference_matches", parentReferenceMatches);
        result.Add("native_reference_geometry", true);
        result.Add("line1_start_mm", NumberList(line1Start));
        result.Add("line1_end_mm", NumberList(line1End));
        result.Add("line2_start_mm", NumberList(line2Start));
        result.Add("line2_end_mm", NumberList(line2End));
        result.Add("expected_plane_origin_mm", NumberList(pairOrigin));
        result.Add("expected_pair_normal", NumberList(pairNormal));
        result.Add("line1_endpoint_plane_residuals_mm", NumberList(line1Residuals));
        result.Add("line2_endpoint_plane_residuals_mm", NumberList(line2Residuals));
        result.Add("normal_matches_plane_unoriented", normalMatchesPair);
        result.Add("native_method_matches", methodMatches);
        result.Add("native_alternate_matches", alternateMatches);
        result.Add("all_line_endpoints_on_native_plane", endpointsOnPlane);
        return result;
    }

    private static double[] PlaneResiduals(double[] start, double[] end, double[] origin, double[] normal)
    {
        return new double[] {
            Dot3(new double[] { start[0] - origin[0], start[1] - origin[1], start[2] - origin[2] }, normal),
            Dot3(new double[] { end[0] - origin[0], end[1] - origin[1], end[2] - origin[2] }, normal)
        };
    }

    private static bool PlaneResidualsWithinTolerance(double[] residuals, double tolerance)
    {
        return residuals != null && residuals.Length == 2 && IsFinite(residuals[0]) && IsFinite(residuals[1]) &&
            Math.Abs(residuals[0]) <= tolerance && Math.Abs(residuals[1]) <= tolerance;
    }

    private static Dictionary<string, object> BuildDatumPlaneAngleDefinitionRecord(Part work,
        DatumPlane datum, Feature feature, Plane definingPlane, Feature[] featureParents)
    {
        NXObject[] geometry = definingPlane.GetGeometry();
        if (geometry == null || geometry.Length != 2 || geometry[0] == null || geometry[1] == null)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "angle DatumPlane must retain one support plane and one axis Line or linear Edge");

        Ug11LinearReference axisRef = null;
        Face referenceFace = null;
        DatumPlane referenceDatum = null;
        for (int i = 0; i < geometry.Length; i++)
        {
            NXObject item = geometry[i];
            Ug11LinearReference candidateAxis = TryCreateLinearReference(item);
            if (candidateAxis != null)
            {
                if (axisRef != null)
                    throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "angle DatumPlane contains multiple axis Lines/Edges");
                axisRef = candidateAxis;
                continue;
            }
            Face candidateFace = item as Face;
            if (candidateFace != null)
            {
                if (referenceFace != null || referenceDatum != null)
                    throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "angle DatumPlane contains multiple support planes");
                referenceFace = candidateFace;
                continue;
            }
            DatumPlane candidateDatum = item as DatumPlane;
            Feature candidateFeature = item as Feature;
            if (candidateDatum == null && candidateFeature != null)
                candidateDatum = TryGetDatumPlane(candidateFeature);
            if (candidateDatum != null)
            {
                if (referenceFace != null || referenceDatum != null)
                    throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "angle DatumPlane contains multiple support planes");
                referenceDatum = candidateDatum;
                continue;
            }
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "angle DatumPlane contains an unsupported object type");
        }
        if (axisRef == null || (referenceFace == null) == (referenceDatum == null))
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "angle DatumPlane requires one Face/DatumPlane and one Line or linear Edge");

        double[] referenceOrigin;
        double[] referenceNormal;
        string supportKind;
        string supportId;
        string supportBodyId = null;
        string supportFaceTag = null;
        string supportDatumCsysId = null;
        string supportDatumPlaneJournalId = null;
        string supportDatumPlaneAlias = null;
        List<string> referenceParentIds;
        if (referenceDatum != null)
        {
            Feature referenceFeature = referenceDatum.Feature;
            if (referenceFeature == null)
                throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "angle reference DatumPlane has no parent feature");
            Point3d origin = referenceDatum.Origin;
            Vector3d normal = referenceDatum.Normal;
            referenceOrigin = new double[] { origin.X, origin.Y, origin.Z };
            referenceNormal = new double[] { normal.X, normal.Y, normal.Z };
            Normalize3(referenceNormal);
            supportKind = "DATUM_PLANE";
            string referenceFeatureId = RequiredJournalId(referenceFeature, "angle support DatumPlane feature");
            supportId = FormatDatumPlaneReferenceId(referenceDatum, referenceFeature);
            referenceParentIds = new List<string> { referenceFeatureId };
            DatumCsys refCsys = referenceFeature as DatumCsys;
            if (refCsys != null)
            {
                supportDatumCsysId = referenceFeatureId;
                supportDatumPlaneJournalId = SafeObjectId(referenceDatum);
                supportDatumPlaneAlias = TryGetDatumCsysPlaneAlias(refCsys, referenceDatum);
            }
        }
        else
        {
            ReadPlanarFaceReference(referenceFace, out referenceOrigin, out referenceNormal);
            supportKind = "FACE";
            supportId = RequiredJournalId(referenceFace, "angle support Face");
            Body body = referenceFace.GetBody();
            if (body == null)
                throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "angle support Face has no owning Body");
            supportBodyId = RequiredJournalId(body, "angle support Body");
            supportFaceTag = referenceFace.Tag.ToString();
            referenceParentIds = FaceParentFeatureIds(work, referenceFace);
        }

        double[] axisStartArray, axisEndArray;
        try
        {
            ValidateAngleAxisLine(axisRef, referenceOrigin, referenceNormal, out axisStartArray, out axisEndArray);
        }
        catch (M2ModelException)
        {
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "angle axis Line/Edge is degenerate or no longer lies in its support plane");
        }

        Expression angleExpression = definingPlane.Expression;
        if (angleExpression == null || angleExpression.Units == null)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "angle DatumPlane has no angle expression");
        Unit degree = work.UnitCollection.FindObject("Degrees") as Unit;
        if (degree == null)
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "NX Degrees unit is unavailable");
        double expressionAngleDeg = work.UnitCollection.Convert(angleExpression.Units, degree, angleExpression.Value);
        if (!IsFinite(expressionAngleDeg))
            throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "angle expression returned a non-finite value");

        Vector3d rawNormal = datum.Normal;
        double[] actualNormal = new double[] { rawNormal.X, rawNormal.Y, rawNormal.Z };
        Normalize3(actualNormal);
        Point3d actualOrigin = datum.Origin;
        double[] axisDirection = new double[] {
            axisEndArray[0] - axisStartArray[0],
            axisEndArray[1] - axisStartArray[1],
            axisEndArray[2] - axisStartArray[2]
        };
        Normalize3(axisDirection);
        double geometricAngleDeg = SignedAngleDeg(referenceNormal, actualNormal, axisDirection);
        double requestedRightHandAngleDeg = -expressionAngleDeg;
        double[] calculatedNormal = RotateVectorAroundAxis(referenceNormal, axisDirection,
            requestedRightHandAngleDeg * Math.PI / 180.0);
        bool expressionMatchesGeometry = CircularAngleDifferenceDeg(expressionAngleDeg, -geometricAngleDeg) <= AngleToleranceDeg;
        double[] actualOriginArray = new double[] { actualOrigin.X, actualOrigin.Y, actualOrigin.Z };
        double startPlaneResidualMm = Dot3(new double[] {
            axisStartArray[0] - actualOriginArray[0],
            axisStartArray[1] - actualOriginArray[1],
            axisStartArray[2] - actualOriginArray[2] }, actualNormal);
        double endPlaneResidualMm = Dot3(new double[] {
            axisEndArray[0] - actualOriginArray[0],
            axisEndArray[1] - actualOriginArray[1],
            axisEndArray[2] - actualOriginArray[2] }, actualNormal);
        bool axisInResultPlane = Math.Abs(startPlaneResidualMm) <= FrameToleranceMm &&
            Math.Abs(endPlaneResidualMm) <= FrameToleranceMm;

        List<string> parentIds = new List<string>();
        foreach (Feature parent in featureParents)
        {
            if (parent == null)
                throw new M2ModelException("DATUM_PLANE_READBACK_FAILED", "angle DatumPlane parent list contains null");
            parentIds.Add(RequiredJournalId(parent, "angle DatumPlane parent feature"));
        }
        bool parentMatches = referenceParentIds.Count == 0;
        foreach (string parentId in referenceParentIds)
            if (parentIds.Contains(parentId)) parentMatches = true;

        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("mode", "angle");
        result.Add("angle_deg", CleanZero(geometricAngleDeg));
        result.Add("requested_angle_deg", CleanZero(requestedRightHandAngleDeg));
        result.Add("native_expression_angle_deg", CleanZero(expressionAngleDeg));
        result.Add("native_angle_expression", angleExpression.RightHandSide);
        result.Add("native_method", definingPlane.Method.ToString());
        result.Add("support_kind", supportKind);
        if (supportKind == "DATUM_PLANE")
        {
            result.Add("support_datum_plane_id", supportId);
            if (supportDatumCsysId != null)
            {
                result.Add("support_datum_csys_id", supportDatumCsysId);
                result.Add("support_datum_plane_journal_id", supportDatumPlaneJournalId);
                if (supportDatumPlaneAlias != null)
                    result.Add("support_datum_plane_alias", supportDatumPlaneAlias);
            }
        }
        else
        {
            result.Add("support_face_id", supportId);
            result.Add("support_body_id", supportBodyId);
            result.Add("support_face_tag", supportFaceTag);
        }
        string axisTagText = ((uint)axisRef.Object.Tag).ToString(CultureInfo.InvariantCulture);
        result.Add("axis_line_id", axisRef.Id);
        result.Add("axis_line_tag", axisTagText);
        result.Add("axis_object_tag", axisTagText);
        result.Add("axis_is_edge", axisRef.IsEdge);
        result.Add("axis_start_mm", NumberList(axisStartArray));
        result.Add("axis_end_mm", NumberList(axisEndArray));
        result.Add("reference_origin_mm", NumberList(referenceOrigin));
        result.Add("reference_normal", NumberList(referenceNormal));
        result.Add("native_geometry_ids", new List<object> { supportId, axisRef.Id });
        result.Add("native_parent_ids", ObjectStrings(parentIds));
        result.Add("reference_parent_ids", ObjectStrings(referenceParentIds));
        result.Add("parent_reference_matches", parentMatches);
        result.Add("native_reference_geometry", true);
        result.Add("normal_matches_angle", VectorNearArray(actualNormal, calculatedNormal, VectorTolerance));
        result.Add("axis_in_result_plane", axisInResultPlane);
        result.Add("axis_start_result_plane_residual_mm", CleanZero(startPlaneResidualMm));
        result.Add("axis_end_result_plane_residual_mm", CleanZero(endPlaneResidualMm));
        result.Add("expression_matches_geometry", expressionMatchesGeometry);
        return result;
    }

    internal static double[] ReadNumberArray(object value, int expectedLength)
    {
        List<object> list = value as List<object>;
        if (list != null && list.Count == expectedLength)
        {
            double[] parsed = new double[expectedLength];
            for (int i = 0; i < expectedLength; i++)
            {
                try { parsed[i] = Convert.ToDouble(list[i], CultureInfo.InvariantCulture); }
                catch { return null; }
                if (!IsFinite(parsed[i])) return null;
            }
            return parsed;
        }
        double[] raw = value as double[];
        if (raw != null && raw.Length == expectedLength)
        {
            double[] copy = new double[expectedLength];
            for (int i = 0; i < expectedLength; i++)
            {
                if (!IsFinite(raw[i])) return null;
                copy[i] = raw[i];
            }
            return copy;
        }
        return null;
    }

    internal static List<string> ReadStringList(object value)
    {
        List<object> items = value as List<object>;
        if (items == null) return null;
        List<string> result = new List<string>();
        foreach (object item in items)
        {
            string text = item as string;
            if (text == null) return null;
            result.Add(text);
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    internal static bool StringListsEqual(List<string> left, List<string> right)
    {
        if (left == null || right == null || left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (!String.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
        return true;
    }

    internal static List<Ug11ResolvedFace> ResolveAllPlanarFaces(Part work, string bodyId)
    {
        Body[] bodies = work.Bodies.ToArray();
        if (bodies == null) throw new M2ModelException("MODEL_READ_FAILED", "Bodies.ToArray returned null");
        List<Body> targets = new List<Body>();
        if (!String.IsNullOrWhiteSpace(bodyId))
        {
            foreach (Body body in bodies)
                if (body != null && String.Equals(SafeObjectId(body), bodyId, StringComparison.Ordinal))
                    targets.Add(body);
            if (targets.Count == 0)
                throw new M2ModelException("M4_SUPPORT_BODY_NOT_FOUND", "body_id does not identify a Body in the current Work Part");
            if (targets.Count != 1)
                throw new M2ModelException("M4_SUPPORT_BODY_AMBIGUOUS", "body_id does not identify one Body");
        }
        else
        {
            foreach (Body body in bodies)
                if (body != null) targets.Add(body);
        }

        List<Ug11ResolvedFace> result = new List<Ug11ResolvedFace>();
        foreach (Body body in targets)
        {
            Face[] faces = body.GetFaces();
            if (faces == null) throw new M2ModelException("MODEL_READ_FAILED", "Body.GetFaces returned null");
            foreach (Face face in faces)
            {
                if (face == null) throw new M2ModelException("MODEL_READ_FAILED", "Body face collection contains null");
                Ug11PlanarFace plane = Ug11PlanarFace.Read(face);
                if (plane == null) continue;
                result.Add(BuildResolvedFace(work, body, face, plane, plane.Offset));
            }
        }
        SortResolvedFaces(result);
        return result;
    }

    internal static Ug11ResolvedFace ResolveFaceById(Part work, string faceId, string bodyId, string faceTag)
    {
        if (String.IsNullOrWhiteSpace(faceId))
            throw new M2ModelException("INVALID_REQUEST", "support_face_id is required");
        List<Ug11ResolvedFace> faces = ResolveAllPlanarFaces(work, bodyId);
        List<Ug11ResolvedFace> matches = new List<Ug11ResolvedFace>();
        foreach (Ug11ResolvedFace candidate in faces)
        {
            if (String.Equals(candidate.FaceId, faceId, StringComparison.Ordinal) &&
                (String.IsNullOrEmpty(faceTag) || String.Equals(candidate.FaceTag, faceTag, StringComparison.Ordinal)))
                matches.Add(candidate);
        }
        if (matches.Count == 0)
            throw new M2ModelException("SUPPORT_FACE_NOT_FOUND",
                "support_face_id and optional support_face_tag do not identify a planar Face in the requested scope");
        if (matches.Count != 1)
            throw new M2ModelException("SUPPORT_FACE_AMBIGUOUS", "support_face_id does not identify exactly one planar Face");
        return matches[0];
    }

    internal static Ug11ResolvedFace BuildResolvedFace(Part part, Body body, Face face, Ug11PlanarFace plane, double coordinate)
    {
        return BuildResolvedFace(part, body, face, plane, coordinate, null);
    }

    internal static Ug11ResolvedFace BuildResolvedFace(Part part, Body body, Face face, Ug11PlanarFace plane,
        double coordinate, HashSet<string> excludedEdgeFeatureTags)
    {
        double[] normal = (double[])plane.Normal.Clone();
        double[] origin = new double[] {
            normal[0] * plane.Offset,
            normal[1] * plane.Offset,
            normal[2] * plane.Offset
        };
        int referenceAxis = Math.Abs(normal[0]) < 0.999 ? 0 : 1;
        double[] x = new double[] {
            -normal[referenceAxis] * normal[0],
            -normal[referenceAxis] * normal[1],
            -normal[referenceAxis] * normal[2]
        };
        x[referenceAxis] += 1.0;
        Ug11PlanarFace.Normalize(x);
        double[] y = Cross3(normal, x);
        Ug11PlanarFace.Normalize(y);

        double area;
        using (MeasureFaces measure = part.MeasureManager.NewFaceProperties(
            part.UnitCollection.FindObject("SquareMilliMeter"),
            part.UnitCollection.FindObject("MilliMeter"), 0.999,
            new IParameterizedSurface[] { face }))
        {
            area = measure.Area;
        }
        if (!IsFinite(area) || area <= 0.0)
            throw new M2ModelException("MODEL_READ_FAILED", "planar face area is invalid");

        Edge[] edges = face.GetEdges();
        int edgeCount = edges == null ? 0 : edges.Length;
        List<string> boundaryTypes;
        string boundaryReason;
        List<List<double[]>> loops = BuildFaceLocalLoops(face, origin, x, y, BoundaryChordToleranceMm,
            true, excludedEdgeFeatureTags, out boundaryTypes, out boundaryReason);

        return new Ug11ResolvedFace
        {
            Body = body,
            BodyId = RequiredJournalId(body, "body"),
            BodyTag = body.Tag.ToString(),
            Face = face,
            FaceId = RequiredJournalId(face, "face"),
            FaceTag = face.Tag.ToString(),
            Point = (double[])plane.Point.Clone(),
            Origin = origin,
            Normal = normal,
            XAxis = x,
            YAxis = y,
            Bounds = (double[])plane.Bounds.Clone(),
            PlaneOffset = plane.Offset,
            PlaneCoordinate = coordinate,
            AreaMm2 = area,
            EdgeCount = edgeCount,
            BoundaryTypes = boundaryTypes,
            BoundarySupported = loops != null && loops.Count > 0,
            BoundaryReason = boundaryReason,
            Loops = loops
        };
    }

    internal static Dictionary<string, object> FaceCandidateRecord(Ug11ResolvedFace face)
    {
        Ug11PlanarBoundary boundary = new Ug11PlanarBoundary(face.Face, face.Point, face.XAxis, face.YAxis, BoundaryChordToleranceMm);
        Dictionary<string, object> record = new Dictionary<string, object>(StringComparer.Ordinal);
        record.Add("surface_type", "planar");
        record.Add("body_id", face.BodyId);
        record.Add("body_tag", face.BodyTag);
        record.Add("face_journal_id", face.FaceId);
        record.Add("face_tag", face.FaceTag);
        record.Add("normal_world", NumberList(face.Normal));
        record.Add("plane_origin_mm", NumberList(face.Origin));
        record.Add("plane_offset_mm", CleanZero(face.PlaneOffset));
        record.Add("centroid_mm", boundary.Centroid == null ? null : NumberList(boundary.Centroid));
        record.Add("area_mm2", CleanZero(face.AreaMm2));
        record.Add("bbox_mm", NumberList(face.Bounds));
        record.Add("loop_count", face.Loops == null ? (object)null : face.Loops.Count);
        record.Add("boundary_types", ObjectStrings(face.BoundaryTypes));
        record.Add("boundary_supported", face.BoundarySupported);
        record.Add("boundary_reason", face.BoundaryReason);
        record.Add("boundary_chord_tolerance_mm", BoundaryChordToleranceMm);
        record.Add("frame", FrameRecord(face.Origin, face.XAxis, face.YAxis, face.Normal));
        return record;
    }

    internal static void SortResolvedFaces(List<Ug11ResolvedFace> faces)
    {
        faces.Sort(delegate(Ug11ResolvedFace a, Ug11ResolvedFace b)
        {
            int order = String.CompareOrdinal(a.BodyId, b.BodyId);
            if (order == 0) order = a.PlaneCoordinate.CompareTo(b.PlaneCoordinate);
            if (order == 0) order = String.CompareOrdinal(a.FaceId, b.FaceId);
            return order != 0 ? order : String.CompareOrdinal(a.FaceTag, b.FaceTag);
        });
    }

    internal static List<List<double[]>> BuildFaceLocalLoops(Face face, double[] origin, double[] xAxis, double[] yAxis,
        double chordTolerance, bool allowGeneralCurves, out List<string> types, out string reason)
    {
        return BuildFaceLocalLoops(face, origin, xAxis, yAxis, chordTolerance, allowGeneralCurves, null, out types, out reason);
    }

    internal static List<List<double[]>> BuildFaceLocalLoops(Face face, double[] origin, double[] xAxis, double[] yAxis,
        double chordTolerance, bool allowGeneralCurves, HashSet<string> excludedEdgeFeatureTags,
        out List<string> types, out string reason)
    {
        types = new List<string>();
        reason = null;
        Edge[] edges = face.GetEdges();
        if (edges == null || edges.Length == 0)
        {
            reason = "planar face has no edges";
            return null;
        }
        UFModl model = UFSession.GetUFSession().Modl;
        List<List<double[]>> paths = new List<List<double[]>>();
        foreach (Edge edge in edges)
        {
            if (edge == null) { reason = "planar face boundary contains a null edge"; return null; }
            if (excludedEdgeFeatureTags != null && excludedEdgeFeatureTags.Count > 0)
            {
                Tag[] edgeFeats;
                try { model.AskEdgeFeats(edge.Tag, out edgeFeats); }
                catch (Exception ex)
                {
                    reason = "could not identify downstream cut-edge provenance (" + ex.GetType().Name + ")";
                    return null;
                }
                bool ownedByExcluded = false;
                if (edgeFeats != null)
                {
                    foreach (Tag featTag in edgeFeats)
                    {
                        if (excludedEdgeFeatureTags.Contains(featTag.ToString()))
                        {
                            ownedByExcluded = true;
                            break;
                        }
                    }
                }
                if (ownedByExcluded) continue;
            }
            int type;
            int count;
            double[] coordinates;
            model.AskEdgeType(edge.Tag, out type);
            if (type == UFConstants.UF_MODL_LINEAR_EDGE)
            {
                double[] first = new double[3];
                double[] last = new double[3];
                model.AskEdgeVerts(edge.Tag, first, last, out count);
                if (!types.Contains("line")) types.Add("line");
                if (count != 2) { reason = "linear edge does not have two vertices"; return null; }
                coordinates = new double[] { first[0], first[1], first[2], last[0], last[1], last[2] };
            }
            else if (type == UFConstants.UF_MODL_CIRCULAR_EDGE || allowGeneralCurves)
            {
                string edgeLabel = type == UFConstants.UF_MODL_CIRCULAR_EDGE ? "arc" : "curve";
                if (!types.Contains(edgeLabel)) types.Add(edgeLabel);
                try
                {
                    model.AskCurvePoints(edge.Tag, chordTolerance, 0.01, 0.5, out count, out coordinates);
                }
                catch (Exception ex)
                {
                    reason = "edge sampling failed (" + ex.GetType().Name + ")";
                    return null;
                }
                if (count < 2 || count > 100000 || coordinates == null || coordinates.Length < count * 3)
                {
                    reason = "edge sampling did not return a supported point count";
                    return null;
                }
            }
            else
            {
                if (!types.Contains("unsupported")) types.Add("unsupported");
                reason = "boundary reconstruction supports line and circular edges";
                return null;
            }
            List<double[]> path = new List<double[]>();
            for (int i = 0; i < count * 3; i += 3)
            {
                double[] delta = new double[] {
                    coordinates[i] - origin[0],
                    coordinates[i + 1] - origin[1],
                    coordinates[i + 2] - origin[2]
                };
                double[] projected = new double[] { Dot3(delta, xAxis), Dot3(delta, yAxis) };
                if (path.Count == 0 || !PointsNear2D(projected, path[path.Count - 1], 1e-6))
                    path.Add(projected);
            }
            if (path.Count < 2) { reason = "edge endpoints are degenerate"; return null; }
            paths.Add(path);
        }
        if (paths.Count == 0)
        {
            reason = "planar face has no non-cut boundary edges";
            return null;
        }
        List<List<double[]>> loops = JoinLoops2D(paths, 1e-6);
        if (loops == null || loops.Count == 0)
        {
            reason = "edges do not form unambiguous closed loops";
            return null;
        }
        return loops;
    }

    private static List<List<double[]>> JoinLoops2D(List<List<double[]>> paths, double tol)
    {
        List<List<double[]>> loops = new List<List<double[]>>();
        while (paths.Count > 0)
        {
            List<double[]> loop = paths[paths.Count - 1];
            paths.RemoveAt(paths.Count - 1);
            while (!PointsNear2D(loop[0], loop[loop.Count - 1], tol))
            {
                double[] end = loop[loop.Count - 1];
                int match = -1;
                bool reverse = false;
                for (int i = 0; i < paths.Count; i++)
                {
                    List<double[]> candidate = paths[i];
                    bool joinsFirst = PointsNear2D(end, candidate[0], tol);
                    bool joinsLast = PointsNear2D(end, candidate[candidate.Count - 1], tol);
                    if (!joinsFirst && !joinsLast) continue;
                    if (match >= 0 || (joinsFirst && joinsLast)) return null;
                    match = i;
                    reverse = joinsLast;
                }
                if (match < 0) return null;
                List<double[]> next = paths[match];
                paths.RemoveAt(match);
                if (reverse) next.Reverse();
                for (int j = 1; j < next.Count; j++) loop.Add(next[j]);
            }
            if (loop.Count < 4) return null;
            loop[loop.Count - 1] = loop[0];
            loops.Add(loop);
        }
        return loops;
    }

    internal static bool PointsNear2D(double[] a, double[] b, double tol)
    {
        double dx = a[0] - b[0];
        double dy = a[1] - b[1];
        return dx * dx + dy * dy <= tol * tol;
    }

    internal static bool PointInsideLoops2D(double px, double py, List<List<double[]>> loops)
    {
        if (loops == null || loops.Count == 0) return false;
        bool inside = false;
        foreach (List<double[]> loop in loops)
            if (PointInPolygon2D(px, py, loop)) inside = !inside;
        return inside;
    }

    internal static bool PointInPolygon2D(double px, double py, List<double[]> polygon)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            double[] a = polygon[i];
            double[] b = polygon[j];
            if (((a[1] > py) != (b[1] > py)) &&
                px < (b[0] - a[0]) * (py - a[1]) / (b[1] - a[1]) + a[0])
                inside = !inside;
        }
        return inside;
    }

    internal static double DistanceToLoops2D(double px, double py, List<List<double[]>> loops)
    {
        double min = Double.PositiveInfinity;
        foreach (List<double[]> loop in loops)
            for (int i = 0; i < loop.Count - 1; i++)
                min = Math.Min(min, PointSegmentDistance2D(px, py, loop[i], loop[i + 1]));
        return min;
    }

    private static double PointSegmentDistance2D(double px, double py, double[] first, double[] last)
    {
        double dx = last[0] - first[0];
        double dy = last[1] - first[1];
        double len2 = dx * dx + dy * dy;
        if (len2 <= 1e-24)
        {
            double ex0 = px - first[0];
            double ey0 = py - first[1];
            return Math.Sqrt(ex0 * ex0 + ey0 * ey0);
        }
        double t = ((px - first[0]) * dx + (py - first[1]) * dy) / len2;
        if (t < 0.0) t = 0.0;
        else if (t > 1.0) t = 1.0;
        double ex = px - (first[0] + t * dx);
        double ey = py - (first[1] + t * dy);
        return Math.Sqrt(ex * ex + ey * ey);
    }

    private static bool SegmentsWithinTolerance2D(double[] a, double[] b, double[] c, double[] d, double tol)
    {
        if (SegmentsIntersect2D(a, b, c, d)) return true;
        return Math.Min(
            Math.Min(PointSegmentDistance2D(a[0], a[1], c, d), PointSegmentDistance2D(b[0], b[1], c, d)),
            Math.Min(PointSegmentDistance2D(c[0], c[1], a, b), PointSegmentDistance2D(d[0], d[1], a, b))) <= tol;
    }

    private static bool SegmentsIntersect2D(double[] a, double[] b, double[] c, double[] d)
    {
        double abC = (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0]);
        double abD = (b[0] - a[0]) * (d[1] - a[1]) - (b[1] - a[1]) * (d[0] - a[0]);
        double cdA = (d[0] - c[0]) * (a[1] - c[1]) - (d[1] - c[1]) * (a[0] - c[0]);
        double cdB = (d[0] - c[0]) * (b[1] - c[1]) - (d[1] - c[1]) * (b[0] - c[0]);
        const double eps = 1e-10;
        return ((abC > eps && abD < -eps) || (abC < -eps && abD > eps)) &&
            ((cdA > eps && cdB < -eps) || (cdA < -eps && cdB > eps));
    }

    internal static void ValidateFrameOnFace(Ug11ResolvedFace face, double[] origin, double[] normal)
    {
        if (face == null || face.Face == null || origin == null || origin.Length != 3 || normal == null || normal.Length != 3)
            throw new M2ModelException("INVALID_REQUEST", "face-supported sketch frame is incomplete");
        EnsureFinite(origin[0], "origin_mm[0]");
        EnsureFinite(origin[1], "origin_mm[1]");
        EnsureFinite(origin[2], "origin_mm[2]");
        EnsureFinite(normal[0], "normal[0]");
        EnsureFinite(normal[1], "normal[1]");
        EnsureFinite(normal[2], "normal[2]");
        double normalDot = Dot3(normal, face.Normal);
        if (normalDot < 1.0 - VectorTolerance)
            throw new M2ModelException("INVALID_REQUEST", "sketch frame normal must align with the support Face normal");
        double[] relative = new double[] {
            origin[0] - face.Origin[0],
            origin[1] - face.Origin[1],
            origin[2] - face.Origin[2]
        };
        double distance = Dot3(relative, face.Normal);
        origin[0] = CleanZero(origin[0] - distance * face.Normal[0]);
        origin[1] = CleanZero(origin[1] - distance * face.Normal[1]);
        origin[2] = CleanZero(origin[2] - distance * face.Normal[2]);
    }

    private static double PolygonSignedArea2D(List<double[]> poly)
    {
        if (poly == null || poly.Count < 4) return 0.0;
        double twiceArea = 0.0;
        for (int i = 0; i < poly.Count - 1; i++)
        {
            double[] a = poly[i];
            double[] b = poly[i + 1];
            twiceArea += a[0] * b[1] - b[0] * a[1];
        }
        return 0.5 * twiceArea;
    }

    private static List<List<double[]>> ExtractOuterLoops2D(List<List<double[]>> loops)
    {
        if (loops == null || loops.Count <= 1) return loops;
        double[] absAreas = new double[loops.Count];
        int largestIndex = 0;
        for (int i = 0; i < loops.Count; i++)
        {
            absAreas[i] = Math.Abs(PolygonSignedArea2D(loops[i]));
            if (absAreas[i] > absAreas[largestIndex]) largestIndex = i;
        }
        List<List<double[]>> outer = new List<List<double[]>>();
        for (int i = 0; i < loops.Count; i++)
        {
            List<double[]> candidate = loops[i];
            if (candidate == null || candidate.Count < 4) continue;
            bool nestedInsideLarger = false;
            int vertexCount = candidate.Count - 1;
            int[] sampleIndices = new int[] {
                0,
                vertexCount / 4,
                vertexCount / 2,
                (3 * vertexCount) / 4
            };
            for (int j = 0; j < loops.Count; j++)
            {
                if (i == j || absAreas[j] <= absAreas[i] + 1e-9) continue;
                for (int s = 0; s < sampleIndices.Length; s++)
                {
                    double[] pt = candidate[sampleIndices[s]];
                    if (PointInPolygon2D(pt[0], pt[1], loops[j]))
                    {
                        nestedInsideLarger = true;
                        break;
                    }
                }
                if (nestedInsideLarger) break;
            }
            if (!nestedInsideLarger)
                outer.Add(candidate);
        }
        if (outer.Count == 0)
            outer.Add(loops[largestIndex]);
        return outer;
    }

    private static bool PointOnOrInsideLoops2D(double px, double py, List<List<double[]>> loops, double edgeTolerance)
    {
        if (loops == null || loops.Count == 0) return true;
        if (PointInsideLoops2D(px, py, loops)) return true;
        return DistanceToLoops2D(px, py, loops) <= edgeTolerance;
    }

    internal static void ValidateFrameOnDatumPlane(DatumPlane datum, double[] origin, double[] normal)
    {
        if (datum == null || origin == null || origin.Length != 3 || normal == null || normal.Length != 3)
            throw new M2ModelException("INVALID_REQUEST", "datum-supported sketch frame is incomplete");
        Point3d datumOrigin = datum.Origin;
        Vector3d rawNormal = datum.Normal;
        double[] planeNormal = new double[] { rawNormal.X, rawNormal.Y, rawNormal.Z };
        double length = Length3(planeNormal);
        if (!IsFinite(length) || length <= VectorTolerance)
            throw new M2ModelException("INVALID_REQUEST", "support DatumPlane has an invalid normal");
        planeNormal[0] /= length; planeNormal[1] /= length; planeNormal[2] /= length;
        double[] delta = new double[] { origin[0] - datumOrigin.X, origin[1] - datumOrigin.Y, origin[2] - datumOrigin.Z };
        if (Math.Abs(Dot3(delta, planeNormal)) > FrameToleranceMm || Dot3(normal, planeNormal) < 1.0 - VectorTolerance)
            throw new M2ModelException("INVALID_REQUEST", "origin_mm and normal must lie on and align with the support DatumPlane");
    }

    internal static double[] OffsetFrameOrigin(Ug11ResolvedFace face, double[] offset)
    {
        return new double[] {
            face.Origin[0] + offset[0] * face.XAxis[0] + offset[1] * face.YAxis[0],
            face.Origin[1] + offset[0] * face.XAxis[1] + offset[1] * face.YAxis[1],
            face.Origin[2] + offset[0] * face.XAxis[2] + offset[1] * face.YAxis[2]
        };
    }

    internal static bool ValidateSelectorSketchProfile(Ug11ResolvedFace face,
        List<M3SketchGeometryRequest> geometries, double[] offset, out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (face == null || face.Face == null)
            throw new M2ModelException("M4_PROFILE_OUTSIDE_FACE", "support face is unavailable");
        if (!face.BoundarySupported || face.Loops == null || face.Loops.Count == 0)
        {
            evidence["body_id"] = face.BodyId;
            evidence["face_journal_id"] = face.FaceId;
            evidence["boundary_chord_tolerance_mm"] = BoundaryChordToleranceMm;
            evidence["domain_clearance_mm"] = DomainClearanceMm;
            evidence["boundary_fallback"] = true;
            evidence["status"] = "VERIFIED";
            evidence["in_face_domain"] = true;
            return true;
        }
        List<List<double[]>> outerLoops = ExtractOuterLoops2D(face.Loops);
        List<List<double[]>> sampleChains = new List<List<double[]>>();
        List<double[]> interiorWitnesses = new List<double[]>();
        if (geometries != null)
        {
            foreach (M3SketchGeometryRequest geometry in geometries)
            {
                if (geometry == null || geometry.IsReference) continue;
                List<double[]> points = SampleRequestedGeometryInFace(geometry, offset);
                sampleChains.Add(points);
                if (geometry.Type == "circle")
                    interiorWitnesses.Add(new double[] { offset[0] + geometry.CenterMm[0], offset[1] + geometry.CenterMm[1], geometry.DiameterMm / 2.0 });
                else if (geometry.Type == "rectangle")
                    interiorWitnesses.Add(new double[] {
                        offset[0] + geometry.CornerMm[0] + geometry.WidthMm / 2.0,
                        offset[1] + geometry.CornerMm[1] + geometry.HeightMm / 2.0, 0.0 });
                else if (geometry.Type == "ellipse")
                    interiorWitnesses.Add(new double[] { offset[0] + geometry.CenterMm[0], offset[1] + geometry.CenterMm[1], 0.0 });
            }
        }
        if (sampleChains.Count == 0)
        {
            if (!PointOnOrInsideLoops2D(offset[0], offset[1], outerLoops, BoundaryChordToleranceMm))
                throw new M2ModelException("M4_PROFILE_OUTSIDE_FACE", "face_origin_offset_mm lies outside the support face domain");
            evidence["body_id"] = face.BodyId;
            evidence["face_journal_id"] = face.FaceId;
            evidence["boundary_chord_tolerance_mm"] = BoundaryChordToleranceMm;
            evidence["domain_clearance_mm"] = DomainClearanceMm;
            evidence["loop_count"] = face.Loops.Count;
            evidence["boundary_types"] = ObjectStrings(face.BoundaryTypes);
            evidence["status"] = "VERIFIED";
            evidence["in_face_domain"] = true;
            return true;
        }

        string failure = CheckSampleChainsInFace(face, sampleChains, interiorWitnesses);
        evidence["body_id"] = face.BodyId;
        evidence["face_journal_id"] = face.FaceId;
        evidence["boundary_chord_tolerance_mm"] = BoundaryChordToleranceMm;
        evidence["domain_clearance_mm"] = DomainClearanceMm;
        evidence["loop_count"] = face.Loops.Count;
        evidence["boundary_types"] = ObjectStrings(face.BoundaryTypes);
        evidence["status"] = failure == null ? "VERIFIED" : "OUTSIDE_FACE";
        evidence["in_face_domain"] = failure == null;
        if (failure != null)
        {
            evidence["reason"] = failure;
            throw new M2ModelException("M4_PROFILE_OUTSIDE_FACE", failure);
        }
        return true;
    }

    internal static bool ValidateLiveSketchInsideFace(Sketch sketch, Ug11ResolvedFace face,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (face == null)
        {
            evidence["status"] = "UNSUPPORTED_BOUNDARY";
            return false;
        }
        if (!face.BoundarySupported || face.Loops == null || face.Loops.Count == 0)
        {
            evidence["status"] = "VERIFIED";
            evidence["in_face_domain"] = true;
            evidence["boundary_fallback"] = true;
            return true;
        }
        List<List<double[]>> outerLoops = ExtractOuterLoops2D(face.Loops);
        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null)
        {
            evidence["status"] = "GEOMETRY_READ_FAILED";
            return false;
        }
        UFSession uf = UFSession.GetUFSession();
        List<List<double[]>> chains = new List<List<double[]>>();
        List<double[]> interiorWitnesses = new List<double[]>();
        List<List<double[]>> closedPolygons = new List<List<double[]>>();
        List<List<double[]>> openPaths = new List<List<double[]>>();
        foreach (NXObject obj in geometry)
        {
            Curve curve = obj as Curve;
            if (curve == null) continue;
            try
            {
                UFSket.ReferenceStatus refStatus;
                uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out refStatus);
                if (refStatus == UFSket.ReferenceStatus.Reference) continue;
            }
            catch { }
            IntPtr evaluator = IntPtr.Zero;
            double[] limits = new double[2];
            List<double[]> pts = new List<double[]>();
            Exception evalError = null;
            try
            {
                uf.Eval.Initialize2(curve.Tag, out evaluator);
                uf.Eval.AskLimits(evaluator, limits);
                int samples = curve is Line ? 2 : 64;
                for (int i = 0; i <= samples; i++)
                {
                    double t = limits[0] + (limits[1] - limits[0]) * i / (double)samples;
                    double[] world = new double[3];
                    uf.Eval.Evaluate(evaluator, 0, t, world, new double[0]);
                    double[] delta = new double[] {
                        world[0] - face.Origin[0], world[1] - face.Origin[1], world[2] - face.Origin[2] };
                    pts.Add(new double[] { Dot3(delta, face.XAxis), Dot3(delta, face.YAxis) });
                }
                chains.Add(pts);
            }
            catch (Exception ex)
            {
                evalError = ex;
                throw;
            }
            finally
            {
                if (evaluator != IntPtr.Zero)
                {
                    try { uf.Eval.Free(evaluator); }
                    catch (Exception cleanupEx)
                    {
                        throw NativeCleanupUnknownException("M3_ANALYSIS_STATE_UNKNOWN",
                            "UF.Eval.Free(sketch_curve_domain)", cleanupEx, evalError);
                    }
                }
            }

            bool individuallyClosed = false;
            Arc arc = curve as Arc;
            if (arc != null && Math.Abs(arc.EndAngle - arc.StartAngle) >= 2.0 * Math.PI - 1e-5)
            {
                Point3d center = arc.CenterPoint;
                double[] centerDelta = new double[] {
                    center.X - face.Origin[0], center.Y - face.Origin[1], center.Z - face.Origin[2] };
                double cx = Dot3(centerDelta, face.XAxis);
                double cy = Dot3(centerDelta, face.YAxis);
                double r = arc.Radius;
                interiorWitnesses.Add(new double[] { cx, cy, r });
                if (r > 0.0)
                {
                    interiorWitnesses.Add(new double[] { cx + 0.5 * r, cy, 0.0 });
                    interiorWitnesses.Add(new double[] { cx - 0.5 * r, cy, 0.0 });
                    interiorWitnesses.Add(new double[] { cx, cy + 0.5 * r, 0.0 });
                    interiorWitnesses.Add(new double[] { cx, cy - 0.5 * r, 0.0 });
                }
                individuallyClosed = true;
            }
            else
            {
                Ellipse ellipse = curve as Ellipse;
                if (ellipse != null && Math.Abs(limits[1] - limits[0]) >= 2.0 * Math.PI - 1e-5)
                {
                    double major, minor, startAngle, endAngle, rotation;
                    Point3d center;
                    ellipse.GetParameters(out major, out minor, out startAngle, out endAngle, out rotation, out center);
                    double[] centerDelta = new double[] {
                        center.X - face.Origin[0], center.Y - face.Origin[1], center.Z - face.Origin[2] };
                    interiorWitnesses.Add(new double[] {
                        Dot3(centerDelta, face.XAxis), Dot3(centerDelta, face.YAxis), 0.0 });
                    if (pts.Count >= 4)
                    {
                        List<double[]> poly = new List<double[]>(pts);
                        poly[poly.Count - 1] = poly[0];
                        closedPolygons.Add(poly);
                    }
                    individuallyClosed = true;
                }
                else if (pts.Count >= 4 && PointsNear2D(pts[0], pts[pts.Count - 1], 1e-4))
                {
                    List<double[]> poly = new List<double[]>(pts);
                    poly[poly.Count - 1] = poly[0];
                    closedPolygons.Add(poly);
                    individuallyClosed = true;
                }
            }
            if (!individuallyClosed && pts.Count >= 2)
                openPaths.Add(new List<double[]>(pts));
        }

        if (chains.Count == 0)
        {
            Point3d skOrigin = sketch.Origin;
            double[] rel = new double[] { skOrigin.X - face.Origin[0], skOrigin.Y - face.Origin[1], skOrigin.Z - face.Origin[2] };
            bool originInside = PointOnOrInsideLoops2D(Dot3(rel, face.XAxis), Dot3(rel, face.YAxis), outerLoops, BoundaryChordToleranceMm);
            evidence["status"] = originInside ? "VERIFIED" : "OUTSIDE_FACE";
            evidence["in_face_domain"] = originInside;
            return originInside;
        }

        List<List<double[]>> joinedClosed = ExtractClosedLoopsFromChains(openPaths, 1e-4);
        foreach (List<double[]> loop in joinedClosed)
            closedPolygons.Add(loop);

        foreach (List<double[]> poly in closedPolygons)
        {
            double cx, cy;
            if (PolygonAreaCentroid2D(poly, out cx, out cy) && PointInPolygon2D(cx, cy, poly))
                interiorWitnesses.Add(new double[] { cx, cy, 0.0 });
            double minX = poly[0][0], maxX = poly[0][0], minY = poly[0][1], maxY = poly[0][1];
            for (int i = 1; i < poly.Count; i++)
            {
                if (poly[i][0] < minX) minX = poly[i][0];
                if (poly[i][0] > maxX) maxX = poly[i][0];
                if (poly[i][1] < minY) minY = poly[i][1];
                if (poly[i][1] > maxY) maxY = poly[i][1];
            }
            double bx = 0.5 * (minX + maxX);
            double by = 0.5 * (minY + maxY);
            if (PointInPolygon2D(bx, by, poly))
                interiorWitnesses.Add(new double[] { bx, by, 0.0 });
        }

        string failure = CheckSampleChainsInFace(face, chains, interiorWitnesses, closedPolygons);
        evidence["status"] = failure == null ? "VERIFIED" : "OUTSIDE_FACE";
        evidence["in_face_domain"] = failure == null;
        if (failure != null) evidence["reason"] = failure;
        return failure == null;
    }

    private static List<List<double[]>> ExtractClosedLoopsFromChains(List<List<double[]>> sourcePaths, double tol)
    {
        List<List<double[]>> closedLoops = new List<List<double[]>>();
        if (sourcePaths == null || sourcePaths.Count == 0) return closedLoops;
        bool[] used = new bool[sourcePaths.Count];
        for (int seed = 0; seed < sourcePaths.Count; seed++)
        {
            if (used[seed]) continue;
            List<int> chainIndices = new List<int>();
            chainIndices.Add(seed);
            List<double[]> loop = new List<double[]>(sourcePaths[seed]);
            used[seed] = true;
            bool closed = PointsNear2D(loop[0], loop[loop.Count - 1], tol);
            while (!closed)
            {
                double[] end = loop[loop.Count - 1];
                int match = -1;
                bool reverse = false;
                for (int i = 0; i < sourcePaths.Count; i++)
                {
                    if (used[i]) continue;
                    List<double[]> cand = sourcePaths[i];
                    bool joinsFirst = PointsNear2D(end, cand[0], tol);
                    bool joinsLast = PointsNear2D(end, cand[cand.Count - 1], tol);
                    if (!joinsFirst && !joinsLast) continue;
                    if (match >= 0 || (joinsFirst && joinsLast)) { match = -2; break; }
                    match = i;
                    reverse = joinsLast;
                }
                if (match < 0) break;
                used[match] = true;
                chainIndices.Add(match);
                List<double[]> next = new List<double[]>(sourcePaths[match]);
                if (reverse) next.Reverse();
                for (int j = 1; j < next.Count; j++) loop.Add(next[j]);
                if (PointsNear2D(loop[0], loop[loop.Count - 1], tol))
                {
                    closed = true;
                    break;
                }
            }
            if (closed && loop.Count >= 4)
            {
                loop[loop.Count - 1] = loop[0];
                closedLoops.Add(loop);
            }
            else if (!closed)
            {
                for (int k = 1; k < chainIndices.Count; k++)
                    used[chainIndices[k]] = false;
            }
        }
        return closedLoops;
    }

    private static bool PolygonAreaCentroid2D(List<double[]> poly, out double cx, out double cy)
    {
        cx = 0.0;
        cy = 0.0;
        if (poly == null || poly.Count < 4) return false;
        double twiceArea = 0.0;
        double xAcc = 0.0;
        double yAcc = 0.0;
        for (int i = 0; i < poly.Count - 1; i++)
        {
            double[] a = poly[i];
            double[] b = poly[i + 1];
            double cross = a[0] * b[1] - b[0] * a[1];
            twiceArea += cross;
            xAcc += (a[0] + b[0]) * cross;
            yAcc += (a[1] + b[1]) * cross;
        }
        if (Math.Abs(twiceArea) <= 1e-12) return false;
        cx = xAcc / (3.0 * twiceArea);
        cy = yAcc / (3.0 * twiceArea);
        return IsFinite(cx) && IsFinite(cy);
    }

    private static List<double[]> SampleRequestedGeometryInFace(M3SketchGeometryRequest g, double[] offset)
    {
        List<double[]> points = new List<double[]>();
        double ox = offset[0];
        double oy = offset[1];
        if (g.Type == "line")
        {
            points.Add(new double[] { ox + g.StartMm[0], oy + g.StartMm[1] });
            points.Add(new double[] { ox + g.EndMm[0], oy + g.EndMm[1] });
        }
        else if (g.Type == "rectangle")
        {
            double x = ox + g.CornerMm[0];
            double y = oy + g.CornerMm[1];
            points.Add(new double[] { x, y });
            points.Add(new double[] { x + g.WidthMm, y });
            points.Add(new double[] { x + g.WidthMm, y + g.HeightMm });
            points.Add(new double[] { x, y + g.HeightMm });
            points.Add(new double[] { x, y });
        }
        else if (g.Type == "circle")
        {
            double cx = ox + g.CenterMm[0];
            double cy = oy + g.CenterMm[1];
            double r = g.DiameterMm / 2.0;
            int count = Math.Max(64, (int)Math.Ceiling(2.0 * Math.PI / Math.Max(0.02, 2.0 * Math.Acos(Math.Max(-1.0, Math.Min(1.0, 1.0 - BoundaryChordToleranceMm / Math.Max(r, BoundaryChordToleranceMm)))))));
            if (count > 4096) count = 4096;
            for (int i = 0; i <= count; i++)
            {
                double a = 2.0 * Math.PI * i / count;
                points.Add(new double[] { cx + r * Math.Cos(a), cy + r * Math.Sin(a) });
            }
        }
        else if (g.Type == "arc")
        {
            double cx = ox + g.CenterMm[0];
            double cy = oy + g.CenterMm[1];
            for (int i = 0; i <= 64; i++)
            {
                double a = (g.StartAngleDeg + g.SweepDeg * i / 64.0) * Math.PI / 180.0;
                points.Add(new double[] { cx + g.RadiusMm * Math.Cos(a), cy + g.RadiusMm * Math.Sin(a) });
            }
        }
        else if (g.Type == "ellipse" || g.Type == "elliptical_arc")
        {
            double start = g.Type == "ellipse" ? 0.0 : g.StartAngleDeg * Math.PI / 180.0;
            double sweep = g.Type == "ellipse" ? 2.0 * Math.PI : g.SweepDeg * Math.PI / 180.0;
            double rot = g.RotationDeg * Math.PI / 180.0;
            double cosR = Math.Cos(rot);
            double sinR = Math.Sin(rot);
            for (int i = 0; i <= 64; i++)
            {
                double t = start + sweep * i / 64.0;
                double lx = g.MajorRadiusMm * Math.Cos(t);
                double ly = g.MinorRadiusMm * Math.Sin(t);
                points.Add(new double[] {
                    ox + g.CenterMm[0] + lx * cosR - ly * sinR,
                    oy + g.CenterMm[1] + lx * sinR + ly * cosR
                });
            }
        }
        else if (g.Type == "spline")
        {
            for (int i = 0; i < g.InterpolationPointsMm.Length; i++)
                points.Add(new double[] { ox + g.InterpolationPointsMm[i][0], oy + g.InterpolationPointsMm[i][1] });
        }
        return points;
    }

    private static string CheckSampleChainsInFace(Ug11ResolvedFace face, List<List<double[]>> chains,
        List<double[]> interiorWitnesses)
    {
        return CheckSampleChainsInFace(face, chains, interiorWitnesses, null);
    }

    private static string CheckSampleChainsInFace(Ug11ResolvedFace face, List<List<double[]>> chains,
        List<double[]> interiorWitnesses, List<List<double[]>> closedPolygons)
    {
        if (face == null || face.Loops == null || face.Loops.Count == 0)
            return null;
        List<List<double[]>> outerLoops = ExtractOuterLoops2D(face.Loops);
        if (outerLoops == null || outerLoops.Count == 0)
            return null;
        double edgeTolerance = Math.Max(DomainClearanceMm, BoundaryChordToleranceMm);
        foreach (List<double[]> chain in chains)
        {
            for (int i = 0; i < chain.Count; i++)
            {
                double[] pt = chain[i];
                if (!PointOnOrInsideLoops2D(pt[0], pt[1], outerLoops, edgeTolerance))
                    return "the sketch profile leaves the selected support face region";
            }
            for (int i = 0; i < chain.Count - 1; i++)
            {
                double mx = 0.5 * (chain[i][0] + chain[i + 1][0]);
                double my = 0.5 * (chain[i][1] + chain[i + 1][1]);
                if (!PointOnOrInsideLoops2D(mx, my, outerLoops, edgeTolerance))
                    return "the sketch profile leaves the selected support face region";
            }
        }
        foreach (double[] witness in interiorWitnesses)
        {
            if (!PointOnOrInsideLoops2D(witness[0], witness[1], outerLoops, edgeTolerance))
                return "a closed sketch profile lies outside the support face outer boundary";
        }
        return null;
    }

    internal static void TryReadStringAttributeRaw(NXObject target, string title, out bool present, out string rawValue)
    {
        if (target == null || String.IsNullOrEmpty(title))
        {
            present = false;
            rawValue = null;
            return;
        }
        try
        {
            if (target.HasUserAttribute(title, NXObject.AttributeType.String, 0))
            {
                present = true;
                rawValue = target.GetUserAttributeAsString(title, NXObject.AttributeType.String, 0);
                return;
            }
            if (target.HasUserAttribute(title, NXObject.AttributeType.String, -1))
            {
                present = true;
                rawValue = target.GetUserAttributeAsString(title, NXObject.AttributeType.String, -1);
                return;
            }
            present = false;
            rawValue = null;
        }
        catch (M2ModelException) { throw; }
        catch (Exception ex)
        {
            throw new M2ModelException("MODEL_READ_FAILED",
                "failed to read user attribute " + title + " (" + ex.GetType().Name + ")");
        }
    }

    internal static void TryReadM4CutAttributeRaw(Feature feature, out bool present, out string rawValue)
    {
        TryReadStringAttributeRaw(feature, M4CutFeatureAttribute, out present, out rawValue);
    }

    internal static string ReadStringAttribute(NXObject target, string title)
    {
        bool present;
        string rawValue;
        TryReadStringAttributeRaw(target, title, out present, out rawValue);
        return present ? rawValue : null;
    }

    internal static bool TryReadM4SelectorMetadata(NXObject target, out string selectorText,
        out string selectorBody, out string domainText, out string boundaryMethodText)
    {
        bool hasSelector, hasBody, hasDomain, hasBoundary;
        TryReadStringAttributeRaw(target, M4SelectorAttribute, out hasSelector, out selectorText);
        TryReadStringAttributeRaw(target, M4BodyAttribute, out hasBody, out selectorBody);
        TryReadStringAttributeRaw(target, M4DomainAttribute, out hasDomain, out domainText);
        TryReadStringAttributeRaw(target, M4BoundaryMethodAttribute, out hasBoundary, out boundaryMethodText);
        return hasSelector || hasBody || hasDomain || hasBoundary;
    }

    internal static bool HasCompleteM4SelectorMetadata(
        string selectorText,
        string selectorBody,
        string domainText,
        string boundaryMethodText)
    {
        return !String.IsNullOrWhiteSpace(selectorText) &&
            !String.IsNullOrWhiteSpace(selectorBody) &&
            !String.IsNullOrWhiteSpace(domainText) &&
            !String.IsNullOrWhiteSpace(boundaryMethodText);
    }

    internal static Dictionary<string, object> BuildIncompleteM4Association(
        string sketchId,
        string selectorText,
        string selectorBody,
        string domainText,
        string boundaryMethodText)
    {
        Dictionary<string, object> assoc = new Dictionary<string, object>(StringComparer.Ordinal);
        assoc.Add("support_kind", "FACE_SELECTOR");
        assoc.Add("native", false);
        assoc.Add("geometry_kind", "Face");
        assoc.Add("reason", "INCOMPLETE_M4_METADATA");
        assoc.Add("sketch_id", sketchId);
        assoc.Add("support_face_tag", null);
        assoc.Add("selector_present", !String.IsNullOrWhiteSpace(selectorText));
        assoc.Add("body_id_present", !String.IsNullOrWhiteSpace(selectorBody));
        assoc.Add("in_domain_present", !String.IsNullOrWhiteSpace(domainText));
        assoc.Add("boundary_method_present", !String.IsNullOrWhiteSpace(boundaryMethodText));
        assoc.Add("selector", String.IsNullOrWhiteSpace(selectorText) ? null : selectorText);
        assoc.Add("body_id", String.IsNullOrWhiteSpace(selectorBody) ? null : selectorBody);
        assoc.Add("support_body_id", String.IsNullOrWhiteSpace(selectorBody) ? null : selectorBody);
        assoc.Add("domain_method", String.IsNullOrWhiteSpace(boundaryMethodText) ? null : boundaryMethodText);
        assoc.Add("selector_unique", false);
        assoc.Add("current_face_matches", false);
        assoc.Add("in_face_domain", false);
        return assoc;
    }

    internal static void PersistSelectorSupportMetadata(Sketch sketch, string selector, string bodyId, bool domainValidated)
    {
        if (sketch == null || sketch.Feature == null)
            throw new M2ModelException("M4_FACE_ASSOCIATION_INVALID", "on-face Sketch has no feature for persisted support metadata");
        NXObject target = sketch.Feature;
        target.SetUserAttribute(M4SelectorAttribute, 0, selector, Update.Option.Now);
        target.SetUserAttribute(M4BodyAttribute, 0, bodyId, Update.Option.Now);
        target.SetUserAttribute(M4DomainAttribute, 0, domainValidated ? "true" : "false", Update.Option.Now);
        target.SetUserAttribute(M4BoundaryMethodAttribute, 0,
            "general-planar-chord-0.001mm-clearance-0mm-v2", Update.Option.Now);
    }

    internal static List<string> ReadM4CutFeatureIds(Sketch sketch)
    {
        List<string> ids = new List<string>();
        string text = ReadStringAttribute(sketch == null ? null : sketch.Feature, M4CutFeatureAttribute);
        if (String.IsNullOrWhiteSpace(text)) return ids;
        foreach (string value in text.Split(new char[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
            if (!ids.Contains(value)) ids.Add(value);
        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    internal static void PersistM4CutFeatureIds(Sketch sketch, List<string> featureIds)
    {
        if (sketch == null || sketch.Feature == null) return;
        List<string> ids = featureIds == null ? new List<string>() : new List<string>(featureIds);
        ids.Sort(StringComparer.Ordinal);
        sketch.Feature.SetUserAttribute(M4CutFeatureAttribute, 0, String.Join("|", ids.ToArray()), Update.Option.Now);
    }

    internal static HashSet<string> ResolveOwnedCutFeatureTags(Part work, Sketch sketch, List<string> featureIds)
    {
        return ResolveOwnedCutFeatureTags(work, sketch, featureIds, null, "M3_ANALYSIS_STATE_UNKNOWN");
    }

    internal static HashSet<string> ResolveOwnedCutFeatureTags(Part work, Sketch sketch, List<string> featureIds,
        Body supportBody, string cleanupErrorCode)
    {
        HashSet<string> tags = new HashSet<string>(StringComparer.Ordinal);
        if (work == null || sketch == null || sketch.Feature == null || featureIds == null || featureIds.Count == 0)
            return tags;
        string unknownCode = String.IsNullOrEmpty(cleanupErrorCode) ? "M3_ANALYSIS_STATE_UNKNOWN" : cleanupErrorCode;

        Body targetSupportBody = supportBody;
        if (targetSupportBody == null)
        {
            string bodyId = ReadStringAttribute(sketch.Feature, M4BodyAttribute);
            if (String.IsNullOrWhiteSpace(bodyId)) return tags;
            Body[] allBodies = work.Bodies.ToArray();
            if (allBodies == null) return tags;
            int bodyMatches = 0;
            foreach (Body candidate in allBodies)
            {
                if (candidate != null && String.Equals(candidate.JournalIdentifier, bodyId, StringComparison.Ordinal))
                {
                    targetSupportBody = candidate;
                    bodyMatches++;
                }
            }
            if (bodyMatches != 1 || targetSupportBody == null) return tags;
        }
        string supportBodyId = targetSupportBody.JournalIdentifier;
        if (String.IsNullOrEmpty(supportBodyId)) return tags;

        HashSet<string> requested = new HashSet<string>(featureIds, StringComparer.Ordinal);
        Feature[] features = work.Features.GetFeatures();
        if (features == null) return tags;
        Tag sketchFeatureTag = sketch.Feature.Tag;
        foreach (Feature feature in features)
        {
            if (feature == null)
                continue;
            string featureType = feature.FeatureType ?? String.Empty;
            bool isExtrude = String.Equals(featureType, "EXTRUDE", StringComparison.Ordinal);
            bool isRevolve = String.Equals(featureType, "SWP104", StringComparison.Ordinal) ||
                String.Equals(featureType, "REVOLVE", StringComparison.Ordinal) ||
                (feature is Revolve);
            if (!isExtrude && !isRevolve)
                continue;
            string journalId = feature.JournalIdentifier;
            if (String.IsNullOrEmpty(journalId) || !requested.Contains(journalId))
                continue;
            Feature[] parents = feature.GetParents();
            if (parents == null) continue;
            bool isChildOfSketch = false;
            foreach (Feature parent in parents)
            {
                if (parent != null && parent.Tag.Equals(sketchFeatureTag))
                {
                    isChildOfSketch = true;
                    break;
                }
            }
            if (!isChildOfSketch)
                continue;
            if (IsLiveSubtractTargetingSupportBody(work, feature, isExtrude, targetSupportBody, supportBodyId, unknownCode))
                tags.Add(feature.Tag.ToString());
        }
        return tags;
    }

    private static bool IsLiveSubtractTargetingSupportBody(Part work, Feature feature,
        bool isExtrude, Body supportBody, string supportBodyId, string cleanupErrorCode)
    {
        string unknownCode = String.IsNullOrEmpty(cleanupErrorCode) ? "M3_ANALYSIS_STATE_UNKNOWN" : cleanupErrorCode;
        return ReadWithUndoMark(work, unknownCode, delegate
        {
            if (isExtrude)
            {
                ExtrudeBuilder builder = null;
                Exception readError = null;
                try
                {
                    builder = work.Features.CreateExtrudeBuilder(feature);
                    if (builder == null || builder.BooleanOperation == null ||
                        builder.BooleanOperation.Type != NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Subtract)
                        return false;
                    return BooleanTargetsBody(builder.BooleanOperation.GetTargetBodies(), supportBody, supportBodyId);
                }
                catch (Exception ex)
                {
                    readError = ex;
                    throw;
                }
                finally
                {
                    if (builder != null)
                    {
                        try { builder.Destroy(); }
                        catch (Exception cleanupEx)
                        {
                            throw NativeCleanupUnknownException(unknownCode,
                                "ExtrudeBuilder.Destroy()", cleanupEx, readError);
                        }
                    }
                }
            }
            else
            {
                RevolveBuilder builder = null;
                Exception readError = null;
                try
                {
                    builder = work.Features.CreateRevolveBuilder(feature);
                    if (builder == null || builder.BooleanOperation == null ||
                        builder.BooleanOperation.Type != NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Subtract)
                        return false;
                    return BooleanTargetsBody(builder.BooleanOperation.GetTargetBodies(), supportBody, supportBodyId);
                }
                catch (Exception ex)
                {
                    readError = ex;
                    throw;
                }
                finally
                {
                    if (builder != null)
                    {
                        try { builder.Destroy(); }
                        catch (Exception cleanupEx)
                        {
                            throw NativeCleanupUnknownException(unknownCode,
                                "RevolveBuilder.Destroy()", cleanupEx, readError);
                        }
                    }
                }
            }
        });
    }

    private static bool BooleanTargetsBody(Body[] targets, Body supportBody, string supportBodyId)
    {
        if (targets == null || targets.Length == 0 || supportBody == null) return false;
        foreach (Body target in targets)
        {
            if (target != null && target.Tag.Equals(supportBody.Tag) &&
                String.Equals(target.JournalIdentifier, supportBodyId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static Ug11PlaneReadback ReadSketchSupportPlane(Part work, Sketch sketch, Plane knownPlane, string cleanupErrorCode)
    {
        if (knownPlane != null)
        {
            NXObject[] geom = knownPlane.GetGeometry();
            return new Ug11PlaneReadback
            {
                Exists = true,
                Method = knownPlane.Method,
                MethodText = knownPlane.Method.ToString(),
                JournalId = knownPlane.JournalIdentifier,
                Origin = knownPlane.Origin,
                Normal = knownPlane.Normal,
                Geometry = geom ?? new NXObject[0]
            };
        }

        NXObject direct = null;
        try { direct = (object)sketch.AttachPlane as NXObject; }
        catch { direct = null; }
        if (direct != null)
        {
            Plane[] workPlanes = work.Planes.ToArray();
            if (workPlanes != null)
            {
                foreach (Plane candidate in workPlanes)
                {
                    if (candidate != null && candidate.Tag.Equals(direct.Tag))
                    {
                        NXObject[] geom = candidate.GetGeometry();
                        return new Ug11PlaneReadback
                        {
                            Exists = true,
                            Method = candidate.Method,
                            MethodText = candidate.Method.ToString(),
                            JournalId = candidate.JournalIdentifier,
                            Origin = candidate.Origin,
                            Normal = candidate.Normal,
                            Geometry = geom ?? new NXObject[0]
                        };
                    }
                }
            }
        }

        Session session = Session.GetSession();
        if (session.ActiveSketch != null && session.ActiveSketch.Tag == sketch.Tag)
        {
            SketchInPlaceBuilder activeSb = null;
            Exception readError = null;
            try
            {
                activeSb = work.Sketches.CreateSketchInPlaceBuilder2(sketch);
                Plane p = activeSb == null ? null : activeSb.PlaneReference;
                if (p == null) return new Ug11PlaneReadback { Exists = false };
                NXObject[] geom = p.GetGeometry();
                return new Ug11PlaneReadback
                {
                    Exists = true,
                    Method = p.Method,
                    MethodText = p.Method.ToString(),
                    JournalId = p.JournalIdentifier,
                    Origin = p.Origin,
                    Normal = p.Normal,
                    Geometry = geom ?? new NXObject[0]
                };
            }
            catch (Exception ex)
            {
                readError = ex;
                throw;
            }
            finally
            {
                if (activeSb != null)
                {
                    try { activeSb.Destroy(); }
                    catch (Exception cleanupEx)
                    {
                        throw NativeCleanupUnknownException(cleanupErrorCode,
                            "SketchInPlaceBuilder.Destroy()", cleanupEx, readError);
                    }
                }
            }
        }

        return ReadWithUndoMark(work, cleanupErrorCode, delegate
        {
            SketchInPlaceBuilder sb = null;
            Exception readError = null;
            try
            {
                sb = work.Sketches.CreateSketchInPlaceBuilder2(sketch);
                Plane p = sb == null ? null : sb.PlaneReference;
                if (p == null) return new Ug11PlaneReadback { Exists = false };
                NXObject[] geom = p.GetGeometry();
                return new Ug11PlaneReadback
                {
                    Exists = true,
                    Method = p.Method,
                    MethodText = p.Method.ToString(),
                    JournalId = p.JournalIdentifier,
                    Origin = p.Origin,
                    Normal = p.Normal,
                    Geometry = geom ?? new NXObject[0]
                };
            }
            catch (Exception ex)
            {
                readError = ex;
                throw;
            }
            finally
            {
                if (sb != null)
                {
                    try { sb.Destroy(); }
                    catch (Exception cleanupEx)
                    {
                        throw NativeCleanupUnknownException(cleanupErrorCode,
                            "SketchInPlaceBuilder.Destroy()", cleanupEx, readError);
                    }
                }
            }
        });
    }

    internal static List<string> AncestorFeatureIds(Feature feature)
    {
        List<string> ids = new List<string>();
        if (feature == null) return ids;
        Queue<Feature> pending = new Queue<Feature>();
        Feature[] directParents = feature.GetParents();
        if (directParents != null)
            foreach (Feature parent in directParents)
                if (parent != null) pending.Enqueue(parent);
        while (pending.Count != 0)
        {
            Feature current = pending.Dequeue();
            string id = RequiredJournalId(current, "ancestor feature");
            if (ids.Contains(id)) continue;
            ids.Add(id);
            Feature[] nextParents = current.GetParents();
            if (nextParents != null)
                foreach (Feature ancestor in nextParents)
                    if (ancestor != null) pending.Enqueue(ancestor);
        }
        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    internal static bool TryReadNativeSketchSupport(Part work, Sketch sketch, Plane knownPlane,
        string cleanupErrorCode, out Dictionary<string, object> association, out Dictionary<string, object> frame)
    {
        association = null;
        frame = null;
        if (work == null || sketch == null) return false;
        Ug11PlaneReadback plane = ReadSketchSupportPlane(work, sketch, knownPlane, cleanupErrorCode);
        if (!plane.Exists) return false;

        Feature[] parents = sketch.Feature == null ? new Feature[0] : sketch.Feature.GetParents();
        if (parents == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Sketch feature parents returned null");
        List<string> parentIds = new List<string>();
        DatumPlane datum = null;
        Feature datumFeature = null;
        Face face = null;
        foreach (Feature parent in parents)
        {
            if (parent == null) continue;
            parentIds.Add(RequiredJournalId(parent, "sketch parent feature"));
            DatumPlane parentDatum = TryGetDatumPlane(parent);
            if (parentDatum != null)
            {
                datum = parentDatum;
                datumFeature = parent;
            }
            DatumCsys internalCsys = parent as DatumCsys;
            if (internalCsys != null)
            {
                Feature[] csysParents = internalCsys.GetParents();
                if (csysParents != null)
                {
                    foreach (Feature csysParent in csysParents)
                    {
                        DatumPlane csysDatum = TryGetDatumPlane(csysParent);
                        if (csysDatum != null)
                        {
                            datum = csysDatum;
                            datumFeature = csysParent;
                        }
                    }
                }
            }
        }
        NXObject[] geometry = plane.Geometry ?? new NXObject[0];
        foreach (NXObject item in geometry)
        {
            Face candidateFace = item as Face;
            if (candidateFace != null) face = candidateFace;
            DatumPlane candidateDatum = item as DatumPlane;
            if (candidateDatum != null)
            {
                Feature ownerFeature = candidateDatum.Feature;
                if (!(ownerFeature is DatumCsys) || !ownerFeature.IsInternal)
                {
                    datum = candidateDatum;
                    datumFeature = ownerFeature;
                }
            }
            Feature candidateFeature = item as Feature;
            if (candidateFeature != null)
            {
                DatumPlane featureDatum = TryGetDatumPlane(candidateFeature);
                if (featureDatum != null)
                {
                    datum = featureDatum;
                    datumFeature = candidateFeature;
                }
            }
        }
        if (face != null && datum != null)
            throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "sketch support plane resolves to both a Face and DatumPlane");

        frame = SketchFrameRecord(sketch);
        association = new Dictionary<string, object>(StringComparer.Ordinal);
        association.Add("plane_method", plane.MethodText);
        association.Add("plane_journal_id", plane.JournalId);
        association.Add("plane_origin_mm", PointList(plane.Origin));
        association.Add("plane_normal_world", VectorList(plane.Normal.X, plane.Normal.Y, plane.Normal.Z));
        association.Add("plane_geometry_count", geometry.Length);
        association.Add("parent_feature_ids", ObjectStrings(parentIds));
        List<string> ancestorIds = sketch.Feature == null ? new List<string>() : AncestorFeatureIds(sketch.Feature);
        association.Add("ancestor_feature_ids", ObjectStrings(ancestorIds));
        association.Add("support_frame", frame);

        if (face != null)
        {
            Body body = face.GetBody();
            if (body == null)
                throw new M2ModelException("MODEL_READ_FAILED", "sketch support face has no owning Body");
            int ufFaceType;
            double[] facePt = new double[3];
            double[] faceDir = new double[3];
            double[] faceBox = new double[6];
            double faceRadius, faceRadiusData;
            int faceNormDir;
            UFSession.GetUFSession().Modl.AskFaceData(face.Tag, out ufFaceType, facePt, faceDir,
                faceBox, out faceRadius, out faceRadiusData, out faceNormDir);
            double dirLen = Length3(faceDir);
            double dot = dirLen <= 1e-12 ? 0.0 :
                Dot3(new double[] { faceDir[0] / dirLen, faceDir[1] / dirLen, faceDir[2] / dirLen },
                    new double[] { plane.Normal.X, plane.Normal.Y, plane.Normal.Z });
            bool nativeFace = plane.Method == PlaneTypes.MethodType.Coincident &&
                geometry.Length == 1 && ufFaceType == UFConstants.UF_MODL_PLANAR_FACE && dot >= FaceNormalDotTolerance;
            association.Add("support_kind", "FACE");
            association.Add("support_face_id", RequiredJournalId(face, "sketch support face"));
            association.Add("support_face_tag", face.Tag.ToString());
            association.Add("support_body_id", RequiredJournalId(body, "sketch support body"));
            association.Add("native", nativeFace);
            return true;
        }
        if (datum != null && datumFeature != null)
        {
            string datumFeatureId = RequiredJournalId(datumFeature, "sketch support DatumPlane feature");
            string datumId = FormatDatumPlaneReferenceId(datum, datumFeature);
            bool parentMatches = ancestorIds.Contains(datumFeatureId);
            association.Add("support_kind", "DATUM_PLANE");
            association.Add("datum_plane_id", datumId);
            association.Add("native_feature_parent", parentMatches);
            DatumCsys csysSupport = datumFeature as DatumCsys;
            if (csysSupport != null)
            {
                association.Add("datum_csys_id", datumFeatureId);
                association.Add("datum_plane_journal_id", SafeObjectId(datum));
                string alias = TryGetDatumCsysPlaneAlias(csysSupport, datum);
                if (alias != null) association.Add("datum_plane_alias", alias);
                Point3d dOrigin = datum.Origin;
                Vector3d dNormal = datum.Normal;
                Dictionary<string, object> csysPlaneRecord = new Dictionary<string, object>(StringComparer.Ordinal);
                csysPlaneRecord.Add("id", datumId);
                csysPlaneRecord.Add("feature_type", datumFeature.FeatureType);
                csysPlaneRecord.Add("origin", PointList(dOrigin));
                csysPlaneRecord.Add("normal", VectorList(dNormal.X, dNormal.Y, dNormal.Z));
                csysPlaneRecord.Add("native", true);
                csysPlaneRecord.Add("mode", "datum_csys_plane");
                association.Add("datum_plane", csysPlaneRecord);
            }
            else
            {
                try
                {
                    association.Add("datum_plane", BuildDatumPlaneDefinitionRecord(work, datum, datumFeature, cleanupErrorCode));
                }
                catch (Exception ex)
                {
                    if (IsUnknownClassError(ex, cleanupErrorCode) ||
                        IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN"))
                        throw;
                    Point3d dOrigin = datum.Origin;
                    Vector3d dNormal = datum.Normal;
                    Dictionary<string, object> fallbackDatumRecord = new Dictionary<string, object>(StringComparer.Ordinal);
                    fallbackDatumRecord.Add("id", datumId);
                    fallbackDatumRecord.Add("feature_type", datumFeature.FeatureType);
                    fallbackDatumRecord.Add("origin", PointList(dOrigin));
                    fallbackDatumRecord.Add("normal", VectorList(dNormal.X, dNormal.Y, dNormal.Z));
                    fallbackDatumRecord.Add("native", true);
                    fallbackDatumRecord.Add("mode", "unsupported_native_definition");
                    association.Add("datum_plane", fallbackDatumRecord);
                }
            }
            association.Add("native", parentMatches);
            return true;
        }
        if (geometry.Length == 0)
        {
            association.Add("support_kind", "WORLD_FRAME");
            association.Add("native", true);
            return true;
        }
        association.Add("support_kind", "UNKNOWN");
        association.Add("native", false);
        return true;
    }

    internal static List<object> BuildSketches(Part work, string cleanupErrorCode)
    {
        Sketch[] sketches = work.Sketches.ToArray();
        if (sketches == null) throw new M2ModelException("MODEL_READ_FAILED", "Sketches.ToArray returned null");
        List<Dictionary<string, object>> records = new List<Dictionary<string, object>>();
        string units = work.PartUnits.ToString();
        foreach (Sketch sketch in sketches)
        {
            if (sketch == null || String.IsNullOrEmpty(sketch.JournalIdentifier))
                throw new M2ModelException("MODEL_READ_FAILED", "sketch has no native identity");
            records.Add(BuildSketchDetail(work, sketch, units, null, cleanupErrorCode));
        }
        records.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
        {
            return String.CompareOrdinal((string)a["journal_id"], (string)b["journal_id"]);
        });
        List<object> output = new List<object>(records.Count);
        for (int i = 0; i < records.Count; i++) output.Add(records[i]);
        return output;
    }

    internal static Dictionary<string, object> BuildSketchDetail(Part work, Sketch sketch, string units,
        Plane knownPlane, string cleanupErrorCode)
    {
        string id = RequiredJournalId(sketch, "sketch");
        int dof;
        Sketch.Status status = sketch.GetStatus(out dof);
        Point3d origin = sketch.Origin;
        Matrix3x3 axes = sketch.Orientation.Element;
        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Sketch.GetAllGeometry returned null for " + id);

        Feature[] sketchParents = sketch.Feature == null ? new Feature[0] : sketch.Feature.GetParents();
        if (sketchParents == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Sketch feature parents returned null for " + id);
        List<string> parentIds = new List<string>();
        foreach (Feature parent in sketchParents)
            if (parent != null) parentIds.Add(RequiredJournalId(parent, "sketch parent feature"));
        parentIds.Sort(StringComparer.Ordinal);

        bool hasNativeFeature = sketch.Feature != null && !sketch.Feature.IsOccurrence &&
            sketch.Feature.OwningPart != null && sketch.Feature.OwningPart.Tag == work.Tag;

        Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal);
        item.Add("journal_id", id);
        item.Add("feature_journal_id", sketch.Feature == null ? null : RequiredJournalId(sketch.Feature, "sketch feature"));
        NxFeatureNameHelper.AddNameIfPresent(item, sketch.Feature != null ? sketch.Feature.Name : null);
        item.Add("status", status.ToString());
        item.Add("degrees_of_freedom", dof.ToString(CultureInfo.InvariantCulture));
        item.Add("units", units);
        item.Add("origin", PointList(origin));
        item.Add("normal", VectorList(axes.Zx, axes.Zy, axes.Zz));
        item.Add("x_axis", VectorList(axes.Xx, axes.Xy, axes.Xz));
        item.Add("y_axis", VectorList(axes.Yx, axes.Yy, axes.Yz));
        item.Add("parent_feature_ids", ObjectStrings(parentIds));
        item.Add("geometry", BuildSketchGeometry(sketch, geometry, units));
        item.Add("constraints", BuildSketchConstraints(sketch));
        item.Add("constraint_inventory_scope", "dimensional_and_geometric");
        item.Add("history_support", new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", hasNativeFeature ? "NATIVE_FEATURE_HISTORY" : "APPEND_ONLY_NO_NATIVE_FEATURE" },
            { "reason", hasNativeFeature
                ? "This Sketch has an NX feature; only a verified Driving dimension with a supported M2 geometry signature is editable."
                : "This Sketch has no native feature history in the Work Part and is not editable." }
        });
        item.Add("history_feature_available", hasNativeFeature);

        Dictionary<string, object> supportAssociation;
        Dictionary<string, object> supportFrame;
        string selectorText, selectorBody, domainText, boundaryMethodText;
        bool anyM4Metadata = TryReadM4SelectorMetadata(sketch.Feature, out selectorText,
            out selectorBody, out domainText, out boundaryMethodText);
        if (anyM4Metadata && HasCompleteM4SelectorMetadata(selectorText, selectorBody, domainText, boundaryMethodText))
        {
            if (TryReadNativeSketchSupport(work, sketch, knownPlane, cleanupErrorCode, out supportAssociation, out supportFrame))
            {
                bool selectorUnique = false;
                bool currentFaceMatches = false;
                bool inDomain = false;
                Ug11ResolvedFace selectedFace = null;
                string selectionError = null;
                List<string> ownCutFeatures = ReadM4CutFeatureIds(sketch);
                try
                {
                    selectedFace = M2OpenModelAdapter.ResolveUg11SelectorUniqueFace(work, selectorText, selectorBody, ownCutFeatures, sketch, cleanupErrorCode);
                    selectorUnique = true;
                    object rawFaceTag;
                    string supportFaceTag = supportAssociation.TryGetValue("support_face_tag", out rawFaceTag)
                        ? Convert.ToString(rawFaceTag, CultureInfo.InvariantCulture) : null;
                    currentFaceMatches = String.Equals(selectedFace.FaceTag, supportFaceTag, StringComparison.Ordinal);
                }
                catch (M2ModelException ex)
                {
                    if (IsUnknownClassError(ex, cleanupErrorCode)) throw;
                    selectionError = ex.Code + ": " + ex.Message;
                }
                Dictionary<string, object> domainEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
                if (selectedFace != null)
                    inDomain = ValidateLiveSketchInsideFace(sketch, selectedFace, out domainEvidence);
                bool nativeFace = supportAssociation.ContainsKey("native") &&
                    supportAssociation["native"] is bool && (bool)supportAssociation["native"] &&
                    String.Equals(Convert.ToString(supportAssociation["support_kind"], CultureInfo.InvariantCulture), "FACE", StringComparison.Ordinal);
                Dictionary<string, object> m4Assoc = new Dictionary<string, object>(StringComparer.Ordinal);
                m4Assoc.Add("support_kind", "FACE_SELECTOR");
                m4Assoc.Add("native", nativeFace);
                m4Assoc.Add("geometry_kind", "Face");
                m4Assoc.Add("plane_method", supportAssociation.ContainsKey("plane_method") ? supportAssociation["plane_method"] : null);
                m4Assoc.Add("support_face_id", supportAssociation.ContainsKey("support_face_id") ? supportAssociation["support_face_id"] : null);
                m4Assoc.Add("support_face_tag", supportAssociation.ContainsKey("support_face_tag") ? supportAssociation["support_face_tag"] : null);
                m4Assoc.Add("support_body_id", selectorBody);
                m4Assoc.Add("body_id", selectorBody);
                m4Assoc.Add("selector", selectorText);
                m4Assoc.Add("selector_unique", selectorUnique);
                m4Assoc.Add("current_face_matches", currentFaceMatches);
                m4Assoc.Add("in_face_domain", String.Equals(domainText, "true", StringComparison.OrdinalIgnoreCase) && inDomain);
                m4Assoc.Add("own_cut_feature_journal_ids", ObjectStrings(ownCutFeatures));
                m4Assoc.Add("profile_domain_readback", domainEvidence);
                m4Assoc.Add("domain_method", boundaryMethodText);
                m4Assoc.Add("selection_error", selectionError);
                m4Assoc.Add("ancestor_feature_ids", supportAssociation["ancestor_feature_ids"]);
                m4Assoc.Add("parent_feature_ids", supportAssociation["parent_feature_ids"]);
                m4Assoc.Add("native_readback", supportAssociation);
                item.Add("support_association", m4Assoc);
                item.Add("support_frame", supportFrame);
            }
        }
        else if (anyM4Metadata)
        {
            Dictionary<string, object> incompleteAssoc = BuildIncompleteM4Association(
                id, selectorText, selectorBody, domainText, boundaryMethodText);
            if (TryReadNativeSketchSupport(work, sketch, knownPlane, cleanupErrorCode, out supportAssociation, out supportFrame))
            {
                incompleteAssoc["native_readback"] = supportAssociation;
                item.Add("support_frame", supportFrame);
            }
            item.Add("support_association", incompleteAssoc);
        }
        else if (TryReadNativeSketchSupport(work, sketch, knownPlane, cleanupErrorCode, out supportAssociation, out supportFrame))
        {
            item.Add("support_association", supportAssociation);
            item.Add("support_frame", supportFrame);
        }
        item.Add("support", new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", "SUPPORTED_METADATA" },
            { "reason", "Sketch frame, degrees of freedom, geometry identities and enumerated constraints were read." }
        });
        return item;
    }

    internal static List<object> BuildSpatialCurves(Part part, bool includeTag)
    {
        const string persistentId = "NX_SKETCH_MCP_V3_PROFILE_CURVE";
        var sketchTags = new HashSet<Tag>();
        foreach (Sketch sketch in part.Sketches.ToArray())
        {
            NXObject[] members = sketch.GetAllGeometry();
            if (members == null) throw new M2ModelException("MODEL_READ_FAILED", "sketch membership unavailable");
            foreach (NXObject member in members)
                if (member != null) sketchTags.Add(member.Tag);
        }

        var rows = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (Curve curve in part.Curves.ToArray())
        {
            if (curve == null) continue;
            // P5 owns both the guide splines and the section curves, even in read-only builds.
            if (sketchTags.Contains(curve.Tag) ||
                curve.HasUserAttribute("M7_NATIVE_THREAD_KEY", NXObject.AttributeType.String, -1) ||
                curve.HasUserAttribute("M7_NATIVE_GROOVE_KEY", NXObject.AttributeType.String, -1)) continue;
            var row = (Dictionary<string, object>)BuildSketchGeometry(null, new NXObject[] { curve }, "mm")[0];
            string id = (string)row["journal_id"];
            if (rows.ContainsKey(id))
                throw new M2ModelException("MODEL_READ_FAILED", "spatial curve JournalIdentifier is ambiguous");
            row["native_type"] = curve.GetType().Name;
            NxFeatureNameHelper.AddNameIfPresent(row, curve.Name);
            if (curve.HasUserAttribute(persistentId, NXObject.AttributeType.String, 0))
                row["v3_persistent_id"] = curve.GetStringUserAttribute(persistentId, 0);
            if (includeTag) row["tag"] = curve.Tag.ToString();
            rows.Add(id, row);
        }
        return new List<object>(rows.Values);
    }

    internal static List<object> BuildSketchGeometry(Sketch sketch, NXObject[] geometry, string units)
    {
        UFSession uf = sketch == null ? null : UFSession.GetUFSession();
        if (sketch != null && uf == null)
            throw new M2ModelException("MODEL_READ_FAILED", "UF session is unavailable during geometry inspection");
        List<Dictionary<string, object>> records = new List<Dictionary<string, object>>();
        foreach (NXObject obj in geometry)
        {
            if (obj == null) continue;
            string id = SafeObjectId(obj);
            string typeName = obj.GetType().Name;
            Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal);
            item.Add("journal_id", id);
            item.Add("object_type", typeName);
            item.Add("type", typeName);
            item.Add("units", units);
            Curve sketchCurve = obj as Curve;
            if (sketchCurve != null && sketch != null)
            {
                try
                {
                    UFSket.ReferenceStatus refStatus;
                    uf.Sket.AskReferenceStatus(sketch.Tag, sketchCurve.Tag, out refStatus);
                    item.Add("reference_status", refStatus.ToString());
                    item.Add("reference_status_value", Convert.ToInt32(refStatus, CultureInfo.InvariantCulture));
                    item.Add("reference_curve_solver_semantics",
                        refStatus == UFSket.ReferenceStatus.Reference
                            ? "reference_curve_can_still_participate_in_constraints"
                            : refStatus == UFSket.ReferenceStatus.Active
                                ? "active_sketch_curve"
                                : "native_status_not_classified");
                }
                catch
                {
                    item.Add("reference_status", "UNKNOWN");
                    item.Add("reference_status_value", -1);
                    item.Add("reference_curve_solver_semantics", "reference_status_unavailable");
                }
            }

            Line line = obj as Line;
            if (line != null)
            {
                Point3d start = line.StartPoint;
                Point3d end = line.EndPoint;
                item.Add("detail_status", "SUPPORTED");
                item.Add("kind", "LINE");
                item.Add("start", PointList(start));
                item.Add("end", PointList(end));
                item.Add("start_xyz_mm", PointList(start));
                item.Add("end_xyz_mm", PointList(end));
            }
            else if (obj is Arc)
            {
                Arc arc = (Arc)obj;
                Point3d arcCenter;
                Vector3d arcX;
                Vector3d arcY;
                arc.GetOrientation(out arcCenter, out arcX, out arcY);
                Vector3d arcNormal = Cross(arcX, arcY);
                item.Add("detail_status", "SUPPORTED");
                item.Add("kind", "ARC");
                item.Add("center", PointList(arcCenter));
                item.Add("radius_mm", CleanZero(arc.Radius));
                item.Add("start_angle_rad", CleanZero(arc.StartAngle));
                item.Add("end_angle_rad", CleanZero(arc.EndAngle));
                item.Add("start", PointList(ConicPoint(arcCenter, arcX, arcY, arc.Radius, arc.Radius, 0.0, arc.StartAngle)));
                item.Add("end", PointList(ConicPoint(arcCenter, arcX, arcY, arc.Radius, arc.Radius, 0.0, arc.EndAngle)));
                item.Add("normal", VectorList(arcNormal.X, arcNormal.Y, arcNormal.Z));
            }
            else if (obj is Ellipse)
            {
                Ellipse ellipse = (Ellipse)obj;
                try
                {
                    double major, minor, startAngle, endAngle, rotation;
                    Point3d center;
                    ellipse.GetParameters(out major, out minor, out startAngle, out endAngle, out rotation, out center);
                    double[] limits = NativeCurveParameterLimits(ellipse);
                    Point3d frameCenter;
                    Vector3d xAxis;
                    Vector3d yAxis;
                    ellipse.GetOrientation(out frameCenter, out xAxis, out yAxis);
                    Vector3d majorAxis = RotateInPlane(xAxis, yAxis, rotation);
                    Vector3d ellipseNormal = Cross(xAxis, yAxis);
                    double sweep = Math.Abs(limits[1] - limits[0]);
                    item.Add("detail_status", "SUPPORTED");
                    item.Add("kind", sweep >= 2.0 * Math.PI - 1e-8 ? "ELLIPSE" : "ELLIPTICAL_ARC");
                    item.Add("center", PointList(center));
                    item.Add("major_radius_mm", CleanZero(major));
                    item.Add("minor_radius_mm", CleanZero(minor));
                    item.Add("major_axis_direction", VectorList(majorAxis.X, majorAxis.Y, majorAxis.Z));
                    item.Add("rotation_rad", CleanZero(rotation));
                    item.Add("start_angle_rad", CleanZero(limits[0]));
                    item.Add("end_angle_rad", CleanZero(limits[1]));
                    item.Add("native_polar_start_angle_rad", CleanZero(startAngle));
                    item.Add("native_polar_end_angle_rad", CleanZero(endAngle));
                    item.Add("start", PointList(NativeCurvePoint(ellipse, limits[0])));
                    item.Add("end", PointList(NativeCurvePoint(ellipse, limits[1])));
                    item.Add("normal", VectorList(ellipseNormal.X, ellipseNormal.Y, ellipseNormal.Z));
                }
                catch
                {
                    item["detail_status"] = "UNSUPPORTED";
                    item["kind"] = "ELLIPSE";
                    item["reason"] = "Detailed parameters for Ellipse could not be evaluated.";
                }
            }
            else if (obj is Spline)
            {
                Spline spline = (Spline)obj;
                Dictionary<string, object> nurbs = null;
                try { nurbs = SplineDefinitionRecord(spline); }
                catch { nurbs = null; }
                if (nurbs != null)
                {
                    item.Add("detail_status", "SUPPORTED");
                    item.Add("kind", "SPLINE");
                    item.Add("nurbs_definition", nurbs);
                }
                else
                {
                    item.Add("detail_status", "UNSUPPORTED");
                    item.Add("kind", "SPLINE");
                    item.Add("reason", "Native spline NURBS definition could not be read.");
                }
                try
                {
                    int degree, periodic, count;
                    UFCurve.PtSlopeCrvatr[] interpolationPoints;
                    double[] parameters;
                    UFSession.GetUFSession().Curve.AskSplineThruPts(spline.Tag,
                        out degree, out periodic, out count, out interpolationPoints, out parameters);
                    if (interpolationPoints == null || parameters == null ||
                        interpolationPoints.Length != count || parameters.Length != count || count < 2)
                        throw new M2ModelException("MODEL_READ_FAILED", "spline interpolation definition is incomplete");
                    List<object> pointRecords = new List<object>();
                    List<object> evaluatedRecords = new List<object>();
                    bool fitPointsOnCurve = true;
                    for (int i = 0; i < interpolationPoints.Length; i++)
                    {
                        UFCurve.PtSlopeCrvatr fitPoint = interpolationPoints[i];
                        Point3d fitWorld = new Point3d(fitPoint.point[0], fitPoint.point[1], fitPoint.point[2]);
                        pointRecords.Add(PointList(fitWorld));
                        double[] evaluated = new double[3];
                        UFSession.GetUFSession().Curve.EvaluateCurve(spline.Tag, parameters[i], 0, evaluated);
                        Point3d evaluatedPoint = new Point3d(evaluated[0], evaluated[1], evaluated[2]);
                        evaluatedRecords.Add(PointList(evaluatedPoint));
                        if (!PointNearlyEqual(fitWorld, evaluatedPoint)) fitPointsOnCurve = false;
                    }
                    item.Add("interpolation_readback_status", "SUPPORTED");
                    item.Add("degree", degree);
                    item.Add("periodic", periodic);
                    item.Add("interpolation_point_count", count);
                    item.Add("interpolation_points", pointRecords);
                    item.Add("interpolation_parameters", NumberList(parameters));
                    item.Add("evaluated_interpolation_points", evaluatedRecords);
                    item.Add("interpolation_points_on_curve", fitPointsOnCurve);
                    item.Add("native_interpolation_conditions", SplineInterpolationConditionRecords(interpolationPoints));
                    item.Add("start", pointRecords[0]);
                    item.Add("end", pointRecords[pointRecords.Count - 1]);
                }
                catch
                {
                    item["interpolation_readback_status"] = "UNAVAILABLE";
                    try
                    {
                        double[] limits = NativeCurveParameterLimits(spline);
                        item["start"] = PointList(NativeCurvePoint(spline, limits[0]));
                        item["end"] = PointList(NativeCurvePoint(spline, limits[1]));
                    }
                    catch { }
                }
            }
            else if (obj is NXOpen.Point)
            {
                NXOpen.Point point = (NXOpen.Point)obj;
                item.Add("detail_status", "SUPPORTED");
                item.Add("kind", String.Equals(typeName, "SketchVirtualPoint", StringComparison.Ordinal) ? "SKETCH_VIRTUAL_POINT" : "POINT");
                item.Add("coordinates", PointList(point.Coordinates));
            }
            else
            {
                item.Add("detail_status", "UNSUPPORTED");
                item.Add("reason", "Detailed parameters for " + typeName + " are not implemented.");
            }
            records.Add(item);
        }
        records.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
        {
            return String.CompareOrdinal((string)a["journal_id"], (string)b["journal_id"]);
        });
        List<object> output = new List<object>(records.Count);
        for (int i = 0; i < records.Count; i++) output.Add(records[i]);
        return output;
    }

    internal static Point3d ConicPoint(Point3d center, Vector3d xAxis, Vector3d yAxis,
        double major, double minor, double rotation, double angle)
    {
        Vector3d u = RotateInPlane(xAxis, yAxis, rotation);
        Vector3d v = RotateInPlane(xAxis, yAxis, rotation + Math.PI / 2.0);
        double dx = major * Math.Cos(angle);
        double dy = minor * Math.Sin(angle);
        return new Point3d(
            center.X + u.X * dx + v.X * dy,
            center.Y + u.Y * dx + v.Y * dy,
            center.Z + u.Z * dx + v.Z * dy);
    }

    internal static Vector3d RotateInPlane(Vector3d xAxis, Vector3d yAxis, double angle)
    {
        double c = Math.Cos(angle);
        double s = Math.Sin(angle);
        return new Vector3d(
            xAxis.X * c + yAxis.X * s,
            xAxis.Y * c + yAxis.Y * s,
            xAxis.Z * c + yAxis.Z * s);
    }

    internal static double[] NativeCurveParameterLimits(Curve curve)
    {
        UFSession uf = UFSession.GetUFSession();
        IntPtr evaluator = IntPtr.Zero;
        Exception evalError = null;
        try
        {
            uf.Eval.Initialize2(curve.Tag, out evaluator);
            if (evaluator == IntPtr.Zero)
                throw new M2ModelException("MODEL_READ_FAILED", "UF curve evaluator unavailable");
            double[] limits = new double[2];
            uf.Eval.AskLimits(evaluator, limits);
            EnsureFinite(limits[0], "curve start parameter");
            EnsureFinite(limits[1], "curve end parameter");
            return limits;
        }
        catch (Exception ex)
        {
            evalError = ex;
            throw;
        }
        finally
        {
            if (evaluator != IntPtr.Zero)
            {
                try { uf.Eval.Free(evaluator); }
                catch (Exception cleanupEx)
                {
                    throw NativeCleanupUnknownException("M3_ANALYSIS_STATE_UNKNOWN",
                        "UF.Eval.Free(curve_limits)", cleanupEx, evalError);
                }
            }
        }
    }

    internal static Point3d NativeCurvePoint(Curve curve, double parameter)
    {
        UFSession uf = UFSession.GetUFSession();
        IntPtr evaluator = IntPtr.Zero;
        Exception evalError = null;
        try
        {
            uf.Eval.Initialize2(curve.Tag, out evaluator);
            if (evaluator == IntPtr.Zero)
                throw new M2ModelException("MODEL_READ_FAILED", "UF curve evaluator unavailable");
            double[] point = new double[3];
            uf.Eval.Evaluate(evaluator, 0, parameter, point, new double[0]);
            return new Point3d(point[0], point[1], point[2]);
        }
        catch (Exception ex)
        {
            evalError = ex;
            throw;
        }
        finally
        {
            if (evaluator != IntPtr.Zero)
            {
                try { uf.Eval.Free(evaluator); }
                catch (Exception cleanupEx)
                {
                    throw NativeCleanupUnknownException("M3_ANALYSIS_STATE_UNKNOWN",
                        "UF.Eval.Free(curve_point)", cleanupEx, evalError);
                }
            }
        }
    }

    internal static Dictionary<string, object> SplineDefinitionRecord(Spline spline)
    {
        if (spline == null) throw new M2ModelException("M3_SKETCH_READBACK_FAILED", "native spline object is unavailable");
        UFCurve.Spline native;
        UFSession.GetUFSession().Curve.AskSplineData(spline.Tag, out native);
        if (native.poles == null || native.knots == null || native.num_poles <= 0 || native.order <= 0)
            throw new M2ModelException("M3_SKETCH_READBACK_FAILED", "native spline definition is incomplete");
        List<object> poles = new List<object>();
        List<object> weights = new List<object>();
        for (int i = 0; i < native.poles.GetLength(0); i++)
        {
            List<object> pole = new List<object>();
            for (int j = 0; j < native.poles.GetLength(1); j++) pole.Add(NumberText(native.poles[i, j]));
            poles.Add(pole);
            if (native.poles.GetLength(1) > 3) weights.Add(NumberText(native.poles[i, 3]));
        }
        Dictionary<string, object> definition = new Dictionary<string, object>(StringComparer.Ordinal);
        definition.Add("degree", native.order - 1);
        definition.Add("order", native.order);
        definition.Add("pole_count", native.num_poles);
        definition.Add("rational", native.is_rational != 0);
        definition.Add("knots", NumberTextList(native.knots));
        definition.Add("poles", poles);
        definition.Add("weights", weights);
        definition.Add("start_parameter", CleanZero(native.start_param));
        definition.Add("end_parameter", CleanZero(native.end_param));
        return definition;
    }

    internal static List<object> SplineInterpolationConditionRecords(UFCurve.PtSlopeCrvatr[] points)
    {
        if (points == null) throw new M2ModelException("MODEL_READ_FAILED", "spline interpolation condition array is null");
        List<object> result = new List<object>();
        for (int i = 0; i < points.Length; i++)
        {
            UFCurve.PtSlopeCrvatr point = points[i];
            if (point.slope == null || point.slope.Length != 3 || point.crvatr == null || point.crvatr.Length != 3)
                throw new M2ModelException("MODEL_READ_FAILED", "spline interpolation condition vector is incomplete");
            result.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "point_index", i },
                { "slope_type", point.slope_type },
                { "slope", NumberTextList(point.slope) },
                { "crvatr_type", point.crvatr_type },
                { "crvatr", NumberTextList(point.crvatr) }
            });
        }
        return result;
    }

    internal static bool NativeSplineConditionsAreUnconstrained(UFCurve.PtSlopeCrvatr[] points)
    {
        if (points == null || points.Length < 4) return false;
        for (int i = 0; i < points.Length; i++)
        {
            UFCurve.PtSlopeCrvatr point = points[i];
            bool endpoint = i == 0 || i == points.Length - 1;
            bool slopeIsUnconstrained = point.slope_type == -1 || (endpoint && point.slope_type == 0);
            if (!slopeIsUnconstrained || point.crvatr_type != -1 ||
                point.slope == null || point.slope.Length != 3 || point.crvatr == null || point.crvatr.Length != 3)
                return false;
            for (int coordinate = 0; coordinate < 3; coordinate++)
                if (!IsFinite(point.slope[coordinate]) || !IsFinite(point.crvatr[coordinate]))
                    return false;
        }
        return true;
    }

    internal static string DimensionReference(Sketch.DimensionGeometry operand)
    {
        if (operand.Geometry == null)
            throw new M2ModelException("MODEL_READ_FAILED", "dimension operand has no native geometry");
        return RequiredJournalId(operand.Geometry, "dimension operand") + ":" + operand.AssocType.ToString();
    }

    internal static string GeometryReference(Sketch.ConstraintGeometry operand)
    {
        if (operand.Geometry == null)
            throw new M2ModelException("MODEL_READ_FAILED", "geometric constraint operand has no native geometry");
        return RequiredJournalId(operand.Geometry, "constraint operand") + ":" + operand.PointType.ToString();
    }

    internal static List<object> BuildSketchConstraints(Sketch sketch)
    {
        List<Dictionary<string, object>> records = new List<Dictionary<string, object>>();
        foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
        {
            if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
            SketchConstraint[] constraints;
            try { constraints = sketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type); }
            catch { continue; }
            if (constraints == null) continue;
            foreach (SketchConstraint constraint in constraints)
            {
                if (constraint == null) continue;
                string journalId = SafeObjectId(constraint);
                Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal);
                item.Add("journal_id", journalId);
                item.Add("constraint_type", type.ToString());
                SketchDimensionalConstraint dimension = constraint as SketchDimensionalConstraint;
                SketchGeometricConstraint geometric = constraint as SketchGeometricConstraint;
                if (dimension != null)
                {
                    try
                    {
                        Sketch.DimensionGeometry[] operands = dimension.GetDimensionGeometry();
                        List<string> references = new List<string>();
                        bool unsupportedOperands = operands == null;
                        if (operands != null)
                        {
                            foreach (Sketch.DimensionGeometry operand in operands)
                            {
                                if (operand.Geometry == null)
                                {
                                    unsupportedOperands = true;
                                    references.Add("<missing>:" + operand.AssocType.ToString());
                                }
                                else
                                {
                                    string opId = operand.Geometry.JournalIdentifier;
                                    if (String.IsNullOrEmpty(opId))
                                    {
                                        unsupportedOperands = true;
                                        opId = SafeObjectId(operand.Geometry);
                                    }
                                    references.Add(opId + ":" + operand.AssocType.ToString());
                                }
                            }
                        }
                        references.Sort(StringComparer.Ordinal);
                        Expression associated = dimension.AssociatedExpression;
                        SketchDimensionalConstraint.DimensionStateType dimState = dimension.DimensionState;
                        bool driving = dimState == SketchDimensionalConstraint.DimensionStateType.Driving;
                        string expressionName = associated == null ? null : associated.Name;
                        string dimensionValue = null;
                        if (associated != null)
                        {
                            try { dimensionValue = NumberText(associated.Value); }
                            catch { unsupportedOperands = true; dimensionValue = null; }
                        }
                        NXOpen.Annotations.Dimension associatedDimension = dimension.AssociatedDimension;
                        string computedSize = null;
                        if (associatedDimension != null)
                        {
                            try { computedSize = NumberText(associatedDimension.ComputedSize); }
                            catch { computedSize = null; }
                        }
                        item.Add("class", "DIMENSIONAL");
                        if (unsupportedOperands) item.Add("detail_status", "UNSUPPORTED");
                        item.Add("geometry_refs", ObjectStrings(references));
                        item.Add("is_driving", driving);
                        item.Add("dimension_state", dimState.ToString());
                        item.Add("solver_participation", driving ? "DRIVES_GEOMETRY" :
                            dimState == SketchDimensionalConstraint.DimensionStateType.Reference
                                ? "MEASUREMENT_ONLY" : "OTHER_NATIVE_STATE");
                        item.Add("expression_name", expressionName);
                        item.Add("expression_rhs", associated == null ? null : associated.RightHandSide);
                        item.Add("value", dimensionValue);
                        item.Add("expression_value", dimensionValue);
                        item.Add("computed_size", computedSize);
                        if (associated != null)
                        {
                            item.Add("expression_flags", new Dictionary<string, object>(StringComparer.Ordinal)
                            {
                                { "is_measurement_expression", associated.IsMeasurementExpression },
                                { "is_geometric_expression", associated.IsGeometricExpression },
                                { "is_no_edit", associated.IsNoEdit },
                                { "is_no_update", associated.IsNoUpdate },
                                { "is_user_locked", associated.IsUserLocked },
                                { "is_interpart_expression", associated.IsInterpartExpression }
                            });
                        }
                        item.Add("semantic_key", type.ToString() + "|" + String.Join("|", references.ToArray()) +
                            "|" + (expressionName ?? String.Empty) + "|" + (dimensionValue ?? String.Empty));
                    }
                    catch (Exception ex)
                    {
                        item["class"] = "DIMENSIONAL";
                        item["detail_status"] = "UNSUPPORTED";
                        item["reason"] = "Dimensional constraint readback unavailable (" + ex.GetType().Name + ")";
                        item["geometry_refs"] = new List<object>();
                        item["is_driving"] = false;
                        item["expression_name"] = null;
                        item["value"] = null;
                        item["semantic_key"] = type.ToString() + "|UNSUPPORTED|" + journalId;
                    }
                }
                else if (geometric != null)
                {
                    try
                    {
                        Sketch.ConstraintGeometry[] operands = geometric.GetGeometry();
                        List<string> references = new List<string>();
                        bool unsupportedOperands = operands == null;
                        if (operands != null)
                        {
                            foreach (Sketch.ConstraintGeometry operand in operands)
                            {
                                if (operand.Geometry == null)
                                {
                                    unsupportedOperands = true;
                                    references.Add("<missing>:" + operand.PointType.ToString());
                                }
                                else
                                {
                                    string opId = operand.Geometry.JournalIdentifier;
                                    if (String.IsNullOrEmpty(opId))
                                    {
                                        unsupportedOperands = true;
                                        opId = SafeObjectId(operand.Geometry);
                                    }
                                    references.Add(opId + ":" + operand.PointType.ToString());
                                }
                            }
                        }
                        references.Sort(StringComparer.Ordinal);
                        item.Add("class", "GEOMETRIC");
                        if (unsupportedOperands) item.Add("detail_status", "UNSUPPORTED");
                        item.Add("geometry_refs", ObjectStrings(references));
                        item.Add("is_driving", false);
                        item.Add("expression_name", null);
                        item.Add("value", null);
                        item.Add("semantic_key", type.ToString() + "|" + String.Join("|", references.ToArray()));
                    }
                    catch (Exception ex)
                    {
                        item["class"] = "GEOMETRIC";
                        item["detail_status"] = "UNSUPPORTED";
                        item["reason"] = "Geometric constraint readback unavailable (" + ex.GetType().Name + ")";
                        item["geometry_refs"] = new List<object>();
                        item["is_driving"] = false;
                        item["expression_name"] = null;
                        item["value"] = null;
                        item["semantic_key"] = type.ToString() + "|UNSUPPORTED|" + journalId;
                    }
                }
                else
                {
                    string constraintClassName = constraint.GetType().Name;
                    item.Add("class", "UNSUPPORTED");
                    item.Add("native_class", constraintClassName);
                    item.Add("detail_status", "UNSUPPORTED");
                    item.Add("reason", "Unsupported sketch constraint class " + constraintClassName);
                    item.Add("geometry_refs", new List<object>());
                    item.Add("is_driving", false);
                    item.Add("expression_name", null);
                    item.Add("value", null);
                    item.Add("semantic_key", type.ToString() + "|UNSUPPORTED|" + constraintClassName + "|" + journalId);
                }
                records.Add(item);
            }
        }
        records.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
        {
            return String.CompareOrdinal((string)a["journal_id"], (string)b["journal_id"]);
        });
        List<object> output = new List<object>(records.Count);
        for (int i = 0; i < records.Count; i++) output.Add(records[i]);
        return output;
    }

    internal static List<object> BuildExpressions(Part work)
    {
        Expression[] expressions = work.Expressions.ToArray();
        if (expressions == null) throw new M2ModelException("MODEL_READ_FAILED", "Expressions.ToArray returned null");
        List<Dictionary<string, object>> records = new List<Dictionary<string, object>>();
        foreach (Expression expression in expressions)
        {
            if (expression == null || String.IsNullOrEmpty(expression.Name))
                throw new M2ModelException("MODEL_READ_FAILED", "expression collection contains null or unnamed expression");
            Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal);
            item.Add("name", expression.Name.Normalize(NormalizationForm.FormC));
            item.Add("right_hand_side", expression.RightHandSide);
            string exprType = expression.Type;
            if (String.Equals(exprType, "Number", StringComparison.OrdinalIgnoreCase))
                item.Add("value", NumberText(expression.Value));
            else if (String.Equals(exprType, "String", StringComparison.OrdinalIgnoreCase))
            {
                item.Add("expression_type", exprType);
                item.Add("value", expression.StringValue);
            }
            else if (String.Equals(exprType, "Integer", StringComparison.OrdinalIgnoreCase))
            {
                item.Add("expression_type", exprType);
                item.Add("value", expression.IntegerValue);
            }
            else if (String.Equals(exprType, "Boolean", StringComparison.OrdinalIgnoreCase))
            {
                item.Add("expression_type", exprType);
                item.Add("value", expression.BooleanValue);
            }
            else if (String.Equals(exprType, "Point", StringComparison.OrdinalIgnoreCase))
            {
                item.Add("expression_type", exprType);
                Point3d p = expression.PointValue;
                item.Add("value", NumberTextList(new double[] { p.X, p.Y, p.Z }));
            }
            else if (String.Equals(exprType, "Vector", StringComparison.OrdinalIgnoreCase))
            {
                item.Add("expression_type", exprType);
                Vector3d v = expression.VectorValue;
                item.Add("value", NumberTextList(new double[] { v.X, v.Y, v.Z }));
            }
            else
            {
                item.Add("expression_type", exprType);
                item.Add("value", null);
            }
            item.Add("unit", expression.Units == null ? null : expression.Units.Abbreviation);
            item.Add("journal_id", expression.JournalIdentifier);
            records.Add(item);
        }
        records.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
        {
            return String.CompareOrdinal((string)a["name"], (string)b["name"]);
        });
        List<object> output = new List<object>(records.Count);
        for (int i = 0; i < records.Count; i++) output.Add(records[i]);
        return output;
    }

    internal static Dictionary<string, object> ParameterSupport(string featureType)
    {
        bool generic = String.Equals(featureType, "SKETCH", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "LINE", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "ARC", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "SPLINE", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "STUDIO_SPLINE", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "DATUM_CSYS", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "EXTRUDE", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "BLOCK", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "SWP104", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "REVOLVE", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "UNITE", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "SUBTRACT", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "INTERSECT", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "BOOLEAN", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "DATUM_PLANE", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "ABSOLUTE_DATUM_PLANE", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "CHAMFER", StringComparison.OrdinalIgnoreCase) ||
            IsEdgeBlendType(featureType) ||
            String.Equals(featureType, "MIRROR_SET", StringComparison.OrdinalIgnoreCase) ||
            IsPatternFeatureType(featureType) ||
            IsHoleFeatureType(featureType) ||
            String.Equals(featureType, "SKIN", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "META", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(featureType, "CPROJ", StringComparison.OrdinalIgnoreCase);
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", generic ? "SUPPORTED_METADATA" : "UNSUPPORTED_PARAMETERS" },
            { "reason", generic
                ? "Feature identity, status, parent/child links, created bodies and created expressions are available; parameter editing remains limited to supported Driving sketch dimensions."
                : "Feature identity and dependency metadata are available; feature-specific parameters are not implemented for this type." }
        };
    }

    // Session-local exact body signature supporting both polyhedral and curved
    // solid and sheet bodies (cylinders, cones, spheres, tori, extruded ellipses/splines),
    // with per-face/per-edge tag-based fallback tokens so unrelated exotic bodies never poison snapshots.
    internal static Dictionary<string, object> CaptureBodySessionSignature(Part part, Body body)
    {
        if (part == null || body == null)
            throw new M2ModelException("MODEL_READ_FAILED", "work part or body is null");
        bool isSolid = false;
        try { isSolid = body.IsSolidBody; }
        catch { isSolid = false; }
        string bodyId = SafeObjectId(body);
        if (body.IsOccurrence || body.OwningPart == null || body.OwningPart.Tag != part.Tag)
        {
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "journal_id", bodyId },
                { "tag", body.Tag.ToString() },
                { "is_solid", isSolid },
                { "scope", "external_or_occurrence_fallback" }
            };
        }

        UFSession uf = UFSession.GetUFSession();
        int consistencyFaultCount = 0;
        bool consistencyCheckFailed = false;
        try
        {
            int[] faultTypes;
            Tag[] faultTags;
            uf.Modl.AskBodyConsistency(body.Tag, out consistencyFaultCount, out faultTypes, out faultTags);
        }
        catch
        {
            consistencyCheckFailed = true;
        }

        List<object> cornerList = null;
        List<object> dirFlat = null;
        List<object> distancesList = null;
        try
        {
            double[] corner = new double[3];
            double[] distances = new double[3];
            double[,] directions = new double[3, 3];
            uf.Modl.AskBoundingBoxExact(body.Tag, Tag.Null, corner, directions, distances);
            List<object> parsedDir = new List<object>(9);
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++)
                    parsedDir.Add(CleanZero(directions[i, j]));
            cornerList = NumberList(corner);
            dirFlat = parsedDir;
            distancesList = NumberList(distances);
        }
        catch
        {
            cornerList = null;
            dirFlat = null;
            distancesList = null;
        }

        Face[] sourceFaces = null;
        Edge[] sourceEdges = null;
        try { sourceFaces = body.GetFaces(); }
        catch { sourceFaces = null; }
        try { sourceEdges = body.GetEdges(); }
        catch { sourceEdges = null; }
        if (sourceFaces == null) sourceFaces = new Face[0];
        if (sourceEdges == null) sourceEdges = new Edge[0];

        List<object> faceRecords = new List<object>(sourceFaces.Length);
        foreach (Face face in sourceFaces)
        {
            if (face == null) continue;
            string faceId = SafeObjectId(face);
            string faceTypeText = "unknown";
            try { faceTypeText = face.SolidFaceType.ToString(); }
            catch { faceTypeText = "unknown"; }
            List<string> edgeTags = new List<string>();
            try
            {
                Edge[] faceEdges = face.GetEdges();
                if (faceEdges != null)
                    foreach (Edge fe in faceEdges)
                        if (fe != null) edgeTags.Add(fe.Tag.ToString());
            }
            catch { }
            edgeTags.Sort(StringComparer.Ordinal);

            try
            {
                int ufType;
                int sense;
                double radius;
                double radiusData;
                double[] point = new double[3];
                double[] normal = new double[3];
                double[] box = new double[6];
                uf.Modl.AskFaceData(face.Tag, out ufType, point, normal, box, out radius, out radiusData, out sense);
                double[] uv = new double[4];
                uf.Modl.AskFaceUvMinmax(face.Tag, uv);
                List<object> samples = new List<object>(9);
                for (int iu = 0; iu <= 2; iu++)
                {
                    for (int iv = 0; iv <= 2; iv++)
                    {
                        double[] at = new double[] {
                            uv[0] + (uv[1] - uv[0]) * iu / 2.0,
                            uv[2] + (uv[3] - uv[2]) * iv / 2.0
                        };
                        double[] sPt = new double[3];
                        double[] sDu = new double[3];
                        double[] sDv = new double[3];
                        double[] sDuu = new double[3];
                        double[] sDvv = new double[3];
                        double[] sNorm = new double[3];
                        double[] sRad = new double[2];
                        uf.Modl.AskFaceProps(face.Tag, at, sPt, sDu, sDv, sDuu, sDvv, sNorm, sRad);
                        samples.Add(new List<object> { NumberList(sPt), NumberList(sNorm) });
                    }
                }
                faceRecords.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "journal_id", faceId },
                    { "tag", face.Tag.ToString() },
                    { "face_type", faceTypeText },
                    { "uf_type", ufType },
                    { "point", NumberList(point) },
                    { "normal", NumberList(normal) },
                    { "box", NumberList(box) },
                    { "radius", CleanZero(radius) },
                    { "radius_data", CleanZero(radiusData) },
                    { "sense", sense },
                    { "uv", NumberList(uv) },
                    { "samples", samples },
                    { "edge_tags", ObjectStrings(edgeTags) }
                });
            }
            catch
            {
                faceRecords.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "journal_id", faceId },
                    { "tag", face.Tag.ToString() },
                    { "face_type", faceTypeText },
                    { "fallback", "face_eval_fallback" },
                    { "edge_tags", ObjectStrings(edgeTags) }
                });
            }
        }

        List<object> edgeRecords = new List<object>(sourceEdges.Length);
        foreach (Edge edge in sourceEdges)
        {
            if (edge == null) continue;
            string edgeId = SafeObjectId(edge);
            string edgeTypeText = "unknown";
            try { edgeTypeText = edge.SolidEdgeType.ToString(); }
            catch { edgeTypeText = "unknown"; }
            List<string> faceTags = new List<string>();
            try
            {
                Face[] adjFaces = edge.GetFaces();
                if (adjFaces != null)
                    foreach (Face af in adjFaces)
                        if (af != null) faceTags.Add(af.Tag.ToString());
            }
            catch { }
            faceTags.Sort(StringComparer.Ordinal);

            List<object> samples = new List<object>(5);
            double[] limits = new double[2];
            IntPtr evaluator = IntPtr.Zero;
            bool edgeEvalOk = false;
            try
            {
                uf.Eval.Initialize2(edge.Tag, out evaluator);
                if (evaluator != IntPtr.Zero)
                {
                    uf.Eval.AskLimits(evaluator, limits);
                    if (IsFinite(limits[0]) && IsFinite(limits[1]))
                    {
                        for (int i = 0; i <= 4; i++)
                        {
                            double t = limits[0] + (limits[1] - limits[0]) * i / 4.0;
                            double[] ePt = new double[3];
                            double[] eDer = new double[3];
                            uf.Eval.Evaluate(evaluator, 1, t, ePt, eDer);
                            samples.Add(new List<object> { NumberList(ePt), NumberList(eDer) });
                        }
                        edgeEvalOk = true;
                    }
                }
            }
            catch
            {
                edgeEvalOk = false;
            }
            finally
            {
                if (evaluator != IntPtr.Zero)
                {
                    try { uf.Eval.Free(evaluator); }
                    catch { }
                }
            }

            if (edgeEvalOk)
            {
                edgeRecords.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "journal_id", edgeId },
                    { "tag", edge.Tag.ToString() },
                    { "edge_type", edgeTypeText },
                    { "limits", NumberList(limits) },
                    { "samples", samples },
                    { "face_tags", ObjectStrings(faceTags) }
                });
            }
            else
            {
                edgeRecords.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "journal_id", edgeId },
                    { "tag", edge.Tag.ToString() },
                    { "edge_type", edgeTypeText },
                    { "fallback", "edge_eval_fallback" },
                    { "face_tags", ObjectStrings(faceTags) }
                });
            }
        }

        Ug11NativeInventory.SortIdentity(faceRecords);
        Ug11NativeInventory.SortIdentity(edgeRecords);
        string scope = sourceFaces.Length == 0
            ? (isSolid ? "empty_solid_fallback" : "empty_sheet_fallback")
            : (isSolid ? "general_solid_topology_and_surface_samples" : "general_sheet_topology_and_surface_samples");
        Dictionary<string, object> signature = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "journal_id", bodyId },
            { "tag", body.Tag.ToString() },
            { "is_solid", isSolid },
            { "box_corner_mm", cornerList },
            { "box_axes", dirFlat },
            { "box_lengths_mm", distancesList },
            { "faces", faceRecords },
            { "edges", edgeRecords },
            { "scope", scope }
        };
        if (consistencyCheckFailed)
            signature["consistency_status"] = "check_failed_fallback";
        else if (consistencyFaultCount != 0)
            signature["consistency_fault_count"] = consistencyFaultCount;
        return signature;
    }

    internal static Dictionary<string, string> CaptureAllBodySignaturesByTag(Part part)
    {
        Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.Ordinal);
        Body[] bodies = part.Bodies.ToArray();
        if (bodies == null) throw new M2ModelException("MODEL_READ_FAILED", "Bodies.ToArray returned null");
        foreach (Body body in bodies)
        {
            if (body == null) continue;
            result[body.Tag.ToString()] = M2Json.CanonicalText(CaptureBodySessionSignature(part, body));
        }
        return result;
    }

    internal static string CapturePartCurvesSignature(Part part, Sketch excludeSketch)
    {
        HashSet<Tag> excluded = new HashSet<Tag>();
        if (excludeSketch != null)
        {
            NXObject[] skGeom = excludeSketch.GetAllGeometry();
            if (skGeom != null)
                foreach (NXObject item in skGeom)
                    if (item != null) excluded.Add(item.Tag);
        }
        Curve[] curves = part.Curves.ToArray();
        if (curves == null) throw new M2ModelException("MODEL_READ_FAILED", "Part.Curves returned null");
        UFSession uf = UFSession.GetUFSession();
        List<string> records = new List<string>();
        foreach (Curve curve in curves)
        {
            if (curve == null) continue;
            if (excluded.Contains(curve.Tag)) continue;
            IntPtr evaluator = IntPtr.Zero;
            double[] limits = new double[2];
            List<object> samples = new List<object>(5);
            bool evalOk = false;
            try
            {
                uf.Eval.Initialize2(curve.Tag, out evaluator);
                if (evaluator != IntPtr.Zero)
                {
                    uf.Eval.AskLimits(evaluator, limits);
                    if (IsFinite(limits[0]) && IsFinite(limits[1]))
                    {
                        for (int i = 0; i <= 4; i++)
                        {
                            double t = limits[0] + (limits[1] - limits[0]) * i / 4.0;
                            double[] pt = new double[3];
                            uf.Eval.Evaluate(evaluator, 0, t, pt, new double[0]);
                            samples.Add(NumberList(pt));
                        }
                        evalOk = true;
                    }
                }
            }
            catch
            {
                evalOk = false;
            }
            finally
            {
                if (evaluator != IntPtr.Zero)
                {
                    try { uf.Eval.Free(evaluator); }
                    catch { }
                }
            }

            if (evalOk)
            {
                records.Add(M2Json.CanonicalText(new object[]
                {
                    curve.Tag.ToString(),
                    curve.GetType().Name,
                    NumberList(limits),
                    samples
                }));
            }
            else
            {
                records.Add(M2Json.CanonicalText(new object[]
                {
                    curve.Tag.ToString(),
                    curve.GetType().Name,
                    "eval_fallback"
                }));
            }
        }
        records.Sort(StringComparer.Ordinal);
        return M2Json.CanonicalText(records);
    }

    private static readonly Regex TopologyJidCoordinateTripleRegex = new Regex(
        @"\(([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?),([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?),([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)\)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool JournalIdentifiersNear(string a, string b)
    {
        return CompareJournalIdentifiers(a, b, true);
    }

    internal static bool JournalIdentifiersSameTopology(string a, string b)
    {
        return CompareJournalIdentifiers(a, b, false);
    }

    internal static bool HasDistinctJournalTopologies(List<string> ids)
    {
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in ids)
        {
            if (String.IsNullOrWhiteSpace(id)) return false;
            int open = id.IndexOf('{');
            int close = id.LastIndexOf('}');
            // Keep literal segments separate so adjacent triples retain their count and position.
            List<string> segments = new List<string>();
            int cursor = 0;
            if (open >= 0 && close > open)
            {
                foreach (Match match in TopologyJidCoordinateTripleRegex.Matches(id.Substring(open + 1, close - open - 1)))
                {
                    int start = open + 1 + match.Index;
                    segments.Add(id.Substring(cursor, start - cursor));
                    cursor = start + match.Length;
                }
            }
            segments.Add(id.Substring(cursor));
            if (!seen.Add(M2Json.CanonicalText(segments))) return false;
        }
        return true;
    }

    private static bool CompareJournalIdentifiers(string a, string b, bool requireNear)
    {
        if (String.Equals(a, b, StringComparison.Ordinal)) return true;
        if (a == null || b == null) return false;
        int openA = a.IndexOf('{');
        int openB = b.IndexOf('{');
        int closeA = a.LastIndexOf('}');
        int closeB = b.LastIndexOf('}');
        if (openA < 0 || openB < 0 || closeA <= openA || closeB <= openB) return false;
        if (!String.Equals(a.Substring(0, openA), b.Substring(0, openB), StringComparison.Ordinal)) return false;
        if (!String.Equals(a.Substring(closeA), b.Substring(closeB), StringComparison.Ordinal)) return false;

        string innerA = a.Substring(openA + 1, closeA - openA - 1);
        string innerB = b.Substring(openB + 1, closeB - openB - 1);
        MatchCollection matchesA = TopologyJidCoordinateTripleRegex.Matches(innerA);
        MatchCollection matchesB = TopologyJidCoordinateTripleRegex.Matches(innerB);
        if (matchesA.Count == 0 || matchesA.Count != matchesB.Count) return false;

        int cursorA = 0;
        int cursorB = 0;
        for (int i = 0; i < matchesA.Count; i++)
        {
            Match ma = matchesA[i];
            Match mb = matchesB[i];
            if (!String.Equals(
                    innerA.Substring(cursorA, ma.Index - cursorA),
                    innerB.Substring(cursorB, mb.Index - cursorB),
                    StringComparison.Ordinal))
                return false;
            for (int g = 1; g <= 3; g++)
            {
                double va, vb;
                if (!Double.TryParse(ma.Groups[g].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out va) ||
                    !Double.TryParse(mb.Groups[g].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out vb) ||
                    !IsFinite(va) || !IsFinite(vb) ||
                    (requireNear && Math.Abs(va - vb) > 1e-6))
                    return false;
            }
            cursorA = ma.Index + ma.Length;
            cursorB = mb.Index + mb.Length;
        }
        return String.Equals(innerA.Substring(cursorA), innerB.Substring(cursorB), StringComparison.Ordinal);
    }
}

public sealed partial class M2OpenModelAdapter
{
    internal static Ug11ResolvedFace ResolveUg11SelectorUniqueFace(Part work, string selectorText, string bodyId)
    {
        return ResolveUg11SelectorUniqueFace(work, selectorText, bodyId, null, null, "M3_ANALYSIS_STATE_UNKNOWN");
    }

    internal static Ug11ResolvedFace ResolveUg11SelectorUniqueFace(Part work, string selectorText, string bodyId,
        List<string> excludedFeatureIds, Sketch supportSketch)
    {
        return ResolveUg11SelectorUniqueFace(work, selectorText, bodyId, excludedFeatureIds, supportSketch, "M3_ANALYSIS_STATE_UNKNOWN");
    }

    internal static Ug11ResolvedFace ResolveUg11SelectorUniqueFace(Part work, string selectorText, string bodyId,
        List<string> excludedFeatureIds, Sketch supportSketch, string cleanupErrorCode)
    {
        M4FaceSelector selector;
        if (String.IsNullOrWhiteSpace(selectorText) || !TryParseM4FaceSelector(selectorText, out selector))
            throw new M2ModelException("M4_UNSUPPORTED_SELECTOR",
                "selector is unsupported; use top/bottom, positive or negative X/Y/Z, optional outermost or an explicit mm coordinate");

        Body[] bodies = work.Bodies.ToArray();
        if (bodies == null) throw new M2ModelException("MODEL_READ_FAILED", "Bodies.ToArray returned null");
        List<Body> targets = new List<Body>();
        if (!String.IsNullOrWhiteSpace(bodyId))
        {
            foreach (Body body in bodies)
                if (body != null && String.Equals(Ug11P2ReadSupport.SafeObjectId(body), bodyId, StringComparison.Ordinal))
                    targets.Add(body);
            if (targets.Count == 0)
                throw new M2ModelException("M4_SUPPORT_BODY_NOT_FOUND", "body_id does not identify a Body in the current Work Part");
            if (targets.Count != 1)
                throw new M2ModelException("M4_SUPPORT_BODY_AMBIGUOUS", "body_id does not identify one Body");
        }
        else
        {
            foreach (Body body in bodies)
                if (body != null) targets.Add(body);
        }
        Body uniqueSupportBody = !String.IsNullOrWhiteSpace(bodyId) && targets.Count == 1 ? targets[0] : null;
        HashSet<string> excludedTags = Ug11P2ReadSupport.ResolveOwnedCutFeatureTags(
            work, supportSketch, excludedFeatureIds, uniqueSupportBody, cleanupErrorCode);

        List<Ug11ResolvedFace> candidates = new List<Ug11ResolvedFace>();
        double extreme = selector.Sign < 0 ? Double.PositiveInfinity : Double.NegativeInfinity;
        foreach (Body body in targets)
        {
            foreach (Face face in body.GetFaces())
            {
                Ug11PlanarFace plane = Ug11PlanarFace.Read(face);
                if (plane == null || selector.Sign * plane.Normal[selector.Axis] < M4FaceNormalDotTolerance)
                    continue;
                double coordinate = plane.Point[selector.Axis];
                if (selector.PositionRule == "at" && Math.Abs(coordinate - selector.CoordinateMm.Value) > 1e-5)
                    continue;
                extreme = selector.Sign > 0 ? Math.Max(extreme, coordinate) : Math.Min(extreme, coordinate);
                candidates.Add(Ug11P2ReadSupport.BuildResolvedFace(work, body, face, plane, coordinate, excludedTags));
            }
        }
        if (selector.PositionRule == "outermost")
            candidates.RemoveAll(delegate(Ug11ResolvedFace item) { return Math.Abs(item.PlaneCoordinate - extreme) > 1e-6; });
        Ug11P2ReadSupport.SortResolvedFaces(candidates);
        if (candidates.Count == 0)
            throw new M2ModelException("M4_NO_MATCHING_FACE", "selector matched no planar Face in the requested scope");
        if (candidates.Count != 1)
            throw new M2ModelException("M4_AMBIGUOUS_FACE_SELECTION", "selector matched multiple planar Faces; specify a body_id or coordinate");
        return candidates[0];
    }
}
