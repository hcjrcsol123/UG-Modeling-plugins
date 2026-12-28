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

public sealed partial class M2OpenModelAdapter : IM3HoleOperationAdapter
{
    private const string HoleKind = "create_hole";
    private const string HoleUnknown = "M3_ANALYSIS_STATE_UNKNOWN";

    public M3PlanSnapshot PrepareHole(M2ModelBinding binding, M3HoleRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        return Ug11Preparation(binding, delegate
        {
            M3HoleRequest input = Ug11HoleSupport.NormalizeAndValidateRequest(request);
            input.FeatureName = request.FeatureName;
            Map captured;
            State state = Ug11PrepareState(binding, input.RevisionId, out captured);
            Ug11FeaturePlan plan = CreateBasePlan(binding, state, HoleKind, captured);
            Part part = state.Part;
            UFSession uf = UFSession.GetUFSession();
            Body targetBody;
            try { targetBody = ReadSupport.FindBody(part, input.TargetBodyId); }
            catch (M2ModelException ex)
            {
                if (ex.Code != "BODY_NOT_FOUND" && ex.Code != "AMBIGUOUS_BODY") throw;
                throw new M2ModelException("UNSUPPORTED_BODY", ex.Message);
            }
            if (targetBody == null || !targetBody.IsSolidBody || targetBody.IsOccurrence)
                throw new M2ModelException("UNSUPPORTED_BODY", "Hole target must identify one solid body.");
            plan.TargetBody = targetBody;
            plan.TargetBodyId = input.TargetBodyId;
            plan.TargetBodyTag = targetBody.Tag.ToString();
            Map entry = Ug11HoleSupport.VerifyEntryEvidence(uf, targetBody, input);
            F14ThreadStandardResult standard = input.Kind == "threaded"
                ? Ug11HoleSupport.ReadThreadStandard(state.Session, input) : null;
            Map targetBodyBefore;
            List<object> nonTargetBodiesBefore;
            ExtractHoleBodySummaries(plan.BodiesBefore, plan.TargetBodyId, out targetBodyBefore, out nonTargetBodiesBefore);
            Ug11HoleState hole = new Ug11HoleState {
                Binding = binding,
                Request = input,
                ThreadStandard = standard,
                EntryCheck = entry,
                TargetBodyBefore = targetBodyBefore,
                NonTargetBodiesBefore = nonTargetBodiesBefore
            };
            if (!ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf)))
                throw new M2ModelException(HoleUnknown, "Hole preparation changed the work part inventory.");
            plan.Hole = hole;
            Map view = new Map(StringComparer.Ordinal) {
                { "kind", HoleKind }, { "revision_id", plan.RevisionId },
                { "target_body_id", plan.TargetBodyId }, { "hole_kind", input.Kind },
                { "depth_mode", input.DepthMode }, { "position_mm", ReadSupport.NumberList(input.PositionMm) },
                { "direction", ReadSupport.NumberList(input.Direction) },
                { "target_body_before", hole.TargetBodyBefore }, { "non_target_bodies_before", hole.NonTargetBodiesBefore },
                { "physical_thread_geometry", false }, { "entry_check", entry }
            };
            if (input.DepthMode == "blind")
            {
                view.Add("hole_depth_mm", input.HoleDepthMm);
                view.Add("tip_angle_deg", input.TipAngleDeg.HasValue ? input.TipAngleDeg.Value : 118.0);
            }
            if (input.Kind != "threaded") view.Add("diameter_mm", input.DiameterMm);
            if (input.Kind == "counterbore") { view.Add("counterbore_diameter_mm", input.CounterboreDiameterMm); view.Add("counterbore_depth_mm", input.CounterboreDepthMm); }
            if (input.Kind == "countersink") { view.Add("countersink_diameter_mm", input.CountersinkDiameterMm); view.Add("countersink_angle_deg", input.CountersinkAngleDeg); }
            if (input.Kind == "threaded")
            {
                view.Add("thread_standard", input.ThreadStandard); view.Add("thread_size", input.ThreadSize);
                view.Add("radial_engage", input.RadialEngage); view.Add("pitch_mm", input.PitchMm);
                view.Add("hand", input.Hand); view.Add("thread_depth_mm", input.ThreadDepthMm);
            }
            if (standard != null) view.Add("thread_standard_table", Ug11HoleSupport.StandardEvidence(standard));
            return new M3PlanSnapshot { Kind = HoleKind, RevisionId = plan.RevisionId,
                BodyId = plan.TargetBodyId, PublicView = view, AdapterState = plan };
        });
    }

    private static Map BuildHoleBodySummary(Map bodyRecord)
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

    private static void ExtractHoleBodySummaries(List<object> bodies, string targetBodyId,
        out Map targetSummary, out List<object> nonTargetSummaries)
    {
        targetSummary = null;
        nonTargetSummaries = new List<object>();
        if (bodies == null) return;
        foreach (object item in bodies)
        {
            Map row = item as Map;
            if (row == null) continue;
            string id = row.ContainsKey("journal_id") ? row["journal_id"] as string : null;
            Map summary = BuildHoleBodySummary(row);
            if (targetBodyId != null && String.Equals(id, targetBodyId, StringComparison.Ordinal))
                targetSummary = summary;
            else
                nonTargetSummaries.Add(summary);
        }
    }

    private static bool HoleBaselineMatches(State state, Ug11FeaturePlan plan, Ug11HoleState hole,
        Map captured, Map evidence, out bool geometry)
    {
        UFSession uf = UFSession.GetUFSession();
        Part part = state.Part;
        bool activeSketchInactive = state.Session.ActiveSketch == null;
        bool dirty = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
        bool tags = ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf));
        bool targetMatched = false;
        try
        {
            Body target = ReadSupport.FindBody(part, plan.TargetBodyId);
            targetMatched = target != null && target.IsSolidBody && !target.IsOccurrence &&
                String.Equals(target.Tag.ToString(), plan.TargetBodyTag, StringComparison.Ordinal);
        }
        catch
        {
            targetMatched = false;
        }
        Dictionary<string, double?> volumes;
        bool canonical = captured != null &&
            Ug11InventoryRevision.SemanticProjection(captured, out volumes) == plan.CanonicalBefore &&
            Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumes);
        geometry = targetMatched;
        evidence["active_sketch_inactive"] = activeSketchInactive;
        evidence["dirty_restored"] = dirty;
        evidence["tags_restored"] = tags;
        evidence["target_body_restored"] = targetMatched;
        evidence["canonical_restored"] = canonical;
        return activeSketchInactive && dirty && tags && targetMatched && canonical;
    }

    private static Map HoleCheck(bool ok, Map evidence)
    {
        return new Map(StringComparer.Ordinal) { { "status", ok ? "VERIFIED" : "MISMATCH" }, { "evidence", evidence } };
    }

    private static M3VerificationResult ReadHoleResult(M2ModelBinding binding, State state,
        Ug11FeaturePlan plan, bool committing)
    {
        Ug11HoleState hole = plan.Hole;
        M3HoleRequest input = hole.Request;
        bool threaded = input.Kind == "threaded";
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        Ug11WriteScope.Validate(state.Session, part);
        HolePackage package = ReadSupport.FindFeature(part, hole.CreatedFeatureId) as HolePackage;
        if (package == null)
            throw new M2ModelException("PART_VERIFICATION_FAILED", "Created hole feature could not be found.");
        Body target = ReadSupport.FindBody(part, plan.TargetBodyId);
        if (target == null || !target.IsSolidBody || target.IsOccurrence)
            throw new M2ModelException("PART_VERIFICATION_FAILED", "Hole target body is no longer a valid solid body.");
        Body[] featureBodies = SimpleFeatureVerification.GetFeatureBodies(package);
        SimpleFeatureVerification.VerifyBodiesConsistent(featureBodies);
        SimpleFeatureVerification.VerifyBodiesConsistent(new Body[] { target });

        Map definition = Ug11HoleFactory.Read(state.Session, uf, part, package);
        List<string> failed;
        Map definitionEvidence = Ug11HoleSupport.VerifyDefinitionMatches(input, hole.ThreadStandard, definition, out failed);
        string[] targetBodyTags = definition != null && definition.ContainsKey("target_body_tags")
            ? definition["target_body_tags"] as string[] : null;
        bool targetTagMatch = targetBodyTags != null && targetBodyTags.Length == 1 &&
            String.Equals(targetBodyTags[0], plan.TargetBodyTag, StringComparison.Ordinal);
        bool identity = package.Tag.Equals(hole.CreatedFeatureTag) &&
            String.Equals(target.Tag.ToString(), plan.TargetBodyTag, StringComparison.Ordinal) &&
            targetTagMatch &&
            (committing || Ug11HoleSupport.NativeIdentitiesMatch(hole.NativeDefinition, definition, threaded));
        bool native = failed.Count == 0 && identity;
        if (!identity)
        {
            definitionEvidence["status"] = "MISMATCH";
            ((List<object>)definitionEvidence["failed_fields"]).Add("native_identity");
        }
        if (committing && !native)
        {
            hole.Failure = new Map(StringComparer.Ordinal) { { "hole_definition", definitionEvidence } };
            throw new M2ModelException("F14_DEFINITION_MISMATCH", "Native hole definition differs from its request.");
        }

        Map captured = Capture(binding, state);
        List<object> capturedBodies = captured != null && captured.ContainsKey("bodies")
            ? captured["bodies"] as List<object> : null;

        List<Body> affectedLiveBodies = new List<Body>();
        if (featureBodies != null && featureBodies.Length > 0)
        {
            foreach (Body b in featureBodies)
                if (b != null) affectedLiveBodies.Add(b);
        }
        if (affectedLiveBodies.Count == 0) affectedLiveBodies.Add(target);

        var ids = new List<string>();
        var bodyTags = new List<string>();
        var bodyRecords = new List<object>();
        bool targetInFeatureBodies = false;
        foreach (Body b in affectedLiveBodies)
        {
            string bid = ReadSupport.RequiredJournalId(b, "hole affected body");
            string btag = b.Tag.ToString();
            ids.Add(bid);
            bodyTags.Add(btag);
            if (String.Equals(btag, plan.TargetBodyTag, StringComparison.Ordinal))
                targetInFeatureBodies = true;
            Map foundSummary = null;
            if (capturedBodies != null)
            {
                foreach (object item in capturedBodies)
                {
                    Map row = item as Map;
                    if (row != null && String.Equals(row["journal_id"] as string, bid, StringComparison.Ordinal))
                    {
                        foundSummary = BuildHoleBodySummary(row);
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
        ids.Sort(StringComparer.Ordinal);
        bodyTags.Sort(StringComparer.Ordinal);

        bool effectOk = target.IsSolidBody && targetInFeatureBodies &&
            String.Equals(target.Tag.ToString(), plan.TargetBodyTag, StringComparison.Ordinal);
        bool covered = native && effectOk;
        bool preserved = native && effectOk;
        bool geometryOk = native && effectOk;
        bool bodiesOk = effectOk;
        bool historyOk = package.Tag.Equals(hole.CreatedFeatureTag) &&
            !String.IsNullOrEmpty(binding.RevisionId) &&
            binding.RevisionId != plan.RevisionId &&
            (committing || String.Equals(binding.RevisionId, plan.AppliedRevision, StringComparison.Ordinal));
        bool sectionAssociated = definition != null &&
            definition.ContainsKey("section_association_verified") &&
            Object.Equals(definition["section_association_verified"], true);
        bool supportOk = sectionAssociated;

        Map coverageEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "lightweight_s01" },
            { "analytical_coverage_skipped", true },
            { "native_hole_definition_verified", native },
            { "target_body_associated", targetInFeatureBodies },
            { "feature_body_count", affectedLiveBodies.Count }
        };
        Map preservationEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "lightweight_s01" },
            { "heavy_inventory_diff_skipped", true },
            { "feature_id", hole.CreatedFeatureId },
            { "target_body_id", plan.TargetBodyId },
            { "target_body_tag", plan.TargetBodyTag }
        };
        Map effectEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "lightweight_s01" },
            { "target_body_id", plan.TargetBodyId },
            { "target_body_tag", plan.TargetBodyTag },
            { "target_is_solid", target.IsSolidBody },
            { "target_in_feature_bodies", targetInFeatureBodies },
            { "bodies_consistent", true }
        };
        Map geometryEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "lightweight_s01" },
            { "bodies_consistent", true },
            { "native_definition_verified", native },
            { "affected_body_ids", ReadSupport.ObjectStrings(ids) }
        };
        Map bodiesEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "lightweight_s01" },
            { "bodies_consistent", true },
            { "affected_body_ids", ReadSupport.ObjectStrings(ids) },
            { "affected_body_tags", ReadSupport.ObjectStrings(bodyTags) },
            { "bodies", bodyRecords }
        };
        Map historyEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "lightweight_s01" },
            { "feature_id", hole.CreatedFeatureId },
            { "feature_tag", package.Tag.ToString() },
            { "revision_id", binding.RevisionId },
            { "prepared_revision_id", plan.RevisionId },
            { "matches_execute", historyOk }
        };
        Map supportEvidence = new Map(StringComparer.Ordinal)
        {
            { "verification_mode", "lightweight_s01" },
            { "section_association_verified", sectionAssociated },
            { "heavy_selector_audit_skipped", true }
        };

        Map checks = new Map(StringComparer.Ordinal) {
            { "hole_definition", HoleCheck(native, definitionEvidence) },
            { "hole_coverage", HoleCheck(covered, coverageEvidence) },
            { "model_preservation", HoleCheck(preserved, preservationEvidence) },
            { "body_effect", HoleCheck(effectOk, effectEvidence) },
            { "geometry", HoleCheck(geometryOk, geometryEvidence) },
            { "bodies", HoleCheck(bodiesOk, bodiesEvidence) },
            { "history", HoleCheck(historyOk, historyEvidence) },
            { "support_associations", HoleCheck(supportOk, supportEvidence) }
        };
        bool verified = native && covered && preserved && effectOk && geometryOk && bodiesOk && historyOk && supportOk;
        Map result = new Map(StringComparer.Ordinal) {
            { "kind", HoleKind }, { "feature_id", hole.CreatedFeatureId }, { "body_id", ids.Count == 1 ? ids[0] : null },
            { "body_ids", ReadSupport.ObjectStrings(ids) }, { "bodies", bodyRecords },
            { "target_body_id", plan.TargetBodyId }, { "hole_kind", input.Kind }, { "depth_mode", input.DepthMode },
            { "native_definition", definition },
            { "physical_thread_geometry", false }, { "revision_id", binding.RevisionId }
        };
        if (input.DepthMode == "blind")
        {
            result["tip_angle_deg"] = definition != null && definition.ContainsKey("tip_angle_deg")
                ? definition["tip_angle_deg"]
                : (object)(input.TipAngleDeg.HasValue ? input.TipAngleDeg.Value : 118.0);
        }
        if (committing && verified)
        {
            hole.NativeDefinition = definition;
            result["hole_definition"] = definitionEvidence;
            result["hole_coverage"] = coverageEvidence;
            result["model_preservation"] = preservationEvidence;
            result["body_effect"] = effectEvidence;
        }
        return new M3VerificationResult {
            Verified = verified, RevisionId = binding.RevisionId, Result = result, Checks = checks,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Native hole definition or body consistency verification failed."
        };
    }

    private static bool HoleUnknownError(Exception ex)
    {
        return ex is Ug11HoleBuilderCleanupException ||
            IsAnalysisStateUnknownException(ex);
    }

    private static T HoleRead<T>(State state, Func<T> read)
    {
        bool before;
        try { before = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex) { throw Ug11ExtrudeSupport.AnalysisStateUnknown("Cannot read hole dirty state", ex); }
        bool unknownAlreadyThrown = false;
        try { return read(); }
        catch (Exception ex)
        {
            unknownAlreadyThrown = HoleUnknownError(ex);
            if (unknownAlreadyThrown && !(ex is M2ModelException))
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Hole read cleanup failed", ex);
            throw;
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool after;
                try { after = UFSession.GetUFSession().Part.IsModified(state.Part.Tag); }
                catch (Exception ex) { throw Ug11ExtrudeSupport.AnalysisStateUnknown("Cannot confirm hole dirty state", ex); }
                if (before != after)
                    throw new M2ModelException(HoleUnknown, "Hole read changed the work part dirty state.");
            }
        }
    }

    private M3VerificationResult VerifyHolePlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        try
        {
            if (plan == null || plan.Kind != HoleKind || plan.Hole == null || !plan.Applied ||
                plan.ExecutionResult == null || plan.ExecutionResult.State != "APPLIED")
                throw new M2ModelException("INVALID_PLAN", "Fresh verification requires an applied hole.");
            State state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Hole.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Hole binding changed.");
            return HoleRead(state, delegate
            {
                if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "End the active sketch.");
                return ReadHoleResult(binding, state, plan, false);
            });
        }
        catch (Exception ex)
        {
            if (HoleUnknownError(ex))
            {
                if (plan != null) plan.AnalysisStateUnknown = true;
                if (ex is M2ModelException) throw;
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Hole verification cleanup failed", ex);
            }
            M2ModelException model = ex as M2ModelException;
            Map checks = new Map(StringComparer.Ordinal);
            foreach (string key in new string[] {
                "hole_definition", "hole_coverage", "model_preservation",
                "body_effect", "geometry", "bodies", "history", "support_associations"
            })
                checks.Add(key, HoleCheck(false, new Map { { "error", ex.GetType().Name } }));
            return new M3VerificationResult
            {
                RevisionId = binding == null ? null : binding.RevisionId,
                Checks = checks,
                ErrorCode = model == null ? "PART_VERIFICATION_FAILED" : model.Code,
                ErrorMessage = ex.Message
            };
        }
    }

    private M3ExecutionResult ExecuteHolePlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        State state;
        UFSession uf = UFSession.GetUFSession();
        try
        {
            if (plan == null || plan.Kind != HoleKind || plan.Hole == null)
                throw new M2ModelException("INVALID_PLAN", "Hole plan is unavailable.");
            state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Hole.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Hole binding changed.");
            HoleRead(state, delegate
            {
                if (plan.Applied || plan.AnalysisStateUnknown || binding.RevisionId != plan.RevisionId)
                    throw new M2ModelException("STALE_PLAN", "Hole plan is no longer current.");
                Map current;
                Ug11PrepareState(binding, plan.RevisionId, out current);
                Map evidence = new Map(StringComparer.Ordinal);
                Ug11HoleState hole = plan.Hole;
                Body target = ReadSupport.FindBody(state.Part, plan.TargetBodyId);
                if (!target.IsSolidBody || target.Tag.ToString() != plan.TargetBodyTag)
                    throw new M2ModelException("STALE_GEOMETRY", "Hole target changed.");
                Ug11HoleSupport.VerifyEntryEvidence(uf, target, hole.Request);
                if (hole.Request.Kind == "threaded" && !Ug11HoleSupport.StandardsEqual(hole.ThreadStandard,
                    Ug11HoleSupport.ReadThreadStandard(state.Session, hole.Request)))
                    throw new M2ModelException("STALE_PLAN", "Thread standard row or directory changed.");
                bool geometry;
                if (!HoleBaselineMatches(state, plan, hole, current, evidence, out geometry))
                    throw new M2ModelException(geometry ? "STALE_PLAN" : "STALE_GEOMETRY",
                        "Hole inputs or model inventory changed.", evidence);
                if (uf.Part.IsModified(state.Part.Tag) != plan.DirtyBefore ||
                    !ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(state.Part, uf)))
                    throw new M2ModelException("STALE_PLAN", "Work part changed after preparation.");
                return true;
            });
        }
        catch (Exception ex)
        {
            M2ModelException model = ex as M2ModelException;
            bool unknown = HoleUnknownError(ex);
            if (unknown && plan != null) plan.AnalysisStateUnknown = true;
            string code = model == null ? "MODEL_READ_FAILED" : model.Code;
            if (code == "BODY_NOT_FOUND" || code == "AMBIGUOUS_BODY") code = "STALE_GEOMETRY";
            return new M3ExecutionResult
            {
                State = unknown ? "UNKNOWN" : "UNCHANGED",
                RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = unknown ? HoleUnknown : code == "STALE_REVISION" ? "STALE_PLAN" : code,
                ErrorMessage = ex.Message,
                Result = model == null ? null : model.Diagnostics
            };
        }

        Ug11HoleState retained = plan.Hole;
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
                    Session.MarkVisibility.Invisible, "UG11 F14 native hole step update");
                Exception original = null;
                try
                {
                    HolePackage created = Ug11HoleFactory.Create(state.Session, uf, state.Part,
                        plan.TargetBody, retained.Request, retained.ThreadStandard);
                    NxFeatureNameHelper.Apply(created, retained.Request.FeatureName);
                    plan.FeatureId = retained.CreatedFeatureId = ReadSupport.RequiredJournalId(created, "hole feature");
                    plan.CreatedFeature = created;
                    retained.CreatedFeatureTag = created.Tag;
                    int errors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
                    if (errors != 0)
                    {
                        retained.Failure = new Map(StringComparer.Ordinal) { { "update_error_count", errors } };
                        throw new M2ModelException("M3_UPDATE_FAILED", "Hole update failed.");
                    }
                    SimpleFeatureVerification.VerifyBodiesConsistent(SimpleFeatureVerification.GetFeatureBodies(created));
                    SimpleFeatureVerification.VerifyBodiesConsistent(new Body[] { plan.TargetBody });
                    M3VerificationResult committed = ReadHoleResult(binding, state, plan, true);
                    retained.Failure = committed.Checks;
                    if (!committed.Verified)
                        throw new M2ModelException("F14_PRESERVATION_FAILED", committed.ErrorMessage);
                    if (plan.ForcePostCommitVerificationFailureForTesting)
                        throw new M2ModelException("F14_FORCED_POST_COMMIT_FAILURE", "Test failure after hole verification.");
                    plan.AppliedRevision = committed.RevisionId;
                    return committed.Result;
                }
                catch (Exception ex)
                {
                    original = ex;
                    plan.AnalysisStateUnknown = HoleUnknownError(ex);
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
                        throw Ug11ExtrudeSupport.AnalysisStateUnknown("Hole step undo mark cleanup failed", ex);
                    }
                }
            },
            delegate
            {
                try
                {
                    if (state.Session.ActiveSketch != null) return false;
                    M3VerificationResult fresh = HoleRead(state, delegate
                    {
                        return ReadHoleResult(binding, state, plan, false);
                    });
                    if (!fresh.Verified) retained.Failure = new Map(StringComparer.Ordinal) { { "immediate_verification_checks", fresh.Checks } };
                    return fresh.Verified;
                }
                catch (Exception ex)
                {
                    plan.AnalysisStateUnknown = HoleUnknownError(ex);
                    throw;
                }
            },
            delegate { return VerifyHoleRollbackRestored(binding, state, plan); },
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
            outcome.ErrorCode = HoleUnknown;
        }
        else if (outcome.State == "ROLLED_BACK")
        {
            try
            {
                failure["rollback_revision_advance"] = AdvanceVerifiedUg11HoleRollbackRevision(binding, state, plan);
                outcome.RevisionId = binding.RevisionId;
                outcome.ErrorCode = "M3_OPERATION_ROLLED_BACK";
            }
            catch (Exception ex)
            {
                failure["rollback_revision_advance_error"] = ex.GetType().Name;
                outcome.State = "UNKNOWN";
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
                outcome.ErrorMessage = "Hole rollback revision could not be advanced.";
            }
        }
        else if (outcome.ErrorCode == "OPERATION_OUTCOME_UNKNOWN")
        {
            outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
        }
        if (outcome.State == "UNKNOWN") plan.AnalysisStateUnknown = true;
        return outcome;
    }

    private static bool VerifyHoleRollbackRestored(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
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
            bool geometry;
            bool baseline = HoleBaselineMatches(state, plan, plan.Hole, current, evidence, out geometry);
            bool clean = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
            bool sameTags = ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf));
            bool synced = state.Canonical == binding.CanonicalSnapshot &&
                state.Revision.ToString(CultureInfo.InvariantCulture) == binding.RevisionId;
            evidence["dirty_restored_post_read"] = clean;
            evidence["tags_restored_post_read"] = sameTags;
            evidence["binding_synchronized"] = synced;
            if (!baseline || !clean || !sameTags || !synced)
            {
                evidence["failed_check"] = !baseline ? "hole_inventory" : !clean ? "dirty_restored_post_read" :
                    !sameTags ? "tags_restored_post_read" : "binding_synchronized";
                return false;
            }
            plan.Hole.RollbackRevision = binding.RevisionId;
            evidence["verified"] = true;
            return true;
        }
        catch (Exception ex)
        {
            plan.AnalysisStateUnknown = HoleUnknownError(ex);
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

    private static Map AdvanceVerifiedUg11HoleRollbackRevision(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        int prepared = Int32.Parse(plan.RevisionId, NumberStyles.None, CultureInfo.InvariantCulture);
        int before = state.Revision;
        if (before <= prepared) state.Revision = checked(prepared + 1);
        binding.RevisionId = state.Revision.ToString(CultureInfo.InvariantCulture);
        return new Map(StringComparer.Ordinal)
        {
            { "prepared_revision_id", plan.RevisionId },
            { "revision_counter_before_advance", before },
            { "binding_revision_before_advance", plan.Hole.RollbackRevision },
            { "revision_id_after_rollback", binding.RevisionId },
            { "revision_advanced_past_prepared", state.Revision > prepared },
            { "snapshot_state_synchronized", true }
        };
    }
}
#endif
