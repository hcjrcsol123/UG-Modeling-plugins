using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NxSketchMcp.M2;
using Box = Ug11BoxEdgeSupport;

internal static class Ug11EdgeBlendSupport
{
    internal static M3EdgeBlendRequest NormalizeAndValidateRequest(M3EdgeBlendRequest source)
    {
        if (source == null ||
            String.IsNullOrWhiteSpace(source.RevisionId) || source.RevisionId.Length > 128 ||
            String.IsNullOrWhiteSpace(source.TargetBodyId) || source.TargetBodyId.Length > 4096 ||
            source.EdgeIds == null || source.EdgeIds.Length < 1 || source.EdgeIds.Length > 32 ||
            !Ug11P2ReadSupport.IsFinite(source.RadiusMm) || source.RadiusMm <= 0.0)
            throw new M2ModelException("INVALID_REQUEST", "invalid edge blend request");

        HashSet<string> unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in source.EdgeIds)
            if (String.IsNullOrWhiteSpace(id) || id.Length > 4096 || !unique.Add(id))
                throw new M2ModelException("INVALID_REQUEST", "edge IDs must be distinct nonempty strings");

        return new M3EdgeBlendRequest
        {
            RevisionId = source.RevisionId,
            TargetBodyId = source.TargetBodyId,
            EdgeIds = (string[])source.EdgeIds.Clone(),
            RadiusMm = source.RadiusMm,
            FeatureName = source.FeatureName
        };
    }

    internal static Edge[] ResolveTargetEdges(Part part, Body target, string[] edgeIds, out string[] edgeTags)
    {
        if (part == null || target == null || edgeIds == null || edgeIds.Length < 1 || edgeIds.Length > 32)
            throw new M2ModelException("INVALID_REQUEST", "invalid edge blend target or edge IDs");

        Edge[] allEdges = target.GetEdges();
        if (allEdges == null)
            throw new M2ModelException("UNSUPPORTED_EDGE_BLEND_GEOMETRY", "target body edges are unavailable");

        Dictionary<string, List<Edge>> byId = new Dictionary<string, List<Edge>>(StringComparer.Ordinal);
        foreach (Edge edge in allEdges)
        {
            if (edge == null || edge.IsOccurrence || edge.OwningPart == null ||
                !edge.OwningPart.Tag.Equals(part.Tag))
                continue;
            string id = edge.JournalIdentifier;
            if (String.IsNullOrEmpty(id))
                continue;
            List<Edge> bucket;
            if (!byId.TryGetValue(id, out bucket))
            {
                bucket = new List<Edge>(1);
                byId.Add(id, bucket);
            }
            bucket.Add(edge);
        }

        Edge[] resolved = new Edge[edgeIds.Length];
        edgeTags = new string[edgeIds.Length];
        HashSet<string> seenTags = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < edgeIds.Length; i++)
        {
            string requestedId = edgeIds[i];
            if (String.IsNullOrWhiteSpace(requestedId))
                throw new M2ModelException("INVALID_REQUEST", "edge IDs must be distinct nonempty strings");
            List<Edge> matches;
            if (!byId.TryGetValue(requestedId, out matches) || matches == null || matches.Count == 0)
                throw new M2ModelException(
                    "UNSUPPORTED_EDGE_BLEND_GEOMETRY",
                    string.Format(CultureInfo.InvariantCulture,
                        "requested edge ID '{0}' was not found on target body", requestedId));
            if (matches.Count != 1)
                throw new M2ModelException(
                    "UNSUPPORTED_EDGE_BLEND_GEOMETRY",
                    string.Format(CultureInfo.InvariantCulture,
                        "requested edge ID '{0}' is ambiguous on target body ({1} matches)",
                        requestedId, matches.Count));
            Edge edge = matches[0];
            string tag = edge.Tag.ToString();
            if (!seenTags.Add(tag))
                throw new M2ModelException(
                    "UNSUPPORTED_EDGE_BLEND_GEOMETRY",
                    string.Format(CultureInfo.InvariantCulture,
                        "requested edge ID '{0}' duplicates another selected edge", requestedId));
            resolved[i] = edge;
            edgeTags[i] = tag;
        }
        return resolved;
    }

    internal static bool F16DefinitionMatches(M3EdgeBlendRequest request, string[] expectedTags,
        Dictionary<string, object> definition)
    {
        if (request == null || request.EdgeIds == null || expectedTags == null || expectedTags.Length == 0 ||
            expectedTags.Length != request.EdgeIds.Length || definition == null)
            return false;

        // Read already proves one constant circular chainset and checks the dumb rule against the collector.
        // The committed input edges are suppressed. Compare their session Tags, independent of rule order.
        object tagsValue, radius, units, section;
        if (!definition.TryGetValue("edge_tags", out tagsValue) ||
            !definition.TryGetValue("radius_mm", out radius) || !(radius is double) ||
            !definition.TryGetValue("radius_units", out units) || !Object.Equals(units, "MilliMeter") ||
            !definition.TryGetValue("section", out section) || !Object.Equals(section, "Circular"))
            return false;
        string[] tags = tagsValue as string[];
        HashSet<string> expected = new HashSet<string>(expectedTags, StringComparer.Ordinal);
        return tags != null && tags.Length == expectedTags.Length && expected.Count == tags.Length &&
            expected.SetEquals(tags) && (double)radius > 0.0 && Box.Near((double)radius, request.RadiusMm);
    }

    internal static bool RawEdgeBlendDefinitionsEqual(Dictionary<string, object> a, Dictionary<string, object> b)
    {
        return a != null && b != null &&
            String.Equals(M2Json.CanonicalText(a), M2Json.CanonicalText(b), StringComparison.Ordinal);
    }

    internal static bool PreExistingEdgeBlendDefinitionsPreserved(
        Dictionary<string, object> before, Dictionary<string, object> after)
    {
        return EdgeBlendDefinitionsEqual(before, after, false);
    }

    internal static bool EdgeBlendDefinitionsEqual(Dictionary<string, object> a,
        Dictionary<string, object> b, bool allowPickHintShift)
    {
        if (!allowPickHintShift) return RawEdgeBlendDefinitionsEqual(a, b);
        if (a == null || b == null || a.Count != b.Count) return false;
        foreach (KeyValuePair<string, object> entry in a)
        {
            object other;
            if (!b.TryGetValue(entry.Key, out other) ||
                !SameDefinitionExceptPickHints(entry.Value, other, false))
                return false;
        }
        return true;
    }

    private static bool SameDefinitionExceptPickHints(object before, object after, bool downstream)
    {
        Dictionary<string, object> a = before as Dictionary<string, object>;
        Dictionary<string, object> b = after as Dictionary<string, object>;
        if (a == null || b == null) return false;
        // The factory sorts EdgeDumb IDs ordinally. Empty entries represent absorbed/suppressed edges.
        // Reopen permits only coordinate roundoff. Regeneration can move picks further if topology stays clear.
        List<string> idsA = Ug11BooleanSupport.ReadStringArrayOrList(a, "edge_ids");
        List<string> idsB = Ug11BooleanSupport.ReadStringArrayOrList(b, "edge_ids");
        if (idsA.Count == 0 || idsA.Count != idsB.Count) return false;

        int emptyCountA = 0;
        int emptyCountB = 0;
        List<string> nonEmptyA = new List<string>(idsA.Count);
        List<string> nonEmptyB = new List<string>(idsB.Count);
        for (int i = 0; i < idsA.Count; i++)
        {
            if (String.IsNullOrWhiteSpace(idsA[i])) emptyCountA++;
            else nonEmptyA.Add(idsA[i]);
            if (String.IsNullOrWhiteSpace(idsB[i])) emptyCountB++;
            else nonEmptyB.Add(idsB[i]);
        }
        if (emptyCountA != emptyCountB || nonEmptyA.Count != nonEmptyB.Count)
            return false;
        // Pair exact edge IDs first so pick-hint roundoff flipping ordinal sort order never false-fails SaveCopy.
        List<string> unmatchedA = new List<string>(nonEmptyA.Count);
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
        if (unmatchedA.Count > 0)
        {
            if (downstream && unmatchedA.Count > 1 &&
                (!Ug11P2ReadSupport.HasDistinctJournalTopologies(unmatchedA) ||
                 !Ug11P2ReadSupport.HasDistinctJournalTopologies(unmatchedB)))
                return false;
            for (int i = 0; i < unmatchedA.Count; i++)
            {
                string idA = unmatchedA[i];
                string prefixA = Box.ExtractEdgeTopologicalPrefix(idA);
                if (String.IsNullOrEmpty(prefixA))
                    return false;
                int matchIndex = -1;
                for (int j = 0; j < unmatchedB.Count; j++)
                {
                    string idB = unmatchedB[j];
                    bool matched;
                    if (downstream)
                    {
                        matched = Ug11P2ReadSupport.JournalIdentifiersSameTopology(idA, idB);
                    }
                    else
                    {
                        string prefixB = Box.ExtractEdgeTopologicalPrefix(idB);
                        matched = !String.IsNullOrEmpty(prefixB) &&
                            String.Equals(prefixA, prefixB, StringComparison.Ordinal) &&
                            Ug11P2ReadSupport.JournalIdentifiersNear(idA, idB);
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
            if (unmatchedB.Count != 0)
                return false;
        }

        // Normalize only checked fields on a copy. Formula, options and rule data remain exact.
        Dictionary<string, object> normalized = new Dictionary<string, object>(b, StringComparer.Ordinal);
        normalized["edge_ids"] = a["edge_ids"];
        foreach (string key in new string[] { "radius_mm", "tolerance" })
        {
            object left, right;
            if (!a.TryGetValue(key, out left) || !b.TryGetValue(key, out right) ||
                !(left is double) || !(right is double) ||
                !Ug11P2ReadSupport.NearlyEqualTol((double)left, (double)right, 1e-12))
                return false;
            normalized[key] = left;
        }
        return RawEdgeBlendDefinitionsEqual(a, normalized);
    }

    internal static bool PreExistingEdgeBlendDefinitionsPreservedForParameterEdit(
        Dictionary<string, object> before, Dictionary<string, object> after,
        HashSet<string> downstreamFeatureIds, out string failure)
    {
        failure = null;
        if (before == null || after == null)
            failure = "edge blend definition inventory is unavailable";
        else if (before.Count != after.Count)
            failure = "edge blend feature count changed during parameter edit";
        if (failure != null) return false;

        foreach (KeyValuePair<string, object> entry in before)
        {
            object current;
            if (!after.TryGetValue(entry.Key, out current))
                failure = "edge blend feature missing after parameter edit: " + entry.Key;
            else if (downstreamFeatureIds != null && downstreamFeatureIds.Contains(entry.Key))
            {
                if (!SameDefinitionExceptPickHints(entry.Value, current, true))
                    failure = "downstream edge blend parameters or options changed during parameter edit: " + entry.Key;
            }
            else if (!RawEdgeBlendDefinitionsEqual(entry.Value as Dictionary<string, object>,
                current as Dictionary<string, object>))
                failure = "non-downstream edge blend definition changed: " + entry.Key;
            if (failure != null) return false;
        }
        return true;
    }
}
