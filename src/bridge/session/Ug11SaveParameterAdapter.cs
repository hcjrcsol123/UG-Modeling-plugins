using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

// Bounded UG11 direct parameter-edit (T42) and save-copy (T45) adapter.
// Supports all T42 Driving millimeter sketch dimension signatures across P1/P2
// models (multi-body, datum planes, all 5 sketch placement modes, 7 sketch
// primitives, composite contours, and downstream associative features) and
// verifies Tag-independent semantic, geometric, and associative equivalence
// across SaveAs + explicit Close + OpenBaseDisplay reopen.
public sealed partial class M2OpenModelAdapter : IM2OperationAdapter, IM2M27ModelAdapter, IM2ParameterAvailability
#if UG11_PARAMETER_TRIAL || UG11_DIRECT
    , IM2SaveOptionsAdapter
#endif
{
#if UG11_PARAMETER_TRIAL || UG11_DIRECT
    private static readonly bool Ug11ParameterAndSaveProofReady = true;
#else
    private static readonly bool Ug11ParameterAndSaveProofReady = false;
#endif

    public bool ParameterEditAvailable
    {
        get { return Ug11ParameterAndSaveProofReady; }
    }

    public bool SaveCopyAvailable
    {
        get { return Ug11ParameterAndSaveProofReady; }
    }

    private sealed class Ug11ParameterTarget
    {
        internal bool IsSketchTarget;
        internal bool RequiresPositiveValue;
        internal bool RequiresNonNegativeValue;
        internal Sketch Sketch;
        internal SketchDimensionalConstraint Dimension;
        internal Feature TargetFeature;
        internal Expression Expression;
        internal Unit Unit;
        internal string SketchId;
        internal string SketchFeatureId;
        internal string ConstraintId;
        internal string FeatureId;
        internal string ExpressionName;
        internal string ExpressionRightHandSide;
        internal string UnitSymbol;
        internal string DimensionType;
        internal string DimensionState;
        internal string GeometrySignature;
        internal string GeometryKind;
        internal List<string> GeometryRefs;
        internal double ExpressionValue;
        internal double GeometryValue;
        internal Dictionary<string, object> GeometryReadback;
    }

    private sealed class Ug11ParameterPreservationSnapshot
    {
        internal Dictionary<string, object> BooleanDefinitions;
        internal bool BooleanAuditSkipped;
        internal Dictionary<string, object> ChamferDefinitions;
        internal bool ChamferAuditSkipped;
        internal Dictionary<string, object> EdgeBlendDefinitions;
        internal bool EdgeBlendAuditSkipped;
        internal List<string> AuditSkippedReasons = new List<string>();
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        internal Ug11MirrorBaseline Mirrors;
        internal bool MirrorAuditSkipped;
        internal M2NxBridge.Ug11PatternBaseline Patterns;
        internal bool PatternAuditSkipped;
        internal M2NxBridge.Ug11HoleBaseline Holes;
        internal bool HoleAuditSkipped;
#endif
    }

    private sealed class Ug11ParameterPlan
    {
        internal State Owner;
        internal string RevisionId;
        internal bool DirtyBefore;
        internal HashSet<Tag> ObjectTagsBefore;
        internal string CanonicalBefore;
        internal Dictionary<string, double?> VolumesBefore;
        internal List<object> BodiesBefore;
        internal Dictionary<string, bool> BodyIsSolidByTagBefore;
        internal Dictionary<string, string> BodySignaturesBefore;
        internal string CurvesSignatureBefore;
        internal Dictionary<string, object> SpatialCurvesByTagBefore;
        internal List<string> AuditSkippedReasons;

        internal Ug11ParameterTarget TargetBefore;
        internal double RequestedValue;
        internal string RequestedValueText;
        internal string RequestedUnit;
        internal string EffectiveUnit;

        internal HashSet<string> DependentExpressionNames;
        internal Dictionary<string, string> DependentExpressionRhsBefore;
        internal HashSet<string> DirectlyDrivenFeatureIds;
        internal HashSet<string> DownstreamFeatureIds;
        internal HashSet<string> DownstreamBodyTags;
        internal HashSet<string> DownstreamSketchIds;
        internal List<object> StructuralHistoryBefore;
        internal Dictionary<string, object> NonDownstreamDatumPlanesBefore;
        internal Dictionary<string, object> NonDownstreamSketchesBefore;
        internal Dictionary<string, Dictionary<string, object>> NonDownstreamCurveGeometryByTagBefore;
        internal Dictionary<string, Dictionary<string, object>> NonDownstreamConstraintsByTagBefore;
        internal Dictionary<string, string> NonTargetExpressionsBefore;
        internal List<object> AssociationGraphByTagBefore;
        internal Dictionary<string, object> EditedSketchFrameBefore;
        internal Ug11ParameterPreservationSnapshot PreservationBefore;
        internal Ug11ParameterPreservationSnapshot PreservationAfter;

        internal bool Applied;
        internal string CanonicalAfter;
        internal Dictionary<string, double?> VolumesAfter;
        internal Dictionary<string, string> BodySignaturesAfter;
        internal string CurvesSignatureAfter;
        internal Ug11ParameterTarget TargetAfter;
    }

    private sealed class Ug11PlanarFaceDescriptor
    {
        internal string BodyId;
        internal string FaceId;
        internal double[] Normal;
        internal double PlaneOffsetMm;
        internal double AreaMm2;
        internal double[] BoundsMm;
        internal int EdgeCount;
    }

    private sealed class Ug11BodyWorldDescriptor
    {
        internal string JournalId;
        internal bool IsSolid;
        internal double? VolumeMm3;
        internal double? SurfaceAreaMm2;
        internal double[] BboxMm;
        internal int FaceCount;
        internal int EdgeCount;
        internal List<Dictionary<string, object>> Faces;
        internal List<Dictionary<string, object>> Edges;
    }

    private sealed class Ug11SaveSnapshot
    {
        internal List<Ug11SpatialSnapshot> SpatialCurves;
        internal List<object> Expressions;
        internal List<Ug11BodyWorldDescriptor> Bodies;
        internal List<object> Features;
        internal List<object> Sketches;
        internal Dictionary<string, Ug11PlanarFaceDescriptor> SupportFacesByKey;
        internal HashSet<string> SkippedSupportFaceKeys;
        internal Dictionary<string, object> BooleanDefinitions;
        internal Dictionary<string, object> ChamferDefinitions;
        internal Dictionary<string, object> EdgeBlendDefinitions;
        internal bool BooleanAuditSkipped;
        internal bool ChamferAuditSkipped;
        internal bool EdgeBlendAuditSkipped;
        internal List<string> AuditSkippedReasons;
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        internal SortedDictionary<string, M2NxBridge.Ug11TagIndependentMirrorDefinition> MirrorDefinitions;
        internal SortedDictionary<string, M2NxBridge.Ug11TagIndependentPatternDefinition> PatternDefinitions;
        internal SortedDictionary<string, Dictionary<string, object>> HoleDefinitions;
        internal M2NxBridge.Ug11ThreadBaseline ThreadDefinitions;
        internal M2NxBridge.Ug11GrooveBaseline GrooveDefinitions;
        internal Dictionary<string, object> PersistentSweeps;
        internal bool MirrorAuditSkipped;
        internal bool PatternAuditSkipped;
        internal bool HoleAuditSkipped;
        internal bool ThreadAuditSkipped;
        internal bool GrooveAuditSkipped;
        internal bool SweepAuditSkipped;
        internal string CompositionArtifact;
        internal double CompositionDistance, CompositionAngle;
        internal SortedDictionary<string, string> CompositionFeatures;
#endif
    }

    public M2ParameterPlanSnapshot PrepareParameterEdit(M2ModelBinding binding, M2ParameterEditRequest request)
    {
        if (!Ug11ParameterAndSaveProofReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 parameter editing is disabled");
        if (request == null || String.IsNullOrWhiteSpace(request.RevisionId) || String.IsNullOrWhiteSpace(request.ValueText))
            throw new M2ModelException("INVALID_REQUEST", "revision_id and value are required");

        bool hasSketchKeys = !String.IsNullOrWhiteSpace(request.SketchId) || !String.IsNullOrWhiteSpace(request.ConstraintId);
        bool hasFeatureOrExprKeys = !String.IsNullOrWhiteSpace(request.FeatureId) || !String.IsNullOrWhiteSpace(request.ExpressionName);
        if (hasSketchKeys && hasFeatureOrExprKeys)
            throw new M2ModelException("INVALID_REQUEST", "cannot mix sketch_id/constraint_id with feature_id/expression_name");
        if (!hasSketchKeys && !hasFeatureOrExprKeys)
            throw new M2ModelException("INVALID_REQUEST", "either sketch_id+constraint_id or feature_id/expression_name is required");

        string requestedUnit = request.Unit == null ? "" : request.Unit.Trim();
        if (hasSketchKeys)
        {
            if (String.IsNullOrWhiteSpace(request.SketchId) || String.IsNullOrWhiteSpace(request.ConstraintId) ||
                String.IsNullOrWhiteSpace(requestedUnit))
                throw new M2ModelException("INVALID_REQUEST", "sketch_id, constraint_id, and unit are required for sketch dimension edits");
        }
        double requestedValue = ParseFiniteNumber(request.ValueText, "value");

        State state = Require(binding);
        string bindingReason;
        bool bindingCurrent;
        try { bindingCurrent = IsBindingCurrent(binding, out bindingReason); }
        catch (M2ModelException ex)
        {
            if (String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
                throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message, ex.Diagnostics);
            throw;
        }
        if (!bindingCurrent)
            throw new M2ModelException("STALE_BINDING", bindingReason ?? "binding changed");
        UFSession uf = UFSession.GetUFSession();
        bool dirtyBefore;
        try { dirtyBefore = ConsumeOrCaptureDirtyBefore(state); }
        catch { throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", "cannot establish pre-analysis dirty state"); }

        bool unknownAlreadyThrown = false;
        try
        {
            Dictionary<string, object> captured;
            state = Ug11PrepareState(binding, request.RevisionId, out captured);

            Ug11ParameterTarget target = hasSketchKeys
                ? ResolveUg11ParameterTarget(state.Part, request.SketchId, request.ConstraintId)
                : ResolveUg11FeatureOrExpressionTarget(state.Part, request.FeatureId, request.ExpressionName);

            if (target.RequiresPositiveValue && requestedValue <= 0.0)
                throw new M2ModelException("INVALID_REQUEST", "value must be a finite positive number for " + target.DimensionType);
            if (target.RequiresNonNegativeValue && requestedValue < 0.0)
                throw new M2ModelException("INVALID_REQUEST", "value must be a finite non-negative number for " + target.GeometryKind);

            string targetUnit = target.UnitSymbol ?? "";
            string effectiveUnit = targetUnit;
            if (hasSketchKeys)
            {
                if (!String.Equals(targetUnit, requestedUnit, StringComparison.Ordinal))
                    throw new M2ModelException("UNIT_MISMATCH", "requested unit must match associated expression unit");
                if (!ParameterValueMatches(target.ExpressionValue, target.GeometryValue, targetUnit))
                    throw new M2ModelException("UNSUPPORTED_PARAMETER", "associated expression value does not match measured geometry");
            }
            else
            {
                if (!String.IsNullOrEmpty(requestedUnit))
                {
                    if (!String.Equals(targetUnit, requestedUnit, StringComparison.Ordinal))
                        throw new M2ModelException("UNIT_MISMATCH", "requested unit must match target expression unit");
                    effectiveUnit = requestedUnit;
                }
                else
                {
                    effectiveUnit = targetUnit;
                }
            }

            Dictionary<string, double?> volumesBefore;
            string canonicalBefore = Ug11InventoryRevision.SemanticProjection(captured, out volumesBefore);

            HashSet<string> dependentExprNames;
            Dictionary<string, string> dependentExprRhsBefore;
            List<Expression> dependentExpressions;
            CollectDependentExpressions(state.Part, target.Expression,
                out dependentExprNames, out dependentExprRhsBefore, out dependentExpressions);

            List<Feature> seedFeatures = new List<Feature>();
            HashSet<string> directlyDrivenFeatureIds = new HashSet<string>(StringComparer.Ordinal);
            if (target.Sketch != null && target.Sketch.Feature != null)
                AddSeedFeature(seedFeatures, directlyDrivenFeatureIds, target.Sketch.Feature);
            if (target.TargetFeature != null)
                AddSeedFeature(seedFeatures, directlyDrivenFeatureIds, target.TargetFeature);
            CollectExpressionUsingSeedFeatures(state.Part, target.Expression, seedFeatures, directlyDrivenFeatureIds);
            foreach (Expression depExpr in dependentExpressions)
                CollectExpressionUsingSeedFeatures(state.Part, depExpr, seedFeatures, directlyDrivenFeatureIds);

            RequireM4SubtractEditsSupported(state.Part, seedFeatures);

            HashSet<string> downstreamFeatures;
            HashSet<string> downstreamBodyTags;
            HashSet<string> downstreamSketchIds;
            CollectDownstreamGraph(state.Part, seedFeatures,
                out downstreamFeatures, out downstreamBodyTags, out downstreamSketchIds);

            List<object> bodiesBefore = (List<object>)captured["bodies"];
            Dictionary<string, bool> bodyIsSolidByTagBefore = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (object bObj in bodiesBefore)
            {
                Dictionary<string, object> b = (Dictionary<string, object>)bObj;
                bodyIsSolidByTagBefore[Convert.ToString(b["tag"], CultureInfo.InvariantCulture)] = (bool)b["is_solid"];
            }

            Dictionary<string, string> bodySignaturesBefore = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
            Ug11ParameterPreservationSnapshot preservationBefore =
                CaptureParameterPreservationSnapshot(state.Session, uf, state.Part);
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            bodySignaturesBefore = M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(
                bodySignaturesBefore,
                M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
                    preservationBefore.MirrorAuditSkipped || preservationBefore.Mirrors == null ? null : preservationBefore.Mirrors.OutputBodyTags,
                    preservationBefore.PatternAuditSkipped || preservationBefore.Patterns == null ? null : preservationBefore.Patterns.OutputBodyTags));
#endif

            List<string> spatialSkippedReasons = new List<string>();
            Dictionary<string, object> spatialCurvesByTagBefore = SpatialCurvesByTag(
                (List<object>)captured["spatial_curves"], spatialSkippedReasons);
            List<string> auditSkippedReasons = MergeAuditSkippedReasons(
                spatialSkippedReasons, preservationBefore.AuditSkippedReasons);

            Ug11ParameterPlan plan = new Ug11ParameterPlan
            {
                Owner = state,
                RevisionId = binding.RevisionId,
                DirtyBefore = dirtyBefore,
                ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf),
                CanonicalBefore = canonicalBefore,
                VolumesBefore = volumesBefore,
                BodiesBefore = bodiesBefore,
                BodyIsSolidByTagBefore = bodyIsSolidByTagBefore,
                BodySignaturesBefore = bodySignaturesBefore,
                CurvesSignatureBefore = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null),
                SpatialCurvesByTagBefore = spatialCurvesByTagBefore,
                AuditSkippedReasons = auditSkippedReasons,
                TargetBefore = target,
                RequestedValue = requestedValue,
                RequestedValueText = request.ValueText.Trim(),
                RequestedUnit = requestedUnit,
                EffectiveUnit = effectiveUnit,
                DependentExpressionNames = dependentExprNames,
                DependentExpressionRhsBefore = dependentExprRhsBefore,
                DirectlyDrivenFeatureIds = directlyDrivenFeatureIds,
                DownstreamFeatureIds = downstreamFeatures,
                DownstreamBodyTags = downstreamBodyTags,
                DownstreamSketchIds = downstreamSketchIds,
                StructuralHistoryBefore = ProjectStructuralHistory((List<object>)captured["features"]),
                NonDownstreamDatumPlanesBefore = ProjectNonDownstreamDatumPlanes((List<object>)captured["features"], downstreamFeatures),
                NonDownstreamSketchesBefore = ProjectNonDownstreamSketches((List<object>)captured["sketches"], downstreamSketchIds),
                NonDownstreamCurveGeometryByTagBefore = CaptureNonDownstreamCurveGeometryByTag(state.Part, downstreamSketchIds),
                NonDownstreamConstraintsByTagBefore = CaptureNonDownstreamConstraintsByTag(state.Part, downstreamSketchIds),
                NonTargetExpressionsBefore = ProjectNonTargetExpressions((List<object>)captured["expressions"], target.ExpressionName, dependentExprNames),
                AssociationGraphByTagBefore = CaptureSketchAssociationGraphByTag(state.Part, (List<object>)captured["sketches"], downstreamSketchIds),
                EditedSketchFrameBefore = target.Sketch != null ? ExtractSketchFrameRecord((List<object>)captured["sketches"], target.SketchId) : null,
                PreservationBefore = preservationBefore
            };

            return new M2ParameterPlanSnapshot
            {
                RevisionId = binding.RevisionId,
                SketchId = target.SketchId,
                ConstraintId = target.ConstraintId,
                FeatureId = target.FeatureId,
                DimensionType = target.DimensionType,
                DimensionState = target.DimensionState,
                SketchFeatureId = target.SketchFeatureId,
                ExpressionName = target.ExpressionName,
                ExpressionRightHandSide = target.ExpressionRightHandSide,
                CurrentValue = Ug11P2ReadSupport.NumberText(target.ExpressionValue),
                Unit = effectiveUnit,
                GeometryRefs = new List<string>(target.GeometryRefs),
                AdapterState = plan
            };
        }
        catch (Exception ex)
        {
            M2ModelException unknown = TranslateParameterPreparationUnknownException(ex);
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
                bool dirtyAfter;
                try { dirtyAfter = uf.Part.IsModified(state.Part.Tag); }
                catch { throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", "cannot establish post-analysis dirty state"); }
                if (dirtyAfter != dirtyBefore)
                    throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", "parameter preparation changed part dirty state");
            }
        }
    }

    internal static M2ModelException TranslateParameterPreparationUnknownException(Exception ex)
    {
        if (!IsAnalysisStateUnknownException(ex) &&
            !Ug11P2ReadSupport.IsUnknownClassError(ex, "PARAMETER_ANALYSIS_STATE_UNKNOWN"))
        {
            return null;
        }
        M2ModelException mex = ex as M2ModelException;
        if (mex != null)
        {
            if (String.Equals(mex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
                return mex;
            return new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", mex.Message, mex.Diagnostics);
        }
        return new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN",
            "Parameter preparation cleanup failed (" + ex.GetType().Name + "): " + ex.Message);
    }

    public M2ParameterExecutionResult ExecuteParameterEdit(M2ModelBinding binding,
        M2ParameterPlanSnapshot prepared, string requestedValue, string requestedUnit)
    {
        Dictionary<string, object> evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence["update_error_count"] = -1;
        evidence["rollback_update_error_count"] = -1;
        evidence["readback_verified"] = false;
        evidence["rollback_readback_verified"] = false;
        evidence["write_attempted"] = false;
        evidence["after_rhs"] = null;
        evidence["after_value"] = null;
        evidence["after_unit"] = null;
        evidence["expression_before"] = null;
        evidence["expression_after"] = null;
        evidence["geometry_after"] = null;
        evidence["expression_changed"] = false;
        evidence["geometry_changed"] = false;

        if (!Ug11ParameterAndSaveProofReady)
            return ParameterResult("UNCHANGED", binding == null ? null : binding.RevisionId, evidence,
                "UG11_VERIFICATION_UNAVAILABLE", "UG11 parameter editing is disabled");

        Ug11ParameterPlan plan = prepared == null ? null : prepared.AdapterState as Ug11ParameterPlan;
        if (plan == null)
            return ParameterResult("UNCHANGED", binding == null ? null : binding.RevisionId, evidence,
                "INVALID_PLAN", "prepared parameter edit has no UG11 adapter state");

        evidence["before_rhs"] = plan.TargetBefore.ExpressionRightHandSide;
        evidence["before_value"] = Ug11P2ReadSupport.NumberText(plan.TargetBefore.ExpressionValue);
        evidence["before_unit"] = plan.TargetBefore.UnitSymbol;
        evidence["expression_before"] = BuildExpressionEvidence(plan.TargetBefore);
        evidence["geometry_before"] = plan.TargetBefore.GeometryReadback;
        List<string> execSkippedReasons = MergeAuditSkippedReasons(plan.AuditSkippedReasons, null);
        if (execSkippedReasons.Count > 0)
            evidence["audit_skipped_reasons"] = Ug11P2ReadSupport.ObjectStrings(execSkippedReasons);

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return ParameterResult("UNCHANGED", binding == null ? null : binding.RevisionId, evidence, ex.Code, ex.Message);
        }
        if (!Object.ReferenceEquals(state, plan.Owner) || binding.IsReadOnly ||
            (binding.ArtifactScope != "saved_independent_copy" && binding.ArtifactScope != "current_work_part"))
            return ParameterResult("UNCHANGED", binding.RevisionId, evidence, "STALE_BINDING", "binding changed");
        string bindingReason = null;
        bool bindingCurrent;
        try { bindingCurrent = IsBindingCurrent(binding, out bindingReason); }
        catch (M2ModelException ex)
        {
            if (String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                String.Equals(ex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
            {
                if (ex.Diagnostics != null) evidence["analysis_diagnostics"] = ex.Diagnostics;
                return ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
            }
            throw;
        }
        if (!bindingCurrent)
            return ParameterResult("UNCHANGED", binding.RevisionId, evidence, "STALE_BINDING", bindingReason ?? "binding changed");

        UFSession uf = UFSession.GetUFSession();
        bool dirtyBefore;
        try { dirtyBefore = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex)
        {
            return ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN",
                "could not read dirty state before parameter edit (" + ex.GetType().Name + ")");
        }

        Ug11ParameterTarget current = null;
        HashSet<Tag> objectTagsBefore = null;
        M2ParameterExecutionResult preflightResult = null;
        try
        {
            if (plan.Applied)
                preflightResult = ParameterResult("UNCHANGED", binding.RevisionId, evidence, "STALE_PLAN", "parameter plan was already applied");
            else if (state.Session.ActiveSketch != null)
                preflightResult = ParameterResult("UNCHANGED", binding.RevisionId, evidence, "NX_BUSY", "a sketch is active");
            else
            {
                double parsedRequested = ParseFiniteNumber(requestedValue, "requested_value");
                if (plan.TargetBefore.RequiresPositiveValue && parsedRequested <= 0.0)
                    throw new M2ModelException("INVALID_REQUEST", "requested_value must be a finite positive number");
                if (plan.TargetBefore.RequiresNonNegativeValue && parsedRequested < 0.0)
                    throw new M2ModelException("INVALID_REQUEST", "requested_value must be a finite non-negative number");
                string reqUnitNorm = requestedUnit == null ? "" : requestedUnit.Trim();
                bool unitMatches = String.Equals(reqUnitNorm, plan.RequestedUnit ?? "", StringComparison.Ordinal) ||
                    String.Equals(reqUnitNorm, plan.EffectiveUnit ?? "", StringComparison.Ordinal);
                if (!Ug11P2ReadSupport.NearlyEqual(parsedRequested, plan.RequestedValue) ||
                    !String.Equals(requestedValue == null ? null : requestedValue.Trim(), plan.RequestedValueText, StringComparison.Ordinal) ||
                    !unitMatches)
                {
                    preflightResult = ParameterResult("UNCHANGED", binding.RevisionId, evidence, "INVALID_REQUEST",
                        "execution value and unit must match prepared request");
                }
                else
                {
                    Ug11WriteScope.Validate(state.Session, state.Part);
                    Dictionary<string, object> currentCapture = Capture(binding, state);
                    if (!String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
                    {
                        preflightResult = ParameterResult("UNCHANGED", binding.RevisionId, evidence, "STALE_REVISION",
                            "model revision changed after preparation");
                    }
                    else
                    {
                        Dictionary<string, double?> currentVolumes;
                        string currentCanonical = Ug11InventoryRevision.SemanticProjection(currentCapture, out currentVolumes);
                        Dictionary<string, string> preflightSigsNow = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
                        Ug11ParameterPreservationSnapshot presPreflight =
                            CaptureParameterPreservationSnapshot(state.Session, uf, state.Part);
                        execSkippedReasons = MergeAuditSkippedReasons(execSkippedReasons, presPreflight.AuditSkippedReasons);
                        if (execSkippedReasons.Count > 0)
                            evidence["audit_skipped_reasons"] = Ug11P2ReadSupport.ObjectStrings(execSkippedReasons);
                        bool mirrorsPreflightOk = true;
                        bool patternsPreflightOk = true;
                        bool holesPreflightOk = true;
#if UG11_NATIVE_TRIAL || UG11_DIRECT
                        HashSet<string> excludedPreflightTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
                            plan.PreservationBefore == null || plan.PreservationBefore.MirrorAuditSkipped || plan.PreservationBefore.Mirrors == null
                                ? null : plan.PreservationBefore.Mirrors.OutputBodyTags,
                            plan.PreservationBefore == null || plan.PreservationBefore.PatternAuditSkipped || plan.PreservationBefore.Patterns == null
                                ? null : plan.PreservationBefore.Patterns.OutputBodyTags);
                        preflightSigsNow = M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(
                            preflightSigsNow, excludedPreflightTags);
                        if (plan.PreservationBefore != null && !plan.PreservationBefore.MirrorAuditSkipped)
                        {
                            Dictionary<string, object> ignoredMirrorPreflightEv;
                            mirrorsPreflightOk = !presPreflight.MirrorAuditSkipped &&
                                Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.PreservationBefore.Mirrors, presPreflight.Mirrors) &&
                                Ug11BoxEdgeSupport.CompareSelectedMirrorPrints(
                                    plan.PreservationBefore.Mirrors, presPreflight.Mirrors,
                                    plan.PreservationBefore.Mirrors == null ? null : plan.PreservationBefore.Mirrors.OutputBodyTags,
                                    out ignoredMirrorPreflightEv);
                        }
                        if (plan.PreservationBefore != null && !plan.PreservationBefore.PatternAuditSkipped)
                        {
                            Dictionary<string, object> ignoredPatternPreflightEv;
                            patternsPreflightOk = !presPreflight.PatternAuditSkipped &&
                                M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.PreservationBefore.Patterns, presPreflight.Patterns) &&
                                M2NxBridge.Ug11FeaturePatternSupport.CompareSelectedPatternPrints(
                                    plan.PreservationBefore.Patterns, presPreflight.Patterns,
                                    plan.PreservationBefore.Patterns == null ? null : plan.PreservationBefore.Patterns.OutputBodyTags,
                                    out ignoredPatternPreflightEv);
                        }
                        if (plan.PreservationBefore != null && !plan.PreservationBefore.HoleAuditSkipped)
                        {
                            string ignoredHolePreflightReason;
                            holesPreflightOk = !presPreflight.HoleAuditSkipped &&
                                M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(
                                    plan.PreservationBefore.Holes, presPreflight.Holes, null, out ignoredHolePreflightReason);
                        }
#endif
                        bool booleansPreflightOk = plan.PreservationBefore == null || plan.PreservationBefore.BooleanAuditSkipped
                            ? true
                            : (!presPreflight.BooleanAuditSkipped &&
                               Ug11BooleanSupport.BooleanDefinitionsEqual(plan.PreservationBefore.BooleanDefinitions, presPreflight.BooleanDefinitions));
                        bool chamfersPreflightOk = plan.PreservationBefore == null || plan.PreservationBefore.ChamferAuditSkipped
                            ? true
                            : (!presPreflight.ChamferAuditSkipped &&
                               Ug11ChamferSupport.ChamferDefinitionsEqual(plan.PreservationBefore.ChamferDefinitions, presPreflight.ChamferDefinitions, false));
                        bool edgeBlendsPreflightOk = plan.PreservationBefore == null || plan.PreservationBefore.EdgeBlendAuditSkipped
                            ? true
                            : (!presPreflight.EdgeBlendAuditSkipped &&
                               Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(plan.PreservationBefore.EdgeBlendDefinitions, presPreflight.EdgeBlendDefinitions, false));
                        if (!String.Equals(currentCanonical, plan.CanonicalBefore, StringComparison.Ordinal) ||
                            !Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, currentVolumes) ||
                            !StringDictionariesEqual(plan.BodySignaturesBefore, preflightSigsNow) ||
                            !String.Equals(plan.CurvesSignatureBefore, Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null), StringComparison.Ordinal) ||
                            !booleansPreflightOk ||
                            !chamfersPreflightOk ||
                            !edgeBlendsPreflightOk ||
                            !mirrorsPreflightOk ||
                            !patternsPreflightOk ||
                            !holesPreflightOk)
                        {
                            preflightResult = ParameterResult("UNCHANGED", binding.RevisionId, evidence, "STALE_GEOMETRY",
                                "part geometry or semantic state changed after preparation");
                        }
                        else
                        {
                            current = ResolveTargetForPlan(state.Part, plan.TargetBefore);
                            RequireSameParameterTarget(plan.TargetBefore, current);
                            if (!String.Equals(current.ExpressionRightHandSide, plan.TargetBefore.ExpressionRightHandSide, StringComparison.Ordinal) ||
                                !Ug11P2ReadSupport.NearlyEqual(current.ExpressionValue, plan.TargetBefore.ExpressionValue) ||
                                !ParameterValueMatches(current.GeometryValue, plan.TargetBefore.GeometryValue, plan.TargetBefore.UnitSymbol))
                            {
                                preflightResult = ParameterResult("UNCHANGED", binding.RevisionId, evidence, "STALE_PARAMETER",
                                    "selected expression or geometry changed after preparation");
                            }
                            else if (ParameterValueMatches(parsedRequested, current.GeometryValue, plan.TargetBefore.UnitSymbol) &&
                                Ug11P2ReadSupport.NearlyEqual(parsedRequested, current.ExpressionValue))
                            {
                                evidence["after_rhs"] = current.ExpressionRightHandSide;
                                evidence["after_value"] = Ug11P2ReadSupport.NumberText(current.ExpressionValue);
                                evidence["after_unit"] = current.UnitSymbol;
                                evidence["expression_after"] = BuildExpressionEvidence(current);
                                evidence["geometry_after"] = current.GeometryReadback;
                                evidence["expression_changed"] = false;
                                evidence["geometry_changed"] = false;
                                evidence["readback_verified"] = true;
                                preflightResult = ParameterResult("UNCHANGED", binding.RevisionId, evidence, null, null);
                            }
                            else
                            {
                                objectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
                            }
                        }
                    }
                }
            }
        }
        catch (M2ModelException ex)
        {
            if (String.Equals(ex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
            {
                if (ex.Diagnostics != null) evidence["analysis_diagnostics"] = ex.Diagnostics;
                preflightResult = ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
            }
            else
            {
                preflightResult = ParameterResult("UNCHANGED", binding.RevisionId, evidence, ex.Code, ex.Message);
            }
        }
        catch (Ug11BooleanBuilderCleanupException ex)
        {
            preflightResult = ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (Ug11ChamferBuilderCleanupException ex)
        {
            preflightResult = ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (Ug11EdgeBlendBuilderCleanupException ex)
        {
            preflightResult = ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        catch (M2NxBridge.Ug11FeatureMirrorBuilderCleanupException ex)
        {
            preflightResult = ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (M2NxBridge.Ug11FeaturePatternBuilderCleanupException ex)
        {
            preflightResult = ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (M2NxBridge.Ug11HoleBuilderCleanupException ex)
        {
            preflightResult = ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (V2SweepFactory.ReadStateUnknownException ex)
        {
            preflightResult = ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (V2SweepGeometry.CleanupException ex)
        {
            preflightResult = ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
#endif
        catch (Exception ex)
        {
            preflightResult = ParameterResult("UNCHANGED", binding.RevisionId, evidence, "MODEL_READ_FAILED",
                "precondition read failed (" + ex.GetType().Name + ")");
        }
        finally
        {
            if (preflightResult == null || !String.Equals(preflightResult.State, "UNKNOWN", StringComparison.Ordinal))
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
                    preflightResult = ParameterResult("UNKNOWN", binding.RevisionId, evidence,
                        "PARAMETER_ANALYSIS_STATE_UNKNOWN",
                        "parameter edit preflight changed or could not confirm Work Part dirty state");
                }
            }
        }
        if (preflightResult != null)
            return preflightResult;

        plan.DirtyBefore = dirtyBefore;
        plan.ObjectTagsBefore = objectTagsBefore;

        Session.UndoMarkId mark;
        try { mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "UG11 parameter edit"); }
        catch (Exception ex)
        {
            return ParameterResult("UNCHANGED", binding.RevisionId, evidence, "UPDATE_FAILED", "could not set NX undo mark (" + ex.GetType().Name + ")");
        }

        string failureReason = null;
        Ug11ParameterTarget afterTarget = null;
        Dictionary<string, object> afterCapture = null;
        bool appliedVerified = false;
        bool analysisUnknown = false;

        try
        {
            evidence["write_attempted"] = true;
            current.Expression.RightHandSide = plan.RequestedValueText;
            int updateErrors = state.Session.UpdateManager.DoUpdate(mark);
            SimpleFeatureVerification.RefreshViews(state.Part);
            evidence["update_error_count"] = updateErrors;
            if (updateErrors != 0)
                throw new M2ModelException("UPDATE_FAILED", "NX update reported errors during parameter edit");

            Ug11WriteScope.Validate(state.Session, state.Part);
            afterTarget = ResolveTargetForPlan(state.Part, plan.TargetBefore);
            RequireSameParameterTarget(plan.TargetBefore, afterTarget);

            afterCapture = Capture(binding, state);
            Dictionary<string, string> bodySigsAfter = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
            Ug11ParameterPreservationSnapshot presAfter =
                CaptureParameterPreservationSnapshot(state.Session, uf, state.Part);
            execSkippedReasons = MergeAuditSkippedReasons(execSkippedReasons, presAfter.AuditSkippedReasons);
            if (execSkippedReasons.Count > 0)
                evidence["audit_skipped_reasons"] = Ug11P2ReadSupport.ObjectStrings(execSkippedReasons);
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            bodySigsAfter = M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(
                bodySigsAfter,
                M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
                    plan.PreservationBefore == null || plan.PreservationBefore.MirrorAuditSkipped || presAfter.Mirrors == null ? null : presAfter.Mirrors.OutputBodyTags,
                    plan.PreservationBefore == null || plan.PreservationBefore.PatternAuditSkipped || presAfter.Patterns == null ? null : presAfter.Patterns.OutputBodyTags));
#endif
            appliedVerified = VerifyEditedParameterModel(state.Part, plan, afterTarget, afterCapture, bodySigsAfter, presAfter, out failureReason);
            if (appliedVerified)
            {
                Dictionary<string, double?> volumesAfter;
                plan.CanonicalAfter = Ug11InventoryRevision.SemanticProjection(afterCapture, out volumesAfter);
                plan.VolumesAfter = volumesAfter;
                plan.BodySignaturesAfter = bodySigsAfter;
                plan.CurvesSignatureAfter = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
                plan.TargetAfter = afterTarget;
                plan.PreservationAfter = presAfter;
                plan.Applied = true;
            }
        }
        catch (Exception ex)
        {
            M2ModelException mex = ex as M2ModelException;
            if ((mex != null &&
                (String.Equals(mex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                 String.Equals(mex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))) ||
                ex is Ug11BooleanBuilderCleanupException ||
                ex is Ug11ChamferBuilderCleanupException ||
                ex is Ug11EdgeBlendBuilderCleanupException
#if UG11_NATIVE_TRIAL || UG11_DIRECT
                || ex is M2NxBridge.Ug11FeatureMirrorBuilderCleanupException
                || ex is M2NxBridge.Ug11FeaturePatternBuilderCleanupException
                || ex is M2NxBridge.Ug11HoleBuilderCleanupException
                || ex is V2SweepFactory.ReadStateUnknownException
                || ex is V2SweepGeometry.CleanupException
#endif
                )
            {
                analysisUnknown = true;
            }
            failureReason = ex.GetType().Name + ": " + ex.Message;
            appliedVerified = false;
        }

        if (appliedVerified && !analysisUnknown && afterTarget != null)
        {
            evidence["after_rhs"] = afterTarget.ExpressionRightHandSide;
            evidence["after_value"] = Ug11P2ReadSupport.NumberText(afterTarget.ExpressionValue);
            evidence["after_unit"] = afterTarget.UnitSymbol;
            evidence["expression_after"] = BuildExpressionEvidence(afterTarget);
            evidence["geometry_after"] = afterTarget.GeometryReadback;
            evidence["expression_changed"] = !Ug11P2ReadSupport.NearlyEqual(afterTarget.ExpressionValue, plan.TargetBefore.ExpressionValue);
            evidence["geometry_changed"] = !String.Equals(
                M2Json.CanonicalText(plan.TargetBefore.GeometryReadback),
                M2Json.CanonicalText(afterTarget.GeometryReadback),
                StringComparison.Ordinal);
            evidence["readback_verified"] = true;
            try { state.Session.DeleteUndoMark(mark, null); }
            catch (Exception ex)
            {
                evidence["undo_mark_cleanup_error"] = ex.GetType().Name;
                return ParameterResult("UNKNOWN", binding.RevisionId, evidence, "UNDO_CLEANUP_UNKNOWN", "undo mark cleanup failed");
            }
            return ParameterResult("APPLIED", binding.RevisionId, evidence, null, null);
        }

        evidence["operation_error"] = failureReason ?? "edited parameter verification failed";
        try
        {
            state.Session.UndoToMarkWithStatus(mark, null);
            int rbErrors = state.Session.UpdateManager.DoUpdate(mark);
            SimpleFeatureVerification.RefreshViews(state.Part);
            evidence["rollback_update_error_count"] = rbErrors;
            bool tagsRestored = Ug11P2ReadSupport.SameTagSets(plan.ObjectTagsBefore, Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf));
            Dictionary<string, object> restoredCapture = Capture(binding, state);
            Dictionary<string, double?> restoredVolumes;
            string restoredCanonical = Ug11InventoryRevision.SemanticProjection(restoredCapture, out restoredVolumes);
            Ug11ParameterTarget restoredTarget = ResolveTargetForPlan(state.Part, plan.TargetBefore);
            Dictionary<string, string> restoredSigs = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
            Ug11ParameterPreservationSnapshot presRestored =
                CaptureParameterPreservationSnapshot(state.Session, uf, state.Part);
            execSkippedReasons = MergeAuditSkippedReasons(execSkippedReasons, presRestored.AuditSkippedReasons);
            if (execSkippedReasons.Count > 0)
                evidence["audit_skipped_reasons"] = Ug11P2ReadSupport.ObjectStrings(execSkippedReasons);
            bool mirrorsRestored = true;
            bool patternsRestored = true;
            bool holesRestored = true;
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            HashSet<string> excludedRollbackTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
                plan.PreservationBefore == null || plan.PreservationBefore.MirrorAuditSkipped || plan.PreservationBefore.Mirrors == null
                    ? null : plan.PreservationBefore.Mirrors.OutputBodyTags,
                plan.PreservationBefore == null || plan.PreservationBefore.PatternAuditSkipped || plan.PreservationBefore.Patterns == null
                    ? null : plan.PreservationBefore.Patterns.OutputBodyTags);
            restoredSigs = M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(restoredSigs, excludedRollbackTags);
            if (plan.PreservationBefore != null && !plan.PreservationBefore.MirrorAuditSkipped)
            {
                Dictionary<string, object> ignoredMirrorRbEv;
                mirrorsRestored = !presRestored.MirrorAuditSkipped &&
                    Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.PreservationBefore.Mirrors, presRestored.Mirrors) &&
                    Ug11BoxEdgeSupport.CompareSelectedMirrorPrints(
                        plan.PreservationBefore.Mirrors, presRestored.Mirrors,
                        plan.PreservationBefore.Mirrors == null ? null : plan.PreservationBefore.Mirrors.OutputBodyTags,
                        out ignoredMirrorRbEv);
            }
            if (plan.PreservationBefore != null && !plan.PreservationBefore.PatternAuditSkipped)
            {
                Dictionary<string, object> ignoredPatternRbEv;
                patternsRestored = !presRestored.PatternAuditSkipped &&
                    M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.PreservationBefore.Patterns, presRestored.Patterns) &&
                    M2NxBridge.Ug11FeaturePatternSupport.CompareSelectedPatternPrints(
                        plan.PreservationBefore.Patterns, presRestored.Patterns,
                        plan.PreservationBefore.Patterns == null ? null : plan.PreservationBefore.Patterns.OutputBodyTags,
                        out ignoredPatternRbEv);
            }
            if (plan.PreservationBefore != null && !plan.PreservationBefore.HoleAuditSkipped)
            {
                string ignoredHoleRbReason;
                holesRestored = !presRestored.HoleAuditSkipped &&
                    M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(
                        plan.PreservationBefore.Holes, presRestored.Holes, null, out ignoredHoleRbReason);
            }
#endif
            bool bodySigsRestored = StringDictionariesEqual(plan.BodySignaturesBefore, restoredSigs);
            bool curvesRestored = String.Equals(plan.CurvesSignatureBefore, Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null), StringComparison.Ordinal);
            bool booleansRestored = plan.PreservationBefore == null || plan.PreservationBefore.BooleanAuditSkipped
                ? true
                : (!presRestored.BooleanAuditSkipped &&
                   Ug11BooleanSupport.BooleanDefinitionsEqual(plan.PreservationBefore.BooleanDefinitions, presRestored.BooleanDefinitions));
            bool chamfersRestored = plan.PreservationBefore == null || plan.PreservationBefore.ChamferAuditSkipped
                ? true
                : (!presRestored.ChamferAuditSkipped &&
                   Ug11ChamferSupport.ChamferDefinitionsEqual(plan.PreservationBefore.ChamferDefinitions, presRestored.ChamferDefinitions, false));
            bool edgeBlendsRestored = plan.PreservationBefore == null || plan.PreservationBefore.EdgeBlendAuditSkipped
                ? true
                : (!presRestored.EdgeBlendAuditSkipped &&
                   Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(plan.PreservationBefore.EdgeBlendDefinitions, presRestored.EdgeBlendDefinitions, false));
            bool dirtyRestored = uf.Part.IsModified(state.Part.Tag) == plan.DirtyBefore;
            bool restored = !analysisUnknown && rbErrors == 0 && dirtyRestored && tagsRestored &&
                String.Equals(restoredCanonical, plan.CanonicalBefore, StringComparison.Ordinal) &&
                Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, restoredVolumes) &&
                bodySigsRestored && curvesRestored && booleansRestored && chamfersRestored && edgeBlendsRestored &&
                mirrorsRestored && patternsRestored && holesRestored &&
                Ug11P2ReadSupport.NearlyEqual(restoredTarget.ExpressionValue, plan.TargetBefore.ExpressionValue) &&
                ParameterValueMatches(restoredTarget.GeometryValue, plan.TargetBefore.GeometryValue, plan.TargetBefore.UnitSymbol);
            evidence["rollback_readback_verified"] = restored;
            if (analysisUnknown)
            {
                evidence["undo_mark_retained"] = true;
                return ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN",
                    failureReason ?? "parameter edit analysis could not prove a clean read-only state");
            }
            if (restored)
            {
                try { state.Session.DeleteUndoMark(mark, null); }
                catch (Exception ex)
                {
                    evidence["undo_mark_cleanup_error"] = ex.GetType().Name;
                    evidence["undo_mark_cleanup"] = "unknown";
                    return ParameterResult("UNKNOWN", binding.RevisionId, evidence, "UNDO_CLEANUP_UNKNOWN",
                        "rollback was verified but undo mark cleanup failed");
                }
                return ParameterResult("ROLLED_BACK", binding.RevisionId, evidence, "EDIT_NOT_VERIFIED",
                    failureReason ?? "parameter edit did not verify and was rolled back");
            }
        }
        catch (Exception rbEx)
        {
            evidence["rollback_exception"] = rbEx.GetType().Name;
            M2ModelException rbMex = rbEx as M2ModelException;
            if ((rbMex != null &&
                (String.Equals(rbMex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                 String.Equals(rbMex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))) ||
                rbEx is Ug11BooleanBuilderCleanupException ||
                rbEx is Ug11ChamferBuilderCleanupException ||
                rbEx is Ug11EdgeBlendBuilderCleanupException
#if UG11_NATIVE_TRIAL || UG11_DIRECT
                || rbEx is M2NxBridge.Ug11FeatureMirrorBuilderCleanupException
                || rbEx is M2NxBridge.Ug11FeaturePatternBuilderCleanupException
                || rbEx is M2NxBridge.Ug11HoleBuilderCleanupException
                || rbEx is V2SweepFactory.ReadStateUnknownException
                || rbEx is V2SweepGeometry.CleanupException
#endif
                )
                analysisUnknown = true;
        }
        evidence["undo_mark_retained"] = true;
        if (analysisUnknown)
            return ParameterResult("UNKNOWN", binding.RevisionId, evidence, "PARAMETER_ANALYSIS_STATE_UNKNOWN",
                failureReason ?? "parameter edit analysis could not prove a clean read-only state");
        return ParameterResult("UNKNOWN", binding.RevisionId, evidence, "ROLLBACK_UNVERIFIED",
            "NX parameter edit failed and complete model restoration could not be proven");
    }

    public M2PartVerificationResult VerifyParameterEdit(M2ModelBinding binding, M2ParameterPlanSnapshot prepared)
    {
        Ug11ParameterPlan plan = prepared == null ? null : prepared.AdapterState as Ug11ParameterPlan;
        if (!Ug11ParameterAndSaveProofReady || plan == null || !plan.Applied)
            return new M2PartVerificationResult
            {
                Verified = false,
                RevisionId = binding == null ? null : binding.RevisionId,
                Checks = BuildFourChecks(false, false, false, false, "no applied UG11 parameter plan"),
                ErrorCode = "PART_VERIFICATION_FAILED",
                ErrorMessage = "verification requires an applied parameter plan"
            };

        State state = Require(binding);
        if (!Object.ReferenceEquals(state, plan.Owner))
            throw new M2ModelException("STALE_BINDING", "work part binding changed");
        string reason = null;
        bool bindingCurrent;
        try { bindingCurrent = IsBindingCurrent(binding, out reason); }
        catch (M2ModelException ex)
        {
            if (String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
                throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message, ex.Diagnostics);
            throw;
        }
        if (!bindingCurrent)
            throw new M2ModelException("STALE_BINDING", reason ?? "work part binding changed");

        UFSession uf = UFSession.GetUFSession();
        bool dirtyBefore;
        try { dirtyBefore = ConsumeOrCaptureDirtyBefore(state); }
        catch { throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", "cannot read dirty state before parameter verification"); }

        bool unknownAlreadyThrown = false;
        try
        {
            if (state.Session.ActiveSketch != null)
                return new M2PartVerificationResult
                {
                    Verified = false,
                    RevisionId = binding.RevisionId,
                    Checks = BuildFourChecks(false, false, false, false, "a sketch is active"),
                    ErrorCode = "PART_VERIFICATION_FAILED",
                    ErrorMessage = "cannot verify while a sketch is active"
                };

            Ug11WriteScope.Validate(state.Session, state.Part);
            Dictionary<string, object> captured = Capture(binding, state);
            Dictionary<string, double?> volumesNow;
            string canonicalNow = Ug11InventoryRevision.SemanticProjection(captured, out volumesNow);
            Dictionary<string, string> bodySigsNow = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
            Ug11ParameterPreservationSnapshot presNow =
                CaptureParameterPreservationSnapshot(state.Session, uf, state.Part);
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            bodySigsNow = M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(
                bodySigsNow,
                M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
                    plan.PreservationBefore == null || plan.PreservationBefore.MirrorAuditSkipped || presNow.Mirrors == null ? null : presNow.Mirrors.OutputBodyTags,
                    plan.PreservationBefore == null || plan.PreservationBefore.PatternAuditSkipped || presNow.Patterns == null ? null : presNow.Patterns.OutputBodyTags));
#endif
            string curvesNow = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);

            Ug11ParameterTarget actual;
            try
            {
                actual = ResolveTargetForPlan(state.Part, plan.TargetBefore);
            }
            catch (M2ModelException ex)
            {
                if (String.Equals(ex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                    String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
                    throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message, ex.Diagnostics);
                return new M2PartVerificationResult
                {
                    Verified = false,
                    RevisionId = binding.RevisionId,
                    Checks = BuildFourChecks(false, false, false, false, ex.Code + ": " + ex.Message),
                    ErrorCode = "PART_VERIFICATION_FAILED",
                    ErrorMessage = "target parameter could not be resolved from live NX model"
                };
            }

            List<object> capturedExpressions = (List<object>)captured["expressions"];
            bool exprOk = String.Equals(actual.ExpressionName, plan.TargetBefore.ExpressionName, StringComparison.Ordinal) &&
                String.Equals(actual.UnitSymbol ?? "", plan.TargetBefore.UnitSymbol ?? "", StringComparison.Ordinal) &&
                Ug11P2ReadSupport.NearlyEqual(actual.ExpressionValue, plan.RequestedValue) &&
                IsNumericRhsEqual(actual.ExpressionRightHandSide, plan.RequestedValue) &&
                StringDictionariesEqual(plan.NonTargetExpressionsBefore,
                    ProjectNonTargetExpressions(capturedExpressions, plan.TargetBefore.ExpressionName, plan.DependentExpressionNames)) &&
                DependentExpressionRhsUnchanged(capturedExpressions, plan.DependentExpressionRhsBefore);

            string editVerifyFailure;
            bool modelOk = VerifyEditedParameterModel(state.Part, plan, actual, captured, bodySigsNow, presNow, out editVerifyFailure);
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            bool mirrorsSameAsExecute;
            if (plan.PreservationBefore == null || plan.PreservationBefore.MirrorAuditSkipped)
                mirrorsSameAsExecute = true;
            else if (presNow.MirrorAuditSkipped || plan.PreservationAfter == null || plan.PreservationAfter.Mirrors == null || presNow.Mirrors == null)
                mirrorsSameAsExecute = false;
            else
            {
                Dictionary<string, object> ignoredMirrorVerifyEv;
                mirrorsSameAsExecute = Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.PreservationAfter.Mirrors, presNow.Mirrors) &&
                    Ug11BoxEdgeSupport.CompareSelectedMirrorPrints(
                        plan.PreservationAfter.Mirrors, presNow.Mirrors, plan.PreservationAfter.Mirrors.OutputBodyTags, out ignoredMirrorVerifyEv);
            }
            bool patternsSameAsExecute;
            if (plan.PreservationBefore == null || plan.PreservationBefore.PatternAuditSkipped)
                patternsSameAsExecute = true;
            else if (presNow.PatternAuditSkipped || plan.PreservationAfter == null || plan.PreservationAfter.Patterns == null || presNow.Patterns == null)
                patternsSameAsExecute = false;
            else
            {
                Dictionary<string, object> ignoredPatternVerifyEv;
                patternsSameAsExecute = M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.PreservationAfter.Patterns, presNow.Patterns) &&
                    M2NxBridge.Ug11FeaturePatternSupport.CompareSelectedPatternPrints(
                        plan.PreservationAfter.Patterns, presNow.Patterns, plan.PreservationAfter.Patterns.OutputBodyTags, out ignoredPatternVerifyEv);
            }
            bool holesSameAsExecute;
            if (plan.PreservationBefore == null || plan.PreservationBefore.HoleAuditSkipped)
                holesSameAsExecute = true;
            else if (presNow.HoleAuditSkipped || plan.PreservationAfter == null || plan.PreservationAfter.Holes == null || presNow.Holes == null)
                holesSameAsExecute = false;
            else
            {
                string ignoredHoleVerifyReason;
                holesSameAsExecute = M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.PreservationAfter.Holes, presNow.Holes, null, out ignoredHoleVerifyReason);
            }
