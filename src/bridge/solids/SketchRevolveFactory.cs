using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

/// <summary>Native NX Revolve creation for validated whole-sketch F13 sections.</summary>
public sealed class M3RevolveNativeResult
{
    public Feature Feature;
    public Dictionary<string, object> SectionEvidence;
    public string AxisTag;
    public string AxisPointTag;
    public string AxisDirectionTag;
    public double NativeStartAngleDeg;
    public double NativeEndAngleDeg;
}

public static class V2SketchRevolveFactory
{
    private const double MinimumAngleSpanDeg = 1.0e-9;
    private const double MaximumAxisCoordinateMm = 1000000.0;
    private const int MaximumSelectedCurveCount = 256;

    /// <summary>Creates a native solid or sheet Revolve from the whole Sketch or explicit curve_ids.</summary>
    public static M3RevolveNativeResult Create(Part part, Sketch sketch,
        string expectedInputDomainFingerprint, M3RevolveRequest request, Body targetBody)
    {
        return CreateCore(part, sketch, expectedInputDomainFingerprint, request, targetBody, false, null);
    }

#if UG11_EXPERIMENTAL || UG11_DIRECT
    /// <summary>UG11 guarded Revolve creation with undo-marked post-commit readback and UNKNOWN cleanup escalation.</summary>
    internal static M3RevolveNativeResult CreateForUg11(Part part, Sketch sketch,
        string expectedInputDomainFingerprint, M3RevolveRequest request, Body targetBody,
        string unknownCleanupErrorCode)
    {
        string unknownCode = String.IsNullOrEmpty(unknownCleanupErrorCode)
            ? "M3_ANALYSIS_STATE_UNKNOWN" : unknownCleanupErrorCode;
        return CreateCore(part, sketch, expectedInputDomainFingerprint, request, targetBody, true, unknownCode);
    }
#endif

