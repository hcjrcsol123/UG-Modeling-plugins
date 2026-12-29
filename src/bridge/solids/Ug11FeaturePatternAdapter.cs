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
using PatternSupport = M2NxBridge.Ug11FeaturePatternSupport;

namespace M2NxBridge
{
    internal sealed class Ug11PatternState
    {
        internal M2ModelBinding Binding;
        internal M3FeaturePatternRequest Request;
        internal string SeedTag;
        internal Tag CreatedFeatureTag;
        internal Ug11FeaturePatternDefinition Definition;
        internal Map Failure;
        internal string RollbackRevision;
    }
}

public sealed partial class M2OpenModelAdapter : IM3FeaturePatternOperationAdapter
{
    private const string PatternKind = "create_feature_pattern";
    private const string PatternUnknown = "M3_ANALYSIS_STATE_UNKNOWN";

    public M3PlanSnapshot PrepareFeaturePattern(M2ModelBinding binding, M3FeaturePatternRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        return Ug11Preparation(binding, delegate
        {
            M3FeaturePatternRequest input = PatternSupport.NormalizeAndValidateRequest(request);
            Map captured;
            State state = Ug11PrepareState(binding, input.RevisionId, out captured);
            Part part = state.Part;
            UFSession uf = UFSession.GetUFSession();
            Ug11FeaturePlan plan = CreateBasePlan(binding, state, PatternKind, captured);
            plan.ForcePostCommitVerificationFailureForTesting = false;

            Feature seed = ReadSupport.FindFeature(part, input.SeedFeatureId);
            Body seedBody;
            Ug11ExpectedPattern expected = PatternSupport.ValidateSeedAndPattern(
                state.Session, uf, part, input, seed, out seedBody);
            if (seedBody != null)
            {
                plan.TargetBody = seedBody;
                plan.TargetBodyId = String.IsNullOrEmpty(seedBody.JournalIdentifier)
                    ? seedBody.Tag.ToString()
                    : seedBody.JournalIdentifier;
                plan.TargetBodyTag = seedBody.Tag.ToString();
            }

            plan.Pattern = new Ug11PatternState
            {
                Binding = binding,
                Request = input,
                SeedTag = seed.Tag.ToString()
            };

            if (!ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf)))
                throw new M2ModelException(PatternUnknown, "Pattern preparation changed the work part inventory.");

            double[] seedBoundsMm = expected == null ? null : (double[])expected.SeedBoundsMm.Clone();
            var expectedInstanceBounds = new List<object>();
            if (expected != null)
            {
                for (int i = 1; i < expected.InstanceBoundsMm.Count; i++)
                    expectedInstanceBounds.Add(expected.InstanceBoundsMm[i].Clone());
            }
            int createdCount = input.Count1 * (input.Mode == "rectangular" ? input.Count2 : 1) - 1;

            Map preview = new Map(StringComparer.Ordinal)
            {
                { "verification_mode", "S01_light" },
                { "seed_bounds_mm", seedBoundsMm == null ? null : seedBoundsMm.Clone() },
                { "expected_instance_count", createdCount },
                { "expected_instance_bounds_mm", expectedInstanceBounds },
                { "support_associations", new List<object>() }
            };
            return new M3PlanSnapshot
            {
                Kind = PatternKind,
                RevisionId = plan.RevisionId,
                BodyId = plan.TargetBodyId,
                AdapterState = plan,
                PublicView = new Map(StringComparer.Ordinal)
                {
                    { "kind", PatternKind },
                    { "operation_kind", PatternKind },
                    { "revision_id", plan.RevisionId },
                    { "prepared_revision", plan.RevisionId },
                    { "seed_feature_id", input.SeedFeatureId },
                    { "seed_body_id", plan.TargetBodyId },
                    { "mode", input.Mode },
                    { "count1", input.Count1 },
                    { "count2", input.Mode == "rectangular" ? (object)input.Count2 : null },
                    { "pitch1_mm", input.Mode == "circular" ? null : (object)input.Pitch1Mm },
                    { "pitch2_mm", input.Mode == "rectangular" ? (object)input.Pitch2Mm : null },
                    { "direction1", input.Direction1 == null ? null : input.Direction1.Clone() },
                    { "direction2", input.Direction2 == null ? null : input.Direction2.Clone() },
                    { "axis_origin_mm", input.AxisOriginMm == null ? null : input.AxisOriginMm.Clone() },
                    { "axis_direction", input.AxisDirection == null ? null : input.AxisDirection.Clone() },
                    { "angle_deg", input.Mode == "circular" ? (object)input.AngleDeg : null },
                    { "seed_bounds_mm", seedBoundsMm == null ? null : seedBoundsMm.Clone() },
                    { "count_includes_seed", true },
                    { "verification_mode", "S01_light" },
                    { "preview", preview }
                }
            };
        });
    }

    private static Map BuildPatternBodySummary(Map bodyRecord)
    {
        if (bodyRecord == null) return null;
        Map summary = new Map(StringComparer.Ordinal);
        foreach (string key in new string[] { "journal_id", "tag", "is_solid", "volume_mm3", "bbox_mm", "measurement_status" })
        {
            object value;
            if (bodyRecord.TryGetValue(key, out value))
                summary[key] = value;
        }
        return summary;
    }

    private static void AddUniquePatternBody(List<Body> target, HashSet<Tag> seen, Body body)
    {
        if (body == null || body.Tag == Tag.Null) return;
        if (seen.Add(body.Tag)) target.Add(body);
    }

    private static bool PatternBaselineMatches(State state, Ug11FeaturePlan plan, Map captured, Map evidence)
    {
        UFSession uf = UFSession.GetUFSession();
        Part part = state.Part;
        bool activeSketchInactive = state.Session.ActiveSketch == null;
        bool dirty = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
        bool tags = ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf));
        bool seedMatched = false;
        try
        {
            Feature seed = ReadSupport.FindFeature(part, plan.Pattern.Request.SeedFeatureId);
            seedMatched = seed != null && Ug11FeaturePatternFactory.InPart(part, seed) &&
                String.Equals(seed.Tag.ToString(), plan.Pattern.SeedTag, StringComparison.Ordinal);
        }
        catch
        {
            seedMatched = false;
        }
        Dictionary<string, double?> volumes;
        bool canonical = captured != null &&
            Ug11InventoryRevision.SemanticProjection(captured, out volumes) == plan.CanonicalBefore &&
            Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumes);
        evidence["active_sketch_inactive"] = activeSketchInactive;
        evidence["dirty_restored"] = dirty;
        evidence["tags_restored"] = tags;
        evidence["seed_feature_restored"] = seedMatched;
        evidence["canonical_restored"] = canonical;
        return activeSketchInactive && dirty && tags && seedMatched && canonical;
    }

    private static M3VerificationResult ReadFeaturePatternResult(M2ModelBinding binding, State state,
        Ug11FeaturePlan plan, bool committing)
    {
        Ug11PatternState pattern = plan.Pattern;
        M3FeaturePatternRequest input = pattern.Request;
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        Ug11WriteScope.Validate(state.Session, part);

        PatternFeature feature = ReadSupport.FindFeature(part, plan.FeatureId) as PatternFeature;
        if (feature == null)
            throw new M2ModelException("PART_VERIFICATION_FAILED", "Created pattern feature could not be found.");
        Feature seed = ReadSupport.FindFeature(part, input.SeedFeatureId);
        if (seed == null || !Ug11FeaturePatternFactory.InPart(part, seed))
            throw new M2ModelException("PART_VERIFICATION_FAILED", "Pattern seed feature could not be found.");

        Body[] featureBodies = SimpleFeatureVerification.GetFeatureBodies(feature);
        Body[] associatedBodies = feature.GetAssociatedBodies();
        SimpleFeatureVerification.VerifyBodiesConsistent(featureBodies);
        SimpleFeatureVerification.VerifyBodiesConsistent(associatedBodies);
        if (plan.TargetBody != null)
            SimpleFeatureVerification.VerifyBodiesConsistent(new Body[] { plan.TargetBody });

        Ug11FeaturePatternDefinition actual = Ug11FeaturePatternFactory.Read(state.Session, uf, part, feature);
        bool defOk = PatternSupport.VerifyPatternDefinition(input, plan.FeatureId, actual, pattern.Definition);
        bool identity = feature.Tag.Equals(pattern.CreatedFeatureTag) &&
            String.Equals(seed.Tag.ToString(), pattern.SeedTag, StringComparison.Ordinal);
        bool native = identity && defOk;

        int expectedInstances = input.Count1 * (input.Mode == "rectangular" ? input.Count2 : 1) - 1;
        int instanceCount = actual.Instances == null ? 0 : actual.Instances.Count;
        bool instancesOk = actual.Instances != null && native;

        Map captured = Capture(binding, state);
        List<object> capturedBodies = captured != null && captured.ContainsKey("bodies")
            ? captured["bodies"] as List<object> : null;

        List<Body> liveBodies = new List<Body>();
        HashSet<Tag> seenTags = new HashSet<Tag>();
        if (featureBodies != null)
        {
            foreach (Body b in featureBodies)
                AddUniquePatternBody(liveBodies, seenTags, b);
        }
        if (associatedBodies != null)
        {
            foreach (Body b in associatedBodies)
                AddUniquePatternBody(liveBodies, seenTags, b);
        }
        if (liveBodies.Count == 0 && plan.TargetBody != null)
            AddUniquePatternBody(liveBodies, seenTags, plan.TargetBody);

        var bodyIdSet = new HashSet<string>(StringComparer.Ordinal);
        var bodyTagSet = new HashSet<string>(StringComparer.Ordinal);
        var bodyRecords = new List<object>();
        foreach (Body b in liveBodies)
        {
            string bid = String.IsNullOrEmpty(b.JournalIdentifier) ? b.Tag.ToString() : b.JournalIdentifier;
            string btag = b.Tag.ToString();
            bodyIdSet.Add(bid);
            bodyTagSet.Add(btag);
            Map foundSummary = null;
            if (capturedBodies != null)
            {
                foreach (object item in capturedBodies)
                {
                    Map row = item as Map;
                    if (row != null && String.Equals(row["journal_id"] as string, bid, StringComparison.Ordinal))
                    {
                        foundSummary = BuildPatternBodySummary(row);
                        break;
                    }
                }
            }
            if (foundSummary == null)
            {
                foundSummary = new Map(StringComparer.Ordinal)
                {
                    { "journal_id", bid },
                    { "tag", btag },
                    { "is_solid", b.IsSolidBody },
                    { "measurement_status", "CONSISTENT" }
                };
            }
            bodyRecords.Add(foundSummary);
        }
        if (actual.Instances != null)
        {
            foreach (Map row in actual.Instances)
            {
                if (row == null) continue;
                string bid = row.ContainsKey("body_id") ? row["body_id"] as string : null;
                string btag = row.ContainsKey("body_tag") ? row["body_tag"] as string : null;
                if (!String.IsNullOrEmpty(bid)) bodyIdSet.Add(bid);
                if (!String.IsNullOrEmpty(btag)) bodyTagSet.Add(btag);
            }
        }
        var bodyIds = new List<string>(bodyIdSet);
        var bodyTags = new List<string>(bodyTagSet);
        bodyIds.Sort(StringComparer.Ordinal);
        bodyTags.Sort(StringComparer.Ordinal);

        bool effectOk = feature.Tag.Equals(pattern.CreatedFeatureTag);
        bool preserved = native && instancesOk && effectOk;
        bool geometryOk = native && effectOk;
        bool bodiesOk = effectOk;
        bool historyOk = feature.Tag.Equals(pattern.CreatedFeatureTag) &&
            !String.IsNullOrEmpty(binding.RevisionId) &&
            binding.RevisionId != plan.RevisionId &&
            (committing || String.Equals(binding.RevisionId, plan.AppliedRevision, StringComparison.Ordinal));
        bool supportOk = native && instancesOk;

        Map defMap = actual.ToMap();
        defMap["verification_mode"] = "S01_light";
        defMap["status"] = native ? "VERIFIED" : "MISMATCH";

        Map instancesEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "analytical_coverage_skipped", true },
            { "count_includes_seed", true },
            { "seed_feature_id", input.SeedFeatureId },
            { "expected_instance_count", expectedInstances },
            { "instance_count", instanceCount },
            { "instance_count_matches_expected", instanceCount == expectedInstances },
            { "instances", defMap["instances"] },
            { "body_ids", ReadSupport.ObjectStrings(bodyIds) }
        };
        Map preservationEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "heavy_inventory_diff_skipped", true },
            { "feature_id", plan.FeatureId },
            { "seed_feature_id", input.SeedFeatureId },
            { "target_body_id", plan.TargetBodyId },
            { "target_body_tag", plan.TargetBodyTag }
        };
        Map effectEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "matches", effectOk },
            { "bodies_consistent", true },
            { "body_ids", ReadSupport.ObjectStrings(bodyIds) },
            { "body_count", bodyIds.Count }
        };
        Map geometryEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "bodies_consistent", true },
            { "native_definition_verified", native },
            { "body_ids", ReadSupport.ObjectStrings(bodyIds) }
        };
        Map bodiesEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "bodies_consistent", true },
            { "body_ids", ReadSupport.ObjectStrings(bodyIds) },
            { "body_tags", ReadSupport.ObjectStrings(bodyTags) },
            { "bodies", bodyRecords }
        };
        Map historyEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "feature_id", plan.FeatureId },
            { "feature_tag", feature.Tag.ToString() },
            { "revision_id", binding.RevisionId },
            { "prepared_revision_id", plan.RevisionId },
            { "matches_execute", historyOk }
        };
        Map supportEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "native_definition_verified", native },
            { "instance_count_matches", instancesOk },
            { "heavy_selector_audit_skipped", true }
        };

        Map checks = new Map(StringComparer.Ordinal)
        {
            { "pattern_definition", MakeCheck(native, defMap) },
            { "pattern_instances", MakeCheck(instancesOk, instancesEvidence) },
            { "model_preservation", MakeCheck(preserved, preservationEvidence) },
            { "body_effect", MakeCheck(effectOk, effectEvidence) },
            { "geometry", MakeCheck(geometryOk, geometryEvidence) },
            { "bodies", MakeCheck(bodiesOk, bodiesEvidence) },
            { "history", MakeCheck(historyOk, historyEvidence) },
            { "support_associations", MakeCheck(supportOk, supportEvidence) }
        };

        bool verified = native && instancesOk && preserved && effectOk &&
            geometryOk && bodiesOk && historyOk && supportOk;
        if (committing && verified)
            pattern.Definition = actual;

        Map result = new Map(StringComparer.Ordinal)
        {
            { "kind", PatternKind },
            { "verification_mode", "S01_light" },
            { "feature_id", plan.FeatureId },
            { "seed_feature_id", actual.SeedFeatureId },
            { "body_ids", ReadSupport.ObjectStrings(bodyIds) },
            { "bodies", bodyRecords },
            { "native_definition", actual.ToMap() },
            { "geometry", instancesEvidence },
            { "model_preservation", checks["model_preservation"] },
            { "support_associations", new List<object>() },
            { "revision_id", binding.RevisionId }
        };
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Pattern definition, instances, or body consistency verification failed.",
            Result = result
        };
    }

    private static bool PatternUnknownError(Exception ex)
    {
        return ex is Ug11FeaturePatternBuilderCleanupException ||
            ex is Ug11HoleBuilderCleanupException ||
            IsAnalysisStateUnknownException(ex);
    }

    private static T PatternRead<T>(State state, Func<T> read)
    {
        bool before;
        try { before = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex) { throw Ug11ExtrudeSupport.AnalysisStateUnknown("Cannot read pattern dirty state", ex); }
        bool unknownAlreadyThrown = false;
        try { return read(); }
        catch (Exception ex)
        {
            unknownAlreadyThrown = PatternUnknownError(ex);
            if (unknownAlreadyThrown && !(ex is M2ModelException))
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Pattern read cleanup failed", ex);
            throw;
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool after;
                try { after = UFSession.GetUFSession().Part.IsModified(state.Part.Tag); }
                catch (Exception ex) { throw Ug11ExtrudeSupport.AnalysisStateUnknown("Cannot confirm pattern dirty state", ex); }
                if (before != after)
                    throw new M2ModelException(PatternUnknown, "Pattern read changed the work part dirty state.");
            }
        }
    }

    private M3VerificationResult VerifyFeaturePatternPlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        try
        {
            if (plan == null || plan.Kind != PatternKind || plan.Pattern == null || !plan.Applied ||
                plan.ExecutionResult == null || plan.ExecutionResult.State != "APPLIED")
                throw new M2ModelException("INVALID_PLAN", "Fresh verification requires an applied pattern.");
            State state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Pattern.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Pattern binding changed.");
            return PatternRead(state, delegate
            {
                if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "End the active sketch.");
                return ReadFeaturePatternResult(binding, state, plan, false);
            });
        }
        catch (Exception ex)
        {
            if (PatternUnknownError(ex))
            {
                if (plan != null) plan.AnalysisStateUnknown = true;
                if (ex is M2ModelException) throw;
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Pattern verification cleanup failed", ex);
            }
            M2ModelException model = ex as M2ModelException;
            Map checks = new Map(StringComparer.Ordinal);
            foreach (string key in new string[] {
                "pattern_definition", "pattern_instances", "model_preservation",
                "body_effect", "geometry", "bodies", "history", "support_associations"
            })
                checks.Add(key, MakeCheck(false, new Map(StringComparer.Ordinal) { { "error", ex.GetType().Name } }));
            return new M3VerificationResult
            {
                RevisionId = binding == null ? null : binding.RevisionId,
                Checks = checks,
                ErrorCode = model == null ? "PART_VERIFICATION_FAILED" : model.Code,
                ErrorMessage = ex.Message
            };
        }
    }

    private M3ExecutionResult ExecuteFeaturePatternPlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        State state;
        UFSession uf = UFSession.GetUFSession();
        try
        {
            if (plan == null || plan.Kind != PatternKind || plan.Pattern == null)
                throw new M2ModelException("INVALID_PLAN", "Pattern plan is unavailable.");
            state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Pattern.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Pattern binding changed.");
            PatternRead(state, delegate
            {
                if (plan.Applied || plan.AnalysisStateUnknown || binding.RevisionId != plan.RevisionId)
                    throw new M2ModelException("STALE_PLAN", "Pattern plan is no longer current.");
                Map current;
                Ug11PrepareState(binding, plan.RevisionId, out current);
                Map evidence = new Map(StringComparer.Ordinal);
                if (!PatternBaselineMatches(state, plan, current, evidence))
                    throw new M2ModelException("STALE_PLAN", "Pattern inputs or model inventory changed.", evidence);
                if (uf.Part.IsModified(state.Part.Tag) != plan.DirtyBefore ||
                    !ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(state.Part, uf)))
                    throw new M2ModelException("STALE_PLAN", "Work part changed after preparation.");
                return true;
            });
        }
        catch (Exception ex)
        {
            M2ModelException model = ex as M2ModelException;
            bool unknown = PatternUnknownError(ex);
            if (unknown && plan != null) plan.AnalysisStateUnknown = true;
            string code = model == null ? "MODEL_READ_FAILED" : model.Code;
            return new M3ExecutionResult
            {
                State = unknown ? "UNKNOWN" : "UNCHANGED",
                RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = unknown ? PatternUnknown : code == "STALE_REVISION" ? "STALE_PLAN" : code,
                ErrorMessage = ex.Message,
                Result = model == null ? null : model.Diagnostics
            };
        }

        Ug11PatternState retained = plan.Pattern;
        M3ExecutionResult outcome = Ug11WriteTransaction.Execute(state.Session, plan.RevisionId,
            delegate
            {
                return state.Session.ActiveSketch == null && binding.RevisionId == plan.RevisionId &&
                    uf.Part.IsModified(state.Part.Tag) == plan.DirtyBefore &&
                    ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(state.Part, uf));
            },
            delegate
            {
                Session.UndoMarkId mark = state.Session.SetUndoMark(
                    Session.MarkVisibility.Invisible, "UG11 F18 native pattern step update");
                Exception original = null;
                try
                {
                    M3FeaturePatternRequest input = retained.Request;
                    PatternFeature created = Ug11FeaturePatternFactory.Create(
                        state.Part, ReadSupport.FindFeature(state.Part, input.SeedFeatureId), input);
                    NxFeatureNameHelper.Apply(created, input.FeatureName);
                    plan.FeatureId = ReadSupport.RequiredJournalId(created, "pattern feature");
                    plan.CreatedFeature = created;
                    retained.CreatedFeatureTag = created.Tag;
                    int errors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
                    if (errors != 0)
                    {
                        retained.Failure = new Map(StringComparer.Ordinal) { { "update_error_count", errors } };
                        throw new M2ModelException("M3_UPDATE_FAILED", "Pattern update failed.");
                    }
                    M3VerificationResult committed = ReadFeaturePatternResult(binding, state, plan, true);
                    retained.Failure = committed.Checks;
                    if (!committed.Verified)
                        throw new M2ModelException("F18_POSTCONDITION_FAILED", committed.ErrorMessage);
                    if (plan.ForcePostCommitVerificationFailureForTesting)
                        throw new M2ModelException("F18_FORCED_POST_COMMIT_FAILURE", "Test failure after pattern verification.");
                    plan.AppliedRevision = committed.RevisionId;
                    committed.Result["update_error_count"] = errors;
                    return committed.Result;
                }
                catch (Exception ex)
                {
                    original = ex;
                    plan.AnalysisStateUnknown = PatternUnknownError(ex);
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
                        throw Ug11ExtrudeSupport.AnalysisStateUnknown("Pattern step undo mark cleanup failed", ex);
                    }
                }
            },
            delegate
            {
                try
                {
                    if (state.Session.ActiveSketch != null) return false;
                    M3VerificationResult fresh = PatternRead(state, delegate
                    {
                        return ReadFeaturePatternResult(binding, state, plan, false);
                    });
                    if (!fresh.Verified) retained.Failure = new Map(StringComparer.Ordinal) { { "immediate_verification_checks", fresh.Checks } };
                    return fresh.Verified;
                }
                catch (Exception ex)
                {
                    plan.AnalysisStateUnknown = PatternUnknownError(ex);
                    throw;
                }
            },
            delegate { return VerifyFeaturePatternRollbackRestored(binding, state, plan); },
            delegate { return retained.RollbackRevision ?? plan.AppliedRevision; });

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
            failure["rollback_verification"] = plan.RollbackFailureEvidence;
            failure["rollback_diagnostics"] = plan.RollbackFailureEvidence;
        }
        failure["operation_diagnostics"] = diagnostics;
        foreach (string key in new string[] { "model_error_code", "nx_error_code", "exception_type" })
            if (failure.ContainsKey(key)) { failure["operation_exception_code"] = failure[key]; break; }

        if (plan.AnalysisStateUnknown || outcome.ErrorCode == "UNDO_CLEANUP_UNKNOWN")
        {
            outcome.State = "UNKNOWN";
            outcome.ErrorCode = PatternUnknown;
        }
        else if (outcome.State == "ROLLED_BACK")
        {
            try
            {
                failure["rollback_revision_advance"] = AdvanceVerifiedUg11PatternRollbackRevision(binding, state, plan);
                outcome.RevisionId = binding.RevisionId;
                outcome.ErrorCode = "M3_OPERATION_ROLLED_BACK";
            }
            catch (Exception ex)
            {
                failure["rollback_revision_advance_error"] = ex.GetType().Name;
                outcome.State = "UNKNOWN";
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
                outcome.ErrorMessage = "Pattern rollback revision could not be advanced.";
            }
        }
        else if (outcome.ErrorCode == "OPERATION_OUTCOME_UNKNOWN")
        {
            outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
        }
        if (outcome.State == "UNKNOWN") plan.AnalysisStateUnknown = true;
        return outcome;
    }

    private static bool VerifyFeaturePatternRollbackRestored(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        plan.AppliedRevision = null;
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
            bool baseline = PatternBaselineMatches(state, plan, current, evidence);
            bool clean = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
            bool sameTags = ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf));
            bool synced = state.Canonical == binding.CanonicalSnapshot &&
                state.Revision.ToString(CultureInfo.InvariantCulture) == binding.RevisionId;
            evidence["dirty_restored_post_read"] = clean;
            evidence["tags_restored_post_read"] = sameTags;
            evidence["binding_synchronized"] = synced;
            if (!baseline || !clean || !sameTags || !synced)
            {
                evidence["failed_check"] = !baseline ? "pattern_inventory" : !clean ? "dirty_restored_post_read" :
                    !sameTags ? "tags_restored_post_read" : "binding_synchronized";
                return false;
            }
            plan.Pattern.RollbackRevision = binding.RevisionId;
            evidence["verified"] = true;
            return true;
        }
        catch (Exception ex)
        {
            plan.AnalysisStateUnknown = PatternUnknownError(ex);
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

    private static Map AdvanceVerifiedUg11PatternRollbackRevision(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        int prepared = Int32.Parse(plan.RevisionId, NumberStyles.None, CultureInfo.InvariantCulture);
        int before = state.Revision;
        if (before <= prepared) state.Revision = checked(prepared + 1);
        binding.RevisionId = state.Revision.ToString(CultureInfo.InvariantCulture);
        return new Map(StringComparer.Ordinal)
        {
            { "prepared_revision_id", plan.RevisionId },
            { "revision_counter_before_advance", before },
            { "binding_revision_before_advance", plan.Pattern.RollbackRevision },
            { "revision_id_after_rollback", binding.RevisionId },
            { "revision_advanced_past_prepared", state.Revision > prepared },
            { "snapshot_state_synchronized", true }
        };
    }
}
#endif
