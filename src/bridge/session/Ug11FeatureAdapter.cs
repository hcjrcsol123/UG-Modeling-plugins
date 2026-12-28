using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NXOpen;
using NXOpen.Features;
using NXOpen.GeometricUtilities;
using NXOpen.UF;
using NxSketchMcp.M2;

// Bounded UG11 direct adapter for P1+P2+P4 native operations:
// - PrepareDatumPlane (fixed, offset, angle, two_lines)
// - PrepareSketch (principal, free_frame, face_frame, selector_face, datum_frame; 7 primitives; legacy_driving & geometry_only)
// - PrepareExtrude (create/unite/subtract, positive/negative, finite/through_all, solid/sheet on validated whole-sketch Section)
// - ExecutePlan & VerifyPlan with strict IsModified and rollback preservation checks.
public sealed partial class M2OpenModelAdapter : IM3OperationAdapter, IM2FeatureAvailability
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    , IM3DatumPlaneOperationAdapter
#endif
{
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    private static readonly bool Ug11NativeVerificationReady = true;
#else
    private static readonly bool Ug11NativeVerificationReady = false;
#endif

    public bool FeaturePlanAvailable
    {
        get { return Ug11NativeVerificationReady; }
    }

    private sealed class Ug11DimensionRecord
    {
        internal SketchDimensionalConstraint Dimension;
        internal string ConstraintId;
        internal string ConstraintType;
        internal string Role;
        internal string ExpressionName;
        internal string ExpressionRhs;
        internal double ExpectedValueMm;
        internal string UnitSymbol;
        internal List<string> GeometryRefs;
    }

    private sealed class Ug11PrimitiveState
    {
        internal string RequestId;
        internal string Type;
        internal Curve[] Curves;
        internal double[][] LocalEndpointPairs;
        internal bool[] ClosedCurves;
        internal double[] CenterMm;
        internal double[] CornerMm;
        internal double WidthMm;
        internal double HeightMm;
        internal double DiameterMm;
        internal double RadiusMm;
        internal double MajorRadiusMm;
        internal double MinorRadiusMm;
        internal double RotationDeg;
        internal double StartAngleDeg;
        internal double SweepDeg;
        internal double[][] InterpolationPointsMm;
        internal Dictionary<string, object> SplineDefinition;
        internal List<Ug11DimensionRecord> Dimensions;
    }

    private sealed class Ug11FeaturePlan
    {
        internal State Owner;
        internal string Kind;
        internal string RevisionId;
        internal bool DirtyBefore;
        internal string CanonicalBefore;
        internal Dictionary<string, double?> VolumesBefore;
        internal List<object> BodiesBefore;
        internal List<object> FeaturesBefore;
        internal List<object> SketchesBefore;
        internal Dictionary<string, string> BodySignaturesBefore;
        internal string CurvesSignatureBefore;
        internal HashSet<Tag> ObjectTagsBefore;

        internal M3DatumPlaneRequest DatumRequest;
        internal Ug11ResolvedFace DatumReferenceFace;
        internal DatumPlane DatumReferencePlane;
        internal Feature DatumReferenceFeature;
        internal double[] DatumReferenceOrigin;
        internal double[] DatumReferenceNormal;
        internal Ug11LinearReference DatumAxisRef;
        internal double[] DatumAxisStartMm;
        internal double[] DatumAxisEndMm;
        internal double[] DatumExpectedNormal;
        internal Ug11LinearReference DatumLine1Ref;
        internal Ug11LinearReference DatumLine2Ref;
        internal double[] DatumLine1StartMm;
        internal double[] DatumLine1EndMm;
        internal double[] DatumLine2StartMm;
        internal double[] DatumLine2EndMm;
        internal List<string> DatumLine1SourceFeatureIds;
        internal List<string> DatumLine2SourceFeatureIds;
        internal double[] DatumTwoLineExpectedOriginMm;
        internal double[] DatumTwoLineExpectedNormal;

        internal M3SketchRequest SketchRequest;
        internal string SupportKind;
        internal string SupportObjectId;
        internal Ug11ResolvedFace SupportFace;
        internal DatumPlane SupportDatumPlane;
        internal Feature SupportDatumFeature;
        internal Plane SupportPlane;
        internal bool SupportDomainValidated;
        internal Dictionary<string, object> SupportAssociationEvidence;
        internal double[] SupportFrameOrigin;
        internal double[] SupportFrameX;
        internal double[] SupportFrameY;
        internal double[] SupportFrameNormal;
        internal List<Ug11PrimitiveState> Primitives;
        internal List<string> ConstraintIds;
        internal List<object> DrivingDimensions;
        internal Dictionary<string, object> ProfileAnalysis;

        internal M3ExtrudeRequest ExtrudeRequest;
        internal Sketch SourceSketch;
        internal string SketchId;
        internal Dictionary<string, object> SourceSketchBefore;
        internal Body TargetBody;
        internal string TargetBodyId;
        internal string TargetBodyTag;
        internal List<Ug11BodyMeasure> ExtrudeBodiesBefore;
        internal List<Ug11BodyMeasure> ExtrudeBodiesAfter;
        internal Dictionary<string, string> BodyFingerprintsBefore;
        internal Dictionary<string, string> BodyFingerprintsAfter;
        internal List<object> ExpressionsBefore;
        internal Dictionary<string, object> ExistingChamferDefinitionsBefore;
        internal Dictionary<string, object> ExistingEdgeBlendDefinitionsBefore;
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        internal M2NxBridge.Ug11MirrorState Mirror;
        internal Ug11MirrorBaseline ExistingMirrorsBefore;
        internal Ug11MirrorBaseline ExistingMirrorsAfter;
        internal M2NxBridge.Ug11PatternState Pattern;
        internal M2NxBridge.Ug11PatternBaseline ExistingPatternsBefore;
        internal M2NxBridge.Ug11PatternBaseline ExistingPatternsAfter;
        internal M2NxBridge.Ug11HoleState Hole;
        internal M2NxBridge.Ug11HoleBaseline ExistingHolesBefore;
        internal M2NxBridge.Ug11HoleBaseline ExistingHolesAfter;
        internal M2NxBridge.Ug11ThreadState Thread;
        internal M2NxBridge.Ug11HelicalGrooveState Groove;
        internal Ug11SpatialCurveState SpatialCurve;
        internal M2NxBridge.Ug11SweepState Sweep;
#endif
        internal bool ForcePostCommitVerificationFailureForTesting;
        internal Dictionary<string, object> RollbackFailureEvidence;
        internal List<Ug11BodyMeasure> AffectedBodies;
        internal List<string> AffectedBodyIds;
        internal double? ExpectedSheetSurfaceAreaMm2;
        internal double? SheetSurfaceAreaMm2;
        internal Dictionary<string, object> SheetAreaEvidence;
        internal Dictionary<string, object> ExtrudePreservationEvidence;
        internal Dictionary<string, object> BodyEffectEvidence;
        internal bool SourceSketchIsM4CutOnSupportBody;
        internal bool SourceSketchM4CutAttrPresentBefore;
        internal string SourceSketchM4CutAttrRawBefore;
        internal bool AnalysisStateUnknown;
        internal string ExpectedInputDomainFingerprint;
        internal Dictionary<string, object> ExtrudeSectionEvidence;
        internal Dictionary<string, object> ExtrudeDefinitionEvidence;

        internal Sketch CreatedSketch;
        internal Feature CreatedFeature;
        internal DatumPlane CreatedDatumPlane;
        internal Body CreatedBody;
        internal string FeatureId;
        internal string DatumPlaneId;
        internal string CreatedBodyId;
        internal string CreatedBodyTag;

        internal bool Applied;
        internal string AppliedRevision;
        internal string CanonicalAfter;
        internal Dictionary<string, double?> VolumesAfter;
        internal List<object> BodiesAfter;
        internal List<object> FeaturesAfter;
        internal Dictionary<string, string> BodySignaturesAfter;
        internal string CurvesSignatureAfter;
        internal M3ExecutionResult ExecutionResult;
    }

#if UG11_NATIVE_TRIAL || UG11_DIRECT
    public M3PlanSnapshot PrepareDatumPlane(M2ModelBinding binding, M3DatumPlaneRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        if (request == null)
            throw new M2ModelException("INVALID_REQUEST", "datum plane request is required");
        return Ug11Preparation(binding, delegate
        {
            M3DatumPlaneRequest normalized = CloneAndValidateDatumPlaneRequest(request);
            Dictionary<string, object> captured;
            State state = Ug11PrepareState(binding, normalized.RevisionId, out captured);

            Ug11FeaturePlan plan = CreateBasePlan(binding, state, "create_datum_plane", captured);
            plan.DatumRequest = normalized;

            Dictionary<string, object> publicView = new Dictionary<string, object>(StringComparer.Ordinal);
            publicView.Add("kind", "create_datum_plane");
            publicView.Add("revision_id", binding.RevisionId);
            publicView.Add("native_feature_type", "DATUM_PLANE");

            if (String.Equals(normalized.Mode, "offset", StringComparison.Ordinal) ||
                String.Equals(normalized.Mode, "angle", StringComparison.Ordinal))
            {
                if (!String.IsNullOrWhiteSpace(normalized.SupportFaceId))
                {
                    plan.DatumReferenceFace = Ug11P2ReadSupport.ResolveFaceById(
                        state.Part, normalized.SupportFaceId, null, normalized.SupportFaceTag);
                    plan.DatumReferenceOrigin = (double[])plan.DatumReferenceFace.Origin.Clone();
                    plan.DatumReferenceNormal = (double[])plan.DatumReferenceFace.Normal.Clone();
                    plan.SupportKind = "FACE";
                    plan.SupportObjectId = plan.DatumReferenceFace.FaceId;
                    publicView.Add("support_kind", "FACE");
                    publicView.Add("support_face_id", plan.DatumReferenceFace.FaceId);
                    if (normalized.SupportFaceTag != null)
                        publicView.Add("support_face_tag", normalized.SupportFaceTag);
                }
                else
                {
                    plan.DatumReferencePlane = Ug11P2ReadSupport.FindDatumPlane(
                        state.Part, normalized.SupportDatumPlaneId, out plan.DatumReferenceFeature);
                    Point3d sourceOrigin = plan.DatumReferencePlane.Origin;
                    Vector3d sourceNormal = plan.DatumReferencePlane.Normal;
                    plan.DatumReferenceOrigin = new double[] { sourceOrigin.X, sourceOrigin.Y, sourceOrigin.Z };
                    plan.DatumReferenceNormal = new double[] { sourceNormal.X, sourceNormal.Y, sourceNormal.Z };
                    Ug11P2ReadSupport.Normalize3(plan.DatumReferenceNormal);
                    plan.SupportKind = "DATUM_PLANE";
                    plan.SupportObjectId = FormatDatumPlaneReferenceId(plan.DatumReferencePlane, plan.DatumReferenceFeature);
                    publicView.Add("support_kind", "DATUM_PLANE");
                    publicView.Add("support_datum_plane_id", plan.SupportObjectId);
                }

                if (String.Equals(normalized.Mode, "offset", StringComparison.Ordinal))
                {
                    plan.SupportFrameNormal = (double[])plan.DatumReferenceNormal.Clone();
                    plan.SupportFrameOrigin = new double[] {
                        plan.DatumReferenceOrigin[0] + normalized.DistanceMm * plan.DatumReferenceNormal[0],
                        plan.DatumReferenceOrigin[1] + normalized.DistanceMm * plan.DatumReferenceNormal[1],
                        plan.DatumReferenceOrigin[2] + normalized.DistanceMm * plan.DatumReferenceNormal[2]
                    };
                    publicView.Add("mode", "offset");
                    publicView.Add("distance_mm", normalized.DistanceMm);
                    publicView.Add("reference_origin_mm", Ug11P2ReadSupport.NumberList(plan.DatumReferenceOrigin));
                    publicView.Add("reference_normal", Ug11P2ReadSupport.NumberList(plan.DatumReferenceNormal));
                    publicView.Add("expected_origin_mm", Ug11P2ReadSupport.NumberList(plan.SupportFrameOrigin));
                }
                else
                {
                    plan.DatumAxisRef = Ug11P2ReadSupport.FindLinearReferenceById(state.Part, normalized.AxisLineId, "axis_line_id");
                    Ug11P2ReadSupport.ValidateAngleAxisLine(plan.DatumAxisRef, plan.DatumReferenceOrigin,
                        plan.DatumReferenceNormal, out plan.DatumAxisStartMm, out plan.DatumAxisEndMm);
                    double[] axisVector = new double[] {
                        plan.DatumAxisEndMm[0] - plan.DatumAxisStartMm[0],
                        plan.DatumAxisEndMm[1] - plan.DatumAxisStartMm[1],
                        plan.DatumAxisEndMm[2] - plan.DatumAxisStartMm[2]
                    };
                    plan.DatumExpectedNormal = Ug11P2ReadSupport.RotateVectorAroundAxis(
                        plan.DatumReferenceNormal, axisVector, normalized.AngleDeg * Math.PI / 180.0);
                    publicView.Add("mode", "angle");
                    publicView.Add("angle_deg", normalized.AngleDeg);
                    publicView.Add("axis_line_id", plan.DatumAxisRef.Id);
                    publicView.Add("axis_is_edge", plan.DatumAxisRef.IsEdge);
                    publicView.Add("axis_start_mm", Ug11P2ReadSupport.NumberList(plan.DatumAxisStartMm));
                    publicView.Add("axis_end_mm", Ug11P2ReadSupport.NumberList(plan.DatumAxisEndMm));
                    publicView.Add("reference_origin_mm", Ug11P2ReadSupport.NumberList(plan.DatumReferenceOrigin));
                    publicView.Add("reference_normal", Ug11P2ReadSupport.NumberList(plan.DatumReferenceNormal));
                    publicView.Add("expected_normal", Ug11P2ReadSupport.NumberList(plan.DatumExpectedNormal));
                }
            }
            else if (String.Equals(normalized.Mode, "two_lines", StringComparison.Ordinal))
            {
                plan.DatumLine1Ref = Ug11P2ReadSupport.FindLinearReferenceById(state.Part, normalized.Line1Id, "line1_id");
                plan.DatumLine2Ref = Ug11P2ReadSupport.FindLinearReferenceById(state.Part, normalized.Line2Id, "line2_id");
                if (plan.DatumLine1Ref.Object.Tag.Equals(plan.DatumLine2Ref.Object.Tag))
                    throw new M2ModelException("INVALID_REQUEST", "line1_id and line2_id resolve to the same native Line or linear Edge");
                Ug11P2ReadSupport.ValidateTwoLineDatumPlane(plan.DatumLine1Ref, plan.DatumLine2Ref,
                    out plan.DatumLine1StartMm, out plan.DatumLine1EndMm,
                    out plan.DatumLine2StartMm, out plan.DatumLine2EndMm,
                    out plan.DatumTwoLineExpectedOriginMm, out plan.DatumTwoLineExpectedNormal);
                plan.DatumLine1SourceFeatureIds = Ug11P2ReadSupport.LinearReferenceSourceFeatureIds(state.Part, plan.DatumLine1Ref);
                plan.DatumLine2SourceFeatureIds = Ug11P2ReadSupport.LinearReferenceSourceFeatureIds(state.Part, plan.DatumLine2Ref);
                publicView.Add("mode", "two_lines");
                publicView.Add("line1_id", plan.DatumLine1Ref.Id);
                publicView.Add("line2_id", plan.DatumLine2Ref.Id);
                publicView.Add("line1_is_edge", plan.DatumLine1Ref.IsEdge);
                publicView.Add("line2_is_edge", plan.DatumLine2Ref.IsEdge);
                publicView.Add("line1_start_mm", Ug11P2ReadSupport.NumberList(plan.DatumLine1StartMm));
                publicView.Add("line1_end_mm", Ug11P2ReadSupport.NumberList(plan.DatumLine1EndMm));
                publicView.Add("line2_start_mm", Ug11P2ReadSupport.NumberList(plan.DatumLine2StartMm));
                publicView.Add("line2_end_mm", Ug11P2ReadSupport.NumberList(plan.DatumLine2EndMm));
                publicView.Add("line1_source_feature_ids", Ug11P2ReadSupport.ObjectStrings(plan.DatumLine1SourceFeatureIds));
                publicView.Add("line2_source_feature_ids", Ug11P2ReadSupport.ObjectStrings(plan.DatumLine2SourceFeatureIds));
                publicView.Add("expected_plane_origin_mm", Ug11P2ReadSupport.NumberList(plan.DatumTwoLineExpectedOriginMm));
                publicView.Add("expected_normal", Ug11P2ReadSupport.NumberList(plan.DatumTwoLineExpectedNormal));
                publicView.Add("line_endpoint_plane_tolerance_mm", Ug11P2ReadSupport.DatumLinePlaneToleranceMm);
            }
            else
            {
                plan.SupportFrameOrigin = (double[])normalized.OriginMm.Clone();
                plan.SupportFrameNormal = (double[])normalized.Normal.Clone();
                plan.SupportFrameX = (double[])normalized.XAxis.Clone();
                plan.SupportFrameY = Ug11P2ReadSupport.Cross3(plan.SupportFrameNormal, plan.SupportFrameX);
                Ug11P2ReadSupport.Normalize3(plan.SupportFrameY);
                publicView.Add("mode", "fixed");
                publicView.Add("origin_mm", Ug11P2ReadSupport.NumberList(plan.SupportFrameOrigin));
                publicView.Add("normal", Ug11P2ReadSupport.NumberList(plan.SupportFrameNormal));
                publicView.Add("x_axis", Ug11P2ReadSupport.NumberList(plan.SupportFrameX));
            }

            return new M3PlanSnapshot
            {
                Kind = "create_datum_plane",
                RevisionId = binding.RevisionId,
                PublicView = publicView,
                AdapterState = plan
            };
        });
    }
#endif

    public M3PlanSnapshot PrepareSketch(M2ModelBinding binding, M3SketchRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        if (request == null)
            throw new M2ModelException("INVALID_REQUEST", "sketch request is required");
        return Ug11Preparation(binding, delegate
        {
            M3SketchRequest normalized = CloneSketchRequest(request);
            if (normalized.Geometries == null)
                normalized.Geometries = new List<M3SketchGeometryRequest>();
            if (String.IsNullOrEmpty(normalized.ConstraintMode))
                normalized.ConstraintMode = "legacy_driving";
            if (normalized.ConstraintMode != "legacy_driving" && normalized.ConstraintMode != "geometry_only")
                throw new M2ModelException("INVALID_REQUEST", "constraint_mode must be legacy_driving or geometry_only");

            Dictionary<string, object> captured;
            State state = Ug11PrepareState(binding, normalized.RevisionId, out captured);

            bool selectorFaceMode = !String.IsNullOrWhiteSpace(normalized.SupportFaceSelector);
            bool explicitFaceMode = !String.IsNullOrWhiteSpace(normalized.SupportFaceId);
            if (normalized.SupportFaceTag != null &&
                (String.IsNullOrWhiteSpace(normalized.SupportFaceTag) || !explicitFaceMode))
                throw new M2ModelException("INVALID_REQUEST", "support_face_tag requires a non-empty support_face_id and support_face_tag");
            bool datumPlaneMode = !String.IsNullOrWhiteSpace(normalized.SupportDatumPlaneId);
            bool customFrameMode = (normalized.Normal != null || normalized.XAxis != null) &&
                String.IsNullOrWhiteSpace(normalized.SupportFaceId) &&
                String.IsNullOrWhiteSpace(normalized.SupportDatumPlaneId) &&
                normalized.SupportFaceTag == null;
            int frameModes = (selectorFaceMode ? 1 : 0) + (explicitFaceMode ? 1 : 0) +
                (datumPlaneMode ? 1 : 0) + (customFrameMode ? 1 : 0);
            if (frameModes > 1)
                throw new M2ModelException("INVALID_REQUEST", "sketch request must select exactly one frame/support mode");

            Ug11ResolvedFace resolvedSupportFace = null;
            DatumPlane resolvedSupportDatumPlane = null;
            Feature resolvedSupportDatumFeature = null;

            if (selectorFaceMode)
            {
                if (normalized.Plane != null || normalized.OriginMm != null || normalized.Normal != null || normalized.XAxis != null ||
                    normalized.SupportFaceId != null || normalized.SupportFaceTag != null || normalized.SupportDatumPlaneId != null)
                    throw new M2ModelException("INVALID_REQUEST", "selector face sketch mode cannot include plane, origin_mm, normal, x_axis, or other support ids");
                if (normalized.FaceOriginOffsetMm == null || normalized.FaceOriginOffsetMm.Length != 2)
                    throw new M2ModelException("INVALID_REQUEST", "face_origin_offset_mm must contain two local coordinates");
                Ug11P2ReadSupport.EnsureFinite(normalized.FaceOriginOffsetMm[0], "face_origin_offset_mm");
                Ug11P2ReadSupport.EnsureFinite(normalized.FaceOriginOffsetMm[1], "face_origin_offset_mm");
            }
            else if (explicitFaceMode)
            {
                if (normalized.Plane != null || normalized.OriginMm == null || normalized.OriginMm.Length != 3 ||
                    normalized.Normal != null || normalized.XAxis == null || normalized.XAxis.Length != 3 ||
                    normalized.SupportFaceSelector != null || normalized.FaceOriginOffsetMm != null ||
                    normalized.SupportDatumPlaneId != null)
                    throw new M2ModelException("INVALID_REQUEST", "face-supported sketch requires support_face_id, origin_mm, and x_axis only");
                for (int i = 0; i < 3; i++) Ug11P2ReadSupport.EnsureFinite(normalized.OriginMm[i], "origin_mm");
                for (int i = 0; i < 3; i++) Ug11P2ReadSupport.EnsureFinite(normalized.XAxis[i], "x_axis");
                resolvedSupportFace = Ug11P2ReadSupport.ResolveFaceById(
                    state.Part, normalized.SupportFaceId, normalized.SupportBodyId, normalized.SupportFaceTag);
                normalized.Normal = (double[])resolvedSupportFace.Normal.Clone();
                NormalizeFrameAxes(normalized.Normal, normalized.XAxis);
                double[] projectedOrigin = (double[])normalized.OriginMm.Clone();
                Ug11P2ReadSupport.ValidateFrameOnFace(resolvedSupportFace, projectedOrigin, normalized.Normal);
                normalized.OriginMm = projectedOrigin;
            }
            else if (datumPlaneMode)
            {
                if (normalized.Plane != null || normalized.Normal != null || normalized.XAxis == null || normalized.XAxis.Length != 3 ||
                    normalized.SupportFaceSelector != null || normalized.SupportFaceId != null ||
                    normalized.SupportFaceTag != null || normalized.FaceOriginOffsetMm != null ||
                    normalized.SupportBodyId != null)
                    throw new M2ModelException("INVALID_REQUEST", "datum-supported sketch requires support_datum_plane_id and x_axis, with optional origin_mm");
                resolvedSupportDatumPlane = Ug11P2ReadSupport.FindDatumPlane(
                    state.Part, normalized.SupportDatumPlaneId, out resolvedSupportDatumFeature);
                if (normalized.OriginMm == null)
                {
                    Point3d datumOrigin = resolvedSupportDatumPlane.Origin;
                    normalized.OriginMm = new double[] { datumOrigin.X, datumOrigin.Y, datumOrigin.Z };
                }
                else
                {
                    if (normalized.OriginMm.Length != 3)
                        throw new M2ModelException("INVALID_REQUEST", "origin_mm must contain three world coordinates");
                    for (int i = 0; i < 3; i++) Ug11P2ReadSupport.EnsureFinite(normalized.OriginMm[i], "origin_mm");
                }
                for (int i = 0; i < 3; i++) Ug11P2ReadSupport.EnsureFinite(normalized.XAxis[i], "x_axis");
                normalized.Normal = new double[] {
                    resolvedSupportDatumPlane.Normal.X,
                    resolvedSupportDatumPlane.Normal.Y,
                    resolvedSupportDatumPlane.Normal.Z
                };
                NormalizeFrameAxes(normalized.Normal, normalized.XAxis);
                Ug11P2ReadSupport.ValidateFrameOnDatumPlane(resolvedSupportDatumPlane, normalized.OriginMm, normalized.Normal);
            }
            else if (customFrameMode)
            {
                if (normalized.Plane != null || normalized.OriginMm == null || normalized.OriginMm.Length != 3 ||
                    normalized.Normal == null || normalized.XAxis == null ||
                    normalized.Normal.Length != 3 || normalized.XAxis.Length != 3 ||
                    normalized.SupportFaceSelector != null || normalized.SupportFaceId != null ||
                    normalized.SupportFaceTag != null || normalized.SupportDatumPlaneId != null ||
                    normalized.SupportBodyId != null || normalized.FaceOriginOffsetMm != null)
                    throw new M2ModelException("INVALID_REQUEST", "free sketch frame requires origin_mm, normal, and x_axis");
                for (int i = 0; i < 3; i++) Ug11P2ReadSupport.EnsureFinite(normalized.OriginMm[i], "origin_mm");
                NormalizeFrameAxes(normalized.Normal, normalized.XAxis);
            }
            else
            {
                if (normalized.SupportBodyId != null || normalized.FaceOriginOffsetMm != null)
                    throw new M2ModelException("INVALID_REQUEST", "principal sketch mode cannot include face selector fields");
                if (normalized.Plane != "XY" && normalized.Plane != "XZ" && normalized.Plane != "YZ")
                    throw new M2ModelException("INVALID_REQUEST", "plane must be XY, XZ, or YZ");
                if (normalized.OriginMm == null || normalized.OriginMm.Length != 3)
                    throw new M2ModelException("INVALID_REQUEST", "origin_mm must contain three world coordinates");
                for (int i = 0; i < 3; i++) Ug11P2ReadSupport.EnsureFinite(normalized.OriginMm[i], "origin_mm");
            }

            ValidateSketchGeometries(normalized.Geometries);

            Ug11FeaturePlan plan = CreateBasePlan(binding, state, "create_sketch", captured);
            plan.SketchRequest = normalized;
            plan.SupportKind = selectorFaceMode ? "FACE_SELECTOR" : explicitFaceMode ? "FACE" :
                datumPlaneMode ? "DATUM_PLANE" : customFrameMode ? "WORLD_FRAME" : "PRINCIPAL_PLANE";

            if (selectorFaceMode)
            {
                plan.SupportFace = ResolveUg11SelectorUniqueFace(state.Part, normalized.SupportFaceSelector, normalized.SupportBodyId);
                plan.SupportDomainValidated = Ug11P2ReadSupport.ValidateSelectorSketchProfile(
                    plan.SupportFace, normalized.Geometries, normalized.FaceOriginOffsetMm, out plan.SupportAssociationEvidence);
                plan.SupportFrameOrigin = Ug11P2ReadSupport.OffsetFrameOrigin(plan.SupportFace, normalized.FaceOriginOffsetMm);
                plan.SupportFrameX = (double[])plan.SupportFace.XAxis.Clone();
                plan.SupportFrameY = (double[])plan.SupportFace.YAxis.Clone();
                plan.SupportFrameNormal = (double[])plan.SupportFace.Normal.Clone();
                plan.SupportObjectId = plan.SupportFace.FaceId;
            }
            else if (explicitFaceMode)
            {
                plan.SupportFace = resolvedSupportFace;
                plan.SupportObjectId = resolvedSupportFace.FaceId;
                plan.SupportFrameOrigin = (double[])normalized.OriginMm.Clone();
                plan.SupportFrameX = (double[])normalized.XAxis.Clone();
                plan.SupportFrameNormal = (double[])normalized.Normal.Clone();
                plan.SupportFrameY = Ug11P2ReadSupport.Cross3(plan.SupportFrameNormal, plan.SupportFrameX);
                Ug11P2ReadSupport.Normalize3(plan.SupportFrameY);
            }
            else if (datumPlaneMode)
            {
                plan.SupportDatumPlane = resolvedSupportDatumPlane;
                plan.SupportDatumFeature = resolvedSupportDatumFeature;
                plan.SupportObjectId = FormatDatumPlaneReferenceId(resolvedSupportDatumPlane, resolvedSupportDatumFeature);
                plan.SupportFrameOrigin = (double[])normalized.OriginMm.Clone();
                plan.SupportFrameX = (double[])normalized.XAxis.Clone();
                plan.SupportFrameNormal = (double[])normalized.Normal.Clone();
                plan.SupportFrameY = Ug11P2ReadSupport.Cross3(plan.SupportFrameNormal, plan.SupportFrameX);
                Ug11P2ReadSupport.Normalize3(plan.SupportFrameY);
            }
            else if (customFrameMode)
            {
                plan.SupportFrameOrigin = (double[])normalized.OriginMm.Clone();
                plan.SupportFrameX = (double[])normalized.XAxis.Clone();
                plan.SupportFrameNormal = (double[])normalized.Normal.Clone();
                plan.SupportFrameY = Ug11P2ReadSupport.Cross3(plan.SupportFrameNormal, plan.SupportFrameX);
                Ug11P2ReadSupport.Normalize3(plan.SupportFrameY);
            }
            else
            {
                GetPrincipalAxes(normalized.Plane, out plan.SupportFrameX, out plan.SupportFrameY, out plan.SupportFrameNormal);
                plan.SupportFrameOrigin = (double[])normalized.OriginMm.Clone();
            }

            Dictionary<string, object> publicView = new Dictionary<string, object>(StringComparer.Ordinal);
            publicView.Add("kind", "create_sketch");
            publicView.Add("revision_id", binding.RevisionId);
            if (selectorFaceMode)
            {
                publicView.Add("support_face_selector", normalized.SupportFaceSelector);
                publicView.Add("support_body_id", plan.SupportFace.BodyId);
                publicView.Add("face_origin_offset_mm", Ug11P2ReadSupport.NumberList(normalized.FaceOriginOffsetMm));
                publicView.Add("support_face", Ug11P2ReadSupport.FaceCandidateRecord(plan.SupportFace));
                publicView.Add("support_frame", Ug11P2ReadSupport.FrameRecord(
                    plan.SupportFrameOrigin, plan.SupportFrameX, plan.SupportFrameY, plan.SupportFrameNormal));
                publicView.Add("support_domain", plan.SupportAssociationEvidence);
            }
            else if (explicitFaceMode || datumPlaneMode || customFrameMode)
            {
                publicView.Add("frame_mode", plan.SupportKind);
                publicView.Add("origin_mm", Ug11P2ReadSupport.NumberList(plan.SupportFrameOrigin));
                publicView.Add("normal", Ug11P2ReadSupport.NumberList(plan.SupportFrameNormal));
                publicView.Add("x_axis", Ug11P2ReadSupport.NumberList(plan.SupportFrameX));
                publicView.Add("support_id", plan.SupportObjectId);
                if (explicitFaceMode)
                {
                    publicView.Add("support_face", Ug11P2ReadSupport.FaceCandidateRecord(plan.SupportFace));
                    if (normalized.SupportFaceTag != null)
                        publicView.Add("support_face_tag", normalized.SupportFaceTag);
                }
            }
            else
            {
                publicView.Add("plane", normalized.Plane);
                publicView.Add("origin_mm", Ug11P2ReadSupport.NumberList(normalized.OriginMm));
            }
            if (normalized.ConstraintMode == "geometry_only")
                publicView.Add("constraint_mode", normalized.ConstraintMode);
            publicView.Add("geometries", BuildSketchGeometryPublicRecords(normalized.Geometries));
            publicView.Add("driving_dimensions", normalized.ConstraintMode == "geometry_only"
                ? new List<object>() : BuildExpectedDrivingDimensionRecords(normalized.Geometries));

            return new M3PlanSnapshot
            {
                Kind = "create_sketch",
                RevisionId = binding.RevisionId,
                PublicView = publicView,
                AdapterState = plan
            };
        });
    }

    public M3PlanSnapshot PrepareExtrude(M2ModelBinding binding, M3ExtrudeRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        if (request == null || String.IsNullOrWhiteSpace(request.SketchId))
            throw new M2ModelException("INVALID_REQUEST", "extrude requires sketch_id");
        return Ug11Preparation(binding, delegate
        {
            M3ExtrudeRequest normalized = Ug11ExtrudeSupport.NormalizeAndValidateRequest(request);
            normalized.FeatureName = request.FeatureName;
            Dictionary<string, object> captured;
            State state = Ug11PrepareState(binding, normalized.RevisionId, out captured);

            Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, normalized.SketchId);
            if (sketch.Feature == null || sketch.Feature.IsOccurrence ||
                sketch.Feature.OwningPart == null || sketch.Feature.OwningPart.Tag != state.Part.Tag)
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "extrude requires a native work-part Sketch feature");

            Dictionary<string, object> profileAnalysis;
            try
            {
                profileAnalysis = V2SketchProfileAnalyzer.AnalyzeF12WholeSketchSection(state.Part, sketch);
            }
            catch (V2SketchProfileAnalyzer.SectionCleanupException)
            {
                throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                    "temporary Section analysis could not prove that the Work Part was restored");
            }
            if (!Ug11ExtrudeSupport.IsWholeSketchSectionVerified(profileAnalysis))
            {
                object failureValue;
                string reason = profileAnalysis != null && profileAnalysis.TryGetValue("failure_reason", out failureValue)
                    ? Convert.ToString(failureValue, CultureInfo.InvariantCulture)
                    : "whole-sketch profile analysis did not verify";
                throw new M2ModelException("UNSUPPORTED_PROFILE",
                    "Extrude whole-sketch profile is invalid or could not be verified: " + reason);
            }
            int openChains = Ug11ExtrudeSupport.ReadProfileCount(profileAnalysis, "open_component_count");
            int closedLoops = Ug11ExtrudeSupport.ReadProfileCount(profileAnalysis, "valid_closed_component_count");
            if (normalized.ProfileOutput == "solid" && (openChains != 0 || closedLoops <= 0))
                throw new M2ModelException("UNSUPPORTED_PROFILE",
                    "Solid Extrude requires only valid closed profile loops; open curves must request profile_output=sheet.");
            if (openChains + closedLoops <= 0)
                throw new M2ModelException("UNSUPPORTED_PROFILE",
                    "Extrude requires at least one valid active non-reference curve profile.");

            Body target = null;
            string targetId = null;
            string targetTag = null;
            if (normalized.Mode != "create")
            {
                target = Ug11P2ReadSupport.FindBody(state.Part, normalized.TargetBodyId);
                if (!target.IsSolidBody)
                    throw new M2ModelException("UNSUPPORTED_BODY", "boolean Extrude target must identify one solid body");
                targetId = Ug11P2ReadSupport.RequiredJournalId(target, "target body");
                targetTag = target.Tag.ToString();
            }

            Ug11FeaturePlan plan = CreateBasePlan(binding, state, "create_extrude", captured);
            plan.ExtrudeRequest = normalized;
            plan.SourceSketch = sketch;
            plan.SketchId = Ug11P2ReadSupport.RequiredJournalId(sketch, "sketch");
            if (sketch.Feature != null)
            {
                bool m4CutPresentBefore;
                string m4CutRawBefore;
                Ug11P2ReadSupport.TryReadM4CutAttributeRaw(sketch.Feature, out m4CutPresentBefore, out m4CutRawBefore);
                plan.SourceSketchM4CutAttrPresentBefore = m4CutPresentBefore;
                plan.SourceSketchM4CutAttrRawBefore = m4CutRawBefore;
            }
            plan.SourceSketchBefore = Ug11P2ReadSupport.BuildSketchDetail(
                state.Part, sketch, state.Part.PartUnits.ToString(), null, "M3_ANALYSIS_STATE_UNKNOWN");
            plan.TargetBody = target;
            plan.TargetBodyId = targetId;
            plan.TargetBodyTag = targetTag;
            plan.ProfileAnalysis = profileAnalysis;
            plan.ExpectedInputDomainFingerprint = Ug11ExtrudeSupport.GetProfileFingerprint(
                profileAnalysis, "input_geometry_domain_fingerprint");
            plan.ExpressionsBefore = (List<object>)captured["expressions"];
            plan.ExtrudeBodiesBefore = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
            plan.BodyFingerprintsBefore = Ug11ExtrudeSupport.CaptureBodyFingerprints(state.Part, plan.ExtrudeBodiesBefore);
            plan.ExistingChamferDefinitionsBefore = Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(
                state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
            plan.ExistingEdgeBlendDefinitionsBefore = Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(
                state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            plan.ExistingMirrorsBefore = Ug11BoxEdgeSupport.CaptureMirrorBaseline(state.Session, state.Part);
            plan.ExistingPatternsBefore = M2NxBridge.Ug11FeaturePatternSupport.CapturePatternBaseline(state.Session, state.Part);
            plan.ExistingHolesBefore = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(state.Session, UFSession.GetUFSession(), state.Part);
#endif

            bool isFinite = String.Equals(normalized.Extent, "finite", StringComparison.Ordinal);
            Dictionary<string, object> publicView = new Dictionary<string, object>(StringComparer.Ordinal);
            publicView.Add("kind", "create_extrude");
            publicView.Add("revision_id", binding.RevisionId);
            publicView.Add("sketch_id", plan.SketchId);
            publicView.Add("mode", normalized.Mode);
            publicView.Add("profile_output", normalized.ProfileOutput);
            publicView.Add("direction", normalized.Direction);
            publicView.Add("extent", normalized.Extent);
            publicView.Add("start_offset_mm", Ug11P2ReadSupport.CleanZero(normalized.StartOffsetMm));
            publicView.Add("end_offset_mm", isFinite ? (object)Ug11P2ReadSupport.CleanZero(normalized.EndOffsetMm) : null);
            publicView.Add("span_mm", isFinite ? (object)Ug11P2ReadSupport.CleanZero(normalized.EndOffsetMm - normalized.StartOffsetMm) : null);
            publicView.Add("depth_mm", isFinite && normalized.StartOffsetMm == 0.0
                ? (object)Ug11P2ReadSupport.CleanZero(normalized.EndOffsetMm) : null);
            publicView.Add("profile_analysis", profileAnalysis);
            publicView.Add("target_body_id", targetId);
            publicView.Add("target_body_before", targetId == null
                ? null : Ug11ExtrudeSupport.FindBodyMeasure(plan.ExtrudeBodiesBefore, targetId).PublicRecord);
            publicView.Add("non_target_bodies_before", Ug11ExtrudeSupport.BodyMeasureRecords(plan.ExtrudeBodiesBefore, targetId));

            return new M3PlanSnapshot
            {
                Kind = "create_extrude",
                RevisionId = binding.RevisionId,
                SketchId = plan.SketchId,
                PublicView = publicView,
                AdapterState = plan
            };
        });
    }

    public M3ExecutionResult ExecutePlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        if (!Ug11NativeVerificationReady)
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_VERIFICATION_UNAVAILABLE", ErrorMessage = "UG11 feature execution is disabled" };
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        if (prepared != null && prepared.Kind == "edit_sketch_corner")
            return ExecuteUg11SketchCornerPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "edit_sketch_offset")
            return ExecuteUg11SketchOffsetPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "edit_sketch_pattern")
            return ExecuteUg11SketchPatternPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "edit_sketch_projection")
            return ExecuteUg11SketchProjectionPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "edit_sketch_reference_conversion")
            return ExecuteUg11SketchReferenceConversionPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "create_revolve")
            return ExecuteUg11RevolvePlan(binding, prepared);
        if (prepared != null && prepared.Kind == "create_boolean")
            return ExecuteUg11BooleanPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "create_chamfer")
            return ExecuteUg11ChamferPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "create_edge_blend")
            return ExecuteEdgeBlendPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "create_feature_mirror")
            return ExecuteFeatureMirrorPlan(binding, prepared.AdapterState as Ug11FeaturePlan);
        if (prepared != null && prepared.Kind == "create_feature_pattern")
            return ExecuteFeaturePatternPlan(binding, prepared.AdapterState as Ug11FeaturePlan);
        if (prepared != null && prepared.Kind == "create_hole")
            return ExecuteHolePlan(binding, prepared.AdapterState as Ug11FeaturePlan);
        if (prepared != null && prepared.Kind == "create_thread")
            return ExecuteThreadPlan(binding, prepared.AdapterState as Ug11FeaturePlan);
        if (prepared != null && prepared.Kind == "create_helical_groove")
            return ExecuteHelicalGroovePlan(binding, prepared.AdapterState as Ug11FeaturePlan);
        if (prepared != null && prepared.Kind == "create_spatial_curve")
            return ExecuteSpatialCurvePlan(binding, prepared.AdapterState as Ug11FeaturePlan);
        if (prepared != null && prepared.Kind == "create_sweep")
            return ExecuteSweepPlan(binding, prepared, prepared.AdapterState as Ug11FeaturePlan);
