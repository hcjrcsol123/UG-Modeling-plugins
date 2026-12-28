using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using NXOpen;
using NXOpen.UF;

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
            "positive X side at x=35 mm", "正X面", "最外侧正X面",
            "all_planar", "all_cylindrical", "all_conical", "all_faces" };
    }

    internal static bool TryParseM4AllFacesSelector(string selector, out string canonical, out string surfaceType)
    {
        canonical = null;
        surfaceType = null;
        if (String.IsNullOrWhiteSpace(selector)) return false;
        string trimmed = selector.Trim();
        if (String.Equals(trimmed, "all_planar", StringComparison.OrdinalIgnoreCase))
        {
            canonical = "all_planar";
            surfaceType = "planar";
            return true;
        }
        if (String.Equals(trimmed, "all_cylindrical", StringComparison.OrdinalIgnoreCase))
        {
            canonical = "all_cylindrical";
            surfaceType = "cylindrical";
            return true;
        }
        if (String.Equals(trimmed, "all_conical", StringComparison.OrdinalIgnoreCase))
        {
            canonical = "all_conical";
            surfaceType = "conical";
            return true;
        }
        if (String.Equals(trimmed, "all_faces", StringComparison.OrdinalIgnoreCase))
        {
            canonical = "all_faces";
            surfaceType = "all";
            return true;
        }
        return false;
    }

    internal static string M4ClassifyFaceSurfaceType(int ufFaceType, Face face)
    {
        if (ufFaceType == UFConstants.UF_MODL_PLANAR_FACE) return "planar";
        if (ufFaceType == UFConstants.UF_MODL_CYLINDRICAL_FACE) return "cylindrical";
        if (ufFaceType == UFConstants.UF_MODL_CONICAL_FACE) return "conical";
        if (ufFaceType == UFConstants.UF_MODL_SPHERICAL_FACE) return "spherical";
        if (ufFaceType == UFConstants.UF_MODL_TOROIDAL_FACE) return "toroidal";
        return face != null ? face.SolidFaceType.ToString().ToLowerInvariant() : "unknown";
    }

    private static double[] M4TryNormalizeDirection(double[] dir)
    {
        if (dir == null || dir.Length < 3) return null;
        double dx = dir[0];
        double dy = dir[1];
        double dz = dir[2];
        if (Double.IsNaN(dx) || Double.IsInfinity(dx) ||
            Double.IsNaN(dy) || Double.IsInfinity(dy) ||
            Double.IsNaN(dz) || Double.IsInfinity(dz))
            return null;
        double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (len <= 1e-12 || Double.IsNaN(len) || Double.IsInfinity(len))
            return null;
        return new double[] { dx / len, dy / len, dz / len };
    }

    private static bool M4AreFinite(double[] values)
    {
        if (values == null) return false;
        for (int i = 0; i < values.Length; i++)
            if (Double.IsNaN(values[i]) || Double.IsInfinity(values[i]))
                return false;
        return true;
    }

    private static object M4FiniteOrNull(double value)
    {
        return (!Double.IsNaN(value) && !Double.IsInfinity(value)) ? (object)value : null;
    }

    internal static Dictionary<string, object> BuildM4GeneralFaceRecord(Body body, Face face, UFSession uf)
    {
        if (body == null) throw new ArgumentNullException("body");
        if (face == null) throw new ArgumentNullException("face");
        if (uf == null) uf = UFSession.GetUFSession();

        int ufType;
        int normalSense;
        double radius;
        double radiusData;
        double[] point = new double[3];
        double[] dir = new double[3];
        double[] box = new double[6];
        uf.Modl.AskFaceData(face.Tag, out ufType, point, dir, box, out radius, out radiusData, out normalSense);

        double[] bbox = new double[6];
        bool hasBbox = false;
        try
        {
            uf.Modl.AskBoundingBox(face.Tag, bbox);
            hasBbox = M4AreFinite(bbox);
        }
        catch
        {
            hasBbox = false;
        }
        if (!hasBbox)
        {
            Array.Copy(box, bbox, 6);
            hasBbox = M4AreFinite(bbox);
        }
        object bboxValue = hasBbox ? (object)bbox : null;
        double[] originMm = new double[] { point[0], point[1], point[2] };
        object originValue = M4AreFinite(originMm) ? (object)originMm : null;

        string surfaceType = M4ClassifyFaceSurfaceType(ufType, face);
        string bodyTagText = ((uint)body.Tag).ToString(CultureInfo.InvariantCulture);
        string bodyJournalId = body.JournalIdentifier != null ? body.JournalIdentifier : "";
        string bodyId = !String.IsNullOrWhiteSpace(bodyJournalId) ? bodyJournalId : ("body-tag-" + bodyTagText);
        string bodyType = body.IsSolidBody ? "solid" : "sheet";

        string faceTagText = ((uint)face.Tag).ToString(CultureInfo.InvariantCulture);
        string faceJournalId = face.JournalIdentifier != null ? face.JournalIdentifier : "";
        string faceId = !String.IsNullOrWhiteSpace(faceJournalId) ? faceJournalId : ("face-tag-" + faceTagText);

        double[] normalizedDir = M4TryNormalizeDirection(dir);
        double[] normalWorld = ufType == UFConstants.UF_MODL_PLANAR_FACE ? normalizedDir : null;
        bool hasAxis = ufType == UFConstants.UF_MODL_CYLINDRICAL_FACE ||
            ufType == UFConstants.UF_MODL_CONICAL_FACE ||
            ufType == UFConstants.UF_MODL_TOROIDAL_FACE;
        double[] axisWorld = hasAxis ? normalizedDir : null;

        bool hasRadius = ufType == UFConstants.UF_MODL_CYLINDRICAL_FACE ||
            ufType == UFConstants.UF_MODL_CONICAL_FACE ||
            ufType == UFConstants.UF_MODL_SPHERICAL_FACE ||
            ufType == UFConstants.UF_MODL_TOROIDAL_FACE;

        object areaMm2 = null;
        try
        {
            Part owningPart = face.OwningPart as Part;
            if (owningPart == null) owningPart = body.OwningPart as Part;
            if (owningPart != null && owningPart.UnitCollection != null && owningPart.MeasureManager != null)
            {
                Unit areaUnit = owningPart.UnitCollection.FindObject("SquareMilliMeter");
                Unit lengthUnit = owningPart.UnitCollection.FindObject("MilliMeter");
                MeasureFaces measured = owningPart.MeasureManager.NewFaceProperties(
                    areaUnit, lengthUnit, 0.999, new IParameterizedSurface[] { face });
                try
                {
                    double value = measured.Area;
                    if (!Double.IsNaN(value) && !Double.IsInfinity(value) && value > 0.0)
                        areaMm2 = value;
                }
                finally
                {
                    if (measured != null) measured.Dispose();
                }
            }
        }
        catch
        {
            areaMm2 = null;
        }

        Dictionary<string, object> record = new Dictionary<string, object>(StringComparer.Ordinal);
        record.Add("surface_type", surfaceType);
        record.Add("uf_face_type", ufType);
        record.Add("body_id", bodyId);
        record.Add("body_tag", bodyTagText);
        record.Add("body_type", bodyType);
        record.Add("face_journal_id", faceJournalId);
        record.Add("face_id", faceId);
        record.Add("face_tag", faceTagText);
        record.Add("origin_mm", originValue);
        record.Add("normal_world", normalWorld);
        record.Add("axis_world", axisWorld);
        record.Add("normal_sense", normalSense);
        record.Add("radius_mm", hasRadius ? M4FiniteOrNull(radius) : null);
        if (ufType == UFConstants.UF_MODL_TOROIDAL_FACE)
            record.Add("minor_radius_mm", M4FiniteOrNull(radiusData));
        if (ufType == UFConstants.UF_MODL_CONICAL_FACE)
        {
            record.Add("half_angle_rad", M4FiniteOrNull(radiusData));
            record.Add("half_angle_deg", M4FiniteOrNull(radiusData * (180.0 / Math.PI)));
        }
        record.Add("bbox_mm", bboxValue);
        record.Add("area_mm2", areaMm2);
        return record;
    }

    private static string M4RecordString(Dictionary<string, object> record, string key)
    {
        if (record == null) return "";
        object value;
        if (!record.TryGetValue(key, out value) || value == null) return "";
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }

    private static double M4RecordOriginComponent(Dictionary<string, object> record, int index)
    {
        if (record == null) return 0.0;
        object value;
        if (!record.TryGetValue("origin_mm", out value) || value == null)
        {
            if (!record.TryGetValue("plane_origin_mm", out value) || value == null)
                return 0.0;
        }
        double[] coords = value as double[];
        if (coords != null && coords.Length > index)
            return (!Double.IsNaN(coords[index]) && !Double.IsInfinity(coords[index])) ? coords[index] : 0.0;
        System.Collections.IList list = value as System.Collections.IList;
        if (list != null && list.Count > index && list[index] != null)
        {
            try
            {
                double number = Convert.ToDouble(list[index], CultureInfo.InvariantCulture);
                return (!Double.IsNaN(number) && !Double.IsInfinity(number)) ? number : 0.0;
            }
            catch
            {
                return 0.0;
            }
        }
        return 0.0;
    }

    internal static void SortM4GeneralFaceRecords(List<Dictionary<string, object>> records)
    {
        if (records == null || records.Count <= 1) return;
        records.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
        {
            int order = String.Compare(M4RecordString(a, "body_id"), M4RecordString(b, "body_id"), StringComparison.Ordinal);
            if (order != 0) return order;
            order = String.Compare(M4RecordString(a, "surface_type"), M4RecordString(b, "surface_type"), StringComparison.Ordinal);
            if (order != 0) return order;
            for (int i = 0; i < 3; i++)
            {
                order = M4RecordOriginComponent(a, i).CompareTo(M4RecordOriginComponent(b, i));
                if (order != 0) return order;
            }
            order = String.Compare(M4RecordString(a, "face_journal_id"), M4RecordString(b, "face_journal_id"), StringComparison.Ordinal);
            if (order != 0) return order;
            return String.Compare(M4RecordString(a, "face_tag"), M4RecordString(b, "face_tag"), StringComparison.Ordinal);
        });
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
