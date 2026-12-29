#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

using Map = System.Collections.Generic.Dictionary<string, object>;
using Read = Ug11P2ReadSupport;
using Profiles = Ug11ExtrudeSupport;
using M2NxBridge;
using SweepSupport = M2NxBridge.Ug11SweepSupport;

public sealed partial class M2OpenModelAdapter : IM3SweepOperationAdapter
{
    private static void ValidateSweepScope(Session session, Part part)
    {
        Ug11WriteScope.Validate(session, part, true);
    }

    public M3PlanSnapshot PrepareSweep(M2ModelBinding binding,M3SweepRequest source)
    {
        if(source==null || String.IsNullOrWhiteSpace(source.RevisionId) || String.IsNullOrWhiteSpace(source.SketchId) ||
           source.PathCurveIds==null || source.PathCurveIds.Length<1 || source.PathCurveIds.Length>64 ||
           (source.ProfileOutput!="solid" && source.ProfileOutput!="sheet") ||
           (source.OrientationMode!="transport" && source.OrientationMode!="linear_twist") || !Read.IsFinite(source.TwistAngleDeg) ||
           Math.Abs(source.TwistAngleDeg)>3600.0 || (source.OrientationMode=="transport" && source.TwistAngleDeg!=0.0))
            throw new M2ModelException("INVALID_REQUEST","invalid sweep request");

        string mode = source.Mode == null ? "create" : source.Mode;
        if (mode != "create" && mode != "unite" && mode != "subtract" && mode != "intersect")
            throw new M2ModelException("INVALID_REQUEST", "mode must be create, unite, subtract or intersect");
        if (mode == "create")
        {
            if (!String.IsNullOrWhiteSpace(source.TargetBodyId))
                throw new M2ModelException("INVALID_REQUEST", "target_body_id is only allowed for boolean sweep modes");
        }
        else
        {
            if (source.ProfileOutput == "sheet")
                throw new M2ModelException("INVALID_REQUEST", "sheet profile_output requires mode == 'create'");
            if (String.IsNullOrWhiteSpace(source.TargetBodyId))
                throw new M2ModelException("INVALID_REQUEST", "target_body_id is required for boolean sweep modes");
        }

        HashSet<string> uniquePathIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string pathId in source.PathCurveIds)
        {
            if (String.IsNullOrWhiteSpace(pathId) || !uniquePathIds.Add(pathId))
                throw new M2ModelException("INVALID_REQUEST", "path_curve_ids must be unique non-empty strings");
        }