#else
        if (prepared != null && prepared.Kind == "edit_sketch_corner")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 sketch corner execution is disabled" };
        if (prepared != null && prepared.Kind == "edit_sketch_offset")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 sketch offset execution is disabled" };
        if (prepared != null && prepared.Kind == "edit_sketch_pattern")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 sketch pattern execution is disabled" };
        if (prepared != null && prepared.Kind == "edit_sketch_projection")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 sketch projection execution is disabled" };
        if (prepared != null && prepared.Kind == "edit_sketch_reference_conversion")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 sketch reference conversion execution is disabled in this adapter mode" };
        if (prepared != null && prepared.Kind == "create_revolve")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 revolve execution is disabled" };
        if (prepared != null && prepared.Kind == "create_boolean")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 boolean execution is disabled" };
        if (prepared != null && prepared.Kind == "create_chamfer")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 chamfer execution is disabled" };
        if (prepared != null && prepared.Kind == "create_edge_blend")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 edge blend execution is disabled" };
        if (prepared != null && prepared.Kind == "create_feature_mirror")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 feature mirror execution is disabled" };
        if (prepared != null && prepared.Kind == "create_feature_pattern")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 feature pattern execution is disabled" };
        if (prepared != null && prepared.Kind == "create_hole")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 hole execution is disabled" };
        if (prepared != null && prepared.Kind == "create_thread")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 thread execution is disabled" };
        if (prepared != null && prepared.Kind == "create_helical_groove")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 helical groove execution is disabled" };
        if (prepared != null && prepared.Kind == "create_spatial_curve")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 spatial curve execution is disabled" };
        if (prepared != null && prepared.Kind == "create_sweep")
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "UG11_OPERATION_UNSUPPORTED", ErrorMessage = "UG11 sweep execution is disabled" };
#endif
        Ug11FeaturePlan plan = prepared == null ? null : prepared.AdapterState as Ug11FeaturePlan;
        if (plan == null || (prepared.Kind != "create_datum_plane" && prepared.Kind != "create_sketch" && prepared.Kind != "create_extrude"))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "INVALID_PLAN", ErrorMessage = "plan has no retained UG11 adapter state" };

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = ex.Code, ErrorMessage = ex.Message };
        }
        if (!Object.ReferenceEquals(state, plan.Owner) || binding.IsReadOnly ||
            (binding.ArtifactScope != "saved_independent_copy" && binding.ArtifactScope != "current_work_part"))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_BINDING", ErrorMessage = "binding changed" };
        string bindingReason = null;
        bool bindingCurrent;
        try { bindingCurrent = IsBindingCurrent(binding, out bindingReason); }
        catch (M2ModelException ex)
        {
            if (IsAnalysisStateUnknownErrorCode(ex.Code))
                return new M3ExecutionResult { State = "UNKNOWN", RevisionId = binding.RevisionId,
                    Result = ex.Diagnostics, ErrorCode = ex.Code, ErrorMessage = ex.Message };
            throw;
        }
        if (!bindingCurrent)
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_BINDING", ErrorMessage = bindingReason ?? "binding changed" };
        UFSession uf = UFSession.GetUFSession();
        bool dirtyBeforeExecute;
        try { dirtyBeforeExecute = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex)
        {
            return new M3ExecutionResult { State = "UNKNOWN", RevisionId = binding.RevisionId,
                ErrorCode = "M3_ANALYSIS_STATE_UNKNOWN",
                ErrorMessage = "could not read dirty state before feature execution (" + ex.GetType().Name + ")" };
        }
        if (plan.Applied)
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN", ErrorMessage = "plan has already been applied" };
        if (state.Session.ActiveSketch != null)
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "NX_BUSY", ErrorMessage = "a sketch is active" };

        if (plan.Kind == "create_extrude")
        {
            M3ExecutionResult preflightFailure = PreflightExtrudeBeforeTransaction(binding, state, plan, dirtyBeforeExecute);
            if (preflightFailure != null)
                return preflightFailure;
        }

        Dictionary<string, object> resultEvidence = null;
        M3ExecutionResult outcome = Ug11WriteTransaction.Execute(
            state.Session,
            plan.RevisionId,
            delegate
            {
                if (plan.Kind == "create_extrude")
                {
                    if (state.Session.ActiveSketch != null) return false;
                    plan.DirtyBefore = dirtyBeforeExecute;
                    plan.ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
                    return true;
                }
                Ug11WriteScope.Validate(state.Session, state.Part);
                if (state.Session.ActiveSketch != null) return false;
                Dictionary<string, object> current = Capture(binding, state);
                if (!String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
                    return false;
                Dictionary<string, double?> currentVolumes;
                string currentCanonical = Ug11InventoryRevision.SemanticProjection(current, out currentVolumes);
                if (!String.Equals(currentCanonical, plan.CanonicalBefore, StringComparison.Ordinal) ||
                    !Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, currentVolumes))
                    return false;
                Dictionary<string, string> bodySigsNow = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
                if (!StringDictionariesEqual(plan.BodySignaturesBefore, bodySigsNow))
                    return false;
                string curvesNow = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
                if (!String.Equals(plan.CurvesSignatureBefore, curvesNow, StringComparison.Ordinal))
                    return false;
                plan.DirtyBefore = dirtyBeforeExecute;
                plan.ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
                return true;
            },
            delegate
            {
                Session.UndoMarkId stepMark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "UG11 step update");
                Exception executionError = null;
                try
                {
                    if (plan.Kind == "create_datum_plane")
                        resultEvidence = ExecuteDatumPlaneCore(state, plan, stepMark);
                    else if (plan.Kind == "create_sketch")
                        resultEvidence = ExecuteSketchCore(state, plan, stepMark);
                    else
                        resultEvidence = ExecuteExtrudeCore(state, plan, stepMark);
                    return resultEvidence;
                }
                catch (Exception ex)
                {
                    executionError = ex;
                    if (IsAnalysisStateUnknownException(ex))
                        plan.AnalysisStateUnknown = true;
                    throw;
                }
                finally
                {
                    try { state.Session.DeleteUndoMark(stepMark, null); }
                    catch (Exception deleteEx)
                    {
                        plan.AnalysisStateUnknown = true;
                        Dictionary<string, object> diag = new Dictionary<string, object>(StringComparer.Ordinal);
                        diag.Add("cleanup_stage", "DeleteUndoMark(stepMark)");
                        diag.Add("cleanup_exception_type", deleteEx.GetType().Name);
                        diag.Add("cleanup_exception_message", deleteEx.Message);
                        string message = "failed to delete step undo mark (" + deleteEx.GetType().Name + ")";
                        if (executionError != null)
                        {
                            diag.Add("original_exception_type", executionError.GetType().Name);
                            diag.Add("original_exception_message", executionError.Message);
                            M2ModelException origModel = executionError as M2ModelException;
                            if (origModel != null) diag.Add("original_error_code", origModel.Code);
                            message += "; original error (" + executionError.GetType().Name + "): " + executionError.Message;
                        }
                        throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", message, diag);
                    }
                }
            },
            delegate
            {
                try
                {
                    return VerifyImmediateApplied(binding, state, plan, resultEvidence);
                }
                catch (Exception ex)
                {
                    if (IsAnalysisStateUnknownException(ex))
                        plan.AnalysisStateUnknown = true;
                    throw;
                }
            },
            delegate
            {
                try
                {
                    if (plan.AnalysisStateUnknown) return false;
                    if (state.Session.ActiveSketch != null)
                    {
                        try { state.Session.ActiveSketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly); }
                        catch { return false; }
                    }
                    if (state.Session.ActiveSketch != null) return false;
                    if (uf.Part.IsModified(state.Part.Tag) != plan.DirtyBefore)
                        return false;
                    HashSet<Tag> tagsNow = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
                    if (!Ug11P2ReadSupport.SameTagSets(plan.ObjectTagsBefore, tagsNow))
                        return false;
                    Dictionary<string, object> current = Capture(binding, state);
                    Dictionary<string, double?> currentVolumes;
                    string currentCanonical = Ug11InventoryRevision.SemanticProjection(current, out currentVolumes);
                    if (!String.Equals(currentCanonical, plan.CanonicalBefore, StringComparison.Ordinal) ||
                        !Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, currentVolumes))
                        return false;
                    Dictionary<string, string> bodySigsRestoredNow = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
#if UG11_NATIVE_TRIAL || UG11_DIRECT
                    Ug11MirrorBaseline restoredMirrors = plan.Kind == "create_extrude"
                        ? Ug11BoxEdgeSupport.CaptureMirrorBaseline(state.Session, state.Part)
                        : null;
                    M2NxBridge.Ug11PatternBaseline restoredPatterns = plan.Kind == "create_extrude"
                        ? M2NxBridge.Ug11FeaturePatternSupport.CapturePatternBaseline(state.Session, state.Part)
                        : null;
                    M2NxBridge.Ug11HoleBaseline restoredHoles = plan.Kind == "create_extrude"
                        ? M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(state.Session, uf, state.Part)
                        : null;
                    HashSet<string> mirrorOutputTags = plan.ExistingMirrorsBefore == null
                        ? new HashSet<string>(StringComparer.Ordinal)
                        : plan.ExistingMirrorsBefore.OutputBodyTags;
                    HashSet<string> patternOutputTags = plan.ExistingPatternsBefore == null
                        ? new HashSet<string>(StringComparer.Ordinal)
                        : plan.ExistingPatternsBefore.OutputBodyTags;
                    HashSet<string> excludedOutputTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
                        mirrorOutputTags, patternOutputTags);
                    if (plan.Kind == "create_extrude")
                    {
                        if (!StringDictionariesEqual(
                            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodySignaturesBefore, excludedOutputTags),
                            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodySigsRestoredNow, excludedOutputTags)))
                            return false;
                    }
                    else
#endif
                    if (!StringDictionariesEqual(plan.BodySignaturesBefore, bodySigsRestoredNow))
                        return false;
                    if (!String.Equals(plan.CurvesSignatureBefore, Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null), StringComparison.Ordinal))
                        return false;
                    if (plan.Kind == "create_extrude")
                    {
                        if (plan.SourceSketch != null && plan.SourceSketch.Feature != null)
                        {
                            bool hasNow;
                            string rawNow;
                            Ug11P2ReadSupport.TryReadM4CutAttributeRaw(plan.SourceSketch.Feature, out hasNow, out rawNow);
                            if (hasNow != plan.SourceSketchM4CutAttrPresentBefore ||
                                !String.Equals(rawNow, plan.SourceSketchM4CutAttrRawBefore, StringComparison.Ordinal))
                                return false;
                        }
                        if (!String.Equals(M2Json.CanonicalText(plan.ExpressionsBefore),
                                M2Json.CanonicalText(current["expressions"]), StringComparison.Ordinal) ||
                            !String.Equals(M2Json.CanonicalText(plan.FeaturesBefore),
                                M2Json.CanonicalText(current["features"]), StringComparison.Ordinal))
                            return false;
                        Dictionary<string, object> ignoredBodyEv;
                        List<Ug11BodyMeasure> restoredBodies = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
                        if (!Ug11ExtrudeSupport.BodyMeasuresEqual(plan.ExtrudeBodiesBefore, restoredBodies, out ignoredBodyEv))
                            return false;
                        Dictionary<string, object> ignoredFpEv;
                        Dictionary<string, string> restoredFingerprints = Ug11ExtrudeSupport.CaptureBodyFingerprints(state.Part, restoredBodies);
#if UG11_NATIVE_TRIAL || UG11_DIRECT
                        if (!M2NxBridge.Ug11FeaturePatternSupport.CompareFingerprintsWithPatternsAndMirrors(
                            plan.BodyFingerprintsBefore, restoredFingerprints,
                            plan.ExistingMirrorsBefore, restoredMirrors,
                            plan.ExistingPatternsBefore, restoredPatterns,
                            excludedOutputTags, out ignoredFpEv))
                            return false;
                        if (!Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsBefore, restoredMirrors))
                            return false;
                        if (!M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsBefore, restoredPatterns))
                            return false;
                        string ignoredHoleRestoreReason;
                        if (!M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesBefore, restoredHoles, null, out ignoredHoleRestoreReason))
                            return false;
#else
                        if (!Ug11ExtrudeSupport.BodyFingerprintsEqual(plan.BodyFingerprintsBefore, restoredFingerprints, out ignoredFpEv))
                            return false;
#endif
                        if (!Ug11ChamferSupport.ChamferDefinitionsEqual(plan.ExistingChamferDefinitionsBefore,
                            Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"), false))
                            return false;
                        if (!Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(plan.ExistingEdgeBlendDefinitionsBefore,
                            Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"), false))
                            return false;
                        if (uf.Part.IsModified(state.Part.Tag) != plan.DirtyBefore)
                            return false;
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    if (IsAnalysisStateUnknownException(ex))
                        plan.AnalysisStateUnknown = true;
                    return false;
                }
            },
            delegate
            {
                try
                {
                    Capture(binding, state);
                    return binding.RevisionId;
                }
                catch (Exception ex)
                {
                    if (IsAnalysisStateUnknownException(ex))
                        plan.AnalysisStateUnknown = true;
                    throw;
                }
            });

        object rawCode = null;
        bool modelCodeUnknown = outcome.Result != null &&
            outcome.Result.TryGetValue("model_error_code", out rawCode) &&
            IsAnalysisStateUnknownErrorCode(Convert.ToString(rawCode, CultureInfo.InvariantCulture));
        if (plan.AnalysisStateUnknown || modelCodeUnknown)
        {
            outcome.State = "UNKNOWN";
            outcome.ErrorCode = "M3_ANALYSIS_STATE_UNKNOWN";
        }
        else if (plan.Kind == "create_extrude" && outcome.State == "ROLLED_BACK" && outcome.Result != null)
        {
            if (outcome.Result.TryGetValue("model_error_code", out rawCode) && rawCode is string &&
                !String.IsNullOrEmpty((string)rawCode))
                outcome.ErrorCode = (string)rawCode;
        }
        if (outcome.State == "APPLIED")
        {
            plan.Applied = true;
            plan.AppliedRevision = outcome.RevisionId;
            if (outcome.Result != null)
                outcome.Result["revision_id"] = outcome.RevisionId;
            plan.ExecutionResult = outcome;
        }
        return outcome;
    }

    public M3VerificationResult VerifyPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        if (prepared != null && prepared.Kind == "edit_sketch_corner")
            return VerifyUg11SketchCornerPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "edit_sketch_offset")
            return VerifyUg11SketchOffsetPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "edit_sketch_pattern")
            return VerifyUg11SketchPatternPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "edit_sketch_projection")
            return VerifyUg11SketchProjectionPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "edit_sketch_reference_conversion")
            return VerifyUg11SketchReferenceConversionPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "create_revolve")
            return VerifyUg11RevolvePlan(binding, prepared);
        if (prepared != null && prepared.Kind == "create_boolean")
            return VerifyUg11BooleanPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "create_chamfer")
            return VerifyUg11ChamferPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "create_edge_blend")
            return VerifyEdgeBlendPlan(binding, prepared);
        if (prepared != null && prepared.Kind == "create_feature_mirror")
            return VerifyFeatureMirrorPlan(binding, prepared.AdapterState as Ug11FeaturePlan);
        if (prepared != null && prepared.Kind == "create_feature_pattern")
            return VerifyFeaturePatternPlan(binding, prepared.AdapterState as Ug11FeaturePlan);
        if (prepared != null && prepared.Kind == "create_hole")
            return VerifyHolePlan(binding, prepared.AdapterState as Ug11FeaturePlan);
        if (prepared != null && prepared.Kind == "create_thread")
            return VerifyThreadPlan(binding, prepared.AdapterState as Ug11FeaturePlan);
        if (prepared != null && prepared.Kind == "create_helical_groove")
            return VerifyHelicalGroovePlan(binding, prepared.AdapterState as Ug11FeaturePlan);
        if (prepared != null && prepared.Kind == "create_spatial_curve")
            return VerifySpatialCurvePlan(binding, prepared.AdapterState as Ug11FeaturePlan);
        if (prepared != null && prepared.Kind == "create_sweep")
            return VerifySweepPlan(binding, prepared.AdapterState as Ug11FeaturePlan);
