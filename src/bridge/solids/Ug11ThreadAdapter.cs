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
using Read = Ug11P2ReadSupport;
using Threads = M2NxBridge.Ug11ThreadSupport;

public sealed partial class M2OpenModelAdapter : IM7HelicalOperationAdapter
{
    private const double ThreadMassPropertyAccuracy = 0.9999;

    public M3PlanSnapshot PrepareHelicalGroove(M2ModelBinding binding, M7HelicalGrooveRequest request)
    {
        return PrepareHelicalGroovePlan(binding, request);
    }

    public M3PlanSnapshot PrepareThread(M2ModelBinding binding, M7ThreadRequest request)
    {
        return Ug11Preparation(binding, delegate
        {
            M7ThreadRequest input = Threads.Validate(request);
            input.FeatureName = request.FeatureName;
            Map captured;
            State state = Ug11PrepareState(binding, input.RevisionId, out captured);
            Ug11FeaturePlan plan = CreateBasePlan(binding, state, "create_thread", captured);
            Part part = state.Part;
            UFSession uf = UFSession.GetUFSession();
            plan.TargetBodyId = input.TargetBodyId;
            plan.TargetBody = Read.FindBody(part, input.TargetBodyId);
            plan.TargetBodyTag = plan.TargetBody.Tag.ToString();
            Ug11ThreadState thread = plan.Thread = Threads.Select(part, uf, plan.TargetBody, input);
            thread.Binding = binding;
            thread.Before = Threads.CaptureThreadBaseline(part, uf);
            plan.ExtrudeBodiesBefore = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(part, ThreadMassPropertyAccuracy);
            plan.BodyFingerprintsBefore = Ug11ExtrudeSupport.CaptureBodyFingerprints(part, plan.ExtrudeBodiesBefore);
            if (!Read.SameTagSets(plan.ObjectTagsBefore, Read.SnapshotPartObjectTags(part, uf)))
                throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "Thread preparation changed work-part objects.");

            Map view = Threads.Parameters(thread);
            view.Add("kind", plan.Kind);
            view.Add("revision_id", plan.RevisionId);
            view.Add("target_body_id", plan.TargetBodyId);
            foreach (var pair in thread.Selection) view.Add(pair.Key, pair.Value);
            view.Add("native_mode", "UG11 native 3-guide 60-degree helical sweep and explicit target subtraction");
            view.Add("target_body_before", Ug11ExtrudeSupport.FindBodyMeasure(plan.ExtrudeBodiesBefore, plan.TargetBodyId).PublicRecord);
            view.Add("non_target_bodies_before", Ug11ExtrudeSupport.BodyMeasureRecords(plan.ExtrudeBodiesBefore, plan.TargetBodyId));
            return new M3PlanSnapshot { Kind = plan.Kind, RevisionId = plan.RevisionId,
                BodyId = plan.TargetBodyId, PublicView = view, AdapterState = plan };
        });
    }

    private static bool ThreadBaselineMatches(State state, Ug11FeaturePlan plan, Map current, Map evidence)
    {
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        Dictionary<string, double?> volumes;
        bool inventory = Ug11InventoryRevision.SemanticProjection(current, out volumes) == plan.CanonicalBefore &&
            Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumes);
        bool curves = Read.CapturePartCurvesSignature(part, null) == plan.CurvesSignatureBefore;
        bool threads = Threads.PersistentDefinitionsEqual(plan.Thread.Before, Threads.CaptureThreadBaseline(part, uf));
        var bodies = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(part, ThreadMassPropertyAccuracy);
        bool geometry = StringDictionariesEqual(plan.BodySignaturesBefore, Read.CaptureAllBodySignaturesByTag(part)) &&
            StringDictionariesEqual(plan.BodyFingerprintsBefore, Ug11ExtrudeSupport.CaptureBodyFingerprints(part, bodies));
        bool dirty = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
        bool tags = Read.SameTagSets(plan.ObjectTagsBefore, Read.SnapshotPartObjectTags(part, uf));
        evidence["inventory"] = inventory;
        evidence["curves"] = curves;
        evidence["thread_definitions"] = threads;
        evidence["body_geometry"] = geometry;
        evidence["dirty_restored"] = dirty;
        evidence["tags_restored"] = tags;
        return inventory && curves && threads && geometry && dirty && tags;
    }

    private M3ExecutionResult ExecuteThreadPlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        State state;
        UFSession uf = UFSession.GetUFSession();
        try
        {
            if (plan == null || plan.Kind != "create_thread" || plan.Thread == null)
                throw new M2ModelException("INVALID_PLAN", "Missing UG11 thread plan.");
            if (plan.Thread.Consumed)
                throw new M2ModelException("PLAN_ALREADY_USED", "Thread plans are single-use.");
            plan.Thread.Consumed = true;
            state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Thread.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Thread binding changed.");
            Map current;
            Ug11PrepareState(binding, plan.RevisionId, out current);
            Body target = Read.FindBody(state.Part, plan.TargetBodyId);
            Map evidence = new Map();
            if (target.Tag.ToString() != plan.TargetBodyTag || !ThreadBaselineMatches(state, plan, current, evidence))
                throw new M2ModelException("STALE_PLAN", "Thread target or model changed.", evidence);
            Ug11ThreadState live = Threads.Select(state.Part, uf, target, plan.Thread.Request);
            if (live.LeadIn != plan.Thread.LeadIn ||
                live.StartInset != plan.Thread.StartInset ||
                live.EndInset != plan.Thread.EndInset ||
                live.ZLow != plan.Thread.ZLow ||
                live.ZHigh != plan.Thread.ZHigh ||
                M2Json.CanonicalText(live.Selection) != M2Json.CanonicalText(plan.Thread.Selection))
                throw new M2ModelException("STALE_PLAN", "Thread start or cylinder changed.");
        }
        catch (Exception ex)
        {
            M2ModelException model = ex as M2ModelException;
            bool unknown = IsAnalysisStateUnknownException(ex);
            string code = model == null ? "MODEL_READ_FAILED" : model.Code;
            return new M3ExecutionResult {
                State = unknown ? "UNKNOWN" : "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = unknown ? "M3_ANALYSIS_STATE_UNKNOWN" : code == "STALE_REVISION" ? "STALE_PLAN" : code,
                ErrorMessage = ex.Message, Result = model == null ? null : model.Diagnostics
            };
        }

        Map result = new Map();
        M3ExecutionResult outcome = Ug11WriteTransaction.Execute(state.Session, plan.RevisionId,
            delegate {
                return state.Session.ActiveSketch == null && binding.RevisionId == plan.RevisionId &&
                    uf.Part.IsModified(state.Part.Tag) == plan.DirtyBefore &&
                    Read.SameTagSets(plan.ObjectTagsBefore, Read.SnapshotPartObjectTags(state.Part, uf));
            },
            delegate {
                Session.UndoMarkId stepMark = state.Session.SetUndoMark(
                    Session.MarkVisibility.Invisible, "UG11 thread update");
                Exception executionError = null;
                try
                {
                    plan.CreatedFeature = Threads.Create(state.Part, uf, plan.TargetBody, plan.Thread);
                    NxFeatureNameHelper.Apply(plan.CreatedFeature, plan.Thread.Request.FeatureName);
                    int errors = state.Session.UpdateManager.DoUpdate(stepMark);
                    if (errors != 0)
                        throw new M2ModelException("M3_UPDATE_FAILED", "Thread update error count " + errors);
                    plan.FeatureId = Read.RequiredJournalId(plan.CreatedFeature, "thread subtraction");
                    return result;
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
                        Map diag = new Map(StringComparer.Ordinal);
                        diag.Add("cleanup_stage", "DeleteUndoMark(stepMark)");
                        diag.Add("cleanup_exception_type", deleteEx.GetType().Name);
                        diag.Add("cleanup_exception_message", deleteEx.Message);
                        string message = "failed to delete thread step undo mark (" + deleteEx.GetType().Name + ")";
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
            delegate {
                try
                {
                    M3VerificationResult immediate = ReadThreadResult(binding, state, plan, true);
                    result["verification_checks"] = immediate.Checks;
                    if (!immediate.Verified || plan.ForcePostCommitVerificationFailureForTesting) return false;
                    foreach (var field in immediate.Result) result.Add(field.Key, field.Value);
                    plan.AppliedRevision = binding.RevisionId;
                    return true;
                }
                catch (Exception ex)
                {
                    plan.AnalysisStateUnknown = IsAnalysisStateUnknownException(ex);
                    throw;
                }
            },
            delegate {
                Map rollback = plan.RollbackFailureEvidence = new Map { { "executed", true }, { "verified", false } };
                if (plan.AnalysisStateUnknown || state.Session.ActiveSketch != null) return false;
                bool restored = ThreadBaselineMatches(state, plan, Capture(binding, state), rollback) &&
                    state.Canonical == binding.CanonicalSnapshot &&
                    state.Revision.ToString(CultureInfo.InvariantCulture) == binding.RevisionId;
                rollback["verified"] = restored;
                return restored;
            },
            delegate { return binding.RevisionId; });

        if (outcome.State == "APPLIED")
        {
            SimpleFeatureVerification.RefreshViews(state.Part);
            plan.Applied = true;
            plan.ExecutionResult = outcome;
            return outcome;
        }
        if (plan.RollbackFailureEvidence != null)
        {
            outcome.Result["rollback_verification"] = plan.RollbackFailureEvidence;
            if (result.ContainsKey("verification_checks")) outcome.Result["operation_diagnostics"] = result;
        }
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
                outcome.ErrorMessage = "Thread rollback revision advance failed. " + ex.Message;
            }
        }
        if (outcome.State == "UNKNOWN") plan.AnalysisStateUnknown = true;
        return outcome;
    }

    private static Map AdvanceVerifiedThreadRollbackRevision(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        int prepared = Int32.Parse(plan.RevisionId, CultureInfo.InvariantCulture);
        int before = state.Revision;
        if (before <= prepared) state.Revision = checked(prepared + 1);
        binding.RevisionId = state.Revision.ToString(CultureInfo.InvariantCulture);
        return new Map {
            { "prepared_revision_id", plan.RevisionId }, { "revision_counter_before_advance", before },
            { "revision_id_after_rollback", binding.RevisionId }, { "revision_advanced_past_prepared", state.Revision > prepared },
            { "snapshot_state_synchronized", true }
        };
    }

    private M3VerificationResult VerifyThreadPlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        try
        {
            if (plan == null || plan.Thread == null || !plan.Applied || plan.ExecutionResult.State != "APPLIED")
                throw new M2ModelException("INVALID_PLAN", "Verification requires an applied thread.");
            State state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Thread.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Thread binding changed.");
            return ReadThreadResult(binding, state, plan, false);
        }
        catch (Exception ex)
        {
            if (IsAnalysisStateUnknownException(ex))
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Thread verification could not confirm model state", ex);
            M2ModelException model = ex as M2ModelException;
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId,
                model == null ? "PART_VERIFICATION_FAILED" : model.Code, ex.Message, "create_thread");
        }
    }

    private static M3VerificationResult ReadThreadResult(M2ModelBinding binding, State state,
        Ug11FeaturePlan plan, bool immediate)
    {
        if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "End the active sketch.");
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        Ug11WriteScope.Validate(state.Session, part);
        Map current = Capture(binding, state);
        Ug11ThreadState t = plan.Thread;
        Body target = Read.FindBody(part, plan.TargetBodyId);
        Ug11ThreadBaseline baseline = Threads.CaptureThreadBaseline(part, uf, t, target);
        Map native;
        if (!baseline.PersistentDefinitions.TryGetValue(t.Key, out native))
            throw new M2ModelException("THREAD_DEFINITION_MISMATCH", "Thread subtraction is missing.");
        bool parameters = (string)native["feature_id"] == plan.FeatureId && target.Tag.ToString() == plan.TargetBodyTag;
        bool history = parameters && Read.FeaturePresent(part, plan.FeatureId);
        foreach (Feature feature in part.Features.GetFeatures())
            if (feature.GetFeatureErrorMessages().Length != 0)
                throw new M2ModelException("FEATURE_UPDATE_FAILED", "Feature errors on " + feature.JournalIdentifier);

        var bodies = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(part, ThreadMassPropertyAccuracy);
        Ug11BodyMeasure before = Ug11ExtrudeSupport.FindBodyMeasure(plan.ExtrudeBodiesBefore, plan.TargetBodyId);
        Ug11BodyMeasure after = Ug11ExtrudeSupport.FindBodyMeasure(bodies, plan.TargetBodyId);
        var affected = new List<Ug11BodyMeasure> { after };
        int faults = Threads.Faults(uf, target);
        bool reduced = after.VolumeMm3 > 0 && before.VolumeMm3 - after.VolumeMm3 >
            Math.Max(1e-6, before.VolumeMm3.GetValueOrDefault() * 1e-9);
        bool effectOk = reduced && faults == 0 && after.IsSolid && bodies.Count == plan.ExtrudeBodiesBefore.Count;
        Map effect = new Map {
            { "volume_reduced", reduced }, { "body_consistency_fault_count", faults },
            { "before", before.PublicRecord }, { "after", after.PublicRecord },
            { "body_count_unchanged", bodies.Count == plan.ExtrudeBodiesBefore.Count }
        };
        Map otherEvidence;
        bool others = Ug11ExtrudeSupport.NonTargetBodiesMatch(plan.BodyFingerprintsBefore,
            Ug11ExtrudeSupport.CaptureBodyFingerprints(part, bodies), plan.BodySignaturesBefore,
            Read.CaptureAllBodySignaturesByTag(part), plan.TargetBodyTag, affected, out otherEvidence);
        Map output = Ug11RevolveSupport.CaptureF13RevolveOutputGeometry(part, affected);
        Map comparison = new Map();
        bool sameOutput = immediate || Ug11BooleanSupport.BooleanOutputGeometryEqual(t.OutputGeometry, output, true, out comparison);
        bool sketches;
        Map constraints = Ug11BooleanSupport.PreserveBooleanSketchRecords(plan.SketchesBefore,
            (List<object>)current["sketches"], plan.TargetBodyId, out sketches);
        List<object> associations;
        Map source, frame;
        bool supports = ValidateAllM4SelectorSketches(part, null, out associations, out source, out frame);
        constraints["support_associations"] = associations;
        constraints["native_parameters_match"] = parameters;
        if (immediate)
        {
            Ug11ThreadBaseline prior = new Ug11ThreadBaseline();
            foreach (var pair in baseline.PersistentDefinitions)
                if (pair.Key != t.Key) prior.PersistentDefinitions.Add(pair.Key, pair.Value);
            history &= Threads.PersistentDefinitionsEqual(t.Before, prior);
            t.After = baseline;
            t.OutputGeometry = output;
            plan.CanonicalAfter = binding.CanonicalSnapshot;
            plan.CurvesSignatureAfter = Read.CapturePartCurvesSignature(part, null);
        }
        else
        {
            parameters &= Threads.PersistentDefinitionsEqual(t.After, baseline);
            history &= plan.AppliedRevision == binding.RevisionId && plan.CanonicalAfter == binding.CanonicalSnapshot &&
                plan.CurvesSignatureAfter == Read.CapturePartCurvesSignature(part, null);
        }

        Map definition = Threads.Parameters(t);
        definition.Add("angle_deg", 60.0);
        definition.Add("starts", 1);
        definition.Add("internal", false);
        definition.Add("sweep", native["sweep"]);
        definition.Add("body_effect", effect);
        bool geometry = parameters && effectOk && sameOutput;
        bool constraintsOk = parameters && sketches && supports;
        Map checks = new Map {
            { "geometry", MakeCheck(geometry, new Map { { "native_definition", definition },
                { "body_effect", effect }, { "result_geometry_comparison", comparison } }) },
            { "constraints", MakeCheck(constraintsOk, constraints) },
            { "history", MakeCheck(history, new Map { { "feature_id", plan.FeatureId }, { "sweep_id", native["sweep_id"] } }) },
            { "bodies", MakeCheck(effectOk && sameOutput, new Map { { "body_effect", effect } }) },
            { "non_target_bodies", MakeCheck(others, otherEvidence) }
        };
        bool verified = geometry && constraintsOk && history && others;
        Map result = Threads.Parameters(t);
        result.Add("kind", plan.Kind);
        result.Add("revision_id", binding.RevisionId);
        result.Add("feature_id", plan.FeatureId);
        result.Add("target_body_id", plan.TargetBodyId);
        result.Add("body_id", after.Id);
        result.Add("native_definition", definition);
        result.Add("body_effect", effect);
        result.Add("body_inventory", Ug11ExtrudeSupport.BodyMeasureRecords(bodies, null));
        result.Add("update_error_count", 0);
        return new M3VerificationResult {
            Verified = verified, RevisionId = binding.RevisionId, Checks = checks, Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Thread geometry, constraints, history or body preservation differs."
        };
    }
}
#endif
