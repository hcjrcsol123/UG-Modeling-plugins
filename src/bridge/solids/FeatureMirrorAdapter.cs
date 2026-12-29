using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

public sealed partial class M2OpenModelAdapter
{
    private static string F19Inventory(Part part)
    { return M2Json.CanonicalText(new object[] { F18Inventory(part), F19PlaneInventory(part), F19DatumInventory(part) }); }

    private static string F19Inventory(Part part, string excludedCurveTag,
        Dictionary<string, string> afterToBeforeJids = null)
    { return M2Json.CanonicalText(new object[] { F18Inventory(part, excludedCurveTag, true, afterToBeforeJids), F19PlaneInventory(part, afterToBeforeJids), F19DatumInventory(part) }); }

    private static string F19DatumInventory(Part part)
    {
        Dictionary<string,object> datums=new Dictionary<string,object>(StringComparer.Ordinal);
        foreach(Feature feature in part.Features)
        {
            DatumPlaneFeature f=feature as DatumPlaneFeature; if(f==null)continue;
            DatumPlane d=f.DatumPlane;
            if(d==null)throw new InvalidOperationException("datum plane feature has no plane");
            datums.Add(f.Tag.ToString(),new object[]{f.JournalIdentifier,d.Tag.ToString(),d.JournalIdentifier,
                F19Components(d.Origin),F19Components(d.Normal)});
        }
        return M2Json.CanonicalText(datums);
    }

    private static string F19PlaneInventory(Part part, Dictionary<string, string> afterToBeforeJids = null)
    {
        List<object> planes = new List<object>();
        foreach (Plane p in part.Planes.ToArray())
        {
            List<object> references=new List<object>(); NXObject[] geometry=p.GetGeometry();
            if(geometry==null)throw new InvalidOperationException("plane geometry references unavailable");
            foreach(NXObject item in geometry)
            {
                if(item==null)throw new InvalidOperationException("plane geometry reference is null");
                string itemJid = item.JournalIdentifier;
                string remappedJid;
                if (afterToBeforeJids != null && !String.IsNullOrEmpty(itemJid) &&
                    afterToBeforeJids.TryGetValue(itemJid, out remappedJid))
                    itemJid = remappedJid;
                references.Add(new object[]{item.Tag.ToString(),itemJid,item.GetType().FullName});
            }
            Expression expression=p.Expression, offset=p.OffsetExpression;
            planes.Add(new object[] { p.Tag.ToString(), p.JournalIdentifier, F16Point(p.Origin),
                new double[] { p.Normal.X, p.Normal.Y, p.Normal.Z }, p.Method.ToString(), p.Flip, p.OffsetFlip,
                references, F19ExpressionInventory(expression), F19ExpressionInventory(offset) });
        }
        return M2Json.CanonicalText(planes);
    }

    private static object F19ExpressionInventory(Expression e)
    { return e==null?null:new object[]{e.Tag.ToString(),e.JournalIdentifier,e.Name,e.RightHandSide,e.Value,e.Units==null?null:e.Units.JournalIdentifier}; }

    private static Dictionary<string,object> F19ExpressionStates(Part part)
    {
        Dictionary<string,object> result=new Dictionary<string,object>(StringComparer.Ordinal);
        foreach(Expression e in part.Expressions)
        {
            Feature owner=e.GetOwningFeature(); Feature[] usingFeatures=e.GetUsingFeatures();
            if(usingFeatures==null)throw new InvalidOperationException("expression users unavailable");
            List<string> users=new List<string>(); foreach(Feature f in usingFeatures)
            {if(f==null)throw new InvalidOperationException("null expression user");users.Add(f.Tag.ToString());}
            users.Sort(StringComparer.Ordinal);
            if(new HashSet<string>(users,StringComparer.Ordinal).Count!=users.Count)throw new InvalidOperationException("duplicate expression user");
            result.Add(e.Tag.ToString(),new Dictionary<string,object>{{"tag",e.Tag.ToString()},{"id",e.JournalIdentifier},{"name",e.Name},
                {"type",e.Type},{"rhs",e.RightHandSide},{"value",e.Value},{"units",e.Units==null?null:e.Units.JournalIdentifier},
                {"owner_tag",owner==null?null:owner.Tag.ToString()},{"user_tags",users}});
        }
        return result;
    }