#else
        if (prepared != null && prepared.Kind == "edit_sketch_reference_conversion")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_OPERATION_UNSUPPORTED",
                "UG11 sketch reference conversion verification is disabled",
                "edit_sketch_reference_conversion");
        if (prepared != null && prepared.Kind == "create_revolve")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_OPERATION_UNSUPPORTED",
                "UG11 revolve verification is disabled",
                "create_revolve");
        if (prepared != null && prepared.Kind == "create_boolean")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_OPERATION_UNSUPPORTED",
                "UG11 boolean verification is disabled",
                "create_boolean");
        if (prepared != null && prepared.Kind == "create_chamfer")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_OPERATION_UNSUPPORTED",
                "UG11 chamfer verification is disabled",
                "create_chamfer");
        if (prepared != null && prepared.Kind == "create_edge_blend")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_OPERATION_UNSUPPORTED",
                "UG11 edge blend verification is disabled",
                "create_edge_blend");
        if (prepared != null && prepared.Kind == "create_feature_mirror")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_OPERATION_UNSUPPORTED",
                "UG11 feature mirror verification is disabled",
                "create_feature_mirror");
        if (prepared != null && prepared.Kind == "create_feature_pattern")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_OPERATION_UNSUPPORTED",
                "UG11 feature pattern verification is disabled",
                "create_feature_pattern");
        if (prepared != null && prepared.Kind == "create_hole")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_OPERATION_UNSUPPORTED",
                "UG11 hole verification is disabled",
                "create_hole");
        if (prepared != null && prepared.Kind == "create_thread")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_OPERATION_UNSUPPORTED",
                "UG11 thread verification is disabled",
                "create_thread");
        if (prepared != null && prepared.Kind == "create_helical_groove")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_OPERATION_UNSUPPORTED",
                "UG11 helical groove verification is disabled", "create_helical_groove");
        if (prepared != null && prepared.Kind == "create_spatial_curve")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_OPERATION_UNSUPPORTED",
                "UG11 spatial curve verification is disabled", "create_spatial_curve");
        if (prepared != null && prepared.Kind == "create_sweep")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_OPERATION_UNSUPPORTED",
                "UG11 sweep verification is disabled", "create_sweep");
#endif
        Ug11FeaturePlan plan = prepared == null ? null : prepared.AdapterState as Ug11FeaturePlan;
        if (plan == null || !plan.Applied || plan.ExecutionResult == null || plan.ExecutionResult.State != "APPLIED")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_VERIFICATION_FAILED",
                "verification requires an applied UG11 plan", prepared == null ? null : prepared.Kind);

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, ex.Code, ex.Message, plan.Kind);
        }
        string reason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !IsBindingCurrent(binding, out reason))
            return Ug11VerifyFailure(binding.RevisionId, "STALE_BINDING", reason ?? "binding changed", plan.Kind);

        UFSession uf = UFSession.GetUFSession();
        bool dirtyBeforeVerify;
        try { dirtyBeforeVerify = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex)
        {
            throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "could not read part modified state before verification (" + ex.GetType().Name + ")");
        }
        if (state.Session.ActiveSketch != null)
            return Ug11VerifyFailure(binding.RevisionId, "UG11_VERIFICATION_FAILED", "a sketch is currently active", plan.Kind);

        bool unknownAlreadyThrown = false;
        try
        {
            Ug11WriteScope.Validate(state.Session, state.Part);
            Dictionary<string, object> captured = Capture(binding, state);
            Dictionary<string, double?> volumesNow;
            string canonicalNow = Ug11InventoryRevision.SemanticProjection(captured, out volumesNow);
            Dictionary<string, string> bodySigsNow = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
            string curvesNow = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);

            bool sigsMatchAfter = StringDictionariesEqual(plan.BodySignaturesAfter, bodySigsNow);
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            if (plan.Kind == "create_extrude")
            {
                HashSet<string> bystanderMirrorTags = Ug11BoxEdgeSupport.BystanderMirrorTags(
                    plan.ExistingMirrorsAfter ?? plan.ExistingMirrorsBefore, plan.TargetBodyTag, null, plan.AffectedBodies);
                HashSet<string> bystanderPatternTags = M2NxBridge.Ug11FeaturePatternSupport.BystanderPatternTags(
                    plan.ExistingPatternsAfter ?? plan.ExistingPatternsBefore, plan.TargetBodyTag, null, plan.AffectedBodies);
                HashSet<string> bystanderTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
                    bystanderMirrorTags, bystanderPatternTags);
                sigsMatchAfter = StringDictionariesEqual(
                    M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodySignaturesAfter, bystanderTags),
                    M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodySigsNow, bystanderTags));
            }
#endif
            bool snapshotMatches = String.Equals(canonicalNow, plan.CanonicalAfter, StringComparison.Ordinal) &&
                Ug11InventoryRevision.VolumesEqual(plan.VolumesAfter, volumesNow) &&
                sigsMatchAfter &&
                String.Equals(plan.CurvesSignatureAfter, curvesNow, StringComparison.Ordinal);

            if (plan.Kind == "create_datum_plane")
                return VerifyDatumPlanePlanCore(binding, state, plan, captured, snapshotMatches);
            if (plan.Kind == "create_sketch")
                return VerifySketchPlanCore(binding, state, plan, captured, bodySigsNow, snapshotMatches);
            return VerifyExtrudePlanCore(binding, state, plan, captured, bodySigsNow, snapshotMatches);
        }
        catch (V2SketchProfileAnalyzer.SectionCleanupException)
        {
            unknownAlreadyThrown = true;
            throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "verification Section analysis did not restore the work part");
        }
        catch (F12BodyGeometrySnapshot.CleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("verification body geometry resource cleanup could not be verified", ex);
        }
        catch (Ug11ChamferBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("verification chamfer readback cleanup could not be verified", ex);
        }
        catch (Ug11EdgeBlendBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("verification edge blend readback cleanup could not be verified", ex);
        }
        catch (Ug11BooleanBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("verification Boolean readback cleanup could not be verified", ex);
        }
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        catch (M2NxBridge.Ug11FeatureMirrorBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("verification mirror readback cleanup could not be verified", ex);
        }
        catch (M2NxBridge.Ug11FeaturePatternBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("verification pattern readback cleanup could not be verified", ex);
        }
        catch (M2NxBridge.Ug11HoleBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("verification hole readback cleanup could not be verified", ex);
        }
#endif
        catch (M2ModelException ex)
        {
            if (IsAnalysisStateUnknownErrorCode(ex.Code))
            {
                unknownAlreadyThrown = true;
                throw;
            }
            return Ug11VerifyFailure(binding.RevisionId, "UG11_VERIFICATION_MISMATCH", ex.Code + ": " + ex.Message, plan.Kind);
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool dirtyAfterVerify;
                try { dirtyAfterVerify = uf.Part.IsModified(state.Part.Tag); }
                catch (Exception ex)
                {
                    throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "could not read part modified state after verification (" + ex.GetType().Name + ")");
                }
                if (dirtyAfterVerify != dirtyBeforeVerify)
                    throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "verification unexpectedly modified part dirty state");
            }
        }
    }

    private M3PlanSnapshot Ug11Preparation(M2ModelBinding binding, Func<M3PlanSnapshot> read)
    {
        State state = Require(binding);
        string bindingReason;
        if (!IsBindingCurrent(binding, out bindingReason))
            throw new M2ModelException("STALE_BINDING", bindingReason ?? "binding changed");
        bool before;
        try { before = ConsumeOrCaptureDirtyBefore(state); }
        catch { throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "cannot read dirty state before preparation"); }
        bool unknownAlreadyThrown = false;
        try { return read(); }
        catch (Exception ex)
        {
            M2ModelException unknown = TranslatePreparationUnknownException(ex);
            if (unknown != null)
            {
                unknownAlreadyThrown = true;
                if (!Object.ReferenceEquals(unknown, ex))
                    throw unknown;
            }
            throw;
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool after;
                try { after = UFSession.GetUFSession().Part.IsModified(state.Part.Tag); }
                catch { throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "cannot read dirty state after preparation"); }
                if (after != before)
                    throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "preparation changed the part dirty state");
            }
        }
    }

    private State Ug11PrepareState(M2ModelBinding binding, string revision,
        Action<Session, Part> validateScope = null)
    {
        Dictionary<string, object> ignoredCaptured;
        return Ug11PrepareState(binding, revision, out ignoredCaptured, validateScope);
    }

    private State Ug11PrepareState(M2ModelBinding binding, string revision,
        out Dictionary<string, object> capturedSnapshot,
        Action<Session, Part> validateScope = null)
    {
        State state = Require(binding);
        if ((binding.ArtifactScope != "saved_independent_copy" && binding.ArtifactScope != "current_work_part") || binding.IsReadOnly)
            throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "a current writable saved_independent_copy or current_work_part is required");
        if (validateScope == null) Ug11WriteScope.Validate(state.Session, state.Part);
        else validateScope(state.Session, state.Part);
        if (state.Session.ActiveSketch != null)
            throw new M2ModelException("NX_BUSY", "a sketch is active");
        capturedSnapshot = Capture(binding, state);
        if (!String.Equals(binding.RevisionId, revision, StringComparison.Ordinal))
            throw new M2ModelException("STALE_REVISION", "model revision changed");
        return state;
    }

    private static Ug11FeaturePlan CreateBasePlan(M2ModelBinding binding, State state, string kind, Dictionary<string, object> captured)
    {
        Dictionary<string, double?> volumes;
        string canonical = Ug11InventoryRevision.SemanticProjection(captured, out volumes);
        UFSession uf = UFSession.GetUFSession();
        return new Ug11FeaturePlan
        {
            Owner = state,
            Kind = kind,
            RevisionId = binding.RevisionId,
            DirtyBefore = uf.Part.IsModified(state.Part.Tag),
            CanonicalBefore = canonical,
            VolumesBefore = volumes,
            BodiesBefore = (List<object>)captured["bodies"],
            FeaturesBefore = (List<object>)captured["features"],
            SketchesBefore = (List<object>)captured["sketches"],
            BodySignaturesBefore = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part),
            CurvesSignatureBefore = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null),
            ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf),
            Primitives = new List<Ug11PrimitiveState>()
        };
    }

    private Dictionary<string, object> ExecuteDatumPlaneCore(State state, Ug11FeaturePlan plan, Session.UndoMarkId mark)
    {
        M3DatumPlaneRequest request = plan.DatumRequest;
        Feature feature;
        if (String.Equals(request.Mode, "offset", StringComparison.Ordinal) ||
            String.Equals(request.Mode, "angle", StringComparison.Ordinal))
        {
            NXObject reference;
            if (!String.IsNullOrWhiteSpace(request.SupportFaceId))
            {
                Ug11ResolvedFace currentFace = Ug11P2ReadSupport.ResolveFaceById(
                    state.Part, request.SupportFaceId, null, request.SupportFaceTag);
                if (plan.DatumReferenceFace == null ||
                    !currentFace.Face.Tag.Equals(plan.DatumReferenceFace.Face.Tag) ||
                    !String.Equals(currentFace.BodyId, plan.DatumReferenceFace.BodyId, StringComparison.Ordinal) ||
                    !Ug11P2ReadSupport.VectorNearArray(currentFace.Normal, plan.DatumReferenceNormal, Ug11P2ReadSupport.VectorTolerance) ||
                    !Ug11P2ReadSupport.PointNearArray(ToPoint(currentFace.Origin), plan.DatumReferenceOrigin, Ug11P2ReadSupport.FrameToleranceMm))
                    throw new M2ModelException("STALE_REVISION", "selected planar Face changed after DatumPlane plan preparation");
                plan.DatumReferenceFace = currentFace;
                reference = currentFace.Face;
            }
            else
            {
                Feature currentFeature;
                DatumPlane currentDatum = Ug11P2ReadSupport.FindDatumPlane(
                    state.Part, request.SupportDatumPlaneId, out currentFeature);
                Point3d currentOrigin = currentDatum.Origin;
                Vector3d currentNormal = currentDatum.Normal;
                double[] currentNormalArray = new double[] { currentNormal.X, currentNormal.Y, currentNormal.Z };
                Ug11P2ReadSupport.Normalize3(currentNormalArray);
                if (plan.DatumReferencePlane == null || plan.DatumReferenceFeature == null ||
                    !currentDatum.Tag.Equals(plan.DatumReferencePlane.Tag) ||
                    !currentFeature.Tag.Equals(plan.DatumReferenceFeature.Tag) ||
                    !Ug11P2ReadSupport.VectorNearArray(currentNormalArray, plan.DatumReferenceNormal, Ug11P2ReadSupport.VectorTolerance) ||
                    !Ug11P2ReadSupport.PointNearArray(currentOrigin, plan.DatumReferenceOrigin, Ug11P2ReadSupport.FrameToleranceMm))
                    throw new M2ModelException("STALE_REVISION", "selected native DatumPlane changed after DatumPlane plan preparation");
                plan.DatumReferencePlane = currentDatum;
                plan.DatumReferenceFeature = currentFeature;
                reference = currentDatum;
            }
            if (String.Equals(request.Mode, "offset", StringComparison.Ordinal))
                feature = M3NxFeatureFactory.CreateOffsetDatumPlane(state.Part, reference, request.DistanceMm);
            else
            {
                Ug11LinearReference currentAxis = Ug11P2ReadSupport.FindLinearReferenceById(state.Part, request.AxisLineId, "axis_line_id");
                if (plan.DatumAxisRef == null || plan.DatumAxisRef.Object == null ||
                    !currentAxis.Object.Tag.Equals(plan.DatumAxisRef.Object.Tag) ||
                    !Ug11P2ReadSupport.PointNearArray(currentAxis.Start, plan.DatumAxisStartMm, Ug11P2ReadSupport.FrameToleranceMm) ||
                    !Ug11P2ReadSupport.PointNearArray(currentAxis.End, plan.DatumAxisEndMm, Ug11P2ReadSupport.FrameToleranceMm))
                    throw new M2ModelException("STALE_REVISION", "selected axis Line or linear Edge changed after angle DatumPlane preparation");
                Ug11P2ReadSupport.ValidateAngleAxisLine(currentAxis, plan.DatumReferenceOrigin, plan.DatumReferenceNormal,
                    out plan.DatumAxisStartMm, out plan.DatumAxisEndMm);
                plan.DatumAxisRef = currentAxis;
                feature = M3NxFeatureFactory.CreateAngleDatumPlane(state.Part, reference, currentAxis.Object, request.AngleDeg);
            }
        }
        else if (String.Equals(request.Mode, "two_lines", StringComparison.Ordinal))
        {
            Ug11LinearReference currentLine1 = Ug11P2ReadSupport.FindLinearReferenceById(state.Part, request.Line1Id, "line1_id");
            Ug11LinearReference currentLine2 = Ug11P2ReadSupport.FindLinearReferenceById(state.Part, request.Line2Id, "line2_id");
            double[] l1Start, l1End, l2Start, l2End, pOrigin, pNormal;
            Ug11P2ReadSupport.ValidateTwoLineDatumPlane(currentLine1, currentLine2,
                out l1Start, out l1End, out l2Start, out l2End, out pOrigin, out pNormal);
            List<string> l1Sources = Ug11P2ReadSupport.LinearReferenceSourceFeatureIds(state.Part, currentLine1);
            List<string> l2Sources = Ug11P2ReadSupport.LinearReferenceSourceFeatureIds(state.Part, currentLine2);
            if (plan.DatumLine1Ref == null || plan.DatumLine2Ref == null ||
                plan.DatumLine1Ref.Object == null || plan.DatumLine2Ref.Object == null ||
                !currentLine1.Object.Tag.Equals(plan.DatumLine1Ref.Object.Tag) ||
                !currentLine2.Object.Tag.Equals(plan.DatumLine2Ref.Object.Tag) ||
                !Ug11P2ReadSupport.PointNearArray(ToPoint(l1Start), plan.DatumLine1StartMm, Ug11P2ReadSupport.DatumLinePlaneToleranceMm) ||
                !Ug11P2ReadSupport.PointNearArray(ToPoint(l1End), plan.DatumLine1EndMm, Ug11P2ReadSupport.DatumLinePlaneToleranceMm) ||
                !Ug11P2ReadSupport.PointNearArray(ToPoint(l2Start), plan.DatumLine2StartMm, Ug11P2ReadSupport.DatumLinePlaneToleranceMm) ||
                !Ug11P2ReadSupport.PointNearArray(ToPoint(l2End), plan.DatumLine2EndMm, Ug11P2ReadSupport.DatumLinePlaneToleranceMm) ||
                !Ug11P2ReadSupport.UnitVectorsNearUnoriented(pNormal, plan.DatumTwoLineExpectedNormal, Ug11P2ReadSupport.DatumLineDirectionTolerance) ||
                !Ug11P2ReadSupport.StringListsEqual(l1Sources, plan.DatumLine1SourceFeatureIds) ||
                !Ug11P2ReadSupport.StringListsEqual(l2Sources, plan.DatumLine2SourceFeatureIds))
                throw new M2ModelException("STALE_REVISION", "selected Lines or linear Edges changed after two-line DatumPlane preparation");
            plan.DatumLine1Ref = currentLine1;
            plan.DatumLine2Ref = currentLine2;
            feature = M3NxFeatureFactory.CreateTwoLineDatumPlane(state.Part, currentLine1.Object, currentLine2.Object);
        }
        else
        {
            feature = M3NxFeatureFactory.CreateDatumPlane(state.Part, ToPoint(request.OriginMm),
                ToVector(request.Normal), ToVector(request.XAxis));
        }
        NxFeatureNameHelper.Apply(feature, request.FeatureName);

        int updateErrors = state.Session.UpdateManager.DoUpdate(mark);
        if (updateErrors != 0)
            throw new M2ModelException("M3_UPDATE_FAILED", "NX update reported errors after DatumPlane creation");
        plan.CreatedFeature = feature;
        plan.FeatureId = Ug11P2ReadSupport.RequiredJournalId(feature, "DatumPlane feature");
        if (!Ug11P2ReadSupport.FeaturePresent(state.Part, plan.FeatureId))
            throw new M2ModelException("M3_DATUM_PLANE_NOT_CREATED", "native DatumPlane feature was not present after update");
        DatumPlane datum = Ug11P2ReadSupport.TryGetDatumPlane(feature);
        if (datum == null)
            throw new M2ModelException("M3_DATUM_PLANE_READBACK_FAILED", "native feature has no DatumPlane entity");
        plan.CreatedDatumPlane = datum;
        plan.DatumPlaneId = plan.FeatureId;

        Dictionary<string, object> defEvidence;
        if (!DatumPlaneDefinitionMatches(state.Part, datum, feature, plan, "M3_ANALYSIS_STATE_UNKNOWN", out defEvidence))
            throw new M2ModelException("M3_DATUM_PLANE_READBACK_FAILED", "native DatumPlane readback does not match request");

        if (!StringDictionariesEqual(plan.BodySignaturesBefore, Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part)))
            throw new M2ModelException("M3_DATUM_PLANE_CHANGED_BODY", "native DatumPlane unexpectedly changed body geometry");

        SimpleFeatureVerification.RefreshViews(state.Part);

        List<object> bodiesNow = Ug11NativeInventory.Bodies(state.Part);
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("datum_plane_id", plan.DatumPlaneId);
        result.Add("feature_id", plan.FeatureId);
        result.Add("datum_plane", defEvidence["datum_plane"]);
        result.Add("native_feature_type", feature.FeatureType);
        result.Add("update_error_count", updateErrors);
        result.Add("body_inventory", bodiesNow);
        return result;
    }

    private Dictionary<string, object> ExecuteSketchCore(State state, Ug11FeaturePlan plan, Session.UndoMarkId mark)
    {
        M3SketchRequest request = plan.SketchRequest;
        bool selectorFaceMode = !String.IsNullOrWhiteSpace(request.SupportFaceSelector);
        bool explicitFaceMode = !String.IsNullOrWhiteSpace(request.SupportFaceId);
        bool datumPlaneMode = !String.IsNullOrWhiteSpace(request.SupportDatumPlaneId);
        bool customFrameMode = request.Normal != null && !explicitFaceMode && !datumPlaneMode && !selectorFaceMode;

        Sketch sketch = null;
        bool prevAutoDim = state.Session.Preferences.Sketch.ContinuousAutoDimensioning;
        bool prevInfer = state.Session.Preferences.Sketch.CreateInferredConstraints;
        try
        {
            state.Session.Preferences.Sketch.ContinuousAutoDimensioning = false;
            state.Session.Preferences.Sketch.CreateInferredConstraints = false;
            if (selectorFaceMode)
            {
                Ug11ResolvedFace currentFace = ResolveUg11SelectorUniqueFace(
                    state.Part, request.SupportFaceSelector, request.SupportBodyId);
                if (!String.Equals(currentFace.FaceId, plan.SupportFace.FaceId, StringComparison.Ordinal) ||
                    !String.Equals(currentFace.BodyId, plan.SupportFace.BodyId, StringComparison.Ordinal))
                    throw new M2ModelException("STALE_REVISION", "selected support face changed after sketch preparation");
                Dictionary<string, object> domainEvidence;
                if (!Ug11P2ReadSupport.ValidateSelectorSketchProfile(currentFace, request.Geometries,
                    request.FaceOriginOffsetMm, out domainEvidence))
                    throw new M2ModelException("M4_PROFILE_OUTSIDE_FACE", "requested sketch profile is outside selected face domain");
                plan.SupportFace = currentFace;
                plan.SupportAssociationEvidence = domainEvidence;
                plan.SupportFrameOrigin = Ug11P2ReadSupport.OffsetFrameOrigin(currentFace, request.FaceOriginOffsetMm);
                Plane supportPlane;
                sketch = M3NxFeatureFactory.CreateSketchOnFace(state.Part, currentFace.Face,
                    ToPoint(plan.SupportFrameOrigin), ToVector(currentFace.XAxis), ToVector(currentFace.Normal), out supportPlane);
                plan.SupportPlane = supportPlane;
            }
            else if (explicitFaceMode)
            {
                Ug11ResolvedFace currentFace = Ug11P2ReadSupport.ResolveFaceById(
                    state.Part, request.SupportFaceId, request.SupportBodyId, request.SupportFaceTag);
                if (!String.Equals(currentFace.FaceId, plan.SupportFace.FaceId, StringComparison.Ordinal) ||
                    !String.Equals(currentFace.BodyId, plan.SupportFace.BodyId, StringComparison.Ordinal) ||
                    (request.SupportFaceTag != null && !currentFace.Face.Tag.Equals(plan.SupportFace.Face.Tag)))
                    throw new M2ModelException("STALE_REVISION", "selected support face changed after sketch preparation");
                double[] projectedOrigin = (double[])request.OriginMm.Clone();
                Ug11P2ReadSupport.ValidateFrameOnFace(currentFace, projectedOrigin, request.Normal);
                request.OriginMm = projectedOrigin;
                plan.SupportFrameOrigin = (double[])projectedOrigin.Clone();
                Plane supportPlane;
                sketch = M3NxFeatureFactory.CreateSketchOnFace(state.Part, currentFace.Face,
                    ToPoint(projectedOrigin), ToVector(request.XAxis), ToVector(request.Normal), out supportPlane);
                plan.SupportFace = currentFace;
                plan.SupportPlane = supportPlane;
            }
            else if (datumPlaneMode)
            {
                Feature datumFeature;
                DatumPlane currentDatum = Ug11P2ReadSupport.FindDatumPlane(
                    state.Part, request.SupportDatumPlaneId, out datumFeature);
                if (plan.SupportDatumPlane == null || !currentDatum.Tag.Equals(plan.SupportDatumPlane.Tag) ||
                    !datumFeature.Tag.Equals(plan.SupportDatumFeature.Tag))
                    throw new M2ModelException("STALE_REVISION", "selected support DatumPlane changed after sketch preparation");
                Ug11P2ReadSupport.ValidateFrameOnDatumPlane(currentDatum, request.OriginMm, request.Normal);
                Plane supportPlane = state.Part.Planes.CreatePlane(PlaneTypes.MethodType.Coincident,
                    PlaneTypes.AlternateType.One, ToPoint(request.OriginMm), ToVector(request.Normal),
                    null, false, false, new NXObject[] { currentDatum });
                sketch = M3NxFeatureFactory.CreateSketchOnPlane(state.Part, supportPlane,
                    ToPoint(request.OriginMm), ToVector(request.Normal), ToVector(request.XAxis));
                plan.SupportDatumPlane = currentDatum;
                plan.SupportPlane = supportPlane;
            }
            else if (customFrameMode)
            {
                sketch = M3NxFeatureFactory.CreateSketch(state.Part, ToPoint(request.OriginMm),
                    ToVector(request.Normal), ToVector(request.XAxis));
            }
            else
            {
                M3SketchPlane principal = request.Plane == "XZ" ? M3SketchPlane.XZ :
                    (request.Plane == "YZ" ? M3SketchPlane.YZ : M3SketchPlane.XY);
                sketch = M3NxFeatureFactory.CreateSketch(state.Part, principal, ToPoint(request.OriginMm));
            }

            sketch.Preferences.ContinuousAutoDimensioningSetting = false;
            sketch.Preferences.CreateInferredConstraints = false;
            NxFeatureNameHelper.ApplySketch(sketch, request.FeatureName);
            plan.CreatedSketch = sketch;
            plan.SketchId = Ug11P2ReadSupport.RequiredJournalId(sketch, "sketch");
            plan.CreatedFeature = sketch.Feature;
            plan.FeatureId = Ug11P2ReadSupport.RequiredJournalId(plan.CreatedFeature, "sketch feature");
            plan.Primitives = new List<Ug11PrimitiveState>();

            bool geometryOnly = request.ConstraintMode == "geometry_only";
            HashSet<string> seenExprNames = new HashSet<string>(StringComparer.Ordinal);
            HashSet<Tag> seenExprTags = new HashSet<Tag>();
            List<Curve> deferredReferenceCurves = new List<Curve>();

            foreach (M3SketchGeometryRequest geom in request.Geometries)
            {
                if (geom.Type != "line" && geom.Type != "rectangle" && geom.Type != "circle") continue;
                Ug11PrimitiveState prim = new Ug11PrimitiveState
                {
                    RequestId = geom.Id,
                    Type = geom.Type,
                    Dimensions = new List<Ug11DimensionRecord>()
                };
                if (geom.Type == "line")
                {
                    M3LineResult created = geometryOnly
                        ? M3NxFeatureFactory.CreateLineGeometry(state.Part, sketch,
                            geom.StartMm[0], geom.StartMm[1], geom.EndMm[0], geom.EndMm[1])
                        : M3NxFeatureFactory.CreateLine(state.Part, sketch,
                            geom.StartMm[0], geom.StartMm[1], geom.EndMm[0], geom.EndMm[1], null);
                    prim.Curves = new Curve[] { created.Geometry };
                    prim.LocalEndpointPairs = new double[][] {
                        new double[] { geom.StartMm[0], geom.StartMm[1], geom.EndMm[0], geom.EndMm[1] }
                    };
                    prim.ClosedCurves = new bool[] { false };
                    RecordCreatedDimensions(prim, created.DrivingDimensions, created.DrivingDimensionRoles,
                        null, seenExprNames, seenExprTags);
                }
                else if (geom.Type == "rectangle")
                {
                    M3RectangleResult created = geometryOnly
                        ? M3NxFeatureFactory.CreateRectangleGeometry(state.Part, sketch,
                            geom.CornerMm[0], geom.CornerMm[1], geom.WidthMm, geom.HeightMm)
                        : M3NxFeatureFactory.CreateRectangle(state.Part, sketch,
                            geom.CornerMm[0], geom.CornerMm[1], geom.WidthMm, geom.HeightMm, null);
                    prim.Curves = new Curve[created.Geometry.Length];
                    for (int i = 0; i < created.Geometry.Length; i++) prim.Curves[i] = created.Geometry[i];
                    double x = geom.CornerMm[0];
                    double y = geom.CornerMm[1];
                    double right = x + geom.WidthMm;
                    double top = y + geom.HeightMm;
                    prim.CornerMm = new double[] { x, y };
                    prim.WidthMm = geom.WidthMm;
                    prim.HeightMm = geom.HeightMm;
                    prim.LocalEndpointPairs = new double[][] {
                        new double[] { x, y, right, y },
                        new double[] { right, y, right, top },
                        new double[] { right, top, x, top },
                        new double[] { x, top, x, y }
                    };
                    prim.ClosedCurves = new bool[] { false, false, false, false };
                    RecordCreatedDimensions(prim, created.DrivingDimensions, created.DrivingDimensionRoles,
                        null, seenExprNames, seenExprTags);
                }
                else if (geom.Type == "circle")
                {
                    M3CircleResult created = geometryOnly
                        ? M3NxFeatureFactory.CreateCircleGeometry(state.Part, sketch,
                            geom.CenterMm[0], geom.CenterMm[1], geom.DiameterMm)
                        : M3NxFeatureFactory.CreateCircle(state.Part, sketch,
                            geom.CenterMm[0], geom.CenterMm[1], geom.DiameterMm, null);
                    prim.Curves = new Curve[] { created.Geometry };
                    prim.CenterMm = new double[] { geom.CenterMm[0], geom.CenterMm[1] };
                    prim.DiameterMm = geom.DiameterMm;
                    prim.ClosedCurves = new bool[] { true };
                    RecordCreatedDimensions(prim, created.DrivingDimensions, created.DrivingDimensionRoles,
                        null, seenExprNames, seenExprTags);
                }
                if (geom.IsReference && prim.Curves != null && prim.Curves.Length > 0)
                {
                    for (int ci = 0; ci < prim.Curves.Length; ci++)
                    {
                        if (prim.Curves[ci] != null) deferredReferenceCurves.Add(prim.Curves[ci]);
                    }
                }
                plan.Primitives.Add(prim);
            }

            if (deferredReferenceCurves.Count > 0)
                V2SketchFactory.MarkAsReference(state.Part, sketch, deferredReferenceCurves.ToArray());

            foreach (M3SketchGeometryRequest geom in request.Geometries)
            {
                if (geom.Type != "arc" && geom.Type != "ellipse" && geom.Type != "elliptical_arc" && geom.Type != "spline")
                    continue;
                Curve created = V2SketchFactory.Create(state.Part, sketch, geom);
                Ug11PrimitiveState prim = new Ug11PrimitiveState
                {
                    RequestId = geom.Id,
                    Type = geom.Type,
                    Curves = new Curve[] { created },
                    Dimensions = new List<Ug11DimensionRecord>(),
                    CenterMm = geom.CenterMm == null ? null : (double[])geom.CenterMm.Clone(),
                    RadiusMm = geom.RadiusMm,
                    MajorRadiusMm = geom.MajorRadiusMm,
                    MinorRadiusMm = geom.MinorRadiusMm,
                    RotationDeg = geom.RotationDeg,
                    StartAngleDeg = geom.StartAngleDeg,
                    SweepDeg = geom.SweepDeg,
                    InterpolationPointsMm = geom.InterpolationPointsMm,
                    ClosedCurves = new bool[] { geom.Type == "ellipse" }
                };
                if (geom.Type != "ellipse")
                    prim.LocalEndpointPairs = new double[][] { ComputeRequestedEndpoints2D(geom) };
                if (geom.Type == "spline")
                    prim.SplineDefinition = Ug11P2ReadSupport.SplineDefinitionRecord((Spline)created);
                plan.Primitives.Add(prim);
            }

            int updateErrors = state.Session.UpdateManager.DoUpdate(mark);
            if (updateErrors != 0)
                throw new M2ModelException("M3_UPDATE_FAILED", "NX update reported errors after sketch creation");
            if (!Ug11P2ReadSupport.FeaturePresent(state.Part, plan.FeatureId))
                throw new M2ModelException("M3_SKETCH_NOT_CREATED", "native Sketch feature was not present after update");

            if (state.Session.ActiveSketch != null && state.Session.ActiveSketch.Tag == sketch.Tag)
                sketch.Update();

            foreach (Ug11PrimitiveState prim in plan.Primitives)
            {
                if (prim.Type == "spline" && prim.Curves != null && prim.Curves.Length == 1 && prim.Curves[0] is Spline)
                    prim.SplineDefinition = Ug11P2ReadSupport.SplineDefinitionRecord((Spline)prim.Curves[0]);
            }

            Dictionary<string, object> geometryEvidence;
            if (!CreatedSketchGeometryMatches(plan, sketch, out geometryEvidence))
                throw new M2ModelException("M3_SKETCH_READBACK_FAILED", "native Sketch geometry did not match requested definition");

            List<object> constraints = Ug11P2ReadSupport.BuildSketchConstraints(sketch);
            int dof;
            Sketch.Status createdStatus = sketch.GetStatus(out dof);
            if (request.Geometries.Count == 0)
            {
                NXObject[] emptyGeom = sketch.GetAllGeometry();
                if (emptyGeom == null || emptyGeom.Length != 0 || constraints.Count != 0)
                    throw new M2ModelException("M3_SKETCH_READBACK_FAILED", "empty Sketch unexpectedly contains geometry or constraints");
            }
            else if (!IsSketchStatusAcceptable(plan, createdStatus, dof, constraints.Count))
            {
                throw new M2ModelException("M3_SKETCH_UNDERCONSTRAINED",
                    String.Format(CultureInfo.InvariantCulture,
                        "native Sketch solver status did not meet constraint_mode contract (mode={0}, status={1}, dof={2}, constraints={3})",
                        plan.SketchRequest.ConstraintMode, createdStatus, dof, constraints.Count));
            }

            if (selectorFaceMode)
            {
                if (plan.SupportFace != null && plan.SupportFace.Body != null)
                    plan.SupportFace.BodyId = Ug11P2ReadSupport.RequiredJournalId(plan.SupportFace.Body, "sketch support Body");
                if (plan.SupportFace != null && plan.SupportFace.Face != null)
                    plan.SupportObjectId = Ug11P2ReadSupport.RequiredJournalId(plan.SupportFace.Face, "sketch support Face");
                Ug11P2ReadSupport.PersistSelectorSupportMetadata(sketch, request.SupportFaceSelector, plan.SupportFace.BodyId, true);
            }

            sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
            int deactivateErrors = state.Session.UpdateManager.DoUpdate(mark);
            if (deactivateErrors != 0)
                throw new M2ModelException("M3_UPDATE_FAILED", "NX update reported errors after deactivating Sketch");
            updateErrors += deactivateErrors;

            // NX 11 may compact deleted feature timestamp gaps when SketchInPlaceBuilder2 commits,
            // updating the timestamp suffix in the Tag-verified support feature/face JournalIdentifier.
            if (datumPlaneMode && plan.SupportDatumFeature != null)
                plan.SupportObjectId = FormatDatumPlaneReferenceId(plan.SupportDatumPlane, plan.SupportDatumFeature);
            else if ((explicitFaceMode || selectorFaceMode) && plan.SupportFace != null && plan.SupportFace.Face != null)
                plan.SupportObjectId = Ug11P2ReadSupport.RequiredJournalId(plan.SupportFace.Face, "sketch support Face");

            plan.ProfileAnalysis = V2SketchProfileAnalyzer.Analyze(state.Part, sketch, true);
            if (!IsProfileAnalysisSuccessful(plan.ProfileAnalysis))
            {
                string profileStatus = plan.ProfileAnalysis == null || !plan.ProfileAnalysis.ContainsKey("status")
                    ? "ANALYSIS_UNAVAILABLE"
                    : Convert.ToString(plan.ProfileAnalysis["status"], CultureInfo.InvariantCulture);
                if (profileStatus == "INVALID_SELF_INTERSECTION")
                    throw new M2ModelException("M3_INVALID_PROFILE_SELF_INTERSECTION", "NX native curve intersection check detected a self-intersection or crossing");
                if (profileStatus == "INVALID_DEGENERATE")
                    throw new M2ModelException("M3_INVALID_PROFILE_DEGENERATE", "NX native profile analysis detected degenerate or overlapping geometry");
                throw new M2ModelException("M3_PROFILE_ANALYSIS_UNAVAILABLE", "NX native profile validity could not be established");
            }

            if (!StringDictionariesEqual(plan.BodySignaturesBefore, Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part)))
                throw new M2ModelException("M3_SKETCH_CREATED_BODY", "native Sketch unexpectedly modified body geometry");
            if (!String.Equals(plan.CurvesSignatureBefore, Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, sketch), StringComparison.Ordinal))
                throw new M2ModelException("M3_SKETCH_CHANGED_CURVES", "native Sketch unexpectedly modified non-sketch curves");

            Dictionary<string, object> sketchDetail = Ug11P2ReadSupport.BuildSketchDetail(
                state.Part, sketch, state.Part.PartUnits.ToString(), plan.SupportPlane, "M3_ANALYSIS_STATE_UNKNOWN");
            VerifySketchSupportOnDetail(plan, sketchDetail);

            List<object> finalConstraints = (List<object>)sketchDetail["constraints"];
            List<object> constraintIdObjects = new List<object>(finalConstraints.Count);
            plan.ConstraintIds = new List<string>(finalConstraints.Count);
            foreach (object item in finalConstraints)
            {
                Dictionary<string, object> c = (Dictionary<string, object>)item;
                string cid = (string)c["journal_id"];
                constraintIdObjects.Add(cid);
                plan.ConstraintIds.Add(cid);
            }
            plan.DrivingDimensions = FinalizeAndReadCreatedDimensions(plan.Primitives, plan.ConstraintIds);

            int finalDof;
            Sketch.Status finalStatus = sketch.GetStatus(out finalDof);
            SimpleFeatureVerification.RefreshViews(state.Part);
            List<object> bodiesNow = Ug11NativeInventory.Bodies(state.Part);
            Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
            result.Add("sketch_id", plan.SketchId);
            result.Add("feature_id", plan.FeatureId);
            result.Add("constraint_ids", constraintIdObjects);
            result.Add("driving_dimensions", plan.DrivingDimensions);
            result.Add("constraints", finalConstraints);
            result.Add("sketch", sketchDetail);
            result.Add("sketch_status", finalStatus.ToString());
            result.Add("constraint_mode", request.ConstraintMode);
            result.Add("degrees_of_freedom", finalDof);
            result.Add("update_error_count", updateErrors);
            result.Add("geometry_readback", geometryEvidence);
            result.Add("profile_analysis", plan.ProfileAnalysis);
            result.Add("body_inventory", bodiesNow);
            if (sketchDetail.ContainsKey("support_association"))
                result.Add("support_association", sketchDetail["support_association"]);
            if (sketchDetail.ContainsKey("support_frame"))
                result.Add("support_frame", sketchDetail["support_frame"]);
            return result;
        }
        catch
        {
            if (state.Session.ActiveSketch != null)
            {
                try { state.Session.ActiveSketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly); }
                catch { }
            }
            throw;
        }
        finally
        {
            try { state.Session.Preferences.Sketch.ContinuousAutoDimensioning = prevAutoDim; } catch { }
            try { state.Session.Preferences.Sketch.CreateInferredConstraints = prevInfer; } catch { }
        }
    }

    private M3ExecutionResult PreflightExtrudeBeforeTransaction(M2ModelBinding binding, State state, Ug11FeaturePlan plan, bool dirtyBefore)
    {
        UFSession uf = UFSession.GetUFSession();
        M3ExecutionResult result = null;
        bool unknownResult = false;
        try
        {
            result = PreflightExtrudeBeforeTransactionCore(binding, state, plan);
            unknownResult = result != null && String.Equals(result.State, "UNKNOWN", StringComparison.Ordinal);
        }
        catch (M2ModelException ex)
        {
            if (IsAnalysisStateUnknownErrorCode(ex.Code))
            {
                unknownResult = true;
                result = new M3ExecutionResult { State = "UNKNOWN", RevisionId = binding.RevisionId,
                    Result = ex.Diagnostics, ErrorCode = ex.Code, ErrorMessage = ex.Message };
            }
            else if (String.Equals(ex.Code, "SKETCH_NOT_FOUND", StringComparison.Ordinal) ||
                String.Equals(ex.Code, "AMBIGUOUS_SKETCH", StringComparison.Ordinal) ||
                String.Equals(ex.Code, "BODY_NOT_FOUND", StringComparison.Ordinal) ||
                String.Equals(ex.Code, "AMBIGUOUS_BODY", StringComparison.Ordinal))
                result = new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                    ErrorCode = "STALE_GEOMETRY", ErrorMessage = ex.Message };
            else
                result = new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                    ErrorCode = ex.Code, ErrorMessage = ex.Message };
        }
        catch (Exception ex)
        {
            if (IsAnalysisStateUnknownException(ex))
            {
                unknownResult = true;
                result = new M3ExecutionResult { State = "UNKNOWN", RevisionId = binding.RevisionId,
                    ErrorCode = "M3_ANALYSIS_STATE_UNKNOWN",
                    ErrorMessage = "F12 body signature read could not prove the model state before Extrude execution (" + ex.GetType().Name + ")" };
            }
            else
                result = new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                    ErrorCode = "MODEL_READ_FAILED",
                    ErrorMessage = "could not refresh model state before Extrude execution (" + ex.GetType().Name + ")" };
        }
        finally
        {
            if (!unknownResult)
            {
                bool dirtyConfirmed = false;
                bool dirtyAfter = dirtyBefore;
                try
                {
                    dirtyAfter = uf.Part.IsModified(state.Part.Tag);
                    dirtyConfirmed = true;
                }
                catch { }
                if (!dirtyConfirmed || dirtyAfter != dirtyBefore)
                {
                    result = new M3ExecutionResult
                    {
                        State = "UNKNOWN",
                        RevisionId = binding.RevisionId,
                        ErrorCode = "M3_ANALYSIS_STATE_UNKNOWN",
                        ErrorMessage = "Extrude preflight read changed or could not confirm Work Part dirty state"
                    };
                }
            }
        }
        return result;
    }

    private M3ExecutionResult PreflightExtrudeBeforeTransactionCore(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        Ug11WriteScope.Validate(state.Session, state.Part);
        if (state.Session.ActiveSketch != null)
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "NX_BUSY", ErrorMessage = "a sketch is active" };
        Dictionary<string, object> current = Capture(binding, state);
        if (!String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN", ErrorMessage = "model revision changed after Extrude preparation" };
        Dictionary<string, double?> currentVolumes;
        string currentCanonical = Ug11InventoryRevision.SemanticProjection(current, out currentVolumes);
        if (!String.Equals(currentCanonical, plan.CanonicalBefore, StringComparison.Ordinal) ||
            !Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, currentVolumes))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN", ErrorMessage = "part semantic state changed after Extrude preparation" };

        Sketch currentSketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
        if (!currentSketch.Tag.Equals(plan.SourceSketch.Tag))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_GEOMETRY", ErrorMessage = "source Sketch changed after Extrude preparation" };
        if (plan.TargetBody != null)
        {
            Body currentTarget = Ug11P2ReadSupport.FindBody(state.Part, plan.TargetBodyId);
            if (!currentTarget.Tag.Equals(plan.TargetBody.Tag) || !currentTarget.IsSolidBody)
                return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                    ErrorCode = "STALE_GEOMETRY", ErrorMessage = "target Body changed after Extrude preparation" };
        }

