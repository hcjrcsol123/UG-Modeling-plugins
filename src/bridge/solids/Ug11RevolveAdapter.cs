using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

public sealed partial class M2OpenModelAdapter
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    : IM3RevolveOperationAdapter
#endif
{
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    private sealed class Ug11RevolvePlan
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
        internal Dictionary<string, string> BodySignaturesBefore;
        internal string CurvesSignatureBefore;
        internal HashSet<Tag> ObjectTagsBefore;

        internal M3RevolveRequest Request;
        internal Sketch SourceSketch;
        internal string SketchId;
        internal Dictionary<string, object> SourceSketchBefore;
        internal Body TargetBody;
        internal string TargetBodyId;
        internal string TargetBodyTag;
        internal Dictionary<string, object> ProfileAnalysis;
        internal string ExpectedInputDomainFingerprint;
        internal double AxisPlaneResidualMm;
        internal double AxisNormalDot;
        internal List<Ug11BodyMeasure> RevolveBodiesBefore;
        internal Dictionary<string, string> BodyFingerprintsBefore;
        internal Dictionary<string, object> ExistingChamferDefinitionsBefore;
        internal Dictionary<string, object> ExistingEdgeBlendDefinitionsBefore;
        internal Ug11MirrorBaseline ExistingMirrorsBefore;
        internal Ug11MirrorBaseline ExistingMirrorsAfter;
        internal M2NxBridge.Ug11PatternBaseline ExistingPatternsBefore;
        internal M2NxBridge.Ug11PatternBaseline ExistingPatternsAfter;
        internal M2NxBridge.Ug11HoleBaseline ExistingHolesBefore;
        internal M2NxBridge.Ug11HoleBaseline ExistingHolesAfter;

        internal bool SourceSketchIsM4;
        internal bool SourceSketchIsM4CutOnSupportBody;
        internal bool SourceSketchM4CutAttrPresentBefore;
        internal string SourceSketchM4CutAttrRawBefore;

        internal Feature CreatedFeature;
        internal string FeatureId;
        internal string AxisTag;
        internal string AxisPointTag;
        internal string AxisDirectionTag;
        internal double NativeStartAngleDeg;
        internal double NativeEndAngleDeg;
        internal Dictionary<string, object> RevolveSectionEvidence;
        internal Dictionary<string, object> RevolveDefinitionEvidence;
        internal Dictionary<string, object> RevolveOutputGeometry;
        internal Dictionary<string, object> RevolvePreservationEvidence;
        internal Dictionary<string, object> BodyEffectEvidence;
        internal Dictionary<string, object> ExecutionFailureEvidence;
        internal List<Ug11BodyMeasure> RevolveBodiesAfter;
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
        internal Dictionary<string, string> BodySignaturesAfter;
        internal string CurvesSignatureAfter;
        internal M3ExecutionResult ExecutionResult;
    }

    public M3PlanSnapshot PrepareRevolve(M2ModelBinding binding, M3RevolveRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        if (request == null || String.IsNullOrWhiteSpace(request.SketchId))
            throw new M2ModelException("INVALID_REQUEST", "M3 Revolve requires sketch_id");
        return Ug11Preparation(binding, delegate
        {
            M3RevolveRequest normalized = Ug11RevolveSupport.NormalizeAndValidateRequest(request);
            Dictionary<string, object> captured;
            State state = Ug11PrepareState(binding, normalized.RevisionId, out captured);

            Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, normalized.SketchId);
            if (sketch.Feature == null || sketch.Feature.IsOccurrence ||
                sketch.Feature.OwningPart == null || sketch.Feature.OwningPart.Tag != state.Part.Tag)
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "Revolve requires a native work-part Sketch feature");

            Dictionary<string, object> profileAnalysis;
            try
            {
                profileAnalysis = V2SketchProfileAnalyzer.AnalyzeF12WholeSketchSection(state.Part, sketch);
            }
            catch (V2SketchProfileAnalyzer.SectionCleanupException)
            {
                throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                    "F12 temporary Section analysis could not prove that the Work Part was restored");
            }
            if (!Ug11ExtrudeSupport.IsWholeSketchSectionVerified(profileAnalysis))
            {
                object failureValue;
                string reason = profileAnalysis != null && profileAnalysis.TryGetValue("failure_reason", out failureValue)
                    ? Convert.ToString(failureValue, CultureInfo.InvariantCulture)
                    : "whole-sketch profile analysis did not verify";
                throw new M2ModelException("UNSUPPORTED_PROFILE",
                    "Revolve whole-sketch profile is invalid or could not be verified: " + reason);
            }
            int openChains = Ug11ExtrudeSupport.ReadProfileCount(profileAnalysis, "open_component_count");
            int closedLoops = Ug11ExtrudeSupport.ReadProfileCount(profileAnalysis, "valid_closed_component_count");
            if (normalized.ProfileOutput == "solid" && (openChains > 0 || closedLoops <= 0))
                throw new M2ModelException("UNSUPPORTED_PROFILE",
                    "Solid Revolve requires only valid closed whole-sketch profile loops; open curves require explicit sheet output.");
            if (openChains + closedLoops <= 0)
                throw new M2ModelException("UNSUPPORTED_PROFILE",
                    "Revolve requires at least one valid active non-reference curve profile.");

            Dictionary<string, object> axisPlaneEvidence;
            if (!Ug11RevolveSupport.AxisInSketchPlane(sketch, normalized, out axisPlaneEvidence))
                throw new M2ModelException("REVOLVE_AXIS_NOT_IN_SKETCH_PLANE",
                    "The requested world-space Revolve axis line must lie in the selected Sketch plane.");

            Body target = null;
            string targetId = null;
            string targetTag = null;
            if (normalized.Mode != "create")
            {
                target = Ug11P2ReadSupport.FindBody(state.Part, normalized.TargetBodyId);
                if (!target.IsSolidBody)
                    throw new M2ModelException("UNSUPPORTED_BODY", "boolean Revolve target must identify one solid body");
                targetId = Ug11P2ReadSupport.RequiredJournalId(target, "Revolve target body");
                targetTag = target.Tag.ToString();
            }

            Dictionary<string, double?> volumesBefore;
            string canonicalBefore = Ug11InventoryRevision.SemanticProjection(captured, out volumesBefore);
            UFSession uf = UFSession.GetUFSession();

            Ug11RevolvePlan plan = new Ug11RevolvePlan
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
                BodySignaturesBefore = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part),
                CurvesSignatureBefore = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null),
                ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf),
                Request = Ug11RevolveSupport.CloneRequest(normalized),
                SourceSketch = sketch,
                SketchId = Ug11P2ReadSupport.RequiredJournalId(sketch, "Revolve source Sketch"),
                TargetBody = target,
                TargetBodyId = targetId,
                TargetBodyTag = targetTag,
                ProfileAnalysis = profileAnalysis,
                ExpectedInputDomainFingerprint = Ug11ExtrudeSupport.GetProfileFingerprint(
                    profileAnalysis, "input_geometry_domain_fingerprint"),
                AxisPlaneResidualMm = Ug11RevolveSupport.ReadFiniteDouble(axisPlaneEvidence, "axis_plane_residual_mm"),
                AxisNormalDot = Ug11RevolveSupport.ReadFiniteDouble(axisPlaneEvidence, "axis_direction_normal_dot")
            };
            plan.Request.FeatureName = request.FeatureName;

            string sourceM4Selector = Ug11P2ReadSupport.ReadStringAttribute(sketch.Feature, Ug11P2ReadSupport.M4SelectorAttribute);
            string sourceM4Body = Ug11P2ReadSupport.ReadStringAttribute(sketch.Feature, Ug11P2ReadSupport.M4BodyAttribute);
            plan.SourceSketchIsM4 = !String.IsNullOrWhiteSpace(sourceM4Selector) && !String.IsNullOrWhiteSpace(sourceM4Body);
            bool m4CutPresentBefore;
            string m4CutRawBefore;
            Ug11P2ReadSupport.TryReadM4CutAttributeRaw(sketch.Feature, out m4CutPresentBefore, out m4CutRawBefore);
            plan.SourceSketchM4CutAttrPresentBefore = m4CutPresentBefore;
            plan.SourceSketchM4CutAttrRawBefore = m4CutRawBefore;

            plan.SourceSketchBefore = Ug11P2ReadSupport.BuildSketchDetail(
                state.Part, sketch, state.Part.PartUnits.ToString(), null, "M3_ANALYSIS_STATE_UNKNOWN");
            plan.RevolveBodiesBefore = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
            plan.ExistingChamferDefinitionsBefore = Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(
                state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
            plan.ExistingEdgeBlendDefinitionsBefore = Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(
                state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN");
            plan.ExistingMirrorsBefore = Ug11BoxEdgeSupport.CaptureMirrorBaseline(state.Session, state.Part);
            plan.ExistingPatternsBefore = M2NxBridge.Ug11FeaturePatternSupport.CapturePatternBaseline(state.Session, state.Part);
            plan.ExistingHolesBefore = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(state.Session, UFSession.GetUFSession(), state.Part);
            try
            {
                plan.BodyFingerprintsBefore = Ug11ExtrudeSupport.CaptureBodyFingerprints(
                    state.Part, plan.RevolveBodiesBefore);
            }
            catch (Exception ex)
            {
                Ug11ExtrudeSupport.ThrowIfAnalysisStateUnknown(ex,
                    "F12 body signature capture could not prove Revolve preparation was read-only");
                throw;
            }

            double nativeStart, nativeEnd;
            Ug11RevolveSupport.ComputeNativeAngles(normalized, out nativeStart, out nativeEnd);
            Dictionary<string, object> publicView = new Dictionary<string, object>(StringComparer.Ordinal);
            publicView.Add("kind", "create_revolve");
            publicView.Add("revision_id", binding.RevisionId);
            publicView.Add("sketch_id", plan.SketchId);
            publicView.Add("mode", normalized.Mode);
            publicView.Add("profile_output", normalized.ProfileOutput);
            publicView.Add("axis_point_mm", Ug11P2ReadSupport.NumberList(normalized.AxisPointMm));
            publicView.Add("axis_direction", Ug11P2ReadSupport.NumberList(normalized.AxisDirection));
            publicView.Add("native_axis_direction", Ug11P2ReadSupport.NumberList(Ug11RevolveSupport.ComputeNativeDirection(normalized)));
            publicView.Add("start_angle_deg", Ug11P2ReadSupport.CleanZero(normalized.StartAngleDeg));
            publicView.Add("end_angle_deg", Ug11P2ReadSupport.CleanZero(normalized.EndAngleDeg));
            publicView.Add("signed_span_deg", Ug11P2ReadSupport.CleanZero(normalized.EndAngleDeg - normalized.StartAngleDeg));
            publicView.Add("native_start_angle_deg", Ug11P2ReadSupport.CleanZero(nativeStart));
            publicView.Add("native_end_angle_deg", Ug11P2ReadSupport.CleanZero(nativeEnd));
            publicView.Add("axis_plane", axisPlaneEvidence);
            publicView.Add("profile_analysis", profileAnalysis);
            publicView.Add("target_body_id", targetId);
            publicView.Add("target_body_before", targetId == null
                ? null : Ug11ExtrudeSupport.FindBodyMeasure(plan.RevolveBodiesBefore, targetId).PublicRecord);
            publicView.Add("non_target_bodies_before", Ug11ExtrudeSupport.BodyMeasureRecords(plan.RevolveBodiesBefore, targetId));

            return new M3PlanSnapshot
            {
                Kind = "create_revolve",
                RevisionId = binding.RevisionId,
                SketchId = plan.SketchId,
                PublicView = publicView,
                AdapterState = plan
            };
        });
    }

    private M3ExecutionResult ExecuteUg11RevolvePlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11RevolvePlan plan = prepared == null ? null : prepared.AdapterState as Ug11RevolvePlan;
        if (prepared == null || plan == null || plan.Request == null || prepared.Kind != "create_revolve")
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = "INVALID_PLAN",
                ErrorMessage = "Revolve plan does not contain retained UG11 F13 adapter state"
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
                ErrorMessage = "could not read dirty state before Revolve execution (" + ex.GetType().Name + ")"
            };
        }
        if (plan.Applied || !String.Equals(plan.RevisionId, prepared.RevisionId, StringComparison.Ordinal))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "Revolve plan has already been applied or belongs to another revision"
            };
        if (state.Session.ActiveSketch != null)
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "NX_BUSY",
                ErrorMessage = "an active Sketch must be ended before creating a Revolve"
            };

        M3ExecutionResult preflightFailure = PreflightRevolveBeforeTransaction(binding, state, plan, dirtyBeforeExecute);
        if (preflightFailure != null)
            return preflightFailure;

        plan.VerifiedAppliedRevision = null;
        plan.VerifiedRollbackRevision = null;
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
                        "could not establish Revolve transaction baseline (" + ex.GetType().Name + ")");
                }
                return true;
            },
            delegate
            {
                Session.UndoMarkId stepMark = state.Session.SetUndoMark(
                    Session.MarkVisibility.Invisible, "UG11 F13 native Revolve step update");
                Exception executionError = null;
                try
                {
                    resultEvidence = ExecuteRevolveCore(state, plan, stepMark);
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
                        string message = "failed to delete Revolve step undo mark (" + deleteEx.GetType().Name + ")";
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
                    return VerifyImmediateAppliedRevolve(binding, state, plan, resultEvidence);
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
                return VerifyRevolveRollbackRestored(binding, state, plan);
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
        }
        else if (String.Equals(outcome.State, "UNKNOWN", StringComparison.Ordinal))
        {
            if (String.Equals(outcome.ErrorCode, "OPERATION_OUTCOME_UNKNOWN", StringComparison.Ordinal))
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
        }
        else if (String.Equals(outcome.State, "ROLLED_BACK", StringComparison.Ordinal))
        {
            if (outcome.Result == null)
                outcome.Result = new Dictionary<string, object>(StringComparer.Ordinal);
            if (plan.ExecutionFailureEvidence != null)
                outcome.Result["operation_diagnostics"] = plan.ExecutionFailureEvidence;
            object rawNxCode = null;
            object rawExType = null;
            string exceptionCode = rawModelCode as string;
            if (String.IsNullOrEmpty(exceptionCode) && outcome.Result.TryGetValue("nx_error_code", out rawNxCode))
                exceptionCode = rawNxCode as string;
            if (String.IsNullOrEmpty(exceptionCode) && outcome.Result.TryGetValue("exception_type", out rawExType))
                exceptionCode = rawExType as string;
            if (!String.IsNullOrEmpty(exceptionCode))
                outcome.Result["operation_exception_code"] = exceptionCode;

            try
            {
                Dictionary<string, object> revAdvance = AdvanceVerifiedUg11RevolveRollbackRevision(binding, state, plan);
                outcome.Result["rollback_revision_advance"] = revAdvance;
                outcome.RevisionId = binding.RevisionId;
                outcome.ErrorCode = "M3_OPERATION_ROLLED_BACK";
            }
            catch (Exception ex)
            {
                outcome.Result["rollback_revision_advance_error"] = ex.GetType().Name;
                outcome.State = "UNKNOWN";
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
                outcome.ErrorMessage = "NX model restoration was verified, but the Revolve rollback revision could not be advanced safely";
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

    private M3ExecutionResult PreflightRevolveBeforeTransaction(M2ModelBinding binding, State state,
        Ug11RevolvePlan plan, bool dirtyBefore)
    {
        UFSession uf = UFSession.GetUFSession();
        M3ExecutionResult result = null;
        try
        {
            result = PreflightRevolveBeforeTransactionCore(binding, state, plan);
        }
        catch (M2ModelException ex)
        {
            if (String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
                result = new M3ExecutionResult
                {
                    State = "UNKNOWN",
                    RevisionId = binding.RevisionId,
                    ErrorCode = ex.Code,
                    ErrorMessage = ex.Message
                };
            else if (String.Equals(ex.Code, "SKETCH_NOT_FOUND", StringComparison.Ordinal) ||
                String.Equals(ex.Code, "AMBIGUOUS_SKETCH", StringComparison.Ordinal) ||
                String.Equals(ex.Code, "BODY_NOT_FOUND", StringComparison.Ordinal) ||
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
            if (ex is F12BodyGeometrySnapshot.CleanupException || ex is V2SketchProfileAnalyzer.SectionCleanupException ||
                ex is M2NxBridge.Ug11FeaturePatternBuilderCleanupException ||
                ex is M2NxBridge.Ug11HoleBuilderCleanupException || IsAnalysisStateUnknownException(ex))
                result = new M3ExecutionResult
                {
                    State = "UNKNOWN",
                    RevisionId = binding.RevisionId,
                    ErrorCode = "M3_ANALYSIS_STATE_UNKNOWN",
                    ErrorMessage = "F12 body signature read could not prove the model state before Revolve execution (" + ex.GetType().Name + ")"
                };
            else
                result = new M3ExecutionResult
                {
                    State = "UNCHANGED",
                    RevisionId = binding.RevisionId,
                    ErrorCode = "MODEL_READ_FAILED",
                    ErrorMessage = "could not refresh model state before Revolve execution (" + ex.GetType().Name + ")"
                };
        }
        finally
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
                if (result == null || !String.Equals(result.State, "UNKNOWN", StringComparison.Ordinal))
                {
                    result = new M3ExecutionResult
                    {
                        State = "UNKNOWN",
                        RevisionId = binding.RevisionId,
                        ErrorCode = "M3_ANALYSIS_STATE_UNKNOWN",
                        ErrorMessage = "Revolve preflight read changed or could not confirm Work Part dirty state"
                    };
                }
            }
        }
        return result;
    }

    private M3ExecutionResult PreflightRevolveBeforeTransactionCore(M2ModelBinding binding, State state, Ug11RevolvePlan plan)
    {
        Ug11WriteScope.Validate(state.Session, state.Part);
        if (state.Session.ActiveSketch != null)
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "NX_BUSY",
                ErrorMessage = "an active Sketch must be ended before creating a Revolve"
            };
        Dictionary<string, object> current = Capture(binding, state);
        if (!String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "model revision changed after F13 Revolve plan preparation"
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
                ErrorMessage = "part semantic state changed after Revolve plan preparation"
            };

        Sketch currentSketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
        if (!currentSketch.Tag.Equals(plan.SourceSketch.Tag))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "source Sketch changed after Revolve preparation"
            };
        Dictionary<string, object> liveAxisPlane;
        if (!Ug11RevolveSupport.AxisInSketchPlane(currentSketch, plan.Request, out liveAxisPlane))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                Result = liveAxisPlane,
                ErrorCode = "REVOLVE_AXIS_NOT_IN_SKETCH_PLANE",
                ErrorMessage = "the selected Sketch frame changed or the requested Revolve axis is no longer coplanar"
            };
        if (plan.TargetBody != null)
        {
            Body currentTarget = Ug11P2ReadSupport.FindBody(state.Part, plan.TargetBodyId);
            if (!currentTarget.Tag.Equals(plan.TargetBody.Tag) || !currentTarget.IsSolidBody)
                return new M3ExecutionResult
                {
                    State = "UNCHANGED",
                    RevisionId = binding.RevisionId,
                    ErrorCode = "STALE_GEOMETRY",
                    ErrorMessage = "target Body changed after Revolve preparation"
                };
        }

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
                M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodySignaturesBefore, excludedOutputTags),
                M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodySigsNow, excludedOutputTags)))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "body signature changed after Revolve preparation"
            };
        string curvesNow = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
        if (!String.Equals(plan.CurvesSignatureBefore, curvesNow, StringComparison.Ordinal))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "part curves changed after Revolve preparation"
            };

        Dictionary<string, object> bodyMeasureEv;
        List<Ug11BodyMeasure> bodiesNow = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
        if (!Ug11RevolveSupport.ExactRevolveBodyMeasuresEqual(plan.RevolveBodiesBefore, bodiesNow, out bodyMeasureEv))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                Result = bodyMeasureEv,
                ErrorCode = "STALE_GEOMETRY",
                ErrorMessage = "body measurements changed after Revolve preparation"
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
                ErrorMessage = "body topology or surface/edge geometry changed after Revolve preparation"
            };

        if (!Ug11ChamferSupport.ChamferDefinitionsEqual(plan.ExistingChamferDefinitionsBefore,
            Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"), false))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing chamfer definitions changed after Revolve preparation"
            };
        if (!Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(plan.ExistingEdgeBlendDefinitionsBefore,
            Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"), false))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing edge blend definitions changed after Revolve preparation"
            };
        if (!Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsBefore, mirrorsNow))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing mirror definitions changed after Revolve preparation"
            };
        if (!M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsBefore, patternsNow))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing pattern definitions changed after Revolve preparation"
            };
        string holePreflightReason;
        if (!M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesBefore, holesNow, null, out holePreflightReason))
            return new M3ExecutionResult
            {
                State = "UNCHANGED",
                RevisionId = binding.RevisionId,
                ErrorCode = "STALE_PLAN",
                ErrorMessage = "pre-existing hole definitions changed after Revolve preparation"
            };

        return null;
    }

    private Dictionary<string, object> ExecuteRevolveCore(State state, Ug11RevolvePlan plan, Session.UndoMarkId mark)
    {
        M3RevolveRequest request = plan.Request;
        if (state.Session.ActiveSketch != null)
            throw new M2ModelException("NX_BUSY", "an active Sketch must be ended before creating a Revolve");
        Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
        if (!sketch.Tag.Equals(plan.SourceSketch.Tag))
            throw new M2ModelException("STALE_GEOMETRY", "source Sketch changed after Revolve preparation");
        Dictionary<string, object> liveAxisPlane;
        if (!Ug11RevolveSupport.AxisInSketchPlane(sketch, request, out liveAxisPlane))
            throw new M2ModelException("REVOLVE_AXIS_NOT_IN_SKETCH_PLANE",
                "the selected Sketch frame changed or the requested Revolve axis is no longer coplanar");

        Body targetBody = null;
        if (request.Mode != "create")
        {
            targetBody = Ug11P2ReadSupport.FindBody(state.Part, plan.TargetBodyId);
            if (!targetBody.Tag.Equals(plan.TargetBody.Tag) || !targetBody.IsSolidBody)
                throw new M2ModelException("STALE_GEOMETRY", "target Body changed after Revolve preparation");
        }

        M3RevolveNativeResult native = V2SketchRevolveFactory.CreateForUg11(state.Part, sketch,
            plan.ExpectedInputDomainFingerprint, request, targetBody, "M3_ANALYSIS_STATE_UNKNOWN");
        NxFeatureNameHelper.Apply(native.Feature, request.FeatureName);
        plan.CreatedFeature = native.Feature;
        plan.FeatureId = Ug11P2ReadSupport.RequiredJournalId(native.Feature, "F13 Revolve feature");
        plan.AxisTag = native.AxisTag;
        plan.AxisPointTag = native.AxisPointTag;
        plan.AxisDirectionTag = native.AxisDirectionTag;
        plan.NativeStartAngleDeg = native.NativeStartAngleDeg;
        plan.NativeEndAngleDeg = native.NativeEndAngleDeg;
        plan.RevolveSectionEvidence = native.SectionEvidence;

        int updateErrors = state.Session.UpdateManager.DoUpdate(mark);
        if (updateErrors != 0)
            throw new M2ModelException("M3_UPDATE_FAILED", "NX update reported errors after Revolve creation");
        if (!Ug11P2ReadSupport.FeaturePresent(state.Part, plan.FeatureId))
            throw new M2ModelException("M3_FEATURE_NOT_CREATED", "native Revolve feature was not present after NX update");

        string sourceM4Selector = Ug11P2ReadSupport.ReadStringAttribute(sketch.Feature, Ug11P2ReadSupport.M4SelectorAttribute);
        string sourceM4Body = Ug11P2ReadSupport.ReadStringAttribute(sketch.Feature, Ug11P2ReadSupport.M4BodyAttribute);
        bool sourceIsM4 = !String.IsNullOrWhiteSpace(sourceM4Selector) && !String.IsNullOrWhiteSpace(sourceM4Body);
        plan.SourceSketchIsM4 = sourceIsM4;
        plan.SourceSketchIsM4CutOnSupportBody = sourceIsM4 &&
            String.Equals(request.Mode, "subtract", StringComparison.Ordinal) &&
            String.Equals(sourceM4Body, plan.TargetBodyId, StringComparison.Ordinal);
        if (plan.SourceSketchIsM4CutOnSupportBody)
        {
            List<string> ownCuts = Ug11P2ReadSupport.ReadM4CutFeatureIds(sketch);
            if (!ownCuts.Contains(plan.FeatureId)) ownCuts.Add(plan.FeatureId);
            ownCuts.Sort(StringComparer.Ordinal);
            Ug11P2ReadSupport.PersistM4CutFeatureIds(sketch, ownCuts);
            bool rawPresent;
            string rawAfter;
            Ug11P2ReadSupport.TryReadM4CutAttributeRaw(sketch.Feature, out rawPresent, out rawAfter);
            string expectedRaw = String.Join("|", ownCuts.ToArray());
            if (!rawPresent || !String.Equals(rawAfter, expectedRaw, StringComparison.Ordinal))
                throw new M2ModelException("M4_SUPPORT_ASSOCIATION_FAILED",
                    "persisted M4 own-cut feature attribute did not read back the exact Revolve feature list");
        }

        List<object> m4Associations;
        Dictionary<string, object> sourceSupportAssoc;
        Dictionary<string, object> sourceSupportFrame;
        if (!ValidateAllM4SelectorSketches(state.Part, plan.SketchId, out m4Associations,
            out sourceSupportAssoc, out sourceSupportFrame))
        {
            plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "support_associations", m4Associations }
            };
            throw new M2ModelException("M4_SUPPORT_ASSOCIATION_FAILED",
                "Revolve changed or could not preserve an M4 support-face association");
        }

        plan.RevolveBodiesAfter = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
        plan.AffectedBodies = Ug11ExtrudeSupport.ResolveAffectedBodies(plan.RevolveBodiesAfter, native.Feature);
        if (plan.AffectedBodies == null || plan.AffectedBodies.Count == 0)
            throw new M2ModelException("M3_BODY_READ_FAILED", "NX Revolve feature returned no result body");
        plan.AffectedBodyIds = new List<string>(plan.AffectedBodies.Count);
        foreach (Ug11BodyMeasure body in plan.AffectedBodies) plan.AffectedBodyIds.Add(body.Id);
        plan.AffectedBodyIds.Sort(StringComparer.Ordinal);
        plan.AffectedBodyId = plan.AffectedBodyIds.Count == 1 ? plan.AffectedBodyIds[0] : null;
        plan.BodyFingerprintsAfter = Ug11ExtrudeSupport.CaptureBodyFingerprints(state.Part, plan.RevolveBodiesAfter);
        Dictionary<string, string> sessionSigsAfter = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
        plan.RevolveOutputGeometry = Ug11RevolveSupport.CaptureF13RevolveOutputGeometry(state.Part, plan.AffectedBodies);

        List<object> expressionsAfter = Ug11P2ReadSupport.BuildExpressions(state.Part);
        Dictionary<string, object> definitionEvidence;
        List<object> expectedNewExpressions;
        HashSet<string> expectedNewExpressionNames;
        bool defMatches = Ug11RevolveSupport.RevolveDefinitionMatches(
            state.Part, native.Feature, sketch, request, plan.TargetBody, plan.TargetBodyId,
            plan.AxisTag, plan.AxisPointTag, plan.AxisDirectionTag,
            plan.ProfileAnalysis, expressionsAfter, "M3_ANALYSIS_STATE_UNKNOWN",
            out definitionEvidence, out expectedNewExpressions, out expectedNewExpressionNames);
        plan.RevolveDefinitionEvidence = definitionEvidence;
        if (!defMatches)
        {
            plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "failure_stage", "COMMITTED_REVOLVE_DEFINITION_READBACK" },
                { "revolve_definition", definitionEvidence }
            };
            throw new M2ModelException("F13_REVOLVE_READBACK_FAILED",
                "live NX Revolve Section, point-direction Axis, signed angle limits, output type, Boolean target, expressions, or Sketch parent differs from the request");
        }

        Dictionary<string, object> sketchAfter = Ug11P2ReadSupport.BuildSketchDetail(
            state.Part, sketch, state.Part.PartUnits.ToString(), null, "M3_ANALYSIS_STATE_UNKNOWN");
        bool allowSourceFaceRefresh = ShouldAllowRevolveSourceFaceRefresh(plan);
        string expectedAddedCutFeatureId = plan.SourceSketchIsM4CutOnSupportBody ? plan.FeatureId : null;
        if (!Ug11ExtrudeSupport.SketchDetailPreserved(plan.SourceSketchBefore, sketchAfter,
            allowSourceFaceRefresh, allowSourceFaceRefresh, expectedAddedCutFeatureId))
            throw new M2ModelException("M3_SKETCH_CHANGED", "Revolve modified the source Sketch");

        List<object> featuresAfter = Ug11NativeInventory.Features(state.Part);
        List<object> sketchesAfter = Ug11P2ReadSupport.BuildSketches(state.Part, "M3_ANALYSIS_STATE_UNKNOWN");
        string curvesAfter = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
        string sourceSketchFeatureId = Ug11P2ReadSupport.RequiredJournalId(sketch.Feature, "source sketch feature");
        Dictionary<string, object> preservationEvidence;
        bool modelPreserved = Ug11ExtrudeSupport.PreExistingModelStatePreservedForMode(
            request.Mode, "Revolve", plan.SketchId, sourceSketchFeatureId, plan.FeatureId, plan.TargetBodyId,
            plan.AffectedBodyIds, plan.SourceSketchIsM4CutOnSupportBody,
            plan.ExpressionsBefore, expressionsAfter, expectedNewExpressions, expectedNewExpressionNames,
            plan.FeaturesBefore, featuresAfter, plan.SketchesBefore, sketchesAfter,
            plan.CurvesSignatureBefore, curvesAfter, out preservationEvidence);
        bool chamfersPreserved = Ug11ChamferSupport.ChamferDefinitionsEqual(
            plan.ExistingChamferDefinitionsBefore,
            Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"),
            false);
        preservationEvidence["existing_chamfers_preserved"] = chamfersPreserved;
        modelPreserved = modelPreserved && chamfersPreserved;
        bool edgeBlendsPreserved = Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(
            plan.ExistingEdgeBlendDefinitionsBefore,
            Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"),
            false);
        preservationEvidence["existing_edge_blends_preserved"] = edgeBlendsPreserved;
        modelPreserved = modelPreserved && edgeBlendsPreserved;
        Ug11MirrorBaseline existingMirrorsAfter = Ug11BoxEdgeSupport.CaptureMirrorBaseline(state.Session, state.Part);
        bool mirrorsPreserved = Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsBefore, existingMirrorsAfter);
        preservationEvidence["existing_mirrors_preserved"] = mirrorsPreserved;
        modelPreserved = modelPreserved && mirrorsPreserved;
        plan.ExistingMirrorsAfter = existingMirrorsAfter;
        M2NxBridge.Ug11PatternBaseline existingPatternsAfter = M2NxBridge.Ug11FeaturePatternSupport.CapturePatternBaseline(state.Session, state.Part);
        bool patternsPreserved = M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsBefore, existingPatternsAfter);
        preservationEvidence["existing_patterns_preserved"] = patternsPreserved;
        modelPreserved = modelPreserved && patternsPreserved;
        plan.ExistingPatternsAfter = existingPatternsAfter;
        M2NxBridge.Ug11HoleBaseline existingHolesAfter = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(state.Session, UFSession.GetUFSession(), state.Part);
        string ignoredHoleExecReason;
        bool holesPreserved = M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesBefore, existingHolesAfter, null, out ignoredHoleExecReason);
        preservationEvidence["existing_holes_preserved"] = holesPreserved;
        modelPreserved = modelPreserved && holesPreserved;
        plan.ExistingHolesAfter = existingHolesAfter;
        plan.RevolvePreservationEvidence = preservationEvidence;
        if (!modelPreserved)
        {
            plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "before_after_model_preservation", preservationEvidence }
            };
            throw new M2ModelException("F13_MODEL_PRESERVATION_FAILED",
                "Revolve changed pre-existing sketch, curve, expression, feature, or parent dependency state");
        }

        HashSet<string> bystanderMirrorTags = Ug11BoxEdgeSupport.BystanderMirrorTags(
            plan.ExistingMirrorsBefore, plan.TargetBodyTag, null, plan.AffectedBodies);
        HashSet<string> bystanderPatternTags = M2NxBridge.Ug11FeaturePatternSupport.BystanderPatternTags(
            plan.ExistingPatternsBefore, plan.TargetBodyTag, null, plan.AffectedBodies);
        HashSet<string> bystanderExcludedTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
            bystanderMirrorTags, bystanderPatternTags);
        bool nonTargetsMatched;
        Dictionary<string, object> bodyEffectEvidence;
        bool bodyEffectOk = Ug11RevolveSupport.BodyEffectMatches(
            request, plan.RevolveBodiesBefore, plan.TargetBodyId, plan.TargetBodyTag,
            plan.AffectedBodies, plan.AffectedBodyIds, plan.RevolveBodiesAfter,
            plan.RevolveOutputGeometry,
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodyFingerprintsBefore, bystanderExcludedTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodyFingerprintsAfter, bystanderExcludedTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodySignaturesBefore, bystanderExcludedTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(sessionSigsAfter, bystanderExcludedTags),
            out nonTargetsMatched, out bodyEffectEvidence);
        Dictionary<string, object> mirrorEffectEv;
        bool bystanderMirrorsOk = Ug11BoxEdgeSupport.CompareSelectedMirrorPrints(
            plan.ExistingMirrorsBefore, existingMirrorsAfter, bystanderMirrorTags, out mirrorEffectEv);
        if (bystanderMirrorTags.Count > 0) bodyEffectEvidence["bystander_mirrors"] = mirrorEffectEv;
        Dictionary<string, object> patternEffectEv;
        bool bystanderPatternsOk = M2NxBridge.Ug11FeaturePatternSupport.CompareSelectedPatternPrints(
            plan.ExistingPatternsBefore, existingPatternsAfter, bystanderPatternTags, out patternEffectEv);
        if (bystanderPatternTags.Count > 0) bodyEffectEvidence["bystander_patterns"] = patternEffectEv;
        bodyEffectOk = bodyEffectOk && bystanderMirrorsOk && bystanderPatternsOk;
        nonTargetsMatched = nonTargetsMatched && bystanderMirrorsOk && bystanderPatternsOk;
        plan.BodyEffectEvidence = bodyEffectEvidence;
        if (!bodyEffectOk)
        {
            plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "body_effect", bodyEffectEvidence }
            };
            throw new M2ModelException("F13_REVOLVE_GEOMETRY_READBACK_FAILED",
                "NX Revolve output body geometry, Boolean effect, or non-target body geometry did not match the requested operation");
        }

        List<object> affectedRecords = Ug11ExtrudeSupport.BodyMeasureRecords(plan.AffectedBodies, null);
        List<object> nonTargetBefore = Ug11ExtrudeSupport.NonTargetFingerprintRecords(
            plan.BodyFingerprintsBefore, plan.TargetBodyTag, new List<Ug11BodyMeasure>());
        List<object> nonTargetAfter = Ug11ExtrudeSupport.NonTargetFingerprintRecords(
            plan.BodyFingerprintsAfter, plan.TargetBodyTag, plan.AffectedBodies);
        double nativeStart, nativeEnd;
        Ug11RevolveSupport.ComputeNativeAngles(request, out nativeStart, out nativeEnd);
        double? aggregateVol = Ug11ExtrudeSupport.AggregateBodyVolume(plan.AffectedBodies);
        double? aggregateArea = Ug11RevolveSupport.F13RevolveAggregateSurfaceArea(plan.RevolveOutputGeometry);
        double[] aggregateBbox = Ug11ExtrudeSupport.AggregateBodyBounds(plan.AffectedBodies);

        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("kind", "create_revolve");
        result.Add("sketch_id", plan.SketchId);
        result.Add("feature_id", plan.FeatureId);
        result.Add("body_id", plan.AffectedBodyId);
        result.Add("body_ids", Ug11P2ReadSupport.ObjectStrings(plan.AffectedBodyIds));
        result.Add("bodies", affectedRecords);
        result.Add("mode", request.Mode);
        result.Add("profile_output", request.ProfileOutput);
        result.Add("axis_point_mm", Ug11P2ReadSupport.NumberList(request.AxisPointMm));
        result.Add("axis_direction", Ug11P2ReadSupport.NumberList(request.AxisDirection));
        result.Add("native_axis_direction", Ug11P2ReadSupport.NumberList(Ug11RevolveSupport.ComputeNativeDirection(request)));
        result.Add("start_angle_deg", Ug11P2ReadSupport.CleanZero(request.StartAngleDeg));
        result.Add("end_angle_deg", Ug11P2ReadSupport.CleanZero(request.EndAngleDeg));
        result.Add("signed_span_deg", Ug11P2ReadSupport.CleanZero(request.EndAngleDeg - request.StartAngleDeg));
        result.Add("native_start_angle_deg", Ug11P2ReadSupport.CleanZero(nativeStart));
        result.Add("native_end_angle_deg", Ug11P2ReadSupport.CleanZero(nativeEnd));
        result.Add("axis_tag", plan.AxisTag);
        result.Add("axis_point_tag", plan.AxisPointTag);
        result.Add("axis_direction_tag", plan.AxisDirectionTag);
        result.Add("target_body_id", plan.TargetBodyId);
        result.Add("target_body_before", plan.TargetBodyId == null
            ? null : Ug11ExtrudeSupport.FindBodyMeasure(plan.RevolveBodiesBefore, plan.TargetBodyId).PublicRecord);
        result.Add("target_bodies_after", affectedRecords);
        result.Add("non_target_bodies_before", nonTargetBefore);
        result.Add("non_target_bodies_after", nonTargetAfter);
        result.Add("body_inventory", Ug11ExtrudeSupport.BodyMeasureRecords(plan.RevolveBodiesAfter, null));
        result.Add("volume_mm3", aggregateVol.HasValue ? (object)aggregateVol.Value : null);
        result.Add("surface_area_mm2", aggregateArea.HasValue ? (object)aggregateArea.Value : null);
        result.Add("bbox_mm", aggregateBbox == null ? null : Ug11P2ReadSupport.NumberList(aggregateBbox));
        result.Add("result_geometry", plan.RevolveOutputGeometry);
        result.Add("profile_analysis", plan.ProfileAnalysis);
        result.Add("section_evidence", definitionEvidence["section_domain"]);
        result.Add("revolve_definition", definitionEvidence);
        result.Add("body_effect", bodyEffectEvidence);
        result.Add("model_preservation", preservationEvidence);
        result.Add("axis_plane", new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "axis_plane_residual_mm", plan.AxisPlaneResidualMm },
            { "axis_direction_normal_dot", plan.AxisNormalDot }
        });
        result.Add("update_error_count", updateErrors);
        if (plan.SourceSketchIsM4 || m4Associations.Count > 0)
        {
            result.Add("support_associations", m4Associations);
            result.Add("support_associations_verified", true);
            if (sourceSupportAssoc != null) result.Add("support_association", sourceSupportAssoc);
            if (sourceSupportFrame != null) result.Add("support_frame", sourceSupportFrame);
        }
        return result;
    }

    private bool VerifyImmediateAppliedRevolve(M2ModelBinding binding, State state,
        Ug11RevolvePlan plan, Dictionary<string, object> evidence)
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
        plan.BodySignaturesAfter = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
        plan.CurvesSignatureAfter = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);

        M3VerificationResult immediateVerify = VerifyRevolvePlanCore(
            binding, state, plan, captured, plan.BodySignaturesAfter, true, false);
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

    private bool VerifyRevolveRollbackRestored(M2ModelBinding binding, State state, Ug11RevolvePlan plan)
    {
        plan.VerifiedAppliedRevision = null;
        plan.VerifiedRollbackRevision = null;
        if (plan.AnalysisStateUnknown) return false;
        try
        {
            if (state.Session.ActiveSketch != null)
            {
                try { state.Session.ActiveSketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly); }
                catch { return false; }
            }
            if (state.Session.ActiveSketch != null) return false;

            UFSession uf = UFSession.GetUFSession();
            if (uf.Part.IsModified(state.Part.Tag) != plan.DirtyBefore)
                return false;
            HashSet<Tag> tagsNow = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
            if (!Ug11P2ReadSupport.SameTagSets(plan.ObjectTagsBefore, tagsNow))
                return false;

            Dictionary<string, object> current = Capture(binding, state);
            Dictionary<string, double?> currentVolumes;
            string currentCanonical = Ug11InventoryRevision.SemanticProjection(current, out currentVolumes);
            if (!String.Equals(currentCanonical, plan.CanonicalBefore, StringComparison.Ordinal) ||
                !Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, currentVolumes))
                return false;

            HashSet<string> mirrorOutputTags = plan.ExistingMirrorsBefore == null
                ? new HashSet<string>(StringComparer.Ordinal)
                : plan.ExistingMirrorsBefore.OutputBodyTags;
            HashSet<string> patternOutputTags = plan.ExistingPatternsBefore == null
                ? new HashSet<string>(StringComparer.Ordinal)
                : plan.ExistingPatternsBefore.OutputBodyTags;
            HashSet<string> excludedOutputTags = M2NxBridge.Ug11FeaturePatternSupport.CombineTags(
                mirrorOutputTags, patternOutputTags);
            if (!StringDictionariesEqual(
                    M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodySignaturesBefore, excludedOutputTags),
                    M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part), excludedOutputTags)))
                return false;
            if (!String.Equals(plan.CurvesSignatureBefore,
                    Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null), StringComparison.Ordinal))
                return false;

            if (plan.SourceSketch != null && plan.SourceSketch.Feature != null)
            {
                bool hasNow;
                string rawNow;
                Ug11P2ReadSupport.TryReadM4CutAttributeRaw(plan.SourceSketch.Feature, out hasNow, out rawNow);
                if (hasNow != plan.SourceSketchM4CutAttrPresentBefore ||
                    !String.Equals(rawNow, plan.SourceSketchM4CutAttrRawBefore, StringComparison.Ordinal))
                    return false;
            }

            if (!String.Equals(M2Json.CanonicalText(plan.ExpressionsBefore),
                    M2Json.CanonicalText(current["expressions"]), StringComparison.Ordinal) ||
                !String.Equals(M2Json.CanonicalText(plan.FeaturesBefore),
                    M2Json.CanonicalText(current["features"]), StringComparison.Ordinal) ||
                !Ug11InventoryRevision.SketchesEqualIgnoringTransientPlaneIds(
                    plan.SketchesBefore, current["sketches"]))
                return false;

            List<Ug11BodyMeasure> restoredBodies = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
            if (!Ug11RevolveSupport.ExactRevolveBodyMeasuresEqual(plan.RevolveBodiesBefore, restoredBodies))
                return false;

            // Rollback requires STRICT exact canonical equality (NO machine-roundoff allowance).
            Ug11MirrorBaseline restoredMirrors = Ug11BoxEdgeSupport.CaptureMirrorBaseline(state.Session, state.Part);
            M2NxBridge.Ug11PatternBaseline restoredPatterns = M2NxBridge.Ug11FeaturePatternSupport.CapturePatternBaseline(state.Session, state.Part);
            M2NxBridge.Ug11HoleBaseline restoredHoles = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(state.Session, uf, state.Part);
            Dictionary<string, object> ignoredFpEv;
            Dictionary<string, string> restoredFingerprints = Ug11ExtrudeSupport.CaptureBodyFingerprints(
                state.Part, restoredBodies);
            if (!M2NxBridge.Ug11FeaturePatternSupport.CompareFingerprintsWithPatternsAndMirrors(
                    plan.BodyFingerprintsBefore, restoredFingerprints,
                    plan.ExistingMirrorsBefore, restoredMirrors,
                    plan.ExistingPatternsBefore, restoredPatterns,
                    excludedOutputTags, out ignoredFpEv))
                return false;
            if (!Ug11ChamferSupport.ChamferDefinitionsEqual(plan.ExistingChamferDefinitionsBefore,
                Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"), false))
                return false;
            if (!Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(plan.ExistingEdgeBlendDefinitionsBefore,
                Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"), false))
                return false;
            if (!Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsBefore, restoredMirrors))
                return false;
            if (!M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsBefore, restoredPatterns))
                return false;
            string ignoredHoleRbReason;
            if (!M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesBefore, restoredHoles, null, out ignoredHoleRbReason))
                return false;

            if (uf.Part.IsModified(state.Part.Tag) != plan.DirtyBefore)
                return false;
            if (!Ug11P2ReadSupport.SameTagSets(plan.ObjectTagsBefore, Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf)))
                return false;
            if (state.Canonical == null || !String.Equals(state.Canonical, binding.CanonicalSnapshot, StringComparison.Ordinal) ||
                String.IsNullOrEmpty(binding.RevisionId))
                return false;
            plan.VerifiedRollbackRevision = binding.RevisionId;
            return true;
        }
        catch (Exception ex)
        {
            if (IsAnalysisStateUnknownException(ex))
                plan.AnalysisStateUnknown = true;
            return false;
        }
    }

    private static Dictionary<string, object> AdvanceVerifiedUg11RevolveRollbackRevision(
        M2ModelBinding binding, State state, Ug11RevolvePlan plan)
    {
        if (binding == null || state == null || plan == null)
            throw new InvalidOperationException("verified Revolve rollback revision inputs are unavailable");
        int preparedRevision;
        int bindingRevision;
        if (!Int32.TryParse(plan.RevisionId, NumberStyles.None, CultureInfo.InvariantCulture, out preparedRevision) ||
            preparedRevision < 0)
            throw new InvalidOperationException("prepared Revolve revision is not a non-negative integer");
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
        evidence.Add("rule", "A verified Revolve rollback invalidates all plans prepared at or before its transaction revision.");
        return evidence;
    }

    private M3VerificationResult VerifyUg11RevolvePlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11RevolvePlan plan = prepared == null ? null : prepared.AdapterState as Ug11RevolvePlan;
        if (prepared == null || plan == null || plan.Request == null || prepared.Kind != "create_revolve" ||
            !plan.Applied || plan.ExecutionResult == null || plan.ExecutionResult.State != "APPLIED")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_VERIFICATION_FAILED",
                "fresh Revolve verification requires a successfully applied UG11 F13 plan", "create_revolve");

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, ex.Code, ex.Message, "create_revolve");
        }
        string reason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            !IsBindingCurrent(binding, out reason))
            return Ug11VerifyFailure(binding.RevisionId, "STALE_BINDING", reason ?? "binding changed", "create_revolve");

        UFSession uf = UFSession.GetUFSession();
        bool dirtyBeforeVerify;
        try { dirtyBeforeVerify = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex)
        {
            throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                "could not read part modified state before Revolve verification (" + ex.GetType().Name + ")");
        }
        if (state.Session.ActiveSketch != null)
            return Ug11VerifyFailure(binding.RevisionId, "UG11_VERIFICATION_FAILED", "a sketch is currently active", "create_revolve");

        bool unknownAlreadyThrown = false;
        try
        {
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
                    M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodySignaturesAfter, bystanderExcludedTags),
                    M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodySigsNow, bystanderExcludedTags),
                    plan.AffectedBodies) &&
                String.Equals(plan.CurvesSignatureAfter, curvesNow, StringComparison.Ordinal);

            return VerifyRevolvePlanCore(binding, state, plan, captured, bodySigsNow, snapshotMatches, true);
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
                "verification body geometry resource cleanup could not be verified", ex);
        }
        catch (Ug11ChamferBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown(
                "verification chamfer readback cleanup could not be verified", ex);
        }
        catch (Ug11EdgeBlendBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown(
                "verification edge blend readback cleanup could not be verified", ex);
        }
        catch (Ug11BooleanBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown(
                "verification Boolean readback cleanup could not be verified", ex);
        }
        catch (M2NxBridge.Ug11FeatureMirrorBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown(
                "verification mirror readback cleanup could not be verified", ex);
        }
        catch (M2NxBridge.Ug11FeaturePatternBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown(
                "verification pattern readback cleanup could not be verified", ex);
        }
        catch (M2NxBridge.Ug11HoleBuilderCleanupException ex)
        {
            unknownAlreadyThrown = true;
            throw Ug11ExtrudeSupport.AnalysisStateUnknown(
                "verification hole readback cleanup could not be verified", ex);
        }
        catch (M2ModelException ex)
        {
            if (IsAnalysisStateUnknownErrorCode(ex.Code))
            {
                unknownAlreadyThrown = true;
                throw;
            }
            return Ug11VerifyFailure(binding.RevisionId, "PART_VERIFICATION_FAILED",
                ex.Code + ": " + ex.Message, "create_revolve");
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
                        "could not read part modified state after Revolve verification (" + ex.GetType().Name + ")");
                }
                if (dirtyAfterVerify != dirtyBeforeVerify)
                    throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                        "Revolve verification unexpectedly modified part dirty state");
            }
        }
    }

    private M3VerificationResult VerifyRevolvePlanCore(M2ModelBinding binding, State state,
        Ug11RevolvePlan plan, Dictionary<string, object> captured,
        Dictionary<string, string> bodySigsNow, bool snapshotMatches,
        bool allowFreshVerifyRoundoff)
    {
        Sketch sketch = null;
        Feature revolve = null;
        try
        {
            sketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
            revolve = Ug11P2ReadSupport.FindFeature(state.Part, plan.FeatureId);
        }
        catch { }

        List<Ug11BodyMeasure> bodiesNow = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(state.Part);
        Dictionary<string, string> bodyFingerprintsNow = Ug11ExtrudeSupport.CaptureBodyFingerprints(state.Part, bodiesNow);
        Dictionary<string, object> bodyMeasureEv;
        bool bodiesMatchExecute = allowFreshVerifyRoundoff
            ? Ug11ExtrudeSupport.BodyMeasuresEqual(plan.RevolveBodiesAfter, bodiesNow, out bodyMeasureEv)
            : Ug11RevolveSupport.ExactRevolveBodyMeasuresEqual(plan.RevolveBodiesAfter, bodiesNow, out bodyMeasureEv);

        List<Ug11BodyMeasure> affectedBodiesNow = null;
        if (revolve != null)
        {
            try { affectedBodiesNow = Ug11ExtrudeSupport.ResolveAffectedBodies(bodiesNow, revolve); }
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
        bool outputGeometryMatches = Ug11RevolveSupport.F13RevolveOutputGeometryEqual(
            plan.RevolveOutputGeometry, actualOutputGeometry, allowFreshVerifyRoundoff, out outputGeometryCompEv);

        bool sketchOk = false;
        bool constraintsOk = false;
        bool profileOk = false;
        Dictionary<string, object> profileNow = null;
        Dictionary<string, object> profileStateEv = new Dictionary<string, object>(StringComparer.Ordinal);
        if (sketch != null)
        {
            Dictionary<string, object> sketchNow = Ug11P2ReadSupport.BuildSketchDetail(
                state.Part, sketch, state.Part.PartUnits.ToString(), null, "M3_ANALYSIS_STATE_UNKNOWN");
            bool allowSourceFaceRefresh = ShouldAllowRevolveSourceFaceRefresh(plan);
            string expectedAddedCutFeatureId = plan.SourceSketchIsM4CutOnSupportBody ? plan.FeatureId : null;
            sketchOk = Ug11ExtrudeSupport.SketchDetailPreserved(plan.SourceSketchBefore, sketchNow,
                allowSourceFaceRefresh, allowSourceFaceRefresh, expectedAddedCutFeatureId);
            constraintsOk = String.Equals(M2Json.CanonicalText(plan.SourceSketchBefore["constraints"]),
                M2Json.CanonicalText(sketchNow["constraints"]), StringComparison.Ordinal);
            profileOk = Ug11ExtrudeSupport.VerifyProfileAnalysisReadback(
                state.Part, sketch, plan.ProfileAnalysis, out profileNow, out profileStateEv);
        }

        bool definitionOk = false;
        Dictionary<string, object> definitionEv = new Dictionary<string, object>(StringComparer.Ordinal);
        List<object> expectedNewExpressions = new List<object>();
        HashSet<string> expectedNewExpressionNames = new HashSet<string>(StringComparer.Ordinal);
        if (revolve != null && sketch != null)
        {
            definitionOk = Ug11RevolveSupport.RevolveDefinitionMatches(
                state.Part, revolve, sketch, plan.Request, plan.TargetBody, plan.TargetBodyId,
                plan.AxisTag, plan.AxisPointTag, plan.AxisDirectionTag,
                plan.ProfileAnalysis, (List<object>)captured["expressions"], "M3_ANALYSIS_STATE_UNKNOWN",
                out definitionEv, out expectedNewExpressions, out expectedNewExpressionNames);
        }

        bool nonTargetOk = false;
        Dictionary<string, object> bodyEffectEv;
        bool bodyEffectOk = Ug11RevolveSupport.BodyEffectMatches(
            plan.Request, plan.RevolveBodiesBefore, plan.TargetBodyId, plan.TargetBodyTag,
            affectedBodiesNow, plan.AffectedBodyIds, bodiesNow, actualOutputGeometry,
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodyFingerprintsBefore, bystanderExcludedTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodyFingerprintsNow, bystanderExcludedTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(plan.BodySignaturesBefore, bystanderExcludedTags),
            M2NxBridge.Ug11FeaturePatternSupport.ExcludePatternTags(bodySigsNow, bystanderExcludedTags),
            out nonTargetOk, out bodyEffectEv);
        Dictionary<string, object> mirrorEffectEv;
        bool bystanderMirrorsEffectOk = Ug11BoxEdgeSupport.CompareSelectedMirrorPrints(
            plan.ExistingMirrorsBefore, existingMirrorsNow, bystanderMirrorTags, out mirrorEffectEv);
        if (bystanderMirrorTags.Count > 0) bodyEffectEv["bystander_mirrors"] = mirrorEffectEv;
        Dictionary<string, object> patternEffectEv;
        bool bystanderPatternsEffectOk = M2NxBridge.Ug11FeaturePatternSupport.CompareSelectedPatternPrints(
            plan.ExistingPatternsBefore, existingPatternsNow, bystanderPatternTags, out patternEffectEv);
        if (bystanderPatternTags.Count > 0) bodyEffectEv["bystander_patterns"] = patternEffectEv;
        bodyEffectOk = bodyEffectOk && bystanderMirrorsEffectOk && bystanderPatternsEffectOk;
        nonTargetOk = nonTargetOk && bystanderMirrorsEffectOk && bystanderPatternsEffectOk;

        string curvesNow = Ug11P2ReadSupport.CapturePartCurvesSignature(state.Part, null);
        Dictionary<string, object> preservationEv = new Dictionary<string, object>(StringComparer.Ordinal);
        bool preservationOk = false;
        if (sketch != null && sketch.Feature != null)
        {
            string sourceSketchFeatureId = Ug11P2ReadSupport.RequiredJournalId(sketch.Feature, "source sketch feature");
            preservationOk = Ug11ExtrudeSupport.PreExistingModelStatePreservedForMode(
                plan.Request.Mode, "Revolve", plan.SketchId, sourceSketchFeatureId, plan.FeatureId, plan.TargetBodyId,
                plan.AffectedBodyIds, plan.SourceSketchIsM4CutOnSupportBody,
                plan.ExpressionsBefore, (List<object>)captured["expressions"],
                expectedNewExpressions, expectedNewExpressionNames,
                plan.FeaturesBefore, (List<object>)captured["features"],
                plan.SketchesBefore, (List<object>)captured["sketches"],
                plan.CurvesSignatureBefore, curvesNow, out preservationEv);
            bool curvesMatchExecuteAndPrepare = String.Equals(plan.CurvesSignatureBefore, curvesNow, StringComparison.Ordinal) &&
                String.Equals(plan.CurvesSignatureAfter, curvesNow, StringComparison.Ordinal);
            bool chamfersPreserved = Ug11ChamferSupport.ChamferDefinitionsEqual(
                plan.ExistingChamferDefinitionsBefore,
                Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"),
                false);
            bool edgeBlendsPreserved = Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(
                plan.ExistingEdgeBlendDefinitionsBefore,
                Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(state.Part, null, "M3_ANALYSIS_STATE_UNKNOWN"),
                false);
            bool mirrorsPreserved = Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsBefore, existingMirrorsNow) &&
                Ug11BoxEdgeSupport.MirrorBaselinesEqual(plan.ExistingMirrorsAfter, existingMirrorsNow);
            bool patternsPreserved = M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsBefore, existingPatternsNow) &&
                M2NxBridge.Ug11FeaturePatternSupport.PatternBaselinesEqual(plan.ExistingPatternsAfter, existingPatternsNow);
            M2NxBridge.Ug11HoleBaseline existingHolesNow = M2NxBridge.Ug11HoleSupport.CaptureHoleBaseline(
                state.Session, UFSession.GetUFSession(), state.Part);
            string ignoredHoleVerifyBeforeReason, ignoredHoleVerifyAfterReason;
            bool holesPreserved = M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesBefore, existingHolesNow, null, out ignoredHoleVerifyBeforeReason) &&
                M2NxBridge.Ug11HoleSupport.HoleBaselinesEqual(plan.ExistingHolesAfter, existingHolesNow, null, out ignoredHoleVerifyAfterReason);
            preservationEv["complete_part_curve_inventory_matches_execute_and_prepare"] = curvesMatchExecuteAndPrepare;
            preservationEv["existing_chamfers_preserved"] = chamfersPreserved;
            preservationEv["existing_edge_blends_preserved"] = edgeBlendsPreserved;
            preservationEv["existing_mirrors_preserved"] = mirrorsPreserved;
            preservationEv["existing_patterns_preserved"] = patternsPreserved;
            preservationEv["existing_holes_preserved"] = holesPreserved;
            preservationOk = preservationOk && curvesMatchExecuteAndPrepare && chamfersPreserved && edgeBlendsPreserved && mirrorsPreserved && patternsPreserved && holesPreserved;
        }

        List<object> m4Associations;
        Dictionary<string, object> ignoredSrcAssoc, ignoredSrcFrame;
        bool supportOk = ValidateAllM4SelectorSketches(state.Part, plan.SketchId,
            out m4Associations, out ignoredSrcAssoc, out ignoredSrcFrame);

        bool featurePresent = revolve != null && Ug11P2ReadSupport.FeaturePresent(state.Part, plan.FeatureId);
        bool sourceSketchParent = definitionEv.ContainsKey("source_sketch_is_feature_parent") &&
            definitionEv["source_sketch_is_feature_parent"] is bool &&
            (bool)definitionEv["source_sketch_is_feature_parent"];
        bool bodiesOk = bodiesMatchExecute && affectedBodiesMatch && fingerprintsMatch &&
            outputGeometryMatches && bodyEffectOk;
        bool modelPreservationOk = preservationOk && fingerprintsMatch && affectedBodiesMatch;
        bool geometryOk = sketchOk && profileOk && definitionOk && bodyEffectOk &&
            fingerprintsMatch && affectedBodiesMatch && outputGeometryMatches;
        bool historyOk = snapshotMatches && featurePresent && sourceSketchParent &&
            preservationOk && definitionOk;

        Dictionary<string, object> geometryEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "source_sketch_preserved", sketchOk },
            { "profile_analysis", profileNow },
            { "profile_analysis_state", profileStateEv },
            { "revolve_definition", definitionEv },
            { "body_effect", bodyEffectEv },
            { "body_geometry_fingerprints_match_execute", fingerprintEv },
            { "affected_body_set_matches_execute", affectedBodyEv },
            { "result_geometry_matches_execute", outputGeometryMatches },
            { "result_geometry_comparison", outputGeometryCompEv },
            { "result_geometry", actualOutputGeometry }
        };
        Dictionary<string, object> constraintsEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "source_sketch_constraints_preserved", constraintsOk }
        };
        Dictionary<string, object> historyEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "expected_feature_id", plan.FeatureId },
            { "expected_sketch_id", plan.SketchId },
            { "feature_present", featurePresent },
            { "source_sketch_is_feature_parent", sourceSketchParent },
            { "snapshot_matches_execute", snapshotMatches },
            { "model_preservation", preservationEv }
        };
        Dictionary<string, object> bodyEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "body_measurements_match_execute", bodyMeasureEv },
            { "body_geometry_fingerprints_match_execute", fingerprintEv },
            { "affected_body_set_matches_execute", affectedBodyEv },
            { "result_geometry_matches_execute", outputGeometryMatches },
            { "result_geometry_comparison", outputGeometryCompEv },
            { "body_inventory", Ug11ExtrudeSupport.BodyMeasureRecords(bodiesNow, null) },
            { "affected_bodies", Ug11ExtrudeSupport.BodyMeasureRecords(affectedBodiesNow, null) },
            { "result_geometry", actualOutputGeometry }
        };
        Dictionary<string, object> nonTargetEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "prior_non_target_bodies_preserved", nonTargetOk },
            { "non_target_body_geometry", bodyEffectEv.ContainsKey("non_target_body_geometry")
                ? bodyEffectEv["non_target_body_geometry"] : null }
        };

        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        checks.Add("geometry", MakeCheck(geometryOk, geometryEvidence));
        checks.Add("constraints", MakeCheck(constraintsOk, constraintsEvidence));
        checks.Add("history", MakeCheck(historyOk, historyEvidence));
        checks.Add("bodies", MakeCheck(bodiesOk, bodyEvidence));
        checks.Add("non_target_bodies", MakeCheck(nonTargetOk, nonTargetEvidence));
        checks.Add("model_preservation", MakeCheck(modelPreservationOk, preservationEv));
        checks.Add("profile_analysis", MakeCheck(profileOk, profileNow));
        checks.Add("revolve_definition", MakeCheck(definitionOk, definitionEv));

        if (plan.SourceSketchIsM4 || m4Associations.Count > 0)
        {
            checks.Add("support_association", MakeCheck(supportOk, new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "associations", m4Associations },
                { "native_unique_face_and_domain_verified", supportOk }
            }));
            nonTargetOk = nonTargetOk && supportOk;
        }

        double? aggregateVol = Ug11ExtrudeSupport.AggregateBodyVolume(affectedBodiesNow);
        double? aggregateArea = Ug11RevolveSupport.F13RevolveAggregateSurfaceArea(actualOutputGeometry);
        double[] aggregateBbox = Ug11ExtrudeSupport.AggregateBodyBounds(affectedBodiesNow);
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("kind", "create_revolve");
        result.Add("sketch_id", plan.SketchId);
        result.Add("feature_id", plan.FeatureId);
        result.Add("body_id", plan.AffectedBodyId);
        result.Add("body_ids", Ug11P2ReadSupport.ObjectStrings(plan.AffectedBodyIds ?? new List<string>()));
        result.Add("bodies", Ug11ExtrudeSupport.BodyMeasureRecords(affectedBodiesNow, null));
        result.Add("mode", plan.Request.Mode);
        result.Add("profile_output", plan.Request.ProfileOutput);
        result.Add("axis_point_mm", Ug11P2ReadSupport.NumberList(plan.Request.AxisPointMm));
        result.Add("axis_direction", Ug11P2ReadSupport.NumberList(plan.Request.AxisDirection));
        result.Add("start_angle_deg", Ug11P2ReadSupport.CleanZero(plan.Request.StartAngleDeg));
        result.Add("end_angle_deg", Ug11P2ReadSupport.CleanZero(plan.Request.EndAngleDeg));
        result.Add("signed_span_deg", Ug11P2ReadSupport.CleanZero(plan.Request.EndAngleDeg - plan.Request.StartAngleDeg));
        result.Add("target_body_id", plan.TargetBodyId);
        result.Add("volume_mm3", aggregateVol.HasValue ? (object)aggregateVol.Value : null);
        result.Add("surface_area_mm2", aggregateArea.HasValue ? (object)aggregateArea.Value : null);
        result.Add("bbox_mm", aggregateBbox == null ? null : Ug11P2ReadSupport.NumberList(aggregateBbox));
        result.Add("result_geometry", actualOutputGeometry);
        result.Add("profile_analysis", profileNow);
        result.Add("revision_id", binding.RevisionId);
        if (m4Associations.Count > 0) result.Add("support_associations", m4Associations);

        bool verified = geometryOk && constraintsOk && historyOk && bodiesOk &&
            nonTargetOk && modelPreservationOk && profileOk && definitionOk && supportOk;
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Fresh native Revolve definition, result geometry, feature history, or non-target preservation differs from its executed plan."
        };
    }

    private static bool NonTargetSessionSignaturesMatchAfter(
        Dictionary<string, string> expectedAfter, Dictionary<string, string> actualNow,
        List<Ug11BodyMeasure> affectedBodies)
    {
        if (expectedAfter == null || actualNow == null || expectedAfter.Count != actualNow.Count)
            return false;
        HashSet<string> affectedTags = new HashSet<string>(StringComparer.Ordinal);
        if (affectedBodies != null)
            foreach (Ug11BodyMeasure body in affectedBodies)
                if (body != null && !String.IsNullOrEmpty(body.TagText)) affectedTags.Add(body.TagText);
        foreach (KeyValuePair<string, string> entry in expectedAfter)
        {
            string actual;
            if (!actualNow.TryGetValue(entry.Key, out actual)) return false;
            if (affectedTags.Contains(entry.Key)) continue;
            if (!String.Equals(entry.Value, actual, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool ShouldAllowRevolveSourceFaceRefresh(Ug11RevolvePlan plan)
    {
        if (plan == null || plan.Request == null) return false;
        if (plan.SourceSketchIsM4CutOnSupportBody) return true;
        if (plan.Request.Mode == "create" || String.IsNullOrEmpty(plan.TargetBodyId) ||
            plan.SourceSketchBefore == null)
            return false;
        object rawSup;
        if (!plan.SourceSketchBefore.TryGetValue("support_association", out rawSup))
            return false;
        Dictionary<string, object> sup = rawSup as Dictionary<string, object>;
        if (sup == null) return false;
        object rawBodyId;
        string supBodyId = sup.TryGetValue("support_body_id", out rawBodyId)
            ? Convert.ToString(rawBodyId, CultureInfo.InvariantCulture) : null;
        return String.Equals(supBodyId, plan.TargetBodyId, StringComparison.Ordinal);
    }
#endif
}