#else
            bool mirrorsSameAsExecute = true;
            bool patternsSameAsExecute = true;
            bool holesSameAsExecute = true;
#endif
            bool snapshotSameAsExecute = String.Equals(canonicalNow, plan.CanonicalAfter, StringComparison.Ordinal) &&
                Ug11InventoryRevision.VolumesEqual(plan.VolumesAfter, volumesNow) &&
                StringDictionariesEqual(plan.BodySignaturesAfter, bodySigsNow) &&
                mirrorsSameAsExecute &&
                patternsSameAsExecute &&
                holesSameAsExecute &&
                String.Equals(plan.CurvesSignatureAfter, curvesNow, StringComparison.Ordinal);

            bool geomOk = modelOk && snapshotSameAsExecute &&
                Ug11P2ReadSupport.StringListsEqual(actual.GeometryRefs, plan.TargetBefore.GeometryRefs) &&
                ParameterValueMatches(actual.GeometryValue, plan.RequestedValue, plan.TargetBefore.UnitSymbol);

            bool historyOk = snapshotSameAsExecute &&
                String.Equals(M2Json.CanonicalText(plan.StructuralHistoryBefore),
                    M2Json.CanonicalText(ProjectStructuralHistory((List<object>)captured["features"])), StringComparison.Ordinal);

            bool targetSigOk = true;
            try { RequireSameParameterTarget(plan.TargetBefore, actual); }
            catch { targetSigOk = false; }
            bool assocOk = targetSigOk && modelOk &&
                String.Equals(M2Json.CanonicalText(plan.AssociationGraphByTagBefore),
                    M2Json.CanonicalText(CaptureSketchAssociationGraphByTag(state.Part, (List<object>)captured["sketches"], plan.DownstreamSketchIds)), StringComparison.Ordinal);

            bool verified = exprOk && geomOk && historyOk && assocOk;
            return new M2PartVerificationResult
            {
                Verified = verified,
                RevisionId = binding.RevisionId,
                Checks = BuildFourChecks(exprOk, geomOk, historyOk, assocOk, editVerifyFailure),
                ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
                ErrorMessage = verified ? null : "live NX expression, geometry, history, or association state differs from executed parameter edit"
            };
        }
        catch (Ug11BooleanBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (Ug11ChamferBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (Ug11EdgeBlendBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        catch (M2NxBridge.Ug11FeatureMirrorBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (M2NxBridge.Ug11FeaturePatternBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (M2NxBridge.Ug11HoleBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (V2SweepFactory.ReadStateUnknownException ex)
        {
            unknownAlreadyThrown = true;
            throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (V2SweepGeometry.CleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
#endif
        catch (M2ModelException ex)
        {
            if (String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
            {
                unknownAlreadyThrown = true;
                throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message, ex.Diagnostics);
            }
            if (String.Equals(ex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
                unknownAlreadyThrown = true;
            throw;
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool dirtyAfter;
                try { dirtyAfter = uf.Part.IsModified(state.Part.Tag); }
                catch { throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", "cannot read dirty state after parameter verification"); }
                if (dirtyAfter != dirtyBefore)
                    throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", "parameter verification changed part dirty state");
            }
        }
    }

    public M2SaveCopyResult SaveCopy(M2ModelBinding binding, string targetPath, bool reopen)
    {
        return SaveCopyWithOptions(binding, targetPath, reopen, false, false);
    }

    public M2SaveCopyResult SaveCopyWithOptions(M2ModelBinding binding, string targetPath,
        bool reopen, bool allowOverwrite, bool inPlace)
    {
        if (!Ug11ParameterAndSaveProofReady)
            return Ug11SaveFailure("UNCHANGED", "UG11_VERIFICATION_UNAVAILABLE", "UG11 save/reopen is disabled", null);
        State state = Require(binding);
        if ((binding.ArtifactScope != "saved_independent_copy" && binding.ArtifactScope != "current_work_part") || binding.IsReadOnly)
            return Ug11SaveFailure("UNCHANGED", "UNSUPPORTED_UG11_SCOPE",
                "a current writable saved_independent_copy or current_work_part is required", null);

        string bindingReason;
        bool bindingCurrent;
        try { bindingCurrent = IsBindingCurrent(binding, out bindingReason); }
        catch (M2ModelException ex)
        {
            if (String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                String.Equals(ex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                String.Equals(ex.Code, "SAVE_RESULT_UNKNOWN", StringComparison.Ordinal))
            {
                Dictionary<string, object> diag = new Dictionary<string, object>(StringComparer.Ordinal) {
                    { "analysis_error_code", ex.Code }
                };
                if (ex.Diagnostics != null) diag["analysis_diagnostics"] = ex.Diagnostics;
                return Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN", ex.Message, diag);
            }
            throw;
        }
        if (!bindingCurrent)
            return Ug11SaveFailure("UNCHANGED", "STALE_BINDING", bindingReason ?? "work-part identity changed", null);

        string effectiveTargetPath = targetPath;
        if (inPlace)
        {
            if (String.IsNullOrWhiteSpace(effectiveTargetPath))
                effectiveTargetPath = state.Path;
            else if (!Ug11SaveReload.SamePath(effectiveTargetPath, state.Path))
                return Ug11SaveFailure("UNCHANGED", "INVALID_TARGET_PATH",
                    "in_place save requires target_path to be omitted or match the active work part path", null);
            if (state.Part.IsReadOnly)
                return Ug11SaveFailure("UNCHANGED", "READ_ONLY_PART",
                    "cannot save a read-only work part in place", null);
            if (SafeIsPathRooted(effectiveTargetPath))
            {
                try
                {
                    string normInPlace = Path.GetFullPath(effectiveTargetPath);
                    if (File.Exists(normInPlace) && (File.GetAttributes(normInPlace) & FileAttributes.ReadOnly) != 0)
                        return Ug11SaveFailure("UNCHANGED", "READ_ONLY_PART",
                            "active work part file is read-only on disk", null);
                }
                catch (Exception ex)
                {
                    return Ug11SaveFailure("UNCHANGED", "INVALID_TARGET_PATH",
                        "active work part path or attributes could not be inspected (" + ex.GetType().Name + ")", null);
                }
            }
        }

        UFSession uf = UFSession.GetUFSession();
        bool dirtyBeforeSave;
        try { dirtyBeforeSave = ConsumeOrCaptureDirtyBefore(state); }
        catch
        {
            return Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN", "state before save analysis is unknown", null);
        }

        Ug11SaveSnapshot beforeSnapshot = null;
        M2SaveCopyResult preSaveFailure = null;
        bool sketchWasActive = false;
        try
        {
            sketchWasActive = state.Session.ActiveSketch != null;
            if (sketchWasActive)
            {
                preSaveFailure = Ug11SaveFailure("UNCHANGED", "NX_BUSY", "a sketch is active", null);
            }
            else if (!inPlace && SafeIsPathRooted(effectiveTargetPath))
            {
                string normTarget = null;
                try { normTarget = Path.GetFullPath(effectiveTargetPath); }
                catch (Exception ex)
                {
                    preSaveFailure = Ug11SaveFailure("UNCHANGED", "INVALID_TARGET_PATH",
                        "target_path cannot be canonicalized (" + ex.GetType().Name + ")", null);
                }
                if (preSaveFailure == null)
                {
                    if (SafeIsPathRooted(state.Path) && Ug11SaveReload.SamePath(normTarget, state.Path))
                        preSaveFailure = Ug11SaveFailure("UNCHANGED", "TARGET_IS_SOURCE_PART",
                            "target_path must differ from the active work part when in_place is false", null);
                    else if (Directory.Exists(normTarget))
                        preSaveFailure = Ug11SaveFailure("UNCHANGED",
                            allowOverwrite ? "TARGET_IS_DIRECTORY" : "TARGET_ALREADY_EXISTS",
                            "target_path points to an existing directory", null);
                    else
                    {
                        BasePart[] openParts = state.Session.Parts.ToArray();
                        string targetLeaf = SafePartLeafName(normTarget);
                        if (openParts != null)
                        {
                            foreach (BasePart openPart in openParts)
                            {
                                if (openPart == null || openPart.Tag == state.Part.Tag) continue;
                                if (Ug11SaveReload.SamePath(openPart.FullPath, normTarget))
                                {
                                    preSaveFailure = Ug11SaveFailure("UNCHANGED", "TARGET_PART_OPEN",
                                        "target_path is currently open in the NX session", null);
                                    break;
                                }
                                string openLeaf = SafePartLeafName(openPart.FullPath);
                                if (String.IsNullOrEmpty(openLeaf))
                                {
                                    try { openLeaf = SafePartLeafName(openPart.Leaf); }
                                    catch { openLeaf = ""; }
                                }
                                if (!String.IsNullOrEmpty(targetLeaf) && !String.IsNullOrEmpty(openLeaf) &&
                                    String.Equals(openLeaf, targetLeaf, StringComparison.OrdinalIgnoreCase))
                                {
                                    preSaveFailure = Ug11SaveFailure("UNCHANGED", "TARGET_PART_NAME_CONFLICT",
                                        "another open NX part already uses the target filename", null);
                                    break;
                                }
                            }
                        }
                        if (preSaveFailure == null && File.Exists(normTarget))
                        {
                            if (!allowOverwrite)
                            {
                                preSaveFailure = Ug11SaveFailure("UNCHANGED", "TARGET_ALREADY_EXISTS",
                                    "target_path already exists", null);
                            }
                            else
                            {
                                try
                                {
                                    if ((File.GetAttributes(normTarget) & FileAttributes.ReadOnly) != 0)
                                        preSaveFailure = Ug11SaveFailure("UNCHANGED", "TARGET_READ_ONLY",
                                            "target_path is read-only and cannot be overwritten", null);
                                }
                                catch (Exception ex)
                                {
                                    preSaveFailure = Ug11SaveFailure("UNCHANGED", "INVALID_TARGET_PATH",
                                        "target_path file attributes could not be inspected (" + ex.GetType().Name + ")", null);
                                }
                            }
                        }
                    }
                }
            }

            if (preSaveFailure == null)
            {
#if UG11_NATIVE_TRIAL || UG11_DIRECT
                Ug11WriteScope.Validate(state.Session, state.Part, true);
#else
                Ug11WriteScope.Validate(state.Session, state.Part);
#endif
                if (reopen)
                    beforeSnapshot = CaptureSaveSnapshot(state.Part, true);
            }
        }
        catch (Exception ex)
        {
            M2ModelException modelEx = ex as M2ModelException;
            if (modelEx != null && !String.Equals(modelEx.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) &&
                !String.Equals(modelEx.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
            {
                preSaveFailure = Ug11SaveFailure("UNCHANGED", modelEx.Code, modelEx.Message, null);
            }
            else
            {
                Dictionary<string, object> diag = new Dictionary<string, object>(StringComparer.Ordinal) {
                    { "analysis_exception", ex.GetType().Name }
                };
                if (modelEx != null)
                {
                    diag["analysis_error_code"] = modelEx.Code;
                    if (modelEx.Diagnostics != null) diag["analysis_diagnostics"] = modelEx.Diagnostics;
                }
                preSaveFailure = Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN",
                    "pre-save analysis could not prove a clean state", diag);
            }
        }
        finally
        {
            if (preSaveFailure == null || !String.Equals(preSaveFailure.State, "UNKNOWN", StringComparison.Ordinal))
            {
                bool dirtyConfirmed = false;
                bool dirtyAfter = dirtyBeforeSave;
                bool sketchActiveAfter = false;
                try
                {
                    dirtyAfter = uf.Part.IsModified(state.Part.Tag);
                    sketchActiveAfter = state.Session.ActiveSketch != null;
                    dirtyConfirmed = true;
                }
                catch { }
                if (!dirtyConfirmed || dirtyAfter != dirtyBeforeSave || (!sketchWasActive && sketchActiveAfter))
                {
                    preSaveFailure = Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN",
                        !dirtyConfirmed
                            ? "state after pre-save analysis is unknown"
                            : "pre-save analysis changed dirty state or active sketch", null);
                }
            }
        }
        if (preSaveFailure != null)
            return preSaveFailure;

        string prevPath = state.Path;
        string prevTag = state.Tag;
        Ug11SaveReloadResult native = Ug11SaveReload.SaveWithOptions(
            state.Session, state.Part, effectiveTargetPath, reopen, allowOverwrite, inPlace, true);
        if (native.Evidence == null) native.Evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        native.Evidence["phase"] = native.Phase;
        native.Evidence["error_code"] = native.ErrorCode;

        if (!reopen)
        {
            if (native.State != "SAVED")
                return Ug11SaveFailure(native.State == "REJECTED" ? "UNCHANGED" : "UNKNOWN",
                    native.ErrorCode, "save did not establish a verified active target", native.Evidence);
            try
            {
                Part activePart = native.Part ?? state.Session.Parts.Work;
                if (activePart == null)
                    return Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN", "active work part missing after save", native.Evidence);
                bool modifiedAfterSave = uf.Part.IsModified(activePart.Tag);
                native.Evidence["is_modified_after_save"] = modifiedAfterSave;
                bool identityChanged = !SafeIsPathRooted(prevPath) ||
                    !Ug11SaveReload.SamePath(activePart.FullPath, prevPath) ||
                    !String.Equals(activePart.Tag.ToString(), prevTag, StringComparison.Ordinal);

                state.Part = activePart;
                state.Path = activePart.FullPath;
                state.Tag = activePart.Tag.ToString();
                if (identityChanged)
                {
                    state.Canonical = null;
                    state.VolumeBaseline = null;
                    state.Revision = 0;
                }
                state.PendingDirtyBefore = modifiedAfterSave;
                Dictionary<string, object> inventory = Capture(binding, state);
                bool bindingDirty = uf.Part.IsModified(state.Part.Tag);
                native.Evidence["modified_after_binding_readback"] = bindingDirty;
                if (bindingDirty != modifiedAfterSave)
                    return Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN", "binding readback modified saved part dirty state", native.Evidence);

                binding.PartPath = state.Path;
                binding.PartTag = state.Tag;
                binding.Identity = Identity(binding, state, (Dictionary<string, object>)inventory["read_effects"]);

                return new M2SaveCopyResult
                {
                    State = "SAVED",
                    PartPath = state.Path,
                    PartTag = state.Tag,
                    RevisionId = binding.RevisionId,
                    Identity = binding.Identity,
                    Reopened = false,
                    Checks = new Dictionary<string, object>(StringComparer.Ordinal),
                    Evidence = native.Evidence
                };
            }
            catch (Exception ex)
            {
                Dictionary<string, object> ev = native.Evidence ?? new Dictionary<string, object>(StringComparer.Ordinal);
                ev["verification_exception"] = ex.GetType().Name;
                return Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN", "saved model could not be rebound", ev);
            }
        }

        if (native.State != "SAVED_REOPENED")
            return Ug11SaveFailure(native.State == "REJECTED" ? "UNCHANGED" : "UNKNOWN",
                native.ErrorCode, "save/reopen did not establish a verified active target", native.Evidence);

        try
        {
            Part reopenedPart = native.Part;
            bool reopenedDirty = uf.Part.IsModified(reopenedPart.Tag);
            native.Evidence["modified_before_reopen_analysis"] = reopenedDirty;
            native.Evidence["modified_after_reopen_analysis"] = null;
            if (!native.Evidence.ContainsKey("is_modified_after_save"))
                native.Evidence["is_modified_after_save"] = reopenedDirty;
            if (reopenedDirty)
                return Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN", "reopened part reported IsModified=true immediately after open", native.Evidence);

#if UG11_NATIVE_TRIAL || UG11_DIRECT
            Ug11WriteScope.Validate(state.Session, reopenedPart, true);
#else
            Ug11WriteScope.Validate(state.Session, reopenedPart);
#endif
            Ug11SaveSnapshot afterSnapshot;
            bool unknownAlreadyThrown = false;
            try
            {
                afterSnapshot = CaptureSaveSnapshot(reopenedPart, false);
            }
            catch (Exception ex)
            {
                unknownAlreadyThrown = IsAnalysisStateUnknownException(ex) ||
                    Ug11P2ReadSupport.IsUnknownClassError(ex, "SAVE_RESULT_UNKNOWN");
                if (unknownAlreadyThrown)
                {
                    M2ModelException modelEx = ex as M2ModelException;
                    native.Evidence["analysis_exception"] = ex.GetType().Name;
                    if (modelEx != null)
                    {
                        native.Evidence["analysis_error_code"] = modelEx.Code;
                        if (modelEx.Diagnostics != null)
                        {
                            // Native exception messages can contain private part paths.
                            Dictionary<string, object> safe = new Dictionary<string, object>(modelEx.Diagnostics, StringComparer.Ordinal);
                            safe.Remove("cleanup_exception_message");
                            safe.Remove("original_exception_message");
                            safe.Remove("primary_exception_message");
                            safe.Remove("secondary_exception_message");
                            native.Evidence["analysis_diagnostics"] = safe;
                        }
                    }
                }
                throw;
            }
            finally
            {
                if (!unknownAlreadyThrown)
                    native.Evidence["modified_after_reopen_analysis"] = uf.Part.IsModified(reopenedPart.Tag);
            }
            bool dirtyAfterAnalysis = (bool)native.Evidence["modified_after_reopen_analysis"];
            if (dirtyAfterAnalysis != reopenedDirty)
                return Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN", "reopen analysis modified dirty state", native.Evidence);

            List<string> combinedAuditSkipped = MergeAuditSkippedReasons(
                beforeSnapshot == null ? null : beforeSnapshot.AuditSkippedReasons,
                afterSnapshot == null ? null : afterSnapshot.AuditSkippedReasons);
            if (combinedAuditSkipped.Count > 0)
                native.Evidence["audit_skipped_reasons"] = Ug11P2ReadSupport.ObjectStrings(combinedAuditSkipped);

            bool exprOk;
            bool geomOk;
            bool historyOk;
            bool assocOk;
            Dictionary<string, object> comparison = CompareSaveSnapshots(
                beforeSnapshot, afterSnapshot, combinedAuditSkipped, out exprOk, out geomOk, out historyOk, out assocOk);
            comparison["dirty_state_stable"] = !reopenedDirty && !dirtyAfterAnalysis;
            native.Evidence["reopen_comparison"] = comparison;
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            native.Evidence["composition_metadata_verified"] = comparison["composition_metadata"];
            native.Evidence["groove_definitions_verified"] = comparison["groove_definitions"];
            if (!(bool)comparison["swept_definitions"])
                return Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN",
                    (string)comparison["swept_definitions_reason"], native.Evidence);
#endif
            if (!(bool)comparison["spatial_curves_verified"])
                return Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN",
                    "spatial curve geometry or persistent identity changed after reopen", native.Evidence);
            if (!exprOk || !geomOk || !historyOk || !assocOk)
                return Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN",
                    "reopened native model differs in expression, geometry, history, or association state", native.Evidence);

            state.Part = reopenedPart;
            state.Path = reopenedPart.FullPath;
            state.Tag = reopenedPart.Tag.ToString();
            state.Canonical = null;
            state.VolumeBaseline = null;
            state.Revision = 0;
            state.PendingDirtyBefore = reopenedDirty;
            Dictionary<string, object> inventory = Capture(binding, state);
            bool bindingDirty = uf.Part.IsModified(state.Part.Tag);
            native.Evidence["modified_after_binding_readback"] = bindingDirty;
            if (bindingDirty != reopenedDirty)
                return Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN", "binding readback modified reopened part dirty state", native.Evidence);

            binding.PartPath = state.Path;
            binding.PartTag = state.Tag;
            binding.Identity = Identity(binding, state, (Dictionary<string, object>)inventory["read_effects"]);

            Dictionary<string, object> checks = BuildFourChecks(true, true, true, true, null);
            return new M2SaveCopyResult
            {
                State = "SAVED",
                PartPath = state.Path,
                PartTag = state.Tag,
                RevisionId = binding.RevisionId,
                Identity = binding.Identity,
                Reopened = true,
                Checks = checks,
                Evidence = native.Evidence
            };
        }
        catch (Exception ex)
        {
            Dictionary<string, object> ev = native.Evidence ?? new Dictionary<string, object>(StringComparer.Ordinal);
            ev["verification_exception"] = ex.GetType().Name;
            return Ug11SaveFailure("UNKNOWN", "SAVE_RESULT_UNKNOWN", "saved model could not be verified and rebound", ev);
        }
    }

    private static M2SaveCopyResult Ug11SaveFailure(string state, string code, string message, Dictionary<string, object> evidence)
    {
        return new M2SaveCopyResult
        {
            State = state,
            Reopened = false,
            ErrorCode = code,
            ErrorMessage = message,
            Evidence = evidence ?? new Dictionary<string, object>(StringComparer.Ordinal),
            Checks = new Dictionary<string, object>(StringComparer.Ordinal)
        };
    }

    private static M2ParameterExecutionResult ParameterResult(string state, string revision,
        Dictionary<string, object> evidence, string code, string message)
    {
        return new M2ParameterExecutionResult
        {
            State = state,
            RevisionId = revision,
            Evidence = evidence,
            ErrorCode = code,
            ErrorMessage = message
        };
    }

    private static Dictionary<string, object> BuildFourChecks(bool exprOk, bool geomOk, bool histOk, bool assocOk, string detail)
    {
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        checks["expression"] = new Dictionary<string, object>(StringComparer.Ordinal) {
            { "status", exprOk ? "VERIFIED" : "MISMATCH" }
        };
        checks["geometry"] = new Dictionary<string, object>(StringComparer.Ordinal) {
            { "status", geomOk ? "VERIFIED" : "MISMATCH" }
        };
        checks["history"] = new Dictionary<string, object>(StringComparer.Ordinal) {
            { "status", histOk ? "VERIFIED" : "MISMATCH" }
        };
        checks["associations"] = new Dictionary<string, object>(StringComparer.Ordinal) {
            { "status", assocOk ? "VERIFIED" : "MISMATCH" }
        };
        if (!String.IsNullOrEmpty(detail))
            ((Dictionary<string, object>)checks["geometry"])["detail"] = detail;
        return checks;
    }

    private static double ParseFiniteNumber(string text, string field)
    {
        double value;
        if (String.IsNullOrWhiteSpace(text) ||
            !Double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
            !Ug11P2ReadSupport.IsFinite(value))
            throw new M2ModelException("INVALID_REQUEST", field + " must be a finite numeric decimal literal");
        return value;
    }

    private static double ParsePositiveMillimeters(string text, string field)
    {
        double value = ParseFiniteNumber(text, field);
        if (value <= 0.0)
            throw new M2ModelException("INVALID_REQUEST", field + " must be a finite positive millimeter number");
        return value;
    }

    private static Dictionary<string, object> BuildExpressionEvidence(Ug11ParameterTarget target)
    {
        if (target == null) return null;
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "name", target.ExpressionName },
            { "right_hand_side", target.ExpressionRightHandSide },
            { "value", Ug11P2ReadSupport.NumberText(target.ExpressionValue) },
            { "unit", target.UnitSymbol ?? "" }
        };
    }

    private static Ug11ParameterTarget ResolveTargetForPlan(Part part, Ug11ParameterTarget targetBefore)
    {
        if (targetBefore == null)
            throw new M2ModelException("INVALID_PLAN", "prepared parameter target is missing");
        if (targetBefore.IsSketchTarget)
            return ResolveUg11ParameterTarget(part, targetBefore.SketchId, targetBefore.ConstraintId);
        return ResolveUg11FeatureOrExpressionTarget(part, targetBefore.FeatureId, targetBefore.ExpressionName);
    }

    private static bool IsNumericRhsEqual(string rhs, double expected)
    {
        double parsed;
        return !String.IsNullOrWhiteSpace(rhs) &&
            Double.TryParse(rhs.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) &&
            Ug11P2ReadSupport.NearlyEqual(parsed, expected);
    }

    private static bool SafeIsPathRooted(string path)
    {
        if (String.IsNullOrWhiteSpace(path)) return false;
        try { return Path.IsPathRooted(path); }
        catch (Exception) { return false; }
    }

    private static bool IsDegreeUnitSymbol(string symbol)
    {
        return String.Equals(symbol, "deg", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(symbol, "degrees", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(symbol, "\u00B0", StringComparison.Ordinal);
    }

    private static bool IsRadianUnitSymbol(string symbol)
    {
        return String.Equals(symbol, "rad", StringComparison.OrdinalIgnoreCase) ||
            String.Equals(symbol, "radians", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ParameterValueMatches(double left, double right, string unitSymbol)
    {
        if (IsDegreeUnitSymbol(unitSymbol))
            return Ug11P2ReadSupport.NearlyEqualTol(left, right, Math.Max(1e-4, Math.Max(Math.Abs(left), Math.Abs(right)) * 1e-6));
        if (IsRadianUnitSymbol(unitSymbol))
            return Ug11P2ReadSupport.NearlyEqualTol(left, right, Math.Max(1e-6, Math.Max(Math.Abs(left), Math.Abs(right)) * 1e-6));
        return Ug11P2ReadSupport.NearlyEqual(left, right);
    }

    private static bool IsFiniteNumericConstantExpression(Expression expr)
    {
        if (expr == null || expr.IsInterpartExpression ||
            expr.IsMeasurementExpression || expr.IsGeometricExpression ||
            expr.IsNoEdit || expr.IsNoUpdate || expr.IsUserLocked)
            return false;
        if (!String.Equals(expr.Type, "Number", StringComparison.OrdinalIgnoreCase)) return false;
        if (String.IsNullOrWhiteSpace(expr.RightHandSide)) return false;
        double numericRhs;
        if (!Double.TryParse(expr.RightHandSide.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out numericRhs) ||
            !Ug11P2ReadSupport.IsFinite(numericRhs))
            return false;
        double exprValue = expr.Value;
        return Ug11P2ReadSupport.IsFinite(exprValue) && Ug11P2ReadSupport.NearlyEqual(numericRhs, exprValue);
    }

    private static Ug11ParameterTarget ResolveUg11ParameterTarget(Part part, string sketchId, string constraintId)
    {
        Sketch selectedSketch = Ug11P2ReadSupport.FindSketch(part, sketchId);
        if (selectedSketch.Feature == null || selectedSketch.Feature.IsOccurrence ||
            selectedSketch.Feature.OwningPart == null || selectedSketch.Feature.OwningPart.Tag != part.Tag)
            throw new M2ModelException("SKETCH_HISTORY_UNAVAILABLE", "selected Sketch has no native feature history in the Work Part");

        SketchDimensionalConstraint selectedDimension = null;
        int constraintMatches = 0;
        foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
        {
            if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
            SketchConstraint[] constraints = selectedSketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type);
            if (constraints == null)
                throw new M2ModelException("MODEL_READ_FAILED", "constraint enumeration returned null for " + type);
            foreach (SketchConstraint constraint in constraints)
            {
                if (constraint == null) throw new M2ModelException("MODEL_READ_FAILED", "sketch constraint collection contains null");
                if (!String.Equals(Ug11P2ReadSupport.RequiredJournalId(constraint, "sketch constraint"), constraintId, StringComparison.Ordinal))
                    continue;
                constraintMatches++;
                selectedDimension = constraint as SketchDimensionalConstraint;
            }
        }
        if (constraintMatches == 0 || selectedDimension == null)
            throw new M2ModelException("CONSTRAINT_NOT_FOUND", "constraint_id does not identify a dimensional constraint in the selected sketch");
        if (constraintMatches != 1)
            throw new M2ModelException("AMBIGUOUS_CONSTRAINT", "constraint_id identifies more than one constraint in the selected sketch");

        if (selectedDimension.DimensionState != SketchDimensionalConstraint.DimensionStateType.Driving)
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "selected dimensional constraint is not Driving");
        Expression associated = selectedDimension.AssociatedExpression;
        if (associated == null)
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "selected Driving dimension has no AssociatedExpression");

        Expression[] expressions = part.Expressions.ToArray();
        if (expressions == null) throw new M2ModelException("MODEL_READ_FAILED", "Expressions.ToArray returned null");
        Expression partExpression = null;
        int expressionMatches = 0;
        foreach (Expression expr in expressions)
        {
            if (expr == null) throw new M2ModelException("MODEL_READ_FAILED", "expression collection contains null");
            if (expr.Tag == associated.Tag)
            {
                expressionMatches++;
                partExpression = expr;
            }
        }
        if (expressionMatches != 1 || partExpression == null ||
            !String.Equals(partExpression.Name, associated.Name, StringComparison.Ordinal))
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "AssociatedExpression is not a unique expression in the Work Part");
        if (partExpression.IsInterpartExpression)
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "interpart expressions are outside the supported edit scope");
        if (!String.Equals(partExpression.Type, "Number", StringComparison.OrdinalIgnoreCase))
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "selected Driving dimension expression must be numeric");

        Feature[] usingFeatures = partExpression.GetUsingFeatures();
        if (usingFeatures == null)
            throw new M2ModelException("MODEL_READ_FAILED", "GetUsingFeatures returned null");
        foreach (Feature usingFeat in usingFeatures)
        {
            if (usingFeat == null || usingFeat.OwningPart == null || usingFeat.OwningPart.Tag != part.Tag)
                throw new M2ModelException("UNSUPPORTED_PARAMETER", "associated expression is used outside the Work Part");
        }
        string unitSymbol = partExpression.Units != null && partExpression.Units.Abbreviation != null
            ? partExpression.Units.Abbreviation
            : "";
        if (String.IsNullOrEmpty(unitSymbol))
            throw new M2ModelException("UNIT_MISMATCH", "associated expression has no explicit unit");
        if (!IsFiniteNumericConstantExpression(partExpression))
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "selected expression must have a finite numeric right-hand side");

        Sketch.DimensionGeometry[] operands = selectedDimension.GetDimensionGeometry();
        if (operands == null || operands.Length == 0)
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "selected dimension has no measurable geometry operands");

        List<string> geometryRefs = new List<string>();
        List<string> signatureParts = new List<string>();
        foreach (Sketch.DimensionGeometry op in operands)
        {
            if (op.Geometry == null || op.Geometry.OwningPart == null || op.Geometry.OwningPart.Tag != part.Tag)
                throw new M2ModelException("UNSUPPORTED_PARAMETER", "selected dimension references missing or external geometry");
            string geomId = Ug11P2ReadSupport.RequiredJournalId(op.Geometry, "dimension geometry");
            geometryRefs.Add(Ug11P2ReadSupport.DimensionReference(op));
            signatureParts.Add(geomId + "|" + op.Geometry.GetType().Name + "|" + op.Geometry.Tag.ToString() + "|" +
                op.AssocType.ToString() + "|" + op.AssocValue.ToString(CultureInfo.InvariantCulture));
        }
        geometryRefs.Sort(StringComparer.Ordinal);
        signatureParts.Sort(StringComparer.Ordinal);

        string geometryKind;
        double measuredValue;
        Dictionary<string, object> geometryReadback;
        MeasureUg11SupportedDimension(selectedSketch, selectedDimension, partExpression, unitSymbol, operands,
            out geometryKind, out measuredValue, out geometryReadback);

        Ug11P2ReadSupport.EnsureFinite(partExpression.Value, "expression value");
        Ug11P2ReadSupport.EnsureFinite(measuredValue, "measured geometry value");

        string dimTypeText = selectedDimension.ConstraintType.ToString();
        bool requiresPositive = String.Equals(dimTypeText, "DiameterDim", StringComparison.Ordinal) ||
            String.Equals(dimTypeText, "RadiusDim", StringComparison.Ordinal) ||
            String.Equals(geometryKind, "HORIZONTAL_LINE_ENDPOINTS", StringComparison.Ordinal) ||
            String.Equals(geometryKind, "VERTICAL_LINE_ENDPOINTS", StringComparison.Ordinal);
        bool requiresNonNegative = String.Equals(geometryKind, "HORIZONTAL_ARC_CENTER_TO_POINT", StringComparison.Ordinal);
        string readbackSource = null;
        object rawReadbackSource;
        if (geometryReadback != null && geometryReadback.TryGetValue("readback_source", out rawReadbackSource))
            readbackSource = rawReadbackSource as string;
        string geomSig = String.Join(";", signatureParts.ToArray());
        if (!String.IsNullOrEmpty(readbackSource))
        {
            string sigReadback = readbackSource.StartsWith("computed_size", StringComparison.Ordinal)
                ? "computed_size"
                : readbackSource;
            geomSig = geomSig + ";readback=" + sigReadback;
        }

        string normalizedPartExprName = partExpression.Name == null
            ? null
            : partExpression.Name.Normalize(NormalizationForm.FormC);

        return new Ug11ParameterTarget
        {
            IsSketchTarget = true,
            RequiresPositiveValue = requiresPositive,
            RequiresNonNegativeValue = requiresNonNegative,
            Sketch = selectedSketch,
            Dimension = selectedDimension,
            TargetFeature = selectedSketch.Feature,
            Expression = partExpression,
            Unit = partExpression.Units,
            SketchId = sketchId,
            SketchFeatureId = Ug11P2ReadSupport.RequiredJournalId(selectedSketch.Feature, "sketch feature"),
            ConstraintId = constraintId,
            FeatureId = null,
            ExpressionName = normalizedPartExprName,
            ExpressionRightHandSide = partExpression.RightHandSide,
            UnitSymbol = unitSymbol,
            DimensionType = dimTypeText,
            DimensionState = selectedDimension.DimensionState.ToString(),
            GeometrySignature = geomSig,
            GeometryKind = geometryKind,
            GeometryRefs = geometryRefs,
            ExpressionValue = partExpression.Value,
            GeometryValue = measuredValue,
            GeometryReadback = geometryReadback
        };
    }

    private static Ug11ParameterTarget ResolveUg11FeatureOrExpressionTarget(Part part, string featureId, string expressionName)
    {
        bool hasFeatureId = !String.IsNullOrWhiteSpace(featureId);
        bool hasExprName = !String.IsNullOrWhiteSpace(expressionName);
        if (!hasFeatureId && !hasExprName)
            throw new M2ModelException("INVALID_REQUEST", "feature_id or expression_name is required");

        string requestedFeatureId = hasFeatureId ? featureId.Trim() : null;
        string normalizedExprName = hasExprName ? expressionName.Trim().Normalize(NormalizationForm.FormC) : null;

        Expression[] allExpressions = part.Expressions.ToArray();
        if (allExpressions == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Expressions.ToArray returned null");

        Feature targetFeature = null;
        if (hasFeatureId)
        {
            Feature[] features = part.Features.GetFeatures();
            if (features == null)
                throw new M2ModelException("MODEL_READ_FAILED", "part.Features.GetFeatures returned null");
            int featMatches = 0;
            foreach (Feature feat in features)
            {
                if (feat == null || String.IsNullOrEmpty(feat.JournalIdentifier)) continue;
                if (String.Equals(feat.JournalIdentifier, requestedFeatureId, StringComparison.Ordinal))
                {
                    featMatches++;
                    targetFeature = feat;
                }
            }
            if (featMatches == 0 || targetFeature == null)
                throw new M2ModelException("FEATURE_NOT_FOUND", "feature_id does not identify a feature in the Work Part");
            if (featMatches != 1)
                throw new M2ModelException("AMBIGUOUS_FEATURE", "feature_id is ambiguous in the Work Part");
            if (targetFeature.IsOccurrence || targetFeature.OwningPart == null || targetFeature.OwningPart.Tag != part.Tag)
                throw new M2ModelException("UNSUPPORTED_PARAMETER", "selected feature is external or an occurrence");
        }

        Expression selectedExpr = null;
        if (targetFeature != null)
        {
            Expression[] featExprs = targetFeature.GetExpressions();
            List<Expression> ownedFeatExprs = new List<Expression>();
            HashSet<Tag> seenTags = new HashSet<Tag>();
            if (featExprs != null)
            {
                foreach (Expression e in featExprs)
                {
                    if (e == null || !seenTags.Add(e.Tag)) continue;
                    ownedFeatExprs.Add(e);
                }
            }

            if (hasExprName)
            {
                foreach (Expression e in ownedFeatExprs)
                {
                    if (!String.IsNullOrEmpty(e.Name) &&
                        String.Equals(e.Name.Normalize(NormalizationForm.FormC), normalizedExprName, StringComparison.Ordinal))
                    {
                        if (selectedExpr != null)
                            throw new M2ModelException("AMBIGUOUS_PARAMETER", "expression_name is ambiguous on the selected feature");
                        selectedExpr = e;
                    }
                }
                if (selectedExpr == null)
                {
                    foreach (Expression e in allExpressions)
                    {
                        if (e == null || String.IsNullOrEmpty(e.Name)) continue;
                        if (!String.Equals(e.Name.Normalize(NormalizationForm.FormC), normalizedExprName, StringComparison.Ordinal))
                            continue;
                        Feature[] usingFeats = e.GetUsingFeatures();
                        if (usingFeats != null)
                        {
                            foreach (Feature ufFeat in usingFeats)
                            {
                                if (ufFeat != null && ufFeat.Tag == targetFeature.Tag)
                                {
                                    selectedExpr = e;
                                    break;
                                }
                            }
                        }
                        if (selectedExpr != null) break;
                    }
                }
                if (selectedExpr == null)
                    throw new M2ModelException("EXPRESSION_NOT_FOUND", "expression_name does not belong to the specified feature");
            }
            else
            {
                List<Expression> editable = new List<Expression>();
                foreach (Expression e in ownedFeatExprs)
                {
                    if (IsFiniteNumericConstantExpression(e))
                        editable.Add(e);
                }
                if (editable.Count == 0)
                    throw new M2ModelException("UNSUPPORTED_PARAMETER", "selected feature has no editable numeric constant expression");
                if (editable.Count > 1)
                    throw new M2ModelException("AMBIGUOUS_PARAMETER",
                        "selected feature has multiple editable numeric expressions; specify expression_name");
                selectedExpr = editable[0];
            }
        }
        else
        {
            int exprMatches = 0;
            foreach (Expression e in allExpressions)
            {
                if (e == null || String.IsNullOrEmpty(e.Name)) continue;
                if (String.Equals(e.Name.Normalize(NormalizationForm.FormC), normalizedExprName, StringComparison.Ordinal))
                {
                    exprMatches++;
                    selectedExpr = e;
                }
            }
            if (exprMatches == 0 || selectedExpr == null)
                throw new M2ModelException("EXPRESSION_NOT_FOUND", "expression_name does not identify an expression in the Work Part");
            if (exprMatches != 1)
                throw new M2ModelException("AMBIGUOUS_PARAMETER", "expression_name is ambiguous in the Work Part");
        }

        Expression partExpression = null;
        int tagMatches = 0;
        foreach (Expression expr in allExpressions)
        {
            if (expr == null) throw new M2ModelException("MODEL_READ_FAILED", "expression collection contains null");
            if (expr.Tag == selectedExpr.Tag)
            {
                tagMatches++;
                partExpression = expr;
            }
        }
        if (tagMatches != 1 || partExpression == null)
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "selected expression is not a unique expression in the Work Part");
        if (partExpression.IsInterpartExpression)
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "interpart expressions are outside the supported edit scope");
        if (!String.Equals(partExpression.Type, "Number", StringComparison.OrdinalIgnoreCase))
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "selected expression must be a Number expression");
        if (!IsFiniteNumericConstantExpression(partExpression))
            throw new M2ModelException("UNSUPPORTED_PARAMETER", "selected expression must have a finite plain numeric right-hand side");

        // Reject sketch-dimension expressions in feature/expression mode so they always go
        // through full Driving-state, geometry-readback, and sketch-solver verification.
        Sketch[] allSketches = part.Sketches.ToArray();
        if (allSketches != null)
        {
            foreach (Sketch sk in allSketches)
            {
                if (sk == null) continue;
                foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
                {
                    if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
                    SketchConstraint[] constraints = null;
                    try { constraints = sk.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type); }
                    catch { continue; }
                    if (constraints == null) continue;
                    foreach (SketchConstraint c in constraints)
                    {
                        SketchDimensionalConstraint dim = c as SketchDimensionalConstraint;
                        if (dim != null && dim.AssociatedExpression != null && dim.AssociatedExpression.Tag == partExpression.Tag)
                            throw new M2ModelException("UNSUPPORTED_PARAMETER",
                                "expression belongs to a sketch dimensional constraint; edit it using sketch_id and constraint_id");
                    }
                }
            }
        }

        Feature[] usingFeatures = partExpression.GetUsingFeatures();
        if (usingFeatures == null)
            throw new M2ModelException("MODEL_READ_FAILED", "GetUsingFeatures returned null");
        List<string> geometryRefs = new List<string>();
        HashSet<string> seenRefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (Feature usingFeat in usingFeatures)
        {
            if (usingFeat == null || usingFeat.OwningPart == null || usingFeat.OwningPart.Tag != part.Tag)
                throw new M2ModelException("UNSUPPORTED_PARAMETER", "selected expression is used outside the Work Part");
            string jid = usingFeat.JournalIdentifier;
            if (!String.IsNullOrEmpty(jid) && seenRefs.Add(jid))
                geometryRefs.Add(jid);
        }
        if (targetFeature != null && !String.IsNullOrEmpty(targetFeature.JournalIdentifier) &&
            seenRefs.Add(targetFeature.JournalIdentifier))
            geometryRefs.Add(targetFeature.JournalIdentifier);
        geometryRefs.Sort(StringComparer.Ordinal);

        string unitSymbol = partExpression.Units != null && partExpression.Units.Abbreviation != null
            ? partExpression.Units.Abbreviation
            : "";
        double exprValue = partExpression.Value;
        Ug11P2ReadSupport.EnsureFinite(exprValue, "expression value");

        string normalizedPartExprName = partExpression.Name == null
            ? null
            : partExpression.Name.Normalize(NormalizationForm.FormC);
        string geometryKind = targetFeature != null ? "FEATURE_EXPRESSION" : "PART_EXPRESSION";
        Dictionary<string, object> readback = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "kind", geometryKind },
            { "expression_name", normalizedPartExprName },
            { "expression_rhs", partExpression.RightHandSide },
            { "unit", unitSymbol },
            { "measured_value", Ug11P2ReadSupport.NumberText(exprValue) }
        };
        if (targetFeature != null)
        {
            readback["feature_id"] = targetFeature.JournalIdentifier;
            readback["feature_type"] = targetFeature.FeatureType ?? "UNKNOWN";
        }
        List<object> affectedBodies = CaptureAffectedBodyReadback(part, targetFeature, usingFeatures);
        if (affectedBodies.Count > 0)
            readback["affected_bodies"] = affectedBodies;

        string signature = (targetFeature != null ? targetFeature.Tag.ToString() : "EXPRESSION") + "|" +
            partExpression.Tag.ToString() + "|" + (normalizedPartExprName ?? "") + "|" + unitSymbol;

        return new Ug11ParameterTarget
        {
            IsSketchTarget = false,
            RequiresPositiveValue = false,
            RequiresNonNegativeValue = false,
            Sketch = null,
            Dimension = null,
            TargetFeature = targetFeature,
            Expression = partExpression,
            Unit = partExpression.Units,
            SketchId = null,
            SketchFeatureId = null,
            ConstraintId = null,
            FeatureId = targetFeature != null ? targetFeature.JournalIdentifier : null,
            ExpressionName = normalizedPartExprName,
            ExpressionRightHandSide = partExpression.RightHandSide,
            UnitSymbol = unitSymbol,
            DimensionType = targetFeature != null ? (targetFeature.FeatureType ?? "FEATURE_EXPRESSION") : "EXPRESSION",
            DimensionState = "Expression",
            GeometrySignature = signature,
            GeometryKind = geometryKind,
            GeometryRefs = geometryRefs,
            ExpressionValue = exprValue,
            GeometryValue = exprValue,
            GeometryReadback = readback
        };
    }

    private static List<object> CaptureAffectedBodyReadback(Part part, Feature targetFeature, Feature[] usingFeatures)
    {
        List<object> rows = new List<object>();
        HashSet<Tag> seenBodyTags = new HashSet<Tag>();
        List<Feature> feats = new List<Feature>();
        if (targetFeature != null) feats.Add(targetFeature);
        if (usingFeatures != null)
        {
            foreach (Feature ufFeat in usingFeatures)
                if (ufFeat != null) feats.Add(ufFeat);
        }
        List<Body> bodies = new List<Body>();
        foreach (Feature feat in feats)
        {
            Body[] featBodies = SimpleFeatureVerification.GetFeatureBodies(feat);
            if (featBodies == null) continue;
            foreach (Body b in featBodies)
            {
                if (b != null && seenBodyTags.Add(b.Tag))
                    bodies.Add(b);
            }
        }
        bodies.Sort(delegate(Body a, Body b) {
            return String.CompareOrdinal(a.JournalIdentifier ?? "", b.JournalIdentifier ?? "");
        });
        foreach (Body b in bodies)
        {
            Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal);
            item["journal_id"] = b.JournalIdentifier ?? "";
            item["is_solid"] = b.IsSolidBody;
            if (b.IsSolidBody)
            {
                MeasureBodies mass = null;
                try
                {
                    Unit[] units = new Unit[] {
                        part.UnitCollection.FindObject("SquareMilliMeter"),
                        part.UnitCollection.FindObject("CubicMilliMeter"),
                        part.UnitCollection.FindObject("Kilogram"),
                        part.UnitCollection.FindObject("MilliMeter"),
                        part.UnitCollection.FindObject("Newton")
                    };
                    mass = part.MeasureManager.NewMassProperties(units, 0.99, new Body[] { b });
                    if (mass != null && Ug11P2ReadSupport.IsFinite(mass.Volume))
                        item["volume_mm3"] = Ug11P2ReadSupport.NumberText(mass.Volume);
                }
                catch { }
                finally
                {
                    if (mass != null) { try { mass.Dispose(); } catch { } }
                }
            }
            rows.Add(item);
        }
        return rows;
    }

    private static void MeasureUg11SupportedDimension(Sketch sketch, SketchDimensionalConstraint dimension,
        Expression expression, string unitSymbol, Sketch.DimensionGeometry[] operands,
        out string kind, out double value, out Dictionary<string, object> readback)
    {
        kind = null;
        value = 0.0;
        readback = new Dictionary<string, object>(StringComparer.Ordinal);
        string constraintType = dimension.ConstraintType.ToString();
        bool isMm = String.Equals(unitSymbol, "mm", StringComparison.Ordinal);

        bool diameter = String.Equals(constraintType, "DiameterDim", StringComparison.Ordinal);
        if (isMm && (diameter || String.Equals(constraintType, "RadiusDim", StringComparison.Ordinal)) && operands.Length == 1)
        {
            Arc arc = operands[0].Geometry as Arc;
            if (arc != null && operands[0].AssocValue == 0)
            {
                double sweep = Math.Abs(arc.EndAngle - arc.StartAngle);
                double radius = arc.Radius;
                if (Ug11P2ReadSupport.NearlyEqual(sweep, 2.0 * Math.PI) && radius > 0.0)
                {
                    kind = diameter ? "DIAMETER_ARC" : "RADIUS_ARC";
                    value = diameter ? 2.0 * radius : radius;
                    readback.Add("kind", kind);
                    readback.Add("geometry_id", Ug11P2ReadSupport.RequiredJournalId(arc, "dimension arc"));
                    readback.Add("center", Ug11P2ReadSupport.PointList(arc.CenterPoint));
                    readback.Add("radius", Ug11P2ReadSupport.NumberText(radius));
                    readback.Add("measured_value", Ug11P2ReadSupport.NumberText(value));
                    return;
                }
            }
        }

        if (isMm && String.Equals(constraintType, "HorizontalDim", StringComparison.Ordinal) && operands.Length == 2)
        {
            Arc arc = null;
            NXOpen.Point point = null;
            foreach (Sketch.DimensionGeometry op in operands)
            {
                Arc candArc = op.Geometry as Arc;
                NXOpen.Point candPt = op.Geometry as NXOpen.Point;
                if (candArc != null && op.AssocType == Sketch.AssocType.ArcCenter && arc == null)
                    arc = candArc;
                else if (candPt != null && (op.AssocType == Sketch.AssocType.None || op.AssocType == Sketch.AssocType.Midpoint) &&
                    op.AssocValue == 0 && point == null)
                    point = candPt;
                else
                {
                    arc = null;
                    point = null;
                    break;
                }
            }
            if (arc != null && point != null)
            {
                Point3d center = arc.CenterPoint;
                Point3d reference = point.Coordinates;
                Matrix3x3 axes = sketch.Orientation.Element;
                double deltaX, deltaY, deltaNormal;
                ProjectOntoSketchAxes(center, reference, axes, out deltaX, out deltaY, out deltaNormal);
                if (Ug11P2ReadSupport.NearlyEqualTol(deltaNormal, 0.0, 1e-4))
                {
                    kind = "HORIZONTAL_ARC_CENTER_TO_POINT";
                    value = Math.Abs(deltaX);
                    readback.Add("kind", kind);
                    readback.Add("arc_id", Ug11P2ReadSupport.RequiredJournalId(arc, "dimension arc"));
                    readback.Add("point_id", Ug11P2ReadSupport.RequiredJournalId(point, "dimension reference point"));
                    readback.Add("arc_center", Ug11P2ReadSupport.PointList(center));
                    readback.Add("reference_point", Ug11P2ReadSupport.PointList(reference));
                    readback.Add("sketch_x_axis", Ug11P2ReadSupport.VectorList(axes.Xx, axes.Xy, axes.Xz));
                    readback.Add("projected_y_delta", Ug11P2ReadSupport.NumberText(deltaY));
                    readback.Add("measured_value", Ug11P2ReadSupport.NumberText(value));
                    return;
                }
            }
        }

        if (isMm && (String.Equals(constraintType, "HorizontalDim", StringComparison.Ordinal) ||
            String.Equals(constraintType, "VerticalDim", StringComparison.Ordinal)) && operands.Length == 2)
        {
            Line line = operands[0].Geometry as Line;
            if (line != null && operands[1].Geometry is Line && line.Tag == operands[1].Geometry.Tag)
            {
                bool start = false;
                bool end = false;
                foreach (Sketch.DimensionGeometry op in operands)
                {
                    if (op.AssocValue != 0) { start = false; end = false; break; }
                    if (op.AssocType == Sketch.AssocType.StartPoint && !start) start = true;
                    else if (op.AssocType == Sketch.AssocType.EndPoint && !end) end = true;
                    else { start = false; end = false; break; }
                }
                if (start && end)
                {
                    Point3d a = line.StartPoint;
                    Point3d b = line.EndPoint;
                    Matrix3x3 axes = sketch.Orientation.Element;
                    double deltaX, deltaY, deltaNormal;
                    ProjectOntoSketchAxes(a, b, axes, out deltaX, out deltaY, out deltaNormal);
                    if (Ug11P2ReadSupport.NearlyEqualTol(deltaNormal, 0.0, 1e-4))
                    {
                        bool isHoriz = String.Equals(constraintType, "HorizontalDim", StringComparison.Ordinal);
                        kind = isHoriz ? "HORIZONTAL_LINE_ENDPOINTS" : "VERTICAL_LINE_ENDPOINTS";
                        value = isHoriz ? Math.Abs(deltaX) : Math.Abs(deltaY);
                        readback.Add("kind", kind);
                        readback.Add("line_id", Ug11P2ReadSupport.RequiredJournalId(line, "dimension line"));
                        readback.Add("start", Ug11P2ReadSupport.PointList(a));
                        readback.Add("end", Ug11P2ReadSupport.PointList(b));
                        readback.Add("sketch_x_axis", Ug11P2ReadSupport.VectorList(axes.Xx, axes.Xy, axes.Xz));
                        readback.Add("sketch_y_axis", Ug11P2ReadSupport.VectorList(axes.Yx, axes.Yy, axes.Yz));
                        readback.Add("projected_delta_x", Ug11P2ReadSupport.NumberText(deltaX));
                        readback.Add("projected_delta_y", Ug11P2ReadSupport.NumberText(deltaY));
                        readback.Add("measurement_axis", isHoriz ? "x" : "y");
                        readback.Add("measured_value", Ug11P2ReadSupport.NumberText(value));
                        return;
                    }
                }
            }
        }

        // Generic fallback for all Driving numeric sketch dimensions (linear, angular, radius/diameter on partial arcs, etc.).
        double exprValue = expression.Value;
        double computedSize = 0.0;
        bool hasComputedSize = false;
        try
        {
            NXOpen.Annotations.Dimension assocDim = dimension.AssociatedDimension;
            if (assocDim != null)
            {
                double rawComputed = assocDim.ComputedSize;
                if (Ug11P2ReadSupport.IsFinite(rawComputed))
                {
                    computedSize = rawComputed;
                    hasComputedSize = true;
                }
            }
        }
        catch { hasComputedSize = false; }

        bool isDeg = IsDegreeUnitSymbol(unitSymbol);
        bool isRad = IsRadianUnitSymbol(unitSymbol);
        bool isAngular = constraintType.IndexOf("Angular", StringComparison.OrdinalIgnoreCase) >= 0 || isDeg || isRad;
        double degTol = Math.Max(1e-4, Math.Abs(exprValue) * 1e-6);
        double radTol = Math.Max(1e-6, Math.Abs(exprValue) * 1e-6);

        string readbackSource = "expression_value";
        value = exprValue;
        if (hasComputedSize)
        {
            double directTol = isDeg ? degTol : (isRad ? radTol : Ug11P2ReadSupport.ValueTolerance(computedSize, exprValue));
            if (Ug11P2ReadSupport.NearlyEqualTol(computedSize, exprValue, directTol))
            {
                value = computedSize;
                readbackSource = "computed_size";
            }
            else if (isAngular && isDeg &&
                Ug11P2ReadSupport.NearlyEqualTol(computedSize * (180.0 / Math.PI), exprValue, degTol))
            {
                value = computedSize * (180.0 / Math.PI);
                readbackSource = "computed_size_rad_to_deg";
            }
            else if (isAngular && isDeg &&
                Ug11P2ReadSupport.NearlyEqualTol(Math.Abs(computedSize * (180.0 / Math.PI)), Math.Abs(exprValue), degTol))
            {
                double magDeg = Math.Abs(computedSize * (180.0 / Math.PI));
                value = exprValue < 0.0 ? -magDeg : magDeg;
                readbackSource = "computed_size_rad_to_deg_signed";
            }
            else if (isAngular && isRad &&
                Ug11P2ReadSupport.NearlyEqualTol(computedSize * (Math.PI / 180.0), exprValue, radTol))
            {
                value = computedSize * (Math.PI / 180.0);
                readbackSource = "computed_size_deg_to_rad";
            }
            else if (isAngular && isRad &&
                Ug11P2ReadSupport.NearlyEqualTol(Math.Abs(computedSize * (Math.PI / 180.0)), Math.Abs(exprValue), radTol))
            {
                double magRad = Math.Abs(computedSize * (Math.PI / 180.0));
                value = exprValue < 0.0 ? -magRad : magRad;
                readbackSource = "computed_size_deg_to_rad_signed";
            }
            else if (Ug11P2ReadSupport.NearlyEqualTol(Math.Abs(computedSize), Math.Abs(exprValue), directTol))
            {
                value = exprValue < 0.0 ? -Math.Abs(computedSize) : Math.Abs(computedSize);
                readbackSource = "computed_size_signed";
            }
            else
            {
                throw new M2ModelException("UNSUPPORTED_PARAMETER",
                    "associated dimension ComputedSize does not match expression value");
            }
        }

        kind = "GENERIC_SKETCH_DIMENSION";
        readback.Add("kind", kind);
        readback.Add("constraint_type", constraintType);
        readback.Add("readback_source", readbackSource);
        readback.Add("geometry_measured", hasComputedSize);
        readback.Add("unit", unitSymbol ?? "");
        readback.Add("computed_size", hasComputedSize ? (object)Ug11P2ReadSupport.NumberText(computedSize) : null);
        readback.Add("measured_value", Ug11P2ReadSupport.NumberText(value));
    }

    private static void ProjectOntoSketchAxes(Point3d first, Point3d second, Matrix3x3 axes,
        out double deltaX, out double deltaY, out double deltaNormal)
    {
        double dx = second.X - first.X;
        double dy = second.Y - first.Y;
        double dz = second.Z - first.Z;
        deltaX = dx * axes.Xx + dy * axes.Xy + dz * axes.Xz;
        deltaY = dx * axes.Yx + dy * axes.Yy + dz * axes.Yz;
        deltaNormal = dx * axes.Zx + dy * axes.Zy + dz * axes.Zz;
    }

    private static void RequireSameParameterTarget(Ug11ParameterTarget expected, Ug11ParameterTarget actual)
    {
        if (expected == null || actual == null || expected.IsSketchTarget != actual.IsSketchTarget ||
            expected.Expression == null || actual.Expression == null ||
            expected.Expression.Tag != actual.Expression.Tag ||
            !String.Equals(expected.ExpressionName, actual.ExpressionName, StringComparison.Ordinal) ||
            !String.Equals(expected.GeometryKind, actual.GeometryKind, StringComparison.Ordinal) ||
            !String.Equals(expected.GeometrySignature, actual.GeometrySignature, StringComparison.Ordinal))
            throw new M2ModelException("STALE_PARAMETER", "target parameter, expression, or association changed");

        if (expected.IsSketchTarget)
        {
            if (expected.Sketch == null || actual.Sketch == null || expected.Sketch.Tag != actual.Sketch.Tag ||
                expected.Dimension == null || actual.Dimension == null || expected.Dimension.Tag != actual.Dimension.Tag ||
                !String.Equals(expected.DimensionType, actual.DimensionType, StringComparison.Ordinal) ||
                !String.Equals(expected.DimensionState, actual.DimensionState, StringComparison.Ordinal) ||
                !Ug11P2ReadSupport.StringListsEqual(expected.GeometryRefs, actual.GeometryRefs))
                throw new M2ModelException("STALE_PARAMETER", "target dimension, expression, or operand association changed");
        }
        else
        {
            if ((expected.TargetFeature == null) != (actual.TargetFeature == null))
                throw new M2ModelException("STALE_PARAMETER", "target feature association changed");
            if (expected.TargetFeature != null && expected.TargetFeature.Tag != actual.TargetFeature.Tag)
                throw new M2ModelException("STALE_PARAMETER", "target feature tag changed");
        }
    }

    private static void CollectDependentExpressions(Part part, Expression rootExpr,
        out HashSet<string> depNames, out Dictionary<string, string> depRhsBefore, out List<Expression> depExpressions)
    {
        depNames = new HashSet<string>(StringComparer.Ordinal);
        depRhsBefore = new Dictionary<string, string>(StringComparer.Ordinal);
        depExpressions = new List<Expression>();
        if (part == null || rootExpr == null) return;

        HashSet<Tag> visitedTags = new HashSet<Tag>();
        visitedTags.Add(rootExpr.Tag);
        Queue<Expression> queue = new Queue<Expression>();
        queue.Enqueue(rootExpr);
        while (queue.Count > 0)
        {
            Expression current = queue.Dequeue();
            Expression[] refs = null;
            try { refs = current.GetReferencingExpressions(); }
            catch { refs = null; }
            if (refs == null) continue;
            foreach (Expression r in refs)
            {
                if (r == null || !visitedTags.Add(r.Tag)) continue;
                if (String.IsNullOrEmpty(r.Name)) continue;
                string norm = r.Name.Normalize(NormalizationForm.FormC);
                depNames.Add(norm);
                depRhsBefore[norm] = r.RightHandSide;
                depExpressions.Add(r);
                queue.Enqueue(r);
            }
        }
    }

    private static bool DependentExpressionRhsUnchanged(List<object> expressions, Dictionary<string, string> expectedRhsByName)
    {
        if (expectedRhsByName == null || expectedRhsByName.Count == 0) return true;
        if (expressions == null) return false;
        Dictionary<string, string> actualByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (object item in expressions)
        {
            Dictionary<string, object> e = (Dictionary<string, object>)item;
            string name = (string)e["name"];
            actualByName[name] = (string)e["right_hand_side"];
        }
        foreach (KeyValuePair<string, string> kv in expectedRhsByName)
        {
            string actualRhs;
            if (!actualByName.TryGetValue(kv.Key, out actualRhs) ||
                !String.Equals(actualRhs, kv.Value, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static void AddSeedFeature(List<Feature> seeds, HashSet<string> drivenFeatureIds, Feature feat)
    {
        if (feat == null) return;
        string fid = feat.JournalIdentifier;
        if (!String.IsNullOrEmpty(fid))
            drivenFeatureIds.Add(fid);
        for (int i = 0; i < seeds.Count; i++)
        {
            if (seeds[i] != null && seeds[i].Tag == feat.Tag) return;
        }
        seeds.Add(feat);
    }

    private static void CollectExpressionUsingSeedFeatures(Part part, Expression expr,
        List<Feature> seeds, HashSet<string> drivenFeatureIds)
    {
        if (part == null || expr == null) return;
        try
        {
            Feature[] usingFeats = expr.GetUsingFeatures();
            if (usingFeats != null)
            {
                foreach (Feature feat in usingFeats)
                    AddSeedFeature(seeds, drivenFeatureIds, feat);
            }
        }
        catch { }

        Sketch[] sketches = null;
        try { sketches = part.Sketches.ToArray(); }
        catch { sketches = null; }
        if (sketches == null) return;
        foreach (Sketch sk in sketches)
        {
            if (sk == null || sk.Feature == null) continue;
            bool usesExpr = false;
            foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
            {
                if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
                SketchConstraint[] constraints = null;
                try { constraints = sk.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type); }
                catch { continue; }
                if (constraints == null) continue;
                foreach (SketchConstraint c in constraints)
                {
                    SketchDimensionalConstraint dim = c as SketchDimensionalConstraint;
                    if (dim != null && dim.AssociatedExpression != null && dim.AssociatedExpression.Tag == expr.Tag)
                    {
                        usesExpr = true;
                        break;
                    }
                }
                if (usesExpr) break;
            }
            if (usesExpr)
                AddSeedFeature(seeds, drivenFeatureIds, sk.Feature);
        }
    }

    private static void CollectDownstreamGraph(Part part, Feature rootFeature,
        out HashSet<string> downstreamFeatures, out HashSet<string> downstreamBodyTags, out HashSet<string> downstreamSketchIds)
    {
        List<Feature> seeds = new List<Feature>();
        if (rootFeature != null) seeds.Add(rootFeature);
        CollectDownstreamGraph(part, seeds, out downstreamFeatures, out downstreamBodyTags, out downstreamSketchIds);
    }

    private static void CollectDownstreamGraph(Part part, List<Feature> seedFeatures,
        out HashSet<string> downstreamFeatures, out HashSet<string> downstreamBodyTags, out HashSet<string> downstreamSketchIds)
    {
        downstreamFeatures = new HashSet<string>(StringComparer.Ordinal);
        downstreamBodyTags = new HashSet<string>(StringComparer.Ordinal);
        downstreamSketchIds = new HashSet<string>(StringComparer.Ordinal);
        if (seedFeatures == null || seedFeatures.Count == 0) return;

        Dictionary<Tag, List<Feature>> reverseChildrenByParentTag = new Dictionary<Tag, List<Feature>>();
        Feature[] allFeatures = part.Features.GetFeatures();
        if (allFeatures != null)
        {
            foreach (Feature candidate in allFeatures)
            {
                if (candidate == null) continue;
                Feature[] parents = candidate.GetParents();
                if (parents == null) continue;
                foreach (Feature parent in parents)
                {
                    if (parent == null) continue;
                    List<Feature> list;
                    if (!reverseChildrenByParentTag.TryGetValue(parent.Tag, out list))
                    {
                        list = new List<Feature>();
                        reverseChildrenByParentTag.Add(parent.Tag, list);
                    }
                    list.Add(candidate);
                }
            }
        }

        UFSession uf = UFSession.GetUFSession();
        Sketch[] allSketches = part.Sketches.ToArray();
        Queue<Feature> queue = new Queue<Feature>();
        foreach (Feature seed in seedFeatures)
            if (seed != null) queue.Enqueue(seed);
        bool discoveredNew = true;
        while (discoveredNew)
        {
            discoveredNew = false;
            while (queue.Count > 0)
            {
                Feature feat = queue.Dequeue();
                if (feat == null) continue;
                string fid = Ug11P2ReadSupport.RequiredJournalId(feat, "feature");
                if (!downstreamFeatures.Add(fid)) continue;
                bool addedBodyFromBodyFeature = false;
                BodyFeature bf = feat as BodyFeature;
                if (bf != null)
                {
                    Body[] bodies = bf.GetBodies();
                    if (bodies != null && bodies.Length > 0)
                    {
                        foreach (Body b in bodies)
                        {
                            if (b != null)
                            {
                                downstreamBodyTags.Add(b.Tag.ToString());
                                addedBodyFromBodyFeature = true;
                            }
                        }
                        if (Ug11P2ReadSupport.IsMirrorFeature(feat) && addedBodyFromBodyFeature && allFeatures != null)
                        {
                            HashSet<Tag> mirrorBodyTags = new HashSet<Tag>();
                            foreach (Body mb in bodies)
                                if (mb != null) mirrorBodyTags.Add(mb.Tag);
                            HashSet<Tag> mirrorParentTags = new HashSet<Tag>();
                            Feature[] mirrorParents = feat.GetParents();
                            if (mirrorParents != null)
                                foreach (Feature mp in mirrorParents)
                                    if (mp != null) mirrorParentTags.Add(mp.Tag);
                            foreach (Feature candidate in allFeatures)
                            {
                                if (candidate == null || candidate.Tag.Equals(feat.Tag) ||
                                    mirrorParentTags.Contains(candidate.Tag))
                                    continue;
                                BodyFeature candBodyFeat = candidate as BodyFeature;
                                if (candBodyFeat == null) continue;
                                Body[] candBodies = candBodyFeat.GetBodies();
                                if (candBodies == null) continue;
                                foreach (Body cb in candBodies)
                                {
                                    if (cb != null && mirrorBodyTags.Contains(cb.Tag))
                                    {
                                        queue.Enqueue(candidate);
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                if (!addedBodyFromBodyFeature)
                {
                    try
                    {
                        Tag featBodyTag;
                        uf.Modl.AskFeatBody(feat.Tag, out featBodyTag);
                        if (featBodyTag != Tag.Null)
                            downstreamBodyTags.Add(featBodyTag.ToString());
                    }
                    catch { }
                }
                PatternFeature patternFeat = feat as PatternFeature;
                InstanceFeature instanceFeat = feat as InstanceFeature;
                if (patternFeat != null || instanceFeat != null)
                {
                    Feature[] contained = patternFeat != null
                        ? patternFeat.GetAllContainedFeatures()
                        : instanceFeat.GetAllContainedFeatures();
                    if (contained != null)
                    {
                        foreach (Feature c in contained)
                            if (c != null) queue.Enqueue(c);
                    }
                    Body[] assocBodies = patternFeat != null
                        ? patternFeat.GetAssociatedBodies()
                        : instanceFeat.GetAssociatedBodies();
                    if (assocBodies != null)
                    {
                        foreach (Body b in assocBodies)
                            if (b != null) downstreamBodyTags.Add(b.Tag.ToString());
                    }
                    if (patternFeat != null && allFeatures != null)
                    {
                        HashSet<Tag> patternBodyTags = new HashSet<Tag>();
                        if (assocBodies != null)
                        {
                            foreach (Body pb in assocBodies)
                                if (pb != null) patternBodyTags.Add(pb.Tag);
                        }
                        HashSet<Tag> patternParentTags = new HashSet<Tag>();
                        Feature[] patternParents = feat.GetParents();
                        if (patternParents != null)
                        {
                            foreach (Feature pp in patternParents)
                                if (pp != null) patternParentTags.Add(pp.Tag);
                        }
                        foreach (Feature candidate in allFeatures)
                        {
                            if (candidate == null || candidate.Tag.Equals(feat.Tag))
                                continue;
                            Feature container = candidate.ContainerFeature as Feature;
                            if (container != null && container.Tag.Equals(feat.Tag))
                            {
                                queue.Enqueue(candidate);
                                continue;
                            }
                            if (patternBodyTags.Count == 0 || patternParentTags.Contains(candidate.Tag))
                                continue;
                            BodyFeature candBodyFeat = candidate as BodyFeature;
                            if (candBodyFeat == null) continue;
                            Body[] candBodies = candBodyFeat.GetBodies();
                            if (candBodies == null) continue;
                            foreach (Body cb in candBodies)
                            {
                                if (cb != null && patternBodyTags.Contains(cb.Tag))
                                {
                                    queue.Enqueue(candidate);
                                    break;
                                }
                            }
                        }
                    }
                }
                Feature[] children = feat.GetChildren();
                if (children != null)
                {
                    foreach (Feature child in children)
                        if (child != null) queue.Enqueue(child);
                }
                List<Feature> reverseChildren;
                if (reverseChildrenByParentTag.TryGetValue(feat.Tag, out reverseChildren))
                {
                    foreach (Feature child in reverseChildren)
                        if (child != null) queue.Enqueue(child);
                }
            }

            if (allSketches != null)
            {
                foreach (Sketch sk in allSketches)
                {
                    if (sk == null || sk.Feature == null) continue;
                    string skFeatId = Ug11P2ReadSupport.RequiredJournalId(sk.Feature, "sketch feature");
                    bool alreadyInFeatures = downstreamFeatures.Contains(skFeatId);
                    bool isDownstream = alreadyInFeatures;
                    if (!isDownstream)
                    {
                        List<string> ancestors = Ug11P2ReadSupport.AncestorFeatureIds(sk.Feature);
                        foreach (string anc in ancestors)
                        {
                            if (downstreamFeatures.Contains(anc)) { isDownstream = true; break; }
                        }
                    }
                    if (isDownstream)
                    {
                        downstreamSketchIds.Add(Ug11P2ReadSupport.RequiredJournalId(sk, "sketch"));
                        if (!alreadyInFeatures)
                        {
                            queue.Enqueue(sk.Feature);
                            discoveredNew = true;
                        }
                    }
                }
            }
        }
    }

    private static string SafePartLeafName(string path)
    {
        if (String.IsNullOrWhiteSpace(path)) return "";
        try
        {
            string name = Path.GetFileName(path.Trim());
            if (String.IsNullOrEmpty(name)) return "";
            if (!name.EndsWith(".prt", StringComparison.OrdinalIgnoreCase))
                name = name + ".prt";
            return name;
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static void RequireM4SubtractEditsSupported(Part work, List<Feature> seedFeatures)
    {
        if (work == null || seedFeatures == null || seedFeatures.Count == 0) return;
        HashSet<Tag> seedFeatureTags = new HashSet<Tag>();
        foreach (Feature seed in seedFeatures)
        {
            if (seed != null && seed.Tag != Tag.Null)
                seedFeatureTags.Add(seed.Tag);
        }
        if (seedFeatureTags.Count == 0) return;

        HashSet<string> supportBodies = new HashSet<string>(StringComparer.Ordinal);
        Sketch[] sketches = work.Sketches.ToArray();
        if (sketches == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Sketches.ToArray returned null while checking M4 contour edits");
        foreach (Sketch sk in sketches)
        {
            if (sk == null || sk.Feature == null) continue;
            string selVal, bodyVal, domVal, bmVal;
            if (Ug11P2ReadSupport.TryReadM4SelectorMetadata(sk.Feature, out selVal,
                out bodyVal, out domVal, out bmVal))
            {
                if (!Ug11P2ReadSupport.HasCompleteM4SelectorMetadata(selVal, bodyVal, domVal, bmVal))
                    throw new M2ModelException("M4_FACE_ASSOCIATION_INVALID", "sketch has incomplete M4 support metadata");
                supportBodies.Add(bodyVal);
            }
        }
        if (supportBodies.Count == 0) return;

        Feature[] features = work.Features.GetFeatures();
        if (features == null)
            throw new M2ModelException("MODEL_READ_FAILED", "feature history returned null while checking M4 contour edits");
        foreach (Feature feature in features)
        {
            if (feature == null) continue;
            string featureType = feature.FeatureType ?? String.Empty;
            bool isExtrude = String.Equals(featureType, "EXTRUDE", StringComparison.Ordinal);
            bool isRevolve = String.Equals(featureType, "SWP104", StringComparison.Ordinal) ||
                String.Equals(featureType, "REVOLVE", StringComparison.Ordinal) ||
                (feature is Revolve);
            BooleanFeature booleanFeature = feature as BooleanFeature;
            if (booleanFeature != null)
            {
                RequireM4BooleanSubtractEditSupported(work, features, booleanFeature, seedFeatureTags, supportBodies);
                continue;
            }
            if (!isExtrude && !isRevolve) continue;
            string featureLabel = isExtrude ? "Extrude" : "Revolve";
            bool affectsSubtractFeature = seedFeatureTags.Contains(feature.Tag);
            if (!affectsSubtractFeature)
            {
                Feature[] parents = feature.GetParents();
                if (parents == null)
                    throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                        "an existing " + featureLabel + " has unreadable sketch parents");
                foreach (Feature parent in parents)
                {
                    if (parent != null && seedFeatureTags.Contains(parent.Tag))
                    {
                        affectsSubtractFeature = true;
                        break;
                    }
                }
            }
            if (!affectsSubtractFeature) continue;

            bool isSubtractOnSupportBody;
            try
            {
                isSubtractOnSupportBody = Ug11P2ReadSupport.ReadWithUndoMark(work, "PARAMETER_ANALYSIS_STATE_UNKNOWN", delegate
                {
                    if (isExtrude)
                    {
                        ExtrudeBuilder builder = null;
                        try
                        {
                            builder = work.Features.CreateExtrudeBuilder(feature);
                            if (builder == null || builder.BooleanOperation == null)
                                throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                                    "M4 cannot inspect BooleanOperation on an Extrude owned by the edited Sketch");
                            if (builder.BooleanOperation.Type != NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Subtract)
                                return false;
                            Body[] targets = builder.BooleanOperation.GetTargetBodies();
                            if (targets == null || targets.Length == 0)
                                throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                                    "M4 cannot resolve Subtract target bodies on an Extrude owned by the edited Sketch");
                            foreach (Body target in targets)
                            {
                                if (target == null)
                                    throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                                        "M4 encountered a null Subtract target body on an Extrude owned by the edited Sketch");
                                if (supportBodies.Contains(Ug11P2ReadSupport.RequiredJournalId(target, "M4 subtract target body")))
                                    return true;
                            }
                            return false;
                        }
                        finally
                        {
                            if (builder != null)
                            {
                                try { builder.Destroy(); }
                                catch (Exception ex)
                                {
                                    throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN",
                                        "M4 ExtrudeBuilder cleanup failed (" + ex.GetType().Name + ")");
                                }
                            }
                        }
                    }
                    else
                    {
                        RevolveBuilder builder = null;
                        try
                        {
                            builder = work.Features.CreateRevolveBuilder(feature);
                            if (builder == null || builder.BooleanOperation == null)
                                throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                                    "M4 cannot inspect BooleanOperation on a Revolve owned by the edited Sketch");
                            if (builder.BooleanOperation.Type != NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Subtract)
                                return false;
                            Body[] targets = builder.BooleanOperation.GetTargetBodies();
                            if (targets == null || targets.Length == 0)
                                throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                                    "M4 cannot resolve Subtract target bodies on a Revolve owned by the edited Sketch");
                            foreach (Body target in targets)
                            {
                                if (target == null)
                                    throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                                        "M4 encountered a null Subtract target body on a Revolve owned by the edited Sketch");
                                if (supportBodies.Contains(Ug11P2ReadSupport.RequiredJournalId(target, "M4 subtract target body")))
                                    return true;
                            }
                            return false;
                        }
                        finally
                        {
                            if (builder != null)
                            {
                                try { builder.Destroy(); }
                                catch (Exception ex)
                                {
                                    throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN",
                                        "M4 RevolveBuilder cleanup failed (" + ex.GetType().Name + ")");
                                }
                            }
                        }
                    }
                });
            }
            catch (M2ModelException ex)
            {
                if (String.Equals(ex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                    String.Equals(ex.Code, "M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED", StringComparison.Ordinal))
                    throw;
                throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN",
                    "M4 cannot safely inspect an existing support-body Subtract contour (" + ex.Code + ")");
            }
            catch (Exception ex)
            {
                throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN",
                    "M4 cannot safely inspect an existing support-body Subtract contour (" + ex.GetType().Name + ")");
            }
            if (isSubtractOnSupportBody)
                throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                    "M4 permits upstream create/unite support changes, but refuses edits to an existing Subtract profile on the supported body because merged face-domain changes are not verified");
        }
    }

    private sealed class M4BooleanReadback
    {
        internal bool IsSubtractOrIntersect;
        internal List<Tag> TargetBodyTags;
        internal List<string> TargetBodyIds;
        internal List<Tag> ToolBodyTags;
        internal List<string> ToolBodyIds;
    }

    private static void RequireM4BooleanSubtractEditSupported(Part work, Feature[] allFeatures,
        BooleanFeature booleanFeature, HashSet<Tag> seedFeatureTags, HashSet<string> supportBodies)
    {
        HashSet<Tag> booleanAncestors = CollectFeatureSelfAndAncestorTags(booleanFeature);
        if (!TagSetsIntersect(booleanAncestors, seedFeatureTags))
            return;

        M4BooleanReadback readback;
        try
        {
            readback = Ug11P2ReadSupport.ReadWithUndoMark(work, "PARAMETER_ANALYSIS_STATE_UNKNOWN", delegate
            {
                BooleanBuilder builder = null;
                try
                {
                    builder = work.Features.CreateBooleanBuilder(booleanFeature);
                    if (builder == null)
                        throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                            "M4 cannot inspect BooleanBuilder on a BooleanFeature downstream of the edited Sketch");
                    M4BooleanReadback data = new M4BooleanReadback
                    {
                        TargetBodyTags = new List<Tag>(),
                        TargetBodyIds = new List<string>(),
                        ToolBodyTags = new List<Tag>(),
                        ToolBodyIds = new List<string>()
                    };
                    if (builder.Operation != Feature.BooleanType.Subtract &&
                        builder.Operation != Feature.BooleanType.Intersect)
                    {
                        data.IsSubtractOrIntersect = false;
                        return data;
                    }
                    data.IsSubtractOrIntersect = true;

                    Body[] targets = builder.Targets == null ? null : builder.Targets.GetArray();
                    if (targets == null || targets.Length == 0)
                        throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                            "M4 cannot resolve target bodies on a Boolean Subtract/Intersect feature");
                    foreach (Body target in targets)
                    {
                        if (target == null)
                            throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                                "M4 encountered a null target body on a Boolean Subtract/Intersect feature");
                        data.TargetBodyTags.Add(target.Tag);
                        data.TargetBodyIds.Add(Ug11P2ReadSupport.RequiredJournalId(target, "M4 boolean target body"));
                    }

                    if (builder.ToolBodyCollector != null)
                    {
                        TaggedObject[] rawTools = builder.ToolBodyCollector.GetObjects();
                        if (rawTools == null || rawTools.Length == 0)
                            throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                                "M4 cannot resolve tool collector bodies on a Boolean Subtract/Intersect feature");
                        foreach (TaggedObject rawTool in rawTools)
                        {
                            Body tool = rawTool as Body;
                            if (tool == null)
                                throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                                    "M4 encountered a non-Body tool in a Boolean Subtract/Intersect collector");
                            data.ToolBodyTags.Add(tool.Tag);
                            data.ToolBodyIds.Add(Ug11P2ReadSupport.RequiredJournalId(tool, "M4 boolean tool body"));
                        }
                    }
                    else
                    {
                        DisplayableObject[] rawTools = builder.Tools == null ? null : builder.Tools.GetArray();
                        if (rawTools == null || rawTools.Length == 0)
                            throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                                "M4 cannot resolve tool bodies on a Boolean Subtract/Intersect feature");
                        foreach (DisplayableObject rawTool in rawTools)
                        {
                            Body tool = rawTool as Body;
                            if (tool == null)
                                throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                                    "M4 encountered a non-Body tool on a Boolean Subtract/Intersect feature");
                            data.ToolBodyTags.Add(tool.Tag);
                            data.ToolBodyIds.Add(Ug11P2ReadSupport.RequiredJournalId(tool, "M4 boolean tool body"));
                        }
                    }
                    return data;
                }
                finally
                {
                    if (builder != null)
                    {
                        try { builder.Destroy(); }
                        catch (Exception ex)
                        {
                            throw new Ug11BooleanBuilderCleanupException(
                                "M4 BooleanBuilder cleanup failed (" + ex.GetType().Name + ")", ex);
                        }
                    }
                }
            });
        }
        catch (Ug11BooleanBuilderCleanupException ex)
        {
            throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN", ex.Message);
        }
        catch (M2ModelException ex)
        {
            if (String.Equals(ex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                String.Equals(ex.Code, "M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED", StringComparison.Ordinal))
                throw;
            throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN",
                "M4 cannot safely inspect an existing support-body Boolean Subtract/Intersect feature (" + ex.Code + ")");
        }
        catch (Exception ex)
        {
            throw new M2ModelException("PARAMETER_ANALYSIS_STATE_UNKNOWN",
                "M4 cannot safely inspect an existing support-body Boolean Subtract/Intersect feature (" + ex.GetType().Name + ")");
        }

        if (!readback.IsSubtractOrIntersect)
            return;

        bool targetsSupportBody = false;
        foreach (string targetId in readback.TargetBodyIds)
        {
            if (supportBodies.Contains(targetId)) { targetsSupportBody = true; break; }
        }
        if (!targetsSupportBody)
        {
            Body[] outputBodies = booleanFeature.GetBodies();
            if (outputBodies == null)
                throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                    "an existing Boolean Subtract/Intersect feature has unreadable output bodies");
            foreach (Body outputBody in outputBodies)
            {
                if (outputBody == null)
                    throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                        "M4 encountered a null output body on a Boolean Subtract/Intersect feature");
                string outputBodyId = Ug11P2ReadSupport.RequiredJournalId(outputBody, "M4 boolean output body");
                if (supportBodies.Contains(outputBodyId)) { targetsSupportBody = true; break; }
            }
        }
        if (!targetsSupportBody)
            return;

        if (seedFeatureTags.Contains(booleanFeature.Tag))
            throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                "M4 permits upstream create/unite support changes, but refuses direct edits to a Boolean Subtract/Intersect feature on the supported body because merged face-domain changes are not verified");

        Feature[] directParents = booleanFeature.GetParents();
        if (directParents == null)
            throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                "an existing Boolean Subtract/Intersect feature has unreadable parents");

        HashSet<Tag> targetTagSet = new HashSet<Tag>(readback.TargetBodyTags);
        HashSet<string> targetIdSet = new HashSet<string>(readback.TargetBodyIds, StringComparer.Ordinal);
        HashSet<Tag> toolTagSet = new HashSet<Tag>(readback.ToolBodyTags);
        HashSet<string> toolIdSet = new HashSet<string>(readback.ToolBodyIds, StringComparer.Ordinal);

        Dictionary<Tag, Feature> featuresByTag = new Dictionary<Tag, Feature>();
        HashSet<Tag> targetCreators = new HashSet<Tag>();
        HashSet<Tag> toolCreators = new HashSet<Tag>();
        UFSession uf = UFSession.GetUFSession();

        foreach (Tag targetTag in targetTagSet)
        {
            try
            {
                Tag[] bodyFeats;
                uf.Modl.AskBodyFeats(targetTag, out bodyFeats);
                if (bodyFeats != null)
                {
                    foreach (Tag featTag in bodyFeats)
                        if (featTag != Tag.Null && !featTag.Equals(booleanFeature.Tag) &&
                            booleanAncestors.Contains(featTag))
                            targetCreators.Add(featTag);
                }
            }
            catch { }
        }

        foreach (Tag toolTag in toolTagSet)
        {
            try
            {
                Tag[] bodyFeats;
                uf.Modl.AskBodyFeats(toolTag, out bodyFeats);
                if (bodyFeats != null)
                {
                    foreach (Tag featTag in bodyFeats)
                        if (featTag != Tag.Null && !featTag.Equals(booleanFeature.Tag) &&
                            booleanAncestors.Contains(featTag))
                            toolCreators.Add(featTag);
                }
            }
            catch { }
        }

        foreach (Feature candidate in allFeatures)
        {
            if (candidate == null) continue;
            featuresByTag[candidate.Tag] = candidate;
            if (candidate.Tag.Equals(booleanFeature.Tag) || !booleanAncestors.Contains(candidate.Tag)) continue;
            string cid = candidate.JournalIdentifier;
            if (!String.IsNullOrEmpty(cid) && toolIdSet.Contains(cid))
                toolCreators.Add(candidate.Tag);
            if (!String.IsNullOrEmpty(cid) && targetIdSet.Contains(cid))
                targetCreators.Add(candidate.Tag);
            BodyFeature bf = candidate as BodyFeature;
            if (bf != null)
            {
                Body[] bodies = bf.GetBodies();
                if (bodies != null)
                {
                    foreach (Body body in bodies)
                    {
                        if (body == null) continue;
                        if (toolTagSet.Contains(body.Tag))
                            toolCreators.Add(candidate.Tag);
                        if (targetTagSet.Contains(body.Tag))
                            targetCreators.Add(candidate.Tag);
                    }
                }
            }
        }

        HashSet<Tag> initialTargetCreators = new HashSet<Tag>(targetCreators);
        HashSet<Tag> initialToolCreators = new HashSet<Tag>(toolCreators);
        foreach (Feature parent in directParents)
        {
            if (parent == null) continue;
            HashSet<Tag> branchAncestors = CollectFeatureSelfAndAncestorTags(parent);
            bool isToolBranch = TagSetsIntersect(branchAncestors, initialToolCreators);
            bool isTargetBranch = TagSetsIntersect(branchAncestors, initialTargetCreators);
            if (isToolBranch)
                toolCreators.Add(parent.Tag);
            if (isTargetBranch)
                targetCreators.Add(parent.Tag);
            if (!isToolBranch && !isTargetBranch)
                toolCreators.Add(parent.Tag);
        }

        HashSet<Tag> pureTargetCreators = new HashSet<Tag>(targetCreators);
        pureTargetCreators.ExceptWith(toolCreators);

        foreach (Tag seedTag in seedFeatureTags)
        {
            if (ReachesTagWithoutExpandingThrough(featuresByTag, toolCreators, pureTargetCreators, seedTag))
                throw new M2ModelException("M4_SUBTRACT_CONTOUR_EDIT_UNSUPPORTED",
                    "M4 permits upstream create/unite support changes, but refuses edits to a feature or sketch driving a Boolean Subtract/Intersect tool body on the supported body because merged face-domain changes are not verified");
        }
    }

    private static HashSet<Tag> CollectFeatureSelfAndAncestorTags(Feature root)
    {
        HashSet<Tag> visited = new HashSet<Tag>();
        if (root == null) return visited;
        Queue<Feature> queue = new Queue<Feature>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            Feature current = queue.Dequeue();
            if (current == null || !visited.Add(current.Tag)) continue;
            Feature[] parents = current.GetParents();
            if (parents == null) continue;
            foreach (Feature parent in parents)
                if (parent != null) queue.Enqueue(parent);
        }
        return visited;
    }

    private static bool TagSetsIntersect(HashSet<Tag> left, HashSet<Tag> right)
    {
        if (left == null || right == null) return false;
        foreach (Tag tag in left)
            if (right.Contains(tag)) return true;
        return false;
    }

    private static bool ReachesTagWithoutExpandingThrough(Dictionary<Tag, Feature> featuresByTag,
        HashSet<Tag> startTags, HashSet<Tag> stopTags, Tag targetTag)
    {
        if (startTags == null || targetTag == Tag.Null) return false;
        HashSet<Tag> visited = new HashSet<Tag>();
        Queue<Feature> queue = new Queue<Feature>();
        foreach (Tag startTag in startTags)
        {
            if (startTag == Tag.Null || !visited.Add(startTag)) continue;
            if (startTag.Equals(targetTag)) return true;
            if (stopTags != null && stopTags.Contains(startTag)) continue;
            Feature startFeature;
            if (featuresByTag.TryGetValue(startTag, out startFeature) && startFeature != null)
                queue.Enqueue(startFeature);
        }
        while (queue.Count > 0)
        {
            Feature current = queue.Dequeue();
            if (current == null) continue;
            Feature[] parents = current.GetParents();
            if (parents == null) continue;
            foreach (Feature parent in parents)
            {
                if (parent == null) continue;
                Tag parentTag = parent.Tag;
                if (parentTag == Tag.Null || !visited.Add(parentTag)) continue;
                if (parentTag.Equals(targetTag)) return true;
                if (stopTags != null && stopTags.Contains(parentTag)) continue;
                queue.Enqueue(parent);
            }
        }
        return false;
    }

    private static List<object> ProjectStructuralHistory(List<object> features)
    {
        List<object> result = new List<object>(features.Count);
        foreach (object item in features)
        {
            Dictionary<string, object> f = (Dictionary<string, object>)item;
            result.Add(new Dictionary<string, object>(StringComparer.Ordinal) {
                { "journal_id", f["journal_id"] },
                { "feature_type", f["feature_type"] },
                { "suppressed", f["suppressed"] },
                { "parent_ids", f["parent_ids"] },
                { "child_ids", f["child_ids"] },
                { "body_ids", f["body_ids"] },
                { "expression_ids", f["expression_ids"] }
            });
        }
        return result;
    }

    private static Dictionary<string, object> ProjectNonDownstreamDatumPlanes(List<object> features, HashSet<string> downstreamFeatures)
    {
        Dictionary<string, object> map = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (object item in features)
        {
            Dictionary<string, object> f = (Dictionary<string, object>)item;
            string fid = (string)f["journal_id"];
            if (downstreamFeatures.Contains(fid) || !f.ContainsKey("datum_plane")) continue;
            map[fid] = StripSessionTags((Dictionary<string, object>)f["datum_plane"]);
        }
        return map;
    }

    private static Dictionary<string, object> ProjectNonDownstreamSketches(List<object> sketches, HashSet<string> downstreamSketchIds)
    {
        Dictionary<string, object> map = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (object item in sketches)
        {
            Dictionary<string, object> s = (Dictionary<string, object>)item;
            string sid = (string)s["journal_id"];
            if (downstreamSketchIds.Contains(sid)) continue;
            map[sid] = StripSessionTags(s);
        }
        return map;
    }

    private static Dictionary<string, string> ProjectNonTargetExpressions(List<object> expressions, string targetExpressionName)
    {
        return ProjectNonTargetExpressions(expressions, targetExpressionName, null);
    }

    private static Dictionary<string, string> ProjectNonTargetExpressions(
        List<object> expressions, string targetExpressionName, HashSet<string> excludedDependentNames)
    {
        Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.Ordinal);
        string normalizedTarget = targetExpressionName.Normalize(NormalizationForm.FormC);
        foreach (object item in expressions)
        {
            Dictionary<string, object> e = (Dictionary<string, object>)item;
            string name = (string)e["name"];
            if (String.Equals(name, normalizedTarget, StringComparison.Ordinal)) continue;
            if (excludedDependentNames != null && excludedDependentNames.Contains(name)) continue;
            map[name] = M2Json.CanonicalText(e);
        }
        return map;
    }

    private static Dictionary<string, Dictionary<string, object>> CaptureNonDownstreamCurveGeometryByTag(
        Part part, HashSet<string> downstreamSketchIds)
    {
        Dictionary<string, Dictionary<string, object>> result =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        string units = part.PartUnits.ToString();
        foreach (Sketch sk in part.Sketches.ToArray())
        {
            if (sk == null) continue;
            string sid = Ug11P2ReadSupport.RequiredJournalId(sk, "sketch");
            if (downstreamSketchIds != null && downstreamSketchIds.Contains(sid)) continue;
            NXObject[] geometry = sk.GetAllGeometry();
            if (geometry == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Sketch.GetAllGeometry returned null for " + sid);
            Dictionary<string, object> byTag = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (NXObject obj in geometry)
            {
                if (obj == null)
                    throw new M2ModelException("MODEL_READ_FAILED", "sketch geometry contains null for " + sid);
                List<object> built = Ug11P2ReadSupport.BuildSketchGeometry(sk, new NXObject[] { obj }, units);
                Dictionary<string, object> item = (Dictionary<string, object>)built[0];
                Dictionary<string, object> clean = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, object> kv in item)
                {
                    if (kv.Key == "journal_id") continue;
                    clean[kv.Key] = kv.Value;
                }
                byTag[obj.Tag.ToString()] = clean;
            }
            result[sid] = byTag;
        }
        return result;
    }

    private static Dictionary<string, object> BuildSketchConstraintsByTag(Sketch sketch, bool includeValues)
    {
        Dictionary<string, object> map = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
        {
            if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
            SketchConstraint[] constraints = sketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type);
            if (constraints == null)
                throw new M2ModelException("MODEL_READ_FAILED", "constraint enumeration returned null for " + type);
            foreach (SketchConstraint constraint in constraints)
            {
                if (constraint == null)
                    throw new M2ModelException("MODEL_READ_FAILED", "sketch constraint collection contains null");
                string key = constraint.Tag.ToString() + "|" + type.ToString();
                Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal);
                item.Add("tag", constraint.Tag.ToString());
                item.Add("constraint_type", type.ToString());
                SketchDimensionalConstraint dimension = constraint as SketchDimensionalConstraint;
                SketchGeometricConstraint geometric = constraint as SketchGeometricConstraint;
                if (dimension != null)
                {
                    Sketch.DimensionGeometry[] operands = dimension.GetDimensionGeometry();
                    if (operands == null)
                        throw new M2ModelException("MODEL_READ_FAILED", "dimension geometry returned null for " + type);
                    List<string> refs = new List<string>(operands.Length);
                    foreach (Sketch.DimensionGeometry operand in operands)
                    {
                        if (operand.Geometry == null)
                            throw new M2ModelException("MODEL_READ_FAILED", "dimension operand has no native geometry");
                        refs.Add(operand.Geometry.Tag.ToString() + ":" + operand.AssocType.ToString());
                    }
                    refs.Sort(StringComparer.Ordinal);
                    Expression associated = dimension.AssociatedExpression;
                    SketchDimensionalConstraint.DimensionStateType dimState = dimension.DimensionState;
                    bool driving = dimState == SketchDimensionalConstraint.DimensionStateType.Driving;
                    string expressionName = associated == null ? null : associated.Name;
                    item.Add("class", "DIMENSIONAL");
                    item.Add("is_driving", driving);
                    item.Add("expression_name", expressionName);
                    item.Add("geometry_tag_refs", Ug11P2ReadSupport.ObjectStrings(refs));
                    if (includeValues)
                    {
                        string dimensionValue = associated == null ? null : Ug11P2ReadSupport.NumberText(associated.Value);
                        NXOpen.Annotations.Dimension associatedDimension = dimension.AssociatedDimension;
                        item.Add("dimension_state", dimState.ToString());
                        item.Add("solver_participation", driving ? "DRIVES_GEOMETRY" :
                            dimState == SketchDimensionalConstraint.DimensionStateType.Reference
                                ? "MEASUREMENT_ONLY" : "OTHER_NATIVE_STATE");
                        item.Add("expression_rhs", associated == null ? null : associated.RightHandSide);
                        item.Add("value", dimensionValue);
                        item.Add("expression_value", dimensionValue);
                        item.Add("computed_size", associatedDimension == null ? null : Ug11P2ReadSupport.NumberText(associatedDimension.ComputedSize));
                    }
                }
                else if (geometric != null)
                {
                    Sketch.ConstraintGeometry[] operands = geometric.GetGeometry();
                    if (operands == null)
                        throw new M2ModelException("MODEL_READ_FAILED", "geometric constraint operands returned null for " + type);
                    List<string> refs = new List<string>(operands.Length);
                    foreach (Sketch.ConstraintGeometry operand in operands)
                    {
                        if (operand.Geometry == null)
                            throw new M2ModelException("MODEL_READ_FAILED", "geometric constraint operand has no native geometry");
                        refs.Add(operand.Geometry.Tag.ToString() + ":" + operand.PointType.ToString());
                    }
                    refs.Sort(StringComparer.Ordinal);
                    item.Add("class", "GEOMETRIC");
                    item.Add("is_driving", false);
                    item.Add("expression_name", null);
                    item.Add("geometry_tag_refs", Ug11P2ReadSupport.ObjectStrings(refs));
                }
                else
                {
                    item.Add("class", "UNSUPPORTED");
                    item.Add("is_driving", false);
                    item.Add("expression_name", null);
                    item.Add("constraint_class_name", constraint.GetType().Name);
                }
                map[key] = item;
            }
        }
        return map;
    }

    private static Dictionary<string, Dictionary<string, object>> CaptureNonDownstreamConstraintsByTag(
        Part part, HashSet<string> downstreamSketchIds)
    {
        Dictionary<string, Dictionary<string, object>> result =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (Sketch sk in part.Sketches.ToArray())
        {
            if (sk == null) continue;
            string sid = Ug11P2ReadSupport.RequiredJournalId(sk, "sketch");
            if (downstreamSketchIds != null && downstreamSketchIds.Contains(sid)) continue;
            result[sid] = BuildSketchConstraintsByTag(sk, true);
        }
        return result;
    }

    private static List<object> CaptureSketchAssociationGraphByTag(
        Part part, List<object> sketches, HashSet<string> downstreamSketchIds)
    {
        Dictionary<string, Sketch> sketchesById = new Dictionary<string, Sketch>(StringComparer.Ordinal);
        foreach (Sketch sk in part.Sketches.ToArray())
        {
            if (sk == null) continue;
            sketchesById[Ug11P2ReadSupport.RequiredJournalId(sk, "sketch")] = sk;
        }
        List<object> list = new List<object>(sketches.Count);
        foreach (object item in sketches)
        {
            Dictionary<string, object> s = (Dictionary<string, object>)item;
            string sid = (string)s["journal_id"];
            Sketch sk;
            if (!sketchesById.TryGetValue(sid, out sk) || sk == null)
                throw new M2ModelException("MODEL_READ_FAILED", "sketch missing during association graph capture: " + sid);
            bool isDownstream = downstreamSketchIds != null && downstreamSketchIds.Contains(sid);
            Dictionary<string, object> byTag = BuildSketchConstraintsByTag(sk, false);
            List<string> sortedKeys = new List<string>(byTag.Keys);
            sortedKeys.Sort(StringComparer.Ordinal);
            List<object> relations = new List<object>(sortedKeys.Count);
            foreach (string key in sortedKeys) relations.Add(byTag[key]);

            Dictionary<string, object> supportProj = null;
            object rawSupport;
            if (s.TryGetValue("support_association", out rawSupport) && rawSupport is Dictionary<string, object>)
            {
                Dictionary<string, object> sup = (Dictionary<string, object>)rawSupport;
                supportProj = new Dictionary<string, object>(StringComparer.Ordinal);
                string[] keys = isDownstream
                    ? new string[] {
                        "support_kind", "native", "support_face_tag", "support_body_id",
                        "datum_plane_id", "selector", "selector_unique", "current_face_matches", "in_face_domain"
                    }
                    : new string[] {
                        "support_kind", "native", "support_face_id", "support_face_tag", "support_body_id",
                        "datum_plane_id", "selector", "selector_unique", "current_face_matches", "in_face_domain"
                    };
                foreach (string k in keys)
                {
                    object v;
                    if (sup.TryGetValue(k, out v)) supportProj[k] = v;
                }
            }
            list.Add(new Dictionary<string, object>(StringComparer.Ordinal) {
                { "sketch_id", sid },
                { "sketch_tag", sk.Tag.ToString() },
                { "parent_feature_ids", s["parent_feature_ids"] },
                { "constraints", relations },
                { "support_association", supportProj }
            });
        }
        return list;
    }

    private static Dictionary<string, object> ExtractSketchFrameRecord(List<object> sketches, string sketchId)
    {
        foreach (object item in sketches)
        {
            Dictionary<string, object> s = (Dictionary<string, object>)item;
            if (String.Equals((string)s["journal_id"], sketchId, StringComparison.Ordinal))
            {
                return new Dictionary<string, object>(StringComparer.Ordinal) {
                    { "origin", s["origin"] },
                    { "normal", s["normal"] },
                    { "x_axis", s["x_axis"] },
                    { "y_axis", s["y_axis"] }
                };
            }
        }
        return null;
    }

    private static Dictionary<string, object> SpatialCurvesByTag(List<object> rows)
    {
        return SpatialCurvesByTag(rows, null);
    }

    private static Dictionary<string, object> SpatialCurvesByTag(List<object> rows, List<string> skippedReasons)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        if (rows == null) return result;
        foreach (Dictionary<string, object> row in rows)
        {
            if (row == null || !row.ContainsKey("tag") || row["tag"] == null)
                continue;
            string tag = (string)row["tag"];
            if (!Object.Equals(row["detail_status"], "SUPPORTED"))
            {
                // Do not abort parameter edits because of unrelated manual/exotic spatial curves.
                Dictionary<string, object> fallback = new Dictionary<string, object>(StringComparer.Ordinal);
                object rawType;
                string typeText = "UNKNOWN";
                if (row.TryGetValue("native_type", out rawType))
                {
                    fallback["native_type"] = rawType;
                    typeText = Convert.ToString(rawType, CultureInfo.InvariantCulture) ?? "UNKNOWN";
                }
                fallback["detail_status"] = row["detail_status"];
                object rawPersistent;
                if (row.TryGetValue("v3_persistent_id", out rawPersistent)) fallback["v3_persistent_id"] = rawPersistent;
                if (skippedReasons != null)
                {
                    string jid = row.ContainsKey("journal_id") && row["journal_id"] != null
                        ? Convert.ToString(row["journal_id"], CultureInfo.InvariantCulture)
                        : tag;
                    AddUniqueReason(skippedReasons, "spatial_curve_bystander_unsupported:" + jid + ":" + typeText);
                }
                result[tag] = fallback;
                continue;
            }
            Dictionary<string, object> geometry = new Dictionary<string, object>(row, StringComparer.Ordinal);
            geometry.Remove("journal_id");
            geometry.Remove("tag");
            result[tag] = geometry;
        }
        return result;
    }

    private static Dictionary<string, object> FilterDictionaryExcludingKeys(
        Dictionary<string, object> source, HashSet<string> excludedKeys)
    {
        if (source == null) return null;
        if (excludedKeys == null || excludedKeys.Count == 0) return source;
        Dictionary<string, object> filtered = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object> kv in source)
        {
            if (!excludedKeys.Contains(kv.Key))
                filtered[kv.Key] = kv.Value;
        }
        return filtered;
    }

    private static bool BooleanDefinitionsEqualExcluding(
        Dictionary<string, object> before, Dictionary<string, object> after, HashSet<string> excludedFeatureIds)
    {
        if (before == null || after == null) return false;
        if (excludedFeatureIds == null || excludedFeatureIds.Count == 0)
            return Ug11BooleanSupport.BooleanDefinitionsEqual(before, after);
        if (before.Count != after.Count) return false;
        foreach (string key in before.Keys)
        {
            if (!after.ContainsKey(key)) return false;
        }
        return Ug11BooleanSupport.BooleanDefinitionsEqual(
            FilterDictionaryExcludingKeys(before, excludedFeatureIds),
            FilterDictionaryExcludingKeys(after, excludedFeatureIds));
    }

