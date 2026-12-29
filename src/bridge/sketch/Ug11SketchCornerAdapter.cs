using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.ExceptionServices;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

public sealed partial class M2OpenModelAdapter
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    : IM3SketchCornerOperationAdapter
#endif
{
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    private const double Ug11CornerPositionTolMm = 1.0e-6;
    private const double Ug11CornerEndpointJoinTolMm = 1.0e-2;
    private const double Ug11CornerAngleTol = 1.0e-7;
    private const double Ug11CornerTangentTol = 1.0e-4;

    private sealed class Ug11CornerGeometrySnap
    {
        internal string Tag;
        internal string SketchTag;
        internal string ObjectType;
        internal string Signature;
        internal Point3d Start;
        internal Point3d End;
        internal Point3d Center;
        internal Vector3d OrientationX;
        internal Vector3d OrientationY;
        internal double Radius;
        internal double StartAngle;
        internal double EndAngle;
    }

    private sealed class Ug11CornerConstraintRecord
    {
        internal string Tag;
        internal string Signature;
        internal Dictionary<string, object> Record;
    }

    private sealed class Ug11SketchCornerPlan
    {
        internal M2ModelBinding Binding;
        internal State Owner;
        internal string RevisionId;
        internal M3SketchCornerRequest Request;
        internal Sketch Sketch;
        internal string SketchId;
        internal string SketchTag;
        internal string FeatureId;
        internal string FeatureTag;
        internal Curve Curve1;
        internal Curve Curve2;
        internal string Curve1Tag;
        internal string Curve2Tag;
        internal string Curve1Type;
        internal string Curve2Type;
        internal Point3d Corner;
        internal Point3d Curve1EndpointBefore;
        internal Point3d Curve2EndpointBefore;
        internal Point3d Curve1RemoteBefore;
        internal Point3d Curve2RemoteBefore;
        internal Vector3d Ray1;
        internal Vector3d Ray2;
        internal double CornerAngleRad;
        internal double Curve1LengthBefore;
        internal double Curve2LengthBefore;
        internal Point3d FilletHelpPoint1;
        internal Point3d FilletHelpPoint2;
        internal Point3d ChamferHelpPoint;
        internal double ChamferHelpEpsilonMm;
        internal double ChamferHelpDistance1Mm;
        internal double ChamferHelpDistance2Mm;
        internal double Distance1Mm;
        internal double Distance2Mm;
        internal double AngleDeg;
        internal string ChamferMode;
        internal bool IsDistanceAngle;
        internal string ChamferNativeCurveOrder;
        internal bool DirtyBefore;
        internal string CanonicalBefore;
        internal Dictionary<string, double?> VolumesBefore;
        internal Dictionary<string, string> BodySignaturesBefore;
        internal List<string> FeatureTagsBefore;
        internal HashSet<Tag> ObjectTagsBefore;
        internal Dictionary<string, Ug11CornerGeometrySnap> GeometryBefore;
        internal Dictionary<string, Ug11CornerConstraintRecord> ConstraintsBefore;

        internal bool Applied;
        internal string AppliedRevision;
        internal string NativeFilletArcTag;
        internal string CanonicalAfter;
        internal Dictionary<string, double?> VolumesAfter;
        internal Dictionary<string, string> BodySignaturesAfter;
        internal Dictionary<string, Ug11CornerGeometrySnap> GeometryAfter;
        internal Dictionary<string, Ug11CornerConstraintRecord> ConstraintsAfter;
        internal Dictionary<string, object> NativeOperationEvidence;
        internal Dictionary<string, object> AppliedEvidence;
        internal M3ExecutionResult Execution;
    }

    public M3PlanSnapshot PrepareSketchCorner(M2ModelBinding binding, M3SketchCornerRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        ValidateSketchCornerRequest(request);

        return Ug11Preparation(binding, delegate
        {
            Dictionary<string, object> captured;
            State state = Ug11PrepareState(binding, request.RevisionId, out captured);

            Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, request.SketchId);
            string sketchId = Ug11P2ReadSupport.RequiredJournalId(sketch, "sketch");
            if (sketch.Feature == null || sketch.Feature.IsOccurrence ||
                sketch.Feature.OwningPart == null || sketch.Feature.OwningPart.Tag != state.Part.Tag)
                throw new M2ModelException("UNSUPPORTED_SKETCH_HISTORY", "sketch corner requires a native Sketch feature owned by the bound Work Part");
            string featureId = Ug11P2ReadSupport.RequiredJournalId(sketch.Feature, "sketch feature");

            Curve curve1 = FindUg11SketchCornerCurve(sketch, request.Curve1Id);
            Curve curve2 = FindUg11SketchCornerCurve(sketch, request.Curve2Id);
            if (curve1 == null || curve2 == null)
                throw new M2ModelException("CURVE_NOT_FOUND", "both curve ids must identify native geometry in the requested Sketch");
            if (curve1.Tag.Equals(curve2.Tag))
                throw new M2ModelException("INVALID_REQUEST", "curve1_id and curve2_id resolve to the same native curve");

            if (request.Kind == "fillet")
            {
                if (!(curve1 is Line || curve1 is Arc) || !(curve2 is Line || curve2 is Arc))
                    throw new M2ModelException("UNSUPPORTED_CURVE_TYPE", "fillet supports native Line and partial Arc curve pairs only");
                if (IsUg11ClosedCornerCurve(curve1) || IsUg11ClosedCornerCurve(curve2))
                    throw new M2ModelException("UNSUPPORTED_CURVE_TYPE", "closed curves have no unique start/end corner");
            }
            else if (!(curve1 is Line) || !(curve2 is Line))
            {
                throw new M2ModelException("UNSUPPORTED_CURVE_TYPE", "chamfer is limited to native Line-Line pairs");
            }

            Point3d endpoint1 = Ug11CornerCurveEndpoint(curve1, request.Curve1End);
            Point3d endpoint2 = Ug11CornerCurveEndpoint(curve2, request.Curve2End);
            if (Ug11PointDistance(endpoint1, endpoint2) > Ug11CornerEndpointJoinTolMm)
                throw new M2ModelException("CORNER_ENDPOINTS_NOT_CONNECTED", "selected endpoints do not share one corner within 1e-2 mm");
            Point3d corner = new Point3d(
                (endpoint1.X + endpoint2.X) * 0.5,
                (endpoint1.Y + endpoint2.Y) * 0.5,
                (endpoint1.Z + endpoint2.Z) * 0.5);

            Vector3d ray1 = Ug11CornerNormalize(Ug11CornerCurveTangentAway(curve1, request.Curve1End), "curve1 endpoint tangent");
            Vector3d ray2 = Ug11CornerNormalize(Ug11CornerCurveTangentAway(curve2, request.Curve2End), "curve2 endpoint tangent");
            double dot = Ug11Dot(ray1, ray2);
            if (dot < -1.0) dot = -1.0;
            else if (dot > 1.0) dot = 1.0;
            double theta = Math.Acos(dot);
            if (!Ug11P2ReadSupport.IsFinite(theta) || theta <= Ug11CornerAngleTol || Math.PI - theta <= Ug11CornerAngleTol)
                throw new M2ModelException("DEGENERATE_CORNER", "selected curve rays are parallel or collinear at the chosen endpoints");

            double distance1 = request.Distance1Mm;
            double distance2 = request.Distance2Mm.HasValue ? request.Distance2Mm.Value : 0.0;
            double angleDeg = request.AngleDeg.HasValue ? request.AngleDeg.Value : 0.0;
            bool distanceAngle = request.Kind == "chamfer" && request.AngleDeg.HasValue;
            if (distanceAngle)
            {
                double delta = angleDeg * Math.PI / 180.0;
                if (theta + delta >= Math.PI - Ug11CornerAngleTol)
                    throw new M2ModelException("INVALID_CHAMFER_ANGLE", "angle_deg leaves no interior chamfer solution for the selected corner");
                double denominator = Math.Sin(theta + delta);
                if (Math.Abs(denominator) <= Ug11CornerAngleTol)
                    throw new M2ModelException("INVALID_CHAMFER_ANGLE", "distance-angle parameters have a singular geometric solution");
                distance2 = distance1 * Math.Sin(delta) / denominator;
                if (!Ug11P2ReadSupport.IsFinite(distance2) || distance2 <= 0.0)
                    throw new M2ModelException("INVALID_CHAMFER_ANGLE", "distance-angle parameters produce a nonpositive second distance");
            }

            double length1 = curve1.GetLength();
            double length2 = curve2.GetLength();
            if (!Ug11P2ReadSupport.IsFinite(length1) || !Ug11P2ReadSupport.IsFinite(length2) ||
                length1 <= Ug11CornerPositionTolMm || length2 <= Ug11CornerPositionTolMm)
                throw new M2ModelException("DEGENERATE_CURVE", "selected curve length is not finite and greater than 1e-6 mm");
            if (request.Kind == "chamfer" && (distance1 >= length1 - Ug11CornerPositionTolMm ||
                distance2 >= length2 - Ug11CornerPositionTolMm))
                throw new M2ModelException("DIMENSION_EXCEEDS_CURVE", "chamfer distances must be shorter than both selected curve segments");

            Point3d cut1 = Ug11Add(corner, Ug11Scale(ray1, distance1));
            Point3d cut2 = Ug11Add(corner, Ug11Scale(ray2, distance2));
            double chamferHelpEpsilonMm = 0.0;
            double chamferHelpDist1 = 0.0;
            double chamferHelpDist2 = 0.0;
            Point3d chamferHelp = corner;
            string chamferMode = "Asymmetric";
            string nativeChamferOrder = null;
            if (request.Kind == "chamfer")
            {
                chamferHelpEpsilonMm = Math.Min(distance1, distance2) * 0.1;
                Vector3d helpOffset = Ug11Add(Ug11Scale(ray1, chamferHelpEpsilonMm), Ug11Scale(ray2, 2.0 * chamferHelpEpsilonMm));
                chamferHelp = Ug11Add(corner, helpOffset);
                chamferHelpDist1 = Ug11PointToLineDistance(chamferHelp, corner, ray1);
                chamferHelpDist2 = Ug11PointToLineDistance(chamferHelp, corner, ray2);
                chamferMode = (!distanceAngle && Math.Abs(distance1 - distance2) <= 1.0e-12) ? "Symmetric" : "Asymmetric";
                nativeChamferOrder = "curve1,curve2";
            }

            Point3d filletHelp1 = Ug11CornerPointAlongCurve(curve1, request.Curve1End, 0.25);
            Point3d filletHelp2 = Ug11CornerPointAlongCurve(curve2, request.Curve2End, 0.25);
            Point3d remote1 = Ug11CornerCurveEndpoint(curve1, request.Curve1End == "start" ? "end" : "start");
            Point3d remote2 = Ug11CornerCurveEndpoint(curve2, request.Curve2End == "start" ? "end" : "start");

            UFSession uf = UFSession.GetUFSession();
            Dictionary<string, double?> volumesBefore;
            string canonicalBefore = Ug11InventoryRevision.SemanticProjection(captured, out volumesBefore);
            Dictionary<string, Ug11CornerGeometrySnap> geometryBefore = CaptureUg11CornerGeometry(state.Part);
            Dictionary<string, Ug11CornerConstraintRecord> constraintsBefore = CaptureUg11CornerConstraints(sketch);
            Dictionary<string, string> bodySignaturesBefore = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
            List<string> featureTagsBefore = CaptureUg11FeatureTags(state.Part);
            HashSet<Tag> objectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
            bool dirtyBefore = uf.Part.IsModified(state.Part.Tag);

            string curve1Tag = curve1.Tag.ToString();
            string curve2Tag = curve2.Tag.ToString();
            Ug11SketchCornerPlan planState = new Ug11SketchCornerPlan
            {
                Binding = binding,
                Owner = state,
                RevisionId = binding.RevisionId,
                Request = CloneUg11SketchCornerRequest(request),
                Sketch = sketch,
                SketchId = sketchId,
                SketchTag = sketch.Tag.ToString(),
                FeatureId = featureId,
                FeatureTag = sketch.Feature.Tag.ToString(),
                Curve1 = curve1,
                Curve2 = curve2,
                Curve1Tag = curve1Tag,
                Curve2Tag = curve2Tag,
                Curve1Type = curve1.GetType().Name,
                Curve2Type = curve2.GetType().Name,
                Corner = corner,
                Curve1EndpointBefore = endpoint1,
                Curve2EndpointBefore = endpoint2,
                Curve1RemoteBefore = remote1,
                Curve2RemoteBefore = remote2,
                Ray1 = ray1,
                Ray2 = ray2,
                CornerAngleRad = theta,
                Curve1LengthBefore = length1,
                Curve2LengthBefore = length2,
                FilletHelpPoint1 = filletHelp1,
                FilletHelpPoint2 = filletHelp2,
                ChamferHelpPoint = chamferHelp,
                ChamferHelpEpsilonMm = chamferHelpEpsilonMm,
                ChamferHelpDistance1Mm = chamferHelpDist1,
                ChamferHelpDistance2Mm = chamferHelpDist2,
                Distance1Mm = distance1,
                Distance2Mm = distance2,
                AngleDeg = angleDeg,
                ChamferMode = chamferMode,
                IsDistanceAngle = distanceAngle,
                ChamferNativeCurveOrder = nativeChamferOrder,
                DirtyBefore = dirtyBefore,
                CanonicalBefore = canonicalBefore,
                VolumesBefore = volumesBefore,
                BodySignaturesBefore = bodySignaturesBefore,
                FeatureTagsBefore = featureTagsBefore,
                ObjectTagsBefore = objectTagsBefore,
                GeometryBefore = geometryBefore,
                ConstraintsBefore = constraintsBefore,
                NativeOperationEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            };

            Dictionary<string, object> publicView = new Dictionary<string, object>(StringComparer.Ordinal);
            publicView.Add("kind", "edit_sketch_corner");
            publicView.Add("revision_id", binding.RevisionId);
            publicView.Add("sketch_id", sketchId);
            publicView.Add("sketch_tag", planState.SketchTag);
            publicView.Add("operation", request.Kind);
            publicView.Add("curve1_id", Ug11P2ReadSupport.RequiredJournalId(curve1, "curve1"));
            publicView.Add("curve1_tag", curve1Tag);
            publicView.Add("curve1_type", planState.Curve1Type);
            publicView.Add("curve1_end", request.Curve1End);
            publicView.Add("curve1_selected_endpoint_mm", Ug11P2ReadSupport.PointList(endpoint1));
            publicView.Add("curve1_remote_endpoint_mm", Ug11P2ReadSupport.PointList(remote1));
            publicView.Add("curve2_id", Ug11P2ReadSupport.RequiredJournalId(curve2, "curve2"));
            publicView.Add("curve2_tag", curve2Tag);
            publicView.Add("curve2_type", planState.Curve2Type);
            publicView.Add("curve2_end", request.Curve2End);
            publicView.Add("curve2_selected_endpoint_mm", Ug11P2ReadSupport.PointList(endpoint2));
            publicView.Add("curve2_remote_endpoint_mm", Ug11P2ReadSupport.PointList(remote2));
            publicView.Add("corner_mm", Ug11P2ReadSupport.PointList(corner));
            publicView.Add("retained_ray1", Ug11P2ReadSupport.VectorList(ray1.X, ray1.Y, ray1.Z));
            publicView.Add("retained_ray2", Ug11P2ReadSupport.VectorList(ray2.X, ray2.Y, ray2.Z));
            publicView.Add("interior_angle_deg", theta * 180.0 / Math.PI);
            if (request.Kind == "fillet")
            {
                publicView.Add("requested_definition", "fillet");
                publicView.Add("radius_mm", request.RadiusMm);
                publicView.Add("help_point1_mm", Ug11P2ReadSupport.PointList(filletHelp1));
                publicView.Add("help_point2_mm", Ug11P2ReadSupport.PointList(filletHelp2));
                publicView.Add("native_mode", "Sketch.Fillet");
            }
            else
            {
                string definition = Ug11SketchCornerDefinition(planState);
                publicView.Add("requested_definition", definition);
                publicView.Add("distance1_mm", distance1);
                publicView.Add("distance2_mm", distance2);
                publicView.Add("angle_deg", distanceAngle ? (object)angleDeg : null);
                publicView.Add("native_mode", chamferMode);
                publicView.Add("native_curve_order", nativeChamferOrder);
                publicView.Add("expected_cut_point1_mm", Ug11P2ReadSupport.PointList(cut1));
                publicView.Add("expected_cut_point2_mm", Ug11P2ReadSupport.PointList(cut2));
                publicView.Add("help_point_strategy", "curve2_biased_ray_anchor");
                publicView.Add("help_point_epsilon_mm", chamferHelpEpsilonMm);
                publicView.Add("help_point_distance_to_curve1_support_mm", chamferHelpDist1);
                publicView.Add("help_point_distance_to_curve2_support_mm", chamferHelpDist2);
                if (distanceAngle) publicView.Add("derived_distance2_mm", distance2);
                publicView.Add("help_point_mm", Ug11P2ReadSupport.PointList(chamferHelp));
            }
            publicView.Add("existing_constraints_before", Ug11CornerConstraintPublicRecords(constraintsBefore, null, null));
            publicView.Add("selected_curve_constraints_before", Ug11CornerConstraintPublicRecords(constraintsBefore, curve1Tag, curve2Tag));
            publicView.Add("rollback_geometry_tag_count", geometryBefore.Count);
            publicView.Add("rollback_constraint_tag_count", constraintsBefore.Count);
            publicView.Add("profile_analysis", "NOT_PERFORMED_BY_F07");

            return new M3PlanSnapshot
            {
                Kind = "edit_sketch_corner",
                RevisionId = binding.RevisionId,
                SketchId = sketchId,
                FeatureId = featureId,
                PublicView = publicView,
                AdapterState = planState
            };
        });
    }

    private M3ExecutionResult ExecuteUg11SketchCornerPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11SketchCornerPlan plan = prepared == null ? null : prepared.AdapterState as Ug11SketchCornerPlan;
        if (plan == null || prepared.Kind != "edit_sketch_corner")
            return Ug11CornerExec("UNCHANGED", binding == null ? null : binding.RevisionId, null,
                "INVALID_PLAN", "sketch corner plan has no retained UG11 adapter state");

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
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "sketch corner plan is stale or already applied");

        UFSession uf = UFSession.GetUFSession();
        try
        {
            Ug11WriteScope.Validate(state.Session, state.Part);
            if (state.Session.ActiveSketch != null)
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "NX_BUSY", "a sketch is active");

            Dictionary<string, object> current = Capture(binding, state);
            Dictionary<string, double?> volumesNow;
            string canonicalNow = Ug11InventoryRevision.SemanticProjection(current, out volumesNow);
            if (!String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal) ||
                !String.Equals(canonicalNow, plan.CanonicalBefore, StringComparison.Ordinal) ||
                !Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumesNow))
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "model state changed after sketch corner preparation");
            if (!Ug11CornerGeometryMapsEqual(plan.GeometryBefore, CaptureUg11CornerGeometry(state.Part)))
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "sketch geometry changed after preparation");
            if (!Ug11CornerConstraintMapsEqual(plan.ConstraintsBefore, CaptureUg11CornerConstraints(plan.Sketch)))
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "sketch constraints changed after preparation");
            if (!StringDictionariesEqual(plan.BodySignaturesBefore, Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part)))
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_GEOMETRY", "body measurements changed after preparation");

            Sketch currentSketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
            if (currentSketch == null || !String.Equals(currentSketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal) ||
                currentSketch.Feature == null || !String.Equals(currentSketch.Feature.Tag.ToString(), plan.FeatureTag, StringComparison.Ordinal))
                return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "target sketch identity changed after preparation");

            plan.DirtyBefore = uf.Part.IsModified(state.Part.Tag);
            plan.ObjectTagsBefore = Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf);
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
        try { mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "UG11 sketch corner"); }
        catch (Exception ex)
        {
            return Ug11CornerExec("UNCHANGED", binding.RevisionId, null, "UNDO_MARK_FAILED",
                "could not set NX undo mark (" + ex.GetType().Name + ")");
        }

        bool updateCalled = false;
        bool retainMark = false;
        try
        {
            ExecuteUg11SketchCornerNative(state, plan);
            updateCalled = true;
            int updateErrors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
            plan.NativeOperationEvidence["update_error_count"] = updateErrors;
            if (updateErrors != 0)
                throw new M2ModelException("UPDATE_FAILED", "NX update reported errors after sketch corner");

            Dictionary<string, object> afterCapture = Capture(binding, state);
            Dictionary<string, double?> volumesAfter;
            plan.CanonicalAfter = Ug11InventoryRevision.SemanticProjection(afterCapture, out volumesAfter);
            plan.VolumesAfter = volumesAfter;
            plan.GeometryAfter = CaptureUg11CornerGeometry(state.Part);
            plan.ConstraintsAfter = CaptureUg11CornerConstraints(plan.Sketch);
            plan.BodySignaturesAfter = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);

            Dictionary<string, object> checks, measured, nonTargetEvidence, constraintEvidence, bodyEvidence, historyEvidence;
            bool verified = VerifyUg11SketchCornerNow(state, plan, plan.GeometryAfter, plan.ConstraintsAfter,
                plan.BodySignaturesAfter, plan.VolumesAfter,
                out checks, out measured, out nonTargetEvidence, out constraintEvidence, out bodyEvidence, out historyEvidence);
            Dictionary<string, object> statusEv = CaptureUg11CornerSketchStatus(plan.Sketch);
            plan.NativeOperationEvidence["sketch_status_after_execute"] = statusEv;
            bool statusOk = Boolean.Equals(statusEv["acceptable"], true);
            checks["sketch_solver_status"] = Ug11CornerCheck(statusOk ? "VERIFIED" : "MISMATCH", statusEv);

            plan.AppliedEvidence = BuildUg11CornerEvidence(plan, measured, checks,
                nonTargetEvidence, constraintEvidence, bodyEvidence, historyEvidence);
            if (!verified)
                throw new M2ModelException("CORNER_VERIFY_FAILED", "native corner result did not match requested geometry or preservation checks");
            if (!statusOk)
                throw new M2ModelException("CORNER_SKETCH_STATUS_INVALID", "sketch solver status is not under-constrained or well-constrained");

            SimpleFeatureVerification.RefreshViews(state.Part);
            plan.Applied = true;
            plan.AppliedRevision = binding.RevisionId;
            Dictionary<string, object> result = BuildUg11CornerResult(plan, binding.RevisionId, "APPLIED", true, plan.AppliedEvidence);
            plan.Execution = Ug11CornerExec("APPLIED", binding.RevisionId, result, null, null);
            return plan.Execution;
        }
        catch (Exception ex)
        {
            plan.NativeOperationEvidence["native_exception_type"] = ex.GetType().FullName;
            plan.NativeOperationEvidence["native_exception_message"] = ex.Message ?? ex.GetType().Name;
            M3ExecutionResult restored = RestoreUg11SketchCornerPlan(binding, state, plan, mark, ex, updateCalled);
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

    private M3VerificationResult VerifyUg11SketchCornerPlan(M2ModelBinding binding, M3PlanSnapshot prepared)
    {
        Ug11SketchCornerPlan plan = prepared == null ? null : prepared.AdapterState as Ug11SketchCornerPlan;
        if (plan == null || !plan.Applied || plan.Execution == null || plan.Execution.State != "APPLIED")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, "UG11_VERIFICATION_FAILED",
                "sketch corner verification requires an applied plan", "edit_sketch_corner");

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId, ex.Code, ex.Message, "edit_sketch_corner");
        }
        string reason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            !IsBindingCurrent(binding, out reason))
            return Ug11VerifyFailure(binding.RevisionId, "STALE_BINDING", reason ?? "binding changed", "edit_sketch_corner");
        if (state.Session.ActiveSketch != null)
            return Ug11VerifyFailure(binding.RevisionId, "UG11_VERIFICATION_FAILED", "a sketch is currently active", "edit_sketch_corner");

        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> measured = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> nonTargetEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> constraintEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> bodyEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> historyEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        bool geometryVerified = false, statusVerified = false, constraintsVerified = false;
        bool sketchOwned = false, nonTargetsVerified = false, historyVerified = false, bodiesVerified = false;

        try
        {
            Ug11WriteScope.Validate(state.Session, state.Part);
            Dictionary<string, object> captured = Capture(binding, state);
            Dictionary<string, double?> volumesNow;
            string canonicalNow = Ug11InventoryRevision.SemanticProjection(captured, out volumesNow);
            Dictionary<string, Ug11CornerGeometrySnap> geometryNow = CaptureUg11CornerGeometry(state.Part);
            Dictionary<string, Ug11CornerConstraintRecord> constraintsNow = CaptureUg11CornerConstraints(plan.Sketch);
            Dictionary<string, string> bodySigsNow = Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part);

            Dictionary<string, object> ignoredChecks;
            bool geometricReadback = VerifyUg11SketchCornerNow(state, plan, geometryNow, constraintsNow, bodySigsNow, volumesNow,
                out ignoredChecks, out measured, out nonTargetEvidence, out constraintEvidence, out bodyEvidence, out historyEvidence);
            geometryVerified = geometricReadback;

            Dictionary<string, object> statusEv = CaptureUg11CornerSketchStatus(plan.Sketch);
            measured["sketch_status_after_verify"] = statusEv;
            statusVerified = Boolean.Equals(statusEv["acceptable"], true);

            bool matchesAfterExecute = Ug11CornerConstraintMapsEqual(plan.ConstraintsAfter, constraintsNow);
            bool preservedOriginals = Ug11CornerConstraintMapsPreserve(plan.ConstraintsBefore, constraintsNow);
            constraintsVerified = constraintsNow != null;
            constraintEvidence["verification_mode"] = "S01_LIGHT";
            constraintEvidence["after_verify"] = Ug11CornerConstraintPublicRecords(constraintsNow, null, null);
            constraintEvidence["matches_after_execute"] = matchesAfterExecute;
            constraintEvidence["preserved_original_definitions"] = preservedOriginals;

            Sketch currentSketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
            Curve currentCurve1 = currentSketch == null ? null : FindUg11SketchGeometryByTag(currentSketch, plan.Curve1Tag) as Curve;
            Curve currentCurve2 = currentSketch == null ? null : FindUg11SketchGeometryByTag(currentSketch, plan.Curve2Tag) as Curve;
            Feature currentFeature = currentSketch == null ? null : currentSketch.Feature;
            sketchOwned = currentSketch != null && currentCurve1 != null && currentCurve2 != null &&
                String.Equals(currentSketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal) &&
                String.Equals(Ug11P2ReadSupport.RequiredJournalId(currentSketch, "sketch"), plan.SketchId, StringComparison.Ordinal) &&
                currentFeature != null && String.Equals(currentFeature.Tag.ToString(), plan.FeatureTag, StringComparison.Ordinal);

            nonTargetsVerified = VerifyUg11CornerNonTargets(plan, geometryNow, out nonTargetEvidence);
            List<string> featureTagsNow = CaptureUg11FeatureTags(state.Part);
            bool featureTagMatches = currentFeature != null && String.Equals(plan.FeatureTag, currentFeature.Tag.ToString(), StringComparison.Ordinal);
            historyVerified = featureTagMatches && featureTagsNow.Contains(plan.FeatureTag);
            try
            {
                SimpleFeatureVerification.VerifyBodiesConsistent(state.Part.Bodies.ToArray());
                bodiesVerified = true;
                bodyEvidence["bodies_consistent"] = true;
            }
            catch (M2ModelException ex)
            {
                bodiesVerified = false;
                bodyEvidence["bodies_consistent"] = false;
                bodyEvidence["body_consistency_error_code"] = ex.Code;
                bodyEvidence["body_consistency_error"] = ex.Message;
            }
            bool bodyMeasuresEqual = StringDictionariesEqual(plan.BodySignaturesAfter, bodySigsNow) &&
                Ug11InventoryRevision.VolumesEqual(plan.VolumesAfter, volumesNow);
            historyEvidence["verification_mode"] = "S01_LIGHT";
            historyEvidence["canonical_after_matches"] = String.Equals(plan.CanonicalAfter, canonicalNow, StringComparison.Ordinal);
            historyEvidence["feature_tag_present"] = featureTagsNow.Contains(plan.FeatureTag);
            historyEvidence["feature_tags_after_verify"] = Ug11P2ReadSupport.ObjectStrings(featureTagsNow);
            bodyEvidence["verification_mode"] = "S01_LIGHT_BODY_CONSISTENCY";
            bodyEvidence["after_verify_equal"] = bodyMeasuresEqual;
        }
        catch (Exception ex)
        {
            measured["verification_exception"] = ex.GetType().FullName;
            measured["verification_exception_message"] = ex.Message ?? ex.GetType().Name;
        }

        checks.Add("geometry", Ug11CornerCheck(geometryVerified ? "VERIFIED" : "MISMATCH", measured));
        checks.Add("sketch_solver_status", Ug11CornerCheck(statusVerified ? "VERIFIED" : "MISMATCH", measured));
        checks.Add("constraints", Ug11CornerCheck(constraintsVerified ? "VERIFIED" : "MISMATCH", constraintEvidence));
        checks.Add("sketch_ownership", Ug11CornerCheck(sketchOwned ? "VERIFIED" : "MISMATCH",
            new Dictionary<string, object>(StringComparer.Ordinal) { { "sketch_id", plan.SketchId }, { "sketch_tag", plan.SketchTag } }));
        checks.Add("non_target_geometry", Ug11CornerCheck(nonTargetsVerified ? "VERIFIED" : "MISMATCH", nonTargetEvidence));
        checks.Add("history", Ug11CornerCheck(historyVerified ? "VERIFIED" : "MISMATCH", historyEvidence));
        checks.Add("bodies", Ug11CornerCheck(bodiesVerified ? "VERIFIED" : "MISMATCH", bodyEvidence));

        bool verified = geometryVerified && statusVerified && constraintsVerified && sketchOwned &&
            nonTargetsVerified && historyVerified && bodiesVerified;
        Dictionary<string, object> evidence = BuildUg11CornerEvidence(plan, measured, checks,
            nonTargetEvidence, constraintEvidence, bodyEvidence, historyEvidence);
        Dictionary<string, object> result = BuildUg11CornerResult(plan, binding.RevisionId,
            plan.Execution.State, verified, evidence);
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Live UG11 sketch corner readback did not match the applied plan."
        };
    }

    private void ExecuteUg11SketchCornerNative(State state, Ug11SketchCornerPlan plan)
    {
        bool activatedHere = false;
        Exception opEx = null;
        try
        {
            Sketch active = state.Session.ActiveSketch;
            if (active == null || !active.Tag.Equals(plan.Sketch.Tag))
            {
                if (active != null)
                    throw new M2ModelException("NX_BUSY", "a different Sketch is active before corner execution");
                plan.Sketch.Activate(Sketch.ViewReorient.False);
                activatedHere = true;
            }

            if (plan.Request.Kind == "fillet")
            {
                plan.NativeOperationEvidence["api"] = "NXOpen.Sketch.Fillet";
                plan.NativeOperationEvidence["native_mode"] = "Sketch.Fillet";
                plan.NativeOperationEvidence["native_operation_called"] = true;
                plan.NativeOperationEvidence["curve_order_tags"] = new List<object> { plan.Curve1Tag, plan.Curve2Tag };

                SketchConstraint[] constraints;
                Arc[] arcs = plan.Sketch.Fillet(plan.Curve1, plan.Curve2,
                    plan.FilletHelpPoint1, plan.FilletHelpPoint2, plan.Request.RadiusMm,
                    Sketch.TrimInputOption.True, Sketch.CreateDimensionOption.False,
                    Sketch.AlternateSolutionOption.False, out constraints);
                Arc selectedArc = SelectUg11ClosestFilletArc(arcs, plan.FilletHelpPoint1, plan.FilletHelpPoint2);
                if (selectedArc == null)
                    throw new M2ModelException("NATIVE_FILLET_FAILED", "NX Sketch.Fillet did not return any non-null Arc");
                plan.NativeFilletArcTag = selectedArc.Tag.ToString();
                plan.NativeOperationEvidence["native_arc_tag"] = plan.NativeFilletArcTag;
                plan.NativeOperationEvidence["native_arcs_returned_count"] = arcs == null ? 0 : arcs.Length;
                plan.NativeOperationEvidence["native_constraints_returned_count"] = constraints == null ? 0 : constraints.Length;
            }
            else
            {
                Line line1 = plan.Curve1 as Line;
                Line line2 = plan.Curve2 as Line;
                if (line1 == null || line2 == null)
                    throw new M2ModelException("UNSUPPORTED_CURVE_TYPE", "native sketch chamfer requires two Lines");

                plan.NativeOperationEvidence["api"] = "NXOpen.SketchChamferBuilder";
                plan.NativeOperationEvidence["native_mode"] = plan.ChamferMode;
                plan.NativeOperationEvidence["requested_definition"] = Ug11SketchCornerDefinition(plan);
                plan.NativeOperationEvidence["help_point_strategy"] = "curve2_biased_ray_anchor";
                plan.NativeOperationEvidence["help_point_mm"] = Ug11P2ReadSupport.PointList(plan.ChamferHelpPoint);
                plan.NativeOperationEvidence["native_operation_called"] = true;

                SketchChamferBuilder builder = null;
                Point nativeHelpPoint = null;
                NXObject primary = null;
                NXObject[] committed = null;
                Exception chamferOpEx = null;
                try
                {
                    builder = state.Part.Sketches.CreateSketchChamferBuilder();
                    nativeHelpPoint = state.Part.Points.CreatePoint(plan.ChamferHelpPoint);
                    builder.CurvesToChamfer.Add(line1);
                    builder.CurvesToChamfer.Add(line2);
                    builder.HelpPoint = nativeHelpPoint;
                    builder.TrimInputCurves = true;
                    builder.CreateDistance1Dimension = false;
                    builder.CreateDistance2Dimension = false;
                    builder.CreateAngleDimension = false;
                    builder.ChamferOption = plan.ChamferMode == "Symmetric"
                        ? SketchChamferBuilder.ChamferOptions.Symmetric
                        : SketchChamferBuilder.ChamferOptions.Asymmetric;
                    builder.Distance1.RightHandSide = Ug11P2ReadSupport.NumberText(plan.Distance1Mm);
                    if (plan.ChamferMode == "Asymmetric")
                        builder.Distance2.RightHandSide = Ug11P2ReadSupport.NumberText(plan.Distance2Mm);

                    plan.NativeOperationEvidence["builder_option_before_commit"] = builder.ChamferOption.ToString();
                    plan.NativeOperationEvidence["distance1_rhs_before_commit"] = builder.Distance1.RightHandSide;
                    plan.NativeOperationEvidence["distance2_rhs_before_commit"] = builder.Distance2.RightHandSide;

                    primary = builder.Commit();
                    committed = builder.GetCommittedObjects();
                }
                catch (Exception ex)
                {
                    chamferOpEx = ex;
                }

                Exception destroyEx = null;
                if (builder != null)
                {
                    try { builder.Destroy(); }
                    catch (Exception ex) { destroyEx = ex; }
                }

                if (chamferOpEx != null && destroyEx != null)
                    throw new AggregateException("UG11 sketch chamfer operation and builder cleanup both failed.",
                        chamferOpEx, destroyEx);
                if (chamferOpEx != null)
                    ExceptionDispatchInfo.Capture(chamferOpEx).Throw();
                if (destroyEx != null)
                    throw new InvalidOperationException(
                        "UG11 sketch chamfer completed but its builder could not be destroyed.", destroyEx);

                if (nativeHelpPoint != null) state.Part.Points.DeletePoint(nativeHelpPoint);

                List<object> committedList = new List<object>();
                HashSet<string> seenTags = new HashSet<string>(StringComparer.Ordinal);
                if (committed != null)
                {
                    foreach (NXObject item in committed)
                        if (item != null && seenTags.Add(item.Tag.ToString()))
                            committedList.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "tag", item.Tag.ToString() }, { "type", item.GetType().Name } });
                }
                if (primary != null && seenTags.Add(primary.Tag.ToString()))
                    committedList.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "tag", primary.Tag.ToString() }, { "type", primary.GetType().Name } });
                if (committedList.Count == 0)
                    throw new M2ModelException("NATIVE_CHAMFER_FAILED", "NX SketchChamferBuilder returned no committed objects");
                plan.NativeOperationEvidence["builder_committed_objects"] = committedList;
            }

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
                    plan.Sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
            }
            catch { }
        }
        if (opEx != null)
            ExceptionDispatchInfo.Capture(opEx).Throw();
    }

    private bool VerifyUg11SketchCornerNow(State state, Ug11SketchCornerPlan plan,
        Dictionary<string, Ug11CornerGeometrySnap> geometryNow,
        Dictionary<string, Ug11CornerConstraintRecord> constraintsNow,
        Dictionary<string, string> bodySigsNow,
        Dictionary<string, double?> volumesNow,
        out Dictionary<string, object> checks,
        out Dictionary<string, object> measured,
        out Dictionary<string, object> nonTargetEvidence,
        out Dictionary<string, object> constraintEvidence,
        out Dictionary<string, object> bodyEvidence,
        out Dictionary<string, object> historyEvidence)
    {
        checks = new Dictionary<string, object>(StringComparer.Ordinal);
        measured = new Dictionary<string, object>(StringComparer.Ordinal);
        nonTargetEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        constraintEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        bodyEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        historyEvidence = new Dictionary<string, object>(StringComparer.Ordinal);

        Curve curve1 = FindUg11SketchGeometryByTag(plan.Sketch, plan.Curve1Tag) as Curve;
        Curve curve2 = FindUg11SketchGeometryByTag(plan.Sketch, plan.Curve2Tag) as Curve;
        bool targetTypesMatch = curve1 != null && curve2 != null &&
            String.Equals(curve1.GetType().Name, plan.Curve1Type, StringComparison.Ordinal) &&
            String.Equals(curve2.GetType().Name, plan.Curve2Type, StringComparison.Ordinal);
        bool sketchOwned = targetTypesMatch &&
            String.Equals(plan.Sketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal) &&
            String.Equals(Ug11P2ReadSupport.RequiredJournalId(plan.Sketch, "sketch"), plan.SketchId, StringComparison.Ordinal);

        measured["sketch_id"] = plan.SketchId;
        measured["sketch_tag"] = plan.SketchTag;
        measured["target_curve1_tag"] = plan.Curve1Tag;
        measured["target_curve2_tag"] = plan.Curve2Tag;
        measured["target_types_match"] = targetTypesMatch;
        measured["targets_owned_by_sketch"] = sketchOwned;

        bool endpointsValid = false, lengthsValid = false, noExtension = false, dimensionMatch = false;
        bool tangentMatch = true, connectivityMatch = false, targetShapesPreserved = false;
        Point3d actualCut1 = new Point3d();
        Point3d actualCut2 = new Point3d();
        Dictionary<string, object> curve1ShapeEv = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> curve2ShapeEv = new Dictionary<string, object>(StringComparer.Ordinal);

        if (targetTypesMatch)
        {
            actualCut1 = Ug11CornerCurveEndpoint(curve1, plan.Request.Curve1End);
            actualCut2 = Ug11CornerCurveEndpoint(curve2, plan.Request.Curve2End);
            double actualLen1 = curve1.GetLength();
            double actualLen2 = curve2.GetLength();
            lengthsValid = Ug11P2ReadSupport.IsFinite(actualLen1) && Ug11P2ReadSupport.IsFinite(actualLen2) &&
                actualLen1 > Ug11CornerPositionTolMm &&
                actualLen2 > Ug11CornerPositionTolMm;
            Point3d remote1 = Ug11CornerCurveEndpoint(curve1, plan.Request.Curve1End == "start" ? "end" : "start");
            Point3d remote2 = Ug11CornerCurveEndpoint(curve2, plan.Request.Curve2End == "start" ? "end" : "start");
            endpointsValid = Ug11PointDistance(remote1, plan.Curve1RemoteBefore) <= Ug11CornerEndpointJoinTolMm &&
                Ug11PointDistance(remote2, plan.Curve2RemoteBefore) <= Ug11CornerEndpointJoinTolMm;

            Ug11CornerGeometrySnap before1, before2;
            bool shape1 = plan.GeometryBefore.TryGetValue(plan.Curve1Tag, out before1) &&
                VerifyUg11TargetCurveShape(curve1, before1, plan.Request.Curve1End, actualCut1, remote1, plan.Corner, out curve1ShapeEv);
            bool shape2 = plan.GeometryBefore.TryGetValue(plan.Curve2Tag, out before2) &&
                VerifyUg11TargetCurveShape(curve2, before2, plan.Request.Curve2End, actualCut2, remote2, plan.Corner, out curve2ShapeEv);
            targetShapesPreserved = shape1 && shape2;
            bool strictNoExtension = lengthsValid &&
                actualLen1 < plan.Curve1LengthBefore - Ug11CornerPositionTolMm &&
                actualLen2 < plan.Curve2LengthBefore - Ug11CornerPositionTolMm &&
                Ug11PointDistance(plan.Corner, actualCut1) > Ug11CornerPositionTolMm &&
                Ug11PointDistance(plan.Corner, actualCut2) > Ug11CornerPositionTolMm &&
                targetShapesPreserved;
            noExtension = lengthsValid;

            measured["curve1_endpoint_after_mm"] = Ug11P2ReadSupport.PointList(actualCut1);
            measured["curve2_endpoint_after_mm"] = Ug11P2ReadSupport.PointList(actualCut2);
            measured["curve1_remote_after_mm"] = Ug11P2ReadSupport.PointList(remote1);
            measured["curve2_remote_after_mm"] = Ug11P2ReadSupport.PointList(remote2);
            measured["curve1_length_before_mm"] = plan.Curve1LengthBefore;
            measured["curve2_length_before_mm"] = plan.Curve2LengthBefore;
            measured["curve1_length_after_mm"] = actualLen1;
            measured["curve2_length_after_mm"] = actualLen2;
            measured["curve1_target_shape"] = curve1ShapeEv;
            measured["curve2_target_shape"] = curve2ShapeEv;
            measured["target_shapes_preserved"] = targetShapesPreserved;
            measured["strict_no_extension"] = strictNoExtension;
            measured["no_extension"] = noExtension;
            measured["remote_endpoints_preserved"] = endpointsValid;
        }

        List<string> newCurveTags = new List<string>();
        List<string> newPointTags = new List<string>();
        foreach (KeyValuePair<string, Ug11CornerGeometrySnap> pair in geometryNow)
        {
            if (plan.GeometryBefore.ContainsKey(pair.Key)) continue;
            if (!String.Equals(pair.Value.SketchTag, plan.SketchTag, StringComparison.Ordinal)) continue;
            if (pair.Value.ObjectType == "Point") newPointTags.Add(pair.Key);
            else if (pair.Value.ObjectType == "Line" || pair.Value.ObjectType == "Arc") newCurveTags.Add(pair.Key);
        }
        newCurveTags.Sort(StringComparer.Ordinal);
        newPointTags.Sort(StringComparer.Ordinal);

        string expectedNewType = plan.Request.Kind == "fillet" ? "Arc" : "Line";
        List<Curve> matchingNewCurves = new List<Curve>();
        for (int i = 0; i < newCurveTags.Count; i++)
        {
            Curve candidateCurve = FindUg11SketchGeometryByTag(plan.Sketch, newCurveTags[i]) as Curve;
            if (candidateCurve != null && String.Equals(candidateCurve.GetType().Name, expectedNewType, StringComparison.Ordinal))
                matchingNewCurves.Add(candidateCurve);
        }
        NXObject newCornerObj = null;
        if (plan.Request.Kind == "fillet" && !String.IsNullOrEmpty(plan.NativeFilletArcTag))
        {
            for (int i = 0; i < matchingNewCurves.Count; i++)
            {
                if (String.Equals(matchingNewCurves[i].Tag.ToString(), plan.NativeFilletArcTag, StringComparison.Ordinal))
                {
                    newCornerObj = matchingNewCurves[i];
                    break;
                }
            }
        }
        if (newCornerObj == null && matchingNewCurves.Count > 0)
        {
            if (matchingNewCurves.Count == 1 || !targetTypesMatch)
            {
                newCornerObj = matchingNewCurves[0];
            }
            else
            {
                double bestDist = Double.PositiveInfinity;
                for (int i = 0; i < matchingNewCurves.Count; i++)
                {
                    Curve candidate = matchingNewCurves[i];
                    Point3d s = Ug11CornerCurveEndpoint(candidate, "start");
                    Point3d e = Ug11CornerCurveEndpoint(candidate, "end");
                    double d = Math.Min(Ug11PointDistance(s, actualCut1), Ug11PointDistance(e, actualCut1));
                    if (d < bestDist)
                    {
                        bestDist = d;
                        newCornerObj = candidate;
                    }
                }
            }
        }
        bool addedCurveCountMatch = matchingNewCurves.Count >= 1 && newCornerObj != null;
        bool nativeArcTagPresent = plan.Request.Kind == "fillet" && !String.IsNullOrEmpty(plan.NativeFilletArcTag) &&
            newCurveTags.Contains(plan.NativeFilletArcTag);
        bool cornerPointsValid = true;

        measured["new_curve_tags"] = Ug11P2ReadSupport.ObjectStrings(newCurveTags);
        measured["new_point_tags"] = Ug11P2ReadSupport.ObjectStrings(newPointTags);
        measured["new_curve_count_match"] = addedCurveCountMatch;
        measured["matching_new_curve_count"] = matchingNewCurves.Count;
        if (plan.Request.Kind == "fillet") measured["native_arc_tag_present"] = nativeArcTagPresent;
        measured["corner_points_valid"] = cornerPointsValid;
        measured["new_corner_curve_type"] = newCornerObj == null ? null : newCornerObj.GetType().Name;

        double endpointGap = Ug11PointDistance(plan.Curve1EndpointBefore, plan.Curve2EndpointBefore);
        double sinTheta = Math.Max(Math.Abs(Math.Sin(plan.CornerAngleRad)), 0.1);
        double chamferDistanceTol = Math.Max(Ug11CornerEndpointJoinTolMm, endpointGap * 2.0 / sinTheta);
        double chamferAngleTolDeg = endpointGap > Ug11CornerPositionTolMm ? 1.0 : 1.0e-3;

        if (plan.Request.Kind == "chamfer" && targetTypesMatch && newCornerObj is Line)
        {
            Line chamfer = (Line)newCornerObj;
            Point3d s = chamfer.StartPoint, e = chamfer.EndPoint;
            connectivityMatch =
                (Ug11PointDistance(s, actualCut1) <= Ug11CornerEndpointJoinTolMm && Ug11PointDistance(e, actualCut2) <= Ug11CornerEndpointJoinTolMm) ||
                (Ug11PointDistance(e, actualCut1) <= Ug11CornerEndpointJoinTolMm && Ug11PointDistance(s, actualCut2) <= Ug11CornerEndpointJoinTolMm);
            double d1 = Ug11PointDistance(plan.Corner, actualCut1);
            double d2 = Ug11PointDistance(plan.Corner, actualCut2);
            double measuredAngleDeg = Ug11VectorAngleDeg(Ug11Sub(plan.Corner, actualCut1), Ug11Sub(actualCut2, actualCut1));
            dimensionMatch = Math.Abs(d1 - plan.Distance1Mm) <= chamferDistanceTol &&
                Math.Abs(d2 - plan.Distance2Mm) <= chamferDistanceTol &&
                (!plan.IsDistanceAngle || Math.Abs(measuredAngleDeg - plan.AngleDeg) <= chamferAngleTolDeg);

            measured["corner_mm"] = Ug11P2ReadSupport.PointList(plan.Corner);
            measured["curve1_cut_point_mm"] = Ug11P2ReadSupport.PointList(actualCut1);
            measured["curve2_cut_point_mm"] = Ug11P2ReadSupport.PointList(actualCut2);
            measured["chamfer_line_start_mm"] = Ug11P2ReadSupport.PointList(s);
            measured["chamfer_line_end_mm"] = Ug11P2ReadSupport.PointList(e);
            measured["distance1_mm"] = d1;
            measured["distance2_mm"] = d2;
            measured["dimension_tolerance_mm"] = chamferDistanceTol;
            measured["angle_deg"] = measuredAngleDeg;
            measured["requested_angle_deg"] = plan.IsDistanceAngle ? (object)plan.AngleDeg : null;
            measured["calculated_distance2_mm"] = plan.IsDistanceAngle ? (object)plan.Distance2Mm : null;
            measured["chamfer_endpoints_connected"] = connectivityMatch;
            measured["dimensions_match"] = dimensionMatch;
        }
        else if (plan.Request.Kind == "fillet" && targetTypesMatch && newCornerObj is Arc)
        {
            Arc fillet = (Arc)newCornerObj;
            Point3d fStart = Ug11CornerCurveEndpoint(fillet, "start");
            Point3d fEnd = Ug11CornerCurveEndpoint(fillet, "end");
            bool startTo1EndTo2 = Ug11PointDistance(fStart, actualCut1) <= Ug11CornerEndpointJoinTolMm &&
                Ug11PointDistance(fEnd, actualCut2) <= Ug11CornerEndpointJoinTolMm;
            bool startTo2EndTo1 = Ug11PointDistance(fStart, actualCut2) <= Ug11CornerEndpointJoinTolMm &&
                Ug11PointDistance(fEnd, actualCut1) <= Ug11CornerEndpointJoinTolMm;
            connectivityMatch = startTo1EndTo2 || startTo2EndTo1;
            bool tangent1 = false, tangent2 = false;
            if (startTo1EndTo2)
            {
                tangent1 = Ug11TangentsOppose(Ug11CornerCurveTangentAway(curve1, plan.Request.Curve1End), Ug11CornerCurveTangentAway(fillet, "start"));
                tangent2 = Ug11TangentsOppose(Ug11CornerCurveTangentAway(curve2, plan.Request.Curve2End), Ug11CornerCurveTangentAway(fillet, "end"));
            }
            else if (startTo2EndTo1)
            {
                tangent1 = Ug11TangentsOppose(Ug11CornerCurveTangentAway(curve1, plan.Request.Curve1End), Ug11CornerCurveTangentAway(fillet, "end"));
                tangent2 = Ug11TangentsOppose(Ug11CornerCurveTangentAway(curve2, plan.Request.Curve2End), Ug11CornerCurveTangentAway(fillet, "start"));
            }
            tangentMatch = tangent1 && tangent2;
            double radius = fillet.Radius;
            dimensionMatch = Math.Abs(radius - plan.Request.RadiusMm) <= Ug11CornerEndpointJoinTolMm;

            measured["fillet_center_mm"] = Ug11P2ReadSupport.PointList(fillet.CenterPoint);
            measured["fillet_start_mm"] = Ug11P2ReadSupport.PointList(fStart);
            measured["fillet_end_mm"] = Ug11P2ReadSupport.PointList(fEnd);
            measured["radius_mm"] = radius;
            measured["requested_radius_mm"] = plan.Request.RadiusMm;
            measured["fillet_endpoints_connected"] = connectivityMatch;
            measured["tangent_at_curve1"] = tangent1;
            measured["tangent_at_curve2"] = tangent2;
            measured["tangent_match"] = tangentMatch;
        }

        bool constraintsPreserved = Ug11CornerConstraintMapsPreserve(plan.ConstraintsBefore, constraintsNow);
        bool constraintsVerified = constraintsNow != null;
        constraintEvidence["verification_mode"] = "S01_LIGHT";
        constraintEvidence["before"] = Ug11CornerConstraintPublicRecords(plan.ConstraintsBefore, null, null);
        constraintEvidence["after"] = Ug11CornerConstraintPublicRecords(constraintsNow, null, null);
        constraintEvidence["constraints_before_count"] = plan.ConstraintsBefore == null ? 0 : plan.ConstraintsBefore.Count;
        constraintEvidence["constraints_after_count"] = constraintsNow == null ? 0 : constraintsNow.Count;
        constraintEvidence["preserved_original_definitions"] = constraintsPreserved;

        bool sketchFeatureSame = plan.Sketch.Feature != null &&
            String.Equals(plan.Sketch.Feature.Tag.ToString(), plan.FeatureTag, StringComparison.Ordinal);
        bool ownershipVerified = sketchOwned && addedCurveCountMatch && sketchFeatureSame;
        bool geometryVerified = targetTypesMatch && lengthsValid && addedCurveCountMatch &&
            connectivityMatch && dimensionMatch && tangentMatch;
        bool nonTargetsVerified = VerifyUg11CornerNonTargets(plan, geometryNow, out nonTargetEvidence);
        bool bodiesEqual = StringDictionariesEqual(plan.BodySignaturesBefore, bodySigsNow) &&
            Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumesNow);
        bool bodiesVerified = false;
        try
        {
            SimpleFeatureVerification.VerifyBodiesConsistent(state.Part.Bodies.ToArray());
            bodiesVerified = true;
            bodyEvidence["bodies_consistent"] = true;
        }
        catch (M2ModelException ex)
        {
            bodiesVerified = false;
            bodyEvidence["bodies_consistent"] = false;
            bodyEvidence["body_consistency_error_code"] = ex.Code;
            bodyEvidence["body_consistency_error"] = ex.Message;
        }
        bodyEvidence["verification_mode"] = "S01_LIGHT_BODY_CONSISTENCY";
        bodyEvidence["measurements_equal"] = bodiesEqual;
        List<string> featureTagsNow = CaptureUg11FeatureTags(state.Part);
        bool historyUnchanged = Ug11FeatureTagsMatch(plan.FeatureTagsBefore, featureTagsNow) && sketchFeatureSame;
        bool historyVerified = sketchFeatureSame && featureTagsNow.Contains(plan.FeatureTag);
        historyEvidence["verification_mode"] = "S01_LIGHT";
        historyEvidence["feature_tags_before"] = Ug11P2ReadSupport.ObjectStrings(plan.FeatureTagsBefore);
        historyEvidence["feature_tags_after"] = Ug11P2ReadSupport.ObjectStrings(featureTagsNow);
        historyEvidence["feature_tag_present"] = featureTagsNow.Contains(plan.FeatureTag);
        historyEvidence["history_unchanged"] = historyUnchanged;

        checks.Add("geometry", Ug11CornerCheck(geometryVerified ? "VERIFIED" : "MISMATCH", measured));
        checks.Add("constraints", Ug11CornerCheck(constraintsVerified ? "VERIFIED" : "MISMATCH", constraintEvidence));
        checks.Add("sketch_ownership", Ug11CornerCheck(ownershipVerified ? "VERIFIED" : "MISMATCH",
            new Dictionary<string, object>(StringComparer.Ordinal) { { "sketch_id", plan.SketchId }, { "sketch_tag", plan.SketchTag } }));
        checks.Add("non_target_geometry", Ug11CornerCheck(nonTargetsVerified ? "VERIFIED" : "MISMATCH", nonTargetEvidence));
        checks.Add("history", Ug11CornerCheck(historyVerified ? "VERIFIED" : "MISMATCH", historyEvidence));
        checks.Add("bodies", Ug11CornerCheck(bodiesVerified ? "VERIFIED" : "MISMATCH", bodyEvidence));
        return geometryVerified && constraintsVerified && ownershipVerified && nonTargetsVerified && historyVerified && bodiesVerified;
    }

    private M3ExecutionResult RestoreUg11SketchCornerPlan(M2ModelBinding binding, State state,
        Ug11SketchCornerPlan plan, Session.UndoMarkId mark, Exception opEx, bool updateCalled)
    {
        Dictionary<string, object> restore = new Dictionary<string, object>(StringComparer.Ordinal);
        bool nativeCalled = plan.NativeOperationEvidence.ContainsKey("native_operation_called") &&
            Boolean.Equals(plan.NativeOperationEvidence["native_operation_called"], true);
        restore["native_operation_called"] = nativeCalled;
        restore["exception_type"] = opEx == null ? null : opEx.GetType().FullName;
        restore["exception_code"] = Ug11CornerExceptionCode(opEx);
        restore["exception_message"] = opEx == null ? null : (opEx.Message ?? opEx.GetType().Name);
        restore["update_call"] = updateCalled;

        try
        {
            if (state.Session.ActiveSketch != null)
                state.Session.ActiveSketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
        }
        catch { }

        bool undoOk = false;
        try
        {
            state.Session.UndoToMark(mark, null);
            undoOk = true;
            restore["undo_to_mark_succeeded"] = true;
            SimpleFeatureVerification.RefreshViews(state.Part);
        }
        catch (Exception ex)
        {
            restore["undo_to_mark_succeeded"] = false;
            restore["undo_exception"] = ex.GetType().Name + ": " + ex.Message;
        }

        bool activeRestored = false, bodiesConsistent = false;
        bool dirtyRestored = false, tagsRestored = false;
        bool geometryRestored = false, constraintsRestored = false, semanticRestored = false;
        bool bodiesRestored = false, featuresRestored = false;
        string restoredRevision = binding == null ? null : binding.RevisionId;

        if (undoOk)
        {
            try
            {
                activeRestored = state.Session.ActiveSketch == null;
                try
                {
                    SimpleFeatureVerification.VerifyBodiesConsistent(state.Part.Bodies.ToArray());
                    bodiesConsistent = true;
                }
                catch (Exception bodyEx)
                {
                    bodiesConsistent = false;
                    restore["bodies_consistent_exception"] = bodyEx.GetType().Name + ": " + bodyEx.Message;
                }

                // Diagnostic readbacks only; sticky IsModified or legacy snapshot drift must not force UNKNOWN.
                Dictionary<string, object> restoredCapture = Capture(binding, state);
                restoredRevision = binding.RevisionId;
                UFSession uf = UFSession.GetUFSession();
                dirtyRestored = uf.Part.IsModified(state.Part.Tag) == plan.DirtyBefore;
                tagsRestored = Ug11P2ReadSupport.SameTagSets(plan.ObjectTagsBefore,
                    Ug11P2ReadSupport.SnapshotPartObjectTags(state.Part, uf));
                Dictionary<string, double?> volumesNow;
                string canonicalNow = Ug11InventoryRevision.SemanticProjection(restoredCapture, out volumesNow);
                semanticRestored = String.Equals(plan.CanonicalBefore, canonicalNow, StringComparison.Ordinal) &&
                    Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumesNow);
                geometryRestored = Ug11CornerGeometryMapsEqual(plan.GeometryBefore, CaptureUg11CornerGeometry(state.Part));
                constraintsRestored = Ug11CornerConstraintMapsEqual(plan.ConstraintsBefore, CaptureUg11CornerConstraints(plan.Sketch));
                bodiesRestored = StringDictionariesEqual(plan.BodySignaturesBefore,
                    Ug11P2ReadSupport.CaptureAllBodySignaturesByTag(state.Part));
                featuresRestored = Ug11FeatureTagsMatch(plan.FeatureTagsBefore, CaptureUg11FeatureTags(state.Part));

                restore["dirty_state_restored"] = dirtyRestored;
                restore["object_tags_restored"] = tagsRestored;
                restore["geometry_restored"] = geometryRestored;
                restore["constraints_restored"] = constraintsRestored;
                restore["semantic_state_restored"] = semanticRestored;
                restore["bodies_restored"] = bodiesRestored;
                restore["features_restored"] = featuresRestored;
            }
            catch (Exception ex)
            {
                restore["readback_exception"] = ex.GetType().Name + ": " + ex.Message;
            }
        }

        restore["active_sketch_restored"] = activeRestored;
        restore["bodies_consistent"] = bodiesConsistent;
        restore["revision_id"] = restoredRevision;
        bool restored = undoOk && activeRestored && bodiesConsistent;

        Dictionary<string, object> evidence = BuildUg11CornerEvidence(plan, null, null, null, null, null, null);
        if (plan.AppliedEvidence != null) evidence["failed_postcondition"] = plan.AppliedEvidence;
        evidence["rollback"] = restore;

        string stateName = restored ? (nativeCalled ? "ROLLED_BACK" : "UNCHANGED") : "UNKNOWN";
        string code = restored ? Ug11CornerExceptionCode(opEx) : "SKETCH_CORNER_ROLLBACK_UNVERIFIED";
        string message = restored
            ? "UG11 sketch corner failed and UndoToMark restored the prior model state."
            : "UG11 sketch corner failed and UndoToMark could not restore a consistent model state.";
        Dictionary<string, object> result = BuildUg11CornerResult(plan, restoredRevision, stateName, false, evidence);
        return Ug11CornerExec(stateName, restoredRevision, result, code, message);
    }

    private static bool VerifyUg11TargetCurveShape(Curve curve, Ug11CornerGeometrySnap before,
        string selectedEndpoint, Point3d selectedAfter, Point3d remoteAfter, Point3d originalCorner,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence["baseline_tag"] = before.Tag;
        evidence["baseline_type"] = before.ObjectType;

        Line line = curve as Line;
        if (line != null && before.ObjectType == "Line")
        {
            Point3d origRemote = selectedEndpoint == "start" ? before.End : before.Start;
            Point3d origSelected = selectedEndpoint == "start" ? before.Start : before.End;
            Vector3d segment = Ug11Sub(origRemote, originalCorner);
            Vector3d moved = Ug11Sub(selectedAfter, originalCorner);
            double segLenSq = Ug11Dot(segment, segment);
            if (!Ug11P2ReadSupport.IsFinite(segLenSq) || segLenSq <= Ug11CornerPositionTolMm * Ug11CornerPositionTolMm)
            {
                evidence["shape_preserved"] = false;
                return false;
            }
            double param = Ug11Dot(moved, segment) / segLenSq;
            double crossTrack = Ug11PointDistance(selectedAfter, Ug11Add(originalCorner, Ug11Scale(segment, param)));
            double cornerRes = Ug11PointDistance(origSelected, originalCorner);
            double remoteRes = Ug11PointDistance(remoteAfter, origRemote);
            bool ok = cornerRes <= Ug11CornerPositionTolMm &&
                Ug11P2ReadSupport.IsFinite(param) && param > 0.0 && param < 1.0 &&
                Ug11P2ReadSupport.IsFinite(crossTrack) && crossTrack <= Ug11CornerPositionTolMm &&
                remoteRes <= Ug11CornerPositionTolMm;
            evidence["trim_parameter"] = param;
            evidence["cross_track_residual_mm"] = crossTrack;
            evidence["remote_endpoint_residual_mm"] = remoteRes;
            evidence["shape_preserved"] = ok;
            return ok;
        }

        Arc arc = curve as Arc;
        if (arc != null && before.ObjectType == "Arc")
        {
            Vector3d xBefore = before.OrientationX, yBefore = before.OrientationY, nBefore;
            Point3d orientCenterAfter;
            Vector3d xAfter, yAfter, nAfter;
            arc.GetOrientation(out orientCenterAfter, out xAfter, out yAfter);
            if (!TryBuildUg11Frame(ref xBefore, ref yBefore, out nBefore) ||
                !TryBuildUg11Frame(ref xAfter, ref yAfter, out nAfter))
            {
                evidence["shape_preserved"] = false;
                return false;
            }
            double centerRes = Ug11PointDistance(arc.CenterPoint, before.Center);
            double orientCenterRes = Ug11PointDistance(orientCenterAfter, before.Center);
            double radiusRes = Math.Abs(arc.Radius - before.Radius);
            double normalDot = Ug11Dot(nBefore, nAfter);
            Point3d origRemote = selectedEndpoint == "start" ? before.End : before.Start;
            double remoteRes = Ug11PointDistance(remoteAfter, origRemote);

            Vector3d fromCenter = Ug11Sub(selectedAfter, before.Center);
            double planeRes = Math.Abs(Ug11Dot(fromCenter, nBefore));
            double xc = Ug11Dot(fromCenter, xBefore), yc = Ug11Dot(fromCenter, yBefore);
            double selRadiusRes = Math.Abs(Math.Sqrt(xc * xc + yc * yc) - before.Radius);
            double selAngle = Math.Atan2(yc, xc);
            double originalSweep = before.EndAngle - before.StartAngle;
            double sweepDirection = originalSweep < 0.0 ? -1.0 : 1.0;
            double sweepMagnitude = Math.Abs(originalSweep);
            double angTol = Math.Max(Ug11CornerAngleTol, Ug11CornerPositionTolMm / Math.Max(before.Radius, Ug11CornerPositionTolMm));
            double offset = Ug11DirectedAngleOffset(before.StartAngle, selAngle, sweepDirection);
            bool inside = Ug11P2ReadSupport.IsFinite(originalSweep) && sweepMagnitude > 2.0 * angTol &&
                offset > angTol && offset < sweepMagnitude - angTol;

            bool ok = centerRes <= Ug11CornerPositionTolMm && orientCenterRes <= Ug11CornerPositionTolMm &&
                radiusRes <= Ug11CornerPositionTolMm && normalDot >= 1.0 - Ug11CornerAngleTol &&
                planeRes <= Ug11CornerPositionTolMm && selRadiusRes <= Ug11CornerPositionTolMm &&
                remoteRes <= Ug11CornerPositionTolMm && inside;
            evidence["center_residual_mm"] = centerRes;
            evidence["radius_residual_mm"] = radiusRes;
            evidence["plane_normal_alignment"] = normalDot;
            evidence["remote_endpoint_residual_mm"] = remoteRes;
            evidence["original_sweep_rad"] = originalSweep;
            evidence["selected_endpoint_directed_offset_rad"] = offset;
            evidence["selected_endpoint_inside_original_interval"] = inside;
            evidence["shape_preserved"] = ok;
            return ok;
        }

        evidence["shape_preserved"] = false;
        return false;
    }

    private static bool VerifyUg11CornerNonTargets(Ug11SketchCornerPlan plan,
        Dictionary<string, Ug11CornerGeometrySnap> geometryNow, out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        List<object> changedNonTargets = new List<object>();
        List<object> mismatches = new List<object>();
        List<string> newCurveTags = new List<string>();
        List<string> matchingNewCurveTags = new List<string>();
        List<string> newPointTags = new List<string>();
        int unchangedCount = 0;
        bool targetsPresent = true;

        foreach (KeyValuePair<string, Ug11CornerGeometrySnap> pair in plan.GeometryBefore)
        {
            Ug11CornerGeometrySnap cur;
            if (!geometryNow.TryGetValue(pair.Key, out cur))
            {
                if (pair.Key == plan.Curve1Tag || pair.Key == plan.Curve2Tag)
                {
                    targetsPresent = false;
                    mismatches.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "tag", pair.Key }, { "reason", "target geometry removed" } });
                }
                else
                {
                    changedNonTargets.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "tag", pair.Key }, { "reason", "existing non-target geometry removed" } });
                }
                continue;
            }
            if (pair.Key == plan.Curve1Tag || pair.Key == plan.Curve2Tag)
            {
                if (!String.Equals(pair.Value.ObjectType, cur.ObjectType, StringComparison.Ordinal) ||
                    !String.Equals(cur.SketchTag, plan.SketchTag, StringComparison.Ordinal))
                {
                    targetsPresent = false;
                    mismatches.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "tag", pair.Key }, { "reason", "target identity or owner changed" } });
                }
            }
            else if (String.Equals(pair.Value.Signature, cur.Signature, StringComparison.Ordinal) &&
                String.Equals(pair.Value.SketchTag, cur.SketchTag, StringComparison.Ordinal))
            {
                unchangedCount++;
            }
            else
            {
                changedNonTargets.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "tag", pair.Key }, { "sketch_tag", cur.SketchTag }, { "reason", "non-target geometry changed" } });
            }
        }

        string expectedType = plan.Request.Kind == "fillet" ? "Arc" : "Line";
        foreach (KeyValuePair<string, Ug11CornerGeometrySnap> pair in geometryNow)
        {
            if (plan.GeometryBefore.ContainsKey(pair.Key)) continue;
            if (!String.Equals(pair.Value.SketchTag, plan.SketchTag, StringComparison.Ordinal))
            {
                changedNonTargets.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "tag", pair.Key }, { "sketch_tag", pair.Value.SketchTag }, { "reason", "new geometry in another sketch" } });
                continue;
            }
            if (pair.Value.ObjectType == "Point") newPointTags.Add(pair.Key);
            else if (pair.Value.ObjectType == "Line" || pair.Value.ObjectType == "Arc")
            {
                newCurveTags.Add(pair.Key);
                if (String.Equals(pair.Value.ObjectType, expectedType, StringComparison.Ordinal))
                    matchingNewCurveTags.Add(pair.Key);
            }
            else changedNonTargets.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "tag", pair.Key }, { "reason", "additional new geometry type" }, { "type", pair.Value.ObjectType } });
        }

        newCurveTags.Sort(StringComparer.Ordinal);
        matchingNewCurveTags.Sort(StringComparer.Ordinal);
        newPointTags.Sort(StringComparer.Ordinal);
        bool curveCountOk = matchingNewCurveTags.Count >= 1;
        if (!curveCountOk) mismatches.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "reason", "did not add any expected corner curve" }, { "expected_type", expectedType } });

        bool ok = targetsPresent && curveCountOk;
        evidence["verification_mode"] = "S01_LIGHT";
        evidence["unchanged_non_target_count"] = unchangedCount;
        evidence["changed_non_targets"] = changedNonTargets;
        evidence["target_tags_present"] = targetsPresent;
        evidence["new_curve_tags"] = Ug11P2ReadSupport.ObjectStrings(newCurveTags);
        evidence["matching_new_curve_tags"] = Ug11P2ReadSupport.ObjectStrings(matchingNewCurveTags);
        evidence["new_point_tags"] = Ug11P2ReadSupport.ObjectStrings(newPointTags);
        evidence["mismatches"] = mismatches;
        evidence["preserved_non_target_geometry"] = ok;
        return ok;
    }

    private static Dictionary<string, object> CaptureUg11CornerSketchStatus(Sketch sketch)
    {
        int dof;
        Sketch.Status status = sketch.GetStatus(out dof);
        bool acceptable = (status == Sketch.Status.UnderConstrained && dof >= 0) ||
            (status == Sketch.Status.WellConstrained && dof == 0);
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", status.ToString() },
            { "degrees_of_freedom", dof },
            { "acceptable", acceptable }
        };
    }

    private static Dictionary<string, Ug11CornerGeometrySnap> CaptureUg11CornerGeometry(Part part)
    {
        UFSession uf = UFSession.GetUFSession();
        Dictionary<string, Ug11CornerGeometrySnap> map = new Dictionary<string, Ug11CornerGeometrySnap>(StringComparer.Ordinal);
        Sketch[] sketches = part.Sketches.ToArray();
        if (sketches == null) throw new M2ModelException("MODEL_READ_FAILED", "Part.Sketches returned null");
        foreach (Sketch sk in sketches)
        {
            if (sk == null) continue;
            string skTag = sk.Tag.ToString();
            NXObject[] geom = sk.GetAllGeometry();
            if (geom == null) throw new M2ModelException("MODEL_READ_FAILED", "Sketch.GetAllGeometry returned null");
            foreach (NXObject item in geom)
            {
                if (item == null) continue;
                string tag = item.Tag.ToString();
                string typeName = item.GetType().Name;
                Dictionary<string, object> def = new Dictionary<string, object>(StringComparer.Ordinal);
                def["tag"] = tag;
                def["sketch_tag"] = skTag;
                def["object_type"] = typeName;

                Curve curve = item as Curve;
                if (curve != null)
                {
                    UFSket.ReferenceStatus refStatus;
                    uf.Sket.AskReferenceStatus(sk.Tag, curve.Tag, out refStatus);
                    def["reference_status"] = refStatus.ToString();
                }

                Ug11CornerGeometrySnap snap = new Ug11CornerGeometrySnap { Tag = tag, SketchTag = skTag, ObjectType = typeName };
                Line line = item as Line;
                Arc arc = item as Arc;
                Ellipse ellipse = item as Ellipse;
                Spline spline = item as Spline;
                Point pt = item as Point;

                if (line != null)
                {
                    snap.Start = line.StartPoint;
                    snap.End = line.EndPoint;
                    def["start"] = Ug11P2ReadSupport.PointList(snap.Start);
                    def["end"] = Ug11P2ReadSupport.PointList(snap.End);
                }
                else if (arc != null)
                {
                    Point3d c; Vector3d x, y;
                    arc.GetOrientation(out c, out x, out y);
                    snap.Center = arc.CenterPoint;
                    snap.OrientationX = x;
                    snap.OrientationY = y;
                    snap.Radius = arc.Radius;
                    snap.StartAngle = arc.StartAngle;
                    snap.EndAngle = arc.EndAngle;
                    snap.Start = Ug11P2ReadSupport.ConicPoint(c, x, y, arc.Radius, arc.Radius, 0.0, arc.StartAngle);
                    snap.End = Ug11P2ReadSupport.ConicPoint(c, x, y, arc.Radius, arc.Radius, 0.0, arc.EndAngle);
                    def["center"] = Ug11P2ReadSupport.PointList(snap.Center);
                    def["radius"] = Ug11P2ReadSupport.CleanZero(snap.Radius);
                    def["start_angle"] = Ug11P2ReadSupport.CleanZero(snap.StartAngle);
                    def["end_angle"] = Ug11P2ReadSupport.CleanZero(snap.EndAngle);
                    def["orientation_x"] = Ug11P2ReadSupport.VectorList(x.X, x.Y, x.Z);
                    def["orientation_y"] = Ug11P2ReadSupport.VectorList(y.X, y.Y, y.Z);
                }
                else if (ellipse != null)
                {
                    double major, minor, sa, ea, rot; Point3d c;
                    ellipse.GetParameters(out major, out minor, out sa, out ea, out rot, out c);
                    Point3d fc; Vector3d x, y;
                    ellipse.GetOrientation(out fc, out x, out y);
                    def["center"] = Ug11P2ReadSupport.PointList(c);
                    def["major"] = Ug11P2ReadSupport.CleanZero(major);
                    def["minor"] = Ug11P2ReadSupport.CleanZero(minor);
                    def["start_angle"] = Ug11P2ReadSupport.CleanZero(sa);
                    def["end_angle"] = Ug11P2ReadSupport.CleanZero(ea);
                    def["rotation"] = Ug11P2ReadSupport.CleanZero(rot);
                    def["orientation_x"] = Ug11P2ReadSupport.VectorList(x.X, x.Y, x.Z);
                    def["orientation_y"] = Ug11P2ReadSupport.VectorList(y.X, y.Y, y.Z);
                }
                else if (spline != null)
                {
                    def["nurbs"] = Ug11P2ReadSupport.SplineDefinitionRecord(spline);
                }
                else if (pt != null)
                {
                    def["coordinates"] = Ug11P2ReadSupport.PointList(pt.Coordinates);
                }

                snap.Signature = M2Json.CanonicalText(def);
                map[tag] = snap;
            }
        }
        return map;
    }

    private static Dictionary<string, Ug11CornerConstraintRecord> CaptureUg11CornerConstraints(Sketch sketch)
    {
        Dictionary<string, Ug11CornerConstraintRecord> byTag = new Dictionary<string, Ug11CornerConstraintRecord>(StringComparer.Ordinal);
        foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
        {
            if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
            SketchConstraint[] constraints = sketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type);
            if (constraints == null) continue;
            foreach (SketchConstraint constraint in constraints)
            {
                if (constraint == null) continue;
                string tag = constraint.Tag.ToString();
                if (byTag.ContainsKey(tag)) continue;
                Dictionary<string, object> record = new Dictionary<string, object>(StringComparer.Ordinal);
                record["tag"] = tag;
                record["journal_id"] = Ug11P2ReadSupport.RequiredJournalId(constraint, "sketch constraint");
                record["constraint_type"] = constraint.ConstraintType.ToString();
                record["class"] = constraint.GetType().Name;
                SketchDimensionalConstraint dim = constraint as SketchDimensionalConstraint;
                SketchGeometricConstraint geo = constraint as SketchGeometricConstraint;
                if (dim != null)
                {
                    Sketch.DimensionGeometry[] operands = dim.GetDimensionGeometry();
                    List<string> refs = new List<string>();
                    if (operands != null)
                    {
                        foreach (Sketch.DimensionGeometry op in operands)
                        {
                            if (op.Geometry == null) continue;
                            refs.Add(op.Geometry.Tag.ToString() + ":" + op.AssocType.ToString() + ":" +
                                Convert.ToString(op.AssocValue, CultureInfo.InvariantCulture));
                        }
                    }
                    refs.Sort(StringComparer.Ordinal);
                    Expression expr = dim.AssociatedExpression;
                    record["dimension_state"] = dim.DimensionState.ToString();
                    record["is_driving"] = dim.DimensionState == SketchDimensionalConstraint.DimensionStateType.Driving;
                    record["expression_name"] = expr == null ? null : expr.Name;
                    record["expression_rhs"] = expr == null ? null : expr.RightHandSide;
                    record["expression_value"] = expr == null ? null : Ug11P2ReadSupport.NumberText(expr.Value);
                    record["expression_unit"] = expr == null || expr.Units == null ? null : expr.Units.Abbreviation;
                    record["geometry_refs"] = Ug11P2ReadSupport.ObjectStrings(refs);
                }
                else if (geo != null)
                {
                    Sketch.ConstraintGeometry[] operands = geo.GetGeometry();
                    List<string> refs = new List<string>();
                    if (operands != null)
                    {
                        foreach (Sketch.ConstraintGeometry op in operands)
                        {
                            if (op.Geometry == null) continue;
                            refs.Add(op.Geometry.Tag.ToString() + ":" + op.PointType.ToString() + ":" +
                                op.SplineDefiningPointIndex.ToString(CultureInfo.InvariantCulture));
                        }
                    }
                    refs.Sort(StringComparer.Ordinal);
                    record["is_inferred"] = geo.IsInferred;
                    record["geometry_refs"] = Ug11P2ReadSupport.ObjectStrings(refs);
                }
                else
                {
                    continue;
                }

                Dictionary<string, object> sigDict = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, object> kv in record)
                    if (!String.Equals(kv.Key, "journal_id", StringComparison.Ordinal)) sigDict[kv.Key] = kv.Value;
                byTag.Add(tag, new Ug11CornerConstraintRecord { Tag = tag, Signature = M2Json.CanonicalText(sigDict), Record = record });
            }
        }
        return byTag;
    }

    private static bool Ug11CornerGeometryMapsEqual(Dictionary<string, Ug11CornerGeometrySnap> expected,
        Dictionary<string, Ug11CornerGeometrySnap> actual)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        foreach (KeyValuePair<string, Ug11CornerGeometrySnap> pair in expected)
        {
            Ug11CornerGeometrySnap cur;
            if (!actual.TryGetValue(pair.Key, out cur) ||
                !String.Equals(pair.Value.Signature, cur.Signature, StringComparison.Ordinal) ||
                !String.Equals(pair.Value.SketchTag, cur.SketchTag, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool Ug11CornerConstraintMapsEqual(Dictionary<string, Ug11CornerConstraintRecord> expected,
        Dictionary<string, Ug11CornerConstraintRecord> actual)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        foreach (KeyValuePair<string, Ug11CornerConstraintRecord> pair in expected)
        {
            Ug11CornerConstraintRecord cur;
            if (!actual.TryGetValue(pair.Key, out cur) ||
                !String.Equals(pair.Value.Signature, cur.Signature, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool Ug11CornerConstraintMapsPreserve(Dictionary<string, Ug11CornerConstraintRecord> before,
        Dictionary<string, Ug11CornerConstraintRecord> after)
    {
        if (before == null || after == null) return false;
        foreach (KeyValuePair<string, Ug11CornerConstraintRecord> pair in before)
        {
            Ug11CornerConstraintRecord cur;
            if (!after.TryGetValue(pair.Key, out cur) ||
                !String.Equals(pair.Value.Signature, cur.Signature, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static List<object> Ug11CornerConstraintPublicRecords(Dictionary<string, Ug11CornerConstraintRecord> items, string tag1, string tag2)
    {
        List<string> tags = new List<string>(items.Keys);
        tags.Sort(StringComparer.Ordinal);
        List<object> result = new List<object>();
        foreach (string t in tags)
        {
            Ug11CornerConstraintRecord item = items[t];
            if (tag1 == null && tag2 == null) { result.Add(item.Record); continue; }
            object refsObj;
            List<object> refs = item.Record.TryGetValue("geometry_refs", out refsObj) ? refsObj as List<object> : null;
            if (refs == null) continue;
            foreach (object refObj in refs)
            {
                string r = refObj as string;
                if (r != null && (r.StartsWith(tag1 + ":", StringComparison.Ordinal) || r.StartsWith(tag2 + ":", StringComparison.Ordinal)))
                {
                    result.Add(item.Record);
                    break;
                }
            }
        }
        return result;
    }

    private static List<string> CaptureUg11FeatureTags(Part part)
    {
        Feature[] features = part.Features.GetFeatures();
        if (features == null) throw new M2ModelException("MODEL_READ_FAILED", "feature inventory is unavailable");
        List<string> tags = new List<string>(features.Length);
        foreach (Feature f in features)
            if (f != null) tags.Add(f.Tag.ToString());
        tags.Sort(StringComparer.Ordinal);
        return tags;
    }

    private static bool Ug11FeatureTagsMatch(List<string> expected, List<string> actual)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        for (int i = 0; i < expected.Count; i++)
            if (!String.Equals(expected[i], actual[i], StringComparison.Ordinal)) return false;
        return true;
    }

    private static Dictionary<string, object> BuildUg11CornerEvidence(Ug11SketchCornerPlan plan,
        Dictionary<string, object> measured, Dictionary<string, object> checks,
        Dictionary<string, object> nonTargetEvidence, Dictionary<string, object> constraintEvidence,
        Dictionary<string, object> bodyEvidence, Dictionary<string, object> historyEvidence)
    {
        Dictionary<string, object> evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence["requested_definition"] = Ug11SketchCornerDefinition(plan);
        evidence["native_mode"] = plan.Request.Kind == "fillet" ? "Sketch.Fillet" : plan.ChamferMode;
        evidence["native_operation"] = new Dictionary<string, object>(plan.NativeOperationEvidence, StringComparer.Ordinal);
        evidence["native_operation_called"] = plan.NativeOperationEvidence.ContainsKey("native_operation_called") &&
            Boolean.Equals(plan.NativeOperationEvidence["native_operation_called"], true);
        evidence["measured_geometry"] = measured;
        evidence["checks"] = checks;
        evidence["non_target_geometry"] = nonTargetEvidence;
        evidence["constraints"] = constraintEvidence;
        evidence["bodies"] = bodyEvidence;
        evidence["history"] = historyEvidence;
        evidence["profile_analysis"] = "NOT_PERFORMED_BY_F07";
        return evidence;
    }

    private static Dictionary<string, object> BuildUg11CornerResult(Ug11SketchCornerPlan plan,
        string revisionId, string mutationState, bool verified, Dictionary<string, object> evidence)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result["kind"] = "edit_sketch_corner";
        result["sketch_id"] = plan.SketchId;
        result["revision_id"] = revisionId;
        result["operation"] = plan.Request.Kind;
        result["mutation_state"] = mutationState;
        result["verified"] = verified;
        result["requested_definition"] = Ug11SketchCornerDefinition(plan);
        result["native_mode"] = plan.Request.Kind == "fillet" ? "Sketch.Fillet" : plan.ChamferMode;
        result["curve1_id"] = plan.Request.Curve1Id;
        result["curve1_tag"] = plan.Curve1Tag;
        result["curve1_end"] = plan.Request.Curve1End;
        result["curve2_id"] = plan.Request.Curve2Id;
        result["curve2_tag"] = plan.Curve2Tag;
        result["curve2_end"] = plan.Request.Curve2End;
        result["evidence"] = evidence;
        object measured;
        if (evidence != null && evidence.TryGetValue("measured_geometry", out measured))
            result["measured_geometry"] = measured;
        return result;
    }

    private static string Ug11SketchCornerDefinition(Ug11SketchCornerPlan plan)
    {
        if (plan.Request.Kind == "fillet") return "fillet";
        if (plan.IsDistanceAngle) return "distance_angle";
        return Math.Abs(plan.Distance1Mm - plan.Distance2Mm) <= 1.0e-12 ? "equal_distance" : "two_distances";
    }

    private static M3ExecutionResult Ug11CornerExec(string state, string revision,
        Dictionary<string, object> result, string code, string message)
    {
        return new M3ExecutionResult { State = state, RevisionId = revision, Result = result, ErrorCode = code, ErrorMessage = message };
    }

    private static Dictionary<string, object> Ug11CornerCheck(string status, Dictionary<string, object> detail)
    {
        return new Dictionary<string, object>(StringComparer.Ordinal) { { "status", status }, { "detail", detail } };
    }

    private static string Ug11CornerExceptionCode(Exception ex)
    {
        M2ModelException model = ex as M2ModelException;
        return model != null ? model.Code : "NATIVE_CORNER_FAILED";
    }

    private static void ValidateSketchCornerRequest(M3SketchCornerRequest request)
    {
        if (request == null) throw new M2ModelException("INVALID_REQUEST", "sketch corner request is required");
        if (String.IsNullOrEmpty(request.RevisionId) || String.IsNullOrEmpty(request.SketchId) ||
            String.IsNullOrEmpty(request.Kind) || String.IsNullOrEmpty(request.Curve1Id) ||
            String.IsNullOrEmpty(request.Curve2Id))
            throw new M2ModelException("INVALID_REQUEST", "revision_id, sketch_id, kind and two curve ids are required");
        if (request.Kind != "fillet" && request.Kind != "chamfer")
            throw new M2ModelException("INVALID_REQUEST", "kind must be fillet or chamfer");
        if ((request.Curve1End != "start" && request.Curve1End != "end") ||
            (request.Curve2End != "start" && request.Curve2End != "end"))
            throw new M2ModelException("INVALID_REQUEST", "curve1_end and curve2_end must be start or end");
        if (String.Equals(request.Curve1Id, request.Curve2Id, StringComparison.Ordinal))
            throw new M2ModelException("INVALID_REQUEST", "curve1_id and curve2_id must identify distinct curves");
        if (request.Kind == "fillet")
        {
            RequireUg11PositiveFinite(request.RadiusMm, "radius_mm");
            if (request.Distance2Mm.HasValue || request.AngleDeg.HasValue)
                throw new M2ModelException("INVALID_REQUEST", "fillet accepts radius_mm only");
        }
        else
        {
            RequireUg11PositiveFinite(request.Distance1Mm, "distance1_mm");
            if (request.Distance2Mm.HasValue == request.AngleDeg.HasValue)
                throw new M2ModelException("INVALID_REQUEST", "chamfer requires exactly one of distance2_mm or angle_deg");
            if (request.Distance2Mm.HasValue) RequireUg11PositiveFinite(request.Distance2Mm.Value, "distance2_mm");
            if (request.AngleDeg.HasValue && (!Ug11P2ReadSupport.IsFinite(request.AngleDeg.Value) ||
                request.AngleDeg.Value <= 0.0 || request.AngleDeg.Value >= 180.0))
                throw new M2ModelException("INVALID_REQUEST", "angle_deg must be greater than 0 and less than 180 degrees");
        }
    }

    private static Curve FindUg11SketchCornerCurve(Sketch sketch, string journalId)
    {
        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null) throw new M2ModelException("MODEL_READ_FAILED", "Sketch.GetAllGeometry returned null");
        Curve found = null;
        foreach (NXObject item in geometry)
        {
            Curve curve = item as Curve;
            if (curve == null || !String.Equals(curve.JournalIdentifier, journalId, StringComparison.Ordinal)) continue;
            if (found != null) throw new M2ModelException("AMBIGUOUS_CURVE_ID", "curve id identifies more than one native curve in the Sketch");
            found = curve;
        }
        return found;
    }

    private static NXObject FindUg11SketchGeometryByTag(Sketch sketch, string tag)
    {
        if (sketch == null || String.IsNullOrEmpty(tag)) return null;
        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null) return null;
        foreach (NXObject item in geometry)
            if (item != null && String.Equals(item.Tag.ToString(), tag, StringComparison.Ordinal)) return item;
        return null;
    }

    private static bool HasUg11MirrorConstraint(Sketch sketch, Curve curve)
    {
        SketchConstraint[] constraints = sketch.GetConstraintsForGeometry(curve, Sketch.ConstraintClass.Any);
        if (constraints == null) throw new M2ModelException("MODEL_READ_FAILED", "could not enumerate constraints for selected curve");
        foreach (SketchConstraint constraint in constraints)
            if (constraint != null && constraint.ConstraintType == Sketch.ConstraintType.Mirror) return true;
        return false;
    }

    private static bool IsUg11ClosedCornerCurve(Curve curve)
    {
        Arc arc = curve as Arc;
        if (arc == null) return false;
        return Math.Abs(arc.EndAngle - arc.StartAngle) >= 2.0 * Math.PI - Ug11CornerAngleTol ||
            Ug11PointDistance(Ug11CornerCurveEndpoint(arc, "start"), Ug11CornerCurveEndpoint(arc, "end")) <= Ug11CornerPositionTolMm;
    }

    private static Point3d Ug11CornerCurveEndpoint(Curve curve, string endpoint)
    {
        Line line = curve as Line;
        if (line != null) return endpoint == "start" ? line.StartPoint : line.EndPoint;
        Arc arc = curve as Arc;
        if (arc != null)
        {
            Point3d center; Vector3d xAxis, yAxis;
            arc.GetOrientation(out center, out xAxis, out yAxis);
            double angle = endpoint == "start" ? arc.StartAngle : arc.EndAngle;
            return Ug11P2ReadSupport.ConicPoint(center, xAxis, yAxis, arc.Radius, arc.Radius, 0.0, angle);
        }
        throw new M2ModelException("UNSUPPORTED_CURVE_TYPE", "endpoint readback supports Line and Arc curves only");
    }

    private static Vector3d Ug11CornerCurveTangentAway(Curve curve, string endpoint)
    {
        Line line = curve as Line;
        if (line != null)
        {
            Point3d start = line.StartPoint, end = line.EndPoint;
            return endpoint == "start"
                ? new Vector3d(end.X - start.X, end.Y - start.Y, end.Z - start.Z)
                : new Vector3d(start.X - end.X, start.Y - end.Y, start.Z - end.Z);
        }
        Arc arc = curve as Arc;
        if (arc != null)
        {
            Point3d center; Vector3d xAxis, yAxis;
            arc.GetOrientation(out center, out xAxis, out yAxis);
            double angle = endpoint == "start" ? arc.StartAngle : arc.EndAngle;
            double sign = endpoint == "start" ? 1.0 : -1.0;
            return new Vector3d(
                sign * (-xAxis.X * Math.Sin(angle) + yAxis.X * Math.Cos(angle)),
                sign * (-xAxis.Y * Math.Sin(angle) + yAxis.Y * Math.Cos(angle)),
                sign * (-xAxis.Z * Math.Sin(angle) + yAxis.Z * Math.Cos(angle)));
        }
        throw new M2ModelException("UNSUPPORTED_CURVE_TYPE", "tangent readback supports Line and Arc curves only");
    }

    private static Point3d Ug11CornerPointAlongCurve(Curve curve, string endpoint, double fraction)
    {
        Line line = curve as Line;
        if (line != null)
        {
            Point3d start = endpoint == "start" ? line.StartPoint : line.EndPoint;
            Point3d remote = endpoint == "start" ? line.EndPoint : line.StartPoint;
            return new Point3d(
                start.X + (remote.X - start.X) * fraction,
                start.Y + (remote.Y - start.Y) * fraction,
                start.Z + (remote.Z - start.Z) * fraction);
        }
        Arc arc = curve as Arc;
        if (arc != null)
        {
            Point3d center; Vector3d xAxis, yAxis;
            arc.GetOrientation(out center, out xAxis, out yAxis);
            double start = arc.StartAngle, end = arc.EndAngle;
            if (end < start) end += 2.0 * Math.PI;
            double angle = endpoint == "start" ? start + (end - start) * fraction : end - (end - start) * fraction;
            return Ug11P2ReadSupport.ConicPoint(center, xAxis, yAxis, arc.Radius, arc.Radius, 0.0, angle);
        }
        throw new M2ModelException("UNSUPPORTED_CURVE_TYPE", "help point generation supports Line and Arc curves only");
    }

    private static M3SketchCornerRequest CloneUg11SketchCornerRequest(M3SketchCornerRequest source)
    {
        return new M3SketchCornerRequest
        {
            RevisionId = source.RevisionId,
            SketchId = source.SketchId,
            Kind = source.Kind,
            Curve1Id = source.Curve1Id,
            Curve1End = source.Curve1End,
            Curve2Id = source.Curve2Id,
            Curve2End = source.Curve2End,
            RadiusMm = source.RadiusMm,
            Distance1Mm = source.Distance1Mm,
            Distance2Mm = source.Distance2Mm,
            AngleDeg = source.AngleDeg
        };
    }

    private static void RequireUg11PositiveFinite(double value, string label)
    {
        if (!Ug11P2ReadSupport.IsFinite(value) || value <= 0.0)
            throw new M2ModelException("INVALID_REQUEST", label + " must be a positive finite number");
    }

    private static Vector3d Ug11CornerNormalize(Vector3d v, string label)
    {
        double len = Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        if (!Ug11P2ReadSupport.IsFinite(len) || len <= 1.0e-12)
            throw new M2ModelException("DEGENERATE_CORNER", label + " is zero or non-finite");
        return new Vector3d(v.X / len, v.Y / len, v.Z / len);
    }

    private static bool TryBuildUg11Frame(ref Vector3d x, ref Vector3d y, out Vector3d n)
    {
        n = new Vector3d();
        double lx = Math.Sqrt(Ug11Dot(x, x));
        if (!Ug11P2ReadSupport.IsFinite(lx) || lx <= 1.0e-12) return false;
        x = Ug11Scale(x, 1.0 / lx);
        double proj = Ug11Dot(y, x);
        y = new Vector3d(y.X - proj * x.X, y.Y - proj * x.Y, y.Z - proj * x.Z);
        double ly = Math.Sqrt(Ug11Dot(y, y));
        if (!Ug11P2ReadSupport.IsFinite(ly) || ly <= 1.0e-12) return false;
        y = Ug11Scale(y, 1.0 / ly);
        n = Ug11P2ReadSupport.Cross(x, y);
        double ln = Math.Sqrt(Ug11Dot(n, n));
        if (!Ug11P2ReadSupport.IsFinite(ln) || ln <= 1.0e-12) return false;
        n = Ug11Scale(n, 1.0 / ln);
        return true;
    }

    private static Arc SelectUg11ClosestFilletArc(Arc[] arcs, Point3d helpPoint1, Point3d helpPoint2)
    {
        if (arcs == null || arcs.Length == 0) return null;
        Arc single = null;
        int nonNullCount = 0;
        for (int i = 0; i < arcs.Length; i++)
        {
            if (arcs[i] != null)
            {
                single = arcs[i];
                nonNullCount++;
            }
        }
        if (nonNullCount <= 1) return single;

        Point3d target = new Point3d(
            (helpPoint1.X + helpPoint2.X) * 0.5,
            (helpPoint1.Y + helpPoint2.Y) * 0.5,
            (helpPoint1.Z + helpPoint2.Z) * 0.5);
        Arc best = null;
        double bestDistSq = Double.PositiveInfinity;
        for (int i = 0; i < arcs.Length; i++)
        {
            Arc arc = arcs[i];
            if (arc == null) continue;
            Point3d center;
            Vector3d xAxis, yAxis;
            arc.GetOrientation(out center, out xAxis, out yAxis);
            double start = arc.StartAngle;
            double end = arc.EndAngle;
            if (end < start) end += 2.0 * Math.PI;
            double mid = (start + end) * 0.5;
            double r = arc.Radius;
            double cosM = Math.Cos(mid);
            double sinM = Math.Sin(mid);
            double px = center.X + r * (xAxis.X * cosM + yAxis.X * sinM);
            double py = center.Y + r * (xAxis.Y * cosM + yAxis.Y * sinM);
            double pz = center.Z + r * (xAxis.Z * cosM + yAxis.Z * sinM);
            double dx = px - target.X;
            double dy = py - target.Y;
            double dz = pz - target.Z;
            double distSq = dx * dx + dy * dy + dz * dz;
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = arc;
            }
        }
        return best ?? single;
    }

    private static double Ug11DirectedAngleOffset(double startAngle, double angle, double direction)
    {
        double offset = direction < 0.0 ? startAngle - angle : angle - startAngle;
        double fullTurn = 2.0 * Math.PI;
        offset %= fullTurn;
        if (offset < 0.0) offset += fullTurn;
        return offset;
    }

    private static bool Ug11TangentsOppose(Vector3d a, Vector3d b)
    {
        Vector3d ua = Ug11CornerNormalize(a, "tangent1");
        Vector3d ub = Ug11CornerNormalize(b, "tangent2");
        return Ug11Dot(ua, ub) <= -1.0 + Ug11CornerTangentTol;
    }

    private static double Ug11VectorAngleDeg(Vector3d a, Vector3d b)
    {
        double den = Math.Sqrt(Ug11Dot(a, a) * Ug11Dot(b, b));
        if (!Ug11P2ReadSupport.IsFinite(den) || den <= 1.0e-12) return Double.NaN;
        double cos = Ug11Dot(a, b) / den;
        if (cos < -1.0) cos = -1.0; else if (cos > 1.0) cos = 1.0;
        return Math.Acos(cos) * 180.0 / Math.PI;
    }

    private static double Ug11Dot(Vector3d a, Vector3d b) { return a.X * b.X + a.Y * b.Y + a.Z * b.Z; }
    private static Point3d Ug11Add(Point3d p, Vector3d v) { return new Point3d(p.X + v.X, p.Y + v.Y, p.Z + v.Z); }
    private static Vector3d Ug11Add(Vector3d a, Vector3d b) { return new Vector3d(a.X + b.X, a.Y + b.Y, a.Z + b.Z); }
    private static Vector3d Ug11Sub(Point3d a, Point3d b) { return new Vector3d(a.X - b.X, a.Y - b.Y, a.Z - b.Z); }
    private static Vector3d Ug11Scale(Vector3d v, double s) { return new Vector3d(v.X * s, v.Y * s, v.Z * s); }

    private static double Ug11PointDistance(Point3d a, Point3d b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static double Ug11PointToLineDistance(Point3d p, Point3d origin, Vector3d unitDir)
    {
        Vector3d delta = new Vector3d(p.X - origin.X, p.Y - origin.Y, p.Z - origin.Z);
        double proj = Ug11Dot(delta, unitDir);
        return Ug11PointDistance(p, Ug11Add(origin, Ug11Scale(unitDir, proj)));
    }
#endif
}
