using System;
using System.Collections.Generic;
using NxSketchMcp.M2;

// NX mass-property integration can vary by a few floating-point ULPs between
// identical reads. Public measurements remain untouched. The inventory
// revision compares each volume against a retained baseline with a 1e-9 mm^3
// absolute plus 1e-12 relative tolerance. NX can also renumber transient
// sketch support planes when a feature creates a temporary plane.
internal static class Ug11InventoryRevision
{
    internal const double VolumeAbsoluteToleranceMm3 = 1e-9;
    internal const double VolumeRelativeTolerance = 1e-12;

    internal static string SemanticProjection(Dictionary<string, object> view, out Dictionary<string, double?> volumes,
        Dictionary<string, string> afterToBeforeEntityJids = null)
    {
        volumes = new Dictionary<string, double?>(StringComparer.Ordinal);
        Dictionary<string, object> stable = new Dictionary<string, object>(view, StringComparer.Ordinal);
        stable.Remove("revision_id");
        stable.Remove("revision_scope");
        stable.Remove("inventory_changed_since_previous_read");
        stable.Remove("read_effects");
        object features;
        if (afterToBeforeEntityJids != null && afterToBeforeEntityJids.Count > 0 && view.TryGetValue("features", out features))
            stable["features"] = NormalizeFeaturesForPreservation(features, afterToBeforeEntityJids);
        object sketches;
        if (view.TryGetValue("sketches", out sketches))
            stable["sketches"] = NormalizeSketchesForPreservation(sketches, afterToBeforeEntityJids);
        List<object> bodies = view["bodies"] as List<object>;
        if (bodies == null) throw new M2ModelException("MODEL_READ_FAILED", "body inventory is unavailable");
        List<object> stableBodies = new List<object>();
        foreach (object item in bodies)
        {
            Dictionary<string, object> body = item as Dictionary<string, object>;
            object rawTag, rawVolume;
            if (body == null || !body.TryGetValue("tag", out rawTag) || !(rawTag is string) ||
                !body.TryGetValue("volume_mm3", out rawVolume))
                throw new M2ModelException("MODEL_READ_FAILED", "body volume identity is unavailable");
            double? volume = null;
            if (rawVolume != null)
            {
                if (!(rawVolume is double) || Double.IsNaN((double)rawVolume) || Double.IsInfinity((double)rawVolume))
                    throw new M2ModelException("MODEL_READ_FAILED", "body volume is not finite");
                volume = (double)rawVolume;
            }
            string tag = (string)rawTag;
            if (String.IsNullOrEmpty(tag) || volumes.ContainsKey(tag))
                throw new M2ModelException("MODEL_READ_FAILED", "body volume identity is ambiguous");
            volumes.Add(tag, volume);
            Dictionary<string, object> stableBody = new Dictionary<string, object>(body, StringComparer.Ordinal);
            stableBody["volume_mm3"] = null;
            stableBodies.Add(stableBody);
        }
        stable["bodies"] = stableBodies;
        return M2Json.CanonicalText(stable);
    }

    internal static bool SketchesEqualIgnoringTransientPlaneIds(object beforeSketches, object afterSketches,
        Dictionary<string, string> afterToBeforeEntityJids = null)
    {
        return M2Json.CanonicalText(NormalizeSketchesForPreservation(beforeSketches)) ==
            M2Json.CanonicalText(NormalizeSketchesForPreservation(afterSketches, afterToBeforeEntityJids));
    }

    private static object NormalizeFeaturesForPreservation(object features, Dictionary<string, string> entityJids)
    {
        var rows = features as List<object>;
        if (rows == null) return features;
        var result = new List<object>(rows.Count);
        for (int i = 0; i < rows.Count; i++)
        {
            var feature = rows[i] as Dictionary<string, object>;
            if (feature == null)
            {
                result.Add(rows[i]);
                continue;
            }
            object datumObj;
            if (feature.TryGetValue("datum_plane", out datumObj) && datumObj is Dictionary<string, object>)
            {
                var copy = new Dictionary<string, object>(feature, StringComparer.Ordinal);
                copy["datum_plane"] = RemapDatumPlaneRefs((Dictionary<string, object>)datumObj, entityJids);
                result.Add(copy);
            }
            else
            {
                result.Add(feature);
            }
        }
        return result;
    }