#if UG11_NATIVE_TRIAL || UG11_DIRECT
    private static SortedDictionary<string, TValue> FilterSortedExcludingKeys<TValue>(
        SortedDictionary<string, TValue> source, HashSet<string> excludedKeys)
    {
        if (source == null) return null;
        if (excludedKeys == null || excludedKeys.Count == 0) return source;
        SortedDictionary<string, TValue> filtered = new SortedDictionary<string, TValue>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, TValue> kv in source)
        {
            if (!excludedKeys.Contains(kv.Key))
                filtered[kv.Key] = kv.Value;
        }
        return filtered;
    }

    private static bool HoleBaselinesEqualExcluding(
        M2NxBridge.Ug11HoleBaseline before, M2NxBridge.Ug11HoleBaseline after,
        HashSet<string> excludedFeatureIds, out string reason)
    {
        if (excludedFeatureIds == null || excludedFeatureIds.Count == 0)
            return M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(before, after, null, out reason);
        if (before == null || after == null ||
            before.PersistentDefinitions == null || after.PersistentDefinitions == null)
        {
            reason = "hole baseline is unavailable";
            return false;
        }
        if (before.PersistentDefinitions.Count != after.PersistentDefinitions.Count)
        {
            reason = "hole feature count changed";
            return false;
        }
        foreach (string key in before.PersistentDefinitions.Keys)
        {
            if (!after.PersistentDefinitions.ContainsKey(key))
            {
                reason = "hole feature missing: " + key;
                return false;
            }
        }
        return M2NxBridge.Ug11HoleSupport.PersistentDefinitionsEqual(
            FilterSortedExcludingKeys(before.PersistentDefinitions, excludedFeatureIds),
            FilterSortedExcludingKeys(after.PersistentDefinitions, excludedFeatureIds),
            out reason);
    }
