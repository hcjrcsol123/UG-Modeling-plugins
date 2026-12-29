using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NxSketchMcp.M2;

internal static class Ug11ChamferSupport
{
    internal const int MinEdgeCount = 1;
    internal const int MaxEdgeCount = 32;

    internal static M3ChamferRequest NormalizeAndValidateRequest(M3ChamferRequest source)
    {
        if (source == null ||
            String.IsNullOrWhiteSpace(source.RevisionId) || source.RevisionId.Length > 128 ||
            String.IsNullOrWhiteSpace(source.TargetBodyId) || source.TargetBodyId.Length > 4096 ||
            source.EdgeIds == null || source.EdgeIds.Length < MinEdgeCount || source.EdgeIds.Length > MaxEdgeCount ||
            !Ug11P2ReadSupport.IsFinite(source.DistanceMm) || source.DistanceMm <= 0.0 ||
            (source.Mode != "equal_distance" && source.Mode != "two_distances" && source.Mode != "distance_angle") ||
            (source.Mode == "two_distances" && (!Ug11P2ReadSupport.IsFinite(source.SecondDistanceMm) || source.SecondDistanceMm <= 0.0)) ||
            (source.Mode == "distance_angle" && (!Ug11P2ReadSupport.IsFinite(source.AngleDeg) || source.AngleDeg <= 0.0 || source.AngleDeg >= 90.0)))
            throw new M2ModelException("INVALID_REQUEST", "invalid chamfer request");

        string referenceAxis = String.IsNullOrEmpty(source.ReferenceAxis) ? null : source.ReferenceAxis;
        if (referenceAxis != null && referenceAxis != "x" && referenceAxis != "y" && referenceAxis != "z")
            throw new M2ModelException("INVALID_REQUEST", "reference_axis must be x, y or z when specified");

        HashSet<string> unique = new HashSet<string>(StringComparer.Ordinal);
        string[] normalizedEdges = new string[source.EdgeIds.Length];
        for (int i = 0; i < source.EdgeIds.Length; i++)
        {
            string id = source.EdgeIds[i];
            if (String.IsNullOrWhiteSpace(id) || id.Length > 4096 || !unique.Add(id))
                throw new M2ModelException("INVALID_REQUEST", "edge IDs must be distinct nonempty strings");
            normalizedEdges[i] = id;
        }

        double second = ComputeSecondOffsetMm(source.Mode, source.DistanceMm, source.SecondDistanceMm, source.AngleDeg);
        if (!Ug11P2ReadSupport.IsFinite(second) || second <= 0.0)
            throw new M2ModelException("INVALID_REQUEST", "invalid chamfer second offset");

        return new M3ChamferRequest
        {
            RevisionId = source.RevisionId,
            TargetBodyId = source.TargetBodyId,
            EdgeIds = normalizedEdges,
            DistanceMm = Ug11P2ReadSupport.CleanZero(source.DistanceMm),
            Mode = source.Mode,
            ReferenceAxis = referenceAxis,
            SecondDistanceMm = source.Mode == "two_distances" ? Ug11P2ReadSupport.CleanZero(source.SecondDistanceMm) : 0.0,
            AngleDeg = source.Mode == "distance_angle" ? Ug11P2ReadSupport.CleanZero(source.AngleDeg) : 0.0,
            FeatureName = source.FeatureName
        };
    }

    internal static M3ChamferRequest CloneRequest(M3ChamferRequest source)
    {
        if (source == null) return null;
        return new M3ChamferRequest
        {
            RevisionId = source.RevisionId,
            TargetBodyId = source.TargetBodyId,
            EdgeIds = source.EdgeIds == null ? null : (string[])source.EdgeIds.Clone(),
            DistanceMm = source.DistanceMm,
            Mode = source.Mode,
            ReferenceAxis = source.ReferenceAxis,
            SecondDistanceMm = source.SecondDistanceMm,
            AngleDeg = source.AngleDeg,
            FeatureName = source.FeatureName
        };
    }

