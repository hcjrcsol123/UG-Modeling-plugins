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
        internal List<object> BodiesBefore;
        internal List<object> FeaturesBefore;
        internal List<object> SketchesBefore;
        internal List<object> ExpressionsBefore;
        internal Dictionary<string, string> AllBodySignaturesBefore;
        internal string CurvesSignatureBefore;
        internal HashSet<Tag> ObjectTagsBefore;

        internal M3ChamferRequest ChamferRequest;
        internal Body TargetBody;
        internal string TargetBodyId;
        internal string TargetBodyTag;
        internal List<Ug11BoxEdge> EdgeBlendInput;
        internal double[] EdgeBlendBox;
        internal Edge[] EdgeBlendEdges;
        internal string[] EdgeBlendTags;
        internal double F17OffsetJ;
        internal double F17OffsetK;
        internal bool F17Reverse;
        internal bool F17ReverseBefore;
        internal bool F17Corrected;
        internal Dictionary<string, object> F17SwappedCoverage;
        internal Dictionary<string, object> F17PreCorrectionGeometry;
        internal Dictionary<string, object> F17PreCorrectionDefinition;
        internal bool ForcePostCommitVerificationFailureForTesting;

        internal List<Ug11BodyMeasure> BodyMeasuresBefore;
        internal Dictionary<string, string> BodyFingerprintsBefore;
        internal Dictionary<string, object> ExistingBooleanDefinitionsBefore;
        internal Dictionary<string, object> ExistingChamferDefinitionsBefore;
        internal Dictionary<string, object> ExistingEdgeBlendDefinitionsBefore;
        internal Ug11MirrorBaseline ExistingMirrorsBefore;
        internal M2NxBridge.Ug11PatternBaseline ExistingPatternsBefore;
        internal M2NxBridge.Ug11HoleBaseline ExistingHolesBefore;

        internal Feature CreatedFeature;
        internal string FeatureId;
        internal Dictionary<string, object> ChamferDefinition;
        internal Dictionary<string, object> ExistingBooleanDefinitionsAfter;
        internal Dictionary<string, object> ExistingChamferDefinitionsAfter;
        internal Dictionary<string, object> ExistingEdgeBlendDefinitionsAfter;
        internal Ug11MirrorBaseline ExistingMirrorsAfter;
        internal M2NxBridge.Ug11PatternBaseline ExistingPatternsAfter;
        internal M2NxBridge.Ug11HoleBaseline ExistingHolesAfter;
        internal Dictionary<string, object> ChamferGeometry;
        internal Dictionary<string, object> PreservationEvidence;
        internal Dictionary<string, object> BodyEffectEvidence;
        internal Dictionary<string, object> CoverageEvidence;
        internal Dictionary<string, object> ExecutionFailureEvidence;
        internal Dictionary<string, object> RollbackFailureEvidence;
        internal List<Ug11BodyMeasure> BodyMeasuresAfter;
        internal List<Ug11BodyMeasure> AffectedBodies;
        internal List<string> AffectedBodyIds;
        internal string AffectedBodyId;
        internal Dictionary<string, string> BodyFingerprintsAfter;

        internal bool AnalysisStateUnknown;
        internal bool Applied;
        internal string AppliedRevision;
        internal string VerifiedAppliedRevision;
        internal string VerifiedRollbackRevision;
        internal string CanonicalAfter;
        internal Dictionary<string, double?> VolumesAfter;
        internal List<object> BodiesAfter;
        internal List<object> FeaturesAfter;
        internal Dictionary<string, string> AllBodySignaturesAfter;
        internal string CurvesSignatureAfter;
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
                throw new M2ModelException("UNSUPPORTED_BODY", "target must be a solid box");
            string targetId = Ug11P2ReadSupport.RequiredJournalId(target, "chamfer target body");
            string targetTag = target.Tag.ToString();

            double second = Ug11ChamferSupport.ComputeSecondOffsetMm(
                normalized.Mode, normalized.DistanceMm, normalized.SecondDistanceMm, normalized.AngleDeg);
            double[] box;
            List<Ug11BoxEdge> selected = Ug11BoxEdgeSupport.Preflight(
                target, normalized.EdgeIds, Math.Max(normalized.DistanceMm, second), out box, "chamfer offset");
            int axis = normalized.ReferenceAxis == "x" ? 0 : normalized.ReferenceAxis == "y" ? 1 : normalized.ReferenceAxis == "z" ? 2 : -1;
            if (axis < 0 || axis == selected[0].Axis)
                throw new M2ModelException("INVALID_REQUEST", "reference axis must be transverse to the selected edge");

            int j = (selected[0].Axis + 1) % 3;
            int k = (selected[0].Axis + 2) % 3;
            string otherAxis = new string[] { "x", "y", "z" }[axis == j ? k : j];
            double offsetJ = axis == j ? normalized.DistanceMm : second;
            double offsetK = axis == j ? second : normalized.DistanceMm;

            List<Ug11BodyMeasure> bodyMeasuresBefore = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
            Ug11BodyMeasure prior = Ug11ExtrudeSupport.FindBodyMeasure(bodyMeasuresBefore, targetId);
            double boxVolume = (box[3] - box[0]) * (box[4] - box[1]) * (box[5] - box[2]);
            if (prior == null || !Ug11ChamferSupport.BoxVolumeMatches(boxVolume, prior.VolumeMm3))
                throw new M2ModelException("UNSUPPORTED_EDGE_BLEND_GEOMETRY",
                    "target volume does not match a complete rectangular box");

            Dictionary<string, string> bodyFingerprintsBefore;
            try
            {
                bodyFingerprintsBefore = Ug11ExtrudeSupport.CaptureBodyFingerprints(state.Part, bodyMeasuresBefore);
            }
            catch (Exception ex)
            {
                Ug11ExtrudeSupport.ThrowIfAnalysisStateUnknown(ex,
                    "chamfer prepare fingerprint cleanup failed");
                throw;
            }

            Dictionary<string, object> existingBooleansBefore =
                Ug11BooleanSupport.CaptureExistingBooleanDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
            Dictionary<string, object> existingChamfersBefore =
                Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
            Dictionary<string, object> existingEdgeBlendsBefore =
                Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
            Ug11MirrorBaseline existingMirrorsBefore = Ug11BoxEdgeSupport.CaptureMirrorBaseline(state.Session, state.Part);
            M2NxBridge.Ug11PatternBaseline existingPatternsBefore = M2NxBridge.Ug11FeaturePatternSupport.CapturePatternBaseline(state.Session, state.Part);
            M2NxBridge.Ug11HoleBaseline existingHolesBefore = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(state.Session, UFSession.GetUFSession(), state.Part);

            List<object> m4SupportBefore;
            Dictionary<string, object> ignoredAssoc, ignoredFrame;
            bool m4Ok = ValidateAllM4SelectorSketches(state.Part, null, out m4SupportBefore, out ignoredAssoc, out ignoredFrame);
            if (!m4Ok)
            {
                Dictionary<string, object> m4Diag = new Dictionary<string, object>(StringComparer.Ordinal);
                m4Diag.Add("support_associations", m4SupportBefore);
                throw new M2ModelException("M4_SUPPORT_ASSOCIATION_FAILED",
                    "Pre-existing M4 support association is invalid.", m4Diag);
            }

            Edge[] edgeObjs = new Edge[selected.Count];
            string[] edgeTags = new string[selected.Count];
            for (int i = 0; i < selected.Count; i++)
            {
                edgeObjs[i] = selected[i].Edge;
                edgeTags[i] = selected[i].Tag;
            }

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
                BodiesBefore = (List<object>)captured["bodies"],
                FeaturesBefore = (List<object>)captured["features"],
                SketchesBefore = (List<object>)captured["sketches"],
                ExpressionsBefore = (List<object>)captured["expressions"],
                AllBodySignaturesBefore = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part),
                CurvesSignatureBefore = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null),
                ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf),
                ChamferRequest = Ug11ChamferSupport.CloneRequest(normalized),
                TargetBody = target,
                TargetBodyId = targetId,
                TargetBodyTag = targetTag,
                EdgeBlendInput = selected,
                EdgeBlendBox = box,
                EdgeBlendEdges = edgeObjs,
                EdgeBlendTags = edgeTags,
                F17OffsetJ = offsetJ,
                F17OffsetK = offsetK,
                F17Reverse = false,
                ForcePostCommitVerificationFailureForTesting = false,
                BodyMeasuresBefore = bodyMeasuresBefore,
                BodyFingerprintsBefore = bodyFingerprintsBefore,
                ExistingBooleanDefinitionsBefore = existingBooleansBefore,
                ExistingChamferDefinitionsBefore = existingChamfersBefore,
                ExistingEdgeBlendDefinitionsBefore = existingEdgeBlendsBefore,
                ExistingMirrorsBefore = existingMirrorsBefore,
                ExistingPatternsBefore = existingPatternsBefore,
                ExistingHolesBefore = existingHolesBefore
            };
            plan.ChamferRequest.FeatureName = request.FeatureName;

            Dictionary<string, object> publicView = new Dictionary<string, object>(StringComparer.Ordinal);
            publicView.Add("kind", "create_chamfer");
            publicView.Add("revision_id", binding.RevisionId);
            publicView.Add("target_body_id", targetId);
            publicView.Add("edge_ids", (string[])normalized.EdgeIds.Clone());
            publicView.Add("mode", normalized.Mode);
            publicView.Add("reference_axis", normalized.ReferenceAxis);
            publicView.Add("second_axis", otherAxis);
            publicView.Add("distance_mm", normalized.DistanceMm);
            publicView.Add("second_offset_mm", second);
            publicView.Add("offset_j_mm", offsetJ);
            publicView.Add("offset_k_mm", offsetK);
            publicView.Add("j_axis", j);
            publicView.Add("k_axis", k);
            publicView.Add("angle_deg", normalized.Mode == "distance_angle" ? (object)normalized.AngleDeg : null);
            publicView.Add("target_body_before", prior.PublicRecord);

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
                ErrorMessage = "chamfer plan does not contain retained UG11 F17 adapter state"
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
                    Session.MarkVisibility.Invisible, "UG11 F17 native chamfer step update");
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

        if (plan.AnalysisStateUnknown || modelCodeUnknown)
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
                ErrorMessage = "model revision changed after F17 chamfer plan preparation"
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

        Ug11MirrorBaseline mirrorsNow = Ug11BoxEdgeSupport.CaptureMirrorBaseline(state.Session, state.Part);
        M2NxBridge.Ug11PatternBaseline patternsNow = M2NxBridge.Ug11FeaturePatternSupport.CapturePatternBaseline(state.Session, state.Part);
        M2NxBridge.Ug11HoleBaseline holesNow = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(state.Session, UFSession.GetUFSession(), state.Part);
        HashSet<string> mirrorOutputTags = plan.ExistingMirrorsBefore == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : plan.ExistingMirrorsBefore.OutputBodyTags;
        HashSet<string> patternOutputTags = plan.ExistingPatternsBefore == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : plan.ExistingPatternsBefore.OutputBodyTags;
        HashSet<string> excludedOutputTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
            mirrorOutputTags, patternOutputTags);
        Dictionary<string, string> bodySigsNow = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
        if (!StringDictionariesEqual(
                M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.AllBodySignaturesBefore, excludedOutputTags),
                M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodySigsNow, excludedOutputTags)))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "body signature changed after chamfer preparation"
            };
        string curvesNow = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
        if (!String.Equals(plan.CurvesSignatureBefore, curvesNow, StringComparison.Ordinal))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "part curves changed after chamfer preparation"
            };

        Dictionary<string, object> bodyMeasureEv;
        List<Ug11BodyMeasure> bodiesNow = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
        if (!Ug11BooleanSupport.BooleanBodyMeasuresEqual(plan.BodyMeasuresBefore, bodiesNow, null, false, out bodyMeasureEv))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                Result = bodyMeasureEv,
                ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "body measurements changed after chamfer preparation"
            };

        Dictionary<string, object> fpEv;
        Dictionary<string, string> fingerprintsNow = Ug11ExtrudeSupport.CaptureBodyFingerprints(state.Part, bodiesNow);
        if (!M2NxBridge.Ug11FeaturePatternSupport.CompareFingerprintsWithPatternsAndMirrors(
                plan.BodyFingerprintsBefore, fingerprintsNow,
                plan.ExistingMirrorsBefore, mirrorsNow,
                plan.ExistingPatternsBefore, patternsNow,
                excludedOutputTags, out fpEv))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                Result = fpEv,
                ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "body topology or surface/edge geometry changed after chamfer preparation"
            };

        Dictionary<string, object> booleansNow =
            Ug11BooleanSupport.CaptureExistingBooleanDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
        if (!Ug11BooleanSupport.BooleanDefinitionsEqual(plan.ExistingBooleanDefinitionsBefore, booleansNow))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing Boolean definitions changed after chamfer preparation"
            };

        Dictionary<string, object> chamfersNow =
            Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
        if (!Ug11ChamferSupport.ChamferDefinitionsEqual(plan.ExistingChamferDefinitionsBefore, chamfersNow, false))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing chamfer definitions changed after chamfer preparation"
            };
        Dictionary<string, object> edgeBlendsNow =
            Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
        if (!Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(plan.ExistingEdgeBlendDefinitionsBefore, edgeBlendsNow, false))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing edge blend definitions changed after chamfer preparation"
            };
        if (!Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsBefore, mirrorsNow))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing mirror definitions changed after chamfer preparation"
            };
        if (!M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsBefore, patternsNow))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing pattern definitions changed after chamfer preparation"
            };
        string holePreflightReason;
        if (!M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesBefore, holesNow, null, out holePreflightReason))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing hole definitions changed after chamfer preparation"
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

        Edge liveEdge = null;
        foreach (Edge cand in targetBody.GetEdges())
        {
            if (cand != null && String.Equals(cand.Tag.ToString(), plan.EdgeBlendTags[0], StringComparison.Ordinal))
            {
                liveEdge = cand;
                break;
            }
        }
        if (liveEdge == null)
            throw new M2ModelException("STALE_GEOMETRY", "target chamfer edge no longer resolves on the target body");

        Feature feature = Ug11ChamferFactory.Create(
            state.Part, new Edge[] { liveEdge }, plan.ChamferRequest, plan.F17Reverse);
        NxFeatureNameHelper.Apply(feature, plan.ChamferRequest.FeatureName);
        plan.CreatedFeature = feature;
        plan.FeatureId = Ug11P2ReadSupport.RequiredJournalId(feature, "F17 chamfer feature");

        int updateErrors = state.Session.UpdateManager.DoUpdate(mark);
        if (updateErrors != 0)
            throw new M2ModelException("M3_UPDATE_FAILED", "chamfer update failed");
        if (!Ug11P2ReadSupport.FeaturePresent(state.Part, plan.FeatureId))
            throw new M2ModelException("M3_FEATURE_NOT_CREATED", "native Chamfer feature was not present after NX update");

        Dictionary<string, object> definition = Ug11ChamferFactory.Read(
            state.Part, feature, "M3_ANALYSIS_STATE_UNKNOWN");
        if (!Ug11ChamferSupport.ChamferDefinitionMatches(plan.ChamferRequest, plan.EdgeBlendTags[0], plan.F17Reverse, definition))
        {
            plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "chamfer_definition", definition }
            };
            throw new M2ModelException("F17_DEFINITION_MISMATCH", "native chamfer selection or parameters differ");
        }

        Dictionary<string, object> effect, preservation, coverage = null;
        List<object> support;
        Dictionary<string, string> sessionSigsAfter;
        Dictionary<string, object> existingBooleansAfter, existingChamfersAfter, existingEdgeBlendsAfter;
        Ug11MirrorBaseline existingMirrorsAfter;
        M2NxBridge.Ug11PatternBaseline existingPatternsAfter;
        M2NxBridge.Ug11HoleBaseline existingHolesAfter;
        bool ok, coverageOk, supportOk, related;
        EvaluateChamferPostCommitState(
            state, plan, feature, definition,
            out effect, out preservation, out coverage, out coverageOk,
            out support, out supportOk, out related, out ok,
            out sessionSigsAfter, out existingBooleansAfter, out existingChamfersAfter, out existingEdgeBlendsAfter,
            out existingMirrorsAfter, out existingPatternsAfter, out existingHolesAfter);

        Dictionary<string, object> swappedCoverage = null;
        bool corrected = false;
        bool reverseBefore = plan.F17Reverse;
        if (!coverageOk && ok && supportOk && related &&
            plan.AffectedBodies.Count == 1 && !Ug11BoxEdgeSupport.Near(plan.F17OffsetJ, plan.F17OffsetK))
        {
            bool exactlySwapped = Ug11ChamferSupport.F17Coverage(
                plan.AffectedBodies[0].Body, plan.EdgeBlendBox, plan.EdgeBlendInput,
                plan.F17OffsetK, plan.F17OffsetJ, out swappedCoverage);
            if (exactlySwapped)
            {
                // Retain the actual original BRep and native settings as independent evidence.
                plan.F17PreCorrectionGeometry = plan.ChamferGeometry;
                plan.F17PreCorrectionDefinition = definition;
                Ug11ChamferFactory.FlipOffsets(state.Part, feature);
                NxFeatureNameHelper.Apply(feature, plan.ChamferRequest.FeatureName);
                plan.F17Reverse = !plan.F17Reverse;
                int flipErrors = state.Session.UpdateManager.DoUpdate(mark);
                if (flipErrors != 0)
                    throw new M2ModelException("M3_UPDATE_FAILED", "chamfer direction update failed");
                updateErrors += flipErrors;
                definition = Ug11ChamferFactory.Read(state.Part, feature, "M3_ANALYSIS_STATE_UNKNOWN");
                if (!Ug11ChamferSupport.ChamferDefinitionMatches(
                    plan.ChamferRequest, plan.EdgeBlendTags[0], plan.F17Reverse, definition))
                    throw new M2ModelException("F17_DEFINITION_MISMATCH", "corrected native chamfer definition differs");

                EvaluateChamferPostCommitState(
                    state, plan, feature, definition,
                    out effect, out preservation, out coverage, out coverageOk,
                    out support, out supportOk, out related, out ok,
                    out sessionSigsAfter, out existingBooleansAfter, out existingChamfersAfter, out existingEdgeBlendsAfter,
                    out existingMirrorsAfter, out existingPatternsAfter, out existingHolesAfter);
                corrected = true;
            }
        }

        if (!ok || !coverageOk || !supportOk || !related)
        {
            plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "body_effect", effect },
                { "model_preservation", preservation },
                { "coverage", coverage },
                { "existing_definitions_preserved", related },
                { "support_associations", support }
            };
            throw new M2ModelException("F17_POSTCONDITION_FAILED",
                "chamfer effect or model preservation could not be proven");
        }

        plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "coverage", coverage },
            { "swapped_pre_correction_coverage", swappedCoverage },
            { "pre_correction_geometry", plan.F17PreCorrectionGeometry },
            { "pre_correction_definition", plan.F17PreCorrectionDefinition },
            { "correction_count", corrected ? 1 : 0 },
            { "reverse_before", reverseBefore },
            { "reverse_after", plan.F17Reverse }
        };

        if (plan.ForcePostCommitVerificationFailureForTesting)
            throw new M2ModelException("F17_FORCED_POST_COMMIT_FAILURE",
                "test-only failure after chamfer verification and any direction correction");

        plan.F17ReverseBefore = reverseBefore;
        plan.F17Corrected = corrected;
        plan.F17SwappedCoverage = swappedCoverage;
        plan.ChamferDefinition = definition;
        plan.ExistingBooleanDefinitionsAfter = existingBooleansAfter;
        plan.ExistingChamferDefinitionsAfter = existingChamfersAfter;
        plan.ExistingEdgeBlendDefinitionsAfter = existingEdgeBlendsAfter;
        plan.ExistingMirrorsAfter = existingMirrorsAfter;
        plan.ExistingPatternsAfter = existingPatternsAfter;
        plan.ExistingHolesAfter = existingHolesAfter;
        plan.BodyEffectEvidence = effect;
        plan.PreservationEvidence = preservation;
        plan.CoverageEvidence = coverage;

        Dictionary<string, object> result = BuildChamferResult(
            binding, plan, definition, plan.AffectedBodies, plan.ChamferGeometry);
        result["coverage"] = coverage;
        result["body_effect"] = effect;
        result["model_preservation"] = preservation;
        result["direction_corrected"] = corrected;
        result["update_error_count"] = updateErrors;
        if (support.Count > 0)
            result["support_associations"] = support;
        return result;
    }

    private static void EvaluateChamferPostCommitState(
        State state,
        Ug11ChamferPlan plan,
        Feature feature,
        Dictionary<string, object> definition,
        out Dictionary<string, object> effect,
        out Dictionary<string, object> preservation,
        out Dictionary<string, object> coverage,
        out bool coverageOk,
        out List<object> support,
        out bool supportOk,
        out bool related,
        out bool ok,
        out Dictionary<string, string> sessionSigsAfter,
        out Dictionary<string, object> existingBooleansAfter,
        out Dictionary<string, object> existingChamfersAfter,
        out Dictionary<string, object> existingEdgeBlendsAfter,
        out Ug11MirrorBaseline existingMirrorsAfter,
        out M2NxBridge.Ug11PatternBaseline existingPatternsAfter,
        out M2NxBridge.Ug11HoleBaseline existingHolesAfter)
    {
        plan.BodyMeasuresAfter = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
        plan.AffectedBodies = Ug11ExtrudeSupport.ResolveAffectedBodies(plan.BodyMeasuresAfter, feature);
        if (plan.AffectedBodies == null || plan.AffectedBodies.Count == 0)
            throw new M2ModelException("M3_BODY_READ_FAILED", "NX Chamfer feature returned no result body");
        plan.AffectedBodyIds = new List<string>(plan.AffectedBodies.Count);
        foreach (Ug11BodyMeasure body in plan.AffectedBodies) plan.AffectedBodyIds.Add(body.Id);
        plan.AffectedBodyIds.Sort(StringComparer.Ordinal);
        plan.AffectedBodyId = plan.AffectedBodyIds.Count == 1 ? plan.AffectedBodyIds[0] : null;
        plan.BodyFingerprintsAfter = Ug11ExtrudeSupport.CaptureBodyFingerprints(state.Part, plan.BodyMeasuresAfter);
        sessionSigsAfter = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
        plan.ChamferGeometry = Ug11RevolveSupport.CaptureF13RevolveOutputGeometry(state.Part, plan.AffectedBodies);

        List<object> expressionsAfter = Ug11P2ReadSupport.BuildExpressions(state.Part);
        List<object> featuresAfter = Ug11NativeInventory.Features(state.Part);
        List<object> sketchesAfter = Ug11P2ReadSupport.BuildSketches(state.Part, "M3_ANALYSIS_STATE_UNKNOWN");
        string curvesAfter = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
        existingBooleansAfter =
            Ug11BooleanSupport.CaptureExistingBooleanDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
        existingChamfersAfter =
            Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(state.Part, plan.FeatureId, "M3_ANALYSIS_STATE_UNKNOWN");
        existingEdgeBlendsAfter =
            Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
        existingMirrorsAfter = Ug11BoxEdgeSupport.CaptureMirrorBaseline(state.Session, state.Part);
        existingPatternsAfter = M2NxBridge.Ug11FeaturePatternSupport.CapturePatternBaseline(state.Session, state.Part);
        existingHolesAfter = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(state.Session, UFSession.GetUFSession(), state.Part);

        HashSet<string> bystanderMirrorTags = Ug11BoxEdgeSupport.BystanderMirrorTags(
            plan.ExistingMirrorsBefore, plan.TargetBodyTag, null, plan.AffectedBodies);
        HashSet<string> bystanderPatternTags = M2NxBridge.Ug11FeaturePatternSupport.BystanderPatternTags(
            plan.ExistingPatternsBefore, plan.TargetBodyTag, null, plan.AffectedBodies);
        HashSet<string> bystanderExcludedTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
            bystanderMirrorTags, bystanderPatternTags);
        bool effectOk = Ug11ChamferSupport.ChamferBodyEffectMatches(
            plan.BodyMeasuresBefore, plan.TargetBodyId, plan.TargetBodyTag,
            plan.EdgeBlendInput, plan.F17OffsetJ, plan.F17OffsetK,
            plan.AffectedBodies, plan.BodyMeasuresAfter,
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodyFingerprintsBefore, bystanderExcludedTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodyFingerprintsAfter, bystanderExcludedTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.AllBodySignaturesBefore, bystanderExcludedTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(sessionSigsAfter, bystanderExcludedTags),
            out effect);
        Dictionary<string, object> mirrorEffectEv;
        bool bystanderMirrorsOk = Ug11BoxEdgeSupport.CompareSelectedMirrorPrints(
            plan.ExistingMirrorsBefore, existingMirrorsAfter, bystanderMirrorTags, out mirrorEffectEv);
        if (bystanderMirrorTags.Count > 0) effect["bystander_mirrors"] = mirrorEffectEv;
        Dictionary<string, object> patternEffectEv;
        bool bystanderPatternsOk = M2NxBridge.Ug11FeaturePatternSupport.CompareSelectedPatternPrints(
            plan.ExistingPatternsBefore, existingPatternsAfter, bystanderPatternTags, out patternEffectEv);
        if (bystanderPatternTags.Count > 0) effect["bystander_patterns"] = patternEffectEv;
        effectOk = effectOk && bystanderMirrorsOk && bystanderPatternsOk;

        bool preservedOk = Ug11ChamferSupport.PreExistingModelStatePreserved(
            plan.TargetBodyId, plan.FeatureId, feature, definition, plan.AffectedBodyIds,
            plan.ExpressionsBefore, expressionsAfter,
            plan.FeaturesBefore, featuresAfter,
            plan.SketchesBefore, sketchesAfter,
            plan.CurvesSignatureBefore, curvesAfter,
            plan.ExistingBooleanDefinitionsBefore, existingBooleansAfter,
            plan.ExistingChamferDefinitionsBefore, existingChamfersAfter,
            plan.ExistingEdgeBlendDefinitionsBefore, existingEdgeBlendsAfter,
            out preservation);
        bool mirrorsPreserved = Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsBefore, existingMirrorsAfter);
        preservation["existing_mirrors_preserved"] = mirrorsPreserved;
        preservedOk = preservedOk && mirrorsPreserved;
        bool patternsPreserved = M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsBefore, existingPatternsAfter);
        preservation["existing_patterns_preserved"] = patternsPreserved;
        preservedOk = preservedOk && patternsPreserved;
        string ignoredHoleExecReason;
        bool holesPreserved = M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesBefore, existingHolesAfter, null, out ignoredHoleExecReason);
        preservation["existing_holes_preserved"] = holesPreserved;
        preservedOk = preservedOk && holesPreserved;

        ok = effectOk & preservedOk;

        if (plan.AffectedBodies.Count == 1)
        {
            coverageOk = Ug11ChamferSupport.F17Coverage(
                plan.AffectedBodies[0].Body, plan.EdgeBlendBox, plan.EdgeBlendInput,
                plan.F17OffsetJ, plan.F17OffsetK, out coverage);
        }
        else
        {
            coverageOk = false;
            coverage = new Dictionary<string, object>(StringComparer.Ordinal) { { "status", "MISMATCH" } };
        }

        Dictionary<string, object> ignoredSrcAssoc, ignoredSrcFrame;
        supportOk = ValidateAllM4SelectorSketches(state.Part, null,
            out support, out ignoredSrcAssoc, out ignoredSrcFrame);

        related = Ug11BooleanSupport.BooleanDefinitionsEqual(plan.ExistingBooleanDefinitionsBefore, existingBooleansAfter) &&
            Ug11ChamferSupport.ChamferDefinitionsEqual(plan.ExistingChamferDefinitionsBefore, existingChamfersAfter, false) &&
            Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(plan.ExistingEdgeBlendDefinitionsBefore, existingEdgeBlendsAfter, false) &&
            mirrorsPreserved && patternsPreserved && holesPreserved;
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
        plan.BodiesAfter = (List<object>)captured["bodies"];
        plan.FeaturesAfter = (List<object>)captured["features"];
        plan.AllBodySignaturesAfter = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
        plan.CurvesSignatureAfter = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);

        M3VerificationResult immediateVerify = VerifyChamferPlanCore(
            binding, state, plan, captured, plan.AllBodySignaturesAfter, true, false);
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

            HashSet<string> mirrorOutputTags = plan.ExistingMirrorsBefore == null
                ? new HashSet<string>(StringComparer.Ordinal)
                : plan.ExistingMirrorsBefore.OutputBodyTags;
            HashSet<string> patternOutputTags = plan.ExistingPatternsBefore == null
                ? new HashSet<string>(StringComparer.Ordinal)
                : plan.ExistingPatternsBefore.OutputBodyTags;
            HashSet<string> excludedOutputTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
                mirrorOutputTags, patternOutputTags);
            Dictionary<string, string> bodySigsNow = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
            Dictionary<string, string> expectedSigs = M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(
                plan.AllBodySignaturesBefore, excludedOutputTags);
            Dictionary<string, string> actualSigs = M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(
                bodySigsNow, excludedOutputTags);
            bool bodySignaturesRestored = StringDictionariesEqual(expectedSigs, actualSigs);
            diag["body_signatures_restored"] = bodySignaturesRestored;
            if (!bodySignaturesRestored)
            {
                diag["failed_check"] = "body_signatures_restored";
                Dictionary<string, object> sigDiff;
                Ug11ExtrudeSupport.BodyFingerprintsEqual(expectedSigs, actualSigs, out sigDiff);
                if (sigDiff != null) diag["body_signature_diff"] = sigDiff;
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            bool curvesRestored = String.Equals(plan.CurvesSignatureBefore,
                Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null), StringComparison.Ordinal);
            diag["curves_restored"] = curvesRestored;
            if (!curvesRestored)
            {
                diag["failed_check"] = "curves_restored";
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            bool expressionsRestored = String.Equals(M2Json.CanonicalText(plan.ExpressionsBefore),
                M2Json.CanonicalText(current["expressions"]), StringComparison.Ordinal);
            bool featuresRestored = String.Equals(M2Json.CanonicalText(plan.FeaturesBefore),
                M2Json.CanonicalText(current["features"]), StringComparison.Ordinal);
            bool sketchesRestored = Ug11InventoryRevision.SketchesEqualIgnoringTransientPlaneIds(
                plan.SketchesBefore, current["sketches"]);
            diag["expressions_restored"] = expressionsRestored;
            diag["features_restored"] = featuresRestored;
            diag["sketches_restored"] = sketchesRestored;
            if (!expressionsRestored || !featuresRestored || !sketchesRestored)
            {
                diag["failed_check"] = !expressionsRestored ? "expressions_restored"
                    : (!featuresRestored ? "features_restored" : "sketches_restored");
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            List<Ug11BodyMeasure> restoredBodies = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
            Dictionary<string, object> bodyMeasureEv;
            bool bodyMeasuresRestored = Ug11BooleanSupport.BooleanBodyMeasuresEqual(
                plan.BodyMeasuresBefore, restoredBodies, null, false, out bodyMeasureEv);
            diag["body_measures_restored"] = bodyMeasuresRestored;
            if (!bodyMeasuresRestored)
            {
                diag["failed_check"] = "body_measures_restored";
                if (bodyMeasureEv != null)
                {
                    Dictionary<string, object> bodyMeasureDiff = new Dictionary<string, object>(StringComparer.Ordinal);
                    object val;
                    if (bodyMeasureEv.TryGetValue("status", out val)) bodyMeasureDiff["status"] = val;
                    if (bodyMeasureEv.TryGetValue("body_count_before", out val)) bodyMeasureDiff["body_count_before"] = val;
                    if (bodyMeasureEv.TryGetValue("body_count_after", out val)) bodyMeasureDiff["body_count_after"] = val;
                    if (bodyMeasureEv.TryGetValue("tolerance", out val)) bodyMeasureDiff["tolerance"] = val;
                    if (bodyMeasureEv.TryGetValue("first_mismatch", out val)) bodyMeasureDiff["first_mismatch"] = val;
                    diag["body_measure_diff"] = bodyMeasureDiff;
                }
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            Ug11MirrorBaseline restoredMirrors = Ug11BoxEdgeSupport.CaptureMirrorBaseline(state.Session, state.Part);
            M2NxBridge.Ug11PatternBaseline restoredPatterns = M2NxBridge.Ug11FeaturePatternSupport.CapturePatternBaseline(state.Session, state.Part);
            M2NxBridge.Ug11HoleBaseline restoredHoles = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(state.Session, uf, state.Part);
            Dictionary<string, object> fpEv;
            Dictionary<string, string> restoredFingerprints =
                Ug11ExtrudeSupport.CaptureBodyFingerprints(state.Part, restoredBodies);
            bool fingerprintsRestored = M2NxBridge.Ug11FeaturePatternSupport.CompareFingerprintsWithPatternsAndMirrors(
                plan.BodyFingerprintsBefore, restoredFingerprints,
                plan.ExistingMirrorsBefore, restoredMirrors,
                plan.ExistingPatternsBefore, restoredPatterns,
                excludedOutputTags, out fpEv);
            diag["fingerprints_restored"] = fingerprintsRestored;
            if (!fingerprintsRestored)
            {
                diag["failed_check"] = "fingerprints_restored";
                if (fpEv != null) diag["fingerprint_diff"] = fpEv;
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            Dictionary<string, object> restoredBooleans =
                Ug11BooleanSupport.CaptureExistingBooleanDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
            bool booleanDefinitionsRestored = Ug11BooleanSupport.BooleanDefinitionsEqual(
                plan.ExistingBooleanDefinitionsBefore, restoredBooleans);
            diag["boolean_definitions_restored"] = booleanDefinitionsRestored;
            if (!booleanDefinitionsRestored)
            {
                diag["failed_check"] = "boolean_definitions_restored";
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            Dictionary<string, object> restoredChamfers =
                Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
            bool chamferDefinitionsRestored = Ug11ChamferSupport.ChamferDefinitionsEqual(
                plan.ExistingChamferDefinitionsBefore, restoredChamfers, false);
            diag["chamfer_definitions_restored"] = chamferDefinitionsRestored;
            if (!chamferDefinitionsRestored)
            {
                diag["failed_check"] = "chamfer_definitions_restored";
                plan.RollbackFailureEvidence = diag;
                return false;
            }
            Dictionary<string, object> restoredEdgeBlends =
                Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
            bool edgeBlendDefinitionsRestored = Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(
                plan.ExistingEdgeBlendDefinitionsBefore, restoredEdgeBlends, false);
            diag["edge_blend_definitions_restored"] = edgeBlendDefinitionsRestored;
            if (!edgeBlendDefinitionsRestored)
            {
                diag["failed_check"] = "edge_blend_definitions_restored";
                plan.RollbackFailureEvidence = diag;
                return false;
            }
            bool mirrorDefinitionsRestored = Ug11BoxEdgeSupport.MirrorBaselinesEqual(
                plan.ExistingMirrorsBefore, restoredMirrors);
            diag["mirror_definitions_restored"] = mirrorDefinitionsRestored;
            if (!mirrorDefinitionsRestored)
            {
                diag["failed_check"] = "mirror_definitions_restored";
                plan.RollbackFailureEvidence = diag;
                return false;
            }
            bool patternDefinitionsRestored = M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(
                plan.ExistingPatternsBefore, restoredPatterns);
            diag["pattern_definitions_restored"] = patternDefinitionsRestored;
            if (!patternDefinitionsRestored)
            {
                diag["failed_check"] = "pattern_definitions_restored";
                plan.RollbackFailureEvidence = diag;
                return false;
            }
            string ignoredHoleRbReason;
            bool holeDefinitionsRestored = M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(
                plan.ExistingHolesBefore, restoredHoles, null, out ignoredHoleRbReason);
            diag["hole_definitions_restored"] = holeDefinitionsRestored;
            if (!holeDefinitionsRestored)
            {
                diag["failed_check"] = "hole_definitions_restored";
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            bool dirtyPostRead = uf.Part.IsModified(state.Part.Tag);
            bool dirtyRestoredPostRead = dirtyPostRead == plan.DirtyBefore;
            diag["dirty_restored_post_read"] = dirtyRestoredPostRead;
            if (!dirtyRestoredPostRead)
            {
                diag["dirty_restored"] = false;
                diag["failed_check"] = "dirty_restored";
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
                diag["failed_check"] = "tags_restored";
                diag["tag_count_before"] = plan.ObjectTagsBefore == null ? 0 : plan.ObjectTagsBefore.Count;
                diag["tag_count_after"] = tagsPostRead == null ? 0 : tagsPostRead.Count;
                plan.RollbackFailureEvidence = diag;
                return false;
            }

            bool bindingSynced = state.Canonical != null &&
                String.Equals(state.Canonical, binding.CanonicalSnapshot, StringComparison.Ordinal) &&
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
            Dictionary<string, string> bodySigsNow = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
            string curvesNow = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);

            HashSet<string> bystanderMirrorTags = Ug11BoxEdgeSupport.BystanderMirrorTags(
                plan.ExistingMirrorsBefore, plan.TargetBodyTag, null, plan.AffectedBodies);
            HashSet<string> bystanderPatternTags = M2NxBridge.Ug11FeaturePatternSupport.BystanderPatternTags(
                plan.ExistingPatternsBefore, plan.TargetBodyTag, null, plan.AffectedBodies);
            HashSet<string> bystanderExcludedTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
                bystanderMirrorTags, bystanderPatternTags);
            bool snapshotMatches = String.Equals(canonicalNow, plan.CanonicalAfter, StringComparison.Ordinal) &&
                Ug11InventoryRevision.VolumesEqual(plan.VolumesAfter, volumesNow) &&
                NonTargetSessionSignaturesMatchAfter(
                    M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.AllBodySignaturesAfter, bystanderExcludedTags),
                    M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodySigsNow, bystanderExcludedTags),
                    plan.AffectedBodies) &&
                String.Equals(plan.CurvesSignatureAfter, curvesNow, StringComparison.Ordinal);

            return VerifyChamferPlanCore(binding, state, plan, captured, bodySigsNow, snapshotMatches, true);
        }
        catch (Ug11ChamferBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("chamfer verification readback cleanup failed", ex);
        }
        catch (Ug11EdgeBlendBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("chamfer verification edge blend readback cleanup failed", ex);
        }
        catch (Ug11BooleanBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("chamfer verification Boolean readback cleanup failed", ex);
        }
        catch (M2NxBridge.Ug11FeatureMirrorBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("chamfer verification mirror readback cleanup failed", ex);
        }
        catch (M2NxBridge.Ug11FeaturePatternBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("chamfer verification pattern readback cleanup failed", ex);
        }
        catch (M2NxBridge.Ug11HoleBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown("chamfer verification hole readback cleanup failed", ex);
        }
        catch (V2SketchProfileAnalyzer.SectionCleanupException)
        {
            unknownAlreadyThrown = true;
            throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                "verification Section analysis did not restore the work part");
        }
        catch (F12BodyGeometrySnapshot.CleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown(
                "chamfer geometry audit cleanup failed", ex);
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
        Dictionary<string, string> bodySigsNow,
        bool snapshotMatches,
        bool allowFreshVerifyRoundoff)
    {
        Feature chamferFeature = null;
        try { chamferFeature = Ug11P2ReadSupport.FindFeature(state.Part, plan.FeatureId); }
        catch { }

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

        List<Ug11BodyMeasure> bodiesNow = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
        Dictionary<string, string> bodyFingerprintsNow = Ug11ExtrudeSupport.CaptureBodyFingerprints(state.Part, bodiesNow);

        HashSet<string> affectedTagSet = Ug11BooleanSupport.BodyMeasureTagSet(plan.AffectedBodies);
        Dictionary<string, object> bodyMeasureEv;
        bool bodiesMatchExecute = Ug11BooleanSupport.BooleanBodyMeasuresEqual(
            plan.BodyMeasuresAfter, bodiesNow, affectedTagSet, allowFreshVerifyRoundoff, out bodyMeasureEv);

        List<Ug11BodyMeasure> affectedBodiesNow = null;
        if (chamferFeature != null)
        {
            try { affectedBodiesNow = Ug11ExtrudeSupport.ResolveAffectedBodies(bodiesNow, chamferFeature); }
            catch { affectedBodiesNow = null; }
        }
        Dictionary<string, object> affectedBodyEv;
        bool affectedBodiesMatch = Ug11ExtrudeSupport.AffectedBodiesMatch(
            plan.AffectedBodies, affectedBodiesNow, out affectedBodyEv);

        Ug11MirrorBaseline existingMirrorsNow = Ug11BoxEdgeSupport.TryCaptureMirrorBaseline(
            state.Session, state.Part, IsAnalysisStateUnknownException);
        M2NxBridge.Ug11PatternBaseline existingPatternsNow = M2NxBridge.Ug11FeaturePatternSupport.TryCapturePatternBaseline(
            state.Session, state.Part, IsAnalysisStateUnknownException);
        HashSet<string> bystanderMirrorTags = Ug11BoxEdgeSupport.BystanderMirrorTags(
            plan.ExistingMirrorsBefore, plan.TargetBodyTag, null, affectedBodiesNow ?? plan.AffectedBodies);
        HashSet<string> bystanderPatternTags = M2NxBridge.Ug11FeaturePatternSupport.BystanderPatternTags(
            plan.ExistingPatternsBefore, plan.TargetBodyTag, null, affectedBodiesNow ?? plan.AffectedBodies);
        HashSet<string> bystanderExcludedTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
            bystanderMirrorTags, bystanderPatternTags);

        Dictionary<string, object> fingerprintEv;
        bool fingerprintsMatch;
        if (allowFreshVerifyRoundoff)
        {
            bool fingerprintsExactlyMatch;
            List<string> roundoffAcceptedBodyTags;
            List<object> acceptedRoundoffDiffs;
            int acceptedRoundoffDiffCount, omittedAcceptedRoundoffDiffCount;
            fingerprintsMatch = Ug11RevolveSupport.F13AffectedBodyFingerprintsMatch(
                M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodyFingerprintsAfter, bystanderExcludedTags),
                M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodyFingerprintsNow, bystanderExcludedTags),
                plan.AffectedBodies, affectedBodiesNow,
                out fingerprintEv, out fingerprintsExactlyMatch,
                out roundoffAcceptedBodyTags, out acceptedRoundoffDiffs,
                out acceptedRoundoffDiffCount, out omittedAcceptedRoundoffDiffCount);
            if (!fingerprintsExactlyMatch)
                Ug11RevolveSupport.AddF13FingerprintCanonicalDiffEvidence(
                    M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodyFingerprintsAfter, bystanderExcludedTags),
                    M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodyFingerprintsNow, bystanderExcludedTags),
                    roundoffAcceptedBodyTags, acceptedRoundoffDiffs,
                    acceptedRoundoffDiffCount, omittedAcceptedRoundoffDiffCount, fingerprintEv);
            Dictionary<string, object> mirrorFpEv;
            bool bystanderMirrorFpOk = Ug11BoxEdgeSupport.CompareSelectedMirrorPrints(
                plan.ExistingMirrorsAfter, existingMirrorsNow, bystanderMirrorTags, out mirrorFpEv);
            if (bystanderMirrorTags.Count > 0) fingerprintEv["bystander_mirrors"] = mirrorFpEv;
            Dictionary<string, object> patternFpEv;
            bool bystanderPatternFpOk = M2NxBridge.Ug11FeaturePatternSupport.CompareSelectedPatternPrints(
                plan.ExistingPatternsAfter, existingPatternsNow, bystanderPatternTags, out patternFpEv);
            if (bystanderPatternTags.Count > 0) fingerprintEv["bystander_patterns"] = patternFpEv;
            fingerprintsMatch = fingerprintsMatch && bystanderMirrorFpOk && bystanderPatternFpOk;
        }
        else
        {
            fingerprintsMatch = M2NxBridge.Ug11FeaturePatternSupport.CompareFingerprintsWithPatternsAndMirrors(
                plan.BodyFingerprintsAfter, bodyFingerprintsNow,
                plan.ExistingMirrorsAfter, existingMirrorsNow,
                plan.ExistingPatternsAfter, existingPatternsNow,
                bystanderExcludedTags, out fingerprintEv);
        }

        Dictionary<string, object> actualOutputGeometry = null;
        if (affectedBodiesNow != null && affectedBodiesNow.Count > 0)
            actualOutputGeometry = Ug11RevolveSupport.CaptureF13RevolveOutputGeometry(state.Part, affectedBodiesNow);
        Dictionary<string, object> outputGeometryCompEv;
        bool outputGeometryMatches = Ug11BooleanSupport.BooleanOutputGeometryEqual(
            plan.ChamferGeometry, actualOutputGeometry, allowFreshVerifyRoundoff, out outputGeometryCompEv);
        Dictionary<string, object> geomUsableEv;
        bool geomUsable = Ug11RevolveSupport.F13RevolveOutputGeometryUsable(actualOutputGeometry, out geomUsableEv);

        Dictionary<string, object> coverageEv;
        bool coverageOk;
        if (affectedBodiesNow != null && affectedBodiesNow.Count == 1)
        {
            coverageOk = Ug11ChamferSupport.F17Coverage(
                affectedBodiesNow[0].Body, plan.EdgeBlendBox, plan.EdgeBlendInput,
                plan.F17OffsetJ, plan.F17OffsetK, out coverageEv);
        }
        else
        {
            coverageOk = false;
            coverageEv = new Dictionary<string, object>(StringComparer.Ordinal) { { "status", "MISMATCH" } };
        }

        bool definitionOk = definition != null &&
            Ug11ChamferSupport.ChamferDefinitionMatches(
                plan.ChamferRequest, plan.EdgeBlendTags[0], plan.F17Reverse, definition) &&
            Ug11ChamferSupport.RawChamferDefinitionsEqual(plan.ChamferDefinition, definition);

        Dictionary<string, object> effectEv;
        bool effectOk = Ug11ChamferSupport.ChamferBodyEffectMatches(
            plan.BodyMeasuresBefore, plan.TargetBodyId, plan.TargetBodyTag,
            plan.EdgeBlendInput, plan.F17OffsetJ, plan.F17OffsetK,
            affectedBodiesNow, bodiesNow,
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodyFingerprintsBefore, bystanderExcludedTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodyFingerprintsNow, bystanderExcludedTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.AllBodySignaturesBefore, bystanderExcludedTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodySigsNow, bystanderExcludedTags),
            out effectEv);
        Dictionary<string, object> mirrorEffectEv;
        bool bystanderMirrorsEffectOk = Ug11BoxEdgeSupport.CompareSelectedMirrorPrints(
            plan.ExistingMirrorsBefore, existingMirrorsNow, bystanderMirrorTags, out mirrorEffectEv);
        if (bystanderMirrorTags.Count > 0) effectEv["bystander_mirrors"] = mirrorEffectEv;
        Dictionary<string, object> patternEffectEv;
        bool bystanderPatternsEffectOk = M2NxBridge.Ug11FeaturePatternSupport.CompareSelectedPatternPrints(
            plan.ExistingPatternsBefore, existingPatternsNow, bystanderPatternTags, out patternEffectEv);
        if (bystanderPatternTags.Count > 0) effectEv["bystander_patterns"] = patternEffectEv;
        effectOk = effectOk && bystanderMirrorsEffectOk && bystanderPatternsEffectOk;

        Dictionary<string, object> existingBooleansNow = null;
        try
        {
            existingBooleansNow = Ug11BooleanSupport.CaptureExistingBooleanDefinitions(
                state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
        }
        catch (Exception ex)
        {
            if (IsAnalysisStateUnknownException(ex)) throw;
            existingBooleansNow = null;
        }

        Dictionary<string, object> existingChamfersNow = null;
        try
        {
            existingChamfersNow = Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(
                state.Part, plan.FeatureId, "M3_ANALYSIS_STATE_UNKNOWN");
        }
        catch (Exception ex)
        {
            if (IsAnalysisStateUnknownException(ex)) throw;
            existingChamfersNow = null;
        }
        Dictionary<string, object> existingEdgeBlendsNow = null;
        try
        {
            existingEdgeBlendsNow = Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(
                state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
        }
        catch (Exception ex)
        {
            if (IsAnalysisStateUnknownException(ex)) throw;
            existingEdgeBlendsNow = null;
        }

        string curvesNow = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
        Dictionary<string, object> preservationEv;
        bool preservationOk = Ug11ChamferSupport.PreExistingModelStatePreserved(
            plan.TargetBodyId, plan.FeatureId, chamferFeature, definition, plan.AffectedBodyIds,
            plan.ExpressionsBefore, (List<object>)captured["expressions"],
            plan.FeaturesBefore, (List<object>)captured["features"],
            plan.SketchesBefore, (List<object>)captured["sketches"],
            plan.CurvesSignatureBefore, curvesNow,
            plan.ExistingBooleanDefinitionsBefore, existingBooleansNow,
            plan.ExistingChamferDefinitionsBefore, existingChamfersNow,
            plan.ExistingEdgeBlendDefinitionsBefore, existingEdgeBlendsNow,
            out preservationEv);
        bool curvesMatchExecuteAndPrepare =
            String.Equals(plan.CurvesSignatureBefore, curvesNow, StringComparison.Ordinal) &&
            String.Equals(plan.CurvesSignatureAfter, curvesNow, StringComparison.Ordinal);
        bool existingBooleansMatchExecute = Ug11BooleanSupport.BooleanDefinitionsEqual(
            plan.ExistingBooleanDefinitionsAfter, existingBooleansNow);
        bool existingChamfersMatchExecute = Ug11ChamferSupport.ChamferDefinitionsEqual(
            plan.ExistingChamferDefinitionsAfter, existingChamfersNow, false);
        bool existingEdgeBlendsMatchExecute = Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(
            plan.ExistingEdgeBlendDefinitionsAfter, existingEdgeBlendsNow, false);
        bool existingMirrorsPreserved =
            Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsBefore, existingMirrorsNow) &&
            Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsAfter, existingMirrorsNow);
        bool existingPatternsPreserved =
            M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsBefore, existingPatternsNow) &&
            M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsAfter, existingPatternsNow);
        M2NxBridge.Ug11HoleBaseline existingHolesNow = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(
            state.Session, UFSession.GetUFSession(), state.Part);
        string ignoredHoleVerifyBeforeReason, ignoredHoleVerifyAfterReason;
        bool existingHolesPreserved =
            M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesBefore, existingHolesNow, null, out ignoredHoleVerifyBeforeReason) &&
            M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesAfter, existingHolesNow, null, out ignoredHoleVerifyAfterReason);
        preservationEv["complete_part_curve_inventory_matches_execute_and_prepare"] = curvesMatchExecuteAndPrepare;
        preservationEv["existing_booleans_match_execute"] = existingBooleansMatchExecute;
        preservationEv["existing_chamfers_match_execute"] = existingChamfersMatchExecute;
        preservationEv["existing_edge_blends_match_execute"] = existingEdgeBlendsMatchExecute;
        preservationEv["existing_mirrors_preserved"] = existingMirrorsPreserved;
        preservationEv["existing_patterns_preserved"] = existingPatternsPreserved;
        preservationEv["existing_holes_preserved"] = existingHolesPreserved;
        preservationOk = preservationOk && curvesMatchExecuteAndPrepare &&
            existingBooleansMatchExecute && existingChamfersMatchExecute && existingEdgeBlendsMatchExecute &&
            existingMirrorsPreserved && existingPatternsPreserved && existingHolesPreserved;

        List<object> m4Associations;
        Dictionary<string, object> ignoredSrcAssoc, ignoredSrcFrame;
        bool supportOk = ValidateAllM4SelectorSketches(state.Part, null,
            out m4Associations, out ignoredSrcAssoc, out ignoredSrcFrame);

        bool featurePresent = chamferFeature != null && Ug11P2ReadSupport.FeaturePresent(state.Part, plan.FeatureId);

        bool modelPreservationOk = preservationOk && fingerprintsMatch && affectedBodiesMatch;
        bool geometryOk = outputGeometryMatches && geomUsable && coverageOk && fingerprintsMatch && affectedBodiesMatch;
        bool bodiesOk = bodiesMatchExecute && affectedBodiesMatch && fingerprintsMatch && outputGeometryMatches && effectOk;
        bool historyOk = snapshotMatches && featurePresent && preservationOk && definitionOk;

        Dictionary<string, object> geometryEvidence = new Dictionary<string, object>(coverageEv, StringComparer.Ordinal);
        geometryEvidence["matches_execute"] = outputGeometryMatches;
        geometryEvidence["result_geometry_comparison"] = outputGeometryCompEv;
        geometryEvidence["result_geometry_usable"] = geomUsableEv;
        geometryEvidence["body_geometry_fingerprints_match_execute"] = fingerprintEv;
        geometryEvidence["affected_body_set_matches_execute"] = affectedBodyEv;

        Dictionary<string, object> bodyEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "body_measurements_match_execute", bodyMeasureEv },
            { "body_geometry_fingerprints_match_execute", fingerprintEv },
            { "affected_body_set_matches_execute", affectedBodyEv },
            { "result_geometry_matches_execute", outputGeometryMatches },
            { "body_inventory", Ug11ExtrudeSupport.BodyMeasureRecords(bodiesNow, null) },
            { "affected_bodies", Ug11ExtrudeSupport.BodyMeasureRecords(affectedBodiesNow, null) }
        };
        Dictionary<string, object> historyEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "matches_execute", historyOk },
            { "expected_feature_id", plan.FeatureId },
            { "feature_present", featurePresent },
            { "snapshot_matches_execute", snapshotMatches }
        };
        Dictionary<string, object> supportEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "associations", m4Associations }
        };

        // Exact 7 check keys expected by BridgeServer.M3VerificationChecksPassed for "create_chamfer".
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        checks.Add("chamfer_definition", MakeCheck(definitionOk, definition));
        checks.Add("model_preservation", MakeCheck(modelPreservationOk, preservationEv));
        checks.Add("body_effect", MakeCheck(effectOk, effectEv));
        checks.Add("geometry", MakeCheck(geometryOk, geometryEvidence));
        checks.Add("bodies", MakeCheck(bodiesOk, bodyEvidence));
        checks.Add("history", MakeCheck(historyOk, historyEvidence));
        checks.Add("support_associations", MakeCheck(supportOk, supportEvidence));

        bool verified = definitionOk && modelPreservationOk && effectOk &&
            geometryOk && bodiesOk && historyOk && supportOk;
        Dictionary<string, object> result = BuildChamferResult(
            binding, plan, definition, affectedBodiesNow ?? new List<Ug11BodyMeasure>(), actualOutputGeometry);
        result["coverage"] = coverageEv;
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Fresh chamfer definition, output or preservation differs."
        };
    }

    private static Dictionary<string, object> BuildChamferResult(
        M2ModelBinding binding,
        Ug11ChamferPlan plan,
        Dictionary<string, object> definition,
        List<Ug11BodyMeasure> affected,
        Dictionary<string, object> geometry)
    {
        List<string> ids = new List<string>();
        if (affected != null)
            foreach (Ug11BodyMeasure body in affected) ids.Add(body.Id);
        ids.Sort(StringComparer.Ordinal);
        int j = (plan.EdgeBlendInput[0].Axis + 1) % 3;
        int k = (plan.EdgeBlendInput[0].Axis + 2) % 3;
        string[] axes = new string[] { "x", "y", "z" };
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "kind", "create_chamfer" },
            { "feature_id", plan.FeatureId },
            { "body_id", ids.Count == 1 ? ids[0] : null },
            { "body_ids", Ug11P2ReadSupport.ObjectStrings(ids) },
            { "bodies", Ug11ExtrudeSupport.BodyMeasureRecords(affected, null) },
            { "target_body_id", plan.TargetBodyId },
            { "edge_ids", (string[])plan.ChamferRequest.EdgeIds.Clone() },
            { "mode", plan.ChamferRequest.Mode },
            { "reference_axis", plan.ChamferRequest.ReferenceAxis },
            { "second_axis", axes[plan.ChamferRequest.ReferenceAxis == axes[j] ? k : j] },
            { "distance_mm", plan.ChamferRequest.DistanceMm },
            { "second_offset_mm", plan.ChamferRequest.ReferenceAxis == axes[j] ? plan.F17OffsetK : plan.F17OffsetJ },
            { "offset_j_mm", plan.F17OffsetJ },
            { "offset_k_mm", plan.F17OffsetK },
            { "j_axis", j },
            { "k_axis", k },
            { "correction_count", plan.F17Corrected ? 1 : 0 },
            { "reverse_before", plan.F17ReverseBefore },
            { "reverse_after", plan.F17Reverse },
            { "swapped_pre_correction_coverage", plan.F17SwappedCoverage },
            { "pre_correction_geometry", plan.F17PreCorrectionGeometry },
            { "pre_correction_definition", plan.F17PreCorrectionDefinition },
            { "native_definition", definition },
            { "result_geometry", geometry },
            { "revision_id", binding == null ? null : binding.RevisionId }
        };
    }
#endif
}