#endif

    private static Ug11ParameterPreservationSnapshot CaptureParameterPreservationSnapshot(
        Session session, UFSession uf, Part part)
    {
        Ug11ParameterPreservationSnapshot snap = new Ug11ParameterPreservationSnapshot();

        try { snap.BooleanDefinitions = Ug11BooleanSupport.CaptureTagIndependentBooleanDefinitions(part, null, "PARAMETER_ANALYSIS_STATE_UNKNOWN"); }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            snap.BooleanAuditSkipped = true;
            AddUniqueReason(snap.AuditSkippedReasons, FormatAuditSkipReason("boolean_audit_skipped", ex));
        }

        try { snap.ChamferDefinitions = Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(part, null, "PARAMETER_ANALYSIS_STATE_UNKNOWN"); }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            snap.ChamferAuditSkipped = true;
            AddUniqueReason(snap.AuditSkippedReasons, FormatAuditSkipReason("chamfer_audit_skipped", ex));
        }

        try { snap.EdgeBlendDefinitions = Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(part, null, "PARAMETER_ANALYSIS_STATE_UNKNOWN"); }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            snap.EdgeBlendAuditSkipped = true;
            AddUniqueReason(snap.AuditSkippedReasons, FormatAuditSkipReason("edge_blend_audit_skipped", ex));
        }

