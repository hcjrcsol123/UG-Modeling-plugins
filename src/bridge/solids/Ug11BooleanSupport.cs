using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NxSketchMcp.M2;

internal static class Ug11BooleanSupport
{
    internal const double MachineEpsilon = 2.2204460492503131e-16;
    internal const double BoundedRoundoffMultiplier = 64.0;
    private const int MaxDetailedRoundoffDifferences = 512;
    private const string HelicalBooleanAttribute = "M7_NATIVE_HELICAL_BOOLEAN";

    internal static bool BooleanMeasureValueEqual(double expected, double actual, bool allowBoundedRoundoff)
    {
        double delta, tolerance;
        return BooleanMeasureValueEqual(expected, actual, allowBoundedRoundoff, out delta, out tolerance);
    }

    internal static bool BooleanMeasureValueEqual(double expected, double actual, bool allowBoundedRoundoff,
        out double delta, out double tolerance)
    {
        delta = Double.NaN;
        tolerance = Double.NaN;
        if (!Ug11P2ReadSupport.IsFinite(expected) || !Ug11P2ReadSupport.IsFinite(actual))
            return false;
        double a = expected == 0.0 ? 0.0 : expected;
        double b = actual == 0.0 ? 0.0 : actual;
        if (!allowBoundedRoundoff)
        {
            delta = Math.Abs(a - b);
            tolerance = 0.0;
            return a == b;
        }
        delta = Math.Abs(a - b);
        double scale = Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b)));
        tolerance = BoundedRoundoffMultiplier * MachineEpsilon * scale;
        return Ug11P2ReadSupport.IsFinite(delta) && Ug11P2ReadSupport.IsFinite(tolerance) && delta <= tolerance;
    }

    internal static HashSet<string> BodyMeasureTagSet(List<Ug11BodyMeasure> bodies)
    {
        HashSet<string> tags = new HashSet<string>(StringComparer.Ordinal);
        if (bodies != null)
        {
            foreach (Ug11BodyMeasure body in bodies)
            {
                if (body != null && !String.IsNullOrEmpty(body.TagText))
                    tags.Add(body.TagText);
            }
        }
        return tags;
    }

    internal static bool BooleanBodyMeasuresEqual(
        List<Ug11BodyMeasure> expected,
        List<Ug11BodyMeasure> actual,
        HashSet<string> affectedBodyTags,
        bool allowFreshVerifyRoundoff,
        out Dictionary<string, object> evidence)
    {
        List<object> beforeRecs = Ug11ExtrudeSupport.BodyMeasureRecords(expected, null);
        List<object> afterRecs = Ug11ExtrudeSupport.BodyMeasureRecords(actual, null);
        Dictionary<string, object> firstMismatch = null;
        bool same = expected != null && actual != null && expected.Count == actual.Count;
        if (!same)
        {
            firstMismatch = new Dictionary<string, object>(StringComparer.Ordinal);
            firstMismatch.Add("field", "body_count");
            firstMismatch.Add("expected", expected == null ? (object)null : expected.Count);
            firstMismatch.Add("actual", actual == null ? (object)null : actual.Count);
        }
        else
        {
            for (int i = 0; i < expected.Count; i++)
            {
                Ug11BodyMeasure left = expected[i];
                Ug11BodyMeasure right = actual[i];
                if (left == null || right == null)
                {
                    same = false;
                    firstMismatch = BuildBodyMeasureMismatch(i, left == null ? null : left.Id,
                        left == null ? null : left.TagText, "body_record",
                        left == null ? "null" : "present", right == null ? "null" : "present",
                        false, null, null);
                    break;
                }
                if (!String.Equals(left.Id, right.Id, StringComparison.Ordinal))
                {
                    same = false;
                    firstMismatch = BuildBodyMeasureMismatch(i, left.Id, left.TagText, "journal_id",
                        left.Id, right.Id, false, null, null);
                    break;
                }
                if (!String.Equals(left.TagText, right.TagText, StringComparison.Ordinal))
                {
                    same = false;
                    firstMismatch = BuildBodyMeasureMismatch(i, left.Id, left.TagText, "tag",
                        left.TagText, right.TagText, false, null, null);
                    break;
                }
                if (left.IsSolid != right.IsSolid)
                {
                    same = false;
                    firstMismatch = BuildBodyMeasureMismatch(i, left.Id, left.TagText, "is_solid",
                        left.IsSolid, right.IsSolid, false, null, null);
                    break;
                }
                string leftStatus = ReadString(left.PublicRecord, "measurement_status");
                string rightStatus = ReadString(right.PublicRecord, "measurement_status");
                if (!String.Equals(leftStatus, rightStatus, StringComparison.Ordinal))
                {
                    same = false;
                    firstMismatch = BuildBodyMeasureMismatch(i, left.Id, left.TagText, "measurement_status",
                        leftStatus, rightStatus, false, null, null);
                    break;
                }

                bool allowBboxRoundoff = allowFreshVerifyRoundoff && affectedBodyTags != null &&
                    !String.IsNullOrEmpty(left.TagText) && affectedBodyTags.Contains(left.TagText);

                // Empirically proven on NX 11 (11.0.0.33): NewMassProperties(0.999999).Volume
                // exhibits 1-2 ULP on planar solids (T32) and 1-3 ULP on curved solids (T28)
                // integration nondeterminism across consecutive read-only reads on
                // unmodified solids (matching Ug11InventoryRevision.cs:5-12). Bound volume_mm3 to
                // 64 * 2^-52 * max(1, |a|, |b|) for all bodies across every phase, while keeping
                // AskBoundingBoxExact (bbox_mm) strictly exact except on affected result bodies
                // during fresh verify.
                double volDelta = Double.NaN;
                double volTol = Double.NaN;
                bool volEqual;
                if (left.VolumeMm3.HasValue != right.VolumeMm3.HasValue)
                {
                    volEqual = false;
                }
                else if (!left.VolumeMm3.HasValue)
                {
                    volEqual = true;
                }
                else
                {
                    volEqual = BooleanMeasureValueEqual(left.VolumeMm3.Value, right.VolumeMm3.Value,
                        true, out volDelta, out volTol);
                }
                if (!volEqual)
                {
                    same = false;
                    firstMismatch = BuildBodyMeasureMismatch(i, left.Id, left.TagText, "volume_mm3",
                        left.VolumeMm3.HasValue ? (object)left.VolumeMm3.Value : null,
                        right.VolumeMm3.HasValue ? (object)right.VolumeMm3.Value : null,
                        true,
                        Ug11P2ReadSupport.IsFinite(volDelta) ? (object)volDelta : null,
                        Ug11P2ReadSupport.IsFinite(volTol) ? (object)volTol : null);
                    break;
                }

                int badBoxIndex;
                double boxDelta, boxTol;
                if (!BooleanBboxEqual(left.BboxMm, right.BboxMm, allowBboxRoundoff,
                    out badBoxIndex, out boxDelta, out boxTol))
                {
                    same = false;
                    string fieldName = badBoxIndex >= 0
                        ? "bbox_mm[" + badBoxIndex.ToString(CultureInfo.InvariantCulture) + "]"
                        : "bbox_mm";
                    object expectedBoxVal = badBoxIndex >= 0 && left.BboxMm != null && badBoxIndex < left.BboxMm.Length
                        ? (object)left.BboxMm[badBoxIndex] : (left.BboxMm == null ? (object)null : left.BboxMm.Length);
                    object actualBoxVal = badBoxIndex >= 0 && right.BboxMm != null && badBoxIndex < right.BboxMm.Length
                        ? (object)right.BboxMm[badBoxIndex] : (right.BboxMm == null ? (object)null : right.BboxMm.Length);
                    firstMismatch = BuildBodyMeasureMismatch(i, left.Id, left.TagText, fieldName,
                        expectedBoxVal, actualBoxVal, allowBboxRoundoff,
                        Ug11P2ReadSupport.IsFinite(boxDelta) ? (object)boxDelta : null,
                        Ug11P2ReadSupport.IsFinite(boxTol) ? (object)boxTol : null);
                    break;
                }
            }
        }

        List<string> affectedTagsSorted = affectedBodyTags == null
            ? new List<string>() : Ug11ExtrudeSupport.SortedStrings(affectedBodyTags);
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence.Add("status", same ? "VERIFIED" : "MISMATCH");
        evidence.Add("before", beforeRecs);
        evidence.Add("after", afterRecs);
        evidence.Add("body_count_before", expected == null ? 0 : expected.Count);
        evidence.Add("body_count_after", actual == null ? 0 : actual.Count);
        evidence.Add("roundoff_allowance_enabled", allowFreshVerifyRoundoff);
        evidence.Add("affected_body_tags", Ug11P2ReadSupport.ObjectStrings(affectedTagsSorted));
        evidence.Add("machine_epsilon", MachineEpsilon);
        evidence.Add("roundoff_multiplier", BoundedRoundoffMultiplier);
        evidence.Add("tolerance", allowFreshVerifyRoundoff
            ? "volume_mm3 (all bodies): 64 * 2^-52 * max(1, |expected|, |actual|); bbox_mm: 64 * 2^-52 * max(1, |expected|, |actual|) on affected result bodies, exact equality (-0.0 == +0.0) on retained tools and bystanders; discrete metadata: exact"
            : "volume_mm3 (all bodies): 64 * 2^-52 * max(1, |expected|, |actual|); bbox_mm (all bodies): exact equality (-0.0 == +0.0); discrete metadata: exact");
        if (firstMismatch != null)
            evidence.Add("first_mismatch", firstMismatch);
        return same;
    }

    internal static bool BooleanOutputGeometryEqual(
        Dictionary<string, object> expected,
        Dictionary<string, object> actual,
        bool allowFreshVerifyRoundoff,
        out Dictionary<string, object> evidence)
    {
        List<object> acceptedRoundoffDiffs = new List<object>();
        int acceptedRoundoffCount = 0;
        string failure = null;
        Dictionary<string, object> firstMismatch = null;
        bool matches = expected != null && actual != null &&
            expected.ContainsKey("bodies") && actual.ContainsKey("bodies") &&
            (expected["bodies"] is IList) && (actual["bodies"] is IList);
        if (!matches)
        {
            failure = "top_level_geometry_record_shape_mismatch";
        }
        else
        {
            matches = BooleanGeometryValuesEqual(expected, actual, "", allowFreshVerifyRoundoff,
                acceptedRoundoffDiffs, ref acceptedRoundoffCount, out failure, out firstMismatch);
        }

        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence.Add("status", matches ? "VERIFIED" : "MISMATCH");
        evidence.Add("roundoff_allowance_enabled", allowFreshVerifyRoundoff);
        evidence.Add("raw_geometry_exact_match", matches && acceptedRoundoffCount == 0);
        evidence.Add("accepted_roundoff_difference_count", acceptedRoundoffCount);
        evidence.Add("included_accepted_roundoff_difference_count", acceptedRoundoffDiffs.Count);
        evidence.Add("omitted_accepted_roundoff_difference_count", acceptedRoundoffCount - acceptedRoundoffDiffs.Count);
        evidence.Add("accepted_roundoff_differences", acceptedRoundoffDiffs);
        evidence.Add("machine_epsilon", MachineEpsilon);
        evidence.Add("roundoff_multiplier", BoundedRoundoffMultiplier);
        evidence.Add("numeric_rule", allowFreshVerifyRoundoff
            ? "abs(delta) <= 64 * 2^-52 * max(1, abs(expected), abs(actual)) on measured floating-point geometry fields; exact equality on discrete metadata"
            : "abs(delta) <= 64 * 2^-52 * max(1, abs(expected), abs(actual)) on volume_mm3; exact equality (-0.0 == +0.0) on all other measured floating-point and discrete geometry fields");
        evidence.Add("failure", failure);
        if (firstMismatch != null)
            evidence.Add("first_mismatch", firstMismatch);
        return matches;
    }

    private static bool BooleanBboxEqual(double[] left, double[] right, bool allowBoundedRoundoff,
        out int mismatchIndex, out double delta, out double tolerance)
    {
        mismatchIndex = -1;
        delta = Double.NaN;
        tolerance = Double.NaN;
        if (left == null || right == null) return left == null && right == null;
        if (left.Length != right.Length) return false;
        for (int i = 0; i < left.Length; i++)
        {
            if (!BooleanMeasureValueEqual(left[i], right[i], allowBoundedRoundoff, out delta, out tolerance))
            {
                mismatchIndex = i;
                return false;
            }
        }
        return true;
    }

    private static Dictionary<string, object> BuildBodyMeasureMismatch(int bodyIndex, string bodyId, string bodyTag,
        string field, object expectedValue, object actualValue, bool roundoffAllowed, object delta, object tolerance)
    {
        Dictionary<string, object> mismatch = new Dictionary<string, object>(StringComparer.Ordinal);
        mismatch.Add("body_index", bodyIndex);
        mismatch.Add("body_id", bodyId);
        mismatch.Add("body_tag", bodyTag);
        mismatch.Add("field", field);
        mismatch.Add("expected", expectedValue);
        mismatch.Add("actual", actualValue);
        mismatch.Add("roundoff_allowed", roundoffAllowed);
        if (delta != null) mismatch.Add("delta", delta);
        if (tolerance != null) mismatch.Add("tolerance", tolerance);
        return mismatch;
    }

    private static bool BooleanGeometryValuesEqual(
        object expected,
        object actual,
        string path,
        bool allowFreshVerifyRoundoff,
        List<object> acceptedRoundoffDiffs,
        ref int acceptedRoundoffCount,
        out string failure,
        out Dictionary<string, object> firstMismatch)
    {
        failure = null;
        firstMismatch = null;
        if (expected == null || actual == null)
        {
            if (expected == null && actual == null) return true;
            failure = "null_mismatch:" + path;
            firstMismatch = BuildGeometryMismatch(path, expected, actual, allowFreshVerifyRoundoff, null, null);
            return false;
        }

        IDictionary<string, object> expectedMap = expected as IDictionary<string, object>;
        IDictionary<string, object> actualMap = actual as IDictionary<string, object>;
        if (expectedMap != null || actualMap != null)
        {
            if (expectedMap == null || actualMap == null || expectedMap.Count != actualMap.Count)
            {
                failure = "map_shape_mismatch:" + path;
                firstMismatch = BuildGeometryMismatch(path,
                    expectedMap == null ? (object)expected.GetType().Name : expectedMap.Count,
                    actualMap == null ? (object)actual.GetType().Name : actualMap.Count,
                    false, null, null);
                return false;
            }
            List<string> keys = new List<string>(expectedMap.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (string key in keys)
            {
                string childPath = String.IsNullOrEmpty(path) ? key : (path + "." + key);
                object actualValue;
                if (!actualMap.TryGetValue(key, out actualValue))
                {
                    failure = "missing_key:" + childPath;
                    firstMismatch = BuildGeometryMismatch(childPath, "present", "missing", false, null, null);
                    return false;
                }
                if (!BooleanGeometryValuesEqual(expectedMap[key], actualValue, childPath, allowFreshVerifyRoundoff,
                    acceptedRoundoffDiffs, ref acceptedRoundoffCount, out failure, out firstMismatch))
                    return false;
            }
            return true;
        }

        Array expectedArray = expected as Array;
        Array actualArray = actual as Array;
        if (expectedArray != null || actualArray != null)
        {
            if (expectedArray == null || actualArray == null ||
                expectedArray.GetType() != actualArray.GetType() ||
                expectedArray.Rank != actualArray.Rank)
            {
                failure = "array_shape_mismatch:" + path;
                firstMismatch = BuildGeometryMismatch(path, expected.GetType().Name, actual.GetType().Name, false, null, null);
                return false;
            }
            for (int d = 0; d < expectedArray.Rank; d++)
            {
                if (expectedArray.GetLength(d) != actualArray.GetLength(d) ||
                    expectedArray.GetLowerBound(d) != actualArray.GetLowerBound(d))
                {
                    failure = "array_bounds_mismatch:" + path;
                    firstMismatch = BuildGeometryMismatch(path, expectedArray.GetLength(d), actualArray.GetLength(d), false, null, null);
                    return false;
                }
            }
            IEnumerator expectedEnum = expectedArray.GetEnumerator();
            IEnumerator actualEnum = actualArray.GetEnumerator();
            int index = 0;
            while (true)
            {
                bool expectedHas = expectedEnum.MoveNext();
                bool actualHas = actualEnum.MoveNext();
                if (expectedHas != actualHas)
                {
                    failure = "array_length_mismatch:" + path;
                    firstMismatch = BuildGeometryMismatch(path, expectedArray.Length, actualArray.Length, false, null, null);
                    return false;
                }
                if (!expectedHas) return true;
                string elemPath = path + "[" + index.ToString(CultureInfo.InvariantCulture) + "]";
                if (!BooleanGeometryValuesEqual(expectedEnum.Current, actualEnum.Current, elemPath, allowFreshVerifyRoundoff,
                    acceptedRoundoffDiffs, ref acceptedRoundoffCount, out failure, out firstMismatch))
                    return false;
                index++;
            }
        }

        IList expectedList = expected as IList;
        IList actualList = actual as IList;
        if (expectedList != null || actualList != null)
        {
            if (expectedList == null || actualList == null || expectedList.Count != actualList.Count)
            {
                failure = "list_shape_mismatch:" + path;
                firstMismatch = BuildGeometryMismatch(path,
                    expectedList == null ? (object)expected.GetType().Name : expectedList.Count,
                    actualList == null ? (object)actual.GetType().Name : actualList.Count,
                    false, null, null);
                return false;
            }
            for (int i = 0; i < expectedList.Count; i++)
            {
                string elemPath = path + "[" + i.ToString(CultureInfo.InvariantCulture) + "]";
                if (!BooleanGeometryValuesEqual(expectedList[i], actualList[i], elemPath, allowFreshVerifyRoundoff,
                    acceptedRoundoffDiffs, ref acceptedRoundoffCount, out failure, out firstMismatch))
                    return false;
            }
            return true;
        }

        if (expected is double || expected is float || actual is double || actual is float)
        {
            if (expected.GetType() != actual.GetType())
            {
                failure = "numeric_type_mismatch:" + path;
                firstMismatch = BuildGeometryMismatch(path, expected.GetType().Name, actual.GetType().Name, false, null, null);
                return false;
            }
            double expDouble = expected is double ? (double)expected : (float)expected;
            double actDouble = actual is double ? (double)actual : (float)actual;
            // NewMassProperties(0.999999).Volume exhibits 1-2 ULP on planar solids (T32) and
            // 1-3 ULP on curved solids (T28) read-to-read nondeterminism in NX 11;
            // bound volume_mm3 to 64 * 2^-52 * max(1, |a|, |b|) across immediate and fresh verify,
            // while keeping all other floating-point geometry fields strictly exact in immediate verify.
            bool allowNumericRoundoff = allowFreshVerifyRoundoff || IsVolumeFieldPath(path);
            double delta, tolerance;
            if (!BooleanMeasureValueEqual(expDouble, actDouble, allowNumericRoundoff, out delta, out tolerance))
            {
                failure = "numeric_mismatch:" + path;
                firstMismatch = BuildGeometryMismatch(path,
                    Ug11P2ReadSupport.IsFinite(expDouble) ? (object)expDouble : expDouble.ToString("R", CultureInfo.InvariantCulture),
                    Ug11P2ReadSupport.IsFinite(actDouble) ? (object)actDouble : actDouble.ToString("R", CultureInfo.InvariantCulture),
                    allowNumericRoundoff,
                    Ug11P2ReadSupport.IsFinite(delta) ? (object)delta : null,
                    Ug11P2ReadSupport.IsFinite(tolerance) ? (object)tolerance : null);
                return false;
            }
            if (delta > 0.0 && acceptedRoundoffCount < Int32.MaxValue)
            {
                acceptedRoundoffCount++;
                if (acceptedRoundoffDiffs.Count < MaxDetailedRoundoffDifferences)
                {
                    acceptedRoundoffDiffs.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "path", path },
                        { "expected_value", expDouble },
                        { "actual_value", actDouble },
                        { "absolute_difference", delta },
                        { "maximum_allowed_difference", tolerance }
                    });
                }
            }
            return true;
        }

        string expectedStr = expected as string;
        string actualStr = actual as string;
        if (expectedStr != null || actualStr != null)
        {
            if (expectedStr != null && actualStr != null &&
                String.Equals(expectedStr, actualStr, StringComparison.Ordinal))
                return true;
            failure = "string_mismatch:" + path;
            firstMismatch = BuildGeometryMismatch(path, expected, actual, false, null, null);
            return false;
        }

        if (expected.GetType() == actual.GetType() && Object.Equals(expected, actual))
            return true;

        failure = "discrete_value_mismatch:" + path;
        firstMismatch = BuildGeometryMismatch(path, expected, actual, false, null, null);
        return false;
    }

    private static bool IsVolumeFieldPath(string path)
    {
        return !String.IsNullOrEmpty(path) &&
            (String.Equals(path, "volume_mm3", StringComparison.Ordinal) ||
             path.EndsWith(".volume_mm3", StringComparison.Ordinal));
    }

    private static Dictionary<string, object> BuildGeometryMismatch(string path, object expectedValue,
        object actualValue, bool roundoffAllowed, object delta, object tolerance)
    {
        Dictionary<string, object> mismatch = new Dictionary<string, object>(StringComparer.Ordinal);
        mismatch.Add("path", path);
        mismatch.Add("expected", expectedValue);
        mismatch.Add("actual", actualValue);
        mismatch.Add("roundoff_allowed", roundoffAllowed);
        if (delta != null) mismatch.Add("delta", delta);
        if (tolerance != null) mismatch.Add("tolerance", tolerance);
        return mismatch;
    }
    internal static M3BooleanRequest NormalizeAndValidateRequest(M3BooleanRequest source)
    {
        if (source == null || String.IsNullOrWhiteSpace(source.RevisionId) || source.RevisionId.Length > 128)
            throw new M2ModelException("INVALID_REQUEST", "invalid Boolean request: revision_id is required");
        string operation = String.IsNullOrWhiteSpace(source.Operation) ? null : source.Operation.Trim();
        if (operation != "unite" && operation != "subtract" && operation != "intersect")
            throw new M2ModelException("INVALID_REQUEST", "Boolean operation must be unite, subtract, or intersect");
        string targetBodyId = String.IsNullOrWhiteSpace(source.TargetBodyId) ? null : source.TargetBodyId.Trim();
        if (targetBodyId == null || targetBodyId.Length > 4096)
            throw new M2ModelException("INVALID_REQUEST", "Boolean target_body_id must be a nonempty string");
        if (source.ToolBodyIds == null || source.ToolBodyIds.Length < 1 || source.ToolBodyIds.Length > 32)
            throw new M2ModelException("INVALID_REQUEST", "Boolean tool_body_ids must contain 1 to 32 IDs");

        HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
        ids.Add(targetBodyId);
        string[] normalizedTools = new string[source.ToolBodyIds.Length];
        for (int i = 0; i < source.ToolBodyIds.Length; i++)
        {
            string rawId = source.ToolBodyIds[i];
            string toolId = String.IsNullOrWhiteSpace(rawId) ? null : rawId.Trim();
            if (toolId == null || toolId.Length > 4096 || !ids.Add(toolId))
                throw new M2ModelException("INVALID_REQUEST",
                    "Boolean input IDs must be distinct nonempty strings");
            normalizedTools[i] = toolId;
        }

        return new M3BooleanRequest
        {
            RevisionId = source.RevisionId,
            Operation = operation,
            TargetBodyId = targetBodyId,
            ToolBodyIds = normalizedTools,
            RetainTools = source.RetainTools
        };
    }

    internal static M3BooleanRequest CloneRequest(M3BooleanRequest source)
    {
        if (source == null) return null;
        return new M3BooleanRequest
        {
            RevisionId = source.RevisionId,
            Operation = source.Operation,
            TargetBodyId = source.TargetBodyId,
            ToolBodyIds = source.ToolBodyIds == null ? null : (string[])source.ToolBodyIds.Clone(),
            RetainTools = source.RetainTools
        };
    }

    internal static bool BooleanDefinitionMatches(
        M3BooleanRequest request,
        string expectedFeatureId,
        string expectedTargetTag,
        string[] expectedToolTags,
        List<Ug11BodyMeasure> expectedAffectedBodies,
        Dictionary<string, object> definition)
    {
        if (request == null || definition == null || String.IsNullOrEmpty(expectedTargetTag) ||
            expectedToolTags == null || expectedToolTags.Length == 0)
            return false;
        if (!String.IsNullOrEmpty(expectedFeatureId) &&
            (!definition.ContainsKey("feature_id") ||
             !String.Equals(definition["feature_id"] as string, expectedFeatureId, StringComparison.Ordinal)))
            return false;
        if (!definition.ContainsKey("operation") ||
            !String.Equals(definition["operation"] as string, request.Operation, StringComparison.Ordinal))
            return false;
        if (!definition.ContainsKey("retain_tools") || !(definition["retain_tools"] is bool) ||
            (bool)definition["retain_tools"] != request.RetainTools)
            return false;
        if (!definition.ContainsKey("retain_target") || !(definition["retain_target"] is bool) ||
            (bool)definition["retain_target"])
            return false;
        if (!definition.ContainsKey("copy_targets") || !(definition["copy_targets"] is bool) ||
            (bool)definition["copy_targets"])
            return false;
        if (!definition.ContainsKey("copy_tools") || !(definition["copy_tools"] is bool) ||
            (bool)definition["copy_tools"] != request.RetainTools)
            return false;

        string[] targets = definition.ContainsKey("target_body_tags")
            ? definition["target_body_tags"] as string[] : null;
        string[] tools = definition.ContainsKey("tool_body_tags")
            ? definition["tool_body_tags"] as string[] : null;
        if (targets == null || targets.Length != 1 ||
            !String.Equals(targets[0], expectedTargetTag, StringComparison.Ordinal))
            return false;
        if (tools == null || tools.Length != expectedToolTags.Length)
            return false;
        HashSet<string> toolSet = new HashSet<string>(tools, StringComparer.Ordinal);
        if (toolSet.Count != expectedToolTags.Length || !toolSet.SetEquals(expectedToolTags))
            return false;

        if (expectedAffectedBodies != null)
        {
            string[] outputs = definition.ContainsKey("output_body_tags")
                ? definition["output_body_tags"] as string[] : null;
            if (outputs == null || outputs.Length == 0 || outputs.Length != expectedAffectedBodies.Count)
                return false;
            HashSet<string> outputSet = new HashSet<string>(outputs, StringComparer.Ordinal);
            HashSet<string> expectedOutputSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (Ug11BodyMeasure body in expectedAffectedBodies)
            {
                if (body == null || String.IsNullOrEmpty(body.TagText) || !expectedOutputSet.Add(body.TagText))
                    return false;
            }
            if (outputSet.Count != expectedOutputSet.Count || !outputSet.SetEquals(expectedOutputSet))
                return false;
        }
        return true;
    }

    internal static Dictionary<string, object> CaptureExistingBooleanDefinitions(
        Part part, string excludedFeatureId)
    {
        return CaptureTagIndependentBooleanDefinitions(part, excludedFeatureId, "M3_ANALYSIS_STATE_UNKNOWN");
    }

    internal static Dictionary<string, object> CaptureExistingBooleanDefinitions(
        Part part, string excludedFeatureId, string cleanupErrorCode)
    {
        return CaptureTagIndependentBooleanDefinitions(part, excludedFeatureId, cleanupErrorCode);
    }

    internal static Dictionary<string, object> CaptureTagIndependentBooleanDefinitions(
        Part part, string excludedFeatureId)
    {
        return CaptureTagIndependentBooleanDefinitions(part, excludedFeatureId, "M3_ANALYSIS_STATE_UNKNOWN");
    }

    internal static Dictionary<string, object> CaptureTagIndependentBooleanDefinitions(
        Part part, string excludedFeatureId, string cleanupErrorCode)
    {
        string unknownCode = String.IsNullOrEmpty(cleanupErrorCode)
            ? "M3_ANALYSIS_STATE_UNKNOWN" : cleanupErrorCode;
        if (part == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Work Part is unavailable for Boolean definition capture");
        Feature[] features = part.Features.GetFeatures();
        if (features == null)
            throw new M2ModelException("MODEL_READ_FAILED",
                "feature history returned null while capturing existing Boolean definitions");

        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (Feature feature in features)
        {
            if (feature == null || !(feature is BooleanFeature)) continue;
            if (feature.HasUserAttribute(HelicalBooleanAttribute, NXObject.AttributeType.String, -1))
                continue;
            string currentId = feature.JournalIdentifier;
            if (!String.IsNullOrEmpty(excludedFeatureId) &&
                String.Equals(currentId, excludedFeatureId, StringComparison.Ordinal))
                continue;

            Dictionary<string, object> stable;
            try
            {
                stable = Ug11BooleanFactory.ReadTagIndependent(part, feature, false, true, unknownCode);
            }
            catch (Ug11BooleanBuilderCleanupException ex)
            {
                throw new M2ModelException(unknownCode,
                    "existing Boolean builder cleanup failed (" + ex.GetType().Name + ")");
            }
            catch (M2ModelException ex)
            {
                if (String.Equals(ex.Code, unknownCode, StringComparison.Ordinal) ||
                    String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal) ||
                    String.Equals(ex.Code, "PARAMETER_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
                    throw new M2ModelException(unknownCode, ex.Message, ex.Diagnostics);
                throw new M2ModelException("UNSUPPORTED_BOOLEAN_PRESERVATION",
                    "existing Boolean definition cannot be read (" + ex.Code + ")");
            }
            catch (Exception ex)
            {
                throw new M2ModelException("UNSUPPORTED_BOOLEAN_PRESERVATION",
                    "existing Boolean definition cannot be read (" + ex.GetType().Name + ")");
            }

            string id = stable.ContainsKey("feature_id") ? stable["feature_id"] as string : null;
            if (String.IsNullOrEmpty(id) || result.ContainsKey(id))
                throw new M2ModelException("UNSUPPORTED_BOOLEAN_PRESERVATION",
                    "Boolean feature IDs are not unique");
            result.Add(id, stable);
        }
        return result;
    }

    internal static bool BooleanDefinitionsEqual(Dictionary<string, object> a, Dictionary<string, object> b)
    {
        return a != null && b != null &&
            String.Equals(M2Json.CanonicalText(a), M2Json.CanonicalText(b), StringComparison.Ordinal);
    }

    internal static bool PreExistingBooleanDefinitionsPreserved(
        Dictionary<string, object> before,
        Dictionary<string, object> after,
        HashSet<string> mutableOwners,
        HashSet<string> retainedOnlyToolOwners,
        HashSet<string> consumedOrTargetIds,
        List<string> affectedBodyIds,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (before == null || after == null)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "before or after Boolean definition inventory is unavailable");
            return false;
        }
        if (BooleanDefinitionsEqual(before, after))
        {
            evidence.Add("status", "VERIFIED");
            evidence.Add("existing_boolean_count", before.Count);
            evidence.Add("exact_match", true);
            return true;
        }

        List<string> mismatched = new List<string>();
        HashSet<string> affectedSet = new HashSet<string>(affectedBodyIds ?? new List<string>(), StringComparer.Ordinal);
        if (before.Count != after.Count)
        {
            mismatched.Add("boolean_count_mismatch");
        }
        foreach (KeyValuePair<string, object> entry in before)
        {
            object afterObj;
            if (!after.TryGetValue(entry.Key, out afterObj))
            {
                mismatched.Add("missing:" + entry.Key);
                continue;
            }
            if (String.Equals(M2Json.CanonicalText(entry.Value), M2Json.CanonicalText(afterObj), StringComparison.Ordinal))
                continue;

            bool isMutableOwner = mutableOwners != null && mutableOwners.Contains(entry.Key);
            if (!isMutableOwner)
            {
                if (retainedOnlyToolOwners != null && retainedOnlyToolOwners.Contains(entry.Key))
                    mismatched.Add("changed_retained_tool_owner_boolean:" + entry.Key);
                else
                    mismatched.Add("changed_unrelated_boolean:" + entry.Key);
                continue;
            }

            Dictionary<string, object> oldDef = entry.Value as Dictionary<string, object>;
            Dictionary<string, object> newDef = afterObj as Dictionary<string, object>;
            if (oldDef == null || newDef == null)
            {
                mismatched.Add("invalid_boolean_record:" + entry.Key);
                continue;
            }
            Dictionary<string, object> oldCore = OmitFields(oldDef, new string[] { "output_body_ids" });
            Dictionary<string, object> newCore = OmitFields(newDef, new string[] { "output_body_ids" });
            if (!String.Equals(M2Json.CanonicalText(oldCore), M2Json.CanonicalText(newCore), StringComparison.Ordinal))
            {
                mismatched.Add("changed_chained_boolean_definition:" + entry.Key);
                continue;
            }

            HashSet<string> oldOutputs = new HashSet<string>(ReadStringArrayOrList(oldDef, "output_body_ids"), StringComparer.Ordinal);
            HashSet<string> newOutputs = new HashSet<string>(ReadStringArrayOrList(newDef, "output_body_ids"), StringComparer.Ordinal);
            bool outputsValid = true;
            foreach (string bodyId in oldOutputs)
            {
                if ((consumedOrTargetIds == null || !consumedOrTargetIds.Contains(bodyId)) && !newOutputs.Contains(bodyId))
                    outputsValid = false;
            }
            foreach (string bodyId in newOutputs)
            {
                if (!oldOutputs.Contains(bodyId) && !affectedSet.Contains(bodyId))
                    outputsValid = false;
            }
            if (!outputsValid)
                mismatched.Add("unexpected_chained_boolean_outputs:" + entry.Key);
        }
        foreach (string key in after.Keys)
        {
            if (!before.ContainsKey(key))
                mismatched.Add("unexpected:" + key);
        }
        mismatched.Sort(StringComparer.Ordinal);
        bool ok = mismatched.Count == 0;
        evidence.Add("status", ok ? "VERIFIED" : "MISMATCH");
        evidence.Add("existing_boolean_count", before.Count);
        evidence.Add("exact_match", false);
        evidence.Add("mismatched_booleans", Ug11P2ReadSupport.ObjectStrings(mismatched));
        return ok;
    }

    internal static bool NonParticipatingAndRetainedBodiesMatch(
        bool retainTools,
        string targetBodyTag,
        string[] toolBodyTags,
        List<Ug11BodyMeasure> affectedBodies,
        Dictionary<string, string> fingerprintsBefore,
        Dictionary<string, string> fingerprintsAfter,
        Dictionary<string, string> sessionSigsBefore,
        Dictionary<string, string> sessionSigsAfter,
        out bool toolsConsumedWhenRequested,
        out Dictionary<string, object> evidence)
    {
        toolsConsumedWhenRequested = false;
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (String.IsNullOrEmpty(targetBodyTag) || toolBodyTags == null || toolBodyTags.Length == 0 ||
            affectedBodies == null || fingerprintsBefore == null || fingerprintsAfter == null ||
            sessionSigsBefore == null || sessionSigsAfter == null)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "Boolean before/after body fingerprints, session signatures, or outputs are unavailable");
            return false;
        }

        HashSet<string> excludedBefore = new HashSet<string>(StringComparer.Ordinal);
        excludedBefore.Add(targetBodyTag);
        if (!retainTools)
        {
            foreach (string tag in toolBodyTags)
                if (!String.IsNullOrEmpty(tag)) excludedBefore.Add(tag);
        }

        HashSet<string> outputTags = new HashSet<string>(StringComparer.Ordinal);
        foreach (Ug11BodyMeasure body in affectedBodies)
        {
            if (body != null && !String.IsNullOrEmpty(body.TagText))
                outputTags.Add(body.TagText);
        }

        Dictionary<string, string> beforeFp = FilterMap(fingerprintsBefore, excludedBefore);
        Dictionary<string, string> afterFp = FilterMap(fingerprintsAfter, outputTags);
        Dictionary<string, string> beforeSig = FilterMap(sessionSigsBefore, excludedBefore);
        Dictionary<string, string> afterSig = FilterMap(sessionSigsAfter, outputTags);

        Dictionary<string, object> fpEvidence;
        bool fpSame = Ug11ExtrudeSupport.BodyFingerprintsEqual(beforeFp, afterFp, out fpEvidence);
        Dictionary<string, object> sigEvidence;
        bool sigSame = Ug11ExtrudeSupport.BodyFingerprintsEqual(beforeSig, afterSig, out sigEvidence);

        bool consumedOk = true;
        bool retainedOk = true;
        if (!retainTools)
        {
            foreach (string tag in toolBodyTags)
            {
                if (fingerprintsAfter.ContainsKey(tag) || sessionSigsAfter.ContainsKey(tag) || outputTags.Contains(tag))
                    consumedOk = false;
            }
        }
        else
        {
            foreach (string tag in toolBodyTags)
            {
                if (!beforeFp.ContainsKey(tag) || !afterFp.ContainsKey(tag) ||
                    !beforeSig.ContainsKey(tag) || !afterSig.ContainsKey(tag) ||
                    outputTags.Contains(tag))
                    retainedOk = false;
            }
        }

        toolsConsumedWhenRequested = consumedOk;
        bool same = fpSame && sigSame && consumedOk && retainedOk;
        evidence.Add("status", same ? "VERIFIED" : "MISMATCH");
        evidence.Add("comparison", fpEvidence);
        evidence.Add("session_signature_comparison", sigEvidence);
        evidence.Add("excluded_before_tags", Ug11P2ReadSupport.ObjectStrings(Ug11ExtrudeSupport.SortedStrings(excludedBefore)));
        evidence.Add("excluded_output_tags", Ug11P2ReadSupport.ObjectStrings(Ug11ExtrudeSupport.SortedStrings(outputTags)));
        evidence.Add("compared_tags", Ug11P2ReadSupport.ObjectStrings(Ug11ExtrudeSupport.SortedStrings(beforeFp.Keys)));
        evidence.Add("retained_tools_preserved", retainedOk);
        evidence.Add("tools_consumed_when_requested", consumedOk);
        return same;
    }

    internal static bool BodyEffectMatches(
        M3BooleanRequest request,
        List<Ug11BodyMeasure> bodiesBefore,
        string targetBodyId,
        string targetBodyTag,
        string[] toolBodyTags,
        List<Ug11BodyMeasure> affected,
        List<Ug11BodyMeasure> bodiesAfter,
        Dictionary<string, string> fingerprintsBefore,
        Dictionary<string, string> fingerprintsAfter,
        Dictionary<string, string> sessionSigsBefore,
        Dictionary<string, string> sessionSigsAfter,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (request == null || bodiesBefore == null || bodiesAfter == null ||
            toolBodyTags == null || toolBodyTags.Length == 0)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "Boolean body-effect inputs are unavailable");
            return false;
        }

        HashSet<string> outputTags = new HashSet<string>(StringComparer.Ordinal);
        bool allOutputsSolid = affected != null && affected.Count > 0;
        if (affected != null)
        {
            foreach (Ug11BodyMeasure b in affected)
            {
                if (b == null || !b.IsSolid || !b.VolumeMm3.HasValue || b.VolumeMm3.Value <= 0.0 ||
                    b.BboxMm == null || b.BboxMm.Length != 6 ||
                    String.IsNullOrEmpty(b.TagText) || !outputTags.Add(b.TagText))
                    allOutputsSolid = false;
            }
        }

        bool toolsConsumed;
        Dictionary<string, object> nonParticipatingEvidence;
        bool othersMatch = NonParticipatingAndRetainedBodiesMatch(
            request.RetainTools, targetBodyTag, toolBodyTags, affected,
            fingerprintsBefore, fingerprintsAfter, sessionSigsBefore, sessionSigsAfter,
            out toolsConsumed, out nonParticipatingEvidence);

        if (!request.RetainTools && bodiesAfter != null)
        {
            HashSet<string> toolTagSet = new HashSet<string>(toolBodyTags, StringComparer.Ordinal);
            foreach (Ug11BodyMeasure body in bodiesAfter)
            {
                if (body != null && toolTagSet.Contains(body.TagText))
                    toolsConsumed = false;
            }
        }

        int affectedCount = affected == null ? 0 : affected.Count;
        int expectedCount = bodiesBefore.Count - 1 - (request.RetainTools ? 0 : toolBodyTags.Length) + affectedCount;
        bool countMatches = bodiesAfter.Count == expectedCount;

        Ug11BodyMeasure prior = null;
        try { prior = Ug11ExtrudeSupport.FindBodyMeasure(bodiesBefore, targetBodyId); }
        catch { prior = null; }
        double? oldVolume = prior == null ? null : prior.VolumeMm3;
        double? resultVolume = Ug11ExtrudeSupport.AggregateBodyVolume(affected);
        bool targetChanged = false;
        if (oldVolume.HasValue && resultVolume.HasValue && resultVolume.Value > 0.0)
        {
            double tolerance = Ug11ExtrudeSupport.ValueTolerance(oldVolume.Value, resultVolume.Value);
            targetChanged = String.Equals(request.Operation, "unite", StringComparison.Ordinal)
                ? resultVolume.Value > oldVolume.Value + tolerance
                : resultVolume.Value < oldVolume.Value - tolerance;
        }

        // S01: target_changed is kept strictly as diagnostic metadata so equal-volume,
        // contained-unite, tangent-subtract, and equal-intersect booleans are not rejected.
        bool matches = allOutputsSolid && countMatches && toolsConsumed && othersMatch;
        evidence.Add("status", matches ? "VERIFIED" : "MISMATCH");
        evidence.Add("operation", request.Operation);
        evidence.Add("retain_tools", request.RetainTools);
        evidence.Add("target_volume_before_mm3", oldVolume.HasValue ? (object)oldVolume.Value : null);
        evidence.Add("result_volume_mm3", resultVolume.HasValue ? (object)resultVolume.Value : null);
        evidence.Add("target_changed", targetChanged);
        evidence.Add("output_count", affectedCount);
        evidence.Add("body_count_before", bodiesBefore.Count);
        evidence.Add("body_count_after", bodiesAfter.Count);
        evidence.Add("expected_body_count_after", expectedCount);
        evidence.Add("body_count_matches", countMatches);
        evidence.Add("tools_consumed_when_requested", toolsConsumed);
        evidence.Add("nonparticipating_and_retained_bodies", nonParticipatingEvidence);
        evidence.Add("all_outputs_solid", allOutputsSolid);
        return matches;
    }

    internal static bool PreExistingModelStatePreserved(
        M3BooleanRequest request,
        string newFeatureId,
        Feature liveBooleanFeature,
        List<string> affectedBodyIds,
        List<object> expressionsBefore,
        List<object> expressionsAfter,
        List<object> featuresBefore,
        List<object> featuresAfter,
        List<object> sketchesBefore,
        List<object> sketchesAfter,
        string curvesSignatureBefore,
        string curvesSignatureAfter,
        Dictionary<string, object> existingBooleansBefore,
        Dictionary<string, object> existingBooleansAfter,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (request == null || String.IsNullOrEmpty(newFeatureId) ||
            expressionsBefore == null || expressionsAfter == null ||
            featuresBefore == null || featuresAfter == null ||
            sketchesBefore == null || sketchesAfter == null)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "pre-commit or post-commit Boolean preservation snapshots are unavailable");
            return false;
        }

        List<object> errors = new List<object>();

        // 1. Expressions: Boolean creates 0 new expressions and preserves all existing expressions.
        bool expressionsPreserved;
        List<object> newExpressions;
        Dictionary<string, object> expressionEvidence = Ug11ExtrudeSupport.PreserveExpressionRecords(
            expressionsBefore, expressionsAfter, new List<object>(), out expressionsPreserved, out newExpressions);
        if (!expressionsPreserved) errors.Add("expressions_changed");

        // 2. Curves signature exact match.
        bool curvesPreserved = String.Equals(curvesSignatureBefore, curvesSignatureAfter, StringComparison.Ordinal);
        if (!curvesPreserved) errors.Add("curves_changed");

        // 3. Index post-commit features and find input body owners before commit.
        Dictionary<string, Dictionary<string, object>> oldById =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        HashSet<string> inputIds = new HashSet<string>(request.ToolBodyIds, StringComparer.Ordinal);
        inputIds.Add(request.TargetBodyId);
        HashSet<string> consumedOrTargetIds = new HashSet<string>(StringComparer.Ordinal);
        consumedOrTargetIds.Add(request.TargetBodyId);
        if (!request.RetainTools)
        {
            foreach (string toolId in request.ToolBodyIds)
                consumedOrTargetIds.Add(toolId);
        }
        HashSet<string> inputOwners = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> mutableOwners = new HashSet<string>(StringComparer.Ordinal);
        foreach (object value in featuresBefore)
        {
            Dictionary<string, object> row = value as Dictionary<string, object>;
            string id = ReadString(row, "journal_id");
            if (row == null || String.IsNullOrEmpty(id) || oldById.ContainsKey(id))
            {
                errors.Add("old_feature_record");
                continue;
            }
            oldById.Add(id, row);
            foreach (string bodyId in ReadStringList(row, "body_ids"))
            {
                if (inputIds.Contains(bodyId))
                    inputOwners.Add(id);
                if (consumedOrTargetIds.Contains(bodyId))
                    mutableOwners.Add(id);
            }
        }
        if (existingBooleansBefore != null)
        {
            foreach (KeyValuePair<string, object> entry in existingBooleansBefore)
            {
                Dictionary<string, object> oldDef = entry.Value as Dictionary<string, object>;
                if (oldDef == null) continue;
                foreach (string bodyId in ReadStringArrayOrList(oldDef, "output_body_ids"))
                {
                    if (inputIds.Contains(bodyId))
                        inputOwners.Add(entry.Key);
                    if (consumedOrTargetIds.Contains(bodyId))
                        mutableOwners.Add(entry.Key);
                }
            }
        }
        HashSet<string> retainedOnlyToolOwners = new HashSet<string>(inputOwners, StringComparer.Ordinal);
        retainedOnlyToolOwners.ExceptWith(mutableOwners);

        Dictionary<string, Dictionary<string, object>> newById =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        HashSet<string> added = new HashSet<string>(StringComparer.Ordinal);
        foreach (object value in featuresAfter)
        {
            Dictionary<string, object> row = value as Dictionary<string, object>;
            string id = ReadString(row, "journal_id");
            if (row == null || String.IsNullOrEmpty(id) || newById.ContainsKey(id))
            {
                errors.Add("new_feature_record");
                continue;
            }
            newById.Add(id, row);
            if (!oldById.ContainsKey(id))
            {
                if (!added.Add(id) || !String.Equals(id, newFeatureId, StringComparison.Ordinal))
                    errors.Add("unexpected_feature:" + id);
            }
        }
        if (added.Count != 1 || !added.Contains(newFeatureId))
            errors.Add("new_feature_set");

        Dictionary<string, object> newFeature;
        newById.TryGetValue(newFeatureId, out newFeature);
        if (newFeature == null || ReadStringList(newFeature, "expression_ids").Count != 0)
            errors.Add("unexpected_boolean_expression");
        if (liveBooleanFeature != null)
        {
            Expression[] liveExprs = liveBooleanFeature.GetExpressions();
            if (liveExprs == null || liveExprs.Length != 0)
                errors.Add("unexpected_live_boolean_expression");
        }

        // 4. Parent whitelist and coverage for every input body.
        List<string> actualParentList = ReadStringList(newFeature, "parent_ids");
        HashSet<string> actualParents = new HashSet<string>(actualParentList, StringComparer.Ordinal);
        if (actualParentList.Count != actualParents.Count || actualParents.Count == 0)
            errors.Add("invalid_boolean_parents");
        foreach (string parent in actualParents)
        {
            if (!inputOwners.Contains(parent))
                errors.Add("unexpected_parent:" + parent);
        }
        if (liveBooleanFeature != null)
        {
            Feature[] liveParents = liveBooleanFeature.GetParents();
            if (liveParents == null)
            {
                errors.Add("live_parents_null");
            }
            else
            {
                HashSet<string> liveParentIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (Feature p in liveParents)
                {
                    if (p == null || String.IsNullOrEmpty(p.JournalIdentifier))
                        errors.Add("live_parent_invalid");
                    else
                        liveParentIds.Add(p.JournalIdentifier);
                }
                if (!liveParentIds.SetEquals(actualParents))
                    errors.Add("live_parents_mismatch_snapshot");
            }
        }
        foreach (string inputId in inputIds)
        {
            bool covered = false;
            foreach (KeyValuePair<string, Dictionary<string, object>> entry in oldById)
            {
                if (actualParents.Contains(entry.Key) && ReadStringList(entry.Value, "body_ids").Contains(inputId))
                {
                    covered = true;
                    break;
                }
            }
            if (!covered)
                errors.Add("input_parent_unproven:" + inputId);
        }

        // 5. Exact FEATURE_PARENT dependency edges.
        Dictionary<string, int> afterEdges = CountParentDependencyEdges(featuresAfter);
        Dictionary<string, int> beforeEdges = CountParentDependencyEdges(featuresBefore);
        foreach (KeyValuePair<string, int> edge in beforeEdges)
        {
            int count;
            if (!afterEdges.TryGetValue(edge.Key, out count) || count < edge.Value)
                errors.Add("existing_dependency_removed");
            else
                afterEdges[edge.Key] = count - edge.Value;
        }
        HashSet<string> addedParentSources = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, int> remaining in afterEdges)
        {
            if (remaining.Value <= 0) continue;
            if (remaining.Value != 1)
            {
                errors.Add("duplicate_added_dependency");
                continue;
            }
            string[] parts = remaining.Key.Split('\u001f');
            if (parts.Length != 3 ||
                !String.Equals(parts[0], "FEATURE_PARENT", StringComparison.Ordinal) ||
                !String.Equals(parts[2], newFeatureId, StringComparison.Ordinal) ||
                !actualParents.Contains(parts[1]) ||
                !addedParentSources.Add(parts[1]))
            {
                errors.Add("unexpected_dependency");
            }
        }
        if (!addedParentSources.SetEquals(actualParents))
            errors.Add("parent_dependencies_incomplete");

        // 6. Existing features preserved (child_ids with inverse-child-echo, body_ids, FACE DatumPlane on target).
        HashSet<string> affectedSet = new HashSet<string>(affectedBodyIds ?? new List<string>(), StringComparer.Ordinal);
        List<object> inverseChildEchoRows = new List<object>();
        bool inverseChildEchoObservedAny = false;
        foreach (KeyValuePair<string, Dictionary<string, object>> entry in oldById)
        {
            string id = entry.Key;
            Dictionary<string, object> prior = entry.Value;
            Dictionary<string, object> current;
            if (!newById.TryGetValue(id, out current))
            {
                errors.Add("missing_feature:" + id);
                continue;
            }
            bool owner = inputOwners.Contains(id);
            bool isMutableOwner = mutableOwners.Contains(id);
            if (!FeatureCorePreservedForBoolean(prior, current, isMutableOwner, request.TargetBodyId, newFeatureId))
                errors.Add("changed_feature:" + id);

            List<string> oldChildren = ReadStringList(prior, "child_ids");
            oldChildren.Sort(StringComparer.Ordinal);
            List<string> newChildren = ReadStringList(current, "child_ids");
            newChildren.Sort(StringComparer.Ordinal);
            HashSet<string> oldChildSet = new HashSet<string>(oldChildren, StringComparer.Ordinal);
            HashSet<string> newChildSet = new HashSet<string>(newChildren, StringComparer.Ordinal);
            foreach (string child in oldChildSet)
            {
                if (!newChildSet.Contains(child))
                    errors.Add("removed_child:" + id);
            }
            foreach (string child in newChildSet)
            {
                if (!oldChildSet.Contains(child) && (!owner || !String.Equals(child, newFeatureId, StringComparison.Ordinal)))
                    errors.Add("unexpected_child:" + id);
            }
            if (owner && actualParents.Contains(id))
            {
                bool echoed = newChildSet.Contains(newFeatureId);
                bool inverseEcho = !echoed && Ug11P2ReadSupport.StringListsEqual(oldChildren, newChildren);
                inverseChildEchoObservedAny = inverseChildEchoObservedAny || inverseEcho;
                inverseChildEchoRows.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "journal_id", id },
                    { "declared_parent", true },
                    { "native_inverse_child_echo_observed", inverseEcho },
                    { "before_child_ids", Ug11P2ReadSupport.ObjectStrings(oldChildren) },
                    { "actual_child_ids", Ug11P2ReadSupport.ObjectStrings(newChildren) }
                });
            }

            if (isMutableOwner)
            {
                HashSet<string> oldBodies = new HashSet<string>(ReadStringList(prior, "body_ids"), StringComparer.Ordinal);
                HashSet<string> newBodies = new HashSet<string>(ReadStringList(current, "body_ids"), StringComparer.Ordinal);
                foreach (string body in oldBodies)
                {
                    if (!consumedOrTargetIds.Contains(body) && !newBodies.Contains(body))
                        errors.Add("removed_unrelated_body:" + id);
                }
                foreach (string body in newBodies)
                {
                    if (!oldBodies.Contains(body) && !affectedSet.Contains(body))
                        errors.Add("unexpected_body:" + id);
                }
            }
        }

        // 7. Sketches preserved (allow target-body domain/face refresh ONLY on targetBodyId, NOT tool bodies).
        bool sketchesPreserved;
        Dictionary<string, object> sketchEvidence = PreserveBooleanSketchRecords(
            sketchesBefore, sketchesAfter, request.TargetBodyId, out sketchesPreserved);
        if (!sketchesPreserved) errors.Add("sketches_changed");

        // 8. Pre-existing BooleanFeature definitions preserved.
        Dictionary<string, object> existingBooleansEvidence;
        bool existingBooleansOk = PreExistingBooleanDefinitionsPreserved(
            existingBooleansBefore, existingBooleansAfter, mutableOwners, retainedOnlyToolOwners,
            consumedOrTargetIds, affectedBodyIds, out existingBooleansEvidence);
        if (!existingBooleansOk) errors.Add("existing_booleans_changed");

        bool ok = errors.Count == 0;
        evidence.Add("status", ok ? "VERIFIED" : "MISMATCH");
        evidence.Add("errors", errors);
        evidence.Add("existing_expressions_preserved", expressionEvidence);
        evidence.Add("existing_part_curves_preserved", curvesPreserved);
        evidence.Add("existing_sketches_preserved", sketchEvidence);
        evidence.Add("existing_booleans_preserved", existingBooleansEvidence);
        evidence.Add("new_feature_id", newFeatureId);
        evidence.Add("new_expressions", newExpressions);
        evidence.Add("native_inverse_child_echo_observed", inverseChildEchoObservedAny);
        evidence.Add("native_inverse_child_echo_diagnostics", inverseChildEchoRows);
        return ok;
    }

    internal static Dictionary<string, object> PreserveBooleanSketchRecords(
        List<object> sketchesBefore, List<object> sketchesAfter, string targetBodyId, out bool preserved)
    {
        Dictionary<string, Dictionary<string, object>> afterById =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (object item in sketchesAfter)
        {
            Dictionary<string, object> rec = item as Dictionary<string, object>;
            string sid = ReadString(rec, "journal_id");
            if (rec == null || String.IsNullOrEmpty(sid) || afterById.ContainsKey(sid))
            {
                preserved = false;
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "status", "MISMATCH" },
                    { "reason", "post-commit sketch inventory has missing or duplicate ids" }
                };
            }
            afterById.Add(sid, rec);
        }

        List<string> mismatchedIds = new List<string>();
        foreach (object item in sketchesBefore)
        {
            Dictionary<string, object> oldRec = item as Dictionary<string, object>;
            string sid = ReadString(oldRec, "journal_id");
            Dictionary<string, object> newRec;
            if (oldRec == null || String.IsNullOrEmpty(sid) || !afterById.TryGetValue(sid, out newRec))
            {
                mismatchedIds.Add(sid ?? "<missing>");
                continue;
            }
            bool allowTargetRefresh = false;
            Dictionary<string, object> sup = GetOrNull(oldRec, "support_association") as Dictionary<string, object>;
            if (sup != null && !String.IsNullOrEmpty(targetBodyId))
            {
                string supBody = ReadString(sup, "support_body_id");
                string supKind = ReadString(sup, "support_kind");
                if (String.Equals(supBody, targetBodyId, StringComparison.Ordinal) &&
                    (String.Equals(supKind, "FACE", StringComparison.Ordinal) ||
                     String.Equals(supKind, "FACE_SELECTOR", StringComparison.Ordinal)))
                {
                    allowTargetRefresh = true;
                }
            }
            if (!Ug11ExtrudeSupport.SketchDetailPreserved(oldRec, newRec, allowTargetRefresh, allowTargetRefresh, null))
                mismatchedIds.Add(sid);
        }

        preserved = sketchesBefore.Count == sketchesAfter.Count && mismatchedIds.Count == 0;
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", preserved ? "VERIFIED" : "MISMATCH" },
            { "before_sketch_count", sketchesBefore.Count },
            { "after_sketch_count", sketchesAfter.Count },
            { "mismatched_sketch_ids", Ug11P2ReadSupport.ObjectStrings(mismatchedIds) }
        };
    }

    internal static bool FeatureCorePreservedForBoolean(
        Dictionary<string, object> oldRecord, Dictionary<string, object> actual,
        bool mutableOwner, string targetBodyId, string newFeatureId)
    {
        string[] omitted = mutableOwner
            ? new string[] { "child_ids", "body_ids" }
            : new string[] { "child_ids" };
        Dictionary<string, object> oldCore = OmitFields(oldRecord, omitted);
        Dictionary<string, object> actualCore = OmitFields(actual, omitted);
        if (String.Equals(M2Json.CanonicalText(oldCore), M2Json.CanonicalText(actualCore), StringComparison.Ordinal))
            return true;

        // Allow FACE-supported DatumPlane transient refresh ONLY when referencing targetBodyId.
        if (String.IsNullOrEmpty(targetBodyId) || !oldCore.ContainsKey("datum_plane") || !actualCore.ContainsKey("datum_plane"))
            return false;
        Dictionary<string, object> oldDp = oldCore["datum_plane"] as Dictionary<string, object>;
        Dictionary<string, object> actualDp = actualCore["datum_plane"] as Dictionary<string, object>;
        if (oldDp == null || actualDp == null ||
            !String.Equals(ReadString(oldDp, "support_kind"), "FACE", StringComparison.Ordinal) ||
            !String.Equals(ReadString(actualDp, "support_kind"), "FACE", StringComparison.Ordinal) ||
            !String.Equals(ReadString(oldDp, "support_body_id"), targetBodyId, StringComparison.Ordinal) ||
            !String.Equals(ReadString(actualDp, "support_body_id"), targetBodyId, StringComparison.Ordinal) ||
            !String.Equals(ReadString(oldDp, "support_face_tag"), ReadString(actualDp, "support_face_tag"), StringComparison.Ordinal))
            return false;

        Dictionary<string, object> oldNoDp = OmitFields(oldCore, new string[] { "datum_plane" });
        Dictionary<string, object> actualNoDp = OmitFields(actualCore, new string[] { "datum_plane" });
        if (!String.Equals(M2Json.CanonicalText(oldNoDp), M2Json.CanonicalText(actualNoDp), StringComparison.Ordinal))
            return false;

        string[] dpTransient = new string[] { "support_face_id", "reference_parent_ids", "native_geometry_ids" };
        Dictionary<string, object> oldDpCore = OmitFields(oldDp, dpTransient);
        Dictionary<string, object> actualDpCore = OmitFields(actualDp, dpTransient);
        if (!String.Equals(M2Json.CanonicalText(oldDpCore), M2Json.CanonicalText(actualDpCore), StringComparison.Ordinal))
            return false;

        List<string> oldRefParents = ReadStringList(oldDp, "reference_parent_ids");
        List<string> actualRefParents = ReadStringList(actualDp, "reference_parent_ids");
        foreach (string p in oldRefParents)
            if (!actualRefParents.Contains(p)) return false;
        foreach (string p in actualRefParents)
            if (!oldRefParents.Contains(p) && !String.Equals(p, newFeatureId, StringComparison.Ordinal))
                return false;
        return true;
    }

    internal static Dictionary<string, int> CountParentDependencyEdges(List<object> features)
    {
        Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (object value in features)
        {
            Dictionary<string, object> row = value as Dictionary<string, object>;
            string targetId = ReadString(row, "journal_id");
            if (row == null || String.IsNullOrEmpty(targetId)) continue;
            foreach (string parentId in ReadStringList(row, "parent_ids"))
            {
                string key = "FEATURE_PARENT\u001f" + parentId + "\u001f" + targetId;
                int count;
                counts.TryGetValue(key, out count);
                counts[key] = count + 1;
            }
        }
        return counts;
    }

    internal static Dictionary<string, string> FilterMap(Dictionary<string, string> source, HashSet<string> excluded)
    {
        Dictionary<string, string> filtered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> entry in source)
        {
            if (!excluded.Contains(entry.Key))
                filtered.Add(entry.Key, entry.Value);
        }
        return filtered;
    }

    internal static Dictionary<string, object> OmitFields(Dictionary<string, object> source, string[] omittedFields)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object> pair in source)
        {
            bool omit = false;
            if (omittedFields != null)
            {
                for (int i = 0; i < omittedFields.Length; i++)
                    if (String.Equals(pair.Key, omittedFields[i], StringComparison.Ordinal)) { omit = true; break; }
            }
            if (!omit) result.Add(pair.Key, pair.Value);
        }
        return result;
    }

    internal static List<string> ReadStringList(Dictionary<string, object> record, string key)
    {
        object value;
        List<object> input = record != null && record.TryGetValue(key, out value) ? value as List<object> : null;
        if (input == null) return new List<string>();
        List<string> result = new List<string>(input.Count);
        foreach (object item in input) result.Add(Convert.ToString(item, CultureInfo.InvariantCulture));
        return result;
    }

    internal static List<string> ReadStringArrayOrList(Dictionary<string, object> record, string key)
    {
        object value;
        if (record == null || !record.TryGetValue(key, out value) || value == null)
            return new List<string>();
        string[] arr = value as string[];
        if (arr != null) return new List<string>(arr);
        List<object> list = value as List<object>;
        if (list != null)
        {
            List<string> result = new List<string>(list.Count);
            foreach (object item in list) result.Add(Convert.ToString(item, CultureInfo.InvariantCulture));
            return result;
        }
        return new List<string>();
    }

    internal static string ReadString(Dictionary<string, object> record, string key)
    {
        object value;
        return record != null && record.TryGetValue(key, out value) && value != null
            ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
    }

    internal static object GetOrNull(Dictionary<string, object> record, string key)
    {
        object value;
        return record != null && record.TryGetValue(key, out value) ? value : null;
    }
}