        return Ug11Preparation(binding, delegate {
            Map captured;
            State state = Ug11PrepareState(binding, source.RevisionId, out captured, ValidateSweepScope);
            Part part = state.Part;
            Ug11FeaturePlan plan = CreateBasePlan(binding, state, "create_sweep", captured);
            return SweepSupport.Audit(part, delegate {
                Sketch sketch = Read.FindSketch(part, source.SketchId);
                if (!SweepSupport.F21InPart(part, sketch) || sketch.Feature == null)
                    throw new M2ModelException("UNSUPPORTED_PROFILE", "Native work-part sketch required.");
                Curve[] path;
                double[][] points;
                double[] tangent;
                SweepSupport.F21Path(part, sketch, source.PathCurveIds, out path, out points, out tangent);
                SweepSupport.F21Profile(part, sketch, source.ProfileOutput, points[0], tangent);

                Body targetBody = null;
                if (mode != "create")
                {
                    targetBody = Read.FindBody(part, source.TargetBodyId);
                    if (!SweepSupport.F21InPart(part, targetBody))
                        throw new M2ModelException("BODY_NOT_FOUND", "target_body_id must identify a native work-part body");
                    if (!targetBody.IsSolidBody || targetBody.IsSheetBody)
                        throw new M2ModelException("INVALID_REQUEST", "boolean sweep target_body_id must be a solid body");
                }

                Map lightProfile = new Map {
                    { "status", "LIGHT_VERIFIED_S01" },
                    { "sketch_id", source.SketchId }
                };
                plan.SourceSketch = sketch;
                plan.SketchId = source.SketchId;
                plan.ProfileAnalysis = lightProfile;
                plan.TargetBody = targetBody;
                plan.TargetBodyId = mode == "create" ? null : source.TargetBodyId;
                plan.TargetBodyTag = targetBody == null ? null : targetBody.Tag.ToString();
                plan.ExpressionsBefore = (List<object>)captured["expressions"];
                Ug11SweepState data = plan.Sweep = new Ug11SweepState {
                    Binding = binding, Path = path, Points = points,
                    Mode = mode,
                    TargetBody = targetBody,
                    TargetBodyId = mode == "create" ? null : source.TargetBodyId,
                    TargetBodyTag = targetBody == null ? null : targetBody.Tag.ToString(),
                    Request = new M3SweepRequest {
                        RevisionId = source.RevisionId, SketchId = source.SketchId,
                        PathCurveIds = (string[])source.PathCurveIds.Clone(),
                        Mode = mode,
                        TargetBodyId = mode == "create" ? null : source.TargetBodyId,
                        ProfileOutput = source.ProfileOutput,
                        OrientationMode = source.OrientationMode, TwistAngleDeg = source.TwistAngleDeg,
                        FeatureName = source.FeatureName
                    }
                };
                List<object> support;
                if (!SweepAssociations(part, plan, out support))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION", "Sketch support association is invalid.");
                data.SupportBefore = support;
                data.FeatureTagsBefore = new HashSet<Tag>();
                foreach (Feature existing in part.Features.GetFeatures()) data.FeatureTagsBefore.Add(existing.Tag);
                if (!Read.SameTagSets(plan.ObjectTagsBefore, Read.SnapshotPartObjectTags(part, UFSession.GetUFSession())))
                    throw Profiles.AnalysisStateUnknown("Sweep preparation changed work-part objects", null);

                Dictionary<string,object> view=new Dictionary<string,object>{{"kind","create_sweep"},{"revision_id",binding.RevisionId},{"sketch_id",plan.SketchId},
                    {"mode",mode},{"target_body_id",mode=="create"?null:source.TargetBodyId},
                    {"path_curve_ids",source.PathCurveIds.Clone()},{"path_points_mm",Array.ConvertAll(points, p => (double[])p.Clone())},{"profile_output",source.ProfileOutput},
                    {"orientation_mode",source.OrientationMode},{"twist_angle_deg",source.TwistAngleDeg},{"profile_analysis",lightProfile},
                    {"supported_domain","Active Line/Arc/Ellipse/Spline profile (centered or offset); ordered Line/Arc/Ellipse/Spline path not in the section sketch (closed single curve and other-sketch curves allowed); create/unite/subtract/intersect modes; twist [-3600, 3600] deg; S01 light verification."}};
                return new M3PlanSnapshot{Kind="create_sweep",RevisionId=binding.RevisionId,SketchId=plan.SketchId,PublicView=view,AdapterState=plan};
            });
        });
    }

    private static bool SweepAssociations(Part part, Ug11FeaturePlan plan, out List<object> support)
    {
        Map association, frame;
        return ValidateAllM4SelectorSketches(part, plan.SketchId, out support, out association, out frame) &&
            (plan.Sweep.SupportBefore == null || M2Json.CanonicalText(plan.Sweep.SupportBefore) == M2Json.CanonicalText(support));
    }

    private static bool SweepBaselineMatches(Part part, Ug11FeaturePlan plan, Map current, Map evidence)
    {
        UFSession uf = UFSession.GetUFSession();
        Dictionary<string, double?> volumes;
        bool inventory = Ug11InventoryRevision.SemanticProjection(current, out volumes) == plan.CanonicalBefore &&
            Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumes);
        bool curves = Read.CapturePartCurvesSignature(part, null) == plan.CurvesSignatureBefore;
        bool bodies = StringDictionariesEqual(plan.BodySignaturesBefore, Read.CaptureAllBodySignaturesByTag(part));
        List<object> support;
        bool supportOk = SweepAssociations(part, plan, out support);
        bool dirty = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
        bool tags = Read.SameTagSets(plan.ObjectTagsBefore, Read.SnapshotPartObjectTags(part, uf));
        evidence["inventory"] = inventory;
        evidence["curves"] = curves;
        evidence["body_geometry"] = bodies;
        evidence["support_associations"] = supportOk;
        evidence["dirty_restored"] = dirty;
        evidence["tags_restored"] = tags;
        return supportOk && inventory && curves && bodies && dirty && tags;
    }

    private State RequireSweepBinding(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        if (plan == null || plan.Kind != "create_sweep" || plan.Sweep == null)
            throw new M2ModelException("INVALID_PLAN", "Missing UG11 sweep plan.");
        State state = Require(binding);
        string reason = null;
        if (state != plan.Owner || binding != plan.Sweep.Binding || !IsBindingCurrent(binding, out reason))
            throw new M2ModelException("STALE_BINDING", reason ?? "Sweep binding changed.");
        return state;
    }

    private M3ExecutionResult ExecuteSweepPlan(M2ModelBinding binding, M3PlanSnapshot prepared, Ug11FeaturePlan plan)
    {
        State state;
        try
        {
            state = RequireSweepBinding(binding, plan);
            if (prepared == null || prepared.AdapterState != plan || prepared.Kind != plan.Kind || prepared.RevisionId != plan.RevisionId)
                throw new M2ModelException("INVALID_PLAN", "Sweep snapshot does not match its preparation.");
            if (plan.Sweep.Consumed)
                throw new M2ModelException("PLAN_ALREADY_USED", "Sweep plans are single-use.");
            plan.Sweep.Consumed = true;
            Map current;
            Ug11PrepareState(binding, plan.RevisionId, out current, ValidateSweepScope);
            Map evidence = new Map();
            if (!SweepSupport.Audit(state.Part, delegate { return SweepBaselineMatches(state.Part, plan, current, evidence); }))
                throw new M2ModelException("STALE_PLAN", "Model changed since sweep preparation.", evidence);
        }
        catch (Exception ex)
        {
            M2ModelException model = ex as M2ModelException;
            bool unknown = SweepUnknown(ex);
            string code = model == null ? "MODEL_READ_FAILED" : model.Code;
            return new M3ExecutionResult {
                State = unknown ? "UNKNOWN" : "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = unknown ? "M3_ANALYSIS_STATE_UNKNOWN" : code == "STALE_REVISION" ? "STALE_PLAN" : code,
                ErrorMessage = ex.Message, Result = model == null ? null : model.Diagnostics
            };
        }

        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        Map result = new Map();
        Map diagnostics = new Map();
        Ug11SweepState data = plan.Sweep;
        M3ExecutionResult outcome = Ug11WriteTransaction.Execute(state.Session, plan.RevisionId,
            delegate {
                return state.Session.ActiveSketch == null && binding.RevisionId == plan.RevisionId &&
                    uf.Part.IsModified(part.Tag) == plan.DirtyBefore &&
                    Read.SameTagSets(plan.ObjectTagsBefore, Read.SnapshotPartObjectTags(part, uf));
            },
            delegate {
                Session.UndoMarkId stepMark = state.Session.GetNewestUndoMark(Session.MarkVisibility.Invisible);
                try
                {
                    Body targetBody = null;
                    if (data.Mode != "create")
                    {
                        targetBody = Read.FindBody(part, data.TargetBodyId);
                        if (!SweepSupport.F21InPart(part, targetBody) || !targetBody.IsSolidBody || targetBody.IsSheetBody)
                            throw new M2ModelException("BODY_NOT_FOUND", "Sweep target solid body is missing or invalid.");
                        data.TargetBody = targetBody;
                        data.TargetBodyTag = targetBody.Tag.ToString();
                    }
                    V2SweepFactory.NativeResult native = V2SweepFactory.Create(part, plan.SourceSketch, data.Path,
                        data.Points, data.Request.ProfileOutput, data.Request.OrientationMode,
                        data.Request.TwistAngleDeg, null, data.Mode, targetBody);
                    if (native == null || native.Feature == null)
                        throw new M2ModelException("M3_OPERATION_FAILED", "Sweep factory returned no feature.");
                    data.SweptFeature = native.Feature;
                    data.SweptFeatureId = Read.RequiredJournalId(native.Feature, "sweep feature");
                    if (native.BooleanFeature != null)
                    {
                        data.BooleanFeature = native.BooleanFeature;
                        data.BooleanFeatureId = Read.RequiredJournalId(native.BooleanFeature, "sweep boolean feature");
                    }
                    Feature primaryFeature = native.BooleanFeature != null ? native.BooleanFeature : (Feature)native.Feature;
                    NxFeatureNameHelper.Apply(primaryFeature, data.Request.FeatureName);
                    plan.CreatedFeature = primaryFeature;
                    plan.FeatureId = Read.RequiredJournalId(primaryFeature, "sweep feature");
                    if (SimpleFeatureVerification.VerifyUpdate(state.Session, stepMark) != 0)
                        throw new M2ModelException("M3_UPDATE_FAILED", "Sweep update failed.");
                    Body outputBody = ResolveSweepOutputBody(native.OutputBody, native.Feature, native.BooleanFeature, targetBody);
                    if (outputBody == null)
                        throw new M2ModelException("BODY_INCONSISTENT", "Sweep produced no output body.");
                    SimpleFeatureVerification.VerifyBodiesConsistent(new Body[] { outputBody });
                    if (native.BooleanFeature != null)
                        SimpleFeatureVerification.VerifyBodiesConsistent(SimpleFeatureVerification.GetFeatureBodies(native.BooleanFeature));
                    else
                        SimpleFeatureVerification.VerifyBodiesConsistent(SimpleFeatureVerification.GetFeatureBodies(native.Feature));
                    data.OutputBodyId = Read.RequiredJournalId(outputBody, "sweep body");
                    data.OutputBodyTag = outputBody.Tag.ToString();
                    SimpleFeatureVerification.RefreshViews(state.Part);
                    return result;
                }
                catch (Exception ex) { diagnostics["verify_exception"] = ex.GetType().Name + ": " + ex.Message; plan.AnalysisStateUnknown = SweepUnknown(ex); throw; }
            },
            delegate {
                try
                {
                    M3VerificationResult immediate = VerifySweepPlan(binding, plan, true);
                    diagnostics["verification_checks"] = immediate.Checks;
                    if (!immediate.Verified) throw new M2ModelException("F21_POSTCONDITION_FAILED", immediate.ErrorMessage);
                    if (plan.ForcePostCommitVerificationFailureForTesting)
                        throw new M2ModelException("F21_FORCED_POST_COMMIT_FAILURE", "Test-only sweep post-commit failure.");
                    foreach (var field in immediate.Result) result.Add(field.Key, field.Value);
                    plan.AppliedRevision = binding.RevisionId;
                    return true;
                }
                catch (V2SweepGeometry.GeometryMismatchException ex)
                {
                    diagnostics["geometry_mismatch"] = SweepMismatch(ex);
                    throw;
                }
                catch (Exception ex) { diagnostics["verify_exception"] = ex.GetType().Name + ": " + ex.Message; plan.AnalysisStateUnknown = SweepUnknown(ex); throw; }
            },
            delegate {
                Map rollback = plan.RollbackFailureEvidence = new Map { { "executed", true }, { "verified", false } };
                if (plan.AnalysisStateUnknown || state.Session.ActiveSketch != null) return false;
                try
                {
                    bool restored = SweepBaselineMatches(part, plan, Capture(binding, state), rollback);
                    rollback["verified"] = restored;
                    SimpleFeatureVerification.RefreshViews(state.Part);
                    return restored;
                }
                catch (Exception ex) { diagnostics["verify_exception"] = ex.GetType().Name + ": " + ex.Message; plan.AnalysisStateUnknown = SweepUnknown(ex); throw; }
            },
            delegate { return binding.RevisionId; });

        if (outcome.State == "APPLIED")
        {
            plan.Applied = true;
            plan.ExecutionResult = outcome;
            return outcome;
        }
        if (plan.RollbackFailureEvidence != null)
            outcome.Result["rollback_verification"] = plan.RollbackFailureEvidence;
        if (diagnostics.Count != 0)
            outcome.Result["operation_diagnostics"] = diagnostics;
        if (outcome.State == "ROLLED_BACK")
        {
            try
            {
                outcome.Result["rollback_revision_advance"] = AdvanceVerifiedThreadRollbackRevision(binding, state, plan);
                outcome.RevisionId = binding.RevisionId;
                outcome.ErrorCode = "M3_OPERATION_ROLLED_BACK";
            }
            catch (Exception ex)
            {
                outcome.State = "UNKNOWN";
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
                outcome.ErrorMessage = "Sweep rollback revision advance failed. " + ex.Message;
            }
        }
        if (outcome.State == "UNKNOWN")
        {
            outcome.ErrorCode = plan.AnalysisStateUnknown || outcome.ErrorCode == "UNDO_CLEANUP_UNKNOWN"
                ? "M3_ANALYSIS_STATE_UNKNOWN" : "ROLLBACK_UNVERIFIED";
            plan.AnalysisStateUnknown = true;
        }
        return outcome;
    }

    private static Body ResolveSweepOutputBody(Body preferred, Feature sweepFeature, Feature booleanFeature, Body targetBody)
    {
        if (preferred != null) return preferred;
        if (booleanFeature != null)
        {
            Body[] boolBodies = SimpleFeatureVerification.GetFeatureBodies(booleanFeature);
            if (boolBodies != null && boolBodies.Length > 0 && boolBodies[0] != null) return boolBodies[0];
        }
        Body[] sweepBodies = SimpleFeatureVerification.GetFeatureBodies(sweepFeature);
        if (sweepBodies != null && sweepBodies.Length > 0 && sweepBodies[0] != null) return sweepBodies[0];
        return targetBody;
    }

    private static bool F21DefinitionMatches(Ug11FeaturePlan plan,Dictionary<string,object> definition)
    {
        if(definition==null)return false;
        Ug11SweepState d=plan.Sweep; object value;
        if(!definition.TryGetValue("feature_id",out value) || !Object.Equals(value,plan.FeatureId) ||
           !definition.TryGetValue("swept_feature_id",out value) || !Object.Equals(value,d.SweptFeatureId) ||
           !definition.TryGetValue("sketch_feature_id",out value) || !Object.Equals(value,Read.RequiredJournalId(plan.SourceSketch.Feature,"sweep sketch feature")) ||
           !definition.TryGetValue("path_curve_ids",out value) || M2Json.CanonicalText(value)!=M2Json.CanonicalText(d.Request.PathCurveIds) ||
           !definition.TryGetValue("mode",out value) || !Object.Equals(value,d.Mode) ||
           !definition.TryGetValue("boolean_feature_id",out value) || !Object.Equals(value,d.BooleanFeatureId) ||
           !definition.TryGetValue("profile_output",out value) || !Object.Equals(value,d.Request.ProfileOutput) ||
           !definition.TryGetValue("orientation_mode",out value) || !Object.Equals(value,d.Request.OrientationMode) ||
           !definition.TryGetValue("requested_twist_deg",out value) || value==null)return false;
        double twist;
        try{twist=Convert.ToDouble(value,CultureInfo.InvariantCulture);}catch(Exception){return false;}
        return Read.IsFinite(twist) && Math.Abs(twist-d.Request.TwistAngleDeg)<=1.0e-9;
    }


    private static bool SweepUnknown(Exception ex)
    {
        return ex is V2SweepGeometry.CleanupException || ex is V2SweepFactory.ReadStateUnknownException ||
            IsAnalysisStateUnknownException(ex);
    }

    private static Map SweepMismatch(V2SweepGeometry.GeometryMismatchException ex)
    {
        return new Map { { "reason", ex.Message }, { "details", ex.Evidence } };
    }

    private static Map SweepCheck(bool ok, Map evidence)
    {
        return MakeCheck(ok, new Map { { "evidence", evidence } });
    }

    private static bool SweepPreservedLight(Part part, Ug11FeaturePlan plan, Map current, Swept feature,
        Feature boolFeature, Body outputBody, Dictionary<string, string> prints, Dictionary<string, double?> volumes, out Map evidence)
    {
        evidence = new Map();
        Ug11SweepState data = plan.Sweep;
        string outputTag = outputBody.Tag.ToString();
        bool bodyEffectOk;
        bool bodiesOk;
        bool bodyCountOk;
        if (data.Mode == "create")
        {
            var prior = new Dictionary<string, string>(prints);
            var priorVolumes = new Dictionary<string, double?>(volumes);
            bodyEffectOk = prior.Remove(outputTag) && priorVolumes.Remove(outputTag) && !plan.BodySignaturesBefore.ContainsKey(outputTag);
            bodiesOk = StringDictionariesEqual(plan.BodySignaturesBefore, prior) &&
                Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, priorVolumes);
            bodyCountOk = prints.Count == plan.BodySignaturesBefore.Count + 1;
        }
        else
        {
            bodyCountOk = prints.Count <= plan.BodySignaturesBefore.Count;
            bodyEffectOk = prints.ContainsKey(outputTag) &&
                (outputTag == data.TargetBodyTag || !plan.BodySignaturesBefore.ContainsKey(outputTag));
            var nonTargetBefore = new Dictionary<string, string>(StringComparer.Ordinal);
            var nonTargetAfter = new Dictionary<string, string>(StringComparer.Ordinal);
            var nonTargetVolBefore = new Dictionary<string, double?>(StringComparer.Ordinal);
            var nonTargetVolAfter = new Dictionary<string, double?>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in plan.BodySignaturesBefore)
            {
                if (kv.Key == data.TargetBodyTag) continue;
                nonTargetBefore[kv.Key] = kv.Value;
                string actualPrint;
                if (prints.TryGetValue(kv.Key, out actualPrint)) nonTargetAfter[kv.Key] = actualPrint;
                double? volBefore;
                if (plan.VolumesBefore.TryGetValue(kv.Key, out volBefore)) nonTargetVolBefore[kv.Key] = volBefore;
                double? volAfter;
                if (volumes.TryGetValue(kv.Key, out volAfter)) nonTargetVolAfter[kv.Key] = volAfter;
            }
            bodiesOk = StringDictionariesEqual(nonTargetBefore, nonTargetAfter) &&
                Ug11InventoryRevision.VolumesEqual(nonTargetVolBefore, nonTargetVolAfter);
        }

        bool hasDistinctBool = boolFeature != null && !boolFeature.Tag.Equals(feature.Tag);
        int expectedAdded = hasDistinctBool ? 2 : 1;
        HashSet<Tag> currentFeatureTags = new HashSet<Tag>();
        bool owned = !data.FeatureTagsBefore.Contains(feature.Tag) &&
            (boolFeature == null || !data.FeatureTagsBefore.Contains(boolFeature.Tag));
        foreach (Feature existing in part.Features.GetFeatures())
        {
            if (existing == null) continue;
            currentFeatureTags.Add(existing.Tag);
            if (!existing.Tag.Equals(feature.Tag) && (boolFeature == null || !existing.Tag.Equals(boolFeature.Tag)))
                owned &= data.FeatureTagsBefore.Contains(existing.Tag);
        }
        bool allPriorFeaturesKept = true;
        foreach (Tag priorTag in data.FeatureTagsBefore)
            if (!currentFeatureTags.Contains(priorTag)) { allPriorFeaturesKept = false; break; }
        int actualAdded = currentFeatureTags.Count - data.FeatureTagsBefore.Count;
        bool featuresOk = allPriorFeaturesKept && owned && actualAdded == expectedAdded;

        bool curves = Read.CapturePartCurvesSignature(part, null) == plan.CurvesSignatureBefore;
        bool sketches = Ug11InventoryRevision.SketchesEqualIgnoringTransientPlaneIds(plan.SketchesBefore, current["sketches"]);
        var expressions = new HashSet<string>(StringComparer.Ordinal);
        foreach (object row in (List<object>)current["expressions"]) expressions.Add(M2Json.CanonicalText(row));
        bool priorExpressions = plan.ExpressionsBefore.TrueForAll(row => expressions.Contains(M2Json.CanonicalText(row)));
        bool ok = bodyEffectOk && bodiesOk && bodyCountOk && curves && sketches && featuresOk && priorExpressions;
        evidence["status"] = ok ? "VERIFIED" : "MISMATCH";
        evidence["mode"] = data.Mode;
        evidence["prior_bodies"] = new Map { { "matches", bodiesOk } };
        evidence["body_count_matches"] = bodyCountOk;
        evidence["prior_inventory"] = featuresOk;
        evidence["expected_added_features"] = expectedAdded;
        evidence["actual_added_features"] = actualAdded;
        evidence["new_object_ownership"] = owned && bodyEffectOk;
        evidence["curve_inventory"] = curves;
        evidence["sketches"] = sketches;
        evidence["prior_expressions"] = priorExpressions;
        return ok;
    }

    private M3VerificationResult VerifySweepPlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        return VerifySweepPlan(binding, plan, false);
    }

    private M3VerificationResult VerifySweepPlan(M2ModelBinding binding, Ug11FeaturePlan plan, bool immediate)
    {
        try
        {
            State state = RequireSweepBinding(binding, plan);
            if (!immediate && (!plan.Applied || plan.ExecutionResult.State != "APPLIED"))
                throw new M2ModelException("INVALID_PLAN", "Verification requires an applied sweep.");
            if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "End the active sketch.");
            ValidateSweepScope(state.Session, state.Part);
            return SweepSupport.Audit(state.Part, delegate {
                return ReadSweepVerification(binding, state, plan, immediate);
            });
        }
        catch (V2SweepGeometry.GeometryMismatchException ex)
        {
            if (immediate) throw;
            Map mismatch = SweepMismatch(ex);
            return new M3VerificationResult {
                Verified = false, RevisionId = binding.RevisionId,
                Checks = new Map { { "sweep_geometry", SweepCheck(false, mismatch) } },
                Result = new Map { { "kind", plan.Kind }, { "feature_id", plan.FeatureId }, { "geometry", mismatch } },
                ErrorCode = "PART_VERIFICATION_FAILED", ErrorMessage = "Fresh sweep geometry differs: " + ex.Message
            };
        }
        catch (Exception ex)
        {
            if (immediate) throw;
            if (SweepUnknown(ex)) throw Profiles.AnalysisStateUnknown("Sweep verification cleanup failed", ex);
            M2ModelException model = ex as M2ModelException;
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId,
                model == null ? "PART_VERIFICATION_FAILED" : model.Code, ex.Message, "create_sweep");
        }
    }

    private static M3VerificationResult ReadSweepVerification(M2ModelBinding binding, State state,
        Ug11FeaturePlan plan, bool immediate)
    {
        Part part = state.Part;
        Ug11SweepState data = plan.Sweep;
        Map current = Capture(binding, state);
        Swept feature = Read.FindFeature(part, data.SweptFeatureId) as Swept;
        if (feature == null || data.SweptFeature == null || !feature.Tag.Equals(data.SweptFeature.Tag))
            throw new M2ModelException("PART_VERIFICATION_FAILED", "Sweep feature is missing or replaced.");
        Feature boolFeature = null;
        if (!String.IsNullOrEmpty(data.BooleanFeatureId))
        {
            boolFeature = Read.FindFeature(part, data.BooleanFeatureId);
            if (boolFeature == null || data.BooleanFeature == null || !boolFeature.Tag.Equals(data.BooleanFeature.Tag))
                throw new M2ModelException("PART_VERIFICATION_FAILED", "Sweep boolean feature is missing or replaced.");
        }
        Feature primaryFeature = boolFeature != null ? boolFeature : (Feature)feature;
        if (plan.CreatedFeature == null || !primaryFeature.Tag.Equals(plan.CreatedFeature.Tag) ||
            !String.Equals(Read.RequiredJournalId(primaryFeature, "sweep feature"), plan.FeatureId, StringComparison.Ordinal))
            throw new M2ModelException("PART_VERIFICATION_FAILED", "Sweep primary feature identity changed.");
        Body body = null;
        if (!String.IsNullOrEmpty(data.OutputBodyId))
            body = Read.FindBody(part, data.OutputBodyId);
        if (body == null)
            body = ResolveSweepOutputBody(null, feature, boolFeature, null);
        if (body == null || !SweepSupport.F21InPart(part, body))
            throw new M2ModelException("PART_VERIFICATION_FAILED", "Sweep output body is missing or invalid.");
        SimpleFeatureVerification.VerifyBodiesConsistent(new Body[] { body });
        if (boolFeature != null)
            SimpleFeatureVerification.VerifyBodiesConsistent(SimpleFeatureVerification.GetFeatureBodies(boolFeature));
        else
            SimpleFeatureVerification.VerifyBodiesConsistent(SimpleFeatureVerification.GetFeatureBodies(feature));

        Map geometry = V2SweepGeometry.VerifyLight(part, body, data.Request.ProfileOutput);
        bool coverage = geometry != null && Object.Equals(geometry["status"], "LIGHT_VERIFIED_S01");
        Map definition = new Map {
            { "feature_id", plan.FeatureId },
            { "feature_tag", primaryFeature.Tag.ToString() },
            { "feature_type", primaryFeature.FeatureType },
            { "swept_feature_id", data.SweptFeatureId },
            { "swept_feature_tag", feature.Tag.ToString() },
            { "sketch_feature_id", Read.RequiredJournalId(plan.SourceSketch.Feature, "sweep sketch feature") },
            { "path_curve_ids", data.Request.PathCurveIds },
            { "mode", data.Mode },
            { "target_body_id", data.TargetBodyId },
            { "boolean_feature_id", data.BooleanFeatureId },
            { "boolean_feature_tag", boolFeature == null ? null : boolFeature.Tag.ToString() },
            { "body_id", Read.RequiredJournalId(body, "sweep body") },
            { "body_tag", body.Tag.ToString() },
            { "profile_output", data.Request.ProfileOutput },
            { "orientation_mode", data.Request.OrientationMode },
            { "requested_twist_deg", data.Request.TwistAngleDeg },
            { "verification_mode", "LIGHT_VERIFIED_S01" }
        };
        Dictionary<string, double?> volumes;
        string canonical = Ug11InventoryRevision.SemanticProjection(current, out volumes);
        var prints = Read.CaptureAllBodySignaturesByTag(part);
        string expressions = M2Json.CanonicalText(current["expressions"]);
        Map preservation;
        bool preserved = SweepPreservedLight(part, plan, current, feature, boolFeature, body, prints, volumes, out preservation);
        List<object> support;
        bool supportOk = SweepAssociations(part, plan, out support);
        if (immediate)
        {
            data.DefinitionAfter = definition;
            data.GeometryAfter = geometry;
            data.ExpressionsAfter = expressions;
            plan.CanonicalAfter = canonical;
            plan.VolumesAfter = volumes;
            plan.BodyFingerprintsAfter = prints;
        }
        bool native = M2Json.CanonicalText(data.DefinitionAfter) == M2Json.CanonicalText(definition)
            && F21DefinitionMatches(plan, definition);
        bool measured = Ug11InventoryRevision.VolumesEqual(plan.VolumesAfter, volumes);
        bool samePrints = StringDictionariesEqual(plan.BodyFingerprintsAfter, prints);
        bool sameGeometry = M2Json.CanonicalText(data.GeometryAfter) == M2Json.CanonicalText(geometry);
        bool sameExpressions = expressions == data.ExpressionsAfter;
        bool history = canonical == plan.CanonicalAfter && (immediate || binding.RevisionId == plan.AppliedRevision);
        bool verified = native && coverage && preserved && measured && samePrints && sameGeometry &&
            sameExpressions && history && supportOk;
        var definitionEvidence = new Map(definition, StringComparer.Ordinal);
        definitionEvidence["verification_mode"] = "LIGHT_VERIFIED_S01";
        Map checks = new Map {
            { "sweep_definition", SweepCheck(native, definitionEvidence) },
            { "sweep_geometry", SweepCheck(coverage, geometry) },
            { "model_preservation", SweepCheck(preserved, preservation) },
            { "body_effect", SweepCheck(coverage && preserved, new Map { { "matches", coverage && preserved }, { "mode", data.Mode } }) },
            { "geometry", SweepCheck(sameGeometry && sameExpressions, new Map {
                { "matches_execute", sameGeometry }, { "expression_state_matches_execute", sameExpressions } }) },
            { "bodies", SweepCheck(measured && samePrints, new Map {
                { "measurements", new Map { { "matches", measured } } },
                { "fingerprints", new Map { { "matches", samePrints } } } }) },
            { "history", SweepCheck(history, new Map { { "matches_execute", history } }) },
            { "support_associations", SweepCheck(supportOk, new Map { { "associations", support } }) }
        };
        Map result = new Map {
            { "kind", plan.Kind },
            { "feature_id", plan.FeatureId },
            { "swept_feature_id", data.SweptFeatureId },
            { "mode", data.Mode },
            { "body_id", definition["body_id"] },
            { "native_definition", definition },
            { "geometry", geometry }
        };
        if (!String.IsNullOrEmpty(data.BooleanFeatureId))
            result["boolean_feature_id"] = data.BooleanFeatureId;
        if (immediate)
        {
            result["model_preservation"] = preservation;
            result["revision_id"] = binding.RevisionId;
        }
        return new M3VerificationResult {
            Verified = verified, RevisionId = binding.RevisionId, Checks = checks, Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Fresh sweep light verification or preservation check differs."
        };
    }
}
#endif
