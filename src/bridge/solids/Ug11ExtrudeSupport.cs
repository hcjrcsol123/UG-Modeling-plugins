using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NXOpen;
using NXOpen.Features;
using NXOpen.GeometricUtilities;
using NXOpen.UF;
using NxSketchMcp.M2;

internal sealed class Ug11BodyMeasure
{
    internal Body Body;
    internal string Id;
    internal string TagText;
    internal bool IsSolid;
    internal double? VolumeMm3;
    internal double[] BboxMm;
    internal Dictionary<string, object> PublicRecord;
}

internal static class Ug11ExtrudeSupport
{
    internal const double F12MassPropertyAccuracy = 0.999999;

    internal static M3ExtrudeRequest NormalizeAndValidateRequest(M3ExtrudeRequest input)
    {
        if (input == null || String.IsNullOrWhiteSpace(input.SketchId))
            throw new M2ModelException("INVALID_REQUEST", "extrude requires sketch_id");
        if (String.IsNullOrWhiteSpace(input.RevisionId))
            throw new M2ModelException("INVALID_REQUEST", "revision_id is required");

        string mode = String.IsNullOrWhiteSpace(input.Mode) ? "create" : input.Mode.Trim();
        string direction = String.IsNullOrWhiteSpace(input.Direction) ? "positive" : input.Direction.Trim();
        string extent = String.IsNullOrWhiteSpace(input.Extent) ? "finite" : input.Extent.Trim();
        bool profileOutputProvided = !String.IsNullOrWhiteSpace(input.ProfileOutput);
        string profileOutput = profileOutputProvided ? input.ProfileOutput.Trim() : "solid";
        string targetBodyId = String.IsNullOrWhiteSpace(input.TargetBodyId) ? null : input.TargetBodyId.Trim();

        if (mode != "create" && mode != "unite" && mode != "subtract")
            throw new M2ModelException("INVALID_REQUEST", "mode must be create, unite, or subtract");
        if (direction != "positive" && direction != "negative")
            throw new M2ModelException("INVALID_REQUEST", "direction must be positive or negative");
        if (extent != "finite" && extent != "through_all")
            throw new M2ModelException("INVALID_REQUEST", "extent must be finite or through_all");
        if (profileOutput != "solid" && profileOutput != "sheet")
            throw new M2ModelException("INVALID_REQUEST", "profile_output must be solid or sheet");

        if (mode == "create")
        {
            if (targetBodyId != null)
                throw new M2ModelException("INVALID_REQUEST", "create extrusion does not accept target_body_id");
            if (extent != "finite")
                throw new M2ModelException("INVALID_REQUEST", "create extrusion supports only finite extent");
        }
        else
        {
            if (targetBodyId == null)
                throw new M2ModelException("INVALID_REQUEST", "unite and subtract require one explicit target_body_id");
            if (profileOutput != "solid")
                throw new M2ModelException("INVALID_REQUEST", "boolean extrusion supports solid output only");
        }

        if (profileOutput == "sheet" && (mode != "create" || extent != "finite"))
            throw new M2ModelException("INVALID_REQUEST", "sheet output supports only finite create extrusion");

        double startOffset = input.StartOffsetMm;
        double endOffset = input.EndOffsetMm;
        double depth = input.DepthMm;
        Ug11P2ReadSupport.EnsureFinite(startOffset, "start_offset_mm");
        Ug11P2ReadSupport.EnsureFinite(endOffset, "end_offset_mm");
        Ug11P2ReadSupport.EnsureFinite(depth, "depth_mm");

        if (extent == "finite")
        {
            if (depth < 0.0)
                throw new M2ModelException("INVALID_REQUEST", "depth_mm must be positive");
            if (startOffset == 0.0 && endOffset == 0.0 && depth > 0.0)
            {
                endOffset = depth;
            }
            double span = endOffset - startOffset;
            if (!Ug11P2ReadSupport.IsFinite(span) || span <= 0.0)
                throw new M2ModelException("INVALID_REQUEST", "finite Extrude requires finite start/end offsets with end > start and a finite span");
            if (depth > 0.0 && !Ug11P2ReadSupport.NearlyEqualTol(span, depth, 1e-9))
                throw new M2ModelException("INVALID_REQUEST", "depth_mm does not match (end_offset_mm - start_offset_mm)");
            depth = span;
        }
        else
        {
            if (depth != 0.0 || endOffset != 0.0)
                throw new M2ModelException("INVALID_REQUEST", "through_all does not accept finite depth/end offsets");
            depth = 0.0;
            endOffset = 0.0;
        }

        double? draftAngleDeg = input.DraftAngleDeg;
        if (draftAngleDeg.HasValue)
        {
            Ug11P2ReadSupport.EnsureFinite(draftAngleDeg.Value, "draft_angle_deg");
            if (Math.Abs(draftAngleDeg.Value) >= 90.0)
                throw new M2ModelException("INVALID_REQUEST", "draft_angle_deg must satisfy |draft_angle_deg| < 90");
        }

        double? offsetStartMm = input.OffsetStartMm;
        double? offsetEndMm = input.OffsetEndMm;
        if (offsetStartMm.HasValue)
            Ug11P2ReadSupport.EnsureFinite(offsetStartMm.Value, "offset_start_mm");
        if (offsetEndMm.HasValue)
            Ug11P2ReadSupport.EnsureFinite(offsetEndMm.Value, "offset_end_mm");
        if (offsetStartMm.HasValue && offsetEndMm.HasValue &&
            Math.Abs(offsetEndMm.Value - offsetStartMm.Value) <= 1e-6)
            throw new M2ModelException("INVALID_REQUEST", "offset_end_mm and offset_start_mm must differ by more than 1e-6 mm");

        string[] curveIds = NormalizeCurveIds(input.CurveIds);

        return new M3ExtrudeRequest
        {
            RevisionId = input.RevisionId,
            SketchId = input.SketchId.Trim(),
            Mode = mode,
            Direction = direction,
            Extent = extent,
            ProfileOutput = profileOutput,
            DepthMm = depth,
            StartOffsetMm = startOffset,
            EndOffsetMm = endOffset,
            DraftAngleDeg = draftAngleDeg,
            OffsetStartMm = offsetStartMm,
            OffsetEndMm = offsetEndMm,
            CurveIds = curveIds,
            TargetBodyId = targetBodyId,
            FeatureName = input.FeatureName
        };
    }

    internal static M3ExtrudeRequest CloneRequest(M3ExtrudeRequest input)
    {
        if (input == null) return null;
        string[] curveIds = null;
        if (input.CurveIds != null)
        {
            curveIds = new string[input.CurveIds.Length];
            Array.Copy(input.CurveIds, curveIds, input.CurveIds.Length);
        }
        return new M3ExtrudeRequest
        {
            RevisionId = input.RevisionId,
            SketchId = input.SketchId,
            Mode = input.Mode,
            Direction = input.Direction,
            Extent = input.Extent,
            ProfileOutput = input.ProfileOutput,
            DepthMm = input.DepthMm,
            StartOffsetMm = input.StartOffsetMm,
            EndOffsetMm = input.EndOffsetMm,
            DraftAngleDeg = input.DraftAngleDeg,
            OffsetStartMm = input.OffsetStartMm,
            OffsetEndMm = input.OffsetEndMm,
            CurveIds = curveIds,
            TargetBodyId = input.TargetBodyId,
            FeatureName = input.FeatureName
        };
    }

