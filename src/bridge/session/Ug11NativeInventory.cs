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
        foreach (Body body in part.Bodies.ToArray())
        {
            if (body == null || String.IsNullOrEmpty(body.JournalIdentifier))
                throw new M2ModelException("MODEL_READ_FAILED", "body has no native journal identity");
            double[] corner = new double[3], distances = new double[3];
            double[,] directions = new double[3, 3];
            UFSession.GetUFSession().Modl.AskBoundingBoxExact(body.Tag, Tag.Null, corner, directions, distances);
            bool absoluteAligned = true;
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++)
                if (i == j ? Math.Abs(Math.Abs(directions[i, j]) - 1.0) > 1e-10 : Math.Abs(directions[i, j]) > 1e-10)
                    absoluteAligned = false;
            double[] box = { corner[0], corner[1], corner[2], corner[0], corner[1], corner[2] };
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++)
            {
                double delta = directions[i, j] * distances[i];
                if (delta < 0) box[j] += delta; else box[j + 3] += delta;
            }
            List<object> bbox = new List<object>();
            foreach (double value in box)
            {
                if (Double.IsNaN(value) || Double.IsInfinity(value))
                    throw new M2ModelException("MODEL_READ_FAILED", "body bounding box is not finite");
                bbox.Add(value);
            }
            object volume = null;
            if (body.IsSolidBody)
            {
                // NX11 documentation specifies area, volume, mass, length, weight.
                Unit[] units = { part.UnitCollection.FindObject("SquareMilliMeter"), part.UnitCollection.FindObject("CubicMilliMeter"),
                    part.UnitCollection.FindObject("Kilogram"), part.UnitCollection.FindObject("MilliMeter"), part.UnitCollection.FindObject("Newton") };
                MeasureBodies mass = null;
                Exception measureError = null;
                try
                {
                    mass = part.MeasureManager.NewMassProperties(units, 0.99, new Body[] { body });
                    if (mass == null || Double.IsNaN(mass.Volume) || Double.IsInfinity(mass.Volume))
                        throw new M2ModelException("MODEL_READ_FAILED", "body volume is not finite");
                    volume = mass.Volume;
                }
                catch (Exception ex)
                {
                    measureError = ex;
                    throw;
                }
                finally
                {
                    if (mass != null)
                    {
                        try { mass.Dispose(); }
                        catch (Exception cleanupEx)
                        {
                            throw Ug11P2ReadSupport.NativeCleanupUnknownException("M3_ANALYSIS_STATE_UNKNOWN",
                                "MeasureBodies.Dispose()", cleanupEx, measureError);
                        }
                    }
                }
            }
            List<object> faces = new List<object>();
            foreach (Face face in body.GetFaces())
            {
                if (face == null || String.IsNullOrEmpty(face.JournalIdentifier))
                    throw new M2ModelException("MODEL_READ_FAILED", "face has no native journal identity");
                Dictionary<string, object> record = new Dictionary<string, object> { { "journal_id", face.JournalIdentifier },
                    { "tag", face.Tag.ToString() }, { "face_type", face.SolidFaceType.ToString() } };
                Ug11PlanarFace plane = Ug11PlanarFace.Read(face);
                if (plane != null)
                {
                    record["normal_world"] = plane.Normal;
                    record["plane_offset_mm"] = plane.Offset;
                    record["bbox_mm"] = plane.Bounds;
                }
                faces.Add(record);
            }
            List<object> edges = new List<object>();
            foreach (Edge edge in body.GetEdges())
            {
                if (edge == null || String.IsNullOrEmpty(edge.JournalIdentifier))
                    throw new M2ModelException("MODEL_READ_FAILED", "edge has no native journal identity");
                edges.Add(new Dictionary<string, object> { { "journal_id", edge.JournalIdentifier },
                    { "tag", edge.Tag.ToString() }, { "edge_type", edge.SolidEdgeType.ToString() } });
            }
            SortIdentity(faces);
            SortIdentity(edges);
            List<object> edgeIds = new List<object>(edges.Count);
            foreach (Dictionary<string, object> edge in edges) edgeIds.Add(edge["journal_id"]);
            records.Add(new Dictionary<string, object> {
                { "journal_id", body.JournalIdentifier }, { "tag", body.Tag.ToString() },
                { "is_solid", body.IsSolidBody }, { "bbox_mm", absoluteAligned ? (object)bbox : null }, { "volume_mm3", volume },
                { "wcs_box_enclosure_absolute_mm", bbox }, { "bbox_coordinate_system", "absolute_part" },
                { "bbox_status", absoluteAligned ? "WCS_ALIGNED" : "WCS_ROTATED_CONSERVATIVE_ENCLOSURE_ONLY" },
                { "faces", faces }, { "edges", edges }, { "edge_ids", edgeIds },
                { "measurement_status", absoluteAligned ? "MEASURED" : "PARTIAL_ROTATED_WCS" }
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

    // A bounded preservation signature for one existing native polyhedral solid.
    // It is not a general BREP fingerprint: curved or unknown faces/edges fail.
    internal static Dictionary<string, object> PlanarLinearBodySignature(Body body)
    {
        if (body == null || !body.IsSolidBody || body.IsOccurrence)
            throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "preservation requires a native solid body");
        List<object> faces = new List<object>();
        foreach (Face face in body.GetFaces())
        {
            if (face == null || face.SolidFaceType != Face.FaceType.Planar || String.IsNullOrEmpty(face.JournalIdentifier))
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "preservation supports only identified planar faces");
            int type, sense;
            double radius, radiusData;
            double[] point = new double[3], normal = new double[3], box = new double[6];
            UFSession.GetUFSession().Modl.AskFaceData(face.Tag, out type, point, normal, box, out radius, out radiusData, out sense);
            if (type != UFConstants.UF_MODL_PLANAR_FACE)
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "face NX and UF surface types disagree");
            List<string> edgeIds = new List<string>();
            foreach (Edge edge in face.GetEdges())
            {
                if (edge == null || String.IsNullOrEmpty(edge.JournalIdentifier))
                    throw new M2ModelException("MODEL_READ_FAILED", "face edge identity is unavailable");
                edgeIds.Add(edge.JournalIdentifier);
            }
            edgeIds.Sort(StringComparer.Ordinal);
            faces.Add(new Dictionary<string, object> { { "journal_id", face.JournalIdentifier }, { "uf_type", type },
                { "point", point }, { "normal", normal }, { "box", box }, { "sense", sense }, { "edge_ids", edgeIds } });
        }
        List<object> edges = new List<object>();
        foreach (Edge edge in body.GetEdges())
        {
            if (edge == null || edge.SolidEdgeType != Edge.EdgeType.Linear || String.IsNullOrEmpty(edge.JournalIdentifier))
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "preservation supports only identified straight edges");
            Point3d first, second;
            edge.GetVertices(out first, out second);
            double[] a = { first.X, first.Y, first.Z }, b = { second.X, second.Y, second.Z };
            if (ComparePoint(a, b) > 0) { double[] swap = a; a = b; b = swap; }
            List<string> faceIds = new List<string>();
            foreach (Face face in edge.GetFaces())
            {
                if (face == null || String.IsNullOrEmpty(face.JournalIdentifier))
                    throw new M2ModelException("MODEL_READ_FAILED", "edge face identity is unavailable");
                faceIds.Add(face.JournalIdentifier);
            }
            faceIds.Sort(StringComparer.Ordinal);
            edges.Add(new Dictionary<string, object> { { "journal_id", edge.JournalIdentifier },
                { "start", a }, { "end", b }, { "face_ids", faceIds } });
        }
        if (faces.Count == 0 || edges.Count == 0)
            throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "solid has no bounded face/edge topology");
        SortIdentity(faces); SortIdentity(edges);
        return new Dictionary<string, object> { { "journal_id", body.JournalIdentifier }, { "tag", body.Tag.ToString() },
            { "faces", faces }, { "edges", edges }, { "scope", "planar_faces_and_linear_edges" } };
    }

    // The output deliberately contains neither Tags nor JournalIdentifiers.
    // Native Tags are used only inside this single read to pair topology with
    // its geometric description; callers establish body identity separately.
    internal static Dictionary<string, object> PlanarLinearBodyGeometry(Body body)
    {
        if (body == null || !body.IsSolidBody || body.IsOccurrence)
            throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "preservation requires a native solid body");
        Face[] sourceFaces = body.GetFaces(); Edge[] sourceEdges = body.GetEdges();
        if (sourceFaces == null || sourceFaces.Length == 0 || sourceEdges == null || sourceEdges.Length == 0)
            throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "solid has no bounded face/edge topology");
        Dictionary<Tag, string> edgeKeys = new Dictionary<Tag, string>();
        HashSet<string> distinctEdges = new HashSet<string>(StringComparer.Ordinal);
        foreach (Edge edge in sourceEdges)
        {
            if (edge == null || edge.SolidEdgeType != Edge.EdgeType.Linear)
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "preservation supports only identified straight edges");
            Point3d first, second; edge.GetVertices(out first, out second);
            double[] a = { first.X, first.Y, first.Z }, b = { second.X, second.Y, second.Z };
            if (ComparePoint(a, b) > 0) { double[] swap = a; a = b; b = swap; }
            string key = M2Json.CanonicalText(new object[] { a, b });
            if (edgeKeys.ContainsKey(edge.Tag) || !distinctEdges.Add(key))
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "body edge geometry is ambiguous");
            edgeKeys.Add(edge.Tag, key);
        }
        Dictionary<Tag, string> faceKeys = new Dictionary<Tag, string>();
        HashSet<string> distinctFaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (Face face in sourceFaces)
        {
            if (face == null || face.SolidFaceType != Face.FaceType.Planar)
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "preservation supports only identified planar faces");
            int type, sense; double radius, radiusData;
            double[] point = new double[3], normal = new double[3], box = new double[6];
            UFSession.GetUFSession().Modl.AskFaceData(face.Tag, out type, point, normal, box, out radius, out radiusData, out sense);
            if (type != UFConstants.UF_MODL_PLANAR_FACE)
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "face NX and UF surface types disagree");
            double magnitude = Math.Sqrt(normal[0]*normal[0] + normal[1]*normal[1] + normal[2]*normal[2]);
            if (Double.IsNaN(magnitude) || Double.IsInfinity(magnitude) || magnitude < 1e-12)
                throw new M2ModelException("MODEL_READ_FAILED", "planar face normal is unavailable");
            for (int i = 0; i < 3; i++) normal[i] /= magnitude;
            int sign = 1;
            for (int i = 0; i < 3; i++) if (Math.Abs(normal[i]) > 1e-12) { sign = normal[i] < 0 ? -1 : 1; break; }
            for (int i = 0; i < 3; i++) normal[i] *= sign;
            double offset = point[0]*normal[0] + point[1]*normal[1] + point[2]*normal[2];
            List<string> boundary = new List<string>();
            Edge[] faceEdges = face.GetEdges();
            if (faceEdges == null || faceEdges.Length < 3)
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "planar face boundary is unavailable");
            foreach (Edge edge in faceEdges)
            {
                string key;
                if (edge == null || !edgeKeys.TryGetValue(edge.Tag, out key))
                    throw new M2ModelException("MODEL_READ_FAILED", "face edge geometry is unavailable");
                boundary.Add(key);
            }
            boundary.Sort(StringComparer.Ordinal);
            string faceKey = M2Json.CanonicalText(new object[] { normal, offset, sense * sign, boundary });
            if (faceKeys.ContainsKey(face.Tag) || !distinctFaces.Add(faceKey))
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "body face geometry is ambiguous");
            faceKeys.Add(face.Tag, faceKey);
        }
        List<string> edgeRecords = new List<string>();
        foreach (Edge edge in sourceEdges)
        {
            Face[] adjacent = edge.GetFaces();
            if (adjacent == null || adjacent.Length != 2)
                throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", "solid edge does not have two adjacent faces");
            List<string> adjacency = new List<string>();
            foreach (Face face in adjacent)
            {
                string key;
                if (face == null || !faceKeys.TryGetValue(face.Tag, out key))
                    throw new M2ModelException("MODEL_READ_FAILED", "edge face geometry is unavailable");
                adjacency.Add(key);
            }
            adjacency.Sort(StringComparer.Ordinal);
            edgeRecords.Add(M2Json.CanonicalText(new object[] { edgeKeys[edge.Tag], adjacency }));
        }
        List<string> faceRecords = new List<string>(faceKeys.Values);
        faceRecords.Sort(StringComparer.Ordinal); edgeRecords.Sort(StringComparer.Ordinal);
        return new Dictionary<string, object> { { "scope", "planar_faces_and_linear_edges" },
            { "faces", faceRecords }, { "edges", edgeRecords } };
    }

    private static int ComparePoint(double[] a, double[] b)
    {
        for (int i = 0; i < 3; i++)
        {
            if (Double.IsNaN(a[i]) || Double.IsInfinity(a[i]) || Double.IsNaN(b[i]) || Double.IsInfinity(b[i]))
                throw new M2ModelException("MODEL_READ_FAILED", "non-finite edge vertex");
            int cmp = a[i].CompareTo(b[i]); if (cmp != 0) return cmp;
        }
        return 0;
    }

    internal static List<object> Features(Part part)
    {
        Feature[] features = part.Features.GetFeatures();
        if (features == null) throw new M2ModelException("MODEL_READ_FAILED", "feature history returned null");
        List<Dictionary<string, object>> records = new List<Dictionary<string, object>>();
        foreach (Feature feature in features)
        {
            if (feature == null || String.IsNullOrEmpty(feature.JournalIdentifier) || String.IsNullOrEmpty(feature.FeatureType))
                throw new M2ModelException("MODEL_READ_FAILED", "feature has no native identity or type");
            Feature[] parents = feature.GetParents();
            Feature[] children = feature.GetChildren();
            BodyFeature bodyFeature = feature as BodyFeature;
            Body[] bodies = bodyFeature == null ? new Body[0] : bodyFeature.GetBodies();
            Expression[] expressions = feature.GetExpressions();
            if (parents == null || children == null || bodies == null || expressions == null)
                throw new M2ModelException("MODEL_READ_FAILED", "feature relationship enumeration returned null for " + feature.JournalIdentifier);

            List<string> parentIds = CollectUniqueJournalIds(parents, "feature parent");
            List<string> childIds = CollectUniqueJournalIds(children, "feature child");
            List<string> bodyIds = CollectUniqueJournalIds(bodies, "feature body");
            List<string> expressionIds = new List<string>();
            HashSet<Tag> seenExprTags = new HashSet<Tag>();
            foreach (Expression expr in expressions)
            {
                if (expr == null || String.IsNullOrEmpty(expr.Name))
                    throw new M2ModelException("MODEL_READ_FAILED", "feature expression has no native name");
                if (!seenExprTags.Add(expr.Tag)) continue;
                string normalized = expr.Name.Normalize(NormalizationForm.FormC);
                if (!expressionIds.Contains(normalized)) expressionIds.Add(normalized);
            }
            expressionIds.Sort(StringComparer.Ordinal);

            Dictionary<string, object> item = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "journal_id", feature.JournalIdentifier },
                { "feature_type", feature.FeatureType },
                { "suppressed", feature.Suppressed },
                { "parent_ids", Ug11P2ReadSupport.ObjectStrings(parentIds) },
                { "child_ids", Ug11P2ReadSupport.ObjectStrings(childIds) },
                { "body_ids", Ug11P2ReadSupport.ObjectStrings(bodyIds) },
                { "expression_ids", Ug11P2ReadSupport.ObjectStrings(expressionIds) },
                { "parameter_support", Ug11P2ReadSupport.ParameterSupport(feature.FeatureType) }
            };
            NxFeatureNameHelper.AddNameIfPresent(item, feature.Name);
            DatumPlane datumPlane = Ug11P2ReadSupport.TryGetDatumPlane(feature);
            if (datumPlane != null)
                item.Add("datum_plane", Ug11P2ReadSupport.BuildDatumPlaneDefinitionRecord(part, datumPlane, feature, "M3_ANALYSIS_STATE_UNKNOWN"));
            records.Add(item);
        }
        records.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b) {
            return String.CompareOrdinal((string)a["journal_id"], (string)b["journal_id"]);
        });
        return new List<object>(records.ConvertAll<object>(delegate(Dictionary<string, object> value) { return value; }));
    }

    private static List<string> CollectUniqueJournalIds(NXObject[] items, string subject)
    {
        List<string> ids = new List<string>();
        HashSet<Tag> seen = new HashSet<Tag>();
        foreach (NXObject item in items)
        {
            if (item == null || String.IsNullOrEmpty(item.JournalIdentifier))
                throw new M2ModelException("MODEL_READ_FAILED", subject + " has no native identity");
            if (!seen.Add(item.Tag)) continue;
            if (!ids.Contains(item.JournalIdentifier)) ids.Add(item.JournalIdentifier);
        }
        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    internal static List<object> Dimensions(Sketch sketch)
    {
        List<Dictionary<string, object>> records = new List<Dictionary<string, object>>();
        foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
        {
            if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
            SketchConstraint[] constraints = sketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type);
            if (constraints == null) throw new M2ModelException("MODEL_READ_FAILED", "constraint enumeration returned null");
            foreach (SketchConstraint constraint in constraints)
            {
                SketchDimensionalConstraint dimension = constraint as SketchDimensionalConstraint;
                if (dimension == null) continue;
                if (String.IsNullOrEmpty(dimension.JournalIdentifier))
                    throw new M2ModelException("MODEL_READ_FAILED", "dimension has no native identity");
                List<string> references = new List<string>();
                foreach (Sketch.DimensionGeometry geometry in dimension.GetDimensionGeometry())
                {
                    if (geometry.Geometry == null || String.IsNullOrEmpty(geometry.Geometry.JournalIdentifier))
                        throw new M2ModelException("MODEL_READ_FAILED", "dimension operand has no native identity");
                    references.Add(geometry.Geometry.JournalIdentifier + ":" + geometry.AssocType.ToString());
                }
                references.Sort(StringComparer.Ordinal);
                Expression expression = dimension.AssociatedExpression;
                string value = expression == null ? null : expression.Value.ToString("R", CultureInfo.InvariantCulture);
                records.Add(new Dictionary<string, object> {
                    { "journal_id", dimension.JournalIdentifier }, { "constraint_type", type.ToString() },
                    { "class", "DIMENSIONAL" }, { "dimension_state", dimension.DimensionState.ToString() },
                    { "is_driving", dimension.DimensionState == SketchDimensionalConstraint.DimensionStateType.Driving },
                    { "expression_name", expression == null ? null : expression.Name },
                    { "expression_value", value }, { "value", value },
                    { "expression_rhs", expression == null ? null : expression.RightHandSide },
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
