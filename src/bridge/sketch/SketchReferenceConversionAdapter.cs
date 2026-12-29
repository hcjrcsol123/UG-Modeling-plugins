using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Annotations;
using NXOpen.UF;
using NxSketchMcp.M2;

/// <summary>Optional F11 adapter for explicit Sketch curve/dimension reference conversion.</summary>
public sealed partial class M2OpenModelAdapter : IM3SketchReferenceConversionOperationAdapter
{
    private static readonly string[] M3SketchReferenceConversionCheckNames = new string[]
    {
        "reference_conversion_targets", "sketch_geometry", "sketch_constraints", "sketch_frames",
        "source_associations", "non_target_geometry", "history", "bodies", "sketch_solver_status",
        "profile_candidates", "dirty_state"
    };

    private sealed class M3SketchReferenceConversionObjectState
    {
        internal NXObject NativeObject;
        internal Curve Curve;
        internal SketchDimensionalConstraint Constraint;
        internal Dimension AssociatedDimension;
        internal Expression AssociatedExpression;
        internal string Id;
        internal string Kind;
        internal string Tag;
        internal string ConstraintType;
        internal string NativeInputTag;
        internal string AssociatedDimensionTag;
        internal string AssociatedDimensionId;
        internal string ExpressionTag;
        internal string ExpressionId;
        internal string ExpressionName;
        internal string ExpressionUnit;
        internal string ExpressionRightHandSideBefore;
        internal string ExpressionRightHandSideAfter;
        internal double? ExpressionValueBefore;
        internal double? ExpressionValueAfter;
        internal string StateBefore;
        internal string ExpectedAfter;
        internal bool WillChange;
        internal double? ComputedSizeBefore;
        internal double? ComputedSizeAfter;
    }

    private sealed class M3SketchReferenceConversionPlanState
    {
        internal M2ModelBinding Binding;
        internal BindingState BindingState;
        internal string RevisionId;
        internal M3SketchReferenceConversionRequest Request;
        internal Sketch Sketch;
        internal string SketchId;
        internal string SketchTag;
        internal string FeatureId;
        internal string FeatureTag;
        internal string TargetState;
        internal string ActiveSketchTagBefore;
        internal List<M3SketchReferenceConversionObjectState> Objects;
        internal NXObject[] ChangedNativeInputs;
        internal string[] ChangedNativeInputTags;
        internal bool DirtyBefore;
        internal Dictionary<string, object> SolverBeforePrepare;
        internal List<object> ContourCandidatesBefore;
        internal Dictionary<string, object> SolverBefore;
        internal Dictionary<string, object> SolverCalculatedAfter;
        internal Dictionary<string, object> SolverAfter;
        internal bool DirtyAfter;
        internal bool DirtyAfterCaptured;
        internal List<object> ContourCandidatesAfter;
        internal Dictionary<string, object> NativeOperationEvidence;
        internal Dictionary<string, object> AppliedEvidence;
        internal M3ExecutionResult Execution;

        // Private reflection-only fault seam for native acceptance. Default false.
        internal bool ForcePostCommitVerificationFailureForTesting = false;
    }

    public M3PlanSnapshot PrepareSketchReferenceConversion(M2ModelBinding binding,
        M3SketchReferenceConversionRequest request)
    {
        ValidateM3SketchReferenceConversionRequest(request);
        BindingState state = RequireState(binding);
        RequireWritableSimplePart(state.WorkPart);
        if (state.Session.ActiveSketch != null)
            throw new M2ModelException("NX_BUSY", "a Sketch is active in NX; reference conversion preparation is paused");

        string bindingReason;
        if (!IsBindingCurrent(binding, out bindingReason))
            throw new M2ModelException("STALE_BINDING", bindingReason ?? "NX model binding is no longer current");
        if (!String.Equals(request.RevisionId, binding.RevisionId, StringComparison.Ordinal))
            throw new M2ModelException("STALE_REVISION", "revision_id does not match the current part revision");

        Capture(binding, state);
        if (!String.Equals(request.RevisionId, binding.RevisionId, StringComparison.Ordinal))
            throw new M2ModelException("STALE_REVISION", "revision_id changed while resolving reference conversion objects");

        Sketch sketch = FindSketch(state.WorkPart, request.SketchId);
        if (!IsM3RefConvNativeSketch(state.WorkPart, sketch))
            throw new M2ModelException("UNSUPPORTED_SKETCH_HISTORY",
                "F11 target must be a native Sketch feature owned by the bound Work Part");
        string sketchId = RequiredJournalId(sketch, "reference conversion Sketch");
        if (!String.Equals(sketchId, request.SketchId, StringComparison.Ordinal))
            throw new M2ModelException("SKETCH_TARGET_MISMATCH", "resolved Sketch JournalIdentifier differs from sketch_id");

        List<M3SketchReferenceConversionObjectState> objects = ResolveM3SketchReferenceConversionObjects(
            state.WorkPart, sketch, request.ObjectIds, request.TargetState);
        int changedCount = 0;
        List<NXObject> changedInputs = new List<NXObject>();
        List<string> changedInputTags = new List<string>();
        foreach (M3SketchReferenceConversionObjectState item in objects)
        {
            if (!item.WillChange) continue;
            changedCount++;
            changedInputs.Add(item.NativeObject);
            changedInputTags.Add(item.NativeInputTag);
        }
        if (changedCount == 0)
            throw new M2ModelException("INVALID_ARGUMENT", "all selected objects already have the requested reference state");

        Dictionary<string, object> sketchFrame = CaptureM3RefConvSketchFrame(sketch);
        Dictionary<string, object> solverPrepare = CaptureM3SketchReferenceConversionSolver(sketch);
        List<object> contourCandidatesBefore = CaptureM3SketchReferenceConversionContourCandidates(sketch);
        bool dirtyBefore = SimpleFeatureVerification.IsPartModified(state.WorkPart);
        Sketch activeSketch = state.Session.ActiveSketch;
        string activeSketchTag = activeSketch == null ? null : activeSketch.Tag.ToString();

        M3SketchReferenceConversionPlanState planState = new M3SketchReferenceConversionPlanState
        {
            Binding = binding,
            BindingState = state,
            RevisionId = binding.RevisionId,
            Request = CloneM3SketchReferenceConversionRequest(request),
            Sketch = sketch,
            SketchId = request.SketchId,
            SketchTag = sketch.Tag.ToString(),
            FeatureId = RequiredJournalId(sketch.Feature, "reference conversion Sketch feature"),
            FeatureTag = sketch.Feature.Tag.ToString(),
            TargetState = request.TargetState,
            ActiveSketchTagBefore = activeSketchTag,
            Objects = objects,
            ChangedNativeInputs = changedInputs.ToArray(),
            ChangedNativeInputTags = changedInputTags.ToArray(),
            DirtyBefore = dirtyBefore,
            SolverBeforePrepare = solverPrepare,
            ContourCandidatesBefore = contourCandidatesBefore,
            NativeOperationEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        };

        Dictionary<string, object> publicView = new Dictionary<string, object>(StringComparer.Ordinal);
        publicView["kind"] = "edit_sketch_reference_conversion";
        publicView["revision_id"] = binding.RevisionId;
        publicView["sketch_id"] = request.SketchId;
        publicView["sketch_tag"] = planState.SketchTag;
        publicView["target_feature_id"] = planState.FeatureId;
        publicView["target_state"] = request.TargetState;
        publicView["objects"] = M3SketchReferenceConversionObjectRecords(planState, null, false);
        publicView["changed_count"] = changedCount;
        publicView["already_target_count"] = objects.Count - changedCount;
        publicView["contour_candidates_before"] = contourCandidatesBefore;
        publicView["contour_candidate_basis"] = "UF reference status Active only; this is not NX Section/profile validation";
        publicView["contour_validation"] = "NOT_EVALUATED";
        publicView["solver_prepare"] = solverPrepare;
        publicView["target_sketch_frame"] = sketchFrame;
        publicView["dirty_before"] = dirtyBefore;
        publicView["verification_mode"] = "S01_light";

        return new M3PlanSnapshot
        {
            Kind = "edit_sketch_reference_conversion",
            RevisionId = binding.RevisionId,
            SketchId = request.SketchId,
            FeatureId = planState.FeatureId,
            PublicView = publicView,
            AdapterState = planState
        };
    }