#if UG11_NATIVE_TRIAL || UG11_DIRECT
        try { snap.Mirrors = Ug11BoxEdgeSupport.CaptureMirrorBaseline(session, part); }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            snap.MirrorAuditSkipped = true;
            AddUniqueReason(snap.AuditSkippedReasons, FormatAuditSkipReason("mirror_audit_skipped", ex));
        }

        try { snap.Patterns = M2NxBridge.Ug11FeaturePatternSupport.CapturePatternBaseline(session, part); }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            snap.PatternAuditSkipped = true;
            AddUniqueReason(snap.AuditSkippedReasons, FormatAuditSkipReason("pattern_audit_skipped", ex));
        }

        try { snap.Holes = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(session, uf, part); }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            snap.HoleAuditSkipped = true;
            AddUniqueReason(snap.AuditSkippedReasons, FormatAuditSkipReason("hole_audit_skipped", ex));
        }
#endif
        return snap;
    }

    private static bool VerifyEditedParameterModel(Part part, Ug11ParameterPlan plan,
        Ug11ParameterTarget afterTarget, Dictionary<string, object> afterCapture,
        Dictionary<string, string> bodySigsAfter,
        Ug11ParameterPreservationSnapshot presAfter,
        out string failure)
    {
        failure = null;
        if (afterTarget == null) { failure = "target missing after edit"; return false; }
        if (ParameterValueMatches(afterTarget.GeometryValue, plan.TargetBefore.GeometryValue, plan.TargetBefore.UnitSymbol) ||
            String.Equals(M2Json.CanonicalText(plan.TargetBefore.GeometryReadback),
                M2Json.CanonicalText(afterTarget.GeometryReadback), StringComparison.Ordinal))
        {
            failure = "selected geometry did not move";
            return false;
        }
        if (!Ug11P2ReadSupport.NearlyEqual(afterTarget.ExpressionValue, plan.RequestedValue) ||
            !ParameterValueMatches(afterTarget.GeometryValue, plan.RequestedValue, plan.TargetBefore.UnitSymbol) ||
            !String.Equals(afterTarget.UnitSymbol ?? "", plan.TargetBefore.UnitSymbol ?? "", StringComparison.Ordinal) ||
            !IsNumericRhsEqual(afterTarget.ExpressionRightHandSide, plan.RequestedValue))
        {
            failure = "expression or measured geometry did not match requested value";
            return false;
        }

        if (afterTarget.Sketch != null)
        {
            int skDof;
            Sketch.Status skStatus = afterTarget.Sketch.GetStatus(out skDof);
            if (skStatus != Sketch.Status.WellConstrained && skStatus != Sketch.Status.UnderConstrained)
            {
                failure = "edited sketch entered invalid solver state " + skStatus;
                return false;
            }
        }

        List<object> featuresAfter = (List<object>)afterCapture["features"];
        List<object> sketchesAfter = (List<object>)afterCapture["sketches"];
        List<object> expressionsAfter = (List<object>)afterCapture["expressions"];
        List<object> bodiesAfter = (List<object>)afterCapture["bodies"];

        string spatialDiff;
        if (!ToleranceEqualObjectsWithDiff(plan.SpatialCurvesByTagBefore,
            SpatialCurvesByTag((List<object>)afterCapture["spatial_curves"]), "spatial_curves", out spatialDiff, true))
        {
            failure = "bystander spatial curve changed: " + spatialDiff;
            return false;
        }

        if (!String.Equals(M2Json.CanonicalText(plan.StructuralHistoryBefore),
            M2Json.CanonicalText(ProjectStructuralHistory(featuresAfter)), StringComparison.Ordinal))
        {
            failure = "structural feature history changed";
            return false;
        }
        if (plan.PreservationBefore != null && !plan.PreservationBefore.BooleanAuditSkipped)
        {
            if (presAfter == null || presAfter.BooleanAuditSkipped)
            {
                failure = "Boolean preservation audit capture failed after parameter edit";
                return false;
            }
            if (!BooleanDefinitionsEqualExcluding(plan.PreservationBefore.BooleanDefinitions,
                presAfter.BooleanDefinitions, plan.DownstreamFeatureIds))
            {
                failure = "Boolean feature definitions changed";
                return false;
            }
        }
        HashSet<string> directExclusions = plan.TargetBefore.IsSketchTarget ? null : plan.DirectlyDrivenFeatureIds;
        if (plan.PreservationBefore != null && !plan.PreservationBefore.ChamferAuditSkipped)
        {
            if (presAfter == null || presAfter.ChamferAuditSkipped)
            {
                failure = "chamfer preservation audit capture failed after parameter edit";
                return false;
            }
            string chamferFailure;
            if (!Ug11ChamferSupport.PreExistingChamferDefinitionsPreservedForParameterEdit(
                FilterDictionaryExcludingKeys(plan.PreservationBefore.ChamferDefinitions, directExclusions),
                FilterDictionaryExcludingKeys(presAfter.ChamferDefinitions, directExclusions),
                plan.DownstreamFeatureIds, out chamferFailure))
            {
                failure = chamferFailure;
                return false;
            }
        }
        if (plan.PreservationBefore != null && !plan.PreservationBefore.EdgeBlendAuditSkipped)
        {
            if (presAfter == null || presAfter.EdgeBlendAuditSkipped)
            {
                failure = "edge blend preservation audit capture failed after parameter edit";
                return false;
            }
            string edgeBlendFailure;
            if (!Ug11EdgeBlendSupport.PreExistingEdgeBlendDefinitionsPreservedForParameterEdit(
                FilterDictionaryExcludingKeys(plan.PreservationBefore.EdgeBlendDefinitions, directExclusions),
                FilterDictionaryExcludingKeys(presAfter.EdgeBlendDefinitions, directExclusions),
                plan.DownstreamFeatureIds, out edgeBlendFailure))
            {
                failure = edgeBlendFailure;
                return false;
            }
        }
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        if (plan.PreservationBefore != null && !plan.PreservationBefore.MirrorAuditSkipped)
        {
            if (presAfter == null || presAfter.MirrorAuditSkipped)
            {
                failure = "mirror preservation audit capture failed after parameter edit";
                return false;
            }
            if (plan.PreservationBefore.Mirrors == null || presAfter.Mirrors == null ||
                plan.PreservationBefore.Mirrors.OutputBodyTags == null || presAfter.Mirrors.OutputBodyTags == null ||
                !plan.PreservationBefore.Mirrors.OutputBodyTags.SetEquals(presAfter.Mirrors.OutputBodyTags))
            {
                failure = "mirror output body set changed during parameter edit";
                return false;
            }
            string mirrorFailure;
            if (!M2NxBridge.Ug11FeatureMirrorSupport.PreExistingMirrorDefinitionsPreservedForParameterEdit(
                FilterSortedExcludingKeys(plan.PreservationBefore.Mirrors.Definitions, directExclusions),
                FilterSortedExcludingKeys(presAfter.Mirrors.Definitions, directExclusions),
                plan.DownstreamFeatureIds, out mirrorFailure))
            {
                failure = mirrorFailure;
                return false;
            }
            HashSet<string> bystanderMirrorTags = new HashSet<string>(StringComparer.Ordinal);
            foreach (string tag in plan.PreservationBefore.Mirrors.OutputBodyTags)
            {
                if (plan.DownstreamBodyTags == null || !plan.DownstreamBodyTags.Contains(tag))
                    bystanderMirrorTags.Add(tag);
            }
            Dictionary<string, object> ignoredBystanderMirrorEv;
            if (!Ug11BoxEdgeSupport.CompareSelectedMirrorPrints(
                plan.PreservationBefore.Mirrors, presAfter.Mirrors, bystanderMirrorTags, out ignoredBystanderMirrorEv))
            {
                failure = "non-downstream mirror body changed during parameter edit";
                return false;
            }
        }
        if (plan.PreservationBefore != null && !plan.PreservationBefore.PatternAuditSkipped)
        {
            if (presAfter == null || presAfter.PatternAuditSkipped)
            {
                failure = "pattern preservation audit capture failed after parameter edit";
                return false;
            }
            if (plan.PreservationBefore.Patterns == null || presAfter.Patterns == null ||
                plan.PreservationBefore.Patterns.OutputBodyTags == null || presAfter.Patterns.OutputBodyTags == null ||
                !plan.PreservationBefore.Patterns.OutputBodyTags.SetEquals(presAfter.Patterns.OutputBodyTags))
            {
                failure = "pattern output body set changed during parameter edit";
                return false;
            }
            string patternFailure;
            if (!M2NxBridge.Ug11FeaturePatternSupport.PreExistingPatternDefinitionsPreservedForParameterEdit(
                FilterSortedExcludingKeys(plan.PreservationBefore.Patterns.Definitions, directExclusions),
                FilterSortedExcludingKeys(presAfter.Patterns.Definitions, directExclusions),
                plan.DownstreamFeatureIds, out patternFailure))
            {
                failure = patternFailure;
                return false;
            }
            HashSet<string> bystanderPatternTags = new HashSet<string>(StringComparer.Ordinal);
            foreach (string tag in plan.PreservationBefore.Patterns.OutputBodyTags)
            {
                if (plan.DownstreamBodyTags == null || !plan.DownstreamBodyTags.Contains(tag))
                    bystanderPatternTags.Add(tag);
            }
            Dictionary<string, object> ignoredBystanderPatternEv;
            if (!M2NxBridge.Ug11FeaturePatternSupport.CompareSelectedPatternPrints(
                plan.PreservationBefore.Patterns, presAfter.Patterns, bystanderPatternTags, out ignoredBystanderPatternEv))
            {
                failure = "non-downstream pattern body changed during parameter edit";
                return false;
            }
        }
        if (plan.PreservationBefore != null && !plan.PreservationBefore.HoleAuditSkipped)
        {
            if (presAfter == null || presAfter.HoleAuditSkipped)
            {
                failure = "hole preservation audit capture failed after parameter edit";
                return false;
            }
            string holeFailure;
            if (!HoleBaselinesEqualExcluding(plan.PreservationBefore.Holes, presAfter.Holes, plan.DownstreamFeatureIds, out holeFailure))
            {
                failure = "hole definition changed during parameter edit: " + holeFailure;
                return false;
            }
        }
#endif
        if (!ToleranceEqualObjects(plan.NonDownstreamDatumPlanesBefore,
            ProjectNonDownstreamDatumPlanes(featuresAfter, plan.DownstreamFeatureIds)))
        {
            failure = "non-downstream DatumPlane changed";
            return false;
        }
        string sketchDiff;
        if (!NonDownstreamSketchesEquivalent(
            plan.NonDownstreamSketchesBefore,
            ProjectNonDownstreamSketches(sketchesAfter, plan.DownstreamSketchIds),
            plan.NonDownstreamCurveGeometryByTagBefore,
            CaptureNonDownstreamCurveGeometryByTag(part, plan.DownstreamSketchIds),
            plan.NonDownstreamConstraintsByTagBefore,
            CaptureNonDownstreamConstraintsByTag(part, plan.DownstreamSketchIds),
            out sketchDiff))
        {
            failure = "non-downstream Sketch changed: " + sketchDiff;
            return false;
        }
        if (!StringDictionariesEqual(plan.NonTargetExpressionsBefore,
            ProjectNonTargetExpressions(expressionsAfter, plan.TargetBefore.ExpressionName, plan.DependentExpressionNames)) ||
            !DependentExpressionRhsUnchanged(expressionsAfter, plan.DependentExpressionRhsBefore))
        {
            failure = "unrelated expression changed";
            return false;
        }
        if (!String.Equals(M2Json.CanonicalText(plan.AssociationGraphByTagBefore),
            M2Json.CanonicalText(CaptureSketchAssociationGraphByTag(part, sketchesAfter, plan.DownstreamSketchIds)), StringComparison.Ordinal))
        {
            failure = "sketch constraint or support association graph changed";
            return false;
        }
        if (plan.TargetBefore.Sketch != null &&
            !ToleranceEqualObjects(plan.EditedSketchFrameBefore,
                ExtractSketchFrameRecord(sketchesAfter, plan.TargetBefore.SketchId)))
        {
            failure = "edited sketch coordinate frame changed";
            return false;
        }

        if (bodySigsAfter.Count != plan.BodySignaturesBefore.Count)
        {
            failure = "body count changed during parameter edit";
            return false;
        }
        foreach (KeyValuePair<string, string> entry in plan.BodySignaturesBefore)
        {
            if (plan.DownstreamBodyTags.Contains(entry.Key))
            {
                if (!bodySigsAfter.ContainsKey(entry.Key))
                {
                    failure = "downstream body tag disappeared";
                    return false;
                }
            }
            else
            {
                string afterSig;
                if (!bodySigsAfter.TryGetValue(entry.Key, out afterSig) || !String.Equals(entry.Value, afterSig, StringComparison.Ordinal))
                {
                    failure = "non-downstream body changed";
                    return false;
                }
            }
        }
        Body[] liveBodies = part.Bodies.ToArray();
        UFSession uf = UFSession.GetUFSession();
        foreach (object bObj in bodiesAfter)
        {
            Dictionary<string, object> b = (Dictionary<string, object>)bObj;
            string tagText = Convert.ToString(b["tag"], CultureInfo.InvariantCulture);
            bool isSolidNow = (bool)b["is_solid"];
            bool wasSolid;
            if (plan.BodyIsSolidByTagBefore == null || !plan.BodyIsSolidByTagBefore.TryGetValue(tagText, out wasSolid))
            {
                failure = "unexpected body tag appeared after parameter edit";
                return false;
            }
            if (wasSolid != isSolidNow)
            {
                failure = "body solid/sheet classification changed during parameter edit";
                return false;
            }
            if (isSolidNow)
            {
                if (!(b["volume_mm3"] is double) || (double)b["volume_mm3"] <= 0.0)
                {
                    failure = "solid body has non-positive volume after parameter edit";
                    return false;
                }
            }
            else
            {
                Body sheetBody = null;
                if (liveBodies != null)
                {
                    foreach (Body candidate in liveBodies)
                    {
                        if (candidate != null && String.Equals(candidate.Tag.ToString(), tagText, StringComparison.Ordinal))
                        { sheetBody = candidate; break; }
                    }
                }
                if (sheetBody == null || sheetBody.IsSolidBody)
                {
                    failure = "sheet body is missing or changed body type after parameter edit";
                    return false;
                }
                double area = MeasureSheetBodyAreaMm2(part, sheetBody, uf, "PARAMETER_ANALYSIS_STATE_UNKNOWN");
                if (!Ug11P2ReadSupport.IsFinite(area) || area <= 0.0)
                {
                    failure = "sheet body has non-positive surface area after parameter edit";
                    return false;
                }
            }
        }

        foreach (object fObj in featuresAfter)
        {
            Dictionary<string, object> f = (Dictionary<string, object>)fObj;
            if (!f.ContainsKey("datum_plane")) continue;
            Dictionary<string, object> dp = (Dictionary<string, object>)f["datum_plane"];
            string mode = Convert.ToString(dp["mode"], CultureInfo.InvariantCulture);
            if (mode == "offset" && (!BoolFlag(dp, "native_reference_geometry") || !BoolFlag(dp, "expression_matches_geometry")))
            {
                failure = "downstream offset DatumPlane lost associative consistency";
                return false;
            }
            if (mode == "angle" && (!BoolFlag(dp, "native_reference_geometry") || !BoolFlag(dp, "normal_matches_angle") || !BoolFlag(dp, "axis_in_result_plane")))
            {
                failure = "downstream angle DatumPlane lost associative consistency";
                return false;
            }
            if (mode == "two_lines" && (!BoolFlag(dp, "native_reference_geometry") || !BoolFlag(dp, "all_line_endpoints_on_native_plane")))
            {
                failure = "downstream two-line DatumPlane lost associative consistency";
                return false;
            }
        }

        foreach (object sObj in sketchesAfter)
        {
            Dictionary<string, object> s = (Dictionary<string, object>)sObj;
            object rawSup;
            if (s.TryGetValue("support_association", out rawSup) && rawSup is Dictionary<string, object>)
            {
                Dictionary<string, object> sup = (Dictionary<string, object>)rawSup;
                if (!BoolFlag(sup, "native"))
                {
                    failure = "sketch lost native support association";
                    return false;
                }
                if (String.Equals(Convert.ToString(sup["support_kind"], CultureInfo.InvariantCulture), "FACE_SELECTOR", StringComparison.Ordinal) &&
                    (!BoolFlag(sup, "selector_unique") || !BoolFlag(sup, "current_face_matches") || !BoolFlag(sup, "in_face_domain")))
                {
                    failure = "selector-supported sketch lost unique face or domain validity";
                    return false;
                }
            }
        }
        return true;
    }

    private sealed class Ug11SpatialSnapshot
    {
        internal string JournalId;
        internal string PersistentId;
        internal bool IsUnmanagedFallback;
        internal Dictionary<string, object> Geometry;

        internal bool Matches(Ug11SpatialSnapshot other)
        {
            if (other == null || PersistentId != other.PersistentId || IsUnmanagedFallback != other.IsUnmanagedFallback)
                return false;
            string diff;
            return ToleranceEqualObjectsWithDiff(Geometry, other.Geometry, "spatial_curve", out diff, true);
        }
    }

    private static bool IsUnknownSaveAuditException(Exception ex)
    {
        return IsAnalysisStateUnknownException(ex) ||
            Ug11P2ReadSupport.IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN") ||
            Ug11P2ReadSupport.IsUnknownClassError(ex, "SAVE_RESULT_UNKNOWN") ||
            Ug11P2ReadSupport.IsUnknownClassError(ex, "PARAMETER_ANALYSIS_STATE_UNKNOWN") ||
            ex is Ug11BooleanBuilderCleanupException ||
            ex is Ug11ChamferBuilderCleanupException ||
            ex is Ug11EdgeBlendBuilderCleanupException
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            || ex is M2NxBridge.Ug11FeatureMirrorBuilderCleanupException
            || ex is M2NxBridge.Ug11FeaturePatternBuilderCleanupException
            || ex is M2NxBridge.Ug11HoleBuilderCleanupException
            || ex is V2SweepFactory.ReadStateUnknownException
            || ex is V2SweepGeometry.CleanupException
#endif
            ;
    }

    private static string FormatAuditSkipReason(string category, Exception ex)
    {
        M2ModelException mex = ex as M2ModelException;
        string code = mex != null ? mex.Code : ex.GetType().Name;
        return category + ":" + code;
    }

    private static void AddUniqueReason(List<string> reasons, string reason)
    {
        if (reasons == null || String.IsNullOrEmpty(reason)) return;
        if (!reasons.Contains(reason))
            reasons.Add(reason);
    }

    private static List<string> MergeAuditSkippedReasons(List<string> first, List<string> second)
    {
        List<string> merged = new List<string>();
        if (first != null)
            foreach (string item in first) AddUniqueReason(merged, item);
        if (second != null)
            foreach (string item in second) AddUniqueReason(merged, item);
        return merged;
    }

    private static List<Ug11SpatialSnapshot> SpatialSaveRecords(
        List<object> rows, bool preSaveAudit, List<string> auditSkippedReasons)
    {
        List<Ug11SpatialSnapshot> records = new List<Ug11SpatialSnapshot>();
        HashSet<string> known = new HashSet<string>(StringComparer.Ordinal);
        foreach (Dictionary<string, object> row in rows)
        {
            object key;
            string id = row.TryGetValue("v3_persistent_id", out key) ? (string)key : null;
            string journalId = (string)row["journal_id"];
            string type = row.ContainsKey("native_type") ? (string)row["native_type"] : "UNKNOWN";
            bool supportedSpline = type == "Spline" && row.ContainsKey("nurbs_definition");
            bool supportedGeometry = Object.Equals(row["detail_status"], "SUPPORTED") &&
                (type == "Line" || type == "Arc" || supportedSpline);

            // These rows are private to the save snapshot and were read without Tags.
            row.Remove("journal_id");
            row.Remove("v3_persistent_id");

            if (id != null)
            {
                if (preSaveAudit)
                {
                    if (String.IsNullOrWhiteSpace(id) || !known.Add(id))
                        throw new M2ModelException("UNSUPPORTED_ASSOCIATION_PERSISTENCE",
                            "V3 profile curve identity is empty or ambiguous");
                    if (!supportedGeometry)
                        throw new M2ModelException("UNSUPPORTED_PART_GEOMETRY",
                            "spatial curve type lacks a supported SaveCopy identity");
                }
                records.Add(new Ug11SpatialSnapshot
                {
                    JournalId = journalId,
                    PersistentId = id,
                    IsUnmanagedFallback = false,
                    Geometry = row
                });
                continue;
            }

            // Unmanaged/manual spatial curves: downgrade unsupported geometry or duplicates into audit_skipped_reasons.
            bool unmanagedFallback = !supportedGeometry;
            Dictionary<string, object> storedGeometry = row;
            if (unmanagedFallback)
            {
                if (preSaveAudit)
                    AddUniqueReason(auditSkippedReasons, "spatial_curve_unmanaged_geometry:" + journalId + ":" + type);
                storedGeometry = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "native_type", type },
                    { "detail_status", row.ContainsKey("detail_status") ? row["detail_status"] : null }
                };
            }
            Ug11SpatialSnapshot record = new Ug11SpatialSnapshot
            {
                JournalId = journalId,
                PersistentId = null,
                IsUnmanagedFallback = unmanagedFallback,
                Geometry = storedGeometry
            };
            if (preSaveAudit && !unmanagedFallback && records.Exists(record.Matches))
            {
                AddUniqueReason(auditSkippedReasons, "spatial_curve_indistinguishable_manual:" + journalId);
            }
            records.Add(record);
        }
        return records;
    }

    private static bool SpatialCurvesEquivalentAcrossReopen(List<Ug11SpatialSnapshot> before,
        List<Ug11SpatialSnapshot> after, out List<object> mappings)
    {
        mappings = new List<object>();
        if (before.Count != after.Count) return false;
        List<Ug11SpatialSnapshot> remaining = new List<Ug11SpatialSnapshot>(after);
        foreach (Ug11SpatialSnapshot source in before)
        {
            List<Ug11SpatialSnapshot> matches = remaining.FindAll(source.Matches);
            bool managed = source.PersistentId != null;
            if ((managed && matches.Count != 1) || (!managed && matches.Count == 0))
            {
                mappings.Add(new Dictionary<string, object> {
                    { "before_id", source.JournalId }, { "matching_after_count", matches.Count }
                });
                continue;
            }
            Ug11SpatialSnapshot chosen = matches[0];
            if (!managed && matches.Count > 1)
            {
                foreach (Ug11SpatialSnapshot cand in matches)
                {
                    if (String.Equals(cand.JournalId, source.JournalId, StringComparison.Ordinal))
                    {
                        chosen = cand;
                        break;
                    }
                }
            }
            remaining.Remove(chosen);
            mappings.Add(new Dictionary<string, object> {
                { "before_id", source.JournalId }, { "after_id", chosen.JournalId },
                { "native_type", source.Geometry["native_type"] }, { "geometry_matches", true }
            });
        }
        return remaining.Count == 0;
    }

    private static Ug11SaveSnapshot CaptureSaveSnapshot(Part part, bool preSaveAudit)
    {
        List<string> auditSkippedReasons = new List<string>();
        List<object> expressions = Ug11P2ReadSupport.BuildExpressions(part);
        List<object> features = Ug11NativeInventory.Features(part);
        List<object> sketches = Ug11P2ReadSupport.BuildSketches(part, "M3_ANALYSIS_STATE_UNKNOWN");
        List<Ug11BodyWorldDescriptor> bodies = CaptureBodyWorldDescriptors(part, preSaveAudit, auditSkippedReasons);
        HashSet<string> skippedSupportFaceKeys;
        Dictionary<string, Ug11PlanarFaceDescriptor> supportFaces =
            CaptureReferencedPlanarFaces(part, features, sketches, preSaveAudit, auditSkippedReasons, out skippedSupportFaceKeys);

        Dictionary<string, object> booleanDefinitions = null;
        bool booleanAuditSkipped = false;
        try { booleanDefinitions = Ug11BooleanSupport.CaptureTagIndependentBooleanDefinitions(part, null, "M3_ANALYSIS_STATE_UNKNOWN"); }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            booleanAuditSkipped = true;
            AddUniqueReason(auditSkippedReasons, FormatAuditSkipReason("boolean_audit_skipped", ex));
        }

        Dictionary<string, object> chamferDefinitions = null;
        bool chamferAuditSkipped = false;
        try { chamferDefinitions = Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(part, null, "M3_ANALYSIS_STATE_UNKNOWN"); }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            chamferAuditSkipped = true;
            AddUniqueReason(auditSkippedReasons, FormatAuditSkipReason("chamfer_audit_skipped", ex));
        }

        Dictionary<string, object> edgeBlendDefinitions = null;
        bool edgeBlendAuditSkipped = false;
        try { edgeBlendDefinitions = Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(part, null, "M3_ANALYSIS_STATE_UNKNOWN"); }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            edgeBlendAuditSkipped = true;
            AddUniqueReason(auditSkippedReasons, FormatAuditSkipReason("edge_blend_audit_skipped", ex));
        }

