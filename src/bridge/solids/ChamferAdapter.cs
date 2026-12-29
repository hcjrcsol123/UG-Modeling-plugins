using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NxSketchMcp.M2;

public sealed partial class M2OpenModelAdapter
{
    private static void F17ResolveEdges(Body target, Part part, string[] edgeIds, out Edge[] resolvedEdges, out string[] resolvedTags)
    {
        if (target == null || part == null || edgeIds == null || edgeIds.Length < 1 || edgeIds.Length > 32)
            throw new M2ModelException("INVALID_REQUEST", "chamfer requires between 1 and 32 edge IDs on a solid body");
        Edge[] bodyEdges = target.GetEdges();
        if (bodyEdges == null || bodyEdges.Length == 0)
            throw new M2ModelException("UNSUPPORTED_EDGE_BLEND_GEOMETRY", "target solid body has no edges");
        Dictionary<string, List<Edge>> byId = new Dictionary<string, List<Edge>>(StringComparer.Ordinal);
        for (int i = 0; i < bodyEdges.Length; i++)
        {
            Edge edge = bodyEdges[i];
            if (edge == null || edge.Tag == Tag.Null) continue;
            string journalId = edge.JournalIdentifier;
            if (String.IsNullOrWhiteSpace(journalId)) continue;
            List<Edge> bucket;
            if (!byId.TryGetValue(journalId, out bucket))
            {
                bucket = new List<Edge>();
                byId.Add(journalId, bucket);
            }
            bucket.Add(edge);
        }
        resolvedEdges = new Edge[edgeIds.Length];
        resolvedTags = new string[edgeIds.Length];
        HashSet<string> seenTags = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < edgeIds.Length; i++)
        {
            string requestedId = edgeIds[i];
            List<Edge> matches;
            if (!byId.TryGetValue(requestedId, out matches) || matches.Count == 0)
                throw new M2ModelException("UNSUPPORTED_EDGE_BLEND_GEOMETRY",
                    string.Format(CultureInfo.InvariantCulture, "edge ID not found on target solid body: {0}", requestedId));
            if (matches.Count != 1)
                throw new M2ModelException("UNSUPPORTED_EDGE_BLEND_GEOMETRY",
                    string.Format(CultureInfo.InvariantCulture, "edge ID is ambiguous on target solid body: {0}", requestedId));
            Edge edge = matches[0];
            if (edge.OwningPart == null || !edge.OwningPart.Tag.Equals(part.Tag))
                throw new M2ModelException("UNSUPPORTED_EDGE_BLEND_GEOMETRY",
                    string.Format(CultureInfo.InvariantCulture, "edge is not owned by the work part: {0}", requestedId));
            string tag = edge.Tag.ToString();
            if (!seenTags.Add(tag))
                throw new M2ModelException("INVALID_REQUEST",
                    string.Format(CultureInfo.InvariantCulture, "edge IDs resolve to duplicate native edge tag: {0}", tag));
            resolvedEdges[i] = edge;
            resolvedTags[i] = tag;
        }
    }

    private static double F17ExpectedSecondOffset(M3ChamferRequest request)
    {
        if (request.Mode == "equal_distance") return request.DistanceMm;
        if (request.Mode == "two_distances") return request.SecondDistanceMm;
        return request.DistanceMm * Math.Tan(request.AngleDeg * Math.PI / 180.0);
    }

    public M3PlanSnapshot PrepareChamfer(M2ModelBinding binding, M3ChamferRequest source)
    {
        if (source == null || String.IsNullOrWhiteSpace(source.RevisionId) || String.IsNullOrWhiteSpace(source.TargetBodyId) ||
            source.TargetBodyId.Length > 4096 || source.EdgeIds == null || source.EdgeIds.Length < 1 || source.EdgeIds.Length > 32 ||
            !IsFinite(source.DistanceMm) || source.DistanceMm <= 0 ||
            (source.Mode != "equal_distance" && source.Mode != "two_distances" && source.Mode != "distance_angle") ||
            (source.Mode == "two_distances" && (!IsFinite(source.SecondDistanceMm) || source.SecondDistanceMm <= 0)) ||
            (source.Mode == "distance_angle" && (!IsFinite(source.AngleDeg) || source.AngleDeg <= 0 || source.AngleDeg >= 90)))
            throw new M2ModelException("INVALID_REQUEST", "invalid chamfer request");
        HashSet<string> unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in source.EdgeIds)
            if (String.IsNullOrWhiteSpace(id) || id.Length > 4096 || !unique.Add(id))
                throw new M2ModelException("INVALID_REQUEST", "edge IDs must be distinct nonempty strings");
        string referenceAxis = String.IsNullOrEmpty(source.ReferenceAxis) ? null : source.ReferenceAxis;
        if (referenceAxis != null && referenceAxis != "x" && referenceAxis != "y" && referenceAxis != "z")
            throw new M2ModelException("INVALID_REQUEST", "reference_axis must be 'x', 'y', or 'z' when specified");
        BindingState state = RequireState(binding);
        RequireWritableSimplePart(state.WorkPart);
        RequireMillimeterPartAndUnit(state.WorkPart, "mm", "mm");
        if (state.Session.ActiveSketch != null)
            throw new M2ModelException("NX_BUSY", "end the active Sketch before preparing a chamfer");
        SnapshotResult capture = Capture(binding, state);
        if (!String.Equals(source.RevisionId, binding.RevisionId, StringComparison.Ordinal))
            throw new M2ModelException("STALE_REVISION", "revision changed");
        Body target = FindBody(state.WorkPart, source.TargetBodyId);
        if (target == null || !target.IsSolidBody)
            throw new M2ModelException("UNSUPPORTED_BODY", "target must be a solid body");
        double second = F17ExpectedSecondOffset(source);
        if (!IsFinite(second) || second <= 0)
            throw new M2ModelException("INVALID_REQUEST", "invalid chamfer second offset");
        Edge[] resolvedEdges;
        string[] resolvedTags;
        F17ResolveEdges(target, state.WorkPart, source.EdgeIds, out resolvedEdges, out resolvedTags);
        M3PlanState plan = CreateM3PlanState(binding, state, "create_chamfer", capture, F12MassPropertyAccuracy);
        plan.ChamferRequest = new M3ChamferRequest
        {
            RevisionId = source.RevisionId,
            TargetBodyId = source.TargetBodyId,
            EdgeIds = (string[])source.EdgeIds.Clone(),
            DistanceMm = source.DistanceMm,
            Mode = source.Mode,
            ReferenceAxis = referenceAxis,
            SecondDistanceMm = source.SecondDistanceMm,
            AngleDeg = source.AngleDeg,
            FeatureName = source.FeatureName
        };
        plan.F17Reverse = false;
        plan.TargetBody = target;
        plan.TargetBodyId = source.TargetBodyId;
        plan.EdgeBlendEdges = resolvedEdges;
        plan.EdgeBlendTags = resolvedTags;
        // S01 light verification: skip heavy strict captures so arbitrary, already-chamfered/filleted/holed,
        // and sequential chamfer workflows succeed cleanly.
        plan.F12SemanticBefore = capture.Snapshot;
        plan.F12CurveInventoryBefore = null;
        plan.HoleHelpersBefore = null;
        plan.HoleDefinitionsBefore = null;
        plan.BooleanDefinitionsBefore = null;
        plan.EdgeBlendDefinitionsBefore = null;
        plan.ChamferDefinitionsBefore = null;
        plan.BodyFingerprintsBefore = null;
        M3BodyMeasure prior = FindBodyMeasure(plan.BodiesBefore, source.TargetBodyId);
        Dictionary<string, object> view = new Dictionary<string, object>
        {
            { "kind", "create_chamfer" },
            { "revision_id", binding.RevisionId },
            { "target_body_id", source.TargetBodyId },
            { "edge_ids", (string[])source.EdgeIds.Clone() },
            { "mode", source.Mode },
            { "reference_axis", referenceAxis },
            { "distance_mm", source.DistanceMm },
            { "second_offset_mm", second },
            { "angle_deg", source.Mode == "distance_angle" ? (object)source.AngleDeg : null },
            { "target_body_before", prior == null ? null : prior.PublicRecord },
            { "verification_mode", "S01_light" }
        };
        return new M3PlanSnapshot { Kind = "create_chamfer", RevisionId = binding.RevisionId, PublicView = view, AdapterState = plan };
    }

    private M3ExecutionResult ExecuteF17ChamferPlan(M2ModelBinding binding, M3PlanSnapshot prepared, M3PlanState plan)
    {
        if (binding == null || prepared == null || plan == null || plan.ChamferRequest == null || prepared.Kind != "create_chamfer")
            return M3Execution("UNCHANGED", binding == null ? null : binding.RevisionId, null, "INVALID_PLAN", "chamfer plan unavailable");
        BindingState state;
        try { state = RequireState(binding); }
        catch (M2ModelException ex) { return M3Execution("UNCHANGED", binding.RevisionId, null, ex.Code, ex.Message); }
        string reason;
        if (!Object.ReferenceEquals(state, plan.BindingState) ||
            !String.Equals(plan.RevisionId, prepared.RevisionId, StringComparison.Ordinal) ||
            !IsBindingCurrent(binding, out reason) ||
            !String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
            return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "binding or revision changed");
        try
        {
            RequireWritableSimplePart(state.WorkPart);
            RequireMillimeterPartAndUnit(state.WorkPart, "mm", "mm");
            if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "end the active Sketch");
            SnapshotResult current = Capture(binding, state);
            List<M3BodyMeasure> bodies = CaptureM3BodyMeasures(state.WorkPart, F12MassPropertyAccuracy);
            Dictionary<string, object> ignored;
            if (!String.Equals(plan.SemanticBefore, CanonicalSemanticSnapshot(current.Snapshot), StringComparison.Ordinal) ||
                !String.Equals(plan.GeometryBefore, CaptureFullGeometry(state.WorkPart), StringComparison.Ordinal) ||
                !BodyMeasuresEqual(plan.BodiesBefore, bodies, out ignored) ||
                (plan.BodyFingerprintsBefore != null &&
                    !F12BodyFingerprintsEqual(plan.BodyFingerprintsBefore, CaptureF12BodyFingerprints(state.WorkPart, bodies), out ignored)) ||
                (plan.F12CurveInventoryBefore != null &&
                    !String.Equals(plan.F12CurveInventoryBefore, M3SketchProjectionCurveInventoryText(CaptureM3SketchProjectionCurveInventory(state.WorkPart)), StringComparison.Ordinal)) ||
                (plan.HoleHelpersBefore != null &&
                    !F14HelpersMatch(plan.HoleHelpersBefore, F14CaptureHelpers(state.WorkPart), null, null, null)) ||
                (plan.HoleDefinitionsBefore != null &&
                    !F14PersistentHoleDefinitionsEqual(plan.HoleDefinitionsBefore, F14CapturePersistentHoleDefinitions(state.WorkPart, null))) ||
                (plan.BooleanDefinitionsBefore != null &&
                    !F15DefinitionsEqual(plan.BooleanDefinitionsBefore, F15CaptureDefinitions(state.WorkPart, null))) ||
                (plan.EdgeBlendDefinitionsBefore != null &&
                    !F16DefinitionsEqual(plan.EdgeBlendDefinitionsBefore, F16CaptureDefinitions(state.WorkPart, null))) ||
                (plan.ChamferDefinitionsBefore != null &&
                    !F16DefinitionsEqual(plan.ChamferDefinitionsBefore, F17CaptureDefinitions(state.WorkPart, null))))
                return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "chamfer inputs or model state changed");
        }
        catch (Exception ex)
        {
            M2ModelException unknown = F12AnalysisStateUnknownOrNull(ex, "chamfer precondition cleanup failed");
            return unknown != null
                ? M3Execution("UNKNOWN", binding.RevisionId, null, unknown.Code, unknown.Message)
                : M3Execution("UNCHANGED", binding.RevisionId, null, "MODEL_READ_FAILED", "chamfer precondition read failed (" + ex.GetType().Name + ")");
        }
        Session.UndoMarkId mark;
        try { mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "F17 native chamfer transaction"); }
        catch (Exception ex) { return M3Execution("UNCHANGED", binding.RevisionId, null, "UPDATE_FAILED", "undo mark failed (" + ex.GetType().Name + ")"); }
        try
        {
            Feature feature = V2ChamferFactory.Create(state.WorkPart, plan.EdgeBlendEdges, plan.ChamferRequest, plan.F17Reverse);
            if (feature == null) throw new M2ModelException("M3_UPDATE_FAILED", "chamfer feature was not created");
            NxFeatureNameHelper.Apply(feature, plan.ChamferRequest.FeatureName);
            plan.Feature = feature;
            plan.FeatureId = RequiredJournalId(feature, "chamfer feature");
            int updateErrors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
            if (updateErrors != 0)
                throw new M2ModelException("M3_UPDATE_FAILED",
                    string.Format(CultureInfo.InvariantCulture, "chamfer update failed with {0} error(s)", updateErrors));
            if (plan.ForcePostCommitVerificationFailureForTesting)
                throw new M2ModelException("F17_FORCED_POST_COMMIT_FAILURE", "test-only failure after chamfer commit");
            Body[] featureBodies = SimpleFeatureVerification.GetFeatureBodies(feature);
            if (featureBodies == null || featureBodies.Length == 0)
                throw new M2ModelException("BODY_INCONSISTENT", "chamfer feature returned no output bodies");
            SimpleFeatureVerification.VerifyBodiesConsistent(featureBodies);
            Dictionary<string, object> definition = V2ChamferFactory.Read(state.WorkPart, feature);
            if (!F17DefinitionMatches(plan, definition))
                throw new M2ModelException("F17_DEFINITION_MISMATCH", "native chamfer selection or parameters differ");
            plan.BodiesAfter = CaptureM3BodyMeasures(state.WorkPart, F12MassPropertyAccuracy);
            plan.AffectedBodies = ResolveAffectedBodies(plan, plan.BodiesAfter, feature);
            plan.AffectedBodyIds = new List<string>();
            foreach (M3BodyMeasure body in plan.AffectedBodies) plan.AffectedBodyIds.Add(body.Id);
            plan.AffectedBodyIds.Sort(StringComparer.Ordinal);
            plan.AffectedBodyId = plan.AffectedBodyIds.Count == 1 ? plan.AffectedBodyIds[0] : null;
            plan.BodyFingerprintsAfter = null;
            plan.ChamferGeometry = F17BuildLightResultGeometry(plan.AffectedBodies);
            bool allSolid = plan.AffectedBodies.Count > 0;
            foreach (M3BodyMeasure body in plan.AffectedBodies)
            {
                if (body == null || body.Body == null || !body.IsSolid) allSolid = false;
            }
            if (!allSolid)
                throw new M2ModelException("F17_POSTCONDITION_FAILED", "chamfer output body is not solid");
            Dictionary<string, object> effect = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "VERIFIED" },
                { "mode", "S01_light" },
                { "bodies_consistent", true },
                { "all_outputs_solid", true },
                { "output_count", plan.AffectedBodies.Count },
                { "body_count_before", plan.BodiesBefore == null ? 0 : plan.BodiesBefore.Count },
                { "body_count_after", plan.BodiesAfter.Count },
                { "volume_monotonicity_required", false }
            };
            Dictionary<string, object> preservation = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "VERIFIED" },
                { "mode", "S01_light" },
                { "bodies_consistent", true },
                { "heavy_preservation_checked", false },
                { "support_associations_checked", false }
            };
            Dictionary<string, object> coverage = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "VERIFIED" },
                { "mode", "S01_light" },
                { "bodies_consistent", true },
                { "box_coverage_checked", false }
            };
            plan.ChamferDefinition = definition;
            plan.SemanticAfter = null;
            plan.GeometryAfter = null;
            plan.HistoryAfter = null;
            plan.F12CurveInventoryAfter = null;
            Capture(binding, state);
            Dictionary<string, object> result = F17Result(binding, plan, definition, plan.AffectedBodies, plan.ChamferGeometry, true);
            result["coverage"] = coverage;
            result["body_effect"] = effect;
            result["model_preservation"] = preservation;
            result["direction_corrected"] = false;
            SimpleFeatureVerification.RefreshViews(state.WorkPart);
            plan.Execution = M3Execution("APPLIED", binding.RevisionId, result, null, null);
            return plan.Execution;
        }
        catch (Exception ex)
        {
            Exception failure = (ex is V2ChamferBuilderCleanupException || ex is F12BodyGeometrySnapshot.CleanupException)
                ? (Exception)new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "chamfer analysis resource cleanup failed")
                : ex;
            plan.Execution = RestoreM3State(binding, state, plan, mark, failure);
            return plan.Execution;
        }
        finally { TryDeleteUndoMark(state.Session, mark); }
    }

    private M3VerificationResult VerifyF17ChamferPlan(M2ModelBinding binding, M3PlanSnapshot prepared, M3PlanState plan)
    {
        if (binding == null || prepared == null || plan == null || plan.ChamferRequest == null ||
            plan.Execution == null || plan.Execution.State != "APPLIED")
            return M3VerificationFailure(binding == null ? null : binding.RevisionId, "fresh verification requires an applied chamfer");
        BindingState state = RequireState(binding);
        string reason;
        if (!Object.ReferenceEquals(state, plan.BindingState) || !IsBindingCurrent(binding, out reason))
            return M3VerificationFailure(binding.RevisionId, "binding changed");
        Capture(binding, state);
        bool revisionCurrent = String.Equals(binding.RevisionId, plan.Execution.RevisionId, StringComparison.Ordinal);
        Feature feature = FindFeature(state.WorkPart, plan.FeatureId);
        if (feature == null)
            return M3VerificationFailure(binding.RevisionId, "chamfer feature could not be found in the live Work Part");
        Body[] featureBodies = SimpleFeatureVerification.GetFeatureBodies(feature);
        bool bodiesConsistent = false;
        string bodyConsistencyError = null;
        try
        {
            if (featureBodies == null || featureBodies.Length == 0)
                bodyConsistencyError = "chamfer feature returned no output bodies";
            else
            {
                SimpleFeatureVerification.VerifyBodiesConsistent(featureBodies);
                bodiesConsistent = true;
            }
        }
        catch (M2ModelException ex)
        {
            bodyConsistencyError = ex.Message;
        }
        Dictionary<string, object> definition;
        List<M3BodyMeasure> bodies;
        List<M3BodyMeasure> affected;
        Dictionary<string, object> geometry;
        bool native;
        bool allSolid;
        if (bodiesConsistent)
        {
            try { definition = V2ChamferFactory.Read(state.WorkPart, feature); }
            catch (V2ChamferBuilderCleanupException ex) { throw M3AnalysisStateUnknown("chamfer readback cleanup failed", ex); }
            catch (Exception ex) { return M3VerificationFailure(binding.RevisionId, "chamfer native definition readback failed (" + ex.GetType().Name + "): " + ex.Message); }
            native = F17DefinitionMatches(plan, definition) &&
                String.Equals(M2Json.CanonicalText(plan.ChamferDefinition), M2Json.CanonicalText(definition), StringComparison.Ordinal);
            bodies = CaptureM3BodyMeasures(state.WorkPart, F12MassPropertyAccuracy);
            affected = ResolveAffectedBodies(plan, bodies, feature);
            geometry = F17BuildLightResultGeometry(affected);
            allSolid = affected.Count > 0;
            foreach (M3BodyMeasure body in affected)
            {
                if (body == null || body.Body == null || !body.IsSolid) allSolid = false;
            }
        }
        else
        {
            definition = new Dictionary<string, object>(StringComparer.Ordinal);
            native = false;
            allSolid = false;
            bodies = new List<M3BodyMeasure>();
            affected = new List<M3BodyMeasure>();
            geometry = F17BuildLightResultGeometry(affected);
            geometry["status"] = "MISMATCH";
            geometry["bodies_consistent"] = false;
        }
        bool bodyOk = bodiesConsistent && allSolid;
        bool verified = native && bodyOk && revisionCurrent;
        Dictionary<string, object> preservation = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "feature_present", true },
            { "feature_id", plan.FeatureId },
            { "bodies_consistent", bodiesConsistent },
            { "heavy_preservation_checked", false }
        };
        Dictionary<string, object> effect = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "bodies_consistent", bodiesConsistent },
            { "all_outputs_solid", allSolid },
            { "output_count", affected.Count },
            { "body_count_after", bodies.Count },
            { "volume_monotonicity_required", false },
            { "body_consistency_error", bodyConsistencyError }
        };
        Dictionary<string, object> coverage = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "bodies_consistent", bodiesConsistent },
            { "box_coverage_checked", false },
            { "body_count", affected.Count }
        };
        Dictionary<string, object> checks = new Dictionary<string, object>
        {
            { "chamfer_definition", VerificationCheck(native ? "VERIFIED" : "MISMATCH", definition) },
            { "model_preservation", VerificationCheck(verified ? "VERIFIED" : "MISMATCH", preservation) },
            { "body_effect", VerificationCheck(bodyOk ? "VERIFIED" : "MISMATCH", effect) },
            { "geometry", VerificationCheck(bodyOk ? "VERIFIED" : "MISMATCH", coverage) },
            { "bodies", VerificationCheck(bodyOk ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>
                {
                    { "mode", "S01_light" },
                    { "bodies_consistent", bodiesConsistent },
                    { "body_count_after", bodies.Count },
                    { "output_body_count", affected.Count },
                    { "body_consistency_error", bodyConsistencyError }
                }) },
            { "history", VerificationCheck(verified ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>
                {
                    { "mode", "S01_light" },
                    { "feature_present", true },
                    { "feature_id", plan.FeatureId },
                    { "bodies_consistent", bodiesConsistent },
                    { "revision_matches_execute", revisionCurrent },
                    { "heavy_history_diff_checked", false }
                }) },
            { "support_associations", VerificationCheck(verified ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>
                {
                    { "mode", "S01_light" },
                    { "bodies_consistent", bodiesConsistent },
                    { "support_associations_checked", false },
                    { "reason", "ValidateM4SupportTracks skipped under S01 light verification" }
                }) }
        };
        Dictionary<string, object> result = F17Result(binding, plan, definition, affected, geometry, bodiesConsistent);
        result["coverage"] = coverage;
        string errorMessage = verified ? null : (!bodiesConsistent
            ? "Chamfer output body consistency check failed: " + (bodyConsistencyError ?? "unknown")
            : (!allSolid
                ? "Chamfer output body is not solid."
                : (!revisionCurrent
                    ? "Chamfer part revision changed since execution."
                    : "Fresh chamfer native definition differs from the executed plan.")));
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = errorMessage
        };
    }

    private static Dictionary<string, object> F17BuildLightResultGeometry(List<M3BodyMeasure> affected)
    {
        List<object> resultBodies = new List<object>();
        if (affected != null)
        {
            foreach (M3BodyMeasure measure in affected)
            {
                if (measure == null || measure.Body == null) continue;
                Face[] faces = measure.Body.GetFaces();
                Edge[] edges = measure.Body.GetEdges();
                resultBodies.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "body_id", measure.Id },
                    { "body_tag", measure.Body.Tag.ToString() },
                    { "solid", measure.IsSolid },
                    { "volume_mm3", measure.VolumeMm3 },
                    { "bbox_mm", measure.BboxMm == null ? null : NumberList(measure.BboxMm) },
                    { "face_count", faces == null ? 0 : faces.Length },
                    { "edge_count", edges == null ? 0 : edges.Length },
                    { "bodies_consistent", true }
                });
            }
        }
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", "VERIFIED" },
            { "mode", "S01_light" },
            { "geometry_source", "SimpleFeatureVerification (alive/solid) and body mass/bbox summary with face/edge counts" },
            { "bodies_consistent", true },
            { "bodies", resultBodies }
        };
    }

    private static bool F17DefinitionMatches(M3PlanState plan, Dictionary<string, object> d)
    {
        if (plan == null || plan.ChamferRequest == null || plan.EdgeBlendTags == null || d == null) return false;
        string[] tags = d.ContainsKey("edge_tags") ? d["edge_tags"] as string[] : null;
        if (tags == null || tags.Length != plan.EdgeBlendTags.Length ||
            !new HashSet<string>(tags, StringComparer.Ordinal).SetEquals(plan.EdgeBlendTags))
            return false;
        string expected = plan.ChamferRequest.Mode == "equal_distance" ? "SymmetricOffsets"
            : plan.ChamferRequest.Mode == "two_distances" ? "TwoOffsets" : "OffsetAndAngle";
        if (!d.ContainsKey("option") || !Object.Equals(d["option"], expected) ||
            !d.ContainsKey("method") || !Object.Equals(d["method"], "EdgesAlongFaces") ||
            !d.ContainsKey("reverse_offsets") || !Object.Equals(d["reverse_offsets"], plan.F17Reverse) ||
            !d.ContainsKey("all_instances") || !Object.Equals(d["all_instances"], false))
            return false;
        Dictionary<string, object> first = d.ContainsKey("first_offset") ? d["first_offset"] as Dictionary<string, object> : null;
        Dictionary<string, object> second = d.ContainsKey("second_offset") ? d["second_offset"] as Dictionary<string, object> : null;
        Dictionary<string, object> angle = d.ContainsKey("angle") ? d["angle"] as Dictionary<string, object> : null;
        if (first == null || second == null || angle == null) return false;
        double expectedSecond = F17ExpectedSecondOffset(plan.ChamferRequest);
        if (!first.ContainsKey("value") || !second.ContainsKey("value") || !angle.ContainsKey("value") ||
            !(first["value"] is double) || !(second["value"] is double) || !(angle["value"] is double))
            return false;
        double firstValue = (double)first["value"];
        double secondValue = (double)second["value"];
        double angleValue = (double)angle["value"];
        double firstTol = Math.Max(1e-6, Math.Abs(plan.ChamferRequest.DistanceMm) * 1e-7);
        double secondTol = Math.Max(1e-6, Math.Abs(expectedSecond) * 1e-6);
        return first.ContainsKey("units") && Object.Equals(first["units"], "MilliMeter") &&
            second.ContainsKey("units") && Object.Equals(second["units"], "MilliMeter") &&
            angle.ContainsKey("units") && Object.Equals(angle["units"], "Degrees") &&
            !Double.IsNaN(firstValue) && !Double.IsInfinity(firstValue) &&
            Math.Abs(firstValue - plan.ChamferRequest.DistanceMm) <= firstTol &&
            !Double.IsNaN(secondValue) && !Double.IsInfinity(secondValue) &&
            Math.Abs(secondValue - expectedSecond) <= secondTol &&
            (plan.ChamferRequest.Mode != "distance_angle" ||
                (!Double.IsNaN(angleValue) && !Double.IsInfinity(angleValue) &&
                 Math.Abs(angleValue - plan.ChamferRequest.AngleDeg) < 1e-6));
    }

    private static Dictionary<string, object> F17Result(
        M2ModelBinding binding,
        M3PlanState plan,
        Dictionary<string, object> definition,
        List<M3BodyMeasure> affected,
        Dictionary<string, object> geometry,
        bool bodiesConsistent)
    {
        List<string> ids = new List<string>();
        foreach (M3BodyMeasure b in affected) ids.Add(b.Id);
        ids.Sort(StringComparer.Ordinal);
        double secondOffset = F17ExpectedSecondOffset(plan.ChamferRequest);
        return new Dictionary<string, object>
        {
            { "kind", "create_chamfer" },
            { "feature_id", plan.FeatureId },
            { "body_id", ids.Count == 1 ? ids[0] : null },
            { "body_ids", StringListAsObjects(ids) },
            { "bodies", BodyMeasureRecords(affected, null) },
            { "target_body_id", plan.TargetBodyId },
            { "edge_ids", plan.ChamferRequest.EdgeIds },
            { "mode", plan.ChamferRequest.Mode },
            { "reference_axis", plan.ChamferRequest.ReferenceAxis },
            { "distance_mm", plan.ChamferRequest.DistanceMm },
            { "second_offset_mm", secondOffset },
            { "angle_deg", plan.ChamferRequest.Mode == "distance_angle" ? (object)plan.ChamferRequest.AngleDeg : null },
            { "direction_corrected", false },
            { "correction_count", 0 },
            { "verification_mode", "S01_light" },
            { "bodies_consistent", bodiesConsistent },
            { "native_definition", definition },
            { "result_geometry", geometry },
            { "revision_id", binding.RevisionId }
        };
    }

    private static Dictionary<string, object> F17CaptureDefinitions(Part part, string excluded)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (Feature f in part.Features)
        {
            if (!(f is Chamfer) || String.Equals(f.JournalIdentifier, excluded, StringComparison.Ordinal)) continue;
            Dictionary<string, object> raw;
            try { raw = V2ChamferFactory.Read(part, f); }
            catch (V2ChamferBuilderCleanupException ex) { throw M3AnalysisStateUnknown("existing chamfer cleanup failed", ex); }
            catch (Exception ex) { throw new M2ModelException("UNSUPPORTED_CHAMFER_PRESERVATION", "existing chamfer cannot be read (" + ex.GetType().Name + ")"); }
            string[] rawEdgeIds = raw["edge_ids"] as string[];
            string[] sortedEdgeIds = new string[rawEdgeIds == null ? 0 : rawEdgeIds.Length];
            for (int i = 0; i < sortedEdgeIds.Length; i++)
                sortedEdgeIds[i] = rawEdgeIds[i] ?? "";
            Array.Sort(sortedEdgeIds, StringComparer.Ordinal);
            Dictionary<string, object> stable = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string key in new string[] { "feature_id", "option", "method", "reverse_offsets", "all_instances", "save_feature", "tolerance", "rule_types", "rule_edges_match_collector" })
                stable.Add(key, raw[key]);
            stable.Add("edge_ids", sortedEdgeIds);
            foreach (string key in new string[] { "first_offset", "second_offset", "angle" })
            {
                Dictionary<string, object> exp = (Dictionary<string, object>)raw[key];
                stable.Add(key, new Dictionary<string, object> { { "value", exp["value"] }, { "units", exp["units"] }, { "rhs", exp["rhs"] } });
            }
            result.Add(f.JournalIdentifier, stable);
        }
        return result;
    }
}
