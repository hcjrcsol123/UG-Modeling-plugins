using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

// UG11 inventory primitives for the future native model adapter. This class is
// not a model adapter and is not called by the transport-only build. A caller
// must first establish the existing ownership, identity and revision contract.
internal static class Ug11NativeInventory
{
    internal static List<object> Bodies(Part part)
    {
        if (part.PartUnits != BasePart.Units.Millimeters)
            throw new M2ModelException("UNSUPPORTED_UNITS", "UG11 inventory currently requires a millimeter work part");
        List<Dictionary<string, object>> records = new List<Dictionary<string, object>>();
        Body[] rawBodies = part.Bodies.ToArray();
        if (rawBodies == null) return new List<object>();
        foreach (Body body in rawBodies)
        {
            if (body == null || String.IsNullOrEmpty(body.JournalIdentifier))
                continue;
            bool bboxOk = false;
            bool absoluteAligned = false;
            List<object> bbox = null;
            try
            {
                double[] corner = new double[3], distances = new double[3];
                double[,] directions = new double[3, 3];
                UFSession.GetUFSession().Modl.AskBoundingBoxExact(body.Tag, Tag.Null, corner, directions, distances);
                bool aligned = true;
                for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++)
                    if (i == j ? Math.Abs(Math.Abs(directions[i, j]) - 1.0) > 1e-10 : Math.Abs(directions[i, j]) > 1e-10)
                        aligned = false;
                double[] box = { corner[0], corner[1], corner[2], corner[0], corner[1], corner[2] };
                for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++)
                {
                    double delta = directions[i, j] * distances[i];
                    if (delta < 0) box[j] += delta; else box[j + 3] += delta;
                }
                List<object> boxList = new List<object>();
                bool finite = true;
                foreach (double value in box)
                {
                    if (Double.IsNaN(value) || Double.IsInfinity(value)) { finite = false; break; }
                    boxList.Add(value);
                }
                if (finite)
                {
                    bbox = boxList;
                    absoluteAligned = aligned;
                    bboxOk = true;
                }
            }
            catch (Exception)
            {
                bbox = null;
                absoluteAligned = false;
                bboxOk = false;
            }
            object volume = null;
            if (body.IsSolidBody)
            {
                MeasureBodies mass = null;
                try
                {
                    // NX11 documentation specifies area, volume, mass, length, weight.
                    Unit[] units = { part.UnitCollection.FindObject("SquareMilliMeter"), part.UnitCollection.FindObject("CubicMilliMeter"),
                        part.UnitCollection.FindObject("Kilogram"), part.UnitCollection.FindObject("MilliMeter"), part.UnitCollection.FindObject("Newton") };
                    mass = part.MeasureManager.NewMassProperties(units, 0.99, new Body[] { body });
                    if (mass != null && !Double.IsNaN(mass.Volume) && !Double.IsInfinity(mass.Volume))
                        volume = mass.Volume;
                }
                catch (Exception)
                {
                    volume = null;
                }
                finally
                {
                    if (mass != null)
                    {
                        try { mass.Dispose(); }
                        catch (Exception) { }
                    }
                }
            }
            List<object> faces = new List<object>();
            Face[] bodyFaces = null;
            try { bodyFaces = body.GetFaces(); }
            catch (Exception) { bodyFaces = null; }
            if (bodyFaces != null)
            {
                foreach (Face face in bodyFaces)
                {
                    if (face == null || String.IsNullOrEmpty(face.JournalIdentifier))
                        continue;
                    string faceType = "UNKNOWN";
                    try { faceType = face.SolidFaceType.ToString(); }
                    catch (Exception) { }
                    Dictionary<string, object> record = new Dictionary<string, object> { { "journal_id", face.JournalIdentifier },
                        { "tag", face.Tag.ToString() }, { "face_type", faceType } };
                    Ug11PlanarFace plane = null;
                    try { plane = Ug11PlanarFace.Read(face); }
                    catch (Exception) { plane = null; }
                    if (plane != null)
                    {
                        record["normal_world"] = plane.Normal;
                        record["plane_offset_mm"] = plane.Offset;
                        record["bbox_mm"] = plane.Bounds;
                    }
                    faces.Add(record);
                }
            }
            List<object> edges = new List<object>();
            Edge[] bodyEdges = null;
            try { bodyEdges = body.GetEdges(); }
            catch (Exception) { bodyEdges = null; }
            if (bodyEdges != null)
            {
                foreach (Edge edge in bodyEdges)
                {
                    if (edge == null || String.IsNullOrEmpty(edge.JournalIdentifier))
                        continue;
                    string edgeType = "UNKNOWN";
                    try { edgeType = edge.SolidEdgeType.ToString(); }
                    catch (Exception) { }
                    edges.Add(new Dictionary<string, object> { { "journal_id", edge.JournalIdentifier },
                        { "tag", edge.Tag.ToString() }, { "edge_type", edgeType } });
                }
            }
            SortIdentity(faces);
            SortIdentity(edges);
            List<object> edgeIds = new List<object>(edges.Count);
            foreach (Dictionary<string, object> edge in edges) edgeIds.Add(edge["journal_id"]);
            records.Add(new Dictionary<string, object> {
                { "journal_id", body.JournalIdentifier }, { "tag", body.Tag.ToString() },
                { "is_solid", body.IsSolidBody }, { "bbox_mm", bboxOk && absoluteAligned ? (object)bbox : null }, { "volume_mm3", volume },
                { "wcs_box_enclosure_absolute_mm", bbox }, { "bbox_coordinate_system", "absolute_part" },
                { "bbox_status", !bboxOk ? "UNAVAILABLE" : (absoluteAligned ? "WCS_ALIGNED" : "WCS_ROTATED_CONSERVATIVE_ENCLOSURE_ONLY") },
                { "faces", faces }, { "edges", edges }, { "edge_ids", edgeIds },
                { "measurement_status", !bboxOk ? "UNAVAILABLE" : (absoluteAligned ? "MEASURED" : "PARTIAL_ROTATED_WCS") }
            });
        }
        records.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b) {
            int compare = String.CompareOrdinal((string)a["journal_id"], (string)b["journal_id"]);
            return compare != 0 ? compare : String.CompareOrdinal((string)a["tag"], (string)b["tag"]);
        });
        return new List<object>(records.ConvertAll<object>(delegate(Dictionary<string, object> value) { return value; }));
    }

    internal static void SortIdentity(List<object> records)
    {
        records.Sort(delegate(object left, object right) {
            Dictionary<string, object> a = (Dictionary<string, object>)left;
            Dictionary<string, object> b = (Dictionary<string, object>)right;
            int compare = String.CompareOrdinal((string)a["journal_id"], (string)b["journal_id"]);
            object aTag, bTag;
            return compare != 0 || !a.TryGetValue("tag", out aTag) || !b.TryGetValue("tag", out bTag)
                ? compare : String.CompareOrdinal(aTag as string, bTag as string);
        });
    }

    // Legacy helper retained for binary/source compatibility; skips non-planar
    // faces, non-linear edges and unreadable entities instead of throwing.
    internal static Dictionary<string, object> PlanarLinearBodySignature(Body body)
    {
        if (body == null || !body.IsSolidBody || body.IsOccurrence)
            return new Dictionary<string, object> {
                { "journal_id", body == null ? null : body.JournalIdentifier },
                { "tag", body == null ? null : body.Tag.ToString() },
                { "faces", new List<object>() }, { "edges", new List<object>() },
                { "scope", "planar_faces_and_linear_edges_partial" } };
        List<object> faces = new List<object>();
        Face[] bodyFaces = null;
        try { bodyFaces = body.GetFaces(); }
        catch (Exception) { bodyFaces = null; }
        if (bodyFaces != null)
        {
            foreach (Face face in bodyFaces)
            {
                if (face == null || face.SolidFaceType != Face.FaceType.Planar || String.IsNullOrEmpty(face.JournalIdentifier))
                    continue;
                int type, sense;
                double radius, radiusData;
                double[] point = new double[3], normal = new double[3], box = new double[6];
                try
                {
                    UFSession.GetUFSession().Modl.AskFaceData(face.Tag, out type, point, normal, box, out radius, out radiusData, out sense);
                }
                catch (Exception) { continue; }
                if (type != UFConstants.UF_MODL_PLANAR_FACE) continue;
                List<string> edgeIds = new List<string>();
                Edge[] faceEdges = null;
                try { faceEdges = face.GetEdges(); }
                catch (Exception) { faceEdges = null; }
                if (faceEdges != null)
                {
                    foreach (Edge edge in faceEdges)
                    {
                        if (edge == null || String.IsNullOrEmpty(edge.JournalIdentifier)) continue;
                        edgeIds.Add(edge.JournalIdentifier);
                    }
                }
                edgeIds.Sort(StringComparer.Ordinal);
                faces.Add(new Dictionary<string, object> { { "journal_id", face.JournalIdentifier }, { "uf_type", type },
                    { "point", point }, { "normal", normal }, { "box", box }, { "sense", sense }, { "edge_ids", edgeIds } });
            }
        }
        List<object> edges = new List<object>();
        Edge[] bodyEdges = null;
        try { bodyEdges = body.GetEdges(); }
        catch (Exception) { bodyEdges = null; }
        if (bodyEdges != null)
        {
            foreach (Edge edge in bodyEdges)
            {
                if (edge == null || edge.SolidEdgeType != Edge.EdgeType.Linear || String.IsNullOrEmpty(edge.JournalIdentifier))
                    continue;
                Point3d first, second;
                try { edge.GetVertices(out first, out second); }
                catch (Exception) { continue; }
                double[] a = { first.X, first.Y, first.Z }, b = { second.X, second.Y, second.Z };
                if (!IsFinitePoint(a) || !IsFinitePoint(b)) continue;
                if (ComparePoint(a, b) > 0) { double[] swap = a; a = b; b = swap; }
                List<string> faceIds = new List<string>();
                Face[] edgeFaces = null;
                try { edgeFaces = edge.GetFaces(); }
                catch (Exception) { edgeFaces = null; }
                if (edgeFaces != null)
                {
                    foreach (Face face in edgeFaces)
                    {
                        if (face == null || String.IsNullOrEmpty(face.JournalIdentifier)) continue;
                        faceIds.Add(face.JournalIdentifier);
                    }
                }
                faceIds.Sort(StringComparer.Ordinal);
                edges.Add(new Dictionary<string, object> { { "journal_id", edge.JournalIdentifier },
                    { "start", a }, { "end", b }, { "face_ids", faceIds } });
            }
        }
        SortIdentity(faces); SortIdentity(edges);
        return new Dictionary<string, object> { { "journal_id", body.JournalIdentifier }, { "tag", body.Tag.ToString() },
            { "faces", faces }, { "edges", edges }, { "scope", "planar_faces_and_linear_edges" } };
    }

    // Legacy helper retained for binary/source compatibility; skips non-planar
    // faces, non-linear edges and unreadable topology instead of throwing.
    internal static Dictionary<string, object> PlanarLinearBodyGeometry(Body body)
    {
        if (body == null || !body.IsSolidBody || body.IsOccurrence)
            return new Dictionary<string, object> { { "scope", "planar_faces_and_linear_edges_partial" },
                { "faces", new List<string>() }, { "edges", new List<string>() } };
        Face[] sourceFaces = null;
        Edge[] sourceEdges = null;
        try { sourceFaces = body.GetFaces(); } catch (Exception) { sourceFaces = null; }
        try { sourceEdges = body.GetEdges(); } catch (Exception) { sourceEdges = null; }
        if (sourceFaces == null || sourceEdges == null)
            return new Dictionary<string, object> { { "scope", "planar_faces_and_linear_edges_partial" },
                { "faces", new List<string>() }, { "edges", new List<string>() } };
        Dictionary<Tag, string> edgeKeys = new Dictionary<Tag, string>();
        HashSet<string> distinctEdges = new HashSet<string>(StringComparer.Ordinal);
        foreach (Edge edge in sourceEdges)
        {
            if (edge == null || edge.SolidEdgeType != Edge.EdgeType.Linear) continue;
            Point3d first, second;
            try { edge.GetVertices(out first, out second); }
            catch (Exception) { continue; }
            double[] a = { first.X, first.Y, first.Z }, b = { second.X, second.Y, second.Z };
            if (!IsFinitePoint(a) || !IsFinitePoint(b)) continue;
            if (ComparePoint(a, b) > 0) { double[] swap = a; a = b; b = swap; }
            string key = M2Json.CanonicalText(new object[] { a, b });
            if (edgeKeys.ContainsKey(edge.Tag) || !distinctEdges.Add(key)) continue;
            edgeKeys.Add(edge.Tag, key);
        }
        Dictionary<Tag, string> faceKeys = new Dictionary<Tag, string>();
        HashSet<string> distinctFaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (Face face in sourceFaces)
        {
            if (face == null || face.SolidFaceType != Face.FaceType.Planar) continue;
            int type, sense; double radius, radiusData;
            double[] point = new double[3], normal = new double[3], box = new double[6];
            try
            {
                UFSession.GetUFSession().Modl.AskFaceData(face.Tag, out type, point, normal, box, out radius, out radiusData, out sense);
            }
            catch (Exception) { continue; }
            if (type != UFConstants.UF_MODL_PLANAR_FACE) continue;
            double magnitude = Math.Sqrt(normal[0]*normal[0] + normal[1]*normal[1] + normal[2]*normal[2]);
            if (Double.IsNaN(magnitude) || Double.IsInfinity(magnitude) || magnitude < 1e-12) continue;
            for (int i = 0; i < 3; i++) normal[i] /= magnitude;
            int sign = 1;
            for (int i = 0; i < 3; i++) if (Math.Abs(normal[i]) > 1e-12) { sign = normal[i] < 0 ? -1 : 1; break; }
            for (int i = 0; i < 3; i++) normal[i] *= sign;
            double offset = point[0]*normal[0] + point[1]*normal[1] + point[2]*normal[2];
            List<string> boundary = new List<string>();
            Edge[] faceEdges = null;
            try { faceEdges = face.GetEdges(); } catch (Exception) { faceEdges = null; }
            if (faceEdges == null || faceEdges.Length < 3) continue;
            bool completeBoundary = true;
            foreach (Edge edge in faceEdges)
            {
                string key;
                if (edge == null || !edgeKeys.TryGetValue(edge.Tag, out key)) { completeBoundary = false; break; }
                boundary.Add(key);
            }
            if (!completeBoundary) continue;
            boundary.Sort(StringComparer.Ordinal);
            string faceKey = M2Json.CanonicalText(new object[] { normal, offset, sense * sign, boundary });
            if (faceKeys.ContainsKey(face.Tag) || !distinctFaces.Add(faceKey)) continue;
            faceKeys.Add(face.Tag, faceKey);
        }
        List<string> edgeRecords = new List<string>();
        foreach (Edge edge in sourceEdges)
        {
            if (edge == null || !edgeKeys.ContainsKey(edge.Tag)) continue;
            Face[] adjacent = null;
            try { adjacent = edge.GetFaces(); } catch (Exception) { adjacent = null; }
            if (adjacent == null || adjacent.Length != 2) continue;
            List<string> adjacency = new List<string>();
            bool completeAdj = true;
            foreach (Face face in adjacent)
            {
                string key;
                if (face == null || !faceKeys.TryGetValue(face.Tag, out key)) { completeAdj = false; break; }
                adjacency.Add(key);
            }
            if (!completeAdj) continue;
            adjacency.Sort(StringComparer.Ordinal);
            edgeRecords.Add(M2Json.CanonicalText(new object[] { edgeKeys[edge.Tag], adjacency }));
        }
        List<string> faceRecords = new List<string>(faceKeys.Values);
        faceRecords.Sort(StringComparer.Ordinal); edgeRecords.Sort(StringComparer.Ordinal);
        return new Dictionary<string, object> { { "scope", "planar_faces_and_linear_edges" },
            { "faces", faceRecords }, { "edges", edgeRecords } };
    }

    private static bool IsFinitePoint(double[] p)
    {
        if (p == null || p.Length < 3) return false;
        for (int i = 0; i < 3; i++)
            if (Double.IsNaN(p[i]) || Double.IsInfinity(p[i])) return false;
        return true;
    }

    private static int ComparePoint(double[] a, double[] b)
    {
        for (int i = 0; i < 3; i++)
        {
            int cmp = a[i].CompareTo(b[i]); if (cmp != 0) return cmp;
        }
        return 0;
    }

    internal static List<object> Features(Part part)
    {
        Feature[] features = null;
        try { features = part.Features.GetFeatures(); }
        catch (Exception) { return new List<object>(); }
        if (features == null) return new List<object>();
        List<Dictionary<string, object>> records = new List<Dictionary<string, object>>();
        foreach (Feature feature in features)
        {
            if (feature == null || String.IsNullOrEmpty(feature.JournalIdentifier))
                continue;
            string featureType = String.IsNullOrEmpty(feature.FeatureType) ? "UNKNOWN" : feature.FeatureType;
            Feature[] parents = null;
            Feature[] children = null;
            Body[] bodies = null;
            Expression[] expressions = null;
            try { parents = feature.GetParents(); } catch (Exception) { parents = null; }
            try { children = feature.GetChildren(); } catch (Exception) { children = null; }
            BodyFeature bodyFeature = feature as BodyFeature;
            try { bodies = bodyFeature == null ? new Body[0] : bodyFeature.GetBodies(); } catch (Exception) { bodies = null; }
            try { expressions = feature.GetExpressions(); } catch (Exception) { expressions = null; }

            List<string> parentIds = CollectUniqueJournalIds(parents);
            List<string> childIds = CollectUniqueJournalIds(children);
            List<string> bodyIds = CollectUniqueJournalIds(bodies);
            List<string> expressionIds = new List<string>();
            if (expressions != null)
            {
                HashSet<Tag> seenExprTags = new HashSet<Tag>();
                foreach (Expression expr in expressions)
                {
                    if (expr == null || String.IsNullOrEmpty(expr.Name)) continue;
                    if (!seenExprTags.Add(expr.Tag)) continue;
                    string normalized = expr.Name.Normalize(NormalizationForm.FormC);
                    if (!expressionIds.Contains(normalized)) expressionIds.Add(normalized);
                }
                expressionIds.Sort(StringComparer.Ordinal);
            }

            bool suppressed = false;
            try { suppressed = feature.Suppressed; } catch (Exception) { }
            Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "journal_id", feature.JournalIdentifier },
                { "feature_type", featureType },
                { "suppressed", suppressed },
                { "parent_ids", Ug11P2ReadSupport.ObjectStrings(parentIds) },
                { "child_ids", Ug11P2ReadSupport.ObjectStrings(childIds) },
                { "body_ids", Ug11P2ReadSupport.ObjectStrings(bodyIds) },
                { "expression_ids", Ug11P2ReadSupport.ObjectStrings(expressionIds) },
                { "parameter_support", Ug11P2ReadSupport.ParameterSupport(featureType) }
            };
            NxFeatureNameHelper.AddNameIfPresent(item, feature.Name);
            try
            {
                DatumPlane datumPlane = Ug11P2ReadSupport.TryGetDatumPlane(feature);
                if (datumPlane != null)
                    item.Add("datum_plane", Ug11P2ReadSupport.BuildDatumPlaneDefinitionRecord(part, datumPlane, feature, "M3_ANALYSIS_STATE_UNKNOWN"));
            }
            catch (Exception ex)
            {
                if (Ug11P2ReadSupport.IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN"))
                    throw;
            }
            DatumCsys datumCsys = feature as DatumCsys;
            if (datumCsys != null)
            {
                List<object> csysPlanes = BuildDatumCsysPlanes(datumCsys);
                if (csysPlanes.Count > 0)
                    item.Add("datum_csys_planes", csysPlanes);
            }
            records.Add(item);
        }
        records.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b) {
            return String.CompareOrdinal((string)a["journal_id"], (string)b["journal_id"]);
        });
        return new List<object>(records.ConvertAll<object>(delegate(Dictionary<string, object> value) { return value; }));
    }

    private static List<object> BuildDatumCsysPlanes(DatumCsys csys)
    {
        List<object> result = new List<object>();
        if (csys == null || csys.IsInternal || String.IsNullOrEmpty(csys.JournalIdentifier))
            return result;
        try
        {
            Tag csysTag, originTag;
            Tag[] axisTags, planeTags;
            UFSession.GetUFSession().Modl.AskDatumCsysComponents(csys.Tag, out csysTag, out originTag, out axisTags, out planeTags);
            if (planeTags == null) return result;
            string parentId = csys.JournalIdentifier;
            string parentTag = csys.Tag.ToString();
            foreach (Tag planeTag in planeTags)
            {
                if (planeTag == Tag.Null) continue;
                try
                {
                    DatumPlane plane = NXOpen.Utilities.NXObjectManager.Get(planeTag) as DatumPlane;
                    if (plane == null)
                        continue;
                    string planeJid = String.IsNullOrEmpty(plane.JournalIdentifier)
                        ? "tag:" + plane.Tag.ToString()
                        : plane.JournalIdentifier;
                    Point3d origin = plane.Origin;
                    Vector3d normal = plane.Normal;
                    double[] originArr = new double[] { origin.X, origin.Y, origin.Z };
                    double[] normalArr = new double[] { normal.X, normal.Y, normal.Z };
                    if (!IsFinitePoint(originArr) || !IsFinitePoint(normalArr))
                        continue;
                    double normLen = Math.Sqrt(normalArr[0] * normalArr[0] + normalArr[1] * normalArr[1] + normalArr[2] * normalArr[2]);
                    if (normLen > 1e-12)
                    {
                        normalArr[0] /= normLen;
                        normalArr[1] /= normLen;
                        normalArr[2] /= normLen;
                    }
                    result.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "journal_id", planeJid },
                        { "tag", plane.Tag.ToString() },
                        { "plane_id", parentId + ":" + planeJid },
                        { "origin_mm", Ug11P2ReadSupport.NumberList(originArr) },
                        { "normal_world", Ug11P2ReadSupport.NumberList(normalArr) },
                        { "parent_csys_id", parentId },
                        { "parent_csys_tag", parentTag }
                    });
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
        return result;
    }

    private static List<string> CollectUniqueJournalIds(NXObject[] items)
    {
        List<string> ids = new List<string>();
        if (items == null) return ids;
        HashSet<Tag> seen = new HashSet<Tag>();
        foreach (NXObject item in items)
        {
            if (item == null || String.IsNullOrEmpty(item.JournalIdentifier))
                continue;
            if (!seen.Add(item.Tag)) continue;
            if (!ids.Contains(item.JournalIdentifier)) ids.Add(item.JournalIdentifier);
        }
        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    internal static List<object> Dimensions(Sketch sketch)
    {
        List<Dictionary<string, object>> records = new List<Dictionary<string, object>>();
        if (sketch == null) return new List<object>();
        foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
        {
            if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
            SketchConstraint[] constraints = null;
            try { constraints = sketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type); }
            catch (Exception) { continue; }
            if (constraints == null) continue;
            foreach (SketchConstraint constraint in constraints)
            {
                SketchDimensionalConstraint dimension = constraint as SketchDimensionalConstraint;
                if (dimension == null || String.IsNullOrEmpty(dimension.JournalIdentifier)) continue;
                List<string> references = new List<string>();
                try
                {
                    Sketch.DimensionGeometry[] geoms = dimension.GetDimensionGeometry();
                    if (geoms != null)
                    {
                        foreach (Sketch.DimensionGeometry geometry in geoms)
                        {
                            if (geometry.Geometry == null || String.IsNullOrEmpty(geometry.Geometry.JournalIdentifier))
                                continue;
                            references.Add(geometry.Geometry.JournalIdentifier + ":" + geometry.AssocType.ToString());
                        }
                    }
                }
                catch (Exception) { }
                references.Sort(StringComparer.Ordinal);
                Expression expression = null;
                string expressionName = null;
                string expressionRhs = null;
                string value = null;
                string unit = "";
                try
                {
                    expression = dimension.AssociatedExpression;
                    if (expression != null)
                    {
                        expressionName = expression.Name;
                        expressionRhs = expression.RightHandSide;
                        unit = expression.Units != null && expression.Units.Abbreviation != null
                            ? expression.Units.Abbreviation
                            : "";
                        double v = expression.Value;
                        if (!Double.IsNaN(v) && !Double.IsInfinity(v))
                            value = v.ToString("R", CultureInfo.InvariantCulture);
                    }
                }
                catch (Exception) { }
                string dimState = "UNKNOWN";
                bool isDriving = false;
                try
                {
                    SketchDimensionalConstraint.DimensionStateType state = dimension.DimensionState;
                    dimState = state.ToString();
                    isDriving = state == SketchDimensionalConstraint.DimensionStateType.Driving;
                }
                catch (Exception) { }
                records.Add(new Dictionary<string, object> {
                    { "journal_id", dimension.JournalIdentifier }, { "constraint_type", type.ToString() },
                    { "class", "DIMENSIONAL" }, { "dimension_state", dimState },
                    { "is_driving", isDriving },
                    { "expression_name", expressionName },
                    { "expression_value", value }, { "value", value },
                    { "expression_rhs", expressionRhs },
                    { "unit", unit },
                    { "geometry_refs", new List<object>(references.ConvertAll<object>(delegate(string item) { return item; })) }
                });
            }
        }
        records.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b) {
            return String.CompareOrdinal((string)a["journal_id"], (string)b["journal_id"]);
        });
        return new List<object>(records.ConvertAll<object>(delegate(Dictionary<string, object> value) { return value; }));
    }
}