    private static bool F19ExpressionPreservation(Part part,M3PlanState plan,Feature seed,Feature output,
        Dictionary<string,string> stableAfter,out Dictionary<string,object> evidence)
    {
        Dictionary<string,object> after=F19ExpressionStates(part);
        HashSet<string> outputExpressions=new HashSet<string>(StringComparer.Ordinal);
        if(output!=null) foreach(Expression e in output.GetExpressions()) if(e!=null)outputExpressions.Add(e.Tag.ToString());
        HashSet<string> seedExpressions=new HashSet<string>(StringComparer.Ordinal);
        if(seed!=null)foreach(Expression e in seed.GetExpressions())if(e!=null)seedExpressions.Add(e.Tag.ToString());
        List<string> seedExpressionRows=new List<string>(seedExpressions),outputExpressionRows=new List<string>(outputExpressions);
        seedExpressionRows.Sort(StringComparer.Ordinal);outputExpressionRows.Sort(StringComparer.Ordinal);
        List<object> changes=new List<object>(); bool ok=after.Count==plan.F19ExpressionsBefore.Count && seedExpressions.SetEquals(plan.F19SeedExpressionTags);
        foreach(KeyValuePair<string,object> entry in plan.F19ExpressionsBefore)
        {
            object currentValue; if(!after.TryGetValue(entry.Key,out currentValue)){ok=false;continue;}
            Dictionary<string,object> current=currentValue as Dictionary<string,object>,before=entry.Value as Dictionary<string,object>;
            if(before==null || current==null){ok=false;continue;}
            if(M2Json.CanonicalText(before)==M2Json.CanonicalText(current))continue;
            bool unchangedCore=true;
            foreach(string key in new string[]{"tag","id","name","type","value","units"})
                if(!Object.Equals(before[key],current[key])) unchangedCore=false;
            List<string> oldUsers=before["user_tags"] as List<string>,newUsers=current["user_tags"] as List<string>;
            bool allowed=seed!=null && output!=null && unchangedCore && plan.F19SeedExpressionTags.Contains(entry.Key) &&
                seedExpressions.Contains(entry.Key) && outputExpressions.Contains(entry.Key) && Object.Equals(before["owner_tag"],seed.Tag.ToString()) && current["owner_tag"]==null &&
                oldUsers!=null && oldUsers.Count==1 && oldUsers[0]==seed.Tag.ToString() &&
                newUsers!=null && newUsers.Count==2 && new HashSet<string>(newUsers,StringComparer.Ordinal).SetEquals(new string[]{seed.Tag.ToString(),output.Tag.ToString()}) &&
                before["rhs"] is string && Object.Equals(current["rhs"],(string)before["rhs"]+" // Used By ...");
            changes.Add(new Dictionary<string,object>{{"tag",entry.Key},{"allowed_shared_seed_expression",allowed},{"before",before},{"after",current},
                {"output_references_same_expression",outputExpressions.Contains(entry.Key)}});
            if(allowed)
            {
                string prior;if(plan.F18StableBefore.TryGetValue("E:"+entry.Key,out prior))stableAfter["E:"+entry.Key]=prior;
                else ok=false;
            }
            else ok=false;
        }
        evidence=new Dictionary<string,object>{{"status",ok?"VERIFIED":"MISMATCH"},{"before",plan.F19ExpressionsBefore},{"after",after},
            {"seed_expression_tags",seedExpressionRows},{"output_expression_tags",outputExpressionRows},{"changes",changes}};
        return ok;
    }

    private static Dictionary<string, object> F19Read(Part part, MirrorFeature feature)
    {
        try { return V2FeatureMirrorFactory.ReadIsolated(Session.GetSession(), part, feature, delegate { return F19Inventory(part); }); }
        catch (V2FeatureMirrorFactory.ReadStateUnknownException ex) { throw M3AnalysisStateUnknown("mirror reader could not restore model state", ex); }
    }

    private static Dictionary<string, object> F19ReadSimple(Part part, MirrorFeature feature, out string planeSurfaceTag)
    {
        try { return V2FeatureMirrorFactory.ReadSimple(Session.GetSession(), part, feature, out planeSurfaceTag); }
        catch (V2FeatureMirrorFactory.ReadStateUnknownException ex) { throw M3AnalysisStateUnknown("mirror reader could not restore model state", ex); }
    }

