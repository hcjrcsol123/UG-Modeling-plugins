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
using ReadSupport = Ug11P2ReadSupport;
using MirrorSupport = M2NxBridge.Ug11FeatureMirrorSupport;
using PatternSupport = M2NxBridge.Ug11FeaturePatternSupport;

namespace M2NxBridge
{
    internal sealed class Ug11MirrorInventory
    {
        internal List<Ug11BodyMeasure> Bodies;
        internal readonly Dictionary<string, Map> Details = new Dictionary<string, Map>(StringComparer.Ordinal);
        internal readonly Dictionary<string, string> Prints = new Dictionary<string, string>(StringComparer.Ordinal);
        internal Map Expressions, Chamfers, Blends, Booleans;
        internal SortedDictionary<string, Ug11TagIndependentMirrorDefinition> Mirrors;
        internal SortedDictionary<string, Ug11TagIndependentPatternDefinition> Patterns;
        internal Ug11HoleBaseline Holes;
        internal List<object> Associations;
        internal bool SelectorsValid;
    }

    internal sealed class Ug11MirrorState
    {
        internal M2ModelBinding Binding;
        internal M3FeatureMirrorRequest Request;
        internal ExpectedReflectedBox Expected;
        internal string SeedTag, DatumTag;
        internal readonly List<string> DatumChildren = new List<string>();
        internal HashSet<string> SeedExpressions;
        internal readonly HashSet<string> PriorOutputs = new HashSet<string>(StringComparer.Ordinal);
        internal Ug11MirrorInventory Before, After;
        internal Ug11FeatureMirrorDefinition Definition;
        internal Map Geometry, Failure;
        internal string RollbackRevision;
    }
}

// The UG11 adapter and its private Ug11FeaturePlan are in the global namespace.
public sealed partial class M2OpenModelAdapter : IM3FeatureMirrorOperationAdapter
{
    private const string MirrorKind = "create_feature_mirror";
    private const string MirrorUnknown = "M3_ANALYSIS_STATE_UNKNOWN";

