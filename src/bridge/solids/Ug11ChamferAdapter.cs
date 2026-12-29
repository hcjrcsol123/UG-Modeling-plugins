using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

public sealed partial class M2OpenModelAdapter
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    : IM3ChamferOperationAdapter
#endif
{
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    private sealed class Ug11ChamferPlan
    {
        internal State Owner;
        internal M2ModelBinding Binding;
        internal string RevisionId;
        internal bool DirtyBefore;
        internal string CanonicalBefore;
        internal Dictionary<string, double?> VolumesBefore;
        internal HashSet<Tag> ObjectTagsBefore;

        internal M3ChamferRequest ChamferRequest;
        internal Body TargetBody;
        internal string TargetBodyId;
        internal string TargetBodyTag;
        internal string[] EdgeBlendTags;
        internal bool ForcePostCommitVerificationFailureForTesting;

        internal Feature CreatedFeature;
        internal string FeatureId;
        internal Dictionary<string, object> ChamferDefinition;
        internal Dictionary<string, object> ExecutionFailureEvidence;
        internal Dictionary<string, object> RollbackFailureEvidence;

        internal bool AnalysisStateUnknown;
        internal bool Applied;
        internal string AppliedRevision;
        internal string VerifiedAppliedRevision;
        internal string VerifiedRollbackRevision;
        internal string CanonicalAfter;
        internal Dictionary<string, double?> VolumesAfter;
        internal M3ExecutionResult ExecutionResult;
    }

    public M3PlanSnapshot PrepareChamfer(M2ModelBinding binding, M3ChamferRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        if (request == null)
            throw new M2ModelException("INVALID_REQUEST", "invalid chamfer request");
        return Ug11Preparation(binding, delegate
        {
            M3ChamferRequest normalized = Ug11ChamferSupport.NormalizeAndValidateRequest(request);
            Dictionary<string, object> captured;
            State state = Ug11PrepareState(binding, normalized.RevisionId, out captured);

            Body target = Ug11P2ReadSupport.FindBody(state.Part, normalized.TargetBodyId);
            if (target.IsOccurrence || target.OwningPart == null ||
                !target.OwningPart.Tag.Equals(state.Part.Tag) || !target.IsSolidBody)
                throw new M2ModelException("UNSUPPORTED_BODY", "target must be a solid body");
            string targetId = Ug11P2ReadSupport.RequiredJournalId(target, "chamfer target body");
            string targetTag = target.Tag.ToString();

            double second = Ug11ChamferSupport.ComputeSecondOffsetMm(
                normalized.Mode, normalized.DistanceMm, normalized.SecondDistanceMm, normalized.AngleDeg);
            string[] edgeTags;
            Ug11ChamferSupport.ResolveTargetEdges(target, state.Part, normalized.EdgeIds, out edgeTags);

            Dictionary<string, double?> volumesBefore;
            string canonicalBefore = Ug11InventoryRevision.SemanticProjection(captured, out volumesBefore);
            UFSession uf = UFSession.GetUFSession();

            Ug11ChamferPlan plan = new Ug11ChamferPlan
            {
                Owner = state,
                Binding = binding,
                RevisionId = binding.RevisionId,
                DirtyBefore = uf.Part.IsModified(state.Part.Tag),
                CanonicalBefore = canonicalBefore,
                VolumesBefore = volumesBefore,
                ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf),
                ChamferRequest = Ug11ChamferSupport.CloneRequest(normalized),
                TargetBody = target,
                TargetBodyId = targetId,
                TargetBodyTag = targetTag,
                EdgeBlendTags = edgeTags,
                ForcePostCommitVerificationFailureForTesting = false
            };

            Dictionary<string, object> targetSummary = FindChamferBodySummary(
                captured.ContainsKey("bodies") ? captured["bodies"] as List<object> : null, targetId);

            Dictionary<string, object> publicView = new Dictionary<string, object>(StringComparer.Ordinal);
            publicView.Add("kind", "create_chamfer");
            publicView.Add("revision_id", binding.RevisionId);
            publicView.Add("target_body_id", targetId);
            publicView.Add("edge_ids", (string[])normalized.EdgeIds.Clone());
            publicView.Add("mode", normalized.Mode);
            publicView.Add("reference_axis", normalized.ReferenceAxis);
            publicView.Add("distance_mm", normalized.DistanceMm);
            publicView.Add("second_offset_mm", second);
            publicView.Add("angle_deg", normalized.Mode == "distance_angle" ? (object)normalized.AngleDeg : null);
            publicView.Add("verification_mode", "S01_light");
            publicView.Add("target_body_before", targetSummary);

            return new M3PlanSnapshot
            {
                Kind = "create_chamfer",
                RevisionId = binding.RevisionId,
                BodyId = targetId,
                PublicView = publicView,
                AdapterState = plan
            };
        });
    }

    private M3ExecutionResult ExecuteUg11ChamferPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11ChamferPlan plan = prepared == null ? null : prepared.AdapterState as Ug11ChamferPlan;
        if (prepared == null || plan == null || plan.ChamferRequest == null || prepared.Kind != "create_chamfer")
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "INVALID_PLAN",
                ErrorMessage = "chamfer plan does not contain retained UG11 adapter state"
            };

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = ex.Code,
                ErrorMessage = ex.Message
            };
        }
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            binding.IsReadOnly ||
            (binding.ArtifactScope != "saved_independent_copy" && binding.ArtifactScope != "current_work_part"))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_BINDING",
                ErrorMessage = "binding changed"
            };
        string bindingReason = null;
        bool bindingCurrent;
        try { bindingCurrent = IsBindingCurrent(binding, out bindingReason); }
        catch (M2ModelException ex)
        {
            if (IsAnalysisStateUnknownErrorCode(ex.Code))
                return new M3ExecutionResult
                {
                    State = "UNKNOWN",
                    RevisionId = binding.RevisionId,
                    Result = ex.Diagnostics,
                    ErrorCode = ex.Code,
                    ErrorMessage = ex.Message
                };
            throw;
        }
        if (!bindingCurrent)
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_BINDING",
                ErrorMessage = bindingReason ?? "binding changed"
            };

        UFSession uf = UFSession.GetUFSession();
        bool dirtyBeforeExecute;
        try { dirtyBeforeExecute = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex)
        {
            return new M3ExecutionResult
            {
                State = "UNKNOWN",
                RevisionId = binding.RevisionId,
                ErrorCode = "M3_ANALYSIS_STATE_UNKNOWN",
                ErrorMessage = "could not read dirty state before chamfer execution (" + ex.GetType().Name + ")"
            };
        }

        M3ExecutionResult preflightFailure = PreflightChamferBeforeTransaction(
            binding, state, plan, prepared, dirtyBeforeExecute);
        if (preflightFailure != null)
            return preflightFailure;

        plan.VerifiedAppliedRevision = null;
        plan.VerifiedRollbackRevision = null;
        plan.ExecutionFailureEvidence = null;
        plan.RollbackFailureEvidence = null;
        Dictionary<string, object> resultEvidence = null;
        M3ExecutionResult outcome = Ug11WriteTransaction.Execute(
            state.Session,
            plan.RevisionId,
            delegate
            {
                if (state.Session.ActiveSketch != null) return false;
                try
                {
                    plan.DirtyBefore = dirtyBeforeExecute;
                    plan.ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
                }
                catch (Exception ex)
                {
                    plan.AnalysisStateUnknown = true;
                    throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                        "could not establish chamfer transaction baseline (" + ex.GetType().Name + ")");
                }
                return true;
            },
            delegate
            {
                Session.UndoMarkId stepMark = state.Session.SetUndoMark(
                    Session.MarkVisibility.Invisible, "UG11 native chamfer step update");
                Exception executionError = null;
                try
                {
                    resultEvidence = ExecuteChamferCore(binding, state, plan, stepMark);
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
                        string message = "failed to delete chamfer step undo mark (" + deleteEx.GetType().Name + ")";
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
                    return VerifyImmediateAppliedChamfer(binding, state, plan, resultEvidence);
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
                return VerifyChamferRollbackRestored(binding, state, plan);
            },
            delegate
            {
                if (!String.IsNullOrEmpty(plan.VerifiedRollbackRevision))
                    return plan.VerifiedRollbackRevision;
                if (!String.IsNullOrEmpty(plan.VerifiedAppliedRevision))
                    return plan.VerifiedAppliedRevision;
                return null;
            });

        object rawModelCode = null;
        bool modelCodeUnknown = outcome.Result != null &&
            outcome.Result.TryGetValue("model_error_code", out rawModelCode) &&
            String.Equals(Convert.ToString(rawModelCode, CultureInfo.InvariantCulture),
                "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal);

        if (plan.AnalysisStateUnknown || modelCodeUnknown ||
            String.Equals(outcome.ErrorCode, "UNDO_CLEANUP_UNKNOWN", StringComparison.Ordinal))
        {
            outcome.State = "UNKNOWN";
            outcome.ErrorCode = "M3_ANALYSIS_STATE_UNKNOWN";
            AttachChamferFailureDiagnostics(outcome, plan, rawModelCode);
        }
        else if (String.Equals(outcome.State, "UNKNOWN", StringComparison.Ordinal))
        {
            if (String.Equals(outcome.ErrorCode, "OPERATION_OUTCOME_UNKNOWN", StringComparison.Ordinal))
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
            AttachChamferFailureDiagnostics(outcome, plan, rawModelCode);
        }
        else if (String.Equals(outcome.State, "ROLLED_BACK", StringComparison.Ordinal))
        {
            if (outcome.Result == null)
                outcome.Result = new Dictionary<string, object>(StringComparer.Ordinal);
            AttachChamferFailureDiagnostics(outcome, plan, rawModelCode);

            try
            {
                Dictionary<string, object> revAdvance = AdvanceVerifiedUg11ChamferRollbackRevision(binding, state, plan);
                outcome.Result["rollback_revision_advance"] = revAdvance;
                outcome.RevisionId = binding.RevisionId;
                outcome.ErrorCode = "M3_OPERATION_ROLLED_BACK";
            }
            catch (Exception ex)
            {
                outcome.Result["rollback_revision_advance_error"] = ex.GetType().Name;
                outcome.State = "UNKNOWN";
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
                outcome.ErrorMessage = "NX model restoration was verified, but the chamfer rollback revision could not be advanced safely";
            }
        }
        else if (String.Equals(outcome.State, "APPLIED", StringComparison.Ordinal))
        {
            plan.Applied = true;
            plan.AppliedRevision = outcome.RevisionId;
            if (outcome.Result != null)
                outcome.Result["revision_id"] = outcome.RevisionId;
            plan.ExecutionResult = outcome;
            SimpleFeatureVerification.RefreshViews(state.Part);
        }
        return outcome;
    }

    private M3ExecutionResult PreflightChamferBeforeTransaction(
        M2ModelBinding binding,
        State state,
        Ug11ChamferPlan plan,
        M3PlanSnapshot prepared,
        bool dirtyBefore)
    {
        UFSession uf = UFSession.GetUFSession();
        M3ExecutionResult result = null;
        bool unknownResult = false;
        try
        {
            result = PreflightChamferBeforeTransactionCore(binding, state, plan, prepared);
            unknownResult = result != null && String.Equals(result.State, "UNKNOWN", StringComparison.Ordinal);
        }
        catch (M2ModelException ex)
        {
            if (IsAnalysisStateUnknownErrorCode(ex.Code))
            {
                unknownResult = true;
                result = new M3ExecutionResult
                {
                    State = "UNKNOWN",
                    RevisionId = binding.RevisionId,
                    Result = ex.Diagnostics,
                    ErrorCode = ex.Code,
                    ErrorMessage = ex.Message
                };
            }
            else if (String.Equals(ex.Code, "BODY_NOT_FOUND", StringComparison.Ordinal) ||
                String.Equals(ex.Code, "AMBIGUOUS_BODY", StringComparison.Ordinal))
                result = new M3ExecutionResult
                {
                    State = "UNCHANGED",
                    RevisionId = binding.RevisionId,
                    ErrorCode = "STALE_GEOMETRY",
                    ErrorMessage = ex.Message
                };
            else
                result = new M3ExecutionResult
                {
                    State = "UNCHANGED",
                    RevisionId = binding.RevisionId,
                    ErrorCode = ex.Code,
                    ErrorMessage = ex.Message
                };
        }
        catch (Exception ex)
        {
            if (IsAnalysisStateUnknownException(ex))
            {
                unknownResult = true;
                result = new M3ExecutionResult
                {
                    State = "UNKNOWN",
                    RevisionId = binding.RevisionId,
                    ErrorCode = "M3_ANALYSIS_STATE_UNKNOWN",
                    ErrorMessage = "chamfer preflight analysis could not prove a clean read-only state (" + ex.GetType().Name + ")"
                };
            }
            else
                result = new M3ExecutionResult
                {
                    State = "UNCHANGED",
                    RevisionId = binding.RevisionId,
                    ErrorCode = "MODEL_READ_FAILED",
                    ErrorMessage = "could not refresh model state before chamfer execution (" + ex.GetType().Name + ")"
                };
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
                        ErrorMessage = "chamfer preflight read changed or could not confirm Work Part dirty state"
                    };
                }
            }
        }
        return result;
    }

    private M3ExecutionResult PreflightChamferBeforeTransactionCore(
        M2ModelBinding binding,
        State state,
        Ug11ChamferPlan plan,
        M3PlanSnapshot prepared)
    {
        if (plan.Applied || !String.Equals(plan.RevisionId, prepared.RevisionId, StringComparison.Ordinal))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "chamfer plan has already been applied or belongs to another revision"
            };
        if (state.Session.ActiveSketch != null)
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "NX_BUSY",
                ErrorMessage = "end the active Sketch"
            };
        Ug11WriteScope.Validate(state.Session, state.Part);
        Dictionary<string, object> current = Capture(binding, state);
        if (!String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "model revision changed after chamfer plan preparation"
            };
        Dictionary<string, double?> currentVolumes;
        string currentCanonical = Ug11InventoryRevision.SemanticProjection(current, out currentVolumes);
        if (!String.Equals(currentCanonical, plan.CanonicalBefore, StringComparison.Ordinal) ||
            !Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, currentVolumes))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "chamfer inputs or model state changed"
            };

        Body currentTarget = Ug11P2ReadSupport.FindBody(state.Part, plan.TargetBodyId);
        if (!currentTarget.Tag.Equals(plan.TargetBody.Tag) || !currentTarget.IsSolidBody)
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "target Body changed after chamfer preparation"
            };

        return null;
    }

    private Dictionary<string, object> ExecuteChamferCore(
        M2ModelBinding binding,
        State state,
        Ug11ChamferPlan plan,
        Session.UndoMarkId mark)
    {
        if (state.Session.ActiveSketch != null)
            throw new M2ModelException("NX_BUSY", "end the active Sketch");

        Body targetBody = Ug11P2ReadSupport.FindBody(state.Part, plan.TargetBodyId);
        if (!targetBody.Tag.Equals(plan.TargetBody.Tag) || !targetBody.IsSolidBody)
            throw new M2ModelException("STALE_GEOMETRY", "target Body changed after chamfer preparation");

        Edge[] liveEdges = Ug11ChamferSupport.ResolveTargetEdgesByTag(targetBody, plan.EdgeBlendTags);

        Feature feature = Ug11ChamferFactory.Create(state.Part, liveEdges, plan.ChamferRequest, false);
        NxFeatureNameHelper.Apply(feature, plan.ChamferRequest.FeatureName);
        plan.CreatedFeature = feature;
        plan.FeatureId = Ug11P2ReadSupport.RequiredJournalId(feature, "chamfer feature");

        int updateErrors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
        if (updateErrors != 0)
            throw new M2ModelException("M3_UPDATE_FAILED", "chamfer update failed");
        if (!Ug11P2ReadSupport.FeaturePresent(state.Part, plan.FeatureId))
            throw new M2ModelException("M3_FEATURE_NOT_CREATED", "native Chamfer feature was not present after NX update");

        Body[] featureBodies = SimpleFeatureVerification.GetFeatureBodies(feature);
        if (featureBodies == null || featureBodies.Length == 0)
            throw new M2ModelException("M3_BODY_READ_FAILED", "NX Chamfer feature returned no result body");
        SimpleFeatureVerification.VerifyBodiesConsistent(featureBodies);
        for (int i = 0; i < featureBodies.Length; i++)
        {
            if (featureBodies[i] == null || !featureBodies[i].IsSolidBody)
                throw new M2ModelException("F17_POSTCONDITION_FAILED", "chamfer output body is not solid");
        }
        SimpleFeatureVerification.VerifyBodiesConsistent(new Body[] { targetBody });

        Dictionary<string, object> definition = Ug11ChamferFactory.Read(
            state.Part, feature, "M3_ANALYSIS_STATE_UNKNOWN");
        if (!Ug11ChamferSupport.ChamferDefinitionMatches(plan.ChamferRequest, plan.EdgeBlendTags, false, definition))
        {
            plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "chamfer_definition", definition }
            };
            throw new M2ModelException("F17_DEFINITION_MISMATCH", "native chamfer selection or parameters differ");
        }

        if (plan.ForcePostCommitVerificationFailureForTesting)
            throw new M2ModelException("F17_FORCED_POST_COMMIT_FAILURE",
                "test-only failure after chamfer verification");

        plan.ChamferDefinition = definition;

        Dictionary<string, object> effectEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", "VERIFIED" },
            { "mode", "S01_light" },
            { "target_body_id", plan.TargetBodyId },
            { "feature_body_count", featureBodies.Length },
            { "bodies_consistent", true }
        };
        Dictionary<string, object> preservationEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", "VERIFIED" },
            { "mode", "S01_light" },
            { "legacy_baseline_diff_skipped", true }
        };

        Dictionary<string, object> result = BuildChamferResult(
            binding, plan, definition, featureBodies, null, true);
        result["body_effect"] = effectEvidence;
        result["model_preservation"] = preservationEvidence;
        result["update_error_count"] = updateErrors;
        return result;
    }

    private bool VerifyImmediateAppliedChamfer(
        M2ModelBinding binding,
        State state,
        Ug11ChamferPlan plan,
        Dictionary<string, object> evidence)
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

        M3VerificationResult immediateVerify = VerifyChamferPlanCore(
            binding, state, plan, captured, true);
        if (!immediateVerify.Verified)
        {
            plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "immediate_verification_checks", immediateVerify.Checks }
            };
            return false;
        }
        if (String.IsNullOrEmpty(binding.RevisionId))
            return false;
        plan.VerifiedAppliedRevision = binding.RevisionId;
        return true;
    }

    private static void AttachChamferFailureDiagnostics(
        M3ExecutionResult outcome,
        Ug11ChamferPlan plan,
        object rawModelCode)
    {
        if (outcome == null || plan == null) return;
        Dictionary<string, object> rollbackDiag = plan.RollbackFailureEvidence;
        if (rollbackDiag == null && outcome.Result != null)
        {
            object rawRecoveryError;
            if (outcome.Result.TryGetValue("recovery_error", out rawRecoveryError) && rawRecoveryError != null)
            {
                string recoveryText = Convert.ToString(rawRecoveryError, CultureInfo.InvariantCulture);
                if (!String.IsNullOrEmpty(recoveryText))
                {
                    rollbackDiag = new Dictionary<string, object>(StringComparer.Ordinal);
                    rollbackDiag["verified"] = false;
                    rollbackDiag["executed"] = false;
                    rollbackDiag["failed_check"] = "undo_to_mark";
                    rollbackDiag["recovery_error"] = recoveryText;
                }
            }
        }
        if (plan.ExecutionFailureEvidence != null || rollbackDiag != null)
        {
            if (outcome.Result == null)
                outcome.Result = new Dictionary<string, object>(StringComparer.Ordinal);
            Dictionary<string, object> opDiag = plan.ExecutionFailureEvidence != null
                ? new Dictionary<string, object>(plan.ExecutionFailureEvidence, StringComparer.Ordinal)
                : new Dictionary<string, object>(StringComparer.Ordinal);
            if (rollbackDiag != null)
                opDiag["rollback_verification"] = rollbackDiag;
            outcome.Result["operation_diagnostics"] = opDiag;
            if (rollbackDiag != null)
                outcome.Result["rollback_diagnostics"] = rollbackDiag;
        }
        if (outcome.Result == null) return;
        object rawNxCode = null;
        object rawExType = null;
        string exceptionCode = rawModelCode as string;
        if (String.IsNullOrEmpty(exceptionCode) && outcome.Result.TryGetValue("nx_error_code", out rawNxCode))
            exceptionCode = rawNxCode as string;
        if (String.IsNullOrEmpty(exceptionCode) && outcome.Result.TryGetValue("exception_type", out rawExType))
            exceptionCode = rawExType as string;
        if (!String.IsNullOrEmpty(exceptionCode))
            outcome.Result["operation_exception_code"] = exceptionCode;
    }

    private bool VerifyChamferRollbackRestored(M2ModelBinding binding, State state, Ug11ChamferPlan plan)
    {
        plan.VerifiedAppliedRevision = null;
        plan.VerifiedRollbackRevision = null;
        plan.RollbackFailureEvidence = null;
        Dictionary<string, object> diag = new Dictionary<string, object>(StringComparer.Ordinal);
        diag["executed"] = true;
        diag["verified"] = false;
        if (plan.AnalysisStateUnknown)
        {
            diag["failed_check"] = "analysis_state_unknown";
            plan.RollbackFailureEvidence = diag;
            return false;
        }
        try
        {
            if (state.Session.ActiveSketch != null)
            {
                try { state.Session.ActiveSketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly); }
                catch (Exception ex)
                {
                    diag["failed_check"] = "active_sketch_deactivated";
                    diag["exception_type"] = ex.GetType().Name;
                    plan.RollbackFailureEvidence = diag;
                    return false;
                }
            }
            if (state.Session.ActiveSketch != null)
            {
                diag["failed_check"] = "active_sketch_inactive";
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            UFSession uf = UFSession.GetUFSession();
            bool dirtyNow = uf.Part.IsModified(state.Part.Tag);
            bool dirtyRestored = dirtyNow == plan.DirtyBefore;
            diag["dirty_restored"] = dirtyRestored;
            if (!dirtyRestored)
            {
                diag["failed_check"] = "dirty_restored";
                diag["dirty_before"] = plan.DirtyBefore;
                diag["dirty_after"] = dirtyNow;
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            HashSet<Tag> tagsNow = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
            bool tagsRestored = Ug11P2ReadSupport.SameTagSets(plan.ObjectTagsBefore, tagsNow);
            diag["tags_restored"] = tagsRestored;
            if (!tagsRestored)
            {
                diag["failed_check"] = "tags_restored";
                diag["tag_count_before"] = plan.ObjectTagsBefore == null ? 0 : plan.ObjectTagsBefore.Count;
                diag["tag_count_after"] = tagsNow == null ? 0 : tagsNow.Count;
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            Dictionary<string, object> current = Capture(binding, state);
            Dictionary<string, double?> currentVolumes;
            string currentCanonical = Ug11InventoryRevision.SemanticProjection(current, out currentVolumes);
            bool canonicalExact = String.Equals(currentCanonical, plan.CanonicalBefore, StringComparison.Ordinal);
            bool volumesRestored = Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, currentVolumes);
            bool canonicalRestored = canonicalExact && volumesRestored;
            diag["canonical_restored"] = canonicalRestored;
            if (!canonicalRestored)
            {
                diag["failed_check"] = "canonical_restored";
                diag["canonical_text_restored"] = canonicalExact;
                diag["inventory_volumes_restored"] = volumesRestored;
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            bool dirtyPostRead = uf.Part.IsModified(state.Part.Tag);
            bool dirtyRestoredPostRead = dirtyPostRead == plan.DirtyBefore;
            diag["dirty_restored_post_read"] = dirtyRestoredPostRead;
            if (!dirtyRestoredPostRead)
            {
                diag["dirty_restored"] = false;
                diag["failed_check"] = "dirty_restored_post_read";
                diag["dirty_before"] = plan.DirtyBefore;
                diag["dirty_after"] = dirtyPostRead;
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            HashSet<Tag> tagsPostRead = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
            bool tagsRestoredPostRead = Ug11P2ReadSupport.SameTagSets(plan.ObjectTagsBefore, tagsPostRead);
            diag["tags_restored_post_read"] = tagsRestoredPostRead;
            if (!tagsRestoredPostRead)
            {
                diag["tags_restored"] = false;
                diag["failed_check"] = "tags_restored_post_read";
                diag["tag_count_before"] = plan.ObjectTagsBefore == null ? 0 : plan.ObjectTagsBefore.Count;
                diag["tag_count_after"] = tagsPostRead == null ? 0 : tagsPostRead.Count;
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            bool bindingSynced = state.Canonical != null &&
                String.Equals(state.Canonical, binding.CanonicalSnapshot, StringComparison.Ordinal) &&
                !String.IsNullOrEmpty(binding.RevisionId) &&
                String.Equals(state.Revision.ToString(CultureInfo.InvariantCulture), binding.RevisionId, StringComparison.Ordinal);
            diag["binding_synchronized"] = bindingSynced;
            if (!bindingSynced)
            {
                diag["failed_check"] = "binding_synchronized";
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            diag["verified"] = true;
            plan.RollbackFailureEvidence = diag;
            plan.VerifiedRollbackRevision = binding.RevisionId;
            return true;
        }
        catch (Exception ex)
        {
            if (IsAnalysisStateUnknownException(ex))
                plan.AnalysisStateUnknown = true;
            diag["failed_check"] = "exception";
            diag["exception_type"] = ex.GetType().Name;
            M2ModelException modelEx = ex as M2ModelException;
            if (modelEx != null)
            {
                diag["model_error_code"] = modelEx.Code;
                if (modelEx.Diagnostics != null)
                    diag["model_diagnostics"] = modelEx.Diagnostics;
            }
            plan.RollbackFailureEvidence = diag;
            return false;
        }
    }

    private static Dictionary<string, object> AdvanceVerifiedUg11ChamferRollbackRevision(
        M2ModelBinding binding, State state, Ug11ChamferPlan plan)
    {
        if (binding == null || state == null || plan == null)
            throw new InvalidOperationException("verified chamfer rollback revision inputs are unavailable");
        int preparedRevision;
        int bindingRevision;
        if (!Int32.TryParse(plan.RevisionId, NumberStyles.None, CultureInfo.InvariantCulture, out preparedRevision) ||
            preparedRevision < 0)
            throw new InvalidOperationException("prepared chamfer revision is not a non-negative integer");
        if (!Int32.TryParse(binding.RevisionId, NumberStyles.None, CultureInfo.InvariantCulture, out bindingRevision) ||
            bindingRevision < 0 || state.Revision < 0 || state.Revision != bindingRevision)
            throw new InvalidOperationException("binding and model revision counters do not agree after restored snapshot capture");
        if (state.Canonical == null || !String.Equals(state.Canonical, binding.CanonicalSnapshot, StringComparison.Ordinal))
            throw new InvalidOperationException("restored semantic snapshot is not synchronized with the binding");

        int revisionBeforeAdvance = state.Revision;
        if (revisionBeforeAdvance <= preparedRevision)
        {
            if (preparedRevision == Int32.MaxValue)
                throw new InvalidOperationException("prepared revision counter cannot be advanced without overflow");
            state.Revision = preparedRevision + 1;
        }
        binding.RevisionId = state.Revision.ToString(CultureInfo.InvariantCulture);

        Dictionary<string, object> evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence.Add("prepared_revision_id", plan.RevisionId);
        evidence.Add("revision_counter_before_advance", revisionBeforeAdvance);
        evidence.Add("binding_revision_before_advance", bindingRevision.ToString(CultureInfo.InvariantCulture));
        evidence.Add("revision_id_after_rollback", binding.RevisionId);
        evidence.Add("revision_advanced_past_prepared", state.Revision > preparedRevision);
        evidence.Add("snapshot_state_synchronized", true);
        evidence.Add("rule", "A verified chamfer rollback invalidates all plans prepared at or before its transaction revision.");
        return evidence;
    }

    private M3VerificationResult VerifyUg11ChamferPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11ChamferPlan plan = prepared == null ? null : prepared.AdapterState as Ug11ChamferPlan;
        if (prepared == null || plan == null || plan.ChamferRequest == null || prepared.Kind != "create_chamfer" ||
            !plan.Applied || plan.ExecutionResult == null || plan.ExecutionResult.State != "APPLIED")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_VERIFICATION_FAILED",
                "fresh verification requires an applied chamfer", "create_chamfer");

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, ex.Code, ex.Message, "create_chamfer");
        }
        string reason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            !IsBindingCurrent(binding, out reason))
            return Ug11VerifyFailure(binding.RevisionId, "STALE_BINDING", reason ?? "binding changed", "create_chamfer");

        UFSession uf = UFSession.GetUFSession();
        bool dirtyBeforeVerify;
        try { dirtyBeforeVerify = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex)
        {
            throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                "could not read part modified state before chamfer verification (" + ex.GetType().Name + ")");
        }

        bool unknownAlreadyThrown = false;
        try
        {
            if (state.Session.ActiveSketch != null)
                return Ug11VerifyFailure(binding.RevisionId, "UG11_VERIFICATION_FAILED",
                    "a sketch is currently active", "create_chamfer");

            Ug11WriteScope.Validate(state.Session, state.Part);
            Dictionary<string, object> captured = Capture(binding, state);
            Dictionary<string, double?> volumesNow;
            string canonicalNow = Ug11InventoryRevision.SemanticProjection(captured, out volumesNow);
            bool snapshotMatches = String.Equals(binding.RevisionId, plan.AppliedRevision, StringComparison.Ordinal) &&
                String.Equals(canonicalNow, plan.CanonicalAfter, StringComparison.Ordinal) &&
                Ug11InventoryRevision.VolumesEqual(plan.VolumesAfter, volumesNow);

            return VerifyChamferPlanCore(binding, state, plan, captured, snapshotMatches);
        }
        catch (Ug11ChamferBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("chamfer verification readback cleanup failed", ex);
        }
        catch (M2ModelException ex)
        {
            if (IsAnalysisStateUnknownErrorCode(ex.Code))
            {
                unknownAlreadyThrown = true;
                throw;
            }
            return Ug11VerifyFailure(binding.RevisionId, "PART_VERIFICATION_FAILED",
                ex.Code + ": " + ex.Message, "create_chamfer");
        }
        catch (Exception ex)
        {
            if (IsAnalysisStateUnknownException(ex))
            {
                unknownAlreadyThrown = true;
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("chamfer verification cleanup failed", ex);
            }
            return Ug11VerifyFailure(binding.RevisionId, "PART_VERIFICATION_FAILED",
                ex.GetType().Name + ": " + ex.Message, "create_chamfer");
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool dirtyAfterVerify;
                try { dirtyAfterVerify = uf.Part.IsModified(state.Part.Tag); }
                catch (Exception ex)
                {
                    throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                        "could not read part modified state after chamfer verification (" + ex.GetType().Name + ")");
                }
                if (dirtyAfterVerify != dirtyBeforeVerify)
                    throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                        "chamfer verification unexpectedly modified part dirty state");
            }
        }
    }

    private M3VerificationResult VerifyChamferPlanCore(
        M2ModelBinding binding,
        State state,
        Ug11ChamferPlan plan,
        Dictionary<string, object> captured,
        bool snapshotMatches)
    {
        Feature chamferFeature = null;
        try { chamferFeature = Ug11P2ReadSupport.FindFeature(state.Part, plan.FeatureId); }
        catch (Exception ex)
        {
            if (IsAnalysisStateUnknownException(ex)) throw;
            chamferFeature = null;
        }

        Dictionary<string, object> definition = null;
        if (chamferFeature != null)
        {
            try
            {
                definition = Ug11ChamferFactory.Read(state.Part, chamferFeature, "M3_ANALYSIS_STATE_UNKNOWN");
            }
            catch (Exception ex)
            {
                if (IsAnalysisStateUnknownException(ex)) throw;
                definition = null;
            }
        }

        Body[] featureBodies = chamferFeature != null
            ? (SimpleFeatureVerification.GetFeatureBodies(chamferFeature) ?? new Body[0])
            : new Body[0];
        bool bodiesConsistent = false;
        string bodyConsistencyError = null;
        if (featureBodies.Length == 0)
        {
            bodyConsistencyError = chamferFeature == null
                ? "chamfer feature could not be found in the live Work Part"
                : "chamfer feature returned no output bodies";
        }
        else
        {
            try
            {
                SimpleFeatureVerification.VerifyBodiesConsistent(featureBodies);
                for (int i = 0; i < featureBodies.Length; i++)
                {
                    if (featureBodies[i] == null || !featureBodies[i].IsSolidBody)
                    {
                        bodyConsistencyError = "chamfer output body is not solid";
                        break;
                    }
                }
                if (bodyConsistencyError == null)
                    bodiesConsistent = true;
            }
            catch (M2ModelException ex)
            {
                bodyConsistencyError = ex.Message;
            }
        }
        bool hasOutputs = featureBodies.Length > 0;
        bool featurePresent = chamferFeature != null && Ug11P2ReadSupport.FeaturePresent(state.Part, plan.FeatureId);
        bool definitionOk = definition != null &&
            Ug11ChamferSupport.ChamferDefinitionMatches(
                plan.ChamferRequest, plan.EdgeBlendTags, false, definition) &&
            Ug11ChamferSupport.RawChamferDefinitionsEqual(plan.ChamferDefinition, definition);

        bool modelPreservationOk = snapshotMatches && featurePresent && bodiesConsistent;
        bool effectOk = bodiesConsistent && hasOutputs;
        bool geometryOk = bodiesConsistent && hasOutputs && definitionOk;
        bool bodiesOk = bodiesConsistent && hasOutputs;
        bool historyOk = snapshotMatches && featurePresent && definitionOk;
        bool supportOk = true;

        List<object> capturedBodies = captured != null && captured.ContainsKey("bodies")
            ? captured["bodies"] as List<object> : null;
        List<object> bodyRecords = bodiesConsistent
            ? BuildChamferBodyRecords(featureBodies, capturedBodies)
            : new List<object>();

        Dictionary<string, object> definitionEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (definition != null)
        {
            foreach (KeyValuePair<string, object> entry in definition)
                definitionEvidence[entry.Key] = entry.Value;
        }
        definitionEvidence["mode"] = "S01_light";
        definitionEvidence["definition_matches_request"] = definitionOk;

        Dictionary<string, object> preservationEv = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "snapshot_matches_execute", snapshotMatches },
            { "feature_present", featurePresent },
            { "bodies_consistent", bodiesConsistent },
            { "legacy_baseline_diff_skipped", true }
        };

        Dictionary<string, object> effectEv = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "target_body_id", plan.TargetBodyId },
            { "feature_body_count", featureBodies.Length },
            { "bodies_consistent", bodiesConsistent }
        };
        if (bodyConsistencyError != null)
            effectEv["body_consistency_error"] = bodyConsistencyError;

        Dictionary<string, object> geometryEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "bodies_consistent", bodiesConsistent },
            { "definition_ok", definitionOk },
            { "analytic_coverage_skipped", true }
        };

        Dictionary<string, object> bodyEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "bodies_consistent", bodiesConsistent },
            { "feature_body_count", featureBodies.Length },
            { "affected_bodies", bodyRecords }
        };
        if (bodyConsistencyError != null)
            bodyEvidence["body_consistency_error"] = bodyConsistencyError;

        Dictionary<string, object> historyEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "expected_feature_id", plan.FeatureId },
            { "feature_present", featurePresent },
            { "snapshot_matches_execute", snapshotMatches },
            { "revision_id", binding == null ? null : binding.RevisionId }
        };

        Dictionary<string, object> supportEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "legacy_m4_validation_skipped", true },
            { "associations", new List<object>() }
        };

        // Exact 7 check keys expected by BridgeServer.M3VerificationChecksPassed for "create_chamfer".
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        checks.Add("chamfer_definition", MakeCheck(definitionOk, definitionEvidence));
        checks.Add("model_preservation", MakeCheck(modelPreservationOk, preservationEv));
        checks.Add("body_effect", MakeCheck(effectOk, effectEv));
        checks.Add("geometry", MakeCheck(geometryOk, geometryEvidence));
        checks.Add("bodies", MakeCheck(bodiesOk, bodyEvidence));
        checks.Add("history", MakeCheck(historyOk, historyEvidence));
        checks.Add("support_associations", MakeCheck(supportOk, supportEvidence));

        bool verified = definitionOk && modelPreservationOk && effectOk &&
            geometryOk && bodiesOk && historyOk && supportOk;
        Dictionary<string, object> result = BuildChamferResult(
            binding, plan, definition, bodiesConsistent ? featureBodies : new Body[0], capturedBodies, bodiesConsistent);
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Fresh chamfer definition, feature presence, or body consistency differs."
        };
    }

    private static Dictionary<string, object> FindChamferBodySummary(List<object> bodies, string bodyId)
    {
        if (bodies == null || String.IsNullOrEmpty(bodyId)) return null;
        for (int i = 0; i < bodies.Count; i++)
        {
            Dictionary<string, object> row = bodies[i] as Dictionary<string, object>;
            if (row == null) continue;
            string rowId = row.ContainsKey("journal_id") ? row["journal_id"] as string : null;
            if (!String.Equals(rowId, bodyId, StringComparison.Ordinal)) continue;
            Dictionary<string, object> summary = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string key in new string[] { "journal_id", "tag", "is_solid", "volume_mm3", "bbox_mm", "measurement_status" })
            {
                object value;
                if (row.TryGetValue(key, out value))
                    summary[key] = value;
            }
            return summary;
        }
        return null;
    }

    private static List<object> BuildChamferBodyRecords(Body[] featureBodies, List<object> capturedBodies)
    {
        List<object> records = new List<object>();
        if (featureBodies == null) return records;
        for (int i = 0; i < featureBodies.Length; i++)
        {
            Body body = featureBodies[i];
            if (body == null) continue;
            string bodyId = Ug11P2ReadSupport.RequiredJournalId(body, "chamfer affected body");
            Dictionary<string, object> summary = FindChamferBodySummary(capturedBodies, bodyId);
            if (summary == null)
            {
                summary = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "journal_id", bodyId },
                    { "tag", body.Tag.ToString() },
                    { "is_solid", body.IsSolidBody },
                    { "measurement_status", "CONSISTENT" }
                };
            }
            records.Add(summary);
        }
        return records;
    }

    private static Dictionary<string, object> BuildChamferResult(
        M2ModelBinding binding,
        Ug11ChamferPlan plan,
        Dictionary<string, object> definition,
        Body[] featureBodies,
        List<object> capturedBodies,
        bool bodiesConsistent)
    {
        List<string> ids = new List<string>();
        if (featureBodies != null)
        {
            for (int i = 0; i < featureBodies.Length; i++)
            {
                Body body = featureBodies[i];
                if (body == null) continue;
                ids.Add(Ug11P2ReadSupport.RequiredJournalId(body, "chamfer affected body"));
            }
        }
        ids.Sort(StringComparer.Ordinal);
        List<object> bodyRecords = bodiesConsistent
            ? BuildChamferBodyRecords(featureBodies, capturedBodies)
            : new List<object>();
        double secondOffset = Ug11ChamferSupport.ComputeSecondOffsetMm(
            plan.ChamferRequest.Mode,
            plan.ChamferRequest.DistanceMm,
            plan.ChamferRequest.SecondDistanceMm,
            plan.ChamferRequest.AngleDeg);
        Dictionary<string, object> resultGeometry = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "verification_mode", "S01_light" },
            { "bodies_consistent", bodiesConsistent },
            { "body_ids", Ug11P2ReadSupport.ObjectStrings(ids) },
            { "body_count", bodyRecords.Count }
        };
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "kind", "create_chamfer" },
            { "feature_id", plan.FeatureId },
            { "body_id", ids.Count == 1 ? ids[0] : null },
            { "body_ids", Ug11P2ReadSupport.ObjectStrings(ids) },
            { "bodies", bodyRecords },
            { "target_body_id", plan.TargetBodyId },
            { "edge_ids", (string[])plan.ChamferRequest.EdgeIds.Clone() },
            { "mode", plan.ChamferRequest.Mode },
            { "reference_axis", plan.ChamferRequest.ReferenceAxis },
            { "distance_mm", plan.ChamferRequest.DistanceMm },
            { "second_offset_mm", secondOffset },
            { "angle_deg", plan.ChamferRequest.Mode == "distance_angle" ? (object)plan.ChamferRequest.AngleDeg : null },
            { "verification_mode", "S01_light" },
            { "bodies_consistent", bodiesConsistent },
            { "direction_corrected", false },
            { "correction_count", 0 },
            { "native_definition", definition },
            { "result_geometry", resultGeometry },
            { "revision_id", binding == null ? null : binding.RevisionId }
        };
    }
#endif
}