    internal static string[] NormalizeCurveIds(string[] input)
    {
        if (input == null) return null;
        if (input.Length == 0 || input.Length > 256)
            throw new M2ModelException("INVALID_REQUEST", "curve_ids must contain between 1 and 256 unique non-empty curve ids");
        string[] copy = new string[input.Length];
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < input.Length; i++)
        {
            if (String.IsNullOrWhiteSpace(input[i]))
                throw new M2ModelException("INVALID_REQUEST", "curve_ids entries must be non-empty strings");
            string trimmed = input[i].Trim();
            if (!seen.Add(trimmed))
                throw new M2ModelException("INVALID_REQUEST", "curve_ids must be unique");
            copy[i] = trimmed;
        }
        return copy;
    }

    internal static bool HasActiveDraft(M3ExtrudeRequest request)
    {
        return request != null && request.DraftAngleDeg.HasValue && Math.Abs(request.DraftAngleDeg.Value) > 1e-12;
    }

    internal static bool HasActiveOffset(M3ExtrudeRequest request)
    {
        return request != null &&
            ((request.OffsetStartMm.HasValue && Math.Abs(request.OffsetStartMm.Value) > 1e-12) ||
             (request.OffsetEndMm.HasValue && Math.Abs(request.OffsetEndMm.Value) > 1e-12));
    }

    internal static bool HasCurveIds(M3ExtrudeRequest request)
    {
        return request != null && request.CurveIds != null && request.CurveIds.Length > 0;
    }

    internal static bool IsWholeSketchSectionVerified(Dictionary<string, object> analysis)
    {
        return IsSectionVerified(analysis, true);
    }

    internal static bool IsSectionVerified(Dictionary<string, object> analysis, bool allowCurveDumbRule)
    {
        if (analysis == null) return false;
        object statusValue, matchValue, fingerprintValue;
        Dictionary<string, object> match = analysis.TryGetValue("section_domain_match", out matchValue)
            ? matchValue as Dictionary<string, object> : null;
        object matchStatus = null;
        if (match != null) match.TryGetValue("status", out matchStatus);
        if (match == null || !String.Equals(Convert.ToString(matchStatus, CultureInfo.InvariantCulture), "MATCHED", StringComparison.Ordinal))
            return false;
        if (!analysis.TryGetValue("input_geometry_domain_fingerprint", out fingerprintValue) ||
            String.IsNullOrEmpty(Convert.ToString(fingerprintValue, CultureInfo.InvariantCulture)) ||
            !analysis.ContainsKey("section_output_domain_fingerprint"))
            return false;
        if (!analysis.TryGetValue("status", out statusValue))
            return false;
        string status = Convert.ToString(statusValue, CultureInfo.InvariantCulture);
        if (String.Equals(status, "VERIFIED", StringComparison.Ordinal) ||
            String.Equals(status, "LIGHT_VERIFIED_S01", StringComparison.Ordinal))
            return true;
        if (!allowCurveDumbRule || !String.Equals(status, "SECTION_DOMAIN_MISMATCH", StringComparison.Ordinal))
            return false;
        object reasonValue;
        if (!analysis.TryGetValue("failure_reason", out reasonValue) || reasonValue == null)
            return false;
        string reasonText = Convert.ToString(reasonValue, CultureInfo.InvariantCulture);
        if (String.IsNullOrEmpty(reasonText)) return false;
        string[] tokens = reasonText.Split(';');
        int validTokens = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i].Trim();
            if (token.Length == 0) continue;
            if (!token.StartsWith("SECTION_RULE_NOT_VERIFIED_", StringComparison.Ordinal))
                return false;
            validTokens++;
        }
        return validTokens > 0;
    }

    internal static string GetProfileFingerprint(Dictionary<string, object> analysis, string key)
    {
        object value;
        string fingerprint = analysis != null && analysis.TryGetValue(key, out value)
            ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
        if (String.IsNullOrEmpty(fingerprint))
            throw new M2ModelException("M3_PROFILE_READBACK_FAILED", "F12 profile analysis did not return " + key);
        return fingerprint;
    }

    internal static int ReadProfileCount(Dictionary<string, object> analysis, string field)
    {
        object value;
        int count;
        if (analysis == null || !analysis.TryGetValue(field, out value) ||
            !Int32.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out count) || count < 0)
            throw new M2ModelException("MODEL_READ_FAILED", "F12 profile analysis did not return a valid " + field);
        return count;
    }

    internal static double ValueTolerance(double left, double right)
    {
        double scale = Math.Max(Math.Abs(left), Math.Abs(right));
        return Math.Max(1e-7, scale * 1e-9);
    }

    internal static bool NearlyEqual(double left, double right)
    {
        if (!Ug11P2ReadSupport.IsFinite(left) || !Ug11P2ReadSupport.IsFinite(right)) return false;
        return Math.Abs(left - right) <= ValueTolerance(left, right);
    }

    internal static bool TryFiniteNumber(object value, out double number)
    {
        number = 0.0;
        if (value is double) { number = (double)value; return Ug11P2ReadSupport.IsFinite(number); }
        if (value is float) { number = (float)value; return Ug11P2ReadSupport.IsFinite(number); }
        if (value is int) { number = (int)value; return true; }
        if (value is long) { number = (long)value; return true; }
        return value is string &&
            Double.TryParse((string)value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
            Ug11P2ReadSupport.IsFinite(number);
    }

    internal static List<Ug11BodyMeasure> CaptureExtrudeBodyMeasures(Part part)
    {
        return CaptureExtrudeBodyMeasures(part, F12MassPropertyAccuracy);
    }

    internal static List<Ug11BodyMeasure> CaptureExtrudeBodyMeasures(Part part, double accuracy)
    {
        if (part == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Work Part is unavailable for body measurement");
        if (part.PartUnits != BasePart.Units.Millimeters)
            throw new M2ModelException("UNSUPPORTED_UNITS", "UG11 extrude body measurement requires millimeters");
        Body[] bodies = part.Bodies.ToArray();
        if (bodies == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Bodies.ToArray returned null during Extrude measurement");

        // NX 11 NewMassProperties unit order: area, volume, mass, length, weight.
        Unit[] massUnits = new Unit[]
        {
            part.UnitCollection.FindObject("SquareMilliMeter"),
            part.UnitCollection.FindObject("CubicMilliMeter"),
            part.UnitCollection.FindObject("Kilogram"),
            part.UnitCollection.FindObject("MilliMeter"),
            part.UnitCollection.FindObject("Newton")
        };
        for (int i = 0; i < massUnits.Length; i++)
        {
            if (massUnits[i] == null)
                throw new M2ModelException("MODEL_READ_FAILED", "NX millimeter mass-property units are unavailable");
        }

        UFSession uf = UFSession.GetUFSession();
        List<Ug11BodyMeasure> result = new List<Ug11BodyMeasure>(bodies.Length);
        foreach (Body body in bodies)
        {
            if (body == null)
                throw new M2ModelException("MODEL_READ_FAILED", "body collection contains null during Extrude measurement");
            Ug11BodyMeasure measured = new Ug11BodyMeasure();
            measured.Body = body;
            measured.Id = Ug11P2ReadSupport.RequiredJournalId(body, "body");
            measured.TagText = body.Tag.ToString();
            measured.IsSolid = body.IsSolidBody;

            if (body.IsSolidBody)
            {
                MeasureBodies mass = null;
                try
                {
                    mass = part.MeasureManager.NewMassProperties(massUnits, accuracy, new Body[] { body });
                    if (mass == null || !Ug11P2ReadSupport.IsFinite(mass.Volume))
                        throw new M2ModelException("MODEL_READ_FAILED", "NX returned no finite solid volume");
                    measured.VolumeMm3 = mass.Volume;
                }
                finally
                {
                    if (mass != null)
                    {
                        try { mass.Dispose(); }
                        catch (Exception ex)
                        {
                            throw AnalysisStateUnknown("NX MeasureBodies cleanup failed", ex);
                        }
                    }
                }
            }

            double[] corner = new double[3];
            double[] distances = new double[3];
            double[,] directions = new double[3, 3];
            uf.Modl.AskBoundingBoxExact(body.Tag, Tag.Null, corner, directions, distances);
            double[] box = new double[] { corner[0], corner[1], corner[2], corner[0], corner[1], corner[2] };
            for (int i = 0; i < 3; i++)
            {
                for (int j = 0; j < 3; j++)
                {
                    double delta = directions[i, j] * distances[i];
                    if (delta < 0.0) box[j] += delta; else box[j + 3] += delta;
                }
            }
            for (int i = 0; i < box.Length; i++)
            {
                if (!Ug11P2ReadSupport.IsFinite(box[i]))
                    throw new M2ModelException("MODEL_READ_FAILED", "NX returned a non-finite body bounding box");
            }
            measured.BboxMm = box;
            measured.PublicRecord = new Dictionary<string, object>(StringComparer.Ordinal);
            measured.PublicRecord.Add("journal_id", measured.Id);
            measured.PublicRecord.Add("is_solid", measured.IsSolid);
            measured.PublicRecord.Add("volume_mm3", measured.VolumeMm3.HasValue ? (object)measured.VolumeMm3.Value : null);
            measured.PublicRecord.Add("bbox_mm", Ug11P2ReadSupport.NumberList(measured.BboxMm));
            measured.PublicRecord.Add("measurement_status", "MEASURED");
            result.Add(measured);
        }

        result.Sort(CompareBodyMeasures);
        return result;
    }

    private static int CompareBodyMeasures(Ug11BodyMeasure left, Ug11BodyMeasure right)
    {
        int cmp = String.CompareOrdinal(left.Id, right.Id);
        return cmp != 0 ? cmp : String.CompareOrdinal(left.TagText, right.TagText);
    }

    internal static Ug11BodyMeasure FindBodyMeasure(List<Ug11BodyMeasure> bodies, string bodyId)
    {
        if (bodies == null)
            throw new M2ModelException("MODEL_READ_FAILED", "body measurements are unavailable");
        Ug11BodyMeasure found = null;
        int matches = 0;
        foreach (Ug11BodyMeasure body in bodies)
        {
            if (String.Equals(body.Id, bodyId, StringComparison.Ordinal))
            {
                found = body;
                matches++;
            }
        }
        if (matches != 1 || found == null)
            throw new M2ModelException(matches == 0 ? "BODY_NOT_FOUND" : "AMBIGUOUS_BODY",
                "body measurement id is unavailable or ambiguous");
        return found;
    }

    internal static List<object> BodyMeasureRecords(List<Ug11BodyMeasure> bodies, string omitBodyId)
    {
        List<object> records = new List<object>();
        if (bodies == null) return records;
        foreach (Ug11BodyMeasure body in bodies)
        {
            if (omitBodyId == null || !String.Equals(body.Id, omitBodyId, StringComparison.Ordinal))
                records.Add(CloneRecord(body.PublicRecord));
        }
        return records;
    }

    internal static bool BodyMeasuresEqual(List<Ug11BodyMeasure> before, List<Ug11BodyMeasure> after,
        out Dictionary<string, object> evidence)
    {
        List<object> beforeRecs = BodyMeasureRecords(before, null);
        List<object> afterRecs = BodyMeasureRecords(after, null);
        bool same = beforeRecs.Count == afterRecs.Count;
        if (same)
        {
            for (int i = 0; i < beforeRecs.Count; i++)
            {
                Dictionary<string, object> left = beforeRecs[i] as Dictionary<string, object>;
                Dictionary<string, object> right = afterRecs[i] as Dictionary<string, object>;
                if (left == null || right == null ||
                    !String.Equals(Convert.ToString(left["journal_id"], CultureInfo.InvariantCulture),
                        Convert.ToString(right["journal_id"], CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
                    !Object.Equals(left["is_solid"], right["is_solid"]) ||
                    !String.Equals(Convert.ToString(left["measurement_status"], CultureInfo.InvariantCulture),
                        Convert.ToString(right["measurement_status"], CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
                    !NullableNumberEqual(left["volume_mm3"], right["volume_mm3"]) ||
                    !NumericListEqual(left["bbox_mm"] as List<object>, right["bbox_mm"] as List<object>))
                {
                    same = false;
                    break;
                }
            }
        }
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence.Add("status", same ? "VERIFIED" : "MISMATCH");
        evidence.Add("before", beforeRecs);
        evidence.Add("after", afterRecs);
        evidence.Add("body_count_before", beforeRecs.Count);
        evidence.Add("body_count_after", afterRecs.Count);
        evidence.Add("tolerance", "max(1e-7, max(|a|,|b|)*1e-9) in mm and mm^3");
        return same;
    }

    internal static double? AggregateBodyVolume(List<Ug11BodyMeasure> bodies)
    {
        if (bodies == null || bodies.Count == 0) return null;
        double total = 0.0;
        foreach (Ug11BodyMeasure body in bodies)
        {
            if (body == null || !body.IsSolid || !body.VolumeMm3.HasValue) return null;
            total += body.VolumeMm3.Value;
            if (!Ug11P2ReadSupport.IsFinite(total)) return null;
        }
        return total;
    }

    internal static double[] AggregateBodyBounds(List<Ug11BodyMeasure> bodies)
    {
        if (bodies == null || bodies.Count == 0) return null;
        double[] bounds = null;
        foreach (Ug11BodyMeasure body in bodies)
        {
            if (body == null || body.BboxMm == null || body.BboxMm.Length != 6) return null;
            if (bounds == null) bounds = (double[])body.BboxMm.Clone();
            else
            {
                for (int i = 0; i < 3; i++) bounds[i] = Math.Min(bounds[i], body.BboxMm[i]);
                for (int i = 3; i < 6; i++) bounds[i] = Math.Max(bounds[i], body.BboxMm[i]);
            }
        }
        return bounds;
    }

    internal static List<Ug11BodyMeasure> ResolveAffectedBodies(List<Ug11BodyMeasure> after, Feature feature)
    {
        if (after == null || feature == null)
            throw new M2ModelException("M3_BODY_READ_FAILED", "NX returned no Extrude feature or body inventory");
        BodyFeature bodyFeature = feature as BodyFeature;
        Body[] featureBodies = bodyFeature == null ? null : bodyFeature.GetBodies();
        if (featureBodies == null || featureBodies.Length == 0)
            throw new M2ModelException("M3_BODY_READ_FAILED", "NX Extrude feature returned no result bodies");

        HashSet<string> seenTags = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> seenIds = new HashSet<string>(StringComparer.Ordinal);
        List<Ug11BodyMeasure> result = new List<Ug11BodyMeasure>(featureBodies.Length);
        foreach (Body candidate in featureBodies)
        {
            if (candidate == null)
                throw new M2ModelException("M3_BODY_READ_FAILED", "NX Extrude feature body list contains null");
            string tag = candidate.Tag.ToString();
            string id = Ug11P2ReadSupport.RequiredJournalId(candidate, "Extrude result body");
            if (!seenTags.Add(tag) || !seenIds.Add(id))
                throw new M2ModelException("M3_BODY_READ_FAILED", "NX Extrude feature returned duplicate result bodies");
            Ug11BodyMeasure found = null;
            foreach (Ug11BodyMeasure body in after)
            {
                if (!body.Body.Tag.Equals(candidate.Tag)) continue;
                if (found != null)
                    throw new M2ModelException("M3_BODY_READ_FAILED", "Extrude result body has duplicate Work Part inventory entries");
                found = body;
            }
            if (found == null)
                throw new M2ModelException("M3_BODY_READ_FAILED", "an Extrude feature result body is absent from the Work Part body inventory");
            result.Add(found);
        }
        result.Sort(CompareBodyMeasures);
        return result;
    }

    internal static bool AffectedBodiesMatch(List<Ug11BodyMeasure> expected, List<Ug11BodyMeasure> actual,
        out Dictionary<string, object> evidence)
    {
        List<string> expectedTags = new List<string>();
        List<string> actualTags = new List<string>();
        if (expected != null)
            foreach (Ug11BodyMeasure body in expected) expectedTags.Add(body.TagText);
        if (actual != null)
            foreach (Ug11BodyMeasure body in actual) actualTags.Add(body.TagText);
        expectedTags.Sort(StringComparer.Ordinal);
        actualTags.Sort(StringComparer.Ordinal);
        bool same = expectedTags.Count == actualTags.Count;
        if (same)
        {
            for (int i = 0; i < expectedTags.Count; i++)
                if (!String.Equals(expectedTags[i], actualTags[i], StringComparison.Ordinal)) { same = false; break; }
        }
        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", same ? "VERIFIED" : "MISMATCH" },
            { "expected_body_tags", Ug11P2ReadSupport.ObjectStrings(expectedTags) },
            { "actual_body_tags", Ug11P2ReadSupport.ObjectStrings(actualTags) }
        };
        return same;
    }

    internal static Dictionary<string, object> CaptureAuditedBodyGeometry(Part work, Body body)
    {
        if (work == null || body == null)
            throw new M2ModelException("M3_BODY_READ_FAILED", "F12 direct body geometry snapshot input is unavailable");
        UFSession uf = UFSession.GetUFSession();
        bool modifiedBefore;
        HashSet<string> tagsBefore;
        try
        {
            modifiedBefore = uf.Part.IsModified(work.Tag);
            tagsBefore = CurrentBodyTags(work);
        }
        catch (Exception ex)
        {
            throw AnalysisStateUnknown("F12 could not establish Work Part state before direct body geometry snapshot", ex);
        }
        string requestedTag;
        try { requestedTag = body.Tag.ToString(); }
        catch (Exception ex)
        {
            throw new M2ModelException("M3_BODY_READ_FAILED",
                "F12 direct body geometry snapshot could not read the requested body identity (" + ex.GetType().Name + ")");
        }
        if (!tagsBefore.Contains(requestedTag))
            throw new M2ModelException("M3_BODY_READ_FAILED",
                "F12 direct body geometry snapshot input is absent from the Work Part body inventory");

        Dictionary<string, object> record = null;
        Exception captureFailure = null;
        try { record = F12BodyGeometrySnapshot.Capture(work, body); }
        catch (Exception ex) { captureFailure = ex; }

        bool modifiedAfter;
        HashSet<string> tagsAfter;
        try
        {
            modifiedAfter = uf.Part.IsModified(work.Tag);
            tagsAfter = CurrentBodyTags(work);
        }
        catch (Exception ex)
        {
            throw AnalysisStateUnknown("F12 could not verify Work Part state after direct body geometry snapshot", ex);
        }
        if (modifiedBefore != modifiedAfter)
            throw AnalysisStateUnknown("F12 direct body geometry snapshot changed Work Part dirty state", null);
        if (tagsBefore.Count != tagsAfter.Count || !tagsBefore.SetEquals(tagsAfter))
            throw AnalysisStateUnknown("F12 direct body geometry snapshot changed the Work Part body inventory", null);
        ThrowIfAnalysisStateUnknown(captureFailure, "F12 direct body geometry resource cleanup could not be verified");
        if (captureFailure != null)
            throw new M2ModelException("M3_BODY_READ_FAILED",
                "F12 could not capture body geometry after proving the Work Part remained unchanged (" + captureFailure.GetType().Name + ")");
        if (record == null)
            throw new M2ModelException("M3_BODY_READ_FAILED", "F12 direct body geometry snapshot returned no record");
        return record;
    }

    internal static Dictionary<string, string> CaptureBodyFingerprints(Part work, List<Ug11BodyMeasure> bodies)
    {
        if (work == null || bodies == null)
            throw new M2ModelException("M3_BODY_READ_FAILED", "F12 body signature input is unavailable");
        UFSession uf = UFSession.GetUFSession();
        bool modifiedBefore;
        try { modifiedBefore = uf.Part.IsModified(work.Tag); }
        catch (Exception ex)
        {
            throw AnalysisStateUnknown("F12 could not capture Work Part dirty state before geometry measurement", ex);
        }

        HashSet<string> expectedTags;
        HashSet<string> suppliedTags = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            expectedTags = CurrentBodyTags(work);
            foreach (Ug11BodyMeasure measured in bodies)
                if (measured == null || measured.Body == null || !suppliedTags.Add(measured.Body.Tag.ToString()))
                    throw new InvalidOperationException("F12 body signature input contains a null or duplicate Tag");
        }
        catch (Exception ex)
        {
            throw AnalysisStateUnknown("F12 could not establish the body inventory before geometry measurement", ex);
        }
        if (!expectedTags.SetEquals(suppliedTags) || expectedTags.Count != suppliedTags.Count)
            throw new M2ModelException("M3_BODY_READ_FAILED",
                "F12 body signature input differs from the current Work Part body inventory");

        Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.Ordinal);
        Exception captureFailure = null;
        foreach (Ug11BodyMeasure measured in bodies)
        {
            string tag = measured.Body.Tag.ToString();
            if (String.IsNullOrEmpty(tag) || result.ContainsKey(tag))
            {
                captureFailure = new InvalidOperationException("body signature inventory contains duplicate or missing Tags");
                break;
            }
            try
            {
                Dictionary<string, object> record = F12BodyGeometrySnapshot.Capture(work, measured.Body);
                result.Add(tag, F12BodyGeometrySnapshot.Canonical(record));
            }
            catch (Exception ex)
            {
                captureFailure = ex;
                break;
            }
        }

        bool modifiedAfter;
        bool bodyInventoryMatches;
        try
        {
            modifiedAfter = uf.Part.IsModified(work.Tag);
            HashSet<string> afterTags = CurrentBodyTags(work);
            bodyInventoryMatches = afterTags.SetEquals(expectedTags) && afterTags.Count == expectedTags.Count;
        }
        catch (Exception ex)
        {
            throw AnalysisStateUnknown("F12 could not verify Work Part state after geometry measurement", ex);
        }
        if (modifiedBefore != modifiedAfter)
            throw AnalysisStateUnknown("F12 body geometry measurement changed Work Part dirty state", null);
        if (!bodyInventoryMatches)
            throw AnalysisStateUnknown("F12 body geometry measurement changed the Work Part body inventory", null);
        if (captureFailure != null)
        {
            ThrowIfAnalysisStateUnknown(captureFailure, "F12 body geometry resource cleanup could not be verified");
            throw new M2ModelException("M3_BODY_READ_FAILED",
                "F12 could not capture a complete body geometry signature (" + captureFailure.GetType().Name + ")");
        }
        return result;
    }

    internal static bool BodyFingerprintsEqual(Dictionary<string, string> before, Dictionary<string, string> after,
        out Dictionary<string, object> evidence)
    {
        bool same = before != null && after != null && before.Count == after.Count;
        List<string> missing = new List<string>();
        List<string> added = new List<string>();
        List<string> changed = new List<string>();
        if (before != null)
        {
            foreach (KeyValuePair<string, string> pair in before)
            {
                string current;
                if (after == null || !after.TryGetValue(pair.Key, out current)) missing.Add(pair.Key);
                else if (!String.Equals(pair.Value, current, StringComparison.Ordinal)) changed.Add(pair.Key);
            }
        }
        if (after != null)
        {
            foreach (KeyValuePair<string, string> pair in after)
                if (before == null || !before.ContainsKey(pair.Key)) added.Add(pair.Key);
        }
        same = same && missing.Count == 0 && added.Count == 0 && changed.Count == 0;
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence.Add("status", same ? "VERIFIED" : "MISMATCH");
        evidence.Add("body_count_before", before == null ? 0 : before.Count);
        evidence.Add("body_count_after", after == null ? 0 : after.Count);
        evidence.Add("missing_body_tags", Ug11P2ReadSupport.ObjectStrings(missing));
        evidence.Add("added_body_tags", Ug11P2ReadSupport.ObjectStrings(added));
        evidence.Add("changed_geometry_body_tags", Ug11P2ReadSupport.ObjectStrings(changed));
        evidence.Add("comparison", "NX analytic/NURBS edge and face parameters, topology, and UV surface samples by stable session Tag");
        return same;
    }

    internal static bool NonTargetBodiesMatch(
        Dictionary<string, string> fingerprintsBefore, Dictionary<string, string> fingerprintsAfter,
        Dictionary<string, string> sessionSigsBefore, Dictionary<string, string> sessionSigsAfter,
        string targetBodyTag, List<Ug11BodyMeasure> affectedBodies, out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (fingerprintsBefore == null || fingerprintsAfter == null ||
            sessionSigsBefore == null || sessionSigsAfter == null || affectedBodies == null)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "F12 before/after body fingerprints, session signatures, or feature outputs are unavailable");
            return false;
        }
        HashSet<string> excludedBefore = new HashSet<string>(StringComparer.Ordinal);
        if (!String.IsNullOrEmpty(targetBodyTag)) excludedBefore.Add(targetBodyTag);
        HashSet<string> excludedAfter = new HashSet<string>(StringComparer.Ordinal);
        foreach (Ug11BodyMeasure body in affectedBodies)
            if (body != null && !String.IsNullOrEmpty(body.TagText)) excludedAfter.Add(body.TagText);

        Dictionary<string, string> beforeFp = FilterMap(fingerprintsBefore, excludedBefore);
        Dictionary<string, string> afterFp = FilterMap(fingerprintsAfter, excludedAfter);
        Dictionary<string, string> beforeSig = FilterMap(sessionSigsBefore, excludedBefore);
        Dictionary<string, string> afterSig = FilterMap(sessionSigsAfter, excludedAfter);

        Dictionary<string, object> fpEvidence;
        bool fpSame = BodyFingerprintsEqual(beforeFp, afterFp, out fpEvidence);
        Dictionary<string, object> sigEvidence;
        bool sigSame = BodyFingerprintsEqual(beforeSig, afterSig, out sigEvidence);
        bool same = fpSame && sigSame;

        evidence.Add("status", same ? "VERIFIED" : "MISMATCH");
        evidence.Add("comparison", fpEvidence);
        evidence.Add("session_signature_comparison", sigEvidence);
        evidence.Add("excluded_target_tag", String.IsNullOrEmpty(targetBodyTag) ? null : (object)targetBodyTag);
        evidence.Add("excluded_feature_output_tags", Ug11P2ReadSupport.ObjectStrings(SortedStrings(excludedAfter)));
        evidence.Add("compared_tags", Ug11P2ReadSupport.ObjectStrings(SortedStrings(beforeFp.Keys)));
        return same;
    }

    internal static List<object> NonTargetFingerprintRecords(Dictionary<string, string> fingerprints,
        string targetBodyTag, List<Ug11BodyMeasure> featureOutputs)
    {
        HashSet<string> excluded = new HashSet<string>(StringComparer.Ordinal);
        if (!String.IsNullOrEmpty(targetBodyTag)) excluded.Add(targetBodyTag);
        if (featureOutputs != null)
        {
            foreach (Ug11BodyMeasure body in featureOutputs)
                if (body != null && !String.IsNullOrEmpty(body.TagText)) excluded.Add(body.TagText);
        }
        List<string> tags = new List<string>();
        if (fingerprints != null)
        {
            foreach (KeyValuePair<string, string> item in fingerprints)
                if (!excluded.Contains(item.Key)) tags.Add(item.Key);
        }
        tags.Sort(StringComparer.Ordinal);
        List<object> records = new List<object>(tags.Count);
        foreach (string tag in tags)
        {
            records.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "body_tag", tag },
                { "geometry_signature_captured", true },
                { "signature_character_count", fingerprints[tag] == null ? 0 : fingerprints[tag].Length }
            });
        }
        return records;
    }

    internal static bool SheetSurfaceAreaMatches(Part work, List<Ug11BodyMeasure> bodies,
        Dictionary<string, object> profileAnalysis, double spanMm,
        out double? expectedAreaMm2, out double? actualAreaMm2,
        out Dictionary<string, object> evidence)
    {
        return SheetSurfaceAreaMatches(work, bodies, profileAnalysis, spanMm, false,
            out expectedAreaMm2, out actualAreaMm2, out evidence);
    }

    internal static bool SheetSurfaceAreaMatches(Part work, List<Ug11BodyMeasure> bodies,
        Dictionary<string, object> profileAnalysis, double spanMm, bool hasDraftOrOffset,
        out double? expectedAreaMm2, out double? actualAreaMm2,
        out Dictionary<string, object> evidence)
    {
        expectedAreaMm2 = null;
        actualAreaMm2 = null;
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (hasDraftOrOffset)
        {
            if (bodies == null || bodies.Count == 0)
            {
                evidence.Add("status", "MISMATCH");
                evidence.Add("reason", "sheet bodies are unavailable");
                return false;
            }
            foreach (Ug11BodyMeasure bodyMeasure in bodies)
            {
                if (bodyMeasure == null || bodyMeasure.Body == null || bodyMeasure.IsSolid)
                {
                    evidence.Add("status", "MISMATCH");
                    evidence.Add("reason", "explicit sheet request returned a solid or missing body");
                    return false;
                }
            }
            evidence.Add("status", "SKIPPED_DRAFT_OR_OFFSET");
            evidence.Add("reason", "analytical curve_length * span sheet area check skipped because draft or thin-wall offset is active");
            return true;
        }
        List<object> inputRecords = profileAnalysis != null && profileAnalysis.ContainsKey("input_geometry_records")
            ? profileAnalysis["input_geometry_records"] as List<object> : null;
        if (work == null || bodies == null || bodies.Count == 0 || inputRecords == null ||
            inputRecords.Count == 0 || !Ug11P2ReadSupport.IsFinite(spanMm) || spanMm <= 0.0)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "sheet bodies, active profile records, or finite span are unavailable");
            return false;
        }
        double totalCurveLength = 0.0;
        foreach (object value in inputRecords)
        {
            Dictionary<string, object> source = value as Dictionary<string, object>;
            Dictionary<string, object> geometry = source != null && source.ContainsKey("geometry")
                ? source["geometry"] as Dictionary<string, object> : null;
            object rawLength;
            double length;
            if (geometry == null || !geometry.TryGetValue("length_mm", out rawLength) ||
                !TryFiniteNumber(rawLength, out length) || length <= 0.0)
            {
                evidence.Add("status", "MISMATCH");
                evidence.Add("reason", "active Section input has no positive finite curve length");
                return false;
            }
            totalCurveLength += length;
            if (!Ug11P2ReadSupport.IsFinite(totalCurveLength))
            {
                evidence.Add("status", "MISMATCH");
                evidence.Add("reason", "profile curve length sum overflowed");
                return false;
            }
        }
        double expected = totalCurveLength * spanMm;
        if (!Ug11P2ReadSupport.IsFinite(expected) || expected <= 0.0)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "expected sheet area is not positive and finite");
            return false;
        }
        expectedAreaMm2 = expected;

        double totalArea = 0.0;
        List<object> bodyAreas = new List<object>();
        foreach (Ug11BodyMeasure bodyMeasure in bodies)
        {
            if (bodyMeasure == null || bodyMeasure.Body == null || bodyMeasure.IsSolid)
            {
                evidence.Add("status", "MISMATCH");
                evidence.Add("reason", "explicit sheet request returned a solid or missing body");
                return false;
            }
            Dictionary<string, object> geometry = CaptureAuditedBodyGeometry(work, bodyMeasure.Body);
            List<object> faces = geometry["faces"] as List<object>;
            if (faces == null || faces.Count == 0)
            {
                evidence.Add("status", "MISMATCH");
                evidence.Add("reason", "sheet result has no measurable faces");
                return false;
            }
            double bodyArea = 0.0;
            foreach (object faceValue in faces)
            {
                Dictionary<string, object> face = faceValue as Dictionary<string, object>;
                object rawArea;
                double area;
                if (face == null || !face.TryGetValue("area_mm2", out rawArea) ||
                    !TryFiniteNumber(rawArea, out area) || area <= 0.0)
                {
                    evidence.Add("status", "MISMATCH");
                    evidence.Add("reason", "sheet face lacks a positive finite native surface area");
                    return false;
                }
                bodyArea += area;
            }
            if (!Ug11P2ReadSupport.IsFinite(bodyArea) || bodyArea <= 0.0)
            {
                evidence.Add("status", "MISMATCH");
                evidence.Add("reason", "sheet body has zero or invalid surface area");
                return false;
            }
            totalArea += bodyArea;
            bodyAreas.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "body_tag", bodyMeasure.TagText },
                { "face_count", faces.Count },
                { "surface_area_mm2", bodyArea },
                { "solid", false }
            });
        }
        actualAreaMm2 = totalArea;
        double tolerance = Math.Max(1.0e-4, expected * 1.0e-5);
        bool matches = Ug11P2ReadSupport.IsFinite(totalArea) && totalArea > 0.0 && Math.Abs(totalArea - expected) <= tolerance;
        evidence.Add("status", matches ? "VERIFIED" : "MISMATCH");
        evidence.Add("expected_open_or_closed_profile_surface_area_mm2", expected);
        evidence.Add("actual_native_sheet_face_area_mm2", totalArea);
        evidence.Add("difference_mm2", totalArea - expected);
        evidence.Add("tolerance_mm2", tolerance);
        evidence.Add("active_profile_curve_length_sum_mm", totalCurveLength);
        evidence.Add("extrusion_span_mm", spanMm);
        evidence.Add("sheet_bodies", bodyAreas);
        evidence.Add("area_oracle", "sum(active Section curve lengths) * finite extrusion span; native face area independently measured");
        return matches;
    }

    internal static bool BodyEffectMatches(
        M3ExtrudeRequest request,
        List<Ug11BodyMeasure> bodiesBefore,
        string targetBodyId,
        string targetBodyTag,
        List<Ug11BodyMeasure> affected,
        List<string> affectedBodyIds,
        List<Ug11BodyMeasure> bodiesAfter,
        Dictionary<string, string> fingerprintsBefore,
        Dictionary<string, string> fingerprintsAfter,
        Dictionary<string, string> sessionSigsBefore,
        Dictionary<string, string> sessionSigsAfter,
        double? expectedSheetAreaMm2,
        double? actualSheetAreaMm2,
        Dictionary<string, object> sheetAreaEvidence,
        out bool nonTargetsMatched,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        nonTargetsMatched = false;
        bool matches = request != null && affected != null && affected.Count > 0 &&
            bodiesAfter != null && bodiesBefore != null;
        Ug11BodyMeasure beforeTarget = null;
        if (matches && request.Mode != "create")
            beforeTarget = FindBodyMeasure(bodiesBefore, targetBodyId);

        HashSet<string> beforeTags = new HashSet<string>(StringComparer.Ordinal);
        if (bodiesBefore != null)
            foreach (Ug11BodyMeasure body in bodiesBefore) beforeTags.Add(body.TagText);

        bool identitiesMatch = matches;
        foreach (Ug11BodyMeasure body in affected ?? new List<Ug11BodyMeasure>())
        {
            bool existedBefore = beforeTags.Contains(body.TagText);
            if (request != null && request.Mode == "create" && existedBefore) identitiesMatch = false;
            if (request != null && request.Mode != "create" &&
                (!body.IsSolid || !body.VolumeMm3.HasValue || body.VolumeMm3.Value <= 0.0)) identitiesMatch = false;
            if (request != null && request.Mode == "create" && request.ProfileOutput == "solid" &&
                (!body.IsSolid || !body.VolumeMm3.HasValue || body.VolumeMm3.Value <= 0.0)) identitiesMatch = false;
            if (request != null && request.Mode == "create" && request.ProfileOutput == "sheet" && body.IsSolid)
                identitiesMatch = false;
            if (body.BboxMm == null || body.BboxMm.Length != 6) identitiesMatch = false;
        }

        int expectedAfterCount = request == null || bodiesBefore == null || affected == null ? -1
            : request.Mode == "create"
                ? bodiesBefore.Count + affected.Count
                : bodiesBefore.Count - 1 + affected.Count;
        bool countMatches = bodiesAfter != null && bodiesAfter.Count == expectedAfterCount;

        double? beforeVolume = request == null || request.Mode == "create"
            ? (double?)0.0
            : (beforeTarget == null ? null : beforeTarget.VolumeMm3);
        double? afterVolume = AggregateBodyVolume(affected);
        bool volumeChangedCorrectly = false;
        if (request != null && request.Mode == "create")
        {
            volumeChangedCorrectly = request.ProfileOutput == "sheet"
                ? affected != null && affected.Count > 0 && affected.TrueForAll(delegate(Ug11BodyMeasure b) { return !b.IsSolid; })
                : afterVolume.HasValue && afterVolume.Value > 0.0;
        }
        else if (request != null && beforeVolume.HasValue && afterVolume.HasValue)
        {
            if (request.Mode == "unite")
                volumeChangedCorrectly = afterVolume.Value > beforeVolume.Value + ValueTolerance(afterVolume.Value, beforeVolume.Value);
            else
                volumeChangedCorrectly = afterVolume.Value > 0.0 &&
                    afterVolume.Value < beforeVolume.Value - ValueTolerance(afterVolume.Value, beforeVolume.Value);
        }

        Dictionary<string, object> nonTargetEvidence;
        nonTargetsMatched = NonTargetBodiesMatch(
            fingerprintsBefore, fingerprintsAfter, sessionSigsBefore, sessionSigsAfter,
            targetBodyTag, affected, out nonTargetEvidence);

        matches = matches && identitiesMatch && countMatches && volumeChangedCorrectly && nonTargetsMatched;
        bool sheetAreaSkipped = sheetAreaEvidence != null &&
            String.Equals(Convert.ToString(sheetAreaEvidence["status"], CultureInfo.InvariantCulture),
                "SKIPPED_DRAFT_OR_OFFSET", StringComparison.Ordinal);
        if (request != null && request.ProfileOutput == "sheet" &&
            !HasActiveDraft(request) && !HasActiveOffset(request) && !sheetAreaSkipped)
        {
            matches = matches && expectedSheetAreaMm2.HasValue && expectedSheetAreaMm2.Value > 0.0 &&
                actualSheetAreaMm2.HasValue && actualSheetAreaMm2.Value > 0.0 && sheetAreaEvidence != null &&
                String.Equals(Convert.ToString(sheetAreaEvidence["status"], CultureInfo.InvariantCulture),
                    "VERIFIED", StringComparison.Ordinal);
        }

        evidence.Add("status", matches ? "VERIFIED" : "MISMATCH");
        evidence.Add("mode", request == null ? null : request.Mode);
        evidence.Add("profile_output", request == null ? null : request.ProfileOutput);
        evidence.Add("target_body_id_before", targetBodyId);
        evidence.Add("affected_body_ids_after", Ug11P2ReadSupport.ObjectStrings(affectedBodyIds ?? new List<string>()));
        evidence.Add("target_volume_before_mm3", beforeVolume.HasValue ? (object)beforeVolume.Value : null);
        evidence.Add("affected_volume_after_mm3", afterVolume.HasValue ? (object)afterVolume.Value : null);
        evidence.Add("volume_delta_mm3", beforeVolume.HasValue && afterVolume.HasValue
            ? (object)(afterVolume.Value - beforeVolume.Value) : null);
        evidence.Add("body_count_before", bodiesBefore == null ? 0 : bodiesBefore.Count);
        evidence.Add("body_count_after", bodiesAfter == null ? 0 : bodiesAfter.Count);
        evidence.Add("body_count_expected_after", expectedAfterCount);
        evidence.Add("body_count_matches_mode", countMatches);
        evidence.Add("output_body_identity_matches_feature", identitiesMatch);
        evidence.Add("volume_changed_in_requested_direction", volumeChangedCorrectly);
        evidence.Add("volume_measurement_accuracy", request == null ? null :
            request.Mode == "create" && request.ProfileOutput == "sheet"
                ? (object)"native_area_measurement"
                : F12MassPropertyAccuracy);
        evidence.Add("non_target_body_geometry", nonTargetEvidence);
        evidence.Add("sheet_surface_area", sheetAreaEvidence);
        evidence.Add("affected_bodies", BodyMeasureRecords(affected, null));
        return matches;
    }

    private sealed class ExtrudeBuilderReadback
    {
        internal bool BuilderAvailable;
        internal Dictionary<string, object> SectionEvidence;
        internal string ActualBodyType;
        internal string ActualBooleanType;
        internal List<string> TargetBodyIds;
        internal List<string> TargetBodyTags;
        internal bool TargetsContainNull;
        internal string StartTrimType;
        internal string EndTrimType;
        internal string StartExpressionName;
        internal string EndExpressionName;
        internal double StartValue;
        internal double EndValue;
        internal string ActualDraftOption;
        internal string ActualOffsetOption;
        internal bool DormantParametersZero;
        internal string DraftAngleRhs;
        internal string FrontDraftAngleRhs;
        internal string BackDraftAngleRhs;
        internal double DraftAngleValue;
        internal double FrontDraftAngleValue;
        internal double BackDraftAngleValue;
        internal string OffsetStartRhs;
        internal string OffsetEndRhs;
        internal double OffsetStartValue;
        internal double OffsetEndValue;
        internal double[] ActualDirection;
    }

    internal static bool ExtrudeDefinitionMatches(
        Part part,
        Feature extrudeFeature,
        Sketch sketch,
        M3ExtrudeRequest request,
        Body expectedTargetBody,
        string expectedTargetBodyId,
        Dictionary<string, object> expectedProfileAnalysis,
        string cleanupErrorCode,
        out Dictionary<string, object> evidence,
        out List<object> expectedNewExpressionRecords,
        out HashSet<string> expectedNewExpressionNames)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        expectedNewExpressionRecords = new List<object>();
        expectedNewExpressionNames = new HashSet<string>(StringComparer.Ordinal);
        if (part == null || extrudeFeature == null || sketch == null || request == null || expectedProfileAnalysis == null)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "retained Extrude request, feature, sketch, or profile analysis is unavailable");
            return false;
        }

        // Read committed feature parents and persistent expressions BEFORE opening
        // ExtrudeBuilder so builder-local temporary/dormant expressions cannot pollute membership.
        Feature[] parents = extrudeFeature.GetParents();
        if (parents == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Extrude parent feature list returned null");
        List<object> parentIds = new List<object>(parents.Length);
        bool sketchParent = false;
        foreach (Feature parent in parents)
        {
            if (parent == null)
                throw new M2ModelException("MODEL_READ_FAILED", "Extrude parent feature list contains null");
            string parentId = Ug11P2ReadSupport.RequiredJournalId(parent, "Extrude parent feature");
            parentIds.Add(parentId);
            if (sketch.Feature != null && parent.Tag.Equals(sketch.Feature.Tag))
                sketchParent = true;
        }

        Expression[] nativeFeatureExpressions = extrudeFeature.GetExpressions();
        if (nativeFeatureExpressions == null)
            throw new M2ModelException("MODEL_READ_FAILED", "Extrude.GetExpressions returned null");
        Dictionary<string, Expression> nativeByName = new Dictionary<string, Expression>(StringComparer.Ordinal);
        bool featureExpressionListClean = true;
        foreach (Expression expr in nativeFeatureExpressions)
        {
            if (expr == null || String.IsNullOrEmpty(expr.Name))
            {
                featureExpressionListClean = false;
                continue;
            }
            string normalizedName = expr.Name.Normalize(NormalizationForm.FormC);
            if (nativeByName.ContainsKey(normalizedName)) featureExpressionListClean = false;
            else nativeByName.Add(normalizedName, expr);
        }

        ExtrudeBuilderReadback rb = Ug11P2ReadSupport.ReadWithUndoMark(part, cleanupErrorCode, delegate
        {
            ExtrudeBuilderReadback data = new ExtrudeBuilderReadback();
            data.TargetBodyIds = new List<string>();
            data.TargetBodyTags = new List<string>();
            ExtrudeBuilder builder = null;
            try
            {
                builder = part.Features.CreateExtrudeBuilder(extrudeFeature);
                if (builder == null || builder.Section == null || builder.Direction == null ||
                    builder.Limits == null || builder.FeatureOptions == null || builder.BooleanOperation == null)
                {
                    data.BuilderAvailable = false;
                    return data;
                }
                data.BuilderAvailable = true;
                data.SectionEvidence = HasCurveIds(request)
                    ? V2SketchProfileAnalyzer.AnalyzeF12SectionDomain(part, sketch, builder.Section, request.CurveIds)
                    : V2SketchProfileAnalyzer.AnalyzeF12SectionDomain(part, sketch, builder.Section);

                Vector3d dirVec = builder.Direction.Vector;
                data.ActualDirection = new double[] { dirVec.X, dirVec.Y, dirVec.Z };

                Extend start = builder.Limits.StartExtend;
                Extend end = builder.Limits.EndExtend;
                data.StartTrimType = start == null ? null : start.TrimType.ToString();
                data.EndTrimType = end == null ? null : end.TrimType.ToString();
                Expression startExpr = start != null && start.TrimType == Extend.ExtendType.Value ? start.Value : null;
                Expression endExpr = end != null && end.TrimType == Extend.ExtendType.Value ? end.Value : null;
                data.StartExpressionName = startExpr == null || String.IsNullOrEmpty(startExpr.Name)
                    ? null : startExpr.Name.Normalize(NormalizationForm.FormC);
                data.EndExpressionName = endExpr == null || String.IsNullOrEmpty(endExpr.Name)
                    ? null : endExpr.Name.Normalize(NormalizationForm.FormC);
                data.StartValue = startExpr == null ? Double.NaN : startExpr.Value;
                data.EndValue = endExpr == null ? Double.NaN : endExpr.Value;

                MultiDraft draft = builder.Draft;
                FeatureOffset offset = builder.Offset;
                data.ActualDraftOption = draft == null ? null : draft.DraftOption.ToString();
                data.ActualOffsetOption = offset == null ? null : offset.Option.ToString();
                data.DraftAngleRhs = draft == null || draft.DraftAngle == null ? null : draft.DraftAngle.RightHandSide;
                data.FrontDraftAngleRhs = draft == null || draft.FrontDraftAngle == null ? null : draft.FrontDraftAngle.RightHandSide;
                data.BackDraftAngleRhs = draft == null || draft.BackDraftAngle == null ? null : draft.BackDraftAngle.RightHandSide;
                data.DraftAngleValue = ReadExpressionValueSafe(draft == null ? null : draft.DraftAngle);
                data.FrontDraftAngleValue = ReadExpressionValueSafe(draft == null ? null : draft.FrontDraftAngle);
                data.BackDraftAngleValue = ReadExpressionValueSafe(draft == null ? null : draft.BackDraftAngle);
                data.OffsetStartRhs = offset == null || offset.StartOffset == null ? null : offset.StartOffset.RightHandSide;
                data.OffsetEndRhs = offset == null || offset.EndOffset == null ? null : offset.EndOffset.RightHandSide;
                data.OffsetStartValue = ReadExpressionValueSafe(offset == null ? null : offset.StartOffset);
                data.OffsetEndValue = ReadExpressionValueSafe(offset == null ? null : offset.EndOffset);
                data.DormantParametersZero = draft != null && offset != null &&
                    ParameterNumericZero(draft.DraftAngle) &&
                    ParameterNumericZero(draft.FrontDraftAngle) &&
                    ParameterNumericZero(draft.BackDraftAngle) &&
                    ParameterExpressionMatches(offset.StartOffset, 0.0, "mm") &&
                    ParameterExpressionMatches(offset.EndOffset, 0.0, "mm");

                data.ActualBodyType = builder.FeatureOptions.BodyType.ToString();
                data.ActualBooleanType = builder.BooleanOperation.Type.ToString();
                Body[] targetBodies = builder.BooleanOperation.GetTargetBodies();
                if (targetBodies != null)
                {
                    foreach (Body target in targetBodies)
                    {
                        if (target == null)
                        {
                            data.TargetsContainNull = true;
                            continue;
                        }
                        data.TargetBodyIds.Add(Ug11P2ReadSupport.RequiredJournalId(target, "Extrude target body"));
                        data.TargetBodyTags.Add(target.Tag.ToString());
                    }
                }
                return data;
            }
            catch (V2SketchProfileAnalyzer.SectionCleanupException ex)
            {
                throw AnalysisStateUnknown("NX Extrude Section verification could not prove temporary Section cleanup restored the Work Part", ex);
            }
            finally
            {
                if (builder != null)
                {
                    try { builder.Destroy(); }
                    catch (Exception ex)
                    {
                        throw AnalysisStateUnknown("NX Extrude readback builder cleanup could not be verified", ex);
                    }
                }
            }
        });

        if (!rb.BuilderAvailable || rb.TargetsContainNull)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", rb.TargetsContainNull ? "NX returned a null boolean target" : "Extrude builder readback was incomplete");
            return false;
        }

        string expectedInputFingerprint = TryGetProfileFingerprint(expectedProfileAnalysis, "input_geometry_domain_fingerprint");
        string expectedOutputFingerprint = TryGetProfileFingerprint(expectedProfileAnalysis, "section_output_domain_fingerprint");
        string actualInputFingerprint = TryGetProfileFingerprint(rb.SectionEvidence, "input_geometry_domain_fingerprint");
        string actualOutputFingerprint = TryGetProfileFingerprint(rb.SectionEvidence, "section_output_domain_fingerprint");
        bool sectionTopologyMatches = SectionTopologyMatches(expectedProfileAnalysis, rb.SectionEvidence);
        bool outputFingerprintMatches = !String.IsNullOrEmpty(expectedOutputFingerprint) &&
            !String.IsNullOrEmpty(actualOutputFingerprint) &&
            String.Equals(expectedOutputFingerprint, actualOutputFingerprint, StringComparison.Ordinal);
        // Committed Extrude Section copies in NX 11 may reparameterize trimmed arcs by 1-2 ULPs (~1e-15 mm),
        // while AnalyzeF12SectionDomain already verifies 1-to-1 geometry match against the identical input domain
        // within 1e-6 mm. Follow SketchRevolveAdapter's F13PreparedProfileSectionMatches policy.
        bool sectionMatches = IsWholeSketchSectionVerified(expectedProfileAnalysis) &&
            IsWholeSketchSectionVerified(rb.SectionEvidence) &&
            !String.IsNullOrEmpty(expectedInputFingerprint) &&
            String.Equals(expectedInputFingerprint, actualInputFingerprint, StringComparison.Ordinal) &&
            !String.IsNullOrEmpty(actualOutputFingerprint) &&
            sectionTopologyMatches;

        Matrix3x3 axes = sketch.Orientation.Element;
        double sign = String.Equals(request.Direction, "positive", StringComparison.Ordinal) ? 1.0 : -1.0;
        double[] expectedDirection = new double[] { axes.Zx * sign, axes.Zy * sign, axes.Zz * sign };
        Ug11P2ReadSupport.Normalize3(expectedDirection);
        double[] actualDirection = (double[])rb.ActualDirection.Clone();
        Ug11P2ReadSupport.Normalize3(actualDirection);
        bool directionMatches = Ug11P2ReadSupport.VectorNearArray(actualDirection, expectedDirection, Ug11P2ReadSupport.VectorTolerance);

        bool isFinite = String.Equals(request.Extent, "finite", StringComparison.Ordinal);
        bool startTrimMatches = String.Equals(rb.StartTrimType, "Value", StringComparison.Ordinal);
        bool endTrimMatches = isFinite
            ? String.Equals(rb.EndTrimType, "Value", StringComparison.Ordinal)
            : String.Equals(rb.EndTrimType, "ThroughAll", StringComparison.Ordinal);

        if (!String.IsNullOrEmpty(rb.StartExpressionName))
            expectedNewExpressionNames.Add(rb.StartExpressionName);
        if (isFinite && !String.IsNullOrEmpty(rb.EndExpressionName))
            expectedNewExpressionNames.Add(rb.EndExpressionName);

        Expression persistentStartExpr = null;
        Expression persistentEndExpr = null;
        if (!String.IsNullOrEmpty(rb.StartExpressionName))
            nativeByName.TryGetValue(rb.StartExpressionName, out persistentStartExpr);
        if (isFinite && !String.IsNullOrEmpty(rb.EndExpressionName))
            nativeByName.TryGetValue(rb.EndExpressionName, out persistentEndExpr);

        bool startMatches = startTrimMatches &&
            ParameterExpressionMatches(persistentStartExpr, request.StartOffsetMm, "mm") &&
            NearlyEqual(rb.StartValue, request.StartOffsetMm);
        bool extentMatches = endTrimMatches && (!isFinite ||
            (ParameterExpressionMatches(persistentEndExpr, request.EndOffsetMm, "mm") &&
             NearlyEqual(rb.EndValue, request.EndOffsetMm)));

        bool hasRequiredLimitExprs = !String.IsNullOrEmpty(rb.StartExpressionName) &&
            nativeByName.ContainsKey(rb.StartExpressionName) &&
            (!isFinite || (!String.IsNullOrEmpty(rb.EndExpressionName) && nativeByName.ContainsKey(rb.EndExpressionName)));

        bool expectDraft = HasActiveDraft(request);
        bool expectOffset = HasActiveOffset(request);

        bool draftOptionMatchesNoDraft = String.Equals(rb.ActualDraftOption, "NoDraft", StringComparison.Ordinal);
        bool draftMatches;
        if (!expectDraft)
        {
            draftMatches = draftOptionMatchesNoDraft;
        }
        else
        {
            double expectedDraft = request.DraftAngleDeg.Value;
            draftMatches = !String.IsNullOrEmpty(rb.ActualDraftOption) &&
                !draftOptionMatchesNoDraft &&
                (NumericParameterMatches(rb.DraftAngleValue, rb.DraftAngleRhs, expectedDraft, 1e-6) ||
                 NumericParameterMatches(rb.FrontDraftAngleValue, rb.FrontDraftAngleRhs, expectedDraft, 1e-6));
        }

        bool offsetOptionMatchesNoOffset = String.Equals(rb.ActualOffsetOption, "NoOffset", StringComparison.Ordinal);
        bool offsetMatches;
        if (!expectOffset)
        {
            offsetMatches = offsetOptionMatchesNoOffset;
        }
        else
        {
            double expectedOffsetStart = request.OffsetStartMm.HasValue ? request.OffsetStartMm.Value : 0.0;
            double expectedOffsetEnd = request.OffsetEndMm.HasValue ? request.OffsetEndMm.Value : 0.0;
            offsetMatches = !String.IsNullOrEmpty(rb.ActualOffsetOption) &&
                !offsetOptionMatchesNoOffset &&
                NumericParameterMatches(rb.OffsetStartValue, rb.OffsetStartRhs, expectedOffsetStart, 1e-6) &&
                NumericParameterMatches(rb.OffsetEndValue, rb.OffsetEndRhs, expectedOffsetEnd, 1e-6);
        }

        expectedNewExpressionNames.Clear();
        foreach (string name in nativeByName.Keys)
            expectedNewExpressionNames.Add(name);

        bool expressionMembershipMatches = featureExpressionListClean && hasRequiredLimitExprs;

        if (expressionMembershipMatches)
        {
            List<string> orderedNames = SortedStrings(expectedNewExpressionNames);
            foreach (string name in orderedNames)
                expectedNewExpressionRecords.Add(BuildNumberExpressionRecord(nativeByName[name]));
        }

        string expectedBodyType = String.Equals(request.ProfileOutput, "sheet", StringComparison.Ordinal) ? "Sheet" : "Solid";
        bool bodyTypeMatches = String.Equals(expectedBodyType, rb.ActualBodyType, StringComparison.Ordinal);

        string expectedBoolean = request.Mode == "create" ? "Create" : (request.Mode == "unite" ? "Unite" : "Subtract");
        bool booleanMatches = String.Equals(expectedBoolean, rb.ActualBooleanType, StringComparison.Ordinal);

        bool targetsMatch;
        if (request.Mode == "create")
        {
            targetsMatch = rb.TargetBodyIds.Count == 0;
        }
        else
        {
            targetsMatch = expectedTargetBody != null && !String.IsNullOrEmpty(expectedTargetBodyId) &&
                rb.TargetBodyIds.Count == 1 && rb.TargetBodyTags.Count == 1 &&
                String.Equals(rb.TargetBodyTags[0], expectedTargetBody.Tag.ToString(), StringComparison.Ordinal) &&
                String.Equals(rb.TargetBodyIds[0], expectedTargetBodyId, StringComparison.Ordinal);
        }

        bool matched = sectionMatches && bodyTypeMatches && directionMatches && startMatches && extentMatches &&
            expressionMembershipMatches && draftMatches && offsetMatches &&
            booleanMatches && targetsMatch && sketchParent;

        evidence.Add("status", matched ? "VERIFIED" : "MISMATCH");
        evidence.Add("feature_id", Ug11P2ReadSupport.RequiredJournalId(extrudeFeature, "Extrude feature"));
        evidence.Add("section_domain", rb.SectionEvidence);
        evidence.Add("section_domain_matches_prepare", sectionMatches);
        evidence.Add("expected_input_domain_fingerprint", expectedInputFingerprint);
        evidence.Add("actual_input_domain_fingerprint", actualInputFingerprint);
        evidence.Add("expected_output_domain_fingerprint", expectedOutputFingerprint);
        evidence.Add("actual_output_domain_fingerprint", actualOutputFingerprint);
        evidence.Add("section_topology_matches_prepare", sectionTopologyMatches);
        evidence.Add("output_domain_fingerprint_matches_prepare_diagnostic_only", outputFingerprintMatches);
        evidence.Add("profile_output", request.ProfileOutput);
        evidence.Add("expected_body_type", expectedBodyType);
        evidence.Add("actual_body_type", rb.ActualBodyType);
        evidence.Add("body_type_matches", bodyTypeMatches);
        evidence.Add("expected_direction", Ug11P2ReadSupport.NumberList(expectedDirection));
        evidence.Add("actual_direction", Ug11P2ReadSupport.NumberList(actualDirection));
        evidence.Add("direction_matches", directionMatches);
        evidence.Add("start_trim_type", rb.StartTrimType);
        evidence.Add("start_value_mm", Ug11P2ReadSupport.IsFinite(rb.StartValue) ? (object)Ug11P2ReadSupport.CleanZero(rb.StartValue) : null);
        evidence.Add("start_matches", startMatches);
        evidence.Add("extent", request.Extent);
        evidence.Add("end_trim_type", rb.EndTrimType);
        evidence.Add("expected_start_offset_mm", Ug11P2ReadSupport.CleanZero(request.StartOffsetMm));
        evidence.Add("expected_end_offset_mm", isFinite ? (object)Ug11P2ReadSupport.CleanZero(request.EndOffsetMm) : null);
        evidence.Add("actual_end_offset_mm", isFinite && Ug11P2ReadSupport.IsFinite(rb.EndValue) ? (object)Ug11P2ReadSupport.CleanZero(rb.EndValue) : null);
        evidence.Add("span_mm", isFinite ? (object)Ug11P2ReadSupport.CleanZero(request.EndOffsetMm - request.StartOffsetMm) : null);
        evidence.Add("extent_matches", extentMatches);
        evidence.Add("expected_active_expression_names", Ug11P2ReadSupport.ObjectStrings(SortedStrings(expectedNewExpressionNames)));
        evidence.Add("native_feature_expression_names", Ug11P2ReadSupport.ObjectStrings(SortedStrings(nativeByName.Keys)));
        evidence.Add("native_feature_expression_membership_matches_request", expressionMembershipMatches);
        evidence.Add("draft_option", rb.ActualDraftOption);
        evidence.Add("draft_option_matches_no_draft", draftOptionMatchesNoDraft);
        evidence.Add("expected_draft_angle_deg", expectDraft ? (object)Ug11P2ReadSupport.CleanZero(request.DraftAngleDeg.Value) : null);
        evidence.Add("draft_matches", draftMatches);
        evidence.Add("offset_option", rb.ActualOffsetOption);
        evidence.Add("offset_option_matches_no_offset", offsetOptionMatchesNoOffset);
        evidence.Add("expected_offset_start_mm", expectOffset ? (object)Ug11P2ReadSupport.CleanZero(request.OffsetStartMm.HasValue ? request.OffsetStartMm.Value : 0.0) : null);
        evidence.Add("expected_offset_end_mm", expectOffset ? (object)Ug11P2ReadSupport.CleanZero(request.OffsetEndMm.HasValue ? request.OffsetEndMm.Value : 0.0) : null);
        evidence.Add("offset_matches", offsetMatches);
        if (HasCurveIds(request))
            evidence.Add("curve_ids", Ug11P2ReadSupport.ObjectStrings(new List<string>(request.CurveIds)));
        evidence.Add("dormant_draft_and_offset_parameters_are_zero_after_reconstruction", rb.DormantParametersZero);
        evidence.Add("dormant_parameter_readback_is_diagnostic_not_feature_membership", true);
        evidence.Add("draft_angle_rhs", rb.DraftAngleRhs);
        evidence.Add("front_draft_angle_rhs", rb.FrontDraftAngleRhs);
        evidence.Add("back_draft_angle_rhs", rb.BackDraftAngleRhs);
        evidence.Add("offset_start_rhs", rb.OffsetStartRhs);
        evidence.Add("offset_end_rhs", rb.OffsetEndRhs);
        evidence.Add("expected_boolean_type", expectedBoolean);
        evidence.Add("actual_boolean_type", rb.ActualBooleanType);
        evidence.Add("boolean_matches", booleanMatches);
        evidence.Add("target_body_ids", Ug11P2ReadSupport.ObjectStrings(rb.TargetBodyIds));
        evidence.Add("expected_target_body_id", expectedTargetBodyId);
        evidence.Add("targets_match", targetsMatch);
        evidence.Add("source_sketch_feature_id", sketch.Feature == null ? null : Ug11P2ReadSupport.RequiredJournalId(sketch.Feature, "source sketch feature"));
        evidence.Add("parent_feature_ids", parentIds);
        evidence.Add("source_sketch_parent", sketchParent);
        return matched;
    }

    internal static bool VerifyProfileAnalysisReadback(Part work, Sketch sketch,
        Dictionary<string, object> expected, out Dictionary<string, object> actual,
        out Dictionary<string, object> cleanupEvidence)
    {
        return VerifyProfileAnalysisReadback(work, sketch, null, expected, out actual, out cleanupEvidence);
    }

    internal static bool VerifyProfileAnalysisReadback(Part work, Sketch sketch, string[] curveIds,
        Dictionary<string, object> expected, out Dictionary<string, object> actual,
        out Dictionary<string, object> cleanupEvidence)
    {
        actual = null;
        cleanupEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (work == null || sketch == null || expected == null)
        {
            cleanupEvidence.Add("status", "MISMATCH");
            cleanupEvidence.Add("reason", "F12 profile verification input is unavailable");
            return false;
        }
        UFSession uf = UFSession.GetUFSession();
        bool modifiedBefore;
        string curvesBefore;
        try
        {
            modifiedBefore = uf.Part.IsModified(work.Tag);
            curvesBefore = Ug11P2ReadSupport.CapturePartCurvesSignature(work, null);
        }
        catch (Exception ex)
        {
            throw AnalysisStateUnknown("F12 could not establish model state before temporary Section analysis", ex);
        }
        try
        {
            actual = curveIds != null && curveIds.Length > 0
                ? V2SketchProfileAnalyzer.AnalyzeF12WholeSketchSection(work, sketch, curveIds)
                : V2SketchProfileAnalyzer.AnalyzeF12WholeSketchSection(work, sketch);
        }
        catch (V2SketchProfileAnalyzer.SectionCleanupException ex)
        {
            cleanupEvidence.Add("status", "UNKNOWN");
            cleanupEvidence.Add("exception", ex.GetType().Name);
            throw AnalysisStateUnknown("F12 temporary Section cleanup could not prove the source Work Part was restored", ex);
        }
        catch (Exception ex)
        {
            cleanupEvidence.Add("analysis_exception", ex.GetType().Name);
        }
        bool modifiedAfter;
        string curvesAfter;
        try
        {
            modifiedAfter = uf.Part.IsModified(work.Tag);
            curvesAfter = Ug11P2ReadSupport.CapturePartCurvesSignature(work, null);
        }
        catch (Exception ex)
        {
            cleanupEvidence.Add("status", "UNKNOWN");
            cleanupEvidence.Add("post_analysis_read_exception", ex.GetType().Name);
            throw AnalysisStateUnknown("F12 could not verify model state after temporary Section analysis", ex);
        }
        bool stateRestored = modifiedBefore == modifiedAfter &&
            String.Equals(curvesBefore, curvesAfter, StringComparison.Ordinal);
        cleanupEvidence.Add("part_modified_before", modifiedBefore);
        cleanupEvidence.Add("part_modified_after", modifiedAfter);
        cleanupEvidence.Add("part_curves_restored", String.Equals(curvesBefore, curvesAfter, StringComparison.Ordinal));
        cleanupEvidence.Add("temporary_section_state_restored", stateRestored);
        if (!stateRestored)
            throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                "F12 temporary Section analysis changed Work Part dirty state or curves; writes remain frozen");

        bool domainMatches = actual != null && IsWholeSketchSectionVerified(actual) &&
            IsWholeSketchSectionVerified(expected) &&
            !String.IsNullOrEmpty(GetProfileFingerprint(expected, "input_geometry_domain_fingerprint")) &&
            String.Equals(
                GetProfileFingerprint(expected, "input_geometry_domain_fingerprint"),
                GetProfileFingerprint(actual, "input_geometry_domain_fingerprint"),
                StringComparison.Ordinal) &&
            !String.IsNullOrEmpty(GetProfileFingerprint(actual, "section_output_domain_fingerprint")) &&
            SectionTopologyMatches(expected, actual);
        cleanupEvidence.Add("status", domainMatches ? "VERIFIED" : "MISMATCH");
        cleanupEvidence.Add("output_domain_fingerprint_matches_prepare_diagnostic_only",
            String.Equals(
                GetProfileFingerprint(expected, "section_output_domain_fingerprint"),
                GetProfileFingerprint(actual, "section_output_domain_fingerprint"),
                StringComparison.Ordinal));
        cleanupEvidence.Add("analysis", actual);
        return domainMatches;
    }

    internal static bool SectionTopologyMatches(Dictionary<string, object> expected, Dictionary<string, object> actual)
    {
        if (expected == null || actual == null) return false;
        string[] fields = new string[]
        {
            "open_component_count", "valid_closed_component_count",
            "section_loop_count", "section_output_count",
            "outer_loop_count", "inner_loop_count"
        };
        foreach (string field in fields)
        {
            object left, right;
            if (!expected.TryGetValue(field, out left) || !actual.TryGetValue(field, out right) ||
                !String.Equals(M2Json.CanonicalText(left), M2Json.CanonicalText(right), StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    internal static bool PreExistingModelStatePreserved(
        M3ExtrudeRequest request,
        string sourceSketchId,
        string sourceSketchFeatureId,
        string newFeatureId,
        string targetBodyId,
        List<string> affectedBodyIds,
        bool sourceSketchIsM4CutOnSupportBody,
        List<object> expressionsBefore,
        List<object> expressionsAfter,
        List<object> expectedNewExpressions,
        HashSet<string> expectedNewExpressionNames,
        List<object> featuresBefore,
        List<object> featuresAfter,
        List<object> sketchesBefore,
        List<object> sketchesAfter,
        string curvesSignatureBefore,
        string curvesSignatureAfter,
        out Dictionary<string, object> evidence)
    {
        if (request == null)
        {
            evidence = new Dictionary<string, object>(StringComparer.Ordinal);
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "pre-commit or post-commit preservation snapshots are unavailable");
            return false;
        }
        return PreExistingModelStatePreservedForMode(
            request.Mode, "Extrude", sourceSketchId, sourceSketchFeatureId, newFeatureId,
            targetBodyId, affectedBodyIds, sourceSketchIsM4CutOnSupportBody,
            expressionsBefore, expressionsAfter, expectedNewExpressions, expectedNewExpressionNames,
            featuresBefore, featuresAfter, sketchesBefore, sketchesAfter,
            curvesSignatureBefore, curvesSignatureAfter, out evidence);
    }

    internal static bool PreExistingModelStatePreservedForMode(
        string requestMode,
        string featureLabel,
        string sourceSketchId,
        string sourceSketchFeatureId,
        string newFeatureId,
        string targetBodyId,
        List<string> affectedBodyIds,
        bool sourceSketchIsM4CutOnSupportBody,
        List<object> expressionsBefore,
        List<object> expressionsAfter,
        List<object> expectedNewExpressions,
        HashSet<string> expectedNewExpressionNames,
        List<object> featuresBefore,
        List<object> featuresAfter,
        List<object> sketchesBefore,
        List<object> sketchesAfter,
        string curvesSignatureBefore,
        string curvesSignatureAfter,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (String.IsNullOrEmpty(requestMode) || String.IsNullOrEmpty(newFeatureId) || String.IsNullOrEmpty(sourceSketchFeatureId) ||
            expressionsBefore == null || expressionsAfter == null || featuresBefore == null || featuresAfter == null ||
            sketchesBefore == null || sketchesAfter == null)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "pre-commit or post-commit preservation snapshots are unavailable");
            return false;
        }

        bool expressionsPreserved;
        List<object> newExpressions;
        Dictionary<string, object> expressionEvidence = PreserveExpressionRecords(
            expressionsBefore, expressionsAfter, expectedNewExpressions, out expressionsPreserved, out newExpressions);

        bool featuresPreserved;
        Dictionary<string, object> featureEvidence = PreserveFeatureRecords(
            featuresBefore, featuresAfter, requestMode, sourceSketchFeatureId, newFeatureId,
            targetBodyId, affectedBodyIds, featureLabel, out featuresPreserved);

        bool parentsAndExpressionsValid;
        Dictionary<string, object> dependencyEvidence = VerifyParentWhitelistAndExpressions(
            featuresBefore, featuresAfter, requestMode, sourceSketchFeatureId, newFeatureId,
            targetBodyId, expectedNewExpressionNames, out parentsAndExpressionsValid);

        bool curvesPreserved = String.Equals(curvesSignatureBefore, curvesSignatureAfter, StringComparison.Ordinal);

        bool sketchesPreserved;
        Dictionary<string, object> sketchEvidence = PreserveSketchRecords(
            sketchesBefore, sketchesAfter, requestMode, sourceSketchId, newFeatureId, targetBodyId,
            sourceSketchIsM4CutOnSupportBody, out sketchesPreserved);

        bool ok = expressionsPreserved && featuresPreserved && parentsAndExpressionsValid &&
            curvesPreserved && sketchesPreserved;
        evidence.Add("status", ok ? "VERIFIED" : "MISMATCH");
        evidence.Add("existing_expressions_preserved", expressionEvidence);
        evidence.Add("existing_features_preserved", featureEvidence);
        evidence.Add("parent_whitelist_and_expressions", dependencyEvidence);
        evidence.Add("existing_sketches_preserved", sketchEvidence);
        evidence.Add("existing_part_curves_preserved", curvesPreserved);
        evidence.Add("new_feature_id", newFeatureId);
        evidence.Add("new_expressions", newExpressions);
        return ok;
    }

    internal static bool SketchDetailPreserved(
        Dictionary<string, object> before, Dictionary<string, object> after,
        bool allowTargetBodyDomainRefresh, bool allowFaceTagRefresh, string expectedAddedCutFeatureId)
    {
        if (before == null || after == null) return false;
        string[] coreKeys = new string[]
        {
            "journal_id", "feature_journal_id", "status", "degrees_of_freedom",
            "units", "origin", "normal", "x_axis", "y_axis",
            "parent_feature_ids", "support_frame"
        };
        foreach (string key in coreKeys)
        {
            object a, b;
            bool hasA = before.TryGetValue(key, out a);
            bool hasB = after.TryGetValue(key, out b);
            if (hasA != hasB) return false;
            if (hasA && !String.Equals(M2Json.CanonicalText(a), M2Json.CanonicalText(b), StringComparison.Ordinal))
                return false;
        }

        if (!SketchGeometryAndConstraintsPreserved(before, after))
            return false;

        object supAObj, supBObj;
        bool hasSupA = before.TryGetValue("support_association", out supAObj);
        bool hasSupB = after.TryGetValue("support_association", out supBObj);
        if (hasSupA != hasSupB) return false;
        if (!hasSupA) return true;

        supAObj = Ug11InventoryRevision.StripTransientPlaneJournalId(supAObj);
        supBObj = Ug11InventoryRevision.StripTransientPlaneJournalId(supBObj);
        if (!allowTargetBodyDomainRefresh && !allowFaceTagRefresh && String.IsNullOrEmpty(expectedAddedCutFeatureId))
            return String.Equals(M2Json.CanonicalText(supAObj), M2Json.CanonicalText(supBObj), StringComparison.Ordinal);

        Dictionary<string, object> supA = supAObj as Dictionary<string, object>;
        Dictionary<string, object> supB = supBObj as Dictionary<string, object>;
        if (supA == null || supB == null) return false;
        string kindA = ReadString(supA, "support_kind");
        string kindB = ReadString(supB, "support_kind");
        if (!String.Equals(kindA, kindB, StringComparison.Ordinal)) return false;

        if (String.Equals(kindA, "FACE_SELECTOR", StringComparison.Ordinal))
        {
            bool faceTagOk = allowFaceTagRefresh ||
                String.Equals(ReadString(supA, "support_face_tag"), ReadString(supB, "support_face_tag"), StringComparison.Ordinal);
            List<string> expectedCuts = ReadStringList(supA, "own_cut_feature_journal_ids");
            if (!String.IsNullOrEmpty(expectedAddedCutFeatureId) && !expectedCuts.Contains(expectedAddedCutFeatureId))
                expectedCuts.Add(expectedAddedCutFeatureId);
            expectedCuts.Sort(StringComparer.Ordinal);
            List<string> actualCuts = ReadStringList(supB, "own_cut_feature_journal_ids");
            actualCuts.Sort(StringComparer.Ordinal);
            return faceTagOk &&
                BoolFlag(supB, "native") &&
                BoolFlag(supB, "selector_unique") &&
                BoolFlag(supB, "current_face_matches") &&
                BoolFlag(supB, "in_face_domain") &&
                Ug11P2ReadSupport.StringListsEqual(expectedCuts, actualCuts) &&
                String.Equals(ReadString(supA, "selector"), ReadString(supB, "selector"), StringComparison.Ordinal) &&
                String.Equals(ReadString(supA, "support_body_id"), ReadString(supB, "support_body_id"), StringComparison.Ordinal) &&
                String.Equals(ReadString(supA, "body_id"), ReadString(supB, "body_id"), StringComparison.Ordinal) &&
                String.Equals(ReadString(supA, "plane_method"), ReadString(supB, "plane_method"), StringComparison.Ordinal) &&
                String.Equals(ReadString(supA, "domain_method"), ReadString(supB, "domain_method"), StringComparison.Ordinal) &&
                String.Equals(M2Json.CanonicalText(GetOrNull(supA, "parent_feature_ids")),
                    M2Json.CanonicalText(GetOrNull(supB, "parent_feature_ids")), StringComparison.Ordinal) &&
                String.Equals(M2Json.CanonicalText(GetOrNull(supA, "ancestor_feature_ids")),
                    M2Json.CanonicalText(GetOrNull(supB, "ancestor_feature_ids")), StringComparison.Ordinal);
        }

        if (String.Equals(kindA, "FACE", StringComparison.Ordinal))
        {
            return BoolFlag(supB, "native") &&
                String.Equals(ReadString(supA, "support_face_tag"), ReadString(supB, "support_face_tag"), StringComparison.Ordinal) &&
                String.Equals(ReadString(supA, "support_body_id"), ReadString(supB, "support_body_id"), StringComparison.Ordinal) &&
                String.Equals(ReadString(supA, "plane_method"), ReadString(supB, "plane_method"), StringComparison.Ordinal) &&
                String.Equals(M2Json.CanonicalText(GetOrNull(supA, "parent_feature_ids")),
                    M2Json.CanonicalText(GetOrNull(supB, "parent_feature_ids")), StringComparison.Ordinal) &&
                String.Equals(M2Json.CanonicalText(GetOrNull(supA, "ancestor_feature_ids")),
                    M2Json.CanonicalText(GetOrNull(supB, "ancestor_feature_ids")), StringComparison.Ordinal);
        }

        return String.Equals(M2Json.CanonicalText(supAObj), M2Json.CanonicalText(supBObj), StringComparison.Ordinal);
    }

    private static bool SketchGeometryAndConstraintsPreserved(
        Dictionary<string, object> before, Dictionary<string, object> after)
    {
        object geomAObj, geomBObj, consAObj, consBObj;
        bool hasGeomA = before.TryGetValue("geometry", out geomAObj);
        bool hasGeomB = after.TryGetValue("geometry", out geomBObj);
        bool hasConsA = before.TryGetValue("constraints", out consAObj);
        bool hasConsB = after.TryGetValue("constraints", out consBObj);
        if (hasGeomA != hasGeomB || hasConsA != hasConsB) return false;

        bool geomExact = !hasGeomA ||
            String.Equals(M2Json.CanonicalText(geomAObj), M2Json.CanonicalText(geomBObj), StringComparison.Ordinal);
        bool consExact = !hasConsA ||
            String.Equals(M2Json.CanonicalText(consAObj), M2Json.CanonicalText(consBObj), StringComparison.Ordinal);
        if (geomExact && consExact) return true;

        // UG11 can renumber bare transient "ENTITY <type> <idx> <rev>" journal IDs on
        // unsaved sketch curves/constraints when unrelated features (such as thread or
        // helical groove sweep sections) add new entities of the same type.
        // Match curves strictly 1-to-1 by exact stripped geometry and same bare ENTITY
        // <type>:<rev>, then verify all constraints & dimensions under that bijection.
        Dictionary<string, string> curveMapA = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, string> curveMapB = new Dictionary<string, string>(StringComparer.Ordinal);
        if (hasGeomA)
        {
            if (geomAObj == null || geomBObj == null)
            {
                if (geomAObj != null || geomBObj != null) return false;
            }
            else
            {
                List<object> geomA = geomAObj as List<object>;
                List<object> geomB = geomBObj as List<object>;
                if (geomA == null || geomB == null ||
                    !TryBuildBareEntityCurveBijection(geomA, geomB, out curveMapA, out curveMapB))
                    return false;
            }
        }

        if (!hasConsA) return true;
        if (consAObj == null || consBObj == null) return consAObj == null && consBObj == null;

        List<object> consA = consAObj as List<object>;
        List<object> consB = consBObj as List<object>;
        if (consA == null || consB == null) return false;
        return ConstraintsPreservedUnderCurveBijection(consA, consB, curveMapA, curveMapB);
    }

    private static bool TryParseBareEntityJournalId(string jid, out string entityKey, out int entityIndex)
    {
        entityKey = null;
        entityIndex = 0;
        if (String.IsNullOrEmpty(jid) || !jid.StartsWith("ENTITY ", StringComparison.Ordinal))
            return false;
        string[] parts = jid.Split(' ');
        if (parts.Length != 4 || !String.Equals(parts[0], "ENTITY", StringComparison.Ordinal))
            return false;
        int typeId, idx, revId;
        if (!TryParsePositiveAsciiInt(parts[1], out typeId) ||
            !TryParsePositiveAsciiInt(parts[2], out idx) ||
            !TryParsePositiveAsciiInt(parts[3], out revId))
            return false;
        entityKey = typeId.ToString(CultureInfo.InvariantCulture) + ":" +
            revId.ToString(CultureInfo.InvariantCulture);
        entityIndex = idx;
        return true;
    }

    private static bool TryParsePositiveAsciiInt(string text, out int value)
    {
        value = 0;
        if (String.IsNullOrEmpty(text) || text[0] == '0') return false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c < '0' || c > '9') return false;
        }
        return Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;
    }

    private static bool TryBuildBareEntityCurveBijection(
        List<object> geomA, List<object> geomB,
        out Dictionary<string, string> mapA, out Dictionary<string, string> mapB)
    {
        mapA = new Dictionary<string, string>(StringComparer.Ordinal);
        mapB = new Dictionary<string, string>(StringComparer.Ordinal);
        if (geomA.Count != geomB.Count) return false;

        int count = geomA.Count;
        string[] jidA = new string[count];
        string[] jidB = new string[count];
        string[] canonA = new string[count];
        string[] canonB = new string[count];
        string[] bareKeyA = new string[count];
        string[] bareKeyB = new string[count];
        Dictionary<string, int> indexByJidB = new Dictionary<string, int>(StringComparer.Ordinal);
        HashSet<string> seenJidA = new HashSet<string>(StringComparer.Ordinal);
        string[] stripJid = new string[] { "journal_id" };

        for (int i = 0; i < count; i++)
        {
            Dictionary<string, object> rowA = geomA[i] as Dictionary<string, object>;
            Dictionary<string, object> rowB = geomB[i] as Dictionary<string, object>;
            if (rowA == null || rowB == null) return false;
            object rawIdA, rawIdB;
            if (!rowA.TryGetValue("journal_id", out rawIdA) || !(rawIdA is string) ||
                !rowB.TryGetValue("journal_id", out rawIdB) || !(rawIdB is string))
                return false;
            string idA = (string)rawIdA;
            string idB = (string)rawIdB;
            if (String.IsNullOrEmpty(idA) || String.IsNullOrEmpty(idB)) return false;
            if (!seenJidA.Add(idA) || indexByJidB.ContainsKey(idB)) return false;

            jidA[i] = idA;
            jidB[i] = idB;
            canonA[i] = M2Json.CanonicalText(OmitFields(rowA, stripJid));
            canonB[i] = M2Json.CanonicalText(OmitFields(rowB, stripJid));

            string keyA, keyB;
            int idxA, idxB;
            if (TryParseBareEntityJournalId(idA, out keyA, out idxA)) bareKeyA[i] = keyA;
            if (TryParseBareEntityJournalId(idB, out keyB, out idxB)) bareKeyB[i] = keyB;
            indexByJidB.Add(idB, i);
        }

        bool[] matchedA = new bool[count];
        bool[] usedB = new bool[count];
        // Pass 1: preserve exact journal_id identity whenever stripped geometry matches verbatim.
        for (int i = 0; i < count; i++)
        {
            int j;
            if (indexByJidB.TryGetValue(jidA[i], out j) && !usedB[j] &&
                String.Equals(canonA[i], canonB[j], StringComparison.Ordinal))
            {
                matchedA[i] = true;
                usedB[j] = true;
                string token = "\u001fCURVE_BIO_" + i.ToString(CultureInfo.InvariantCulture);
                mapA.Add(jidA[i], token);
                mapB.Add(jidB[j], token);
            }
        }

        // Pass 2: unique stripped-geometry bijection ONLY for bare transient
        // "ENTITY <type> <idx> <rev>" curves with identical <type>:<rev>.
        for (int i = 0; i < count; i++)
        {
            if (matchedA[i]) continue;
            if (bareKeyA[i] == null) return false;
            int found = -1;
            for (int j = 0; j < count; j++)
            {
                if (usedB[j]) continue;
                if (bareKeyB[j] == null || !String.Equals(bareKeyA[i], bareKeyB[j], StringComparison.Ordinal))
                    continue;
                if (String.Equals(canonA[i], canonB[j], StringComparison.Ordinal))
                {
                    if (found >= 0) return false;
                    found = j;
                }
            }
            if (found < 0) return false;
            matchedA[i] = true;
            usedB[found] = true;
            string token = "\u001fCURVE_BIO_" + i.ToString(CultureInfo.InvariantCulture);
            mapA.Add(jidA[i], token);
            mapB.Add(jidB[found], token);
        }

        return true;
    }

    private static bool ConstraintsPreservedUnderCurveBijection(
        List<object> consA, List<object> consB,
        Dictionary<string, string> curveMapA, Dictionary<string, string> curveMapB)
    {
        if (consA.Count != consB.Count) return false;

        List<string> normA;
        List<string> normB;
        if (!TryNormalizeConstraintsForBijection(consA, curveMapA, null, out normA) ||
            !TryNormalizeConstraintsForBijection(consB, curveMapB, null, out normB))
            return false;
        if (Ug11P2ReadSupport.StringListsEqual(normA, normB))
            return true;

        Dictionary<string, string> extMapA;
        Dictionary<string, string> extMapB;
        if (!TryBuildExternalBareEntityRefBijection(consA, consB, curveMapA, curveMapB, out extMapA, out extMapB))
            return false;
        if (!TryNormalizeConstraintsForBijection(consA, curveMapA, extMapA, out normA) ||
            !TryNormalizeConstraintsForBijection(consB, curveMapB, extMapB, out normB))
            return false;
        return Ug11P2ReadSupport.StringListsEqual(normA, normB);
    }

    private static bool TryNormalizeConstraintsForBijection(
        List<object> constraints,
        Dictionary<string, string> curveMap,
        Dictionary<string, string> extMap,
        out List<string> normalized)
    {
        normalized = new List<string>(constraints.Count);
        HashSet<string> seenConstraintIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < constraints.Count; i++)
        {
            Dictionary<string, object> row = constraints[i] as Dictionary<string, object>;
            if (row == null) return false;
            object rawJid;
            if (!row.TryGetValue("journal_id", out rawJid) || !(rawJid is string) ||
                String.IsNullOrEmpty((string)rawJid) || !seenConstraintIds.Add((string)rawJid))
                return false;

            Dictionary<string, object> copy = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object> kv in row)
            {
                if (String.Equals(kv.Key, "journal_id", StringComparison.Ordinal))
                {
                    string jid = (string)kv.Value;
                    string bareKey;
                    int bareIdx;
                    copy.Add("journal_id", TryParseBareEntityJournalId(jid, out bareKey, out bareIdx)
                        ? ("\u001fBARE_ENTITY:" + bareKey)
                        : jid);
                }
                else if (String.Equals(kv.Key, "semantic_key", StringComparison.Ordinal))
                {
                    copy.Add("semantic_key", kv.Value is string ? "\u001fDERIVED_STRING" : kv.Value);
                }
                else if (String.Equals(kv.Key, "geometry_refs", StringComparison.Ordinal))
                {
                    List<object> rawRefs = kv.Value as List<object>;
                    if (rawRefs == null)
                    {
                        copy.Add("geometry_refs", kv.Value);
                    }
                    else
                    {
                        List<string> mappedRefs = new List<string>(rawRefs.Count);
                        for (int r = 0; r < rawRefs.Count; r++)
                        {
                            string refText = rawRefs[r] as string;
                            if (refText == null) return false;
                            mappedRefs.Add(MapConstraintGeometryRef(refText, curveMap, extMap));
                        }
                        mappedRefs.Sort(StringComparer.Ordinal);
                        copy.Add("geometry_refs", Ug11P2ReadSupport.ObjectStrings(mappedRefs));
                    }
                }
                else
                {
                    copy.Add(kv.Key, kv.Value);
                }
            }
            normalized.Add(M2Json.CanonicalText(copy));
        }
        normalized.Sort(StringComparer.Ordinal);
        return true;
    }

    private static string ExtractGeometryRefTargetJid(string refText)
    {
        if (String.IsNullOrEmpty(refText)) return refText;
        int colon = refText.LastIndexOf(':');
        return colon > 0 ? refText.Substring(0, colon) : refText;
    }

    private static string MapConstraintGeometryRef(
        string refText, Dictionary<string, string> curveMap, Dictionary<string, string> extMap)
    {
        if (String.IsNullOrEmpty(refText)) return refText;
        int colon = refText.LastIndexOf(':');
        string targetJid = colon > 0 ? refText.Substring(0, colon) : refText;
        string suffix = colon > 0 ? refText.Substring(colon) : String.Empty;
        string mapped;
        if (curveMap != null && curveMap.TryGetValue(targetJid, out mapped))
            return mapped + suffix;
        if (extMap != null && extMap.TryGetValue(targetJid, out mapped))
            return mapped + suffix;
        return refText;
    }

    private static bool TryCollectExternalBareEntityRefs(
        List<object> constraints, Dictionary<string, string> curveMap,
        out Dictionary<string, Dictionary<int, string>> bareByKey)
    {
        bareByKey = new Dictionary<string, Dictionary<int, string>>(StringComparer.Ordinal);
        for (int i = 0; i < constraints.Count; i++)
        {
            Dictionary<string, object> row = constraints[i] as Dictionary<string, object>;
            if (row == null) return false;
            object rawRefsObj;
            if (!row.TryGetValue("geometry_refs", out rawRefsObj) || rawRefsObj == null) continue;
            List<object> rawRefs = rawRefsObj as List<object>;
            if (rawRefs == null) return false;
            for (int r = 0; r < rawRefs.Count; r++)
            {
                string refText = rawRefs[r] as string;
                if (refText == null) return false;
                string targetJid = ExtractGeometryRefTargetJid(refText);
                if (String.IsNullOrEmpty(targetJid) || (curveMap != null && curveMap.ContainsKey(targetJid)))
                    continue;
                string entityKey;
                int entityIndex;
                if (TryParseBareEntityJournalId(targetJid, out entityKey, out entityIndex))
                {
                    Dictionary<int, string> byIndex;
                    if (!bareByKey.TryGetValue(entityKey, out byIndex))
                    {
                        byIndex = new Dictionary<int, string>();
                        bareByKey.Add(entityKey, byIndex);
                    }
                    if (!byIndex.ContainsKey(entityIndex))
                        byIndex.Add(entityIndex, targetJid);
                }
            }
        }
        return true;
    }

    private static bool TryBuildExternalBareEntityRefBijection(
        List<object> consA, List<object> consB,
        Dictionary<string, string> curveMapA, Dictionary<string, string> curveMapB,
        out Dictionary<string, string> extMapA, out Dictionary<string, string> extMapB)
    {
        extMapA = new Dictionary<string, string>(StringComparer.Ordinal);
        extMapB = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, Dictionary<int, string>> byKeyA;
        Dictionary<string, Dictionary<int, string>> byKeyB;
        if (!TryCollectExternalBareEntityRefs(consA, curveMapA, out byKeyA) ||
            !TryCollectExternalBareEntityRefs(consB, curveMapB, out byKeyB))
            return false;
        if (byKeyA.Count == 0 || byKeyA.Count != byKeyB.Count)
            return false;

        bool anyChanged = false;
        foreach (KeyValuePair<string, Dictionary<int, string>> kv in byKeyA)
        {
            Dictionary<int, string> mapB;
            if (!byKeyB.TryGetValue(kv.Key, out mapB) || mapB.Count != kv.Value.Count)
                return false;
            List<int> idxA = new List<int>(kv.Value.Keys);
            List<int> idxB = new List<int>(mapB.Keys);
            idxA.Sort();
            idxB.Sort();
            int delta = idxB[0] - idxA[0];
            for (int i = 0; i < idxA.Count; i++)
            {
                if (idxB[i] - idxA[i] != delta)
                    return false;
                string jidA = kv.Value[idxA[i]];
                string jidB = mapB[idxB[i]];
                if (!String.Equals(jidA, jidB, StringComparison.Ordinal))
                    anyChanged = true;
                string token = "\u001fEXT_BIO_" + kv.Key + "_" + i.ToString(CultureInfo.InvariantCulture);
                extMapA.Add(jidA, token);
                extMapB.Add(jidB, token);
            }
        }
        return anyChanged;
    }

    internal static Dictionary<string, object> PreserveSketchRecords(
        List<object> sketchesBefore, List<object> sketchesAfter,
        string requestMode, string sourceSketchId, string newFeatureId, string targetBodyId,
        bool sourceSketchIsM4CutOnSupportBody, out bool preserved)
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
        bool booleanOp = !String.Equals(requestMode, "create", StringComparison.Ordinal) && !String.IsNullOrEmpty(targetBodyId);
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
            bool isSourceSketch = String.Equals(sid, sourceSketchId, StringComparison.Ordinal);
            bool allowTargetBodyDomainRefresh = false;
            bool allowFaceTagRefresh = false;
            string expectedAddedCutFeatureId = null;
            if (isSourceSketch && sourceSketchIsM4CutOnSupportBody)
            {
                allowTargetBodyDomainRefresh = true;
                allowFaceTagRefresh = true;
                expectedAddedCutFeatureId = newFeatureId;
            }
            else if (booleanOp)
            {
                Dictionary<string, object> sup = GetOrNull(oldRec, "support_association") as Dictionary<string, object>;
                string supBody = ReadString(sup, "support_body_id");
                string supKind = ReadString(sup, "support_kind");
                if (String.Equals(supBody, targetBodyId, StringComparison.Ordinal) &&
                    (String.Equals(supKind, "FACE", StringComparison.Ordinal) ||
                     String.Equals(supKind, "FACE_SELECTOR", StringComparison.Ordinal)))
                {
                    allowTargetBodyDomainRefresh = true;
                    if (isSourceSketch)
                        allowFaceTagRefresh = true;
                }
            }
            if (!SketchDetailPreserved(oldRec, newRec, allowTargetBodyDomainRefresh, allowFaceTagRefresh, expectedAddedCutFeatureId))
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

    internal static Dictionary<string, object> PreserveFeatureRecords(
        List<object> oldRows, List<object> newRows,
        string requestMode, string sourceSketchFeatureId, string newFeatureId,
        string targetBodyId, List<string> affectedBodyIds, out bool preserved)
    {
        return PreserveFeatureRecords(oldRows, newRows, requestMode, sourceSketchFeatureId, newFeatureId,
            targetBodyId, affectedBodyIds, "Extrude", out preserved);
    }

    internal static Dictionary<string, object> PreserveFeatureRecords(
        List<object> oldRows, List<object> newRows,
        string requestMode, string sourceSketchFeatureId, string newFeatureId,
        string targetBodyId, List<string> affectedBodyIds, string featureLabel, out bool preserved)
    {
        string label = String.IsNullOrEmpty(featureLabel) ? "Extrude" : featureLabel;
        Dictionary<string, Dictionary<string, object>> newById =
            new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (object value in newRows)
        {
            Dictionary<string, object> record = value as Dictionary<string, object>;
            string jid = ReadString(record, "journal_id");
            if (record == null || String.IsNullOrEmpty(jid) || newById.ContainsKey(jid))
            {
                preserved = false;
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "status", "MISMATCH" },
                    { "reason", "post-commit feature rows have missing/duplicate ids" }
                };
            }
            newById.Add(jid, record);
        }

        Dictionary<string, object> newFeatureRecord;
        if (!newById.TryGetValue(newFeatureId, out newFeatureRecord))
        {
            preserved = false;
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "MISMATCH" },
                { "reason", "new " + label + " feature is absent from post-commit history" }
            };
        }

        HashSet<string> declaredParents = new HashSet<string>(ReadStringList(newFeatureRecord, "parent_ids"), StringComparer.Ordinal);
        bool explicitTargetBodyRequest = !String.IsNullOrEmpty(requestMode) &&
            !String.Equals(requestMode, "create", StringComparison.Ordinal) &&
            !String.IsNullOrEmpty(targetBodyId);

        bool sameOld = true;
        List<object> mismatchedRows = new List<object>();
        List<object> inverseChildEchoRows = new List<object>();
        bool inverseChildEchoObservedAny = false;
        string inverseChildEchoPolicy = "For an explicit precommit target-body owner that is a declared parent of this " + label + " (excluding the source Sketch), accept either the unchanged prior child set or that set plus this " + label + "; all prior children must remain and no other child may be added.";

        foreach (object value in oldRows)
        {
            Dictionary<string, object> oldRecord = value as Dictionary<string, object>;
            string featureId = ReadString(oldRecord, "journal_id");
            Dictionary<string, object> actual;
            if (oldRecord == null || String.IsNullOrEmpty(featureId) || !newById.TryGetValue(featureId, out actual))
            {
                sameOld = false;
                mismatchedRows.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "journal_id", featureId },
                    { "reason", "existing_feature_row_missing_after_commit" }
                });
                continue;
            }

            List<string> oldBodyIds = ReadStringList(oldRecord, "body_ids");
            bool targetBodyOwner = explicitTargetBodyRequest && oldBodyIds.Contains(targetBodyId);
            bool explicitTargetBodyOwnerParent = explicitTargetBodyRequest && targetBodyOwner &&
                declaredParents.Contains(featureId) &&
                !String.Equals(featureId, sourceSketchFeatureId, StringComparison.Ordinal);

            bool corePreserved = FeatureCorePreserved(oldRecord, actual, targetBodyOwner,
                explicitTargetBodyRequest, targetBodyId, newFeatureId);

            List<string> oldChildren = ReadStringList(oldRecord, "child_ids");
            oldChildren.Sort(StringComparer.Ordinal);
            List<string> expectedChildren = new List<string>(oldChildren);
            if (declaredParents.Contains(featureId) && !expectedChildren.Contains(newFeatureId))
                expectedChildren.Add(newFeatureId);
            expectedChildren.Sort(StringComparer.Ordinal);
            List<string> actualChildren = ReadStringList(actual, "child_ids");
            actualChildren.Sort(StringComparer.Ordinal);

            bool actualChildrenMatchOld = Ug11P2ReadSupport.StringListsEqual(oldChildren, actualChildren);
            bool actualChildrenMatchExpected = Ug11P2ReadSupport.StringListsEqual(expectedChildren, actualChildren);
            bool inverseEchoObserved = explicitTargetBodyOwnerParent && !actualChildrenMatchExpected && actualChildrenMatchOld;
            if (explicitTargetBodyOwnerParent)
            {
                inverseChildEchoObservedAny = inverseChildEchoObservedAny || inverseEchoObserved;
                inverseChildEchoRows.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "journal_id", featureId },
                    { "explicit_target_body_owner_declared_parent", true },
                    { "native_inverse_child_echo_observed", inverseEchoObserved },
                    { "before_child_ids", Ug11P2ReadSupport.ObjectStrings(oldChildren) },
                    { "expected_child_ids_after_declared_new_feature", Ug11P2ReadSupport.ObjectStrings(expectedChildren) },
                    { "actual_child_ids", Ug11P2ReadSupport.ObjectStrings(actualChildren) }
                });
            }

            bool childrenPreserved = explicitTargetBodyOwnerParent
                ? (actualChildrenMatchOld || actualChildrenMatchExpected)
                : actualChildrenMatchExpected;

            bool bodiesPreserved = true;
            List<string> removedNonTarget = new List<string>();
            List<string> unexpectedActual = new List<string>();
            if (targetBodyOwner)
            {
                HashSet<string> allowedBodyIds = new HashSet<string>(oldBodyIds, StringComparer.Ordinal);
                if (affectedBodyIds != null)
                    foreach (string bodyId in affectedBodyIds) allowedBodyIds.Add(bodyId);
                List<string> actualBodyIds = ReadStringList(actual, "body_ids");
                HashSet<string> actualBodySet = new HashSet<string>(actualBodyIds, StringComparer.Ordinal);
                foreach (string oldBodyId in oldBodyIds)
                {
                    if (!String.Equals(oldBodyId, targetBodyId, StringComparison.Ordinal) && !actualBodySet.Contains(oldBodyId))
                    {
                        bodiesPreserved = false;
                        removedNonTarget.Add(oldBodyId);
                    }
                }
                foreach (string actualBodyId in actualBodyIds)
                {
                    if (!allowedBodyIds.Contains(actualBodyId))
                    {
                        bodiesPreserved = false;
                        unexpectedActual.Add(actualBodyId);
                    }
                }
            }

            if (!corePreserved || !childrenPreserved || !bodiesPreserved)
            {
                sameOld = false;
                List<object> reasons = new List<object>();
                if (!corePreserved) reasons.Add("non_child_non_body_feature_projection_changed");
                if (!childrenPreserved) reasons.Add("child_ids_differ_from_existing_plus_declared_new_child");
                if (!bodiesPreserved) reasons.Add("target_owner_body_ids_outside_allowed_projection");
                mismatchedRows.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "journal_id", featureId },
                    { "mismatch_reasons", reasons },
                    { "target_body_owner", targetBodyOwner },
                    { "core_projection_preserved", corePreserved },
                    { "child_ids_preserved", childrenPreserved },
                    { "body_ids_preserved", bodiesPreserved },
                    { "removed_non_target_body_ids", Ug11P2ReadSupport.ObjectStrings(removedNonTarget) },
                    { "unexpected_actual_body_ids", Ug11P2ReadSupport.ObjectStrings(unexpectedActual) }
                });
            }
        }

        HashSet<string> oldFeatureIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (object value in oldRows)
        {
            string jid = ReadString(value as Dictionary<string, object>, "journal_id");
            if (!String.IsNullOrEmpty(jid)) oldFeatureIds.Add(jid);
        }
        List<string> newIds = new List<string>();
        foreach (string jid in newById.Keys)
            if (!oldFeatureIds.Contains(jid)) newIds.Add(jid);
        newIds.Sort(StringComparer.Ordinal);

        preserved = sameOld && newIds.Count == 1 && String.Equals(newIds[0], newFeatureId, StringComparison.Ordinal);
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", preserved ? "VERIFIED" : "MISMATCH" },
            { "before_feature_count", oldRows.Count },
            { "after_feature_count", newRows.Count },
            { "new_feature_ids", Ug11P2ReadSupport.ObjectStrings(newIds) },
            { "expected_new_feature_id", newFeatureId },
            { "existing_feature_records_preserved_except_new_child_and_selected_target_body_lineage", sameOld },
            { "mismatched_existing_rows", mismatchedRows },
            { "native_inverse_child_echo_observed", inverseChildEchoObservedAny },
            { "native_inverse_child_echo_allowed_reason", inverseChildEchoPolicy },
            { "native_inverse_child_echo_diagnostics", inverseChildEchoRows }
        };
    }

    private static bool FeatureCorePreserved(
        Dictionary<string, object> oldRecord, Dictionary<string, object> actual,
        bool targetBodyOwner, bool explicitTargetBodyRequest, string targetBodyId, string newFeatureId)
    {
        string[] omitted = targetBodyOwner
            ? new string[] { "child_ids", "body_ids" }
            : new string[] { "child_ids" };
        Dictionary<string, object> oldCore = OmitFields(oldRecord, omitted);
        Dictionary<string, object> actualCore = OmitFields(actual, omitted);
        if (String.Equals(M2Json.CanonicalText(oldCore), M2Json.CanonicalText(actualCore), StringComparison.Ordinal))
            return true;

        // If a pre-existing FACE-supported DatumPlane references the boolean TargetBody,
        // NX can refresh the face's point-on-face JournalIdentifier or add the new boolean
        // Extrude to AskFaceFeats reference_parent_ids while keeping the DatumPlane intact.
        if (!explicitTargetBodyRequest || !oldCore.ContainsKey("datum_plane") || !actualCore.ContainsKey("datum_plane"))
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

    internal static Dictionary<string, object> VerifyParentWhitelistAndExpressions(
        List<object> featuresBefore, List<object> featuresAfter,
        string requestMode, string sourceSketchFeatureId, string newFeatureId,
        string targetBodyId, HashSet<string> expectedExpressionNames, out bool valid)
    {
        Dictionary<string, object> newFeature = null;
        foreach (object value in featuresAfter)
        {
            Dictionary<string, object> rec = value as Dictionary<string, object>;
            if (rec != null && String.Equals(ReadString(rec, "journal_id"), newFeatureId, StringComparison.Ordinal))
            {
                newFeature = rec;
                break;
            }
        }
        List<string> declaredParentList = ReadStringList(newFeature, "parent_ids");
        List<string> declaredExpressionList = ReadStringList(newFeature, "expression_ids");
        HashSet<string> declaredParents = new HashSet<string>(declaredParentList, StringComparer.Ordinal);
        HashSet<string> declaredExpressions = new HashSet<string>(declaredExpressionList, StringComparer.Ordinal);

        HashSet<string> allowedParents = new HashSet<string>(StringComparer.Ordinal);
        allowedParents.Add(sourceSketchFeatureId);
        HashSet<string> targetOwners = new HashSet<string>(StringComparer.Ordinal);
        if (!String.IsNullOrEmpty(targetBodyId))
        {
            foreach (object value in featuresBefore)
            {
                Dictionary<string, object> feature = value as Dictionary<string, object>;
                string jid = ReadString(feature, "journal_id");
                if (feature == null || String.IsNullOrEmpty(jid)) continue;
                if (ReadStringList(feature, "body_ids").Contains(targetBodyId))
                {
                    allowedParents.Add(jid);
                    targetOwners.Add(jid);
                }
            }
        }

        bool parentWhitelistValid = newFeature != null && declaredParentList.Count == declaredParents.Count;
        bool sourceSketchParent = declaredParents.Contains(sourceSketchFeatureId);
        if (!sourceSketchParent) parentWhitelistValid = false;

        bool targetOwnerParent = false;
        List<string> disallowedParents = new List<string>();
        foreach (string parent in declaredParents)
        {
            if (!allowedParents.Contains(parent))
            {
                parentWhitelistValid = false;
                disallowedParents.Add(parent);
            }
            if (targetOwners.Contains(parent))
                targetOwnerParent = true;
        }
        disallowedParents.Sort(StringComparer.Ordinal);

        if (String.Equals(requestMode, "create", StringComparison.Ordinal))
            parentWhitelistValid = parentWhitelistValid && declaredParents.Count == 1;
        else
            parentWhitelistValid = parentWhitelistValid && targetOwnerParent;

        bool expressionMembershipValid = expectedExpressionNames != null &&
            declaredExpressionList.Count == declaredExpressions.Count &&
            SetEquals(declaredExpressions, expectedExpressionNames);

        valid = parentWhitelistValid && expressionMembershipValid;
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", valid ? "VERIFIED" : "MISMATCH" },
            { "new_feature_declared_parent_ids", Ug11P2ReadSupport.ObjectStrings(SortedStrings(declaredParents)) },
            { "allowed_parent_ids", Ug11P2ReadSupport.ObjectStrings(SortedStrings(allowedParents)) },
            { "disallowed_parent_ids", Ug11P2ReadSupport.ObjectStrings(disallowedParents) },
            { "source_sketch_parent_present", sourceSketchParent },
            { "explicit_target_body_owner_parent_present", targetOwnerParent },
            { "new_feature_declared_expression_ids", Ug11P2ReadSupport.ObjectStrings(SortedStrings(declaredExpressions)) },
            { "expected_active_expression_ids", Ug11P2ReadSupport.ObjectStrings(SortedStrings(expectedExpressionNames)) },
            { "new_feature_expression_membership_matches_request_parameters", expressionMembershipValid }
        };
    }

    internal static Dictionary<string, object> PreserveExpressionRecords(
        List<object> oldRows, List<object> newRows, List<object> expectedNewExpressions,
        out bool preserved, out List<object> newExpressions)
    {
        Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (object value in newRows)
        {
            string canonical = M2Json.CanonicalText(value);
            int count;
            counts.TryGetValue(canonical, out count);
            counts[canonical] = count + 1;
        }
        bool oldExpressionsPreserved = true;
        foreach (object value in oldRows)
        {
            string canonical = M2Json.CanonicalText(value);
            int count;
            if (!counts.TryGetValue(canonical, out count) || count <= 0)
            {
                oldExpressionsPreserved = false;
                continue;
            }
            counts[canonical] = count - 1;
        }
        List<object> additions = new List<object>();
        foreach (KeyValuePair<string, int> item in counts)
        {
            for (int i = 0; i < item.Value; i++)
            {
                object found = null;
                foreach (object value in newRows)
                    if (String.Equals(M2Json.CanonicalText(value), item.Key, StringComparison.Ordinal)) { found = value; break; }
                if (found != null) additions.Add(found);
            }
        }
        Dictionary<string, int> expectedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (object value in expectedNewExpressions ?? new List<object>())
        {
            string canonical = M2Json.CanonicalText(value);
            int count;
            expectedCounts.TryGetValue(canonical, out count);
            expectedCounts[canonical] = count + 1;
        }
        Dictionary<string, int> additionCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (object value in additions)
        {
            string canonical = M2Json.CanonicalText(value);
            int count;
            additionCounts.TryGetValue(canonical, out count);
            additionCounts[canonical] = count + 1;
        }
        bool additionsAllowed = expectedNewExpressions != null && expectedCounts.Count == additionCounts.Count;
        if (additionsAllowed)
        {
            foreach (KeyValuePair<string, int> item in expectedCounts)
            {
                int actualCount;
                if (!additionCounts.TryGetValue(item.Key, out actualCount) || actualCount != item.Value)
                {
                    additionsAllowed = false;
                    break;
                }
            }
        }
        preserved = oldExpressionsPreserved && additionsAllowed;
        newExpressions = additions;
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", preserved ? "VERIFIED" : "MISMATCH" },
            { "before_expression_count", oldRows.Count },
            { "after_expression_count", newRows.Count },
            { "existing_expressions_exact", oldExpressionsPreserved },
            { "new_expressions_match_request_derived_native_parameters", additionsAllowed },
            { "expected_new_expression_count", expectedNewExpressions == null ? 0 : expectedNewExpressions.Count },
            { "new_expressions", additions }
        };
    }

    internal static Dictionary<string, object> BuildNumberExpressionRecord(Expression expression)
    {
        if (expression == null || String.IsNullOrEmpty(expression.Name))
            throw new M2ModelException("MODEL_READ_FAILED", "Extrude expression has no name");
        Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal);
        item.Add("name", expression.Name.Normalize(NormalizationForm.FormC));
        item.Add("right_hand_side", expression.RightHandSide);
        item.Add("value", Ug11P2ReadSupport.NumberText(expression.Value));
        item.Add("unit", expression.Units == null ? null : expression.Units.Abbreviation);
        item.Add("journal_id", expression.JournalIdentifier);
        return item;
    }

    internal static bool ParameterExpressionMatches(Expression expression, double expected, string unitAbbreviation)
    {
        if (expression == null || expression.Units == null || !Ug11P2ReadSupport.IsFinite(expected) ||
            !String.Equals(expression.Units.Abbreviation, unitAbbreviation, StringComparison.Ordinal) ||
            !Ug11P2ReadSupport.IsFinite(expression.Value))
            return false;
        double rhs;
        if (!Double.TryParse(expression.RightHandSide, NumberStyles.Float, CultureInfo.InvariantCulture, out rhs) ||
            !Ug11P2ReadSupport.IsFinite(rhs))
            return false;
        double canonicalExpected = expected == 0.0 ? 0.0 : expected;
        double canonicalRhs = rhs == 0.0 ? 0.0 : rhs;
        double canonicalValue = expression.Value == 0.0 ? 0.0 : expression.Value;
        return NearlyEqual(canonicalExpected, canonicalRhs) && NearlyEqual(canonicalExpected, canonicalValue);
    }

    private static string TryGetProfileFingerprint(Dictionary<string, object> analysis, string key)
    {
        object value;
        return analysis != null && analysis.TryGetValue(key, out value) && value != null
            ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
    }

    private static double ReadExpressionValueSafe(Expression expression)
    {
        if (expression == null) return Double.NaN;
        return expression.Value;
    }

    private static bool NumericParameterMatches(double actualValue, string actualRhs, double expected, double minTol)
    {
        if (!Ug11P2ReadSupport.IsFinite(expected)) return false;
        double canonicalExpected = expected == 0.0 ? 0.0 : expected;
        double tol = Math.Max(minTol, Math.Abs(canonicalExpected) * 1e-6);
        bool valueOk = Ug11P2ReadSupport.IsFinite(actualValue) &&
            Math.Abs((actualValue == 0.0 ? 0.0 : actualValue) - canonicalExpected) <= tol;
        double rhs;
        bool rhsOk = !String.IsNullOrEmpty(actualRhs) &&
            Double.TryParse(actualRhs.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out rhs) &&
            Ug11P2ReadSupport.IsFinite(rhs) &&
            Math.Abs((rhs == 0.0 ? 0.0 : rhs) - canonicalExpected) <= tol;
        return valueOk || rhsOk;
    }

    private static bool ParameterNumericZero(Expression expression)
    {
        if (expression == null || !Ug11P2ReadSupport.IsFinite(expression.Value)) return false;
        double rhs;
        if (!Double.TryParse(expression.RightHandSide, NumberStyles.Float, CultureInfo.InvariantCulture, out rhs) ||
            !Ug11P2ReadSupport.IsFinite(rhs))
            return false;
        return NearlyEqual(0.0, rhs) && NearlyEqual(0.0, expression.Value);
    }

    private static HashSet<string> CurrentBodyTags(Part work)
    {
        Body[] bodies = work.Bodies.ToArray();
        if (bodies == null) throw new InvalidOperationException("Work Part body inventory returned null");
        HashSet<string> tags = new HashSet<string>(StringComparer.Ordinal);
        foreach (Body body in bodies)
            if (body == null || !tags.Add(body.Tag.ToString()))
                throw new InvalidOperationException("Work Part body inventory contains a null or duplicate Tag");
        return tags;
    }

    internal static M2ModelException AnalysisStateUnknown(string message, Exception cause)
    {
        string detail = cause == null ? null : cause.GetType().Name;
        M2ModelException modelCause = cause as M2ModelException;
        if (modelCause != null) detail = modelCause.Code;
        F12BodyGeometrySnapshot.CleanupException cleanupCause = cause as F12BodyGeometrySnapshot.CleanupException;
        if (cleanupCause != null) detail = cleanupCause.GetType().Name + ":" + cleanupCause.CleanupOperation;
        if (!String.IsNullOrEmpty(detail)) message += " (" + detail + ")";
        return new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", message);
    }

    internal static void ThrowIfAnalysisStateUnknown(Exception exception, string context)
    {
        if (exception == null) return;
        M2ModelException modelEx = exception as M2ModelException;
        if (modelEx != null && String.Equals(modelEx.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal))
            throw modelEx;
        if (exception is F12BodyGeometrySnapshot.CleanupException ||
            exception is V2SketchProfileAnalyzer.SectionCleanupException)
            throw AnalysisStateUnknown(context, exception);
    }

    private static Dictionary<string, string> FilterMap(Dictionary<string, string> source, HashSet<string> excluded)
    {
        Dictionary<string, string> filtered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> item in source)
            if (!excluded.Contains(item.Key)) filtered.Add(item.Key, item.Value);
        return filtered;
    }

    internal static List<string> SortedStrings(IEnumerable<string> values)
    {
        List<string> result = new List<string>();
        if (values != null)
            foreach (string value in values) result.Add(value);
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    internal static bool SetEquals(HashSet<string> left, HashSet<string> right)
    {
        return left != null && right != null && left.SetEquals(right);
    }

    internal static bool NullableNumberEqual(object left, object right)
    {
        if (left == null || right == null) return left == null && right == null;
        double a, b;
        return TryFiniteNumber(left, out a) && TryFiniteNumber(right, out b) && NearlyEqual(a, b);
    }

    private static bool NumericListEqual(List<object> left, List<object> right)
    {
        if (left == null || right == null) return left == null && right == null;
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (!NullableNumberEqual(left[i], right[i])) return false;
        return true;
    }

    private static Dictionary<string, object> OmitFields(Dictionary<string, object> source, string[] omittedFields)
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

    private static List<string> ReadStringList(Dictionary<string, object> record, string key)
    {
        object value;
        List<object> input = record != null && record.TryGetValue(key, out value) ? value as List<object> : null;
        if (input == null) return new List<string>();
        List<string> result = new List<string>(input.Count);
        foreach (object item in input) result.Add(Convert.ToString(item, CultureInfo.InvariantCulture));
        return result;
    }

    private static string ReadString(Dictionary<string, object> record, string key)
    {
        object value;
        return record != null && record.TryGetValue(key, out value) && value != null
            ? Convert.ToString(value, CultureInfo.InvariantCulture) : null;
    }

    private static object GetOrNull(Dictionary<string, object> record, string key)
    {
        object value;
        return record != null && record.TryGetValue(key, out value) ? value : null;
    }

    private static bool BoolFlag(Dictionary<string, object> record, string key)
    {
        object val;
        return record != null && record.TryGetValue(key, out val) && val is bool && (bool)val;
    }

    private static Dictionary<string, object> CloneRecord(Dictionary<string, object> source)
    {
        if (source == null) return null;
        Dictionary<string, object> copy = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object> kv in source)
        {
            List<object> list = kv.Value as List<object>;
            if (list != null) copy.Add(kv.Key, new List<object>(list));
            else copy.Add(kv.Key, kv.Value);
        }
        return copy;
    }
}