    public M3PlanSnapshot PrepareFeatureMirror(M2ModelBinding binding, M3FeatureMirrorRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        return Ug11Preparation(binding, delegate
        {
            M3FeatureMirrorRequest input = MirrorSupport.NormalizeAndValidateRequest(request);
            input.FeatureName = request.FeatureName;
            Map captured;
            State state = Ug11PrepareState(binding, input.RevisionId, out captured);
            Part part = state.Part;
            UFSession uf = UFSession.GetUFSession();
            Ug11FeaturePlan plan = CreateBasePlan(binding, state, MirrorKind, captured);
            plan.ForcePostCommitVerificationFailureForTesting = false;
            Feature seed = ReadSupport.FindFeature(part, input.SeedFeatureId);
            DatumPlaneFeature datum = MirrorDatum(part, input);
            Body body;
            ExpectedReflectedBox box = MirrorSupport.ValidateSeedAndPlane(
                state.Session, uf, part, input, seed, datum, out body);
            plan.TargetBodyId = ReadSupport.RequiredJournalId(body, "mirror seed body");
            plan.TargetBodyTag = body.Tag.ToString();
            Ug11MirrorState mirror = plan.Mirror = new Ug11MirrorState
            {
                Binding = binding, Request = input, Expected = box, SeedTag = seed.Tag.ToString(),
                DatumTag = datum == null ? null : datum.Tag.ToString(),
                SeedExpressions = MirrorSupport.ExpressionTags(seed),
                Before = CaptureMirrorInventory(state)
            };
            if (datum != null)
                foreach (Feature child in datum.GetChildren()) mirror.DatumChildren.Add(child.Tag.ToString());
            foreach (var prior in mirror.Before.Mirrors.Values)
            {
                string id = (string)prior.ToMap()["body_id"];
                if (!mirror.PriorOutputs.Add(ReadSupport.FindBody(part, id).Tag.ToString()))
                    throw new M2ModelException("UNSUPPORTED_MIRROR_PRESERVATION", "Mirror outputs share a body.");
            }
            foreach (var priorPattern in mirror.Before.Patterns.Values)
            {
                foreach (string id in priorPattern.OutputBodyIds())
                    mirror.PriorOutputs.Add(ReadSupport.FindBody(part, id).Tag.ToString());
            }
            ExcludeMirrorSignatures(plan.BodySignaturesBefore, mirror);
            Ug11BodyMeasure measured = Ug11ExtrudeSupport.FindBodyMeasure(mirror.Before.Bodies, plan.TargetBodyId);
            if (!Ug11BoxEdgeSupport.BoxVolumeMatches(box.VolumeMm3, measured.VolumeMm3))
                throw new M2ModelException("UNSUPPORTED_MIRROR_GEOMETRY", "Seed volume differs from the box.");
            if (!mirror.Before.SelectorsValid)
                throw new M2ModelException("M4_SUPPORT_ASSOCIATION_FAILED", "Invalid M4 selector support.",
                    new Map { { "support_associations", mirror.Before.Associations } });
            if (!ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf)))
                throw new M2ModelException(MirrorUnknown, "Mirror preparation changed the work part inventory.");

            Map preview = new Map
            {
                { "seed_bounds_mm", box.SeedBoundsMm.Clone() }, { "reflected_bounds_mm", box.BoundsMm.Clone() },
                { "expected_volume_mm3", box.VolumeMm3 }, { "expected_body_count", mirror.Before.Bodies.Count + 1 },
                { "reflected_corners_mm", Array.ConvertAll(box.Corners, p => (double[])p.Clone()) },
                { "support_associations", mirror.Before.Associations }
            };
            // PreparedM3Plan adds the bridge-owned plan_id to this view.
            return new M3PlanSnapshot
            {
                Kind = MirrorKind, RevisionId = plan.RevisionId, BodyId = plan.TargetBodyId, AdapterState = plan,
                PublicView = new Map
                {
                    { "kind", MirrorKind }, { "operation_kind", MirrorKind }, { "revision_id", plan.RevisionId },
                    { "prepared_revision", plan.RevisionId }, { "seed_feature_id", input.SeedFeatureId },
                    { "seed_body_id", plan.TargetBodyId }, { "plane_mode", datum == null ? "numeric" : "datum" },
                    { "datum_plane_id", input.DatumPlaneId }, { "plane_origin_mm", box.OriginMm.Clone() },
                    { "plane_normal", box.Normal.Clone() }, { "seed_bounds_mm", box.SeedBoundsMm.Clone() },
                    { "expected_reflected_bounds_mm", box.BoundsMm.Clone() }, { "preview", preview }
                }
            };
        });
    }

    private static DatumPlaneFeature MirrorDatum(Part part, M3FeatureMirrorRequest input)
    {
        return input.DatumPlaneId == null ? null :
            ReadSupport.FindFeature(part, input.DatumPlaneId) as DatumPlaneFeature;
    }

    private static Ug11MirrorInventory CaptureMirrorInventory(State state)
    {
        Part part = state.Part;
        Ug11MirrorInventory inventory = new Ug11MirrorInventory();
        try
        {
            inventory.Booleans = Ug11BooleanSupport.CaptureExistingBooleanDefinitions(part, null, MirrorUnknown);
            inventory.Chamfers = Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(part, null, MirrorUnknown);
            inventory.Blends = Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(part, null, MirrorUnknown);
            inventory.Mirrors = Ug11FeatureMirrorFactory.CaptureTagIndependentMirrorDefinitions(
                state.Session, UFSession.GetUFSession(), part);
            inventory.Patterns = Ug11FeaturePatternFactory.CaptureTagIndependentPatternDefinitions(
                state.Session, UFSession.GetUFSession(), part);
            inventory.Holes = Ug11HoleSupport.CaptureHoleBaseline(
                state.Session, UFSession.GetUFSession(), part);
            inventory.Bodies = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(part);
            foreach (Ug11BodyMeasure body in inventory.Bodies)
            {
                Map detail = Ug11ExtrudeSupport.CaptureAuditedBodyGeometry(part, body.Body);
                inventory.Details.Add(body.TagText, detail);
                inventory.Prints.Add(body.TagText, F12BodyGeometrySnapshot.Canonical(detail));
            }
            inventory.Expressions = MirrorSupport.CaptureMirrorExpressions(part);
            Map assoc, frame;
            inventory.SelectorsValid = ValidateAllM4SelectorSketches(part, null, out inventory.Associations,
                out assoc, out frame);
            return inventory;
        }
        catch (Exception ex)
        {
            if (!(ex is M2ModelException) && MirrorUnknownError(ex))
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Mirror inventory cleanup failed", ex);
            throw;
        }
    }

    private static bool MirrorDefinitionsPreserved(Ug11MirrorInventory before, Ug11MirrorInventory now,
        string addedId, Map evidence)
    {
        bool chamfers = Ug11ChamferSupport.ChamferDefinitionsEqual(before.Chamfers, now.Chamfers, false);
        bool blends = Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(before.Blends, now.Blends, false);
        bool booleans = Ug11BooleanSupport.BooleanDefinitionsEqual(before.Booleans, now.Booleans);
        bool mirrors = MirrorSupport.PreExistingMirrorDefinitionsPreserved(before.Mirrors, now.Mirrors, addedId);
        bool patterns = PatternSupport.PatternDefinitionsEqual(before.Patterns, now.Patterns, false);
        string ignoredHoleReason;
        bool holes = Ug11HoleSupport.HoleBaselinesEqual(before.Holes, now.Holes, null, out ignoredHoleReason);
        evidence["chamfers_preserved"] = chamfers;
        evidence["edge_blends_preserved"] = blends;
        evidence["booleans_preserved"] = booleans;
        evidence["mirrors_preserved"] = mirrors;
        evidence["patterns_preserved"] = patterns;
        evidence["holes_preserved"] = holes;
        return chamfers && blends && booleans && mirrors && patterns && holes;
    }

    private static bool MirrorSelectorsPreserved(Ug11MirrorInventory before, Ug11MirrorInventory now)
    {
        return now.SelectorsValid && M2Json.CanonicalText(before.Associations) == M2Json.CanonicalText(now.Associations);
    }

    // Exclude only the newly created body when comparing against preparation.
    private static bool MirrorBodiesEqual(Ug11MirrorInventory expected, Ug11MirrorInventory now,
        HashSet<string> allowed, string excludeTag, out Map evidence)
    {
        var prints = new Dictionary<string, string>(now.Prints, StringComparer.Ordinal);
        var bodies = new List<Ug11BodyMeasure>(now.Bodies);
        bool count = true;
        if (excludeTag != null)
            count = prints.Remove(excludeTag) && bodies.RemoveAll(b => b.TagText == excludeTag) == 1;
        Map measurements, fingerprints;
        bool measured = Ug11BooleanSupport.BooleanBodyMeasuresEqual(expected.Bodies, bodies, null, false, out measurements);
        bool same = PatternSupport.PatternBodyPrintsCompare(expected.Prints, prints, expected.Details,
            now.Details, allowed, out fingerprints);
        evidence = new Map { { "measurements", measurements }, { "fingerprints", fingerprints },
            { "output_accounted_for", count } };
        return count && measured && same;
    }

    // Session signatures contain raw UV grids. MirrorBodyPrintsCompare validates those
    // surfaces from the detailed records, including the planar sampling tolerances.
    private static void ExcludeMirrorSignatures(Dictionary<string, string> signatures, Ug11MirrorState mirror)
    {
        foreach (string tag in mirror.PriorOutputs) signatures.Remove(tag);
    }

    private static bool MirrorBaselineMatches(State state, Ug11FeaturePlan plan, Map captured, Map evidence)
    {
        Ug11MirrorState mirror = plan.Mirror;
        Dictionary<string, double?> volumes;
        string canonical = Ug11InventoryRevision.SemanticProjection(captured, out volumes);
        Ug11MirrorInventory now = CaptureMirrorInventory(state);
        Map bodies;
        bool sameBodies = MirrorBodiesEqual(mirror.Before, now, mirror.PriorOutputs, null, out bodies);
        bool definitions = MirrorDefinitionsPreserved(mirror.Before, now, null, evidence);
        bool inventory = canonical == plan.CanonicalBefore && Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumes);
        bool expressions = M2Json.CanonicalText(mirror.Before.Expressions) == M2Json.CanonicalText(now.Expressions);
        bool selectors = MirrorSelectorsPreserved(mirror.Before, now);
        bool curves = plan.CurvesSignatureBefore == ReadSupport.CapturePartCurvesSignature(state.Part, null);
        var current = ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
        ExcludeMirrorSignatures(current, mirror);
        bool signatures = StringDictionariesEqual(plan.BodySignaturesBefore, current);
        evidence["canonical_restored"] = inventory;
        evidence["expressions_restored"] = expressions;
        evidence["support_associations_restored"] = selectors;
        evidence["curves_restored"] = curves;
        evidence["body_signatures_restored"] = signatures;
        evidence["bodies"] = bodies;
        return sameBodies && definitions && inventory && expressions && selectors && curves && signatures;
    }

    private static bool MirrorHistoryPreserved(Ug11FeaturePlan plan, List<object> features,
        Ug11FeatureMirrorDefinition definition)
    {
        var sketchParents = new HashSet<string>(StringComparer.Ordinal);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        List<object> seedParentIds = null;
        foreach (Map beforeRow in plan.FeaturesBefore)
        {
            string id = (string)beforeRow["journal_id"];
            string type = (string)beforeRow["feature_type"];
            types[id] = type;
            if (id == plan.Mirror.Request.SeedFeatureId && type == "EXTRUDE")
                seedParentIds = (List<object>)beforeRow["parent_ids"];
        }
        if (seedParentIds != null)
        {
            foreach (string parentId in seedParentIds)
            {
                string parentType;
                if (types.TryGetValue(parentId, out parentType) && parentType == "SKETCH")
                    sketchParents.Add(parentId);
            }
        }
        var prior = new List<object>();
        bool mirror = false, output = false;
        foreach (Map row in features)
        {
            string id = (string)row["journal_id"];
            if (id == definition.FeatureId) { mirror = true; continue; }
            if (id == definition.OutputFeatureId) { output = true; continue; }
            bool seedOrDatum = id == plan.Mirror.Request.SeedFeatureId || id == plan.Mirror.Request.DatumPlaneId;
            bool sketchParent = sketchParents.Contains(id);
            if (seedOrDatum || sketchParent)
            {
                var children = new List<object>((List<object>)row["child_ids"]);
                if (seedOrDatum && !children.Remove(definition.FeatureId)) return false;
                if (sketchParent && !children.Remove(definition.OutputFeatureId)) return false;
                Map original = new Map(row, StringComparer.Ordinal);
                original["child_ids"] = children;
                prior.Add(original);
            }
            else prior.Add(row);
        }
        return mirror && output && features.Count == plan.FeaturesBefore.Count + 2 &&
            M2Json.CanonicalText(prior) == M2Json.CanonicalText(plan.FeaturesBefore);
    }

    private static M3VerificationResult ReadFeatureMirrorResult(M2ModelBinding binding, State state,
        Ug11FeaturePlan plan, bool committing)
    {
        Ug11MirrorState mirror = plan.Mirror;
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        Ug11WriteScope.Validate(state.Session, part);
        MirrorFeature feature = ReadSupport.FindFeature(part, plan.FeatureId) as MirrorFeature;
        Ug11FeatureMirrorDefinition actual = Ug11FeatureMirrorFactory.Read(state.Session, uf, part, feature);
        Map definition = MirrorSupport.VerifyMirrorDefinition(mirror.Request, mirror.Expected,
            plan.FeatureId, actual, mirror.Definition);
        Feature seed = ReadSupport.FindFeature(part, mirror.Request.SeedFeatureId);
        DatumPlaneFeature datum = MirrorDatum(part, mirror.Request);
        Feature output = ReadSupport.FindFeature(part, actual.OutputFeatureId);
        Body outputBody = ReadSupport.FindBody(part, actual.OutputBodyId);
        Body[] seedBodies = ((BodyFeature)seed).GetBodies();
        bool identity = feature.Tag.Equals(plan.CreatedFeature.Tag) && seed.Tag.ToString() == mirror.SeedTag && actual.DatumFeatureTag == mirror.DatumTag &&
            seedBodies.Length == 1 && seedBodies[0].Tag.ToString() == plan.TargetBodyTag &&
            output.Tag.ToString() == actual.OutputFeatureTag && outputBody.Tag.ToString() == actual.OutputBodyTag;
        bool native = identity && (string)definition["status"] == "VERIFIED";

        Map captured = Capture(binding, state);
        Dictionary<string, double?> volumes;
        string canonical = Ug11InventoryRevision.SemanticProjection(captured, out volumes);
        Ug11MirrorInventory now = CaptureMirrorInventory(state);
        Ug11BodyMeasure source = Ug11ExtrudeSupport.FindBodyMeasure(now.Bodies, plan.TargetBodyId);
        Ug11BodyMeasure result = Ug11ExtrudeSupport.FindBodyMeasure(now.Bodies, actual.OutputBodyId);
        Map geometry = MirrorSupport.BuildMirrorBodyEffect(uf, actual, mirror.Expected, source, result, now.Details);
        bool shape = (bool)geometry["matches"];
        Map support = MirrorSupport.VerifyMirrorSupportAssociations(actual, seed, datum, mirror.DatumChildren,
            MirrorSelectorsPreserved(mirror.Before, now), now.Associations);
        bool associated = (string)support["status"] == "VERIFIED";

        Map expressions, priorBodies;
        bool shared = MirrorSupport.MirrorExpressionsPreserved(mirror.Before.Expressions, now.Expressions,
            mirror.SeedExpressions, seed, output, out expressions);
        bool prior = MirrorBodiesEqual(mirror.Before, now, mirror.PriorOutputs, actual.OutputBodyTag, out priorBodies);
        bool added = !mirror.Before.Prints.ContainsKey(actual.OutputBodyTag) &&
            now.Bodies.Count == mirror.Before.Bodies.Count + 1;
        bool history = MirrorHistoryPreserved(plan, (List<object>)captured["features"], actual);
        bool sketches = Ug11InventoryRevision.SketchesEqualIgnoringTransientPlaneIds(plan.SketchesBefore, captured["sketches"]);
        string curves = ReadSupport.CapturePartCurvesSignature(part, null);
        var signatures = ReadSupport.CaptureAllBodySignaturesByTag(part);
        ExcludeMirrorSignatures(signatures, mirror);
        signatures.Remove(actual.OutputBodyTag);
        bool unchanged = StringDictionariesEqual(plan.BodySignaturesBefore, signatures);
        Map preservation = new Map
        {
            { "expression_sharing", expressions }, { "prior_body_fingerprints", priorBodies },
            { "body_count_matches", added }, { "prior_body_signatures", unchanged },
            { "sketches_preserved", sketches }, { "curve_inventory", curves == plan.CurvesSignatureBefore },
            { "feature_history_preserved", history }
        };
        bool definitions = MirrorDefinitionsPreserved(mirror.Before, now, plan.FeatureId, preservation);
        bool preserved = shared && prior && unchanged && history && sketches &&
            curves == plan.CurvesSignatureBefore && definitions;
        bool effect = shape && added && prior && identity;

        Map bodies = priorBodies;
        bool bodiesOk = effect;
        var differences = new List<object>();
        bool geometryOk = shape;
        bool sameExpressions = shared;
        if (committing)
        {
            mirror.Definition = actual;
            mirror.After = now;
            mirror.Geometry = geometry;
            plan.CanonicalAfter = canonical;
            plan.VolumesAfter = volumes;
            plan.CreatedBodyId = actual.OutputBodyId;
            plan.CreatedBodyTag = actual.OutputBodyTag;
            history &= binding.RevisionId != plan.RevisionId;
        }
        else
        {
            var eligible = new HashSet<string>(mirror.PriorOutputs, StringComparer.Ordinal) { plan.CreatedBodyTag };
            bodiesOk = MirrorBodiesEqual(mirror.After, now, eligible, null, out bodies) && effect;
            geometryOk = MirrorSupport.MirrorGeometryCompare(mirror.Geometry, geometry, "", differences) && shape;
            sameExpressions = M2Json.CanonicalText(mirror.After.Expressions) == M2Json.CanonicalText(now.Expressions);
            history &= canonical == plan.CanonicalAfter && Ug11InventoryRevision.VolumesEqual(plan.VolumesAfter, volumes)
                && unchanged && binding.RevisionId == plan.AppliedRevision;
        }
        Map checks = new Map
        {
            { "mirror_definition", MakeCheck(native, definition) },
            { "mirror_geometry", MakeCheck(shape, geometry) },
            { "model_preservation", MakeCheck(preserved, preservation) },
            { "body_effect", MakeCheck(effect, new Map { { "matches", effect }, { "body_id", actual.OutputBodyId } }) },
            { "geometry", MakeCheck(geometryOk && sameExpressions, new Map {
                { "matches_execute", geometryOk }, { "expression_state_matches_execute", sameExpressions },
                { "area_and_differences", differences } }) },
            { "bodies", MakeCheck(bodiesOk, bodies) },
            { "history", MakeCheck(history, new Map { { "feature_id", plan.FeatureId },
                { "output_feature_id", actual.OutputFeatureId }, { "matches_execute", history } }) },
            { "support_associations", support }
        };
        bool verified = native && shape && preserved && effect && geometryOk && sameExpressions &&
            bodiesOk && history && associated;
        return new M3VerificationResult
        {
            Verified = verified, RevisionId = binding.RevisionId, Checks = checks,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Mirror definition, geometry, history or support differs.",
            Result = new Map
            {
                { "kind", MirrorKind }, { "feature_id", plan.FeatureId }, { "output_feature_id", actual.OutputFeatureId },
                { "body_id", actual.OutputBodyId }, { "body_ids", new string[] { actual.OutputBodyId } },
                { "seed_feature_id", actual.SeedFeatureId }, { "native_definition", actual.ToMap() },
                { "geometry", geometry }, { "model_preservation", checks["model_preservation"] },
                { "support_associations", now.Associations }, { "revision_id", binding.RevisionId }
            }
        };
    }

    private static bool MirrorUnknownError(Exception ex)
    {
        return ex is Ug11FeatureMirrorBuilderCleanupException ||
            ex is Ug11FeaturePatternBuilderCleanupException ||
            ex is Ug11HoleBuilderCleanupException ||
            IsAnalysisStateUnknownException(ex);
    }

    private static T MirrorRead<T>(State state, Func<T> read)
    {
        bool before;
        try { before = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex) { throw Ug11ExtrudeSupport.AnalysisStateUnknown("Cannot read mirror dirty state", ex); }
        bool unknownAlreadyThrown = false;
        try { return read(); }
        catch (Exception ex)
        {
            unknownAlreadyThrown = MirrorUnknownError(ex);
            if (unknownAlreadyThrown && !(ex is M2ModelException))
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Mirror read cleanup failed", ex);
            throw;
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool after;
                try { after = UFSession.GetUFSession().Part.IsModified(state.Part.Tag); }
                catch (Exception ex) { throw Ug11ExtrudeSupport.AnalysisStateUnknown("Cannot confirm mirror dirty state", ex); }
                if (before != after)
                    throw new M2ModelException(MirrorUnknown, "Mirror read changed the work part dirty state.");
            }
        }
    }

    private M3VerificationResult VerifyFeatureMirrorPlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        try
        {
            if (plan == null || plan.Kind != MirrorKind || plan.Mirror == null || !plan.Applied ||
                plan.ExecutionResult == null || plan.ExecutionResult.State != "APPLIED")
                throw new M2ModelException("INVALID_PLAN", "Fresh verification requires an applied mirror.");
            State state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Mirror.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Mirror binding changed.");
            return MirrorRead(state, delegate
            {
                if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "End the active sketch.");
                return ReadFeatureMirrorResult(binding, state, plan, false);
            });
        }
        catch (Exception ex)
        {
            if (MirrorUnknownError(ex)) throw;
            M2ModelException model = ex as M2ModelException;
            Map checks = new Map();
            foreach (string key in new string[] { "mirror_definition", "mirror_geometry", "model_preservation",
                "body_effect", "geometry", "bodies", "history", "support_associations" })
                checks.Add(key, MakeCheck(false, null));
            return new M3VerificationResult
            {
                RevisionId = binding == null ? null : binding.RevisionId, Checks = checks,
                ErrorCode = model == null ? "PART_VERIFICATION_FAILED" : model.Code, ErrorMessage = ex.Message
            };
        }
    }

    private M3ExecutionResult ExecuteFeatureMirrorPlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        State state;
        UFSession uf = UFSession.GetUFSession();
        try
        {
            if (plan == null || plan.Kind != MirrorKind || plan.Mirror == null)
                throw new M2ModelException("INVALID_PLAN", "Mirror plan is unavailable.");
            state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Mirror.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Mirror binding changed.");
            MirrorRead(state, delegate
            {
                if (plan.Applied || plan.AnalysisStateUnknown || binding.RevisionId != plan.RevisionId)
                    throw new M2ModelException("STALE_PLAN", "Mirror plan is no longer current.");
                Map current;
                Ug11PrepareState(binding, plan.RevisionId, out current);
                Map evidence = new Map();
                if (uf.Part.IsModified(state.Part.Tag) != plan.DirtyBefore ||
                    !MirrorBaselineMatches(state, plan, current, evidence) ||
                    !ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(state.Part, uf)))
                    throw new M2ModelException("STALE_PLAN", "Mirror inventory or support changed.", evidence);

                Ug11MirrorState mirror = plan.Mirror;
                Feature seed = ReadSupport.FindFeature(state.Part, mirror.Request.SeedFeatureId);
                DatumPlaneFeature datum = MirrorDatum(state.Part, mirror.Request);
                Body body;
                ExpectedReflectedBox box = MirrorSupport.ValidateSeedAndPlane(state.Session, uf, state.Part,
                    mirror.Request, seed, datum, out body);
                if (seed.Tag.ToString() != mirror.SeedTag || body.Tag.ToString() != plan.TargetBodyTag ||
                    (datum == null ? null : datum.Tag.ToString()) != mirror.DatumTag ||
                    M2Json.CanonicalText(box.Corners) != M2Json.CanonicalText(mirror.Expected.Corners))
                    throw new M2ModelException("STALE_PLAN", "Mirror seed or plane changed.");
                return true;
            });
        }
        catch (Exception ex)
        {
            M2ModelException model = ex as M2ModelException;
            bool unknown = MirrorUnknownError(ex);
            string code = model == null ? "MODEL_READ_FAILED" : model.Code;
            return new M3ExecutionResult
            {
                State = unknown ? "UNKNOWN" : "UNCHANGED", RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = unknown ? MirrorUnknown : code == "STALE_REVISION" ? "STALE_PLAN" : code,
                ErrorMessage = ex.Message, Result = model == null ? null : model.Diagnostics
            };
        }

        Ug11MirrorState retained = plan.Mirror;
        M3ExecutionResult outcome = Ug11WriteTransaction.Execute(state.Session, plan.RevisionId,
            delegate
            {
                return state.Session.ActiveSketch == null && binding.RevisionId == plan.RevisionId &&
                    uf.Part.IsModified(state.Part.Tag) == plan.DirtyBefore &&
                    ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(state.Part, uf));
            },
            delegate
            {
                Session.UndoMarkId mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible,
                    "UG11 F19 native mirror step update");
                Exception original = null;
                try
                {
                    M3FeatureMirrorRequest input = retained.Request;
                    Ug11FeatureMirrorCreateResult created = Ug11FeatureMirrorFactory.Create(state.Session, uf,
                        state.Part, ReadSupport.FindFeature(state.Part, input.SeedFeatureId), MirrorDatum(state.Part, input),
                        input.PlaneOriginMm, input.PlaneNormal);
                    NxFeatureNameHelper.Apply(created.MirrorFeature, input.FeatureName);
                    plan.FeatureId = created.Definition.FeatureId;
                    plan.CreatedFeature = created.MirrorFeature;
                    int errors = state.Session.UpdateManager.DoUpdate(mark);
                    if (errors != 0)
                    {
                        retained.Failure = new Map { { "update_error_count", errors } };
                        throw new M2ModelException("M3_UPDATE_FAILED", "Mirror update failed.");
                    }
                    M3VerificationResult committed = ReadFeatureMirrorResult(binding, state, plan, true);
                    retained.Failure = committed.Checks;
                    if (!committed.Verified)
                        throw new M2ModelException("F19_POSTCONDITION_FAILED", committed.ErrorMessage);
                    if (plan.ForcePostCommitVerificationFailureForTesting)
                        throw new M2ModelException("F19_FORCED_POST_COMMIT_FAILURE", "Test failure after mirror verification.");
                    plan.AppliedRevision = committed.RevisionId;
                    committed.Result["update_error_count"] = errors;
                    return committed.Result;
                }
                catch (Exception ex)
                {
                    original = ex;
                    plan.AnalysisStateUnknown = MirrorUnknownError(ex);
                    throw;
                }
                finally
                {
                    try { state.Session.DeleteUndoMark(mark, null); }
                    catch (Exception ex)
                    {
                        plan.AnalysisStateUnknown = true;
                        if (retained.Failure == null) retained.Failure = new Map();
                        retained.Failure["cleanup_stage"] = "DeleteUndoMark(stepMark)";
                        retained.Failure["cleanup_exception_type"] = ex.GetType().Name;
                        if (original != null) retained.Failure["original_exception_type"] = original.GetType().Name;
                        if (original is M2ModelException) retained.Failure["original_error_code"] = ((M2ModelException)original).Code;
                        throw Ug11ExtrudeSupport.AnalysisStateUnknown("Mirror step undo mark cleanup failed", ex);
                    }
                }
            },
            delegate
            {
                try
                {
                    if (state.Session.ActiveSketch != null) return false;
                    M3VerificationResult fresh = MirrorRead(state, delegate
                    {
                        return ReadFeatureMirrorResult(binding, state, plan, false);
                    });
                    if (!fresh.Verified) retained.Failure = new Map { { "immediate_verification_checks", fresh.Checks } };
                    return fresh.Verified;
                }
                catch (Exception ex)
                {
                    plan.AnalysisStateUnknown = MirrorUnknownError(ex);
                    throw;
                }
            },
            delegate { return VerifyFeatureMirrorRollbackRestored(binding, state, plan); },
            delegate { return retained.RollbackRevision ?? plan.AppliedRevision; });

        if (outcome.State == "APPLIED")
        {
            retained.Failure = null;
            plan.Applied = true;
            plan.ExecutionResult = outcome;
            return outcome;
        }
        if (outcome.State == "UNCHANGED") return outcome;
        Map failure = outcome.Result ?? new Map();
        outcome.Result = failure;
        if (plan.RollbackFailureEvidence == null && failure.ContainsKey("recovery_error"))
            plan.RollbackFailureEvidence = new Map { { "executed", false }, { "verified", false },
                { "failed_check", "undo_to_mark" }, { "recovery_error", failure["recovery_error"] } };
        Map diagnostics = retained.Failure ?? new Map();
        if (plan.RollbackFailureEvidence != null)
        {
            diagnostics["rollback_verification"] = plan.RollbackFailureEvidence;
            failure["rollback_diagnostics"] = plan.RollbackFailureEvidence;
        }
        failure["operation_diagnostics"] = diagnostics;
        foreach (string key in new string[] { "model_error_code", "nx_error_code", "exception_type" })
            if (failure.ContainsKey(key)) { failure["operation_exception_code"] = failure[key]; break; }
        if (plan.AnalysisStateUnknown)
        {
            outcome.State = "UNKNOWN";
            outcome.ErrorCode = MirrorUnknown;
        }
        else if (outcome.State == "ROLLED_BACK")
        {
            try
            {
                failure["rollback_revision_advance"] = AdvanceVerifiedUg11MirrorRollbackRevision(binding, state, plan);
                outcome.RevisionId = binding.RevisionId;
                outcome.ErrorCode = "M3_OPERATION_ROLLED_BACK";
            }
            catch (Exception ex)
            {
                failure["rollback_revision_advance_error"] = ex.GetType().Name;
                outcome.State = "UNKNOWN";
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
                outcome.ErrorMessage = "Mirror rollback revision could not be advanced.";
            }
        }
        else if (outcome.ErrorCode == "OPERATION_OUTCOME_UNKNOWN")
            outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
        if (outcome.State == "UNKNOWN") plan.AnalysisStateUnknown = true;
        return outcome;
    }

    private static bool VerifyFeatureMirrorRollbackRestored(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        plan.AppliedRevision = null;
        Map evidence = plan.RollbackFailureEvidence = new Map { { "executed", true }, { "verified", false } };
        try
        {
            if (plan.AnalysisStateUnknown)
            {
                evidence["failed_check"] = "analysis_state_unknown";
                return false;
            }
            UFSession uf = UFSession.GetUFSession();
            Part part = state.Part;
            bool dirty = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
            bool tags = ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf));
            evidence["dirty_restored"] = dirty;
            evidence["tags_restored"] = tags;
            if (!dirty || !tags || state.Session.ActiveSketch != null)
            {
                evidence["failed_check"] = !dirty ? "dirty_restored" : !tags ? "tags_restored" : "active_sketch_inactive";
                return false;
            }
            Map current = Capture(binding, state);
            bool baseline = MirrorBaselineMatches(state, plan, current, evidence);
            bool clean = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
            bool sameTags = ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf));
            bool synced = state.Canonical == binding.CanonicalSnapshot &&
                state.Revision.ToString(CultureInfo.InvariantCulture) == binding.RevisionId;
            evidence["dirty_restored_post_read"] = clean;
            evidence["tags_restored_post_read"] = sameTags;
            evidence["binding_synchronized"] = synced;
            if (!baseline || !clean || !sameTags || !synced)
            {
                evidence["failed_check"] = !baseline ? "mirror_inventory" : !clean ? "dirty_restored_post_read" :
                    !sameTags ? "tags_restored_post_read" : "binding_synchronized";
                return false;
            }
            plan.Mirror.RollbackRevision = binding.RevisionId;
            evidence["verified"] = true;
            return true;
        }
        catch (Exception ex)
        {
            plan.AnalysisStateUnknown = MirrorUnknownError(ex);
            evidence["failed_check"] = "exception";
            evidence["exception_type"] = ex.GetType().Name;
            M2ModelException model = ex as M2ModelException;
            if (model != null)
            {
                evidence["model_error_code"] = model.Code;
                evidence["model_diagnostics"] = model.Diagnostics;
            }
            return false;
        }
    }

    private static Map AdvanceVerifiedUg11MirrorRollbackRevision(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        int prepared = Int32.Parse(plan.RevisionId, NumberStyles.None, CultureInfo.InvariantCulture);
        int before = state.Revision;
        if (before <= prepared) state.Revision = checked(prepared + 1);
        binding.RevisionId = state.Revision.ToString(CultureInfo.InvariantCulture);
        return new Map
        {
            { "prepared_revision_id", plan.RevisionId }, { "revision_counter_before_advance", before },
            { "binding_revision_before_advance", plan.Mirror.RollbackRevision },
            { "revision_id_after_rollback", binding.RevisionId },
            { "revision_advanced_past_prepared", state.Revision > prepared }, { "snapshot_state_synchronized", true }
        };
    }
}
#endif
