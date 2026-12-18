#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;
using Box = Ug11BoxEdgeSupport;
using ReadSupport = Ug11P2ReadSupport;
using Map = System.Collections.Generic.Dictionary<string, object>;
using PatternInventory = System.Collections.Generic.SortedDictionary<string, M2NxBridge.Ug11TagIndependentPatternDefinition>;

namespace M2NxBridge
{
    internal sealed class Ug11ExpectedPattern
    {
        internal readonly double[] SeedBoundsMm;
        internal readonly double[][] SeedCorners = new double[8][];
        internal readonly double VolumeMm3;
        internal readonly List<double[][]> InstanceCorners = new List<double[][]>();
        internal readonly List<double[]> InstanceBoundsMm = new List<double[]>();

        internal Ug11ExpectedPattern(double[] box, M3FeaturePatternRequest request)
        {
            SeedBoundsMm = (double[])box.Clone();
            VolumeMm3 = (box[3] - box[0]) * (box[4] - box[1]) * (box[5] - box[2]);
            for (int k = 0; k < 8; k++)
            {
                SeedCorners[k] = new double[]
                {
                    box[(k & 1) == 0 ? 0 : 3],
                    box[(k & 2) == 0 ? 1 : 4],
                    box[(k & 4) == 0 ? 2 : 5]
                };
            }
            int ny = request.Mode == "rectangular" ? request.Count2 : 1;
            for (int i = 0; i < request.Count1; i++)
            {
                for (int j = 0; j < ny; j++)
                {
                    double[][] corners = new double[8][];
                    double[] bounds = new double[]
                    {
                        Double.PositiveInfinity, Double.PositiveInfinity, Double.PositiveInfinity,
                        Double.NegativeInfinity, Double.NegativeInfinity, Double.NegativeInfinity
                    };
                    for (int k = 0; k < 8; k++)
                    {
                        double[] q = TransformPoint(SeedCorners[k], request, i, j);
                        for (int a = 0; a < 3; a++)
                        {
                            if (!ReadSupport.IsFinite(q[a]) || Math.Abs(q[a]) > 1e8)
                                throw new M2ModelException("UNSUPPORTED_PATTERN_GEOMETRY",
                                    "Transformed coordinates exceed supported range.");
                            bounds[a] = Math.Min(bounds[a], q[a]);
                            bounds[a + 3] = Math.Max(bounds[a + 3], q[a]);
                        }
                        corners[k] = q;
                    }
                    InstanceCorners.Add(corners);
                    InstanceBoundsMm.Add(bounds);
                }
            }
        }

        private static double[] TransformPoint(double[] p, M3FeaturePatternRequest r, int i, int j)
        {
            double[] q = new double[3];
            if (r.Mode != "circular")
            {
                for (int n = 0; n < 3; n++)
                {
                    q[n] = p[n] + i * r.Pitch1Mm * r.Direction1[n] +
                        (r.Mode == "rectangular" ? j * r.Pitch2Mm * r.Direction2[n] : 0.0);
                }
                return q;
            }
            double angle = i * r.AngleDeg * Math.PI / 180.0;
            double c = Math.Cos(angle);
            double s = Math.Sin(angle);
            double[] axis = r.AxisDirection;
            double[] v = new double[3];
            double dot = 0.0;
            for (int n = 0; n < 3; n++)
            {
                v[n] = p[n] - r.AxisOriginMm[n];
                dot += v[n] * axis[n];
            }
            double[] cross = new double[]
            {
                axis[1] * v[2] - axis[2] * v[1],
                axis[2] * v[0] - axis[0] * v[2],
                axis[0] * v[1] - axis[1] * v[0]
            };
            for (int n = 0; n < 3; n++)
                q[n] = r.AxisOriginMm[n] + c * v[n] + s * cross[n] + (1.0 - c) * dot * axis[n];
            return q;
        }
    }

    internal sealed class Ug11PatternBaseline
    {
        internal PatternInventory Definitions;
        internal HashSet<string> OutputBodyTags;
        internal Dictionary<string, string> Prints;
        internal Dictionary<string, Map> Details;
    }

    internal static class Ug11FeaturePatternSupport
    {
        private const double UvEpsilon = 2.2204460492503131e-16;
        private const double UvFactor = 64.0 * UvEpsilon;

        internal static bool ValidUnitVector(double[] vector)
        {
            if (vector == null || vector.Length != 3) return false;
            double square = 0.0;
            for (int i = 0; i < 3; i++)
            {
                if (!ReadSupport.IsFinite(vector[i])) return false;
                square += vector[i] * vector[i];
            }
            return ReadSupport.IsFinite(square) && Math.Abs(Math.Sqrt(square) - 1.0) <= 1e-9;
        }

        internal static M3FeaturePatternRequest NormalizeAndValidateRequest(M3FeaturePatternRequest source)
        {
            if (source == null || String.IsNullOrWhiteSpace(source.RevisionId) || source.RevisionId.Length > 128 ||
                String.IsNullOrWhiteSpace(source.SeedFeatureId) || source.SeedFeatureId.Length > 4096 ||
                source.Count1 < 2 || source.Count1 > 32)
                throw new M2ModelException("INVALID_REQUEST", "Invalid pattern request.");

            if (source.Mode == "linear" || source.Mode == "rectangular")
            {
                if (!ValidUnitVector(source.Direction1) || !ReadSupport.IsFinite(source.Pitch1Mm) || source.Pitch1Mm <= 0.0)
                    throw new M2ModelException("INVALID_REQUEST", "direction1 must be unit and pitch1_mm must be positive and finite.");
                if (source.Mode == "rectangular")
                {
                    if (!ValidUnitVector(source.Direction2))
                        throw new M2ModelException("INVALID_REQUEST", "direction2 must be unit.");
                    double dot = Dot(source.Direction1, source.Direction2);
                    if (!ReadSupport.IsFinite(dot) || Math.Abs(dot) > 1e-9 ||
                        !ReadSupport.IsFinite(source.Pitch2Mm) || source.Pitch2Mm <= 0.0 ||
                        source.Count2 < 2 || source.Count2 > 32 || source.Count1 * source.Count2 > 32)
                        throw new M2ModelException("INVALID_REQUEST", "Invalid rectangular pattern spacing, count, or directions.");
                }
                return new M3FeaturePatternRequest
                {
                    RevisionId = source.RevisionId,
                    SeedFeatureId = source.SeedFeatureId,
                    Mode = source.Mode,
                    Count1 = source.Count1,
                    Count2 = source.Mode == "rectangular" ? source.Count2 : 0,
                    Pitch1Mm = source.Pitch1Mm,
                    Pitch2Mm = source.Mode == "rectangular" ? source.Pitch2Mm : 0.0,
                    Direction1 = (double[])source.Direction1.Clone(),
                    Direction2 = source.Mode == "rectangular" ? (double[])source.Direction2.Clone() : null
                };
            }
            if (source.Mode == "circular")
            {
                if (!ValidUnitVector(source.AxisDirection) || source.AxisOriginMm == null || source.AxisOriginMm.Length != 3 ||
                    !Array.TrueForAll(source.AxisOriginMm, ReadSupport.IsFinite) ||
                    !ReadSupport.IsFinite(source.AngleDeg) || source.AngleDeg == 0.0 ||
                    Math.Abs(source.AngleDeg) * (source.Count1 - 1) >= 360.0)
                    throw new M2ModelException("INVALID_REQUEST", "Invalid circular axis or signed step angle.");
                return new M3FeaturePatternRequest
                {
                    RevisionId = source.RevisionId,
                    SeedFeatureId = source.SeedFeatureId,
                    Mode = "circular",
                    Count1 = source.Count1,
                    AngleDeg = source.AngleDeg,
                    AxisOriginMm = (double[])source.AxisOriginMm.Clone(),
                    AxisDirection = (double[])source.AxisDirection.Clone()
                };
            }
            throw new M2ModelException("INVALID_REQUEST", "Unsupported pattern mode.");
        }

