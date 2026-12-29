#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

public sealed partial class M2OpenModelAdapter : IV3CompositionAdapter
{
    private const string V3CompositionNode = "NX_SKETCH_MCP_V3_NODE";
    private const string V3CompositionArtifact = "NX_SKETCH_MCP_V3_COMPOSITION";
    private const string V3CompositionConsumed = "NX_SKETCH_MCP_V3_CONSUMED_BY";
    private const string V3CompositionScope = "saved_independent_copy";
    private const string V3CompositionWorkPartScope = "current_work_part";

    private const string V3SpatialPersistentId = "NX_SKETCH_MCP_V3_PROFILE_CURVE";
    private const string V3SharedCoordinateExpressions = "NX_SKETCH_MCP_V3_SHARED_COORDINATES";
    private static readonly HashSet<string> CompositionReservedExpressionNames =
        new HashSet<string>(new[] { "sin", "cos", "tan", "sqrt" }, StringComparer.OrdinalIgnoreCase);

    private sealed class V3CompositionPlan
    {
        internal State Binding;
        internal List<Dictionary<string, object>> Steps;
        internal string Revision;
        internal CompositionSnapshot Before, After;
        internal bool Dirty, Applied, Marked;
        internal double BeforeDistanceTolerance, BeforeAngleTolerance;
        internal Dictionary<string, object> Outputs;
    }