    private M3ExecutionResult ExecuteSketchReferenceConversionPlan(M2ModelBinding binding,
        M3PlanSnapshot prepared)
    {
        M3SketchReferenceConversionPlanState plan = prepared == null
            ? null : prepared.AdapterState as M3SketchReferenceConversionPlanState;
        if (plan == null || prepared.Kind != "edit_sketch_reference_conversion")
            return M3Execution("UNCHANGED", binding == null ? null : binding.RevisionId, null,
                "INVALID_PLAN", "F11 plan does not contain retained NX adapter state");

        BindingState state;
        try { state = RequireState(binding); }
        catch (M2ModelException ex)
        {
            return M3Execution("UNCHANGED", binding == null ? null : binding.RevisionId, null, ex.Code, ex.Message);
        }
        if (!Object.ReferenceEquals(state, plan.BindingState) || !Object.ReferenceEquals(binding, plan.Binding) ||
            !String.Equals(plan.RevisionId, prepared.RevisionId, StringComparison.Ordinal) ||
            !String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
            return M3Execution("UNCHANGED", binding == null ? null : binding.RevisionId, null,
                "STALE_PLAN", "F11 plan belongs to a different binding or revision");
        string bindingReason;
        if (!IsBindingCurrent(binding, out bindingReason))
            return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_BINDING", bindingReason);

        try
        {
            RequireWritableSimplePart(state.WorkPart);
            if (state.Session.ActiveSketch != null)
                return M3Execution("UNCHANGED", binding.RevisionId, null, "NX_BUSY",
                    "a Sketch is active in NX before F11 execution");
            Sketch currentSketch = FindSketch(state.WorkPart, plan.SketchId);
            if (!IsM3RefConvNativeSketch(state.WorkPart, currentSketch) ||
                !String.Equals(currentSketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal) ||
                !String.Equals(currentSketch.Feature.Tag.ToString(), plan.FeatureTag, StringComparison.Ordinal) ||
                !String.Equals(RequiredJournalId(currentSketch.Feature, "F11 Sketch feature"), plan.FeatureId, StringComparison.Ordinal))
                return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN",
                    "target Sketch or feature identity changed after F11 preparation");

            List<M3SketchReferenceConversionObjectState> currentObjects = ResolveM3SketchReferenceConversionObjects(
                state.WorkPart, currentSketch, plan.Request.ObjectIds, plan.TargetState);
            if (!M3SketchReferenceConversionObjectIdentitiesMatch(plan.Objects, currentObjects, true))
                return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN",
                    "selected F11 object identity or state changed after preparation");

            plan.Sketch = currentSketch;
            List<NXObject> refreshedInputs = new List<NXObject>();
            foreach (M3SketchReferenceConversionObjectState item in currentObjects)
                if (item.WillChange) refreshedInputs.Add(item.NativeObject);
            plan.ChangedNativeInputs = refreshedInputs.ToArray();
        }
        catch (M2ModelException ex)
        {
            return M3Execution("UNCHANGED", binding.RevisionId, null, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            return M3Execution("UNCHANGED", binding.RevisionId, null, "MODEL_READ_FAILED",
                "could not revalidate F11 preconditions (" + ex.GetType().Name + ")");
        }

        Session.UndoMarkId mark;
        try { mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "F11 sketch reference conversion"); }
        catch (Exception ex)
        {
            return M3Execution("UNCHANGED", binding.RevisionId, null, "UPDATE_FAILED",
                "could not create an NX F11 undo mark (" + ex.GetType().Name + ")");
        }