#if UG11_NATIVE_TRIAL || UG11_DIRECT
        SortedDictionary<string, M2NxBridge.Ug11TagIndependentMirrorDefinition> mirrorDefinitions = null;
        bool mirrorAuditSkipped = false;
        try
        {
            mirrorDefinitions = M2NxBridge.Ug11FeatureMirrorFactory.CaptureTagIndependentMirrorDefinitions(
                Session.GetSession(), UFSession.GetUFSession(), part);
        }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            mirrorAuditSkipped = true;
            AddUniqueReason(auditSkippedReasons, FormatAuditSkipReason("mirror_audit_skipped", ex));
        }

        SortedDictionary<string, M2NxBridge.Ug11TagIndependentPatternDefinition> patternDefinitions = null;
        bool patternAuditSkipped = false;
        try
        {
            patternDefinitions = M2NxBridge.Ug11FeaturePatternFactory.CaptureTagIndependentPatternDefinitions(
                Session.GetSession(), UFSession.GetUFSession(), part);
        }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            patternAuditSkipped = true;
            AddUniqueReason(auditSkippedReasons, FormatAuditSkipReason("pattern_audit_skipped", ex));
        }

        SortedDictionary<string, Dictionary<string, object>> holeDefinitions = null;
        bool holeAuditSkipped = false;
        try
        {
            M2NxBridge.Ug11HoleBaseline holeBaseline = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(
                Session.GetSession(), UFSession.GetUFSession(), part);
            holeDefinitions = holeBaseline == null ? null : holeBaseline.PersistentDefinitions;
        }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            holeAuditSkipped = true;
            AddUniqueReason(auditSkippedReasons, FormatAuditSkipReason("hole_audit_skipped", ex));
        }

        M2NxBridge.Ug11ThreadBaseline threadBaseline = null;
        bool threadAuditSkipped = false;
        try
        {
            threadBaseline = M2NxBridge.Ug11ThreadSupport.CaptureThreadBaseline(part, UFSession.GetUFSession());
        }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            threadAuditSkipped = true;
            AddUniqueReason(auditSkippedReasons, FormatAuditSkipReason("thread_audit_skipped", ex));
        }

        M2NxBridge.Ug11GrooveBaseline grooveBaseline = null;
        bool grooveAuditSkipped = false;
        try
        {
            grooveBaseline = M2NxBridge.Ug11HelicalGrooveSupport.CaptureGrooveBaseline(part, UFSession.GetUFSession());
        }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            grooveAuditSkipped = true;
            AddUniqueReason(auditSkippedReasons, FormatAuditSkipReason("groove_audit_skipped", ex));
        }

        Dictionary<string, object> persistentSweeps = null;
        bool sweepAuditSkipped = false;
        try
        {
            persistentSweeps = M2NxBridge.Ug11SweepSupport.CapturePersistentSweeps(part);
        }
        catch (Exception ex)
        {
            if (IsUnknownSaveAuditException(ex)) throw;
            sweepAuditSkipped = true;
            AddUniqueReason(auditSkippedReasons, FormatAuditSkipReason("sweep_audit_skipped", ex));
        }
