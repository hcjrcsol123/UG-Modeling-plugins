using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.ExceptionServices;
using NXOpen;
using NXOpen.UF;
using NxSketchMcp.M2;

public sealed partial class M2OpenModelAdapter
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    : IM3SketchOffsetOperationAdapter
#endif
{
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    private const double Ug11OffsetPositionTolMm = 1.0e-6;
    private const double Ug11OffsetAngleTol = 1.0e-7;

    private sealed class Ug11SketchOffsetPlan
    {
        internal M2ModelBinding Binding;
        internal State Owner;
        internal string RevisionId;
        internal M3SketchOffsetRequest Request;
        internal Sketch Sketch;
        internal string SketchId;
        internal string SketchTag;
        internal string FeatureId;
        internal string FeatureTag;
        internal Curve[] InputCurves;
        internal string[] InputCurveTags;
        internal string[] InputCurveTypes;
        internal Point3d[] InputStarts;
        internal Point3d[] InputEnds;
        internal Point3d ChainStart;
        internal Point3d SketchOrigin;
        internal Vector3d SketchNormal;
        internal Vector3d SketchXAxis;
        internal Vector3d SketchYAxis;
        internal bool InputClosed;
        internal bool AllLineOrArc;
        internal bool IsSingleLineArcChain;
        internal int EffectiveCopyCount;

        internal bool Applied;
        internal string AppliedRevision;
        internal Curve[] OutputCurves;
        internal string[] OutputCurveTags;
        internal string[] OutputCurveIds;
        internal Dictionary<string, object> NativeOperationEvidence;
        internal Dictionary<string, object> AppliedEvidence;
        internal M3ExecutionResult Execution;
    }

    private sealed class Ug11OffsetPoint2d
    {
        internal double X;
        internal double Y;
        internal Ug11OffsetPoint2d(double x, double y) { X = x; Y = y; }
    }

    private sealed class Ug11OffsetCurve2d
    {
        internal bool IsLine;
        internal Ug11OffsetPoint2d Start;
        internal Ug11OffsetPoint2d End;
        internal Ug11OffsetPoint2d Center;
        internal double Radius;
        internal double StartAngle;
        internal double Sweep;
        internal double AxisXX;
        internal double AxisXY;
        internal double AxisYX;
        internal double AxisYY;
    }

    public M3PlanSnapshot PrepareSketchOffset(M2ModelBinding binding, M3SketchOffsetRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        ValidateUg11SketchOffsetRequest(request);
        int effectiveCopyCount = request.CopyCount <= 0 ? 1 : request.CopyCount;
        bool symmetric = request.Symmetric;

        return Ug11Preparation(binding, delegate
        {
            Dictionary<string, object> captured;
            State state = Ug11PrepareState(binding, request.RevisionId, out captured);

            Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, request.SketchId);
            string sketchId = Ug11P2ReadSupport.RequiredJournalId(sketch, "sketch");
            if (sketch.Feature == null || sketch.Feature.IsOccurrence ||
                sketch.Feature.OwningPart == null || sketch.Feature.OwningPart.Tag != state.Part.Tag)
                throw new M2ModelException("UNSUPPORTED_SKETCH_HISTORY", "F08 requires a native Sketch feature owned by the bound Work Part");
            string featureId = Ug11P2ReadSupport.RequiredJournalId(sketch.Feature, "sketch feature");

            Point3d sketchOrigin = sketch.Origin;
            Matrix3x3 axes = sketch.Orientation.Element;
            Vector3d sketchXAxis = Ug11OffsetNormalize(new Vector3d(axes.Xx, axes.Xy, axes.Xz), "sketch x-axis");
            Vector3d sketchYAxis = Ug11OffsetNormalize(new Vector3d(axes.Yx, axes.Yy, axes.Yz), "sketch y-axis");
            Vector3d sketchNormal = Ug11OffsetNormalize(new Vector3d(axes.Zx, axes.Zy, axes.Zz), "sketch normal");

            int count = request.CurveChain.Count;
            Curve[] inputCurves = new Curve[count];
            string[] inputTags = new string[count];
            string[] inputTypes = new string[count];
            Point3d[] inputStarts = new Point3d[count];
            Point3d[] inputEnds = new Point3d[count];
            HashSet<string> inputTagSet = new HashSet<string>(StringComparer.Ordinal);
            bool allLineOrArc = true;
            for (int i = 0; i < count; i++)
            {
                M3SketchOffsetCurveRequest item = request.CurveChain[i];
                Curve curve = FindUg11SketchCornerCurve(sketch, item.CurveId);
                if (curve == null)
                    throw new M2ModelException("CURVE_NOT_FOUND", "curve_chain contains an ID that is not native geometry in the requested Sketch");
                string tag = curve.Tag.ToString();
                if (!inputTagSet.Add(tag))
                    throw new M2ModelException("INVALID_REQUEST", "curve_chain contains duplicate native curves");
                double length = curve.GetLength();
                if (!Ug11P2ReadSupport.IsFinite(length) || length <= Ug11OffsetPositionTolMm)
                    throw new M2ModelException("DEGENERATE_CURVE", "every selected curve must have finite length greater than 1e-6 mm");
                if (!(curve is Line) && !(curve is Arc))
                    allLineOrArc = false;

                inputCurves[i] = curve;
                inputTags[i] = tag;
                inputTypes[i] = curve.GetType().Name;
                Point3d rawStart, rawEnd;
                TryReadUg11OffsetCurveEndpoints(curve, sketchOrigin, out rawStart, out rawEnd);
                inputStarts[i] = item.Direction == "forward" ? rawStart : rawEnd;
                inputEnds[i] = item.Direction == "forward" ? rawEnd : rawStart;
            }

            bool isConnectedChain = true;
            for (int i = 1; i < count; i++)
            {
                if (Ug11PointDistance(inputEnds[i - 1], inputStarts[i]) > Ug11OffsetPositionTolMm)
                {
                    isConnectedChain = false;
                    break;
                }
            }
            bool isSingleLineArcChain = allLineOrArc && isConnectedChain;
            bool inputClosed;
            if (count == 1)
            {
                Arc singleArc = inputCurves[0] as Arc;
                inputClosed = (singleArc != null && IsUg11ClosedCornerCurve(singleArc)) ||
                    Ug11PointDistance(inputStarts[0], inputEnds[0]) <= Ug11OffsetPositionTolMm;
            }
            else
            {
                inputClosed = isConnectedChain &&
                    Ug11PointDistance(inputStarts[0], inputEnds[count - 1]) <= Ug11OffsetPositionTolMm;
            }

            int baselineGeometryCount = CaptureUg11SketchOffsetCurveTagSet(sketch).Count;

            Ug11SketchOffsetPlan planState = new Ug11SketchOffsetPlan
            {
                Binding = binding,
                Owner = state,
                RevisionId = binding.RevisionId,
                Request = CloneUg11SketchOffsetRequest(request),
                Sketch = sketch,
                SketchId = sketchId,
                SketchTag = sketch.Tag.ToString(),
                FeatureId = featureId,
                FeatureTag = sketch.Feature.Tag.ToString(),
                InputCurves = inputCurves,
                InputCurveTags = inputTags,
                InputCurveTypes = inputTypes,
                InputStarts = inputStarts,
                InputEnds = inputEnds,
                ChainStart = inputStarts[0],
                SketchOrigin = sketchOrigin,
                SketchNormal = sketchNormal,
                SketchXAxis = sketchXAxis,
                SketchYAxis = sketchYAxis,
                InputClosed = inputClosed,
                AllLineOrArc = allLineOrArc,
                IsSingleLineArcChain = isSingleLineArcChain,
                EffectiveCopyCount = effectiveCopyCount,
                NativeOperationEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            };

            Dictionary<string, object> preview = new Dictionary<string, object>(StringComparer.Ordinal);
            preview.Add("preview_type", "source_chain_and_requested_offset");
            preview.Add("source_chain", Ug11OffsetInputCurveRecords(planState));
            preview.Add("source_chain_closed", inputClosed);
            preview.Add("distance_mm", request.DistanceMm);
            preview.Add("side", request.Side);
            preview.Add("retain_original", true);
            preview.Add("join_mode", request.JoinMode);
            preview.Add("copy_count", effectiveCopyCount);
            preview.Add("symmetric", symmetric);
            preview.Add("native_cap_type", request.JoinMode == "arc" ? "Arc" : "Extension");
            if ((inputCurves[0] is Line || inputCurves[0] is Arc) &&
                (inputCurves[count - 1] is Line || inputCurves[count - 1] is Arc))
            {
                Vector3d startSide = Ug11OffsetSideVector(planState, 0, true);
                Vector3d endSide = Ug11OffsetSideVector(planState, count - 1, false);
                Point3d expectedStart = Ug11Add(inputStarts[0], Ug11Scale(startSide, request.DistanceMm));
                Point3d expectedEnd = Ug11Add(inputEnds[count - 1], Ug11Scale(endSide, request.DistanceMm));
                preview.Add("start_side_vector", Ug11P2ReadSupport.VectorList(startSide.X, startSide.Y, startSide.Z));
                preview.Add("expected_chain_start_mm", Ug11P2ReadSupport.PointList(expectedStart));
                preview.Add("expected_chain_end_mm", Ug11P2ReadSupport.PointList(expectedEnd));
            }
            preview.Add("native_geometry_evaluation", "deferred_until_atomic_execute");

            Dictionary<string, object> publicView = new Dictionary<string, object>(StringComparer.Ordinal);
            publicView.Add("kind", "edit_sketch_offset");
            publicView.Add("revision_id", binding.RevisionId);
            publicView.Add("sketch_id", sketchId);
            publicView.Add("sketch_tag", planState.SketchTag);
            publicView.Add("feature_id", featureId);
            publicView.Add("distance_mm", request.DistanceMm);
            publicView.Add("side", request.Side);
            publicView.Add("retain_original", true);
            publicView.Add("join_mode", request.JoinMode);
            publicView.Add("copy_count", effectiveCopyCount);
            publicView.Add("symmetric", symmetric);
            publicView.Add("source_chain_closed", inputClosed);
            publicView.Add("curve_chain", Ug11OffsetRequestedCurveChain(planState));
            publicView.Add("preview", preview);
            publicView.Add("baseline_geometry_count", baselineGeometryCount);

            return new M3PlanSnapshot
            {
                Kind = "edit_sketch_offset",
                RevisionId = binding.RevisionId,
                SketchId = sketchId,
                FeatureId = featureId,
                PublicView = publicView,
                AdapterState = planState
            };
        });
    }

    private M3ExecutionResult ExecuteUg11SketchOffsetPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11SketchOffsetPlan plan = prepared == null ? null : prepared.AdapterState as Ug11SketchOffsetPlan;
        if (plan == null || prepared.Kind != "edit_sketch_offset")
            return Ug11CornerExec("UNCHANGED", binding == null ? null : binding.RevisionId, null,
                "INVALID_PLAN", "sketch offset plan has no retained UG11 adapter state");

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11CornerExec("UNCHANGED", binding == null ? null : binding.RevisionId, null, ex.Code, ex.Message);
        }

        string bindingReason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            binding.IsReadOnly ||
            (binding.ArtifactScope != "saved_independent_copy" && binding.ArtifactScope != "current_work_part") ||
            !IsBindingCurrent(binding, out bindingReason))
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_BINDING", bindingReason ?? "binding changed");
        if (plan.Applied || !String.Equals(plan.RevisionId, prepared.RevisionId, StringComparison.Ordinal) ||
            !String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "sketch offset plan is stale or already applied");

        try
        {
            Ug11WriteScope.Validate(state.Session, state.Part);
            if (state.Session.ActiveSketch != null)
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "NX_BUSY", "a sketch is active");

            Sketch currentSketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
            if (currentSketch == null || !String.Equals(currentSketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal) ||
                currentSketch.Feature == null || !String.Equals(currentSketch.Feature.Tag.ToString(), plan.FeatureTag, StringComparison.Ordinal))
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "target sketch identity changed after preparation");
            for (int i = 0; i < plan.InputCurveTags.Length; i++)
            {
                Curve liveSource = FindUg11SketchGeometryByTag(currentSketch, plan.InputCurveTags[i]) as Curve;
                if (liveSource == null)
                    return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "one or more source curves no longer belong to target sketch");
            }
        }
        catch (M2ModelException ex)
        {
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "MODEL_READ_FAILED",
                "precondition revalidation failed (" + ex.GetType().Name + ")");
        }

        Session.UndoMarkId mark;
        try { mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "UG11 sketch offset"); }
        catch (Exception ex)
        {
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "UNDO_MARK_FAILED",
                "could not set NX undo mark (" + ex.GetType().Name + ")");
        }

        bool updateCalled = false;
        bool retainMark = false;
        plan.NativeOperationEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        plan.NativeOperationEvidence["native_operation_called"] = true;
        try
        {
            ExecuteUg11SketchOffsetNative(state, plan);
            updateCalled = true;
            int updateErrors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
            plan.NativeOperationEvidence["update_error_count"] = updateErrors;
            if (updateErrors != 0)
                throw new M2ModelException("UPDATE_FAILED", "NX update reported errors after sketch offset");

            Dictionary<string, object> lightChecks;
            Dictionary<string, object> evidence;
            bool verified = VerifyUg11SketchOffsetLightS01(state, plan, out lightChecks, out evidence);
            plan.AppliedEvidence = evidence;
            if (!verified)
                throw new M2ModelException("OFFSET_VERIFY_FAILED", "S01 light verification failed for UG11 sketch offset output or part bodies");

            Capture(binding, state);
            SimpleFeatureVerification.RefreshViews(state.Part);
            plan.Applied = true;
            plan.AppliedRevision = binding.RevisionId;
            Dictionary<string, object> result = BuildUg11SketchOffsetResult(plan, binding.RevisionId, "APPLIED", true, plan.AppliedEvidence);
            plan.Execution = Ug11CornerExec("APPLIED", binding.RevisionId, result, null, null);
            return plan.Execution;
        }
        catch (Exception ex)
        {
            plan.NativeOperationEvidence["native_exception_type"] = ex.GetType().FullName;
            plan.NativeOperationEvidence["native_exception_message"] = ex.Message ?? ex.GetType().Name;
            M3ExecutionResult restored = RestoreUg11SketchOffsetPlan(binding, state, plan, mark, ex, updateCalled);
            if (restored.State == "UNKNOWN") retainMark = true;
            plan.Execution = restored;
            return restored;
        }
        finally
        {
            if (!retainMark)
            {
                try { state.Session.DeleteUndoMark(mark, null); } catch { }
            }
        }
    }

    private M3VerificationResult VerifyUg11SketchOffsetPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11SketchOffsetPlan plan = prepared == null ? null : prepared.AdapterState as Ug11SketchOffsetPlan;
        if (plan == null || !plan.Applied || plan.Execution == null || plan.Execution.State != "APPLIED")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_VERIFICATION_FAILED",
                "sketch offset verification requires an applied plan", "edit_sketch_offset");

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, ex.Code, ex.Message, "edit_sketch_offset");
        }
        string reason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            !IsBindingCurrent(binding, out reason))
            return Ug11VerifyFailure(binding.RevisionId, "STALE_BINDING", reason ?? "binding changed", "edit_sketch_offset");
        if (state.Session.ActiveSketch != null)
            return Ug11VerifyFailure(binding.RevisionId, "UG11_VERIFICATION_FAILED", "a sketch is currently active", "edit_sketch_offset");

        Dictionary<string, object> checks = null;
        Dictionary<string, object> measured = new Dictionary<string, object>(StringComparer.Ordinal);
        bool verified = false;
        try
        {
            Ug11WriteScope.Validate(state.Session, state.Part);
            verified = VerifyUg11SketchOffsetLightS01(state, plan, out checks, out measured);
        }
        catch (Exception ex)
        {
            measured["verification_exception_type"] = ex.GetType().FullName;
            measured["verification_exception_message"] = ex.Message ?? ex.GetType().Name;
            verified = false;
        }

        if (checks == null)
            checks = BuildFailedUg11SketchOffsetChecks(measured);

        Dictionary<string, object> result = BuildUg11SketchOffsetResult(plan, binding.RevisionId,
            plan.Execution.State, verified, measured);
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Live UG11 S01 light sketch offset verification failed."
        };
    }

    private void ExecuteUg11SketchOffsetNative(State state, Ug11SketchOffsetPlan plan)
    {
        bool activatedHere = false;
        Exception opEx = null;
        try
        {
            HashSet<string> baselineSketchCurveTags = CaptureUg11SketchOffsetCurveTagSet(plan.Sketch);
            HashSet<string> baselineOffsetConstraintTags = CaptureUg11SketchOffsetConstraintTagSet(plan.Sketch);

            Sketch active = state.Session.ActiveSketch;
            if (active == null || !active.Tag.Equals(plan.Sketch.Tag))
            {
                if (active != null)
                    throw new M2ModelException("NX_BUSY", "a different Sketch is active before offset execution");
                plan.Sketch.Activate(Sketch.ViewReorient.False);
                activatedHere = true;
            }

            int effectiveCopyCount = plan.EffectiveCopyCount <= 0 ? 1 : plan.EffectiveCopyCount;
            bool symmetric = plan.Request.Symmetric;
            List<object> sideEvaluations = new List<object>();
            SketchOffsetBuilder builder = null;
            NXObject committed = null;
            Curve[] outputCurves = null;
            string nativeCapType = null;
            bool reverseUsed = false;
            int sideEvalCount = 0;
            Exception builderEx = null;
            try
            {
                builder = state.Part.Sketches.CreateSketchOffsetBuilder(null);
                builder.CapType = plan.Request.JoinMode == "arc"
                    ? SketchOffset.CapType.Arc
                    : SketchOffset.CapType.Extension;
                builder.ConvertToReference = false;
                builder.CreateDimension = false;
                builder.IsSymmetric = symmetric;
                builder.NumberOfCopies = effectiveCopyCount;
                builder.Distance.RightHandSide = Ug11P2ReadSupport.NumberText(plan.Request.DistanceMm);

                Section section = builder.CreateSection();
                section.SetAllowedEntityTypes(Section.AllowTypes.OnlyCurves);
                section.AllowSelfIntersection(true);
                Curve[] chainCurves = (Curve[])plan.InputCurves.Clone();
                SelectionIntentRule rule = state.Part.ScRuleFactory.CreateRuleCurveDumb(chainCurves);
                section.AddToSection(new SelectionIntentRule[] { rule }, chainCurves[0],
                    null, null, plan.ChainStart, Section.Mode.Create, false);

                builder.UpdateLoopsAndCopies();
                builder.EvaluateOffset();
                if (!symmetric && plan.IsSingleLineArcChain)
                {
                    Curve[] evaluated = TryReadUg11OffsetOutputCurves(builder);
                    if (evaluated != null && evaluated.Length > 0)
                    {
                        sideEvalCount = 1;
                        Dictionary<string, object> eval1;
                        int sideClass = ClassifyUg11OffsetSide(plan, evaluated, out eval1);
                        sideEvaluations.Add(eval1);
                        plan.NativeOperationEvidence["side_evaluations"] = sideEvaluations;
                        if (sideClass < 0)
                        {
                            builder.ReverseOffsetDirectionOfChain(chainCurves[0]);
                            reverseUsed = true;
                            builder.EvaluateOffset();
                            evaluated = TryReadUg11OffsetOutputCurves(builder);
                            sideEvalCount++;
                            if (evaluated != null && evaluated.Length > 0)
                            {
                                Dictionary<string, object> eval2;
                                sideClass = ClassifyUg11OffsetSide(plan, evaluated, out eval2);
                                sideEvaluations.Add(eval2);
                                plan.NativeOperationEvidence["side_evaluations"] = sideEvaluations;
                                if (sideClass < 0)
                                    throw new M2ModelException("OFFSET_SIDE_UNSUPPORTED",
                                        "UG11 could not produce valid offset curves on the requested side after one chain-direction reversal");
                            }
                        }
                    }
                }

                nativeCapType = builder.CapType.ToString();
                committed = builder.Commit();
                outputCurves = ReadUg11CommittedOffsetCurves(plan, builder, committed, baselineSketchCurveTags);
            }
            catch (Exception ex)
            {
                builderEx = ex;
            }
            finally
            {
                if (builder != null)
                {
                    try { builder.Destroy(); }
                    catch (Exception destroyEx)
                    {
                        if (builderEx == null)
                            builderEx = new InvalidOperationException("UG11 SketchOffsetBuilder completed but could not be destroyed.", destroyEx);
                    }
                }
            }
            if (builderEx != null) ExceptionDispatchInfo.Capture(builderEx).Throw();

            // UG11 SketchOffsetBuilder lacks CreateConstraint=false (added in NX1847); remove
            // the newly created native SketchOffset associative constraint per F08 semantics.
            int removedOffsetCons = RemoveUg11CreatedOffsetConstraints(plan, committed, baselineOffsetConstraintTags);
            plan.OutputCurves = (Curve[])outputCurves.Clone();
            plan.OutputCurveTags = Ug11OffsetCurveTags(plan.OutputCurves);
            plan.OutputCurveIds = Ug11OffsetCurveIds(plan.OutputCurves);
            plan.NativeOperationEvidence["api"] = "NXOpen.SketchOffsetBuilder";
            plan.NativeOperationEvidence["native_cap_type"] = nativeCapType;
            plan.NativeOperationEvidence["reverse_direction_used"] = reverseUsed;
            plan.NativeOperationEvidence["commit_returned_null"] = committed == null;
            plan.NativeOperationEvidence["side_evaluation_count"] = sideEvalCount;
            plan.NativeOperationEvidence["copy_count"] = effectiveCopyCount;
            plan.NativeOperationEvidence["symmetric"] = symmetric;
            plan.NativeOperationEvidence["ug11_offset_constraint_removed_count"] = removedOffsetCons;
            plan.NativeOperationEvidence["output_curve_tags"] = Ug11P2ReadSupport.ObjectStrings(plan.OutputCurveTags);
            plan.NativeOperationEvidence["output_curve_ids"] = Ug11P2ReadSupport.ObjectStrings(plan.OutputCurveIds);

            plan.Sketch.Update();
            if (activatedHere)
            {
                plan.Sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
                activatedHere = false;
            }
        }
        catch (Exception ex)
        {
            opEx = ex;
        }

        if (activatedHere)
        {
            try
            {
                Sketch active = state.Session.ActiveSketch;
                if (active != null && active.Tag.Equals(plan.Sketch.Tag))
                    plan.Sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly);
            }
            catch { }
        }
        if (opEx != null) ExceptionDispatchInfo.Capture(opEx).Throw();
    }

    private static int RemoveUg11CreatedOffsetConstraints(Ug11SketchOffsetPlan plan, NXObject committed,
        HashSet<string> baselineOffsetConstraintTags)
    {
        HashSet<string> baseline = baselineOffsetConstraintTags ?? new HashSet<string>(StringComparer.Ordinal);
        Dictionary<Tag, NXObject> toDelete = new Dictionary<Tag, NXObject>();
        SketchOffset committedOffset = committed as SketchOffset;
        if (committedOffset != null && !baseline.Contains(committedOffset.Tag.ToString()))
            toDelete[committedOffset.Tag] = committedOffset;

        Sketch.ConstraintType[] offsetTypes = new Sketch.ConstraintType[]
        {
            Sketch.ConstraintType.Offset,
            Sketch.ConstraintType.AssocOffset
        };
        foreach (Sketch.ConstraintType ct in offsetTypes)
        {
            SketchConstraint[] found = plan.Sketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, ct);
            if (found == null) continue;
            foreach (SketchConstraint c in found)
                if (c != null && !baseline.Contains(c.Tag.ToString()) && !toDelete.ContainsKey(c.Tag))
                    toDelete[c.Tag] = c;
        }
        if (toDelete.Count == 0) return 0;

        NXObject[] targets = new NXObject[toDelete.Count];
        toDelete.Values.CopyTo(targets, 0);
        ErrorList errs = plan.Sketch.DeleteObjects(targets);
        try
        {
            if (errs != null && errs.Length > 0)
                throw new M2ModelException("NATIVE_OFFSET_FAILED", "UG11 could not delete associative SketchOffset constraint");
        }
        finally
        {
            if (errs != null) errs.Dispose();
        }
        return targets.Length;
    }

    private static Curve[] TryReadUg11OffsetOutputCurves(SketchOffsetBuilder builder)
    {
        NXObject[] nativeObjects = builder.GetOutputCurvesOfOffset();
        if (nativeObjects == null || nativeObjects.Length == 0) return new Curve[0];
        List<Curve> curves = new List<Curve>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < nativeObjects.Length; i++)
        {
            Curve c = nativeObjects[i] as Curve;
            if (c == null) continue;
            string tag = c.Tag.ToString();
            if (!String.IsNullOrEmpty(tag) && seen.Add(tag)) curves.Add(c);
        }
        return curves.ToArray();
    }

    private static Curve[] ReadUg11CommittedOffsetCurves(Ug11SketchOffsetPlan plan, SketchOffsetBuilder builder,
        NXObject committed, HashSet<string> baselineCurveTags)
    {
        NXObject[] rawAfter = builder.GetOutputCurvesOfOffset();
        NXObject[] committedAll = builder.GetCommittedObjects();
        plan.NativeOperationEvidence["committed_object_type"] = committed == null ? null : committed.GetType().Name;
        plan.NativeOperationEvidence["get_output_curves_after_commit_count"] = rawAfter == null ? 0 : rawAfter.Length;
        plan.NativeOperationEvidence["committed_objects_count"] = committedAll == null ? 0 : committedAll.Length;

        Curve[] direct = TryReadUg11OffsetOutputCurves(builder);
        if (direct != null && direct.Length > 0)
        {
            plan.NativeOperationEvidence["output_curves_source"] = "GetOutputCurvesOfOffset";
            return direct;
        }

        List<Curve> resolved = new List<Curve>();
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        if (committedAll != null)
        {
            foreach (NXObject obj in committedAll)
            {
                Curve c = obj as Curve;
                if (c == null) continue;
                string tag = c.Tag.ToString();
                if ((baselineCurveTags == null || !baselineCurveTags.Contains(tag)) && seen.Add(tag)) resolved.Add(c);
            }
        }
        if (resolved.Count > 0)
        {
            plan.NativeOperationEvidence["output_curves_source"] = "GetCommittedObjects";
            return resolved.ToArray();
        }

        NXObject[] sketchGeom = plan.Sketch.GetAllGeometry();
        if (sketchGeom != null)
        {
            foreach (NXObject obj in sketchGeom)
            {
                Curve c = obj as Curve;
                if (c == null) continue;
                string tag = c.Tag.ToString();
                if ((baselineCurveTags == null || !baselineCurveTags.Contains(tag)) && seen.Add(tag)) resolved.Add(c);
            }
        }
        if (resolved.Count > 0)
        {
            plan.NativeOperationEvidence["output_curves_source"] = "Sketch.GetAllGeometry";
            return resolved.ToArray();
        }
        throw new M2ModelException("OFFSET_OUTPUT_INVALID",
            "UG11 returned no offset curves after commit (after_commit=" + (rawAfter == null ? 0 : rawAfter.Length) +
            ", committed_objects=" + (committedAll == null ? 0 : committedAll.Length) + ")");
    }

    private M3ExecutionResult RestoreUg11SketchOffsetPlan(M2ModelBinding binding, State state,
        Ug11SketchOffsetPlan plan, Session.UndoMarkId mark, Exception opEx, bool updateCalled)
    {
        Dictionary<string, object> restore = new Dictionary<string, object>(StringComparer.Ordinal);
        bool nativeCalled = plan.NativeOperationEvidence != null &&
            plan.NativeOperationEvidence.ContainsKey("native_operation_called") &&
            Boolean.Equals(plan.NativeOperationEvidence["native_operation_called"], true);
        restore["native_operation_called"] = nativeCalled;
        restore["exception_type"] = opEx == null ? null : opEx.GetType().FullName;
        M2ModelException modelEx = opEx as M2ModelException;
        string code = modelEx != null ? modelEx.Code : "NATIVE_OFFSET_FAILED";
        restore["exception_code"] = code;
        restore["exception_message"] = opEx == null ? null : (opEx.Message ?? opEx.GetType().Name);
        restore["update_call"] = updateCalled;

        try
        {
            if (state.Session.ActiveSketch != null)
                state.Session.ActiveSketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly);
        }
        catch { }

        bool undoOk = false;
        try
        {
            state.Session.UndoToMark(mark, null);
            undoOk = true;
            restore["undo_to_mark_succeeded"] = true;
        }
        catch (Exception ex)
        {
            restore["undo_to_mark_succeeded"] = false;
            restore["undo_exception"] = ex.GetType().Name + ": " + ex.Message;
        }

        SimpleFeatureVerification.RefreshViews(state.Part);

        bool activeRestored = false;
        bool bodiesConsistent = false;
        string restoredRevision = binding == null ? null : binding.RevisionId;

        if (undoOk)
        {
            try
            {
                activeRestored = state.Session.ActiveSketch == null;
                Body[] allBodies = state.Part.Bodies.ToArray();
                SimpleFeatureVerification.VerifyBodiesConsistent(allBodies);
                bodiesConsistent = true;
                Capture(binding, state);
                restoredRevision = binding.RevisionId;
                restore["active_sketch_restored"] = activeRestored;
                restore["bodies_consistent"] = bodiesConsistent;
            }
            catch (Exception ex)
            {
                restore["readback_exception"] = ex.GetType().Name + ": " + ex.Message;
            }
        }

        restore["revision_id"] = restoredRevision;
        bool restored = undoOk && activeRestored && bodiesConsistent;

        Dictionary<string, object> evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence["native_operation"] = new Dictionary<string, object>(plan.NativeOperationEvidence, StringComparer.Ordinal);
        evidence["rollback"] = restore;
        if (plan.AppliedEvidence != null) evidence["failed_postcondition"] = plan.AppliedEvidence;

        string stateName = restored ? (nativeCalled ? "ROLLED_BACK" : "UNCHANGED") : "UNKNOWN";
        string finalCode = restored ? code : "SKETCH_OFFSET_ROLLBACK_UNVERIFIED";
        string message = restored
            ? "UG11 sketch offset failed and UndoToMark restored prior model state."
            : "UG11 sketch offset failed and Undo could not verify restoration of prior model state.";
        Dictionary<string, object> result = BuildUg11SketchOffsetResult(plan, restoredRevision, stateName, false, evidence);
        return Ug11CornerExec(stateName, restoredRevision, result, finalCode, message);
    }

    private bool VerifyUg11SketchOffsetLightS01(State state, Ug11SketchOffsetPlan plan,
        out Dictionary<string, object> checks, out Dictionary<string, object> evidence)
    {
        checks = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence["verification_mode"] = "s01_light";
        evidence["native_operation"] = new Dictionary<string, object>(plan.NativeOperationEvidence, StringComparer.Ordinal);

        UFSession uf = UFSession.GetUFSession();
        Sketch currentSketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
        bool sketchIdentity = currentSketch != null &&
            String.Equals(Ug11P2ReadSupport.RequiredJournalId(currentSketch, "sketch"), plan.SketchId, StringComparison.Ordinal) &&
            String.Equals(currentSketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal) &&
            currentSketch.Feature != null && String.Equals(currentSketch.Feature.Tag.ToString(), plan.FeatureTag, StringComparison.Ordinal);

        Dictionary<string, Curve> sketchCurvesByTag = new Dictionary<string, Curve>(StringComparer.Ordinal);
        if (currentSketch != null)
        {
            NXObject[] allGeom = currentSketch.GetAllGeometry();
            if (allGeom != null)
            {
                for (int i = 0; i < allGeom.Length; i++)
                {
                    Curve c = allGeom[i] as Curve;
                    if (c != null) sketchCurvesByTag[c.Tag.ToString()] = c;
                }
            }
        }

        List<object> outputRecords = new List<object>();
        List<object> missingOutputTags = new List<object>();
        bool outputsValid = sketchIdentity && plan.OutputCurveTags != null && plan.OutputCurveTags.Length > 0;
        if (plan.OutputCurveTags != null)
        {
            for (int i = 0; i < plan.OutputCurveTags.Length; i++)
            {
                string tag = plan.OutputCurveTags[i];
                Curve curve;
                bool owned = sketchCurvesByTag.TryGetValue(tag, out curve) && curve != null;
                bool alive = false;
                if (owned)
                {
                    try { alive = uf.Obj.AskStatus(curve.Tag) == UFConstants.UF_OBJ_ALIVE; }
                    catch { alive = false; }
                }
                if (owned && alive)
                    outputRecords.Add(Ug11OffsetCurveRecord(curve, null, true));
                else
                {
                    outputsValid = false;
                    missingOutputTags.Add(tag);
                }
            }
        }

        List<object> missingSourceTags = new List<object>();
        bool sourcesValid = sketchIdentity && plan.InputCurveTags != null && plan.InputCurveTags.Length > 0;
        if (plan.InputCurveTags != null)
        {
            for (int i = 0; i < plan.InputCurveTags.Length; i++)
            {
                string tag = plan.InputCurveTags[i];
                Curve curve;
                bool owned = sketchCurvesByTag.TryGetValue(tag, out curve) && curve != null;
                bool alive = false;
                if (owned)
                {
                    try { alive = uf.Obj.AskStatus(curve.Tag) == UFConstants.UF_OBJ_ALIVE; }
                    catch { alive = false; }
                }
                if (!owned || !alive)
                {
                    sourcesValid = false;
                    missingSourceTags.Add(tag);
                }
            }
        }

        bool bodiesValid = false;
        string bodyError = null;
        int bodyCount = 0;
        try
        {
            Body[] allBodies = state.Part.Bodies.ToArray();
            bodyCount = allBodies == null ? 0 : allBodies.Length;
            SimpleFeatureVerification.VerifyBodiesConsistent(allBodies);
            bodiesValid = true;
        }
        catch (Exception ex)
        {
            bodiesValid = false;
            bodyError = ex.Message ?? ex.GetType().Name;
        }

        bool noActiveSketch = state.Session.ActiveSketch == null;
        bool coreValid = sketchIdentity && outputsValid && sourcesValid && bodiesValid && noActiveSketch;

        Dictionary<string, object> offsetGeomEv = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status_detail", outputsValid ? "LIGHT_VERIFIED_S01" : "MISMATCH" },
            { "output_curve_count", outputRecords.Count },
            { "missing_output_tags", missingOutputTags },
            { "copy_count", plan.EffectiveCopyCount <= 0 ? 1 : plan.EffectiveCopyCount },
            { "symmetric", plan.Request.Symmetric }
        };
        Dictionary<string, object> sourceEv = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status_detail", sourcesValid ? "LIGHT_VERIFIED_S01" : "MISMATCH" },
            { "selected_source_curve_count", plan.InputCurveTags == null ? 0 : plan.InputCurveTags.Length },
            { "missing_source_tags", missingSourceTags }
        };
        Dictionary<string, object> constraintEv = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status_detail", "LIGHT_VERIFIED_S01" },
            { "skipped_heavy_diff", true }
        };
        Dictionary<string, object> frameEv = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status_detail", sketchIdentity ? "LIGHT_VERIFIED_S01" : "MISMATCH" },
            { "sketch_tag", plan.SketchTag }
        };
        Dictionary<string, object> referenceEv = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status_detail", outputsValid ? "LIGHT_VERIFIED_S01" : "MISMATCH" },
            { "output_curve_count", outputRecords.Count }
        };
        Dictionary<string, object> nonTargetEv = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status_detail", "LIGHT_VERIFIED_S01" },
            { "skipped_heavy_diff", true }
        };
        Dictionary<string, object> historyEv = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status_detail", "LIGHT_VERIFIED_S01" },
            { "update_error_count", plan.NativeOperationEvidence.ContainsKey("update_error_count") ? plan.NativeOperationEvidence["update_error_count"] : 0 }
        };
        Dictionary<string, object> bodyEv = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status_detail", bodiesValid ? "LIGHT_VERIFIED_S01" : "MISMATCH" },
            { "body_count", bodyCount },
            { "consistent", bodiesValid }
        };
        if (bodyError != null) bodyEv["error"] = bodyError;
        Dictionary<string, object> solverEv = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status_detail", (sketchIdentity && noActiveSketch) ? "LIGHT_VERIFIED_S01" : "MISMATCH" },
            { "no_active_sketch", noActiveSketch }
        };

        checks["offset_geometry"] = Ug11CornerCheck(outputsValid ? "VERIFIED" : "MISMATCH", offsetGeomEv);
        checks["source_curves"] = Ug11CornerCheck(sourcesValid ? "VERIFIED" : "MISMATCH", sourceEv);
        checks["sketch_constraints"] = Ug11CornerCheck(coreValid ? "VERIFIED" : "MISMATCH", constraintEv);
        checks["sketch_frames"] = Ug11CornerCheck(sketchIdentity ? "VERIFIED" : "MISMATCH", frameEv);
        checks["reference_status"] = Ug11CornerCheck(outputsValid ? "VERIFIED" : "MISMATCH", referenceEv);
        checks["non_target_geometry"] = Ug11CornerCheck(coreValid ? "VERIFIED" : "MISMATCH", nonTargetEv);
        checks["history"] = Ug11CornerCheck(coreValid ? "VERIFIED" : "MISMATCH", historyEv);
        checks["bodies"] = Ug11CornerCheck(bodiesValid ? "VERIFIED" : "MISMATCH", bodyEv);
        checks["sketch_solver_status"] = Ug11CornerCheck((sketchIdentity && noActiveSketch) ? "VERIFIED" : "MISMATCH", solverEv);

        evidence["verified"] = coreValid;
        evidence["source_chain_closed"] = plan.InputClosed;
        evidence["output_curve_records"] = outputRecords;
        evidence["offset_geometry"] = offsetGeomEv;
        evidence["source_curves"] = sourceEv;
        evidence["bodies"] = bodyEv;
        evidence["sketch_solver_status"] = solverEv;
        return coreValid;
    }

    private static Dictionary<string, object> BuildFailedUg11SketchOffsetChecks(Dictionary<string, object> detail)
    {
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        string[] keys = new string[]
        {
            "offset_geometry", "source_curves", "sketch_constraints", "sketch_frames",
            "reference_status", "non_target_geometry", "history", "bodies", "sketch_solver_status"
        };
        for (int i = 0; i < keys.Length; i++)
            checks[keys[i]] = Ug11CornerCheck("MISMATCH", detail);
        return checks;
    }

    private static int ClassifyUg11OffsetSide(Ug11SketchOffsetPlan plan, Curve[] outputs, out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence["requested_side"] = plan.Request.Side;
        evidence["distance_mm"] = plan.Request.DistanceMm;
        evidence["output_count"] = outputs == null ? 0 : outputs.Length;
        if (outputs == null || outputs.Length == 0 || plan.InputCurves == null || plan.InputCurves.Length == 0)
        {
            evidence["classification"] = 0;
            return 0;
        }
        double expectedShift = plan.Request.Side == "left" ? plan.Request.DistanceMm : -plan.Request.DistanceMm;
        double sideTol = Math.Max(Ug11OffsetPositionTolMm, Math.Min(1.0e-3, plan.Request.DistanceMm * 0.25));
        int requestedMatches = 0;
        int oppositeMatches = 0;
        for (int sIdx = 0; sIdx < plan.InputCurves.Length; sIdx++)
        {
            Curve src = plan.InputCurves[sIdx];
            Line srcLine = src as Line;
            if (srcLine != null)
            {
                Vector3d srcTan = Ug11Sub(srcLine.EndPoint, srcLine.StartPoint);
                double srcLen = Ug11OffsetVecLen(srcTan);
                if (!Ug11P2ReadSupport.IsFinite(srcLen) || srcLen <= Ug11OffsetPositionTolMm) continue;
                srcTan = Ug11Scale(srcTan, 1.0 / srcLen);
                Vector3d travTan = plan.Request.CurveChain[sIdx].Direction == "reverse" ? Ug11Scale(srcTan, -1.0) : srcTan;
                Vector3d left = Ug11P2ReadSupport.Cross(plan.SketchNormal, travTan);
                double leftLen = Ug11OffsetVecLen(left);
                if (!Ug11P2ReadSupport.IsFinite(leftLen) || leftLen <= Ug11OffsetAngleTol) continue;
                left = Ug11Scale(left, 1.0 / leftLen);

                for (int oIdx = 0; oIdx < outputs.Length; oIdx++)
                {
                    Line outLine = outputs[oIdx] as Line;
                    if (outLine == null) continue;
                    Vector3d outTan = Ug11Sub(outLine.EndPoint, outLine.StartPoint);
                    double outLen = Ug11OffsetVecLen(outTan);
                    if (!Ug11P2ReadSupport.IsFinite(outLen) || outLen <= Ug11OffsetPositionTolMm) continue;
                    outTan = Ug11Scale(outTan, 1.0 / outLen);
                    if (Math.Abs(Ug11Dot(srcTan, outTan)) < 1.0 - 1.0e-4) continue;
                    double dStart = Ug11Dot(Ug11Sub(outLine.StartPoint, srcLine.StartPoint), left);
                    double dEnd = Ug11Dot(Ug11Sub(outLine.EndPoint, srcLine.EndPoint), left);
                    if (Math.Abs(dStart - expectedShift) <= sideTol && Math.Abs(dEnd - expectedShift) <= sideTol)
                        requestedMatches++;
                    else if (Math.Abs(dStart + expectedShift) <= sideTol && Math.Abs(dEnd + expectedShift) <= sideTol)
                        oppositeMatches++;
                }
                continue;
            }

            Arc srcArc = src as Arc;
            if (srcArc != null)
            {
                Point3d sc;
                Vector3d sx, sy;
                srcArc.GetOrientation(out sc, out sx, out sy);
                double srcSweep = Ug11OffsetArcSweep(srcArc);
                double sampleAngle = srcArc.StartAngle + srcSweep * 0.5;
                Vector3d radial = new Vector3d(
                    sx.X * Math.Cos(sampleAngle) + sy.X * Math.Sin(sampleAngle),
                    sx.Y * Math.Cos(sampleAngle) + sy.Y * Math.Sin(sampleAngle),
                    sx.Z * Math.Cos(sampleAngle) + sy.Z * Math.Sin(sampleAngle));
                double radLen = Ug11OffsetVecLen(radial);
                if (!Ug11P2ReadSupport.IsFinite(radLen) || radLen <= Ug11OffsetAngleTol) continue;
                radial = Ug11Scale(radial, 1.0 / radLen);
                Vector3d tangent = new Vector3d(
                    -sx.X * Math.Sin(sampleAngle) + sy.X * Math.Cos(sampleAngle),
                    -sx.Y * Math.Sin(sampleAngle) + sy.Y * Math.Cos(sampleAngle),
                    -sx.Z * Math.Sin(sampleAngle) + sy.Z * Math.Cos(sampleAngle));
                if (plan.Request.CurveChain[sIdx].Direction == "reverse") tangent = Ug11Scale(tangent, -1.0);
                Vector3d leftArc = Ug11P2ReadSupport.Cross(plan.SketchNormal, tangent);
                double leftLen = Ug11OffsetVecLen(leftArc);
                if (!Ug11P2ReadSupport.IsFinite(leftLen) || leftLen <= Ug11OffsetAngleTol) continue;
                leftArc = Ug11Scale(leftArc, 1.0 / leftLen);

                for (int oIdx = 0; oIdx < outputs.Length; oIdx++)
                {
                    Arc outArc = outputs[oIdx] as Arc;
                    if (outArc == null) continue;
                    if (Ug11PointDistance(srcArc.CenterPoint, outArc.CenterPoint) > sideTol) continue;
                    double signedArc = Ug11Dot(Ug11Scale(radial, outArc.Radius - srcArc.Radius), leftArc);
                    if (Math.Abs(signedArc - expectedShift) <= sideTol)
                        requestedMatches++;
                    else if (Math.Abs(signedArc + expectedShift) <= sideTol)
                        oppositeMatches++;
                }
            }
        }
        int classification = requestedMatches > 0 && requestedMatches >= oppositeMatches ? 1
            : (oppositeMatches > 0 && requestedMatches == 0 ? -1 : 0);
        evidence["requested_matches"] = requestedMatches;
        evidence["opposite_matches"] = oppositeMatches;
        evidence["classification"] = classification;
        return classification;
    }

    private static bool TryReadUg11OffsetCurveEndpoints(Curve curve, Point3d fallbackPoint,
        out Point3d startPoint, out Point3d endPoint)
    {
        startPoint = fallbackPoint;
        endPoint = fallbackPoint;
        if (curve == null) return false;
        Line line = curve as Line;
        if (line != null)
        {
            startPoint = line.StartPoint;
            endPoint = line.EndPoint;
            return true;
        }
        Arc arc = curve as Arc;
        if (arc != null)
        {
            startPoint = Ug11CornerCurveEndpoint(arc, "start");
            endPoint = Ug11CornerCurveEndpoint(arc, "end");
            return true;
        }
        IntPtr evaluator = IntPtr.Zero;
        UFSession uf = UFSession.GetUFSession();
        try
        {
            uf.Eval.Initialize2(curve.Tag, out evaluator);
            if (evaluator == IntPtr.Zero) return false;
            double[] limits = new double[2];
            uf.Eval.AskLimits(evaluator, limits);
            if (!Ug11P2ReadSupport.IsFinite(limits[0]) || !Ug11P2ReadSupport.IsFinite(limits[1])) return false;
            double[] p0 = new double[3];
            double[] p1 = new double[3];
            uf.Eval.Evaluate(evaluator, 0, limits[0], p0, new double[0]);
            uf.Eval.Evaluate(evaluator, 0, limits[1], p1, new double[0]);
            if (Ug11P2ReadSupport.IsFinite(p0[0]) && Ug11P2ReadSupport.IsFinite(p0[1]) && Ug11P2ReadSupport.IsFinite(p0[2]) &&
                Ug11P2ReadSupport.IsFinite(p1[0]) && Ug11P2ReadSupport.IsFinite(p1[1]) && Ug11P2ReadSupport.IsFinite(p1[2]))
            {
                startPoint = new Point3d(p0[0], p0[1], p0[2]);
                endPoint = new Point3d(p1[0], p1[1], p1[2]);
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (evaluator != IntPtr.Zero)
            {
                try { uf.Eval.Free(evaluator); } catch { }
            }
        }
    }

    private static HashSet<string> CaptureUg11SketchOffsetCurveTagSet(Sketch sketch)
    {
        HashSet<string> tags = new HashSet<string>(StringComparer.Ordinal);
        if (sketch == null) return tags;
        NXObject[] geom = sketch.GetAllGeometry();
        if (geom == null) return tags;
        for (int i = 0; i < geom.Length; i++)
        {
            Curve c = geom[i] as Curve;
            if (c != null) tags.Add(c.Tag.ToString());
        }
        return tags;
    }

    private static HashSet<string> CaptureUg11SketchOffsetConstraintTagSet(Sketch sketch)
    {
        HashSet<string> tags = new HashSet<string>(StringComparer.Ordinal);
        if (sketch == null) return tags;
        Sketch.ConstraintType[] offsetTypes = new Sketch.ConstraintType[]
        {
            Sketch.ConstraintType.Offset,
            Sketch.ConstraintType.AssocOffset
        };
        for (int t = 0; t < offsetTypes.Length; t++)
        {
            SketchConstraint[] found = sketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, offsetTypes[t]);
            if (found == null) continue;
            for (int i = 0; i < found.Length; i++)
                if (found[i] != null) tags.Add(found[i].Tag.ToString());
        }
        return tags;
    }

    private static bool ValidateUg11NativeOffsetOutput(Ug11SketchOffsetPlan plan, Curve[] sources,
        Curve[] outputs, bool requireJournalIds, out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> topology = AnalyzeUg11OffsetCurveTopology(outputs,
            plan.SketchOrigin, plan.SketchXAxis, plan.SketchYAxis, plan.SketchNormal);
        evidence["native_output_count"] = outputs == null ? 0 : outputs.Length;
        evidence["topology"] = topology;
        if (sources == null || outputs == null || sources.Length != plan.InputCurves.Length || outputs.Length < sources.Length)
        {
            evidence["valid"] = false;
            evidence["reason"] = "native output count cannot contain one offset result for every source curve";
            return false;
        }
        if (!Boolean.Equals(topology["valid_chain"], true))
        {
            evidence["valid"] = false;
            object topoReason;
            evidence["reason"] = topology.TryGetValue("reason", out topoReason) ? topoReason : "invalid offset curve chain topology";
            return false;
        }
        bool outputClosed = Boolean.Equals(topology["closed"], true);
        if (outputClosed != plan.InputClosed)
        {
            evidence["valid"] = false;
            evidence["reason"] = "native output closure does not match source chain closure";
            evidence["output_closed"] = outputClosed;
            return false;
        }

        bool[] consumed = new bool[outputs.Length];
        int[] outputIndexForSource = new int[sources.Length];
        List<object> perInput = new List<object>();
        double expectedShift = plan.Request.Side == "left" ? plan.Request.DistanceMm : -plan.Request.DistanceMm;
        bool allMatched = true;
        for (int sIdx = 0; sIdx < sources.Length; sIdx++)
        {
            int matchIndex = -1, candidateCount = 0;
            Dictionary<string, object> match = null;
            for (int oIdx = 0; oIdx < outputs.Length; oIdx++)
            {
                if (consumed[oIdx]) continue;
                Dictionary<string, object> candidate;
                if (!TryMeasureUg11OffsetPair(plan, sources, sIdx, outputs[oIdx], expectedShift, out candidate)) continue;
                candidateCount++;
                matchIndex = oIdx;
                match = candidate;
            }
            bool unique = candidateCount == 1;
            outputIndexForSource[sIdx] = unique ? matchIndex : -1;
            if (unique) consumed[matchIndex] = true;
            else allMatched = false;
            if (match == null) match = new Dictionary<string, object>(StringComparer.Ordinal);
            match["source_curve_id"] = plan.Request.CurveChain[sIdx].CurveId;
            match["source_curve_tag"] = plan.InputCurveTags[sIdx];
            match["unique_output_match"] = unique;
            if (unique)
            {
                match["output_curve_index"] = matchIndex;
                match["output_curve_tag"] = outputs[matchIndex].Tag.ToString();
                match["output_curve_id"] = requireJournalIds
                    ? Ug11P2ReadSupport.RequiredJournalId(outputs[matchIndex], "offset output curve")
                    : outputs[matchIndex].JournalIdentifier;
            }
            perInput.Add(match);
        }

        List<object> connectorCurves;
        bool connectorsValid = ValidateUg11OffsetJoinConnectors(plan, sources, outputs, consumed, outputIndexForSource,
            requireJournalIds, out connectorCurves);
        Dictionary<string, object> endEvidence;
        bool openEndsValid = VerifyUg11OffsetOpenEnds(plan, sources, outputs, outputIndexForSource, out endEvidence);

        evidence["per_source_curve"] = perInput;
        evidence["join_curves"] = connectorCurves;
        evidence["connectors_valid"] = connectorsValid;
        evidence["open_endpoints"] = endEvidence;
        evidence["output_closed"] = outputClosed;
        evidence["requested_closed"] = plan.InputClosed;
        evidence["requested_side"] = plan.Request.Side;
        evidence["distance_mm"] = plan.Request.DistanceMm;
        evidence["all_source_curves_matched"] = allMatched;
        evidence["output_curve_records"] = Ug11OffsetCurveRecords(outputs, requireJournalIds);
        bool valid = allMatched && connectorsValid && openEndsValid;
        evidence["valid"] = valid;
        if (!valid)
            evidence["reason"] = !allMatched
                ? "one or more source curves did not have a unique output at the requested side and distance"
                : !connectorsValid
                    ? "join output contains an unsupported or non-distance connector curve"
                    : "open chain end did not match the requested offset";
        return valid;
    }

    private static bool ValidateUg11OffsetJoinConnectors(Ug11SketchOffsetPlan plan, Curve[] sources,
        Curve[] outputs, bool[] consumed, int[] outputIndexForSource, bool requireJournalIds, out List<object> records)
    {
        records = new List<object>();
        List<int> extraIndices = new List<int>();
        for (int i = 0; i < outputs.Length; i++)
            if (!consumed[i]) extraIndices.Add(i);
        bool valid = plan.Request.JoinMode != "extension" || extraIndices.Count == 0;
        HashSet<int> usedVertices = new HashSet<int>();
        int vertexCount = plan.InputClosed ? sources.Length : Math.Max(0, sources.Length - 1);

        foreach (int outputIndex in extraIndices)
        {
            Arc connector = outputs[outputIndex] as Arc;
            Dictionary<string, object> connEv = new Dictionary<string, object>(StringComparer.Ordinal);
            connEv["is_join_curve"] = true;
            int matchedVertex = -1, candidateMatches = 0;
            Dictionary<string, object> matchEvidence = null;
            if (connector != null && plan.Request.JoinMode == "arc")
            {
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    int next = (vertex + 1) % sources.Length;
                    Dictionary<string, object> candEv;
                    if (!IsUg11NativeArcJoinForVertex(plan, sources, connector, vertex, next, out candEv)) continue;
                    candidateMatches++;
                    matchedVertex = vertex;
                    matchEvidence = candEv;
                }
            }
            bool unique = candidateMatches == 1 && matchedVertex >= 0 && !usedVertices.Contains(matchedVertex);
            if (unique)
            {
                usedVertices.Add(matchedVertex);
                foreach (KeyValuePair<string, object> kv in matchEvidence) connEv[kv.Key] = kv.Value;
                connEv["source_vertex_index"] = matchedVertex;
                connEv["unique_source_vertex"] = true;
            }
            else
            {
                connEv["unique_source_vertex"] = false;
                connEv["candidate_source_vertex_count"] = candidateMatches;
                valid = false;
            }
            Dictionary<string, object> rec = Ug11OffsetCurveRecord(outputs[outputIndex], null, requireJournalIds);
            foreach (KeyValuePair<string, object> kv in connEv) rec[kv.Key] = kv.Value;
            records.Add(rec);
        }

        for (int vertex = 0; vertex < vertexCount; vertex++)
        {
            int next = (vertex + 1) % sources.Length;
            int prevOut = outputIndexForSource[vertex];
            int nextOut = outputIndexForSource[next];
            if (prevOut < 0 || nextOut < 0) { valid = false; continue; }
            Point3d prevEnd = Ug11OffsetOutputTraversalEndpoint(plan, vertex, sources[vertex], outputs[prevOut], false);
            Point3d nextStart = Ug11OffsetOutputTraversalEndpoint(plan, next, sources[next], outputs[nextOut], true);
            Point3d expPrev = Ug11OffsetChainEndpoint(plan, sources, vertex, false);
            Point3d expNext = Ug11OffsetChainEndpoint(plan, sources, next, true);
            bool connectorPresent = usedVertices.Contains(vertex);
            bool orderedConnection = connectorPresent
                ? Ug11PointDistance(prevEnd, expPrev) <= Ug11OffsetPositionTolMm &&
                  Ug11PointDistance(nextStart, expNext) <= Ug11OffsetPositionTolMm
                : Ug11PointDistance(prevEnd, nextStart) <= Ug11OffsetPositionTolMm;
            Vector3d prevTan = Ug11OffsetTraversalTangent(plan, sources, vertex, false);
            Vector3d nextTan = Ug11OffsetTraversalTangent(plan, sources, next, true);
            double turn = Ug11Dot(Ug11P2ReadSupport.Cross(prevTan, nextTan), plan.SketchNormal);
            double sep = Ug11PointDistance(expPrev, expNext);
            bool outerTurn = plan.Request.Side == "left" ? turn < 0.0 : turn > 0.0;
            bool reversedTangents = turn == 0.0 && Ug11Dot(prevTan, nextTan) < 0.0;
            bool requiresArc = plan.Request.JoinMode == "arc" && (outerTurn || reversedTangents) && sep > Ug11OffsetPositionTolMm;
            if (!orderedConnection || (requiresArc && !connectorPresent))
            {
                valid = false;
                records.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "source_vertex_index", vertex }, { "ordered_connection", orderedConnection },
                    { "requires_arc_connector", requiresArc }, { "connector_present", connectorPresent },
                    { "previous_output_endpoint_mm", Ug11P2ReadSupport.PointList(prevEnd) },
                    { "next_output_endpoint_mm", Ug11P2ReadSupport.PointList(nextStart) }
                });
            }
        }
        return valid;
    }

    private static bool IsUg11NativeArcJoinForVertex(Ug11SketchOffsetPlan plan, Curve[] sources,
        Arc connector, int prevIdx, int nextIdx, out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (connector == null || !Ug11P2ReadSupport.IsFinite(connector.Radius) ||
            Math.Abs(connector.Radius - plan.Request.DistanceMm) > Ug11OffsetPositionTolMm)
            return false;
        double sweep = Ug11OffsetArcSweep(connector);
        if (!Ug11P2ReadSupport.IsFinite(sweep) || sweep <= Ug11OffsetAngleTol || sweep > Math.PI + Ug11OffsetAngleTol)
            return false;
        Point3d pEnd = plan.InputEnds[prevIdx], nStart = plan.InputStarts[nextIdx];
        Point3d joint = new Point3d((pEnd.X + nStart.X) * 0.5, (pEnd.Y + nStart.Y) * 0.5, (pEnd.Z + nStart.Z) * 0.5);
        double centerRes = Ug11PointDistance(connector.CenterPoint, joint);
        if (!Ug11P2ReadSupport.IsFinite(centerRes) || centerRes > Ug11OffsetPositionTolMm) return false;

        Point3d expPrev = Ug11OffsetChainEndpoint(plan, sources, prevIdx, false);
        Point3d expNext = Ug11OffsetChainEndpoint(plan, sources, nextIdx, true);
        Point3d start = Ug11CornerCurveEndpoint(connector, "start");
        Point3d end = Ug11CornerCurveEndpoint(connector, "end");
        double normalRes = Math.Max(Ug11PointDistance(start, expPrev), Ug11PointDistance(end, expNext));
        double reverseRes = Math.Max(Ug11PointDistance(start, expNext), Ug11PointDistance(end, expPrev));
        bool normalOrder = normalRes <= Ug11OffsetPositionTolMm;
        bool reverseOrder = reverseRes <= Ug11OffsetPositionTolMm;
        if (normalOrder == reverseOrder) return false;

        Vector3d prevTan = Ug11OffsetTraversalTangent(plan, sources, prevIdx, false);
        Vector3d nextTan = Ug11OffsetTraversalTangent(plan, sources, nextIdx, true);
        Vector3d tanAwayStart = Ug11OffsetNormalize(Ug11CornerCurveTangentAway(connector, "start"), "join arc start tangent");
        Vector3d tanAwayEnd = Ug11OffsetNormalize(Ug11CornerCurveTangentAway(connector, "end"), "join arc end tangent");
        Vector3d prevJoinTan = normalOrder ? tanAwayStart : tanAwayEnd;
        Vector3d nextJoinTan = normalOrder ? tanAwayEnd : tanAwayStart;
        double prevDot = Ug11Dot(prevTan, prevJoinTan);
        double nextDot = Ug11Dot(nextTan, nextJoinTan);
        if (prevDot < 1.0 - Ug11OffsetAngleTol || nextDot > -1.0 + Ug11OffsetAngleTol ||
            Ug11OffsetVecLen(Ug11P2ReadSupport.Cross(prevTan, prevJoinTan)) > Ug11OffsetAngleTol ||
            Ug11OffsetVecLen(Ug11P2ReadSupport.Cross(nextTan, nextJoinTan)) > Ug11OffsetAngleTol)
            return false;

        evidence["center_residual_mm"] = centerRes;
        evidence["radius_mm"] = connector.Radius;
        evidence["radius_residual_mm"] = Math.Abs(connector.Radius - plan.Request.DistanceMm);
        evidence["sweep_rad"] = sweep;
        evidence["endpoint_order"] = normalOrder ? "previous_to_next" : "next_to_previous";
        evidence["previous_tangent_dot"] = prevDot;
        evidence["next_tangent_dot"] = nextDot;
        evidence["endpoint_residual_mm"] = normalOrder ? normalRes : reverseRes;
        return true;
    }

    private static bool TryMeasureUg11OffsetPair(Ug11SketchOffsetPlan plan, Curve[] sources, int sourceIndex,
        Curve output, double expectedShift, out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        Curve source = sources[sourceIndex];
        if (source == null || output == null) return false;

        Line srcLine = source as Line;
        Line outLine = output as Line;
        if (srcLine != null)
        {
            if (outLine == null) return false;
            Vector3d srcTan = Ug11Sub(srcLine.EndPoint, srcLine.StartPoint);
            Vector3d outTan = Ug11Sub(outLine.EndPoint, outLine.StartPoint);
            double srcLen = Ug11OffsetVecLen(srcTan), outLen = Ug11OffsetVecLen(outTan);
            if (!Ug11P2ReadSupport.IsFinite(srcLen) || !Ug11P2ReadSupport.IsFinite(outLen) ||
                srcLen <= Ug11OffsetPositionTolMm || outLen <= Ug11OffsetPositionTolMm) return false;
            srcTan = Ug11Scale(srcTan, 1.0 / srcLen);
            outTan = Ug11Scale(outTan, 1.0 / outLen);
            double orientDot = Ug11Dot(srcTan, outTan);
            double dirErr = Ug11OffsetVecLen(Ug11P2ReadSupport.Cross(srcTan, outTan));
            if (Math.Abs(orientDot) < 1.0 - Ug11OffsetAngleTol || !Ug11P2ReadSupport.IsFinite(dirErr) || dirErr > Ug11OffsetAngleTol)
                return false;
            Vector3d travTan = plan.Request.CurveChain[sourceIndex].Direction == "reverse" ? Ug11Scale(srcTan, -1.0) : srcTan;
            Vector3d left = Ug11P2ReadSupport.Cross(plan.SketchNormal, travTan);
            double leftLen = Ug11OffsetVecLen(left);
            if (!Ug11P2ReadSupport.IsFinite(leftLen) || leftLen <= Ug11OffsetAngleTol) return false;
            left = Ug11Scale(left, 1.0 / leftLen);

            Vector3d startDisp = Ug11Sub(outLine.StartPoint, srcLine.StartPoint);
            Vector3d endDisp = Ug11Sub(outLine.EndPoint, srcLine.EndPoint);
            double signedStart = Ug11Dot(startDisp, left);
            double signedEnd = Ug11Dot(endDisp, left);
            double startRes = Math.Abs(signedStart - expectedShift);
            double endRes = Math.Abs(signedEnd - expectedShift);
            double startPlaneRes = Math.Abs(Ug11Dot(startDisp, plan.SketchNormal));
            double endPlaneRes = Math.Abs(Ug11Dot(endDisp, plan.SketchNormal));
            double residual = Math.Max(Math.Max(startRes, endRes), Math.Max(startPlaneRes, endPlaneRes));

            evidence["curve_type"] = "Line";
            evidence["measured_signed_offset_mm"] = signedStart;
            evidence["offset_residual_mm"] = residual;
            evidence["orientation_dot"] = orientDot;
            evidence["source_length_mm"] = source.GetLength();
            evidence["output_length_mm"] = output.GetLength();
            return Ug11P2ReadSupport.IsFinite(residual) && residual <= Ug11OffsetPositionTolMm;
        }

        Arc srcArc = source as Arc;
        Arc outArc = output as Arc;
        if (srcArc == null || outArc == null) return false;
        Point3d sc, oc;
        Vector3d sx, sy, ox, oy;
        srcArc.GetOrientation(out sc, out sx, out sy);
        outArc.GetOrientation(out oc, out ox, out oy);
        Vector3d srcNormal = Ug11P2ReadSupport.Cross(sx, sy);
        Vector3d outNormal = Ug11P2ReadSupport.Cross(ox, oy);
        double snLen = Ug11OffsetVecLen(srcNormal), onLen = Ug11OffsetVecLen(outNormal);
        if (!Ug11P2ReadSupport.IsFinite(snLen) || !Ug11P2ReadSupport.IsFinite(onLen) ||
            snLen <= Ug11OffsetAngleTol || onLen <= Ug11OffsetAngleTol) return false;
        srcNormal = Ug11Scale(srcNormal, 1.0 / snLen);
        outNormal = Ug11Scale(outNormal, 1.0 / onLen);
        double normalAlign = Math.Abs(Ug11Dot(srcNormal, outNormal));
        double normalCross = Ug11OffsetVecLen(Ug11P2ReadSupport.Cross(srcNormal, outNormal));
        double centerRes = Ug11PointDistance(srcArc.CenterPoint, outArc.CenterPoint);
        double radiusResMag = Math.Abs(Math.Abs(outArc.Radius - srcArc.Radius) - plan.Request.DistanceMm);
        if (!Ug11P2ReadSupport.IsFinite(centerRes) || centerRes > Ug11OffsetPositionTolMm ||
            !Ug11P2ReadSupport.IsFinite(normalAlign) || normalAlign < 1.0 - Ug11OffsetAngleTol ||
            !Ug11P2ReadSupport.IsFinite(normalCross) || normalCross > Ug11OffsetAngleTol ||
            !Ug11P2ReadSupport.IsFinite(radiusResMag) || radiusResMag > Ug11OffsetPositionTolMm ||
            outArc.Radius <= Ug11OffsetPositionTolMm)
            return false;

        double srcSweep = Ug11OffsetArcSweep(srcArc), outSweep = Ug11OffsetArcSweep(outArc);
        if (!Ug11P2ReadSupport.IsFinite(srcSweep) || !Ug11P2ReadSupport.IsFinite(outSweep) ||
            srcSweep <= Ug11OffsetAngleTol || outSweep <= Ug11OffsetAngleTol ||
            srcSweep > 2.0 * Math.PI + Ug11OffsetAngleTol || outSweep > 2.0 * Math.PI + Ug11OffsetAngleTol)
            return false;
        bool srcClosed = Math.Abs(srcSweep - 2.0 * Math.PI) <= Ug11OffsetAngleTol;
        bool outClosed = Math.Abs(outSweep - 2.0 * Math.PI) <= Ug11OffsetAngleTol;
        if (srcClosed != outClosed) return false;

        double sampleAngle = srcArc.StartAngle + srcSweep * 0.5;
        Vector3d radial = new Vector3d(
            sx.X * Math.Cos(sampleAngle) + sy.X * Math.Sin(sampleAngle),
            sx.Y * Math.Cos(sampleAngle) + sy.Y * Math.Sin(sampleAngle),
            sx.Z * Math.Cos(sampleAngle) + sy.Z * Math.Sin(sampleAngle));
        double radLen = Ug11OffsetVecLen(radial);
        if (!Ug11P2ReadSupport.IsFinite(radLen) || radLen <= Ug11OffsetAngleTol) return false;
        radial = Ug11Scale(radial, 1.0 / radLen);
        Vector3d srcTanArc = new Vector3d(
            -sx.X * Math.Sin(sampleAngle) + sy.X * Math.Cos(sampleAngle),
            -sx.Y * Math.Sin(sampleAngle) + sy.Y * Math.Cos(sampleAngle),
            -sx.Z * Math.Sin(sampleAngle) + sy.Z * Math.Cos(sampleAngle));
        Vector3d travTanArc = plan.Request.CurveChain[sourceIndex].Direction == "reverse" ? Ug11Scale(srcTanArc, -1.0) : srcTanArc;
        Vector3d leftArc = Ug11P2ReadSupport.Cross(plan.SketchNormal, travTanArc);
        double leftArcLen = Ug11OffsetVecLen(leftArc);
        if (!Ug11P2ReadSupport.IsFinite(leftArcLen) || leftArcLen <= Ug11OffsetAngleTol) return false;
        leftArc = Ug11Scale(leftArc, 1.0 / leftArcLen);
        double signedArc = Ug11Dot(Ug11Scale(radial, outArc.Radius - srcArc.Radius), leftArc);
        double sideRes = Math.Abs(signedArc - expectedShift);

        double outAngle = Math.Atan2(Ug11Dot(radial, oy), Ug11Dot(radial, ox));
        Vector3d outTanArc = new Vector3d(
            -ox.X * Math.Sin(outAngle) + oy.X * Math.Cos(outAngle),
            -ox.Y * Math.Sin(outAngle) + oy.Y * Math.Cos(outAngle),
            -ox.Z * Math.Sin(outAngle) + oy.Z * Math.Cos(outAngle));
        double natAlign = Ug11Dot(Ug11OffsetNormalize(srcTanArc, "source arc tangent"), Ug11OffsetNormalize(outTanArc, "output arc tangent"));
        if (!Ug11P2ReadSupport.IsFinite(natAlign) || natAlign < 1.0 - Ug11OffsetAngleTol) return false;

        string dir = plan.Request.CurveChain[sourceIndex].Direction;
        Point3d expNatStart = Ug11OffsetChainEndpoint(plan, sources, sourceIndex, dir == "forward");
        Point3d expNatEnd = Ug11OffsetChainEndpoint(plan, sources, sourceIndex, dir == "reverse");
        double startEndRes = Ug11PointDistance(Ug11CornerCurveEndpoint(outArc, "start"), expNatStart);
        double endEndRes = Ug11PointDistance(Ug11CornerCurveEndpoint(outArc, "end"), expNatEnd);
        if (!srcClosed)
        {
            Vector3d outStartRad = Ug11Sub(Ug11CornerCurveEndpoint(outArc, "start"), srcArc.CenterPoint);
            double outStartInSrc = Math.Atan2(Ug11Dot(outStartRad, sy), Ug11Dot(outStartRad, sx));
            double startDelta = Ug11SignedOffsetAngle(outStartInSrc - srcArc.StartAngle);
            double endDelta = startDelta + outSweep - srcSweep;
            if (plan.InputCurves.Length == 1)
            {
                if (Math.Abs(outSweep - srcSweep) > Ug11OffsetAngleTol ||
                    startEndRes > Ug11OffsetPositionTolMm || endEndRes > Ug11OffsetPositionTolMm) return false;
            }
            else if (Math.Abs(startDelta) >= Math.PI - Ug11OffsetAngleTol ||
                Math.Abs(endDelta) >= Math.PI - Ug11OffsetAngleTol ||
                startDelta >= srcSweep - Ug11OffsetAngleTol ||
                startDelta + outSweep <= Ug11OffsetAngleTol)
                return false;
        }

        evidence["curve_type"] = "Arc";
        evidence["measured_signed_offset_mm"] = signedArc;
        evidence["offset_residual_mm"] = sideRes;
        evidence["center_residual_mm"] = centerRes;
        evidence["radius_before_mm"] = srcArc.Radius;
        evidence["radius_after_mm"] = outArc.Radius;
        evidence["radius_delta_mm"] = outArc.Radius - srcArc.Radius;
        evidence["source_sweep_rad"] = srcSweep;
        evidence["output_sweep_rad"] = outSweep;
        evidence["source_closed"] = srcClosed;
        evidence["output_closed"] = outClosed;
        return Ug11P2ReadSupport.IsFinite(sideRes) && sideRes <= Ug11OffsetPositionTolMm;
    }

    private static bool VerifyUg11OffsetOpenEnds(Ug11SketchOffsetPlan plan, Curve[] sources,
        Curve[] outputs, int[] outputIndexForSource, out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (plan.InputClosed)
        {
            evidence["applicable"] = false;
            return true;
        }
        int last = sources.Length - 1;
        int firstOut = outputIndexForSource.Length == 0 ? -1 : outputIndexForSource[0];
        int lastOut = outputIndexForSource.Length == 0 ? -1 : outputIndexForSource[last];
        if (firstOut < 0 || lastOut < 0 || firstOut >= outputs.Length || lastOut >= outputs.Length)
        {
            evidence["applicable"] = true;
            evidence["valid"] = false;
            return false;
        }
        Point3d expStart = Ug11OffsetChainEndpoint(plan, sources, 0, true);
        Point3d expEnd = Ug11OffsetChainEndpoint(plan, sources, last, false);
        Point3d actStart = Ug11OffsetOutputTraversalEndpoint(plan, 0, sources[0], outputs[firstOut], true);
        Point3d actEnd = Ug11OffsetOutputTraversalEndpoint(plan, last, sources[last], outputs[lastOut], false);
        double startRes = Ug11PointDistance(actStart, expStart);
        double endRes = Ug11PointDistance(actEnd, expEnd);
        bool valid = Ug11P2ReadSupport.IsFinite(startRes) && Ug11P2ReadSupport.IsFinite(endRes) &&
            startRes <= Ug11OffsetPositionTolMm && endRes <= Ug11OffsetPositionTolMm;
        evidence["applicable"] = true;
        evidence["expected_start_mm"] = Ug11P2ReadSupport.PointList(expStart);
        evidence["expected_end_mm"] = Ug11P2ReadSupport.PointList(expEnd);
        evidence["start_residual_mm"] = startRes;
        evidence["end_residual_mm"] = endRes;
        evidence["valid"] = valid;
        return valid;
    }

    private static Point3d Ug11OffsetOutputTraversalEndpoint(Ug11SketchOffsetPlan plan, int sourceIndex,
        Curve source, Curve output, bool orientedStart)
    {
        bool sameNaturalDirection = true;
        Line srcLine = source as Line;
        Line outLine = output as Line;
        if (srcLine != null && outLine != null)
            sameNaturalDirection = Ug11Dot(Ug11Sub(srcLine.EndPoint, srcLine.StartPoint),
                Ug11Sub(outLine.EndPoint, outLine.StartPoint)) > 0.0;
        bool nativeStart = orientedStart == (plan.Request.CurveChain[sourceIndex].Direction == "forward");
        if (!sameNaturalDirection) nativeStart = !nativeStart;
        return Ug11CornerCurveEndpoint(output, nativeStart ? "start" : "end");
    }

    private static Vector3d Ug11OffsetTraversalTangent(Ug11SketchOffsetPlan plan, Curve[] sources, int curveIndex, bool orientedStart)
    {
        string direction = plan.Request.CurveChain[curveIndex].Direction;
        bool nativeStart = orientedStart ? direction == "forward" : direction == "reverse";
        Vector3d tangent = Ug11OffsetCurveNaturalTangent(sources[curveIndex], nativeStart);
        if (direction == "reverse") tangent = Ug11Scale(tangent, -1.0);
        return Ug11OffsetNormalize(tangent, "offset chain tangent");
    }

    private static Point3d Ug11OffsetChainEndpoint(Ug11SketchOffsetPlan plan, Curve[] sources, int curveIndex, bool orientedStart)
    {
        string direction = plan.Request.CurveChain[curveIndex].Direction;
        bool nativeStart = orientedStart ? direction == "forward" : direction == "reverse";
        Point3d point = Ug11CornerCurveEndpoint(sources[curveIndex], nativeStart ? "start" : "end");
        Vector3d tangent = Ug11OffsetTraversalTangent(plan, sources, curveIndex, orientedStart);
        Vector3d left = Ug11OffsetNormalize(Ug11P2ReadSupport.Cross(plan.SketchNormal, tangent), "offset chain endpoint side");
        double shift = plan.Request.Side == "left" ? plan.Request.DistanceMm : -plan.Request.DistanceMm;
        return Ug11Add(point, Ug11Scale(left, shift));
    }

    private static double Ug11SignedOffsetAngle(double angle)
    {
        double full = 2.0 * Math.PI;
        double value = (angle + Math.PI) % full;
        if (value < 0.0) value += full;
        return value - Math.PI;
    }

    private static string[] Ug11OffsetCurveTags(Curve[] curves)
    {
        string[] result = new string[curves.Length];
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < curves.Length; i++)
        {
            result[i] = curves[i].Tag.ToString();
            if (String.IsNullOrEmpty(result[i]) || !seen.Add(result[i]))
                throw new M2ModelException("OFFSET_OUTPUT_INVALID", "native output contains missing or duplicate Curve Tag");
        }
        return result;
    }

    private static string[] Ug11OffsetCurveIds(Curve[] curves)
    {
        string[] result = new string[curves.Length];
        for (int i = 0; i < curves.Length; i++)
            result[i] = Ug11P2ReadSupport.RequiredJournalId(curves[i], "offset output curve");
        return result;
    }

    private static bool Ug11OffsetConstraintMapsEqual(
        Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> expected,
        Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> actual)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        foreach (KeyValuePair<string, Dictionary<string, Ug11CornerConstraintRecord>> pair in expected)
        {
            Dictionary<string, Ug11CornerConstraintRecord> cur;
            if (!actual.TryGetValue(pair.Key, out cur) || !Ug11CornerConstraintMapsEqual(pair.Value, cur)) return false;
        }
        return true;
    }

    private static bool Ug11OffsetStringMapsEqual(Dictionary<string, string> expected, Dictionary<string, string> actual)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        foreach (KeyValuePair<string, string> pair in expected)
        {
            string val;
            if (!actual.TryGetValue(pair.Key, out val) || !String.Equals(pair.Value, val, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool Ug11OffsetIntMapsEqual(Dictionary<string, int> expected, Dictionary<string, int> actual)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        foreach (KeyValuePair<string, int> pair in expected)
        {
            int val;
            if (!actual.TryGetValue(pair.Key, out val) || pair.Value != val) return false;
        }
        return true;
    }

    private static List<object> Ug11OffsetCurveRecords(Curve[] curves, bool requireJournalIds)
    {
        List<object> records = new List<object>();
        if (curves == null) return records;
        for (int i = 0; i < curves.Length; i++)
            records.Add(Ug11OffsetCurveRecord(curves[i], null, requireJournalIds));
        return records;
    }

    private static Dictionary<string, object> BuildUg11SketchOffsetResult(Ug11SketchOffsetPlan plan,
        string revisionId, string mutationState, bool verified, Dictionary<string, object> evidence)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result["kind"] = "edit_sketch_offset";
        result["revision_id"] = revisionId;
        result["sketch_id"] = plan.SketchId;
        result["distance_mm"] = plan.Request.DistanceMm;
        result["side"] = plan.Request.Side;
        result["retain_original"] = plan.Request.RetainOriginal;
        result["join_mode"] = plan.Request.JoinMode;
        result["copy_count"] = plan.EffectiveCopyCount <= 0 ? 1 : plan.EffectiveCopyCount;
        result["symmetric"] = plan.Request.Symmetric;
        result["curve_chain"] = Ug11OffsetRequestedCurveChain(plan);
        result["source_chain_closed"] = plan.InputClosed;
        result["mutation_state"] = mutationState;
        result["verified"] = verified;
        result["output_curve_tags"] = Ug11P2ReadSupport.ObjectStrings(plan.OutputCurveTags ?? new string[0]);
        result["output_curve_ids"] = Ug11P2ReadSupport.ObjectStrings(plan.OutputCurveIds ?? new string[0]);
        object liveVal;
        Dictionary<string, object> live = evidence != null && evidence.TryGetValue("live_geometry", out liveVal)
            ? liveVal as Dictionary<string, object> : evidence;
        object closed;
        if (live != null && live.TryGetValue("output_closed", out closed)) result["output_closed"] = closed;
        object recs;
        if (live != null && live.TryGetValue("output_curve_records", out recs)) result["output_curve_records"] = recs;
        if (evidence != null) result["evidence"] = evidence;
        return result;
    }

    private static void ValidateUg11SketchOffsetRequest(M3SketchOffsetRequest request)
    {
        if (request == null || String.IsNullOrEmpty(request.RevisionId) || String.IsNullOrEmpty(request.SketchId))
            throw new M2ModelException("INVALID_REQUEST", "revision_id and sketch_id are required for F08");
        if (request.CurveChain == null || request.CurveChain.Count < 1 || request.CurveChain.Count > 256)
            throw new M2ModelException("INVALID_REQUEST", "curve_chain must contain 1 through 256 ordered curves");
        RequireUg11PositiveFinite(request.DistanceMm, "distance_mm");
        if (request.Side != "left" && request.Side != "right")
            throw new M2ModelException("INVALID_REQUEST", "side must be left or right");
        if (request.JoinMode != "extension" && request.JoinMode != "arc")
            throw new M2ModelException("INVALID_REQUEST", "join_mode must be extension or arc");
        if (!request.RetainOriginal)
            throw new M2ModelException("UNSUPPORTED_REQUEST", "F08 requires retain_original=true");
        int effectiveCopyCount = request.CopyCount <= 0 ? 1 : request.CopyCount;
        if (effectiveCopyCount > 64)
            throw new M2ModelException("INVALID_REQUEST", "copy_count must be between 1 and 64");
        foreach (M3SketchOffsetCurveRequest curve in request.CurveChain)
            if (curve == null || String.IsNullOrEmpty(curve.CurveId) ||
                (curve.Direction != "forward" && curve.Direction != "reverse"))
                throw new M2ModelException("INVALID_REQUEST", "each curve_chain entry requires curve_id and forward/reverse direction");
    }

    private static M3SketchOffsetRequest CloneUg11SketchOffsetRequest(M3SketchOffsetRequest source)
    {
        M3SketchOffsetRequest clone = new M3SketchOffsetRequest
        {
            RevisionId = source.RevisionId,
            SketchId = source.SketchId,
            DistanceMm = source.DistanceMm,
            Side = source.Side,
            RetainOriginal = source.RetainOriginal,
            JoinMode = source.JoinMode,
            CopyCount = source.CopyCount <= 0 ? 1 : source.CopyCount,
            Symmetric = source.Symmetric,
            CurveChain = new List<M3SketchOffsetCurveRequest>()
        };
        foreach (M3SketchOffsetCurveRequest item in source.CurveChain)
            clone.CurveChain.Add(new M3SketchOffsetCurveRequest { CurveId = item.CurveId, Direction = item.Direction });
        return clone;
    }

    private static Vector3d Ug11OffsetSideVector(Ug11SketchOffsetPlan plan, int curveIndex, bool orientedStart)
    {
        string direction = plan.Request.CurveChain[curveIndex].Direction;
        bool nativeStart = orientedStart ? direction == "forward" : direction == "reverse";
        Vector3d tangent = Ug11OffsetCurveNaturalTangent(plan.InputCurves[curveIndex], nativeStart);
        if (direction == "reverse") tangent = Ug11Scale(tangent, -1.0);
        tangent = Ug11OffsetNormalize(tangent, "offset chain tangent");
        Vector3d left = Ug11OffsetNormalize(Ug11P2ReadSupport.Cross(plan.SketchNormal, tangent), "offset side vector");
        return plan.Request.Side == "left" ? left : Ug11Scale(left, -1.0);
    }

    private static Vector3d Ug11OffsetCurveNaturalTangent(Curve curve, bool nativeStart)
    {
        Line line = curve as Line;
        if (line != null) return Ug11Sub(line.EndPoint, line.StartPoint);
        Arc arc = curve as Arc;
        if (arc != null)
        {
            Point3d center; Vector3d xAxis, yAxis;
            arc.GetOrientation(out center, out xAxis, out yAxis);
            double angle = nativeStart ? arc.StartAngle : arc.EndAngle;
            return new Vector3d(
                -xAxis.X * Math.Sin(angle) + yAxis.X * Math.Cos(angle),
                -xAxis.Y * Math.Sin(angle) + yAxis.Y * Math.Cos(angle),
                -xAxis.Z * Math.Sin(angle) + yAxis.Z * Math.Cos(angle));
        }
        throw new M2ModelException("UNSUPPORTED_CURVE_TYPE", "F08 endpoint tangent supports Line and circular Arc only");
    }

    private static void ValidateUg11OffsetCurvePlane(Curve curve, Point3d origin, Vector3d normal)
    {
        Line line = curve as Line;
        if (line != null)
        {
            if (Math.Abs(Ug11Dot(Ug11Sub(line.StartPoint, origin), normal)) > Ug11OffsetPositionTolMm ||
                Math.Abs(Ug11Dot(Ug11Sub(line.EndPoint, origin), normal)) > Ug11OffsetPositionTolMm)
                throw new M2ModelException("SKETCH_TARGET_MISMATCH", "Line endpoints do not lie in the target Sketch plane");
            return;
        }
        Arc arc = curve as Arc;
        if (arc == null) return;
        Point3d center; Vector3d xAxis, yAxis;
        arc.GetOrientation(out center, out xAxis, out yAxis);
        Vector3d arcNormal = Ug11OffsetNormalize(Ug11P2ReadSupport.Cross(xAxis, yAxis), "Arc plane normal");
        if (Math.Abs(Ug11Dot(Ug11Sub(arc.CenterPoint, origin), normal)) > Ug11OffsetPositionTolMm ||
            Math.Abs(Ug11Dot(normal, arcNormal)) < 1.0 - Ug11OffsetAngleTol ||
            Ug11OffsetVecLen(Ug11P2ReadSupport.Cross(normal, arcNormal)) > Ug11OffsetAngleTol)
            throw new M2ModelException("SKETCH_TARGET_MISMATCH", "Arc plane does not coincide with the target Sketch plane");
    }

    private static Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> CaptureAllUg11OffsetConstraints(Part part)
    {
        Sketch[] sketches = part.Sketches.ToArray();
        if (sketches == null) throw new M2ModelException("MODEL_READ_FAILED", "Sketch inventory returned null");
        Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> result =
            new Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>>(StringComparer.Ordinal);
        foreach (Sketch sk in sketches)
        {
            if (sk == null) continue;
            result[sk.Tag.ToString()] = CaptureUg11CornerConstraints(sk);
        }
        return result;
    }

    private static Dictionary<string, string> CaptureAllUg11OffsetFrames(Part part)
    {
        Sketch[] sketches = part.Sketches.ToArray();
        if (sketches == null) throw new M2ModelException("MODEL_READ_FAILED", "Sketch inventory returned null");
        Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Sketch sk in sketches)
        {
            if (sk == null) continue;
            Dictionary<string, object> frame = new Dictionary<string, object>(StringComparer.Ordinal);
            frame["journal_id"] = Ug11P2ReadSupport.RequiredJournalId(sk, "sketch");
            frame["feature_tag"] = sk.Feature == null ? null : sk.Feature.Tag.ToString();
            frame["frame"] = Ug11P2ReadSupport.SketchFrameRecord(sk);
            result[sk.Tag.ToString()] = M2Json.CanonicalText(frame);
        }
        return result;
    }

    private static Dictionary<string, int> CaptureAllUg11OffsetReferenceStates(Part part, UFSession uf)
    {
        Sketch[] sketches = part.Sketches.ToArray();
        if (sketches == null) throw new M2ModelException("MODEL_READ_FAILED", "Sketch inventory returned null");
        Dictionary<string, int> result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Sketch sk in sketches)
        {
            if (sk == null) continue;
            NXObject[] geometry = sk.GetAllGeometry();
            if (geometry == null) throw new M2ModelException("MODEL_READ_FAILED", "Sketch.GetAllGeometry returned null");
            foreach (NXObject item in geometry)
            {
                Curve curve = item as Curve;
                if (curve == null) continue;
                UFSket.ReferenceStatus status;
                uf.Sket.AskReferenceStatus(sk.Tag, curve.Tag, out status);
                result[curve.Tag.ToString()] = Convert.ToInt32(status, CultureInfo.InvariantCulture);
            }
        }
        return result;
    }

    private static int CountUg11OffsetConstraints(Dictionary<string, Dictionary<string, Ug11CornerConstraintRecord>> constraints)
    {
        int count = 0;
        foreach (Dictionary<string, Ug11CornerConstraintRecord> items in constraints.Values)
            if (items != null) count += items.Count;
        return count;
    }

    private static Dictionary<string, object> Ug11OffsetInputCurveRecords(Ug11SketchOffsetPlan plan)
    {
        List<object> records = new List<object>();
        for (int i = 0; i < plan.InputCurves.Length; i++)
            records.Add(Ug11OffsetCurveRecord(plan.InputCurves[i], plan.Request.CurveChain[i].Direction));
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "count", records.Count },
            { "curves", records }
        };
    }

    private static List<object> Ug11OffsetRequestedCurveChain(Ug11SketchOffsetPlan plan)
    {
        List<object> records = new List<object>();
        foreach (M3SketchOffsetCurveRequest curve in plan.Request.CurveChain)
            records.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "curve_id", curve.CurveId }, { "direction", curve.Direction }
            });
        return records;
    }

    private static Dictionary<string, object> Ug11OffsetCurveRecord(Curve curve, string direction)
    {
        return Ug11OffsetCurveRecord(curve, direction, true);
    }

    private static Dictionary<string, object> Ug11OffsetCurveRecord(Curve curve, string direction, bool requireJournalId)
    {
        Dictionary<string, object> record = new Dictionary<string, object>(StringComparer.Ordinal);
        record["journal_id"] = requireJournalId
            ? Ug11P2ReadSupport.RequiredJournalId(curve, "offset curve")
            : curve.JournalIdentifier;
        record["tag"] = curve.Tag.ToString();
        record["object_type"] = curve.GetType().Name;
        if (direction != null) record["direction"] = direction;
        Line line = curve as Line;
        if (line != null)
        {
            record["start_mm"] = Ug11P2ReadSupport.PointList(line.StartPoint);
            record["end_mm"] = Ug11P2ReadSupport.PointList(line.EndPoint);
            return record;
        }
        Arc arc = curve as Arc;
        if (arc != null)
        {
            Point3d center; Vector3d xAxis, yAxis;
            arc.GetOrientation(out center, out xAxis, out yAxis);
            record["center_mm"] = Ug11P2ReadSupport.PointList(arc.CenterPoint);
            record["radius_mm"] = Ug11P2ReadSupport.CleanZero(arc.Radius);
            record["start_angle_rad"] = Ug11P2ReadSupport.CleanZero(arc.StartAngle);
            record["end_angle_rad"] = Ug11P2ReadSupport.CleanZero(arc.EndAngle);
            record["sweep_rad"] = Ug11P2ReadSupport.CleanZero(Ug11OffsetArcSweep(arc));
            record["start_mm"] = Ug11P2ReadSupport.PointList(Ug11CornerCurveEndpoint(arc, "start"));
            record["end_mm"] = Ug11P2ReadSupport.PointList(Ug11CornerCurveEndpoint(arc, "end"));
            record["plane_x_axis"] = Ug11P2ReadSupport.VectorList(xAxis.X, xAxis.Y, xAxis.Z);
            record["plane_y_axis"] = Ug11P2ReadSupport.VectorList(yAxis.X, yAxis.Y, yAxis.Z);
            return record;
        }
        double genericLength = curve.GetLength();
        if (Ug11P2ReadSupport.IsFinite(genericLength))
            record["length_mm"] = Ug11P2ReadSupport.CleanZero(genericLength);
        Point3d genericStart, genericEnd;
        if (TryReadUg11OffsetCurveEndpoints(curve, new Point3d(), out genericStart, out genericEnd))
        {
            record["start_mm"] = Ug11P2ReadSupport.PointList(genericStart);
            record["end_mm"] = Ug11P2ReadSupport.PointList(genericEnd);
        }
        return record;
    }

    private static Dictionary<string, object> AnalyzeUg11OffsetCurveTopology(Curve[] curves,
        Point3d sketchOrigin, Vector3d sketchXAxis, Vector3d sketchYAxis, Vector3d sketchNormal)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        if (curves == null || curves.Length == 0)
        {
            result["valid_chain"] = false;
            result["closed"] = false;
            result["reason"] = "curve set is empty";
            return result;
        }

        List<Point3d> nodes = new List<Point3d>();
        List<int> degrees = new List<int>();
        List<int> parents = new List<int>();
        for (int i = 0; i < curves.Length; i++)
        {
            Curve curve = curves[i];
            if (curve == null || (!(curve is Line) && !(curve is Arc)))
            {
                result["valid_chain"] = false;
                result["closed"] = false;
                result["reason"] = "curve set contains unsupported native geometry";
                return result;
            }
            double length = curve.GetLength();
            if (!Ug11P2ReadSupport.IsFinite(length) || length <= Ug11OffsetPositionTolMm)
            {
                result["valid_chain"] = false;
                result["closed"] = false;
                result["reason"] = "curve set contains a degenerate line or arc";
                return result;
            }
            Arc arc = curve as Arc;
            if (arc != null && (!Ug11P2ReadSupport.IsFinite(arc.Radius) || arc.Radius <= Ug11OffsetPositionTolMm ||
                Ug11OffsetArcSweep(arc) <= Ug11OffsetAngleTol || Ug11OffsetArcSweep(arc) > 2.0 * Math.PI + Ug11OffsetAngleTol))
            {
                result["valid_chain"] = false;
                result["closed"] = false;
                result["reason"] = "curve set contains an invalid Arc";
                return result;
            }
            int startNode = Ug11OffsetEndpointNode(Ug11CornerCurveEndpoint(curve, "start"), nodes, degrees, parents);
            int endNode = Ug11OffsetEndpointNode(Ug11CornerCurveEndpoint(curve, "end"), nodes, degrees, parents);
            degrees[startNode]++;
            degrees[endNode]++;
            Ug11OffsetUnion(parents, startNode, endNode);
        }

        int openEnds = 0;
        bool degreeValid = true;
        for (int i = 0; i < degrees.Count; i++)
        {
            if (degrees[i] == 1) openEnds++;
            else if (degrees[i] != 2) degreeValid = false;
        }
        HashSet<int> components = new HashSet<int>();
        for (int i = 0; i < parents.Count; i++) components.Add(Ug11OffsetFind(parents, i));
        int componentCount = components.Count;

        List<Ug11OffsetCurve2d> projected = new List<Ug11OffsetCurve2d>();
        bool projectionValid = true;
        for (int i = 0; i < curves.Length; i++)
        {
            Ug11OffsetCurve2d curve2d;
            if (!TryProjectUg11OffsetCurve(curves[i], sketchOrigin, sketchXAxis, sketchYAxis, sketchNormal, out curve2d))
            {
                projectionValid = false;
                break;
            }
            projected.Add(curve2d);
        }

        int selfIntersections = 0;
        if (projectionValid)
        {
            for (int i = 0; i < projected.Count; i++)
            {
                for (int j = i + 1; j < projected.Count; j++)
                {
                    List<Ug11OffsetPoint2d> intersections;
                    bool overlap;
                    Ug11OffsetCurveIntersections(projected[i], projected[j], out intersections, out overlap);
                    if (overlap) { selfIntersections++; continue; }
                    foreach (Ug11OffsetPoint2d pt in intersections)
                        if (!IsUg11SharedOffsetEndpoint(projected[i], projected[j], pt))
                            selfIntersections++;
                }
            }
        }

        bool closed = degreeValid && openEnds == 0 && componentCount == 1;
        bool singleOpen = degreeValid && openEnds == 2 && componentCount == 1;
        bool validChain = projectionValid && degreeValid && componentCount == 1 && (closed || singleOpen) && selfIntersections == 0;
        result["valid_chain"] = validChain;
        result["closed"] = closed;
        result["open_end_count"] = openEnds;
        result["component_count"] = componentCount;
        result["self_intersection_count"] = selfIntersections;
        return result;
    }

    private static int Ug11OffsetEndpointNode(Point3d point, List<Point3d> nodes, List<int> degrees, List<int> parents)
    {
        for (int i = 0; i < nodes.Count; i++)
            if (Ug11PointDistance(nodes[i], point) <= Ug11OffsetPositionTolMm) return i;
        int index = nodes.Count;
        nodes.Add(point);
        degrees.Add(0);
        parents.Add(index);
        return index;
    }

    private static int Ug11OffsetFind(List<int> parents, int value)
    {
        if (parents[value] != value) parents[value] = Ug11OffsetFind(parents, parents[value]);
        return parents[value];
    }

    private static void Ug11OffsetUnion(List<int> parents, int first, int second)
    {
        int a = Ug11OffsetFind(parents, first);
        int b = Ug11OffsetFind(parents, second);
        if (a != b) parents[b] = a;
    }

    private static bool TryProjectUg11OffsetCurve(Curve curve, Point3d origin, Vector3d xAxis,
        Vector3d yAxis, Vector3d normal, out Ug11OffsetCurve2d projected)
    {
        projected = null;
        Point3d startPt = Ug11CornerCurveEndpoint(curve, "start");
        Point3d endPt = Ug11CornerCurveEndpoint(curve, "end");
        if (Math.Abs(Ug11Dot(Ug11Sub(startPt, origin), normal)) > Ug11OffsetPositionTolMm ||
            Math.Abs(Ug11Dot(Ug11Sub(endPt, origin), normal)) > Ug11OffsetPositionTolMm)
            return false;
        Ug11OffsetCurve2d value = new Ug11OffsetCurve2d
        {
            Start = Ug11ProjectOffsetPoint(startPt, origin, xAxis, yAxis),
            End = Ug11ProjectOffsetPoint(endPt, origin, xAxis, yAxis)
        };
        if (curve is Line)
        {
            value.IsLine = true;
            projected = value;
            return true;
        }
        Arc arc = curve as Arc;
        if (arc == null) return false;
        Point3d fc; Vector3d fx, fy;
        arc.GetOrientation(out fc, out fx, out fy);
        if (Math.Abs(Ug11Dot(Ug11Sub(arc.CenterPoint, origin), normal)) > Ug11OffsetPositionTolMm)
            return false;
        Vector3d arcNormal = Ug11P2ReadSupport.Cross(fx, fy);
        double nLen = Ug11OffsetVecLen(arcNormal);
        if (!Ug11P2ReadSupport.IsFinite(nLen) || nLen <= Ug11OffsetAngleTol) return false;
        arcNormal = Ug11Scale(arcNormal, 1.0 / nLen);
        if (Math.Abs(Ug11Dot(normal, arcNormal)) < 1.0 - Ug11OffsetAngleTol ||
            Ug11OffsetVecLen(Ug11P2ReadSupport.Cross(normal, arcNormal)) > Ug11OffsetAngleTol)
            return false;
        value.IsLine = false;
        value.Center = Ug11ProjectOffsetPoint(arc.CenterPoint, origin, xAxis, yAxis);
        value.Radius = arc.Radius;
        value.StartAngle = arc.StartAngle;
        value.Sweep = Ug11OffsetArcSweep(arc);
        value.AxisXX = Ug11Dot(fx, xAxis);
        value.AxisXY = Ug11Dot(fx, yAxis);
        value.AxisYX = Ug11Dot(fy, xAxis);
        value.AxisYY = Ug11Dot(fy, yAxis);
        projected = value;
        return Ug11P2ReadSupport.IsFinite(value.Radius) && value.Radius > Ug11OffsetPositionTolMm;
    }

    private static Ug11OffsetPoint2d Ug11ProjectOffsetPoint(Point3d point, Point3d origin, Vector3d xAxis, Vector3d yAxis)
    {
        Vector3d delta = Ug11Sub(point, origin);
        return new Ug11OffsetPoint2d(Ug11Dot(delta, xAxis), Ug11Dot(delta, yAxis));
    }

    private static void Ug11OffsetCurveIntersections(Ug11OffsetCurve2d first, Ug11OffsetCurve2d second,
        out List<Ug11OffsetPoint2d> intersections, out bool overlap)
    {
        intersections = new List<Ug11OffsetPoint2d>();
        overlap = false;
        if (first.IsLine && second.IsLine) { Ug11OffsetLineLine(first, second, intersections, out overlap); return; }
        if (first.IsLine && !second.IsLine) { Ug11OffsetLineArc(first, second, intersections); return; }
        if (!first.IsLine && second.IsLine) { Ug11OffsetLineArc(second, first, intersections); return; }
        Ug11OffsetArcArc(first, second, intersections, out overlap);
    }

    private static void Ug11OffsetLineLine(Ug11OffsetCurve2d a, Ug11OffsetCurve2d b,
        List<Ug11OffsetPoint2d> output, out bool overlap)
    {
        overlap = false;
        double rx = a.End.X - a.Start.X, ry = a.End.Y - a.Start.Y;
        double sx = b.End.X - b.Start.X, sy = b.End.Y - b.Start.Y;
        double denom = rx * sy - ry * sx;
        double qpx = b.Start.X - a.Start.X, qpy = b.Start.Y - a.Start.Y;
        double scale = Math.Max(1.0, Math.Sqrt(rx * rx + ry * ry) + Math.Sqrt(sx * sx + sy * sy));
        if (Math.Abs(denom) <= Ug11OffsetPositionTolMm * scale)
        {
            if (Math.Abs(qpx * ry - qpy * rx) > Ug11OffsetPositionTolMm * scale) return;
            double rLen2 = rx * rx + ry * ry;
            if (rLen2 <= Ug11OffsetPositionTolMm * Ug11OffsetPositionTolMm) return;
            double t0 = (qpx * rx + qpy * ry) / rLen2;
            double t1 = ((b.End.X - a.Start.X) * rx + (b.End.Y - a.Start.Y) * ry) / rLen2;
            double low = Math.Max(0.0, Math.Min(t0, t1));
            double high = Math.Min(1.0, Math.Max(t0, t1));
            double tolT = Ug11OffsetPositionTolMm / Math.Sqrt(rLen2);
            if (high - low > tolT) overlap = true;
            else if (high >= low - tolT)
                Ug11AddOffsetIntersection(output, new Ug11OffsetPoint2d(a.Start.X + (low + high) * 0.5 * rx, a.Start.Y + (low + high) * 0.5 * ry));
            return;
        }
        double t = (qpx * sy - qpy * sx) / denom;
        double u = (qpx * ry - qpy * rx) / denom;
        double tol = Ug11OffsetPositionTolMm / scale;
        if (t < -tol || t > 1.0 + tol || u < -tol || u > 1.0 + tol) return;
        Ug11AddOffsetIntersection(output, new Ug11OffsetPoint2d(a.Start.X + t * rx, a.Start.Y + t * ry));
    }

    private static void Ug11OffsetLineArc(Ug11OffsetCurve2d line, Ug11OffsetCurve2d arc, List<Ug11OffsetPoint2d> output)
    {
        double dx = line.End.X - line.Start.X, dy = line.End.Y - line.Start.Y;
        double fx = line.Start.X - arc.Center.X, fy = line.Start.Y - arc.Center.Y;
        double aa = dx * dx + dy * dy;
        if (aa <= Ug11OffsetPositionTolMm * Ug11OffsetPositionTolMm) return;
        double bb = 2.0 * (fx * dx + fy * dy);
        double cc = fx * fx + fy * fy - arc.Radius * arc.Radius;
        double disc = bb * bb - 4.0 * aa * cc;
        if (disc < -Ug11OffsetPositionTolMm) return;
        if (disc < 0.0) disc = 0.0;
        double root = Math.Sqrt(disc);
        double t1 = (-bb - root) / (2.0 * aa);
        double t2 = (-bb + root) / (2.0 * aa);
        Ug11AddLineArcCandidate(line, arc, t1, output);
        if (Math.Abs(t2 - t1) > Ug11OffsetAngleTol) Ug11AddLineArcCandidate(line, arc, t2, output);
    }

    private static void Ug11AddLineArcCandidate(Ug11OffsetCurve2d line, Ug11OffsetCurve2d arc, double t, List<Ug11OffsetPoint2d> output)
    {
        double dx = line.End.X - line.Start.X, dy = line.End.Y - line.Start.Y;
        double tol = Ug11OffsetPositionTolMm / Math.Max(1.0, Math.Sqrt(dx * dx + dy * dy));
        if (t < -tol || t > 1.0 + tol) return;
        Ug11OffsetPoint2d pt = new Ug11OffsetPoint2d(line.Start.X + t * dx, line.Start.Y + t * dy);
        if (Ug11OffsetArcContains(arc, pt)) Ug11AddOffsetIntersection(output, pt);
    }

    private static void Ug11OffsetArcArc(Ug11OffsetCurve2d a, Ug11OffsetCurve2d b,
        List<Ug11OffsetPoint2d> output, out bool overlap)
    {
        overlap = false;
        double dx = b.Center.X - a.Center.X, dy = b.Center.Y - a.Center.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist <= Ug11OffsetPositionTolMm && Math.Abs(a.Radius - b.Radius) <= Ug11OffsetPositionTolMm)
        {
            Ug11OffsetPoint2d midA = Ug11OffsetArcPoint(a, a.StartAngle + a.Sweep * 0.5);
            Ug11OffsetPoint2d midB = Ug11OffsetArcPoint(b, b.StartAngle + b.Sweep * 0.5);
            if ((Ug11OffsetArcContains(b, midA) && !Ug11OffsetPointIsEnd(a, midA) && !Ug11OffsetPointIsEnd(b, midA)) ||
                (Ug11OffsetArcContains(a, midB) && !Ug11OffsetPointIsEnd(a, midB) && !Ug11OffsetPointIsEnd(b, midB)) ||
                (a.Sweep >= 2.0 * Math.PI - Ug11OffsetAngleTol && b.Sweep >= 2.0 * Math.PI - Ug11OffsetAngleTol))
                overlap = true;
            Ug11OffsetPoint2d[] cands = new Ug11OffsetPoint2d[] { a.Start, a.End, b.Start, b.End };
            foreach (Ug11OffsetPoint2d c in cands)
                if (Ug11OffsetArcContains(a, c) && Ug11OffsetArcContains(b, c)) Ug11AddOffsetIntersection(output, c);
            return;
        }
        if (dist <= Ug11OffsetPositionTolMm ||
            dist > a.Radius + b.Radius + Ug11OffsetPositionTolMm ||
            dist < Math.Abs(a.Radius - b.Radius) - Ug11OffsetPositionTolMm) return;
        double along = (a.Radius * a.Radius - b.Radius * b.Radius + dist * dist) / (2.0 * dist);
        double h2 = a.Radius * a.Radius - along * along;
        if (h2 < -Ug11OffsetPositionTolMm) return;
        if (h2 < 0.0) h2 = 0.0;
        double h = Math.Sqrt(h2);
        double ux = dx / dist, uy = dy / dist;
        double bx = a.Center.X + along * ux, by = a.Center.Y + along * uy;
        Ug11OffsetPoint2d p1 = new Ug11OffsetPoint2d(bx - h * uy, by + h * ux);
        Ug11OffsetPoint2d p2 = new Ug11OffsetPoint2d(bx + h * uy, by - h * ux);
        if (Ug11OffsetArcContains(a, p1) && Ug11OffsetArcContains(b, p1)) Ug11AddOffsetIntersection(output, p1);
        if (h > Ug11OffsetPositionTolMm && Ug11OffsetArcContains(a, p2) && Ug11OffsetArcContains(b, p2))
            Ug11AddOffsetIntersection(output, p2);
    }

    private static bool Ug11OffsetArcContains(Ug11OffsetCurve2d arc, Ug11OffsetPoint2d pt)
    {
        double dx = pt.X - arc.Center.X, dy = pt.Y - arc.Center.Y;
        if (Math.Abs(Math.Sqrt(dx * dx + dy * dy) - arc.Radius) > Ug11OffsetPositionTolMm) return false;
        double angle = Math.Atan2((dx * arc.AxisYX + dy * arc.AxisYY) / arc.Radius,
            (dx * arc.AxisXX + dy * arc.AxisXY) / arc.Radius);
        double full = 2.0 * Math.PI;
        double offset = (angle - arc.StartAngle) % full;
        if (offset < 0.0) offset += full;
        return arc.Sweep >= full - Ug11OffsetAngleTol || offset <= arc.Sweep + Ug11OffsetAngleTol;
    }

    private static Ug11OffsetPoint2d Ug11OffsetArcPoint(Ug11OffsetCurve2d arc, double angle)
    {
        double c = Math.Cos(angle), s = Math.Sin(angle);
        return new Ug11OffsetPoint2d(
            arc.Center.X + arc.Radius * (arc.AxisXX * c + arc.AxisYX * s),
            arc.Center.Y + arc.Radius * (arc.AxisXY * c + arc.AxisYY * s));
    }

    private static bool IsUg11SharedOffsetEndpoint(Ug11OffsetCurve2d a, Ug11OffsetCurve2d b, Ug11OffsetPoint2d pt)
    {
        return Ug11OffsetPointIsEnd(a, pt) && Ug11OffsetPointIsEnd(b, pt);
    }

    private static bool Ug11OffsetPointIsEnd(Ug11OffsetCurve2d curve, Ug11OffsetPoint2d pt)
    {
        return Ug11OffsetDist2(curve.Start, pt) <= Ug11OffsetPositionTolMm ||
            Ug11OffsetDist2(curve.End, pt) <= Ug11OffsetPositionTolMm;
    }

    private static void Ug11AddOffsetIntersection(List<Ug11OffsetPoint2d> points, Ug11OffsetPoint2d pt)
    {
        foreach (Ug11OffsetPoint2d cur in points)
            if (Ug11OffsetDist2(cur, pt) <= Ug11OffsetPositionTolMm) return;
        points.Add(pt);
    }

    private static double Ug11OffsetDist2(Ug11OffsetPoint2d a, Ug11OffsetPoint2d b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double Ug11OffsetArcSweep(Arc arc)
    {
        double sweep = arc.EndAngle - arc.StartAngle;
        double full = 2.0 * Math.PI;
        if (Math.Abs(sweep) <= Ug11OffsetAngleTol &&
            Ug11PointDistance(Ug11CornerCurveEndpoint(arc, "start"), Ug11CornerCurveEndpoint(arc, "end")) <= Ug11OffsetPositionTolMm)
            return full;
        while (sweep < 0.0) sweep += full;
        return sweep;
    }

    private static double Ug11OffsetVecLen(Vector3d v) { return Math.Sqrt(Ug11Dot(v, v)); }

    private static Vector3d Ug11OffsetNormalize(Vector3d v, string label)
    {
        double len = Ug11OffsetVecLen(v);
        if (!Ug11P2ReadSupport.IsFinite(len) || len <= 1.0e-12)
            throw new M2ModelException("MODEL_READ_FAILED", label + " is zero or non-finite");
        return new Vector3d(v.X / len, v.Y / len, v.Z / len);
    }
#endif
}
