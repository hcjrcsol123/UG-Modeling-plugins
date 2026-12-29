using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NXOpen;
using NXOpen.Features;
using NxSketchMcp.M2;

public sealed class Ug11ChamferBuilderCleanupException : Exception
{
    public Ug11ChamferBuilderCleanupException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>NX 11 native Chamfer feature factory and clean-part readback.</summary>
public static class Ug11ChamferFactory
{
    private sealed class ChamferBuilderReadback
    {
        internal string Option;
        internal string Method;
        internal bool ReverseOffsets;
        internal bool AllInstances;
        internal double Tolerance;
        internal Dictionary<string, object> FirstOffset;
        internal Dictionary<string, object> SecondOffset;
        internal Dictionary<string, object> Angle;
        internal string[] EdgeIds;
        internal string[] EdgeTags;
        internal string RuleType;
        internal string[] RuleEdgeTags;
    }

    public static Feature Create(Part part, Edge[] edges, M3ChamferRequest request, bool reverse)
    {
        if (part == null || part.PartUnits != BasePart.Units.Millimeters || request == null ||
            edges == null || edges.Length < 1 || edges.Length > 32)
            throw new ArgumentException("1 to 32 edges owned by the millimeter work part are required.");
        HashSet<string> seenTags = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < edges.Length; i++)
        {
            Edge edge = edges[i];
            if (edge == null || edge.IsOccurrence || edge.OwningPart == null ||
                !edge.OwningPart.Tag.Equals(part.Tag))
                throw new ArgumentException("Every edge must be non-occurrence and owned by the millimeter work part.");
            if (!seenTags.Add(edge.Tag.ToString()))
                throw new ArgumentException("Chamfer edges must be distinct.");
        }
        if (request.Mode != "equal_distance" && request.Mode != "two_distances" && request.Mode != "distance_angle")
            throw new ArgumentException("Chamfer mode must be equal_distance, two_distances, or distance_angle.");

        ChamferBuilder builder = null;
        try
        {
            builder = part.Features.CreateChamferBuilder(null);
            if (builder == null)
                throw new InvalidOperationException("NX did not create a chamfer builder.");
            ScCollector collector = part.ScCollectors.CreateCollector();
            EdgeDumbRule rule = part.ScRuleFactory.CreateRuleEdgeDumb(edges);
            if (collector == null || rule == null)
                throw new InvalidOperationException("NX did not create a selection rule.");
            collector.ReplaceRules(new SelectionIntentRule[] { rule }, false);
            builder.SmartCollector = collector;
            builder.Method = ChamferBuilder.OffsetMethod.EdgesAlongFaces;
            builder.Option = request.Mode == "equal_distance"
                ? ChamferBuilder.ChamferOption.SymmetricOffsets
                : request.Mode == "two_distances"
                    ? ChamferBuilder.ChamferOption.TwoOffsets
                    : ChamferBuilder.ChamferOption.OffsetAndAngle;
            builder.ReverseOffsets = reverse;
            builder.AllInstances = false;
            builder.FirstOffsetExp.RightHandSide = request.DistanceMm.ToString("R", CultureInfo.InvariantCulture);
            if (request.Mode == "two_distances")
                builder.SecondOffsetExp.RightHandSide = request.SecondDistanceMm.ToString("R", CultureInfo.InvariantCulture);
            if (request.Mode == "distance_angle")
                builder.AngleExp.RightHandSide = request.AngleDeg.ToString("R", CultureInfo.InvariantCulture);
            if (!builder.Validate())
                throw new InvalidOperationException("NX rejected the chamfer definition.");
            Feature feature = builder.CommitFeature();
            if (!(feature is Chamfer))
                throw new InvalidOperationException("NX did not return a native Chamfer.");
            return feature;
        }
        finally
        {
            if (builder != null) Destroy(builder);
        }
    }

    public static void FlipOffsets(Part part, Feature feature)
    {
        Chamfer chamfer = feature as Chamfer;
        if (part == null || chamfer == null || chamfer.IsOccurrence ||
            chamfer.OwningPart == null || !chamfer.OwningPart.Tag.Equals(part.Tag))
            throw new ArgumentException("The native chamfer must belong to the work part.");

        ChamferBuilder builder = null;
        try
        {
            builder = part.Features.CreateChamferBuilder(chamfer);
            if (builder == null)
                throw new InvalidOperationException("NX did not reopen the chamfer for direction correction.");
            builder.ReverseOffsets = !builder.ReverseOffsets;
            if (!builder.Validate())
                throw new InvalidOperationException("NX rejected the chamfer direction correction.");
            Feature changed = builder.CommitFeature();
            if (changed == null || !changed.Tag.Equals(chamfer.Tag))
                throw new InvalidOperationException("NX changed chamfer feature identity during direction correction.");
        }
        finally
        {
            if (builder != null) Destroy(builder);
        }
    }