#endif

        Ug11SaveSnapshot snapshot = new Ug11SaveSnapshot
        {
            SpatialCurves = SpatialSaveRecords(Ug11P2ReadSupport.BuildSpatialCurves(part, false), preSaveAudit, auditSkippedReasons),
            Expressions = expressions,
            Bodies = bodies,
            Features = features,
            Sketches = sketches,
            SupportFacesByKey = supportFaces,
            SkippedSupportFaceKeys = skippedSupportFaceKeys,
            BooleanDefinitions = booleanDefinitions,
            ChamferDefinitions = chamferDefinitions,
            EdgeBlendDefinitions = edgeBlendDefinitions,
            BooleanAuditSkipped = booleanAuditSkipped,
            ChamferAuditSkipped = chamferAuditSkipped,
            EdgeBlendAuditSkipped = edgeBlendAuditSkipped,
            AuditSkippedReasons = auditSkippedReasons
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            , MirrorDefinitions = mirrorDefinitions
            , PatternDefinitions = patternDefinitions
            , HoleDefinitions = holeDefinitions
            , ThreadDefinitions = threadBaseline
            , GrooveDefinitions = grooveBaseline
            , PersistentSweeps = persistentSweeps
            , MirrorAuditSkipped = mirrorAuditSkipped
            , PatternAuditSkipped = patternAuditSkipped
            , HoleAuditSkipped = holeAuditSkipped
            , ThreadAuditSkipped = threadAuditSkipped
            , GrooveAuditSkipped = grooveAuditSkipped
            , SweepAuditSkipped = sweepAuditSkipped
#endif
        };
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        if (part.HasUserAttribute(V3CompositionArtifact, NXObject.AttributeType.String, 0))
        {
            snapshot.CompositionArtifact = part.GetStringUserAttribute(V3CompositionArtifact, 0);
            CompositionReadTolerances(part, out snapshot.CompositionDistance, out snapshot.CompositionAngle);
            snapshot.CompositionFeatures = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (Feature feature in part.Features.GetFeatures())
            {
                Dictionary<string, object> attributes = new Dictionary<string, object>();
                foreach (string key in new string[] { V3CompositionNode, V3CompositionConsumed, V3SharedCoordinateExpressions })
                    if (feature.HasUserAttribute(key, NXObject.AttributeType.String, 0))
                        attributes.Add(key, feature.GetStringUserAttribute(key, 0));
                if (attributes.Count != 0)
                    snapshot.CompositionFeatures.Add(feature.JournalIdentifier, M2Json.CanonicalText(attributes));
            }
        }
#endif
        return snapshot;
    }

    private static List<Ug11BodyWorldDescriptor> CaptureBodyWorldDescriptors(
        Part part, bool enforcePairwiseUniqueness, List<string> auditSkippedReasons)
    {
        List<object> inventoryBodies = Ug11NativeInventory.Bodies(part);
        Dictionary<string, Dictionary<string, object>> invByTag = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (object item in inventoryBodies)
        {
            Dictionary<string, object> rec = (Dictionary<string, object>)item;
            invByTag[(string)rec["tag"]] = rec;
        }

        UFSession uf = UFSession.GetUFSession();
        Body[] rawBodies = part.Bodies.ToArray();
        List<Ug11BodyWorldDescriptor> list = new List<Ug11BodyWorldDescriptor>(rawBodies.Length);
        foreach (Body body in rawBodies)
        {
            if (body == null || body.IsOccurrence || body.OwningPart == null || body.OwningPart.Tag != part.Tag)
                continue;
            if (String.IsNullOrEmpty(body.JournalIdentifier))
                continue;
            bool isSolid = body.IsSolidBody;
            try
            {
                int faultCount;
                int[] faultTypes;
                Tag[] faultTags;
                uf.Modl.AskBodyConsistency(body.Tag, out faultCount, out faultTypes, out faultTags);
                if (faultCount != 0)
                    continue;
            }
            catch (Exception)
            {
                continue;
            }

            Dictionary<string, object> inv;
            if (!invByTag.TryGetValue(body.Tag.ToString(), out inv) || inv == null)
                continue;
            double? volume = null;
            double? surfaceArea = null;
            if (isSolid)
            {
                object rawVolume;
                if (inv.TryGetValue("volume_mm3", out rawVolume) && rawVolume is double)
                    volume = (double)rawVolume;
            }
            else
            {
                try
                {
                    surfaceArea = MeasureSheetBodyAreaMm2(part, body, uf, "M3_ANALYSIS_STATE_UNKNOWN");
                }
                catch (Exception ex)
                {
                    if (Ug11P2ReadSupport.IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN"))
                        throw;
                    surfaceArea = null;
                }
            }
            object rawBbox = null;
            inv.TryGetValue("bbox_mm", out rawBbox);
            if (rawBbox == null && inv.ContainsKey("wcs_box_enclosure_absolute_mm"))
                rawBbox = inv["wcs_box_enclosure_absolute_mm"];
            double[] bbox = null;
            try
            {
                if (rawBbox != null)
                    bbox = Ug11P2ReadSupport.ReadNumberArray(rawBbox, 6);
            }
            catch (Exception)
            {
                bbox = null;
            }

            Face[] faces = null;
            Edge[] edges = null;
            try { faces = body.GetFaces(); } catch (Exception) { faces = null; }
            try { edges = body.GetEdges(); } catch (Exception) { edges = null; }
            if (faces == null) faces = new Face[0];
            if (edges == null) edges = new Edge[0];
            List<Dictionary<string, object>> faceDescs = new List<Dictionary<string, object>>(faces.Length);
            foreach (Face face in faces)
            {
                if (face == null || String.IsNullOrEmpty(face.JournalIdentifier))
                    continue;
                string faceType = "UNKNOWN";
                try { faceType = face.SolidFaceType.ToString(); } catch (Exception) { }
                int ufType = -1;
                int sense = 0;
                List<object> boxList = null;
                List<object> samples = new List<object>();
                try
                {
                    double radius, radiusData;
                    double[] pt = new double[3];
                    double[] norm = new double[3];
                    double[] box = new double[6];
                    uf.Modl.AskFaceData(face.Tag, out ufType, pt, norm, box, out radius, out radiusData, out sense);
                    boxList = Ug11P2ReadSupport.NumberList(box);
                    double[] uv = new double[4];
                    uf.Modl.AskFaceUvMinmax(face.Tag, uv);
                    for (int iu = 0; iu <= 2; iu++)
                    {
                        for (int iv = 0; iv <= 2; iv++)
                        {
                            double[] at = new double[] {
                                uv[0] + (uv[1] - uv[0]) * iu / 2.0,
                                uv[2] + (uv[3] - uv[2]) * iv / 2.0
                            };
                            double[] sPt = new double[3], sDu = new double[3], sDv = new double[3],
                                sDuu = new double[3], sDvv = new double[3], sNorm = new double[3], sRad = new double[2];
                            uf.Modl.AskFaceProps(face.Tag, at, sPt, sDu, sDv, sDuu, sDvv, sNorm, sRad);
                            samples.Add(new List<object> { Ug11P2ReadSupport.NumberList(sPt), Ug11P2ReadSupport.NumberList(sNorm) });
                        }
                    }
                }
                catch (Exception)
                {
                    // Exotic or degenerate face: keep fallback descriptor instead of aborting snapshot.
                    samples.Clear();
                }
                faceDescs.Add(new Dictionary<string, object>(StringComparer.Ordinal) {
                    { "journal_id", face.JournalIdentifier },
                    { "face_type", faceType },
                    { "uf_type", ufType },
                    { "sense", sense },
                    { "box", boxList },
                    { "samples", samples }
                });
            }
            faceDescs.Sort(CompareWorldSubRecords);

            List<Dictionary<string, object>> edgeDescs = new List<Dictionary<string, object>>(edges.Length);
            foreach (Edge edge in edges)
            {
                if (edge == null || String.IsNullOrEmpty(edge.JournalIdentifier))
                    continue;
                string edgeType = "UNKNOWN";
                try { edgeType = edge.SolidEdgeType.ToString(); } catch (Exception) { }
                List<object> samples = new List<object>();
                IntPtr evaluator = IntPtr.Zero;
                try
                {
                    uf.Eval.Initialize2(edge.Tag, out evaluator);
                    double[] limits = new double[2];
                    uf.Eval.AskLimits(evaluator, limits);
                    for (int i = 0; i <= 4; i++)
                    {
                        double t = limits[0] + (limits[1] - limits[0]) * i / 4.0;
                        double[] ePt = new double[3];
                        uf.Eval.Evaluate(evaluator, 0, t, ePt, new double[0]);
                        samples.Add(Ug11P2ReadSupport.NumberList(ePt));
                    }
                }
                catch (Exception)
                {
                    samples.Clear();
                }
                finally
                {
                    if (evaluator != IntPtr.Zero)
                    {
                        try { uf.Eval.Free(evaluator); } catch (Exception) { }
                    }
                }
                edgeDescs.Add(new Dictionary<string, object>(StringComparer.Ordinal) {
                    { "journal_id", edge.JournalIdentifier },
                    { "edge_type", edgeType },
                    { "samples", samples }
                });
            }
            edgeDescs.Sort(CompareWorldSubRecords);

            list.Add(new Ug11BodyWorldDescriptor
            {
                JournalId = body.JournalIdentifier,
                IsSolid = isSolid,
                VolumeMm3 = volume,
                SurfaceAreaMm2 = surfaceArea,
                BboxMm = bbox,
                FaceCount = faces.Length,
                EdgeCount = edges.Length,
                Faces = faceDescs,
                Edges = edgeDescs
            });
        }

        if (enforcePairwiseUniqueness)
        {
            for (int i = 0; i < list.Count; i++)
            {
                for (int j = i + 1; j < list.Count; j++)
                {
                    if (BodiesWorldEquivalent(list[i], list[j]))
                    {
                        AddUniqueReason(auditSkippedReasons,
                            "duplicate_identical_bodies:" + list[i].JournalId + ":" + list[j].JournalId);
                    }
                }
            }
        }
        return list;
    }

    private static double MeasureSheetBodyAreaMm2(Part part, Body body, UFSession uf, string cleanupErrorCode)
    {
        if (part == null || body == null || body.IsSolidBody)
            throw new M2ModelException("MODEL_READ_FAILED", "sheet surface area requires a native sheet body");
        Face[] faces = body.GetFaces();
        if (faces == null || faces.Length == 0)
            throw new M2ModelException("MODEL_READ_FAILED", "sheet body has no measurable faces");
        Unit areaUnit = part.UnitCollection.FindObject("SquareMilliMeter");
        Unit lengthUnit = part.UnitCollection.FindObject("MilliMeter");
        if (areaUnit == null || lengthUnit == null)
            throw new M2ModelException("MODEL_READ_FAILED", "NX millimeter area/length units are unavailable");
        string unknownCode = String.IsNullOrEmpty(cleanupErrorCode) ? "M3_ANALYSIS_STATE_UNKNOWN" : cleanupErrorCode;
        bool dirtyBefore;
        try { dirtyBefore = uf.Part.IsModified(part.Tag); }
        catch (Exception ex)
        {
            throw new M2ModelException(unknownCode,
                "cannot read part dirty state before sheet surface area measurement (" + ex.GetType().Name + ")");
        }
        bool unknownAlreadyThrown = false;
        try
        {
            double totalArea = 0.0;
            foreach (Face face in faces)
            {
                if (face == null) throw new M2ModelException("MODEL_READ_FAILED", "sheet body contains a null face");
                MeasureFaces measured = null;
                try
                {
                    measured = part.MeasureManager.NewFaceProperties(areaUnit, lengthUnit, 0.999999,
                        new IParameterizedSurface[] { face });
                    if (measured == null || !Ug11P2ReadSupport.IsFinite(measured.Area) || measured.Area <= 0.0)
                        throw new M2ModelException("MODEL_READ_FAILED", "sheet face has non-positive or non-finite surface area");
                    totalArea += measured.Area;
                }
                finally
                {
                    if (measured != null)
                    {
                        try { measured.Dispose(); }
                        catch (Exception ex)
                        {
                            unknownAlreadyThrown = true;
                            throw new M2ModelException(unknownCode,
                                "sheet MeasureFaces cleanup failed (" + ex.GetType().Name + ")");
                        }
                    }
                }
            }
            if (!Ug11P2ReadSupport.IsFinite(totalArea) || totalArea <= 0.0)
                throw new M2ModelException("MODEL_READ_FAILED", "sheet body surface area is non-positive or non-finite");
            return totalArea;
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool dirtyAfter;
                try { dirtyAfter = uf.Part.IsModified(part.Tag); }
                catch (Exception ex)
                {
                    throw new M2ModelException(unknownCode,
                        "cannot read part dirty state after sheet surface area measurement (" + ex.GetType().Name + ")");
                }
                if (dirtyAfter != dirtyBefore)
                    throw new M2ModelException(unknownCode,
                        "sheet body surface area measurement changed part dirty state");
            }
        }
    }

    private static int CompareWorldSubRecords(Dictionary<string, object> a, Dictionary<string, object> b)
    {
        int cmp = String.CompareOrdinal((string)a["journal_id"], (string)b["journal_id"]);
        if (cmp != 0) return cmp;
        return String.CompareOrdinal(M2Json.CanonicalText(a["samples"]), M2Json.CanonicalText(b["samples"]));
    }

    private static Dictionary<string, Ug11PlanarFaceDescriptor> CaptureReferencedPlanarFaces(
        Part part, List<object> features, List<object> sketches, bool verifyBodyUniqueness,
        List<string> auditSkippedReasons, out HashSet<string> skippedSupportFaceKeys)
    {
        skippedSupportFaceKeys = new HashSet<string>(StringComparer.Ordinal);
        List<Ug11ResolvedFace> allFaces = part == null
            ? new List<Ug11ResolvedFace>()
            : Ug11P2ReadSupport.ResolveAllPlanarFaces(part, null);
        Dictionary<string, Ug11ResolvedFace> byTag = new Dictionary<string, Ug11ResolvedFace>(StringComparer.Ordinal);
        foreach (Ug11ResolvedFace rf in allFaces)
            byTag[rf.FaceTag] = rf;

        Dictionary<string, Ug11PlanarFaceDescriptor> map = new Dictionary<string, Ug11PlanarFaceDescriptor>(StringComparer.Ordinal);

        foreach (object fObj in features)
        {
            Dictionary<string, object> f = (Dictionary<string, object>)fObj;
            if (!f.ContainsKey("datum_plane")) continue;
            Dictionary<string, object> dp = (Dictionary<string, object>)f["datum_plane"];
            if (!dp.ContainsKey("support_kind") ||
                !String.Equals(Convert.ToString(dp["support_kind"], CultureInfo.InvariantCulture), "FACE", StringComparison.Ordinal))
                continue;
            string datumId = (string)f["journal_id"];
            string faceKey = "datum:" + datumId;
            object rawDpTag;
            if (!dp.TryGetValue("support_face_tag", out rawDpTag) || rawDpTag == null)
            {
                skippedSupportFaceKeys.Add(faceKey);
                AddUniqueReason(auditSkippedReasons, "manual_datum_support_face_missing_tag:" + datumId);
                continue;
            }
            string fTag = Convert.ToString(rawDpTag, CultureInfo.InvariantCulture);
            if (String.IsNullOrWhiteSpace(fTag))
            {
                skippedSupportFaceKeys.Add(faceKey);
                AddUniqueReason(auditSkippedReasons, "manual_datum_support_face_blank_tag:" + datumId);
                continue;
            }
            Ug11ResolvedFace resolved;
            if (!byTag.TryGetValue(fTag, out resolved))
            {
                skippedSupportFaceKeys.Add(faceKey);
                AddUniqueReason(auditSkippedReasons, "manual_datum_support_face_unresolvable:" + datumId);
                continue;
            }
            Ug11PlanarFaceDescriptor desc = ToPlanarFaceDescriptor(resolved);
            if (verifyBodyUniqueness && CountMatchingPlanarFaces(allFaces, desc) != 1)
            {
                skippedSupportFaceKeys.Add(faceKey);
                AddUniqueReason(auditSkippedReasons, "manual_datum_support_face_ambiguous:" + datumId);
                continue;
            }
            map[faceKey] = desc;
        }

        foreach (object sObj in sketches)
        {
            Dictionary<string, object> s = (Dictionary<string, object>)sObj;
            object rawSup;
            if (!s.TryGetValue("support_association", out rawSup) || !(rawSup is Dictionary<string, object>))
                continue;
            Dictionary<string, object> sup = (Dictionary<string, object>)rawSup;
            string kind = sup.ContainsKey("support_kind") ? Convert.ToString(sup["support_kind"], CultureInfo.InvariantCulture) : null;
            if (kind != "FACE" && kind != "FACE_SELECTOR") continue;
            string sketchId = (string)s["journal_id"];
            string faceKey = "sketch:" + sketchId;
            bool isManagedM4 = String.Equals(kind, "FACE_SELECTOR", StringComparison.Ordinal);
            if (isManagedM4)
            {
                object rawReason;
                string reason = sup.TryGetValue("reason", out rawReason)
                    ? Convert.ToString(rawReason, CultureInfo.InvariantCulture) : null;
                if (!BoolFlag(sup, "native") ||
                    String.Equals(reason, "INCOMPLETE_M4_METADATA", StringComparison.Ordinal))
                    throw new M2ModelException("M4_FACE_ASSOCIATION_INVALID",
                        "sketch support association is invalid or has incomplete M4 metadata");
            }
            object rawTag;
            if (!sup.TryGetValue("support_face_tag", out rawTag) || rawTag == null)
            {
                if (isManagedM4)
                    throw new M2ModelException("M4_FACE_ASSOCIATION_INVALID", "sketch support_face_tag is missing");
                skippedSupportFaceKeys.Add(faceKey);
                AddUniqueReason(auditSkippedReasons, "manual_sketch_support_face_missing_tag:" + sketchId);
                continue;
            }
            string fTag = Convert.ToString(rawTag, CultureInfo.InvariantCulture);
            if (String.IsNullOrWhiteSpace(fTag))
            {
                if (isManagedM4)
                    throw new M2ModelException("M4_FACE_ASSOCIATION_INVALID", "sketch support_face_tag is blank");
                skippedSupportFaceKeys.Add(faceKey);
                AddUniqueReason(auditSkippedReasons, "manual_sketch_support_face_blank_tag:" + sketchId);
                continue;
            }
            Ug11ResolvedFace resolved;
            if (!byTag.TryGetValue(fTag, out resolved))
            {
                if (isManagedM4)
                    throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "Sketch support face could not be resolved");
                skippedSupportFaceKeys.Add(faceKey);
                AddUniqueReason(auditSkippedReasons, "manual_sketch_support_face_unresolvable:" + sketchId);
                continue;
            }
            Ug11PlanarFaceDescriptor desc = ToPlanarFaceDescriptor(resolved);
            if (verifyBodyUniqueness && CountMatchingPlanarFaces(allFaces, desc) != 1)
            {
                if (isManagedM4)
                    throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "Sketch support face has ambiguous world geometry on its body");
                skippedSupportFaceKeys.Add(faceKey);
                AddUniqueReason(auditSkippedReasons, "manual_sketch_support_face_ambiguous:" + sketchId);
                continue;
            }
            map[faceKey] = desc;
        }

        return map;
    }

    private static Ug11PlanarFaceDescriptor ToPlanarFaceDescriptor(Ug11ResolvedFace rf)
    {
        return new Ug11PlanarFaceDescriptor
        {
            BodyId = rf.BodyId,
            FaceId = rf.FaceId,
            Normal = (double[])rf.Normal.Clone(),
            PlaneOffsetMm = rf.PlaneOffset,
            AreaMm2 = rf.AreaMm2,
            BoundsMm = (double[])rf.Bounds.Clone(),
            EdgeCount = rf.EdgeCount
        };
    }

    private static int CountMatchingPlanarFaces(List<Ug11ResolvedFace> allFaces, Ug11PlanarFaceDescriptor target)
    {
        int count = 0;
        foreach (Ug11ResolvedFace cand in allFaces)
        {
            if (PlanarFaceDescriptorsEquivalent(ToPlanarFaceDescriptor(cand), target))
                count++;
        }
        return count;
    }

    private static bool PlanarFaceDescriptorsEquivalent(Ug11PlanarFaceDescriptor a, Ug11PlanarFaceDescriptor b)
    {
        return a != null && b != null &&
            String.Equals(a.BodyId, b.BodyId, StringComparison.Ordinal) &&
            Ug11P2ReadSupport.JournalIdentifiersNear(a.FaceId, b.FaceId) &&
            a.EdgeCount == b.EdgeCount &&
            Ug11P2ReadSupport.VectorNearArray(a.Normal, b.Normal, 1e-6) &&
            Ug11P2ReadSupport.NearlyEqualTol(a.PlaneOffsetMm, b.PlaneOffsetMm, 1e-4) &&
            Ug11P2ReadSupport.NearlyEqualTol(a.AreaMm2, b.AreaMm2, Math.Max(1e-3, Math.Abs(a.AreaMm2) * 1e-5)) &&
            Ug11P2ReadSupport.VectorNearArray(a.BoundsMm, b.BoundsMm, 1e-3);
    }

    private static Dictionary<string, object> CompareSaveSnapshots(
        Ug11SaveSnapshot before, Ug11SaveSnapshot after, List<string> auditSkippedReasons,
        out bool exprOk, out bool geomOk, out bool historyOk, out bool assocOk)
    {
        exprOk = ExpressionsEquivalentAcrossReopen(before.Expressions, after.Expressions);
        bool bodiesOk = BodiesListEquivalent(before.Bodies, after.Bodies);
        bool sketchGeomOk = SketchGeometriesEquivalentAcrossReopen(before.Sketches, after.Sketches);
        List<object> spatialMappings;
        bool spatialOk = SpatialCurvesEquivalentAcrossReopen(before.SpatialCurves, after.SpatialCurves, out spatialMappings);
        geomOk = bodiesOk && sketchGeomOk && spatialOk;
        // Fail-closed on reopen: if pre-save audit succeeded (!beforeSkipped) and post-reopen
        // capture threw (afterSkipped), report MISMATCH instead of silently skipping comparison.
        bool booleansOk = before.BooleanAuditSkipped
            ? true
            : (!after.BooleanAuditSkipped && Ug11BooleanSupport.BooleanDefinitionsEqual(before.BooleanDefinitions, after.BooleanDefinitions));
        bool chamfersOk = before.ChamferAuditSkipped
            ? true
            : (!after.ChamferAuditSkipped && Ug11ChamferSupport.ChamferDefinitionsEqual(before.ChamferDefinitions, after.ChamferDefinitions, true));
        bool edgeBlendsOk = before.EdgeBlendAuditSkipped
            ? true
            : (!after.EdgeBlendAuditSkipped && Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(before.EdgeBlendDefinitions, after.EdgeBlendDefinitions, allowPickHintShift: true));
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        bool mirrorsOk = before.MirrorAuditSkipped
            ? true
            : (!after.MirrorAuditSkipped && M2NxBridge.Ug11FeatureMirrorSupport.MirrorDefinitionsEqual(
                before.MirrorDefinitions, after.MirrorDefinitions, allowPickHintShift: true));
        bool patternsOk = before.PatternAuditSkipped
            ? true
            : (!after.PatternAuditSkipped && M2NxBridge.Ug11FeaturePatternSupport.PatternDefinitionsEqual(
                before.PatternDefinitions, after.PatternDefinitions, allowPickHintShift: true));
        string holeReason = null;
        bool holesOk;
        if (before.HoleAuditSkipped)
            holesOk = true;
        else if (after.HoleAuditSkipped)
        {
            holesOk = false;
            holeReason = "post-reopen hole audit capture failed";
        }
        else
            holesOk = M2NxBridge.Ug11HoleSupport.PersistentDefinitionsEqual(
                before.HoleDefinitions, after.HoleDefinitions, out holeReason);
        bool threadsOk = before.ThreadAuditSkipped
            ? true
            : (!after.ThreadAuditSkipped && M2NxBridge.Ug11ThreadSupport.PersistentDefinitionsEqual(
                before.ThreadDefinitions, after.ThreadDefinitions));
        bool groovesOk = before.GrooveAuditSkipped
            ? true
            : (!after.GrooveAuditSkipped && M2NxBridge.Ug11HelicalGrooveSupport.GrooveDefinitionsEqual(
                before.GrooveDefinitions, after.GrooveDefinitions));
        List<object> sweepMappings = new List<object>();
        string sweepReason = null;
        bool sweepsOk;
        if (before.SweepAuditSkipped)
            sweepsOk = true;
        else if (after.SweepAuditSkipped)
        {
            sweepsOk = false;
            sweepReason = "post-reopen sweep audit capture failed";
        }
        else
            sweepsOk = M2NxBridge.Ug11SweepSupport.PersistentSweepsMatch(
                before.PersistentSweeps, after.PersistentSweeps, out sweepMappings, out sweepReason);
#else
        bool mirrorsOk = true;
        bool patternsOk = true;
        bool holesOk = true;
        string holeReason = null;
        bool threadsOk = true;
        bool groovesOk = true;
        bool sweepsOk = true;
#endif
        // Exclude ONLY support faces skipped before save so any support face that resolved cleanly
        // pre-save and becomes unresolvable after reopen fails closed as MISMATCH.
        HashSet<string> excludedSupportFaceKeys = new HashSet<string>(StringComparer.Ordinal);
        if (before.SkippedSupportFaceKeys != null) excludedSupportFaceKeys.UnionWith(before.SkippedSupportFaceKeys);
        bool compositionOk = true;
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        compositionOk = before.CompositionArtifact == after.CompositionArtifact &&
            (before.CompositionArtifact == null ||
             (CompositionSameTolerance(before.CompositionDistance, after.CompositionDistance) &&
              CompositionSameTolerance(before.CompositionAngle, after.CompositionAngle) &&
              System.Linq.Enumerable.SequenceEqual(before.CompositionFeatures, after.CompositionFeatures)));
#endif
        historyOk = compositionOk && FeaturesEquivalentAcrossReopen(before.Features, after.Features) &&
            SupportFaceMapsEquivalent(before.SupportFacesByKey, after.SupportFacesByKey, "datum:", excludedSupportFaceKeys) &&
            booleansOk && chamfersOk && edgeBlendsOk && mirrorsOk && patternsOk && holesOk && threadsOk && groovesOk && sweepsOk;
        assocOk = SketchAssociationsEquivalentAcrossReopen(before.Sketches, after.Sketches) &&
            SupportFaceMapsEquivalent(before.SupportFacesByKey, after.SupportFacesByKey, "sketch:", excludedSupportFaceKeys);

        Dictionary<string, object> summary = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "expressions", exprOk },
            { "bodies", bodiesOk },
            { "sketch_geometry", sketchGeomOk },
            { "spatial_curves_verified", spatialOk },
            { "spatial_curve_identity_map", spatialMappings },
            { "features", historyOk },
            { "composition_metadata", compositionOk },
            { "boolean_definitions", booleansOk },
            { "chamfer_definitions", chamfersOk },
            { "edge_blend_definitions", edgeBlendsOk },
#if UG11_NATIVE_TRIAL || UG11_DIRECT
            { "mirror_definitions", mirrorsOk },
            { "pattern_definitions", patternsOk },
            { "hole_definitions", holesOk },
            { "thread_definitions", threadsOk },
            { "groove_definitions", groovesOk },
            { "swept_definitions", sweepsOk },
            { "swept_identity_mappings", sweepMappings },
#endif
            { "associations", assocOk }
        };
        if (auditSkippedReasons != null && auditSkippedReasons.Count > 0)
            summary.Add("audit_skipped_reasons", Ug11P2ReadSupport.ObjectStrings(auditSkippedReasons));
        if (!holesOk)
            summary.Add("hole_definitions_reason", "NATIVE_HOLE_DEFINITIONS_CHANGED: " + holeReason);
        if (!threadsOk)
            summary.Add("thread_definitions_reason", "NATIVE_THREAD_DEFINITIONS_CHANGED");
        if (!groovesOk)
            summary.Add("groove_definitions_reason", "NATIVE_GROOVE_DEFINITIONS_CHANGED");
#if UG11_NATIVE_TRIAL || UG11_DIRECT
        if (!sweepsOk)
            summary.Add("swept_definitions_reason", "NATIVE_SWEEP_DEFINITIONS_CHANGED: " + sweepReason);
