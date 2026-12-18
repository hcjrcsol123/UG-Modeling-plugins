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
using PatternSupport = M2NxBridge.Ug11FeaturePatternSupport;
using MirrorSupport = M2NxBridge.Ug11FeatureMirrorSupport;

namespace M2NxBridge
{
    internal sealed class Ug11PatternInventory
    {
        internal List<Ug11BodyMeasure> Bodies;
        internal readonly Dictionary<string, Map> Details = new Dictionary<string, Map>(StringComparer.Ordinal);
        internal readonly Dictionary<string, string> Prints = new Dictionary<string, string>(StringComparer.Ordinal);
        internal Map Expressions, Booleans, Chamfers, Blends;
        internal SortedDictionary<string, Ug11TagIndependentMirrorDefinition> Mirrors;
        internal SortedDictionary<string, Ug11TagIndependentPatternDefinition> Patterns;
        internal Ug11HoleBaseline Holes;
        internal readonly Dictionary<string, double[]> Points = new Dictionary<string, double[]>(StringComparer.Ordinal);
        internal readonly Dictionary<Tag, string> PointJids = new Dictionary<Tag, string>();
        internal readonly HashSet<string> DirectionTags = new HashSet<string>(StringComparer.Ordinal);
        internal readonly HashSet<string> AxisTags = new HashSet<string>(StringComparer.Ordinal);
        internal List<object> Associations;
        internal bool SelectorsValid;
    }

    internal sealed class Ug11PatternState
    {
        internal M2ModelBinding Binding;
        internal M3FeaturePatternRequest Request;
        internal Ug11ExpectedPattern Expected;
        internal string SeedTag;
        internal readonly HashSet<string> PriorOutputs = new HashSet<string>(StringComparer.Ordinal);
        internal Ug11PatternInventory Before, After;
        internal Ug11FeaturePatternDefinition Definition;
        internal Map Geometry, Failure;
        internal string RollbackRevision;
    }
}

public sealed partial class M2OpenModelAdapter : IM3FeaturePatternOperationAdapter
{
    private const string PatternKind = "create_feature_pattern";
    private const string PatternUnknown = "M3_ANALYSIS_STATE_UNKNOWN";