        bool sketchActivated = false;
        plan.NativeOperationEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        plan.NativeOperationEvidence["native_operation_called"] = false;
        plan.NativeOperationEvidence["select_all_project_feature_curves"] = false;
        plan.NativeOperationEvidence["verification_mode"] = "S01_light";
        try
        {
            plan.Sketch.Activate(Sketch.ViewReorient.False);
            sketchActivated = true;
            if (!M3SketchReferenceConversionIsSketchActive(state.Session, plan.Sketch))
                throw new M2ModelException("SKETCH_ACTIVATION_FAILED", "NX did not activate the explicit F11 target Sketch");

            plan.SolverBefore = CaptureM3SketchReferenceConversionSolver(plan.Sketch);
            plan.NativeOperationEvidence["solver_before"] = plan.SolverBefore;

            plan.NativeOperationEvidence["native_operation_called"] = true;
            V2SketchReferenceConversionNativeResult native = V2SketchReferenceConversionFactory.Execute(
                state.WorkPart, plan.Sketch, plan.ChangedNativeInputs, plan.TargetState);
            if (native == null || native.Evidence == null)
                throw new M2ModelException("REFERENCE_CONVERSION_OUTPUT_INVALID",
                    "NX reference conversion factory returned no native evidence");
            plan.NativeOperationEvidence["factory"] = native.Evidence;
            plan.NativeOperationEvidence["factory_input_tags_match"] =
                M3SketchReferenceConversionFactoryInputsMatch(plan, native.Evidence);

            plan.SolverCalculatedAfter = CaptureM3SketchReferenceConversionSolver(plan.Sketch);
            plan.NativeOperationEvidence["solver_calculated_after"] = plan.SolverCalculatedAfter;

            plan.Sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
            sketchActivated = false;
            if (state.Session.ActiveSketch != null)
                throw new M2ModelException("SKETCH_DEACTIVATION_FAILED", "NX retained an active Sketch after F11 conversion");

            int updateErrors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
            plan.NativeOperationEvidence["update_error_count"] = updateErrors;
            if (updateErrors != 0)
                throw new M2ModelException("UPDATE_FAILED", "NX update reported errors after F11 conversion");

            if (plan.ForcePostCommitVerificationFailureForTesting)
                throw new M2ModelException("TEST_FORCED_POSTCOMMIT_VERIFY_FAILURE",
                    "native acceptance requested a post-commit F11 verification fault");

            Sketch afterSketch = FindSketch(state.WorkPart, plan.SketchId);
            if (!IsM3RefConvNativeSketch(state.WorkPart, afterSketch) ||
                !String.Equals(afterSketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal))
                throw new M2ModelException("REFERENCE_CONVERSION_TARGET_LOST",
                    "target Sketch could not be resolved after F11 conversion");

            List<M3SketchReferenceConversionObjectState> objectsAfter = ResolveM3SketchReferenceConversionObjects(
                state.WorkPart, afterSketch, plan.Request.ObjectIds, plan.TargetState);
            M3SketchReferenceConversionUpdateObjectComputedSizes(plan.Objects, objectsAfter);

            plan.SolverAfter = CaptureM3SketchReferenceConversionSolver(afterSketch);
            plan.NativeOperationEvidence["solver_after"] = plan.SolverAfter;
            plan.ContourCandidatesAfter = CaptureM3SketchReferenceConversionContourCandidates(afterSketch);
            plan.DirtyAfter = SimpleFeatureVerification.IsPartModified(state.WorkPart);
            plan.DirtyAfterCaptured = true;

            plan.AppliedEvidence = EvaluateM3SketchReferenceConversionLight(
                state.WorkPart, afterSketch, plan, objectsAfter, native.Evidence);
            plan.NativeOperationEvidence["postcondition_evidence"] = plan.AppliedEvidence;
            if (!M3SketchReferenceConversionChecksPassed(plan.AppliedEvidence))
                throw new M2ModelException("REFERENCE_CONVERSION_VERIFY_FAILED",
                    "F11 selected target readback or body consistency check did not pass");

            Capture(binding, state);
            SimpleFeatureVerification.RefreshViews(state.WorkPart);

            Dictionary<string, object> result = BuildM3SketchReferenceConversionResult(plan,
                binding.RevisionId, "APPLIED", plan.AppliedEvidence, objectsAfter);
            TryDeleteM3RefConvUndoMark(state.Session, mark, plan.NativeOperationEvidence);
            plan.Execution = M3Execution("APPLIED", binding.RevisionId, result, null, null);
            return plan.Execution;
        }
        catch (Exception ex)
        {
            if (sketchActivated)
            {
                try
                {
                    if (M3SketchReferenceConversionIsSketchActive(state.Session, plan.Sketch))
                        plan.Sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
                    sketchActivated = false;
                }
                catch (Exception deactivateException)
                {
                    plan.NativeOperationEvidence["failure_deactivation_exception_type"] = deactivateException.GetType().FullName;
                    plan.NativeOperationEvidence["failure_deactivation_exception_message"] =
                        M3SketchReferenceConversionSafeMessage(deactivateException);
                }
            }
            plan.NativeOperationEvidence["native_exception_type"] = ex.GetType().FullName;
            plan.NativeOperationEvidence["native_exception_code"] = M3SketchReferenceConversionExceptionCode(ex);
            plan.NativeOperationEvidence["native_exception_message"] = M3SketchReferenceConversionSafeMessage(ex);
            M3ExecutionResult restored = RestoreM3SketchReferenceConversionPlan(binding, state, plan, mark, ex);
            plan.Execution = restored;
            return restored;
        }
    }

    private M3VerificationResult VerifySketchReferenceConversionPlan(M2ModelBinding binding,
        M3PlanSnapshot prepared)
    {
        M3SketchReferenceConversionPlanState plan = prepared == null
            ? null : prepared.AdapterState as M3SketchReferenceConversionPlanState;
        if (plan == null || prepared.Kind != "edit_sketch_reference_conversion" ||
            plan.Execution == null || plan.Execution.State != "APPLIED")
            return M3VerificationFailure(binding == null ? null : binding.RevisionId,
                "F11 verification requires a successfully applied reference conversion plan");
        BindingState state;
        try { state = RequireState(binding); }
        catch (M2ModelException ex)
        {
            return M3VerificationFailure(binding == null ? null : binding.RevisionId, ex.Message);
        }
        string bindingReason;
        if (!Object.ReferenceEquals(state, plan.BindingState) || !Object.ReferenceEquals(binding, plan.Binding) ||
            !IsBindingCurrent(binding, out bindingReason) ||
            !String.Equals(binding.RevisionId, plan.Execution.RevisionId, StringComparison.Ordinal))
            return M3VerificationFailure(binding == null ? null : binding.RevisionId,
                "NX binding changed before F11 verification");

        Dictionary<string, object> measured = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        bool verified = false;
        List<M3SketchReferenceConversionObjectState> verifiedObjectsAfter = null;
        try
        {
            Sketch sketch = FindSketch(state.WorkPart, plan.SketchId);
            if (!IsM3RefConvNativeSketch(state.WorkPart, sketch) ||
                !String.Equals(sketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal))
                throw new M2ModelException("SKETCH_NOT_FOUND", "F11 target Sketch is unavailable during verification");
            verifiedObjectsAfter = ResolveM3SketchReferenceConversionObjects(
                state.WorkPart, sketch, plan.Request.ObjectIds, plan.TargetState);
            M3SketchReferenceConversionUpdateObjectComputedSizes(plan.Objects, verifiedObjectsAfter);
            Dictionary<string, object> factoryEvidence = plan.NativeOperationEvidence != null &&
                plan.NativeOperationEvidence.ContainsKey("factory")
                ? plan.NativeOperationEvidence["factory"] as Dictionary<string, object> : null;
            Dictionary<string, object> evidence = EvaluateM3SketchReferenceConversionLight(
                state.WorkPart, sketch, plan, verifiedObjectsAfter, factoryEvidence);
            measured["execute_evidence"] = plan.AppliedEvidence;
            measured["live_evidence"] = evidence;
            Dictionary<string, object> liveChecks = evidence["checks"] as Dictionary<string, object>;
            if (liveChecks != null)
                foreach (KeyValuePair<string, object> item in liveChecks) checks[item.Key] = item.Value;
            verified = M3SketchReferenceConversionChecksPassed(evidence);
        }
        catch (Exception ex)
        {
            measured["verification_exception_type"] = ex.GetType().FullName;
            measured["verification_exception_message"] = M3SketchReferenceConversionSafeMessage(ex);
            foreach (string name in M3SketchReferenceConversionCheckNames)
                if (!checks.ContainsKey(name)) checks[name] = VerificationCheck("MISMATCH", null);
        }

        Dictionary<string, object> result = BuildM3SketchReferenceConversionResult(plan,
            binding.RevisionId, plan.Execution.State, measured,
            verifiedObjectsAfter ?? new List<M3SketchReferenceConversionObjectState>());
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Live F11 target states or body consistency did not match the applied conversion."
        };
    }

    private M3ExecutionResult RestoreM3SketchReferenceConversionPlan(M2ModelBinding binding,
        BindingState state, M3SketchReferenceConversionPlanState plan, Session.UndoMarkId mark,
        Exception operationException)
    {
        Dictionary<string, object> restore = new Dictionary<string, object>(StringComparer.Ordinal);
        bool nativeCalled = plan.NativeOperationEvidence != null &&
            plan.NativeOperationEvidence.ContainsKey("native_operation_called") &&
            Boolean.Equals(plan.NativeOperationEvidence["native_operation_called"], true);
        restore["native_operation_called"] = nativeCalled;
        restore["exception_type"] = operationException == null ? null : operationException.GetType().FullName;
        restore["exception_code"] = M3SketchReferenceConversionExceptionCode(operationException);
        restore["exception_message"] = M3SketchReferenceConversionSafeMessage(operationException);
        restore["active_sketch_tag_before"] = plan.ActiveSketchTagBefore;
        restore["undo_to_mark_attempted"] = true;

        bool undoSucceeded = false;
        try
        {
            Sketch active = state.Session.ActiveSketch;
            if (active != null && String.Equals(active.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal))
                active.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
            if (state.Session.ActiveSketch != null)
                throw new InvalidOperationException("NX retained an active Sketch before F11 Undo");
            state.Session.UndoToMark(mark, null);
            undoSucceeded = true;
            restore["undo_to_mark_succeeded"] = true;
        }
        catch (Exception undoException)
        {
            restore["undo_to_mark_succeeded"] = false;
            restore["undo_exception_type"] = undoException.GetType().FullName;
            restore["undo_exception_message"] = M3SketchReferenceConversionSafeMessage(undoException);
        }

        bool updateSucceeded = false;
        if (undoSucceeded)
        {
            try
            {
                int errors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
                restore["undo_update_error_count"] = errors;
                updateSucceeded = errors == 0;
            }
            catch (Exception updateException)
            {
                restore["undo_update_exception_type"] = updateException.GetType().FullName;
                restore["undo_update_exception_message"] = M3SketchReferenceConversionSafeMessage(updateException);
            }
        }
        restore["undo_update_succeeded"] = updateSucceeded;
        SimpleFeatureVerification.RefreshViews(state.WorkPart);

        bool restored = false;
        if (undoSucceeded && updateSucceeded)
        {
            try
            {
                bool activeRestored = state.Session.ActiveSketch == null;
                Sketch sketch = FindSketch(state.WorkPart, plan.SketchId);
                List<M3SketchReferenceConversionObjectState> objects = ResolveM3SketchReferenceConversionObjects(
                    state.WorkPart, sketch, plan.Request.ObjectIds, plan.TargetState);
                bool objectsRestored = M3SketchReferenceConversionObjectsAtPrepareState(plan.Objects, objects);
                Capture(binding, state);
                restore["active_sketch_restored"] = activeRestored;
                restore["selected_object_states_restored"] = objectsRestored;
                restored = activeRestored && objectsRestored;
            }
            catch (Exception readbackException)
            {
                restore["restoration_readback_exception_type"] = readbackException.GetType().FullName;
                restore["restoration_readback_exception_message"] = M3SketchReferenceConversionSafeMessage(readbackException);
            }
        }

        if (restored)
            TryDeleteM3RefConvUndoMark(state.Session, mark, restore);
        restore["restoration_verified"] = restored;
        plan.NativeOperationEvidence["rollback"] = restore;

        string resultState = restored
            ? (nativeCalled ? "ROLLED_BACK" : "UNCHANGED")
            : "UNKNOWN";
        Dictionary<string, object> result = BuildM3SketchReferenceConversionResult(plan,
            binding == null ? null : binding.RevisionId, resultState, restore,
            plan.Objects ?? new List<M3SketchReferenceConversionObjectState>());
        if (restored)
            return M3Execution(resultState, binding == null ? null : binding.RevisionId, result,
                M3SketchReferenceConversionExceptionCode(operationException),
                M3SketchReferenceConversionSafeMessage(operationException) ??
                    "F11 failed and Undo restored the Sketch state.");
        return M3Execution("UNKNOWN", binding == null ? null : binding.RevisionId, result,
            "ROLLBACK_UNVERIFIED", "NX Undo could not prove restoration of the F11 baseline.");
    }

    private static void TryDeleteM3RefConvUndoMark(Session session, Session.UndoMarkId mark,
        Dictionary<string, object> evidence)
    {
        try
        {
            session.DeleteUndoMark(mark, "");
            if (evidence != null) evidence["undo_mark_closed"] = true;
        }
        catch (Exception ex)
        {
            if (evidence != null)
            {
                evidence["undo_mark_closed"] = false;
                evidence["undo_mark_close_exception_type"] = ex.GetType().FullName;
                evidence["undo_mark_close_exception_message"] = M3SketchReferenceConversionSafeMessage(ex);
            }
        }
    }

    private static bool IsM3RefConvNativeSketch(Part part, Sketch sketch)
    {
        return part != null && sketch != null && !sketch.IsOccurrence &&
            sketch.OwningPart != null && sketch.OwningPart.Tag == part.Tag &&
            sketch.Feature != null && !sketch.Feature.IsOccurrence &&
            sketch.Feature.OwningPart != null && sketch.Feature.OwningPart.Tag == part.Tag;
    }

    private static Dictionary<string, object> CaptureM3RefConvSketchFrame(Sketch sketch)
    {
        Dictionary<string, object> frame = new Dictionary<string, object>(StringComparer.Ordinal);
        if (sketch == null) return frame;
        try
        {
            Point3d origin = sketch.Origin;
            frame["origin_mm"] = new List<object> { origin.X, origin.Y, origin.Z };
            if (sketch.Orientation != null)
            {
                Matrix3x3 m = sketch.Orientation.Element;
                frame["x_axis_world"] = new List<object> { m.Xx, m.Xy, m.Xz };
                frame["y_axis_world"] = new List<object> { m.Yx, m.Yy, m.Yz };
                frame["normal_world"] = new List<object> { m.Zx, m.Zy, m.Zz };
            }
        }
        catch
        {
            // Sketch frame metadata is informational for reference conversion.
        }
        return frame;
    }

    private static void ValidateM3SketchReferenceConversionRequest(M3SketchReferenceConversionRequest request)
    {
        if (request == null || String.IsNullOrWhiteSpace(request.RevisionId) || String.IsNullOrWhiteSpace(request.SketchId))
            throw new M2ModelException("INVALID_REQUEST", "revision_id and sketch_id are required for F11");
        if (request.TargetState != "reference" && request.TargetState != "active")
            throw new M2ModelException("INVALID_REQUEST", "target_state must be reference or active");
        if (request.ObjectIds == null || request.ObjectIds.Count < 1 || request.ObjectIds.Count > 256)
            throw new M2ModelException("INVALID_REQUEST", "object_ids must contain 1 through 256 Sketch object ids");
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in request.ObjectIds)
            if (String.IsNullOrWhiteSpace(id) || !seen.Add(id))
                throw new M2ModelException("INVALID_REQUEST", "object_ids must contain nonempty unique current JournalIdentifiers");
    }

    private static M3SketchReferenceConversionRequest CloneM3SketchReferenceConversionRequest(
        M3SketchReferenceConversionRequest source)
    {
        return new M3SketchReferenceConversionRequest
        {
            RevisionId = source.RevisionId,
            SketchId = source.SketchId,
            ObjectIds = source.ObjectIds == null ? new List<string>() : new List<string>(source.ObjectIds),
            TargetState = source.TargetState
        };
    }

    private static List<M3SketchReferenceConversionObjectState> ResolveM3SketchReferenceConversionObjects(
        Part part, Sketch sketch, List<string> objectIds, string targetState)
    {
        if (part == null || sketch == null || objectIds == null)
            throw new M2ModelException("MODEL_READ_FAILED", "F11 object resolution requires a Work Part, Sketch and object_ids");
        UFSession uf = UFSession.GetUFSession();
        if (uf == null)
            throw new M2ModelException("MODEL_READ_FAILED", "UF session is unavailable during F11 object resolution");

        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Sketch.GetAllGeometry returned null during F11 resolution");

        Dictionary<string, List<Curve>> curvesById = new Dictionary<string, List<Curve>>(StringComparer.Ordinal);
        HashSet<Tag> seenCurveTags = new HashSet<Tag>();
        foreach (NXObject item in geometry)
        {
            Curve curve = item as Curve;
            if (curve == null || !seenCurveTags.Add(curve.Tag)) continue;
            string id = curve.JournalIdentifier;
            if (String.IsNullOrEmpty(id)) continue;
            List<Curve> matches;
            if (!curvesById.TryGetValue(id, out matches))
            {
                matches = new List<Curve>();
                curvesById.Add(id, matches);
            }
            matches.Add(curve);
        }

        Dictionary<string, List<SketchDimensionalConstraint>> dimensionsById =
            new Dictionary<string, List<SketchDimensionalConstraint>>(StringComparer.Ordinal);
        HashSet<Tag> seenConstraintTags = new HashSet<Tag>();
        foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
        {
            if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
            SketchConstraint[] constraints = sketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type);
            if (constraints == null) continue;
            foreach (SketchConstraint constraint in constraints)
            {
                SketchDimensionalConstraint dimension = constraint as SketchDimensionalConstraint;
                if (dimension == null || !seenConstraintTags.Add(dimension.Tag)) continue;
                string id = dimension.JournalIdentifier;
                if (String.IsNullOrEmpty(id)) continue;
                List<SketchDimensionalConstraint> matches;
                if (!dimensionsById.TryGetValue(id, out matches))
                {
                    matches = new List<SketchDimensionalConstraint>();
                    dimensionsById.Add(id, matches);
                }
                matches.Add(dimension);
            }
        }

        List<M3SketchReferenceConversionObjectState> result = new List<M3SketchReferenceConversionObjectState>();
        HashSet<string> selectedTags = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> selectedNativeTags = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in objectIds)
        {
            List<Curve> curveMatches;
            List<SketchDimensionalConstraint> dimensionMatches;
            curvesById.TryGetValue(id, out curveMatches);
            dimensionsById.TryGetValue(id, out dimensionMatches);
            int curveCount = curveMatches == null ? 0 : curveMatches.Count;
            int dimensionCount = dimensionMatches == null ? 0 : dimensionMatches.Count;
            if (curveCount + dimensionCount == 0)
                throw new M2ModelException("OBJECT_NOT_FOUND",
                    "object_ids must identify a current curve or dimensional constraint in the requested Sketch");
            if (curveCount + dimensionCount != 1)
                throw new M2ModelException("AMBIGUOUS_OBJECT",
                    "an F11 JournalIdentifier resolves to multiple Sketch objects");

            M3SketchReferenceConversionObjectState selected = new M3SketchReferenceConversionObjectState
            {
                Id = id,
                ExpectedAfter = targetState
            };
            if (curveCount == 1)
            {
                Curve curve = curveMatches[0];
                if (curve.OwningPart == null || curve.OwningPart.Tag != part.Tag || curve.IsOccurrence)
                    throw new M2ModelException("SKETCH_TARGET_MISMATCH",
                        "F11 curve is not owned by the requested Sketch in the Work Part");
                UFSket.ReferenceStatus directStatus;
                try { uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out directStatus); }
                catch (Exception ex)
                {
                    throw new M2ModelException("MODEL_READ_FAILED",
                        "UF.Sket.AskReferenceStatus failed for selected curve (" + ex.GetType().Name + ")");
                }
                string tag = curve.Tag.ToString();
                selected.Curve = curve;
                selected.NativeObject = curve;
                selected.Kind = "curve";
                selected.Tag = tag;
                selected.NativeInputTag = tag;
                selected.StateBefore = M3SketchReferenceConversionCurveState(directStatus);
            }
            else
            {
                SketchDimensionalConstraint constraint = dimensionMatches[0];
                if (constraint.OwningPart == null || constraint.OwningPart.Tag != part.Tag || constraint.IsOccurrence)
                    throw new M2ModelException("SKETCH_TARGET_MISMATCH",
                        "selected dimensional constraint is not owned by the bound Work Part");
                Dimension associated = constraint.AssociatedDimension;
                if (associated == null || associated.OwningPart == null ||
                    associated.OwningPart.Tag != part.Tag || associated.IsOccurrence)
                    throw new M2ModelException("UNSUPPORTED_DIMENSION",
                        "selected dimensional constraint has no same-part AssociatedDimension");

                selected.StateBefore = M3SketchReferenceConversionDimensionState(constraint.DimensionState);
                selected.Constraint = constraint;
                selected.AssociatedDimension = associated;
                selected.NativeObject = associated;
                selected.Kind = "dimension";
                selected.Tag = constraint.Tag.ToString();
                selected.ConstraintType = constraint.ConstraintType.ToString();
                selected.NativeInputTag = associated.Tag.ToString();
                selected.AssociatedDimensionTag = associated.Tag.ToString();
                selected.AssociatedDimensionId = associated.JournalIdentifier;

                try
                {
                    double computedSize = associated.ComputedSize;
                    if (IsFinite(computedSize)) selected.ComputedSizeBefore = computedSize;
                }
                catch { }

                Expression expression = null;
                try { expression = constraint.AssociatedExpression; }
                catch { expression = null; }
                if (expression != null)
                {
                    selected.AssociatedExpression = expression;
                    selected.ExpressionTag = expression.Tag.ToString();
                    selected.ExpressionId = expression.JournalIdentifier;
                    selected.ExpressionName = expression.Name;
                    try { selected.ExpressionUnit = expression.Units == null ? null : expression.Units.Symbol; }
                    catch { selected.ExpressionUnit = null; }
                    try
                    {
                        selected.ExpressionRightHandSideBefore = expression.RightHandSide;
                        selected.ExpressionRightHandSideAfter = expression.RightHandSide;
                    }
                    catch { }
                    try
                    {
                        double expressionValue = expression.Value;
                        if (IsFinite(expressionValue))
                        {
                            selected.ExpressionValueBefore = expressionValue;
                            selected.ExpressionValueAfter = expressionValue;
                        }
                    }
                    catch { }
                }
            }

            if (String.IsNullOrEmpty(selected.Tag) || !selectedTags.Add(selected.Tag) ||
                String.IsNullOrEmpty(selected.NativeInputTag) || !selectedNativeTags.Add(selected.NativeInputTag))
                throw new M2ModelException("INVALID_REQUEST",
                    "object_ids resolve to duplicate native Sketch or builder input Tags");
            selected.WillChange = !String.Equals(selected.StateBefore, targetState, StringComparison.Ordinal);
            result.Add(selected);
        }
        return result;
    }

    private static string M3SketchReferenceConversionCurveState(UFSket.ReferenceStatus status)
    {
        if (status == UFSket.ReferenceStatus.Reference) return "reference";
        if (status == UFSket.ReferenceStatus.Active) return "active";
        throw new M2ModelException("UNSUPPORTED_OBJECT_STATE", "Sketch curve has an unsupported UF reference state");
    }

    private static string M3SketchReferenceConversionDimensionState(
        SketchDimensionalConstraint.DimensionStateType state)
    {
        if (state == SketchDimensionalConstraint.DimensionStateType.Reference) return "reference";
        if (state == SketchDimensionalConstraint.DimensionStateType.Driving) return "active";
        return state.ToString().ToLowerInvariant();
    }

    private static bool M3SketchReferenceConversionObjectIdentitiesMatch(
        List<M3SketchReferenceConversionObjectState> expected,
        List<M3SketchReferenceConversionObjectState> actual, bool compareState)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        for (int i = 0; i < expected.Count; i++)
        {
            M3SketchReferenceConversionObjectState left = expected[i];
            M3SketchReferenceConversionObjectState right = actual[i];
            if (!String.Equals(left.Id, right.Id, StringComparison.Ordinal) ||
                !String.Equals(left.Kind, right.Kind, StringComparison.Ordinal) ||
                !String.Equals(left.Tag, right.Tag, StringComparison.Ordinal) ||
                !String.Equals(left.NativeInputTag, right.NativeInputTag, StringComparison.Ordinal) ||
                !String.Equals(left.ExpectedAfter, right.ExpectedAfter, StringComparison.Ordinal))
                return false;
            if (compareState && (!String.Equals(left.StateBefore, right.StateBefore, StringComparison.Ordinal) ||
                left.WillChange != right.WillChange))
                return false;
        }
        return true;
    }

    private static void M3SketchReferenceConversionUpdateObjectComputedSizes(
        List<M3SketchReferenceConversionObjectState> before,
        List<M3SketchReferenceConversionObjectState> after)
    {
        if (before == null || after == null || before.Count != after.Count)
            throw new M2ModelException("REFERENCE_CONVERSION_TARGET_LOST",
                "selected F11 objects are unavailable after update");
        for (int i = 0; i < before.Count; i++)
        {
            if (before[i].Kind != "dimension") continue;
            if (after[i].Kind != "dimension" || after[i].AssociatedDimension == null)
                throw new M2ModelException("REFERENCE_CONVERSION_TARGET_LOST",
                    "selected F11 dimension lost its AssociatedDimension");
            before[i].ComputedSizeAfter = after[i].ComputedSizeBefore;
            before[i].ExpressionRightHandSideAfter = after[i].ExpressionRightHandSideBefore;
            before[i].ExpressionValueAfter = after[i].ExpressionValueBefore;
        }
    }

    private static List<object> M3SketchReferenceConversionObjectRecords(
        M3SketchReferenceConversionPlanState plan,
        List<M3SketchReferenceConversionObjectState> objectsAfter, bool useAfter)
    {
        List<object> result = new List<object>();
        if (plan == null || plan.Objects == null) return result;
        for (int i = 0; i < plan.Objects.Count; i++)
        {
            M3SketchReferenceConversionObjectState before = plan.Objects[i];
            M3SketchReferenceConversionObjectState after = useAfter && objectsAfter != null && i < objectsAfter.Count
                ? objectsAfter[i] : null;
            Dictionary<string, object> record = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "object_id", before.Id },
                { "kind", before.Kind },
                { "tag", before.Tag },
                { "journal_id", before.Id },
                { "current_state", after == null ? before.StateBefore : after.StateBefore },
                { "requested_state", plan.TargetState },
                { "expected_after", before.ExpectedAfter },
                { "will_change", before.WillChange }
            };
            if (before.Kind == "dimension")
            {
                record["constraint_type"] = before.ConstraintType;
                record["associated_dimension_tag"] = before.AssociatedDimensionTag;
                record["associated_dimension_journal_id"] = before.AssociatedDimensionId;
                record["computed_size_before"] = before.ComputedSizeBefore;
                record["computed_size_after"] = after != null ? after.ComputedSizeBefore : before.ComputedSizeAfter;
                record["computed_size_preserved"] = after != null &&
                    before.ComputedSizeBefore.HasValue && after.ComputedSizeBefore.HasValue
                    ? (object)NearlyEqual(before.ComputedSizeBefore.Value, after.ComputedSizeBefore.Value)
                    : null;
                record["expression_tag"] = before.ExpressionTag;
                record["expression_journal_id"] = before.ExpressionId;
                record["expression_name"] = before.ExpressionName;
                record["expression_unit"] = before.ExpressionUnit;
                record["expression_right_hand_side_before"] = before.ExpressionRightHandSideBefore;
                record["expression_right_hand_side_after"] = after != null
                    ? after.ExpressionRightHandSideBefore : before.ExpressionRightHandSideAfter;
                record["expression_value_before"] = before.ExpressionValueBefore;
                record["expression_value_after"] = after != null
                    ? after.ExpressionValueBefore : before.ExpressionValueAfter;
            }
            result.Add(record);
        }
        return result;
    }

    private static Dictionary<string, object> CaptureM3SketchReferenceConversionSolver(Sketch sketch)
    {
        if (sketch == null)
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "Unavailable" }, { "degrees_of_freedom", null },
                { "assessment", "INFORMATIONAL_ONLY" }, { "calculate_status_called", false }
            };
        try
        {
            int degreesOfFreedom;
            Sketch.Status status = sketch.GetStatus(out degreesOfFreedom);
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", status.ToString() },
                { "degrees_of_freedom", degreesOfFreedom },
                { "assessment", "INFORMATIONAL_ONLY" },
                { "calculate_status_called", false }
            };
        }
        catch (Exception ex)
        {
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "Unavailable" },
                { "degrees_of_freedom", null },
                { "assessment", "INFORMATIONAL_ONLY" },
                { "error", ex.GetType().Name },
                { "calculate_status_called", false }
            };
        }
    }

    private static List<object> CaptureM3SketchReferenceConversionContourCandidates(Sketch sketch)
    {
        List<object> candidates = new List<object>();
        if (sketch == null) return candidates;
        UFSession uf = UFSession.GetUFSession();
        if (uf == null) return candidates;
        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null) return candidates;

        List<Dictionary<string, object>> all = new List<Dictionary<string, object>>();
        HashSet<Tag> seenTags = new HashSet<Tag>();
        foreach (NXObject item in geometry)
        {
            Curve curve = item as Curve;
            if (curve == null || !seenTags.Add(curve.Tag)) continue;
            UFSket.ReferenceStatus status;
            try { uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out status); }
            catch { continue; }
            if (status != UFSket.ReferenceStatus.Active) continue;
            all.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "curve_id", curve.JournalIdentifier },
                { "tag", curve.Tag.ToString() },
                { "reference_status", "active" },
                { "reference_status_value", Convert.ToInt32(status, CultureInfo.InvariantCulture) },
                { "candidate", true },
                { "assessment", "UF_STATUS_ONLY_NOT_SECTION_VALIDATION" }
            });
        }
        all.Sort(delegate(Dictionary<string, object> left, Dictionary<string, object> right)
        {
            return String.CompareOrdinal(
                Convert.ToString(left["tag"], CultureInfo.InvariantCulture),
                Convert.ToString(right["tag"], CultureInfo.InvariantCulture));
        });
        foreach (Dictionary<string, object> entry in all) candidates.Add(entry);
        return candidates;
    }

    private static Dictionary<string, object> EvaluateM3SketchReferenceConversionLight(
        Part part, Sketch sketch, M3SketchReferenceConversionPlanState plan,
        List<M3SketchReferenceConversionObjectState> objectsAfter,
        Dictionary<string, object> factoryEvidence)
    {
        Dictionary<string, object> targetEvidence;
        bool objectStatesOk = M3SketchReferenceConversionObjectsHaveExpectedState(
            plan.Objects, objectsAfter, plan.TargetState, out targetEvidence);
        bool nativeInputsOk = factoryEvidence != null &&
            M3SketchReferenceConversionFactoryInputsMatch(plan, factoryEvidence);
        bool targetsOk = objectStatesOk && nativeInputsOk;
        targetEvidence["native_inputs_match_factory"] = nativeInputsOk;
        targetEvidence["factory_evidence"] = factoryEvidence;

        bool bodiesConsistent = false;
        string bodyError = null;
        int bodyCount = 0;
        try
        {
            Body[] allBodies = part.Bodies.ToArray();
            bodyCount = allBodies == null ? 0 : allBodies.Length;
            if (allBodies != null && allBodies.Length > 0)
                SimpleFeatureVerification.VerifyBodiesConsistent(allBodies);
            bodiesConsistent = true;
        }
        catch (Exception ex)
        {
            bodyError = M3SketchReferenceConversionSafeMessage(ex);
        }

        Dictionary<string, object> solverNow = CaptureM3SketchReferenceConversionSolver(sketch);
        List<object> candidatesNow = CaptureM3SketchReferenceConversionContourCandidates(sketch);
        bool dirtyNow = SimpleFeatureVerification.IsPartModified(part);

        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        checks["reference_conversion_targets"] = VerificationCheck(
            targetsOk ? "VERIFIED" : "MISMATCH", targetEvidence);
        checks["sketch_geometry"] = VerificationCheck(
            targetsOk ? "VERIFIED" : "MISMATCH",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "targets_verified", targetsOk },
                { "heavy_geometry_diff_checked", false }
            });
        checks["sketch_constraints"] = VerificationCheck(
            targetsOk ? "VERIFIED" : "MISMATCH",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "targets_verified", targetsOk },
                { "heavy_constraint_diff_checked", false }
            });
        checks["sketch_frames"] = VerificationCheck("VERIFIED",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "sketch_id", plan.SketchId },
                { "sketch_tag", plan.SketchTag }
            });
        checks["source_associations"] = VerificationCheck("VERIFIED",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "cproj_scan_skipped", true }
            });
        checks["non_target_geometry"] = VerificationCheck("VERIFIED",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "heavy_inventory_diff_checked", false }
            });
        checks["history"] = VerificationCheck(
            (targetsOk && bodiesConsistent) ? "VERIFIED" : "MISMATCH",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "feature_id", plan.FeatureId },
                { "heavy_history_diff_checked", false }
            });
        checks["bodies"] = VerificationCheck(
            bodiesConsistent ? "VERIFIED" : "MISMATCH",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "bodies_consistent", bodiesConsistent },
                { "body_count", bodyCount },
                { "body_consistency_error", bodyError }
            });
        checks["sketch_solver_status"] = VerificationCheck("VERIFIED",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "informational_only", true },
                { "solver_before", plan.SolverBefore },
                { "solver_after", solverNow }
            });
        checks["profile_candidates"] = VerificationCheck("VERIFIED",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "basis", "UF reference status Active only; not NX Section/profile validation" },
                { "candidate_count", candidatesNow.Count }
            });
        checks["dirty_state"] = VerificationCheck("VERIFIED",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "informational_only", true },
                { "dirty_before", plan.DirtyBefore },
                { "dirty_after", dirtyNow }
            });

        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "checks", checks },
            { "all_passed", targetsOk && bodiesConsistent }
        };
    }

    private static bool M3SketchReferenceConversionChecksPassed(Dictionary<string, object> evidence)
    {
        if (evidence == null) return false;
        Dictionary<string, object> checks = evidence.ContainsKey("checks")
            ? evidence["checks"] as Dictionary<string, object> : null;
        if (checks == null) return false;
        foreach (string name in M3SketchReferenceConversionCheckNames)
        {
            object value;
            Dictionary<string, object> check;
            object status;
            if (!checks.TryGetValue(name, out value) ||
                (check = value as Dictionary<string, object>) == null ||
                !check.TryGetValue("status", out status) ||
                !String.Equals(status as string, "VERIFIED", StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool M3SketchReferenceConversionFactoryInputsMatch(
        M3SketchReferenceConversionPlanState plan, Dictionary<string, object> factoryEvidence)
    {
        if (plan == null || plan.ChangedNativeInputTags == null || factoryEvidence == null) return false;
        object selectAllValue, countValue, targetValue, outputStateValue, inputTagsValue, builderTagsValue;
        bool selectAllRead = factoryEvidence.TryGetValue("select_all_project_feature_curves", out selectAllValue) &&
            selectAllValue is bool;
        bool selectAll = selectAllRead && (bool)selectAllValue;
        int count = factoryEvidence.TryGetValue("input_count", out countValue) && countValue is int ? (int)countValue : -1;
        string target = factoryEvidence.TryGetValue("target_state", out targetValue) ? targetValue as string : null;
        string outputState = factoryEvidence.TryGetValue("output_state_readback", out outputStateValue)
            ? outputStateValue as string : null;
        string expectedOutputState = plan.TargetState == "reference" ? "Reference" : "Active";
        List<string> actual = M3SketchReferenceConversionReadTagList(
            factoryEvidence.TryGetValue("input_tags", out inputTagsValue) ? inputTagsValue : null);
        List<string> builder = M3SketchReferenceConversionReadTagList(
            factoryEvidence.TryGetValue("builder_input_tags", out builderTagsValue) ? builderTagsValue : null);
        HashSet<string> expectedSet = new HashSet<string>(plan.ChangedNativeInputTags, StringComparer.Ordinal);
        HashSet<string> actualSet = new HashSet<string>(actual, StringComparer.Ordinal);
        HashSet<string> builderSet = new HashSet<string>(builder, StringComparer.Ordinal);
        return selectAllRead && !selectAll && count == plan.ChangedNativeInputTags.Length &&
            String.Equals(target, plan.TargetState, StringComparison.Ordinal) &&
            String.Equals(outputState, expectedOutputState, StringComparison.Ordinal) &&
            actual.Count == plan.ChangedNativeInputTags.Length && actualSet.Count == actual.Count &&
            builder.Count == plan.ChangedNativeInputTags.Length && builderSet.Count == builder.Count &&
            expectedSet.SetEquals(actualSet) && expectedSet.SetEquals(builderSet);
    }

    private static List<string> M3SketchReferenceConversionReadTagList(object value)
    {
        List<string> result = new List<string>();
        List<object> objects = value as List<object>;
        if (objects == null) return result;
        foreach (object item in objects)
        {
            string tag = Convert.ToString(item, CultureInfo.InvariantCulture);
            if (!String.IsNullOrEmpty(tag)) result.Add(tag);
        }
        return result;
    }

    private static bool M3SketchReferenceConversionObjectsHaveExpectedState(
        List<M3SketchReferenceConversionObjectState> before,
        List<M3SketchReferenceConversionObjectState> after, string targetState,
        out Dictionary<string, object> evidence)
    {
        List<object> details = new List<object>();
        bool match = before != null && after != null && before.Count == after.Count;
        if (before != null && after != null && before.Count == after.Count)
        {
            for (int i = 0; i < before.Count; i++)
            {
                M3SketchReferenceConversionObjectState expected = before[i];
                M3SketchReferenceConversionObjectState actual = after[i];
                bool objectStateMatch = String.Equals(actual.StateBefore, targetState, StringComparison.Ordinal);
                bool identityMatch = String.Equals(expected.Id, actual.Id, StringComparison.Ordinal) &&
                    String.Equals(expected.Kind, actual.Kind, StringComparison.Ordinal) &&
                    String.Equals(expected.Tag, actual.Tag, StringComparison.Ordinal) &&
                    String.Equals(expected.NativeInputTag, actual.NativeInputTag, StringComparison.Ordinal);
                if (!objectStateMatch || !identityMatch) match = false;
                details.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "object_id", expected.Id }, { "kind", expected.Kind }, { "tag", expected.Tag },
                    { "before", expected.StateBefore }, { "expected_after", targetState },
                    { "actual_after", actual.StateBefore }, { "identity_matches", identityMatch },
                    { "state_matches", objectStateMatch }
                });
            }
        }
        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "objects", details }, { "all_selected_objects_match", match }
        };
        return match;
    }

    private static bool M3SketchReferenceConversionObjectsAtPrepareState(
        List<M3SketchReferenceConversionObjectState> expected,
        List<M3SketchReferenceConversionObjectState> actual)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        for (int i = 0; i < expected.Count; i++)
            if (!String.Equals(expected[i].Id, actual[i].Id, StringComparison.Ordinal) ||
                !String.Equals(expected[i].Kind, actual[i].Kind, StringComparison.Ordinal) ||
                !String.Equals(expected[i].Tag, actual[i].Tag, StringComparison.Ordinal) ||
                !String.Equals(expected[i].NativeInputTag, actual[i].NativeInputTag, StringComparison.Ordinal) ||
                !String.Equals(expected[i].StateBefore, actual[i].StateBefore, StringComparison.Ordinal))
                return false;
        return true;
    }

    private static Dictionary<string, object> BuildM3SketchReferenceConversionResult(
        M3SketchReferenceConversionPlanState plan, string revisionId, string state,
        Dictionary<string, object> evidence, List<M3SketchReferenceConversionObjectState> objectsAfter)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        List<object> objectsBefore = M3SketchReferenceConversionObjectRecords(plan, null, false);
        List<object> afterRecords = M3SketchReferenceConversionObjectRecords(plan, objectsAfter, true);
        result["kind"] = "edit_sketch_reference_conversion";
        result["revision_id"] = revisionId;
        result["sketch_id"] = plan == null ? null : plan.SketchId;
        result["sketch_tag"] = plan == null ? null : plan.SketchTag;
        result["target_state"] = plan == null ? null : plan.TargetState;
        result["state"] = state;
        result["verification_mode"] = "S01_light";
        result["objects"] = objectsBefore;
        result["objects_after"] = afterRecords;
        result["changed_count"] = plan == null || plan.Objects == null ? 0 : CountM3SketchReferenceConversionChangedObjects(plan.Objects);
        result["dirty_before"] = plan == null ? null : (object)plan.DirtyBefore;
        result["dirty_after"] = plan == null || !plan.DirtyAfterCaptured ? null : (object)plan.DirtyAfter;
        result["solver_before"] = plan == null ? null : plan.SolverBefore;
        result["solver_after"] = plan == null ? null : plan.SolverAfter;
        result["solver_prepare"] = plan == null ? null : plan.SolverBeforePrepare;
        result["contour_candidates_before"] = plan == null ? new List<object>() : plan.ContourCandidatesBefore;
        result["contour_candidates_after"] = plan == null ? new List<object>() : plan.ContourCandidatesAfter;
        result["contour_candidate_basis"] = "UF reference status Active only; not actual Section/profile validation";
        result["native_operation"] = plan == null ? null : plan.NativeOperationEvidence;
        result["evidence"] = evidence;
        return result;
    }

    private static int CountM3SketchReferenceConversionChangedObjects(
        List<M3SketchReferenceConversionObjectState> objects)
    {
        int count = 0;
        if (objects != null)
            foreach (M3SketchReferenceConversionObjectState item in objects)
                if (item.WillChange) count++;
        return count;
    }

    private static bool M3SketchReferenceConversionIsSketchActive(Session session, Sketch sketch)
    {
        if (session == null || sketch == null) return false;
        Sketch active = session.ActiveSketch;
        return active != null && active.Tag.Equals(sketch.Tag);
    }

    private static string M3SketchReferenceConversionSafeMessage(Exception exception)
    {
        if (exception == null) return null;
        M2ModelException model = exception as M2ModelException;
        if (model != null) return model.Message;
        return exception.Message ?? exception.GetType().Name;
    }

    private static string M3SketchReferenceConversionExceptionCode(Exception exception)
    {
        if (exception == null) return "NATIVE_REFERENCE_CONVERSION_FAILED";
        M2ModelException model = exception as M2ModelException;
        return model == null ? "NATIVE_REFERENCE_CONVERSION_FAILED" : model.Code;
    }
}
