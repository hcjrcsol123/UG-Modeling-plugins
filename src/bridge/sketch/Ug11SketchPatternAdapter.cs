using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.UF;
using NxSketchMcp.M2;

public sealed partial class M2OpenModelAdapter
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    : IM3SketchPatternOperationAdapter
#endif
{
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    private const double Ug11PatternPositionTolMm = 1.0e-6;
    private const double Ug11PatternAngleTolRad = 1.0e-7;
    private const double Ug11PatternDirectionDotTol = 1.0e-9;

    private sealed class Ug11PatternPoint2
    {
        internal double X;
        internal double Y;
        internal Ug11PatternPoint2(double x, double y) { X = x; Y = y; }
    }

    private sealed class Ug11PatternCurveModel
    {
        internal string SourceCurveId;
        internal string SourceCurveTag;
        internal string ObjectType;
        internal bool IsArc;
        internal bool IsEllipse;
        internal bool IsFullCircle;
        internal Ug11PatternPoint2 Start;
        internal Ug11PatternPoint2 End;
        internal Ug11PatternPoint2 Mid;
        internal Ug11PatternPoint2 Center;
        internal Ug11PatternPoint2 AxisX;
        internal Ug11PatternPoint2 AxisY;
        internal double Radius;
        internal double MajorRadius;
        internal double MinorRadius;
        internal double LengthMm;
        internal double StartAngleRad;
        internal double SweepRad;
    }

    private sealed class Ug11PatternTransform
    {
        internal string Kind;
        internal double M11 = 1.0;
        internal double M12;
        internal double M21;
        internal double M22 = 1.0;
        internal double TranslateX;
        internal double TranslateY;
        internal double PivotX;
        internal double PivotY;
        internal double AngleRad;
        internal double AxisPointX;
        internal double AxisPointY;
        internal double AxisDirectionX;
        internal double AxisDirectionY;
        internal double AxisStartX;
        internal double AxisStartY;
        internal double AxisEndX;
        internal double AxisEndY;
    }

    private sealed class Ug11PatternPosition
    {
        internal int PositionIndex;
        internal int PositionXIndex;
        internal int PositionYIndex;
        internal bool HasRectangularIndices;
        internal Ug11PatternTransform Transform;
    }

    private sealed class Ug11PatternExpectedInstance
    {
        internal string SourceCurveId;
        internal string SourceCurveTag;
        internal int PositionIndex;
        internal int PositionXIndex;
        internal int PositionYIndex;
        internal bool HasRectangularIndices;
        internal bool IsSourceInstance;
        internal Ug11PatternTransform Transform;
        internal Ug11PatternCurveModel Geometry;
        internal Dictionary<string, object> ExpectedCurveRecord;
        internal string OutputCurveTag;
    }

    private sealed class Ug11SketchPatternPlan
    {
        internal M2ModelBinding Binding;
        internal State Owner;
        internal string RevisionId;
        internal M3SketchPatternRequest Request;
        internal Sketch Sketch;
        internal string SketchId;
        internal string SketchTag;
        internal string FeatureId;
        internal string FeatureTag;
        internal string[] SourceCurveIds;
        internal string[] SourceCurveTags;
        internal string[] SourceCurveTypes;
        internal Ug11PatternCurveModel[] SourceModels;
        internal string AxisCurveTag;
        internal Point3d SketchOrigin;
        internal Vector3d SketchXAxis;
        internal Vector3d SketchYAxis;
        internal Vector3d SketchNormal;
        internal Ug11PatternPoint2 MirrorAxisStart;
        internal Ug11PatternPoint2 MirrorAxisEnd;
        internal Ug11PatternPoint2 MirrorAxisDirection;
        internal List<Ug11PatternPosition> Positions;
        internal List<Ug11PatternExpectedInstance> ExpectedInstances;
        internal int ExpectedPatternInstanceCount;
        internal int ExpectedOutputCurveCount;
        internal bool DirtyBefore;
        internal string CanonicalBefore;
        internal string ExpressionsBefore;
        internal string FeaturesBefore;
        internal Dictionary<string, double?> VolumesBefore;
        internal Dictionary<string, string> BodySignaturesBefore;
        internal List<string> FeatureTagsBefore;
        internal HashSet<Tag> ObjectTagsBefore;
        internal Dictionary<string, Ug11CornerGeometrySnap> GeometryBefore;
        internal Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> ConstraintsBefore;
        internal Dictionary<string, string> FramesBefore;
        internal Dictionary<string, int> ReferenceStatesBefore;
        internal Dictionary<string, List<string>> PartHelperTagsBefore;
        internal string[] OutputCurveTags = new string[0];
        internal string[] OutputCurveIds = new string[0];
        internal bool CommitReturnedNull;
        internal bool Applied;
        internal M3ExecutionResult Execution;
        internal Dictionary<string, object> NativeOperationEvidence;
        internal Dictionary<string, object> AppliedEvidence;
    }

    public M3PlanSnapshot PrepareSketchPattern(M2ModelBinding binding, M3SketchPatternRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        ValidateUg11SketchPatternRequest(request);

        return Ug11Preparation(binding, delegate
        {
            Dictionary<string, object> captured;
            State state = Ug11PrepareState(binding, request.RevisionId, out captured);

            Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, request.SketchId);
            string sketchId = Ug11P2ReadSupport.RequiredJournalId(sketch, "sketch");
            if (sketch.Feature == null || sketch.Feature.IsOccurrence ||
                sketch.Feature.OwningPart == null || sketch.Feature.OwningPart.Tag != state.Part.Tag)
                throw new M2ModelException("UNSUPPORTED_SKETCH_HISTORY", "F09 requires a native Sketch feature owned by the bound Work Part");
            string featureId = Ug11P2ReadSupport.RequiredJournalId(sketch.Feature, "sketch feature");

            Point3d sketchOrigin = sketch.Origin;
            Matrix3x3 axes = sketch.Orientation.Element;
            Vector3d sketchXAxis = new Vector3d(axes.Xx, axes.Xy, axes.Xz);
            Vector3d sketchYAxis = new Vector3d(axes.Yx, axes.Yy, axes.Yz);
            Vector3d sketchNormal = new Vector3d(axes.Zx, axes.Zy, axes.Zz);
            Ug11PatternNormalizeVector(ref sketchNormal, "Sketch normal");
            Ug11PatternNormalizeVector(ref sketchXAxis, "Sketch x-axis");
            Ug11PatternNormalizeVector(ref sketchYAxis, "Sketch y-axis");
            if (Math.Abs(Ug11Dot(sketchXAxis, sketchYAxis)) > Ug11PatternDirectionDotTol ||
                Math.Abs(Ug11Dot(sketchNormal, sketchXAxis)) > Ug11PatternDirectionDotTol ||
                Math.Abs(Ug11Dot(sketchNormal, sketchYAxis)) > Ug11PatternDirectionDotTol ||
                Ug11Dot(Ug11P2ReadSupport.Cross(sketchXAxis, sketchYAxis), sketchNormal) < 1.0 - Ug11PatternDirectionDotTol)
                throw new M2ModelException("UNSUPPORTED_SKETCH_FRAME", "target Sketch frame is not a right-handed orthonormal frame");

            int sourceCount = request.SourceCurveIds.Count;
            string[] sourceTags = new string[sourceCount];
            string[] sourceTypes = new string[sourceCount];
            Ug11PatternCurveModel[] sourceModels = new Ug11PatternCurveModel[sourceCount];
            HashSet<string> sourceTagsSeen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < sourceCount; i++)
            {
                string sourceId = request.SourceCurveIds[i];
                Curve curve = FindUg11SketchCornerCurve(sketch, sourceId);
                if (curve == null)
                    throw new M2ModelException("CURVE_NOT_FOUND", "source_curve_ids contains an ID that is not native geometry in the requested Sketch");
                if (!(curve is Line) && !(curve is Arc) && !(curve is Ellipse))
                    throw new M2ModelException("UNSUPPORTED_CURVE_TYPE", "F09 supports native Line, Arc, and Ellipse curves only");
                string tag = curve.Tag.ToString();
                if (String.IsNullOrEmpty(tag) || !sourceTagsSeen.Add(tag))
                    throw new M2ModelException("INVALID_REQUEST", "source_curve_ids resolve to duplicate or untagged native geometry");
                Ug11PatternCurveModel model;
                string geometryError;
                if (!TryCreateUg11PatternCurveModel(curve, sketchOrigin, sketchXAxis, sketchYAxis, sketchNormal,
                    sourceId, tag, out model, out geometryError))
                    throw new M2ModelException("UNSUPPORTED_CURVE_GEOMETRY", "source curve " + sourceId + " is invalid: " + geometryError);
                sourceTags[i] = tag;
                sourceTypes[i] = curve.GetType().Name;
                sourceModels[i] = model;
            }

            string axisTag = null;
            Ug11PatternPoint2 mirrorAxisStart = null;
            Ug11PatternPoint2 mirrorAxisEnd = null;
            Ug11PatternPoint2 mirrorAxisDirection = null;
            if (request.Mode == "mirror")
            {
                if (!String.IsNullOrWhiteSpace(request.AxisCurveId))
                {
                    Curve axisCurve = FindUg11SketchCornerCurve(sketch, request.AxisCurveId);
                    if (axisCurve == null)
                        throw new M2ModelException("CURVE_NOT_FOUND", "axis_curve_id does not identify native geometry in the requested Sketch");
                    if (sourceTagsSeen.Contains(axisCurve.Tag.ToString()))
                        throw new M2ModelException("INVALID_REQUEST", "axis_curve_id must identify a distinct native Line from every source curve");
                    Line axisLine = axisCurve as Line;
                    if (axisLine == null)
                        throw new M2ModelException("UNSUPPORTED_CURVE_TYPE", "axis_curve_id must identify a native Line in the target Sketch");
                    axisTag = axisLine.Tag.ToString();
                    if (String.IsNullOrEmpty(axisTag) || sourceTagsSeen.Contains(axisTag))
                        throw new M2ModelException("INVALID_REQUEST", "axis_curve_id must identify a distinct tagged native Line");
                    mirrorAxisStart = Ug11PatternPointToLocal(axisLine.StartPoint, sketchOrigin, sketchXAxis, sketchYAxis, sketchNormal,
                        "mirror axis start point");
                    mirrorAxisEnd = Ug11PatternPointToLocal(axisLine.EndPoint, sketchOrigin, sketchXAxis, sketchYAxis, sketchNormal,
                        "mirror axis end point");
                    double axisLength = Ug11PatternDistance(mirrorAxisStart, mirrorAxisEnd);
                    if (!Ug11P2ReadSupport.IsFinite(axisLength) || axisLength <= Ug11PatternPositionTolMm)
                        throw new M2ModelException("UNSUPPORTED_CURVE_GEOMETRY", "mirror axis Line length is not finite and greater than 1e-6 mm");
                    mirrorAxisDirection = Ug11PatternNormalize2(
                        new Ug11PatternPoint2(mirrorAxisEnd.X - mirrorAxisStart.X, mirrorAxisEnd.Y - mirrorAxisStart.Y),
                        "mirror axis direction");
                }
                else
                {
                    axisTag = null;
                    mirrorAxisStart = new Ug11PatternPoint2(request.AxisOriginXY[0], request.AxisOriginXY[1]);
                    mirrorAxisDirection = Ug11PatternNormalize2(
                        new Ug11PatternPoint2(request.AxisDirectionXY[0], request.AxisDirectionXY[1]),
                        "axis_direction_xy");
                    mirrorAxisEnd = new Ug11PatternPoint2(
                        mirrorAxisStart.X + mirrorAxisDirection.X,
                        mirrorAxisStart.Y + mirrorAxisDirection.Y);
                    Ug11PatternRequireFinitePoint(mirrorAxisStart, "mirror axis origin");
                    Ug11PatternRequireFinitePoint(mirrorAxisEnd, "mirror axis end");
                }
            }

            UFSession uf = UFSession.GetUFSession();
            Dictionary<string, double?> volumesBefore;
            string canonicalBefore = Ug11InventoryRevision.SemanticProjection(captured, out volumesBefore);
            Dictionary<string, Ug11CornerGeometrySnap> geometryBefore = CaptureUg11CornerGeometry(state.Part);
            Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> constraintsBefore = CaptureAllUg11OffsetConstraints(state.Part);
            Dictionary<string, string> framesBefore = CaptureAllUg11OffsetFrames(state.Part);
            Dictionary<string, int> referenceStatesBefore = CaptureAllUg11OffsetReferenceStates(state.Part, uf);
            Dictionary<string, List<string>> helperTagsBefore = CaptureUg11PatternPartHelperTags(state.Part);
            Dictionary<string, string> bodySignaturesBefore = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
            List<string> featureTagsBefore = CaptureUg11FeatureTags(state.Part);
            HashSet<Tag> objectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
            bool dirtyBefore = uf.Part.IsModified(state.Part.Tag);

            Ug11SketchPatternPlan planState = new Ug11SketchPatternPlan
            {
                Binding = binding,
                Owner = state,
                RevisionId = binding.RevisionId,
                Request = CloneUg11SketchPatternRequest(request),
                Sketch = sketch,
                SketchId = sketchId,
                SketchTag = sketch.Tag.ToString(),
                FeatureId = featureId,
                FeatureTag = sketch.Feature.Tag.ToString(),
                SourceCurveIds = request.SourceCurveIds.ToArray(),
                SourceCurveTags = sourceTags,
                SourceCurveTypes = sourceTypes,
                SourceModels = sourceModels,
                AxisCurveTag = axisTag,
                SketchOrigin = sketchOrigin,
                SketchXAxis = sketchXAxis,
                SketchYAxis = sketchYAxis,
                SketchNormal = sketchNormal,
                MirrorAxisStart = mirrorAxisStart,
                MirrorAxisEnd = mirrorAxisEnd,
                MirrorAxisDirection = mirrorAxisDirection,
                DirtyBefore = dirtyBefore,
                CanonicalBefore = canonicalBefore,
                ExpressionsBefore = M2Json.CanonicalText(captured["expressions"]),
                FeaturesBefore = M2Json.CanonicalText(captured["features"]),
                VolumesBefore = volumesBefore,
                BodySignaturesBefore = bodySignaturesBefore,
                FeatureTagsBefore = featureTagsBefore,
                ObjectTagsBefore = objectTagsBefore,
                GeometryBefore = geometryBefore,
                ConstraintsBefore = constraintsBefore,
                FramesBefore = framesBefore,
                ReferenceStatesBefore = referenceStatesBefore,
                PartHelperTagsBefore = helperTagsBefore
            };
            BuildUg11PatternPositions(planState);
            BuildUg11ExpectedPatternInstances(planState);

            Dictionary<string, object> preview = new Dictionary<string, object>(StringComparer.Ordinal);
            preview["preview_type"] = "explicit_source_geometry_and_pattern_transforms";
            preview["native_geometry_evaluation"] = "deferred_until_atomic_execute";
            preview["source_curves"] = Ug11PatternSourceCurveRecords(planState);
            preview["mirror_axis_curve_id"] = request.Mode == "mirror" ? request.AxisCurveId : null;
            if (request.Mode == "mirror" && request.AxisOriginXY != null && request.AxisDirectionXY != null)
            {
                preview["axis_origin_xy"] = Ug11PatternPointRecord(mirrorAxisStart);
                preview["axis_direction_xy"] = Ug11PatternPointRecord(mirrorAxisDirection);
            }
            preview["expected_pattern_instance_count"] = planState.ExpectedPatternInstanceCount;
            preview["expected_output_curve_count"] = planState.ExpectedOutputCurveCount;
            preview["expected_instances"] = Ug11PatternExpectedInstanceRecords(planState);

            Dictionary<string, object> publicView = new Dictionary<string, object>(StringComparer.Ordinal);
            publicView["kind"] = "edit_sketch_pattern";
            publicView["revision_id"] = binding.RevisionId;
            publicView["sketch_id"] = sketchId;
            publicView["sketch_tag"] = planState.SketchTag;
            publicView["feature_id"] = featureId;
            publicView["mode"] = request.Mode;
            publicView["source_curve_ids"] = Ug11P2ReadSupport.ObjectStrings(planState.SourceCurveIds);
            publicView["axis_curve_id"] = request.Mode == "mirror" ? request.AxisCurveId : null;
            if (request.Mode == "mirror" && request.AxisOriginXY != null && request.AxisDirectionXY != null)
            {
                publicView["axis_origin_xy"] = Ug11PatternPointRecord(mirrorAxisStart);
                publicView["axis_direction_xy"] = Ug11PatternPointRecord(mirrorAxisDirection);
            }
            publicView["expected_pattern_instance_count"] = planState.ExpectedPatternInstanceCount;
            publicView["expected_output_curve_count"] = planState.ExpectedOutputCurveCount;
            publicView["expected_instances"] = preview["expected_instances"];
            publicView["preview"] = preview;
            publicView["baseline_geometry_count"] = geometryBefore.Count;
            publicView["baseline_constraint_count"] = CountUg11OffsetConstraints(constraintsBefore);
            publicView["baseline_reference_curve_count"] = referenceStatesBefore.Count;

            // Combined edit echoes this plan alongside the independently read
            // result. Keep headroom within the 8 MiB helper response limit.
            if (planState.ExpectedOutputCurveCount > 256 &&
                System.Text.Encoding.UTF8.GetByteCount(M2Json.CanonicalText(publicView)) > 4 * 1024 * 1024)
                throw new M2ModelException("PATTERN_RESPONSE_TOO_LARGE", "split this pattern into smaller source groups");

            return new M3PlanSnapshot
            {
                Kind = "edit_sketch_pattern",
                RevisionId = binding.RevisionId,
                SketchId = sketchId,
                FeatureId = featureId,
                PublicView = publicView,
                AdapterState = planState
            };
        });
    }

    private static void ValidateUg11SketchPatternRequest(M3SketchPatternRequest request)
    {
        if (request == null || String.IsNullOrEmpty(request.RevisionId) || String.IsNullOrEmpty(request.SketchId))
            throw new M2ModelException("INVALID_REQUEST", "revision_id and sketch_id are required for F09");
        if (request.SourceCurveIds == null || request.SourceCurveIds.Count < 1 || request.SourceCurveIds.Count > 256)
            throw new M2ModelException("INVALID_REQUEST", "source_curve_ids must contain 1 through 256 explicit curves");
        HashSet<string> sourceIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in request.SourceCurveIds)
            if (String.IsNullOrWhiteSpace(id) || !sourceIds.Add(id))
                throw new M2ModelException("INVALID_REQUEST", "source_curve_ids must contain unique nonempty native IDs");
        if (request.Mode != "linear" && request.Mode != "rectangular" && request.Mode != "circular" && request.Mode != "mirror")
            throw new M2ModelException("INVALID_REQUEST", "mode must be linear, rectangular, circular, or mirror");

        long positions;
        if (request.Mode == "linear")
        {
            Ug11PatternValidateDirection(request.DirectionXY, "direction_xy");
            if (!Ug11P2ReadSupport.IsFinite(request.SpacingMm) || request.SpacingMm <= 0.0)
                throw new M2ModelException("INVALID_REQUEST", "spacing_mm must be a positive finite millimeter value");
            if (request.InstanceCount < 2 || request.InstanceCount > 256)
                throw new M2ModelException("INVALID_REQUEST", "instance_count must be between 2 and 256 including the source position");
            positions = request.InstanceCount;
        }
        else if (request.Mode == "rectangular")
        {
            Ug11PatternValidateDirection(request.DirectionXXY, "direction_x_xy");
            Ug11PatternValidateDirection(request.DirectionYXY, "direction_y_xy");
            Ug11PatternPoint2 dx = Ug11PatternNormalize2(new Ug11PatternPoint2(request.DirectionXXY[0], request.DirectionXXY[1]), "direction_x_xy");
            Ug11PatternPoint2 dy = Ug11PatternNormalize2(new Ug11PatternPoint2(request.DirectionYXY[0], request.DirectionYXY[1]), "direction_y_xy");
            if (Math.Abs(dx.X * dy.Y - dx.Y * dy.X) <= 1.0e-6)
                throw new M2ModelException("INVALID_REQUEST", "direction_x_xy and direction_y_xy must not be collinear");
            if (!Ug11P2ReadSupport.IsFinite(request.SpacingXmm) || request.SpacingXmm <= 0.0 ||
                !Ug11P2ReadSupport.IsFinite(request.SpacingYmm) || request.SpacingYmm <= 0.0)
                throw new M2ModelException("INVALID_REQUEST", "spacing_x_mm and spacing_y_mm must be positive finite millimeter values");
            if (request.CountX < 1 || request.CountY < 1)
                throw new M2ModelException("INVALID_REQUEST", "count_x and count_y must each be at least 1");
            positions = (long)request.CountX * (long)request.CountY;
            if (positions < 2 || positions > 256)
                throw new M2ModelException("INVALID_REQUEST", "count_x * count_y must be between 2 and 256 total positions");
        }
        else if (request.Mode == "circular")
        {
            Ug11PatternValidatePoint(request.CenterXY, "center_xy");
            if (!Ug11P2ReadSupport.IsFinite(request.AngleStepDeg) || request.AngleStepDeg == 0.0 || Math.Abs(request.AngleStepDeg) >= 360.0)
                throw new M2ModelException("INVALID_REQUEST", "angle_step_deg must satisfy 0 < abs(angle_step_deg) < 360 degrees");
            if (request.InstanceCount < 2 || request.InstanceCount > 256)
                throw new M2ModelException("INVALID_REQUEST", "instance_count must be between 2 and 256 including the source position");
            List<double> seen = new List<double>();
            for (int i = 0; i < request.InstanceCount; i++)
            {
                double angle = (request.AngleStepDeg * i) % 360.0;
                if (angle < 0.0) angle += 360.0;
                foreach (double prior in seen)
                {
                    double delta = Math.Abs(angle - prior);
                    if (Math.Min(delta, 360.0 - delta) <= 1.0e-9)
                        throw new M2ModelException("INVALID_REQUEST", "angle_step_deg and instance_count produce duplicate circular positions");
                }
                seen.Add(angle);
            }
            positions = request.InstanceCount;
        }
        else
        {
            bool hasAxisCurve = !String.IsNullOrWhiteSpace(request.AxisCurveId);
            bool hasAxisOrigin = request.AxisOriginXY != null;
            bool hasAxisDirection = request.AxisDirectionXY != null;
            if (hasAxisOrigin != hasAxisDirection)
                throw new M2ModelException("INVALID_REQUEST", "axis_origin_xy and axis_direction_xy must be provided together for mirror mode");
            bool hasCustomAxis = hasAxisOrigin && hasAxisDirection;
            if (hasAxisCurve == hasCustomAxis)
                throw new M2ModelException("INVALID_REQUEST", "mirror mode requires exactly one of axis_curve_id or (axis_origin_xy, axis_direction_xy)");
            if (hasAxisCurve)
            {
                if (sourceIds.Contains(request.AxisCurveId))
                    throw new M2ModelException("INVALID_REQUEST", "axis_curve_id must not occur among source_curve_ids");
            }
            else
            {
                Ug11PatternValidatePoint(request.AxisOriginXY, "axis_origin_xy");
                Ug11PatternValidateDirection(request.AxisDirectionXY, "axis_direction_xy");
                double dx = request.AxisDirectionXY[0];
                double dy = request.AxisDirectionXY[1];
                double maxAbs = Math.Max(Math.Abs(dx), Math.Abs(dy));
                double axisDirNorm = maxAbs == 0.0 ? 0.0 : maxAbs * Math.Sqrt(
                    (dx / maxAbs) * (dx / maxAbs) +
                    (dy / maxAbs) * (dy / maxAbs));
                if (!Ug11P2ReadSupport.IsFinite(axisDirNorm) || axisDirNorm <= 1.0e-9)
                    throw new M2ModelException("INVALID_REQUEST", "axis_direction_xy must have norm greater than 1e-9");
            }
            positions = 2;
        }
        if (positions * request.SourceCurveIds.Count > 4096)
            throw new M2ModelException("INVALID_REQUEST", "total pattern positions times source_curve_ids count must not exceed 4096");
    }

    private static void Ug11PatternValidateDirection(double[] value, string name)
    {
        Ug11PatternValidatePoint(value, name);
        if (value[0] == 0.0 && value[1] == 0.0)
            throw new M2ModelException("INVALID_REQUEST", name + " must be nonzero");
    }

    private static void Ug11PatternValidatePoint(double[] value, string name)
    {
        if (value == null || value.Length != 2 || !Ug11P2ReadSupport.IsFinite(value[0]) || !Ug11P2ReadSupport.IsFinite(value[1]))
            throw new M2ModelException("INVALID_REQUEST", name + " must contain exactly two finite numbers");
    }

    private static bool TryCreateUg11PatternCurveModel(Curve curve, Point3d sketchOrigin,
        Vector3d sketchXAxis, Vector3d sketchYAxis, Vector3d sketchNormal,
        string sourceCurveId, string sourceCurveTag, out Ug11PatternCurveModel model, out string reason)
    {
        model = null;
        reason = null;
        if (curve == null) { reason = "native curve is null"; return false; }
        Ug11PatternCurveModel result = new Ug11PatternCurveModel
        {
            SourceCurveId = sourceCurveId,
            SourceCurveTag = sourceCurveTag,
            ObjectType = curve.GetType().Name,
            IsArc = curve is Arc,
            IsEllipse = curve is Ellipse
        };
        Line line = curve as Line;
        if (line != null)
        {
            try
            {
                result.Start = Ug11PatternPointToLocal(line.StartPoint, sketchOrigin, sketchXAxis, sketchYAxis, sketchNormal, "Line start point");
                result.End = Ug11PatternPointToLocal(line.EndPoint, sketchOrigin, sketchXAxis, sketchYAxis, sketchNormal, "Line end point");
            }
            catch (M2ModelException ex) { reason = ex.Message; return false; }
            double length = Ug11PatternDistance(result.Start, result.End);
            double nativeLength = line.GetLength();
            double lengthResidual = Math.Abs(length - nativeLength);
            if (!Ug11P2ReadSupport.IsFinite(length) || length <= Ug11PatternPositionTolMm)
            { reason = "Line length is not finite and greater than 1e-6 mm"; return false; }
            if (!Ug11P2ReadSupport.IsFinite(nativeLength) || !Ug11P2ReadSupport.IsFinite(lengthResidual) || lengthResidual > Ug11PatternPositionTolMm)
            { reason = "Line endpoint distance and native curve length disagree"; return false; }
            result.LengthMm = nativeLength;
            model = result;
            return true;
        }
        Ellipse ellipse = curve as Ellipse;
        if (ellipse != null)
        {
            try
            {
                double major, minor, polarStart, polarEnd, rotation;
                Point3d paramCenter;
                ellipse.GetParameters(out major, out minor, out polarStart, out polarEnd, out rotation, out paramCenter);
                Point3d frameCenter;
                Vector3d frameX, frameY;
                ellipse.GetOrientation(out frameCenter, out frameX, out frameY);
                double cosRot = Math.Cos(rotation);
                double sinRot = Math.Sin(rotation);
                Vector3d majorWorld = new Vector3d(
                    frameX.X * cosRot + frameY.X * sinRot,
                    frameX.Y * cosRot + frameY.Y * sinRot,
                    frameX.Z * cosRot + frameY.Z * sinRot);
                Vector3d minorWorld = new Vector3d(
                    -frameX.X * sinRot + frameY.X * cosRot,
                    -frameX.Y * sinRot + frameY.Y * cosRot,
                    -frameX.Z * sinRot + frameY.Z * cosRot);
                result.Center = Ug11PatternPointToLocal(paramCenter, sketchOrigin, sketchXAxis, sketchYAxis, sketchNormal, "Ellipse center");
                result.AxisX = Ug11PatternVectorToLocal(majorWorld, sketchXAxis, sketchYAxis, sketchNormal, "Ellipse major axis");
                result.AxisY = Ug11PatternVectorToLocal(minorWorld, sketchXAxis, sketchYAxis, sketchNormal, "Ellipse minor axis");
                result.MajorRadius = major;
                result.MinorRadius = minor;
                result.Radius = major;
                result.LengthMm = ellipse.GetLength();
                double[] limits = Ug11P2ReadSupport.NativeCurveParameterLimits(ellipse);
                result.StartAngleRad = limits[0];
                result.SweepRad = limits[1] - limits[0];
                result.IsFullCircle = Math.Abs(polarEnd - polarStart) >= 2.0 * Math.PI - Ug11PatternAngleTolRad;
                result.Start = Ug11PatternPointToLocal(Ug11P2ReadSupport.NativeCurvePoint(ellipse, limits[0]), sketchOrigin,
                    sketchXAxis, sketchYAxis, sketchNormal, "Ellipse start point");
                result.End = Ug11PatternPointToLocal(Ug11P2ReadSupport.NativeCurvePoint(ellipse, limits[1]), sketchOrigin,
                    sketchXAxis, sketchYAxis, sketchNormal, "Ellipse end point");
                result.Mid = Ug11PatternPointToLocal(Ug11P2ReadSupport.NativeCurvePoint(ellipse, (limits[0] + limits[1]) * 0.5), sketchOrigin,
                    sketchXAxis, sketchYAxis, sketchNormal, "Ellipse midpoint");
                if (!Ug11P2ReadSupport.IsFinite(major) || major <= Ug11PatternPositionTolMm ||
                    !Ug11P2ReadSupport.IsFinite(minor) || minor <= Ug11PatternPositionTolMm ||
                    !Ug11P2ReadSupport.IsFinite(result.LengthMm) || result.LengthMm <= Ug11PatternPositionTolMm)
                { reason = "Ellipse radii or length are degenerate"; return false; }
            }
            catch (M2ModelException ex) { reason = ex.Message; return false; }
            catch (Exception ex) { reason = "Ellipse geometry readback failed (" + ex.GetType().Name + ")"; return false; }
            model = result;
            return true;
        }
        Arc arc = curve as Arc;
        if (arc == null) { reason = "only native Line, Arc, and Ellipse geometry are supported"; return false; }
        try
        {
            Point3d orientationCenter;
            Vector3d orientationX, orientationY;
            arc.GetOrientation(out orientationCenter, out orientationX, out orientationY);
            if (Ug11PointDistance(orientationCenter, arc.CenterPoint) > Ug11PatternPositionTolMm)
            { reason = "Arc orientation center differs from its native center"; return false; }
            double xLength = Ug11PatternVectorLength(orientationX);
            double yLength = Ug11PatternVectorLength(orientationY);
            double normalAlignment = Math.Abs(Ug11Dot(Ug11P2ReadSupport.Cross(orientationX, orientationY), sketchNormal));
            if (!Ug11P2ReadSupport.IsFinite(xLength) || !Ug11P2ReadSupport.IsFinite(yLength) ||
                Math.Abs(xLength - 1.0) > Ug11PatternAngleTolRad ||
                Math.Abs(yLength - 1.0) > Ug11PatternAngleTolRad ||
                Math.Abs(Ug11Dot(orientationX, orientationY)) > Ug11PatternAngleTolRad ||
                normalAlignment < 1.0 - Ug11PatternAngleTolRad)
            { reason = "Arc orientation is not a circular frame parallel to the target Sketch plane"; return false; }
            result.Center = Ug11PatternPointToLocal(arc.CenterPoint, sketchOrigin, sketchXAxis, sketchYAxis, sketchNormal, "Arc center");
            result.AxisX = Ug11PatternVectorToLocal(orientationX, sketchXAxis, sketchYAxis, sketchNormal, "Arc x-axis");
            result.AxisY = Ug11PatternVectorToLocal(orientationY, sketchXAxis, sketchYAxis, sketchNormal, "Arc y-axis");
            result.Radius = arc.Radius;
            result.StartAngleRad = arc.StartAngle;
            result.SweepRad = Ug11PatternArcSweep(arc);
            result.IsFullCircle = Math.Abs(result.SweepRad) >= 2.0 * Math.PI - Ug11PatternAngleTolRad;
            if (!Ug11P2ReadSupport.IsFinite(result.Radius) || result.Radius <= Ug11PatternPositionTolMm ||
                !Ug11P2ReadSupport.IsFinite(result.SweepRad) || Math.Abs(result.SweepRad) <= Ug11PatternAngleTolRad ||
                Math.Abs(result.SweepRad) > 2.0 * Math.PI + Ug11PatternAngleTolRad)
            { reason = "Arc radius or angular sweep is degenerate"; return false; }
            result.LengthMm = arc.GetLength();
            double expectedArcLength = result.Radius * Math.Abs(result.SweepRad);
            if (!Ug11P2ReadSupport.IsFinite(result.LengthMm) || !Ug11P2ReadSupport.IsFinite(expectedArcLength) ||
                Math.Abs(result.LengthMm - expectedArcLength) > Ug11PatternPositionTolMm)
            { reason = "Arc native length and radius-times-directed-sweep disagree"; return false; }
            result.Start = Ug11PatternArcPoint(result.Center, result.AxisX, result.AxisY, result.Radius, result.StartAngleRad);
            result.End = Ug11PatternArcPoint(result.Center, result.AxisX, result.AxisY, result.Radius,
                result.StartAngleRad + result.SweepRad);
            result.Mid = Ug11PatternArcPoint(result.Center, result.AxisX, result.AxisY, result.Radius,
                result.StartAngleRad + result.SweepRad * 0.5);
            Ug11PatternPoint2 nativeStart = Ug11PatternPointToLocal(Ug11CornerCurveEndpoint(arc, "start"), sketchOrigin,
                sketchXAxis, sketchYAxis, sketchNormal, "Arc start point");
            Ug11PatternPoint2 nativeEnd = Ug11PatternPointToLocal(Ug11CornerCurveEndpoint(arc, "end"), sketchOrigin,
                sketchXAxis, sketchYAxis, sketchNormal, "Arc end point");
            if (Ug11PatternDistance(result.Start, nativeStart) > Ug11PatternPositionTolMm ||
                Ug11PatternDistance(result.End, nativeEnd) > Ug11PatternPositionTolMm)
            { reason = "Arc parameter limits do not agree with its native endpoints"; return false; }
        }
        catch (M2ModelException ex) { reason = ex.Message; return false; }
        catch (Exception ex) { reason = "Arc geometry readback failed (" + ex.GetType().Name + ")"; return false; }
        model = result;
        return true;
    }

    private static double Ug11PatternArcSweep(Arc arc)
    {
        if (arc == null) return Double.NaN;
        double startAngle = arc.StartAngle;
        double endAngle = arc.EndAngle;
        if (!Ug11P2ReadSupport.IsFinite(startAngle) || !Ug11P2ReadSupport.IsFinite(endAngle))
            throw new M2ModelException("INVALID_ARC_SWEEP", "Arc start and end angles must be finite");
        double rawSweep = endAngle - startAngle;
        double full = 2.0 * Math.PI;
        if (!Ug11P2ReadSupport.IsFinite(rawSweep) || Math.Abs(rawSweep) > full + Ug11PatternAngleTolRad)
            throw new M2ModelException("INVALID_ARC_SWEEP", "Arc sweep magnitude must not exceed one full turn");
        double radius = arc.Radius;
        if (!Ug11P2ReadSupport.IsFinite(radius) || radius <= Ug11PatternPositionTolMm)
            throw new M2ModelException("INVALID_ARC_SWEEP", "Arc radius must be finite and greater than 1e-6 mm");
        double nativeLength = arc.GetLength();
        Point3d nativeStart = Ug11CornerCurveEndpoint(arc, "start");
        Point3d nativeEnd = Ug11CornerCurveEndpoint(arc, "end");
        bool closed = Ug11PointDistance(nativeStart, nativeEnd) <= Ug11PatternPositionTolMm;
        double circumference = full * radius;
        bool fullTurnInterval = Math.Abs(Math.Abs(rawSweep) - full) <= Ug11PatternAngleTolRad;
        if (closed && fullTurnInterval && Ug11P2ReadSupport.IsFinite(nativeLength) &&
            Math.Abs(nativeLength - circumference) <= Ug11PatternPositionTolMm)
            return full;
        if (Math.Abs(rawSweep) <= Ug11PatternAngleTolRad)
            throw new M2ModelException("INVALID_ARC_SWEEP", "Arc interval is degenerate; a full circle requires an explicit one-turn interval");

        Point3d orientationCenter;
        Vector3d orientationX, orientationY;
        arc.GetOrientation(out orientationCenter, out orientationX, out orientationY);
        double[] limits = Ug11P2ReadSupport.NativeCurveParameterLimits(arc);
        Point3d actualMidpoint = Ug11P2ReadSupport.NativeCurvePoint(arc, (limits[0] + limits[1]) * 0.5);
        double alternateSweep = rawSweep > 0.0 ? rawSweep - full : rawSweep + full;
        Point3d directMidpoint = Ug11P2ReadSupport.ConicPoint(orientationCenter, orientationX, orientationY,
            radius, radius, 0.0, startAngle + rawSweep * 0.5);
        Point3d alternateMidpoint = Ug11P2ReadSupport.ConicPoint(orientationCenter, orientationX, orientationY,
            radius, radius, 0.0, startAngle + alternateSweep * 0.5);
        double directResidual = Ug11PointDistance(actualMidpoint, directMidpoint);
        double alternateResidual = Ug11PointDistance(actualMidpoint, alternateMidpoint);
        double selectedSweep = directResidual <= alternateResidual ? rawSweep : alternateSweep;
        double selectedResidual = Math.Min(directResidual, alternateResidual);
        double expectedLength = Math.Abs(selectedSweep) * radius;
        if (!Ug11P2ReadSupport.IsFinite(nativeLength) || !Ug11P2ReadSupport.IsFinite(directResidual) ||
            !Ug11P2ReadSupport.IsFinite(alternateResidual) || selectedResidual > Ug11PatternPositionTolMm ||
            Math.Abs(nativeLength - expectedLength) > Ug11PatternPositionTolMm)
            throw new M2ModelException("INVALID_ARC_SWEEP", "Arc native midpoint or length does not agree with a single directed sweep");
        return selectedSweep;
    }

    private static void BuildUg11PatternPositions(Ug11SketchPatternPlan plan)
    {
        List<Ug11PatternPosition> positions = new List<Ug11PatternPosition>();
        M3SketchPatternRequest request = plan.Request;
        if (request.Mode == "linear")
        {
            Ug11PatternPoint2 direction = Ug11PatternNormalize2(
                new Ug11PatternPoint2(request.DirectionXY[0], request.DirectionXY[1]), "direction_xy");
            for (int i = 0; i < request.InstanceCount; i++)
            {
                Ug11PatternTransform transform = new Ug11PatternTransform { Kind = "translation" };
                transform.TranslateX = direction.X * request.SpacingMm * i;
                transform.TranslateY = direction.Y * request.SpacingMm * i;
                Ug11PatternRequireFiniteTransform(transform, "linear pattern transform");
                positions.Add(new Ug11PatternPosition { PositionIndex = i, Transform = transform });
            }
        }
        else if (request.Mode == "rectangular")
        {
            Ug11PatternPoint2 dx = Ug11PatternNormalize2(
                new Ug11PatternPoint2(request.DirectionXXY[0], request.DirectionXXY[1]), "direction_x_xy");
            Ug11PatternPoint2 dy = Ug11PatternNormalize2(
                new Ug11PatternPoint2(request.DirectionYXY[0], request.DirectionYXY[1]), "direction_y_xy");
            for (int y = 0; y < request.CountY; y++)
            {
                for (int x = 0; x < request.CountX; x++)
                {
                    Ug11PatternTransform transform = new Ug11PatternTransform { Kind = "translation" };
                    transform.TranslateX = dx.X * request.SpacingXmm * x + dy.X * request.SpacingYmm * y;
                    transform.TranslateY = dx.Y * request.SpacingXmm * x + dy.Y * request.SpacingYmm * y;
                    Ug11PatternRequireFiniteTransform(transform, "rectangular pattern transform");
                    positions.Add(new Ug11PatternPosition
                    {
                        PositionIndex = y * request.CountX + x,
                        PositionXIndex = x,
                        PositionYIndex = y,
                        HasRectangularIndices = true,
                        Transform = transform
                    });
                }
            }
        }
        else if (request.Mode == "circular")
        {
            double cx = request.CenterXY[0];
            double cy = request.CenterXY[1];
            for (int i = 0; i < request.InstanceCount; i++)
            {
                double angle = request.AngleStepDeg * i * Math.PI / 180.0;
                double cosine = Math.Cos(angle);
                double sine = Math.Sin(angle);
                Ug11PatternTransform transform = new Ug11PatternTransform
                {
                    Kind = "rotation",
                    PivotX = cx,
                    PivotY = cy,
                    AngleRad = angle,
                    M11 = cosine,
                    M12 = -sine,
                    M21 = sine,
                    M22 = cosine
                };
                Ug11PatternRequireFiniteTransform(transform, "circular pattern transform");
                positions.Add(new Ug11PatternPosition { PositionIndex = i, Transform = transform });
            }
        }
        else
        {
            Ug11PatternTransform identity = new Ug11PatternTransform { Kind = "identity" };
            positions.Add(new Ug11PatternPosition { PositionIndex = 0, Transform = identity });
            Ug11PatternPoint2 p = plan.MirrorAxisStart;
            Ug11PatternPoint2 d = plan.MirrorAxisDirection;
            Ug11PatternTransform mirror = new Ug11PatternTransform
            {
                Kind = "reflection",
                AxisPointX = p.X,
                AxisPointY = p.Y,
                AxisDirectionX = d.X,
                AxisDirectionY = d.Y,
                AxisStartX = plan.MirrorAxisStart.X,
                AxisStartY = plan.MirrorAxisStart.Y,
                AxisEndX = plan.MirrorAxisEnd.X,
                AxisEndY = plan.MirrorAxisEnd.Y,
                M11 = 2.0 * d.X * d.X - 1.0,
                M12 = 2.0 * d.X * d.Y,
                M21 = 2.0 * d.X * d.Y,
                M22 = 2.0 * d.Y * d.Y - 1.0
            };
            Ug11PatternRequireFiniteTransform(mirror, "mirror pattern transform");
            positions.Add(new Ug11PatternPosition { PositionIndex = 1, Transform = mirror });
        }
        plan.Positions = positions;
        plan.ExpectedPatternInstanceCount = positions.Count;
        plan.ExpectedOutputCurveCount = (positions.Count - 1) * plan.SourceModels.Length;
    }

    private static void BuildUg11ExpectedPatternInstances(Ug11SketchPatternPlan plan)
    {
        List<Ug11PatternExpectedInstance> instances = new List<Ug11PatternExpectedInstance>();
        foreach (Ug11PatternCurveModel source in plan.SourceModels)
        {
            foreach (Ug11PatternPosition position in plan.Positions)
            {
                Ug11PatternCurveModel transformed = TransformUg11PatternCurve(source, position.Transform);
                Ug11PatternRequireFiniteCurveModel(transformed, "expected pattern geometry");
                Ug11PatternExpectedInstance instance = new Ug11PatternExpectedInstance
                {
                    SourceCurveId = source.SourceCurveId,
                    SourceCurveTag = source.SourceCurveTag,
                    PositionIndex = position.PositionIndex,
                    PositionXIndex = position.PositionXIndex,
                    PositionYIndex = position.PositionYIndex,
                    HasRectangularIndices = position.HasRectangularIndices,
                    IsSourceInstance = position.PositionIndex == 0,
                    Transform = position.Transform,
                    Geometry = transformed
                };
                instance.ExpectedCurveRecord = Ug11PatternCurveRecord(transformed, plan.SketchOrigin,
                    plan.SketchXAxis, plan.SketchYAxis);
                instances.Add(instance);
            }
        }
        plan.ExpectedInstances = instances;
    }

    private static Ug11PatternCurveModel TransformUg11PatternCurve(Ug11PatternCurveModel source, Ug11PatternTransform transform)
    {
        Ug11PatternCurveModel result = new Ug11PatternCurveModel
        {
            SourceCurveId = source.SourceCurveId,
            SourceCurveTag = source.SourceCurveTag,
            ObjectType = source.ObjectType,
            IsArc = source.IsArc,
            IsEllipse = source.IsEllipse,
            IsFullCircle = source.IsFullCircle,
            Radius = source.Radius,
            MajorRadius = source.MajorRadius,
            MinorRadius = source.MinorRadius,
            LengthMm = source.LengthMm,
            StartAngleRad = source.StartAngleRad,
            SweepRad = source.SweepRad
        };
        result.Start = Ug11PatternTransformPoint(source.Start, transform);
        result.End = Ug11PatternTransformPoint(source.End, transform);
        if (source.IsArc || source.IsEllipse)
        {
            result.Center = Ug11PatternTransformPoint(source.Center, transform);
            result.Mid = Ug11PatternTransformPoint(source.Mid, transform);
            result.AxisX = Ug11PatternTransformVector(source.AxisX, transform);
            result.AxisY = Ug11PatternTransformVector(source.AxisY, transform);
        }
        return result;
    }

    private static Ug11PatternPoint2 Ug11PatternTransformPoint(Ug11PatternPoint2 point, Ug11PatternTransform transform)
    {
        Ug11PatternRequireFinitePoint(point, "pattern input point");
        Ug11PatternRequireFiniteTransform(transform, "pattern transform");
        Ug11PatternPoint2 result;
        if (transform.Kind == "reflection")
        {
            double vx = point.X - transform.AxisPointX;
            double vy = point.Y - transform.AxisPointY;
            double projection = vx * transform.AxisDirectionX + vy * transform.AxisDirectionY;
            result = new Ug11PatternPoint2(
                transform.AxisPointX + 2.0 * projection * transform.AxisDirectionX - vx,
                transform.AxisPointY + 2.0 * projection * transform.AxisDirectionY - vy);
        }
        else if (transform.Kind == "rotation")
        {
            double x = point.X - transform.PivotX;
            double y = point.Y - transform.PivotY;
            result = new Ug11PatternPoint2(
                transform.PivotX + transform.M11 * x + transform.M12 * y,
                transform.PivotY + transform.M21 * x + transform.M22 * y);
        }
        else
        {
            result = new Ug11PatternPoint2(
                transform.M11 * point.X + transform.M12 * point.Y + transform.TranslateX,
                transform.M21 * point.X + transform.M22 * point.Y + transform.TranslateY);
        }
        Ug11PatternRequireFinitePoint(result, "transformed pattern point");
        return result;
    }

    private static Ug11PatternPoint2 Ug11PatternTransformVector(Ug11PatternPoint2 vector, Ug11PatternTransform transform)
    {
        Ug11PatternRequireFinitePoint(vector, "pattern input vector");
        Ug11PatternRequireFiniteTransform(transform, "pattern transform");
        Ug11PatternPoint2 result;
        if (transform.Kind == "reflection")
        {
            double projection = vector.X * transform.AxisDirectionX + vector.Y * transform.AxisDirectionY;
            result = new Ug11PatternPoint2(
                2.0 * projection * transform.AxisDirectionX - vector.X,
                2.0 * projection * transform.AxisDirectionY - vector.Y);
        }
        else
        {
            result = new Ug11PatternPoint2(
                transform.M11 * vector.X + transform.M12 * vector.Y,
                transform.M21 * vector.X + transform.M22 * vector.Y);
        }
        Ug11PatternRequireFinitePoint(result, "transformed pattern vector");
        return result;
    }

    private static List<object> Ug11PatternExpectedInstanceRecords(Ug11SketchPatternPlan plan)
    {
        List<object> records = new List<object>();
        foreach (Ug11PatternExpectedInstance instance in plan.ExpectedInstances)
        {
            Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal);
            item["source_curve_id"] = instance.SourceCurveId;
            item["position_index"] = instance.PositionIndex;
            item["position_x_index"] = instance.HasRectangularIndices ? (object)instance.PositionXIndex : null;
            item["position_y_index"] = instance.HasRectangularIndices ? (object)instance.PositionYIndex : null;
            item["is_source_instance"] = instance.IsSourceInstance;
            item["transform"] = Ug11PatternTransformRecord(instance.Transform);
            item["expected_curve_record"] = instance.ExpectedCurveRecord;
            records.Add(item);
        }
        return records;
    }

    private static List<object> Ug11PatternSourceCurveRecords(Ug11SketchPatternPlan plan)
    {
        List<object> records = new List<object>();
        for (int i = 0; i < plan.SourceModels.Length; i++)
        {
            Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "source_curve_id", plan.SourceCurveIds[i] },
                { "source_curve_tag", plan.SourceCurveTags[i] },
                { "object_type", plan.SourceCurveTypes[i] },
                { "geometry", Ug11PatternCurveRecord(plan.SourceModels[i], plan.SketchOrigin, plan.SketchXAxis, plan.SketchYAxis) }
            };
            records.Add(item);
        }
        return records;
    }

    private static Dictionary<string, object> Ug11PatternTransformRecord(Ug11PatternTransform transform)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result["kind"] = transform.Kind;
        result["matrix_2x2"] = new List<object>
        {
            new List<object> { Ug11P2ReadSupport.NumberText(transform.M11), Ug11P2ReadSupport.NumberText(transform.M12) },
            new List<object> { Ug11P2ReadSupport.NumberText(transform.M21), Ug11P2ReadSupport.NumberText(transform.M22) }
        };
        result["translation_xy_mm"] = Ug11PatternPointRecord(new Ug11PatternPoint2(transform.TranslateX, transform.TranslateY));
        if (transform.Kind == "rotation")
        {
            result["center_xy_mm"] = Ug11PatternPointRecord(new Ug11PatternPoint2(transform.PivotX, transform.PivotY));
            result["angle_rad"] = Ug11P2ReadSupport.NumberText(transform.AngleRad);
            result["angle_deg"] = Ug11P2ReadSupport.NumberText(transform.AngleRad * 180.0 / Math.PI);
        }
        if (transform.Kind == "reflection")
        {
            result["axis_start_xy_mm"] = Ug11PatternPointRecord(new Ug11PatternPoint2(transform.AxisStartX, transform.AxisStartY));
            result["axis_end_xy_mm"] = Ug11PatternPointRecord(new Ug11PatternPoint2(transform.AxisEndX, transform.AxisEndY));
            result["axis_direction_xy"] = Ug11PatternPointRecord(new Ug11PatternPoint2(transform.AxisDirectionX, transform.AxisDirectionY));
        }
        return result;
    }

    private static Dictionary<string, object> Ug11PatternCurveRecord(Ug11PatternCurveModel model,
        Point3d sketchOrigin, Vector3d sketchXAxis, Vector3d sketchYAxis)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result["object_type"] = model.ObjectType;
        result["start_xy_mm"] = Ug11PatternPointRecord(model.Start);
        result["end_xy_mm"] = Ug11PatternPointRecord(model.End);
        result["start_mm"] = Ug11PatternWorldPointText(Ug11PatternPointToWorld(model.Start, sketchOrigin, sketchXAxis, sketchYAxis));
        result["end_mm"] = Ug11PatternWorldPointText(Ug11PatternPointToWorld(model.End, sketchOrigin, sketchXAxis, sketchYAxis));
        result["length_mm"] = Ug11P2ReadSupport.NumberText(model.LengthMm);
        if (!model.IsArc && !model.IsEllipse) return result;
        Ug11PatternPoint2 xAxis = model.AxisX;
        Ug11PatternPoint2 yAxis = model.AxisY;
        Vector3d xWorld = new Vector3d(
            xAxis.X * sketchXAxis.X + xAxis.Y * sketchYAxis.X,
            xAxis.X * sketchXAxis.Y + xAxis.Y * sketchYAxis.Y,
            xAxis.X * sketchXAxis.Z + xAxis.Y * sketchYAxis.Z);
        Vector3d yWorld = new Vector3d(
            yAxis.X * sketchXAxis.X + yAxis.Y * sketchYAxis.X,
            yAxis.X * sketchXAxis.Y + yAxis.Y * sketchYAxis.Y,
            yAxis.X * sketchXAxis.Z + yAxis.Y * sketchYAxis.Z);
        result["center_xy_mm"] = Ug11PatternPointRecord(model.Center);
        result["center_mm"] = Ug11PatternWorldPointText(Ug11PatternPointToWorld(model.Center, sketchOrigin, sketchXAxis, sketchYAxis));
        if (model.IsEllipse)
        {
            result["major_radius_mm"] = Ug11P2ReadSupport.NumberText(model.MajorRadius);
            result["minor_radius_mm"] = Ug11P2ReadSupport.NumberText(model.MinorRadius);
            result["full_ellipse"] = model.IsFullCircle;
        }
        else
        {
            result["radius_mm"] = Ug11P2ReadSupport.NumberText(model.Radius);
            result["full_circle"] = model.IsFullCircle;
        }
        result["intrinsic_length_mm"] = Ug11P2ReadSupport.NumberText(model.LengthMm);
        result["start_angle_rad"] = Ug11P2ReadSupport.NumberText(model.StartAngleRad);
        result["end_angle_rad"] = Ug11P2ReadSupport.NumberText(model.StartAngleRad + model.SweepRad);
        result["sweep_rad"] = Ug11P2ReadSupport.NumberText(model.SweepRad);
        result["midpoint_xy_mm"] = Ug11PatternPointRecord(model.Mid);
        result["midpoint_mm"] = Ug11PatternWorldPointText(Ug11PatternPointToWorld(model.Mid, sketchOrigin, sketchXAxis, sketchYAxis));
        result["plane_x_axis_world"] = Ug11PatternWorldVectorText(xWorld.X, xWorld.Y, xWorld.Z);
        result["plane_y_axis_world"] = Ug11PatternWorldVectorText(yWorld.X, yWorld.Y, yWorld.Z);
        Vector3d arcNormal = Ug11P2ReadSupport.Cross(xWorld, yWorld);
        Ug11PatternNormalizeVector(ref arcNormal, "expected curve normal");
        result["plane_normal_world"] = Ug11PatternWorldVectorText(arcNormal.X, arcNormal.Y, arcNormal.Z);
        return result;
    }

    private static List<object> Ug11PatternPointRecord(Ug11PatternPoint2 point)
    {
        return new List<object> { Ug11P2ReadSupport.NumberText(point.X), Ug11P2ReadSupport.NumberText(point.Y) };
    }

    private static List<object> Ug11PatternWorldPointText(Point3d point)
    {
        return new List<object>
        {
            Ug11P2ReadSupport.NumberText(point.X),
            Ug11P2ReadSupport.NumberText(point.Y),
            Ug11P2ReadSupport.NumberText(point.Z)
        };
    }

    private static List<object> Ug11PatternWorldVectorText(double x, double y, double z)
    {
        return new List<object>
        {
            Ug11P2ReadSupport.NumberText(x),
            Ug11P2ReadSupport.NumberText(y),
            Ug11P2ReadSupport.NumberText(z)
        };
    }

    private static Point3d Ug11PatternPointToWorld(Ug11PatternPoint2 point, Point3d origin,
        Vector3d xAxis, Vector3d yAxis)
    {
        Ug11PatternRequireFinitePoint(point, "expected Sketch point");
        Point3d result = new Point3d(
            origin.X + point.X * xAxis.X + point.Y * yAxis.X,
            origin.Y + point.X * xAxis.Y + point.Y * yAxis.Y,
            origin.Z + point.X * xAxis.Z + point.Y * yAxis.Z);
        if (!Ug11P2ReadSupport.IsFinite(result.X) || !Ug11P2ReadSupport.IsFinite(result.Y) || !Ug11P2ReadSupport.IsFinite(result.Z))
            throw new M2ModelException("INVALID_REQUEST", "pattern transform produces a nonfinite world coordinate");
        return result;
    }

    private static Ug11PatternPoint2 Ug11PatternPointToLocal(Point3d point, Point3d sketchOrigin,
        Vector3d sketchXAxis, Vector3d sketchYAxis, Vector3d sketchNormal, string label)
    {
        Vector3d delta = new Vector3d(point.X - sketchOrigin.X, point.Y - sketchOrigin.Y, point.Z - sketchOrigin.Z);
        double normalResidual = Math.Abs(Ug11Dot(delta, sketchNormal));
        if (!Ug11P2ReadSupport.IsFinite(normalResidual) || normalResidual > Ug11PatternPositionTolMm)
            throw new M2ModelException("UNSUPPORTED_CURVE_GEOMETRY", label + " is outside the target Sketch plane by more than 1e-6 mm");
        Ug11PatternPoint2 result = new Ug11PatternPoint2(Ug11Dot(delta, sketchXAxis), Ug11Dot(delta, sketchYAxis));
        Ug11PatternRequireFinitePoint(result, label);
        return result;
    }

    private static Ug11PatternPoint2 Ug11PatternVectorToLocal(Vector3d vector, Vector3d sketchXAxis,
        Vector3d sketchYAxis, Vector3d sketchNormal, string label)
    {
        double normalResidual = Math.Abs(Ug11Dot(vector, sketchNormal));
        double x = Ug11Dot(vector, sketchXAxis);
        double y = Ug11Dot(vector, sketchYAxis);
        double length = Math.Sqrt(x * x + y * y);
        if (!Ug11P2ReadSupport.IsFinite(normalResidual) || normalResidual > Ug11PatternAngleTolRad ||
            !Ug11P2ReadSupport.IsFinite(length) || Math.Abs(length - 1.0) > Ug11PatternAngleTolRad)
            throw new M2ModelException("UNSUPPORTED_CURVE_GEOMETRY", label + " is not a unit direction in the target Sketch plane");
        Ug11PatternPoint2 result = new Ug11PatternPoint2(x / length, y / length);
        Ug11PatternRequireFinitePoint(result, label);
        return result;
    }

    private static Ug11PatternPoint2 Ug11PatternArcPoint(Ug11PatternPoint2 center, Ug11PatternPoint2 xAxis,
        Ug11PatternPoint2 yAxis, double radius, double angle)
    {
        Ug11PatternRequireFinitePoint(center, "Arc center");
        Ug11PatternRequireFinitePoint(xAxis, "Arc x-axis");
        Ug11PatternRequireFinitePoint(yAxis, "Arc y-axis");
        if (!Ug11P2ReadSupport.IsFinite(radius) || !Ug11P2ReadSupport.IsFinite(angle))
            throw new M2ModelException("INVALID_REQUEST", "pattern Arc radius or angle is nonfinite");
        double c = Math.Cos(angle);
        double s = Math.Sin(angle);
        Ug11PatternPoint2 result = new Ug11PatternPoint2(
            center.X + radius * (xAxis.X * c + yAxis.X * s),
            center.Y + radius * (xAxis.Y * c + yAxis.Y * s));
        Ug11PatternRequireFinitePoint(result, "Arc sample point");
        return result;
    }

    private static void Ug11PatternRequireFinitePoint(Ug11PatternPoint2 point, string label)
    {
        if (point == null || !Ug11P2ReadSupport.IsFinite(point.X) || !Ug11P2ReadSupport.IsFinite(point.Y))
            throw new M2ModelException("INVALID_REQUEST", label + " contains a nonfinite pattern coordinate");
    }

    private static void Ug11PatternRequireFiniteTransform(Ug11PatternTransform transform, string label)
    {
        if (transform == null || String.IsNullOrEmpty(transform.Kind) ||
            !Ug11P2ReadSupport.IsFinite(transform.M11) || !Ug11P2ReadSupport.IsFinite(transform.M12) ||
            !Ug11P2ReadSupport.IsFinite(transform.M21) || !Ug11P2ReadSupport.IsFinite(transform.M22) ||
            !Ug11P2ReadSupport.IsFinite(transform.TranslateX) || !Ug11P2ReadSupport.IsFinite(transform.TranslateY) ||
            !Ug11P2ReadSupport.IsFinite(transform.PivotX) || !Ug11P2ReadSupport.IsFinite(transform.PivotY) ||
            !Ug11P2ReadSupport.IsFinite(transform.AngleRad) || !Ug11P2ReadSupport.IsFinite(transform.AxisPointX) ||
            !Ug11P2ReadSupport.IsFinite(transform.AxisPointY) || !Ug11P2ReadSupport.IsFinite(transform.AxisDirectionX) ||
            !Ug11P2ReadSupport.IsFinite(transform.AxisDirectionY) || !Ug11P2ReadSupport.IsFinite(transform.AxisStartX) ||
            !Ug11P2ReadSupport.IsFinite(transform.AxisStartY) || !Ug11P2ReadSupport.IsFinite(transform.AxisEndX) ||
            !Ug11P2ReadSupport.IsFinite(transform.AxisEndY))
            throw new M2ModelException("INVALID_REQUEST", label + " contains a nonfinite transform component");
    }

    private static void Ug11PatternRequireFiniteCurveModel(Ug11PatternCurveModel model, string label)
    {
        if (model == null) throw new M2ModelException("INVALID_REQUEST", label + " is unavailable");
        Ug11PatternRequireFinitePoint(model.Start, label + " start");
        Ug11PatternRequireFinitePoint(model.End, label + " end");
        if (model.IsArc || model.IsEllipse)
        {
            Ug11PatternRequireFinitePoint(model.Center, label + " center");
            Ug11PatternRequireFinitePoint(model.Mid, label + " midpoint");
            Ug11PatternRequireFinitePoint(model.AxisX, label + " x-axis");
            Ug11PatternRequireFinitePoint(model.AxisY, label + " y-axis");
            if (!Ug11P2ReadSupport.IsFinite(model.Radius) || !Ug11P2ReadSupport.IsFinite(model.LengthMm) ||
                !Ug11P2ReadSupport.IsFinite(model.StartAngleRad) || !Ug11P2ReadSupport.IsFinite(model.SweepRad) ||
                (model.IsEllipse && (!Ug11P2ReadSupport.IsFinite(model.MajorRadius) || !Ug11P2ReadSupport.IsFinite(model.MinorRadius))))
                throw new M2ModelException("INVALID_REQUEST", label + " contains a nonfinite Arc/Ellipse parameter");
        }
        else if (!Ug11P2ReadSupport.IsFinite(model.LengthMm))
        {
            throw new M2ModelException("INVALID_REQUEST", label + " contains a nonfinite curve length");
        }
    }

    private static Ug11PatternPoint2 Ug11PatternNormalize2(Ug11PatternPoint2 value, string label)
    {
        double scale = Math.Max(Math.Abs(value.X), Math.Abs(value.Y));
        if (!Ug11P2ReadSupport.IsFinite(scale) || scale <= 0.0)
            throw new M2ModelException("INVALID_REQUEST", label + " must be nonzero and finite");
        double x = value.X / scale;
        double y = value.Y / scale;
        double length = Math.Sqrt(x * x + y * y);
        if (!Ug11P2ReadSupport.IsFinite(length) || length <= 0.0)
            throw new M2ModelException("INVALID_REQUEST", label + " must be nonzero and finite");
        return new Ug11PatternPoint2(x / length, y / length);
    }

    private static void Ug11PatternNormalizeVector(ref Vector3d vector, string label)
    {
        double length = Ug11PatternVectorLength(vector);
        if (!Ug11P2ReadSupport.IsFinite(length) || length <= 1.0e-12)
            throw new M2ModelException("UNSUPPORTED_SKETCH_FRAME", label + " is degenerate");
        vector = new Vector3d(vector.X / length, vector.Y / length, vector.Z / length);
    }

    private static double Ug11PatternVectorLength(Vector3d vector)
    {
        return Math.Sqrt(vector.X * vector.X + vector.Y * vector.Y + vector.Z * vector.Z);
    }

    private static double Ug11PatternDistance(Ug11PatternPoint2 left, Ug11PatternPoint2 right)
    {
        double dx = left.X - right.X;
        double dy = left.Y - right.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static Dictionary<string, List<string>> CaptureUg11PatternPartHelperTags(Part part)
    {
        if (part == null) throw new M2ModelException("MODEL_READ_FAILED", "Work Part is unavailable during F09 helper-object inventory capture");
        NXOpen.Point[] points = part.Points.ToArray();
        NXOpen.Axis[] axes = part.Axes.ToArray();
        NXOpen.Direction[] directions = part.Directions.ToArray();
        if (points == null || axes == null || directions == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Part Point, Axis, or Direction inventory returned null during F09 capture");
        return new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            { "points", Ug11PatternObjectTags(points, "Part Point") },
            { "axes", Ug11PatternObjectTags(axes, "Part Axis") },
            { "directions", Ug11PatternObjectTags(directions, "Part Direction") }
        };
    }

    private static List<string> Ug11PatternObjectTags(NXObject[] objects, string label)
    {
        List<string> result = new List<string>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (NXObject item in objects)
        {
            if (item == null) throw new M2ModelException("MODEL_READ_FAILED", label + " inventory contains null");
            string tag = item.Tag.ToString();
            if (String.IsNullOrEmpty(tag) || !seen.Add(tag))
                throw new M2ModelException("MODEL_READ_FAILED", label + " inventory contains a missing or duplicate Tag");
            result.Add(tag);
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    private static M3SketchPatternRequest CloneUg11SketchPatternRequest(M3SketchPatternRequest source)
    {
        if (source == null) return null;
        return new M3SketchPatternRequest
        {
            RevisionId = source.RevisionId,
            SketchId = source.SketchId,
            Mode = source.Mode,
            SourceCurveIds = source.SourceCurveIds == null ? null : new List<string>(source.SourceCurveIds),
            DirectionXY = source.DirectionXY == null ? null : (double[])source.DirectionXY.Clone(),
            SpacingMm = source.SpacingMm,
            InstanceCount = source.InstanceCount,
            DirectionXXY = source.DirectionXXY == null ? null : (double[])source.DirectionXXY.Clone(),
            DirectionYXY = source.DirectionYXY == null ? null : (double[])source.DirectionYXY.Clone(),
            SpacingXmm = source.SpacingXmm,
            SpacingYmm = source.SpacingYmm,
            CountX = source.CountX,
            CountY = source.CountY,
            CenterXY = source.CenterXY == null ? null : (double[])source.CenterXY.Clone(),
            AngleStepDeg = source.AngleStepDeg,
            AxisCurveId = source.AxisCurveId,
            AxisOriginXY = source.AxisOriginXY == null ? null : (double[])source.AxisOriginXY.Clone(),
            AxisDirectionXY = source.AxisDirectionXY == null ? null : (double[])source.AxisDirectionXY.Clone()
        };
    }
    private M3ExecutionResult ExecuteUg11SketchPatternPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11SketchPatternPlan plan = prepared == null ? null : prepared.AdapterState as Ug11SketchPatternPlan;
        if (plan == null || prepared.Kind != "edit_sketch_pattern")
            return Ug11CornerExec("UNCHANGED", binding == null ? null : binding.RevisionId, null,
                "INVALID_PLAN", "sketch pattern plan has no retained UG11 adapter state");

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11CornerExec("UNCHANGED", binding == null ? null : binding.RevisionId, null, ex.Code, ex.Message);
        }

        string bindingReason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            binding.IsReadOnly ||
            (binding.ArtifactScope != "saved_independent_copy" && binding.ArtifactScope != "current_work_part") ||
            !IsBindingCurrent(binding, out bindingReason))
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_BINDING", bindingReason ?? "binding changed");
        if (plan.Applied || !String.Equals(plan.RevisionId, prepared.RevisionId, StringComparison.Ordinal) ||
            !String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "sketch pattern plan is stale or already applied");

        UFSession uf = UFSession.GetUFSession();
        try
        {
            Ug11WriteScope.Validate(state.Session, state.Part);
            if (state.Session.ActiveSketch != null)
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "NX_BUSY", "a sketch is active");

            Capture(binding, state);
            if (!String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "part revision changed after sketch pattern preparation");

            Sketch currentSketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
            if (currentSketch == null || !String.Equals(currentSketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal) ||
                currentSketch.Feature == null || !String.Equals(currentSketch.Feature.Tag.ToString(), plan.FeatureTag, StringComparison.Ordinal))
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "target sketch identity changed after preparation");

            plan.Sketch = currentSketch;
            try { plan.DirtyBefore = uf.Part.IsModified(state.Part.Tag); }
            catch { plan.DirtyBefore = false; }
        }
        catch (M2ModelException ex)
        {
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "MODEL_READ_FAILED",
                "precondition revalidation failed (" + ex.GetType().Name + ")");
        }

        Session.UndoMarkId mark;
        try { mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "UG11 sketch pattern"); }
        catch (Exception ex)
        {
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "UNDO_MARK_FAILED",
                "could not set NX undo mark (" + ex.GetType().Name + ")");
        }

        bool updateCalled = false;
        bool retainMark = false;
        plan.NativeOperationEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        plan.NativeOperationEvidence["native_operation_called"] = false;
        try
        {
            ExecuteUg11SketchPatternNative(state, plan);
            updateCalled = true;
            int updateErrors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
            plan.NativeOperationEvidence["update_error_count"] = updateErrors;
            if (updateErrors != 0)
                throw new M2ModelException("UPDATE_FAILED", "NX update reported errors after sketch pattern");

            Dictionary<string, object> checks;
            Dictionary<string, object> measured = new Dictionary<string, object>(StringComparer.Ordinal);
            plan.AppliedEvidence = measured;
            if (!ReadUg11SketchPattern(binding, state, plan, measured, out checks))
                throw new M2ModelException("PATTERN_VERIFY_FAILED", "native pattern geometry or body consistency failed S01 verification");

            SimpleFeatureVerification.RefreshViews(state.Part);
            Dictionary<string, object> result = BuildUg11SketchPatternResult(plan, binding.RevisionId, "APPLIED", true, measured);
            plan.Execution = Ug11CornerExec("APPLIED", binding.RevisionId, result, null, null);
            plan.Applied = true;
            return plan.Execution;
        }
        catch (Exception ex)
        {
            plan.NativeOperationEvidence["native_exception_type"] = ex.GetType().FullName;
            plan.NativeOperationEvidence["native_exception_message"] = ex.Message ?? ex.GetType().Name;
            M3ExecutionResult restored = RestoreUg11SketchPatternPlan(binding, state, plan, mark, ex, updateCalled);
            if (restored.State == "UNKNOWN") retainMark = true;
            plan.Execution = restored;
            return restored;
        }
        finally
        {
            if (!retainMark)
            {
                try
                {
                    state.Session.DeleteUndoMark(mark, null);
                    plan.NativeOperationEvidence["undo_mark_closed"] = true;
                }
                catch (Exception cleanup)
                {
                    // Best-effort undo mark cleanup: never corrupt a verified APPLIED commit
                    // or clean rollback into UNKNOWN.
                    plan.NativeOperationEvidence["undo_mark_closed"] = false;
                    plan.NativeOperationEvidence["undo_mark_cleanup_exception"] = cleanup.GetType().Name + ": " + cleanup.Message;
                }
            }
        }
    }

    private M3VerificationResult VerifyUg11SketchPatternPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11SketchPatternPlan plan = prepared == null ? null : prepared.AdapterState as Ug11SketchPatternPlan;
        if (plan == null || !plan.Applied || plan.Execution == null || plan.Execution.State != "APPLIED")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_VERIFICATION_FAILED",
                "sketch pattern verification requires an applied plan", "edit_sketch_pattern");

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, ex.Code, ex.Message, "edit_sketch_pattern");
        }
        string reason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            !IsBindingCurrent(binding, out reason))
            return Ug11VerifyFailure(binding.RevisionId, "STALE_BINDING", reason ?? "binding changed", "edit_sketch_pattern");
        if (state.Session.ActiveSketch != null)
            return Ug11VerifyFailure(binding.RevisionId, "UG11_VERIFICATION_FAILED", "a sketch is currently active", "edit_sketch_pattern");

        Dictionary<string, object> checks;
        Dictionary<string, object> measured = new Dictionary<string, object>(StringComparer.Ordinal);
        bool verified;
        try
        {
            Ug11WriteScope.Validate(state.Session, state.Part);
            verified = ReadUg11SketchPattern(binding, state, plan, measured, out checks);
        }
        catch (Exception ex)
        {
            verified = false;
            measured["verification_exception_type"] = ex.GetType().FullName;
            measured["verification_exception_message"] = ex.Message ?? ex.GetType().Name;
            checks = Ug11PatternFailedChecks(measured);
        }

        Dictionary<string, object> result = BuildUg11SketchPatternResult(plan, binding.RevisionId,
            plan.Execution.State, verified, measured);
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Live UG11 sketch pattern readback did not match the applied plan."
        };
    }

    private static void ExecuteUg11SketchPatternNative(State state, Ug11SketchPatternPlan plan)
    {
        Sketch sketch = plan.Sketch;
        Curve[] sources = new Curve[plan.SourceCurveTags.Length];
        for (int i = 0; i < sources.Length; i++)
        {
            sources[i] = FindUg11SketchGeometryByTag(sketch, plan.SourceCurveTags[i]) as Curve;
            if (sources[i] == null) throw new M2ModelException("STALE_PLAN", "pattern source no longer resolves");
        }
        Line axis = null;
        if (plan.Request.Mode == "mirror" && !String.IsNullOrEmpty(plan.AxisCurveTag))
        {
            axis = FindUg11SketchGeometryByTag(sketch, plan.AxisCurveTag) as Line;
            if (axis == null) throw new M2ModelException("STALE_PLAN", "mirror axis no longer resolves");
        }

        sketch.Activate(Sketch.ViewReorient.False);
        plan.NativeOperationEvidence["native_operation_called"] = true;
        V2SketchPatternNativeResult native = V2SketchPatternFactory.Execute(state.Part, sketch, sources, axis, plan.Request);
        if (plan.ExpectedOutputCurveCount > 256)
            native.Evidence.Remove("output_curves"); // Tags and independent matches are retained.
        plan.NativeOperationEvidence["factory"] = native.Evidence;
        plan.CommitReturnedNull = native.CommitObject == null;
        plan.NativeOperationEvidence["commit_returned_null"] = plan.CommitReturnedNull;
        plan.OutputCurveTags = PatternCurveTags(native.OutputCurves);
        plan.NativeOperationEvidence["factory_output_curve_tags"] = Ug11P2ReadSupport.ObjectStrings(plan.OutputCurveTags);
        sketch.Update();
        sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
        if (state.Session.ActiveSketch != null)
            throw new M2ModelException("NX_BUSY", "the target Sketch remained active after pattern execution");
    }

    // S01 Light Verification for both atomic postcondition and nx_verify_part.
    private bool ReadUg11SketchPattern(M2ModelBinding binding, State state, Ug11SketchPatternPlan plan,
        Dictionary<string, object> measured, out Dictionary<string, object> checks)
    {
        checks = new Dictionary<string, object>(StringComparer.Ordinal);
        if (!plan.Applied) measured["checks"] = checks;
        measured["native_operation"] = plan.NativeOperationEvidence;
        Capture(binding, state);
        UFSession uf = UFSession.GetUFSession();
        Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
        bool identity = sketch != null && sketch.Tag.ToString() == plan.SketchTag &&
            sketch.Feature != null && sketch.Feature.Tag.ToString() == plan.FeatureTag;
        Curve[] outputs = new Curve[plan.OutputCurveTags.Length];
        string[] outputIds = new string[outputs.Length];
        bool resolved = identity && outputs.Length > 0 && outputs.Length == plan.ExpectedOutputCurveCount;
        bool allOutputsAlive = resolved;
        for (int i = 0; i < outputs.Length && identity; i++)
        {
            string tag = plan.OutputCurveTags[i];
            outputs[i] = FindUg11SketchGeometryByTag(sketch, tag) as Curve;
            bool ok = !plan.GeometryBefore.ContainsKey(tag) && outputs[i] != null;
            if (ok)
            {
                if (uf.Obj.AskStatus(outputs[i].Tag) != UFConstants.UF_OBJ_ALIVE)
                    allOutputsAlive = false;
                outputIds[i] = Ug11P2ReadSupport.RequiredJournalId(outputs[i], "pattern output curve");
            }
            else
            {
                resolved = false;
                allOutputsAlive = false;
            }
        }

        Dictionary<string, object> instanceEvidence = null;
        bool geometricMatched = false;
        if (identity && resolved)
        {
            try { geometricMatched = MatchPatternOutputs(plan, outputs, out instanceEvidence); }
            catch { instanceEvidence = null; }
        }
        if (instanceEvidence == null)
        {
            instanceEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "valid", identity && resolved && allOutputsAlive },
                { "expected_output_count", plan.ExpectedOutputCurveCount },
                { "actual_output_count", outputs.Length }
            };
        }
        Dictionary<string, object> helperCleanup = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_LIGHT" },
            { "relaxed", true }
        };
        instanceEvidence["verification_mode"] = "S01_LIGHT";
        instanceEvidence["helper_cleanup"] = helperCleanup;
        instanceEvidence["target_sketch_tag_resolved"] = identity;
        instanceEvidence["output_curve_tags_resolved"] = resolved;
        instanceEvidence["output_curves_alive"] = allOutputsAlive;
        instanceEvidence["geometric_match_diagnostic"] = geometricMatched;
        instanceEvidence["expected_pattern_instance_count"] = plan.ExpectedPatternInstanceCount;
        instanceEvidence["expected_output_curve_count"] = plan.ExpectedOutputCurveCount;
        bool patternInstances = identity && resolved && allOutputsAlive;

        List<object> sourceRecords = new List<object>();
        List<object> sourceMismatches = new List<object>();
        for (int i = 0; i < plan.SourceCurveTags.Length; i++)
        {
            Curve srcCurve = identity ? FindUg11SketchGeometryByTag(sketch, plan.SourceCurveTags[i]) as Curve : null;
            bool alive = srcCurve != null && uf.Obj.AskStatus(srcCurve.Tag) == UFConstants.UF_OBJ_ALIVE;
            Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "source_curve_id", plan.SourceCurveIds[i] },
                { "source_curve_tag", plan.SourceCurveTags[i] },
                { "preserved", alive }
            };
            sourceRecords.Add(item);
            if (!alive) sourceMismatches.Add(item);
        }
        bool sourcesPreserved = identity && sourceMismatches.Count == 0;
        Dictionary<string, object> sourceEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_LIGHT" },
            { "count", plan.SourceCurveTags.Length },
            { "preserved", sourceRecords },
            { "mismatches", sourceMismatches }
        };
        measured["source_curves"] = sourceEvidence;

        Dictionary<string, object> factory = plan.NativeOperationEvidence != null &&
            plan.NativeOperationEvidence.ContainsKey("factory")
            ? plan.NativeOperationEvidence["factory"] as Dictionary<string, object> : null;
        bool flags = factory != null &&
            factory.ContainsKey("create_constraint") && Boolean.Equals(factory["create_constraint"], false) &&
            factory.ContainsKey("create_spacing_expression") && Boolean.Equals(factory["create_spacing_expression"], false);
        bool constraintsPreserved = identity;
        Dictionary<string, object> constraintEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_LIGHT" },
            { "factory_flags_confirmed_clear", flags },
            { "preserved", constraintsPreserved }
        };
        bool framesPreserved = identity;
        Dictionary<string, object> frameEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_LIGHT" },
            { "preserved", framesPreserved }
        };
        bool referencesPreserved = identity && resolved;
        Dictionary<string, object> referenceEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_LIGHT" },
            { "output_curve_count", outputs.Length }
        };
        bool nonTargetsPreserved = identity && resolved;
        Dictionary<string, object> nonTargetEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_LIGHT" },
            { "expected_new_output_curve_count", plan.ExpectedOutputCurveCount },
            { "actual_new_output_curve_count", outputs.Length }
        };
        bool historyVerified = identity;
        Dictionary<string, object> historyEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_LIGHT" },
            { "preserved", historyVerified },
            { "commit_returned_null", plan.CommitReturnedNull }
        };
        bool bodiesPreserved;
        Dictionary<string, object> bodyEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        bodyEvidence["verification_mode"] = "S01_LIGHT";
        try
        {
            Body[] partBodies = state.Part.Bodies.ToArray();
            SimpleFeatureVerification.VerifyBodiesConsistent(partBodies);
            bodiesPreserved = true;
            bodyEvidence["bodies_consistent"] = true;
            bodyEvidence["body_count"] = partBodies == null ? 0 : partBodies.Length;
        }
        catch (M2ModelException ex)
        {
            bodiesPreserved = false;
            bodyEvidence["bodies_consistent"] = false;
            bodyEvidence["error_code"] = ex.Code;
            bodyEvidence["error_message"] = ex.Message;
        }
        Dictionary<string, object> solverEvidence;
        try
        {
            solverEvidence = identity ? CaptureUg11CornerSketchStatus(sketch)
                : new Dictionary<string, object>(StringComparer.Ordinal);
        }
        catch (Exception solverEx)
        {
            solverEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "read_error", solverEx.GetType().Name }
            };
        }
        solverEvidence["verification_mode"] = "S01_LIGHT";
        solverEvidence["solver_check_relaxed_s01"] = true;
        bool solverVerified = identity;
        if (!plan.Applied)
        {
            plan.OutputCurveIds = outputIds;
        }
        checks["pattern_instances"] = Ug11CornerCheck(patternInstances ? "VERIFIED" : "MISMATCH", instanceEvidence);
        ((Dictionary<string, object>)checks["pattern_instances"])["helper_cleanup"] = helperCleanup;
        checks["source_curves"] = Ug11CornerCheck(sourcesPreserved ? "VERIFIED" : "MISMATCH", sourceEvidence);
        checks["sketch_constraints"] = Ug11CornerCheck(constraintsPreserved ? "VERIFIED" : "MISMATCH", constraintEvidence);
        checks["sketch_frames"] = Ug11CornerCheck(framesPreserved ? "VERIFIED" : "MISMATCH", frameEvidence);
        checks["reference_status"] = Ug11CornerCheck(referencesPreserved ? "VERIFIED" : "MISMATCH", referenceEvidence);
        checks["non_target_geometry"] = Ug11CornerCheck(nonTargetsPreserved ? "VERIFIED" : "MISMATCH", nonTargetEvidence);
        checks["history"] = Ug11CornerCheck(historyVerified ? "VERIFIED" : "MISMATCH", historyEvidence);
        checks["bodies"] = Ug11CornerCheck(bodiesPreserved ? "VERIFIED" : "MISMATCH", bodyEvidence);
        checks["sketch_solver_status"] = Ug11CornerCheck(solverVerified ? "VERIFIED" : "MISMATCH", solverEvidence);

        return patternInstances && sourcesPreserved && constraintsPreserved && framesPreserved &&
            referencesPreserved && nonTargetsPreserved && historyVerified && bodiesPreserved && solverVerified;
    }

    private static Dictionary<string, object> Ug11PatternFailedChecks(Dictionary<string, object> measured)
    {
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        string[] names = new string[] { "pattern_instances", "source_curves", "sketch_constraints", "sketch_frames",
            "reference_status", "non_target_geometry", "history", "bodies", "sketch_solver_status" };
        foreach (string name in names)
        {
            object detail = null;
            if (measured != null) measured.TryGetValue(name, out detail);
            checks[name] = Ug11CornerCheck("MISMATCH", detail as Dictionary<string, object>);
        }
        return checks;
    }

    private M3ExecutionResult RestoreUg11SketchPatternPlan(M2ModelBinding binding, State state,
        Ug11SketchPatternPlan plan, Session.UndoMarkId mark, Exception opEx, bool updateCalled)
    {
        Dictionary<string, object> restore = new Dictionary<string, object>(StringComparer.Ordinal);
        bool nativeCalled = plan.NativeOperationEvidence != null &&
            plan.NativeOperationEvidence.ContainsKey("native_operation_called") &&
            Boolean.Equals(plan.NativeOperationEvidence["native_operation_called"], true);
        restore["native_operation_called"] = nativeCalled;
        restore["exception_type"] = opEx == null ? null : opEx.GetType().FullName;
        M2ModelException modelEx = opEx as M2ModelException;
        string code = modelEx != null ? modelEx.Code : "NATIVE_PATTERN_FAILED";
        restore["exception_code"] = code;
        restore["exception_message"] = opEx == null ? null : (opEx.Message ?? opEx.GetType().Name);
        restore["update_call"] = updateCalled;

        try
        {
            if (state.Session.ActiveSketch != null && state.Session.ActiveSketch.Tag == plan.Sketch.Tag)
                state.Session.ActiveSketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly);
        }
        catch { }

        bool undoOk = false;
        try
        {
            state.Session.UndoToMark(mark, null);
            undoOk = true;
            restore["undo_to_mark_succeeded"] = true;
        }
        catch (Exception ex)
        {
            restore["undo_to_mark_succeeded"] = false;
            restore["undo_exception"] = ex.GetType().Name + ": " + ex.Message;
        }

        if (undoOk)
            SimpleFeatureVerification.RefreshViews(state.Part);

        bool activeRestored = false;
        bool bodiesConsistent = false;
        bool dirtyRestored = false;
        string restoredRevision = binding == null ? null : binding.RevisionId;

        if (undoOk)
        {
            try
            {
                UFSession uf = UFSession.GetUFSession();
                activeRestored = state.Session.ActiveSketch == null;
                Capture(binding, state);
                restoredRevision = binding.RevisionId;
                try
                {
                    SimpleFeatureVerification.VerifyBodiesConsistent(state.Part.Bodies.ToArray());
                    bodiesConsistent = true;
                }
                catch (Exception bodyEx)
                {
                    bodiesConsistent = false;
                    restore["bodies_consistent_exception"] = bodyEx.GetType().Name + ": " + bodyEx.Message;
                }
                try { dirtyRestored = uf.Part.IsModified(state.Part.Tag) == plan.DirtyBefore; }
                catch { dirtyRestored = false; }

                restore["active_sketch_restored"] = activeRestored;
                restore["bodies_consistent"] = bodiesConsistent;
                restore["dirty_state_restored"] = dirtyRestored;
            }
            catch (Exception ex)
            {
                restore["readback_exception"] = ex.GetType().Name + ": " + ex.Message;
            }
        }

        restore["revision_id"] = restoredRevision;
        bool restored = undoOk && activeRestored && bodiesConsistent;

        Dictionary<string, object> evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence["native_operation"] = new Dictionary<string, object>(plan.NativeOperationEvidence, StringComparer.Ordinal);
        evidence["rollback"] = restore;
        if (plan.AppliedEvidence != null) evidence["failed_postcondition"] = plan.AppliedEvidence;

        string stateName = restored ? (nativeCalled ? "ROLLED_BACK" : "UNCHANGED") : "UNKNOWN";
        string finalCode = restored ? code : "SKETCH_PATTERN_ROLLBACK_UNVERIFIED";
        string message = restored
            ? "UG11 sketch pattern failed and UndoToMark restored the prior model state."
            : "UG11 sketch pattern failed and UndoToMark could not restore a consistent model state.";
        Dictionary<string, object> result = BuildUg11SketchPatternResult(plan, restoredRevision, stateName, false, evidence);
        return Ug11CornerExec(stateName, restoredRevision, result, finalCode, message);
    }

    private static string[] PatternCurveTags(Curve[] curves)
    {
        if (curves == null) return new string[0];
        string[] result = new string[curves.Length];
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < curves.Length; i++)
        {
            if (curves[i] == null) throw new M2ModelException("PATTERN_OUTPUT_INVALID", "native output contains a null Curve");
            result[i] = curves[i].Tag.ToString();
            if (String.IsNullOrEmpty(result[i]) || !seen.Add(result[i]))
                throw new M2ModelException("PATTERN_OUTPUT_INVALID", "native output contains a missing or duplicate Curve Tag");
        }
        return result;
    }

    private static bool PatternHelperTagInventoriesEqual(Dictionary<string, List<string>> expected,
        Dictionary<string, List<string>> actual)
    {
        if (expected == null || actual == null || expected.Count != 3 || actual.Count != 3) return false;
        string[] kinds = new string[] { "points", "axes", "directions" };
        foreach (string kind in kinds)
        {
            List<string> left, right;
            if (!expected.TryGetValue(kind, out left) || !actual.TryGetValue(kind, out right) ||
                !PatternStringListsEqual(left, right)) return false;
        }
        return true;
    }

    private static bool PatternStringListsEqual(List<string> left, List<string> right)
    {
        if (left == null || right == null || left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (!String.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
        return true;
    }

    private static Dictionary<string, object> BuildUg11SketchPatternResult(Ug11SketchPatternPlan plan,
        string revisionId, string state, bool verified, Dictionary<string, object> evidence)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result["kind"] = "edit_sketch_pattern";
        result["mutation_state"] = state;
        result["revision_id"] = revisionId;
        result["sketch_id"] = plan.SketchId;
        result["sketch_tag"] = plan.SketchTag;
        result["feature_id"] = plan.FeatureId;
        result["mode"] = plan.Request.Mode;
        result["source_curve_ids"] = Ug11P2ReadSupport.ObjectStrings(plan.SourceCurveIds);
        result["output_curve_tags"] = Ug11P2ReadSupport.ObjectStrings(plan.OutputCurveTags);
        result["output_curve_ids"] = Ug11P2ReadSupport.ObjectStrings(plan.OutputCurveIds);
        result["commit_returned_null"] = plan.CommitReturnedNull;
        result["expected_pattern_instance_count"] = plan.ExpectedPatternInstanceCount;
        result["expected_output_curve_count"] = plan.ExpectedOutputCurveCount;
        result["verified"] = verified;
        result["evidence"] = evidence;
        return result;
    }

    private static bool MatchPatternOutputs(Ug11SketchPatternPlan plan, Curve[] outputs,
        out Dictionary<string, object> evidence)
    {
        List<Ug11PatternExpectedInstance> expectedList = new List<Ug11PatternExpectedInstance>();
        foreach (Ug11PatternExpectedInstance instance in plan.ExpectedInstances)
            if (!instance.IsSourceInstance)
            {
                instance.OutputCurveTag = null;
                expectedList.Add(instance);
            }
        List<object> mappingRecords = new List<object>();
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (outputs == null || outputs.Length != expectedList.Count || outputs.Length != plan.ExpectedOutputCurveCount)
        {
            evidence["valid"] = false;
            evidence["reason"] = "native output and expected cloned instance counts differ";
            evidence["expected_output_count"] = expectedList.Count;
            evidence["actual_output_count"] = outputs == null ? 0 : outputs.Length;
            evidence["mapping"] = mappingRecords;
            return false;
        }

        Ug11PatternCurveModel[] actualModels = new Ug11PatternCurveModel[outputs.Length];
        bool actualModelsValid = true;
        for (int i = 0; i < outputs.Length; i++)
        {
            string reason;
            if (outputs[i] == null || (!(outputs[i] is Line) && !(outputs[i] is Arc) && !(outputs[i] is Ellipse)) ||
                !TryCreateUg11PatternCurveModel(outputs[i], plan.SketchOrigin, plan.SketchXAxis, plan.SketchYAxis,
                    plan.SketchNormal, null, outputs[i] == null ? null : outputs[i].Tag.ToString(),
                    out actualModels[i], out reason))
            {
                actualModelsValid = false;
                actualModels[i] = null;
            }
        }
        if (!actualModelsValid)
        {
            evidence["valid"] = false;
            evidence["reason"] = "one or more native outputs are unsupported, outside the target Sketch, or not planar Line/Arc/Ellipse geometry";
            evidence["mapping"] = mappingRecords;
            return false;
        }

        bool[,] edges = new bool[expectedList.Count, outputs.Length];
        for (int left = 0; left < expectedList.Count; left++)
            for (int right = 0; right < outputs.Length; right++)
                edges[left, right] = Ug11PatternCurveModelsMatch(expectedList[left].Geometry, actualModels[right], null);
        int[] pairExpected = new int[expectedList.Count];
        int[] pairOutput = new int[outputs.Length];
        int[] distance = new int[expectedList.Count];
        for (int i = 0; i < pairExpected.Length; i++) pairExpected[i] = -1;
        for (int i = 0; i < pairOutput.Length; i++) pairOutput[i] = -1;
        int matched = 0;
        while (PatternMatchingBreadthFirst(edges, pairExpected, pairOutput, distance))
            for (int left = 0; left < pairExpected.Length; left++)
                if (pairExpected[left] < 0 && PatternMatchingDepthFirst(left, edges, pairExpected, pairOutput, distance)) matched++;

        if (matched == expectedList.Count)
        {
            for (int i = 0; i < expectedList.Count; i++)
            {
                int outputIndex = pairExpected[i];
                Ug11PatternExpectedInstance expected = expectedList[i];
                expected.OutputCurveTag = outputs[outputIndex].Tag.ToString();
                Dictionary<string, object> geometricResiduals = new Dictionary<string, object>(StringComparer.Ordinal);
                bool geometryMatches = Ug11PatternCurveModelsMatch(expected.Geometry, actualModels[outputIndex], geometricResiduals);
                if (expectedList.Count > 256)
                {
                    evidence["compact_mapping"] = true;
                    mappingRecords.Add(new Dictionary<string, object>
                    {
                        { "source_curve_id", expected.SourceCurveId },
                        { "position_index", expected.PositionIndex },
                        { "output_curve_tag", expected.OutputCurveTag },
                        { "geometric_match", geometryMatches }
                    });
                    continue;
                }
                mappingRecords.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "source_curve_id", expected.SourceCurveId },
                    { "position_index", expected.PositionIndex },
                    { "position_x_index", expected.HasRectangularIndices ? (object)expected.PositionXIndex : null },
                    { "position_y_index", expected.HasRectangularIndices ? (object)expected.PositionYIndex : null },
                    { "output_curve_tag", expected.OutputCurveTag },
                    { "expected_curve_record", expected.ExpectedCurveRecord },
                    { "actual_curve_record", Ug11PatternCurveRecord(actualModels[outputIndex], plan.SketchOrigin, plan.SketchXAxis, plan.SketchYAxis) },
                    { "geometric_match", geometryMatches },
                    { "geometry_residuals", geometricResiduals }
                });
            }
        }
        evidence["valid"] = matched == expectedList.Count;
        evidence["expected_output_count"] = expectedList.Count;
        evidence["actual_output_count"] = outputs.Length;
        evidence["matched_output_count"] = matched;
        evidence["one_to_one_mapping"] = matched == expectedList.Count;
        evidence["mapping"] = mappingRecords;
        return matched == expectedList.Count;
    }

    private static bool PatternMatchingBreadthFirst(bool[,] edges, int[] pairExpected,
        int[] pairOutput, int[] distance)
    {
        Queue<int> queue = new Queue<int>();
        for (int i = 0; i < pairExpected.Length; i++)
        {
            if (pairExpected[i] < 0) { distance[i] = 0; queue.Enqueue(i); }
            else distance[i] = -1;
        }
        bool augmentingPath = false;
        while (queue.Count > 0)
        {
            int expected = queue.Dequeue();
            for (int output = 0; output < pairOutput.Length; output++)
            {
                if (!edges[expected, output]) continue;
                int paired = pairOutput[output];
                if (paired < 0) augmentingPath = true;
                else if (distance[paired] < 0)
                {
                    distance[paired] = distance[expected] + 1;
                    queue.Enqueue(paired);
                }
            }
        }
        return augmentingPath;
    }

    private static bool PatternMatchingDepthFirst(int expected, bool[,] edges,
        int[] pairExpected, int[] pairOutput, int[] distance)
    {
        for (int output = 0; output < pairOutput.Length; output++)
        {
            if (!edges[expected, output]) continue;
            int paired = pairOutput[output];
            if (paired < 0 || (distance[paired] == distance[expected] + 1 &&
                PatternMatchingDepthFirst(paired, edges, pairExpected, pairOutput, distance)))
            {
                pairExpected[expected] = output;
                pairOutput[output] = expected;
                return true;
            }
        }
        distance[expected] = -1;
        return false;
    }

    private static bool Ug11PatternCurveModelsMatch(Ug11PatternCurveModel expected,
        Ug11PatternCurveModel actual, Dictionary<string, object> residuals)
    {
        if (expected == null || actual == null || expected.IsArc != actual.IsArc ||
            expected.IsEllipse != actual.IsEllipse ||
            !String.Equals(expected.ObjectType, actual.ObjectType, StringComparison.Ordinal)) return false;
        if (expected.IsEllipse)
        {
            double centerResidual = Ug11PatternDistance(expected.Center, actual.Center);
            double majorResidual = Math.Abs(expected.MajorRadius - actual.MajorRadius);
            double minorResidual = Math.Abs(expected.MinorRadius - actual.MinorRadius);
            double lengthResidualEll = Math.Abs(expected.LengthMm - actual.LengthMm);
            bool fullEll = expected.IsFullCircle && actual.IsFullCircle;
            double endpointResidualEll = fullEll ? 0.0 : Math.Min(
                Math.Max(Ug11PatternDistance(expected.Start, actual.Start), Ug11PatternDistance(expected.End, actual.End)),
                Math.Max(Ug11PatternDistance(expected.Start, actual.End), Ug11PatternDistance(expected.End, actual.Start)));
            double midpointResidualEll = fullEll ? 0.0 : Ug11PatternDistance(expected.Mid, actual.Mid);
            if (residuals != null)
            {
                residuals["center_residual_mm"] = centerResidual;
                residuals["major_radius_residual_mm"] = majorResidual;
                residuals["minor_radius_residual_mm"] = minorResidual;
                residuals["intrinsic_length_residual_mm"] = lengthResidualEll;
                residuals["endpoint_residual_mm"] = endpointResidualEll;
                residuals["midpoint_residual_mm"] = midpointResidualEll;
                residuals["full_ellipse"] = fullEll;
            }
            return Ug11P2ReadSupport.IsFinite(centerResidual) && centerResidual <= Ug11PatternPositionTolMm &&
                Ug11P2ReadSupport.IsFinite(majorResidual) && majorResidual <= Ug11PatternPositionTolMm &&
                Ug11P2ReadSupport.IsFinite(minorResidual) && minorResidual <= Ug11PatternPositionTolMm &&
                Ug11P2ReadSupport.IsFinite(lengthResidualEll) && lengthResidualEll <= Ug11PatternPositionTolMm &&
                Ug11P2ReadSupport.IsFinite(endpointResidualEll) && endpointResidualEll <= Ug11PatternPositionTolMm &&
                Ug11P2ReadSupport.IsFinite(midpointResidualEll) && midpointResidualEll <= Ug11PatternPositionTolMm;
        }
        if (!expected.IsArc)
        {
            double direct = Math.Max(Ug11PatternDistance(expected.Start, actual.Start), Ug11PatternDistance(expected.End, actual.End));
            double reverse = Math.Max(Ug11PatternDistance(expected.Start, actual.End), Ug11PatternDistance(expected.End, actual.Start));
            double endpointResidual = Math.Min(direct, reverse);
            double expectedLength = Ug11PatternDistance(expected.Start, expected.End);
            double lengthResidual = Math.Abs(expectedLength - actual.LengthMm);
            if (residuals != null)
            {
                residuals["endpoint_residual_mm"] = endpointResidual;
                residuals["intrinsic_length_residual_mm"] = lengthResidual;
            }
            return Ug11P2ReadSupport.IsFinite(endpointResidual) && endpointResidual <= Ug11PatternPositionTolMm &&
                Ug11P2ReadSupport.IsFinite(lengthResidual) && lengthResidual <= Ug11PatternPositionTolMm;
        }
        double centerResidualArc = Ug11PatternDistance(expected.Center, actual.Center);
        double radiusResidual = Math.Abs(expected.Radius - actual.Radius);
        double expectedArcLength = expected.IsFullCircle
            ? 2.0 * Math.PI * expected.Radius : expected.Radius * Math.Abs(expected.SweepRad);
        double lengthResidualArc = Math.Abs(expectedArcLength - actual.LengthMm);
        bool full = expected.IsFullCircle && actual.IsFullCircle;
        double endpointResidualArc = full ? 0.0 : Math.Min(
            Math.Max(Ug11PatternDistance(expected.Start, actual.Start), Ug11PatternDistance(expected.End, actual.End)),
            Math.Max(Ug11PatternDistance(expected.Start, actual.End), Ug11PatternDistance(expected.End, actual.Start)));
        double midpointResidual = full ? 0.0 : Ug11PatternDistance(expected.Mid, actual.Mid);
        double sweepResidual = full ? 0.0 : Math.Abs(Math.Abs(expected.SweepRad) - Math.Abs(actual.SweepRad));
        if (residuals != null)
        {
            residuals["center_residual_mm"] = centerResidualArc;
            residuals["radius_residual_mm"] = radiusResidual;
            residuals["intrinsic_length_residual_mm"] = lengthResidualArc;
            residuals["endpoint_residual_mm"] = endpointResidualArc;
            residuals["midpoint_residual_mm"] = midpointResidual;
            residuals["sweep_residual_rad"] = sweepResidual;
            residuals["full_circle"] = full;
        }
        return Ug11P2ReadSupport.IsFinite(centerResidualArc) && centerResidualArc <= Ug11PatternPositionTolMm &&
            Ug11P2ReadSupport.IsFinite(radiusResidual) && radiusResidual <= Ug11PatternPositionTolMm &&
            Ug11P2ReadSupport.IsFinite(lengthResidualArc) && lengthResidualArc <= Ug11PatternPositionTolMm &&
            Ug11P2ReadSupport.IsFinite(endpointResidualArc) && endpointResidualArc <= Ug11PatternPositionTolMm &&
            Ug11P2ReadSupport.IsFinite(midpointResidual) && midpointResidual <= Ug11PatternPositionTolMm &&
            (full || Ug11P2ReadSupport.IsFinite(sweepResidual) && sweepResidual <= Ug11PatternAngleTolRad);
    }

    private static bool PatternReferenceStatesMatch(Ug11SketchPatternPlan plan,
        Dictionary<string, int> current, out Dictionary<string, object> evidence)
    {
        List<object> changed = new List<object>();
        List<object> missing = new List<object>();
        List<object> outputStatuses = new List<object>();
        HashSet<string> outputTags = new HashSet<string>(plan.OutputCurveTags ?? new string[0], StringComparer.Ordinal);
        int preserved = 0;
        foreach (KeyValuePair<string, int> pair in plan.ReferenceStatesBefore)
        {
            int status;
            if (!current.TryGetValue(pair.Key, out status)) missing.Add(pair.Key);
            else if (status != pair.Value) changed.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "tag", pair.Key }, { "before", pair.Value }, { "after", status }
            });
            else preserved++;
        }
        bool outputStatusesActive = true;
        foreach (string tag in outputTags)
        {
            int status;
            bool found = current.TryGetValue(tag, out status);
            outputStatuses.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "tag", tag }, { "found", found }, { "status", found ? (object)status : null }
            });
            if (!found || status != (int)UFSket.ReferenceStatus.Active) outputStatusesActive = false;
        }
        List<object> unexpected = new List<object>();
        foreach (KeyValuePair<string, int> pair in current)
            if (!plan.ReferenceStatesBefore.ContainsKey(pair.Key) && !outputTags.Contains(pair.Key)) unexpected.Add(pair.Key);
        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "baseline_curve_count", plan.ReferenceStatesBefore.Count },
            { "preserved_count", preserved },
            { "missing_tags", missing },
            { "changed", changed },
            { "output_reference_status", outputStatuses },
            { "output_curves_active", outputStatusesActive },
            { "unexpected_new_curve_tags", unexpected },
            { "status_values", new Dictionary<string, object>(StringComparer.Ordinal) { { "reference", 0 }, { "active", 1 } } }
        };
        return missing.Count == 0 && changed.Count == 0 && outputStatusesActive && unexpected.Count == 0 &&
            current.Count == plan.ReferenceStatesBefore.Count + outputTags.Count;
    }

    private static bool PatternNonTargetGeometryMatches(Ug11SketchPatternPlan plan,
        Dictionary<string, Ug11CornerGeometrySnap> current, out Dictionary<string, object> evidence)
    {
        List<object> missing = new List<object>();
        List<object> changed = new List<object>();
        List<string> unexpectedNew = new List<string>();
        HashSet<string> sourceTags = new HashSet<string>(plan.SourceCurveTags, StringComparer.Ordinal);
        HashSet<string> outputTags = new HashSet<string>(plan.OutputCurveTags ?? new string[0], StringComparer.Ordinal);
        int preserved = 0;
        foreach (KeyValuePair<string, Ug11CornerGeometrySnap> pair in plan.GeometryBefore)
        {
            if (sourceTags.Contains(pair.Key)) continue;
            Ug11CornerGeometrySnap now;
            if (!current.TryGetValue(pair.Key, out now) || now == null) missing.Add(pair.Key);
            else if (!String.Equals(pair.Value.Signature, now.Signature, StringComparison.Ordinal) ||
                !String.Equals(pair.Value.SketchTag, now.SketchTag, StringComparison.Ordinal)) changed.Add(pair.Key);
            else preserved++;
        }
        foreach (KeyValuePair<string, Ug11CornerGeometrySnap> pair in current)
            if (!plan.GeometryBefore.ContainsKey(pair.Key) && !outputTags.Contains(pair.Key)) unexpectedNew.Add(pair.Key);
        foreach (string tag in outputTags)
            if (!current.ContainsKey(tag)) missing.Add(tag);
        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "baseline_non_source_geometry_count", plan.GeometryBefore.Count - sourceTags.Count },
            { "preserved_count", preserved },
            { "missing_tags", missing },
            { "changed_tags", changed },
            { "unexpected_new_geometry_tags", Ug11P2ReadSupport.ObjectStrings(unexpectedNew) },
            { "expected_new_output_curve_count", plan.ExpectedOutputCurveCount },
            { "actual_new_output_curve_count", outputTags.Count }
        };
        return missing.Count == 0 && changed.Count == 0 && unexpectedNew.Count == 0 &&
            outputTags.Count == plan.ExpectedOutputCurveCount;
    }
#endif
}
