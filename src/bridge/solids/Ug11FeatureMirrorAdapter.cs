#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;
using M2NxBridge;
using Map = System.Collections.Generic.Dictionary<string, object>;
using ReadSupport = Ug11P2ReadSupport;
using MirrorSupport = M2NxBridge.Ug11FeatureMirrorSupport;

namespace M2NxBridge
{
    internal sealed class Ug11MirrorState
    {
        internal M2ModelBinding Binding;
        internal M3FeatureMirrorRequest Request;
        internal string PlaneMode;
        internal string PlaneReferenceId;
        internal string PlaneOwnerTag;
        internal string PlaneSurfaceTag;
        internal double[] OriginMm;
        internal double[] Normal;
        internal string SeedTag;
        internal Ug11FeatureMirrorDefinition Definition;
        internal Map Failure;
        internal string RollbackRevision;
        internal string VerifiedAppliedRevision;
    }
}

// The UG11 adapter and its private Ug11FeaturePlan are in the global namespace.
public sealed partial class M2OpenModelAdapter : IM3FeatureMirrorOperationAdapter
{
    private const string MirrorKind = "create_feature_mirror";
    private const string MirrorUnknown = "M3_ANALYSIS_STATE_UNKNOWN";

    public M3PlanSnapshot PrepareFeatureMirror(M2ModelBinding binding, M3FeatureMirrorRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        return Ug11Preparation(binding, delegate
        {
            M3FeatureMirrorRequest input = MirrorSupport.NormalizeAndValidateRequest(request);
            Map captured;
            State state = Ug11PrepareState(binding, input.RevisionId, out captured);
            Part part = state.Part;
            UFSession uf = UFSession.GetUFSession();
            Ug11FeaturePlan plan = CreateBasePlan(binding, state, MirrorKind, captured);
            plan.ForcePostCommitVerificationFailureForTesting = false;
            Feature seed = ReadSupport.FindFeature(part, input.SeedFeatureId);
            Ug11ResolvedMirrorPlane resolved = MirrorSupport.ResolveSeedAndPlane(part, uf, input, seed);
            plan.TargetBodyId = resolved.SeedBodyId;
            plan.TargetBodyTag = resolved.SeedBodyTag;
            plan.Mirror = new Ug11MirrorState
            {
                Binding = binding,
                Request = input,
                PlaneMode = resolved.PlaneMode,
                PlaneReferenceId = resolved.ReferenceId,
                PlaneOwnerTag = resolved.OwnerTag,
                PlaneSurfaceTag = resolved.SurfaceTag,
                OriginMm = (double[])resolved.OriginMm.Clone(),
                Normal = (double[])resolved.Normal.Clone(),
                SeedTag = seed.Tag.ToString()
            };
            if (!ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf)))
                throw new M2ModelException(MirrorUnknown, "Mirror preparation changed the work part inventory.");

            Map preview = new Map(StringComparer.Ordinal)
            {
                { "verification_mode", "S01_light" },
                { "seed_bounds_mm", resolved.SeedBoundsMm == null ? null : resolved.SeedBoundsMm.Clone() },
                { "reflected_bounds_mm", resolved.ExpectedBoundsMm == null ? null : resolved.ExpectedBoundsMm.Clone() }
            };
            Map publicView = new Map(StringComparer.Ordinal)
            {
                { "kind", MirrorKind },
                { "operation_kind", MirrorKind },
                { "revision_id", plan.RevisionId },
                { "prepared_revision", plan.RevisionId },
                { "seed_feature_id", input.SeedFeatureId },
                { "seed_body_id", plan.TargetBodyId },
                { "plane_mode", resolved.PlaneMode },
                { "datum_plane_id", input.DatumPlaneId },
                { "plane_origin_mm", resolved.OriginMm.Clone() },
                { "plane_normal", resolved.Normal.Clone() },
                { "seed_bounds_mm", resolved.SeedBoundsMm == null ? null : resolved.SeedBoundsMm.Clone() },
                { "expected_reflected_bounds_mm", resolved.ExpectedBoundsMm == null ? null : resolved.ExpectedBoundsMm.Clone() },
                { "verification_mode", "S01_light" },
                { "preview", preview }
            };
            // PreparedM3Plan adds the bridge-owned plan_id to this view.
            return new M3PlanSnapshot
            {
                Kind = MirrorKind,
                RevisionId = plan.RevisionId,
                BodyId = plan.TargetBodyId,
                AdapterState = plan,
                PublicView = publicView
            };
        });
    }

    private static bool MirrorBaselineMatches(State state, Ug11FeaturePlan plan, Map captured, Map evidence)
    {
        UFSession uf = UFSession.GetUFSession();
        Part part = state.Part;
        bool activeSketchInactive = state.Session.ActiveSketch == null;
        bool dirty = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
        bool tags = ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf));
        Dictionary<string, double?> volumes;
        bool canonical = captured != null &&
            Ug11InventoryRevision.SemanticProjection(captured, out volumes) == plan.CanonicalBefore &&
            Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumes);
        evidence["active_sketch_inactive"] = activeSketchInactive;
        evidence["dirty_restored"] = dirty;
        evidence["tags_restored"] = tags;
        evidence["canonical_restored"] = canonical;
        return activeSketchInactive && dirty && tags && canonical;
    }

    private static M3VerificationResult ReadFeatureMirrorResult(M2ModelBinding binding, State state,
        Ug11FeaturePlan plan, bool committing)
    {
        Ug11MirrorState mirror = plan.Mirror;
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        Ug11WriteScope.Validate(state.Session, part);
        MirrorFeature feature = ReadSupport.FindFeature(part, plan.FeatureId) as MirrorFeature;
        if (feature == null)
            throw new M2ModelException("PART_VERIFICATION_FAILED", "Created mirror feature could not be found.");
        Feature seed = ReadSupport.FindFeature(part, mirror.Request.SeedFeatureId);
        Ug11FeatureMirrorDefinition actual = Ug11FeatureMirrorFactory.Read(state.Session, uf, part, feature);

        DatumPlane expectedDatum = null;
        Feature expectedOwner = null;
        if (mirror.PlaneMode == "datum" && mirror.Request.DatumPlaneId != null)
        {
            expectedDatum = ReadSupport.FindDatumPlane(part, mirror.Request.DatumPlaneId, out expectedOwner);
        }
        Map definition = MirrorSupport.VerifyMirrorDefinitionLight(
            mirror.Request,
            mirror.PlaneMode,
            mirror.PlaneReferenceId,
            mirror.PlaneOwnerTag,
            mirror.PlaneSurfaceTag,
            mirror.OriginMm,
            mirror.Normal,
            expectedDatum,
            expectedOwner,
            plan.FeatureId,
            actual,
            mirror.Definition);

        Body[] mirrorBodies = SimpleFeatureVerification.GetFeatureBodies(feature);
        Body[] seedBodies = SimpleFeatureVerification.GetFeatureBodies(seed);
        SimpleFeatureVerification.VerifyBodiesConsistent(mirrorBodies);
        SimpleFeatureVerification.VerifyBodiesConsistent(seedBodies);

        List<string> bodyIds = new List<string>();
        List<string> bodyTags = new List<string>();
        HashSet<string> seenTags = new HashSet<string>(StringComparer.Ordinal);
        foreach (Body body in mirrorBodies)
        {
            if (body == null) continue;
            string tagText = body.Tag.ToString();
            if (!seenTags.Add(tagText)) continue;
            bodyTags.Add(tagText);
            bodyIds.Add(ReadSupport.RequiredJournalId(body, "mirror body"));
        }
        bodyIds.Sort(StringComparer.Ordinal);
        bodyTags.Sort(StringComparer.Ordinal);

        bool planeSurfaceOk = mirror.PlaneMode == "numeric"
            ? actual.PlaneSurfaceTag == null
            : !String.IsNullOrEmpty(mirror.PlaneSurfaceTag) &&
              String.Equals(actual.PlaneSurfaceTag, mirror.PlaneSurfaceTag, StringComparison.Ordinal);
        bool identity = feature.Tag.Equals(plan.CreatedFeature.Tag) &&
            String.Equals(seed.Tag.ToString(), mirror.SeedTag, StringComparison.Ordinal) &&
            actual.DatumFeatureTag == mirror.PlaneOwnerTag &&
            planeSurfaceOk;
        bool native = identity && String.Equals(definition["status"] as string, "VERIFIED", StringComparison.Ordinal);

        Capture(binding, state);
        string currentRevision = binding.RevisionId;
        bool revisionOk = !String.IsNullOrEmpty(currentRevision) &&
            !String.Equals(currentRevision, plan.RevisionId, StringComparison.Ordinal) &&
            (committing || String.Equals(currentRevision, plan.AppliedRevision, StringComparison.Ordinal));
        bool historyOk = feature.Tag.Equals(plan.CreatedFeature.Tag) && revisionOk;
        bool parentSeedOk = actual.ParentTags != null && Array.IndexOf(actual.ParentTags, mirror.SeedTag) >= 0;
        bool parentDatumOk = mirror.PlaneOwnerTag == null ||
            (actual.ParentTags != null && Array.IndexOf(actual.ParentTags, mirror.PlaneOwnerTag) >= 0);
        bool supportOk = parentSeedOk && parentDatumOk;
        bool bodiesConsistent = true;
        bool geometryOk = native && bodiesConsistent;
        bool preservedOk = native && bodiesConsistent;
        bool effectOk = identity && bodiesConsistent;

        if (committing)
        {
            mirror.Definition = actual;
            plan.AppliedRevision = currentRevision;
            mirror.VerifiedAppliedRevision = currentRevision;
            plan.CreatedBodyId = actual.OutputBodyId;
            plan.CreatedBodyTag = actual.OutputBodyTag;
        }

        Map mirrorGeometryEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "analytical_coverage_skipped", true },
            { "bodies_consistent", bodiesConsistent },
            { "feature_body_count", bodyIds.Count },
            { "affected_body_ids", ReadSupport.ObjectStrings(bodyIds) }
        };
        Map preservationEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "heavy_inventory_diff_skipped", true },
            { "feature_id", plan.FeatureId },
            { "seed_feature_id", actual.SeedFeatureId }
        };
        Map effectEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "matches", effectOk },
            { "body_id", actual.OutputBodyId },
            { "body_ids", ReadSupport.ObjectStrings(bodyIds) },
            { "output_feature_id", actual.OutputFeatureId },
            { "bodies_consistent", bodiesConsistent }
        };
        Map geometryEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "definition_matches", native },
            { "bodies_consistent", bodiesConsistent },
            { "affected_body_ids", ReadSupport.ObjectStrings(bodyIds) }
        };
        Map bodiesEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "bodies_consistent", bodiesConsistent },
            { "affected_body_ids", ReadSupport.ObjectStrings(bodyIds) },
            { "affected_body_tags", ReadSupport.ObjectStrings(bodyTags) },
            { "standalone_body_id", actual.OutputBodyId }
        };
        Map historyEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "feature_id", plan.FeatureId },
            { "output_feature_id", actual.OutputFeatureId },
            { "revision_id", currentRevision },
            { "prepared_revision_id", plan.RevisionId },
            { "matches_execute", historyOk }
        };
        Map supportEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "seed_parent_present", parentSeedOk },
            { "datum_parent_present", parentDatumOk },
            { "heavy_selector_audit_skipped", true }
        };

        Map checks = new Map(StringComparer.Ordinal)
        {
            { "mirror_definition", MakeCheck(native, definition) },
            { "mirror_geometry", MakeCheck(geometryOk, mirrorGeometryEvidence) },
            { "model_preservation", MakeCheck(preservedOk, preservationEvidence) },
            { "body_effect", MakeCheck(effectOk, effectEvidence) },
            { "geometry", MakeCheck(geometryOk, geometryEvidence) },
            { "bodies", MakeCheck(bodiesConsistent, bodiesEvidence) },
            { "history", MakeCheck(historyOk, historyEvidence) },
            { "support_associations", MakeCheck(supportOk, supportEvidence) }
        };
        bool verified = native && geometryOk && preservedOk && effectOk && bodiesConsistent && historyOk && supportOk;
        Map result = new Map(StringComparer.Ordinal)
        {
            { "kind", MirrorKind },
            { "verification_mode", "S01_light" },
            { "feature_id", plan.FeatureId },
            { "output_feature_id", actual.OutputFeatureId },
            { "body_id", actual.OutputBodyId },
            { "body_ids", bodyIds.ToArray() },
            { "seed_feature_id", actual.SeedFeatureId },
            { "plane_mode", actual.PlaneMode },
            { "native_definition", actual.ToMap() },
            { "geometry", mirrorGeometryEvidence },
            { "model_preservation", checks["model_preservation"] },
            { "revision_id", currentRevision }
        };
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = currentRevision,
            Checks = checks,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Mirror definition, body consistency, history or parent linkage differs.",
            Result = result
        };
    }

    private static bool MirrorUnknownError(Exception ex)
    {
        return ex is Ug11FeatureMirrorBuilderCleanupException ||
            IsAnalysisStateUnknownException(ex);
    }

    private static T MirrorRead<T>(State state, Func<T> read)
    {
        bool before;
        try { before = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex) { throw Ug11ExtrudeSupport.AnalysisStateUnknown("Cannot read mirror dirty state", ex); }
        bool unknownAlreadyThrown = false;
        try { return read(); }
        catch (Exception ex)
        {
            unknownAlreadyThrown = MirrorUnknownError(ex);
            if (unknownAlreadyThrown && !(ex is M2ModelException))
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Mirror read cleanup failed", ex);
            throw;
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool after;
                try { after = UFSession.GetUFSession().Part.IsModified(state.Part.Tag); }
                catch (Exception ex) { throw Ug11ExtrudeSupport.AnalysisStateUnknown("Cannot confirm mirror dirty state", ex); }
                if (before != after)
                    throw new M2ModelException(MirrorUnknown, "Mirror read changed the work part dirty state.");
            }
        }
    }

    private M3VerificationResult VerifyFeatureMirrorPlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        try
        {
            if (plan == null || plan.Kind != MirrorKind || plan.Mirror == null || !plan.Applied ||
                plan.ExecutionResult == null || plan.ExecutionResult.State != "APPLIED")
                throw new M2ModelException("INVALID_PLAN", "Fresh verification requires an applied mirror.");
            State state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Mirror.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Mirror binding changed.");
            return MirrorRead(state, delegate
            {
                if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "End the active sketch.");
                return ReadFeatureMirrorResult(binding, state, plan, false);
            });
        }
        catch (Exception ex)
        {
            if (MirrorUnknownError(ex))
            {
                if (plan != null) plan.AnalysisStateUnknown = true;
                if (ex is M2ModelException) throw;
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Mirror verification cleanup failed", ex);
            }
            M2ModelException model = ex as M2ModelException;
            Map checks = new Map(StringComparer.Ordinal);
            foreach (string key in new string[] {
                "mirror_definition", "mirror_geometry", "model_preservation",
                "body_effect", "geometry", "bodies", "history", "support_associations"
            })
                checks.Add(key, MakeCheck(false, new Map(StringComparer.Ordinal) {
                    { "verification_mode", "S01_light" },
                    { "error", ex.GetType().Name }
                }));
            return new M3VerificationResult
            {
                RevisionId = binding == null ? null : binding.RevisionId,
                Checks = checks,
                ErrorCode = model == null ? "PART_VERIFICATION_FAILED" : model.Code,
                ErrorMessage = ex.Message
            };
        }
    }

    private M3ExecutionResult ExecuteFeatureMirrorPlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        State state;
        UFSession uf = UFSession.GetUFSession();
        try
        {
            if (plan == null || plan.Kind != MirrorKind || plan.Mirror == null)
                throw new M2ModelException("INVALID_PLAN", "Mirror plan is unavailable.");
            state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Mirror.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Mirror binding changed.");
            MirrorRead(state, delegate
            {
                if (plan.Applied || plan.AnalysisStateUnknown || binding.RevisionId != plan.RevisionId)
                    throw new M2ModelException("STALE_PLAN", "Mirror plan is no longer current.");
                Map current;
                Ug11PrepareState(binding, plan.RevisionId, out current);
                Map evidence = new Map(StringComparer.Ordinal);
                if (!MirrorBaselineMatches(state, plan, current, evidence))
                    throw new M2ModelException("STALE_PLAN", "Mirror inventory or model state changed.", evidence);

                Ug11MirrorState mirror = plan.Mirror;
                Feature seed = ReadSupport.FindFeature(state.Part, mirror.Request.SeedFeatureId);
                Ug11ResolvedMirrorPlane resolved = MirrorSupport.ResolveSeedAndPlane(state.Part, uf, mirror.Request, seed);
                if (!String.Equals(seed.Tag.ToString(), mirror.SeedTag, StringComparison.Ordinal) ||
                    !String.Equals(resolved.PlaneMode, mirror.PlaneMode, StringComparison.Ordinal) ||
                    resolved.OwnerTag != mirror.PlaneOwnerTag ||
                    resolved.SurfaceTag != mirror.PlaneSurfaceTag ||
                    !MirrorSupport.Near(resolved.OriginMm, mirror.OriginMm, 1e-8) ||
                    !MirrorSupport.Near(resolved.Normal, mirror.Normal, 1e-8))
                    throw new M2ModelException("STALE_PLAN", "Mirror seed or plane changed.");
                return true;
            });
        }
        catch (Exception ex)
        {
            M2ModelException model = ex as M2ModelException;
            bool unknown = MirrorUnknownError(ex);
            if (unknown && plan != null) plan.AnalysisStateUnknown = true;
            string code = model == null ? "MODEL_READ_FAILED" : model.Code;
            return new M3ExecutionResult
            {
                State = unknown ? "UNKNOWN" : "UNCHANGED",
                RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = unknown ? MirrorUnknown : code == "STALE_REVISION" ? "STALE_PLAN" : code,
                ErrorMessage = ex.Message,
                Result = model == null ? null : model.Diagnostics
            };
        }

        Ug11MirrorState retained = plan.Mirror;
        M3ExecutionResult outcome = Ug11WriteTransaction.Execute(state.Session, plan.RevisionId,
            delegate
            {
                return state.Session.ActiveSketch == null && binding.RevisionId == plan.RevisionId &&
                    uf.Part.IsModified(state.Part.Tag) == plan.DirtyBefore &&
                    ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(state.Part, uf));
            },
            delegate
            {
                Session.UndoMarkId mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible,
                    "UG11 F19 native mirror step update");
                Exception original = null;
                try
                {
                    M3FeatureMirrorRequest input = retained.Request;
                    Feature seed = ReadSupport.FindFeature(state.Part, input.SeedFeatureId);
                    Ug11ResolvedMirrorPlane resolved = MirrorSupport.ResolveSeedAndPlane(state.Part, uf, input, seed);
                    MirrorFeature created = Ug11FeatureMirrorFactory.CreateFeature(
                        state.Part,
                        seed,
                        resolved.ExistingSurface,
                        resolved.ExistingSurface == null ? resolved.OriginMm : null,
                        resolved.ExistingSurface == null ? resolved.Normal : null);
                    NxFeatureNameHelper.Apply(created, input.FeatureName);
                    plan.FeatureId = ReadSupport.RequiredJournalId(created, "mirror feature");
                    plan.CreatedFeature = created;
                    int errors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
                    if (errors != 0)
                    {
                        retained.Failure = new Map(StringComparer.Ordinal) { { "update_error_count", errors } };
                        throw new M2ModelException("M3_UPDATE_FAILED", "Mirror update failed.");
                    }
                    SimpleFeatureVerification.VerifyBodiesConsistent(SimpleFeatureVerification.GetFeatureBodies(created));
                    M3VerificationResult committed = ReadFeatureMirrorResult(binding, state, plan, true);
                    retained.Failure = committed.Checks;
                    if (!committed.Verified)
                        throw new M2ModelException("F19_POSTCONDITION_FAILED", committed.ErrorMessage);
                    if (plan.ForcePostCommitVerificationFailureForTesting)
                        throw new M2ModelException("F19_FORCED_POST_COMMIT_FAILURE", "Test failure after mirror verification.");
                    committed.Result["update_error_count"] = errors;
                    return committed.Result;
                }
                catch (Exception ex)
                {
                    original = ex;
                    plan.AnalysisStateUnknown = MirrorUnknownError(ex);
                    throw;
                }
                finally
                {
                    try { state.Session.DeleteUndoMark(mark, null); }
                    catch (Exception ex)
                    {
                        plan.AnalysisStateUnknown = true;
                        if (retained.Failure == null) retained.Failure = new Map(StringComparer.Ordinal);
                        retained.Failure["cleanup_stage"] = "DeleteUndoMark(stepMark)";
                        retained.Failure["cleanup_exception_type"] = ex.GetType().Name;
                        if (original != null) retained.Failure["original_exception_type"] = original.GetType().Name;
                        if (original is M2ModelException) retained.Failure["original_error_code"] = ((M2ModelException)original).Code;
                        throw Ug11ExtrudeSupport.AnalysisStateUnknown("Mirror step undo mark cleanup failed", ex);
                    }
                }
            },
            delegate
            {
                try
                {
                    if (state.Session.ActiveSketch != null) return false;
                    M3VerificationResult fresh = MirrorRead(state, delegate
                    {
                        return ReadFeatureMirrorResult(binding, state, plan, false);
                    });
                    if (!fresh.Verified)
                    {
                        retained.Failure = new Map(StringComparer.Ordinal) { { "immediate_verification_checks", fresh.Checks } };
                        return false;
                    }
                    if (String.IsNullOrEmpty(binding.RevisionId)) return false;
                    retained.VerifiedAppliedRevision = binding.RevisionId;
                    return true;
                }
                catch (Exception ex)
                {
                    plan.AnalysisStateUnknown = MirrorUnknownError(ex);
                    throw;
                }
            },
            delegate { return VerifyFeatureMirrorRollbackRestored(binding, state, plan); },
            delegate { return retained.RollbackRevision ?? retained.VerifiedAppliedRevision ?? plan.AppliedRevision; });

        if (outcome.State == "APPLIED")
        {
            retained.Failure = null;
            plan.Applied = true;
            plan.ExecutionResult = outcome;
            SimpleFeatureVerification.RefreshViews(state.Part);
            return outcome;
        }
        if (outcome.State == "UNCHANGED") return outcome;

        Map failure = outcome.Result ?? new Map(StringComparer.Ordinal);
        outcome.Result = failure;
        if (plan.RollbackFailureEvidence == null && failure.ContainsKey("recovery_error"))
        {
            plan.RollbackFailureEvidence = new Map(StringComparer.Ordinal)
            {
                { "executed", false }, { "verified", false },
                { "failed_check", "undo_to_mark" }, { "recovery_error", failure["recovery_error"] }
            };
        }
        Map diagnostics = retained.Failure ?? new Map(StringComparer.Ordinal);
        if (plan.RollbackFailureEvidence != null)
        {
            diagnostics["rollback_verification"] = plan.RollbackFailureEvidence;
            failure["rollback_diagnostics"] = plan.RollbackFailureEvidence;
        }
        failure["operation_diagnostics"] = diagnostics;
        foreach (string key in new string[] { "model_error_code", "nx_error_code", "exception_type" })
            if (failure.ContainsKey(key)) { failure["operation_exception_code"] = failure[key]; break; }
        if (plan.AnalysisStateUnknown || outcome.ErrorCode == "UNDO_CLEANUP_UNKNOWN")
        {
            outcome.State = "UNKNOWN";
            outcome.ErrorCode = MirrorUnknown;
        }
        else if (outcome.State == "ROLLED_BACK")
        {
            try
            {
                failure["rollback_revision_advance"] = AdvanceVerifiedUg11MirrorRollbackRevision(binding, state, plan);
                outcome.RevisionId = binding.RevisionId;
                outcome.ErrorCode = "M3_OPERATION_ROLLED_BACK";
            }
            catch (Exception ex)
            {
                failure["rollback_revision_advance_error"] = ex.GetType().Name;
                outcome.State = "UNKNOWN";
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
                outcome.ErrorMessage = "Mirror rollback revision could not be advanced.";
            }
        }
        else if (outcome.ErrorCode == "OPERATION_OUTCOME_UNKNOWN")
            outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
        if (outcome.State == "UNKNOWN") plan.AnalysisStateUnknown = true;
        return outcome;
    }

    private static bool VerifyFeatureMirrorRollbackRestored(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        plan.AppliedRevision = null;
        if (plan.Mirror != null) plan.Mirror.VerifiedAppliedRevision = null;
        Map evidence = plan.RollbackFailureEvidence = new Map(StringComparer.Ordinal) { { "executed", true }, { "verified", false } };
        try
        {
            if (plan.AnalysisStateUnknown)
            {
                evidence["failed_check"] = "analysis_state_unknown";
                return false;
            }
            UFSession uf = UFSession.GetUFSession();
            Part part = state.Part;
            bool dirty = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
            bool tags = ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf));
            evidence["dirty_restored"] = dirty;
            evidence["tags_restored"] = tags;
            if (!dirty || !tags || state.Session.ActiveSketch != null)
            {
                evidence["failed_check"] = !dirty ? "dirty_restored" : !tags ? "tags_restored" : "active_sketch_inactive";
                return false;
            }
            Map current = Capture(binding, state);
            bool baseline = MirrorBaselineMatches(state, plan, current, evidence);
            bool clean = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
            bool sameTags = ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf));
            bool synced = state.Canonical == binding.CanonicalSnapshot &&
                state.Revision.ToString(CultureInfo.InvariantCulture) == binding.RevisionId;
            evidence["dirty_restored_post_read"] = clean;
            evidence["tags_restored_post_read"] = sameTags;
            evidence["binding_synchronized"] = synced;
            if (!baseline || !clean || !sameTags || !synced)
            {
                evidence["failed_check"] = !baseline ? "mirror_inventory" : !clean ? "dirty_restored_post_read" :
                    !sameTags ? "tags_restored_post_read" : "binding_synchronized";
                return false;
            }
            plan.Mirror.RollbackRevision = binding.RevisionId;
            evidence["verified"] = true;
            return true;
        }
        catch (Exception ex)
        {
            plan.AnalysisStateUnknown = MirrorUnknownError(ex);
            evidence["failed_check"] = "exception";
            evidence["exception_type"] = ex.GetType().Name;
            M2ModelException model = ex as M2ModelException;
            if (model != null)
            {
                evidence["model_error_code"] = model.Code;
                evidence["model_diagnostics"] = model.Diagnostics;
            }
            return false;
        }
    }

    private static Map AdvanceVerifiedUg11MirrorRollbackRevision(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        int prepared = Int32.Parse(plan.RevisionId, NumberStyles.None, CultureInfo.InvariantCulture);
        int before = state.Revision;
        if (before <= prepared) state.Revision = checked(prepared + 1);
        binding.RevisionId = state.Revision.ToString(CultureInfo.InvariantCulture);
        return new Map(StringComparer.Ordinal)
        {
            { "prepared_revision_id", plan.RevisionId },
            { "revision_counter_before_advance", before },
            { "binding_revision_before_advance", plan.Mirror.RollbackRevision },
            { "revision_id_after_rollback", binding.RevisionId },
            { "revision_advanced_past_prepared", state.Revision > prepared },
            { "snapshot_state_synchronized", true }
        };
    }
}
#endif