#if UG11_NATIVE_TRIAL || UG11_DIRECT
        Ug11MirrorBaseline mirrorsNow = Ug11BoxEdgeSupport.CaptureMirrorBaseline(state.Session, state.Part);
        M2NxBridge.Ug11PatternBaseline patternsNow = M2NxBridge.Ug11FeaturePatternSupport.CapturePatternBaseline(state.Session, state.Part);
        M2NxBridge.Ug11HoleBaseline holesNow = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(state.Session, UFSession.GetUFSession(), state.Part);
        HashSet<string> mirrorOutputTags = plan.ExistingMirrorsBefore == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : plan.ExistingMirrorsBefore.OutputBodyTags;
        HashSet<string> patternOutputTags = plan.ExistingPatternsBefore == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : plan.ExistingPatternsBefore.OutputBodyTags;
        HashSet<string> excludedOutputTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
            mirrorOutputTags, patternOutputTags);
        Dictionary<string, string> bodySigsNow = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
        if (!StringDictionariesEqual(
                M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodySignaturesBefore, excludedOutputTags),
                M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodySigsNow, excludedOutputTags)))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_GEOMETRY", ErrorMessage = "body signature changed after Extrude preparation" };
#else
        Dictionary<string, string> bodySigsNow = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
        if (!StringDictionariesEqual(plan.BodySignaturesBefore, bodySigsNow))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_GEOMETRY", ErrorMessage = "body signature changed after Extrude preparation" };
#endif
        string curvesNow = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
        if (!String.Equals(plan.CurvesSignatureBefore, curvesNow, StringComparison.Ordinal))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_GEOMETRY", ErrorMessage = "part curves changed after Extrude preparation" };

        Dictionary<string, object> bodyMeasureEv;
        List<Ug11BodyMeasure> bodiesNow = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
        if (!Ug11ExtrudeSupport.BodyMeasuresEqual(plan.ExtrudeBodiesBefore, bodiesNow, out bodyMeasureEv))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                Result = bodyMeasureEv, ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "body volume or bounding box changed after Extrude preparation" };

        Dictionary<string, object> fpEv;
        Dictionary<string, string> fingerprintsNow = Ug11ExtrudeSupport.CaptureBodyFingerprints(state.Part, bodiesNow);
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        if (!M2NxBridge.Ug11FeaturePatternSupport.CompareFingerprintsWithPatternsAndMirrors(
                plan.BodyFingerprintsBefore, fingerprintsNow,
                plan.ExistingMirrorsBefore, mirrorsNow,
                plan.ExistingPatternsBefore, patternsNow,
                excludedOutputTags, out fpEv))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                Result = fpEv, ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "body topology or surface/edge geometry changed after Extrude preparation" };
#else
        if (!Ug11ExtrudeSupport.BodyFingerprintsEqual(plan.BodyFingerprintsBefore, fingerprintsNow, out fpEv))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                Result = fpEv, ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "body topology or surface/edge geometry changed after Extrude preparation" };
#endif

        if (!Ug11ChamferSupport.ChamferDefinitionsEqual(plan.ExistingChamferDefinitionsBefore,
            Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"), false))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing chamfer definitions changed after Extrude preparation" };
        if (!Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(plan.ExistingEdgeBlendDefinitionsBefore,
            Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"), false))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing edge blend definitions changed after Extrude preparation" };
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        if (!Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsBefore, mirrorsNow))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing mirror definitions changed after Extrude preparation" };
        if (!M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsBefore, patternsNow))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing pattern definitions changed after Extrude preparation" };
        string holePreflightReason;
        if (!M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesBefore, holesNow, null, out holePreflightReason))
            return new M3ExecutionResult { State = "UNCHANGED", RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing hole definitions changed after Extrude preparation" };
#endif

        return null;
    }

    private static bool ValidateAllM4SelectorSketches(Part part, string sourceSketchId,
        out List<object> associations, out Dictionary<string, object> sourceSupportAssoc,
        out Dictionary<string, object> sourceSupportFrame)
    {
        associations = new List<object>();
        sourceSupportAssoc = null;
        sourceSupportFrame = null;
        Sketch[] sketches = part.Sketches.ToArray();
        if (sketches == null) return true;
        string units = part.PartUnits.ToString();
        bool allValid = true;
        foreach (Sketch sk in sketches)
        {
            if (sk == null || sk.Feature == null) continue;
            string selector, bodyId, domainText, boundaryMethodText;
            if (!Ug11P2ReadSupport.TryReadM4SelectorMetadata(sk.Feature, out selector,
                out bodyId, out domainText, out boundaryMethodText))
                continue;

            Dictionary<string, object> detail = Ug11P2ReadSupport.BuildSketchDetail(
                part, sk, units, null, "M3_ANALYSIS_STATE_UNKNOWN");
            object rawAssoc, rawFrame;
            Dictionary<string, object> assoc = detail.TryGetValue("support_association", out rawAssoc)
                ? rawAssoc as Dictionary<string, object> : null;
            Dictionary<string, object> frame = detail.TryGetValue("support_frame", out rawFrame)
                ? rawFrame as Dictionary<string, object> : null;
            bool valid = assoc != null &&
                String.Equals(Convert.ToString(assoc["support_kind"], CultureInfo.InvariantCulture), "FACE_SELECTOR", StringComparison.Ordinal) &&
                BoolFlag(assoc, "native") &&
                BoolFlag(assoc, "selector_unique") &&
                BoolFlag(assoc, "current_face_matches") &&
                BoolFlag(assoc, "in_face_domain");
            if (!valid) allValid = false;

            string skId = Ug11P2ReadSupport.RequiredJournalId(sk, "M4 selector sketch");
            Dictionary<string, object> rec = assoc == null
                ? new Dictionary<string, object>(StringComparer.Ordinal)
                : new Dictionary<string, object>(assoc, StringComparer.Ordinal);
            rec["sketch_id"] = skId;
            rec["status"] = valid ? "VERIFIED" : "MISMATCH";
            associations.Add(rec);
            if (String.Equals(skId, sourceSketchId, StringComparison.Ordinal))
            {
                sourceSupportAssoc = assoc;
                sourceSupportFrame = frame;
            }
        }
        return allValid;
    }

    private Dictionary<string, object> ExecuteExtrudeCore(State state, Ug11FeaturePlan plan, Session.UndoMarkId mark)
    {
        M3ExtrudeRequest request = plan.ExtrudeRequest;
        Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
        if (!sketch.Tag.Equals(plan.SourceSketch.Tag))
            throw new M2ModelException("STALE_GEOMETRY", "source Sketch changed after Extrude preparation");

        Body targetBody = null;
        if (request.Mode != "create")
        {
            targetBody = Ug11P2ReadSupport.FindBody(state.Part, plan.TargetBodyId);
            if (!targetBody.Tag.Equals(plan.TargetBody.Tag) || !targetBody.IsSolidBody)
                throw new M2ModelException("STALE_GEOMETRY", "target Body changed after Extrude preparation");
        }

        M3BooleanMode boolMode = request.Mode == "create" ? M3BooleanMode.Create
            : (request.Mode == "unite" ? M3BooleanMode.Unite : M3BooleanMode.Subtract);
        M3ExtrudeExtent extentEnum = request.Extent == "through_all"
            ? M3ExtrudeExtent.ThroughAll : M3ExtrudeExtent.Finite;
        M3ExtrudeDirection dirEnum = request.Direction == "positive"
            ? M3ExtrudeDirection.Positive : M3ExtrudeDirection.Negative;

        Dictionary<string, object> sectionEvidence;
        Feature extrude = M3NxFeatureFactory.CreateExtrude(
            state.Part, sketch, plan.ExpectedInputDomainFingerprint, request.ProfileOutput,
            extentEnum, request.StartOffsetMm, request.EndOffsetMm,
            dirEnum, boolMode, targetBody, out sectionEvidence);
        NxFeatureNameHelper.Apply(extrude, request.FeatureName);

        int updateErrors = state.Session.UpdateManager.DoUpdate(mark);
        if (updateErrors != 0)
            throw new M2ModelException("M3_UPDATE_FAILED", "NX update reported errors after Extrude creation");

        plan.CreatedFeature = extrude;
        plan.FeatureId = Ug11P2ReadSupport.RequiredJournalId(extrude, "Extrude feature");
        plan.ExtrudeSectionEvidence = sectionEvidence;
        if (!Ug11P2ReadSupport.FeaturePresent(state.Part, plan.FeatureId))
            throw new M2ModelException("M3_FEATURE_NOT_CREATED", "native Extrude feature was not present after update");

        // Persist own cut feature ID on FACE_SELECTOR source sketches inside the UndoMark
        // so rollback automatically removes it, and validate all live M4 associations.
        string sourceM4Selector = Ug11P2ReadSupport.ReadStringAttribute(sketch.Feature, Ug11P2ReadSupport.M4SelectorAttribute);
        string sourceM4Body = Ug11P2ReadSupport.ReadStringAttribute(sketch.Feature, Ug11P2ReadSupport.M4BodyAttribute);
        bool sourceIsM4 = !String.IsNullOrWhiteSpace(sourceM4Selector) && !String.IsNullOrWhiteSpace(sourceM4Body);
        plan.SourceSketchIsM4CutOnSupportBody = sourceIsM4 &&
            String.Equals(request.Mode, "subtract", StringComparison.Ordinal) &&
            String.Equals(sourceM4Body, plan.TargetBodyId, StringComparison.Ordinal);
        if (plan.SourceSketchIsM4CutOnSupportBody)
        {
            List<string> ownCuts = Ug11P2ReadSupport.ReadM4CutFeatureIds(sketch);
            if (!ownCuts.Contains(plan.FeatureId)) ownCuts.Add(plan.FeatureId);
            Ug11P2ReadSupport.PersistM4CutFeatureIds(sketch, ownCuts);
            List<string> readbackCuts = Ug11P2ReadSupport.ReadM4CutFeatureIds(sketch);
            if (!readbackCuts.Contains(plan.FeatureId))
                throw new M2ModelException("M4_FACE_ASSOCIATION_INVALID",
                    "persisted M4 own-cut feature attribute did not read back the new Extrude feature ID");
        }

        List<object> m4Associations;
        Dictionary<string, object> sourceSupportAssoc;
        Dictionary<string, object> sourceSupportFrame;
        if (!ValidateAllM4SelectorSketches(state.Part, plan.SketchId, out m4Associations,
            out sourceSupportAssoc, out sourceSupportFrame))
            throw new M2ModelException("M4_FACE_ASSOCIATION_INVALID",
                "appended Extrude no longer has a unique native Face support association or valid face domain");

        plan.ExtrudeBodiesAfter = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
        plan.AffectedBodies = Ug11ExtrudeSupport.ResolveAffectedBodies(plan.ExtrudeBodiesAfter, extrude);
        plan.AffectedBodyIds = new List<string>(plan.AffectedBodies.Count);
        foreach (Ug11BodyMeasure affectedBody in plan.AffectedBodies)
            plan.AffectedBodyIds.Add(affectedBody.Id);
        plan.CreatedBody = plan.AffectedBodies[0].Body;
        plan.CreatedBodyId = plan.AffectedBodies[0].Id;
        plan.CreatedBodyTag = plan.AffectedBodies[0].TagText;

        plan.BodyFingerprintsAfter = Ug11ExtrudeSupport.CaptureBodyFingerprints(state.Part, plan.ExtrudeBodiesAfter);
        Dictionary<string, string> sessionSigsAfter = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);

        plan.ExpectedSheetSurfaceAreaMm2 = null;
        plan.SheetSurfaceAreaMm2 = null;
        plan.SheetAreaEvidence = null;
        if (String.Equals(request.ProfileOutput, "sheet", StringComparison.Ordinal))
        {
            bool sheetAreaVerified = Ug11ExtrudeSupport.SheetSurfaceAreaMatches(
                state.Part, plan.AffectedBodies, plan.ProfileAnalysis,
                request.EndOffsetMm - request.StartOffsetMm,
                out plan.ExpectedSheetSurfaceAreaMm2, out plan.SheetSurfaceAreaMm2, out plan.SheetAreaEvidence);
            if (!sheetAreaVerified)
                throw new M2ModelException("M3_SHEET_GEOMETRY_READBACK_FAILED",
                    "NX sheet output did not have positive area matching the complete source profile length and extrusion span");
        }

        Dictionary<string, object> extrudeDefEvidence;
        List<object> expectedNewExpressions;
        HashSet<string> expectedNewExpressionNames;
        bool defMatches = Ug11ExtrudeSupport.ExtrudeDefinitionMatches(
            state.Part, extrude, sketch, request, plan.TargetBody, plan.TargetBodyId,
            plan.ProfileAnalysis, "M3_ANALYSIS_STATE_UNKNOWN",
            out extrudeDefEvidence, out expectedNewExpressions, out expectedNewExpressionNames);
        if (!defMatches)
            throw new M2ModelException("M3_EXTRUDE_READBACK_FAILED",
                "live NX Extrude Section, output body type, direction, limits, boolean target, expressions, or sketch dependency differs from the request");
        plan.ExtrudeDefinitionEvidence = extrudeDefEvidence;

        Dictionary<string, object> sketchAfter = Ug11P2ReadSupport.BuildSketchDetail(
            state.Part, sketch, state.Part.PartUnits.ToString(), null, "M3_ANALYSIS_STATE_UNKNOWN");
        bool allowSourceFaceRefresh = ShouldAllowSourceFaceRefresh(plan);
        string expectedAddedCutFeatureId = plan.SourceSketchIsM4CutOnSupportBody ? plan.FeatureId : null;
        if (!Ug11ExtrudeSupport.SketchDetailPreserved(plan.SourceSketchBefore, sketchAfter,
            allowSourceFaceRefresh, allowSourceFaceRefresh, expectedAddedCutFeatureId))
            throw new M2ModelException("M3_SKETCH_CHANGED", "Extrude modified the source Sketch");

        List<object> expressionsAfter = Ug11P2ReadSupport.BuildExpressions(state.Part);
        List<object> featuresAfter = Ug11NativeInventory.Features(state.Part);
        List<object> sketchesAfter = Ug11P2ReadSupport.BuildSketches(state.Part, "M3_ANALYSIS_STATE_UNKNOWN");
        string curvesAfter = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
        string sourceSketchFeatureId = Ug11P2ReadSupport.RequiredJournalId(sketch.Feature, "source sketch feature");
        Dictionary<string, object> preservationEvidence;
        bool modelPreserved = Ug11ExtrudeSupport.PreExistingModelStatePreserved(
            request, plan.SketchId, sourceSketchFeatureId, plan.FeatureId, plan.TargetBodyId,
            plan.AffectedBodyIds, plan.SourceSketchIsM4CutOnSupportBody,
            plan.ExpressionsBefore, expressionsAfter, expectedNewExpressions, expectedNewExpressionNames,
            plan.FeaturesBefore, featuresAfter, plan.SketchesBefore, sketchesAfter,
            plan.CurvesSignatureBefore, curvesAfter, out preservationEvidence);
        bool chamfersPreserved = Ug11ChamferSupport.ChamferDefinitionsEqual(
            plan.ExistingChamferDefinitionsBefore,
            Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"),
            false);
        preservationEvidence["existing_chamfers_preserved"] = chamfersPreserved;
        modelPreserved = modelPreserved && chamfersPreserved;
        bool edgeBlendsPreserved = Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(
            plan.ExistingEdgeBlendDefinitionsBefore,
            Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"),
            false);
        preservationEvidence["existing_edge_blends_preserved"] = edgeBlendsPreserved;
        modelPreserved = modelPreserved && edgeBlendsPreserved;
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        Ug11MirrorBaseline mirrorsAfter = Ug11BoxEdgeSupport.CaptureMirrorBaseline(state.Session, state.Part);
        plan.ExistingMirrorsAfter = mirrorsAfter;
        bool mirrorsPreserved = Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsBefore, mirrorsAfter);
        preservationEvidence["existing_mirrors_preserved"] = mirrorsPreserved;
        modelPreserved = modelPreserved && mirrorsPreserved;
        M2NxBridge.Ug11PatternBaseline patternsAfter = M2NxBridge.Ug11FeaturePatternSupport.CapturePatternBaseline(state.Session, state.Part);
        plan.ExistingPatternsAfter = patternsAfter;
        bool patternsPreserved = M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsBefore, patternsAfter);
        preservationEvidence["existing_patterns_preserved"] = patternsPreserved;
        modelPreserved = modelPreserved && patternsPreserved;
        M2NxBridge.Ug11HoleBaseline holesAfter = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(state.Session, UFSession.GetUFSession(), state.Part);
        plan.ExistingHolesAfter = holesAfter;
        string ignoredHoleExecReason;
        bool holesPreserved = M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesBefore, holesAfter, null, out ignoredHoleExecReason);
        preservationEvidence["existing_holes_preserved"] = holesPreserved;
        modelPreserved = modelPreserved && holesPreserved;