#endif
        if (!bodiesOk)
            summary.Add("bodies_mismatch", DiagnoseBodiesMismatch(before.Bodies, after.Bodies));
        return summary;
    }

    private static List<object> DiagnoseBodiesMismatch(
        List<Ug11BodyWorldDescriptor> before, List<Ug11BodyWorldDescriptor> after)
    {
        List<object> issues = new List<object>();
        if (before == null || after == null)
        {
            issues.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "kind", "null_body_snapshot" },
                { "before_null", before == null },
                { "after_null", after == null }
            });
            return issues;
        }
        if (before.Count != after.Count)
        {
            issues.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "kind", "count_mismatch" },
                { "before_count", before.Count },
                { "after_count", after.Count }
            });
        }
        for (int i = 0; i < before.Count; i++)
        {
            Ug11BodyWorldDescriptor a = before[i];
            int matchCount = 0;
            for (int j = 0; j < after.Count; j++)
            {
                if (BodiesWorldEquivalent(a, after[j])) matchCount++;
            }
            if (matchCount == 1) continue;
            if (matchCount > 1)
            {
                issues.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "direction", "before_ambiguous" },
                    { "journal_id", a.JournalId },
                    { "is_solid", a.IsSolid },
                    { "match_count", matchCount }
                });
                continue;
            }
            Ug11BodyWorldDescriptor sameJid = null;
            for (int j = 0; j < after.Count; j++)
            {
                if (String.Equals(a.JournalId, after[j].JournalId, StringComparison.Ordinal))
                { sameJid = after[j]; break; }
            }
            Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal);
            item.Add("direction", "before_unmatched");
            item.Add("journal_id", a.JournalId);
            item.Add("is_solid", a.IsSolid);
            item.Add("found_same_jid_after", sameJid != null);
            if (sameJid != null)
            {
                item.Add("same_is_solid", a.IsSolid == sameJid.IsSolid);
                item.Add("face_count_before", a.FaceCount);
                item.Add("face_count_after", sameJid.FaceCount);
                item.Add("edge_count_before", a.EdgeCount);
                item.Add("edge_count_after", sameJid.EdgeCount);
                item.Add("bbox_ok", Ug11P2ReadSupport.VectorNearArray(a.BboxMm, sameJid.BboxMm, 1e-4));
                item.Add("vol_before", a.VolumeMm3.HasValue ? (object)a.VolumeMm3.Value : null);
                item.Add("vol_after", sameJid.VolumeMm3.HasValue ? (object)sameJid.VolumeMm3.Value : null);
                item.Add("area_before", a.SurfaceAreaMm2.HasValue ? (object)a.SurfaceAreaMm2.Value : null);
                item.Add("area_after", sameJid.SurfaceAreaMm2.HasValue ? (object)sameJid.SurfaceAreaMm2.Value : null);
                bool facesOk = UnorderedSubRecordsNear(a.Faces, sameJid.Faces, true);
                bool edgesOk = UnorderedSubRecordsNear(a.Edges, sameJid.Edges, false);
                item.Add("faces_ok", facesOk);
                item.Add("edges_ok", edgesOk);
                if (!facesOk)
                {
                    List<object> badFaces = new List<object>();
                    foreach (Dictionary<string, object> af in a.Faces)
                    {
                        bool fm = false;
                        foreach (Dictionary<string, object> bf in sameJid.Faces)
                            if (SubRecordNear(af, bf, true)) { fm = true; break; }
                        if (!fm && badFaces.Count < 3)
                            badFaces.Add(af["journal_id"] + "|" + af["face_type"]);
                    }
                    item.Add("unmatched_faces_before", badFaces);
                }
                if (!edgesOk)
                {
                    List<object> badEdges = new List<object>();
                    foreach (Dictionary<string, object> ae in a.Edges)
                    {
                        bool em = false;
                        foreach (Dictionary<string, object> be in sameJid.Edges)
                            if (SubRecordNear(ae, be, false)) { em = true; break; }
                        if (!em && badEdges.Count < 3)
                            badEdges.Add(ae["journal_id"] + "|" + ae["edge_type"]);
                    }
                    item.Add("unmatched_edges_before", badEdges);
                }
            }
            issues.Add(item);
        }
        for (int j = 0; j < after.Count; j++)
        {
            Ug11BodyWorldDescriptor b = after[j];
            int matchCount = 0;
            for (int i = 0; i < before.Count; i++)
            {
                if (BodiesWorldEquivalent(before[i], b)) matchCount++;
            }
            if (matchCount == 1) continue;
            Dictionary<string, object> extra = new Dictionary<string, object>(StringComparer.Ordinal);
            extra.Add("direction", matchCount == 0 ? "after_unmatched" : "after_ambiguous");
            extra.Add("journal_id", b.JournalId);
            extra.Add("is_solid", b.IsSolid);
            extra.Add("match_count", matchCount);
            extra.Add("face_count_after", b.FaceCount);
            extra.Add("edge_count_after", b.EdgeCount);
            issues.Add(extra);
        }
        return issues;
    }

    private static bool SupportFaceMapsEquivalent(
        Dictionary<string, Ug11PlanarFaceDescriptor> before,
        Dictionary<string, Ug11PlanarFaceDescriptor> after,
        string prefix,
        HashSet<string> excludedKeys)
    {
        foreach (KeyValuePair<string, Ug11PlanarFaceDescriptor> entry in before)
        {
            if (!entry.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (excludedKeys != null && excludedKeys.Contains(entry.Key)) continue;
            Ug11PlanarFaceDescriptor afterDesc;
            if (!after.TryGetValue(entry.Key, out afterDesc) || !PlanarFaceDescriptorsEquivalent(entry.Value, afterDesc))
                return false;
        }
        foreach (KeyValuePair<string, Ug11PlanarFaceDescriptor> entry in after)
        {
            if (!entry.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (excludedKeys != null && excludedKeys.Contains(entry.Key)) continue;
            if (!before.ContainsKey(entry.Key)) return false;
        }
        return true;
    }

    private static bool ExpressionsEquivalentAcrossReopen(List<object> before, List<object> after)
    {
        if (before.Count != after.Count) return false;
        for (int i = 0; i < before.Count; i++)
        {
            Dictionary<string, object> a = (Dictionary<string, object>)before[i];
            Dictionary<string, object> b = (Dictionary<string, object>)after[i];
            if (!String.Equals((string)a["name"], (string)b["name"], StringComparison.Ordinal) ||
                !Object.Equals(a["unit"], b["unit"]))
                return false;
            string typeA = a.ContainsKey("expression_type") ? (string)a["expression_type"] : "Number";
            string typeB = b.ContainsKey("expression_type") ? (string)b["expression_type"] : "Number";
            if (!String.Equals(typeA, typeB, StringComparison.Ordinal)) return false;
            if (typeA == "Number")
            {
                double valA = Double.Parse((string)a["value"], CultureInfo.InvariantCulture);
                double valB = Double.Parse((string)b["value"], CultureInfo.InvariantCulture);
                if (!Ug11P2ReadSupport.NearlyEqual(valA, valB)) return false;
                double rhsA, rhsB;
                string rhsTextA = (string)a["right_hand_side"];
                string rhsTextB = (string)b["right_hand_side"];
                if (Double.TryParse(rhsTextA, NumberStyles.Float, CultureInfo.InvariantCulture, out rhsA) &&
                    Double.TryParse(rhsTextB, NumberStyles.Float, CultureInfo.InvariantCulture, out rhsB))
                {
                    if (!Ug11P2ReadSupport.NearlyEqual(rhsA, rhsB)) return false;
                }
                else if (!String.Equals(rhsTextA, rhsTextB, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            else if (!String.Equals(M2Json.CanonicalText(a["value"]), M2Json.CanonicalText(b["value"]), StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool BodiesListEquivalent(List<Ug11BodyWorldDescriptor> before, List<Ug11BodyWorldDescriptor> after)
    {
        if (before.Count != after.Count) return false;
        bool[] used = new bool[after.Count];
        for (int i = 0; i < before.Count; i++)
        {
            int found = -1;
            for (int j = 0; j < after.Count; j++)
            {
                if (used[j]) continue;
                if (BodiesWorldEquivalent(before[i], after[j]))
                {
                    found = j;
                    break;
                }
            }
            if (found < 0) return false;
            used[found] = true;
        }
        return true;
    }

    private static bool BodiesWorldEquivalent(Ug11BodyWorldDescriptor a, Ug11BodyWorldDescriptor b)
    {
        if (a == null || b == null || a.IsSolid != b.IsSolid)
            return false;
        if (!String.Equals(a.JournalId, b.JournalId, StringComparison.Ordinal) ||
            a.FaceCount != b.FaceCount || a.EdgeCount != b.EdgeCount)
            return false;
        if ((a.BboxMm == null) != (b.BboxMm == null))
            return false;
        if (a.BboxMm != null && !Ug11P2ReadSupport.VectorNearArray(a.BboxMm, b.BboxMm, 1e-4))
            return false;
        if (a.IsSolid)
        {
            if (a.VolumeMm3.HasValue != b.VolumeMm3.HasValue) return false;
            if (a.VolumeMm3.HasValue)
            {
                double volLimit = Ug11InventoryRevision.VolumeAbsoluteToleranceMm3 +
                    Math.Max(1e-6, Math.Max(Math.Abs(a.VolumeMm3.Value), Math.Abs(b.VolumeMm3.Value)) * 1e-7);
                if (Math.Abs(a.VolumeMm3.Value - b.VolumeMm3.Value) > volLimit)
                    return false;
            }
        }
        else
        {
            if (a.SurfaceAreaMm2.HasValue != b.SurfaceAreaMm2.HasValue) return false;
            if (a.SurfaceAreaMm2.HasValue)
            {
                double areaLimit = Math.Max(1e-4, Math.Max(Math.Abs(a.SurfaceAreaMm2.Value), Math.Abs(b.SurfaceAreaMm2.Value)) * 1e-5);
                if (Math.Abs(a.SurfaceAreaMm2.Value - b.SurfaceAreaMm2.Value) > areaLimit)
                    return false;
            }
        }

        return UnorderedSubRecordsNear(a.Faces, b.Faces, true) &&
            UnorderedSubRecordsNear(a.Edges, b.Edges, false);
    }

    private static bool UnorderedSubRecordsNear(List<Dictionary<string, object>> left, List<Dictionary<string, object>> right, bool isFace)
    {
        if (left.Count != right.Count) return false;
        bool[] used = new bool[right.Count];
        for (int i = 0; i < left.Count; i++)
        {
            int match = -1;
            for (int j = 0; j < right.Count; j++)
            {
                if (used[j]) continue;
                if (SubRecordNear(left[i], right[j], isFace))
                {
                    match = j;
                    break;
                }
            }
            if (match < 0) return false;
            used[match] = true;
        }
        return true;
    }

    private static bool SubRecordNear(Dictionary<string, object> a, Dictionary<string, object> b, bool isFace)
    {
        if (!Ug11P2ReadSupport.JournalIdentifiersNear((string)a["journal_id"], (string)b["journal_id"]))
            return false;
        if (isFace)
        {
            if (!String.Equals((string)a["face_type"], (string)b["face_type"], StringComparison.Ordinal) ||
                !Object.Equals(a["uf_type"], b["uf_type"]) || !Object.Equals(a["sense"], b["sense"]))
                return false;
            List<object> sA = (List<object>)a["samples"];
            List<object> sB = (List<object>)b["samples"];
            if (sA == null || sB == null || sA.Count != sB.Count) return false;
            for (int i = 0; i < sA.Count; i++)
            {
                List<object> pairA = (List<object>)sA[i];
                List<object> pairB = (List<object>)sB[i];
                if (!Ug11P2ReadSupport.VectorNearArray(Ug11P2ReadSupport.ReadNumberArray(pairA[0], 3),
                        Ug11P2ReadSupport.ReadNumberArray(pairB[0], 3), 1e-3) ||
                    !Ug11P2ReadSupport.VectorNearArray(Ug11P2ReadSupport.ReadNumberArray(pairA[1], 3),
                        Ug11P2ReadSupport.ReadNumberArray(pairB[1], 3), 1e-5))
                    return false;
            }
            return true;
        }
        if (!String.Equals((string)a["edge_type"], (string)b["edge_type"], StringComparison.Ordinal))
            return false;
        List<object> eA = (List<object>)a["samples"];
        List<object> eB = (List<object>)b["samples"];
        if (eA == null || eB == null || eA.Count != eB.Count) return false;
        bool forward = true;
        bool reverse = true;
        for (int i = 0; i < eA.Count; i++)
        {
            double[] pA = Ug11P2ReadSupport.ReadNumberArray(eA[i], 3);
            double[] pBFwd = Ug11P2ReadSupport.ReadNumberArray(eB[i], 3);
            double[] pBRev = Ug11P2ReadSupport.ReadNumberArray(eB[eB.Count - 1 - i], 3);
            if (!Ug11P2ReadSupport.VectorNearArray(pA, pBFwd, 1e-3)) forward = false;
            if (!Ug11P2ReadSupport.VectorNearArray(pA, pBRev, 1e-3)) reverse = false;
        }
        return forward || reverse;
    }

    private static bool FeaturesEquivalentAcrossReopen(List<object> before, List<object> after)
    {
        if (before.Count != after.Count) return false;
        for (int i = 0; i < before.Count; i++)
        {
            Dictionary<string, object> a = StripSessionTags((Dictionary<string, object>)before[i]);
            Dictionary<string, object> b = StripSessionTags((Dictionary<string, object>)after[i]);
            if (!ToleranceEqualObjects(a, b) && !TwoLineDatumFeatureSwappedEquivalent(a, b))
                return false;
        }
        return true;
    }

    private static bool TwoLineDatumFeatureSwappedEquivalent(Dictionary<string, object> a, Dictionary<string, object> b)
    {
        object dpObjA, dpObjB;
        if (!a.TryGetValue("datum_plane", out dpObjA) || !b.TryGetValue("datum_plane", out dpObjB))
            return false;
        Dictionary<string, object> dpA = dpObjA as Dictionary<string, object>;
        Dictionary<string, object> dpB = dpObjB as Dictionary<string, object>;
        if (dpA == null || dpB == null || !dpA.ContainsKey("mode") ||
            !String.Equals(Convert.ToString(dpA["mode"], CultureInfo.InvariantCulture), "two_lines", StringComparison.Ordinal))
            return false;
        Dictionary<string, object> swappedB = new Dictionary<string, object>(b, StringComparer.Ordinal);
        Dictionary<string, object> swappedDpB = new Dictionary<string, object>(dpB, StringComparer.Ordinal);
        SwapDictKeys(swappedDpB, "line1_start_mm", "line2_start_mm");
        SwapDictKeys(swappedDpB, "line1_end_mm", "line2_end_mm");
        SwapDictKeys(swappedDpB, "line1_source_feature_ids", "line2_source_feature_ids");
        SwapDictKeys(swappedDpB, "line1_endpoint_plane_residuals_mm", "line2_endpoint_plane_residuals_mm");
        swappedB["datum_plane"] = swappedDpB;
        return ToleranceEqualObjects(a, swappedB);
    }

    private static void SwapDictKeys(Dictionary<string, object> dict, string k1, string k2)
    {
        if (dict.ContainsKey(k1) && dict.ContainsKey(k2))
        {
            object tmp = dict[k1];
            dict[k1] = dict[k2];
            dict[k2] = tmp;
        }
    }

    private static bool SketchGeometriesEquivalentAcrossReopen(List<object> before, List<object> after)
    {
        if (before.Count != after.Count) return false;
        for (int i = 0; i < before.Count; i++)
        {
            Dictionary<string, object> a = (Dictionary<string, object>)before[i];
            Dictionary<string, object> b = (Dictionary<string, object>)after[i];
            string[] keys = new string[] {
                "journal_id", "feature_journal_id", "status", "degrees_of_freedom",
                "origin", "normal", "x_axis", "y_axis"
            };
            foreach (string k in keys)
            {
                if (!ToleranceEqualObjects(a[k], b[k])) return false;
            }
            List<object> cleanGeomA = StripGeometryListJournalIds((List<object>)a["geometry"]);
            List<object> cleanGeomB = StripGeometryListJournalIds((List<object>)b["geometry"]);
            if (!UnorderedObjectsToleranceEqual(cleanGeomA, cleanGeomB))
                return false;
        }
        return true;
    }

    private static List<object> StripGeometryListJournalIds(List<object> rawList)
    {
        List<object> clean = new List<object>(rawList.Count);
        foreach (object item in rawList)
        {
            Dictionary<string, object> d = (Dictionary<string, object>)item;
            Dictionary<string, object> copy = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object> kv in d)
            {
                if (kv.Key == "journal_id") continue;
                copy[kv.Key] = kv.Value;
            }
            clean.Add(copy);
        }
        return clean;
    }

    private static bool SketchAssociationsEquivalentAcrossReopen(List<object> before, List<object> after)
    {
        if (before.Count != after.Count) return false;
        for (int i = 0; i < before.Count; i++)
        {
            Dictionary<string, object> a = (Dictionary<string, object>)before[i];
            Dictionary<string, object> b = (Dictionary<string, object>)after[i];
            if (!ToleranceEqualObjects(a["parent_feature_ids"], b["parent_feature_ids"]))
                return false;
            Dictionary<string, string> curveMapA;
            Dictionary<string, string> curveMapB;
            if (!TryBuildCurveBijectionMaps((List<object>)a["geometry"], (List<object>)b["geometry"], out curveMapA, out curveMapB))
                return false;
            List<object> normConsA = NormalizeConstraintsForReopen((List<object>)a["constraints"], curveMapA);
            List<object> normConsB = NormalizeConstraintsForReopen((List<object>)b["constraints"], curveMapB);
            if (!UnorderedObjectsToleranceEqual(normConsA, normConsB))
                return false;
            object supA, supB;
            bool hasA = a.TryGetValue("support_association", out supA) && supA is Dictionary<string, object>;
            bool hasB = b.TryGetValue("support_association", out supB) && supB is Dictionary<string, object>;
            if (hasA != hasB) return false;
            if (hasA)
            {
                Dictionary<string, object> cleanA = StripSessionTags((Dictionary<string, object>)supA);
                Dictionary<string, object> cleanB = StripSessionTags((Dictionary<string, object>)supB);
                if (BoolFlag(cleanA, "native") && !BoolFlag(cleanB, "native")) return false;
                if (!ToleranceEqualObjects(cleanA, cleanB)) return false;
            }
        }
        return true;
    }

    private static bool TryBuildCurveBijectionMaps(
        List<object> geomA, List<object> geomB,
        out Dictionary<string, string> mapA, out Dictionary<string, string> mapB)
    {
        mapA = new Dictionary<string, string>(StringComparer.Ordinal);
        mapB = new Dictionary<string, string>(StringComparer.Ordinal);
        if (geomA == null || geomB == null) return geomA == null && geomB == null;
        if (geomA.Count != geomB.Count) return false;

        List<object> cleanA = StripGeometryListJournalIds(geomA);
        List<object> cleanB = StripGeometryListJournalIds(geomB);
        string[] jidA = new string[geomA.Count];
        string[] jidB = new string[geomB.Count];
        Dictionary<string, int> indexByJidB = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < geomA.Count; i++)
        {
            Dictionary<string, object> rawA = geomA[i] as Dictionary<string, object>;
            Dictionary<string, object> rawB = geomB[i] as Dictionary<string, object>;
            if (rawA == null || !rawA.ContainsKey("journal_id") || rawB == null || !rawB.ContainsKey("journal_id"))
                return false;
            jidA[i] = Convert.ToString(rawA["journal_id"], CultureInfo.InvariantCulture);
            jidB[i] = Convert.ToString(rawB["journal_id"], CultureInfo.InvariantCulture);
            if (String.IsNullOrEmpty(jidA[i]) || String.IsNullOrEmpty(jidB[i]) || indexByJidB.ContainsKey(jidB[i]))
                return false;
            indexByJidB[jidB[i]] = i;
        }

        bool[] matchedA = new bool[geomA.Count];
        bool[] usedB = new bool[geomB.Count];
        // Pass 1: preserve exact journal_id identity whenever stripped geometry matches.
        for (int i = 0; i < geomA.Count; i++)
        {
            int j;
            if (indexByJidB.TryGetValue(jidA[i], out j) && !usedB[j] && ToleranceEqualObjects(cleanA[i], cleanB[j]))
            {
                matchedA[i] = true;
                usedB[j] = true;
                string token = "CURVE_BIO_" + i.ToString(CultureInfo.InvariantCulture);
                mapA[jidA[i]] = token;
                mapB[jidB[j]] = token;
            }
        }
        // Pass 2: one-to-one stripped-geometry bijection for curves whose transient JID changed across reopen.
        for (int i = 0; i < geomA.Count; i++)
        {
            if (matchedA[i]) continue;
            int found = -1;
            for (int j = 0; j < geomB.Count; j++)
            {
                if (usedB[j]) continue;
                if (ToleranceEqualObjects(cleanA[i], cleanB[j]))
                {
                    found = j;
                    break;
                }
            }
            if (found < 0) return false;
            matchedA[i] = true;
            usedB[found] = true;
            string token = "CURVE_BIO_" + i.ToString(CultureInfo.InvariantCulture);
            mapA[jidA[i]] = token;
            mapB[jidB[found]] = token;
        }
        return true;
    }

    private static List<object> NormalizeConstraintsForReopen(List<object> rawConstraints, Dictionary<string, string> curveMap)
    {
        List<object> list = new List<object>(rawConstraints.Count);
        foreach (object item in rawConstraints)
        {
            Dictionary<string, object> c = (Dictionary<string, object>)item;
            Dictionary<string, object> copy = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object> kv in c)
            {
                if (kv.Key == "journal_id" || kv.Key == "semantic_key") continue;
                if (kv.Key == "geometry_refs")
                {
                    List<object> rawRefs = (List<object>)kv.Value;
                    List<string> normRefs = new List<string>(rawRefs.Count);
                    foreach (object rObj in rawRefs)
                    {
                        string r = Convert.ToString(rObj, CultureInfo.InvariantCulture);
                        int colon = r.LastIndexOf(':');
                        if (colon > 0)
                        {
                            string targetJid = r.Substring(0, colon);
                            string suffix = r.Substring(colon + 1);
                            string mapped;
                            if (!curveMap.TryGetValue(targetJid, out mapped))
                                mapped = "SKETCH_REF";
                            normRefs.Add(mapped + ":" + suffix);
                        }
                        else
                        {
                            normRefs.Add(r);
                        }
                    }
                    normRefs.Sort(StringComparer.Ordinal);
                    copy[kv.Key] = Ug11P2ReadSupport.ObjectStrings(normRefs);
                }
                else
                {
                    copy[kv.Key] = kv.Value;
                }
            }
            list.Add(copy);
        }
        return list;
    }

    private static bool UnorderedObjectsToleranceEqual(List<object> left, List<object> right)
    {
        if (left == null || right == null) return left == null && right == null;
        if (left.Count != right.Count) return false;
        bool[] used = new bool[right.Count];
        for (int i = 0; i < left.Count; i++)
        {
            int match = -1;
            for (int j = 0; j < right.Count; j++)
            {
                if (used[j]) continue;
                if (ToleranceEqualObjects(left[i], right[j]))
                {
                    match = j;
                    break;
                }
            }
            if (match < 0) return false;
            used[match] = true;
        }
        return true;
    }

    private static Dictionary<string, object> StripSessionTags(IDictionary<string, object> src)
    {
        if (src == null) return null;
        bool nonFixedDatumPlane = src.ContainsKey("mode") && src.ContainsKey("corner_points") &&
            !String.Equals(Convert.ToString(src["mode"], CultureInfo.InvariantCulture), "fixed", StringComparison.Ordinal);
        Dictionary<string, object> clean = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object> kv in src)
        {
            if (kv.Key == "tag" || kv.Key == "parent_csys_tag" ||
                kv.Key == "support_face_tag" || kv.Key == "plane_journal_id" || kv.Key == "corner_points" ||
                kv.Key == "axis_line_id" || kv.Key == "axis_line_tag" || kv.Key == "axis_object_tag" ||
                kv.Key == "line1_id" || kv.Key == "line2_id" ||
                kv.Key == "line1_tag" || kv.Key == "line2_tag" ||
                kv.Key == "native_geometry_line_ids" || kv.Key == "native_geometry_ids")
                continue;
            if (nonFixedDatumPlane && (kv.Key == "x_axis" || kv.Key == "y_axis" || kv.Key == "x_axis_source"))
                continue;
            clean[kv.Key] = StripSessionTagsValue(kv.Value);
        }
        return clean;
    }

    private static object StripSessionTagsValue(object value)
    {
        IDictionary<string, object> subDict = value as IDictionary<string, object>;
        if (subDict != null)
            return StripSessionTags(subDict);
        List<object> subList = value as List<object>;
        if (subList != null)
        {
            List<object> cleanList = new List<object>(subList.Count);
            foreach (object item in subList)
                cleanList.Add(StripSessionTagsValue(item));
            return cleanList;
        }
        object[] subArray = value as object[];
        if (subArray != null)
        {
            List<object> cleanArray = new List<object>(subArray.Length);
            for (int i = 0; i < subArray.Length; i++)
                cleanArray.Add(StripSessionTagsValue(subArray[i]));
            return cleanArray;
        }
        if (value is string || value is System.Collections.IDictionary)
            return value;
        System.Collections.IEnumerable subEnumerable = value as System.Collections.IEnumerable;
        if (subEnumerable != null)
        {
            List<object> cleanEnumerable = new List<object>();
            foreach (object item in subEnumerable)
                cleanEnumerable.Add(StripSessionTagsValue(item));
            return cleanEnumerable;
        }
        return value;
    }

    // UG11 can renumber bare ENTITY curve JournalIdentifiers on unrelated sketches
    // when an associative CPROJ updates elsewhere in the part. Within the same NX
    // session, compare sketch-level metadata directly and match non-downstream curve
    // geometry and constraints strictly 1-to-1 by invariant NX Tag.
    private static bool NonDownstreamSketchesEquivalent(
        Dictionary<string, object> beforeMap, Dictionary<string, object> afterMap,
        Dictionary<string, Dictionary<string, object>> beforeGeomByTag,
        Dictionary<string, Dictionary<string, object>> afterGeomByTag,
        Dictionary<string, Dictionary<string, object>> beforeConsByTag,
        Dictionary<string, Dictionary<string, object>> afterConsByTag,
        out string diff)
    {
        diff = null;
        if (beforeMap == null || afterMap == null || beforeMap.Count != afterMap.Count ||
            beforeGeomByTag == null || afterGeomByTag == null || beforeGeomByTag.Count != afterGeomByTag.Count ||
            beforeConsByTag == null || afterConsByTag == null || beforeConsByTag.Count != afterConsByTag.Count)
        {
            diff = "non-downstream sketch count mismatch";
            return false;
        }
        foreach (KeyValuePair<string, object> kv in beforeMap)
        {
            object rawAfter;
            if (!afterMap.TryGetValue(kv.Key, out rawAfter))
            {
                diff = kv.Key + " missing";
                return false;
            }
            Dictionary<string, object> a = kv.Value as Dictionary<string, object>;
            Dictionary<string, object> b = rawAfter as Dictionary<string, object>;
            if (a == null || b == null || a.Count != b.Count)
            {
                diff = kv.Key + " structure mismatch";
                return false;
            }
            foreach (KeyValuePair<string, object> field in a)
            {
                if (field.Key == "geometry" || field.Key == "constraints") continue;
                object bVal;
                if (!b.TryGetValue(field.Key, out bVal) ||
                    !ToleranceEqualObjectsWithDiff(field.Value, bVal, kv.Key + "." + field.Key, out diff))
                    return false;
            }
            Dictionary<string, object> geomBefore, geomAfter;
            if (!beforeGeomByTag.TryGetValue(kv.Key, out geomBefore) ||
                !afterGeomByTag.TryGetValue(kv.Key, out geomAfter) ||
                !ToleranceEqualObjectsWithDiff(geomBefore, geomAfter, kv.Key + ".geometry_by_tag", out diff))
                return false;

            Dictionary<string, object> consBefore, consAfter;
            if (!beforeConsByTag.TryGetValue(kv.Key, out consBefore) ||
                !afterConsByTag.TryGetValue(kv.Key, out consAfter) ||
                !ToleranceEqualObjectsWithDiff(consBefore, consAfter, kv.Key + ".constraints_by_tag", out diff))
                return false;
        }
        return true;
    }

    private static bool ToleranceEqualObjects(object left, object right)
    {
        string ignored;
        return ToleranceEqualObjectsWithDiff(left, right, "", out ignored);
    }

    private static bool IsFaceJournalIdPath(string path)
    {
        if (String.IsNullOrEmpty(path)) return false;
        return String.Equals(path, "support_face_id", StringComparison.Ordinal) ||
            path.EndsWith(".support_face_id", StringComparison.Ordinal) ||
            String.Equals(path, "face_journal_id", StringComparison.Ordinal) ||
            path.EndsWith(".face_journal_id", StringComparison.Ordinal);
    }

    private static bool ToleranceEqualObjectsWithDiff(object left, object right, string path, out string diff,
        bool spatial = false)
    {
        diff = null;
        if (left == null || right == null)
        {
            if (left == null && right == null) return true;
            diff = path + " null mismatch";
            return false;
        }
        double tolerance = spatial ? (path.EndsWith("_rad", StringComparison.Ordinal) ? 1e-7 : 1e-6) : 1e-4;
        if (left is double || right is double)
        {
            if (!(left is double) || !(right is double)) { diff = path + " type mismatch"; return false; }
            if (Ug11P2ReadSupport.NearlyEqualTol((double)left, (double)right, tolerance)) return true;
            diff = path + " " + left + " != " + right;
            return false;
        }
        string sLeft = left as string;
        string sRight = right as string;
        if (sLeft != null && sRight != null)
        {
            if (String.Equals(sLeft, sRight, StringComparison.Ordinal)) return true;
            if (spatial && path.EndsWith(".v3_persistent_id", StringComparison.Ordinal))
            {
                diff = path + " changed";
                return false;
            }
            if (IsFaceJournalIdPath(path) && Ug11P2ReadSupport.JournalIdentifiersNear(sLeft, sRight)) return true;
            double dA, dB;
            if (Double.TryParse(sLeft, NumberStyles.Float, CultureInfo.InvariantCulture, out dA) &&
                Double.TryParse(sRight, NumberStyles.Float, CultureInfo.InvariantCulture, out dB) &&
                Ug11P2ReadSupport.NearlyEqualTol(dA, dB, tolerance))
                return true;
            diff = path + " '" + sLeft + "' != '" + sRight + "'";
            return false;
        }
        Dictionary<string, object> dLeft = left as Dictionary<string, object>;
        Dictionary<string, object> dRight = right as Dictionary<string, object>;
        if (dLeft != null || dRight != null)
        {
            if (dLeft == null || dRight == null || dLeft.Count != dRight.Count)
            {
                diff = path + " dict count mismatch";
                return false;
            }
            foreach (KeyValuePair<string, object> kv in dLeft)
            {
                object rVal;
                string childPath = String.IsNullOrEmpty(path) ? kv.Key : path + "." + kv.Key;
                if (!dRight.TryGetValue(kv.Key, out rVal)) { diff = childPath + " missing"; return false; }
                if (!ToleranceEqualObjectsWithDiff(kv.Value, rVal, childPath, out diff, spatial)) return false;
            }
            return true;
        }
        List<object> lLeft = left as List<object>;
        List<object> lRight = right as List<object>;
        if (lLeft != null || lRight != null)
        {
            if (lLeft == null || lRight == null || lLeft.Count != lRight.Count)
            {
                diff = path + " list count mismatch";
                return false;
            }
            for (int i = 0; i < lLeft.Count; i++)
                if (!ToleranceEqualObjectsWithDiff(lLeft[i], lRight[i], path + "[" + i + "]", out diff, spatial)) return false;
            return true;
        }
        if (Object.Equals(left, right)) return true;
        diff = path + " " + left + " != " + right;
        return false;
    }
}
