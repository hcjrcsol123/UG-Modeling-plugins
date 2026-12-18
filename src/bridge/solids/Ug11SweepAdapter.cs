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
           source.PathCurveIds==null || source.PathCurveIds.Length<1 || source.PathCurveIds.Length>32 ||
           (source.ProfileOutput!="solid" && source.ProfileOutput!="sheet") ||
           (source.OrientationMode!="transport" && source.OrientationMode!="linear_twist") || !Read.IsFinite(source.TwistAngleDeg) ||
           Math.Abs(source.TwistAngleDeg)>90 || (source.OrientationMode=="transport" && source.TwistAngleDeg!=0))
            throw new M2ModelException("INVALID_REQUEST","invalid sweep request");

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
                Map analysis = V2SketchProfileAnalyzer.AnalyzeF12WholeSketchSection(part, sketch);
                if (!Profiles.IsWholeSketchSectionVerified(analysis))
                    throw new M2ModelException("UNSUPPORTED_PROFILE", "Whole-sketch profile analysis did not verify.");
                int opens = Profiles.ReadProfileCount(analysis, "open_component_count");
                int closed = Profiles.ReadProfileCount(analysis, "valid_closed_component_count");
                if (opens + closed != 1 || (source.ProfileOutput == "solid" && closed != 1))
                    throw new M2ModelException("UNSUPPORTED_PROFILE", "Exactly one supported profile component is required.");

                plan.SourceSketch = sketch;
                plan.SketchId = source.SketchId;
                plan.ProfileAnalysis = analysis;
                plan.ExpressionsBefore = (List<object>)captured["expressions"];
                Ug11SweepState data = plan.Sweep = new Ug11SweepState {
                    Binding = binding, Path = path, Points = points,
                    Request = new M3SweepRequest {
                        RevisionId = source.RevisionId, SketchId = source.SketchId,
                        PathCurveIds = (string[])source.PathCurveIds.Clone(), ProfileOutput = source.ProfileOutput,
                        OrientationMode = source.OrientationMode, TwistAngleDeg = source.TwistAngleDeg,
                        FeatureName = source.FeatureName
                    },
                    ProfileFingerprint = Profiles.GetProfileFingerprint(analysis, "input_geometry_domain_fingerprint"),
                    PriorDefinitions = SweepSupport.CaptureSweepDefinitions(part, null),
                    SketchDatumDefinitions = SweepSupport.F21CaptureSketchDatums(part)
                };
                try { F21SweepDefinitionComparison.Normalize(data.PriorDefinitions); }
                catch (F21SweepDefinitionComparison.UnsupportedDefinitionException ex)
                { throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION", ex.Message); }
                Feature[] parents = sketch.Feature.GetParents();
                if (parents.Length != 1 || !data.SketchDatumDefinitions.ContainsKey(parents[0].JournalIdentifier))
                    throw new M2ModelException("UNSUPPORTED_PROFILE", "Sketch requires an internal XY datum coordinate system.");
                List<object> support;
                if (!SweepAssociations(part, plan, out support))
                    throw new M2ModelException("UNSUPPORTED_SWEEP_PRESERVATION", "Sketch support association is invalid.");
                data.SupportBefore = support;
                data.FeatureTagsBefore = new HashSet<Tag>();
                foreach (Feature existing in part.Features.GetFeatures()) data.FeatureTagsBefore.Add(existing.Tag);
                data.PointTagsBefore = new HashSet<Tag>();
                foreach (NXOpen.Point point in part.Points.ToArray()) data.PointTagsBefore.Add(point.Tag);
                data.DirectionTagsBefore = new HashSet<Tag>();
                foreach (Direction direction in part.Directions.ToArray()) data.DirectionTagsBefore.Add(direction.Tag);
                data.AxisTagsBefore = new HashSet<Tag>();
                foreach (Axis axis in part.Axes.ToArray()) data.AxisTagsBefore.Add(axis.Tag);
                data.ExpressionTagsBefore = new HashSet<Tag>();
                foreach (Expression expression in part.Expressions.ToArray()) data.ExpressionTagsBefore.Add(expression.Tag);
                CaptureSweepBystanders(state, plan);
                if (!Read.SameTagSets(plan.ObjectTagsBefore, Read.SnapshotPartObjectTags(part, UFSession.GetUFSession())))
                    throw Profiles.AnalysisStateUnknown("Sweep preparation changed work-part objects", null);

                Dictionary<string,object> view=new Dictionary<string,object>{{"kind","create_sweep"},{"revision_id",binding.RevisionId},{"sketch_id",plan.SketchId},
                    {"path_curve_ids",source.PathCurveIds.Clone()},{"path_points_mm",Array.ConvertAll(points, p => (double[])p.Clone())},{"profile_output",source.ProfileOutput},
                    {"orientation_mode",source.OrientationMode},{"twist_angle_deg",source.TwistAngleDeg},{"profile_analysis",analysis},
                    {"supported_domain","One active Line polygon or chain; ordered, tangent-continuous independent Line/Arc path from sketch origin at a unique profile vertex. Geometry verification uses finite samples."}};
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

    private static void CaptureSweepBystanders(State state, Ug11FeaturePlan plan)
    {
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        plan.ExistingChamferDefinitionsBefore = Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(part, null, "M3_ANALYSIS_STATE_UNKNOWN");
        plan.ExistingEdgeBlendDefinitionsBefore = Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(part, null, "M3_ANALYSIS_STATE_UNKNOWN");
        plan.ExistingMirrorsBefore = Ug11BoxEdgeSupport.CaptureMirrorBaseline(state.Session, part);
        plan.ExistingPatternsBefore = Ug11FeaturePatternSupport.CapturePatternBaseline(state.Session, part);
        plan.ExistingHolesBefore = Ug11HoleSupport.CaptureHoleBaseline(state.Session, uf, part);
        plan.Sweep.Booleans = Ug11BooleanSupport.CaptureExistingBooleanDefinitions(part, null);
        plan.Sweep.Threads = Ug11ThreadSupport.CaptureThreadBaseline(part, uf);
        plan.Sweep.Grooves = Ug11HelicalGrooveSupport.CaptureGrooveBaseline(part, uf);
    }

    private static bool PriorSweepModelMatches(Part part, Ug11FeaturePlan plan, string excludeId, Map evidence)
    {
        Ug11SweepState data = plan.Sweep;
        Map comparison;
        bool sweeps = F21SweepDefinitionComparison.Compare(data.PriorDefinitions,
            SweepSupport.CaptureSweepDefinitions(part, excludeId), out comparison);
        bool datums = M2Json.CanonicalText(data.SketchDatumDefinitions) ==
            M2Json.CanonicalText(SweepSupport.F21CaptureSketchDatums(part));
        var now = new Ug11FeaturePlan { Sweep = new Ug11SweepState() };
        CaptureSweepBystanders(plan.Owner, now);
        string reason;
        bool features = Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesBefore, now.ExistingHolesBefore, null, out reason) &&
            Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsBefore, now.ExistingMirrorsBefore) &&
            Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsBefore, now.ExistingPatternsBefore) &&
            Ug11ChamferSupport.RawChamferDefinitionsEqual(plan.ExistingChamferDefinitionsBefore, now.ExistingChamferDefinitionsBefore) &&
            Ug11EdgeBlendSupport.RawEdgeBlendDefinitionsEqual(plan.ExistingEdgeBlendDefinitionsBefore, now.ExistingEdgeBlendDefinitionsBefore) &&
            Ug11BooleanSupport.BooleanDefinitionsEqual(data.Booleans, now.Sweep.Booleans) &&
            Ug11ThreadSupport.PersistentDefinitionsEqual(data.Threads, now.Sweep.Threads) &&
            Ug11HelicalGrooveSupport.GrooveDefinitionsEqual(data.Grooves, now.Sweep.Grooves);
        evidence["prior_definition_diagnostics"] = new Map {
            { "prior_swept", SweepCheck(sweeps, comparison) }, { "sketch_datum", SweepCheck(datums, null) },
            { "f19_related", SweepCheck(features, new Map { { "hole_difference", reason } }) }
        };
        evidence["datum_inventory"] = datums;
        evidence["prior_native_definitions"] = sweeps && datums && features;
        return sweeps && datums && features;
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
        bool preserved = PriorSweepModelMatches(part, plan, null, evidence) && SweepAssociations(part, plan, out support);
        bool dirty = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
        bool tags = Read.SameTagSets(plan.ObjectTagsBefore, Read.SnapshotPartObjectTags(part, uf));
        evidence["inventory"] = inventory;
        evidence["curves"] = curves;
        evidence["body_geometry"] = bodies;
        evidence["dirty_restored"] = dirty;
        evidence["tags_restored"] = tags;
        return preserved && inventory && curves && bodies && dirty && tags;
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
                    V2SweepFactory.NativeResult native = V2SweepFactory.Create(part, plan.SourceSketch, data.Path,
                        data.Points, data.Request.ProfileOutput, data.Request.OrientationMode,
                        data.Request.TwistAngleDeg, data.ProfileFingerprint);
                    NxFeatureNameHelper.Apply(native.Feature, data.Request.FeatureName);
                    plan.CreatedFeature = native.Feature;
                    plan.FeatureId = Read.RequiredJournalId(native.Feature, "sweep feature");
                    if (state.Session.UpdateManager.DoUpdate(stepMark) != 0)
                        throw new M2ModelException("M3_UPDATE_FAILED", "Sweep update failed.");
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

    private static bool F21DefinitionMatches(Ug11FeaturePlan plan,Dictionary<string,object> definition)
    {
        if(definition==null)return false;
        Ug11SweepState d=plan.Sweep; object value;
        if(!definition.TryGetValue("feature_id",out value) || !Object.Equals(value,plan.FeatureId) ||
           !definition.TryGetValue("sketch_feature_id",out value) || !Object.Equals(value,Read.RequiredJournalId(plan.SourceSketch.Feature,"sweep sketch feature")) ||
           !definition.TryGetValue("path_curve_ids",out value) || M2Json.CanonicalText(value)!=M2Json.CanonicalText(d.Request.PathCurveIds) ||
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

    private static bool SweepPreserved(Part part, Ug11FeaturePlan plan, Map current, Swept feature,
        Body body, Dictionary<string, string> prints, Dictionary<string, double?> volumes, out Map evidence)
    {
        evidence = new Map();
        string tag = body.Tag.ToString();
        var prior = new Dictionary<string, string>(prints);
        var priorVolumes = new Dictionary<string, double?>(volumes);
        bool added = prior.Remove(tag) && priorVolumes.Remove(tag) && !plan.BodySignaturesBefore.ContainsKey(tag);
        bool bodies = StringDictionariesEqual(plan.BodySignaturesBefore, prior) &&
            Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, priorVolumes);
        bool curves = Read.CapturePartCurvesSignature(part, null) == plan.CurvesSignatureBefore;
        bool sketches = Ug11InventoryRevision.SketchesEqualIgnoringTransientPlaneIds(plan.SketchesBefore, current["sketches"]);
        bool features;
        var rows = (List<object>)current["features"];
        evidence["prior_inventory_differences"] = Profiles.PreserveFeatureRecords(plan.FeaturesBefore, rows,
            "create", plan.SourceSketch.Feature.JournalIdentifier, plan.FeatureId, null, null, "Swept", out features);
        Ug11SweepState data = plan.Sweep;
        bool owned = rows.Count == plan.FeaturesBefore.Count + 1 && !data.FeatureTagsBefore.Contains(feature.Tag);
        foreach (Feature existing in part.Features.GetFeatures())
            if (existing.Tag != feature.Tag) owned &= data.FeatureTagsBefore.Contains(existing.Tag);
        foreach (NXOpen.Point point in part.Points.ToArray()) owned &= data.PointTagsBefore.Contains(point.Tag);
        foreach (Direction direction in part.Directions.ToArray()) owned &= data.DirectionTagsBefore.Contains(direction.Tag);
        foreach (Axis axis in part.Axes.ToArray()) owned &= data.AxisTagsBefore.Contains(axis.Tag);
        var outputExpressions = new HashSet<Tag>();
        foreach (Expression expression in feature.GetExpressions()) outputExpressions.Add(expression.Tag);
        foreach (Expression expression in part.Expressions.ToArray())
            owned &= data.ExpressionTagsBefore.Contains(expression.Tag) || outputExpressions.Contains(expression.Tag);
        var expressions = new HashSet<string>(StringComparer.Ordinal);
        foreach (object row in (List<object>)current["expressions"]) expressions.Add(M2Json.CanonicalText(row));
        bool priorExpressions = plan.ExpressionsBefore.TrueForAll(row => expressions.Contains(M2Json.CanonicalText(row)));
        bool definitions = PriorSweepModelMatches(part, plan, plan.FeatureId, evidence);
        bool ok = added && bodies && curves && sketches && features && owned && priorExpressions && definitions;
        evidence["status"] = ok ? "VERIFIED" : "MISMATCH";
        evidence["prior_bodies"] = new Map { { "matches", bodies } };
        evidence["body_count_matches"] = prints.Count == plan.BodySignaturesBefore.Count + 1;
        evidence["prior_inventory"] = features;
        evidence["prior_children"] = features;
        evidence["plane_inventory"] = features;
        evidence["new_object_ownership"] = owned && added;
        evidence["curve_inventory"] = curves;
        evidence["sketches_and_helical"] = sketches && definitions;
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
        Swept feature = Read.FindFeature(part, plan.FeatureId) as Swept;
        if (feature == null || !feature.Tag.Equals(plan.CreatedFeature.Tag))
            throw new M2ModelException("PART_VERIFICATION_FAILED", "Sweep feature is missing or replaced.");
        Map definition = V2SweepFactory.ReadIsolated(state.Session, part, feature, plan.SourceSketch, data.Path,
            data.Points, data.ProfileFingerprint, delegate { return SweepSupport.Inventory(part); });
        Body body = Read.FindBody(part, (string)definition["body_id"]);
        Map geometry = V2SweepGeometry.Verify(part, plan.SourceSketch, data.Path, data.Points,
            data.Request.OrientationMode, data.Request.TwistAngleDeg, data.Request.ProfileOutput, body);
        bool coverage = geometry != null && Object.Equals(geometry["status"], "SAMPLED_GEOMETRY_AND_TOPOLOGY_MATCH");
        Dictionary<string, double?> volumes;
        string canonical = Ug11InventoryRevision.SemanticProjection(current, out volumes);
        var prints = Read.CaptureAllBodySignaturesByTag(part);
        string expressions = M2Json.CanonicalText(current["expressions"]);
        Map preservation;
        bool preserved = SweepPreserved(part, plan, current, feature, body, prints, volumes, out preservation);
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
        Map comparison;
        bool native = F21SweepDefinitionComparison.CompareDefinition(data.DefinitionAfter, definition, out comparison)
            && F21DefinitionMatches(plan, definition);
        bool measured = Ug11InventoryRevision.VolumesEqual(plan.VolumesAfter, volumes);
        bool samePrints = StringDictionariesEqual(plan.BodyFingerprintsAfter, prints);
        bool sameGeometry = M2Json.CanonicalText(data.GeometryAfter) == M2Json.CanonicalText(geometry);
        bool sameExpressions = expressions == data.ExpressionsAfter;
        bool history = canonical == plan.CanonicalAfter && (immediate || binding.RevisionId == plan.AppliedRevision);
        bool verified = native && coverage && preserved && measured && samePrints && sameGeometry &&
            sameExpressions && history && supportOk;
        var definitionEvidence = new Map(definition) { { "definition_comparison", comparison } };
        Map checks = new Map {
            { "sweep_definition", SweepCheck(native, definitionEvidence) },
            { "sweep_geometry", SweepCheck(coverage, geometry) },
            { "model_preservation", SweepCheck(preserved, preservation) },
            { "body_effect", SweepCheck(coverage && preserved, new Map { { "matches", coverage && preserved } }) },
            { "geometry", SweepCheck(sameGeometry && sameExpressions, new Map {
                { "matches_execute", sameGeometry }, { "expression_state_matches_execute", sameExpressions } }) },
            { "bodies", SweepCheck(measured && samePrints, new Map {
                { "measurements", new Map { { "matches", measured } } },
                { "fingerprints", new Map { { "matches", samePrints } } } }) },
            { "history", SweepCheck(history, new Map { { "matches_execute", history } }) },
            { "support_associations", SweepCheck(supportOk, new Map { { "associations", support } }) }
        };
        Map result = new Map {
            { "kind", plan.Kind }, { "feature_id", plan.FeatureId },
            { "native_definition", definition }, { "geometry", geometry }
        };
        if (immediate)
        {
            result["model_preservation"] = preservation;
            result["revision_id"] = binding.RevisionId;
        }
        return new M3VerificationResult {
            Verified = verified, RevisionId = binding.RevisionId, Checks = checks, Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Fresh sweep definition, sampled geometry or preservation differs."
        };
    }
}
#endif