    private static M3RevolveNativeResult CreateCore(Part part, Sketch sketch,
        string expectedInputDomainFingerprint, M3RevolveRequest request, Body targetBody,
        bool guardUg11Cleanup, string unknownCode)
    {
        RequirePart(part);
        if (sketch == null) throw new ArgumentNullException("sketch");
        if (sketch.Feature == null) throw new ArgumentException("Sketch has no associated feature.", "sketch");
        if (request == null) throw new ArgumentNullException("request");
        if (!sketch.OwningPart.Tag.Equals(part.Tag))
            throw new ArgumentException("Sketch does not belong to the supplied Part.", "sketch");
        if (part.PartUnits != BasePart.Units.Millimeters)
            throw new ArgumentException("F13 axis point coordinates and tolerance require a millimeter Part.", "part");

        M3BooleanMode booleanMode = ParseBooleanMode(request.Mode);
        string profileOutput = request.ProfileOutput;
        if (profileOutput != "solid" && profileOutput != "sheet")
            throw new ArgumentException("profileOutput must be solid or sheet.", "request");
        if (profileOutput == "sheet" && booleanMode != M3BooleanMode.Create)
            throw new ArgumentException("Sheet output is supported only for create Revolves.", "request");
        if (booleanMode == M3BooleanMode.Create)
        {
            if (targetBody != null)
                throw new ArgumentException("Create mode does not accept a target body.", "targetBody");
        }
        else
        {
            if (profileOutput != "solid")
                throw new ArgumentException("Boolean Revolve operations require solid output.", "request");
            RequireTargetBody(part, targetBody);
        }

        Point3d axisPoint = ReadAxisPoint(request.AxisPointMm);
        Vector3d requestedDirection = ReadUnitAxisDirection(request.AxisDirection);
        double requestedSpan = request.EndAngleDeg - request.StartAngleDeg;
        RequireAngleEndpoint(request.StartAngleDeg, "start angle");
        RequireAngleEndpoint(request.EndAngleDeg, "end angle");
        RequireFinite(requestedSpan, "signed angle span");
        if (!IsSpanOutsideTolerance(requestedSpan) || requestedSpan > 360.0 || requestedSpan < -360.0)
            throw new ArgumentOutOfRangeException("request", "Signed angle span must be nonzero and have magnitude at most 360 degrees.");

        Vector3d nativeDirection;
        double nativeStartAngle;
        double nativeEndAngle;
        if (requestedSpan > 0.0)
        {
            nativeDirection = new Vector3d(
                CleanZero(requestedDirection.X),
                CleanZero(requestedDirection.Y),
                CleanZero(requestedDirection.Z));
            nativeStartAngle = CleanZero(request.StartAngleDeg);
            nativeEndAngle = CleanZero(request.EndAngleDeg);
        }
        else
        {
            nativeDirection = new Vector3d(
                CleanZero(-requestedDirection.X),
                CleanZero(-requestedDirection.Y),
                CleanZero(-requestedDirection.Z));
            nativeStartAngle = CleanZero(-request.StartAngleDeg);
            nativeEndAngle = CleanZero(-request.EndAngleDeg);
        }

        bool hasCurveIds = request.CurveIds != null && request.CurveIds.Length > 0;
        Section section = part.Sections.CreateSection(0.0095, 0.01, 0.5);
        section.SetAllowedEntityTypes(Section.AllowTypes.OnlyCurves);
        section.SetAllowRefCrvs(false);
        Curve[] selectedCurves = null;
        if (hasCurveIds)
        {
            selectedCurves = ResolveSelectedCurves(sketch, request.CurveIds);
            CurveDumbRule curveRule = part.ScRuleFactory.CreateRuleCurveDumb(selectedCurves);
            section.AddToSection(new SelectionIntentRule[] { curveRule }, selectedCurves[0], null, null,
                sketch.Origin, Section.Mode.Create, true);
        }
        else
        {
            Curve seed = GetFirstActiveCurve(sketch);
            CurveFeatureRule curveRule = part.ScRuleFactory.CreateRuleCurveFeature(new Feature[] { sketch.Feature });
            section.AddToSection(new SelectionIntentRule[] { curveRule }, seed, null, null,
                sketch.Origin, Section.Mode.Create, true);
        }

        Dictionary<string, object> sectionEvidence;
        if (!String.IsNullOrEmpty(expectedInputDomainFingerprint))
        {
            sectionEvidence = V2SketchProfileAnalyzer.AnalyzeF12SectionDomain(
                part, sketch, section, hasCurveIds ? request.CurveIds : null);
            if (!hasCurveIds && !SectionDomainMatches(sectionEvidence, expectedInputDomainFingerprint))
                throw new InvalidOperationException("NX Revolve Section does not exactly match the validated non-reference whole-sketch profile domain.");
        }
        else
        {
            sectionEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "LIGHT_VERIFIED_S01" },
                { "mode", "S01_light" },
                { "selection_rule", hasCurveIds ? "CurveDumbRule" : "CurveFeatureRule" }
            };
            if (hasCurveIds)
            {
                List<object> selectedIds = new List<object>(request.CurveIds.Length);
                for (int i = 0; i < request.CurveIds.Length; i++) selectedIds.Add(request.CurveIds[i]);
                sectionEvidence.Add("selected_curve_count", selectedCurves.Length);
                sectionEvidence.Add("selected_curve_ids", selectedIds);
            }
        }

        Point nativeAxisPoint = part.Points.CreatePoint(axisPoint);
        Direction nativeAxisDirection = part.Directions.CreateDirection(axisPoint, nativeDirection,
            SmartObject.UpdateOption.WithinModeling);
        Axis nativeAxis = part.Axes.CreateAxis(nativeAxisPoint, nativeAxisDirection,
            SmartObject.UpdateOption.WithinModeling);

        RevolveBuilder builder = null;
        Feature feature;
        Exception commitError = null;
        try
        {
            builder = part.Features.CreateRevolveBuilder(null);
            builder.Axis = nativeAxis;
            builder.Section = section;
            builder.FeatureOptions.BodyType = profileOutput == "sheet"
                ? NXOpen.GeometricUtilities.FeatureOptions.BodyStyle.Sheet
                : NXOpen.GeometricUtilities.FeatureOptions.BodyStyle.Solid;

            builder.Limits.StartExtend.TrimType = NXOpen.GeometricUtilities.Extend.ExtendType.Value;
            builder.Limits.EndExtend.TrimType = NXOpen.GeometricUtilities.Extend.ExtendType.Value;

            builder.Limits.SymmetricOption = false;
            builder.Offset.Option = NXOpen.GeometricUtilities.Type.NoOffset;
            builder.Offset.StartOffset.RightHandSide = "0";
            builder.Offset.EndOffset.RightHandSide = "0";
            builder.Tolerance = 0.001;

            builder.Limits.StartExtend.Value.RightHandSide = NumberText(nativeStartAngle);
            builder.Limits.EndExtend.Value.RightHandSide = NumberText(nativeEndAngle);

            if (booleanMode == M3BooleanMode.Create)
                builder.BooleanOperation.Type = NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Create;
            else
            {
                builder.BooleanOperation.Type = booleanMode == M3BooleanMode.Unite
                    ? NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Unite
                    : NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Subtract;
                builder.BooleanOperation.SetTargetBodies(new Body[] { targetBody });
            }

            if (!builder.Limits.Validate())
                throw new InvalidOperationException("NX Revolve limits rejected the requested signed angle interval.");
            feature = builder.CommitFeature();
            if (feature == null) throw new InvalidOperationException("NX RevolveBuilder committed no Feature.");
        }
        catch (Exception ex)
        {
            commitError = ex;
            throw;
        }
        finally
        {
            if (builder != null)
            {
                if (!guardUg11Cleanup)
                {
                    builder.Destroy();
                }
                else
                {
                    try { builder.Destroy(); }
                    catch (Exception destroyEx)
                    {
                        throw BuilderDestroyUnknownException(unknownCode,
                            "NX Revolve creation builder Destroy() failed", destroyEx, commitError);
                    }
                }
            }
        }

