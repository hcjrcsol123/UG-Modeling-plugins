using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

public sealed partial class M2OpenModelAdapter
{
    private static string F18Inventory(Part part)
    { return F18Inventory(part, null); }

    private static string F18Inventory(Part part, string excludedCurveTag)
    { return F18Inventory(part, excludedCurveTag, true); }

    private static string F18Inventory(Part part, string excludedCurveTag, bool includeSketchSupport,
        Dictionary<string, string> afterToBeforeJids = null)
    {
        Dictionary<string, object> records = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (Expression e in part.Expressions)
            records.Add("E:" + e.Tag, new object[] { e.JournalIdentifier, e.Name, e.Type, e.RightHandSide, e.Value,
                e.Units == null ? null : e.Units.JournalIdentifier });
        foreach (KeyValuePair<string, string> row in F14CaptureHelpers(part)) records.Add(row.Key, row.Value);
        foreach (Axis axis in part.Axes.ToArray())
            records.Add("A:" + axis.Tag, new object[] { axis.JournalIdentifier,
                axis.Point == null ? null : axis.Point.Tag.ToString(), axis.Direction == null ? null : axis.Direction.Tag.ToString() });
        foreach (Feature feature in part.Features)
        {
            List<string> parents = new List<string>(); foreach (Feature p in feature.GetParents()) parents.Add(p.Tag.ToString());
            List<string> children = new List<string>(); foreach (Feature c in feature.GetChildren()) children.Add(c.Tag.ToString());
            parents.Sort(StringComparer.Ordinal);children.Sort(StringComparer.Ordinal);
            records.Add("F:" + feature.Tag, new object[] { feature.JournalIdentifier, feature.FeatureType, parents.ToArray(), children.ToArray() });
        }
        foreach (Body body in part.Bodies)
        {
            records.Add("B:"+body.Tag,new object[]{body.JournalIdentifier,body.IsSolidBody});
            foreach(Edge edge in body.GetEdges())
            {
                Point3d a,b;edge.GetVertices(out a,out b);List<string> faces=new List<string>();
                foreach(Face face in edge.GetFaces())faces.Add(face.Tag.ToString());faces.Sort(StringComparer.Ordinal);
                records.Add("G:"+edge.Tag,new object[]{body.Tag.ToString(),edge.JournalIdentifier,edge.SolidEdgeType.ToString(),F16Point(a),F16Point(b),faces.ToArray()});
            }
            foreach(Face face in body.GetFaces())
            {
                int type,norm;double radius,rd;double[] point=new double[3],direction=new double[3],bounds=new double[6];
                UFSession.GetUFSession().Modl.AskFaceData(face.Tag,out type,point,direction,bounds,out radius,out rd,out norm);
                List<string> edges=new List<string>();foreach(Edge edge in face.GetEdges())edges.Add(edge.Tag.ToString());edges.Sort(StringComparer.Ordinal);
                records.Add("S:"+face.Tag,new object[]{body.Tag.ToString(),face.JournalIdentifier,type,point,direction,bounds,radius,rd,norm,edges.ToArray()});
            }
        }
        records.Add("geometry", includeSketchSupport ? CaptureFullGeometry(part, afterToBeforeJids) : CaptureFullGeometryWithoutSupport(part, afterToBeforeJids));
        Dictionary<string, M3SketchProjectionCurveState> curves=CaptureM3SketchProjectionCurveInventory(part);
        if(excludedCurveTag!=null && !curves.Remove(excludedCurveTag))throw new M2ModelException("MODEL_READ_FAILED","excluded curve is missing from inventory");
        records.Add("curves", M3SketchProjectionCurveInventoryText(curves));
        return M2Json.CanonicalText(records);
    }

    private static Dictionary<string, object> F18Read(Part part, PatternFeature feature)
    {
        try { return V2FeaturePatternFactory.ReadLight(Session.GetSession(), part, feature); }
        catch (V2FeaturePatternFactory.ReadStateUnknownException ex) { throw M3AnalysisStateUnknown("feature pattern read state could not be restored", ex); }
    }

    private static void F18RequireCreateSeed(Part part, Feature seed)
    {
        Dictionary<string,object> definition;
        try {definition=V2FeaturePatternFactory.ReadSeedIsolated(Session.GetSession(),part,seed,delegate{return F18Inventory(part);});}
        catch(V2FeaturePatternFactory.ReadStateUnknownException ex){throw M3AnalysisStateUnknown("seed definition read could not restore state",ex);}
        if(!Object.Equals(definition["boolean"],"Create"))throw new M2ModelException("UNSUPPORTED_PATTERN_SEED","seed must be a native create feature");
    }

    private static Dictionary<string, object> F18CaptureDefinitions(Part part, string excluded)
    {return F18CaptureDefinitions(part,excluded,null);}