    public V3BlockBindingSnapshot PrepareComposition(M2ModelBinding binding, string revision, List<object> steps)
    {
        State state = Require(binding);
        if (binding.IsReadOnly || (binding.ArtifactScope != V3CompositionScope && binding.ArtifactScope != V3CompositionWorkPartScope))
            throw new M2ModelException("UNSUPPORTED_MODEL", "V3 composition requires a writable saved_independent_copy or current_work_part");
        string reason;
        if (!IsBindingCurrent(binding, out reason)) throw new M2ModelException("STALE_BINDING", reason);
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        bool dirtyBefore;
        try { dirtyBefore = ConsumeOrCaptureDirtyBefore(state); }
        catch { throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "cannot read dirty state before composition preparation"); }
        bool unknownAlreadyThrown = false;
        try
        {
            if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "a sketch is active");
            Ug11WriteScope.Validate(state.Session, part);
            var current = Capture(binding, state);
            if (binding.RevisionId != revision) throw new M2ModelException("STALE_REVISION", "work part changed");
            Dictionary<string, Feature> known = CompositionFeatures(part);
            bool marked = part.HasUserAttribute(V3CompositionArtifact, NXObject.AttributeType.String, 0);
            double beforeDistance, beforeAngle;
            CompositionReadTolerances(part, out beforeDistance, out beforeAngle);
            HashSet<string> ids = new HashSet<string>(known.Keys, StringComparer.Ordinal);
            HashSet<string> live = new HashSet<string>(known.Where(item => CompositionActiveBodies(part, item.Value).Length != 0)
                .Select(item => item.Key), StringComparer.Ordinal);
            HashSet<string> expressions = new HashSet<string>(part.Expressions.ToArray().Select(e => e.Name), StringComparer.Ordinal);
            List<Dictionary<string, object>> commands = new List<Dictionary<string, object>>();
            foreach (object item in steps)
            {
                Dictionary<string, object> step = CompositionMap(item);
                string id = CompositionString(step, "id");
                if (!Regex.IsMatch(id, @"\A[A-Za-z0-9_.-]{1,100}\z") || !ids.Add(id)) throw CompositionInvalid("duplicate or invalid logical id " + id);
                string kind = CompositionString(step, "kind");
                switch (kind)
                {
                    case "expression":
                        string name = CompositionString(step, "name");
                        if (!Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z") ||
                            CompositionReservedExpressionNames.Contains(name) || expressions.Contains(name))
                            throw CompositionInvalid("duplicate or invalid expression name " + name);
                        CompositionFormula(step, "formula", expressions);
                        CompositionUnit(part, step);
                        expressions.Add(name);
                        break;
                    case "extrude":
                    case "revolve":
                        CompositionOptionalFeatureName(step);
                        CompositionFrame(CompositionMap(step["frame"]));
                        foreach (object edge in CompositionList(step, "edges"))
                        {
                            var descriptor = CompositionMap(edge);
                            V3SketchConstraintBinding.EdgeSpec geometry = CompositionEdge(descriptor);
                            if (descriptor.ContainsKey("point_expressions") && descriptor["point_expressions"] != null)
                                CompositionPointReferences(descriptor, "point_expressions", geometry.Kind == "line" ? 2 :
                                    geometry.Kind == "arc" ? 3 : 0, expressions);
                            if (descriptor.ContainsKey("pole_expressions") && descriptor["pole_expressions"] != null)
                                CompositionPointReferences(descriptor, "pole_expressions", geometry.Poles == null ? 0 :
                                    geometry.Poles.Length, expressions);
                            if (descriptor.ContainsKey("radius_expression") && descriptor["radius_expression"] != null &&
                                (geometry.Kind != "circle" || geometry.Center.X != 0 || geometry.Center.Y != 0 ||
                                 !expressions.Contains(CompositionString(descriptor, "radius_expression"))))
                                throw CompositionInvalid("driven circle must be centered at the sketch origin and use a current expression");
                        }
                        CompositionExtent(step, kind);
                        if (step.ContainsKey("axis_points_expressions") && step["axis_points_expressions"] != null)
                        {
                            if (kind != "revolve") throw CompositionInvalid("axis points are specific to a revolve");
                            CompositionPointReferences(step, "axis_points_expressions", 2, expressions);
                        }
                        if (step.ContainsKey("start_formula") && step["start_formula"] != null) CompositionFormula(step, "start_formula", expressions);
                        if (step.ContainsKey("end_formula") && step["end_formula"] != null) CompositionFormula(step, "end_formula", expressions);
                        live.Add(id);
                        break;
                    case "prism":
                        CompositionOptionalFeatureName(step);
                        CompositionFrame(step);
                        if (CompositionVector(step["lengths"], 3).Any(v => v <= 0))
                            throw CompositionInvalid("clip prism sides must be positive");
                        live.Add(id);
                        break;
                    case "boolean":
                        CompositionOptionalFeatureName(step);
                        string op = CompositionString(step, "operation");
                        if (op != "unite" && op != "subtract" && op != "intersect") throw CompositionInvalid("unknown Boolean operation");
                        var target = CompositionString(step, "target");
                        if (!live.Remove(target)) throw CompositionInvalid("Boolean target is unavailable: " + target);
                        var tools = CompositionList(step, "tools").Select(x => x as string).ToArray();
                        bool retain = CompositionRetainTools(step);
                        if (tools.Length == 0 || tools.Distinct().Count() != tools.Length ||
                            tools.Any(t => t == null || !live.Contains(t))) throw CompositionInvalid("Boolean tools are unavailable or duplicated");
                        if (!retain) live.ExceptWith(tools);
                        live.Add(id);
                        break;
                    default:
                        throw CompositionInvalid("unknown composition step " + kind);
                }
                commands.Add(step);
            }
            V3CompositionPlan plan = new V3CompositionPlan {
                Binding = state, Steps = commands, Revision = revision,
                Before = CanonicalUg11CompositionSnapshot(part, current), Dirty = dirtyBefore, Marked = marked,
                BeforeDistanceTolerance = beforeDistance, BeforeAngleTolerance = beforeAngle
            };
            return new V3BlockBindingSnapshot { RevisionId = revision, AdapterState = plan,
                PublicView = new Dictionary<string, object> { { "step_ids", commands.Select(c => (string)c["id"]).ToArray() } } };
        }
        catch (Exception ex)
        {
            if (Ug11P2ReadSupport.IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN"))
                unknownAlreadyThrown = true;
            throw;
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool dirtyAfter;
                try { dirtyAfter = uf.Part.IsModified(part.Tag); }
                catch { throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "cannot read dirty state after composition preparation"); }
                if (dirtyAfter != dirtyBefore)
                    throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "composition preparation changed the part dirty state");
            }
        }
    }

    public M2ParameterExecutionResult ExecuteComposition(M2ModelBinding binding, V3BlockBindingSnapshot prepared)
    {
        var evidence = new Dictionary<string, object>();
        var plan = prepared == null ? null : prepared.AdapterState as V3CompositionPlan;
        string revisionId = binding == null ? null : binding.RevisionId;
        State state;
        Part part;
        UFSession uf = UFSession.GetUFSession();
        double currentDistance, currentAngle;
        try
        {
            state = Require(binding);
            part = state.Part;
            string reason;
            if (!IsBindingCurrent(binding, out reason))
                return CompositionResult("UNCHANGED", revisionId, evidence, "STALE_PLAN", "composition plan is stale");
            bool dirtyBefore = ConsumeOrCaptureDirtyBefore(state);
            if (plan == null || plan.Applied || plan.Binding != state)
                return CompositionResult("UNCHANGED", binding.RevisionId, evidence, "STALE_PLAN", "composition plan is stale");
            if (state.Session.ActiveSketch != null)
                return CompositionResult("UNCHANGED", binding.RevisionId, evidence, "NX_BUSY", "a sketch is active");
            Ug11WriteScope.Validate(state.Session, part);
            var before = Capture(binding, state);
            CompositionReadTolerances(part, out currentDistance, out currentAngle);
            var beforeSnapshot = CanonicalUg11CompositionSnapshot(part, before);
            bool dirtyAfter = uf.Part.IsModified(part.Tag);
            if (dirtyAfter != dirtyBefore)
                return CompositionResult("UNKNOWN", binding.RevisionId, evidence, "M3_ANALYSIS_STATE_UNKNOWN",
                    "preflight analysis changed the part dirty state");
            if (binding.RevisionId != plan.Revision || dirtyBefore != plan.Dirty ||
                !plan.Before.Matches(beforeSnapshot) ||
                part.HasUserAttribute(V3CompositionArtifact, NXObject.AttributeType.String, 0) != plan.Marked ||
                !CompositionSameTolerance(currentDistance, plan.BeforeDistanceTolerance) ||
                !CompositionSameTolerance(currentAngle, plan.BeforeAngleTolerance))
                return CompositionResult("UNCHANGED", binding.RevisionId, evidence, "STALE_PLAN", "work part changed after prepare");
        }
        catch (M2ModelException ex)
        {
            string currentRev = binding == null ? revisionId : binding.RevisionId;
            if (Ug11P2ReadSupport.IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN"))
                return CompositionResult("UNKNOWN", currentRev, evidence, ex.Code, ex.Message);
            return CompositionResult("UNCHANGED", currentRev, evidence, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            string currentRev = binding == null ? revisionId : binding.RevisionId;
            return CompositionResult("UNKNOWN", currentRev, evidence, "M3_ANALYSIS_STATE_UNKNOWN",
                ex.GetType().Name + ": " + ex.Message);
        }

        Dictionary<string, Feature> features = CompositionFeatures(part);
        Dictionary<string, object> outputs = new Dictionary<string, object>();
        var drivingDimBindings = new List<KeyValuePair<SketchDimensionalConstraint, Dictionary<string, object>>>();
        HashSet<string> changedBodies = new HashSet<string>(StringComparer.Ordinal);
        Session.UndoMarkId mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "V3 composition");
        string stepId = null;
        string error;
        try
        {
            if (!plan.Marked)
            {
                part.SetUserAttribute(V3CompositionArtifact, 0, "1", Update.Option.Now);
            }
            CompositionReadTolerances(part, out currentDistance, out currentAngle);
            evidence["modeling_tolerances"] = CompositionToleranceEvidence(currentDistance, currentAngle,
                plan.BeforeDistanceTolerance, plan.BeforeAngleTolerance);
            if (!CompositionSameTolerance(currentDistance, plan.BeforeDistanceTolerance) ||
                !CompositionSameTolerance(currentAngle, plan.BeforeAngleTolerance))
                throw new InvalidOperationException("part modeling tolerances changed before composition steps");
            foreach (Dictionary<string, object> step in plan.Steps)
            {
                stepId = CompositionString(step, "id");
                string kind = CompositionString(step, "kind");
                if (kind == "expression")
                {
                    Expression expression = part.Expressions.CreateWithUnits(CompositionString(step, "name") + "=" +
                        CompositionString(step, "formula"), CompositionUnit(part, step));
                    if (expression.IsInterpartExpression) throw new InvalidOperationException("composition requires a local expression");
                    outputs.Add(stepId, new Dictionary<string, object> { { "name", expression.Name }, { "value", expression.Value } });
                    continue;
                }
                Feature feature;
                var detail = new Dictionary<string, object>();
                if (kind == "boolean")
                {
                    Feature source = features[CompositionString(step, "target")];
                    Body target = CompositionActiveBodies(part, source).Single();
                    Body[] tools = CompositionList(step, "tools")
                        .SelectMany(t => CompositionActiveBodies(part, features[(string)t])).ToArray();
                    if (tools.Length < CompositionList(step, "tools").Count)
                        throw new InvalidOperationException("Boolean tool output is no longer active");
                    bool retain = CompositionRetainTools(step);
                    changedBodies.Add(Ug11P2ReadSupport.RequiredJournalId(target, "composition target"));
                    if (!retain)
                        foreach (Body tool in tools) changedBodies.Add(Ug11P2ReadSupport.RequiredJournalId(tool, "composition tool"));
                    feature = V3CompositionSolids.Boolean(part, CompositionString(step, "operation"), target, tools, false, retain,
                        plan.BeforeDistanceTolerance, plan.BeforeAngleTolerance);
                    detail["input_feature_ids"] = new[] { Ug11P2ReadSupport.RequiredJournalId(source, "composition input") }.Concat(
                        CompositionList(step, "tools").Select(t => Ug11P2ReadSupport.RequiredJournalId(features[(string)t], "composition input"))).ToArray();
                    detail["retain_tools"] = retain;
                    source.SetUserAttribute(V3CompositionConsumed, 0, stepId, Update.Option.Now);
                    if (!retain)
                        foreach (object input in CompositionList(step, "tools"))
                            features[(string)input].SetUserAttribute(V3CompositionConsumed, 0, stepId, Update.Option.Now);
                }
                else if (kind == "prism")
                {
                    var frame = CompositionFrame(step);
                    double[] sides = CompositionVector(step["lengths"], 3);
                    feature = V3CompositionSolids.CreatePrism(part, frame.Origin, frame.XAxis, frame.YAxis, sides[0], sides[1], sides[2]);
                }
                else
                    feature = CompositionProfileSolid(part, step, kind, detail, drivingDimBindings,
                        plan.BeforeDistanceTolerance, plan.BeforeAngleTolerance);

                NxFeatureNameHelper.Apply(feature, CompositionOptionalFeatureName(step));
                feature.SetUserAttribute(V3CompositionNode, 0, stepId, Update.Option.Now);
                features.Add(stepId, feature);
                detail["feature_id"] = Ug11P2ReadSupport.RequiredJournalId(feature, "composition feature");
                detail["body_ids"] = SimpleFeatureVerification.GetFeatureBodies(feature).Select(b => Ug11P2ReadSupport.RequiredJournalId(b, "composition output")).ToArray();
                outputs.Add(stepId, detail);
            }
            int updateErrors = state.Session.UpdateManager.DoUpdate(mark);
            evidence["update_error_count"] = updateErrors;
            if (updateErrors != 0) throw new InvalidOperationException("NX update returned errors");
            SimpleFeatureVerification.RefreshViews(part);
            foreach (var pair in drivingDimBindings)
                pair.Value["constraint_id"] = Ug11P2ReadSupport.RequiredJournalId(pair.Key, "driving radius");
            CompositionReadTolerances(part, out currentDistance, out currentAngle);
            evidence["modeling_tolerances"] = CompositionToleranceEvidence(currentDistance, currentAngle,
                plan.BeforeDistanceTolerance, plan.BeforeAngleTolerance);
            if (!CompositionSameTolerance(currentDistance, plan.BeforeDistanceTolerance) ||
                !CompositionSameTolerance(currentAngle, plan.BeforeAngleTolerance))
                throw new InvalidOperationException("part modeling tolerances changed during composition");
            var after = CanonicalUg11CompositionSnapshot(part, Capture(binding, state));
            CompositionPreserved(plan.Before, after, changedBodies);
            plan.After = after;
            plan.Outputs = outputs;
            evidence["outputs"] = outputs;
            evidence["readback_verified"] = true;
            evidence["preservation_verified"] = true;
            var result = FinishComposition(state.Session, mark, "APPLIED", binding.RevisionId, evidence, null, null);
            plan.Applied = result.State == "APPLIED";
            return result;
        }
        catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; }
        evidence["failed_step"] = stepId;
        evidence["operation_error"] = error;
        evidence["completed_before_rollback"] = outputs.Keys.ToArray();
        try
        {
            state.Session.UndoToMarkWithStatus(mark, "V3 composition rollback");
            int errors = state.Session.UpdateManager.DoUpdate(mark);
            SimpleFeatureVerification.RefreshViews(part);
            CompositionReadTolerances(part, out currentDistance, out currentAngle);
            evidence["rollback_modeling_tolerances"] = CompositionToleranceEvidence(currentDistance, currentAngle,
                plan.BeforeDistanceTolerance, plan.BeforeAngleTolerance);
            bool same = errors == 0 && CompositionSameTolerance(currentDistance, plan.BeforeDistanceTolerance) &&
                CompositionSameTolerance(currentAngle, plan.BeforeAngleTolerance) &&
                plan.Before.Matches(CanonicalUg11CompositionSnapshot(part, Capture(binding, state))) &&
                uf.Part.IsModified(part.Tag) == plan.Dirty &&
                part.HasUserAttribute(V3CompositionArtifact, NXObject.AttributeType.String, 0) == plan.Marked;
            evidence["rollback_readback_verified"] = same;
            if (same)
                return FinishComposition(state.Session, mark, "ROLLED_BACK", binding.RevisionId, evidence, "COMPOSITION_FAILED", error);
        }
        catch (Exception ex) { evidence["rollback_error"] = ex.GetType().Name + ": " + ex.Message; }
        evidence["undo_mark_id"] = mark.ToString();
        evidence["undo_mark_retained"] = true;
        return CompositionResult("UNKNOWN", binding.RevisionId, evidence, "ROLLBACK_UNVERIFIED", error);
    }

    private static M2ParameterExecutionResult FinishComposition(Session session, Session.UndoMarkId mark,
        string state, string revision, Dictionary<string, object> evidence, string code, string message)
    {
        try { session.DeleteUndoMark(mark, null); }
        catch (Exception ex)
        {
            evidence["undo_mark_id"] = mark.ToString();
            evidence["undo_mark_cleanup"] = "unknown";
            return CompositionResult("UNKNOWN", revision, evidence, "OPERATION_OUTCOME_UNKNOWN",
                "undo mark cleanup failed: " + ex.Message);
        }
        return CompositionResult(state, revision, evidence, code, message);
    }

    private static M2ParameterExecutionResult CompositionResult(string state, string revision,
        Dictionary<string, object> evidence, string code, string message)
    {
        return new M2ParameterExecutionResult { State = state, RevisionId = revision, Evidence = evidence,
            ErrorCode = code, ErrorMessage = message };
    }

    public M2PartVerificationResult VerifyComposition(M2ModelBinding binding, V3BlockBindingSnapshot prepared)
    {
        State state = Require(binding);
        string reason;
        if (!IsBindingCurrent(binding, out reason))
            throw new M2ModelException("INVALID_PLAN", "verified current composition required");
        UFSession uf = UFSession.GetUFSession();
        bool dirtyBefore;
        try { dirtyBefore = ConsumeOrCaptureDirtyBefore(state); }
        catch { throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "cannot read dirty state before composition verification"); }
        bool unknownAlreadyThrown = false;
        try
        {
            var plan = prepared == null ? null : prepared.AdapterState as V3CompositionPlan;
            if (plan == null || plan.Binding != state || !plan.Applied)
                throw new M2ModelException("INVALID_PLAN", "verified current composition required");
            Dictionary<string, Feature> features = CompositionFeatures(state.Part);
            bool idsMatch = plan.Steps.Where(step => (string)step["kind"] != "expression").All(step =>
            {
                string id = (string)step["id"];
                Feature feature;
                return features.TryGetValue(id, out feature) && Ug11P2ReadSupport.RequiredJournalId(feature, "composition feature") ==
                    (string)((Dictionary<string, object>)plan.Outputs[id])["feature_id"];
            });
            double distance, angle;
            CompositionReadTolerances(state.Part, out distance, out angle);
            bool tolerancesMatch = CompositionSameTolerance(distance, plan.BeforeDistanceTolerance) &&
                CompositionSameTolerance(angle, plan.BeforeAngleTolerance);
            bool same = idsMatch && tolerancesMatch &&
                plan.After.Matches(CanonicalUg11CompositionSnapshot(state.Part, Capture(binding, state)));
            var checks = new Dictionary<string, object>();
            foreach (string key in new[] { "bindings", "geometry", "history", "non_target_preservation" })
                checks.Add(key, new Dictionary<string, object> {
                    { "status", same ? "VERIFIED" : "MISMATCH" },
                    { "evidence", new Dictionary<string, object> {
                        { "matches_execute", same }, { "logical_feature_ids_verified", idsMatch },
                        { "modeling_tolerances", CompositionToleranceEvidence(distance, angle,
                            plan.BeforeDistanceTolerance, plan.BeforeAngleTolerance) }
                    } }
                });
            return new M2PartVerificationResult { Verified = same, RevisionId = binding.RevisionId, Checks = checks };
        }
        catch (Exception ex)
        {
            if (Ug11P2ReadSupport.IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN"))
                unknownAlreadyThrown = true;
            throw;
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool dirtyAfter;
                try { dirtyAfter = uf.Part.IsModified(state.Part.Tag); }
                catch { throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "cannot read dirty state after composition verification"); }
                if (dirtyAfter != dirtyBefore)
                    throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "verification unexpectedly modified part dirty state");
            }
        }
    }

    private static void CompositionReadTolerances(Part part, out double distance, out double angle)
    {
        V3CompositionSolids.ReadPartModelingTolerances(part, out distance, out angle);
    }

    private static bool CompositionSameTolerance(double actual, double expected)
    {
        return !Double.IsNaN(actual) && !Double.IsInfinity(actual) && Math.Abs(actual - expected) <= 1e-12;
    }

    private static Dictionary<string, object> CompositionToleranceEvidence(double distance, double angle,
        double expectedDistance, double expectedAngle)
    {
        return new Dictionary<string, object> {
            { "distance_mm", distance }, { "angle_degrees", angle },
            { "expected_distance_mm", expectedDistance },
            { "expected_angle_degrees", expectedAngle },
            { "verified", CompositionSameTolerance(distance, expectedDistance) &&
                CompositionSameTolerance(angle, expectedAngle) }
        };
    }

    private static Feature CompositionProfileSolid(Part part, Dictionary<string, object> step, string kind,
        Dictionary<string, object> detail,
        List<KeyValuePair<SketchDimensionalConstraint, Dictionary<string, object>>> drivingDimBindings,
        double distanceToleranceMm, double angleToleranceDeg)
    {
        var frame = CompositionFrame(CompositionMap(step["frame"]));
        var edges = CompositionList(step, "edges").Select(CompositionMap).ToArray();
        Vector3d normal = new Vector3d(frame.XAxis.Y * frame.YAxis.Z - frame.XAxis.Z * frame.YAxis.Y,
            frame.XAxis.Z * frame.YAxis.X - frame.XAxis.X * frame.YAxis.Z, frame.XAxis.X * frame.YAxis.Y - frame.XAxis.Y * frame.YAxis.X);
        var curves = new Curve[edges.Length];
        var specs = edges.Select(CompositionEdge).ToArray();
        var sketchEdges = Enumerable.Range(0, edges.Length).Where(i =>
            !(edges[i].ContainsKey("point_expressions") && edges[i]["point_expressions"] != null) &&
            !Object.Equals(edges[i].ContainsKey("method") ? edges[i]["method"] : null, "studio")).ToArray();
        var drivenSplines = new List<object>();
        var drivenCurves = new List<object>();
        if (sketchEdges.Length != 0)
        {
            Feature datum = M3NxFeatureFactory.CreateDatumPlane(part, frame.Origin, normal, frame.XAxis);
            Plane support = part.Planes.CreatePlane(PlaneTypes.MethodType.Coincident, PlaneTypes.AlternateType.One,
                frame.Origin, normal, null, false, false, new NXObject[] { ((DatumPlaneFeature)datum).DatumPlane });
            Sketch sketch = M3NxFeatureFactory.CreateSketchOnPlane(part, support, frame.Origin, normal, frame.XAxis);
            var dimensions = new List<object>();
            int dof;
            Sketch.Status status;
            try
            {
                var geometry = V3SketchConstraintBinding.Create(part, sketch, frame, sketchEdges.Select(i => specs[i]).ToArray());
                for (int j = 0; j < sketchEdges.Length; j++) curves[sketchEdges[j]] = geometry.Curves[j];
                foreach (int i in sketchEdges)
                {
                    if (!edges[i].ContainsKey("radius_expression") || edges[i]["radius_expression"] == null) continue;
                    Arc circle = (Arc)curves[i];
                    Expression expression = part.Expressions.ToArray().Single(e => e.Name == CompositionString(edges[i], "radius_expression"));
                    V3SketchConstraintBinding.CircleCenterAtOrigin(sketch, circle);
                    SketchDimensionalConstraint dimension = V3SketchConstraintBinding.DriveRadius(sketch, circle, expression,
                        new Point3d(circle.CenterPoint.X + circle.Radius * frame.XAxis.X, circle.CenterPoint.Y + circle.Radius * frame.XAxis.Y,
                            circle.CenterPoint.Z + circle.Radius * frame.XAxis.Z));
                    var dimRecord = new Dictionary<string, object> {
                        { "constraint_id", Ug11P2ReadSupport.RequiredJournalId(dimension, "driving radius") }, { "expression", expression.Name }
                    };
                    dimensions.Add(dimRecord);
                    drivingDimBindings.Add(new KeyValuePair<SketchDimensionalConstraint, Dictionary<string, object>>(dimension, dimRecord));
                }
                sketch.Update();
                status = sketch.GetStatus(out dof);
                if (status == Sketch.Status.OverConstrained || status == Sketch.Status.InconsistentlyConstrained ||
                    dimensions.Count != 0 && (status != Sketch.Status.WellConstrained || dof != 0))
                    throw new InvalidOperationException("NX sketch solver rejected constraints: " + status + " (" + dof + " DOF)");
            }
            finally { sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model); }
            detail["sketch_id"] = Ug11P2ReadSupport.RequiredJournalId(sketch, "composition sketch");
            detail["driving_dimensions"] = dimensions;
            detail["sketch_status"] = status.ToString();
            detail["sketch_dof"] = dof;
        }
        var points = new Dictionary<string, V3SketchConstraintBinding.DrivenPoint>(StringComparer.Ordinal);
        var expressions = part.Expressions.ToArray().ToDictionary(e => e.Name, StringComparer.Ordinal);
        for (int i = 0; i < edges.Length; i++)
        {
            if (curves[i] != null) continue;
            curves[i] = edges[i].ContainsKey("point_expressions") && edges[i]["point_expressions"] != null
                ? CompositionDrivenEdge(part, frame, specs[i], edges[i], expressions, points, drivenCurves)
                : CompositionStudioSpline(part, frame, specs[i], edges[i], drivenSplines);
            curves[i].SetUserAttribute(V3SpatialPersistentId, 0,
                CompositionString(step, "id") + "/edge/" + i.ToString(CultureInfo.InvariantCulture), Update.Option.Now);
        }
        detail["studio_splines"] = drivenSplines;
        detail["driven_curves"] = drivenCurves;
        Section section = V3SketchConstraintBinding.CreateSection(part, new V3SketchConstraintBinding.ProfileResult { Curves = curves },
            frame.Origin, distanceToleranceMm, distanceToleranceMm, angleToleranceDeg);
        double[] limits = CompositionExtent(step, kind);
        string startFormula = step.ContainsKey("start_formula") && step["start_formula"] != null ? (string)step["start_formula"] : null;
        string endFormula = step.ContainsKey("end_formula") && step["end_formula"] != null ? (string)step["end_formula"] : null;
        Feature feature;
        if (kind == "extrude")
            feature = V3CompositionSolids.CreateExtrude(part, section, CompositionDirection(step["direction"]),
                limits[0], limits[1], startFormula, endFormula, distanceToleranceMm, angleToleranceDeg);
        else
        {
            NXOpen.Point[] axisPoints = step.ContainsKey("axis_points_expressions") && step["axis_points_expressions"] != null
                ? CompositionList(step, "axis_points_expressions").Cast<List<object>>().Select(row =>
                    V3SketchConstraintBinding.CreateDrivenPoint(part,
                        row.Cast<string>().Select(name => expressions[name]).ToArray()).Point).ToArray()
                : new NXOpen.Point[2];
            feature = V3CompositionSolids.CreateRevolve(part, section, CompositionPoint(step["axis_point"]),
                CompositionDirection(step["axis_direction"]), limits[0], limits[1], startFormula, endFormula,
                axisPoints[0], axisPoints[1], distanceToleranceMm, angleToleranceDeg);
        }
        detail["native_limits"] = V3CompositionSolids.ReadLimits(part, feature);
        return feature;
    }

    private static Curve CompositionDrivenEdge(Part part, V3SketchConstraintBinding.Frame frame,
        V3SketchConstraintBinding.EdgeSpec spec, Dictionary<string, object> edge, Dictionary<string, Expression> expressions,
        Dictionary<string, V3SketchConstraintBinding.DrivenPoint> points, List<object> evidence)
    {
        bool line = spec.Kind == "line";
        var local = line ? new[] { spec.Start, spec.End } : new[] { spec.Start, spec.Mid, spec.End };
        var rows = CompositionList(edge, "point_expressions").Cast<List<object>>()
            .Select(row => row.Cast<string>().ToArray()).ToArray();
        var bound = new V3SketchConstraintBinding.DrivenPoint[rows.Length];
        Unit mm = part.UnitCollection.FindObject("MilliMeter");
        for (int i = 0; i < rows.Length; i++)
        {
            var p = local[i];
            var xyz = new[] { frame.Origin.X + p.X*frame.XAxis.X + p.Y*frame.YAxis.X,
                frame.Origin.Y + p.X*frame.XAxis.Y + p.Y*frame.YAxis.Y,
                frame.Origin.Z + p.X*frame.XAxis.Z + p.Y*frame.YAxis.Z };
            Expression[] source = rows[i].Select(name => expressions[name]).ToArray();
            for (int j = 0; j < 3; j++)
                if (source[j].Units == null || source[j].Units.Tag != mm.Tag || Math.Abs(source[j].Value - xyz[j]) > 1e-8)
                    throw CompositionInvalid("profile point expression disagrees with the expected " + spec.Kind + " point");
            string key = String.Join("|", rows[i]);
            if (!points.TryGetValue(key, out bound[i]))
            {
                bound[i] = V3SketchConstraintBinding.CreateDrivenPoint(part, source);
                points.Add(key, bound[i]);
            }
        }
        var result = line ? V3SketchConstraintBinding.CreateDrivenLine(part, bound[0], bound[1])
            : V3SketchConstraintBinding.CreateDrivenArc(part, bound[0], bound[1], bound[2]);
        var actual = V3SketchConstraintBinding.ReadDrivenCurve(result);
        if (!actual.FeatureAssociative || !actual.BuilderAssociative || actual.BuilderPoints.Length != rows.Length)
            throw new InvalidOperationException("native " + spec.Kind + " lacks its associative point definition");
        var directUsers = new bool[rows.Length][];
        for (int i = 0; i < rows.Length; i++)
        {
            if (actual.BuilderPoints[i] == null || actual.BuilderPoints[i].Tag != bound[i].Point.Tag ||
                !CompositionNearPoint(actual.PointCoordinates[i], new Point3d(
                    bound[i].Coordinates[0].Value, bound[i].Coordinates[1].Value, bound[i].Coordinates[2].Value)))
                throw new InvalidOperationException("native " + spec.Kind + " lost a selected expression point");
            directUsers[i] = Enumerable.Range(0, 3)
                .Select(j => actual.UsingFeatures[i,j].Any(f => f.Tag == result.Feature.Tag)).ToArray();
        }
        if (line && (!CompositionNearPoint(actual.LineStart, actual.PointCoordinates[0]) ||
            !CompositionNearPoint(actual.LineEnd, actual.PointCoordinates[1])))
            throw new InvalidOperationException("native line endpoints differ from their expression points");
        if (!line) CompositionVerifyArc((Arc)result.Curve, actual.PointCoordinates);
        result.Feature.SetUserAttribute(V3SharedCoordinateExpressions, 0, "1", Update.Option.Now);
        evidence.Add(new Dictionary<string, object> { { "feature_id", Ug11P2ReadSupport.RequiredJournalId(result.Feature, "driven curve") },
            { "point_expressions", rows }, { "direct_expression_users", directUsers } });
        return result.Curve;
    }

    private static bool CompositionNearPoint(Point3d value, Point3d expected)
    {
        return Math.Abs(value.X - expected.X) <= 1e-8 && Math.Abs(value.Y - expected.Y) <= 1e-8 &&
            Math.Abs(value.Z - expected.Z) <= 1e-8;
    }

    private static void CompositionVerifyArc(Arc arc, Point3d[] points)
    {
        Point3d center;
        Vector3d x, y;
        arc.GetOrientation(out center, out x, out y);
        Point3d start = Ug11P2ReadSupport.ConicPoint(center, x, y, arc.Radius, arc.Radius, 0.0, arc.StartAngle);
        Point3d end = Ug11P2ReadSupport.ConicPoint(center, x, y, arc.Radius, arc.Radius, 0.0, arc.EndAngle);
        Vector3d off = new Vector3d(points[1].X - center.X, points[1].Y - center.Y, points[1].Z - center.Z);
        double angle = Math.Atan2(off.X*y.X + off.Y*y.Y + off.Z*y.Z, off.X*x.X + off.Y*x.Y + off.Z*x.Z);
        double turn = 2 * Math.PI;
        double forward = (angle - arc.StartAngle) % turn;
        if (forward < 0) forward += turn;
        double sweep = (arc.EndAngle - arc.StartAngle) % turn;
        if (sweep < 0) sweep += turn;
        bool endpoints = CompositionNearPoint(start, points[0]) && CompositionNearPoint(end, points[2]) ||
                         CompositionNearPoint(start, points[2]) && CompositionNearPoint(end, points[0]);
        if (!endpoints || forward > sweep + 1e-10 || !CompositionNearPoint(points[1],
            Ug11P2ReadSupport.ConicPoint(center, x, y, arc.Radius, arc.Radius, 0.0, angle)))
            throw new InvalidOperationException("native arc does not follow the requested three-point branch");
    }

    private static Curve CompositionStudioSpline(Part part, V3SketchConstraintBinding.Frame frame,
        V3SketchConstraintBinding.EdgeSpec spec, Dictionary<string, object> edge, List<object> evidence)
    {
        if (spec.Kind != "spline" || spec.Order != 4 || spec.Weights.Any(w => w != 1.0) || spec.ActiveRange != null)
            throw CompositionInvalid("Studio Spline expects the clamped nonrational cubic FIN profile");
        Unit mm = part.UnitCollection.FindObject("MilliMeter");
        List<object> names = edge.ContainsKey("pole_expressions") && edge["pole_expressions"] != null ? CompositionList(edge, "pole_expressions") : null;
        if (names != null && names.Count != spec.Poles.Length) throw CompositionInvalid("pole expression count does not match basis");
        var coordinates = new Expression[spec.Poles.Length, 3];
        var existing = part.Expressions.ToArray().ToDictionary(e => e.Name, StringComparer.Ordinal);
        for (int i = 0; i < spec.Poles.Length; i++)
        {
            var p = spec.Poles[i];
            var xyz = new[] { frame.Origin.X + p.X*frame.XAxis.X + p.Y*frame.YAxis.X,
                frame.Origin.Y + p.X*frame.XAxis.Y + p.Y*frame.YAxis.Y,
                frame.Origin.Z + p.X*frame.XAxis.Z + p.Y*frame.YAxis.Z };
            var namesRow = names == null ? null : names[i] as List<object>;
            if (names != null && (namesRow == null || namesRow.Count != 3)) throw CompositionInvalid("expected XYZ pole expression names");
            for (int j = 0; j < 3; j++)
            {
                coordinates[i,j] = namesRow == null
                    ? part.Expressions.CreateSystemExpressionWithUnits(xyz[j].ToString("R", CultureInfo.InvariantCulture), mm)
                    : existing[(string)namesRow[j]];
                if (coordinates[i,j].Units == null || coordinates[i,j].Units.Tag != mm.Tag ||
                    Math.Abs(coordinates[i,j].Value - xyz[j]) > 1e-9)
                    throw CompositionInvalid("coordinate expression disagrees with the expected world pole");
            }
        }
        var driven = V3SketchConstraintBinding.CreateDrivenCubicSpline(part, coordinates, spec.Knots);
        var read = V3SketchConstraintBinding.ReadDrivenSpline(driven);
        if (!read.FeatureAssociative || !read.BuilderAssociative ||
            read.BuilderType != NXOpen.Features.StudioSplineBuilderEx.Types.ByPoles || read.BuilderDegree != 3 ||
            read.Order != 4 || read.Rational || read.Periodic ||
            read.Knots.Length != spec.Knots.Length || read.Poles.Length != spec.Poles.Length ||
            read.BuilderConstraintPoints == null || read.BuilderConstraintPoints.Length != driven.PolePoints.Length)
            throw new InvalidOperationException("native Studio Spline basis differs from the requested FIN spline");
        for (int i = 0; i < read.Knots.Length; i++)
            if (Math.Abs(read.Knots[i] - spec.Knots[i]) > 1e-12)
                throw new InvalidOperationException("native Studio Spline knot differs from FIN");
        var directUsers = new bool[read.Poles.Length][];
        for (int i = 0; i < read.Poles.Length; i++)
        {
            var p = read.Poles[i];
            var v = new[] { p.X, p.Y, p.Z };
            if (p.W != 1.0) throw new InvalidOperationException("native FIN weight differs");
            if (read.BuilderConstraintPoints[i] == null || read.BuilderConstraintPoints[i].Tag != driven.PolePoints[i].Tag)
                throw new InvalidOperationException("native Studio Spline lost an associative pole point");
            var expectedPoint = new Point3d(coordinates[i,0].Value, coordinates[i,1].Value, coordinates[i,2].Value);
            if (!CompositionNearPoint(read.PolePointCoordinates[i], expectedPoint))
                throw new InvalidOperationException("native Studio Spline pole point disagrees with expression coordinates");
            directUsers[i] = new bool[3];
            for (int j = 0; j < 3; j++)
            {
                if (Math.Abs(v[j] - coordinates[i,j].Value) > 1e-9)
                    throw new InvalidOperationException("native FIN pole coordinate differs");
                directUsers[i][j] = read.UsingFeatures[i,j].Any(f => f.Tag == driven.Feature.Tag);
            }
        }
        driven.Feature.SetUserAttribute(V3SharedCoordinateExpressions, 0, "1", Update.Option.Now);
        evidence.Add(new Dictionary<string, object> {
            { "feature_id", Ug11P2ReadSupport.RequiredJournalId(driven.Feature, "Studio Spline") },
            { "knots", read.Knots }, { "pole_count", read.Poles.Length }, { "named_coordinate_inputs", names != null },
            { "constraint_points_verified", true }, { "direct_expression_users", directUsers }
        });
        return driven.Curve;
    }

    private static Dictionary<string, Feature> CompositionFeatures(Part part)
    {
        var result = new Dictionary<string, Feature>(StringComparer.Ordinal);
        foreach (Feature feature in part.Features.GetFeatures())
        {
            if (!feature.HasUserAttribute(V3CompositionNode, NXObject.AttributeType.String, 0)) continue;
            result.Add(feature.GetStringUserAttribute(V3CompositionNode, 0), feature);
        }
        return result;
    }

    private static Body[] CompositionActiveBodies(Part part, Feature feature)
    {
        if (feature.HasUserAttribute(V3CompositionConsumed, NXObject.AttributeType.String, 0)) return new Body[0];
        HashSet<Tag> live = new HashSet<Tag>(part.Bodies.ToArray().Select(b => b.Tag));
        return SimpleFeatureVerification.GetFeatureBodies(feature).Where(b => b.IsSolidBody && live.Contains(b.Tag)).ToArray();
    }

    private sealed class CompositionSnapshot
    {
        internal string Semantic;
        internal Dictionary<string, double?> Volumes;
        internal Dictionary<string, object> Inventory;
        internal Dictionary<string, string> Sketches, Bodies;

        internal bool Matches(CompositionSnapshot other)
        {
            return Semantic == other.Semantic && Ug11InventoryRevision.VolumesEqual(Volumes, other.Volumes) &&
                Sketches.Count == other.Sketches.Count && Bodies.Count == other.Bodies.Count &&
                Sketches.All(other.Sketches.Contains) && Bodies.All(other.Bodies.Contains);
        }
    }

    private static CompositionSnapshot CanonicalUg11CompositionSnapshot(Part part, Dictionary<string, object> inventory)
    {
        // Capture already includes BuildSketches and the tagged BuildSpatialCurves records.
        var snapshot = new CompositionSnapshot { Inventory = inventory };
        snapshot.Semantic = Ug11InventoryRevision.SemanticProjection(inventory, out snapshot.Volumes);
        snapshot.Bodies = part.Bodies.ToArray().ToDictionary(
            body => Ug11P2ReadSupport.RequiredJournalId(body, "composition body"),
            body => M2Json.CanonicalText(Ug11P2ReadSupport.CaptureBodySessionSignature(part, body)), StringComparer.Ordinal);

        // NX may relabel geometry/constraint journal IDs when history is appended in the same session.
        object rawSketches;
        var sketchList = inventory.TryGetValue("sketches", out rawSketches) ? rawSketches as List<object> : null;
        var sketches = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        if (sketchList != null)
        {
            foreach (object entry in sketchList)
            {
                var srow = entry as Dictionary<string, object>;
                object rawJid;
                string jid = srow != null && srow.TryGetValue("journal_id", out rawJid) ? rawJid as string : null;
                if (!String.IsNullOrEmpty(jid))
                    sketches[jid] = srow;
            }
        }
        snapshot.Sketches = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Sketch sketch in part.Sketches.ToArray())
        {
            if (sketch == null) continue;
            string sketchJid = sketch.JournalIdentifier;
            Dictionary<string, object> matchedRow;
            if (String.IsNullOrEmpty(sketchJid) || !sketches.TryGetValue(sketchJid, out matchedRow))
                continue;
            var row = new Dictionary<string, object>(matchedRow, StringComparer.Ordinal);
            var tags = new Dictionary<string, string>(StringComparer.Ordinal);
            NXObject[] allGeometry = sketch.GetAllGeometry();
            if (allGeometry != null)
            {
                foreach (NXObject obj in allGeometry)
                {
                    if (obj != null && !String.IsNullOrEmpty(obj.JournalIdentifier))
                        tags[obj.JournalIdentifier] = obj.Tag.ToString();
                }
            }
            CollectSketchConstraintOperandTags(sketch, tags);
            var geometry = new Dictionary<string, object>(StringComparer.Ordinal);
            object rawGeometry;
            var geometryList = row.TryGetValue("geometry", out rawGeometry) ? rawGeometry as List<object> : null;
            if (geometryList != null)
            {
                foreach (object rawItem in geometryList)
                {
                    var item = rawItem as Dictionary<string, object>;
                    if (item == null) continue;
                    var copy = new Dictionary<string, object>(item, StringComparer.Ordinal);
                    object rawItemJid;
                    string itemJid = item.TryGetValue("journal_id", out rawItemJid) ? rawItemJid as string : null;
                    string geoKey;
                    if (!String.IsNullOrEmpty(itemJid) && tags.TryGetValue(itemJid, out geoKey))
                        copy.Remove("journal_id");
                    else
                        geoKey = "JID:" + (itemJid ?? String.Empty);
                    if (!geometry.ContainsKey(geoKey))
                        geometry.Add(geoKey, copy);
                    else
                        geometry[geoKey + "#" + geometry.Count.ToString(CultureInfo.InvariantCulture)] = copy;
                }
            }
            row["geometry"] = geometry;
            object rawConstraints;
            var constraintList = row.TryGetValue("constraints", out rawConstraints) ? rawConstraints as List<object> : null;
            row["constraints"] = constraintList == null
                ? new List<object>()
                : NormalizeSketchConstraintsByTag(constraintList, tags);
            object rawSupport;
            var supportAssoc = row.TryGetValue("support_association", out rawSupport) ? rawSupport as Dictionary<string, object> : null;
            if (supportAssoc != null)
            {
                var supportCopy = new Dictionary<string, object>(supportAssoc, StringComparer.Ordinal);
                supportCopy.Remove("plane_journal_id");
                row["support_association"] = supportCopy;
            }
            snapshot.Sketches[sketch.Tag.ToString()] = M2Json.CanonicalText(row);
        }
        return snapshot;
    }

    private static void CollectSketchConstraintOperandTags(Sketch sketch, Dictionary<string, string> tags)
    {
        foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
        {
            if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
            SketchConstraint[] list = sketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type);
            if (list == null) continue;
            foreach (SketchConstraint c in list)
            {
                var dim = c as SketchDimensionalConstraint;
                if (dim != null)
                {
                    Sketch.DimensionGeometry[] dimOps = dim.GetDimensionGeometry();
                    if (dimOps != null)
                        foreach (Sketch.DimensionGeometry op in dimOps)
                            if (op.Geometry != null && !String.IsNullOrEmpty(op.Geometry.JournalIdentifier))
                                tags[op.Geometry.JournalIdentifier] = op.Geometry.Tag.ToString();
                }
                else
                {
                    var geo = c as SketchGeometricConstraint;
                    if (geo != null)
                    {
                        Sketch.ConstraintGeometry[] geoOps = geo.GetGeometry();
                        if (geoOps != null)
                            foreach (Sketch.ConstraintGeometry op in geoOps)
                                if (op.Geometry != null && !String.IsNullOrEmpty(op.Geometry.JournalIdentifier))
                                    tags[op.Geometry.JournalIdentifier] = op.Geometry.Tag.ToString();
                    }
                }
            }
        }
    }

    private static List<object> NormalizeSketchConstraintsByTag(List<object> constraints, Dictionary<string, string> tags)
    {
        var normalized = new List<string>(constraints.Count);
        foreach (Dictionary<string, object> item in constraints)
        {
            var copy = new Dictionary<string, object>(item, StringComparer.Ordinal);
            copy.Remove("journal_id");
            copy.Remove("semantic_key");
            object rawRefs;
            var refs = copy.TryGetValue("geometry_refs", out rawRefs) ? rawRefs as List<object> : null;
            if (refs != null)
            {
                var mapped = new List<string>(refs.Count);
                foreach (object r in refs)
                {
                    string text = r as string ?? String.Empty;
                    int idx = text.LastIndexOf(':');
                    if (idx > 0)
                    {
                        string jid = text.Substring(0, idx);
                        string tag;
                        if (tags.TryGetValue(jid, out tag))
                            text = "TAG:" + tag + text.Substring(idx);
                    }
                    mapped.Add(text);
                }
                mapped.Sort(StringComparer.Ordinal);
                copy["geometry_refs"] = mapped.Cast<object>().ToList();
            }
            normalized.Add(M2Json.CanonicalText(copy));
        }
        normalized.Sort(StringComparer.Ordinal);
        return normalized.Cast<object>().ToList();
    }

    private static void CompositionPreserved(CompositionSnapshot prior, CompositionSnapshot current, HashSet<string> changedBodies)
    {
        foreach (var sk in prior.Sketches)
        {
            string actual;
            if (!current.Sketches.TryGetValue(sk.Key, out actual) || actual != sk.Value)
                throw new InvalidOperationException("prior sketch geometry changed for tag " + sk.Key);
        }
        foreach (var body in prior.Bodies)
            if (!changedBodies.Contains(body.Key) && !current.Bodies.Contains(body))
                throw new InvalidOperationException("non-target body changed: " + body.Key);
        var before = prior.Inventory;
        var after = current.Inventory;
        PreserveCompositionRecords((List<object>)before["features"], (List<object>)after["features"], "journal_id",
            new[] { "child_ids", "body_ids" }, null);
        PreserveCompositionRecords((List<object>)before["bodies"], (List<object>)after["bodies"], "journal_id",
            new[] { "volume_mm3" }, changedBodies);
        var preservedTags = ((List<object>)before["bodies"]).Cast<Dictionary<string, object>>()
            .Where(body => !changedBodies.Contains((string)body["journal_id"]))
            .Select(body => (string)body["tag"]).ToArray();
        if (!Ug11InventoryRevision.VolumesEqual(preservedTags.ToDictionary(tag => tag, tag => prior.Volumes[tag]),
            preservedTags.ToDictionary(tag => tag, tag => current.Volumes[tag])))
            throw new InvalidOperationException("non-target body volume changed");
        PreserveCompositionRecords((List<object>)before["expressions"], (List<object>)after["expressions"], "name",
            new[] { "using_features", "referencing_expressions" }, null);
    }

    private static void PreserveCompositionRecords(List<object> before, List<object> after, string key,
        string[] ignored, HashSet<string> excluded)
    {
        var current = after.Cast<Dictionary<string, object>>().ToDictionary(item => (string)item[key], StringComparer.Ordinal);
        foreach (Dictionary<string, object> item in before)
        {
            string id = (string)item[key];
            if (excluded != null && excluded.Contains(id)) continue;
            Dictionary<string, object> actual;
            if (!current.TryGetValue(id, out actual))
                throw new InvalidOperationException("non-target " + id + " is missing");
            foreach (var entry in item)
            {
                if (ignored != null && ignored.Contains(entry.Key)) continue;
                object observed;
                if (!actual.TryGetValue(entry.Key, out observed) ||
                    M2Json.CanonicalText(entry.Value) != M2Json.CanonicalText(observed))
                    throw new InvalidOperationException("non-target preservation failed for " + id + "." + entry.Key);
            }
        }
    }

    private static M2ModelException CompositionInvalid(string message)
    { return new M2ModelException("INVALID_COMPOSITION", message); }

    private static Dictionary<string, object> CompositionMap(object data)
    {
        var result = data as Dictionary<string, object>;
        if (result == null) throw CompositionInvalid("expected composition object");
        return result;
    }

    private static List<object> CompositionList(Dictionary<string, object> data, string key)
    {
        object value;
        var result = data.TryGetValue(key, out value) ? value as List<object> : null;
        if (result == null || result.Count == 0) throw CompositionInvalid(key + " must be a nonempty array");
        return result;
    }

    private static string CompositionString(Dictionary<string, object> data, string key)
    {
        object value;
        string result = data.TryGetValue(key, out value) ? value as string : null;
        if (String.IsNullOrWhiteSpace(result)) throw CompositionInvalid(key + " is required");
        return result;
    }

    private static string CompositionOptionalFeatureName(Dictionary<string, object> step)
    {
        object raw;
        if (!step.TryGetValue("feature_name", out raw) || raw == null) return null;
        string text = raw as string;
        if (text == null) throw CompositionInvalid("feature_name must be a string");
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c < 0x20 || c == '\\' || c == ':' || c == '*')
                throw CompositionInvalid("feature_name contains invalid NX name characters");
        }
        string normalized;
        try { normalized = text.Trim().Normalize(System.Text.NormalizationForm.FormC); }
        catch (ArgumentException) { throw CompositionInvalid("feature_name must contain valid Unicode text"); }
        if (normalized.Length == 0 || normalized.Length > 128)
            throw CompositionInvalid("feature_name must be a non-empty string of at most 128 characters");
        return normalized;
    }

    private static bool CompositionRetainTools(Dictionary<string, object> step)
    {
        object retain;
        if (!step.TryGetValue("retain_tools", out retain) || !(retain is bool))
            throw CompositionInvalid("retain_tools must be boolean");
        return (bool)retain;
    }

    private static Unit CompositionUnit(Part part, Dictionary<string, object> step)
    {
        string unit = step.ContainsKey("unit") && step["unit"] != null ? CompositionString(step, "unit") : "mm";
        if (unit == "mm") return part.UnitCollection.FindObject("MilliMeter");
        if (unit == "rad") return part.UnitCollection.FindObject("Radian");
        if (unit == "1") return null;
        throw CompositionInvalid("unsupported NX expression unit " + unit);
    }

    private static void CompositionPointReferences(Dictionary<string, object> data, string field, int count,
        HashSet<string> expressions)
    {
        List<object> rows = CompositionList(data, field);
        if (count == 0 || rows.Count != count || rows.Any(row =>
        {
            var names = row as List<object>;
            return names == null || names.Count != 3 || names.Any(value => !(value is string) || !expressions.Contains((string)value));
        }))
            throw CompositionInvalid(field + " requires three current coordinate expressions per point");
    }

    private static void CompositionFormula(Dictionary<string, object> data, string key, HashSet<string> expressions)
    {
        string formula = CompositionString(data, key);
        if (!Regex.IsMatch(formula, @"\A[A-Za-z0-9_().+*/^ -]{1,200}\z"))
            throw CompositionInvalid("composition formula contains unsupported syntax");
        var functions = new HashSet<string>(new[] { "sin", "cos", "tan", "sqrt" }, StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(formula, @"[A-Za-z_][A-Za-z0-9_]*"))
        {
            bool function = formula.Substring(match.Index + match.Length).TrimStart().StartsWith("(", StringComparison.Ordinal);
            if (IsCompositionExponentToken(formula, match, function)) continue;
            if (match.Index > 0 && formula[match.Index - 1] >= '0' && formula[match.Index - 1] <= '9')
                throw CompositionInvalid("unsupported composition formula operand " + match.Value);
            if (function ? !functions.Contains(match.Value) : !expressions.Contains(match.Value))
                throw CompositionInvalid("unsupported composition formula operand " + match.Value);
        }
    }

    private static bool IsCompositionExponentToken(string formula, Match match, bool isFunction)
    {
        if (isFunction || match.Index == 0) return false;
        char prev = formula[match.Index - 1];
        if (prev < '0' || prev > '9') return false;
        if (Regex.IsMatch(match.Value, @"\A[eE][0-9]+\z")) return true;
        if (match.Value != "e" && match.Value != "E") return false;
        int next = match.Index + match.Length;
        return next + 1 < formula.Length &&
            (formula[next] == '+' || formula[next] == '-') &&
            formula[next + 1] >= '0' && formula[next + 1] <= '9';
    }

    private static double CompositionNumber(object value)
    {
        if (!(value is double) && !(value is long) && !(value is int) && !(value is decimal))
            throw CompositionInvalid("expected a finite composition number");
        double result = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        if (Double.IsInfinity(result) || Double.IsNaN(result)) throw CompositionInvalid("non-finite composition number");
        return result;
    }

    private static double[] CompositionVector(object value, int size)
    {
        var list = value as List<object>;
        if (list == null || list.Count != size) throw CompositionInvalid("wrong composition vector length");
        return list.Select(CompositionNumber).ToArray();
    }

    private static Point3d CompositionPoint(object value)
    {
        double[] a = CompositionVector(value, 3);
        return new Point3d(a[0], a[1], a[2]);
    }

    private static Vector3d CompositionDirection(object value)
    {
        double[] a = CompositionVector(value, 3);
        return new Vector3d(a[0], a[1], a[2]);
    }

    private static V3SketchConstraintBinding.Point2 CompositionPoint2(object value)
    {
        double[] a = CompositionVector(value, 2);
        return new V3SketchConstraintBinding.Point2(a[0], a[1]);
    }

    private static V3SketchConstraintBinding.Frame CompositionFrame(Dictionary<string, object> data)
    {
        return new V3SketchConstraintBinding.Frame { Origin = CompositionPoint(data["origin"]),
            XAxis = CompositionDirection(data["x_axis"]), YAxis = CompositionDirection(data["y_axis"]) };
    }

    private static V3SketchConstraintBinding.EdgeSpec CompositionEdge(Dictionary<string, object> edge)
    {
        var result = new V3SketchConstraintBinding.EdgeSpec { Kind = CompositionString(edge, "kind") };
        switch (result.Kind)
        {
            case "line":
            case "arc":
                result.Start = CompositionPoint2(edge["start"]);
                result.End = CompositionPoint2(edge["end"]);
                if (result.Kind == "arc") result.Mid = CompositionPoint2(edge["mid"]);
                break;
            case "circle":
                result.Center = CompositionPoint2(edge["center"]);
                result.Radius = CompositionNumber(edge["radius"]);
                break;
            case "spline":
                result.Order = Convert.ToInt32(CompositionNumber(edge["order"]));
                result.Knots = CompositionList(edge, "knots").Select(CompositionNumber).ToArray();
                if (edge.ContainsKey("active_range") && edge["active_range"] != null) result.ActiveRange = CompositionVector(edge["active_range"], 2);
                double[][] poles = CompositionList(edge, "poles").Select(p => CompositionVector(p, 3)).ToArray();
                result.Poles = poles.Select(p => new V3SketchConstraintBinding.Point2(p[0], p[1])).ToArray();
                result.Weights = poles.Select(p => p[2]).ToArray();
                break;
            default:
                throw CompositionInvalid("unsupported profile edge " + result.Kind);
        }
        return result;
    }

    private static double[] CompositionExtent(Dictionary<string, object> step, string kind)
    {
        bool extrude = kind == "extrude";
        if (extrude) CompositionDirection(step["direction"]);
        else
        {
            CompositionPoint(step["axis_point"]);
            CompositionDirection(step["axis_direction"]);
        }
        double start = CompositionNumber(step[extrude ? "start" : "start_degrees"]);
        double end = CompositionNumber(step[extrude ? "end" : "end_degrees"]);
        if (start >= end || !extrude && end - start > 360) throw CompositionInvalid("invalid feature limits");
        return new[] { start, end };
    }
}
#endif