        internal static Body SeedBox(Session session, UFSession uf, Part part, Feature seed, bool creating, out double[] box)
        {
            if (!Ug11FeaturePatternFactory.ReadSeedCreateMode(session, uf, part, seed))
                throw new M2ModelException("UNSUPPORTED_PATTERN_SEED", "Expected a native Create-mode Block or Extrude.");
            Body[] bodies = ((BodyFeature)seed).GetBodies();
            if (bodies == null || bodies.Length != 1 || bodies[0] == null || !bodies[0].IsSolidBody ||
                (creating && seed.GetChildren().Length != 0))
                throw new M2ModelException("UNSUPPORTED_PATTERN_SEED", "Expected one unmodified solid seed without downstream features.");
            Edge[] edges = bodies[0].GetEdges();
            if (edges == null || edges.Length == 0)
                throw new M2ModelException("UNSUPPORTED_PATTERN_GEOMETRY", "Seed has no box edges.");
            try { Box.Preflight(bodies[0], new string[] { edges[0].JournalIdentifier }, 0.0, out box); }
            catch (M2ModelException ex)
            {
                if (ex.Code != "UNSUPPORTED_EDGE_BLEND_GEOMETRY") throw;
                throw new M2ModelException("UNSUPPORTED_PATTERN_GEOMETRY", ex.Message, ex.Diagnostics);
            }
            return bodies[0];
        }

        internal static bool AreBoundsSeparate(double[] a, double[] b)
        {
            for (int i = 0; i < 3; i++)
            {
                if (a[i + 3] + Box.CoordinateToleranceMm < b[i] ||
                    b[i + 3] + Box.CoordinateToleranceMm < a[i])
                    return true;
            }
            return false;
        }

        internal static Ug11ExpectedPattern ValidateSeedAndPattern(Session session, UFSession uf, Part part,
            M3FeaturePatternRequest request, Feature seed, out Body seedBody)
        {
            if (seed == null || seed.JournalIdentifier != request.SeedFeatureId)
                throw new M2ModelException("UNSUPPORTED_PATTERN_SEED", "Seed feature does not match the request.");
            double[] box;
            seedBody = SeedBox(session, uf, part, seed, true, out box);
            Ug11ExpectedPattern expected = new Ug11ExpectedPattern(box, request);

            List<double[]> boxes = expected.InstanceBoundsMm;
            for (int i = 0; i < boxes.Count; i++)
            {
                for (int j = 0; j < i; j++)
                {
                    if (!AreBoundsSeparate(boxes[i], boxes[j]))
                        throw new M2ModelException("UNSUPPORTED_PATTERN_OVERLAP",
                            "Instance bounding boxes must be disjoint with positive clearance.");
                }
            }
            foreach (Body body in part.Bodies)
            {
                if (body == null || body.Tag.Equals(seedBody.Tag)) continue;
                double[] other = new double[6];
                uf.Modl.AskBoundingBox(body.Tag, other);
                for (int i = 1; i < boxes.Count; i++)
                {
                    if (!AreBoundsSeparate(boxes[i], other))
                        throw new M2ModelException("UNSUPPORTED_PATTERN_OVERLAP",
                            "Instance bounding box may contact an existing body.");
                }
            }
            return expected;
        }

        private static bool Near(double[] a, double[] b, double tolerance)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (!ReadSupport.NearlyEqualTol(a[i], b[i], tolerance)) return false;
            return true;
        }