    public M3PlanSnapshot PrepareFeaturePattern(M2ModelBinding binding, M3FeaturePatternRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        return Ug11Preparation(binding, delegate
        {
            M3FeaturePatternRequest input = PatternSupport.NormalizeAndValidateRequest(request);
            input.FeatureName = request.FeatureName;
            Map captured;
            State state = Ug11PrepareState(binding, input.RevisionId, out captured);
            Part part = state.Part;
            UFSession uf = UFSession.GetUFSession();
            Ug11FeaturePlan plan = CreateBasePlan(binding, state, PatternKind, captured);
            plan.ForcePostCommitVerificationFailureForTesting = false;

            Feature seed = ReadSupport.FindFeature(part, input.SeedFeatureId);
            Body seedBody;
            Ug11ExpectedPattern expected = PatternSupport.ValidateSeedAndPattern(
                state.Session, uf, part, input, seed, out seedBody);
            plan.TargetBodyId = ReadSupport.RequiredJournalId(seedBody, "pattern seed body");
            plan.TargetBodyTag = seedBody.Tag.ToString();

            Ug11PatternState pattern = plan.Pattern = new Ug11PatternState
            {
                Binding = binding,
                Request = input,
                Expected = expected,
                SeedTag = seed.Tag.ToString(),
                Before = CapturePatternInventory(state)
            };
            foreach (var priorMirror in pattern.Before.Mirrors.Values)
            {
                string id = (string)priorMirror.ToMap()["body_id"];
                pattern.PriorOutputs.Add(ReadSupport.FindBody(part, id).Tag.ToString());
            }
            foreach (var priorPattern in pattern.Before.Patterns.Values)
            {
                foreach (string id in priorPattern.OutputBodyIds())
                    pattern.PriorOutputs.Add(ReadSupport.FindBody(part, id).Tag.ToString());
            }
            ExcludePatternSignatures(plan.BodySignaturesBefore, pattern);

            Ug11BodyMeasure measured = Ug11ExtrudeSupport.FindBodyMeasure(pattern.Before.Bodies, plan.TargetBodyId);
            if (!Ug11BoxEdgeSupport.BoxVolumeMatches(expected.VolumeMm3, measured.VolumeMm3))
                throw new M2ModelException("UNSUPPORTED_PATTERN_GEOMETRY", "Seed volume differs from the box.");
            if (!pattern.Before.SelectorsValid)
                throw new M2ModelException("M4_SUPPORT_ASSOCIATION_FAILED", "Invalid M4 selector support.",
                    new Map { { "support_associations", pattern.Before.Associations } });
            if (!ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf)))
                throw new M2ModelException(PatternUnknown, "Pattern preparation changed the work part inventory.");

            var expectedInstanceBounds = new List<object>();
            for (int i = 1; i < expected.InstanceBoundsMm.Count; i++)
                expectedInstanceBounds.Add(expected.InstanceBoundsMm[i].Clone());
            int createdCount = expected.InstanceBoundsMm.Count - 1;

            Map preview = new Map(StringComparer.Ordinal)
            {
                { "seed_bounds_mm", expected.SeedBoundsMm.Clone() },
                { "expected_instance_count", createdCount },
                { "expected_total_bodies", pattern.Before.Bodies.Count + createdCount },
                { "expected_instance_bounds_mm", expectedInstanceBounds },
                { "support_associations", pattern.Before.Associations }
            };
            return new M3PlanSnapshot
            {
                Kind = PatternKind,
                RevisionId = plan.RevisionId,
                BodyId = plan.TargetBodyId,
                AdapterState = plan,
                PublicView = new Map(StringComparer.Ordinal)
                {
                    { "kind", PatternKind },
                    { "operation_kind", PatternKind },
                    { "revision_id", plan.RevisionId },
                    { "prepared_revision", plan.RevisionId },
                    { "seed_feature_id", input.SeedFeatureId },
                    { "seed_body_id", plan.TargetBodyId },
                    { "mode", input.Mode },
                    { "count1", input.Count1 },
                    { "count2", input.Mode == "rectangular" ? (object)input.Count2 : null },
                    { "pitch1_mm", input.Mode == "circular" ? null : (object)input.Pitch1Mm },
                    { "pitch2_mm", input.Mode == "rectangular" ? (object)input.Pitch2Mm : null },
                    { "direction1", input.Direction1 == null ? null : input.Direction1.Clone() },
                    { "direction2", input.Direction2 == null ? null : input.Direction2.Clone() },
                    { "axis_origin_mm", input.AxisOriginMm == null ? null : input.AxisOriginMm.Clone() },
                    { "axis_direction", input.AxisDirection == null ? null : input.AxisDirection.Clone() },
                    { "angle_deg", input.Mode == "circular" ? (object)input.AngleDeg : null },
                    { "seed_bounds_mm", expected.SeedBoundsMm.Clone() },
                    { "count_includes_seed", true },
                    { "preview", preview }
                }
            };
        });
    }

    private static Ug11PatternInventory CapturePatternInventory(State state)
    {
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        Ug11PatternInventory inventory = new Ug11PatternInventory();
        try
        {
            inventory.Booleans = Ug11BooleanSupport.CaptureExistingBooleanDefinitions(part, null, PatternUnknown);
            inventory.Chamfers = Ug11ChamferFactory.CaptureTagIndependentChamferDefinitions(part, null, PatternUnknown);
            inventory.Blends = Ug11EdgeBlendFactory.CaptureTagIndependentEdgeBlendDefinitions(part, null, PatternUnknown);
            inventory.Mirrors = Ug11FeatureMirrorFactory.CaptureTagIndependentMirrorDefinitions(state.Session, uf, part);
            inventory.Patterns = Ug11FeaturePatternFactory.CaptureTagIndependentPatternDefinitions(state.Session, uf, part);
            inventory.Holes = Ug11HoleSupport.CaptureHoleBaseline(state.Session, uf, part);
            inventory.Bodies = Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(part);
            foreach (Ug11BodyMeasure body in inventory.Bodies)
            {
                Map detail = Ug11ExtrudeSupport.CaptureAuditedBodyGeometry(part, body.Body);
                inventory.Details.Add(body.TagText, detail);
                inventory.Prints.Add(body.TagText, F12BodyGeometrySnapshot.Canonical(detail));
            }
            inventory.Expressions = MirrorSupport.CaptureMirrorExpressions(part);
            // Point preservation uses Tag and coordinates. JIDs only translate sketch references.
            foreach (NXOpen.Point p in part.Points.ToArray())
            {
                if (p == null) continue;
                Point3d c = p.Coordinates;
                inventory.PointJids.Add(p.Tag, p.JournalIdentifier);
                inventory.Points[p.Tag.ToString()] = new double[] {
                    ReadSupport.CleanZero(c.X), ReadSupport.CleanZero(c.Y), ReadSupport.CleanZero(c.Z)
                };
            }
            foreach (Direction d in part.Directions.ToArray())
                if (d != null) inventory.DirectionTags.Add(d.Tag.ToString());
            foreach (Axis a in part.Axes.ToArray())
                if (a != null) inventory.AxisTags.Add(a.Tag.ToString());
            Map assoc, frame;
            inventory.SelectorsValid = ValidateAllM4SelectorSketches(
                part, null, out inventory.Associations, out assoc, out frame);
            return inventory;
        }
        catch (Exception ex)
        {
            if (!(ex is M2ModelException) && PatternUnknownError(ex))
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Pattern inventory cleanup failed", ex);
            throw;
        }
    }

    private static bool PatternDefinitionsPreserved(Ug11PatternInventory before, Ug11PatternInventory now,
        string addedPatternId, Map evidence)
    {
        bool chamfers = Ug11ChamferSupport.ChamferDefinitionsEqual(before.Chamfers, now.Chamfers, false);
        bool blends = Ug11EdgeBlendSupport.EdgeBlendDefinitionsEqual(before.Blends, now.Blends, false);
        bool booleans = Ug11BooleanSupport.BooleanDefinitionsEqual(before.Booleans, now.Booleans);
        bool mirrors = MirrorSupport.MirrorDefinitionsEqual(before.Mirrors, now.Mirrors, false);
        bool patterns = PatternSupport.PreExistingPatternDefinitionsPreserved(before.Patterns, now.Patterns, addedPatternId);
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

    private static bool PatternSelectorsPreserved(Ug11PatternInventory before, Ug11PatternInventory now)
    {
        return now.SelectorsValid && M2Json.CanonicalText(before.Associations) == M2Json.CanonicalText(now.Associations);
    }

    private static bool PatternBodiesEqual(Ug11PatternInventory expected, Ug11PatternInventory now,
        HashSet<string> allowed, HashSet<string> excludeNewTags, bool allowFreshVerifyRoundoff, out Map evidence)
    {
        var prints = new Dictionary<string, string>(now.Prints, StringComparer.Ordinal);
        var bodies = new List<Ug11BodyMeasure>(now.Bodies);
        bool count = true;
        if (excludeNewTags != null)
        {
            foreach (string tag in excludeNewTags)
            {
                if (!prints.Remove(tag) || bodies.RemoveAll(b => b.TagText == tag) != 1)
                    count = false;
            }
        }
        Map measurements, fingerprints;
        bool measured = Ug11BooleanSupport.BooleanBodyMeasuresEqual(
            expected.Bodies, bodies, allowFreshVerifyRoundoff ? allowed : null, allowFreshVerifyRoundoff, out measurements);
        bool same = PatternSupport.PatternBodyPrintsCompare(
            expected.Prints, prints, expected.Details, now.Details, allowed, out fingerprints);
        evidence = new Map(StringComparer.Ordinal)
        {
            { "measurements", measurements },
            { "fingerprints", fingerprints },
            { "outputs_accounted_for", count }
        };
        return count && measured && same;
    }

    private static void ExcludePatternSignatures(Dictionary<string, string> signatures, Ug11PatternState pattern)
    {
        foreach (string tag in pattern.PriorOutputs) signatures.Remove(tag);
    }

    private static Dictionary<string, string> PatternPointJidRemap(
        Dictionary<Tag, string> before, Dictionary<Tag, string> after)
    {
        var remap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var point in after)
        {
            if (String.IsNullOrEmpty(point.Value)) continue;
            string prior;
            if (!before.TryGetValue(point.Key, out prior))
                remap.Add(point.Value, "<new-point:" + point.Key + ">");
            else if (!String.IsNullOrEmpty(prior) && !String.Equals(prior, point.Value, StringComparison.Ordinal))
                remap.Add(point.Value, prior);
        }
        return remap;
    }

    private static bool PatternPointsPreserved(Dictionary<string, double[]> before, Dictionary<string, double[]> now)
    {
        if (before == null || now == null) return false;
        foreach (KeyValuePair<string, double[]> entry in before)
        {
            double[] current;
            if (!now.TryGetValue(entry.Key, out current) || current == null || current.Length != 3 ||
                entry.Value == null || entry.Value.Length != 3)
                return false;
            for (int i = 0; i < 3; i++)
                if (entry.Value[i] != current[i]) return false;
        }
        return true;
    }

    private static bool PatternBaselineMatches(State state, Ug11FeaturePlan plan, Map captured, Map evidence)
    {
        Ug11PatternState pattern = plan.Pattern;
        Dictionary<string, double?> volumes;
        string canonical = Ug11InventoryRevision.SemanticProjection(captured, out volumes);
        Ug11PatternInventory now = CapturePatternInventory(state);
        Map bodies;
        bool sameBodies = PatternBodiesEqual(pattern.Before, now, pattern.PriorOutputs, null, false, out bodies);
        bool definitions = PatternDefinitionsPreserved(pattern.Before, now, null, evidence);
        bool inventory = canonical == plan.CanonicalBefore && Ug11InventoryRevision.VolumesEqual(plan.VolumesBefore, volumes);
        bool expressions = M2Json.CanonicalText(pattern.Before.Expressions) == M2Json.CanonicalText(now.Expressions);
        bool points = pattern.Before.Points.Count == now.Points.Count && PatternPointsPreserved(pattern.Before.Points, now.Points) &&
            pattern.Before.DirectionTags.SetEquals(now.DirectionTags) && pattern.Before.AxisTags.SetEquals(now.AxisTags);
        bool selectors = PatternSelectorsPreserved(pattern.Before, now);
        bool curves = plan.CurvesSignatureBefore == ReadSupport.CapturePartCurvesSignature(state.Part, null);
        var current = ReadSupport.CaptureAllBodySignaturesByTag(state.Part);
        ExcludePatternSignatures(current, pattern);
        bool signatures = StringDictionariesEqual(plan.BodySignaturesBefore, current);
        evidence["canonical_restored"] = inventory;
        evidence["expressions_restored"] = expressions;
        evidence["points_restored"] = points;
        evidence["support_associations_restored"] = selectors;
        evidence["curves_restored"] = curves;
        evidence["body_signatures_restored"] = signatures;
        evidence["bodies"] = bodies;
        return sameBodies && definitions && inventory && expressions && points && selectors && curves && signatures;
    }

    private static bool PatternExpressionsPreserved(Part part, PatternFeature pattern, Feature seed,
        HashSet<string> permittedFeatureTags, Map beforeExprs, Map afterExprs, out Map evidence)
    {
        List<string> violations = new List<string>();
        string seedTag = seed == null ? null : seed.Tag.ToString();
        HashSet<string> seedExprTags = seed == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : MirrorSupport.ExpressionTags(seed);
        foreach (KeyValuePair<string, object> entry in beforeExprs)
        {
            object current;
            if (!afterExprs.TryGetValue(entry.Key, out current))
            {
                violations.Add("prior_expression_modified:" + entry.Key);
                continue;
            }
            if (M2Json.CanonicalText(entry.Value) == M2Json.CanonicalText(current)) continue;
            Map prior = entry.Value as Map;
            bool sharedSeedOwnerCleared = false;
            if (prior != null && !String.IsNullOrEmpty(seedTag) && seedExprTags.Contains(entry.Key) &&
                Object.Equals(prior["owner_tag"], seedTag))
            {
                Map expected = new Map(prior, StringComparer.Ordinal);
                expected["owner_tag"] = null;
                sharedSeedOwnerCleared = M2Json.CanonicalText(expected) == M2Json.CanonicalText(current);
            }
            if (!sharedSeedOwnerCleared)
                violations.Add("prior_expression_modified:" + entry.Key);
        }
        string patternTag = pattern.Tag.ToString();
        foreach (KeyValuePair<string, object> entry in afterExprs)
        {
            if (beforeExprs.ContainsKey(entry.Key)) continue;
            Map row = entry.Value as Map;
            string ownerTag = row == null ? null : row["owner_tag"] as string;
            List<string> userTags = row == null ? null : row["user_tags"] as List<string>;
            if (String.IsNullOrEmpty(ownerTag) || !permittedFeatureTags.Contains(ownerTag) || userTags == null ||
                (userTags.Count == 0 && !String.Equals(ownerTag, patternTag, StringComparison.Ordinal)))
            {
                violations.Add("new_expression_lacks_pattern_owner:" + entry.Key);
                continue;
            }
            foreach (string u in userTags)
                if (String.IsNullOrEmpty(u) || !permittedFeatureTags.Contains(u))
                    violations.Add("new_expression_unrelated_user:" + entry.Key);
        }
        foreach (Expression expr in pattern.GetExpressions())
        {
            if (expr == null) { violations.Add("null_pattern_expression"); continue; }
            string tag = expr.Tag.ToString();
            if (!afterExprs.ContainsKey(tag))
            {
                violations.Add("pattern_expression_absent:" + tag);
                continue;
            }
            Feature owner = expr.GetOwningFeature();
            Feature[] users = expr.GetUsingFeatures();
            if (owner == null || !permittedFeatureTags.Contains(owner.Tag.ToString()) || users == null || users.Length == 0)
            {
                violations.Add("listed_pattern_expression_owner_mismatch:" + tag);
                continue;
            }
            foreach (Feature u in users)
                if (u == null || !permittedFeatureTags.Contains(u.Tag.ToString()))
                    violations.Add("listed_pattern_expression_user_mismatch:" + tag);
        }
        bool ok = violations.Count == 0;
        evidence = new Map(StringComparer.Ordinal)
        {
            { "status", ok ? "VERIFIED" : "MISMATCH" },
            { "violations", violations }
        };
        return ok;
    }

    private static bool PatternAllowedNewObjects(Part part, Ug11FeaturePlan plan, Ug11PatternInventory before,
        Ug11PatternInventory now, PatternFeature pattern, Feature seed, Ug11FeaturePatternDefinition actual,
        out HashSet<string> permittedTags, out HashSet<string> permittedIds, out Map evidence)
    {
        List<string> violations = new List<string>();
        permittedTags = new HashSet<string>(StringComparer.Ordinal);
        permittedIds = new HashSet<string>(StringComparer.Ordinal);

        string patternTag = pattern.Tag.ToString();
        permittedTags.Add(patternTag);
        permittedIds.Add(actual.FeatureId);

        var expectedContained = new HashSet<string>(StringComparer.Ordinal);
        foreach (Map row in actual.Instances)
        {
            string instTag = row["instance_tag"] as string;
            string outTag = row["output_feature_tag"] as string;
            string instId = row["instance_id"] as string;
            string outId = row["output_feature_id"] as string;
            if (String.IsNullOrEmpty(instTag) || String.IsNullOrEmpty(outTag) ||
                !expectedContained.Add(instTag) || !expectedContained.Add(outTag))
                violations.Add("invalid_instance_or_output_tag");
            permittedTags.Add(instTag);
            permittedTags.Add(outTag);
            permittedIds.Add(instId);
            permittedIds.Add(outId);
        }

        var actualContained = new HashSet<string>(StringComparer.Ordinal);
        foreach (Feature child in pattern.GetAllContainedFeatures())
        {
            if (child == null || !actualContained.Add(child.Tag.ToString()))
            {
                violations.Add("invalid_contained_feature");
                continue;
            }
            Feature container = child.ContainerFeature as Feature;
            Feature outer = container == null ? null : container.ContainerFeature as Feature;
            if (container == null || !(container.Tag.Equals(pattern.Tag) || (outer != null && outer.Tag.Equals(pattern.Tag))))
                violations.Add("unexpected_container:" + child.JournalIdentifier);
        }
        if (!actualContained.SetEquals(expectedContained))
            violations.Add("contained_features_differ_from_instances");

        var priorFeatureIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (Map row in plan.FeaturesBefore)
            priorFeatureIds.Add((string)row["journal_id"]);

        int masters = 0;
        var actualNewFeatureIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (Feature f in part.Features.GetFeatures())
        {
            string fid = ReadSupport.RequiredJournalId(f, "feature");
            if (priorFeatureIds.Contains(fid)) continue;
            actualNewFeatureIds.Add(fid);
            Feature container = f.ContainerFeature as Feature;
            if (f.FeatureType == "MASTER SNAPSHOT BODY" && container != null && container.Tag.Equals(pattern.Tag))
            {
                masters++;
                permittedTags.Add(f.Tag.ToString());
                permittedIds.Add(fid);
            }
        }
        if (masters != 1) violations.Add("expected_single_master_snapshot");
        if (!permittedIds.SetEquals(actualNewFeatureIds)) violations.Add("new_feature_set_differs");

        var seedChildren = new HashSet<string>(StringComparer.Ordinal);
        foreach (Feature child in seed.GetChildren())
            if (child != null) seedChildren.Add(child.Tag.ToString());
        if (!seedChildren.SetEquals(permittedTags))
            violations.Add("seed_children_differ_from_pattern_owned_features");

        if (!PatternPointsPreserved(before.Points, now.Points))
            violations.Add("prior_point_coordinates_changed");

        HashSet<string> helpers = actual.HelperTags();
        foreach (KeyValuePair<string, double[]> p in now.Points)
        {
            if (!before.Points.ContainsKey(p.Key) && !helpers.Contains(p.Key))
                violations.Add("unreferenced_new_point:" + p.Key);
        }
        // WithinModeling Direction/Axis helpers need not appear in part.Directions/part.Axes;
        // if any new entry is enumerated there, require it to be referenced by the pattern.
        foreach (string dTag in now.DirectionTags)
        {
            if (!before.DirectionTags.Contains(dTag) && !helpers.Contains(dTag))
                violations.Add("unreferenced_new_direction:" + dTag);
        }
        foreach (string aTag in now.AxisTags)
        {
            if (!before.AxisTags.Contains(aTag) && !helpers.Contains(aTag))
                violations.Add("unreferenced_new_axis:" + aTag);
        }

        bool ok = violations.Count == 0;
        evidence = new Map(StringComparer.Ordinal)
        {
            { "status", ok ? "VERIFIED" : "MISMATCH" },
            { "violations", violations },
            { "pattern_owned_feature_tags", new List<string>(permittedTags) },
            { "builder_referenced_helper_tags", new List<string>(helpers) }
        };
        return ok;
    }

    private static bool PatternHistoryPreserved(Ug11FeaturePlan plan, List<object> features,
        HashSet<string> permittedIds, string seedFeatureId)
    {
        var prior = new List<object>();
        int matchedNew = 0;
        foreach (Map row in features)
        {
            string id = (string)row["journal_id"];
            if (permittedIds.Contains(id))
            {
                matchedNew++;
                continue;
            }
            if (id == seedFeatureId)
            {
                var children = new HashSet<string>(StringComparer.Ordinal);
                foreach (object childObj in (List<object>)row["child_ids"])
                    if (childObj is string) children.Add((string)childObj);
                if (!children.SetEquals(permittedIds)) return false;
                Map original = new Map(row, StringComparer.Ordinal);
                original["child_ids"] = new List<object>();
                prior.Add(original);
            }
            else
            {
                prior.Add(row);
            }
        }
        return matchedNew == permittedIds.Count &&
            features.Count == plan.FeaturesBefore.Count + permittedIds.Count &&
            M2Json.CanonicalText(prior) == M2Json.CanonicalText(plan.FeaturesBefore);
    }

    private static M3VerificationResult ReadFeaturePatternResult(M2ModelBinding binding, State state,
        Ug11FeaturePlan plan, bool committing)
    {
        Ug11PatternState pattern = plan.Pattern;
        Part part = state.Part;
        UFSession uf = UFSession.GetUFSession();
        Ug11WriteScope.Validate(state.Session, part);

        PatternFeature feature = ReadSupport.FindFeature(part, plan.FeatureId) as PatternFeature;
        Ug11FeaturePatternDefinition actual = Ug11FeaturePatternFactory.Read(state.Session, uf, part, feature);
        bool defOk = PatternSupport.VerifyPatternDefinition(pattern.Request, plan.FeatureId, actual, pattern.Definition);

        Feature seed = ReadSupport.FindFeature(part, pattern.Request.SeedFeatureId);
        Body[] seedBodies = ((BodyFeature)seed).GetBodies();
        bool identity = feature.Tag.Equals(plan.CreatedFeature.Tag) &&
            seed.Tag.ToString() == pattern.SeedTag &&
            seedBodies.Length == 1 && seedBodies[0].Tag.ToString() == plan.TargetBodyTag;
        bool native = identity && defOk;

        Map defMap = actual.ToMap();
        defMap["status"] = native ? "VERIFIED" : "MISMATCH";

        Map captured = Capture(binding, state);
        Dictionary<string, double?> volumes;
        string canonical = Ug11InventoryRevision.SemanticProjection(captured, out volumes);
        Ug11PatternInventory now = CapturePatternInventory(state);

        Map geometry;
        bool shape = PatternSupport.PatternCoverage(uf, pattern.Request, pattern.Expected,
            actual, now.Bodies, now.Details, plan.TargetBodyTag, out geometry);

        var newBodyTags = new HashSet<string>(StringComparer.Ordinal);
        var createdBodyIds = new List<string>();
        if (actual.Instances != null)
        {
            foreach (Map row in actual.Instances)
            {
                string bt = row["body_tag"] as string;
                if (!String.IsNullOrEmpty(bt)) newBodyTags.Add(bt);
            }
        }
        List<object> matchedInstances = geometry["instances"] as List<object>;
        if (matchedInstances != null)
        {
            foreach (object obj in matchedInstances)
            {
                Map row = obj as Map;
                if (row != null && row.ContainsKey("body_id") && row["body_id"] is string)
                    createdBodyIds.Add((string)row["body_id"]);
            }
        }
        if (createdBodyIds.Count == 0 && actual.Instances != null)
        {
            foreach (Map row in actual.Instances)
                if (row["body_id"] is string) createdBodyIds.Add((string)row["body_id"]);
        }

        HashSet<string> permittedTags, permittedIds;
        Map ownershipEvidence;
        bool owned = PatternAllowedNewObjects(part, plan, pattern.Before, now, feature, seed, actual,
            out permittedTags, out permittedIds, out ownershipEvidence);

        Map exprEvidence;
        bool exprsOk = PatternExpressionsPreserved(part, feature, seed, permittedTags,
            pattern.Before.Expressions, now.Expressions, out exprEvidence);

        Map priorBodies;
        bool prior = PatternBodiesEqual(pattern.Before, now, pattern.PriorOutputs, newBodyTags, false, out priorBodies);
        bool added = true;
        foreach (string bt in newBodyTags)
            if (pattern.Before.Prints.ContainsKey(bt)) added = false;
        added &= now.Bodies.Count == pattern.Before.Bodies.Count + newBodyTags.Count &&
            newBodyTags.Count == pattern.Expected.InstanceCorners.Count - 1;

        bool history = PatternHistoryPreserved(plan, (List<object>)captured["features"], permittedIds, pattern.Request.SeedFeatureId);
        bool sketches = Ug11InventoryRevision.SketchesEqualIgnoringTransientPlaneIds(
            plan.SketchesBefore, captured["sketches"], PatternPointJidRemap(pattern.Before.PointJids, now.PointJids));
        string curves = ReadSupport.CapturePartCurvesSignature(part, null);
        var signatures = ReadSupport.CaptureAllBodySignaturesByTag(part);
        ExcludePatternSignatures(signatures, pattern);
        foreach (string bt in newBodyTags) signatures.Remove(bt);
        bool unchanged = StringDictionariesEqual(plan.BodySignaturesBefore, signatures);

        Map preservation = new Map(StringComparer.Ordinal)
        {
            { "expressions", exprEvidence },
            { "new_native_ownership", ownershipEvidence },
            { "prior_body_fingerprints", priorBodies },
            { "body_count_matches", added },
            { "prior_body_signatures", unchanged },
            { "sketches_preserved", sketches },
            { "curve_inventory", curves == plan.CurvesSignatureBefore },
            { "feature_history_preserved", history }
        };
        bool definitions = PatternDefinitionsPreserved(pattern.Before, now, plan.FeatureId, preservation);
        bool preserved = owned && exprsOk && prior && added && unchanged && history && sketches &&
            curves == plan.CurvesSignatureBefore && definitions;
        bool effect = shape && added && prior && identity;

        bool selectorsOk = PatternSelectorsPreserved(pattern.Before, now);
        Map support = new Map(StringComparer.Ordinal)
        {
            { "status", selectorsOk && owned ? "VERIFIED" : "MISMATCH" },
            { "associations", now.Associations },
            { "seed_children_verified", owned }
        };
        bool associated = (string)support["status"] == "VERIFIED";

        Map bodies = priorBodies;
        bool bodiesOk = effect;
        var differences = new List<object>();
        bool geometryOk = shape;
        bool sameExpressions = exprsOk;
        if (committing)
        {
            pattern.Definition = actual;
            pattern.After = now;
            pattern.Geometry = geometry;
            plan.CanonicalAfter = canonical;
            plan.VolumesAfter = volumes;
            history &= binding.RevisionId != plan.RevisionId;
        }
        else
        {
            var eligible = PatternSupport.CombineTags(pattern.PriorOutputs, newBodyTags);
            bodiesOk = PatternBodiesEqual(pattern.After, now, eligible, null, true, out bodies) && effect;
            geometryOk = PatternSupport.PatternGeometryCompare(pattern.Geometry, geometry, "", differences) && shape;
            sameExpressions = M2Json.CanonicalText(pattern.After.Expressions) == M2Json.CanonicalText(now.Expressions);
            history &= canonical == plan.CanonicalAfter && Ug11InventoryRevision.VolumesEqual(plan.VolumesAfter, volumes) &&
                unchanged && binding.RevisionId == plan.AppliedRevision;
        }

        Map checks = new Map(StringComparer.Ordinal)
        {
            { "pattern_definition", MakeCheck(native, defMap) },
            { "pattern_instances", MakeCheck(shape, geometry) },
            { "model_preservation", MakeCheck(preserved, preservation) },
            { "body_effect", MakeCheck(effect, new Map(StringComparer.Ordinal) { { "matches", effect }, { "body_ids", createdBodyIds } }) },
            { "geometry", MakeCheck(geometryOk && sameExpressions, new Map(StringComparer.Ordinal) {
                { "matches_execute", geometryOk }, { "expression_state_matches_execute", sameExpressions },
                { "area_and_differences", differences } }) },
            { "bodies", MakeCheck(bodiesOk, bodies) },
            { "history", MakeCheck(history, new Map(StringComparer.Ordinal) {
                { "feature_id", plan.FeatureId }, { "matches_execute", history } }) },
            { "support_associations", support }
        };
        bool verified = native && shape && preserved && effect && geometryOk && sameExpressions &&
            bodiesOk && history && associated;
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Pattern definition, instances, geometry, history, or support differs.",
            Result = new Map(StringComparer.Ordinal)
            {
                { "kind", PatternKind },
                { "feature_id", plan.FeatureId },
                { "seed_feature_id", actual.SeedFeatureId },
                { "body_ids", createdBodyIds },
                { "native_definition", actual.ToMap() },
                { "geometry", geometry },
                { "model_preservation", checks["model_preservation"] },
                { "support_associations", now.Associations },
                { "revision_id", binding.RevisionId }
            }
        };
    }

    private static bool PatternUnknownError(Exception ex)
    {
        return ex is Ug11FeaturePatternBuilderCleanupException ||
            ex is Ug11HoleBuilderCleanupException ||
            IsAnalysisStateUnknownException(ex);
    }

    private static T PatternRead<T>(State state, Func<T> read)
    {
        bool before;
        try { before = ConsumeOrCaptureDirtyBefore(state); }
        catch (Exception ex) { throw Ug11ExtrudeSupport.AnalysisStateUnknown("Cannot read pattern dirty state", ex); }
        bool unknownAlreadyThrown = false;
        try { return read(); }
        catch (Exception ex)
        {
            unknownAlreadyThrown = PatternUnknownError(ex);
            if (unknownAlreadyThrown && !(ex is M2ModelException))
                throw Ug11ExtrudeSupport.AnalysisStateUnknown("Pattern read cleanup failed", ex);
            throw;
        }
        finally
        {
            if (!unknownAlreadyThrown)
            {
                bool after;
                try { after = UFSession.GetUFSession().Part.IsModified(state.Part.Tag); }
                catch (Exception ex) { throw Ug11ExtrudeSupport.AnalysisStateUnknown("Cannot confirm pattern dirty state", ex); }
                if (before != after)
                    throw new M2ModelException(PatternUnknown, "Pattern read changed the work part dirty state.");
            }
        }
    }

    private M3VerificationResult VerifyFeaturePatternPlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        try
        {
            if (plan == null || plan.Kind != PatternKind || plan.Pattern == null || !plan.Applied ||
                plan.ExecutionResult == null || plan.ExecutionResult.State != "APPLIED")
                throw new M2ModelException("INVALID_PLAN", "Fresh verification requires an applied pattern.");
            State state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Pattern.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Pattern binding changed.");
            return PatternRead(state, delegate
            {
                if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "End the active sketch.");
                return ReadFeaturePatternResult(binding, state, plan, false);
            });
        }
        catch (Exception ex)
        {
            if (PatternUnknownError(ex)) throw;
            M2ModelException model = ex as M2ModelException;
            Map checks = new Map(StringComparer.Ordinal);
            foreach (string key in new string[] {
                "pattern_definition", "pattern_instances", "model_preservation",
                "body_effect", "geometry", "bodies", "history", "support_associations"
            })
                checks.Add(key, MakeCheck(false, null));
            return new M3VerificationResult
            {
                RevisionId = binding == null ? null : binding.RevisionId,
                Checks = checks,
                ErrorCode = model == null ? "PART_VERIFICATION_FAILED" : model.Code,
                ErrorMessage = ex.Message
            };
        }
    }

    private M3ExecutionResult ExecuteFeaturePatternPlan(M2ModelBinding binding, Ug11FeaturePlan plan)
    {
        State state;
        UFSession uf = UFSession.GetUFSession();
        try
        {
            if (plan == null || plan.Kind != PatternKind || plan.Pattern == null)
                throw new M2ModelException("INVALID_PLAN", "Pattern plan is unavailable.");
            state = Require(binding);
            string reason = null;
            if (state != plan.Owner || binding != plan.Pattern.Binding || !IsBindingCurrent(binding, out reason))
                throw new M2ModelException("STALE_BINDING", reason ?? "Pattern binding changed.");
            PatternRead(state, delegate
            {
                if (plan.Applied || plan.AnalysisStateUnknown || binding.RevisionId != plan.RevisionId)
                    throw new M2ModelException("STALE_PLAN", "Pattern plan is no longer current.");
                Map current;
                Ug11PrepareState(binding, plan.RevisionId, out current);
                Map evidence = new Map(StringComparer.Ordinal);
                if (uf.Part.IsModified(state.Part.Tag) != plan.DirtyBefore ||
                    !PatternBaselineMatches(state, plan, current, evidence) ||
                    !ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(state.Part, uf)))
                    throw new M2ModelException("STALE_PLAN", "Pattern inventory or support changed.", evidence);

                Ug11PatternState pattern = plan.Pattern;
                Feature seed = ReadSupport.FindFeature(state.Part, pattern.Request.SeedFeatureId);
                Body seedBody;
                Ug11ExpectedPattern expected = PatternSupport.ValidateSeedAndPattern(
                    state.Session, uf, state.Part, pattern.Request, seed, out seedBody);
                if (seed.Tag.ToString() != pattern.SeedTag || seedBody.Tag.ToString() != plan.TargetBodyTag ||
                    M2Json.CanonicalText(expected.InstanceCorners) != M2Json.CanonicalText(pattern.Expected.InstanceCorners))
                    throw new M2ModelException("STALE_PLAN", "Pattern seed changed.");
                return true;
            });
        }
        catch (Exception ex)
        {
            M2ModelException model = ex as M2ModelException;
            bool unknown = PatternUnknownError(ex);
            string code = model == null ? "MODEL_READ_FAILED" : model.Code;
            return new M3ExecutionResult
            {
                State = unknown ? "UNKNOWN" : "UNCHANGED",
                RevisionId = binding == null ? null : binding.RevisionId,
                ErrorCode = unknown ? PatternUnknown : code == "STALE_REVISION" ? "STALE_PLAN" : code,
                ErrorMessage = ex.Message,
                Result = model == null ? null : model.Diagnostics
            };
        }

        Ug11PatternState retained = plan.Pattern;
        M3ExecutionResult outcome = Ug11WriteTransaction.Execute(state.Session, plan.RevisionId,
            delegate
            {
                return state.Session.ActiveSketch == null && binding.RevisionId == plan.RevisionId &&
                    uf.Part.IsModified(state.Part.Tag) == plan.DirtyBefore &&
                    ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(state.Part, uf));
            },
            delegate
            {
                Session.UndoMarkId mark = state.Session.SetUndoMark(
                    Session.MarkVisibility.Invisible, "UG11 F18 native pattern step update");
                Exception original = null;
                try
                {
                    M3FeaturePatternRequest input = retained.Request;
                    PatternFeature created = Ug11FeaturePatternFactory.Create(
                        state.Part, ReadSupport.FindFeature(state.Part, input.SeedFeatureId), input);
                    NxFeatureNameHelper.Apply(created, input.FeatureName);
                    plan.FeatureId = ReadSupport.RequiredJournalId(created, "pattern feature");
                    plan.CreatedFeature = created;
                    int errors = state.Session.UpdateManager.DoUpdate(mark);
                    if (errors != 0)
                    {
                        retained.Failure = new Map(StringComparer.Ordinal) { { "update_error_count", errors } };
                        throw new M2ModelException("M3_UPDATE_FAILED", "Pattern update failed.");
                    }
                    M3VerificationResult committed = ReadFeaturePatternResult(binding, state, plan, true);
                    retained.Failure = committed.Checks;
                    if (!committed.Verified)
                        throw new M2ModelException("F18_POSTCONDITION_FAILED", committed.ErrorMessage);
                    if (plan.ForcePostCommitVerificationFailureForTesting)
                        throw new M2ModelException("F18_FORCED_POST_COMMIT_FAILURE", "Test failure after pattern verification.");
                    plan.AppliedRevision = committed.RevisionId;
                    committed.Result["update_error_count"] = errors;
                    return committed.Result;
                }
                catch (Exception ex)
                {
                    original = ex;
                    plan.AnalysisStateUnknown = PatternUnknownError(ex);
                    throw;
                }
                finally
                {
                    try { state.Session.DeleteUndoMark(mark, null); }
                    catch (Exception ex)
                    {
                        plan.AnalysisStateUnknown = true;
                        if (retained.Failure == null) retained.Failure = new Map(StringComparer.Ordinal);
                        retained.Failure["cleanup_stage"] = "DeleteUndoMark(stepMark)";
                        retained.Failure["cleanup_exception_type"] = ex.GetType().Name;
                        if (original != null) retained.Failure["original_exception_type"] = original.GetType().Name;
                        if (original is M2ModelException) retained.Failure["original_error_code"] = ((M2ModelException)original).Code;
                        throw Ug11ExtrudeSupport.AnalysisStateUnknown("Pattern step undo mark cleanup failed", ex);
                    }
                }
            },
            delegate
            {
                try
                {
                    if (state.Session.ActiveSketch != null) return false;
                    M3VerificationResult fresh = PatternRead(state, delegate
                    {
                        return ReadFeaturePatternResult(binding, state, plan, false);
                    });
                    if (!fresh.Verified) retained.Failure = new Map(StringComparer.Ordinal) { { "immediate_verification_checks", fresh.Checks } };
                    return fresh.Verified;
                }
                catch (Exception ex)
                {
                    plan.AnalysisStateUnknown = PatternUnknownError(ex);
                    throw;
                }
            },
            delegate { return VerifyFeaturePatternRollbackRestored(binding, state, plan); },
            delegate { return retained.RollbackRevision ?? plan.AppliedRevision; });

        if (outcome.State == "APPLIED")
        {
            retained.Failure = null;
            plan.Applied = true;
            plan.ExecutionResult = outcome;
            return outcome;
        }
        if (outcome.State == "UNCHANGED") return outcome;

        Map failure = outcome.Result ?? new Map(StringComparer.Ordinal);
        outcome.Result = failure;
        if (plan.RollbackFailureEvidence == null && failure.ContainsKey("recovery_error"))
        {
            plan.RollbackFailureEvidence = new Map(StringComparer.Ordinal)
            {
                { "executed", false }, { "verified", false },
                { "failed_check", "undo_to_mark" }, { "recovery_error", failure["recovery_error"] }
            };
        }
        Map diagnostics = retained.Failure ?? new Map(StringComparer.Ordinal);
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
            outcome.ErrorCode = PatternUnknown;
        }
        else if (outcome.State == "ROLLED_BACK")
        {
            try
            {
                failure["rollback_revision_advance"] = AdvanceVerifiedUg11PatternRollbackRevision(binding, state, plan);
                outcome.RevisionId = binding.RevisionId;
                outcome.ErrorCode = "M3_OPERATION_ROLLED_BACK";
            }
            catch (Exception ex)
            {
                failure["rollback_revision_advance_error"] = ex.GetType().Name;
                outcome.State = "UNKNOWN";
                outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
                outcome.ErrorMessage = "Pattern rollback revision could not be advanced.";
            }
        }
        else if (outcome.ErrorCode == "OPERATION_OUTCOME_UNKNOWN")
        {
            outcome.ErrorCode = "ROLLBACK_UNVERIFIED";
        }
        if (outcome.State == "UNKNOWN") plan.AnalysisStateUnknown = true;
        return outcome;
    }

    private static bool VerifyFeaturePatternRollbackRestored(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        plan.AppliedRevision = null;
        Map evidence = plan.RollbackFailureEvidence = new Map(StringComparer.Ordinal) { { "executed", true }, { "verified", false } };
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
            bool baseline = PatternBaselineMatches(state, plan, current, evidence);
            bool clean = uf.Part.IsModified(part.Tag) == plan.DirtyBefore;
            bool sameTags = ReadSupport.SameTagSets(plan.ObjectTagsBefore, ReadSupport.SnapshotPartObjectTags(part, uf));
            bool synced = state.Canonical == binding.CanonicalSnapshot &&
                state.Revision.ToString(CultureInfo.InvariantCulture) == binding.RevisionId;
            evidence["dirty_restored_post_read"] = clean;
            evidence["tags_restored_post_read"] = sameTags;
            evidence["binding_synchronized"] = synced;
            if (!baseline || !clean || !sameTags || !synced)
            {
                evidence["failed_check"] = !baseline ? "pattern_inventory" : !clean ? "dirty_restored_post_read" :
                    !sameTags ? "tags_restored_post_read" : "binding_synchronized";
                return false;
            }
            plan.Pattern.RollbackRevision = binding.RevisionId;
            evidence["verified"] = true;
            return true;
        }
        catch (Exception ex)
        {
            plan.AnalysisStateUnknown = PatternUnknownError(ex);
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

    private static Map AdvanceVerifiedUg11PatternRollbackRevision(M2ModelBinding binding, State state, Ug11FeaturePlan plan)
    {
        int prepared = Int32.Parse(plan.RevisionId, NumberStyles.None, CultureInfo.InvariantCulture);
        int before = state.Revision;
        if (before <= prepared) state.Revision = checked(prepared + 1);
        binding.RevisionId = state.Revision.ToString(CultureInfo.InvariantCulture);
        return new Map(StringComparer.Ordinal)
        {
            { "prepared_revision_id", plan.RevisionId },
            { "revision_counter_before_advance", before },
            { "binding_revision_before_advance", plan.Pattern.RollbackRevision },
            { "revision_id_after_rollback", binding.RevisionId },
            { "revision_advanced_past_prepared", state.Revision > prepared },
            { "snapshot_state_synchronized", true }
        };
    }
}
#endif