    private static Dictionary<string, object> RemapDatumPlaneRefs(Dictionary<string, object> datumPlane,
        Dictionary<string, string> entityJids)
    {
        var copy = new Dictionary<string, object>(datumPlane, StringComparer.Ordinal);
        string[] singleKeys = new string[] { "axis_line_id", "line1_id", "line2_id" };
        for (int i = 0; i < singleKeys.Length; i++)
        {
            object val;
            if (copy.TryGetValue(singleKeys[i], out val))
            {
                string jid = val as string;
                string mapped;
                if (!String.IsNullOrEmpty(jid) && entityJids.TryGetValue(jid, out mapped))
                    copy[singleKeys[i]] = mapped;
            }
        }
        string[] listKeys = new string[] { "native_geometry_line_ids", "native_geometry_ids" };
        for (int i = 0; i < listKeys.Length; i++)
        {
            object val;
            if (copy.TryGetValue(listKeys[i], out val) && val is List<object>)
            {
                var source = (List<object>)val;
                var remapped = new List<object>(source.Count);
                for (int j = 0; j < source.Count; j++)
                {
                    string jid = source[j] as string;
                    string mapped;
                    if (!String.IsNullOrEmpty(jid) && entityJids.TryGetValue(jid, out mapped))
                        remapped.Add(mapped);
                    else
                        remapped.Add(source[j]);
                }
                copy[listKeys[i]] = remapped;
            }
        }
        return copy;
    }

    private static object NormalizeSketchesForPreservation(object sketches,
        Dictionary<string, string> afterToBeforeEntityJids = null)
    {
        var rows = sketches as List<object>;
        if (rows == null) return sketches;
        bool hasRemap = afterToBeforeEntityJids != null && afterToBeforeEntityJids.Count > 0;
        var result = new List<object>(rows);
        for (int i = 0; i < rows.Count; i++)
        {
            var sketch = rows[i] as Dictionary<string, object>;
            if (sketch == null) continue;
            object association, geometry, constraints;
            var copy = new Dictionary<string, object>(sketch, StringComparer.Ordinal);
            if (sketch.TryGetValue("support_association", out association))
            {
                object normalizedAssociation = StripTransientPlaneJournalId(association);
                if (hasRemap && normalizedAssociation is Dictionary<string, object>)
                {
                    var assocDict = (Dictionary<string, object>)normalizedAssociation;
                    object datumObj;
                    if (assocDict.TryGetValue("datum_plane", out datumObj) && datumObj is Dictionary<string, object>)
                        assocDict["datum_plane"] = RemapDatumPlaneRefs((Dictionary<string, object>)datumObj, afterToBeforeEntityJids);
                }
                copy["support_association"] = normalizedAssociation;
            }
            if (hasRemap && sketch.TryGetValue("geometry", out geometry) && geometry is List<object>)
                copy["geometry"] = RemapSketchGeometry((List<object>)geometry, afterToBeforeEntityJids);
            if (hasRemap && sketch.TryGetValue("constraints", out constraints) && constraints is List<object>)
                copy["constraints"] = RemapConstraintPoints((List<object>)constraints, afterToBeforeEntityJids);
            result[i] = copy;
        }
        return result;
    }

    private static List<object> RemapSketchGeometry(List<object> geometry, Dictionary<string, string> entityJids)
    {
        var result = new List<object>(geometry.Count);
        for (int i = 0; i < geometry.Count; i++)
        {
            var row = geometry[i] as Dictionary<string, object>;
            if (row == null)
            {
                result.Add(geometry[i]);
                continue;
            }
            var copy = new Dictionary<string, object>(row, StringComparer.Ordinal);
            object rawJid;
            if (row.TryGetValue("journal_id", out rawJid) && rawJid is string)
            {
                string prior;
                if (entityJids.TryGetValue((string)rawJid, out prior))
                    copy["journal_id"] = prior;
            }
            result.Add(copy);
        }
        result.Sort(delegate(object a, object b)
        {
            var dictA = a as Dictionary<string, object>;
            var dictB = b as Dictionary<string, object>;
            object rawA = null, rawB = null;
            string jidA = dictA != null && dictA.TryGetValue("journal_id", out rawA) ? rawA as string : null;
            string jidB = dictB != null && dictB.TryGetValue("journal_id", out rawB) ? rawB as string : null;
            return String.CompareOrdinal(jidA, jidB);
        });
        return result;
    }