        private static int Vertex(double[] point, double[][] corners)
        {
            int found = -1;
            for (int i = 0; i < 8; i++)
            {
                if (!Box.SamePoint(point, corners[i])) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        private static double[] Delta(double[] a, double[] b)
        {
            return new double[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };
        }

        private static bool FaceMatches(UFSession uf, Face face, HashSet<int> vertices, double[][] corners,
            Map detail, out Map row)
        {
            row = new Map(StringComparer.Ordinal) { { "face_tag", face.Tag.ToString() }, { "face_id", face.JournalIdentifier } };
            if (vertices.Count != 4 || vertices.Contains(-1) || detail == null ||
                !Object.Equals(detail["native_type"], UFConstants.UF_MODL_PLANAR_FACE))
                return false;

            int low = 7, high = 0;
            double[] center = new double[3];
            foreach (int k in vertices)
            {
                low &= k;
                high |= k;
                for (int i = 0; i < 3; i++) center[i] += corners[k][i] * 0.25;
            }
            int fixedBit = 7 ^ (high ^ low);
            if (fixedBit != 1 && fixedBit != 2 && fixedBit != 4) return false;
            int u = fixedBit == 4 ? 1 : fixedBit * 2;
            int v = 7 ^ fixedBit ^ u;
            double[] p = corners[low];
            double[] outward = Cross(Delta(corners[low ^ u], p), Delta(corners[low ^ v], p));
            double area = Norm(outward);
            double inward = Dot(outward, Delta(corners[low ^ fixedBit], p));
            if (inward == 0.0 || area <= 0.0) return false;
            for (int i = 0; i < 3; i++) outward[i] *= (inward > 0.0 ? -1.0 : 1.0) / area;

            double[] uv = new double[2], projected = new double[3], evaluated = new double[3];
            double[] du = new double[3], dv = new double[3], normal = new double[3];
            uf.Modl.AskFaceParm(face.Tag, center, uv, projected);
            uf.Modl.AskFaceProps(face.Tag, uv, evaluated, du, dv, new double[3], new double[3], normal, new double[2]);
            bool centered = Array.TrueForAll(uv, ReadSupport.IsFinite) && Box.SamePoint(center, projected) && Box.SamePoint(center, evaluated);
            bool aligned = centered && Dot(normal, outward) / Norm(normal) > 1.0 - Box.AxisAlignmentTolerance;

            double[] origin = (double[])detail["origin_mm"], direction = (double[])detail["direction"];
            bool planeMatch = Math.Abs(Dot(Delta(origin, p), outward)) <= Box.CoordinateToleranceMm &&
                Math.Abs(Dot(direction, outward)) / Norm(direction) > 1.0 - Box.AxisAlignmentTolerance;

            double[] faceBounds = new double[] { p[0], p[1], p[2], p[0], p[1], p[2] };
            foreach (int k in vertices)
            {
                for (int i = 0; i < 3; i++)
                {
                    faceBounds[i] = Math.Min(faceBounds[i], corners[k][i]);
                    faceBounds[i + 3] = Math.Max(faceBounds[i + 3], corners[k][i]);
                }
            }
            bool boundsMatch = Near(faceBounds, (double[])detail["box_mm"], Box.CoordinateToleranceMm);
            double actual = (double)detail["area_mm2"];
            row.Add("plane_matches", planeMatch);
            row.Add("bounds_match", boundsMatch);
            row.Add("native_type", detail["native_type"]);
            row.Add("point_mm", detail["origin_mm"]);
            row.Add("direction", detail["direction"]);
            row.Add("normal_sense", detail["normal_sense"]);
            row.Add("bounds_mm", detail["box_mm"]);
            row.Add("edge_tags", detail["edge_tags"]);
            row.Add("area_mm2", actual);
            row.Add("expected_area_mm2", area);
            row.Add("face_center_mm", center);
            row.Add("face_center_uv", uv);
            row.Add("face_center_projected_mm", projected);
            row.Add("face_center_evaluated_mm", evaluated);
            row.Add("face_center_matches", centered);
            row.Add("face_props_unit_normal", normal);
            row.Add("face_props_du", du);
            row.Add("face_props_dv", dv);
            row.Add("expected_outward_normal", outward);
            row.Add("normal_matches", aligned);
            return aligned && planeMatch && boundsMatch && actual > 0.0 &&
                Math.Abs(actual - area) <= Math.Max(1e-5, area * 1e-7);
        }

        private static bool BodyMatches(UFSession uf, Ug11BodyMeasure measure, Map detail, double[][] corners,
            double[] bounds, double volume, out Map shape, out Map native)
        {
            Body body = measure.Body;
            object[] vertices = new object[8];
            List<object> edges = new List<object>(), faces = new List<object>();
            List<object> nativeEdges = new List<object>(), nativeFaces = new List<object>();
            shape = new Map(StringComparer.Ordinal) { { "vertices_mm", vertices }, { "edges", edges }, { "faces", faces } };
            native = new Map(StringComparer.Ordinal)
            {
                { "body_id", measure.Id }, { "body_tag", measure.TagText }, { "volume_mm3", measure.VolumeMm3 },
                { "expected_volume_mm3", volume }, { "faces", nativeFaces }, { "edges", nativeEdges }
            };
            bool boundsMatch = Near(Box.ExactAxisAlignedBoundingBox(body), bounds, Box.CoordinateToleranceMm);
            native.Add("bounding_box_matches", boundsMatch);
            if (!measure.IsSolid || !boundsMatch || !Box.BoxVolumeMatches(volume, measure.VolumeMm3) ||
                !HealthyBody(detail) || !Object.Equals(detail["body_tag"], measure.TagText))
                return false;

            Edge[] actualEdges = body.GetEdges();
            Face[] actualFaces = body.GetFaces();
            if (actualEdges.Length != 12 || actualFaces.Length != 6) return false;
            var indices = new Dictionary<Tag, int>();
            var segments = new HashSet<int>();
            var adjacency = new Dictionary<Tag, HashSet<Tag>>();
            foreach (Edge edge in actualEdges)
            {
                Point3d start, end;
                edge.GetVertices(out start, out end);
                double[] a = Box.Point(start), b = Box.Point(end);
                int x = Vertex(a, corners), y = Vertex(b, corners), bit = x ^ y;
                if (edge.SolidEdgeType != Edge.EdgeType.Linear || x < 0 || y < 0 ||
                    (bit != 1 && bit != 2 && bit != 4) || !segments.Add(8 * Math.Min(x, y) + Math.Max(x, y)))
                    return false;
                vertices[x] = a;
                vertices[y] = b;
                indices.Add(edge.Tag, edges.Count);
                edges.Add(new int[] { x, y });
                var adjacent = new HashSet<Tag>();
                List<string> tags = new List<string>();
                foreach (Face face in edge.GetFaces())
                {
                    adjacent.Add(face.Tag);
                    tags.Add(face.Tag.ToString());
                }
                if (tags.Count != 2 || adjacent.Count != 2) return false;
                adjacency.Add(edge.Tag, adjacent);
                tags.Sort(StringComparer.Ordinal);
                nativeEdges.Add(new Map(StringComparer.Ordinal)
                {
                    { "edge_tag", edge.Tag.ToString() }, { "edge_id", edge.JournalIdentifier },
                    { "endpoints_mm", new double[][] { a, b } }, { "adjacent_face_tags", tags }
                });
            }
            var measured = new Dictionary<string, Map>(StringComparer.Ordinal);
            foreach (Map row in (List<object>)detail["faces"]) measured.Add((string)row["tag"], row);
            var sides = new HashSet<int>();
            foreach (Face face in actualFaces)
            {
                var boundary = new List<int>();
                var points = new HashSet<int>();
                foreach (Edge edge in face.GetEdges())
                {
                    int index;
                    if (!indices.TryGetValue(edge.Tag, out index) || !adjacency[edge.Tag].Remove(face.Tag)) return false;
                    boundary.Add(index);
                    points.UnionWith((int[])edges[index]);
                }
                int mask = 0;
                foreach (int k in points) mask |= 1 << k;
                if (boundary.Count != 4 || !sides.Add(mask)) return false;
                faces.Add(boundary.ToArray());
                Map observation;
                bool matches = FaceMatches(uf, face, points, corners, measured[face.Tag.ToString()], out observation);
                nativeFaces.Add(observation);
                if (!matches) return false;
            }
            return true;
        }

        private static bool ExpressionUnitsMatch(Map expr, string expectedUnits)
        {
            return expr != null && expr.ContainsKey("units") && Object.Equals(expr["units"], expectedUnits);
        }

        internal static bool VerifyPatternDefinition(M3FeaturePatternRequest request, string featureId,
            Ug11FeaturePatternDefinition actual, Ug11FeaturePatternDefinition committed)
        {
            if (actual == null || actual.FeatureId != featureId || actual.SeedFeatureId != request.SeedFeatureId ||
                actual.Method != "Simple" || actual.OutputOption != "PatternFeature" ||
                actual.ExpressionOption != "CreateNew" || actual.SeedOnly || actual.FrameOnly ||
                actual.Stagger != "None" || !actual.ReferenceInferred || actual.ReferencePointMm == null)
                return false;

            int expectedInstances = request.Count1 * (request.Mode == "rectangular" ? request.Count2 : 1) - 1;
            if (actual.Instances == null || actual.Instances.Count != expectedInstances)
                return false;

            bool modeOk;
            if (request.Mode == "circular")
            {
                modeOk = actual.PatternType == "Circular" && actual.Orientation == "FollowPattern" &&
                    actual.IncludeSeed && !actual.Flip && !actual.UseRadial &&
                    actual.SpaceType == "Offset" && actual.PitchOption == "Angle" &&
                    ReadSupport.NearlyEqualTol(actual.Count, request.Count1, 1e-9) &&
                    ReadSupport.NearlyEqualTol(actual.Angle, request.AngleDeg, 1e-9) &&
                    ExpressionUnitsMatch(actual.CountExpression, null) &&
                    ExpressionUnitsMatch(actual.AngleExpression, "Degrees") &&
                    Near(actual.AxisOrigin, request.AxisOriginMm, 1e-8) &&
                    Near(actual.AxisDirection, request.AxisDirection, 1e-8);
            }
            else
            {
                modeOk = actual.PatternType == "Linear" && actual.Orientation == "Fixed" &&
                    actual.UseY == (request.Mode == "rectangular") &&
                    !actual.XFlip && !actual.XSymmetry && actual.XSpaceType == "Offset" &&
                    ExpressionUnitsMatch(actual.XCountExpression, null) &&
                    ExpressionUnitsMatch(actual.XPitchExpression, "MilliMeter") &&
                    ReadSupport.NearlyEqualTol(actual.XCount, request.Count1, 1e-9) &&
                    ReadSupport.NearlyEqualTol(actual.XPitch, request.Pitch1Mm, 1e-9) &&
                    Near(actual.XDirection, request.Direction1, 1e-8);
                if (modeOk && request.Mode == "rectangular")
                {
                    modeOk = !actual.YFlip && !actual.YSymmetry && actual.YSpaceType == "Offset" &&
                        ExpressionUnitsMatch(actual.YCountExpression, null) &&
                        ExpressionUnitsMatch(actual.YPitchExpression, "MilliMeter") &&
                        ReadSupport.NearlyEqualTol(actual.YCount, request.Count2, 1e-9) &&
                        ReadSupport.NearlyEqualTol(actual.YPitch, request.Pitch2Mm, 1e-9) &&
                        Near(actual.YDirection, request.Direction2, 1e-8);
                }
            }
            return modeOk && (committed == null ||
                M2Json.CanonicalText(actual.ToMap()) == M2Json.CanonicalText(committed.ToMap()));
        }

        internal static bool PatternCoverage(UFSession uf, M3FeaturePatternRequest request,
            Ug11ExpectedPattern expected, Ug11FeaturePatternDefinition actual,
            List<Ug11BodyMeasure> measures, Dictionary<string, Map> details,
            string seedBodyTag, out Map geometry)
        {
            var measuresByTag = new Dictionary<string, Ug11BodyMeasure>(StringComparer.Ordinal);
            foreach (Ug11BodyMeasure m in measures)
                if (m != null && !String.IsNullOrEmpty(m.TagText)) measuresByTag[m.TagText] = m;

            Map seedShape = null, seedNative = null;
            Ug11BodyMeasure seedMeasure;
            Map seedDetail;
            bool ok = !String.IsNullOrEmpty(seedBodyTag) &&
                measuresByTag.TryGetValue(seedBodyTag, out seedMeasure) &&
                details.TryGetValue(seedBodyTag, out seedDetail) &&
                BodyMatches(uf, seedMeasure, seedDetail, expected.InstanceCorners[0],
                    expected.InstanceBoundsMm[0], expected.VolumeMm3, out seedShape, out seedNative);

            List<Map> instances = actual == null ? null : actual.Instances;
            if (instances == null || instances.Count != expected.InstanceCorners.Count - 1) ok = false;

            var used = new HashSet<string>(StringComparer.Ordinal);
            var rows = new List<object>();
            var shapes = new List<object> { seedShape };
            int ny = request.Mode == "rectangular" ? request.Count2 : 1;

            for (int n = 1; n < expected.InstanceCorners.Count; n++)
            {
                int matches = 0;
                Map chosen = null, chosenShape = null, chosenNative = null;
                if (instances != null)
                {
                    foreach (Map row in instances)
                    {
                        string bodyTag = row["body_tag"] as string;
                        Ug11BodyMeasure candMeasure;
                        Map candDetail, candShape, candNative;
                        if (String.IsNullOrEmpty(bodyTag) || used.Contains(bodyTag) ||
                            !measuresByTag.TryGetValue(bodyTag, out candMeasure) ||
                            !details.TryGetValue(bodyTag, out candDetail))
                            continue;
                        if (BodyMatches(uf, candMeasure, candDetail, expected.InstanceCorners[n],
                            expected.InstanceBoundsMm[n], expected.VolumeMm3, out candShape, out candNative))
                        {
                            matches++;
                            chosen = row;
                            chosenShape = candShape;
                            chosenNative = candNative;
                        }
                    }
                }
                if (matches != 1)
                {
                    ok = false;
                    rows.Add(new Map(StringComparer.Ordinal) { { "expected_index", n }, { "matches", matches } });
                    shapes.Add(null);
                    continue;
                }
                used.Add((string)chosen["body_tag"]);
                rows.Add(new Map(StringComparer.Ordinal)
                {
                    { "expected_index", n },
                    { "index1", n / ny },
                    { "index2", n % ny },
                    { "instance_id", chosen["instance_id"] },
                    { "output_feature_id", chosen["output_feature_id"] },
                    { "body_id", chosen["body_id"] },
                    { "shape", chosenShape },
                    { "native_geometry", chosenNative }
                });
                shapes.Add(chosenShape);
            }
            if (instances == null || used.Count != instances.Count) ok = false;

            geometry = new Map(StringComparer.Ordinal)
            {
                { "status", ok ? "VERIFIED" : "MISMATCH" },
                { "matches", ok },
                { "seed", seedShape },
                { "seed_native_geometry", seedNative },
                { "instances", rows },
                { "oracle_bodies_in_expected_order", shapes },
                { "count_includes_seed", true },
                { "seed_feature_id", request.SeedFeatureId }
            };
            return ok;
        }

        private static int ParseCount(double value)
        {
            if (!ReadSupport.IsFinite(value) || value != Math.Floor(value) || value < 2.0 || value > 32.0)
                throw new InvalidOperationException("Unsupported instance count.");
            return (int)value;
        }

        internal static Ug11TagIndependentPatternDefinition ValidateExistingPattern(
            Session session, UFSession uf, Part part,
            Ug11FeaturePatternDefinition d, List<Ug11BodyMeasure> measures)
        {
            if (d.PatternType != "Linear" && d.PatternType != "Circular")
                throw new InvalidOperationException("Unsupported native pattern type.");
            M3FeaturePatternRequest req = new M3FeaturePatternRequest
            {
                RevisionId = "preservation",
                SeedFeatureId = d.SeedFeatureId
            };
            if (d.PatternType == "Circular")
            {
                req.Mode = "circular";
                req.Count1 = ParseCount(d.Count);
                req.AngleDeg = d.Angle;
                req.AxisOriginMm = d.AxisOrigin;
                req.AxisDirection = d.AxisDirection;
            }
            else
            {
                req.Mode = d.UseY ? "rectangular" : "linear";
                req.Count1 = ParseCount(d.XCount);
                req.Pitch1Mm = d.XPitch;
                req.Direction1 = d.XDirection;
                if (d.UseY)
                {
                    req.Count2 = ParseCount(d.YCount);
                    req.Pitch2Mm = d.YPitch;
                    req.Direction2 = d.YDirection;
                }
            }
            M3FeaturePatternRequest normalized = NormalizeAndValidateRequest(req);
            if (!VerifyPatternDefinition(normalized, d.FeatureId, d, null))
                throw new InvalidOperationException("Existing pattern definition is outside supported domain: " + d.FeatureId);

            Feature seed = ReadSupport.FindFeature(part, normalized.SeedFeatureId);
            double[] seedBox;
            Body seedBody = SeedBox(session, uf, part, seed, false, out seedBox);
            Ug11ExpectedPattern expected = new Ug11ExpectedPattern(seedBox, normalized);

            var details = new Dictionary<string, Map>(StringComparer.Ordinal);
            string seedBodyTag = seedBody.Tag.ToString();
            details[seedBodyTag] = Ug11ExtrudeSupport.CaptureAuditedBodyGeometry(part, seedBody);
            foreach (Map row in d.Instances)
            {
                string bodyId = row["body_id"] as string;
                Body body = ReadSupport.FindBody(part, bodyId);
                string tag = body.Tag.ToString();
                if (!String.Equals(tag, row["body_tag"] as string, StringComparison.Ordinal))
                    throw new InvalidOperationException("Pattern instance body tag mismatch.");
                details[tag] = Ug11ExtrudeSupport.CaptureAuditedBodyGeometry(part, body);
            }

            Map geometry;
            if (!PatternCoverage(uf, normalized, expected, d, measures, details, seedBodyTag, out geometry))
                throw new InvalidOperationException("Existing pattern instances do not match expected geometry: " + d.FeatureId);

            int masterCount = 0;
            foreach (Feature f in part.Features.GetFeatures())
            {
                Feature container = f == null ? null : f.ContainerFeature as Feature;
                if (f != null && f.FeatureType == "MASTER SNAPSHOT BODY" && container != null &&
                    container.Tag.ToString() == d.FeatureTag && Ug11FeaturePatternFactory.HasParent(f, seed))
                    masterCount++;
            }
            if (masterCount != 1)
                throw new InvalidOperationException("Existing pattern lacks a single MASTER SNAPSHOT BODY: " + d.FeatureId);

            var instanceBoundsById = new SortedDictionary<string, double[]>(StringComparer.Ordinal);
            List<object> matchedRows = geometry["instances"] as List<object>;
            foreach (object obj in matchedRows)
            {
                Map row = obj as Map;
                int expectedIdx = (int)row["expected_index"];
                string instanceId = (string)row["instance_id"];
                instanceBoundsById.Add(instanceId, expected.InstanceBoundsMm[expectedIdx]);
            }

            return new Ug11TagIndependentPatternDefinition(
                d, ReadSupport.RequiredJournalId(seedBody, "pattern seed body"), seedBox, instanceBoundsById);
        }

        private static bool Vector(object value, int length, out double[] vector)
        {
            vector = value as double[];
            if (vector == null || vector.Length != length) return false;
            foreach (double x in vector) if (!ReadSupport.IsFinite(x)) return false;
            return true;
        }
        private static double Dot(double[] a, double[] b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
        private static double Norm(double[] a) { return Math.Sqrt(Dot(a, a)); }
        private static double[] Cross(double[] a, double[] b) { return new double[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] }; }
        private static bool UvNear(double a, double b)
        { return ReadSupport.IsFinite(a) && ReadSupport.IsFinite(b) && Math.Abs(a - b) <= UvFactor * Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b))); }
        private static double PointTolerance(double scale) { return Math.Min(1e-7, UvFactor * Math.Max(1.0, scale)); }

        private static bool HealthyBody(Map detail)
        {
            if (detail == null || !detail.ContainsKey("consistency_fault_count") || !Object.Equals(detail["consistency_fault_count"], 0))
                return false;
            object types, tags;
            if (!detail.TryGetValue("consistency_fault_types", out types) || !detail.TryGetValue("consistency_fault_tags", out tags))
                return false;
            IList typeList = types as IList, tagList = tags as IList;
            return typeList != null && tagList != null && typeList.Count == 0 && tagList.Count == 0;
        }

        private static bool UvFacePair(Map left, Map right, double bodyScale,
            out Map normalizedLeft, out Map normalizedRight, out Map evidence)
        {
            normalizedLeft = null;
            normalizedRight = null;
            evidence = new Map(StringComparer.Ordinal);
            if (left == null || right == null || !left.ContainsKey("tag") || !right.ContainsKey("tag") ||
                !Object.Equals(left["tag"], right["tag"]) ||
                !left.ContainsKey("native_type") || !right.ContainsKey("native_type") ||
                !Object.Equals(left["native_type"], 22) || !Object.Equals(right["native_type"], 22))
                return false;
            object lv, rv;
            double[] leftUv, rightUv, leftOrigin, rightOrigin, leftDirection, rightDirection;
            if (!left.TryGetValue("uv_limits", out lv) || !right.TryGetValue("uv_limits", out rv) || !Vector(lv, 4, out leftUv) || !Vector(rv, 4, out rightUv) ||
                !left.TryGetValue("origin_mm", out lv) || !right.TryGetValue("origin_mm", out rv) || !Vector(lv, 3, out leftOrigin) || !Vector(rv, 3, out rightOrigin) ||
                !left.TryGetValue("direction", out lv) || !right.TryGetValue("direction", out rv) || !Vector(lv, 3, out leftDirection) || !Vector(rv, 3, out rightDirection))
                return false;
            if (!(leftUv[0] < leftUv[1] && leftUv[2] < leftUv[3] && rightUv[0] < rightUv[1] && rightUv[2] < rightUv[3]))
                return false;
            for (int i = 0; i < 4; i++) if (!UvNear(leftUv[i], rightUv[i])) return false;
            if (!left.TryGetValue("surface_samples", out lv) || !right.TryGetValue("surface_samples", out rv)) return false;
            List<object> ls = lv as List<object>, rs = rv as List<object>;
            if (ls == null || rs == null || ls.Count != 25 || rs.Count != 25) return false;
            object lsense, rsense;
            if (!left.TryGetValue("normal_sense", out lsense) || !right.TryGetValue("normal_sense", out rsense) ||
                !(lsense is int) || !(rsense is int) || Math.Abs((int)lsense) != 1 || Math.Abs((int)rsense) != 1)
                return false;

            List<object>[] source = new List<object>[] { ls, rs };
            double[][] limits = new double[][] { leftUv, rightUv };
            double[][] origins = new double[][] { leftOrigin, rightOrigin };
            double[][] directions = new double[][] { leftDirection, rightDirection };
            List<object>[] normalized = new List<object>[] { new List<object>(), new List<object>() };
            double maxPointDelta = 0.0, maxUvDelta = 0.0, maxPlane = 0.0, maxAffine = 0.0, maxNormalError = 0.0, maxTangentError = 0.0;
            for (int i = 0; i < 4; i++) maxUvDelta = Math.Max(maxUvDelta, Math.Abs(leftUv[i] - rightUv[i]));

            for (int side = 0; side < 2; side++)
            {
                Map first = source[side][0] as Map;
                double[] baseUv, basePoint;
                if (first == null || !first.TryGetValue("uv", out lv) || !Vector(lv, 2, out baseUv) ||
                    !first.TryGetValue("point_mm", out lv) || !Vector(lv, 3, out basePoint))
                    return false;
                double[] origin = origins[side], direction = directions[side];
                double dlen = Norm(direction);
                if (!ReadSupport.IsFinite(dlen) || dlen <= 0.0 || Math.Abs(dlen - 1.0) > UvFactor) return false;
                int sense = (int)(side == 0 ? lsense : rsense);
                for (int i = 0; i < 25; i++)
                {
                    Map sample = source[side][i] as Map;
                    double[] uv, point, normal, du, dv;
                    if (sample == null || !sample.TryGetValue("uv", out lv) || !Vector(lv, 2, out uv) ||
                        !sample.TryGetValue("point_mm", out lv) || !Vector(lv, 3, out point) ||
                        !sample.TryGetValue("normal", out lv) || !Vector(lv, 3, out normal) ||
                        !sample.TryGetValue("du", out lv) || !Vector(lv, 3, out du) ||
                        !sample.TryGetValue("dv", out lv) || !Vector(lv, 3, out dv))
                        return false;
                    double expectedU = limits[side][0] + (limits[side][1] - limits[side][0]) * (i / 5) / 4.0;
                    double expectedV = limits[side][2] + (limits[side][3] - limits[side][2]) * (i % 5) / 4.0;
                    if (uv[0] != expectedU || uv[1] != expectedV) return false;
                    double scale = bodyScale;
                    for (int j = 0; j < 3; j++) scale = Math.Max(scale, Math.Max(Math.Abs(point[j]), Math.Abs(origin[j])));
                    double pointTolerance = PointTolerance(scale);
                    double nlen = Norm(normal), ulen = Norm(du), vlen = Norm(dv), crosslen = Norm(Cross(du, dv));
                    if (!ReadSupport.IsFinite(nlen) || !ReadSupport.IsFinite(ulen) || !ReadSupport.IsFinite(vlen) ||
                        !ReadSupport.IsFinite(crosslen) || ulen <= 1e-12 || vlen <= 1e-12 || crosslen <= 1e-12 ||
                        Math.Abs(nlen - 1.0) > UvFactor)
                        return false;
                    double normalError = Math.Abs(1.0 - Dot(normal, direction) / (nlen * dlen));
                    double tangency = Math.Max(Math.Abs(Dot(normal, du)) / (nlen * ulen), Math.Abs(Dot(normal, dv)) / (nlen * vlen));
                    double crossError = Math.Abs(1.0 - sense * Dot(normal, Cross(du, dv)) / (nlen * crosslen));
                    if (!ReadSupport.IsFinite(normalError) || !ReadSupport.IsFinite(tangency) || !ReadSupport.IsFinite(crossError) ||
                        normalError > UvFactor || tangency > UvFactor || crossError > UvFactor)
                        return false;
                    double[] delta = new double[3], affine = new double[3];
                    for (int j = 0; j < 3; j++)
                    {
                        delta[j] = point[j] - origin[j];
                        affine[j] = point[j] - (basePoint[j] + du[j] * (uv[0] - baseUv[0]) + dv[j] * (uv[1] - baseUv[1]));
                    }
                    double plane = Math.Abs(Dot(delta, direction)) / dlen, affineError = Norm(affine);
                    if (!ReadSupport.IsFinite(plane) || !ReadSupport.IsFinite(affineError) ||
                        plane > pointTolerance || affineError > pointTolerance)
                        return false;
                    maxPlane = Math.Max(maxPlane, plane);
                    maxAffine = Math.Max(maxAffine, affineError);
                    maxNormalError = Math.Max(maxNormalError, Math.Max(normalError, crossError));
                    maxTangentError = Math.Max(maxTangentError, tangency);
                    Map sampleCopy = new Map(sample, StringComparer.Ordinal);
                    sampleCopy["uv"] = "<validated UV>";
                    sampleCopy["point_mm"] = "<validated planar point>";
                    normalized[side].Add(sampleCopy);
                    if (side == 1)
                    {
                        Map other = source[0][i] as Map;
                        double[] priorUv, priorPoint;
                        if (other == null || !other.TryGetValue("uv", out lv) || !Vector(lv, 2, out priorUv) ||
                            !other.TryGetValue("point_mm", out lv) || !Vector(lv, 3, out priorPoint))
                            return false;
                        for (int j = 0; j < 2; j++)
                        {
                            if (!UvNear(priorUv[j], uv[j])) return false;
                            maxUvDelta = Math.Max(maxUvDelta, Math.Abs(priorUv[j] - uv[j]));
                        }
                        double[] displacement = new double[3];
                        for (int j = 0; j < 3; j++)
                        {
                            displacement[j] = point[j] - priorPoint[j];
                            scale = Math.Max(scale, Math.Abs(priorPoint[j]));
                        }
                        double pd = Norm(displacement);
                        if (!ReadSupport.IsFinite(pd) || pd > PointTolerance(scale)) return false;
                        maxPointDelta = Math.Max(maxPointDelta, pd);
                    }
                }
            }
            normalizedLeft = new Map(left, StringComparer.Ordinal);
            normalizedRight = new Map(right, StringComparer.Ordinal);
            normalizedLeft["uv_limits"] = "<validated UV limits>";
            normalizedRight["uv_limits"] = "<validated UV limits>";
            normalizedLeft["surface_samples"] = normalized[0];
            normalizedRight["surface_samples"] = normalized[1];
            evidence = new Map(StringComparer.Ordinal)
            {
                { "face_tag", left["tag"] }, { "max_uv_delta", maxUvDelta }, { "max_point_delta_mm", maxPointDelta },
                { "max_plane_residual_mm", maxPlane }, { "max_affine_residual_mm", maxAffine },
                { "max_normal_error", maxNormalError }, { "max_tangent_error", maxTangentError }, { "body_scale_mm", bodyScale }
            };
            return true;
        }

        private static object DiagnosticJson(object value)
        {
            if (value is double && !ReadSupport.IsFinite((double)value))
                return ((double)value).ToString(CultureInfo.InvariantCulture);
            if (value == null || value is string || value is bool || value is int || value is long || value is double || value is decimal)
                return value;
            if (value is float) return (double)(float)value;
            if (value is short || value is ushort || value is byte || value is sbyte || value is uint)
                return Convert.ToInt64(value, CultureInfo.InvariantCulture);
            IDictionary map = value as IDictionary;
            if (map != null)
            {
                Map result = new Map(StringComparer.Ordinal);
                foreach (DictionaryEntry row in map)
                {
                    if (!(row.Key is string)) throw new InvalidOperationException("Unsupported diagnostic map key.");
                    result.Add((string)row.Key, DiagnosticJson(row.Value));
                }
                return result;
            }
            Array array = value as Array;
            if (array != null)
            {
                List<object> dimensions = new List<object>(), lowerBounds = new List<object>(), values = new List<object>();
                for (int i = 0; i < array.Rank; i++) { dimensions.Add(array.GetLength(i)); lowerBounds.Add(array.GetLowerBound(i)); }
                foreach (object item in array) values.Add(DiagnosticJson(item));
                return new Map(StringComparer.Ordinal)
                {
                    { "array_rank", array.Rank }, { "dimensions", dimensions },
                    { "lower_bounds", lowerBounds }, { "values", values }
                };
            }
            IEnumerable sequence = value as IEnumerable;
            if (sequence != null)
            {
                List<object> result = new List<object>();
                foreach (object item in sequence) result.Add(DiagnosticJson(item));
                return result;
            }
            throw new InvalidOperationException("Unsupported diagnostic value: " + value.GetType().Name);
        }

        private static bool AreaEqual(object left, object right, out long ulps)
        {
            ulps = -1;
            if (!(left is double) || !(right is double)) return false;
            double a = (double)left, b = (double)right;
            if (!ReadSupport.IsFinite(a) || !ReadSupport.IsFinite(b) || a < 0.0 || b < 0.0) return false;
            long x = BitConverter.DoubleToInt64Bits(a), y = BitConverter.DoubleToInt64Bits(b);
            if (x < 0 || y < 0) return false;
            ulps = x >= y ? x - y : y - x;
            return ulps <= 8;
        }

        internal static bool PatternGeometryCompare(object before, object after, string path, List<object> differences)
        {
            if (before == null || after == null)
            {
                if (before == after) return true;
                differences.Add(new Map(StringComparer.Ordinal) { { "path", path }, { "reason", "null differs" } });
                return false;
            }
            IDictionary a = before as IDictionary, b = after as IDictionary;
            if (a != null || b != null)
            {
                if (a == null || b == null || a.Count != b.Count)
                {
                    differences.Add(new Map(StringComparer.Ordinal) { { "path", path }, { "reason", "map differs" } });
                    return false;
                }
                bool same = true;
                foreach (DictionaryEntry item in a)
                {
                    if (!(item.Key is string) || !b.Contains(item.Key))
                    {
                        differences.Add(new Map(StringComparer.Ordinal) { { "path", path }, { "reason", "map key differs" } });
                        same = false;
                        continue;
                    }
                    string child = path + "/" + (string)item.Key;
                    if (!PatternGeometryCompare(item.Value, b[item.Key], child, differences)) same = false;
                }
                return same;
            }
            Array arrayBefore = before as Array, arrayAfter = after as Array;
            if ((arrayBefore != null && arrayBefore.Rank > 1) || (arrayAfter != null && arrayAfter.Rank > 1))
            {
                if (arrayBefore == null || arrayAfter == null || arrayBefore.Rank != arrayAfter.Rank || arrayBefore.Length != arrayAfter.Length)
                {
                    differences.Add(new Map(StringComparer.Ordinal) { { "path", path }, { "reason", "array shape differs" } });
                    return false;
                }
                for (int d = 0; d < arrayBefore.Rank; d++)
                {
                    if (arrayBefore.GetLength(d) != arrayAfter.GetLength(d))
                    {
                        differences.Add(new Map(StringComparer.Ordinal) { { "path", path }, { "reason", "array dimensions differ" } });
                        return false;
                    }
                }
                IEnumerator ae = arrayBefore.GetEnumerator(), be = arrayAfter.GetEnumerator();
                bool same = true;
                int i = 0;
                while (ae.MoveNext() && be.MoveNext())
                {
                    if (!PatternGeometryCompare(ae.Current, be.Current, path + "/flat/" + i, differences)) same = false;
                    i++;
                }
                return same;
            }
            IList x = before as IList, y = after as IList;
            if (x != null || y != null)
            {
                if (x == null || y == null || x.Count != y.Count)
                {
                    differences.Add(new Map(StringComparer.Ordinal) { { "path", path }, { "reason", "list differs" } });
                    return false;
                }
                bool same = true;
                for (int i = 0; i < x.Count; i++)
                    if (!PatternGeometryCompare(x[i], y[i], path + "/" + i, differences)) same = false;
                return same;
            }
            string[] parts = path.Split('/');
            int instanceIndex, faceIndex;
            bool isMassProp =
                (parts.Length == 7 && parts[1] == "instances" &&
                    Int32.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out instanceIndex) && instanceIndex >= 0 &&
                    parts[3] == "native_geometry" && parts[4] == "faces" &&
                    Int32.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out faceIndex) && faceIndex >= 0 &&
                    parts[6] == "area_mm2") ||
                (parts.Length == 5 && parts[1] == "instances" &&
                    Int32.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out instanceIndex) && instanceIndex >= 0 &&
                    parts[3] == "native_geometry" && parts[4] == "volume_mm3") ||
                (parts.Length == 5 && parts[1] == "seed_native_geometry" && parts[2] == "faces" &&
                    Int32.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out faceIndex) && faceIndex >= 0 &&
                    parts[4] == "area_mm2") ||
                (parts.Length == 3 && parts[1] == "seed_native_geometry" && parts[2] == "volume_mm3");
            if (isMassProp)
            {
                long ulps;
                bool same = AreaEqual(before, after, out ulps);
                differences.Add(new Map(StringComparer.Ordinal)
                {
                    { "path", path }, { "before", DiagnosticJson(before) },
                    { "after", DiagnosticJson(after) }, { "ulp_distance", ulps }, { "accepted", same }
                });
                return same;
            }
            bool exact = before.GetType() == after.GetType() && Object.Equals(before, after);
            if (exact && before is double)
                exact = BitConverter.DoubleToInt64Bits((double)before) == BitConverter.DoubleToInt64Bits((double)after);
            if (!exact)
            {
                differences.Add(new Map(StringComparer.Ordinal)
                {
                    { "path", path }, { "reason", "value differs" },
                    { "before", DiagnosticJson(before) }, { "after", DiagnosticJson(after) },
                    { "before_type", before.GetType().FullName }, { "after_type", after.GetType().FullName }
                });
                return false;
            }
            return true;
        }

        internal static bool DetailedPatternBodyCompare(Map before, Map after, out Map evidence)
        {
            List<object> areas = new List<object>(), uvEvidence = new List<object>();
            bool ok = before != null && after != null;
            Map left = before == null ? null : new Map(before, StringComparer.Ordinal);
            Map right = after == null ? null : new Map(after, StringComparer.Ordinal);
            object lfaces = null, rfaces = null;
            if (before != null) before.TryGetValue("faces", out lfaces);
            if (after != null) after.TryGetValue("faces", out rfaces);
            List<object> lf = lfaces as List<object>, rf = rfaces as List<object>;
            if (lf == null || rf == null || lf.Count != 6 || rf.Count != 6 || !HealthyBody(before) || !HealthyBody(after)) ok = false;
            double bodyScale = 1.0;
            if (lf != null && rf != null)
            {
                foreach (object value in lf)
                {
                    Map face = value as Map;
                    object boxValue;
                    double[] box;
                    if (face == null || !face.TryGetValue("box_mm", out boxValue) || !Vector(boxValue, 6, out box))
                    {
                        ok = false;
                        continue;
                    }
                    foreach (double coordinate in box) bodyScale = Math.Max(bodyScale, Math.Abs(coordinate));
                }
            }
            List<object> lc = new List<object>(), rc = new List<object>();
            if (lf != null && rf != null && lf.Count == rf.Count)
            {
                for (int i = 0; i < lf.Count; i++)
                {
                    Map l = lf[i] as Map, r = rf[i] as Map;
                    if (l == null || r == null || !l.ContainsKey("tag") || !r.ContainsKey("tag") ||
                        !l.ContainsKey("area_mm2") || !r.ContainsKey("area_mm2"))
                    {
                        ok = false;
                        continue;
                    }
                    long distance = -1;
                    bool area = Object.Equals(l["tag"], r["tag"]) && AreaEqual(l["area_mm2"], r["area_mm2"], out distance);
                    if (!Object.Equals(l["tag"], r["tag"])) distance = -1;
                    areas.Add(new Map(StringComparer.Ordinal)
                    {
                        { "face_tag_before", l["tag"] }, { "face_tag_after", r["tag"] },
                        { "before", DiagnosticJson(l["area_mm2"]) }, { "after", DiagnosticJson(r["area_mm2"]) },
                        { "ulp_distance", distance }, { "accepted", area }
                    });
                    if (!area) ok = false;
                    Map lcopy, rcopy, faceUv;
                    bool uv = UvFacePair(l, r, bodyScale, out lcopy, out rcopy, out faceUv);
                    if (!uv)
                    {
                        ok = false;
                        lcopy = new Map(l, StringComparer.Ordinal);
                        rcopy = new Map(r, StringComparer.Ordinal);
                    }
                    uvEvidence.Add(new Map(StringComparer.Ordinal) { { "face_tag", l["tag"] }, { "validated", uv }, { "details", faceUv } });
                    lcopy["area_mm2"] = 0.0;
                    rcopy["area_mm2"] = 0.0;
                    lc.Add(lcopy);
                    rc.Add(rcopy);
                }
            }
            if (left != null) left["faces"] = lc;
            if (right != null) right["faces"] = rc;
            bool remainder = ok && left != null && right != null &&
                F12BodyGeometrySnapshot.Canonical(left) == F12BodyGeometrySnapshot.Canonical(right);
            List<object> differences = new List<object>();
            if (!remainder && left != null && right != null)
                PatternGeometryCompare(left, right, "/body", differences);
            evidence = new Map(StringComparer.Ordinal)
            {
                { "areas", areas }, { "uv_validation", uvEvidence },
                { "non_area_record_exact_after_validated_uv", remainder }, { "differences", differences }
            };
            return ok && remainder;
        }

        internal static bool PatternBodyPrintsCompare(
            Dictionary<string, string> before,
            Dictionary<string, string> after,
            Dictionary<string, Map> beforeDetails,
            Dictionary<string, Map> afterDetails,
            HashSet<string> allowed,
            out Map evidence)
        {
            Map strict;
            Ug11ExtrudeSupport.BodyFingerprintsEqual(before, after, out strict);
            List<object> details = new List<object>();
            bool ok = before != null && after != null && before.Count == after.Count;
            if (before != null)
            {
                foreach (KeyValuePair<string, string> row in before)
                {
                    string current;
                    if (after == null || !after.TryGetValue(row.Key, out current)) { ok = false; continue; }
                    bool eligible = allowed != null && allowed.Contains(row.Key);
                    if (row.Value == current && !eligible) continue;
                    Map b = null, a = null, detail = null;
                    if (beforeDetails != null) beforeDetails.TryGetValue(row.Key, out b);
                    if (afterDetails != null) afterDetails.TryGetValue(row.Key, out a);
                    bool permitted = eligible && b != null && a != null && DetailedPatternBodyCompare(b, a, out detail);
                    if (detail == null) detail = new Map(StringComparer.Ordinal)
                        { { "reason", "body is not an eligible verified pattern/mirror output or details are missing" } };
                    details.Add(new Map(StringComparer.Ordinal)
                    {
                        { "body_tag", row.Key }, { "accepted_area_only", permitted }, { "comparison", detail },
                        { "raw_before", !eligible || b == null || row.Value == current ? null : DiagnosticJson(b) },
                        { "raw_after", !eligible || a == null || row.Value == current ? null : DiagnosticJson(a) }
                    });
                    if (!permitted) ok = false;
                }
            }
            if (after != null)
                foreach (string tag in after.Keys) if (before == null || !before.ContainsKey(tag)) ok = false;
            evidence = new Map(StringComparer.Ordinal)
            {
                { "status", ok ? "VERIFIED" : "MISMATCH" },
                { "strict_f12", strict },
                { "differences", details }
            };
            return ok;
        }

        private static bool SamePatternDefinition(Ug11TagIndependentPatternDefinition before,
            Ug11TagIndependentPatternDefinition after, bool reopen, bool downstream)
        {
            Map left = before.ToMap(), right = after.ToMap();
            if (reopen || downstream)
            {
                string leftSeed = (string)left["seed_body_id"];
                string rightSeed = (string)right["seed_body_id"];
                if (downstream ? !ReadSupport.JournalIdentifiersSameTopology(leftSeed, rightSeed) :
                    !ReadSupport.JournalIdentifiersNear(leftSeed, rightSeed))
                    return false;
                right["seed_body_id"] = leftSeed;

                if (!downstream && !Near((double[])left["seed_bounds_mm"], (double[])right["seed_bounds_mm"], 1e-8))
                    return false;
                right["seed_bounds_mm"] = left["seed_bounds_mm"];

                if (!downstream && !Near((double[])left["reference_point_mm"], (double[])right["reference_point_mm"], 1e-8))
                    return false;
                right["reference_point_mm"] = left["reference_point_mm"];

                foreach (string vecKey in new string[] { "x_direction", "y_direction", "axis_origin", "axis_direction" })
                {
                    if (left.ContainsKey(vecKey) != right.ContainsKey(vecKey)) return false;
                    if (!left.ContainsKey(vecKey)) continue;
                    if (!Near((double[])left[vecKey], (double[])right[vecKey], 1e-8)) return false;
                    right[vecKey] = left[vecKey];
                }

                List<object> leftInst = left["instances"] as List<object>;
                List<object> rightInst = right["instances"] as List<object>;
                if (leftInst == null || rightInst == null || leftInst.Count != rightInst.Count) return false;
                for (int i = 0; i < leftInst.Count; i++)
                {
                    Map li = leftInst[i] as Map;
                    Map ri = rightInst[i] as Map;
                    if (li == null || ri == null) return false;
                    foreach (string idKey in new string[] { "instance_id", "output_feature_id", "body_id" })
                    {
                        string la = (string)li[idKey];
                        string rb = (string)ri[idKey];
                        if (downstream ? !ReadSupport.JournalIdentifiersSameTopology(la, rb) :
                            !ReadSupport.JournalIdentifiersNear(la, rb))
                            return false;
                        ri[idKey] = la;
                    }
                }

                Map leftBounds = left["instance_bounds_mm"] as Map;
                Map rightBounds = right["instance_bounds_mm"] as Map;
                if (leftBounds == null || rightBounds == null || leftBounds.Count != rightBounds.Count) return false;
                if (!downstream)
                {
                    foreach (KeyValuePair<string, object> entry in leftBounds)
                    {
                        object rVal;
                        if (!rightBounds.TryGetValue(entry.Key, out rVal) ||
                            !Near(entry.Value as double[], rVal as double[], 1e-8))
                            return false;
                    }
                }
                right["instance_bounds_mm"] = leftBounds;
            }
            return M2Json.CanonicalText(left) == M2Json.CanonicalText(right);
        }

        internal static bool PatternDefinitionsEqual(PatternInventory before, PatternInventory after, bool allowPickHintShift)
        {
            if (before == null || after == null || before.Count != after.Count) return false;
            foreach (var entry in before)
            {
                Ug11TagIndependentPatternDefinition other;
                if (!after.TryGetValue(entry.Key, out other) ||
                    !SamePatternDefinition(entry.Value, other, allowPickHintShift, false))
                    return false;
            }
            return true;
        }

        internal static bool PreExistingPatternDefinitionsPreserved(PatternInventory before, PatternInventory after,
            string newFeatureId = null)
        {
            if (newFeatureId == null) return PatternDefinitionsEqual(before, after, false);
            if (before == null || after == null) return false;
            var existing = new PatternInventory(after, StringComparer.Ordinal);
            return existing.Remove(newFeatureId) && PatternDefinitionsEqual(before, existing, false);
        }

        internal static bool PreExistingPatternDefinitionsPreservedForParameterEdit(PatternInventory before,
            PatternInventory after, HashSet<string> downstreamFeatureIds, out string failure)
        {
            failure = null;
            if (before == null || after == null || before.Count != after.Count)
            {
                failure = "Pattern feature count changed during parameter edit.";
                return false;
            }
            foreach (var entry in before)
            {
                Ug11TagIndependentPatternDefinition other;
                bool downstream = downstreamFeatureIds != null && downstreamFeatureIds.Contains(entry.Key);
                if (!after.TryGetValue(entry.Key, out other) || !SamePatternDefinition(entry.Value, other, false, downstream))
                {
                    failure = "Pattern linkage, definition, or geometry changed during parameter edit: " + entry.Key;
                    return false;
                }
            }
            return true;
        }

        internal static Ug11PatternBaseline CapturePatternBaseline(Session session, Part part)
        {
            PatternInventory defs = Ug11FeaturePatternFactory.CaptureTagIndependentPatternDefinitions(
                session, UFSession.GetUFSession(), part);
            var tags = new HashSet<string>(StringComparer.Ordinal);
            var prints = new Dictionary<string, string>(StringComparer.Ordinal);
            var details = new Dictionary<string, Map>(StringComparer.Ordinal);
            foreach (Ug11TagIndependentPatternDefinition def in defs.Values)
            {
                foreach (string bodyId in def.OutputBodyIds())
                {
                    Body body = ReadSupport.FindBody(part, bodyId);
                    string tag = body.Tag.ToString();
                    if (tags.Add(tag))
                    {
                        Map detail = Ug11ExtrudeSupport.CaptureAuditedBodyGeometry(part, body);
                        details.Add(tag, detail);
                        prints.Add(tag, F12BodyGeometrySnapshot.Canonical(detail));
                    }
                }
            }
            return new Ug11PatternBaseline
            {
                Definitions = defs,
                OutputBodyTags = tags,
                Prints = prints,
                Details = details
            };
        }

        internal static Ug11PatternBaseline TryCapturePatternBaseline(Session session, Part part, Func<Exception, bool> isUnknown)
        {
            try { return CapturePatternBaseline(session, part); }
            catch (Exception ex)
            {
                if (isUnknown != null && isUnknown(ex)) throw;
                return null;
            }
        }

        internal static bool PatternBaselinesEqual(Ug11PatternBaseline before, Ug11PatternBaseline after)
        {
            return before != null && after != null &&
                before.OutputBodyTags != null && after.OutputBodyTags != null &&
                before.OutputBodyTags.SetEquals(after.OutputBodyTags) &&
                PatternDefinitionsEqual(before.Definitions, after.Definitions, false);
        }

        internal static HashSet<string> BystanderPatternTags(
            Ug11PatternBaseline baseline,
            string targetBodyTag,
            string[] toolBodyTags,
            List<Ug11BodyMeasure> affectedBodies)
        {
            var tags = baseline == null || baseline.OutputBodyTags == null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(baseline.OutputBodyTags, StringComparer.Ordinal);
            if (!String.IsNullOrEmpty(targetBodyTag)) tags.Remove(targetBodyTag);
            if (toolBodyTags != null)
            {
                foreach (string toolTag in toolBodyTags)
                    if (!String.IsNullOrEmpty(toolTag)) tags.Remove(toolTag);
            }
            if (affectedBodies != null)
            {
                foreach (Ug11BodyMeasure body in affectedBodies)
                    if (body != null && !String.IsNullOrEmpty(body.TagText)) tags.Remove(body.TagText);
            }
            return tags;
        }

        internal static HashSet<string> CombineTags(HashSet<string> first, HashSet<string> second)
        {
            var combined = new HashSet<string>(StringComparer.Ordinal);
            if (first != null) combined.UnionWith(first);
            if (second != null) combined.UnionWith(second);
            return combined;
        }

        internal static Dictionary<string, string> ExcludePatternTags(
            Dictionary<string, string> source,
            HashSet<string> excluded)
        {
            if (source == null || excluded == null || excluded.Count == 0) return source;
            return Ug11BooleanSupport.FilterMap(source, excluded);
        }

        internal static bool CompareFingerprintsWithPatternsAndMirrors(
            Dictionary<string, string> beforeFp,
            Dictionary<string, string> afterFp,
            Ug11MirrorBaseline beforeMirror,
            Ug11MirrorBaseline afterMirror,
            Ug11PatternBaseline beforePattern,
            Ug11PatternBaseline afterPattern,
            HashSet<string> allowedTags,
            out Map evidence)
        {
            if (allowedTags == null || allowedTags.Count == 0)
                return Ug11ExtrudeSupport.BodyFingerprintsEqual(beforeFp, afterFp, out evidence);
            Dictionary<string, Map> mergedBefore = MergeDetails(
                beforeMirror == null ? null : beforeMirror.Details,
                beforePattern == null ? null : beforePattern.Details);
            Dictionary<string, Map> mergedAfter = MergeDetails(
                afterMirror == null ? null : afterMirror.Details,
                afterPattern == null ? null : afterPattern.Details);
            return PatternBodyPrintsCompare(beforeFp, afterFp, mergedBefore, mergedAfter, allowedTags, out evidence);
        }

        internal static bool CompareSelectedPatternPrints(
            Ug11PatternBaseline beforePattern,
            Ug11PatternBaseline afterPattern,
            HashSet<string> selectedTags,
            out Map evidence)
        {
            if (selectedTags == null || selectedTags.Count == 0)
            {
                evidence = new Map(StringComparer.Ordinal) { { "status", "VERIFIED" } };
                return true;
            }
            Dictionary<string, string> beforeFiltered = FilterInclude(beforePattern == null ? null : beforePattern.Prints, selectedTags);
            Dictionary<string, string> afterFiltered = FilterInclude(afterPattern == null ? null : afterPattern.Prints, selectedTags);
            bool compareOk = PatternBodyPrintsCompare(
                beforeFiltered, afterFiltered,
                beforePattern == null ? null : beforePattern.Details,
                afterPattern == null ? null : afterPattern.Details,
                selectedTags, out evidence);
            return compareOk && beforeFiltered.Count == selectedTags.Count && afterFiltered.Count == selectedTags.Count;
        }

        private static Dictionary<string, Map> MergeDetails(Dictionary<string, Map> a, Dictionary<string, Map> b)
        {
            var merged = new Dictionary<string, Map>(StringComparer.Ordinal);
            if (a != null)
                foreach (KeyValuePair<string, Map> kv in a) merged[kv.Key] = kv.Value;
            if (b != null)
                foreach (KeyValuePair<string, Map> kv in b) merged[kv.Key] = kv.Value;
            return merged;
        }

        private static Dictionary<string, string> FilterInclude(Dictionary<string, string> source, HashSet<string> included)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (source == null || included == null) return result;
            foreach (KeyValuePair<string, string> entry in source)
                if (included.Contains(entry.Key)) result[entry.Key] = entry.Value;
            return result;
        }
    }
}
#endif
