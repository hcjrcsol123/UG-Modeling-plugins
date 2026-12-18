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

    internal static string SemanticProjection(Dictionary<string, object> view, out Dictionary<string, double?> volumes)
    {
        volumes = new Dictionary<string, double?>(StringComparer.Ordinal);
        Dictionary<string, object> stable = new Dictionary<string, object>(view, StringComparer.Ordinal);
        stable.Remove("revision_id");
        stable.Remove("revision_scope");
        stable.Remove("inventory_changed_since_previous_read");
        stable.Remove("read_effects");
        object sketches;
        if (view.TryGetValue("sketches", out sketches))
            stable["sketches"] = NormalizeSketchesForPreservation(sketches);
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

    internal static bool SketchesEqualIgnoringTransientPlaneIds(object beforeSketches, object afterSketches)
    {
        return SketchesEqualIgnoringTransientPlaneIds(beforeSketches, afterSketches, null);
    }

    internal static bool SketchesEqualIgnoringTransientPlaneIds(object beforeSketches, object afterSketches,
        Dictionary<string, string> afterToBeforePointJids)
    {
        return M2Json.CanonicalText(NormalizeSketchesForPreservation(beforeSketches)) ==
            M2Json.CanonicalText(NormalizeSketchesForPreservation(afterSketches, afterToBeforePointJids));
    }

    private static object NormalizeSketchesForPreservation(object sketches, Dictionary<string, string> pointJids = null)
    {
        var rows = sketches as List<object>;
        if (rows == null) return sketches;
        var result = new List<object>(rows);
        for (int i = 0; i < rows.Count; i++)
        {
            var sketch = rows[i] as Dictionary<string, object>;
            if (sketch == null) continue;
            object association, constraints;
            var copy = new Dictionary<string, object>(sketch, StringComparer.Ordinal);
            if (sketch.TryGetValue("support_association", out association))
                copy["support_association"] = StripTransientPlaneJournalId(association);
            if (pointJids != null && pointJids.Count > 0 && sketch.TryGetValue("constraints", out constraints) &&
                constraints is List<object>)
                copy["constraints"] = RemapConstraintPoints((List<object>)constraints, pointJids);
            result[i] = copy;
        }
        return result;
    }

    private static List<object> RemapConstraintPoints(List<object> constraints, Dictionary<string, string> pointJids)
    {
        var result = new List<object>(constraints);
        for (int i = 0; i < constraints.Count; i++)
        {
            var row = constraints[i] as Dictionary<string, object>;
            if (row == null) continue;
            var copy = new Dictionary<string, object>(row, StringComparer.Ordinal);
            object refs, key;
            if (row.TryGetValue("geometry_refs", out refs) && refs is List<object>)
                copy["geometry_refs"] = ((List<object>)refs).ConvertAll<object>(
                    item => item is string ? RemapPointReference((string)item, pointJids) : item);
            if (row.TryGetValue("semantic_key", out key) && key is string)
            {
                string[] segments = ((string)key).Split('|');
                for (int j = 0; j < segments.Length; j++)
                    segments[j] = RemapPointReference(segments[j], pointJids);
                copy["semantic_key"] = String.Join("|", segments);
            }
            result[i] = copy;
        }
        return result;
    }

    private static string RemapPointReference(string reference, Dictionary<string, string> pointJids)
    {
        int colon = reference.IndexOf(':');
        string jid = colon < 0 ? reference : reference.Substring(0, colon);
        string prior;
        if (!pointJids.TryGetValue(jid, out prior)) return reference;
        return colon < 0 ? prior : prior + reference.Substring(colon);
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