    internal static double ComputeSecondOffsetMm(string mode, double distanceMm, double secondDistanceMm, double angleDeg)
    {
        if (mode == "equal_distance") return distanceMm;
        if (mode == "two_distances") return secondDistanceMm;
        return distanceMm * Math.Tan(angleDeg * Math.PI / 180.0);
    }

    internal static Edge[] ResolveTargetEdges(Body body, Part owningPart, string[] edgeIds, out string[] edgeTags)
    {
        if (body == null || body.IsOccurrence || !body.IsSolidBody)
            throw new M2ModelException("UNSUPPORTED_BODY", "target must be a solid body");
        if (owningPart == null || body.OwningPart == null || !body.OwningPart.Tag.Equals(owningPart.Tag))
            throw new M2ModelException("UNSUPPORTED_BODY", "target body is not owned by the work part");
        if (edgeIds == null || edgeIds.Length < MinEdgeCount || edgeIds.Length > MaxEdgeCount)
            throw new M2ModelException("INVALID_REQUEST", "edge_ids must contain 1 to 32 distinct edge IDs");

        Edge[] bodyEdges = body.GetEdges();
        if (bodyEdges == null || bodyEdges.Length == 0)
            throw new M2ModelException("EDGE_NOT_FOUND", "target body has no edges");

        Dictionary<string, List<Edge>> byId = new Dictionary<string, List<Edge>>(StringComparer.Ordinal);
        for (int i = 0; i < bodyEdges.Length; i++)
        {
            Edge edge = bodyEdges[i];
            if (edge == null) continue;
            string journalId = edge.JournalIdentifier;
            if (String.IsNullOrWhiteSpace(journalId)) continue;
            List<Edge> matches;
            if (!byId.TryGetValue(journalId, out matches))
            {
                matches = new List<Edge>();
                byId.Add(journalId, matches);
            }
            matches.Add(edge);
        }

        Edge[] resolved = new Edge[edgeIds.Length];
        edgeTags = new string[edgeIds.Length];
        HashSet<string> seenTags = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < edgeIds.Length; i++)
        {
            string requestedId = edgeIds[i];
            List<Edge> matches;
            if (String.IsNullOrWhiteSpace(requestedId) || !byId.TryGetValue(requestedId, out matches) || matches.Count == 0)
                throw new M2ModelException(
                    "EDGE_NOT_FOUND",
                    String.Format(CultureInfo.InvariantCulture, "edge ID not found on target body: {0}", requestedId));
            if (matches.Count != 1)
                throw new M2ModelException(
                    "AMBIGUOUS_EDGE",
                    String.Format(CultureInfo.InvariantCulture, "edge ID is ambiguous on target body: {0}", requestedId));
            Edge edge = matches[0];
            if (edge.IsOccurrence || edge.OwningPart == null || !edge.OwningPart.Tag.Equals(owningPart.Tag))
                throw new M2ModelException("INVALID_REQUEST", "selected edge must be owned by the work part");
            string tagText = edge.Tag.ToString();
            if (!seenTags.Add(tagText))
                throw new M2ModelException("INVALID_REQUEST", "edge IDs must resolve to distinct edges");
            resolved[i] = edge;
            edgeTags[i] = tagText;
        }
        return resolved;
    }

    internal static Edge[] ResolveTargetEdgesByTag(Body body, string[] expectedEdgeTags)
    {
        if (body == null || body.IsOccurrence || !body.IsSolidBody ||
            expectedEdgeTags == null || expectedEdgeTags.Length < MinEdgeCount || expectedEdgeTags.Length > MaxEdgeCount)
            throw new M2ModelException("STALE_GEOMETRY", "target chamfer body or edge list is unavailable");

        Edge[] bodyEdges = body.GetEdges();
        if (bodyEdges == null || bodyEdges.Length == 0)
            throw new M2ModelException("STALE_GEOMETRY", "target chamfer body has no live edges");

        Dictionary<string, Edge> byTag = new Dictionary<string, Edge>(StringComparer.Ordinal);
        for (int i = 0; i < bodyEdges.Length; i++)
        {
            Edge edge = bodyEdges[i];
            if (edge == null) continue;
            string tagText = edge.Tag.ToString();
            if (!byTag.ContainsKey(tagText))
                byTag.Add(tagText, edge);
        }

        Edge[] resolved = new Edge[expectedEdgeTags.Length];
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < expectedEdgeTags.Length; i++)
        {
            string expectedTag = expectedEdgeTags[i];
            Edge edge;
            if (String.IsNullOrEmpty(expectedTag) || !seen.Add(expectedTag) || !byTag.TryGetValue(expectedTag, out edge))
                throw new M2ModelException("STALE_GEOMETRY", "target chamfer edge no longer resolves on the target body");
            resolved[i] = edge;
        }
        return resolved;
    }

    internal static bool ChamferDefinitionMatches(
        M3ChamferRequest request,
        string[] expectedEdgeTags,
        bool expectedReverse,
        Dictionary<string, object> d)
    {
        if (request == null || expectedEdgeTags == null || expectedEdgeTags.Length == 0 || d == null)
            return false;
        string[] tags = d.ContainsKey("edge_tags") ? d["edge_tags"] as string[] : null;
        if (tags == null || tags.Length != expectedEdgeTags.Length)
            return false;
        HashSet<string> expectedTagSet = new HashSet<string>(expectedEdgeTags, StringComparer.Ordinal);
        if (expectedTagSet.Count != tags.Length || !expectedTagSet.SetEquals(tags))
            return false;

        string expectedOption = request.Mode == "equal_distance"
            ? "SymmetricOffsets"
            : request.Mode == "two_distances" ? "TwoOffsets" : "OffsetAndAngle";
        Dictionary<string, object> first = d.ContainsKey("first_offset") ? d["first_offset"] as Dictionary<string, object> : null;
        Dictionary<string, object> second = d.ContainsKey("second_offset") ? d["second_offset"] as Dictionary<string, object> : null;
        Dictionary<string, object> angle = d.ContainsKey("angle") ? d["angle"] as Dictionary<string, object> : null;
        if (first == null || second == null || angle == null)
            return false;

        double expectedSecond = ComputeSecondOffsetMm(request.Mode, request.DistanceMm, request.SecondDistanceMm, request.AngleDeg);
        if (!(first["value"] is double) || !(second["value"] is double) || !(angle["value"] is double))
            return false;
        double firstValue = (double)first["value"];
        double secondValue = (double)second["value"];
        double angleValue = (double)angle["value"];
        double firstTol = Math.Max(1e-6, Math.Abs(request.DistanceMm) * 1e-7);
        double secondTol = Math.Max(1e-6, Math.Abs(expectedSecond) * 1e-6);

        return Object.Equals(d["option"], expectedOption) &&
            Object.Equals(d["method"], "EdgesAlongFaces") &&
            Object.Equals(d["reverse_offsets"], expectedReverse) &&
            Object.Equals(d["all_instances"], false) &&
            Object.Equals(first["units"], "MilliMeter") &&
            Object.Equals(second["units"], "MilliMeter") &&
            Object.Equals(angle["units"], "Degrees") &&
            Ug11P2ReadSupport.IsFinite(firstValue) && Math.Abs(firstValue - request.DistanceMm) <= firstTol &&
            Ug11P2ReadSupport.IsFinite(secondValue) && Math.Abs(secondValue - expectedSecond) <= secondTol &&
            (request.Mode != "distance_angle" || (Ug11P2ReadSupport.IsFinite(angleValue) && Math.Abs(angleValue - request.AngleDeg) < 1e-6));
    }

    internal static bool RawChamferDefinitionsEqual(Dictionary<string, object> a, Dictionary<string, object> b)
    {
        return a != null && b != null &&
            String.Equals(M2Json.CanonicalText(a), M2Json.CanonicalText(b), StringComparison.Ordinal);
    }

    internal static bool ChamferDefinitionsEqual(
        Dictionary<string, object> a,
        Dictionary<string, object> b,
        bool allowPickHintShift)
    {
        if (a == null || b == null) return false;
        if (!allowPickHintShift)
            return String.Equals(M2Json.CanonicalText(a), M2Json.CanonicalText(b), StringComparison.Ordinal);
        if (a.Count != b.Count) return false;
        foreach (KeyValuePair<string, object> entry in a)
        {
            object otherVal;
            if (!b.TryGetValue(entry.Key, out otherVal)) return false;
            Dictionary<string, object> defA = entry.Value as Dictionary<string, object>;
            Dictionary<string, object> defB = otherVal as Dictionary<string, object>;
            if (defA == null || defB == null || !TagIndependentChamferEqual(defA, defB, true, false))
                return false;
        }
        return true;
    }

    internal static string ExtractEdgeTopologicalPrefix(string edgeId)
    {
        return Ug11BoxEdgeSupport.ExtractEdgeTopologicalPrefix(edgeId);
    }

    internal static bool PreExistingChamferDefinitionsPreservedForParameterEdit(
        Dictionary<string, object> before,
        Dictionary<string, object> after,
        HashSet<string> downstreamFeatureIds,
        out string failure)
    {
        failure = null;
        if (before == null || after == null)
        {
            failure = "chamfer definition inventory is unavailable";
            return false;
        }
        if (before.Count != after.Count)
        {
            failure = "chamfer feature count changed during parameter edit";
            return false;
        }
        foreach (KeyValuePair<string, object> entry in before)
        {
            object afterObj;
            if (!after.TryGetValue(entry.Key, out afterObj))
            {
                failure = "chamfer feature missing after parameter edit: " + entry.Key;
                return false;
            }
            bool isDownstream = downstreamFeatureIds != null && downstreamFeatureIds.Contains(entry.Key);
            if (!isDownstream)
            {
                if (!String.Equals(M2Json.CanonicalText(entry.Value), M2Json.CanonicalText(afterObj), StringComparison.Ordinal))
                {
                    failure = "non-downstream chamfer definition changed: " + entry.Key;
                    return false;
                }
            }
            else
            {
                Dictionary<string, object> defBefore = entry.Value as Dictionary<string, object>;
                Dictionary<string, object> defAfter = afterObj as Dictionary<string, object>;
                if (defBefore == null || defAfter == null ||
                    !TagIndependentChamferEqual(defBefore, defAfter, false, true))
                {
                    failure = "downstream chamfer parameters or options changed during parameter edit: " + entry.Key;
                    return false;
                }
            }
        }
        return true;
    }

    private static bool EdgeListsMatch(
        List<string> edgesA,
        List<string> edgesB,
        bool allowPickHintShift,
        bool allowDownstreamPickHintChange)
    {
        if (edgesA.Count == 0 || edgesA.Count != edgesB.Count)
            return false;

        int emptyCountA = 0;
        int emptyCountB = 0;
        List<string> nonEmptyA = new List<string>(edgesA.Count);
        List<string> nonEmptyB = new List<string>(edgesB.Count);
        for (int i = 0; i < edgesA.Count; i++)
        {
            if (String.IsNullOrWhiteSpace(edgesA[i])) emptyCountA++;
            else nonEmptyA.Add(edgesA[i]);
            if (String.IsNullOrWhiteSpace(edgesB[i])) emptyCountB++;
            else nonEmptyB.Add(edgesB[i]);
        }
        if (emptyCountA != emptyCountB || nonEmptyA.Count != nonEmptyB.Count)
            return false;
        if (nonEmptyA.Count == 0)
            return true;

        nonEmptyA.Sort(StringComparer.Ordinal);
        nonEmptyB.Sort(StringComparer.Ordinal);

        // First pair exact edge IDs so identical non-box / multi-edge journal IDs always match.
        List<string> unmatchedA = new List<string>();
        List<string> unmatchedB = new List<string>(nonEmptyB);
        for (int i = 0; i < nonEmptyA.Count; i++)
        {
            string candidate = nonEmptyA[i];
            int exactIndex = unmatchedB.IndexOf(candidate);
            if (exactIndex >= 0)
                unmatchedB.RemoveAt(exactIndex);
            else
                unmatchedA.Add(candidate);
        }
        if (unmatchedA.Count == 0)
            return true;
        if (!allowPickHintShift && !allowDownstreamPickHintChange)
            return false;
        if (allowDownstreamPickHintChange && unmatchedA.Count > 1 &&
            (!Ug11P2ReadSupport.HasDistinctJournalTopologies(unmatchedA) ||
             !Ug11P2ReadSupport.HasDistinctJournalTopologies(unmatchedB)))
            return false;

        for (int i = 0; i < unmatchedA.Count; i++)
        {
            string idA = unmatchedA[i];
            string prefixA = ExtractEdgeTopologicalPrefix(idA);
            if (String.IsNullOrEmpty(prefixA))
                return false;
            int matchIndex = -1;
            for (int j = 0; j < unmatchedB.Count; j++)
            {
                string idB = unmatchedB[j];
                bool matched;
                if (allowPickHintShift)
                {
                    string prefixB = ExtractEdgeTopologicalPrefix(idB);
                    matched = !String.IsNullOrEmpty(prefixB) &&
                        String.Equals(prefixA, prefixB, StringComparison.Ordinal) &&
                        Ug11P2ReadSupport.JournalIdentifiersNear(idA, idB);
                }
                else
                {
                    matched = Ug11P2ReadSupport.JournalIdentifiersSameTopology(idA, idB);
                }
                if (matched)
                {
                    matchIndex = j;
                    break;
                }
            }
            if (matchIndex < 0)
                return false;
            unmatchedB.RemoveAt(matchIndex);
        }
        return unmatchedB.Count == 0;
    }

    private static bool TagIndependentChamferEqual(
        Dictionary<string, object> a,
        Dictionary<string, object> b,
        bool allowPickHintShift,
        bool allowDownstreamPickHintChange)
    {
        if (a == null || b == null) return false;
        string[] exactKeys = new string[]
        {
            "feature_id", "option", "method", "reverse_offsets", "all_instances",
            "save_feature", "rule_edges_match_collector"
        };
        foreach (string key in exactKeys)
        {
            object va, vb;
            bool ha = a.TryGetValue(key, out va);
            bool hb = b.TryGetValue(key, out vb);
            if (ha != hb || !Object.Equals(va, vb)) return false;
        }

        object tolA, tolB;
        if (!a.TryGetValue("tolerance", out tolA) || !b.TryGetValue("tolerance", out tolB) ||
            !(tolA is double) || !(tolB is double) ||
            !Ug11P2ReadSupport.NearlyEqualTol((double)tolA, (double)tolB, 1e-12))
            return false;

        List<string> rulesA = Ug11BooleanSupport.ReadStringArrayOrList(a, "rule_types");
        List<string> rulesB = Ug11BooleanSupport.ReadStringArrayOrList(b, "rule_types");
        if (!Ug11P2ReadSupport.StringListsEqual(rulesA, rulesB))
            return false;

        List<string> edgesA = Ug11BooleanSupport.ReadStringArrayOrList(a, "edge_ids");
        List<string> edgesB = Ug11BooleanSupport.ReadStringArrayOrList(b, "edge_ids");
        if (!EdgeListsMatch(edgesA, edgesB, allowPickHintShift, allowDownstreamPickHintChange))
            return false;

        foreach (string expKey in new string[] { "first_offset", "second_offset", "angle" })
        {
            Dictionary<string, object> ea = a.ContainsKey(expKey) ? a[expKey] as Dictionary<string, object> : null;
            Dictionary<string, object> eb = b.ContainsKey(expKey) ? b[expKey] as Dictionary<string, object> : null;
            if (ea == null || eb == null) return false;
            if (!Object.Equals(ea["units"], eb["units"])) return false;
            if (!(ea["value"] is double) || !(eb["value"] is double) ||
                !Ug11P2ReadSupport.NearlyEqual((double)ea["value"], (double)eb["value"]))
                return false;
            string rhsA = ea["rhs"] as string;
            string rhsB = eb["rhs"] as string;
            double da, db;
            if (Double.TryParse(rhsA, NumberStyles.Float, CultureInfo.InvariantCulture, out da) &&
                Double.TryParse(rhsB, NumberStyles.Float, CultureInfo.InvariantCulture, out db))
            {
                if (!Ug11P2ReadSupport.NearlyEqual(da, db)) return false;
            }
            else if (!String.Equals(rhsA, rhsB, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }
}