#endif
        plan.ExtrudePreservationEvidence = preservationEvidence;
        if (!modelPreserved)
            throw new M2ModelException("F12_MODEL_PRESERVATION_FAILED",
                "Extrude changed pre-existing sketch, curve, expression, feature, or parent dependency state");

        bool nonTargetsMatched;
        Dictionary<string, object> effectEvidence;
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        HashSet<string> bystanderMirrorTags = Ug11BoxEdgeSupport.BystanderMirrorTags(
            plan.ExistingMirrorsBefore, plan.TargetBodyTag, null, plan.AffectedBodies);
        HashSet<string> bystanderPatternTags = M2NxBridge.Ug11FeaturePatternSupport.BystanderPatternTags(
            plan.ExistingPatternsBefore, plan.TargetBodyTag, null, plan.AffectedBodies);
        HashSet<string> bystanderTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
            bystanderMirrorTags, bystanderPatternTags);
        bool bodyEffectOk = Ug11ExtrudeSupport.BodyEffectMatches(
            request, plan.ExtrudeBodiesBefore, plan.TargetBodyId, plan.TargetBodyTag,
            plan.AffectedBodies, plan.AffectedBodyIds, plan.ExtrudeBodiesAfter,
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodyFingerprintsBefore, bystanderTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodyFingerprintsAfter, bystanderTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodySignaturesBefore, bystanderTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(sessionSigsAfter, bystanderTags),
            plan.ExpectedSheetSurfaceAreaMm2, plan.SheetSurfaceAreaMm2, plan.SheetAreaEvidence,
            out nonTargetsMatched, out effectEvidence);
        Dictionary<string, object> mirrorEffectEv;
        bool bystanderMirrorsOk = Ug11BoxEdgeSupport.CompareSelectedMirrorPrints(
            plan.ExistingMirrorsBefore, mirrorsAfter, bystanderMirrorTags, out mirrorEffectEv);
        if (bystanderMirrorTags.Count > 0) effectEvidence["bystander_mirrors"] = mirrorEffectEv;
        Dictionary<string, object> patternEffectEv;
        bool bystanderPatternsOk = M2NxBridge.Ug11FeaturePatternSupport.CompareSelectedPatternPrints(
            plan.ExistingPatternsBefore, patternsAfter, bystanderPatternTags, out patternEffectEv);
        if (bystanderPatternTags.Count > 0) effectEvidence["bystander_patterns"] = patternEffectEv;
        nonTargetsMatched = nonTargetsMatched && bystanderMirrorsOk && bystanderPatternsOk;
        bodyEffectOk = bodyEffectOk && bystanderMirrorsOk && bystanderPatternsOk;
#else
        bool bodyEffectOk = Ug11ExtrudeSupport.BodyEffectMatches(
            request, plan.ExtrudeBodiesBefore, plan.TargetBodyId, plan.TargetBodyTag,
            plan.AffectedBodies, plan.AffectedBodyIds, plan.ExtrudeBodiesAfter,
            plan.BodyFingerprintsBefore, plan.BodyFingerprintsAfter,
            plan.BodySignaturesBefore, sessionSigsAfter,
            plan.ExpectedSheetSurfaceAreaMm2, plan.SheetSurfaceAreaMm2, plan.SheetAreaEvidence,
            out nonTargetsMatched, out effectEvidence);
#endif
        plan.BodyEffectEvidence = effectEvidence;
        if (!nonTargetsMatched)
            throw new M2ModelException("F12_MODEL_PRESERVATION_FAILED",
                "Extrude modified a non-target body");
        if (!bodyEffectOk)
            throw new M2ModelException("M3_BOOLEAN_NO_EFFECT",
                "NX Extrude output bodies or Boolean result did not match the requested operation");

        bool isFinite = String.Equals(request.Extent, "finite", StringComparison.Ordinal);
        Dictionary<string, object> targetBefore = plan.TargetBodyId == null
            ? null : Ug11ExtrudeSupport.FindBodyMeasure(plan.ExtrudeBodiesBefore, plan.TargetBodyId).PublicRecord;
        List<object> affectedBodyRecords = Ug11ExtrudeSupport.BodyMeasureRecords(plan.AffectedBodies, null);
        List<object> nonTargetBefore = Ug11ExtrudeSupport.NonTargetFingerprintRecords(
            plan.BodyFingerprintsBefore, plan.TargetBodyTag, new List<Ug11BodyMeasure>());
        List<object> nonTargetAfter = Ug11ExtrudeSupport.NonTargetFingerprintRecords(
            plan.BodyFingerprintsAfter, plan.TargetBodyTag, plan.AffectedBodies);
        double? aggregateVol = Ug11ExtrudeSupport.AggregateBodyVolume(plan.AffectedBodies);
        double[] aggregateBbox = Ug11ExtrudeSupport.AggregateBodyBounds(plan.AffectedBodies);

        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("sketch_id", plan.SketchId);
        result.Add("feature_id", plan.FeatureId);
        result.Add("body_id", plan.CreatedBodyId);
        result.Add("body_ids", Ug11P2ReadSupport.ObjectStrings(plan.AffectedBodyIds));
        result.Add("bodies", affectedBodyRecords);
        result.Add("target_bodies_after", affectedBodyRecords);
        result.Add("body_inventory", Ug11ExtrudeSupport.BodyMeasureRecords(plan.ExtrudeBodiesAfter, null));
        result.Add("mode", request.Mode);
        result.Add("profile_output", request.ProfileOutput);
        result.Add("direction", request.Direction);
        result.Add("extent", request.Extent);
        result.Add("start_offset_mm", Ug11P2ReadSupport.CleanZero(request.StartOffsetMm));
        result.Add("end_offset_mm", isFinite ? (object)Ug11P2ReadSupport.CleanZero(request.EndOffsetMm) : null);
        result.Add("span_mm", isFinite ? (object)Ug11P2ReadSupport.CleanZero(request.EndOffsetMm - request.StartOffsetMm) : null);
        result.Add("depth_mm", isFinite && request.StartOffsetMm == 0.0
            ? (object)Ug11P2ReadSupport.CleanZero(request.EndOffsetMm) : null);
        result.Add("target_body_id", plan.TargetBodyId);
        result.Add("target_body_before", targetBefore);
        result.Add("non_target_bodies_before", nonTargetBefore);
        result.Add("non_target_bodies_after", nonTargetAfter);
        result.Add("volume_mm3", aggregateVol.HasValue ? (object)aggregateVol.Value : null);
        result.Add("bbox_mm", aggregateBbox == null ? null : Ug11P2ReadSupport.NumberList(aggregateBbox));
        result.Add("surface_area_mm2", plan.SheetSurfaceAreaMm2.HasValue ? (object)plan.SheetSurfaceAreaMm2.Value : null);
        result.Add("expected_surface_area_mm2", plan.ExpectedSheetSurfaceAreaMm2.HasValue ? (object)plan.ExpectedSheetSurfaceAreaMm2.Value : null);
        result.Add("sheet_surface_area_evidence", plan.SheetAreaEvidence);
        result.Add("profile_analysis", plan.ProfileAnalysis);
        result.Add("section_evidence", sectionEvidence);
        result.Add("body_effect", effectEvidence);
        result.Add("extrude_definition", extrudeDefEvidence);
        if (sourceSupportAssoc != null)
        {
            result.Add("support_association", sourceSupportAssoc);
            if (sourceSupportFrame != null) result.Add("support_frame", sourceSupportFrame);
        }
        result.Add("update_error_count", updateErrors);
        return result;
    }

    private bool VerifyImmediateApplied(M2ModelBinding binding, State state, Ug11FeaturePlan plan, Dictionary<string, object> evidence)
    {
        if (evidence == null || state.Session.ActiveSketch != null) return false;
        Ug11WriteScope.Validate(state.Session, state.Part);
        Dictionary<string, object> captured = Capture(binding, state);
        Dictionary<string, double?> volumesAfter;
        string canonicalAfter = Ug11InventoryRevision.SemanticProjection(captured, out volumesAfter);
        if (String.Equals(canonicalAfter, plan.CanonicalBefore, StringComparison.Ordinal) &&
            Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumesAfter))
            return false;

        plan.CanonicalAfter = canonicalAfter;
        plan.VolumesAfter = volumesAfter;
        plan.BodiesAfter = (List<object>)captured["bodies"];
        plan.FeaturesAfter = (List<object>)captured["features"];
        plan.BodySignaturesAfter = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
        plan.CurvesSignatureAfter = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
        return true;
    }

    private M3VerificationResult VerifyDatumPlanePlanCore(M2ModelBinding binding, State state, Ug11FeaturePlan plan,
        Dictionary<string, object> captured, bool snapshotMatches)
    {
        bool nativeFeatureOk = Ug11P2ReadSupport.FeaturePresent(state.Part, plan.FeatureId);
        Feature feature = nativeFeatureOk ? Ug11P2ReadSupport.FindFeature(state.Part, plan.FeatureId) : null;
        DatumPlane datum = feature == null ? null : Ug11P2ReadSupport.TryGetDatumPlane(feature);
        nativeFeatureOk = nativeFeatureOk && datum != null;

        Dictionary<string, object> defEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        bool defOk = nativeFeatureOk && DatumPlaneDefinitionMatches(state.Part, datum, feature, plan, "M3_ANALYSIS_STATE_UNKNOWN", out defEvidence);
        bool historyOk = snapshotMatches && nativeFeatureOk;
        bool bodiesOk = StringDictionariesEqual(plan.BodySignaturesBefore, Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part));

        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        checks.Add("native_feature", MakeCheck(nativeFeatureOk, new Dictionary<string, object>(StringComparer.Ordinal) {
            { "feature_id", plan.FeatureId },
            { "feature_type", feature == null ? null : feature.FeatureType }
        }));
        checks.Add("definition", MakeCheck(defOk, defEvidence));
        checks.Add("history", MakeCheck(historyOk, new Dictionary<string, object>(StringComparer.Ordinal) {
            { "expected_feature_id", plan.FeatureId },
            { "snapshot_matches_execute", snapshotMatches }
        }));
        checks.Add("bodies", MakeCheck(bodiesOk, new Dictionary<string, object>(StringComparer.Ordinal) {
            { "body_count", ((List<object>)captured["bodies"]).Count }
        }));

        bool verified = nativeFeatureOk && defOk && historyOk && bodiesOk;
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("kind", "create_datum_plane");
        result.Add("datum_plane_id", plan.DatumPlaneId);
        result.Add("feature_id", plan.FeatureId);
        result.Add("datum_plane", defEvidence.ContainsKey("datum_plane") ? defEvidence["datum_plane"] : null);
        result.Add("body_inventory", captured["bodies"]);
        result.Add("revision_id", binding.RevisionId);
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "UG11_VERIFICATION_MISMATCH",
            ErrorMessage = verified ? null : "live UG11 DatumPlane feature, definition, history, or body state differs from executed plan"
        };
    }

    private M3VerificationResult VerifySketchPlanCore(M2ModelBinding binding, State state, Ug11FeaturePlan plan,
        Dictionary<string, object> captured, Dictionary<string, string> bodySigsNow, bool snapshotMatches)
    {
        Sketch sketch = null;
        try { sketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId); }
        catch { sketch = null; }

        Dictionary<string, object> geomEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        bool geomOk = sketch != null && CreatedSketchGeometryMatches(plan, sketch, out geomEvidence);

        Dictionary<string, object> constraintEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        bool constraintsOk = false;
        Dictionary<string, object> profileNow = null;
        Dictionary<string, object> profileStateEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        bool profileOk = false;
        bool profileStateRestored = false;
        bool supportOk = true;
        if (sketch != null)
        {
            List<object> constraintsNow = Ug11P2ReadSupport.BuildSketchConstraints(sketch);
            int dofNow;
            Sketch.Status statusNow = sketch.GetStatus(out dofNow);
            List<string> idsNow = new List<string>();
            foreach (object item in constraintsNow)
                idsNow.Add((string)((Dictionary<string, object>)item)["journal_id"]);
            List<object> actualDrivingDimensions;
            bool drivingDimsOk = CreatedDimensionsStillMatch(plan.Primitives, out actualDrivingDimensions);
            constraintsOk = Ug11P2ReadSupport.StringListsEqual(plan.ConstraintIds, idsNow) &&
                (plan.SketchRequest.Geometries.Count == 0
                    ? constraintsNow.Count == 0
                    : IsSketchStatusAcceptable(plan, statusNow, dofNow, constraintsNow.Count)) &&
                drivingDimsOk;
            constraintEvidence["status"] = statusNow.ToString();
            constraintEvidence["degrees_of_freedom"] = dofNow;
            constraintEvidence["constraint_count"] = constraintsNow.Count;
            constraintEvidence["driving_dimensions_verified"] = drivingDimsOk;
            constraintEvidence["expected_driving_dimensions"] = plan.DrivingDimensions ?? new List<object>();
            constraintEvidence["actual_driving_dimensions"] = actualDrivingDimensions;

            UFSession uf = UFSession.GetUFSession();
            bool dirtyBeforeProfile = uf.Part.IsModified(state.Part.Tag);
            string curvesBeforeProfile = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
            profileNow = V2SketchProfileAnalyzer.Analyze(state.Part, sketch, true);
            bool dirtyAfterProfile = uf.Part.IsModified(state.Part.Tag);
            string curvesAfterProfile = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
            profileStateRestored = dirtyBeforeProfile == dirtyAfterProfile &&
                String.Equals(curvesBeforeProfile, curvesAfterProfile, StringComparison.Ordinal);
            if (!profileStateRestored)
                throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                    "NX temporary Section analysis changed Work Part dirty state or geometry; writes must remain frozen.");
            profileOk = IsProfileAnalysisSuccessful(profileNow) && ProfileSummaryMatches(plan.ProfileAnalysis, profileNow);
            profileStateEvidence["part_modified_before"] = dirtyBeforeProfile;
            profileStateEvidence["part_modified_after"] = dirtyAfterProfile;
            profileStateEvidence["live_geometry_unchanged"] = true;
            profileStateEvidence["temporary_section_state_restored"] = profileStateRestored;
            profileStateEvidence["analysis_matches_execute"] = profileOk;

            Dictionary<string, object> sketchDetail = Ug11P2ReadSupport.BuildSketchDetail(
                state.Part, sketch, state.Part.PartUnits.ToString(), null, "M3_ANALYSIS_STATE_UNKNOWN");
            try { VerifySketchSupportOnDetail(plan, sketchDetail); }
            catch { supportOk = false; }
        }

        geomOk = geomOk && profileOk && profileStateRestored && supportOk;
        bool historyOk = snapshotMatches && Ug11P2ReadSupport.FeaturePresent(state.Part, plan.FeatureId);
        bool bodiesOk = StringDictionariesEqual(plan.BodySignaturesAfter, bodySigsNow);
        bool nonTargetOk = StringDictionariesEqual(plan.BodySignaturesBefore, bodySigsNow);

        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        checks.Add("geometry", MakeCheck(geomOk, geomEvidence));
        checks.Add("constraints", MakeCheck(constraintsOk, constraintEvidence));
        checks.Add("profile_analysis", MakeCheck(profileOk, profileNow));
        checks.Add("profile_analysis_state_restored", MakeCheck(profileStateRestored, profileStateEvidence));
        checks.Add("history", MakeCheck(historyOk, new Dictionary<string, object>(StringComparer.Ordinal) {
            { "expected_feature_id", plan.FeatureId },
            { "expected_sketch_id", plan.SketchId },
            { "snapshot_matches_execute", snapshotMatches }
        }));
        checks.Add("bodies", MakeCheck(bodiesOk, new Dictionary<string, object>(StringComparer.Ordinal) {
            { "matches_execute", bodiesOk }
        }));
        checks.Add("non_target_bodies", MakeCheck(nonTargetOk, new Dictionary<string, object>(StringComparer.Ordinal) {
            { "matches_before", nonTargetOk }
        }));

        bool verified = geomOk && constraintsOk && profileOk && profileStateRestored && historyOk && bodiesOk && nonTargetOk;
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("kind", "create_sketch");
        result.Add("sketch_id", plan.SketchId);
        result.Add("feature_id", plan.FeatureId);
        result.Add("body_id", null);
        result.Add("body_inventory", captured["bodies"]);
        result.Add("profile_analysis", profileNow);
        result.Add("revision_id", binding.RevisionId);
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "UG11_VERIFICATION_MISMATCH",
            ErrorMessage = verified ? null : "live UG11 Sketch geometry, constraints, history, or body state differs from executed plan"
        };
    }

    private M3VerificationResult VerifyExtrudePlanCore(M2ModelBinding binding, State state, Ug11FeaturePlan plan,
        Dictionary<string, object> captured, Dictionary<string, string> bodySigsNow, bool snapshotMatches)
    {
        Sketch sketch = null;
        Feature extrude = null;
        try
        {
            sketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
            extrude = Ug11P2ReadSupport.FindFeature(state.Part, plan.FeatureId);
        }
        catch { }

        List<Ug11BodyMeasure> bodiesNow = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
        Dictionary<string, string> bodyFingerprintsNow = Ug11ExtrudeSupport.CaptureBodyFingerprints(state.Part, bodiesNow);
        Dictionary<string, object> bodyMeasureEv;
        bool bodiesMatchExecute = Ug11ExtrudeSupport.BodyMeasuresEqual(plan.ExtrudeBodiesAfter, bodiesNow, out bodyMeasureEv);

        List<Ug11BodyMeasure> affectedBodiesNow = null;
        if (extrude != null)
        {
            try { affectedBodiesNow = Ug11ExtrudeSupport.ResolveAffectedBodies(bodiesNow, extrude); }
            catch { affectedBodiesNow = null; }
        }
        Dictionary<string, object> affectedBodyEv;
        bool affectedBodiesMatch = Ug11ExtrudeSupport.AffectedBodiesMatch(
            plan.AffectedBodies, affectedBodiesNow, out affectedBodyEv);

        Dictionary<string, object> bodyFingerprintEv;
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        Ug11MirrorBaseline mirrorsNow = Ug11BoxEdgeSupport.TryCaptureMirrorBaseline(
            state.Session, state.Part, IsAnalysisStateUnknownException);
        M2NxBridge.Ug11PatternBaseline patternsNow = M2NxBridge.Ug11FeaturePatternSupport.TryCapturePatternBaseline(
            state.Session, state.Part, IsAnalysisStateUnknownException);
        HashSet<string> bystanderMirrorTags = Ug11BoxEdgeSupport.BystanderMirrorTags(
            plan.ExistingMirrorsAfter ?? plan.ExistingMirrorsBefore,
            plan.TargetBodyTag, null, affectedBodiesNow ?? plan.AffectedBodies);
        HashSet<string> bystanderPatternTags = M2NxBridge.Ug11FeaturePatternSupport.BystanderPatternTags(
            plan.ExistingPatternsAfter ?? plan.ExistingPatternsBefore,
            plan.TargetBodyTag, null, affectedBodiesNow ?? plan.AffectedBodies);
        HashSet<string> bystanderTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
            bystanderMirrorTags, bystanderPatternTags);
        bool fingerprintsMatchExecute = M2NxBridge.Ug11FeaturePatternSupport.CompareFingerprintsWithPatternsAndMirrors(
            plan.BodyFingerprintsAfter, bodyFingerprintsNow,
            plan.ExistingMirrorsAfter, mirrorsNow,
            plan.ExistingPatternsAfter, patternsNow,
            bystanderTags, out bodyFingerprintEv);
#else
        bool fingerprintsMatchExecute = Ug11ExtrudeSupport.BodyFingerprintsEqual(
            plan.BodyFingerprintsAfter, bodyFingerprintsNow, out bodyFingerprintEv);
#endif

        bool sketchOk = false;
        bool constraintsOk = false;
        bool profileOk = false;
        Dictionary<string, object> profileNow = null;
        Dictionary<string, object> profileStateEv = new Dictionary<string, object>(StringComparer.Ordinal);
        if (sketch != null)
        {
            Dictionary<string, object> sketchNow = Ug11P2ReadSupport.BuildSketchDetail(
                state.Part, sketch, state.Part.PartUnits.ToString(), null, "M3_ANALYSIS_STATE_UNKNOWN");
            bool allowSourceFaceRefresh = ShouldAllowSourceFaceRefresh(plan);
            string expectedAddedCutFeatureId = plan.SourceSketchIsM4CutOnSupportBody ? plan.FeatureId : null;
            sketchOk = Ug11ExtrudeSupport.SketchDetailPreserved(plan.SourceSketchBefore, sketchNow,
                allowSourceFaceRefresh, allowSourceFaceRefresh, expectedAddedCutFeatureId);
            constraintsOk = String.Equals(M2Json.CanonicalText(plan.SourceSketchBefore["constraints"]),
                M2Json.CanonicalText(sketchNow["constraints"]), StringComparison.Ordinal);
            profileOk = Ug11ExtrudeSupport.VerifyProfileAnalysisReadback(
                state.Part, sketch, plan.ProfileAnalysis, out profileNow, out profileStateEv);
        }

        bool extrudeDefOk = false;
        Dictionary<string, object> extrudeDefEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        List<object> expectedNewExpressions = new List<object>();
        HashSet<string> expectedNewExpressionNames = new HashSet<string>(StringComparer.Ordinal);
        if (extrude != null && sketch != null)
        {
            extrudeDefOk = Ug11ExtrudeSupport.ExtrudeDefinitionMatches(
                state.Part, extrude, sketch, plan.ExtrudeRequest, plan.TargetBody, plan.TargetBodyId,
                plan.ProfileAnalysis, "M3_ANALYSIS_STATE_UNKNOWN",
                out extrudeDefEvidence, out expectedNewExpressions, out expectedNewExpressionNames);
        }

        bool isSheet = String.Equals(plan.ExtrudeRequest.ProfileOutput, "sheet", StringComparison.Ordinal);
        bool sheetAreaOk = true;
        Dictionary<string, object> sheetAreaEvidenceNow = null;
        if (isSheet)
        {
            double? expectedAreaNow, actualAreaNow;
            bool areaMatches = Ug11ExtrudeSupport.SheetSurfaceAreaMatches(
                state.Part, affectedBodiesNow, plan.ProfileAnalysis,
                plan.ExtrudeRequest.EndOffsetMm - plan.ExtrudeRequest.StartOffsetMm,
                out expectedAreaNow, out actualAreaNow, out sheetAreaEvidenceNow);
            sheetAreaOk = areaMatches && expectedAreaNow.HasValue && actualAreaNow.HasValue &&
                plan.ExpectedSheetSurfaceAreaMm2.HasValue && plan.SheetSurfaceAreaMm2.HasValue &&
                Ug11ExtrudeSupport.NearlyEqual(expectedAreaNow.Value, plan.ExpectedSheetSurfaceAreaMm2.Value) &&
                Ug11ExtrudeSupport.NearlyEqual(actualAreaNow.Value, plan.SheetSurfaceAreaMm2.Value);
        }

        bool nonTargetOk = false;
        Dictionary<string, object> bodyEffectEvidence;
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        bool bodyEffectOk = Ug11ExtrudeSupport.BodyEffectMatches(
            plan.ExtrudeRequest, plan.ExtrudeBodiesBefore, plan.TargetBodyId, plan.TargetBodyTag,
            affectedBodiesNow, plan.AffectedBodyIds, bodiesNow,
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodyFingerprintsBefore, bystanderTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodyFingerprintsNow, bystanderTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodySignaturesBefore, bystanderTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodySigsNow, bystanderTags),
            plan.ExpectedSheetSurfaceAreaMm2, plan.SheetSurfaceAreaMm2, sheetAreaEvidenceNow ?? plan.SheetAreaEvidence,
            out nonTargetOk, out bodyEffectEvidence);
        Dictionary<string, object> mirrorEffectEv;
        bool bystanderMirrorsOk = Ug11BoxEdgeSupport.CompareSelectedMirrorPrints(
            plan.ExistingMirrorsBefore, mirrorsNow, bystanderMirrorTags, out mirrorEffectEv);
        if (bystanderMirrorTags.Count > 0) bodyEffectEvidence["bystander_mirrors"] = mirrorEffectEv;
        Dictionary<string, object> patternEffectEv;
        bool bystanderPatternsOk = M2NxBridge.Ug11FeaturePatternSupport.CompareSelectedPatternPrints(
            plan.ExistingPatternsBefore, patternsNow, bystanderPatternTags, out patternEffectEv);
        if (bystanderPatternTags.Count > 0) bodyEffectEvidence["bystander_patterns"] = patternEffectEv;
        nonTargetOk = nonTargetOk && bystanderMirrorsOk && bystanderPatternsOk;
        bodyEffectOk = bodyEffectOk && bystanderMirrorsOk && bystanderPatternsOk;
