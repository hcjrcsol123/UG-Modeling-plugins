using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

// Shared public planar selector semantics for both NX bridge families.
public sealed partial class M2OpenModelAdapter
{
    private const double M4FaceNormalDotTolerance = 0.999;
    private const double M4BoundaryChordToleranceMm = 0.001;

    private sealed class M4FaceSelector
    {
        internal int Axis;
        internal int Sign;
        internal string AxisName;
        internal string PositionRule;
        internal double? CoordinateMm;
        internal string Canonical;
    }

    private static bool TryParseM4FaceSelector(string text, out M4FaceSelector selector)
    {
        selector = null;
        if (String.IsNullOrWhiteSpace(text) || text.Length > 256) return false;
        string value = text.Trim().ToLowerInvariant().Replace('\u3000', ' ');
        bool outermost = value.Contains("outermost") || value.Contains("most outer") ||
            value.Contains("最外侧") || value.Contains("最外面");
        Match coordinateMatch = Regex.Match(value,
            @"(?:\bat\s+)?([xyz])\s*=\s*([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:e[+-]?\d+)?)\s*(?:mm|毫米)?",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        double coordinate = 0.0;
        bool hasCoordinate = coordinateMatch.Success && Double.TryParse(coordinateMatch.Groups[2].Value,
            NumberStyles.Float, CultureInfo.InvariantCulture, out coordinate) &&
            !Double.IsNaN(coordinate) && !Double.IsInfinity(coordinate);
        if (coordinateMatch.Success && !hasCoordinate) return false;
        int axis = -1;
        int sign = 0;
        int directionTokens = 0;
        string[] axisNames = new string[] { "x", "y", "z" };
        for (int candidateAxis = 0; candidateAxis < 3; candidateAxis++)
        {
            string name = axisNames[candidateAxis];
            if (Regex.IsMatch(value, @"(?:\bpositive\s*[- ]?\s*" + name + @"\b|\b" + name + @"\s*\+|\+\s*" + name + @"\b)|正\s*" + name, RegexOptions.IgnoreCase))
            { axis = candidateAxis; sign = 1; directionTokens++; }
            if (Regex.IsMatch(value, @"(?:\bnegative\s*[- ]?\s*" + name + @"\b|\b" + name + @"\s*-|-\s*" + name + @"\b)|[负負]\s*" + name, RegexOptions.IgnoreCase))
            { axis = candidateAxis; sign = -1; directionTokens++; }
        }
        bool topAlias = Regex.IsMatch(value, @"\b(?:top|upper|topmost)\b|顶面|上表面|上面", RegexOptions.IgnoreCase);
        bool bottomAlias = Regex.IsMatch(value, @"\b(?:bottom|lower|bottommost)\b|底面|下表面|下面", RegexOptions.IgnoreCase);
        if (topAlias) { axis = 2; sign = 1; directionTokens++; }
        if (bottomAlias) { axis = 2; sign = -1; directionTokens++; }
        // One directional selector is required. A phrase containing two axes
        // cannot be reduced to whichever direction happened to be parsed last.
        if (directionTokens != 1) return false;
        if (coordinateMatch.Success && "xyz".IndexOf(Char.ToLowerInvariant(coordinateMatch.Groups[1].Value[0])) != axis)
            return false;
        if (coordinateMatch.Success && outermost) return false;
        if ((value.Contains("topmost") || value.Contains("bottommost")) && outermost) return false;

        string residue = value;
        if (coordinateMatch.Success) residue = residue.Remove(coordinateMatch.Index, coordinateMatch.Length);
        residue = Regex.Replace(residue, @"outermost|most\s+outer|最外侧|最外面", "", RegexOptions.IgnoreCase);
        residue = Regex.Replace(residue, @"\b(?:positive|negative)\s*[- ]?\s*[xyz]\b|\b[xyz]\s*[-+]|[-+]\s*[xyz]\b|正\s*[xyz]|[负負]\s*[xyz]|\b(?:top|upper|topmost|bottom|lower|bottommost)\b|顶面|上表面|上面|底面|下表面|下面", "", RegexOptions.IgnoreCase);
        residue = Regex.Replace(residue, @"\b(?:face|side|surface|planar|support|supporting|the|outer)\b|面|侧面|表面|支撑|外侧", "", RegexOptions.IgnoreCase);
        residue = Regex.Replace(residue, @"[\s,，:：()（）\[\]]", "");
        if (residue.Length != 0) return false;

        selector = new M4FaceSelector();
        selector.Axis = axis;
        selector.Sign = sign;
        selector.AxisName = axis == 0 ? "x" : (axis == 1 ? "y" : "z");
        selector.PositionRule = coordinateMatch.Success ? "at" : (outermost || value.Contains("topmost") || value.Contains("bottommost") ? "outermost" : "all");
        selector.CoordinateMm = coordinateMatch.Success ? (double?)coordinate : null;
        selector.Canonical = (sign > 0 ? "positive " : "negative ") + selector.AxisName + " side" +
            (selector.PositionRule == "outermost" ? " outermost" : (selector.PositionRule == "at" ? " at " + (coordinate == 0.0 ? "0" : coordinate.ToString("R", CultureInfo.InvariantCulture)) + " mm" : ""));
        return true;
    }

    private static List<object> M4SupportedSelectorExamples()
    {
        return new List<object> { "top", "bottom", "positive X side", "outermost positive X side",
            "positive X side at x=35 mm", "正X面", "最外侧正X面" };
    }

    private static Dictionary<string, object> M4UnsupportedSelectorResult(string selector, string revisionId)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        result.Add("selection_status", "unsupported_selector");
        result.Add("selector", selector);
        result.Add("selector_normalized", null);
        result.Add("candidate_count", 0);
        result.Add("candidates", new List<object>());
        result.Add("clarification_required", true);
        result.Add("revision_id", revisionId);
        result.Add("supported_selector_examples", M4SupportedSelectorExamples());
        return result;
    }

    private static Dictionary<string, object> M4SelectorRecord(M4FaceSelector selector)
    {
        double[] normal = new double[3];
        normal[selector.Axis] = selector.Sign;
        Dictionary<string, object> record = new Dictionary<string, object>(StringComparer.Ordinal);
        record.Add("canonical", selector.Canonical);
        record.Add("axis", selector.AxisName);
        record.Add("side", selector.Sign > 0 ? "positive" : "negative");
        record.Add("normal_world", normal);
        record.Add("position_rule", selector.PositionRule);
        if (selector.CoordinateMm.HasValue) record.Add("coordinate_mm", selector.CoordinateMm.Value);
        return record;
    }
}