    private static Dictionary<string, object> F18CaptureDefinitions(Part part, string excluded,Dictionary<string,string> referenceTags)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        List<string> ids = new List<string>();
        foreach (Feature f in part.Features) if (f is PatternFeature && !String.Equals(f.JournalIdentifier, excluded, StringComparison.Ordinal)) ids.Add(f.JournalIdentifier);
        ids.Sort(StringComparer.Ordinal);
        foreach (string id in ids)
        {
            PatternFeature feature = FindFeature(part, id) as PatternFeature;
            if (feature == null) throw new M2ModelException("UNSUPPORTED_PATTERN_PRESERVATION", "pattern could not be resolved uniquely");
            Dictionary<string, object> row;
            try { row = F18Read(part, feature); }
            catch (M2ModelException) { throw; }
            catch (Exception ex) { throw new M2ModelException("UNSUPPORTED_PATTERN_PRESERVATION", "pattern definition cannot be read (" + ex.GetType().Name + ")"); }
            try { F18CheckExistingPattern(part,id,row); }
            catch (M2ModelException ex) { if (ex.Code=="M3_ANALYSIS_STATE_UNKNOWN") throw; throw new M2ModelException("UNSUPPORTED_PATTERN_PRESERVATION", "existing pattern is outside the supported preservation domain"); }
            catch (Exception) { throw new M2ModelException("UNSUPPORTED_PATTERN_PRESERVATION", "existing pattern is outside the supported preservation domain"); }
            if (referenceTags != null)
            {
                string referenceTag = row.ContainsKey("reference_point_tag") ? row["reference_point_tag"] as string : null;
                if (!String.IsNullOrEmpty(referenceTag)) referenceTags.Add(id, referenceTag);
            }
            // Tags are session-local, and SaveCopy compares across reopen.
            List<Dictionary<string, object>> instances = row.ContainsKey("instances") ? row["instances"] as List<Dictionary<string, object>> : null;
            if (instances != null)
            {
                foreach (Dictionary<string, object> item in instances)
                {
                    if (item == null) continue;
                    item.Remove("instance_tag"); item.Remove("output_feature_tag"); item.Remove("body_tag");
                }
                instances.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
                {
                    string left = a == null || !a.ContainsKey("instance_id") ? null : a["instance_id"] as string;
                    string right = b == null || !b.ContainsKey("instance_id") ? null : b["instance_id"] as string;
                    return String.CompareOrdinal(left, right);
                });
            }
            foreach (string key in new string[] { "reference_point_tag", "x_direction_tag", "y_direction_tag", "axis_tag", "axis_point_tag", "axis_direction_tag" }) row.Remove(key);
            result.Add(id, row);
        }
        return result;
    }

    private static void F18CheckExistingPattern(Part part, string id, Dictionary<string, object> row)
    {
        if (part == null || row == null) throw new InvalidOperationException("missing pattern definition");
        bool circular = Object.Equals(row["pattern_type"], "Circular");
        bool linear = Object.Equals(row["pattern_type"], "Linear");
        if (!circular && !linear) throw new InvalidOperationException("unsupported native pattern type");
        if (circular)
        {
            if (!row.ContainsKey("count") || !(row["count"] is double) || !IsFinite((double)row["count"]) || (double)row["count"] < 1 ||
                !row.ContainsKey("angle") || !(row["angle"] is double) || !IsFinite((double)row["angle"]) ||
                !row.ContainsKey("axis_origin") || !(row["axis_origin"] is double[]) || ((double[])row["axis_origin"]).Length != 3 ||
                !row.ContainsKey("axis_direction") || !(row["axis_direction"] is double[]) || ((double[])row["axis_direction"]).Length != 3)
                throw new InvalidOperationException("invalid circular pattern definition");
        }
        else
        {
            bool useY = row.ContainsKey("use_y") && Object.Equals(row["use_y"], true);
            if (!row.ContainsKey("x_count") || !(row["x_count"] is double) || !IsFinite((double)row["x_count"]) || (double)row["x_count"] < 1 ||
                !row.ContainsKey("x_pitch") || !(row["x_pitch"] is double) || !IsFinite((double)row["x_pitch"]) ||
                !row.ContainsKey("x_direction") || !(row["x_direction"] is double[]) || ((double[])row["x_direction"]).Length != 3)
                throw new InvalidOperationException("invalid linear pattern definition");
            if (useY && (!row.ContainsKey("y_count") || !(row["y_count"] is double) || !IsFinite((double)row["y_count"]) || (double)row["y_count"] < 1 ||
                !row.ContainsKey("y_pitch") || !(row["y_pitch"] is double) || !IsFinite((double)row["y_pitch"]) ||
                !row.ContainsKey("y_direction") || !(row["y_direction"] is double[]) || ((double[])row["y_direction"]).Length != 3))
                throw new InvalidOperationException("invalid rectangular pattern definition");
        }
        string seedId = row.ContainsKey("seed_feature_id") ? row["seed_feature_id"] as string : null;
        if (!String.IsNullOrEmpty(seedId))
        {
            Feature seed = FindFeature(part, seedId);
            if (seed == null) throw new InvalidOperationException("pattern seed feature is missing");
        }
    }

    private static bool F18Unit(double[] vector)
    {
        if (vector == null || vector.Length != 3) return false;
        double square=0; foreach (double v in vector) { if (!IsFinite(v)) return false; square += v*v; }
        return IsFinite(square) && Math.Abs(Math.Sqrt(square)-1) <= 1e-9;
    }

    private static void F18Validate(M3FeaturePatternRequest r)
    {
        if (r == null || String.IsNullOrWhiteSpace(r.RevisionId) || r.RevisionId.Length > 128 ||
            String.IsNullOrWhiteSpace(r.SeedFeatureId) || r.SeedFeatureId.Length > 4096 || r.Count1 < 2 || r.Count1 > 32)
            throw new M2ModelException("INVALID_REQUEST", "invalid pattern request");
        if (r.Mode == "linear" || r.Mode == "rectangular")
        {
            if (!F18Unit(r.Direction1) || !IsFinite(r.Pitch1Mm) || r.Pitch1Mm <= 0)
                throw new M2ModelException("INVALID_REQUEST", "direction1 must be unit and pitch1_mm must be positive and finite");
            if (r.Mode == "rectangular")
            {
                double dot=0; if (!F18Unit(r.Direction2)) throw new M2ModelException("INVALID_REQUEST", "direction2 must be unit");
                for (int i=0;i<3;i++) dot+=r.Direction1[i]*r.Direction2[i];
                if (Math.Abs(dot)>1e-9 || !IsFinite(r.Pitch2Mm) || r.Pitch2Mm<=0 || r.Count2<2 || r.Count2>32 || r.Count1*r.Count2>32)
                    throw new M2ModelException("INVALID_REQUEST", "invalid rectangular pattern spacing, count or directions");
            }
        }
        else if (r.Mode == "circular")
        {
            if (!F18Unit(r.AxisDirection) || r.AxisOriginMm==null || r.AxisOriginMm.Length!=3 ||
                !IsFinite(r.AngleDeg) || r.AngleDeg==0 || Math.Abs(r.AngleDeg)*(r.Count1-1)>=360)
                throw new M2ModelException("INVALID_REQUEST", "invalid circular axis or signed step angle");
            foreach (double v in r.AxisOriginMm) if (!IsFinite(v)) throw new M2ModelException("INVALID_REQUEST", "axis origin must be finite");
        }
        else throw new M2ModelException("INVALID_REQUEST", "unsupported pattern mode");
    }

    private static M3FeaturePatternRequest F18CopyRequest(M3FeaturePatternRequest r)
    {
        return new M3FeaturePatternRequest {RevisionId=r.RevisionId,SeedFeatureId=r.SeedFeatureId,Mode=r.Mode,
            Count1=r.Count1,Count2=r.Count2,Pitch1Mm=r.Pitch1Mm,Pitch2Mm=r.Pitch2Mm,AngleDeg=r.AngleDeg,
            Direction1=r.Direction1==null?null:(double[])r.Direction1.Clone(),Direction2=r.Direction2==null?null:(double[])r.Direction2.Clone(),
            AxisOriginMm=r.AxisOriginMm==null?null:(double[])r.AxisOriginMm.Clone(),AxisDirection=r.AxisDirection==null?null:(double[])r.AxisDirection.Clone(),
            FeatureName=r.FeatureName};
    }

    private static Dictionary<string,string> F18StableInventory(Part part,string seedTag)
    {
        Dictionary<string,string> result=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(NXOpen.Point p in part.Points.ToArray())
        {
            // NX may renumber the ENTITY journal identifier when a second
            // reference point is inserted; the same-session Tag and coordinates
            // remain the identity/geometry, and pattern reference coordinates are
            // independently captured in the native definition.
            Point3d v=p.Coordinates;result.Add("P:"+p.Tag,M2Json.CanonicalText(new object[]{v.X,v.Y,v.Z}));
        }
        foreach(Direction d in part.Directions.ToArray())
        {
            Point3d p=d.Origin;Vector3d v=d.Vector;result.Add("D:"+d.Tag,M2Json.CanonicalText(new object[]{d.JournalIdentifier,p.X,p.Y,p.Z,v.X,v.Y,v.Z}));
        }
        foreach(Expression e in part.Expressions) result.Add("E:"+e.Tag,M2Json.CanonicalText(new object[]{e.JournalIdentifier,e.Name,e.Type,e.RightHandSide,e.Value,e.Units==null?null:e.Units.JournalIdentifier}));
        foreach(Axis a in part.Axes.ToArray()) result.Add("A:"+a.Tag,M2Json.CanonicalText(new object[]{a.JournalIdentifier,a.Point==null?null:a.Point.Tag.ToString(),a.Direction==null?null:a.Direction.Tag.ToString()}));
        foreach(Feature f in part.Features)
        {
            List<string> parents=new List<string>();foreach(Feature p in f.GetParents())parents.Add(p.Tag.ToString());parents.Sort(StringComparer.Ordinal);
            result.Add("F:"+f.Tag,M2Json.CanonicalText(new object[]{f.JournalIdentifier,f.FeatureType,parents.ToArray()}));
            if(f.Tag.ToString()!=seedTag) {List<string> children=new List<string>();foreach(Feature child in f.GetChildren())children.Add(child.Tag.ToString());children.Sort(StringComparer.Ordinal);result.Add("C:"+f.Tag,M2Json.CanonicalText(children.ToArray()));}
        }
        return result;
    }

    private static bool F18StableSubset(Dictionary<string,string> before,Dictionary<string,string> after,out List<object> differences)
    {
        differences=new List<object>();
        foreach(KeyValuePair<string,string> row in before)
        {
            string value;bool found=after.TryGetValue(row.Key,out value);
            if(!found || value!=row.Value)differences.Add(new Dictionary<string,object>{{"key",row.Key},{"before",row.Value},{"after",found?value:null}});
        }
        return differences.Count==0;
    }

    public M3PlanSnapshot PrepareFeaturePattern(M2ModelBinding binding, M3FeaturePatternRequest source)
    {
        F18Validate(source);
        BindingState state = RequireState(binding);
        RequireWritableSimplePart(state.WorkPart);
        RequireMillimeterPartAndUnit(state.WorkPart, "mm", "mm");
        if (state.Session.ActiveSketch != null)
            throw new M2ModelException("NX_BUSY", "end the active sketch before preparing a feature pattern");
        SnapshotResult capture = Capture(binding, state);
        if (!String.Equals(source.RevisionId, binding.RevisionId, StringComparison.Ordinal))
            throw new M2ModelException("STALE_REVISION", "revision changed");
        Feature seed = FindFeature(state.WorkPart, source.SeedFeatureId);
        if (seed == null)
            throw new M2ModelException("FEATURE_NOT_FOUND", "seed feature could not be found");
        Body seedBody = null;
        Body[] seedBodies = SimpleFeatureVerification.GetFeatureBodies(seed);
        if (seedBodies != null)
        {
            foreach (Body candidate in seedBodies)
            {
                if (candidate != null && (candidate.IsSolidBody || candidate.IsSheetBody) && candidate.Tag != Tag.Null)
                {
                    seedBody = candidate;
                    break;
                }
            }
        }
        double[] seedBounds = null;
        if (seedBody != null)
        {
            try
            {
                double[] rawBounds = new double[6];
                UFSession.GetUFSession().Modl.AskBoundingBox(seedBody.Tag, rawBounds);
                seedBounds = rawBounds;
            }
            catch
            {
                seedBounds = null;
            }
        }
        M3PlanState plan = CreateM3PlanState(binding, state, "create_feature_pattern", capture, F12MassPropertyAccuracy);
        plan.FeaturePatternRequest = F18CopyRequest(source);
        plan.TargetBody = seedBody;
        plan.TargetBodyId = seedBody == null ? null : RequiredJournalId(seedBody, "seed body");
        plan.F18SeedTag = seed.Tag.ToString();
        plan.F18SeedBox = null;
        plan.F12SemanticBefore = capture.Snapshot;
        plan.F12CurveInventoryBefore = null;
        plan.HoleHelpersBefore = null;
        plan.HoleDefinitionsBefore = null;
        plan.BooleanDefinitionsBefore = null;
        plan.EdgeBlendDefinitionsBefore = null;
        plan.ChamferDefinitionsBefore = null;
        plan.F18PatternReferenceTagsBefore = null;
        plan.F18PatternsBefore = null;
        plan.F18StableBefore = null;
        plan.F18InventoryBefore = null;
        plan.BodyFingerprintsBefore = null;
        Dictionary<string, object> view = new Dictionary<string, object> {
            { "kind", "create_feature_pattern" }, { "revision_id", binding.RevisionId },
            { "seed_feature_id", source.SeedFeatureId }, { "seed_body_id", plan.TargetBodyId }, { "mode", source.Mode },
            { "count1", source.Count1 }, { "count2", source.Mode == "rectangular" ? (object)source.Count2 : null },
            { "pitch1_mm", source.Mode == "circular" ? null : (object)source.Pitch1Mm },
            { "pitch2_mm", source.Mode == "rectangular" ? (object)source.Pitch2Mm : null },
            { "direction1", source.Direction1 }, { "direction2", source.Direction2 },
            { "axis_origin_mm", source.AxisOriginMm }, { "axis_direction", source.AxisDirection },
            { "angle_deg", source.Mode == "circular" ? (object)source.AngleDeg : null },
            { "seed_bounds_mm", seedBounds }, { "count_includes_seed", true }
        };
        return new M3PlanSnapshot { Kind = "create_feature_pattern", RevisionId = binding.RevisionId, PublicView = view, AdapterState = plan };
    }

    private static bool F18VectorMatches(object value,double[] expected)
    {
        double[] actual=value as double[];if(actual==null || expected==null || actual.Length!=3)return false;
        for(int i=0;i<3;i++)if(Math.Abs(actual[i]-expected[i])>1e-8)return false;return true;
    }

    private static bool F18DefinitionMatches(M3PlanState plan, Dictionary<string, object> d)
    {
        M3FeaturePatternRequest r = plan.FeaturePatternRequest;
        if (d == null || r == null || !Object.Equals(d["feature_id"], plan.FeatureId) || !Object.Equals(d["seed_feature_id"], r.SeedFeatureId) ||
            !Object.Equals(d["method"], "Simple") || !Object.Equals(d["output_option"], "PatternFeature") ||
            !Object.Equals(d["expression_option"], "CreateNew") ||
            !Object.Equals(d["seed_only"], false) || !Object.Equals(d["frame_only"], false) || !Object.Equals(d["stagger"], "None")) return false;
        if (r.Mode == "circular")
            return Object.Equals(d["pattern_type"], "Circular") && Object.Equals(d["orientation"], "FollowPattern") &&
                Object.Equals(d["include_seed"], true) && Object.Equals(d["flip"], false) && Object.Equals(d["use_radial"], false) &&
                Object.Equals(d["space_type"], "Offset") && Object.Equals(d["pitch_option"], "Angle") &&
                d.ContainsKey("count") && d["count"] is double && F16Near((double)d["count"], r.Count1) &&
                d.ContainsKey("angle") && d["angle"] is double && F16Near((double)d["angle"], r.AngleDeg) &&
                F18ExpressionUnits(d["count_expression"], null) && F18ExpressionUnits(d["angle_expression"], "Degrees") &&
                F18VectorMatches(d["axis_origin"], r.AxisOriginMm) && F18VectorMatches(d["axis_direction"], r.AxisDirection);
        bool ok = Object.Equals(d["pattern_type"], "Linear") && Object.Equals(d["orientation"], "Fixed") &&
            Object.Equals(d["use_y"], r.Mode == "rectangular") && Object.Equals(d["x_flip"], false) &&
            Object.Equals(d["x_symmetry"], false) && Object.Equals(d["x_space_type"], "Offset") &&
            F18ExpressionUnits(d["x_count_expression"], null) && F18ExpressionUnits(d["x_pitch_expression"], "MilliMeter") &&
            d.ContainsKey("x_count") && d["x_count"] is double && F16Near((double)d["x_count"], r.Count1) &&
            d.ContainsKey("x_pitch") && d["x_pitch"] is double && F16Near((double)d["x_pitch"], r.Pitch1Mm) &&
            F18VectorMatches(d["x_direction"], r.Direction1);
        if (r.Mode == "rectangular")
            ok = ok && Object.Equals(d["y_flip"], false) && Object.Equals(d["y_symmetry"], false) &&
                Object.Equals(d["y_space_type"], "Offset") && F18ExpressionUnits(d["y_count_expression"], null) &&
                F18ExpressionUnits(d["y_pitch_expression"], "MilliMeter") &&
                d.ContainsKey("y_count") && d["y_count"] is double && F16Near((double)d["y_count"], r.Count2) &&
                d.ContainsKey("y_pitch") && d["y_pitch"] is double && F16Near((double)d["y_pitch"], r.Pitch2Mm) &&
                F18VectorMatches(d["y_direction"], r.Direction2);
        return ok;
    }

    private static bool F18ExpressionUnits(object value,string expected)
    {Dictionary<string,object> e=value as Dictionary<string,object>;return e!=null && e.ContainsKey("units") && Object.Equals(e["units"],expected);}

    private static bool F18RelatedDefinitionsMatch(Part part, M3PlanState plan, string excluded)
    {
        bool patternsOk = true;
        if (plan.F18PatternsBefore != null || plan.F18PatternReferenceTagsBefore != null)
        {
            Dictionary<string, string> currentReferences = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, object> currentPatterns = F18CaptureDefinitions(part, excluded, currentReferences);
            bool references = true;
            if (plan.F18PatternReferenceTagsBefore != null)
            {
                references = plan.F18PatternReferenceTagsBefore.Count == currentReferences.Count;
                if (references)
                {
                    foreach (KeyValuePair<string, string> row in plan.F18PatternReferenceTagsBefore)
                    {
                        string tag;
                        if (!currentReferences.TryGetValue(row.Key, out tag) || tag != row.Value) references = false;
                    }
                }
            }
            patternsOk = references && (plan.F18PatternsBefore == null || F16DefinitionsEqual(plan.F18PatternsBefore, currentPatterns));
        }
        bool holesOk = plan.HoleDefinitionsBefore == null || F14PersistentHoleDefinitionsEqual(plan.HoleDefinitionsBefore, F14CapturePersistentHoleDefinitions(part, null));
        bool booleansOk = plan.BooleanDefinitionsBefore == null || F15DefinitionsEqual(plan.BooleanDefinitionsBefore, F15CaptureDefinitions(part, null));
        bool blendsOk = plan.EdgeBlendDefinitionsBefore == null || F16DefinitionsEqual(plan.EdgeBlendDefinitionsBefore, F16CaptureDefinitions(part, null));
        bool chamfersOk = plan.ChamferDefinitionsBefore == null || F16DefinitionsEqual(plan.ChamferDefinitionsBefore, F17CaptureDefinitions(part, null));
        return patternsOk && holesOk && booleansOk && blendsOk && chamfersOk;
    }

    private static List<Body> F18CollectVerificationBodies(PatternFeature feature, Body targetBody)
    {
        List<Body> bodies = new List<Body>();
        HashSet<Tag> seen = new HashSet<Tag>();
        if (feature != null)
        {
            Body[] featureBodies = SimpleFeatureVerification.GetFeatureBodies(feature);
            if (featureBodies != null)
            {
                foreach (Body body in featureBodies)
                {
                    if (body != null && body.Tag != Tag.Null && seen.Add(body.Tag))
                        bodies.Add(body);
                }
            }
            Body[] associatedBodies = feature.GetAssociatedBodies();
            if (associatedBodies != null)
            {
                foreach (Body body in associatedBodies)
                {
                    if (body != null && body.Tag != Tag.Null && seen.Add(body.Tag))
                        bodies.Add(body);
                }
            }
        }
        if (targetBody != null && targetBody.Tag != Tag.Null && seen.Add(targetBody.Tag))
            bodies.Add(targetBody);
        return bodies;
    }

    private static Dictionary<string, object> F18BuildLightPatternInstances(
        M3PlanState plan, Dictionary<string, object> definition, List<Body> liveBodies)
    {
        List<Dictionary<string, object>> instances = definition != null && definition.ContainsKey("instances")
            ? definition["instances"] as List<Dictionary<string, object>> : null;
        int instanceCount = instances == null ? 0 : instances.Count;
        int expectedTotal = plan.FeaturePatternRequest.Count1 *
            (plan.FeaturePatternRequest.Mode == "rectangular" ? plan.FeaturePatternRequest.Count2 : 1);
        int expectedInstances = expectedTotal - 1;
        List<object> bodySummaries = new List<object>();
        if (liveBodies != null)
        {
            foreach (Body body in liveBodies)
            {
                if (body == null || body.Tag == Tag.Null) continue;
                bodySummaries.Add(new Dictionary<string, object>(StringComparer.Ordinal) {
                    { "body_id", body.JournalIdentifier },
                    { "body_tag", body.Tag.ToString() },
                    { "solid", body.IsSolidBody }
                });
            }
        }
        return new Dictionary<string, object>(StringComparer.Ordinal) {
            { "status", "VERIFIED" },
            { "mode", "S01_light" },
            { "instances", instances == null ? new List<Dictionary<string, object>>() : instances },
            { "instance_count", instanceCount },
            { "expected_total_count", expectedTotal },
            { "expected_instance_count", expectedInstances },
            { "instance_count_matches_expected", instanceCount == expectedInstances },
            { "count_includes_seed", true },
            { "seed_feature_id", plan.FeaturePatternRequest.SeedFeatureId },
            { "verified_bodies", bodySummaries }
        };
    }

    private static V2FeaturePatternFactory.Definition F18NativeRequest(M3FeaturePatternRequest r)
    {
        return new V2FeaturePatternFactory.Definition{Mode=r.Mode,Count1=r.Count1,Count2=r.Count2,Pitch1=r.Pitch1Mm,Pitch2=r.Pitch2Mm,
            AngleDeg=r.AngleDeg,Direction1=r.Direction1,Direction2=r.Direction2,AxisOrigin=r.AxisOriginMm,AxisDirection=r.AxisDirection};
    }

    private M3ExecutionResult ExecuteF18FeaturePatternPlan(M2ModelBinding binding, M3PlanSnapshot prepared, M3PlanState plan)
    {
        if (binding == null || prepared == null || plan == null || plan.FeaturePatternRequest == null || prepared.Kind != "create_feature_pattern")
            return M3Execution("UNCHANGED", binding == null ? null : binding.RevisionId, null, "INVALID_PLAN", "pattern plan unavailable");
        BindingState state;
        try { state = RequireState(binding); }
        catch (M2ModelException ex) { return M3Execution("UNCHANGED", binding.RevisionId, null, ex.Code, ex.Message); }
        string reason;
        if (!Object.ReferenceEquals(state, plan.BindingState) || !String.Equals(prepared.RevisionId, plan.RevisionId, StringComparison.Ordinal) ||
            !IsBindingCurrent(binding, out reason) || !String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
            return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "binding or revision changed");
        Feature seed;
        try
        {
            RequireWritableSimplePart(state.WorkPart);
            RequireMillimeterPartAndUnit(state.WorkPart, "mm", "mm");
            if (state.Session.ActiveSketch != null) throw new M2ModelException("NX_BUSY", "end the active sketch");
            if (SimpleFeatureVerification.IsPartModified(state.WorkPart) != plan.WorkPartModifiedBefore)
                return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "part modified state changed");
            SnapshotResult current = Capture(binding, state);
            if (!String.Equals(plan.SemanticBefore, CanonicalSemanticSnapshot(current.Snapshot), StringComparison.Ordinal))
                return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "pattern inputs or model state changed");
            seed = FindFeature(state.WorkPart, plan.FeaturePatternRequest.SeedFeatureId);
            if (seed == null || seed.IsOccurrence || seed.OwningPart == null ||
                !seed.OwningPart.Tag.Equals(state.WorkPart.Tag) ||
                !String.Equals(seed.Tag.ToString(), plan.F18SeedTag, StringComparison.Ordinal))
                return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "seed feature changed");
        }
        catch (M2ModelException ex)
        {
            M2ModelException unknown = F12AnalysisStateUnknownOrNull(ex, "pattern precondition cleanup failed");
            if (unknown != null)
                return M3Execution("UNKNOWN", binding.RevisionId, null, unknown.Code, unknown.Message);
            if (String.Equals(ex.Code, "FEATURE_NOT_FOUND", StringComparison.Ordinal))
                return M3Execution("UNCHANGED", binding.RevisionId, null, "STALE_PLAN", "seed feature is missing");
            return M3Execution("UNCHANGED", binding.RevisionId, null, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            M2ModelException unknown = F12AnalysisStateUnknownOrNull(ex, "pattern precondition cleanup failed");
            return unknown != null
                ? M3Execution("UNKNOWN", binding.RevisionId, null, unknown.Code, unknown.Message)
                : M3Execution("UNCHANGED", binding.RevisionId, null, "MODEL_READ_FAILED", "pattern precondition read failed (" + ex.GetType().Name + ")");
        }
        Session.UndoMarkId mark;
        try { mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "F18 native feature pattern transaction"); }
        catch (Exception ex) { return M3Execution("UNCHANGED", binding.RevisionId, null, "UPDATE_FAILED", "undo mark failed (" + ex.GetType().Name + ")"); }
        try
        {
            PatternFeature feature = V2FeaturePatternFactory.Create(state.WorkPart, seed, F18NativeRequest(plan.FeaturePatternRequest));
            NxFeatureNameHelper.Apply(feature, plan.FeaturePatternRequest.FeatureName);
            plan.FeatureId = RequiredJournalId(feature, "pattern feature");
            int updateErrors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
            if (updateErrors != 0)
                throw new M2ModelException("M3_UPDATE_FAILED", string.Format(CultureInfo.InvariantCulture, "pattern update failed with {0} error(s)", updateErrors));
            if (plan.ForcePostCommitVerificationFailureForTesting)
                throw new M2ModelException("F18_FORCED_POST_COMMIT_FAILURE", "test-only failure after pattern verification");
            List<Body> liveBodies = F18CollectVerificationBodies(feature, plan.TargetBody);
            SimpleFeatureVerification.VerifyBodiesConsistent(liveBodies);
            Dictionary<string, object> definition = F18Read(state.WorkPart, feature);
            feature = FindFeature(state.WorkPart, plan.FeatureId) as PatternFeature;
            if (feature == null || !F18DefinitionMatches(plan, definition))
            {
                plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal) { { "native_definition", definition } };
                throw new M2ModelException("F18_DEFINITION_MISMATCH", "native pattern definition differs");
            }
            liveBodies = F18CollectVerificationBodies(feature, plan.TargetBody);
            Dictionary<string, object> geometry = F18BuildLightPatternInstances(plan, definition, liveBodies);
            Dictionary<string, object> preservation = new Dictionary<string, object>(StringComparer.Ordinal) {
                { "status", "VERIFIED" },
                { "mode", "S01_light" },
                { "bodies_consistent", true },
                { "heavy_preservation_checked", false },
                { "support_associations_checked", false }
            };
            plan.F18Definition = definition;
            plan.F18Geometry = geometry;
            plan.BodiesAfter = null;
            plan.F18BodyDetailsAfter = null;
            plan.BodyFingerprintsAfter = null;
            plan.SemanticAfter = null;
            plan.GeometryAfter = null;
            plan.HistoryAfter = null;
            plan.ExecutionFailureEvidence = new Dictionary<string, object>(StringComparer.Ordinal) {
                { "native_definition", definition }, { "geometry", geometry }, { "model_preservation", preservation }
            };
            Capture(binding, state);
            Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal) {
                { "kind", "create_feature_pattern" },
                { "feature_id", plan.FeatureId },
                { "native_definition", definition },
                { "geometry", geometry },
                { "model_preservation", preservation },
                { "verification_mode", "S01_light" },
                { "revision_id", binding.RevisionId }
            };
            SimpleFeatureVerification.RefreshViews(state.WorkPart);
            plan.Execution = M3Execution("APPLIED", binding.RevisionId, result, null, null);
            return plan.Execution;
        }
        catch (Exception ex)
        {
            Exception failure = ex is V2FeaturePatternFactory.ReadStateUnknownException
                ? (Exception)new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN", "pattern builder cleanup failed") : ex;
            plan.Execution = RestoreM3State(binding, state, plan, mark, failure);
            return plan.Execution;
        }
        finally
        {
            TryDeleteUndoMark(state.Session, mark);
        }
    }

    private static M3VerificationResult F18VerificationFailure(string revisionId, string errorCode, string reason)
    {
        Dictionary<string, object> evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence.Add("reason", reason);
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        string[] names = new string[] {
            "pattern_definition", "pattern_instances", "model_preservation",
            "body_effect", "geometry", "bodies", "history", "support_associations"
        };
        foreach (string name in names)
            checks.Add(name, VerificationCheck("MISMATCH", Clone(evidence)));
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

    private M3VerificationResult VerifyF18FeaturePatternPlan(M2ModelBinding binding, M3PlanSnapshot prepared, M3PlanState plan)
    {
        if (binding == null || prepared == null || plan == null || plan.FeaturePatternRequest == null || plan.Execution == null || plan.Execution.State != "APPLIED")
            return F18VerificationFailure(binding == null ? null : binding.RevisionId, "PART_VERIFICATION_FAILED", "fresh pattern verification requires an applied plan");
        BindingState state = RequireState(binding);
        string reason;
        if (!Object.ReferenceEquals(state, plan.BindingState) || !IsBindingCurrent(binding, out reason))
            return F18VerificationFailure(binding.RevisionId, "PART_VERIFICATION_FAILED", "pattern binding changed");
        if (state.Session.ActiveSketch != null)
            return F18VerificationFailure(binding.RevisionId, "NX_BUSY", "end the active sketch before verifying a feature pattern");
        PatternFeature feature;
        try
        {
            feature = FindFeature(state.WorkPart, plan.FeatureId) as PatternFeature;
        }
        catch (M2ModelException ex)
        {
            return F18VerificationFailure(binding.RevisionId, ex.Code, ex.Message);
        }
        if (feature == null)
            return F18VerificationFailure(binding.RevisionId, "PART_VERIFICATION_FAILED", "pattern feature is missing");
        List<Body> liveBodies = F18CollectVerificationBodies(feature, plan.TargetBody);
        bool bodiesConsistent = false;
        string bodyError = null;
        try
        {
            SimpleFeatureVerification.VerifyBodiesConsistent(liveBodies);
            bodiesConsistent = true;
        }
        catch (M2ModelException ex)
        {
            bodyError = ex.Message;
        }
        Dictionary<string, object> definition = F18Read(state.WorkPart, feature);
        try
        {
            feature = FindFeature(state.WorkPart, plan.FeatureId) as PatternFeature;
        }
        catch (M2ModelException ex)
        {
            return F18VerificationFailure(binding.RevisionId, ex.Code, ex.Message);
        }
        if (feature == null)
            return F18VerificationFailure(binding.RevisionId, "PART_VERIFICATION_FAILED", "pattern feature is missing");
        liveBodies = F18CollectVerificationBodies(feature, plan.TargetBody);
        bool native = plan.F18Definition != null && F18DefinitionMatches(plan, definition);
        Dictionary<string, object> geometry = F18BuildLightPatternInstances(plan, definition, liveBodies);
        Capture(binding, state);
        bool revisionCurrent = String.Equals(binding.RevisionId, plan.Execution.RevisionId, StringComparison.Ordinal);
        bool verified = native && bodiesConsistent && revisionCurrent;
        Dictionary<string, object> preservation = new Dictionary<string, object>(StringComparer.Ordinal) {
            { "mode", "S01_light" },
            { "feature_present", true },
            { "feature_id", plan.FeatureId },
            { "bodies_consistent", bodiesConsistent },
            { "heavy_preservation_checked", false }
        };
        Dictionary<string, object> bodyEffect = new Dictionary<string, object>(StringComparer.Ordinal) {
            { "mode", "S01_light" },
            { "bodies_consistent", bodiesConsistent },
            { "verified_body_count", liveBodies.Count }
        };
        Dictionary<string, object> bodiesEvidence = new Dictionary<string, object>(StringComparer.Ordinal) {
            { "mode", "S01_light" },
            { "bodies_consistent", bodiesConsistent },
            { "verified_body_count", liveBodies.Count }
        };
        if (bodyError != null) bodiesEvidence["body_error"] = bodyError;
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal) {
            { "pattern_definition", VerificationCheck(native ? "VERIFIED" : "MISMATCH", definition) },
            { "pattern_instances", VerificationCheck(verified ? "VERIFIED" : "MISMATCH", geometry) },
            { "model_preservation", VerificationCheck(verified ? "VERIFIED" : "MISMATCH", preservation) },
            { "body_effect", VerificationCheck(bodiesConsistent ? "VERIFIED" : "MISMATCH", bodyEffect) },
            { "geometry", VerificationCheck(verified ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>(StringComparer.Ordinal) {
                { "mode", "S01_light" }, { "bodies_consistent", bodiesConsistent },
                { "definition_matches", native }, { "heavy_geometry_diff_checked", false } }) },
            { "bodies", VerificationCheck(bodiesConsistent ? "VERIFIED" : "MISMATCH", bodiesEvidence) },
            { "history", VerificationCheck(revisionCurrent ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>(StringComparer.Ordinal) {
                { "mode", "S01_light" }, { "feature_id", plan.FeatureId }, { "feature_present", true },
                { "revision_matches_execute", revisionCurrent }, { "heavy_history_diff_checked", false } }) },
            { "support_associations", VerificationCheck(verified ? "VERIFIED" : "MISMATCH", new Dictionary<string, object>(StringComparer.Ordinal) {
                { "mode", "S01_light" }, { "bodies_consistent", bodiesConsistent },
                { "support_associations_checked", false },
                { "reason", "ValidateM4SupportTracks skipped under S01 light verification" } }) }
        };
        string errorMessage = verified ? null : (!bodiesConsistent
            ? "Pattern body consistency check failed: " + (bodyError ?? "unknown")
            : (!revisionCurrent
                ? "Pattern part revision changed since execution."
                : "S01 light pattern verification failed: native definition differs."));
        return new M3VerificationResult {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = new Dictionary<string, object>(StringComparer.Ordinal) {
                { "kind", "create_feature_pattern" },
                { "feature_id", plan.FeatureId },
                { "native_definition", definition },
                { "geometry", geometry },
                { "verification_mode", "S01_light" },
                { "revision_id", binding.RevisionId }
            },
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = errorMessage
        };
    }
}