#if UG11_EXPERIMENTAL || UG11_DIRECT
        if (guardUg11Cleanup)
        {
            return Ug11P2ReadSupport.ReadWithUndoMark(part, unknownCode, delegate
            {
                return ReadCommittedRevolve(part, feature, sectionEvidence, true, unknownCode);
            });
        }
#endif
        return ReadCommittedRevolve(part, feature, sectionEvidence, false, null);
    }

    private static M3RevolveNativeResult ReadCommittedRevolve(Part part, Feature feature,
        Dictionary<string, object> sectionEvidence, bool guardUg11Cleanup, string unknownCode)
    {
        RevolveBuilder readback = null;
        Exception readbackError = null;
        try
        {
            readback = part.Features.CreateRevolveBuilder(feature);
            Axis readAxis = readback.Axis;
            if (readAxis == null || readAxis.Point == null || readAxis.Direction == null)
                throw new InvalidOperationException("Committed NX Revolve has no readable point-direction Axis.");

            NXOpen.GeometricUtilities.Extend start = readback.Limits.StartExtend;
            NXOpen.GeometricUtilities.Extend end = readback.Limits.EndExtend;
            if (start == null || start.Value == null || end == null || end.Value == null ||
                start.TrimType != NXOpen.GeometricUtilities.Extend.ExtendType.Value ||
                end.TrimType != NXOpen.GeometricUtilities.Extend.ExtendType.Value)
                throw new InvalidOperationException("Committed NX Revolve angle limits are not readable Value limits.");

            double actualStartAngle = start.Value.Value;
            double actualEndAngle = end.Value.Value;
            RequireFinite(actualStartAngle, "committed native start angle");
            RequireFinite(actualEndAngle, "committed native end angle");
            if (!IsSpanOutsideTolerance(actualEndAngle - actualStartAngle))
                throw new InvalidOperationException("Committed NX Revolve has a degenerate native angle interval.");

            return new M3RevolveNativeResult
            {
                Feature = feature,
                SectionEvidence = sectionEvidence,
                AxisTag = readAxis.Tag.ToString(),
                AxisPointTag = readAxis.Point.Tag.ToString(),
                AxisDirectionTag = readAxis.Direction.Tag.ToString(),
                NativeStartAngleDeg = CleanZero(actualStartAngle),
                NativeEndAngleDeg = CleanZero(actualEndAngle)
            };
        }
        catch (Exception ex)
        {
            readbackError = ex;
            throw;
        }
        finally
        {
            if (readback != null)
            {
                if (!guardUg11Cleanup)
                {
                    readback.Destroy();
                }
                else
                {
                    try { readback.Destroy(); }
                    catch (Exception destroyEx)
                    {
                        throw BuilderDestroyUnknownException(unknownCode,
                            "NX Revolve readback builder Destroy() failed", destroyEx, readbackError);
                    }
                }
            }
        }
    }

    private static M2ModelException BuilderDestroyUnknownException(string unknownCode,
        string stage, Exception destroyEx, Exception outerError)
    {
        string code = String.IsNullOrEmpty(unknownCode) ? "M3_ANALYSIS_STATE_UNKNOWN" : unknownCode;
        Dictionary<string, object> diagnostics = new Dictionary<string, object>(StringComparer.Ordinal);
        diagnostics.Add("cleanup_stage", stage);
        diagnostics.Add("cleanup_exception_type", destroyEx == null ? null : destroyEx.GetType().Name);
        diagnostics.Add("cleanup_exception_message", destroyEx == null ? null : destroyEx.Message);
        string message = stage + " (" + (destroyEx == null ? "unknown" : destroyEx.GetType().Name) + ")";
        if (outerError != null)
        {
            diagnostics.Add("original_exception_type", outerError.GetType().Name);
            diagnostics.Add("original_exception_message", outerError.Message);
            M2ModelException outerModel = outerError as M2ModelException;
            if (outerModel != null) diagnostics.Add("original_error_code", outerModel.Code);
            message += "; original error (" + outerError.GetType().Name + "): " + outerError.Message;
        }
        return new M2ModelException(code, message, diagnostics);
    }

    private static M3BooleanMode ParseBooleanMode(string mode)
    {
        if (mode == "create") return M3BooleanMode.Create;
        if (mode == "unite") return M3BooleanMode.Unite;
        if (mode == "subtract") return M3BooleanMode.Subtract;
        throw new ArgumentException("mode must be create, unite, or subtract.", "request");
    }

    private static Point3d ReadAxisPoint(double[] values)
    {
        if (values == null || values.Length != 3)
            throw new ArgumentException("AxisPointMm must contain exactly three coordinates.", "request");
        for (int i = 0; i < values.Length; i++)
        {
            RequireFinite(values[i], "axis point coordinate");
            if (values[i] > MaximumAxisCoordinateMm || values[i] < -MaximumAxisCoordinateMm)
                throw new ArgumentOutOfRangeException("request", "Axis point coordinates must be within +/-1000000 mm.");
        }
        return new Point3d(CleanZero(values[0]), CleanZero(values[1]), CleanZero(values[2]));
    }

    private static Vector3d ReadUnitAxisDirection(double[] values)
    {
        if (values == null || values.Length != 3)
            throw new ArgumentException("AxisDirection must contain exactly three components.", "request");
        for (int i = 0; i < values.Length; i++) RequireFinite(values[i], "axis direction component");

        double scale = Math.Max(Math.Abs(values[0]), Math.Max(Math.Abs(values[1]), Math.Abs(values[2])));
        if (scale == 0.0) throw new ArgumentException("AxisDirection must be nonzero.", "request");
        double x = values[0] / scale;
        double y = values[1] / scale;
        double z = values[2] / scale;
        double length = Math.Sqrt(x * x + y * y + z * z);
        if (length == 0.0 || Double.IsNaN(length) || Double.IsInfinity(length))
            throw new ArgumentException("AxisDirection must be a finite nonzero vector.", "request");
        return new Vector3d(CleanZero(x / length), CleanZero(y / length), CleanZero(z / length));
    }

    private static Curve[] ResolveSelectedCurves(Sketch sketch, string[] curveIds)
    {
        if (curveIds == null || curveIds.Length == 0 || curveIds.Length > MaximumSelectedCurveCount)
            throw new ArgumentException("Revolve curve_ids must contain between 1 and 256 curve identifiers.", "request");

        HashSet<string> requested = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < curveIds.Length; i++)
        {
            string id = curveIds[i];
            if (String.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Revolve curve_ids entries must be non-empty strings.", "request");
            if (!requested.Add(id))
                throw new ArgumentException("Revolve curve_ids contains a duplicate identifier: " + id, "request");
        }

        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null) throw new InvalidOperationException("Sketch.GetAllGeometry returned null.");
        Dictionary<string, Curve> byId = new Dictionary<string, Curve>(StringComparer.Ordinal);
        foreach (NXObject item in geometry)
        {
            if (item == null) continue;
            Curve curve = item as Curve;
            if (curve == null) continue;
            string jid = curve.JournalIdentifier;
            if (String.IsNullOrEmpty(jid)) continue;
            if (byId.ContainsKey(jid))
            {
                if (requested.Contains(jid))
                    throw new InvalidOperationException("Revolve curve_ids identifier is ambiguous in the source Sketch: " + jid);
                continue;
            }
            byId.Add(jid, curve);
        }

        UFSession uf = UFSession.GetUFSession();
        if (uf == null) throw new InvalidOperationException("UF session is unavailable for sketch reference-state readback.");

        Curve[] selected = new Curve[curveIds.Length];
        for (int i = 0; i < curveIds.Length; i++)
        {
            string id = curveIds[i];
            Curve curve;
            if (!byId.TryGetValue(id, out curve))
                throw new ArgumentException("Revolve curve_ids entry was not found in the source Sketch: " + id, "request");
            UFSket.ReferenceStatus status;
            uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out status);
            if (status == UFSket.ReferenceStatus.Reference)
                throw new InvalidOperationException("Revolve curve_ids entry is a reference curve: " + id);
            if (status != UFSket.ReferenceStatus.Active)
                throw new InvalidOperationException("Revolve curve_ids entry has an unclassified NX reference state: " + id);
            if (!(curve is Line) && !(curve is Arc) && !(curve is Ellipse) && !(curve is Spline))
                throw new InvalidOperationException("Revolve curve_ids entry is an unsupported curve type: " + id);
            selected[i] = curve;
        }
        return selected;
    }

    private static Curve GetFirstActiveCurve(Sketch sketch)
    {
        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null) throw new InvalidOperationException("Sketch.GetAllGeometry returned null.");
        UFSession uf = UFSession.GetUFSession();
        if (uf == null) throw new InvalidOperationException("UF session is unavailable for sketch reference-state readback.");
        Curve first = null;
        foreach (NXObject item in geometry)
        {
            if (item == null) throw new InvalidOperationException("Sketch geometry contains null.");
            Curve curve = item as Curve;
            if (curve == null) continue;
            UFSket.ReferenceStatus status;
            uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out status);
            if (status == UFSket.ReferenceStatus.Reference) continue;
            if (status != UFSket.ReferenceStatus.Active)
                throw new InvalidOperationException("Revolve source curve has an unclassified NX reference state.");
            if (!(curve is Line) && !(curve is Arc) && !(curve is Ellipse) && !(curve is Spline))
                throw new InvalidOperationException("Revolve source Sketch contains an unsupported curve type.");
            if (first == null) first = curve;
        }
        if (first == null) throw new InvalidOperationException("Revolve source Sketch contains no active non-reference curves.");
        return first;
    }

    private static bool SectionDomainMatches(Dictionary<string, object> evidence,
        string expectedInputDomainFingerprint)
    {
        if (evidence == null || String.IsNullOrEmpty(expectedInputDomainFingerprint)) return false;
        object statusValue, inputFingerprintValue, outputFingerprintValue, matchValue;
        if (!evidence.TryGetValue("status", out statusValue) ||
            !String.Equals(Convert.ToString(statusValue, CultureInfo.InvariantCulture), "VERIFIED", StringComparison.Ordinal) ||
            !evidence.TryGetValue("input_geometry_domain_fingerprint", out inputFingerprintValue) ||
            !String.Equals(Convert.ToString(inputFingerprintValue, CultureInfo.InvariantCulture),
                expectedInputDomainFingerprint, StringComparison.Ordinal) ||
            !evidence.TryGetValue("section_output_domain_fingerprint", out outputFingerprintValue) ||
            !evidence.TryGetValue("section_domain_match", out matchValue)) return false;

        Dictionary<string, object> match = matchValue as Dictionary<string, object>;
        if (match == null) return false;
        object matchStatus, matchInputFingerprint, matchOutputFingerprint;
        return match.TryGetValue("status", out matchStatus) &&
            String.Equals(Convert.ToString(matchStatus, CultureInfo.InvariantCulture), "MATCHED", StringComparison.Ordinal) &&
            match.TryGetValue("input_domain_fingerprint", out matchInputFingerprint) &&
            String.Equals(Convert.ToString(matchInputFingerprint, CultureInfo.InvariantCulture),
                expectedInputDomainFingerprint, StringComparison.Ordinal) &&
            match.TryGetValue("output_domain_fingerprint", out matchOutputFingerprint) &&
            String.Equals(Convert.ToString(matchOutputFingerprint, CultureInfo.InvariantCulture),
                Convert.ToString(outputFingerprintValue, CultureInfo.InvariantCulture), StringComparison.Ordinal) &&
            !String.IsNullOrEmpty(Convert.ToString(outputFingerprintValue, CultureInfo.InvariantCulture));
    }

    private static void RequireTargetBody(Part part, Body targetBody)
    {
        if (targetBody == null)
            throw new ArgumentNullException("targetBody", "Unite and Subtract require an explicit target body.");
        Body[] bodies = part.Bodies.ToArray();
        foreach (Body body in bodies)
            if (body != null && body.Tag.Equals(targetBody.Tag)) return;
        throw new ArgumentException("The target body does not belong to the input Part.", "targetBody");
    }

    private static void RequirePart(Part part)
    {
        if (part == null) throw new ArgumentNullException("part");
    }

    private static void RequireAngleEndpoint(double value, string name)
    {
        RequireFinite(value, name);
        if (value < -360.0 || value > 360.0)
            throw new ArgumentOutOfRangeException("request", name + " must be between -360 and 360 degrees.");
    }

    private static bool IsSpanOutsideTolerance(double span)
    {
        return span > MinimumAngleSpanDeg || span < -MinimumAngleSpanDeg;
    }

    private static void RequireFinite(double value, string name)
    {
        if (Double.IsNaN(value) || Double.IsInfinity(value))
            throw new ArgumentOutOfRangeException(name, "Value must be finite.");
    }

    private static double CleanZero(double value)
    {
        return value == 0.0 ? 0.0 : value;
    }

    private static string NumberText(double value)
    {
        RequireFinite(value, "value");
        if (value == 0.0) return "0";
        return value.ToString("R", CultureInfo.InvariantCulture);
    }
}