    private static Dictionary<string, object> F19CaptureDefinitions(Part part, string excluded)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        List<string> ids = new List<string>();
        foreach (Feature f in part.Features)
        {
            if (f is MirrorFeature && !String.IsNullOrEmpty(f.JournalIdentifier) &&
                !String.Equals(f.JournalIdentifier, excluded, StringComparison.Ordinal))
                ids.Add(f.JournalIdentifier);
        }
        ids.Sort(StringComparer.Ordinal);
        foreach (string id in ids)
        {
            try
            {
                MirrorFeature mirror = FindFeature(part, id) as MirrorFeature;
                if (mirror == null) continue;
                string ignoredPlaneTag;
                Dictionary<string, object> row = F19ReadSimple(part, mirror, out ignoredPlaneTag);
                row.Remove("body_tag");
                row.Remove("output_feature_tag");
                result.Add(id, row);
            }
            catch (M2ModelException ex)
            {
                if (String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal)) throw;
                result.Add(id, new Dictionary<string, object>(StringComparer.Ordinal) {
                    { "feature_id", id }, { "readable", false }, { "body_id", null }, { "error_code", ex.Code }
                });
            }
            catch (Exception ex)
            {
                result.Add(id, new Dictionary<string, object>(StringComparer.Ordinal) {
                    { "feature_id", id }, { "readable", false }, { "body_id", null }, { "error_type", ex.GetType().Name }
                });
            }
        }
        return result;
    }

    private static double[] F19Components(Point3d p) { return new double[] { p.X, p.Y, p.Z }; }
    private static double[] F19Components(Vector3d p) { return new double[] { p.X, p.Y, p.Z }; }
    private static bool F19DefinitionsMatch(Part part, M3PlanState plan)
    { return F18RelatedDefinitionsMatch(part, plan, null) && F16DefinitionsEqual(plan.F19MirrorsBefore, F19CaptureDefinitions(part, plan.FeatureId)); }

    private static bool F19IsUnit(double[] vector, double tolerance)
    {
        if (vector == null || vector.Length != 3) return false;
        double square = 0.0;
        for (int i = 0; i < 3; i++)
        {
            if (!IsFinite(vector[i])) return false;
            square += vector[i] * vector[i];
        }
        return IsFinite(square) && Math.Abs(Math.Sqrt(square) - 1.0) <= tolerance;
    }

    private static readonly Regex F19TopologyJidCoordinateTripleRegex = new Regex(
        @"\(([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?),([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?),([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)\)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool F19JournalIdentifiersSameTopology(string a, string b)
    {
        if (String.Equals(a, b, StringComparison.Ordinal)) return true;
        if (a == null || b == null) return false;
        int openA = a.IndexOf('{');
        int openB = b.IndexOf('{');
        int closeA = a.LastIndexOf('}');
        int closeB = b.LastIndexOf('}');
        if (openA < 0 || openB < 0 || closeA <= openA || closeB <= openB) return false;
        if (!String.Equals(a.Substring(0, openA), b.Substring(0, openB), StringComparison.Ordinal)) return false;
        if (!String.Equals(a.Substring(closeA), b.Substring(closeB), StringComparison.Ordinal)) return false;

        string innerA = a.Substring(openA + 1, closeA - openA - 1);
        string innerB = b.Substring(openB + 1, closeB - openB - 1);
        MatchCollection matchesA = F19TopologyJidCoordinateTripleRegex.Matches(innerA);
        MatchCollection matchesB = F19TopologyJidCoordinateTripleRegex.Matches(innerB);
        if (matchesA.Count == 0 || matchesA.Count != matchesB.Count) return false;

        int cursorA = 0;
        int cursorB = 0;
        for (int i = 0; i < matchesA.Count; i++)
        {
            Match ma = matchesA[i];
            Match mb = matchesB[i];
            if (!String.Equals(
                    innerA.Substring(cursorA, ma.Index - cursorA),
                    innerB.Substring(cursorB, mb.Index - cursorB),
                    StringComparison.Ordinal))
                return false;
            for (int g = 1; g <= 3; g++)
            {
                double va, vb;
                if (!Double.TryParse(ma.Groups[g].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out va) ||
                    !Double.TryParse(mb.Groups[g].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out vb) ||
                    !IsFinite(va) || !IsFinite(vb))
                    return false;
            }
            cursorA = ma.Index + ma.Length;
            cursorB = mb.Index + mb.Length;
        }
        return String.Equals(innerA.Substring(cursorA), innerB.Substring(cursorB), StringComparison.Ordinal);
    }

    private static bool F19FaceOriginCoplanar(object actualOriginObj, object expectedOriginObj, object expectedNormalObj)
    {
        double[] actualOrigin = actualOriginObj as double[];
        double[] expectedOrigin = expectedOriginObj as double[];
        double[] expectedNormal = expectedNormalObj as double[];
        if (actualOrigin == null || actualOrigin.Length != 3 ||
            expectedOrigin == null || expectedOrigin.Length != 3 ||
            expectedNormal == null || expectedNormal.Length != 3)
            return false;
        if (!F19IsUnit(expectedNormal, 1e-6)) return false;
        for (int i = 0; i < 3; i++)
        {
            if (!IsFinite(actualOrigin[i]) || !IsFinite(expectedOrigin[i])) return false;
        }
        double signedDistance =
            (actualOrigin[0] - expectedOrigin[0]) * expectedNormal[0] +
            (actualOrigin[1] - expectedOrigin[1]) * expectedNormal[1] +
            (actualOrigin[2] - expectedOrigin[2]) * expectedNormal[2];
        return IsFinite(signedDistance) && Math.Abs(signedDistance) <= 1e-6;
    }

    private static bool F19VectorMatches(object value, double[] expected, double tolerance)
    {
        double[] actual = value as double[];
        if (actual == null || expected == null || actual.Length != 3 || expected.Length != 3) return false;
        for (int i = 0; i < 3; i++)
        {
            if (!IsFinite(actual[i]) || !IsFinite(expected[i])) return false;
            if (Math.Abs(actual[i] - expected[i]) > tolerance * Math.Max(1.0, Math.Abs(expected[i]))) return false;
        }
        return true;
    }

    private static void F19ResolveMirrorPlane(Part part, string planeId,
        out ISurface surface, out string mode, out double[] origin, out double[] normal, out string surfaceTag)
    {
        if (part == null || String.IsNullOrWhiteSpace(planeId))
            throw new M2ModelException("INVALID_REQUEST", "datum_plane_id is required");
        try
        {
            Feature owner;
            DatumPlane datum = FindM3DatumPlane(part, planeId, out owner);
            if (datum == null || datum.IsOccurrence || datum.OwningPart == null || !datum.OwningPart.Tag.Equals(part.Tag))
                throw new M2ModelException("INVALID_DATUM_PLANE", "datum plane must be native to the work part");
            origin = F19Components(datum.Origin);
            normal = F19Components(datum.Normal);
            if (!F19IsUnit(normal, 1e-6))
                throw new M2ModelException("UNSUPPORTED_MIRROR_PLANE", "native datum normal must be unit");
            surface = datum;
            mode = "datum";
            surfaceTag = datum.Tag.ToString();
            return;
        }
        catch (M2ModelException ex)
        {
            if (!String.Equals(ex.Code, "SUPPORT_NOT_FOUND", StringComparison.Ordinal)) throw;
        }
        List<Face> matches = new List<Face>();
        HashSet<Tag> seenTags = new HashSet<Tag>();
        foreach (Body body in part.Bodies)
        {
            if (body == null) continue;
            Face[] faces = body.GetFaces();
            if (faces == null) continue;
            foreach (Face candidate in faces)
            {
                if (candidate == null || candidate.IsOccurrence || candidate.OwningPart == null || !candidate.OwningPart.Tag.Equals(part.Tag)) continue;
                if (!String.Equals(candidate.JournalIdentifier, planeId, StringComparison.Ordinal)) continue;
                if (seenTags.Add(candidate.Tag)) matches.Add(candidate);
            }
        }
        if (matches.Count == 0)
            throw new M2ModelException("INVALID_DATUM_PLANE", "datum_plane_id must identify a native DatumPlaneFeature, DatumCsys internal plane, or planar Face");
        if (matches.Count != 1)
            throw new M2ModelException("SUPPORT_AMBIGUOUS", "datum_plane_id matched multiple faces");
        Face face = matches[0];
        int faceType;
        int normalSense;
        double radius;
        double radiusData;
        double[] point = new double[3];
        double[] direction = new double[3];
        double[] box = new double[6];
        UFSession.GetUFSession().Modl.AskFaceData(face.Tag, out faceType, point, direction,
            box, out radius, out radiusData, out normalSense);
        if (faceType != UFConstants.UF_MODL_PLANAR_FACE)
            throw new M2ModelException("UNSUPPORTED_MIRROR_PLANE", "mirror plane face must be planar");
        double length = Math.Sqrt(direction[0] * direction[0] + direction[1] * direction[1] + direction[2] * direction[2]);
        if (!IsFinite(length) || length <= 1e-12)
            throw new M2ModelException("UNSUPPORTED_MIRROR_PLANE", "planar face normal is degenerate");
        origin = point;
        normal = new double[] { direction[0] / length, direction[1] / length, direction[2] / length };
        surface = face;
        mode = "face";
        surfaceTag = face.Tag.ToString();
    }

    private static List<Body> F19CollectVerificationBodies(Feature mirror, Feature seed, Body hostBody)
    {
        List<Body> result = new List<Body>();
        HashSet<Tag> seen = new HashSet<Tag>();
        Body[] mirrorBodies = SimpleFeatureVerification.GetFeatureBodies(mirror);
        if (mirrorBodies != null)
        {
            foreach (Body b in mirrorBodies)
                if (b != null && seen.Add(b.Tag)) result.Add(b);
        }
        Body[] seedBodies = SimpleFeatureVerification.GetFeatureBodies(seed);
        if (seedBodies != null)
        {
            foreach (Body b in seedBodies)
                if (b != null && seen.Add(b.Tag)) result.Add(b);
        }
        if (hostBody != null && seen.Add(hostBody.Tag))
            result.Add(hostBody);
        return result;
    }

    public M3PlanSnapshot PrepareFeatureMirror(M2ModelBinding binding, M3FeatureMirrorRequest source)
    {
        if (source == null || String.IsNullOrWhiteSpace(source.RevisionId) || String.IsNullOrWhiteSpace(source.SeedFeatureId) || source.SeedFeatureId.Length > 4096)
            throw new M2ModelException("INVALID_REQUEST", "invalid mirror request");
        bool datumMode = !String.IsNullOrWhiteSpace(source.DatumPlaneId);
        if (datumMode ? (source.DatumPlaneId.Length > 4096 || source.PlaneOriginMm != null || source.PlaneNormal != null) :
            (source.PlaneOriginMm == null || source.PlaneOriginMm.Length != 3 || !F19IsUnit(source.PlaneNormal, 1e-9)))
            throw new M2ModelException("INVALID_REQUEST", "provide one native datum or planar face, or an origin and unit normal");
        if (!datumMode) foreach (double x in source.PlaneOriginMm) if (!IsFinite(x)) throw new M2ModelException("INVALID_REQUEST", "plane origin must be finite");
        BindingState state = RequireState(binding);
        RequireWritableSimplePart(state.WorkPart);
        RequireMillimeterPartAndUnit(state.WorkPart, "mm", "mm");
        if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "end active sketch");
        SnapshotResult capture = Capture(binding, state);
        if (!String.Equals(source.RevisionId, binding.RevisionId, StringComparison.Ordinal))
            throw new M2ModelException("STALE_REVISION", "revision changed");
        Feature seed = FindFeature(state.WorkPart, source.SeedFeatureId);
        if (seed == null || seed.IsOccurrence || seed.OwningPart == null || !seed.OwningPart.Tag.Equals(state.WorkPart.Tag))
            throw new M2ModelException("UNSUPPORTED_MIRROR_SEED", "seed must be a native work-part feature");
        string planeMode;
        double[] origin;
        double[] normal;
        string surfaceTag = null;
        if (datumMode)
        {
            ISurface resolvedSurface;
            F19ResolveMirrorPlane(state.WorkPart, source.DatumPlaneId, out resolvedSurface, out planeMode, out origin, out normal, out surfaceTag);
        }
        else
        {
            planeMode = "numeric";
            origin = (double[])source.PlaneOriginMm.Clone();
            normal = (double[])source.PlaneNormal.Clone();
        }
        Body[] seedBodies = SimpleFeatureVerification.GetFeatureBodies(seed);
        Body seedBody = (seedBodies != null && seedBodies.Length == 1 && seedBodies[0] != null) ? seedBodies[0] : null;
        string seedBodyId = (seedBody != null && !String.IsNullOrEmpty(seedBody.JournalIdentifier)) ? seedBody.JournalIdentifier : null;
        double[] seedBounds = null;
        if (seedBody != null)
        {
            try
            {
                double[] bbox = new double[6];
                UFSession.GetUFSession().Modl.AskBoundingBox(seedBody.Tag, bbox);
                seedBounds = bbox;
            }
            catch { seedBounds = null; }
        }
        string normalizedDatumPlaneId = datumMode ? source.DatumPlaneId : null;
        M3PlanState plan = CreateM3PlanState(binding, state, "create_feature_mirror", capture, F12MassPropertyAccuracy);
        plan.FeatureMirrorRequest = new M3FeatureMirrorRequest {
            RevisionId = source.RevisionId,
            SeedFeatureId = source.SeedFeatureId,
            DatumPlaneId = normalizedDatumPlaneId,
            PlaneOriginMm = datumMode ? null : (double[])origin.Clone(),
            PlaneNormal = datumMode ? null : (double[])normal.Clone(),
            FeatureName = source.FeatureName
        };
        plan.F19Origin = origin;
        plan.F19Normal = normal;
        plan.F19DatumTag = surfaceTag;
        plan.TargetBody = seedBody;
        plan.TargetBodyId = seedBodyId;
        plan.F18SeedTag = seed.Tag.ToString();
        plan.F18SeedBox = null;
        plan.F12SemanticBefore = null;
        plan.F12CurveInventoryBefore = null;
        plan.HoleHelpersBefore = null;
        plan.HoleDefinitionsBefore = null;
        plan.BooleanDefinitionsBefore = null;
        plan.EdgeBlendDefinitionsBefore = null;
        plan.ChamferDefinitionsBefore = null;
        plan.F18PatternReferenceTagsBefore = null;
        plan.F18PatternsBefore = null;
        plan.F19MirrorsBefore = null;
        plan.F19OldMirrorBodyTags = null;
        plan.F19PlanesBefore = null;
        plan.F19DatumsBefore = null;
        plan.F19ExpressionsBefore = null;
        plan.F19SeedExpressionTags = null;
        plan.F18StableBefore = null;
        plan.F18InventoryBefore = null;
        plan.F19BodyDetailsBefore = null;
        plan.F19DatumChildrenBefore = null;
        plan.BodyFingerprintsBefore = null;
        Dictionary<string, object> view = new Dictionary<string, object>(StringComparer.Ordinal) {
            { "kind", "create_feature_mirror" },
            { "revision_id", binding.RevisionId },
            { "seed_feature_id", source.SeedFeatureId },
            { "seed_body_id", seedBodyId },
            { "plane_mode", planeMode },
            { "datum_plane_id", normalizedDatumPlaneId },
            { "plane_origin_mm", origin },
            { "plane_normal", normal },
            { "seed_bounds_mm", seedBounds },
            { "verification_mode", "S01_light" }
        };
        return new M3PlanSnapshot { Kind = "create_feature_mirror", RevisionId = binding.RevisionId, PublicView = view, AdapterState = plan };
    }

    private static bool F19DefinitionMatches(M3PlanState plan, Dictionary<string, object> d, string planeSurfaceTag, string expectedMode)
    {
        M3FeatureMirrorRequest r = plan.FeatureMirrorRequest;
        if (d == null || r == null) return false;
        if (!Object.Equals(d["feature_id"], plan.FeatureId)) return false;
        if (!Object.Equals(d["seed_feature_id"], r.SeedFeatureId)) return false;
        if (!Object.Equals(d["seed_feature_count"], 1)) return false;
        if (!Object.Equals(d["plane_mode"], expectedMode)) return false;
        if (r.DatumPlaneId == null)
        {
            if (d["datum_plane_id"] != null) return false;
        }
        else if (String.Equals(expectedMode, "face", StringComparison.Ordinal))
        {
            object actualIdObj, actualOriginObj, actualNormalObj;
            d.TryGetValue("datum_plane_id", out actualIdObj);
            bool tagMatch = !String.IsNullOrEmpty(plan.F19DatumTag) &&
                String.Equals(planeSurfaceTag, plan.F19DatumTag, StringComparison.Ordinal);
            bool jidMatch = F19JournalIdentifiersSameTopology(actualIdObj as string, r.DatumPlaneId);
            if (!tagMatch && !jidMatch) return false;
            d.TryGetValue("plane_origin_mm", out actualOriginObj);
            d.TryGetValue("plane_normal", out actualNormalObj);
            return F19FaceOriginCoplanar(actualOriginObj, plan.F19Origin, plan.F19Normal) &&
                F19IsUnit(actualNormalObj as double[], 1e-6) &&
                F19VectorMatches(actualNormalObj, plan.F19Normal, 1e-6);
        }
        else
        {
            if (!String.Equals(planeSurfaceTag, plan.F19DatumTag, StringComparison.Ordinal)) return false;
        }
        return F19VectorMatches(d["plane_origin_mm"], plan.F19Origin, 1e-6) &&
            F19VectorMatches(d["plane_normal"], plan.F19Normal, 1e-6);
    }

    private static bool F19DefinitionsEquivalent(Dictionary<string, object> committed, Dictionary<string, object> actual, string expectedMode)
    {
        if (committed == null) return true;
        if (actual == null) return false;
        if (!String.Equals(expectedMode, "face", StringComparison.Ordinal))
            return String.Equals(M2Json.CanonicalText(committed), M2Json.CanonicalText(actual), StringComparison.Ordinal);
        object cId, aId, cOrig, aOrig, cNorm, aNorm;
        committed.TryGetValue("datum_plane_id", out cId);
        actual.TryGetValue("datum_plane_id", out aId);
        committed.TryGetValue("plane_origin_mm", out cOrig);
        actual.TryGetValue("plane_origin_mm", out aOrig);
        committed.TryGetValue("plane_normal", out cNorm);
        actual.TryGetValue("plane_normal", out aNorm);
        double[] expectedNormal = cNorm as double[];
        if (!F19JournalIdentifiersSameTopology(aId as string, cId as string)) return false;
        if (!F19FaceOriginCoplanar(aOrig, cOrig, expectedNormal)) return false;
        if (!F19IsUnit(aNorm as double[], 1e-6) || !F19VectorMatches(aNorm, expectedNormal, 1e-6)) return false;
        Dictionary<string, object> cRest = new Dictionary<string, object>(committed, StringComparer.Ordinal);
        Dictionary<string, object> aRest = new Dictionary<string, object>(actual, StringComparer.Ordinal);
        cRest.Remove("datum_plane_id"); aRest.Remove("datum_plane_id");
        cRest.Remove("plane_origin_mm"); aRest.Remove("plane_origin_mm");
        cRest.Remove("plane_normal"); aRest.Remove("plane_normal");
        return String.Equals(M2Json.CanonicalText(cRest), M2Json.CanonicalText(aRest), StringComparison.Ordinal);
    }

    private static M3VerificationResult F19MirrorVerificationFailure(string revisionId, string errorCode, string reason)
    {
        Dictionary<string, object> evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence.Add("mode", "S01_light");
        evidence.Add("reason", reason);
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        string[] names = new string[] {
            "mirror_definition", "mirror_geometry", "model_preservation",
            "body_effect", "geometry", "bodies", "history", "support_associations"
        };
        foreach (string name in names) checks.Add(name, VerificationCheck("MISMATCH", Clone(evidence)));
        return new M3VerificationResult
        {
            Verified = false,
            RevisionId = revisionId,
            Checks = checks,
            Result = new Dictionary<string, object>(StringComparer.Ordinal),
            ErrorCode = String.IsNullOrEmpty(errorCode) ? "PART_VERIFICATION_FAILED" : errorCode,
            ErrorMessage = reason
        };
    }

    private M3ExecutionResult ExecuteF19FeatureMirrorPlan(M2ModelBinding binding, M3PlanSnapshot prepared, M3PlanState plan)
    {
        if (binding == null || prepared == null || plan == null || plan.FeatureMirrorRequest == null || !String.Equals(prepared.Kind, "create_feature_mirror", StringComparison.Ordinal))
            return M3Execution("UNCHANGED", binding == null ? null : binding.RevisionId, null, "INVALID_PLAN", "mirror plan unavailable");
        BindingState state;
        try { state = RequireState(binding); }
        catch (M2ModelException ex) { return M3Execution("UNCHANGED", binding.RevisionId, null, ex.Code, ex.Message); }
        string reason;
        if (!Object.ReferenceEquals(state, plan.BindingState) || !String.Equals(prepared.RevisionId, plan.RevisionId, StringComparison.Ordinal) ||
            !IsBindingCurrent(binding, out reason) || !String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
            return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "binding or revision changed");
        Feature seed;
        ISurface existingPlane = null;
        string expectedMode = "numeric";
        try
        {
            RequireWritableSimplePart(state.WorkPart);
            RequireMillimeterPartAndUnit(state.WorkPart, "mm", "mm");
            if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "end active sketch");
            if (SimpleFeatureVerification.IsPartModified(state.WorkPart) != plan.WorkPartModifiedBefore)
                return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "part modified state changed");
            SnapshotResult current = Capture(binding, state);
            if (!String.Equals(plan.SemanticBefore, CanonicalSemanticSnapshot(current.Snapshot), StringComparison.Ordinal))
                return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "model state changed");
            List<M3BodyMeasure> bodies = CaptureM3BodyMeasures(state.WorkPart, F12MassPropertyAccuracy);
            Dictionary<string, object> ignored;
            if (!BodyMeasuresEqual(plan.BodiesBefore, bodies, out ignored))
                return M3Execution("UNCHANGED", binding.RevisionId, ignored, "STALE_GEOMETRY", "body measurements changed");
            seed = FindFeature(state.WorkPart, plan.FeatureMirrorRequest.SeedFeatureId);
            if (seed == null || seed.IsOccurrence || seed.OwningPart == null || !seed.OwningPart.Tag.Equals(state.WorkPart.Tag) ||
                !String.Equals(seed.Tag.ToString(), plan.F18SeedTag, StringComparison.Ordinal))
                return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "mirror seed feature changed");
            if (plan.FeatureMirrorRequest.DatumPlaneId != null)
            {
                double[] ignoredOrigin;
                double[] ignoredNormal;
                string resolvedTag;
                F19ResolveMirrorPlane(state.WorkPart, plan.FeatureMirrorRequest.DatumPlaneId,
                    out existingPlane, out expectedMode, out ignoredOrigin, out ignoredNormal, out resolvedTag);
                if (!String.Equals(resolvedTag, plan.F19DatumTag, StringComparison.Ordinal))
                    return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "mirror plane reference changed");
            }
        }
        catch (M2ModelException ex)
        {
            M2ModelException unknown = F12AnalysisStateUnknownOrNull(ex, "mirror precondition cleanup failed");
            return unknown != null
                ? M3Execution("UNKNOWN", binding.RevisionId, null, unknown.Code, unknown.Message)
                : M3Execution("UNCHANGED", binding.RevisionId, null, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            M2ModelException unknown = F12AnalysisStateUnknownOrNull(ex, "mirror precondition cleanup failed");
            return unknown != null
                ? M3Execution("UNKNOWN", binding.RevisionId, null, unknown.Code, unknown.Message)
                : M3Execution("UNCHANGED", binding.RevisionId, null, "MODEL_READ_FAILED", "mirror precondition read failed (" + ex.GetType().Name + ")");
        }
        Session.UndoMarkId mark;
        try { mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "F19 native feature mirror transaction"); }
        catch (Exception ex) { return M3Execution("UNCHANGED", binding.RevisionId, null, "UPDATE_FAILED", "undo mark failed (" + ex.GetType().Name + ")"); }
        try
        {
            MirrorFeature feature = V2FeatureMirrorFactory.Create(
                state.WorkPart,
                seed,
                existingPlane == null ? plan.F19Origin : null,
                existingPlane == null ? plan.F19Normal : null,
                existingPlane);
            NxFeatureNameHelper.Apply(feature, plan.FeatureMirrorRequest.FeatureName);
            plan.FeatureId = RequiredJournalId(feature, "mirror feature");
            if (SimpleFeatureVerification.VerifyUpdate(state.Session, mark) != 0)
                throw new M2ModelException("M3_UPDATE_FAILED", "mirror update failed");
            if (plan.ForcePostCommitVerificationFailureForTesting)
                throw new M2ModelException("F19_FORCED_POST_COMMIT_FAILURE", "test-only failure after mirror verification");
            List<Body> bodiesToCheck = F19CollectVerificationBodies(feature, seed, plan.TargetBody);
            SimpleFeatureVerification.VerifyBodiesConsistent(bodiesToCheck);
            string readPlaneTag;
            Dictionary<string, object> definition = F19ReadSimple(state.WorkPart, feature, out readPlaneTag);
            if (!F19DefinitionMatches(plan, definition, readPlaneTag, expectedMode))
            {
                plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal) {
                    { "native_definition", definition },
                    { "expected_mode", expectedMode },
                    { "plane_surface_tag", readPlaneTag }
                };
                throw new M2ModelException("F19_DEFINITION_MISMATCH", "native mirror differs");
            }
            plan.F19Definition = definition;
            plan.F19Geometry = null;
            plan.F19ExpressionsAfter = null;
            plan.BodyFingerprintsAfter = null;
            plan.F18BodyDetailsAfter = null;
            plan.F12CurveInventoryAfter = null;
            plan.BodiesAfter = CaptureM3BodyMeasures(state.WorkPart, F12MassPropertyAccuracy);
            SnapshotResult after = Capture(binding, state);
            plan.SemanticAfter = CanonicalSemanticSnapshot(after.Snapshot);
            plan.GeometryAfter = null;
            plan.HistoryAfter = null;
            SimpleFeatureVerification.RefreshViews(state.WorkPart);
            Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal) {
                { "kind", "create_feature_mirror" },
                { "feature_id", plan.FeatureId },
                { "native_definition", definition },
                { "body_id", definition["body_id"] },
                { "body_ids", definition["body_ids"] },
                { "output_feature_id", definition["output_feature_id"] },
                { "geometry", new Dictionary<string, object>(StringComparer.Ordinal) { { "status", "VERIFIED" }, { "mode", "S01_light" }, { "bodies_consistent", true } } },
                { "model_preservation", new Dictionary<string, object>(StringComparer.Ordinal) { { "status", "VERIFIED" }, { "mode", "S01_light" } } },
                { "verification_mode", "S01_light" },
                { "revision_id", binding.RevisionId }
            };
            plan.Execution = M3Execution("APPLIED", binding.RevisionId, result, null, null);
            return plan.Execution;
        }
        catch (Exception ex)
        {
            Exception failure = ex is V2FeatureMirrorFactory.ReadStateUnknownException
                ? (Exception)new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "mirror builder cleanup failed")
                : ex;
            plan.Execution = RestoreM3State(binding, state, plan, mark, failure);
            return plan.Execution;
        }
        finally { TryDeleteUndoMark(state.Session, mark); }
    }

    private M3VerificationResult VerifyF19FeatureMirrorPlan(M2ModelBinding binding, M3PlanSnapshot prepared, M3PlanState plan)
    {
        if (binding == null || prepared == null || plan == null || plan.FeatureMirrorRequest == null || plan.Execution == null || !String.Equals(plan.Execution.State, "APPLIED", StringComparison.Ordinal))
            return F19MirrorVerificationFailure(binding == null ? null : binding.RevisionId, "PART_VERIFICATION_FAILED", "fresh mirror verification requires an applied plan");
        BindingState state;
        try { state = RequireState(binding); }
        catch (M2ModelException ex) { return F19MirrorVerificationFailure(binding.RevisionId, ex.Code, ex.Message); }
        string reason;
        if (!Object.ReferenceEquals(state, plan.BindingState) || !IsBindingCurrent(binding, out reason))
            return F19MirrorVerificationFailure(binding.RevisionId, "PART_VERIFICATION_FAILED", "mirror binding changed");
        MirrorFeature feature;
        Feature seed;
        try
        {
            feature = FindFeature(state.WorkPart, plan.FeatureId) as MirrorFeature;
            if (feature == null)
                return F19MirrorVerificationFailure(binding.RevisionId, "PART_VERIFICATION_FAILED", "mirror feature is missing");
            seed = FindFeature(state.WorkPart, plan.FeatureMirrorRequest.SeedFeatureId);
        }
        catch (M2ModelException ex)
        {
            if (String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal)) throw;
            return F19MirrorVerificationFailure(binding.RevisionId, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            M2ModelException unknown = F12AnalysisStateUnknownOrNull(ex, "mirror verification failed");
            if (unknown != null) throw unknown;
            return F19MirrorVerificationFailure(binding.RevisionId, "PART_VERIFICATION_FAILED", ex.Message);
        }
        Body[] featureBodies = SimpleFeatureVerification.GetFeatureBodies(feature);
        List<Body> bodiesToCheck = F19CollectVerificationBodies(feature, seed, plan.TargetBody);
        bool bodiesConsistent = false;
        string bodyError = null;
        try
        {
            SimpleFeatureVerification.VerifyBodiesConsistent(bodiesToCheck);
            bodiesConsistent = true;
        }
        catch (M2ModelException ex)
        {
            bodyError = ex.Message;
        }
        string readPlaneTag;
        Dictionary<string, object> definition;
        try
        {
            definition = F19ReadSimple(state.WorkPart, feature, out readPlaneTag);
        }
        catch (M2ModelException ex)
        {
            if (String.Equals(ex.Code, "M3_ANALYSIS_STATE_UNKNOWN", StringComparison.Ordinal)) throw;
            return F19MirrorVerificationFailure(binding.RevisionId, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            M2ModelException unknown = F12AnalysisStateUnknownOrNull(ex, "mirror reader could not restore model state");
            if (unknown != null) throw unknown;
            return F19MirrorVerificationFailure(binding.RevisionId, "PART_VERIFICATION_FAILED", ex.Message);
        }
        string expectedMode = plan.F19Definition != null && plan.F19Definition.ContainsKey("plane_mode")
            ? plan.F19Definition["plane_mode"] as string
            : (plan.FeatureMirrorRequest.DatumPlaneId == null ? "numeric" : "datum");
        bool native = F19DefinitionMatches(plan, definition, readPlaneTag, expectedMode) &&
            F19DefinitionsEquivalent(plan.F19Definition, definition, expectedMode);
        Capture(binding, state);
        bool revisionCurrent = String.Equals(binding.RevisionId, plan.Execution.RevisionId, StringComparison.Ordinal);
        bool verified = native && bodiesConsistent && revisionCurrent;
        Dictionary<string, object> bodyCheck = new Dictionary<string, object>(StringComparer.Ordinal) {
            { "mode", "S01_light" },
            { "bodies_consistent", bodiesConsistent },
            { "feature_body_count", featureBodies == null ? 0 : featureBodies.Length },
            { "checked_body_count", bodiesToCheck.Count },
            { "body_ids", definition["body_ids"] }
        };
        if (bodyError != null) bodyCheck["body_error"] = bodyError;
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal) {
            { "mirror_definition", VerificationCheck(native ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>(StringComparer.Ordinal) {
                { "mode", "S01_light" }, { "definition_matches", native }, { "native_definition", definition } }) },
            { "mirror_geometry", VerificationCheck(verified ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>(StringComparer.Ordinal) {
                { "mode", "S01_light" }, { "bodies_consistent", bodiesConsistent }, { "definition_matches", native } }) },
            { "model_preservation", VerificationCheck(verified ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>(StringComparer.Ordinal) {
                { "mode", "S01_light" }, { "bodies_consistent", bodiesConsistent }, { "definition_matches", native } }) },
            { "body_effect", VerificationCheck(bodiesConsistent ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>(StringComparer.Ordinal) {
                { "mode", "S01_light" }, { "bodies_consistent", bodiesConsistent }, { "body_id", definition["body_id"] },
                { "body_ids", definition["body_ids"] }, { "output_feature_id", definition["output_feature_id"] } }) },
            { "geometry", VerificationCheck(verified ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>(StringComparer.Ordinal) {
                { "mode", "S01_light" }, { "bodies_consistent", bodiesConsistent }, { "definition_matches", native } }) },
            { "bodies", VerificationCheck(bodiesConsistent ? "VERIFIED" : "MISMATCH", bodyCheck) },
            { "history", VerificationCheck(revisionCurrent ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>(StringComparer.Ordinal) {
                { "mode", "S01_light" }, { "feature_id", plan.FeatureId }, { "feature_exists", true }, { "revision_matches_execute", revisionCurrent } }) },
            { "support_associations", VerificationCheck(verified ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>(StringComparer.Ordinal) {
                { "mode", "S01_light" }, { "definition_matches", native }, { "plane_mode", definition["plane_mode"] }, { "datum_plane_id", definition["datum_plane_id"] } }) }
        };
        return new M3VerificationResult {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = new Dictionary<string, object>(StringComparer.Ordinal) {
                { "kind", "create_feature_mirror" },
                { "feature_id", plan.FeatureId },
                { "native_definition", definition },
                { "body_id", definition["body_id"] },
                { "body_ids", definition["body_ids"] },
                { "output_feature_id", definition["output_feature_id"] },
                { "verification_mode", "S01_light" }
            },
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "S01 light mirror verification failed: feature body consistency, native definition, or revision mismatch."
        };
    }
}