#else
        bool bodyEffectOk = Ug11ExtrudeSupport.BodyEffectMatches(
            plan.ExtrudeRequest, plan.ExtrudeBodiesBefore, plan.TargetBodyId, plan.TargetBodyTag,
            affectedBodiesNow, plan.AffectedBodyIds, bodiesNow,
            plan.BodyFingerprintsBefore, bodyFingerprintsNow,
            plan.BodySignaturesBefore, bodySigsNow,
            plan.ExpectedSheetSurfaceAreaMm2, plan.SheetSurfaceAreaMm2, sheetAreaEvidenceNow ?? plan.SheetAreaEvidence,
            out nonTargetOk, out bodyEffectEvidence);
#endif

        string curvesNow = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
        Dictionary<string, object> preservationEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        bool preservationOk = false;
        if (sketch != null && sketch.Feature != null)
        {
            string sourceSketchFeatureId = Ug11P2ReadSupport.RequiredJournalId(sketch.Feature, "source sketch feature");
            preservationOk = Ug11ExtrudeSupport.PreExistingModelStatePreserved(
                plan.ExtrudeRequest, plan.SketchId, sourceSketchFeatureId, plan.FeatureId, plan.TargetBodyId,
                plan.AffectedBodyIds, plan.SourceSketchIsM4CutOnSupportBody,
                plan.ExpressionsBefore, (List<object>)captured["expressions"],
                expectedNewExpressions, expectedNewExpressionNames,
                plan.FeaturesBefore, (List<object>)captured["features"],
                plan.SketchesBefore, (List<object>)captured["sketches"],
                plan.CurvesSignatureBefore, curvesNow, out preservationEvidence);
            bool chamfersPreserved = Ug11ChamferSupport.ChamferDefinitionsEqual(
                plan.ExistingChamferDefinitionsBefore,
                Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"),
                false);
            preservationEvidence["existing_chamfers_preserved"] = chamfersPreserved;
            preservationOk = preservationOk && chamfersPreserved;
            bool edgeBlendsPreserved = Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(
                plan.ExistingEdgeBlendDefinitionsBefore,
                Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"),
                false);
            preservationEvidence["existing_edge_blends_preserved"] = edgeBlendsPreserved;
            preservationOk = preservationOk && edgeBlendsPreserved;
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            bool mirrorsPreserved = Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsBefore, mirrorsNow) &&
                Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsAfter, mirrorsNow);
            preservationEvidence["existing_mirrors_preserved"] = mirrorsPreserved;
            preservationOk = preservationOk && mirrorsPreserved;
            bool patternsPreserved = M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsBefore, patternsNow) &&
                M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsAfter, patternsNow);
            preservationEvidence["existing_patterns_preserved"] = patternsPreserved;
            preservationOk = preservationOk && patternsPreserved;
            M2NxBridge.Ug11HoleBaseline holesNow = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(
                state.Session, UFSession.GetUFSession(), state.Part);
            string ignoredHoleVerifyBeforeReason, ignoredHoleVerifyAfterReason;
            bool holesPreserved = M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(
                plan.ExistingHolesBefore, holesNow, null, out ignoredHoleVerifyBeforeReason) &&
                M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(
                plan.ExistingHolesAfter, holesNow, null, out ignoredHoleVerifyAfterReason);
            preservationEvidence["existing_holes_preserved"] = holesPreserved;
            preservationOk = preservationOk && holesPreserved;
#endif
        }

        List<object> m4Associations;
        Dictionary<string, object> ignoredSrcAssoc, ignoredSrcFrame;
        bool supportOk = ValidateAllM4SelectorSketches(state.Part, plan.SketchId,
            out m4Associations, out ignoredSrcAssoc, out ignoredSrcFrame);

        bool sourceSketchParent = extrudeDefEvidence.ContainsKey("source_sketch_parent") &&
            extrudeDefEvidence["source_sketch_parent"] is bool &&
            (bool)extrudeDefEvidence["source_sketch_parent"];
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        bool sigsAfterMatch = StringDictionariesEqual(
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodySignaturesAfter, bystanderTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodySigsNow, bystanderTags));
#else
        bool sigsAfterMatch = StringDictionariesEqual(plan.BodySignaturesAfter, bodySigsNow);