    private static List<object> RemapConstraintPoints(List<object> constraints, Dictionary<string, string> entityJids)
    {
        var result = new List<object>(constraints.Count);
        for (int i = 0; i < constraints.Count; i++)
        {
            var row = constraints[i] as Dictionary<string, object>;
            if (row == null)
            {
                result.Add(constraints[i]);
                continue;
            }
            var copy = new Dictionary<string, object>(row, StringComparer.Ordinal);
            List<string> sortedRefs = null;
            object refs, key;
            if (row.TryGetValue("geometry_refs", out refs) && refs is List<object>)
            {
                var rawRefs = (List<object>)refs;
                bool allStrings = true;
                var remappedStrings = new List<string>(rawRefs.Count);
                for (int j = 0; j < rawRefs.Count; j++)
                {
                    string itemStr = rawRefs[j] as string;
                    if (itemStr == null)
                    {
                        allStrings = false;
                        break;
                    }
                    remappedStrings.Add(RemapPointReference(itemStr, entityJids));
                }
                if (allStrings)
                {
                    remappedStrings.Sort(StringComparer.Ordinal);
                    sortedRefs = remappedStrings;
                    var remappedObjects = new List<object>(remappedStrings.Count);
                    for (int j = 0; j < remappedStrings.Count; j++)
                        remappedObjects.Add(remappedStrings[j]);
                    copy["geometry_refs"] = remappedObjects;
                }
                else
                {
                    copy["geometry_refs"] = rawRefs.ConvertAll<object>(
                        delegate(object item) { return item is string ? RemapPointReference((string)item, entityJids) : item; });
                }
            }
            if (row.TryGetValue("semantic_key", out key) && key is string)
            {
                string keyText = (string)key;
                if (keyText.IndexOf("|UNSUPPORTED|", StringComparison.Ordinal) < 0)
                {
                    string rebuilt = RebuildConstraintSemanticKey(copy, sortedRefs);
                    if (rebuilt != null)
                    {
                        copy["semantic_key"] = rebuilt;
                    }
                    else
                    {
                        string[] segments = keyText.Split('|');
                        for (int j = 0; j < segments.Length; j++)
                            segments[j] = RemapPointReference(segments[j], entityJids);
                        copy["semantic_key"] = String.Join("|", segments);
                    }
                }
            }
            result.Add(copy);
        }
        return result;
    }

    private static string RebuildConstraintSemanticKey(Dictionary<string, object> row, List<string> sortedRefs)
    {
        if (row == null || sortedRefs == null) return null;
        object typeObj, classObj;
        if (!row.TryGetValue("constraint_type", out typeObj) || !(typeObj is string)) return null;
        if (!row.TryGetValue("class", out classObj) || !(classObj is string)) return null;
        string constraintType = (string)typeObj;
        string constraintClass = (string)classObj;
        string joinedRefs = String.Join("|", sortedRefs.ToArray());
        if (String.Equals(constraintClass, "GEOMETRIC", StringComparison.Ordinal))
            return constraintType + "|" + joinedRefs;
        if (String.Equals(constraintClass, "DIMENSIONAL", StringComparison.Ordinal))
        {
            object exprObj = null, valueObj = null;
            row.TryGetValue("expression_name", out exprObj);
            row.TryGetValue("value", out valueObj);
            string exprName = exprObj as string;
            string dimValue = valueObj as string;
            return constraintType + "|" + joinedRefs + "|" +
                (exprName ?? String.Empty) + "|" + (dimValue ?? String.Empty);
        }
        return null;
    }

    private static string RemapPointReference(string reference, Dictionary<string, string> entityJids)
    {
        if (String.IsNullOrEmpty(reference)) return reference;
        string prior;
        if (entityJids.TryGetValue(reference, out prior)) return prior;
        int colon = reference.LastIndexOf(':');
        if (colon < 0) return reference;
        string jid = reference.Substring(0, colon);
        if (!entityJids.TryGetValue(jid, out prior)) return reference;
        return prior + reference.Substring(colon);
    }

    internal static object StripTransientPlaneJournalId(object supportAssociation)
    {
        var association = supportAssociation as Dictionary<string, object>;
        if (association == null) return supportAssociation;
        var copy = new Dictionary<string, object>(association, StringComparer.Ordinal);
        copy.Remove("plane_journal_id");
        object native;
        if (copy.TryGetValue("native_readback", out native) && native is Dictionary<string, object>)
        {
            var readback = new Dictionary<string, object>((Dictionary<string, object>)native, StringComparer.Ordinal);
            readback.Remove("plane_journal_id");
            copy["native_readback"] = readback;
        }
        return copy;
    }

    internal static bool VolumesEqual(Dictionary<string, double?> baseline, Dictionary<string, double?> current)
    {
        if (baseline == null || current == null || baseline.Count != current.Count) return false;
        foreach (KeyValuePair<string, double?> item in baseline)
        {
            double? value;
            if (!current.TryGetValue(item.Key, out value) || item.Value.HasValue != value.HasValue) return false;
            if (!item.Value.HasValue) continue;
            double a = item.Value.Value, b = value.Value;
            if (Double.IsNaN(a) || Double.IsInfinity(a) || Double.IsNaN(b) || Double.IsInfinity(b)) return false;
            double limit = VolumeAbsoluteToleranceMm3 + VolumeRelativeTolerance * Math.Max(Math.Abs(a), Math.Abs(b));
            if (Math.Abs(a - b) > limit) return false;
        }
        return true;
    }
}
