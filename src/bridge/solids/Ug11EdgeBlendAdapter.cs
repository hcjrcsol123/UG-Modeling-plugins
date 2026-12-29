using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

public sealed partial class M2OpenModelAdapter
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    : IM3EdgeBlendOperationAdapter
#endif
{
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    private sealed class Ug11EdgeBlendPlan
    {
        internal State Owner;
        internal M2ModelBinding Binding;
        internal string RevisionId;
        internal bool DirtyBefore;
        internal string CanonicalBefore;
        internal Dictionary<string, double?> VolumesBefore;
        internal HashSet<Tag> ObjectTagsBefore;

        internal M3EdgeBlendRequest EdgeBlendRequest;
        internal Body TargetBody;
        internal string TargetBodyId;
        internal string TargetBodyTag;
        internal string[] EdgeBlendTags;

        internal string FeatureId;
        internal Tag CreatedFeatureTag;
        internal Dictionary<string, object> ExecutionFailureEvidence;
        internal Dictionary<string, object> RollbackFailureEvidence;

        internal bool AnalysisStateUnknown;
        internal bool Applied;
        internal string VerifiedAppliedRevision;
        internal string VerifiedRollbackRevision;
        internal M3ExecutionResult ExecutionResult;
    }

    public M3PlanSnapshot PrepareEdgeBlend(M2ModelBinding binding, M3EdgeBlendRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        if (request == null)
            throw new M2ModelException("INVALID_REQUEST", "invalid edge blend request");
        return Ug11Preparation(binding, delegate
        {
            M3EdgeBlendRequest normalized = Ug11EdgeBlendSupport.NormalizeAndValidateRequest(request);
            Dictionary<string, object> captured;
            State state = Ug11PrepareState(binding, normalized.RevisionId, out captured);

            Body target = Ug11P2ReadSupport.FindBody(state.Part, normalized.TargetBodyId);
            if (target == null || target.IsOccurrence || target.OwningPart == null ||
                !target.OwningPart.Tag.Equals(state.Part.Tag) || !target.IsSolidBody)
                throw new M2ModelException("UNSUPPORTED_BODY", "target must be a solid body");
            string targetId = Ug11P2ReadSupport.RequiredJournalId(target, "edge blend target body");
            string targetTag = target.Tag.ToString();

            string[] edgeTags;
            Ug11EdgeBlendSupport.ResolveTargetEdges(state.Part, target, normalized.EdgeIds, out edgeTags);

            Dictionary<string, object> targetBodyBefore = FindEdgeBlendBodySummary(captured, targetId);
            Dictionary<string, double?> volumesBefore;
            string canonicalBefore = Ug11InventoryRevision.SemanticProjection(captured, out volumesBefore);
            UFSession uf = UFSession.GetUFSession();

            Ug11EdgeBlendPlan plan = new Ug11EdgeBlendPlan
            {
                Owner = state,
                Binding = binding,
                RevisionId = binding.RevisionId,
                DirtyBefore = uf.Part.IsModified(state.Part.Tag),
                CanonicalBefore = canonicalBefore,
                VolumesBefore = volumesBefore,
                ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf),
                EdgeBlendRequest = normalized,
                TargetBody = target,
                TargetBodyId = targetId,
                TargetBodyTag = targetTag,
                EdgeBlendTags = edgeTags
            };

            Dictionary<string, object> publicView = new Dictionary<string, object>(StringComparer.Ordinal);
            publicView.Add("kind", "create_edge_blend");
            publicView.Add("revision_id", binding.RevisionId);
            publicView.Add("target_body_id", targetId);
            publicView.Add("edge_ids", (string[])normalized.EdgeIds.Clone());
            publicView.Add("radius_mm", normalized.RadiusMm);
            publicView.Add("target_body_before", targetBodyBefore);

            return new M3PlanSnapshot
            {
                Kind = "create_edge_blend",
                RevisionId = binding.RevisionId,
                BodyId = targetId,
                PublicView = publicView,
                AdapterState = plan
            };
        });
    }

    private M3ExecutionResult ExecuteEdgeBlendPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11EdgeBlendPlan plan = prepared == null ? null : prepared.AdapterState as Ug11EdgeBlendPlan;
        if (prepared == null || plan == null || plan.EdgeBlendRequest == null || prepared.Kind != "create_edge_blend")
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "INVALID_PLAN",
                ErrorMessage = "edge blend plan does not contain retained UG11 F16 adapter state"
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
                ErrorMessage = "could not read dirty state before edge blend execution (" + ex.GetType().Name + ")"
            };
        }

        M3ExecutionResult preflightFailure = PreflightEdgeBlendBeforeTransaction(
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
                        "could not establish edge blend transaction baseline (" + ex.GetType().Name + ")");
                }
                return true;
            },
            delegate
            {
                Session.UndoMarkId stepMark = state.Session.SetUndoMark(
                    Session.MarkVisibility.Invisible, "UG11 F16 native edge blend step update");
                Exception executionError = null;
                try
                {
                    resultEvidence = ExecuteEdgeBlendCore(binding, state, plan, stepMark);
                    return resultEvidence;
                }
                catch (Exception ex)
                {
                    executionError = ex;
                    if (EdgeBlendUnknownError(ex))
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
                        string message = "failed to delete edge blend step undo mark (" + deleteEx.GetType().Name + ")";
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
                    return VerifyImmediateAppliedEdgeBlend(binding, state, plan, resultEvidence);
                }
                catch (Exception ex)
                {
                    if (EdgeBlendUnknownError(ex))
                        plan.AnalysisStateUnknown = true;
                    throw;
                }
            },
            delegate
            {
                return VerifyEdgeBlendRollbackRestored(binding, state, plan);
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
            AttachEdgeBlendFailureDiagnostics(outcome, plan, rawModelCode);
        }
        else if (String.Equals(outcome.State, "UNKNOWN", StringComparison.Ordinal))
        {
            if (String.Equals(outcome.ErrorCode, "OPERATION_OUTCOME_UNKNOWN", StringComparison.Ordinal))
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
            AttachEdgeBlendFailureDiagnostics(outcome, plan, rawModelCode);
        }
        else if (String.Equals(outcome.State, "ROLLED_BACK", StringComparison.Ordinal))
        {
            if (outcome.Result == null)
                outcome.Result = new Dictionary<string, object>(StringComparer.Ordinal);
            AttachEdgeBlendFailureDiagnostics(outcome, plan, rawModelCode);

            try
            {
                Dictionary<string, object> revAdvance = AdvanceVerifiedUg11EdgeBlendRollbackRevision(binding, state, plan);
                outcome.Result["rollback_revision_advance"] = revAdvance;
                outcome.RevisionId = binding.RevisionId;
                outcome.ErrorCode = "M3_OPERATION_ROLLED_BACK";
            }
            catch (Exception ex)
            {
                outcome.Result["rollback_revision_advance_error"] = ex.GetType().Name;
                outcome.State = "UNKNOWN";
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
                outcome.ErrorMessage = "NX model restoration was verified, but the edge blend rollback revision could not be advanced safely";
            }
        }
        else if (String.Equals(outcome.State, "APPLIED", StringComparison.Ordinal))
        {
            plan.ExecutionFailureEvidence = null;
            plan.Applied = true;
            if (outcome.Result != null)
                outcome.Result["revision_id"] = outcome.RevisionId;
            plan.ExecutionResult = outcome;
            SimpleFeatureVerification.RefreshViews(state.Part);
        }
        return outcome;
    }

    private M3ExecutionResult PreflightEdgeBlendBeforeTransaction(
        M2ModelBinding binding,
        State state,
        Ug11EdgeBlendPlan plan,
        M3PlanSnapshot prepared,
        bool dirtyBefore)
    {
        UFSession uf = UFSession.GetUFSession();
        M3ExecutionResult result = null;
        bool unknownResult = false;
        try
        {
            result = PreflightEdgeBlendBeforeTransactionCore(binding, state, plan, prepared);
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
            if (EdgeBlendUnknownError(ex))
            {
                unknownResult = true;
                result = new M3ExecutionResult
                {
                    State = "UNKNOWN",
                    RevisionId = binding.RevisionId,
                    ErrorCode = "M3_ANALYSIS_STATE_UNKNOWN",
                    ErrorMessage = "edge blend preflight analysis could not prove a clean read-only state (" + ex.GetType().Name + ")"
                };
            }
            else
                result = new M3ExecutionResult
                {
                    State = "UNCHANGED",
                    RevisionId = binding.RevisionId,
                    ErrorCode = "MODEL_READ_FAILED",
                    ErrorMessage = "could not refresh model state before edge blend execution (" + ex.GetType().Name + ")"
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
                        ErrorMessage = "edge blend preflight read changed or could not confirm Work Part dirty state"
                    };
                }
            }
        }
        return result;
    }

    private M3ExecutionResult PreflightEdgeBlendBeforeTransactionCore(
        M2ModelBinding binding,
        State state,
        Ug11EdgeBlendPlan plan,
        M3PlanSnapshot prepared)
    {
        if (plan.Applied || !String.Equals(plan.RevisionId, prepared.RevisionId, StringComparison.Ordinal))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "edge blend plan has already been applied or belongs to another revision"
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
                ErrorMessage = "model revision changed after F16 edge blend plan preparation"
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
                ErrorMessage = "edge blend inputs or model state changed"
            };

        Body currentTarget = Ug11P2ReadSupport.FindBody(state.Part, plan.TargetBodyId);
        if (currentTarget == null || currentTarget.IsOccurrence ||
            !currentTarget.Tag.Equals(plan.TargetBody.Tag) || !currentTarget.IsSolidBody)
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "target Body changed after edge blend preparation"
            };

        UFSession uf = UFSession.GetUFSession();
        if (uf.Part.IsModified(state.Part.Tag) != plan.DirtyBefore ||
            !Ug11P2ReadSupport.SameTagSets(plan.ObjectTagsBefore, Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf)))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "work part changed after edge blend preparation"
            };

        return null;
    }

    private Dictionary<string, object> ExecuteEdgeBlendCore(
        M2ModelBinding binding,
        State state,
        Ug11EdgeBlendPlan plan,
        Session.UndoMarkId mark)
    {
        if (state.Session.ActiveSketch != null)
            throw new M2ModelException("NX_BUSY", "end the active Sketch");

        Body targetBody = Ug11P2ReadSupport.FindBody(state.Part, plan.TargetBodyId);
        if (targetBody == null || targetBody.IsOccurrence ||
            !targetBody.Tag.Equals(plan.TargetBody.Tag) || !targetBody.IsSolidBody)
            throw new M2ModelException("STALE_GEOMETRY", "target Body changed after edge blend preparation");

        // Resolve all requested input edges on the current target before starting the builder.
        Edge[] currentEdges = targetBody.GetEdges();
        if (currentEdges == null)
            throw new M2ModelException("STALE_GEOMETRY", "target body edges are unavailable");
        Edge[] liveEdges = new Edge[plan.EdgeBlendTags.Length];
        foreach (Edge candidate in currentEdges)
        {
            if (candidate == null || candidate.IsOccurrence || candidate.OwningPart == null ||
                !candidate.OwningPart.Tag.Equals(state.Part.Tag))
                continue;
            int index = Array.IndexOf(plan.EdgeBlendTags, candidate.Tag.ToString());
            if (index >= 0) liveEdges[index] = candidate;
        }
        if (Array.IndexOf(liveEdges, null) >= 0)
            throw new M2ModelException("STALE_GEOMETRY", "an edge no longer resolves on the target body");

        Feature feature = Ug11EdgeBlendFactory.Create(state.Part, liveEdges, plan.EdgeBlendRequest.RadiusMm);
        NxFeatureNameHelper.Apply(feature, plan.EdgeBlendRequest.FeatureName);
        plan.FeatureId = Ug11P2ReadSupport.RequiredJournalId(feature, "F16 edge blend feature");
        plan.CreatedFeatureTag = feature.Tag;

        int updateErrors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
        if (updateErrors != 0)
        {
            plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "update_error_count", updateErrors }
            };
            throw new M2ModelException("M3_UPDATE_FAILED", "edge blend update failed");
        }
        if (!Ug11P2ReadSupport.FeaturePresent(state.Part, plan.FeatureId))
            throw new M2ModelException("M3_FEATURE_NOT_CREATED", "native EdgeBlend feature was not present after NX update");

        SimpleFeatureVerification.VerifyBodiesConsistent(SimpleFeatureVerification.GetFeatureBodies(feature));
        SimpleFeatureVerification.VerifyBodiesConsistent(new Body[] { targetBody });

        M3VerificationResult committed = ReadEdgeBlendResult(binding, state, plan, true, updateErrors);
        plan.ExecutionFailureEvidence = committed.Checks;
        if (!committed.Verified)
            throw new M2ModelException("F16_POSTCONDITION_FAILED",
                committed.ErrorMessage ?? "edge blend effect or model preservation could not be proven");

        plan.VerifiedAppliedRevision = committed.RevisionId;
        return committed.Result;
    }

    private bool VerifyImmediateAppliedEdgeBlend(
        M2ModelBinding binding,
        State state,
        Ug11EdgeBlendPlan plan,
        Dictionary<string, object> evidence)
    {
        if (evidence == null || state.Session.ActiveSketch != null) return false;
        M3VerificationResult immediateVerify = EdgeBlendRead(state, delegate
        {
            return ReadEdgeBlendResult(binding, state, plan, false, null);
        });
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

    private static void AttachEdgeBlendFailureDiagnostics(
        M3ExecutionResult outcome,
        Ug11EdgeBlendPlan plan,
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

    private bool VerifyEdgeBlendRollbackRestored(M2ModelBinding binding, State state, Ug11EdgeBlendPlan plan)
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

            bool targetMatched = false;
            try
            {
                Body target = Ug11P2ReadSupport.FindBody(state.Part, plan.TargetBodyId);
                targetMatched = target != null && target.IsSolidBody && !target.IsOccurrence &&
                    String.Equals(target.Tag.ToString(), plan.TargetBodyTag, StringComparison.Ordinal);
            }
            catch
            {
                targetMatched = false;
            }
            diag["target_body_restored"] = targetMatched;
            if (!targetMatched)
            {
                diag["failed_check"] = "target_body_restored";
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
                String.Equals(state.Revision.ToString(CultureInfo.InvariantCulture), binding.RevisionId, StringComparison.Ordinal) &&
                !String.IsNullOrEmpty(binding.RevisionId);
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
            if (EdgeBlendUnknownError(ex))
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

    private static Dictionary<string, object> AdvanceVerifiedUg11EdgeBlendRollbackRevision(
        M2ModelBinding binding, State state, Ug11EdgeBlendPlan plan)
    {
        if (binding == null || state == null || plan == null)
            throw new InvalidOperationException("verified edge blend rollback revision inputs are unavailable");
        int preparedRevision;
        int bindingRevision;
        if (!Int32.TryParse(plan.RevisionId, NumberStyles.None, CultureInfo.InvariantCulture, out preparedRevision) ||
            preparedRevision < 0)
            throw new InvalidOperationException("prepared edge blend revision is not a non-negative integer");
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
        evidence.Add("rule", "A verified edge blend rollback invalidates all plans prepared at or before its transaction revision.");
        return evidence;
    }

    private M3VerificationResult VerifyEdgeBlendPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11EdgeBlendPlan plan = prepared == null ? null : prepared.AdapterState as Ug11EdgeBlendPlan;
        if (prepared == null || plan == null || plan.EdgeBlendRequest == null || prepared.Kind != "create_edge_blend" ||
            !plan.Applied || plan.ExecutionResult == null || plan.ExecutionResult.State != "APPLIED")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_VERIFICATION_FAILED",
                "fresh verification requires an applied edge blend", "create_edge_blend");

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, ex.Code, ex.Message, "create_edge_blend");
        }
        string reason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            !IsBindingCurrent(binding, out reason))
            return Ug11VerifyFailure(binding.RevisionId, "STALE_BINDING", reason ?? "binding changed", "create_edge_blend");

        try
        {
            return EdgeBlendRead(state, delegate
            {
                if (state.Session.ActiveSketch != null)
                    return Ug11VerifyFailure(binding.RevisionId, "UG11_VERIFICATION_FAILED",
                        "a sketch is currently active", "create_edge_blend");
                return ReadEdgeBlendResult(binding, state, plan, false, null);
            });
        }
        catch (Exception ex)
        {
            if (EdgeBlendUnknownError(ex))
            {
                plan.AnalysisStateUnknown = true;
                M2ModelException modelEx = ex as M2ModelException;
                if (modelEx != null && IsAnalysisStateUnknownErrorCode(modelEx.Code))
                    throw;
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("edge blend verification readback cleanup failed", ex);
            }
            M2ModelException failureEx = ex as M2ModelException;
            string errorMessage = failureEx != null
                ? failureEx.Code + ": " + failureEx.Message
                : ex.Message;
            Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string key in new string[] {
                "edge_blend_definition", "model_preservation", "body_effect",
                "geometry", "bodies", "history", "support_associations"
            })
                checks.Add(key, MakeCheck(false, new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "verification_mode", "S01_light" },
                    { "error", ex.GetType().Name },
                    { "message", errorMessage }
                }));
            return new M3VerificationResult
            {
                Verified = false,
                RevisionId = binding.RevisionId,
                Checks = checks,
                ErrorCode = "PART_VERIFICATION_FAILED",
                ErrorMessage = errorMessage
            };
        }
    }

    private static bool EdgeBlendUnknownError(Exception ex)
    {
        return ex is Ug11EdgeBlendBuilderCleanupException ||
            IsAnalysisStateUnknownException(ex);
    }

    private static T EdgeBlendRead<T>(State state, Func<T> read)
    {
        bool before;
        try { before = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex)
        {
            throw Ug11ExtrudeSupport.AnalysisStateUnknown(
                "could not read part modified state before edge blend verification", ex);
        }
        bool unknownAlreadyThrown = false;
        try { return read(); }
        catch (Exception ex)
        {
            unknownAlreadyThrown = EdgeBlendUnknownError(ex);
            if (unknownAlreadyThrown && !(ex is M2ModelException))
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("edge blend verification cleanup failed", ex);
            throw;
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool after;
                try { after = UFSession.GetUFSession().Part.IsModified(state.Part.Tag); }
                catch (Exception ex)
                {
                    throw Ug11ExtrudeSupport.AnalysisStateUnknown(
                        "could not read part modified state after edge blend verification", ex);
                }
                if (after != before)
                    throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                        "edge blend verification unexpectedly modified part dirty state");
            }
        }
    }

    private static Dictionary<string, object> BuildEdgeBlendBodySummary(Dictionary<string, object> bodyRecord)
    {
        if (bodyRecord == null) return null;
        Dictionary<string, object> summary = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (string key in new string[] { "journal_id", "tag", "is_solid", "volume_mm3", "bbox_mm", "measurement_status" })
        {
            object value;
            if (bodyRecord.TryGetValue(key, out value))
                summary[key] = value;
        }
        return summary;
    }

    private static Dictionary<string, object> FindEdgeBlendBodySummary(
        Dictionary<string, object> captured, string targetBodyId)
    {
        if (captured == null || String.IsNullOrEmpty(targetBodyId) || !captured.ContainsKey("bodies"))
            return null;
        List<object> bodies = captured["bodies"] as List<object>;
        if (bodies == null) return null;
        foreach (object item in bodies)
        {
            Dictionary<string, object> row = item as Dictionary<string, object>;
            if (row == null) continue;
            string id = row.ContainsKey("journal_id") ? row["journal_id"] as string : null;
            if (String.Equals(id, targetBodyId, StringComparison.Ordinal))
                return BuildEdgeBlendBodySummary(row);
        }
        return null;
    }

    private static M3VerificationResult ReadEdgeBlendResult(
        M2ModelBinding binding,
        State state,
        Ug11EdgeBlendPlan plan,
        bool committing,
        int? updateErrorCount)
    {
        Part part = state.Part;
        Ug11WriteScope.Validate(state.Session, part);

        EdgeBlend edgeBlend = Ug11P2ReadSupport.FindFeature(part, plan.FeatureId) as EdgeBlend;
        if (edgeBlend == null)
            throw new M2ModelException("PART_VERIFICATION_FAILED", "Created edge blend feature could not be found.");

        Body target = Ug11P2ReadSupport.FindBody(part, plan.TargetBodyId);
        if (target == null || !target.IsSolidBody || target.IsOccurrence)
            throw new M2ModelException("PART_VERIFICATION_FAILED", "Edge blend target body is no longer a valid solid body.");

        Body[] featureBodies = SimpleFeatureVerification.GetFeatureBodies(edgeBlend);
        SimpleFeatureVerification.VerifyBodiesConsistent(featureBodies);
        SimpleFeatureVerification.VerifyBodiesConsistent(new Body[] { target });

        Dictionary<string, object> definition = Ug11EdgeBlendFactory.Read(
            part, edgeBlend, "M3_ANALYSIS_STATE_UNKNOWN");
        bool identity = edgeBlend.Tag.Equals(plan.CreatedFeatureTag) &&
            String.Equals(target.Tag.ToString(), plan.TargetBodyTag, StringComparison.Ordinal);
        bool definitionOk = definition != null && identity &&
            Ug11EdgeBlendSupport.F16DefinitionMatches(plan.EdgeBlendRequest, plan.EdgeBlendTags, definition);
        if (committing && !definitionOk)
        {
            plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "edge_blend_definition", definition }
            };
            throw new M2ModelException("F16_DEFINITION_MISMATCH",
                "native edge blend selection or parameters differ");
        }

        Dictionary<string, object> captured = Capture(binding, state);
        bool targetInFeatureBodies = false;
        List<Body> affectedLiveBodies = new List<Body>();
        if (featureBodies != null && featureBodies.Length > 0)
        {
            foreach (Body b in featureBodies)
            {
                if (b == null) continue;
                affectedLiveBodies.Add(b);
                if (String.Equals(b.Tag.ToString(), plan.TargetBodyTag, StringComparison.Ordinal))
                    targetInFeatureBodies = true;
            }
        }
        int featureBodyCount = affectedLiveBodies.Count;
        if (affectedLiveBodies.Count == 0)
            affectedLiveBodies.Add(target);

        List<string> ids = new List<string>();
        List<string> bodyTags = new List<string>();
        List<object> bodyRecords = new List<object>();
        foreach (Body b in affectedLiveBodies)
        {
            string bid = Ug11P2ReadSupport.RequiredJournalId(b, "edge blend affected body");
            string btag = b.Tag.ToString();
            ids.Add(bid);
            bodyTags.Add(btag);
            Dictionary<string, object> summary = FindEdgeBlendBodySummary(captured, bid);
            if (summary == null)
            {
                summary = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "journal_id", bid },
                    { "tag", btag },
                    { "is_solid", b.IsSolidBody },
                    { "measurement_status", "CONSISTENT" }
                };
            }
            bodyRecords.Add(summary);
        }
        ids.Sort(StringComparer.Ordinal);
        bodyTags.Sort(StringComparer.Ordinal);

        bool effectOk = target.IsSolidBody && targetInFeatureBodies &&
            String.Equals(target.Tag.ToString(), plan.TargetBodyTag, StringComparison.Ordinal);
        bool modelPreservationOk = definitionOk && effectOk;
        bool geometryOk = definitionOk && effectOk;
        bool bodiesOk = effectOk;
        bool historyOk = edgeBlend.Tag.Equals(plan.CreatedFeatureTag) &&
            !String.IsNullOrEmpty(binding.RevisionId) &&
            !String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal) &&
            (committing || String.Equals(binding.RevisionId, plan.VerifiedAppliedRevision, StringComparison.Ordinal));
        bool supportOk = true;

        Dictionary<string, object> coverageEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "verification_mode", "S01_light" },
            { "status", (definitionOk && effectOk) ? "VERIFIED" : "MISMATCH" },
            { "bodies_consistent", true },
            { "feature_body_count", featureBodyCount }
        };
        Dictionary<string, object> preservationEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "verification_mode", "S01_light" },
            { "status", modelPreservationOk ? "VERIFIED" : "MISMATCH" },
            { "bodies_consistent", true },
            { "heavy_inventory_diff_skipped", true },
            { "feature_id", plan.FeatureId },
            { "target_body_id", plan.TargetBodyId },
            { "target_body_tag", plan.TargetBodyTag }
        };
        Dictionary<string, object> effectEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "verification_mode", "S01_light" },
            { "status", effectOk ? "VERIFIED" : "MISMATCH" },
            { "bodies_consistent", true },
            { "target_body_id", plan.TargetBodyId },
            { "target_body_tag", plan.TargetBodyTag },
            { "target_is_solid", target.IsSolidBody },
            { "target_in_feature_bodies", targetInFeatureBodies }
        };
        Dictionary<string, object> geometryEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "verification_mode", "S01_light" },
            { "bodies_consistent", true },
            { "native_definition_verified", definitionOk },
            { "affected_body_ids", Ug11P2ReadSupport.ObjectStrings(ids) }
        };
        Dictionary<string, object> bodyEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "verification_mode", "S01_light" },
            { "bodies_consistent", true },
            { "affected_body_ids", Ug11P2ReadSupport.ObjectStrings(ids) },
            { "affected_body_tags", Ug11P2ReadSupport.ObjectStrings(bodyTags) },
            { "bodies", bodyRecords }
        };
        Dictionary<string, object> historyEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "verification_mode", "S01_light" },
            { "matches_execute", historyOk },
            { "expected_feature_id", plan.FeatureId },
            { "feature_tag", edgeBlend.Tag.ToString() },
            { "revision_id", binding.RevisionId },
            { "prepared_revision_id", plan.RevisionId },
            { "feature_present", true }
        };
        Dictionary<string, object> supportEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "verification_mode", "S01_light" },
            { "heavy_selector_audit_skipped", true }
        };

        // Exact 7 check keys expected by BridgeServer.M3VerificationChecksPassed and Ug11FeatureAdapter for "create_edge_blend".
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        checks.Add("edge_blend_definition", MakeCheck(definitionOk, definition));
        checks.Add("model_preservation", MakeCheck(modelPreservationOk, preservationEvidence));
        checks.Add("body_effect", MakeCheck(effectOk, effectEvidence));
        checks.Add("geometry", MakeCheck(geometryOk, geometryEvidence));
        checks.Add("bodies", MakeCheck(bodiesOk, bodyEvidence));
        checks.Add("history", MakeCheck(historyOk, historyEvidence));
        checks.Add("support_associations", MakeCheck(supportOk, supportEvidence));

        bool verified = definitionOk && modelPreservationOk && effectOk &&
            geometryOk && bodiesOk && historyOk && supportOk;
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "kind", "create_edge_blend" },
            { "feature_id", plan.FeatureId },
            { "body_id", ids.Count == 1 ? ids[0] : null },
            { "body_ids", Ug11P2ReadSupport.ObjectStrings(ids) },
            { "bodies", bodyRecords },
            { "target_body_id", plan.TargetBodyId },
            { "edge_ids", (string[])plan.EdgeBlendRequest.EdgeIds.Clone() },
            { "radius_mm", plan.EdgeBlendRequest.RadiusMm },
            { "native_definition", definition },
            { "verification_mode", "S01_light" },
            { "coverage", coverageEvidence },
            { "revision_id", binding.RevisionId }
        };
        if (committing)
        {
            result["body_effect"] = effectEvidence;
            result["model_preservation"] = preservationEvidence;
            if (updateErrorCount.HasValue)
                result["update_error_count"] = updateErrorCount.Value;
        }
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Fresh edge blend definition or body consistency verification failed."
        };
    }
#endif
}