#endif
        bool bodiesOk = bodiesMatchExecute && fingerprintsMatchExecute && affectedBodiesMatch && sigsAfterMatch;
        bool modelPreservationOk = preservationOk && fingerprintsMatchExecute && affectedBodiesMatch;
        bool geomOk = sketchOk && profileOk && extrudeDefOk && bodyEffectOk && affectedBodiesMatch &&
            sheetAreaOk && plan.ExtrudeSectionEvidence != null &&
            Ug11ExtrudeSupport.IsWholeSketchSectionVerified(plan.ExtrudeSectionEvidence);
        bool historyOk = snapshotMatches && extrude != null && sourceSketchParent &&
            preservationOk && fingerprintsMatchExecute;

        Dictionary<string, object> geomDetail = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "sketch_preserved", sketchOk },
            { "extrude_feature_id", plan.FeatureId },
            { "extrude_feature_present", extrude != null },
            { "extrude_section", plan.ExtrudeSectionEvidence },
            { "extrude_definition", extrudeDefEvidence },
            { "body_effect", bodyEffectEvidence },
            { "profile_analysis", profileNow },
            { "profile_analysis_state", profileStateEv },
            { "affected_bodies_match", affectedBodiesMatch }
        };
        if (sheetAreaEvidenceNow != null) geomDetail.Add("sheet_surface_area", sheetAreaEvidenceNow);

        Dictionary<string, object> bodyDetail = new Dictionary<string, object>(bodyMeasureEv, StringComparer.Ordinal);
        bodyDetail["geometry_fingerprint_after_execute_matches_verify"] = bodyFingerprintEv;
        bodyDetail["geometry_fingerprint_matches"] = fingerprintsMatchExecute;
        bodyDetail["affected_body_set_matches_execute"] = affectedBodyEv;
        bodyDetail["affected_bodies_match"] = affectedBodiesMatch;
        bodyDetail["affected_bodies"] = Ug11ExtrudeSupport.BodyMeasureRecords(affectedBodiesNow, null);
        if (sheetAreaEvidenceNow != null) bodyDetail["sheet_surface_area_matches_execute"] = sheetAreaEvidenceNow;

        Dictionary<string, object> nonTargetDetail = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "prior_non_target_bodies_preserved", nonTargetOk },
            { "non_target_body_geometry", bodyEffectEvidence.ContainsKey("non_target_body_geometry")
                ? bodyEffectEvidence["non_target_body_geometry"] : null },
            { "pre_existing_model_state", preservationEvidence }
        };

        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        checks.Add("geometry", MakeCheck(geomOk, geomDetail));
        checks.Add("constraints", MakeCheck(constraintsOk, new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "source_sketch_constraints_preserved", constraintsOk }
        }));
        checks.Add("history", MakeCheck(historyOk, new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "expected_feature_id", plan.FeatureId },
            { "expected_sketch_id", plan.SketchId },
            { "source_sketch_parent", sourceSketchParent },
            { "snapshot_matches_execute", snapshotMatches }
        }));
        checks.Add("bodies", MakeCheck(bodiesOk, bodyDetail));
        checks.Add("non_target_bodies", MakeCheck(nonTargetOk, nonTargetDetail));
        checks.Add("model_preservation", MakeCheck(modelPreservationOk, new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "pre_existing_model_state", preservationEvidence },
            { "body_fingerprints_match_execute", bodyFingerprintEv },
            { "affected_body_set_matches_execute", affectedBodyEv }
        }));
        if (isSheet)
            checks.Add("sheet_surface_area", MakeCheck(sheetAreaOk, sheetAreaEvidenceNow));
        if (m4Associations.Count > 0)
        {
            checks.Add("support_association", MakeCheck(supportOk, new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "associations", m4Associations },
                { "native_unique_face_and_domain_verified", supportOk }
            }));
        }

        bool verified = geomOk && constraintsOk && historyOk && bodiesOk && nonTargetOk &&
            modelPreservationOk && sheetAreaOk && supportOk;
        bool isFinite = String.Equals(plan.ExtrudeRequest.Extent, "finite", StringComparison.Ordinal);
        double? aggregateVol = Ug11ExtrudeSupport.AggregateBodyVolume(affectedBodiesNow);
        double[] aggregateBbox = Ug11ExtrudeSupport.AggregateBodyBounds(affectedBodiesNow);

        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("kind", "create_extrude");
        result.Add("sketch_id", plan.SketchId);
        result.Add("feature_id", plan.FeatureId);
        result.Add("body_id", plan.CreatedBodyId);
        result.Add("body_ids", Ug11P2ReadSupport.ObjectStrings(plan.AffectedBodyIds ?? new List<string>()));
        result.Add("bodies", Ug11ExtrudeSupport.BodyMeasureRecords(affectedBodiesNow, null));
        result.Add("profile_output", plan.ExtrudeRequest.ProfileOutput);
        result.Add("start_offset_mm", Ug11P2ReadSupport.CleanZero(plan.ExtrudeRequest.StartOffsetMm));
        result.Add("end_offset_mm", isFinite ? (object)Ug11P2ReadSupport.CleanZero(plan.ExtrudeRequest.EndOffsetMm) : null);
        result.Add("span_mm", isFinite ? (object)Ug11P2ReadSupport.CleanZero(plan.ExtrudeRequest.EndOffsetMm - plan.ExtrudeRequest.StartOffsetMm) : null);
        result.Add("volume_mm3", aggregateVol.HasValue ? (object)aggregateVol.Value : null);
        result.Add("bbox_mm", aggregateBbox == null ? null : Ug11P2ReadSupport.NumberList(aggregateBbox));
        result.Add("surface_area_mm2", plan.SheetSurfaceAreaMm2.HasValue ? (object)plan.SheetSurfaceAreaMm2.Value : null);
        result.Add("body_inventory", Ug11ExtrudeSupport.BodyMeasureRecords(bodiesNow, null));
        result.Add("revision_id", binding.RevisionId);
        if (m4Associations.Count > 0) result.Add("support_associations", m4Associations);
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "UG11_VERIFICATION_MISMATCH",
            ErrorMessage = verified ? null : "live UG11 Extrude geometry, constraints, history, preservation, or body state differs from executed plan"
        };
    }

    private static M3VerificationResult Ug11VerifyFailure(string revision, string code, string message, string kind)
    {
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        string[] names = kind == "create_datum_plane"
            ? new string[] { "native_feature", "definition", "history", "bodies" }
            : kind == "edit_sketch_projection"
                ? new string[] {
                    "projection_geometry", "source_curves", "sketch_constraints", "sketch_frames",
                    "reference_status", "non_target_geometry", "history", "bodies", "sketch_solver_status"
                }
                : kind == "edit_sketch_reference_conversion"
                    ? new string[] {
                        "reference_conversion_targets", "sketch_geometry", "sketch_constraints", "sketch_frames",
                        "source_associations", "non_target_geometry", "history", "bodies", "sketch_solver_status",
                        "profile_candidates", "dirty_state"
                    }
                    : kind == "create_revolve"
                        ? new string[] {
                            "geometry", "constraints", "history", "bodies", "non_target_bodies",
                            "model_preservation", "profile_analysis", "revolve_definition"
                        }
                        : kind == "create_boolean"
                            ? new string[] {
                                "boolean_definition", "model_preservation", "body_effect",
                                "geometry", "bodies", "history", "support_associations"
                            }
                            : kind == "create_chamfer"
                                ? new string[] {
                                    "chamfer_definition", "model_preservation", "body_effect",
                                    "geometry", "bodies", "history", "support_associations"
                                }
                            : kind == "create_edge_blend"
                                ? new string[] {
                                    "edge_blend_definition", "model_preservation", "body_effect",
                                    "geometry", "bodies", "history", "support_associations"
                                }
                            : kind == "create_feature_mirror"
                                ? new string[] {
                                    "mirror_definition", "mirror_geometry", "model_preservation", "body_effect",
                                    "geometry", "bodies", "history", "support_associations"
                                }
                            : kind == "create_feature_pattern"
                                ? new string[] {
                                    "pattern_definition", "pattern_instances", "model_preservation", "body_effect",
                                    "geometry", "bodies", "history", "support_associations"
                                }
                            : kind == "create_hole"
                                ? new string[] {
                                    "hole_definition", "hole_coverage", "model_preservation", "body_effect",
                                    "geometry", "bodies", "history", "support_associations"
                                }
                                : new string[] { "geometry", "constraints", "history", "bodies", "non_target_bodies" };
        foreach (string name in names)
            checks.Add(name, MakeCheck(false, new Dictionary<string, object>(StringComparer.Ordinal) { { "reason", message } }));
        return new M3VerificationResult
        {
            Verified = false,
            RevisionId = revision,
            Checks = checks,
            Result = new Dictionary<string, object>(StringComparer.Ordinal) { { "verified", false } },
            ErrorCode = code,
            ErrorMessage = message
        };
    }

    private static Dictionary<string, object> MakeCheck(bool ok, Dictionary<string, object> detail)
    {
        Dictionary<string, object> check = detail == null
            ? new Dictionary<string, object>(StringComparer.Ordinal)
            : new Dictionary<string, object>(detail, StringComparer.Ordinal);
        check["status"] = ok ? "VERIFIED" : "MISMATCH";
        return check;
    }

    private static M3DatumPlaneRequest CloneAndValidateDatumPlaneRequest(M3DatumPlaneRequest input)
    {
        if (String.IsNullOrWhiteSpace(input.RevisionId))
            throw new M2ModelException("INVALID_REQUEST", "revision_id is required");
        string mode = String.IsNullOrWhiteSpace(input.Mode) ? "fixed" : input.Mode.Trim();
        M3DatumPlaneRequest copy = new M3DatumPlaneRequest
        {
            RevisionId = input.RevisionId,
            Mode = mode,
            OriginMm = input.OriginMm == null ? null : (double[])input.OriginMm.Clone(),
            Normal = input.Normal == null ? null : (double[])input.Normal.Clone(),
            XAxis = input.XAxis == null ? null : (double[])input.XAxis.Clone(),
            SupportDatumPlaneId = input.SupportDatumPlaneId,
            SupportFaceId = input.SupportFaceId,
            SupportFaceTag = input.SupportFaceTag,
            DistanceMm = input.DistanceMm,
            AxisLineId = input.AxisLineId,
            AngleDeg = input.AngleDeg,
            Line1Id = input.Line1Id,
            Line2Id = input.Line2Id,
            FeatureName = input.FeatureName
        };

        if (mode == "fixed")
        {
            if (copy.OriginMm == null || copy.OriginMm.Length != 3 ||
                copy.Normal == null || copy.Normal.Length != 3 ||
                copy.XAxis == null || copy.XAxis.Length != 3 ||
                copy.SupportDatumPlaneId != null || copy.SupportFaceId != null || copy.SupportFaceTag != null ||
                copy.AxisLineId != null || copy.Line1Id != null || copy.Line2Id != null ||
                copy.DistanceMm != 0.0 || copy.AngleDeg != 0.0)
                throw new M2ModelException("INVALID_REQUEST", "fixed DatumPlane requires origin_mm, normal, and x_axis only");
            for (int i = 0; i < 3; i++) Ug11P2ReadSupport.EnsureFinite(copy.OriginMm[i], "origin_mm");
            NormalizeFrameAxes(copy.Normal, copy.XAxis);
        }
        else if (mode == "offset")
        {
            bool hasFace = !String.IsNullOrWhiteSpace(copy.SupportFaceId);
            bool hasDatum = !String.IsNullOrWhiteSpace(copy.SupportDatumPlaneId);
            if (hasFace == hasDatum || copy.OriginMm != null || copy.Normal != null || copy.XAxis != null ||
                copy.AxisLineId != null || copy.Line1Id != null || copy.Line2Id != null || copy.AngleDeg != 0.0)
                throw new M2ModelException("INVALID_REQUEST", "offset DatumPlane requires distance_mm and exactly one of support_face_id or support_datum_plane_id");
            if (copy.SupportFaceTag != null && (!hasFace || String.IsNullOrWhiteSpace(copy.SupportFaceTag)))
                throw new M2ModelException("INVALID_REQUEST", "support_face_tag requires a non-empty support_face_id and support_face_tag");
            Ug11P2ReadSupport.EnsureFinite(copy.DistanceMm, "distance_mm");
        }
        else if (mode == "angle")
        {
            bool hasFace = !String.IsNullOrWhiteSpace(copy.SupportFaceId);
            bool hasDatum = !String.IsNullOrWhiteSpace(copy.SupportDatumPlaneId);
            if (hasFace == hasDatum || String.IsNullOrWhiteSpace(copy.AxisLineId) ||
                copy.OriginMm != null || copy.Normal != null || copy.XAxis != null ||
                copy.Line1Id != null || copy.Line2Id != null || copy.DistanceMm != 0.0)
                throw new M2ModelException("INVALID_REQUEST", "angle DatumPlane requires axis_line_id, angle_deg, and exactly one of support_face_id or support_datum_plane_id");
            if (copy.SupportFaceTag != null && (!hasFace || String.IsNullOrWhiteSpace(copy.SupportFaceTag)))
                throw new M2ModelException("INVALID_REQUEST", "support_face_tag requires a non-empty support_face_id and support_face_tag");
            Ug11P2ReadSupport.EnsureFinite(copy.AngleDeg, "angle_deg");
            if (copy.AngleDeg < -180.0 || copy.AngleDeg > 180.0)
                throw new M2ModelException("INVALID_REQUEST", "angle_deg must be within [-180, 180]");
        }
        else if (mode == "two_lines")
        {
            if (String.IsNullOrWhiteSpace(copy.Line1Id) || String.IsNullOrWhiteSpace(copy.Line2Id) ||
                copy.OriginMm != null || copy.Normal != null || copy.XAxis != null ||
                copy.SupportDatumPlaneId != null || copy.SupportFaceId != null || copy.SupportFaceTag != null ||
                copy.AxisLineId != null || copy.DistanceMm != 0.0 || copy.AngleDeg != 0.0)
                throw new M2ModelException("INVALID_REQUEST", "two_lines DatumPlane requires line1_id and line2_id only");
            if (String.Equals(copy.Line1Id, copy.Line2Id, StringComparison.Ordinal))
                throw new M2ModelException("INVALID_REQUEST", "line1_id and line2_id must identify two distinct Lines or linear Edges");
        }
        else
        {
            throw new M2ModelException("INVALID_REQUEST", "unsupported DatumPlane mode " + mode);
        }
        return copy;
    }

    private static bool DatumPlaneDefinitionMatches(Part work, DatumPlane datum, Feature feature,
        Ug11FeaturePlan plan, string cleanupErrorCode, out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> def = Ug11P2ReadSupport.BuildDatumPlaneDefinitionRecord(work, datum, feature, cleanupErrorCode);
        evidence["datum_plane"] = def;
        M3DatumPlaneRequest req = plan.DatumRequest;
        string actualMode = def.ContainsKey("mode") ? Convert.ToString(def["mode"], CultureInfo.InvariantCulture) : null;
        if (!String.Equals(actualMode, req.Mode, StringComparison.Ordinal))
            return false;

        if (req.Mode == "fixed")
        {
            double[] actualOrigin = Ug11P2ReadSupport.ReadNumberArray(def["origin"], 3);
            double[] actualNormal = Ug11P2ReadSupport.ReadNumberArray(def["normal"], 3);
            double[] actualXAxis = Ug11P2ReadSupport.ReadNumberArray(def["x_axis"], 3);
            return actualOrigin != null && actualNormal != null && actualXAxis != null &&
                Ug11P2ReadSupport.PointNearArray(ToPoint(actualOrigin), req.OriginMm, Ug11P2ReadSupport.FrameToleranceMm) &&
                Ug11P2ReadSupport.VectorNearArray(actualNormal, req.Normal, Ug11P2ReadSupport.VectorTolerance) &&
                Ug11P2ReadSupport.VectorNearArray(actualXAxis, req.XAxis, Ug11P2ReadSupport.VectorTolerance);
        }
        if (req.Mode == "offset")
        {
            double dist = Convert.ToDouble(def["distance_mm"], CultureInfo.InvariantCulture);
            double exprDist = Convert.ToDouble(def["native_expression_distance_mm"], CultureInfo.InvariantCulture);
            bool supportOk = String.IsNullOrWhiteSpace(req.SupportFaceId)
                ? (String.Equals(Convert.ToString(def["support_kind"], CultureInfo.InvariantCulture), "DATUM_PLANE", StringComparison.Ordinal) &&
                   DatumPlaneReferenceIdMatches(
                       Convert.ToString(def["support_datum_plane_id"], CultureInfo.InvariantCulture),
                       req.SupportDatumPlaneId, plan.DatumReferencePlane, plan.DatumReferenceFeature))
                : (String.Equals(Convert.ToString(def["support_kind"], CultureInfo.InvariantCulture), "FACE", StringComparison.Ordinal) &&
                   String.Equals(Convert.ToString(def["support_face_id"], CultureInfo.InvariantCulture), req.SupportFaceId, StringComparison.Ordinal) &&
                   (req.SupportFaceTag == null || String.Equals(Convert.ToString(def["support_face_tag"], CultureInfo.InvariantCulture), req.SupportFaceTag, StringComparison.Ordinal)));
            double[] originDeltaFromPrepRef = new double[] {
                datum.Origin.X - plan.DatumReferenceOrigin[0],
                datum.Origin.Y - plan.DatumReferenceOrigin[1],
                datum.Origin.Z - plan.DatumReferenceOrigin[2]
            };
            double signedDistFromPrepRef = Ug11P2ReadSupport.Dot3(originDeltaFromPrepRef, plan.DatumReferenceNormal);
            return supportOk &&
                BoolFlag(def, "parent_reference_matches") &&
                BoolFlag(def, "native_reference_geometry") &&
                BoolFlag(def, "normal_matches_reference") &&
                BoolFlag(def, "expression_matches_geometry") &&
                Ug11P2ReadSupport.NearlyEqualTol(dist, req.DistanceMm, Ug11P2ReadSupport.FrameToleranceMm) &&
                Ug11P2ReadSupport.NearlyEqualTol(exprDist, req.DistanceMm, Ug11P2ReadSupport.FrameToleranceMm) &&
                Ug11P2ReadSupport.NearlyEqualTol(signedDistFromPrepRef, req.DistanceMm, Ug11P2ReadSupport.FrameToleranceMm);
        }
        if (req.Mode == "angle")
        {
            double angleDeg = Convert.ToDouble(def["angle_deg"], CultureInfo.InvariantCulture);
            double requestedDeg = Convert.ToDouble(def["requested_angle_deg"], CultureInfo.InvariantCulture);
            bool supportOk = String.IsNullOrWhiteSpace(req.SupportFaceId)
                ? (String.Equals(Convert.ToString(def["support_kind"], CultureInfo.InvariantCulture), "DATUM_PLANE", StringComparison.Ordinal) &&
                   DatumPlaneReferenceIdMatches(
                       Convert.ToString(def["support_datum_plane_id"], CultureInfo.InvariantCulture),
                       req.SupportDatumPlaneId, plan.DatumReferencePlane, plan.DatumReferenceFeature))
                : (String.Equals(Convert.ToString(def["support_kind"], CultureInfo.InvariantCulture), "FACE", StringComparison.Ordinal) &&
                   String.Equals(Convert.ToString(def["support_face_id"], CultureInfo.InvariantCulture), req.SupportFaceId, StringComparison.Ordinal) &&
                   (req.SupportFaceTag == null || String.Equals(Convert.ToString(def["support_face_tag"], CultureInfo.InvariantCulture), req.SupportFaceTag, StringComparison.Ordinal)));
            double[] actualNormal = Ug11P2ReadSupport.ReadNumberArray(def["normal"], 3);
            string actualAxisId = def.ContainsKey("axis_line_id")
                ? Convert.ToString(def["axis_line_id"], CultureInfo.InvariantCulture) : null;
            string actualAxisTag = def.ContainsKey("axis_line_tag")
                ? Convert.ToString(def["axis_line_tag"], CultureInfo.InvariantCulture) : null;
            return supportOk &&
                LinearReferenceIdMatches(actualAxisId, actualAxisTag, req.AxisLineId, plan.DatumAxisRef) &&
                BoolFlag(def, "parent_reference_matches") &&
                BoolFlag(def, "native_reference_geometry") &&
                BoolFlag(def, "normal_matches_angle") &&
                BoolFlag(def, "axis_in_result_plane") &&
                BoolFlag(def, "expression_matches_geometry") &&
                Ug11P2ReadSupport.CircularAngleDifferenceDeg(angleDeg, req.AngleDeg) <= Ug11P2ReadSupport.AngleToleranceDeg &&
                Ug11P2ReadSupport.NearlyEqualTol(requestedDeg, req.AngleDeg, Ug11P2ReadSupport.AngleToleranceDeg) &&
                actualNormal != null &&
                Ug11P2ReadSupport.VectorNearArray(actualNormal, plan.DatumExpectedNormal, Ug11P2ReadSupport.VectorTolerance);
        }
        string actualLine1Id = def.ContainsKey("line1_id")
            ? Convert.ToString(def["line1_id"], CultureInfo.InvariantCulture) : null;
        string actualLine2Id = def.ContainsKey("line2_id")
            ? Convert.ToString(def["line2_id"], CultureInfo.InvariantCulture) : null;
        string actualLine1Tag = def.ContainsKey("line1_tag")
            ? Convert.ToString(def["line1_tag"], CultureInfo.InvariantCulture) : null;
        string actualLine2Tag = def.ContainsKey("line2_tag")
            ? Convert.ToString(def["line2_tag"], CultureInfo.InvariantCulture) : null;
        bool sameOrder = LinearReferenceIdMatches(actualLine1Id, actualLine1Tag, req.Line1Id, plan.DatumLine1Ref) &&
            LinearReferenceIdMatches(actualLine2Id, actualLine2Tag, req.Line2Id, plan.DatumLine2Ref);
        bool reverseOrder = !sameOrder &&
            LinearReferenceIdMatches(actualLine1Id, actualLine1Tag, req.Line2Id, plan.DatumLine2Ref) &&
            LinearReferenceIdMatches(actualLine2Id, actualLine2Tag, req.Line1Id, plan.DatumLine1Ref);
        double[] actualL1Start = def.ContainsKey("line1_start_mm") ? Ug11P2ReadSupport.ReadNumberArray(def["line1_start_mm"], 3) : null;
        double[] actualL1End = def.ContainsKey("line1_end_mm") ? Ug11P2ReadSupport.ReadNumberArray(def["line1_end_mm"], 3) : null;
        double[] actualL2Start = def.ContainsKey("line2_start_mm") ? Ug11P2ReadSupport.ReadNumberArray(def["line2_start_mm"], 3) : null;
        double[] actualL2End = def.ContainsKey("line2_end_mm") ? Ug11P2ReadSupport.ReadNumberArray(def["line2_end_mm"], 3) : null;
        bool endpointsMatch = (sameOrder || reverseOrder) &&
            actualL1Start != null && actualL1End != null && actualL2Start != null && actualL2End != null &&
            (sameOrder
                ? (LinearEndpointsMatchUnoriented(actualL1Start, actualL1End, plan.DatumLine1StartMm, plan.DatumLine1EndMm) &&
                   LinearEndpointsMatchUnoriented(actualL2Start, actualL2End, plan.DatumLine2StartMm, plan.DatumLine2EndMm))
                : (LinearEndpointsMatchUnoriented(actualL1Start, actualL1End, plan.DatumLine2StartMm, plan.DatumLine2EndMm) &&
                   LinearEndpointsMatchUnoriented(actualL2Start, actualL2End, plan.DatumLine1StartMm, plan.DatumLine1EndMm)));
        double[] twoLineNormal = Ug11P2ReadSupport.ReadNumberArray(def["normal"], 3);
        return (sameOrder || reverseOrder) &&
            endpointsMatch &&
            BoolFlag(def, "native_reference_geometry") &&
            BoolFlag(def, "parent_reference_matches") &&
            BoolFlag(def, "all_line_endpoints_on_native_plane") &&
            BoolFlag(def, "normal_matches_plane_unoriented") &&
            twoLineNormal != null &&
            Ug11P2ReadSupport.UnitVectorsNearUnoriented(twoLineNormal, plan.DatumTwoLineExpectedNormal, Ug11P2ReadSupport.DatumLineDirectionTolerance);
    }

    private static string FormatDatumPlaneReferenceId(DatumPlane datum, Feature feature)
    {
        return Ug11P2ReadSupport.FormatDatumPlaneReferenceId(datum, feature);
    }

    private static bool DatumPlaneReferenceIdMatches(string actualId, string requestedId, DatumPlane datum, Feature feature)
    {
        if (String.IsNullOrWhiteSpace(actualId)) return false;
        if (!Ug11P2ReadSupport.DatumPlaneReferenceIdMatches(datum, feature, actualId, null))
            return false;
        if (String.IsNullOrWhiteSpace(requestedId))
            return true;
        return Ug11P2ReadSupport.DatumPlaneReferenceIdMatches(datum, feature, requestedId, actualId);
    }

    private static bool LinearReferenceIdMatches(string actualId, string actualTag, string requestedId, Ug11LinearReference resolvedRef)
    {
        if (String.IsNullOrWhiteSpace(actualId)) return false;
        string expectedTag = (resolvedRef != null && resolvedRef.Object != null)
            ? ((uint)resolvedRef.Object.Tag).ToString(CultureInfo.InvariantCulture)
            : null;
        bool hasActualTag = !String.IsNullOrWhiteSpace(actualTag);
        if (expectedTag != null && hasActualTag &&
            !String.Equals(actualTag, expectedTag, StringComparison.Ordinal))
            return false;

        bool actualMatchesResolved = resolvedRef == null;
        if (resolvedRef != null)
        {
            if (!String.IsNullOrEmpty(resolvedRef.Id) && String.Equals(actualId, resolvedRef.Id, StringComparison.Ordinal))
                actualMatchesResolved = true;
            else if (resolvedRef.Object != null)
            {
                string jid = resolvedRef.Object.JournalIdentifier;
                if (!String.IsNullOrEmpty(jid) && String.Equals(actualId, jid, StringComparison.Ordinal))
                    actualMatchesResolved = true;
                else if (expectedTag != null && String.Equals(actualId, "tag:" + expectedTag, StringComparison.OrdinalIgnoreCase))
                    actualMatchesResolved = true;
            }
        }
        if (!actualMatchesResolved) return false;

        if (!String.IsNullOrWhiteSpace(requestedId))
        {
            if (requestedId.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
            {
                string requestedTag = requestedId.Substring(4).Trim();
                if (String.IsNullOrEmpty(requestedTag) || !hasActualTag ||
                    !String.Equals(actualTag, requestedTag, StringComparison.Ordinal))
                    return false;
                if (expectedTag != null && !String.Equals(expectedTag, requestedTag, StringComparison.Ordinal))
                    return false;
                return true;
            }
            if (!String.Equals(actualId, requestedId, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool LinearEndpointsMatchUnoriented(double[] actualStart, double[] actualEnd,
        double[] expectedStart, double[] expectedEnd)
    {
        if (actualStart == null || actualEnd == null || expectedStart == null || expectedEnd == null)
            return false;
        return (Ug11P2ReadSupport.PointNearArray(ToPoint(actualStart), expectedStart, Ug11P2ReadSupport.DatumLinePlaneToleranceMm) &&
                Ug11P2ReadSupport.PointNearArray(ToPoint(actualEnd), expectedEnd, Ug11P2ReadSupport.DatumLinePlaneToleranceMm)) ||
               (Ug11P2ReadSupport.PointNearArray(ToPoint(actualStart), expectedEnd, Ug11P2ReadSupport.DatumLinePlaneToleranceMm) &&
                Ug11P2ReadSupport.PointNearArray(ToPoint(actualEnd), expectedStart, Ug11P2ReadSupport.DatumLinePlaneToleranceMm));
    }

    private static bool BoolFlag(Dictionary<string, object> record, string key)
    {
        object val;
        return record != null && record.TryGetValue(key, out val) && val is bool && (bool)val;
    }

    private static bool IsProfileAnalysisSuccessful(Dictionary<string, object> report)
    {
        object raw;
        if (report == null || !report.TryGetValue("status", out raw) || raw == null) return false;
        string status = Convert.ToString(raw, CultureInfo.InvariantCulture);
        if (status != "EMPTY" && status != "REFERENCE_ONLY" && status != "OPEN_GEOMETRY" && status != "VALID_CLOSED_PROFILES") return false;
        if (status == "EMPTY" || status == "REFERENCE_ONLY") return true;
        object intersections;
        if (!report.TryGetValue("native_intersection_check", out intersections) || intersections == null) return false;
        string intersectionStatus = Convert.ToString(intersections, CultureInfo.InvariantCulture);
        if (intersectionStatus != "VERIFIED" && intersectionStatus != "NOT_REQUIRED") return false;
        object splineChecks;
        if (!report.TryGetValue("spline_self_intersection_check", out splineChecks) || splineChecks == null) return false;
        string splineStatus = Convert.ToString(splineChecks, CultureInfo.InvariantCulture);
        if (splineStatus != "VERIFIED" && splineStatus != "NOT_APPLICABLE") return false;
        return true;
    }

    private static bool ProfileSummaryMatches(Dictionary<string, object> expected, Dictionary<string, object> actual)
    {
        if (expected == null || actual == null) return false;
        string[] stringFields = new string[] {
            "status", "native_intersection_check", "spline_self_intersection_check"
        };
        foreach (string field in stringFields)
        {
            object left, right;
            if (!expected.TryGetValue(field, out left) || !actual.TryGetValue(field, out right) ||
                !String.Equals(Convert.ToString(left, CultureInfo.InvariantCulture),
                    Convert.ToString(right, CultureInfo.InvariantCulture), StringComparison.Ordinal))
                return false;
        }
        string[] countFields = new string[] {
            "curve_count", "open_chain_count", "closed_loop_count",
            "outer_loop_count", "inner_loop_count", "section_loop_count"
        };
        foreach (string field in countFields)
        {
            object left, right;
            int leftCount, rightCount;
            if (!expected.TryGetValue(field, out left) || !actual.TryGetValue(field, out right) ||
                !Int32.TryParse(Convert.ToString(left, CultureInfo.InvariantCulture), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out leftCount) ||
                !Int32.TryParse(Convert.ToString(right, CultureInfo.InvariantCulture), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out rightCount) || leftCount != rightCount)
                return false;
        }
        return true;
    }

    private static bool IsSketchStatusAcceptable(Ug11FeaturePlan plan, Sketch.Status status, int dof, int constraintCount)
    {
        if (plan.SketchRequest.ConstraintMode == "geometry_only")
            return constraintCount == 0 && (status == Sketch.Status.UnderConstrained || status == Sketch.Status.WellConstrained);
        bool hasV2Curves = false;
        foreach (M3SketchGeometryRequest geom in plan.SketchRequest.Geometries)
        {
            if (geom.IsReference || (geom.Type != "line" && geom.Type != "rectangle" && geom.Type != "circle"))
            {
                hasV2Curves = true;
                break;
            }
        }
        if (hasV2Curves)
            return status == Sketch.Status.UnderConstrained || status == Sketch.Status.WellConstrained;
        return status == Sketch.Status.WellConstrained && dof == 0;
    }

    private static void VerifySketchSupportOnDetail(Ug11FeaturePlan plan, Dictionary<string, object> sketchDetail)
    {
        if (plan.SupportKind == "PRINCIPAL_PLANE" || plan.SupportKind == "WORLD_FRAME")
            return;
        object rawAssoc;
        Dictionary<string, object> assoc = sketchDetail.TryGetValue("support_association", out rawAssoc)
            ? rawAssoc as Dictionary<string, object> : null;
        if (assoc == null || !BoolFlag(assoc, "native"))
            throw new M2ModelException(plan.SupportKind == "FACE_SELECTOR" ? "M4_FACE_ASSOCIATION_INVALID" : "M3_SUPPORT_ASSOCIATION_INVALID",
                "sketch native support association did not verify");
        string actualKind = assoc.ContainsKey("support_kind") ? Convert.ToString(assoc["support_kind"], CultureInfo.InvariantCulture) : null;
        if (!String.Equals(actualKind, plan.SupportKind, StringComparison.Ordinal))
            throw new M2ModelException("M3_SUPPORT_ASSOCIATION_INVALID", "sketch support_kind mismatch");

        if (plan.SupportKind == "FACE_SELECTOR")
        {
            if (!BoolFlag(assoc, "selector_unique") || !BoolFlag(assoc, "current_face_matches") || !BoolFlag(assoc, "in_face_domain"))
                throw new M2ModelException("M4_FACE_ASSOCIATION_INVALID", "selector face association or domain check failed");
        }
        else if (plan.SupportKind == "FACE")
        {
            if (!String.Equals(Convert.ToString(assoc["support_face_id"], CultureInfo.InvariantCulture), plan.SupportObjectId, StringComparison.Ordinal))
                throw new M2ModelException("M3_SUPPORT_ASSOCIATION_INVALID", "sketch support_face_id mismatch");
            if (plan.SketchRequest.SupportFaceTag != null &&
                !String.Equals(Convert.ToString(assoc["support_face_tag"], CultureInfo.InvariantCulture), plan.SketchRequest.SupportFaceTag, StringComparison.Ordinal))
                throw new M2ModelException("M3_SUPPORT_ASSOCIATION_INVALID", "sketch support_face_tag mismatch");
        }
        else if (plan.SupportKind == "DATUM_PLANE")
        {
            string actualDatumId = assoc.ContainsKey("datum_plane_id")
                ? Convert.ToString(assoc["datum_plane_id"], CultureInfo.InvariantCulture) : null;
            bool idMatches = DatumPlaneReferenceIdMatches(actualDatumId, plan.SupportObjectId,
                plan.SupportDatumPlane, plan.SupportDatumFeature) ||
                (plan.SketchRequest != null && DatumPlaneReferenceIdMatches(actualDatumId,
                    plan.SketchRequest.SupportDatumPlaneId, plan.SupportDatumPlane, plan.SupportDatumFeature));
            if (!idMatches || !BoolFlag(assoc, "native_feature_parent"))
                throw new M2ModelException("M3_SUPPORT_ASSOCIATION_INVALID", "sketch datum_plane_id or parent association mismatch");
        }
    }

    private static bool CreatedSketchGeometryMatches(Ug11FeaturePlan plan, Sketch sketch, out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        Point3d origin = sketch.Origin;
        Matrix3x3 axes = sketch.Orientation.Element;
        double[] actualX = new double[] { axes.Xx, axes.Xy, axes.Xz };
        double[] actualY = new double[] { axes.Yx, axes.Yy, axes.Yz };
        double[] actualN = new double[] { axes.Zx, axes.Zy, axes.Zz };
        bool frameOk = Ug11P2ReadSupport.PointNearArray(origin, plan.SupportFrameOrigin, Ug11P2ReadSupport.FrameToleranceMm) &&
            Ug11P2ReadSupport.VectorNearArray(actualX, plan.SupportFrameX, Ug11P2ReadSupport.VectorTolerance) &&
            Ug11P2ReadSupport.VectorNearArray(actualY, plan.SupportFrameY, Ug11P2ReadSupport.VectorTolerance) &&
            Ug11P2ReadSupport.VectorNearArray(actualN, plan.SupportFrameNormal, Ug11P2ReadSupport.VectorTolerance);
        evidence["frame_matches"] = frameOk;
        if (!frameOk) return false;

        NXObject[] allGeom = sketch.GetAllGeometry();
        if (allGeom == null) return false;
        HashSet<Tag> sketchCurveTags = new HashSet<Tag>();
        int sketchCurveCount = 0;
        foreach (NXObject obj in allGeom)
        {
            Curve c = obj as Curve;
            if (c != null)
            {
                sketchCurveTags.Add(c.Tag);
                sketchCurveCount++;
            }
        }
        int expectedCurveCount = 0;
        List<object> primitiveRecords = new List<object>();
        foreach (Ug11PrimitiveState prim in plan.Primitives)
        {
            if (prim.Curves == null) return false;
            expectedCurveCount += prim.Curves.Length;
            List<string> curveIds = new List<string>();
            for (int i = 0; i < prim.Curves.Length; i++)
            {
                Curve curve = prim.Curves[i];
                if (curve == null || !sketchCurveTags.Contains(curve.Tag)) return false;
                curveIds.Add(Ug11P2ReadSupport.RequiredJournalId(curve, "sketch curve"));
                if (!PrimitiveCurveMatches(origin, actualX, actualY, prim, i, curve))
                    return false;
            }
            primitiveRecords.Add(new Dictionary<string, object>(StringComparer.Ordinal) {
                { "id", prim.RequestId },
                { "type", prim.Type },
                { "curve_ids", Ug11P2ReadSupport.ObjectStrings(curveIds) }
            });
        }
        evidence["primitives"] = primitiveRecords;
        evidence["expected_curve_count"] = expectedCurveCount;
        evidence["actual_curve_count"] = sketchCurveCount;
        return sketchCurveCount == expectedCurveCount;
    }

    private static bool PrimitiveCurveMatches(Point3d origin, double[] xAxis, double[] yAxis,
        Ug11PrimitiveState prim, int curveIndex, Curve curve)
    {
        if (prim.Type == "line" || prim.Type == "rectangle")
        {
            Line line = curve as Line;
            if (line == null) return false;
            double[] expected = prim.LocalEndpointPairs[curveIndex];
            Point3d pStart = LocalToWorld(origin, xAxis, yAxis, expected[0], expected[1]);
            Point3d pEnd = LocalToWorld(origin, xAxis, yAxis, expected[2], expected[3]);
            return (Ug11P2ReadSupport.PointNearlyEqual(line.StartPoint, pStart) && Ug11P2ReadSupport.PointNearlyEqual(line.EndPoint, pEnd)) ||
                (Ug11P2ReadSupport.PointNearlyEqual(line.StartPoint, pEnd) && Ug11P2ReadSupport.PointNearlyEqual(line.EndPoint, pStart));
        }
        if (prim.Type == "circle")
        {
            Arc arc = curve as Arc;
            if (arc == null) return false;
            Point3d expectedCenter = LocalToWorld(origin, xAxis, yAxis, prim.CenterMm[0], prim.CenterMm[1]);
            return Ug11P2ReadSupport.PointNearlyEqual(arc.CenterPoint, expectedCenter) &&
                Ug11P2ReadSupport.NearlyEqualTol(arc.Radius * 2.0, prim.DiameterMm, 1e-4) &&
                Ug11P2ReadSupport.NearlyEqualTol(Math.Abs(arc.EndAngle - arc.StartAngle), 2.0 * Math.PI, 1e-5);
        }
        if (prim.Type == "arc")
        {
            Arc arc = curve as Arc;
            if (arc == null) return false;
            Point3d expectedCenter = LocalToWorld(origin, xAxis, yAxis, prim.CenterMm[0], prim.CenterMm[1]);
            double[] ends = prim.LocalEndpointPairs[0];
            double[] limits = Ug11P2ReadSupport.NativeCurveParameterLimits(arc);
            Point3d actualStart = Ug11P2ReadSupport.NativeCurvePoint(arc, limits[0]);
            Point3d actualEnd = Ug11P2ReadSupport.NativeCurvePoint(arc, limits[1]);
            Point3d reqStart = LocalToWorld(origin, xAxis, yAxis, ends[0], ends[1]);
            Point3d reqEnd = LocalToWorld(origin, xAxis, yAxis, ends[2], ends[3]);
            double midAngle = (prim.StartAngleDeg + prim.SweepDeg * 0.5) * Math.PI / 180.0;
            Point3d reqMid = LocalToWorld(origin, xAxis, yAxis,
                prim.CenterMm[0] + prim.RadiusMm * Math.Cos(midAngle),
                prim.CenterMm[1] + prim.RadiusMm * Math.Sin(midAngle));
            Point3d actualMid = Ug11P2ReadSupport.NativeCurvePoint(arc, 0.5 * (limits[0] + limits[1]));
            return Ug11P2ReadSupport.PointNearlyEqual(arc.CenterPoint, expectedCenter) &&
                Ug11P2ReadSupport.NearlyEqualTol(arc.Radius, prim.RadiusMm, 1e-4) &&
                Ug11P2ReadSupport.PointNearlyEqual(actualMid, reqMid) &&
                ((Ug11P2ReadSupport.PointNearlyEqual(actualStart, reqStart) && Ug11P2ReadSupport.PointNearlyEqual(actualEnd, reqEnd)) ||
                 (Ug11P2ReadSupport.PointNearlyEqual(actualStart, reqEnd) && Ug11P2ReadSupport.PointNearlyEqual(actualEnd, reqStart)));
        }
        if (prim.Type == "ellipse" || prim.Type == "elliptical_arc")
        {
            Ellipse ellipse = curve as Ellipse;
            if (ellipse == null) return false;
            double major, minor, nativePolarStart, nativePolarEnd, rotation;
            Point3d center;
            ellipse.GetParameters(out major, out minor, out nativePolarStart, out nativePolarEnd, out rotation, out center);
            Point3d frameCenter;
            Vector3d exAxis, eyAxis;
            ellipse.GetOrientation(out frameCenter, out exAxis, out eyAxis);
            Point3d expectedCenter = LocalToWorld(origin, xAxis, yAxis, prim.CenterMm[0], prim.CenterMm[1]);
            if (!Ug11P2ReadSupport.PointNearlyEqual(center, expectedCenter) ||
                !Ug11P2ReadSupport.NearlyEqualTol(major, prim.MajorRadiusMm, 1e-4) ||
                !Ug11P2ReadSupport.NearlyEqualTol(minor, prim.MinorRadiusMm, 1e-4))
                return false;
            Vector3d actualMajorVec = Ug11P2ReadSupport.RotateInPlane(exAxis, eyAxis, rotation);
            double[] actualMajor = new double[] { actualMajorVec.X, actualMajorVec.Y, actualMajorVec.Z };
            double rotRad = prim.RotationDeg * Math.PI / 180.0;
            double cosRot = Math.Cos(rotRad);
            double sinRot = Math.Sin(rotRad);
            double[] expectedMajor = new double[] {
                xAxis[0] * cosRot + yAxis[0] * sinRot,
                xAxis[1] * cosRot + yAxis[1] * sinRot,
                xAxis[2] * cosRot + yAxis[2] * sinRot
            };
            if (!Ug11P2ReadSupport.UnitVectorsNearUnoriented(actualMajor, expectedMajor, Ug11P2ReadSupport.VectorTolerance))
                return false;
            double[] limits = Ug11P2ReadSupport.NativeCurveParameterLimits(ellipse);
            double actualSpan = Math.Abs(limits[1] - limits[0]);
            double expectedStartRad = prim.Type == "ellipse" ? 0.0 : prim.StartAngleDeg * Math.PI / 180.0;
            double expectedSweepRad = prim.Type == "ellipse" ? 2.0 * Math.PI : prim.SweepDeg * Math.PI / 180.0;
            if (!Ug11P2ReadSupport.NearlyEqualTol(actualSpan, Math.Abs(expectedSweepRad), 1e-5))
                return false;
            double midParam = expectedStartRad + expectedSweepRad * 0.5;
            double mx = prim.MajorRadiusMm * Math.Cos(midParam);
            double my = prim.MinorRadiusMm * Math.Sin(midParam);
            Point3d expectedMid = LocalToWorld(origin, xAxis, yAxis,
                prim.CenterMm[0] + mx * cosRot - my * sinRot,
                prim.CenterMm[1] + mx * sinRot + my * cosRot);
            Point3d actualMid = Ug11P2ReadSupport.NativeCurvePoint(ellipse, 0.5 * (limits[0] + limits[1]));
            if (!Ug11P2ReadSupport.PointNearlyEqual(actualMid, expectedMid))
                return false;
            if (prim.Type == "ellipse")
                return true;
            double[] ends = prim.LocalEndpointPairs[0];
            Point3d actualStart = Ug11P2ReadSupport.NativeCurvePoint(ellipse, limits[0]);
            Point3d actualEnd = Ug11P2ReadSupport.NativeCurvePoint(ellipse, limits[1]);
            Point3d reqStart = LocalToWorld(origin, xAxis, yAxis, ends[0], ends[1]);
            Point3d reqEnd = LocalToWorld(origin, xAxis, yAxis, ends[2], ends[3]);
            return (Ug11P2ReadSupport.PointNearlyEqual(actualStart, reqStart) && Ug11P2ReadSupport.PointNearlyEqual(actualEnd, reqEnd)) ||
                (Ug11P2ReadSupport.PointNearlyEqual(actualStart, reqEnd) && Ug11P2ReadSupport.PointNearlyEqual(actualEnd, reqStart));
        }
        if (prim.Type == "spline")
        {
            Spline spline = curve as Spline;
            if (spline == null) return false;
            int degree, periodic, count;
            UFCurve.PtSlopeCrvatr[] actualPoints;
            double[] parameters;
            try
            {
                UFSession.GetUFSession().Curve.AskSplineThruPts(spline.Tag,
                    out degree, out periodic, out count, out actualPoints, out parameters);
            }
            catch
            {
                return false;
            }
            double[][] requested = prim.InterpolationPointsMm;
            if (degree != 3 || periodic != 0 || requested == null || actualPoints == null || parameters == null ||
                count != requested.Length || actualPoints.Length != requested.Length || parameters.Length != requested.Length)
                return false;
            if (!Ug11P2ReadSupport.NativeSplineConditionsAreUnconstrained(actualPoints))
                return false;
            for (int i = 0; i < requested.Length; i++)
            {
                Point3d expectedPt = LocalToWorld(origin, xAxis, yAxis, requested[i][0], requested[i][1]);
                Point3d fitPt = new Point3d(actualPoints[i].point[0], actualPoints[i].point[1], actualPoints[i].point[2]);
                if (!Ug11P2ReadSupport.PointNearlyEqual(fitPt, expectedPt))
                    return false;
                double[] evaluated = new double[3];
                UFSession.GetUFSession().Curve.EvaluateCurve(spline.Tag, parameters[i], 0, evaluated);
                Point3d evalPt = new Point3d(evaluated[0], evaluated[1], evaluated[2]);
                if (!Ug11P2ReadSupport.PointNearlyEqual(evalPt, expectedPt))
                    return false;
            }
            Dictionary<string, object> currentDef = Ug11P2ReadSupport.SplineDefinitionRecord(spline);
            return prim.SplineDefinition != null &&
                String.Equals(M2Json.CanonicalText(prim.SplineDefinition), M2Json.CanonicalText(currentDef), StringComparison.Ordinal);
        }
        return false;
    }

    private static bool CreatedDimensionsStillMatch(List<Ug11PrimitiveState> primitives, out List<object> actualDrivingDimensions)
    {
        actualDrivingDimensions = new List<object>();
        if (primitives == null) return true;
        HashSet<string> seenIds = new HashSet<string>(StringComparer.Ordinal);
        bool allMatch = true;
        foreach (Ug11PrimitiveState prim in primitives)
        {
            if (prim.Dimensions == null) continue;
            foreach (Ug11DimensionRecord dimRec in prim.Dimensions)
            {
                if (dimRec == null || dimRec.Dimension == null || String.IsNullOrEmpty(dimRec.ConstraintId))
                {
                    allMatch = false;
                    continue;
                }
                SketchDimensionalConstraint dim = dimRec.Dimension;
                Expression expr = null;
                string liveCid = null;
                string liveType = null;
                string liveState = null;
                bool isDriving = false;
                string liveExprName = null;
                string liveExprRhs = null;
                string liveUnit = null;
                double liveVal = Double.NaN;
                List<string> liveRefs = new List<string>();
                try
                {
                    liveCid = Ug11P2ReadSupport.RequiredJournalId(dim, "driving dimension");
                    liveType = dim.ConstraintType.ToString();
                    liveState = dim.DimensionState.ToString();
                    isDriving = dim.DimensionState == SketchDimensionalConstraint.DimensionStateType.Driving;
                    expr = dim.AssociatedExpression;
                    if (expr != null)
                    {
                        liveExprName = expr.Name;
                        liveExprRhs = expr.RightHandSide;
                        liveUnit = expr.Units == null ? null : expr.Units.Abbreviation;
                        liveVal = expr.Value;
                    }
                    Sketch.DimensionGeometry[] operands = dim.GetDimensionGeometry();
                    if (operands == null)
                    {
                        allMatch = false;
                    }
                    else
                    {
                        foreach (Sketch.DimensionGeometry op in operands)
                            liveRefs.Add(Ug11P2ReadSupport.DimensionReference(op));
                        liveRefs.Sort(StringComparer.Ordinal);
                    }
                }
                catch
                {
                    allMatch = false;
                }

                actualDrivingDimensions.Add(new Dictionary<string, object>(StringComparer.Ordinal) {
                    { "primitive_id", prim.RequestId },
                    { "geometry_id", prim.RequestId },
                    { "primitive_type", prim.Type },
                    { "role", dimRec.Role },
                    { "constraint_id", liveCid },
                    { "constraint_type", liveType },
                    { "dimension_state", liveState },
                    { "is_driving", isDriving },
                    { "expression_name", liveExprName },
                    { "expression_rhs", liveExprRhs },
                    { "unit", liveUnit },
                    { "value", Ug11P2ReadSupport.IsFinite(liveVal) ? (object)Ug11P2ReadSupport.CleanZero(liveVal) : null },
                    { "value_mm", Ug11P2ReadSupport.IsFinite(liveVal) ? (object)Ug11P2ReadSupport.CleanZero(liveVal) : null },
                    { "geometry_refs", Ug11P2ReadSupport.ObjectStrings(liveRefs) }
                });

                if (expr == null || !isDriving ||
                    String.IsNullOrEmpty(liveCid) || !seenIds.Add(liveCid) ||
                    !String.Equals(liveCid, dimRec.ConstraintId, StringComparison.Ordinal) ||
                    !String.Equals(liveType, dimRec.ConstraintType, StringComparison.Ordinal) ||
                    !String.Equals(liveExprName, dimRec.ExpressionName, StringComparison.Ordinal) ||
                    !String.Equals(liveExprRhs, dimRec.ExpressionRhs, StringComparison.Ordinal) ||
                    !String.Equals(liveUnit, dimRec.UnitSymbol, StringComparison.Ordinal) ||
                    !Ug11P2ReadSupport.NearlyEqual(liveVal, dimRec.ExpectedValueMm) ||
                    !Ug11P2ReadSupport.StringListsEqual(liveRefs, dimRec.GeometryRefs))
                {
                    allMatch = false;
                }
            }
        }
        return allMatch;
    }

    private static void RecordCreatedDimensions(Ug11PrimitiveState prim, SketchDimensionalConstraint[] dims,
        string[] roles, string prefix, HashSet<string> seenExprNames, HashSet<Tag> seenExprTags)
    {
        if (dims == null)
            throw new M2ModelException("M3_DIMENSION_FAILED", "NX returned no Driving dimension list");
        if (roles != null && roles.Length != dims.Length)
            throw new M2ModelException("M3_DIMENSION_FAILED", "NX driving dimension role count did not match created dimensions");
        HashSet<string> names = seenExprNames ?? new HashSet<string>(StringComparer.Ordinal);
        HashSet<Tag> tags = seenExprTags ?? new HashSet<Tag>();
        bool enforcePrefix = !String.IsNullOrEmpty(prefix);
        string marker = enforcePrefix ? prefix + "_" : null;
        for (int i = 0; i < dims.Length; i++)
        {
            SketchDimensionalConstraint dim = dims[i];
            if (dim == null || dim.AssociatedExpression == null ||
                dim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Driving)
                throw new M2ModelException("M3_DIMENSION_FAILED", "NX returned a sketch dimension that is not Driving");
            Expression expr = dim.AssociatedExpression;
            string exprName = expr.Name ?? String.Empty;
            if (String.IsNullOrWhiteSpace(exprName))
                throw new M2ModelException("M3_DIMENSION_FAILED", "NX Driving dimension expression name is empty");
            if (expr.Tag == Tag.Null || !names.Add(exprName) || !tags.Add(expr.Tag))
                throw new M2ModelException("M3_DIMENSION_FAILED", "NX Driving dimension expressions must have distinct non-empty names and tags");
            if (enforcePrefix && !exprName.StartsWith(marker, StringComparison.Ordinal))
                throw new M2ModelException("M3_DIMENSION_FAILED", "NX Driving expression name did not match its M3 primitive");
            string role = (roles != null && !String.IsNullOrEmpty(roles[i]))
                ? roles[i]
                : (enforcePrefix ? exprName.Substring(marker.Length) : "dimension");
            double expectedVal = expr.Value;
            Ug11P2ReadSupport.EnsureFinite(expectedVal, "M3 dimension value");
            prim.Dimensions.Add(new Ug11DimensionRecord
            {
                Dimension = dim,
                ConstraintType = dim.ConstraintType.ToString(),
                Role = role,
                ExpressionName = exprName,
                ExpressionRhs = expr.RightHandSide,
                ExpectedValueMm = expectedVal,
                UnitSymbol = expr.Units == null ? null : expr.Units.Abbreviation
            });
        }
    }

    private static List<object> FinalizeAndReadCreatedDimensions(List<Ug11PrimitiveState> primitives, List<string> finalConstraintIds)
    {
        List<object> list = new List<object>();
        if (primitives == null) return list;
        HashSet<string> knownIds = new HashSet<string>(finalConstraintIds ?? new List<string>(), StringComparer.Ordinal);
        HashSet<string> seenDrivingIds = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> seenExprNames = new HashSet<string>(StringComparer.Ordinal);
        HashSet<Tag> seenExprTags = new HashSet<Tag>();
        foreach (Ug11PrimitiveState prim in primitives)
        {
            if (prim.Dimensions == null) continue;
            foreach (Ug11DimensionRecord d in prim.Dimensions)
            {
                SketchDimensionalConstraint dim = d == null ? null : d.Dimension;
                if (dim == null || dim.AssociatedExpression == null ||
                    dim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Driving)
                    throw new M2ModelException("M3_DIMENSION_FAILED", "created sketch dimension lost Driving state after deactivate");
                Expression expr = dim.AssociatedExpression;
                string exprName = expr.Name ?? String.Empty;
                if (String.IsNullOrWhiteSpace(exprName) || expr.Tag == Tag.Null ||
                    !seenExprNames.Add(exprName) || !seenExprTags.Add(expr.Tag))
                    throw new M2ModelException("M3_DIMENSION_FAILED",
                        "created sketch dimension expression is missing, unnamed, or duplicated after deactivate");
                string cid = Ug11P2ReadSupport.RequiredJournalId(dim, "driving dimension");
                if (!seenDrivingIds.Add(cid) || !knownIds.Contains(cid))
                    throw new M2ModelException("M3_SKETCH_READBACK_FAILED",
                        "driving dimension constraint_id is duplicate or absent from deactivated sketch constraints: " + cid);
                Sketch.DimensionGeometry[] operands = dim.GetDimensionGeometry();
                if (operands == null)
                    throw new M2ModelException("MODEL_READ_FAILED", "M3 dimension geometry returned null");
                List<string> refs = new List<string>(operands.Length);
                foreach (Sketch.DimensionGeometry op in operands)
                    refs.Add(Ug11P2ReadSupport.DimensionReference(op));
                refs.Sort(StringComparer.Ordinal);
                double liveVal = expr.Value;
                if (!Ug11P2ReadSupport.NearlyEqual(liveVal, d.ExpectedValueMm))
                    throw new M2ModelException("M3_SKETCH_READBACK_FAILED",
                        "driving dimension expression value changed unexpectedly after sketch solve");

                d.ConstraintId = cid;
                d.ConstraintType = dim.ConstraintType.ToString();
                d.ExpressionName = exprName;
                d.ExpressionRhs = expr.RightHandSide;
                d.UnitSymbol = expr.Units == null ? null : expr.Units.Abbreviation;
                d.GeometryRefs = refs;

                list.Add(new Dictionary<string, object>(StringComparer.Ordinal) {
                    { "primitive_id", prim.RequestId },
                    { "geometry_id", prim.RequestId },
                    { "primitive_type", prim.Type },
                    { "role", d.Role },
                    { "constraint_id", d.ConstraintId },
                    { "constraint_type", d.ConstraintType },
                    { "dimension_state", dim.DimensionState.ToString() },
                    { "is_driving", true },
                    { "expression_name", d.ExpressionName },
                    { "expression_rhs", d.ExpressionRhs },
                    { "unit", d.UnitSymbol },
                    { "value", Ug11P2ReadSupport.CleanZero(liveVal) },
                    { "value_mm", Ug11P2ReadSupport.CleanZero(liveVal) },
                    { "geometry_refs", Ug11P2ReadSupport.ObjectStrings(d.GeometryRefs) }
                });
            }
        }
        return list;
    }

    private static void ValidateSketchGeometries(List<M3SketchGeometryRequest> geometries)
    {
        HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (M3SketchGeometryRequest geometry in geometries)
        {
            if (geometry == null || String.IsNullOrEmpty(geometry.Id) || !ids.Add(geometry.Id))
                throw new M2ModelException("INVALID_REQUEST", "geometry records require unique non-empty ids");
            if (geometry.Type == "line")
            {
                if (geometry.StartMm == null || geometry.EndMm == null || geometry.StartMm.Length != 2 || geometry.EndMm.Length != 2)
                    throw new M2ModelException("INVALID_REQUEST", "line geometry requires 2D start_mm and end_mm");
                Ug11P2ReadSupport.EnsureFinite(geometry.StartMm[0], "line coordinate");
                Ug11P2ReadSupport.EnsureFinite(geometry.StartMm[1], "line coordinate");
                Ug11P2ReadSupport.EnsureFinite(geometry.EndMm[0], "line coordinate");
                Ug11P2ReadSupport.EnsureFinite(geometry.EndMm[1], "line coordinate");
                double dx = geometry.EndMm[0] - geometry.StartMm[0];
                double dy = geometry.EndMm[1] - geometry.StartMm[1];
                if (Math.Abs(dx) <= 1e-9 && Math.Abs(dy) <= 1e-9)
                    throw new M2ModelException("INVALID_REQUEST", "line start_mm and end_mm must differ");
            }
            else if (geometry.Type == "rectangle")
            {
                if (geometry.CornerMm == null || geometry.CornerMm.Length != 2 || geometry.WidthMm <= 0.0 || geometry.HeightMm <= 0.0)
                    throw new M2ModelException("INVALID_REQUEST", "rectangle requires a 2D corner and positive width_mm/height_mm");
                Ug11P2ReadSupport.EnsureFinite(geometry.CornerMm[0], "rectangle corner x");
                Ug11P2ReadSupport.EnsureFinite(geometry.CornerMm[1], "rectangle corner y");
                Ug11P2ReadSupport.EnsureFinite(geometry.WidthMm, "rectangle width");
                Ug11P2ReadSupport.EnsureFinite(geometry.HeightMm, "rectangle height");
            }
            else if (geometry.Type == "circle")
            {
                if (geometry.CenterMm == null || geometry.CenterMm.Length != 2 || geometry.DiameterMm <= 0.0)
                    throw new M2ModelException("INVALID_REQUEST", "circle requires a 2D center and positive diameter_mm");
                Ug11P2ReadSupport.EnsureFinite(geometry.CenterMm[0], "circle center x");
                Ug11P2ReadSupport.EnsureFinite(geometry.CenterMm[1], "circle center y");
                Ug11P2ReadSupport.EnsureFinite(geometry.DiameterMm, "circle diameter");
            }
            else if (geometry.Type == "arc")
            {
                if (geometry.CenterMm == null || geometry.CenterMm.Length != 2 || geometry.RadiusMm <= 0.0 ||
                    geometry.StartAngleDeg < 0.0 || geometry.StartAngleDeg >= 360.0 ||
                    Math.Abs(geometry.SweepDeg) <= 1e-9 || Math.Abs(geometry.SweepDeg) >= 360.0)
                    throw new M2ModelException("INVALID_REQUEST", "arc requires center_mm, positive radius_mm, start_angle_deg in [0,360), and nonzero sweep in (-360,360)");
                Ug11P2ReadSupport.EnsureFinite(geometry.CenterMm[0], "arc center x");
                Ug11P2ReadSupport.EnsureFinite(geometry.CenterMm[1], "arc center y");
                Ug11P2ReadSupport.EnsureFinite(geometry.RadiusMm, "arc radius");
                Ug11P2ReadSupport.EnsureFinite(geometry.StartAngleDeg, "arc start angle");
                Ug11P2ReadSupport.EnsureFinite(geometry.SweepDeg, "arc sweep");
            }
            else if (geometry.Type == "ellipse" || geometry.Type == "elliptical_arc")
            {
                if (geometry.CenterMm == null || geometry.CenterMm.Length != 2 || geometry.MajorRadiusMm <= 0.0 ||
                    geometry.MinorRadiusMm <= 0.0 || geometry.MajorRadiusMm < geometry.MinorRadiusMm ||
                    geometry.RotationDeg < 0.0 || geometry.RotationDeg >= 360.0 ||
                    (geometry.Type == "elliptical_arc" && (geometry.StartAngleDeg < 0.0 || geometry.StartAngleDeg >= 360.0 ||
                        Math.Abs(geometry.SweepDeg) <= 1e-9 || Math.Abs(geometry.SweepDeg) >= 360.0)))
                    throw new M2ModelException("INVALID_REQUEST", geometry.Type + " requires valid center/radii/orientation and nondegenerate arc angles");
                Ug11P2ReadSupport.EnsureFinite(geometry.CenterMm[0], geometry.Type + " center x");
                Ug11P2ReadSupport.EnsureFinite(geometry.CenterMm[1], geometry.Type + " center y");
                Ug11P2ReadSupport.EnsureFinite(geometry.MajorRadiusMm, geometry.Type + " major radius");
                Ug11P2ReadSupport.EnsureFinite(geometry.MinorRadiusMm, geometry.Type + " minor radius");
                Ug11P2ReadSupport.EnsureFinite(geometry.RotationDeg, geometry.Type + " rotation");
                if (geometry.Type == "elliptical_arc")
                {
                    Ug11P2ReadSupport.EnsureFinite(geometry.StartAngleDeg, "elliptical arc start angle");
                    Ug11P2ReadSupport.EnsureFinite(geometry.SweepDeg, "elliptical arc sweep");
                }
            }
            else if (geometry.Type == "spline")
            {
                if (geometry.Degree != 3 || geometry.EndpointCondition != "unconstrained" ||
                    geometry.InterpolationPointsMm == null || geometry.InterpolationPointsMm.Length < 4 ||
                    geometry.InterpolationPointsMm.Length > 256)
                    throw new M2ModelException("INVALID_REQUEST", "spline requires degree 3, unconstrained endpoints, and 4 through 256 interpolation points");
                for (int i = 0; i < geometry.InterpolationPointsMm.Length; i++)
                {
                    double[] pt = geometry.InterpolationPointsMm[i];
                    if (pt == null || pt.Length != 2)
                        throw new M2ModelException("INVALID_REQUEST", "spline interpolation points require two coordinates");
                    Ug11P2ReadSupport.EnsureFinite(pt[0], "spline x");
                    Ug11P2ReadSupport.EnsureFinite(pt[1], "spline y");
                    if (i > 0)
                    {
                        double dx = pt[0] - geometry.InterpolationPointsMm[i - 1][0];
                        double dy = pt[1] - geometry.InterpolationPointsMm[i - 1][1];
                        if (Math.Sqrt(dx * dx + dy * dy) <= 1e-9)
                            throw new M2ModelException("INVALID_REQUEST", "consecutive spline interpolation points must differ");
                    }
                }
            }
            else
            {
                throw new M2ModelException("UNSUPPORTED_GEOMETRY", "unsupported sketch geometry type " + geometry.Type);
            }
        }
    }

    private static List<object> BuildSketchGeometryPublicRecords(List<M3SketchGeometryRequest> geometries)
    {
        List<object> records = new List<object>();
        foreach (M3SketchGeometryRequest g in geometries)
        {
            Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal);
            item.Add("id", g.Id);
            item.Add("type", g.Type);
            if (g.IsReference) item.Add("is_reference", true);
            if (g.Type == "line")
            {
                item.Add("start_mm", Ug11P2ReadSupport.NumberList(g.StartMm));
                item.Add("end_mm", Ug11P2ReadSupport.NumberList(g.EndMm));
            }
            else if (g.Type == "rectangle")
            {
                item.Add("corner_mm", Ug11P2ReadSupport.NumberList(g.CornerMm));
                item.Add("width_mm", Ug11P2ReadSupport.CleanZero(g.WidthMm));
                item.Add("height_mm", Ug11P2ReadSupport.CleanZero(g.HeightMm));
            }
            else if (g.Type == "circle")
            {
                item.Add("center_mm", Ug11P2ReadSupport.NumberList(g.CenterMm));
                item.Add("diameter_mm", Ug11P2ReadSupport.CleanZero(g.DiameterMm));
            }
            else if (g.Type == "arc")
            {
                item.Add("center_mm", Ug11P2ReadSupport.NumberList(g.CenterMm));
                item.Add("radius_mm", Ug11P2ReadSupport.CleanZero(g.RadiusMm));
                item.Add("start_angle_deg", Ug11P2ReadSupport.CleanZero(g.StartAngleDeg));
                item.Add("sweep_deg", Ug11P2ReadSupport.CleanZero(g.SweepDeg));
            }
            else if (g.Type == "ellipse" || g.Type == "elliptical_arc")
            {
                item.Add("center_mm", Ug11P2ReadSupport.NumberList(g.CenterMm));
                item.Add("major_radius_mm", Ug11P2ReadSupport.CleanZero(g.MajorRadiusMm));
                item.Add("minor_radius_mm", Ug11P2ReadSupport.CleanZero(g.MinorRadiusMm));
                item.Add("rotation_deg", Ug11P2ReadSupport.CleanZero(g.RotationDeg));
                if (g.Type == "elliptical_arc")
                {
                    item.Add("start_angle_deg", Ug11P2ReadSupport.CleanZero(g.StartAngleDeg));
                    item.Add("sweep_deg", Ug11P2ReadSupport.CleanZero(g.SweepDeg));
                }
            }
            else if (g.Type == "spline")
            {
                List<object> pts = new List<object>(g.InterpolationPointsMm.Length);
                for (int i = 0; i < g.InterpolationPointsMm.Length; i++)
                    pts.Add(Ug11P2ReadSupport.NumberList(g.InterpolationPointsMm[i]));
                item.Add("interpolation_points_mm", pts);
                item.Add("degree", g.Degree);
                item.Add("endpoint_condition", g.EndpointCondition);
            }
            records.Add(item);
        }
        return records;
    }

    private static List<object> BuildExpectedDrivingDimensionRecords(List<M3SketchGeometryRequest> geometries)
    {
        List<object> list = new List<object>();
        foreach (M3SketchGeometryRequest g in geometries)
        {
            if (g.Type == "rectangle")
            {
                if (Math.Abs(g.CornerMm[0]) > 1e-9 || Math.Abs(g.CornerMm[1]) > 1e-9)
                {
                    list.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "primitive_id", g.Id }, { "role", "x" }, { "value_mm", Ug11P2ReadSupport.CleanZero(Math.Abs(g.CornerMm[0])) } });
                    list.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "primitive_id", g.Id }, { "role", "y" }, { "value_mm", Ug11P2ReadSupport.CleanZero(Math.Abs(g.CornerMm[1])) } });
                }
                list.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "primitive_id", g.Id }, { "role", "width" }, { "value_mm", Ug11P2ReadSupport.CleanZero(g.WidthMm) } });
                list.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "primitive_id", g.Id }, { "role", "height" }, { "value_mm", Ug11P2ReadSupport.CleanZero(g.HeightMm) } });
            }
            else if (g.Type == "circle")
            {
                if (Math.Abs(g.CenterMm[0]) > 1e-9 || Math.Abs(g.CenterMm[1]) > 1e-9)
                {
                    list.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "primitive_id", g.Id }, { "role", "x" }, { "value_mm", Ug11P2ReadSupport.CleanZero(Math.Abs(g.CenterMm[0])) } });
                    list.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "primitive_id", g.Id }, { "role", "y" }, { "value_mm", Ug11P2ReadSupport.CleanZero(Math.Abs(g.CenterMm[1])) } });
                }
                list.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "primitive_id", g.Id }, { "role", "diameter" }, { "value_mm", Ug11P2ReadSupport.CleanZero(g.DiameterMm) } });
            }
            else if (g.Type == "line")
            {
                double dx = g.EndMm[0] - g.StartMm[0];
                double dy = g.EndMm[1] - g.StartMm[1];
                bool horiz = Math.Abs(dy) <= 1e-9;
                bool vert = Math.Abs(dx) <= 1e-9;
                if (horiz || vert)
                    list.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "primitive_id", g.Id }, { "role", "length" }, { "value_mm", Ug11P2ReadSupport.CleanZero(horiz ? Math.Abs(dx) : Math.Abs(dy)) } });
                else
                {
                    list.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "primitive_id", g.Id }, { "role", "length_x" }, { "value_mm", Ug11P2ReadSupport.CleanZero(Math.Abs(dx)) } });
                    list.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "primitive_id", g.Id }, { "role", "length_y" }, { "value_mm", Ug11P2ReadSupport.CleanZero(Math.Abs(dy)) } });
                }
            }
        }
        return list;
    }

    private static double[] ComputeRequestedEndpoints2D(M3SketchGeometryRequest g)
    {
        if (g.Type == "arc")
        {
            double a0 = g.StartAngleDeg * Math.PI / 180.0;
            double a1 = (g.StartAngleDeg + g.SweepDeg) * Math.PI / 180.0;
            return new double[] {
                g.CenterMm[0] + g.RadiusMm * Math.Cos(a0),
                g.CenterMm[1] + g.RadiusMm * Math.Sin(a0),
                g.CenterMm[0] + g.RadiusMm * Math.Cos(a1),
                g.CenterMm[1] + g.RadiusMm * Math.Sin(a1)
            };
        }
        if (g.Type == "elliptical_arc")
        {
            double rot = g.RotationDeg * Math.PI / 180.0;
            double cosR = Math.Cos(rot);
            double sinR = Math.Sin(rot);
            double t0 = g.StartAngleDeg * Math.PI / 180.0;
            double t1 = (g.StartAngleDeg + g.SweepDeg) * Math.PI / 180.0;
            double x0 = g.MajorRadiusMm * Math.Cos(t0);
            double y0 = g.MinorRadiusMm * Math.Sin(t0);
            double x1 = g.MajorRadiusMm * Math.Cos(t1);
            double y1 = g.MinorRadiusMm * Math.Sin(t1);
            return new double[] {
                g.CenterMm[0] + x0 * cosR - y0 * sinR,
                g.CenterMm[1] + x0 * sinR + y0 * cosR,
                g.CenterMm[0] + x1 * cosR - y1 * sinR,
                g.CenterMm[1] + x1 * sinR + y1 * cosR
            };
        }
        if (g.Type == "spline")
        {
            double[] first = g.InterpolationPointsMm[0];
            double[] last = g.InterpolationPointsMm[g.InterpolationPointsMm.Length - 1];
            return new double[] { first[0], first[1], last[0], last[1] };
        }
        return new double[4];
    }

    private static M3SketchRequest CloneSketchRequest(M3SketchRequest src)
    {
        M3SketchRequest copy = new M3SketchRequest
        {
            RevisionId = src.RevisionId,
            Plane = src.Plane,
            OriginMm = src.OriginMm == null ? null : (double[])src.OriginMm.Clone(),
            Normal = src.Normal == null ? null : (double[])src.Normal.Clone(),
            XAxis = src.XAxis == null ? null : (double[])src.XAxis.Clone(),
            SupportFaceSelector = src.SupportFaceSelector,
            SupportFaceId = src.SupportFaceId,
            SupportFaceTag = src.SupportFaceTag,
            SupportDatumPlaneId = src.SupportDatumPlaneId,
            SupportBodyId = src.SupportBodyId,
            FaceOriginOffsetMm = src.FaceOriginOffsetMm == null ? null : (double[])src.FaceOriginOffsetMm.Clone(),
            ConstraintMode = src.ConstraintMode,
            FeatureName = src.FeatureName,
            Geometries = new List<M3SketchGeometryRequest>()
        };
        if (src.Geometries != null)
        {
            foreach (M3SketchGeometryRequest g in src.Geometries)
            {
                if (g == null) { copy.Geometries.Add(null); continue; }
                double[][] pts = null;
                if (g.InterpolationPointsMm != null)
                {
                    pts = new double[g.InterpolationPointsMm.Length][];
                    for (int i = 0; i < g.InterpolationPointsMm.Length; i++)
                        pts[i] = g.InterpolationPointsMm[i] == null ? null : (double[])g.InterpolationPointsMm[i].Clone();
                }
                copy.Geometries.Add(new M3SketchGeometryRequest
                {
                    Id = g.Id,
                    Type = g.Type,
                    StartMm = g.StartMm == null ? null : (double[])g.StartMm.Clone(),
                    EndMm = g.EndMm == null ? null : (double[])g.EndMm.Clone(),
                    CornerMm = g.CornerMm == null ? null : (double[])g.CornerMm.Clone(),
                    CenterMm = g.CenterMm == null ? null : (double[])g.CenterMm.Clone(),
                    WidthMm = g.WidthMm,
                    HeightMm = g.HeightMm,
                    DiameterMm = g.DiameterMm,
                    RadiusMm = g.RadiusMm,
                    MajorRadiusMm = g.MajorRadiusMm,
                    MinorRadiusMm = g.MinorRadiusMm,
                    RotationDeg = g.RotationDeg,
                    StartAngleDeg = g.StartAngleDeg,
                    SweepDeg = g.SweepDeg,
                    InterpolationPointsMm = pts,
                    Degree = g.Degree,
                    EndpointCondition = g.EndpointCondition,
                    IsReference = g.IsReference
                });
            }
        }
        return copy;
    }

    private static void NormalizeFrameAxes(double[] normal, double[] xAxis)
    {
        Ug11P2ReadSupport.Normalize3(normal);
        Ug11P2ReadSupport.EnsureFinite(xAxis[0], "x_axis");
        Ug11P2ReadSupport.EnsureFinite(xAxis[1], "x_axis");
        Ug11P2ReadSupport.EnsureFinite(xAxis[2], "x_axis");
        double proj = Ug11P2ReadSupport.Dot3(xAxis, normal);
        xAxis[0] -= proj * normal[0];
        xAxis[1] -= proj * normal[1];
        xAxis[2] -= proj * normal[2];
        double len = Ug11P2ReadSupport.Length3(xAxis);
        if (!Ug11P2ReadSupport.IsFinite(len) || len <= 1e-9)
            throw new M2ModelException("INVALID_REQUEST", "x_axis must not be parallel to normal");
        xAxis[0] /= len;
        xAxis[1] /= len;
        xAxis[2] /= len;
    }

    private static void GetPrincipalAxes(string plane, out double[] xAxis, out double[] yAxis, out double[] normal)
    {
        if (plane == "XZ")
        {
            xAxis = new double[] { 1.0, 0.0, 0.0 };
            yAxis = new double[] { 0.0, 0.0, 1.0 };
            normal = new double[] { 0.0, -1.0, 0.0 };
            return;
        }
        if (plane == "YZ")
        {
            xAxis = new double[] { 0.0, 1.0, 0.0 };
            yAxis = new double[] { 0.0, 0.0, 1.0 };
            normal = new double[] { 1.0, 0.0, 0.0 };
            return;
        }
        xAxis = new double[] { 1.0, 0.0, 0.0 };
        yAxis = new double[] { 0.0, 1.0, 0.0 };
        normal = new double[] { 0.0, 0.0, 1.0 };
    }

    private static Point3d ToPoint(double[] v)
    {
        return new Point3d(v[0], v[1], v[2]);
    }

    private static Vector3d ToVector(double[] v)
    {
        return new Vector3d(v[0], v[1], v[2]);
    }

    private static Point3d LocalToWorld(Point3d origin, double[] xAxis, double[] yAxis, double lx, double ly)
    {
        return new Point3d(
            origin.X + xAxis[0] * lx + yAxis[0] * ly,
            origin.Y + xAxis[1] * lx + yAxis[1] * ly,
            origin.Z + xAxis[2] * lx + yAxis[2] * ly);
    }

    private static bool StringDictionariesEqual(Dictionary<string, string> left, Dictionary<string, string> right)
    {
        if (left == null || right == null || left.Count != right.Count) return false;
        foreach (KeyValuePair<string, string> entry in left)
        {
            string val;
            if (!right.TryGetValue(entry.Key, out val) || !String.Equals(entry.Value, val, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool IsAnalysisStateUnknownErrorCode(string code)
    {
        return String.Equals(code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
            String.Equals(code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
            String.Equals(code, "REFERENCE_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
            String.Equals(code, "ROLLBACK_UNVERIFIED", StringComparison.Ordinal) ||
            String.Equals(code, "SAVE_RESULT_UNKNOWN", StringComparison.Ordinal);
    }

    private static bool IsAnalysisStateUnknownException(Exception ex)
    {
        if (ex == null) return false;
        M2ModelException mex = ex as M2ModelException;
        if (mex != null && IsAnalysisStateUnknownErrorCode(mex.Code))
            return true;
        return ex is V2SketchProfileAnalyzer.SectionCleanupException ||
            ex is F12BodyGeometrySnapshot.CleanupException ||
            ex is Ug11BooleanBuilderCleanupException ||
            ex is Ug11ChamferBuilderCleanupException ||
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            ex is M2NxBridge.Ug11FeatureMirrorBuilderCleanupException ||
            ex is M2NxBridge.Ug11FeaturePatternBuilderCleanupException ||
            ex is M2NxBridge.Ug11HoleBuilderCleanupException ||
            ex is V2SweepFactory.ReadStateUnknownException ||
            ex is V2SweepGeometry.CleanupException ||
#endif
            ex is Ug11EdgeBlendBuilderCleanupException;
    }

    internal static M2ModelException TranslatePreparationUnknownException(Exception ex)
    {
        if (!IsAnalysisStateUnknownException(ex))
            return null;
        M2ModelException mex = ex as M2ModelException;
        return mex != null ? mex : Ug11ExtrudeSupport.AnalysisStateUnknown("Preparation cleanup failed", ex);
    }

    private static bool ShouldAllowSourceFaceRefresh(Ug11FeaturePlan plan)
    {
        if (plan == null || plan.ExtrudeRequest == null) return false;
        if (plan.SourceSketchIsM4CutOnSupportBody) return true;
        if (plan.ExtrudeRequest.Mode == "create" || String.IsNullOrEmpty(plan.TargetBodyId) ||
            plan.SourceSketchBefore == null)
            return false;
        object rawSup;
        if (!plan.SourceSketchBefore.TryGetValue("support_association", out rawSup))
            return false;
        Dictionary<string, object> sup = rawSup as Dictionary<string, object>;
        if (sup == null) return false;
        object rawBodyId;
        string supBodyId = sup.TryGetValue("support_body_id", out rawBodyId)
            ? Convert.ToString(rawBodyId, CultureInfo.InvariantCulture) : null;
        return String.Equals(supBodyId, plan.TargetBodyId, StringComparison.Ordinal);
    }

    private static bool SketchDetailPreserved(Dictionary<string, object> before, Dictionary<string, object> after)
    {
        return Ug11ExtrudeSupport.SketchDetailPreserved(before, after, false, false, null);
    }
}