    private static Dictionary<string, object> Expr(Expression e)
    {
        if (e == null || e.Units == null || Double.IsNaN(e.Value) || Double.IsInfinity(e.Value))
            throw new InvalidOperationException("Native chamfer expression is missing or invalid.");
        string unitsId = e.Units.JournalIdentifier;
        if (String.IsNullOrEmpty(unitsId))
            throw new InvalidOperationException("Native chamfer expression unit JournalIdentifier is unavailable.");
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "value", Ug11P2ReadSupport.CleanZero(e.Value) },
            { "units", unitsId },
            { "rhs", e.RightHandSide },
            { "id", e.JournalIdentifier },
            { "tag", e.Tag.ToString() }
        };
    }

    public static Dictionary<string, object> Read(Part part, Feature feature)
    {
        return Read(part, feature, "M3_ANALYSIS_STATE_UNKNOWN");
    }

    internal static Dictionary<string, object> Read(Part part, Feature feature, string cleanupErrorCode)
    {
        Chamfer chamfer = feature as Chamfer;
        if (part == null || part.PartUnits != BasePart.Units.Millimeters || chamfer == null ||
            chamfer.IsOccurrence || chamfer.OwningPart == null || !chamfer.OwningPart.Tag.Equals(part.Tag))
            throw new ArgumentException("A native Chamfer in the millimeter part is required.");

        string featureId = Ug11P2ReadSupport.RequiredJournalId(chamfer, "chamfer feature");
        string featureTag = chamfer.Tag.ToString();
        // Read persistent feature expressions before opening ChamferBuilder so builder-local
        // temporary/dormant expressions cannot pollute expression membership.
        List<Dictionary<string, object>> featureExpressions = FeatureExpressions(chamfer);

        // CRITICAL NX 11 TRAP #1: CreateChamferBuilder(existingChamfer) flips UF.Part.IsModified
        // to true on clean saved parts even when Destroy() is called; enclose inside ReadWithUndoMark.
        ChamferBuilderReadback rb = Ug11P2ReadSupport.ReadWithUndoMark(part, cleanupErrorCode, delegate
        {
            ChamferBuilder b = null;
            try
            {
                b = part.Features.CreateChamferBuilder(chamfer);
                if (b == null || b.SmartCollector == null || b.AllInstances ||
                    b.Method != ChamferBuilder.OffsetMethod.EdgesAlongFaces)
                    throw new InvalidOperationException("Unsupported native chamfer selection or options.");
                if (b.Option != ChamferBuilder.ChamferOption.SymmetricOffsets &&
                    b.Option != ChamferBuilder.ChamferOption.TwoOffsets &&
                    b.Option != ChamferBuilder.ChamferOption.OffsetAndAngle)
                    throw new InvalidOperationException("Unsupported native chamfer mode.");

                SelectionIntentRule[] rules;
                b.SmartCollector.GetRules(out rules);
                if (rules == null || rules.Length != 1 || rules[0] == null || !(rules[0] is EdgeDumbRule))
                    throw new InvalidOperationException("Expected one edge dumb rule.");

                Edge[] ruleEdges;
                ((EdgeDumbRule)rules[0]).GetData(out ruleEdges);
                if (ruleEdges == null || ruleEdges.Length == 0)
                    throw new InvalidOperationException("Expected at least one edge in chamfer dumb rule.");
                HashSet<string> ruleTagSet = new HashSet<string>(StringComparer.Ordinal);
                string[] ruleEdgeTags = new string[ruleEdges.Length];
                for (int i = 0; i < ruleEdges.Length; i++)
                {
                    if (ruleEdges[i] == null)
                        throw new InvalidOperationException("Chamfer dumb rule contains a null edge.");
                    string ruleTag = ruleEdges[i].Tag.ToString();
                    if (!ruleTagSet.Add(ruleTag))
                        throw new InvalidOperationException("Chamfer dumb rule contains duplicate edges.");
                    ruleEdgeTags[i] = ruleTag;
                }

                TaggedObject[] objects = b.SmartCollector.GetObjects();
                if (objects == null || objects.Length == 0)
                    throw new InvalidOperationException("Chamfer collector is empty.");
                HashSet<string> collectorTagSet = new HashSet<string>(StringComparer.Ordinal);
                string[] edgeIds = new string[objects.Length];
                string[] edgeTags = new string[objects.Length];
                for (int i = 0; i < objects.Length; i++)
                {
                    Edge edge = objects[i] as Edge;
                    if (edge == null)
                        throw new InvalidOperationException("Chamfer collector contains a non-edge object.");
                    string edgeTag = edge.Tag.ToString();
                    if (!collectorTagSet.Add(edgeTag))
                        throw new InvalidOperationException("Chamfer collector contains duplicate edges.");
                    // CRITICAL NX 11 TRAP #2: Collector edges on a committed chamfer are SUPPRESSED
                    // original edges (UF_OBJ_DELETED / status 2). Read only Tag and JournalIdentifier;
                    // never invoke geometry queries (GetVertices/GetFaces/GetLength) on them.
                    // Suppressed/absorbed edges may lose JournalIdentifier; tolerate empty IDs.
                    edgeIds[i] = edge.JournalIdentifier ?? String.Empty;
                    edgeTags[i] = edgeTag;
                }
                if (!collectorTagSet.SetEquals(ruleTagSet))
                    throw new InvalidOperationException("Chamfer collector and rule edges differ.");

                return new ChamferBuilderReadback
                {
                    Option = b.Option.ToString(),
                    Method = b.Method.ToString(),
                    ReverseOffsets = b.ReverseOffsets,
                    AllInstances = b.AllInstances,
                    Tolerance = Ug11P2ReadSupport.CleanZero(b.Tolerance),
                    FirstOffset = Expr(b.FirstOffsetExp),
                    SecondOffset = Expr(b.SecondOffsetExp),
                    Angle = Expr(b.AngleExp),
                    EdgeIds = edgeIds,
                    EdgeTags = edgeTags,
                    RuleType = rules[0].Type.ToString(),
                    RuleEdgeTags = ruleEdgeTags
                };
            }
            finally
            {
                if (b != null) Destroy(b);
            }
        });

        // NX 11 ChamferBuilder does not expose SaveFeature (unlike NX 2506); emit null for schema parity.
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "feature_id", featureId },
            { "feature_tag", featureTag },
            { "option", rb.Option },
            { "method", rb.Method },
            { "reverse_offsets", rb.ReverseOffsets },
            { "all_instances", rb.AllInstances },
            { "save_feature", null },
            { "tolerance", rb.Tolerance },
            { "first_offset", rb.FirstOffset },
            { "second_offset", rb.SecondOffset },
            { "angle", rb.Angle },
            { "edge_ids", rb.EdgeIds },
            { "edge_tags", rb.EdgeTags },
            { "rule_types", new string[] { rb.RuleType } },
            { "rule_edge_tags", rb.RuleEdgeTags },
            { "rule_edges_match_collector", true },
            { "feature_expressions", featureExpressions }
        };
    }

    private static List<Dictionary<string, object>> FeatureExpressions(Feature feature)
    {
        Expression[] values = feature.GetExpressions();
        if (values == null)
            throw new InvalidOperationException("NX returned no expression list for the chamfer.");
        List<Dictionary<string, object>> result = new List<Dictionary<string, object>>();
        foreach (Expression expression in values)
        {
            if (expression == null)
                throw new InvalidOperationException("NX returned an invalid chamfer expression.");
            Feature owner = expression.GetOwningFeature();
            Feature[] users = expression.GetUsingFeatures();
            if (users == null)
                throw new InvalidOperationException("NX returned no expression user list.");
            string[] userIds = new string[users.Length];
            string[] userTags = new string[users.Length];
            for (int i = 0; i < users.Length; i++)
            {
                if (users[i] == null)
                    throw new InvalidOperationException("NX returned an invalid expression user.");
                userIds[i] = users[i].JournalIdentifier;
                userTags[i] = users[i].Tag.ToString();
            }
            string exprName = String.IsNullOrEmpty(expression.Name)
                ? expression.Name
                : expression.Name.Normalize(NormalizationForm.FormC);
            result.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "id", expression.JournalIdentifier },
                { "tag", expression.Tag.ToString() },
                { "name", exprName },
                { "type", expression.Type },
                { "rhs", expression.RightHandSide },
                { "listed_by_feature_id", feature.JournalIdentifier },
                { "owner_feature_id", owner == null ? null : owner.JournalIdentifier },
                { "owner_feature_tag", owner == null ? null : owner.Tag.ToString() },
                { "user_feature_ids", userIds },
                { "user_feature_tags", userTags }
            });
        }
        result.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
        {
            string nameA = a.ContainsKey("name") ? a["name"] as string : null;
            string nameB = b.ContainsKey("name") ? b["name"] as string : null;
            int cmp = StringComparer.Ordinal.Compare(nameA, nameB);
            if (cmp != 0) return cmp;
            string idA = a.ContainsKey("id") ? a["id"] as string : null;
            string idB = b.ContainsKey("id") ? b["id"] as string : null;
            return StringComparer.Ordinal.Compare(idA, idB);
        });
        return result;
    }

    public static Dictionary<string, object> ToTagIndependentDefinition(Dictionary<string, object> raw)
    {
        if (raw == null) throw new ArgumentNullException("raw");
        string[] ids = raw.ContainsKey("edge_ids") ? raw["edge_ids"] as string[] : null;
        if (ids == null || ids.Length == 0)
            throw new InvalidOperationException("Existing chamfer edge identities are missing.");
        string[] sortedEdgeIds = new string[ids.Length];
        HashSet<string> seenNonEmpty = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < ids.Length; i++)
        {
            string id = ids[i] ?? String.Empty;
            if (!String.IsNullOrWhiteSpace(id) && !seenNonEmpty.Add(id))
                throw new InvalidOperationException("Existing chamfer edge identities are ambiguous.");
            sortedEdgeIds[i] = id;
        }
        Array.Sort(sortedEdgeIds, StringComparer.Ordinal);
        Dictionary<string, object> stable = new Dictionary<string, object>(StringComparer.Ordinal);
        stable.Add("edge_ids", sortedEdgeIds);
        string[] scalarKeys = new string[]
        {
            "feature_id", "option", "method", "reverse_offsets", "all_instances",
            "save_feature", "tolerance", "rule_types", "rule_edges_match_collector"
        };
        foreach (string key in scalarKeys)
        {
            if (raw.ContainsKey(key))
                stable.Add(key, raw[key]);
        }
        foreach (string key in new string[] { "first_offset", "second_offset", "angle" })
        {
            Dictionary<string, object> exp = raw[key] as Dictionary<string, object>;
            if (exp == null)
                throw new InvalidOperationException("Chamfer expression record is missing: " + key);
            stable.Add(key, new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "value", exp["value"] },
                { "units", exp["units"] },
                { "rhs", exp["rhs"] }
            });
        }
        return stable;
    }

    internal static Dictionary<string, object> CaptureTagIndependentChamferDefinitions(
        Part part, string excludedFeatureId)
    {
        return CaptureTagIndependentChamferDefinitions(part, excludedFeatureId, "M3_ANALYSIS_STATE_UNKNOWN");
    }

    internal static Dictionary<string, object> CaptureTagIndependentChamferDefinitions(
        Part part, string excludedFeatureId, string cleanupErrorCode)
    {
        string unknownCode = String.IsNullOrEmpty(cleanupErrorCode)
            ? "M3_ANALYSIS_STATE_UNKNOWN" : cleanupErrorCode;
        if (part == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Work Part is unavailable for chamfer definition capture");
        Feature[] features = part.Features.GetFeatures();
        if (features == null)
            throw new M2ModelException("MODEL_READ_FAILED",
                "feature history returned null while capturing existing chamfer definitions");

        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (Feature feature in features)
        {
            if (feature == null || !(feature is Chamfer)) continue;
            string currentId = feature.JournalIdentifier;
            if (!String.IsNullOrEmpty(excludedFeatureId) &&
                String.Equals(currentId, excludedFeatureId, StringComparison.Ordinal))
                continue;

            Dictionary<string, object> stable;
            try
            {
                Dictionary<string, object> raw = Read(part, feature, unknownCode);
                stable = ToTagIndependentDefinition(raw);
            }
            catch (Ug11ChamferBuilderCleanupException ex)
            {
                throw new M2ModelException(unknownCode,
                    "existing chamfer builder cleanup failed (" + ex.GetType().Name + ")");
            }
            catch (M2ModelException ex)
            {
                if (String.Equals(ex.Code, unknownCode, StringComparison.Ordinal) ||
                    String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                    String.Equals(ex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
                    throw new M2ModelException(unknownCode, ex.Message, ex.Diagnostics);
                throw new M2ModelException("UNSUPPORTED_CHAMFER_PRESERVATION",
                    "existing chamfer cannot be read (" + ex.Code + ")");
            }
            catch (Exception ex)
            {
                throw new M2ModelException("UNSUPPORTED_CHAMFER_PRESERVATION",
                    "existing chamfer cannot be read (" + ex.GetType().Name + ")");
            }

            string id = stable.ContainsKey("feature_id") ? stable["feature_id"] as string : null;
            if (String.IsNullOrEmpty(id) || result.ContainsKey(id))
                throw new M2ModelException("UNSUPPORTED_CHAMFER_PRESERVATION",
                    "chamfer feature IDs are not unique");
            result.Add(id, stable);
        }
        return result;
    }

    private static void Destroy(ChamferBuilder builder)
    {
        try { builder.Destroy(); }
        catch (Exception ex)
        {
            throw new Ug11ChamferBuilderCleanupException(
                "NX chamfer builder destruction failed; model state is unknown.", ex);
        }
    }
}
