#if UG11_NATIVE_TRIAL || UG11_DIRECT
using System;
using System.Collections;
using Box = Ug11BoxEdgeSupport;
using MirrorInventory = System.Collections.Generic.SortedDictionary<string, M2NxBridge.Ug11TagIndependentMirrorDefinition>;
using System.Collections.Generic;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;
using ReadSupport = Ug11P2ReadSupport;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace M2NxBridge
{
    internal sealed class ExpectedReflectedBox
    {
        internal readonly double[] SeedBoundsMm, OriginMm, Normal, BoundsMm;
        internal readonly double[][] SeedCorners = new double[8][], Corners = new double[8][];
        internal readonly double VolumeMm3;

        internal ExpectedReflectedBox(double[] box, double[] origin, double[] normal)
        {
            SeedBoundsMm = (double[])box.Clone();
            OriginMm = (double[])origin.Clone();
            Normal = (double[])normal.Clone();
            VolumeMm3 = (box[3] - box[0]) * (box[4] - box[1]) * (box[5] - box[2]);
            BoundsMm = new double[6];
            // Bit i selects the high side of seed axis i, even after reflection.
            for (int k = 0; k < 8; k++)
            {
                double[] p = SeedCorners[k] = Box.Corner(box, 0, 1, 2, (k >> 1) & 1, k >> 2, k & 1);
                double distance = 0;
                for (int i = 0; i < 3; i++) distance += (p[i] - origin[i]) * normal[i];
                Corners[k] = new double[3];
                for (int i = 0; i < 3; i++)
                {
                    double x = p[i] - 2.0 * distance * normal[i];
                    if (!ReadSupport.IsFinite(x) || Math.Abs(x) > 1e8)
                        throw new M2ModelException("UNSUPPORTED_MIRROR_GEOMETRY", "Reflected coordinates exceed supported range.");
                    Corners[k][i] = x;
                    if (k == 0 || x < BoundsMm[i]) BoundsMm[i] = x;
                    if (k == 0 || x > BoundsMm[i + 3]) BoundsMm[i + 3] = x;
                }
            }
        }
    }

    internal static class Ug11FeatureMirrorSupport
    {
        internal static bool ValidPlane(double[] origin, double[] normal)
        {
            return origin != null && origin.Length == 3 && Array.TrueForAll(origin, ReadSupport.IsFinite) &&
                normal != null && normal.Length == 3 && Math.Abs(Norm(normal) - 1.0) <= 1e-9;
        }

        internal static M3FeatureMirrorRequest NormalizeAndValidateRequest(M3FeatureMirrorRequest source)
        {
            if (source == null || String.IsNullOrWhiteSpace(source.RevisionId) || source.RevisionId.Length > 128 ||
                String.IsNullOrWhiteSpace(source.SeedFeatureId) || source.SeedFeatureId.Length > 4096)
                throw new M2ModelException("INVALID_REQUEST", "Invalid mirror revision or seed feature ID.");
            bool datum = source.DatumPlaneId != null;
            if (datum ? String.IsNullOrWhiteSpace(source.DatumPlaneId) || source.DatumPlaneId.Length > 4096 ||
                source.PlaneOriginMm != null || source.PlaneNormal != null : !ValidPlane(source.PlaneOriginMm, source.PlaneNormal))
                throw new M2ModelException("INVALID_REQUEST", "Provide one datum or a finite origin and unit normal.");
            return new M3FeatureMirrorRequest
            {
                RevisionId = source.RevisionId, SeedFeatureId = source.SeedFeatureId, DatumPlaneId = source.DatumPlaneId,
                PlaneOriginMm = datum ? null : (double[])source.PlaneOriginMm.Clone(),
                PlaneNormal = datum ? null : (double[])source.PlaneNormal.Clone()
            };
        }

        internal static Body SeedBox(Session session, UFSession uf, Part part, Feature seed, bool creating, out double[] box)
        {
            if (!Ug11FeatureMirrorFactory.ReadSeedCreateMode(session, uf, part, seed))
                throw new M2ModelException("UNSUPPORTED_MIRROR_SEED", "Expected a native Create-mode Block or Extrude.");
            Body[] bodies = ((BodyFeature)seed).GetBodies();
            if (bodies.Length != 1 || !bodies[0].IsSolidBody || (creating && seed.GetChildren().Length != 0))
                throw new M2ModelException("UNSUPPORTED_MIRROR_SEED", "Expected one unmodified solid seed without downstream features.");
            // UG11 Preflight requires a selection. One edge and zero offset impose no blend size constraint.
            Edge[] edges = bodies[0].GetEdges();
            if (edges.Length == 0)
                throw new M2ModelException("UNSUPPORTED_MIRROR_GEOMETRY", "Seed has no box edges.");
            try { Box.Preflight(bodies[0], new string[] { edges[0].JournalIdentifier }, 0.0, out box); }
            catch (M2ModelException ex)
            {
                if (ex.Code != "UNSUPPORTED_EDGE_BLEND_GEOMETRY") throw;
                throw new M2ModelException("UNSUPPORTED_MIRROR_GEOMETRY", ex.Message, ex.Diagnostics);
            }
            return bodies[0];
        }

        internal static ExpectedReflectedBox ValidateSeedAndPlane(Session session, UFSession uf, Part part,
            M3FeatureMirrorRequest request, Feature seed, DatumPlaneFeature datum, out Body seedBody)
        {
            if (seed == null || seed.JournalIdentifier != request.SeedFeatureId)
                throw new M2ModelException("UNSUPPORTED_MIRROR_SEED", "Seed feature does not match the request.");
            double[] box;
            seedBody = SeedBox(session, uf, part, seed, true, out box);
            double[] origin = request.PlaneOriginMm, normal = request.PlaneNormal;
            if (request.DatumPlaneId != null)
            {
                if (!Ug11FeatureMirrorFactory.InPart(part, datum) || datum.JournalIdentifier != request.DatumPlaneId ||
                    !Ug11FeatureMirrorFactory.InPart(part, datum.DatumPlane))
                    throw new M2ModelException("INVALID_DATUM_PLANE", "Expected a native work-part DatumPlaneFeature.");
                origin = Box.Point(datum.DatumPlane.Origin);
                Vector3d n = datum.DatumPlane.Normal;
                normal = new double[] { n.X, n.Y, n.Z };
                if (!ValidPlane(origin, normal))
                    throw new M2ModelException("UNSUPPORTED_MIRROR_PLANE", "Datum requires a finite origin and unit normal.");
            }
            ExpectedReflectedBox expected = new ExpectedReflectedBox(box, origin, normal);
            foreach (Body body in part.Bodies)
            {
                double[] other = box;
                if (!body.Tag.Equals(seedBody.Tag))
                {
                    other = new double[6];
                    uf.Modl.AskBoundingBox(body.Tag, other);
                }
                bool separate = false;
                for (int i = 0; i < 3; i++)
                    if (other[i + 3] + Box.CoordinateToleranceMm < expected.BoundsMm[i] ||
                        expected.BoundsMm[i + 3] + Box.CoordinateToleranceMm < other[i]) separate = true;
                if (!separate)
                    throw new M2ModelException("UNSUPPORTED_PATTERN_OVERLAP", "Mirror bounding box may contact an existing body.");
            }
            return expected;
        }

        private static bool Near(double[] a, double[] b, double tolerance)
        {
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
            row = new Map { { "face_tag", face.Tag.ToString() }, { "face_id", face.JournalIdentifier } };
            if (vertices.Count != 4 || vertices.Contains(-1) || (int)detail["native_type"] != UFConstants.UF_MODL_PLANAR_FACE)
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
            // Reflection reverses handedness. The opposite vertex defines the inward half-space.
            double inward = Dot(outward, Delta(corners[low ^ fixedBit], p));
            if (inward == 0 || area <= 0) return false;
            for (int i = 0; i < 3; i++) outward[i] *= (inward > 0 ? -1.0 : 1.0) / area;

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
                for (int i = 0; i < 3; i++)
                {
                    faceBounds[i] = Math.Min(faceBounds[i], corners[k][i]);
                    faceBounds[i + 3] = Math.Max(faceBounds[i + 3], corners[k][i]);
                }
            bool boundsMatch = Near(faceBounds, (double[])detail["box_mm"], Box.CoordinateToleranceMm);
            row.Add("plane_matches", planeMatch);
            row.Add("bounds_match", boundsMatch);
            double actual = (double)detail["area_mm2"];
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
            return aligned && planeMatch && boundsMatch && actual > 0 && Math.Abs(actual - area) <= Math.Max(1e-5, area * 1e-7);
        }

        private static bool BodyMatches(UFSession uf, Ug11BodyMeasure measure, Map detail, double[][] corners,
            double[] bounds, double volume, out Map shape, out Map native)
        {
            Body body = measure.Body;
            object[] vertices = new object[8];
            List<object> edges = new List<object>(), faces = new List<object>();
            List<object> nativeEdges = new List<object>(), nativeFaces = new List<object>();
            shape = new Map { { "vertices_mm", vertices }, { "edges", edges }, { "faces", faces } };
            native = new Map
            {
                { "body_id", measure.Id }, { "body_tag", measure.TagText }, { "volume_mm3", measure.VolumeMm3 },
                { "expected_volume_mm3", volume }, { "faces", nativeFaces }, { "edges", nativeEdges }
            };
            bool boundsMatch = Near(Box.ExactAxisAlignedBoundingBox(body), bounds, Box.CoordinateToleranceMm);
            native.Add("bounding_box_matches", boundsMatch);
            if (!measure.IsSolid || !boundsMatch || !Box.BoxVolumeMatches(volume, measure.VolumeMm3) ||
                !HealthyBody(detail) || !Object.Equals(detail["body_tag"], measure.TagText)) return false;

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
                    (bit != 1 && bit != 2 && bit != 4) || !segments.Add(8 * Math.Min(x, y) + Math.Max(x, y))) return false;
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
                nativeEdges.Add(new Map { { "edge_tag", edge.Tag.ToString() }, { "edge_id", edge.JournalIdentifier },
                    { "endpoints_mm", new double[][] { a, b } }, { "adjacent_face_tags", tags } });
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
            // Twelve distinct one-bit segments exhaust the cube. Six four-edge sides consume all 24 incidences.
            return true;
        }

        internal static bool MirroredBoxMatches(UFSession uf, Part part, Body body, ExpectedReflectedBox expected)
        {
            Ug11BodyMeasure measure = Ug11ExtrudeSupport.FindBodyMeasure(
                Ug11ExtrudeSupport.CaptureExtrudeBodyMeasures(part), body.JournalIdentifier);
            Map shape, native;
            return BodyMatches(uf, measure, F12BodyGeometrySnapshot.Capture(part, body), expected.Corners,
                expected.BoundsMm, expected.VolumeMm3, out shape, out native);
        }

        internal static Map BuildMirrorBodyEffect(UFSession uf, Ug11FeatureMirrorDefinition definition,
            ExpectedReflectedBox expected, Ug11BodyMeasure seed, Ug11BodyMeasure output, Dictionary<string, Map> details)
        {
            Map seedShape, seedNative, shape, native;
            bool seedOk = BodyMatches(uf, seed, details[seed.TagText], expected.SeedCorners,
                expected.SeedBoundsMm, expected.VolumeMm3, out seedShape, out seedNative);
            bool outputOk = BodyMatches(uf, output, details[output.TagText], expected.Corners,
                expected.BoundsMm, expected.VolumeMm3, out shape, out native);
            bool ok = seedOk && outputOk && output.Id == definition.OutputBodyId && output.TagText == definition.OutputBodyTag;
            Map instance = new Map { { "body_id", output.Id }, { "output_feature_id", definition.OutputFeatureId },
                { "shape", shape }, { "native_geometry", native } };
            return new Map
            {
                { "status", ok ? "VERIFIED" : "MISMATCH" }, { "matches", ok }, { "seed", seedShape },
                { "seed_native_geometry", seedNative }, { "instances", new List<object> { instance } },
                { "oracle_bodies_in_expected_order", new List<object> { seedShape, shape } },
                { "seed_feature_id", definition.SeedFeatureId }
            };
        }

        internal static Map VerifyMirrorDefinition(M3FeatureMirrorRequest request, ExpectedReflectedBox expected,
            string featureId, Ug11FeatureMirrorDefinition actual, Ug11FeatureMirrorDefinition committed)
        {
            bool ok = actual.FeatureId == featureId && actual.FeatureType == "MIRROR_SET" && actual.ContainerTag == null &&
                actual.SeedFeatureId == request.SeedFeatureId && actual.DatumFeatureId == request.DatumPlaneId &&
                actual.PlaneMode == (request.DatumPlaneId == null ? "numeric" : "datum") &&
                Near(actual.PlaneOriginMm, expected.OriginMm, 1e-8) && Near(actual.PlaneNormal, expected.Normal, 1e-8) &&
                (committed == null || M2Json.CanonicalText(actual.ToMap()) == M2Json.CanonicalText(committed.ToMap()));
            Map check = actual.ToMap();
            check.Add("status", ok ? "VERIFIED" : "MISMATCH");
            return check;
        }

        internal static Map VerifyMirrorSupportAssociations(Ug11FeatureMirrorDefinition definition, Feature seed,
            DatumPlaneFeature datum, IEnumerable<string> datumChildrenBefore, bool m4Ok, List<object> associations)
        {
            Feature[] children = seed.GetChildren();
            bool seedOk = seed.Tag.ToString() == definition.SeedFeatureTag && children.Length == 1 &&
                children[0].Tag.ToString() == definition.FeatureTag;
            bool datumOk = datum == null && definition.DatumFeatureTag == null;
            if (datum != null)
            {
                var expected = new HashSet<string>(datumChildrenBefore, StringComparer.Ordinal);
                expected.Add(definition.FeatureTag);
                Feature[] current = datum.GetChildren();
                datumOk = datum.Tag.ToString() == definition.DatumFeatureTag && current.Length == expected.Count;
                foreach (Feature child in current) datumOk &= expected.Remove(child.Tag.ToString());
            }
            return new Map { { "status", seedOk && datumOk && m4Ok ? "VERIFIED" : "MISMATCH" },
                { "associations", associations }, { "seed_children", seedOk }, { "datum_children", datumOk } };
        }

        internal static Map CaptureMirrorExpressions(Part part)
        {
            Map result = new Map(StringComparer.Ordinal);
            foreach (Expression expression in part.Expressions)
            {
                Feature owner = expression.GetOwningFeature();
                List<string> users = new List<string>();
                foreach (Feature user in expression.GetUsingFeatures()) users.Add(user.Tag.ToString());
                users.Sort(StringComparer.Ordinal);
                string tag = expression.Tag.ToString();
                string type = expression.Type;
                bool numeric = string.Equals(type, "Number", StringComparison.OrdinalIgnoreCase);
                Map row = new Map
                {
                    { "tag", tag }, { "id", expression.JournalIdentifier }, { "name", expression.Name },
                    { "type", type }, { "rhs", expression.RightHandSide },
                    { "value", numeric ? (object)expression.Value : null },
                    { "units", expression.Units == null ? null : expression.Units.JournalIdentifier },
                    { "owner_tag", owner == null ? null : owner.Tag.ToString() }, { "user_tags", users }
                };
                if (!numeric)
                {
                    row.Add("expression_type", type);
                    row.Add("right_hand_side", row["rhs"]);
                }
                result.Add(tag, row);
            }
            return result;
        }

        internal static HashSet<string> ExpressionTags(Feature feature)
        {
            var tags = new HashSet<string>(StringComparer.Ordinal);
            foreach (Expression expression in feature.GetExpressions()) tags.Add(expression.Tag.ToString());
            return tags;
        }

        internal static bool MirrorExpressionsPreserved(Map before, Map after, HashSet<string> seedTagsBefore,
            Feature seed, Feature output, out Map evidence)
        {
            HashSet<string> seedTags = ExpressionTags(seed), outputTags = ExpressionTags(output);
            string seedTag = seed.Tag.ToString(), outputTag = output.Tag.ToString();
            var users = new List<string> { seedTag, outputTag };
            users.Sort(StringComparer.Ordinal);
            bool ok = before.Count == after.Count && seedTags.SetEquals(seedTagsBefore);
            List<object> changes = new List<object>();
            foreach (KeyValuePair<string, object> entry in before)
            {
                object value;
                if (!after.TryGetValue(entry.Key, out value)) { ok = false; continue; }
                Map prior = (Map)entry.Value, current = (Map)value;
                string actual = M2Json.CanonicalText(current);
                if (M2Json.CanonicalText(prior) == actual) continue;
                Map shared = new Map(prior, StringComparer.Ordinal);
                shared["owner_tag"] = null;
                shared["user_tags"] = users;
                shared["rhs"] = (string)prior["rhs"] + " // Used By ...";
                if (shared.ContainsKey("right_hand_side")) shared["right_hand_side"] = shared["rhs"];
                IList oldUsers = (IList)prior["user_tags"];
                bool allowed = seedTagsBefore.Contains(entry.Key) && seedTags.Contains(entry.Key) && outputTags.Contains(entry.Key) &&
                    Object.Equals(prior["owner_tag"], seedTag) && oldUsers.Count == 1 && Object.Equals(oldUsers[0], seedTag) &&
                    prior["rhs"] is string && Object.Equals(prior["value"], current["value"]) && M2Json.CanonicalText(shared) == actual;
                ok &= allowed;
                changes.Add(new Map { { "tag", entry.Key }, { "allowed_shared_seed_expression", allowed },
                    { "before", prior }, { "after", current }, { "output_references_same_expression", outputTags.Contains(entry.Key) } });
            }
            evidence = new Map { { "status", ok ? "VERIFIED" : "MISMATCH" }, { "changes", changes },
                { "before", before }, { "after", after }, { "seed_expression_tags", Ug11ExtrudeSupport.SortedStrings(seedTags) },
                { "output_expression_tags", Ug11ExtrudeSupport.SortedStrings(outputTags) } };
            return ok;
        }

        private static bool SameDefinition(Ug11TagIndependentMirrorDefinition before,
            Ug11TagIndependentMirrorDefinition after, bool reopen, bool downstream)
        {
            Map left = before.ToMap(), right = after.ToMap();
            if (reopen || downstream)
            {
                foreach (string key in new string[] { "seed_body_id", "body_id" })
                {
                    string a = (string)left[key], b = (string)right[key];
                    if (downstream ? !ReadSupport.JournalIdentifiersSameTopology(a, b) :
                        !ReadSupport.JournalIdentifiersNear(a, b)) return false;
                    right[key] = a;
                }
                foreach (string key in new string[] { "plane_origin_mm", "plane_normal", "seed_bounds_mm", "output_bounds_mm" })
                {
                    bool box = key == "seed_bounds_mm" || key == "output_bounds_mm";
                    // Capture has already checked the live output against the regenerated seed.
                    if (!(box && downstream) && !Near((double[])left[key], (double[])right[key], 1e-8)) return false;
                    right[key] = left[key];
                }
            }
            return M2Json.CanonicalText(left) == M2Json.CanonicalText(right);
        }

        internal static bool MirrorDefinitionsEqual(MirrorInventory before, MirrorInventory after, bool allowPickHintShift)
        {
            if (before.Count != after.Count) return false;
            foreach (var entry in before)
            {
                Ug11TagIndependentMirrorDefinition other;
                if (!after.TryGetValue(entry.Key, out other) ||
                    !SameDefinition(entry.Value, other, allowPickHintShift, false)) return false;
            }
            return true;
        }

        internal static bool PreExistingMirrorDefinitionsPreserved(MirrorInventory before, MirrorInventory after,
            string newFeatureId = null)
        {
            if (newFeatureId == null) return MirrorDefinitionsEqual(before, after, false);
            var existing = new MirrorInventory(after, StringComparer.Ordinal);
            return existing.Remove(newFeatureId) && MirrorDefinitionsEqual(before, existing, false);
        }

        internal static bool PreExistingMirrorDefinitionsPreservedForParameterEdit(MirrorInventory before,
            MirrorInventory after, HashSet<string> downstreamFeatureIds, out string failure)
        {
            failure = null;
            if (before.Count != after.Count)
            {
                failure = "Mirror feature count changed during parameter edit.";
                return false;
            }
            foreach (var entry in before)
            {
                Ug11TagIndependentMirrorDefinition other;
                bool downstream = downstreamFeatureIds != null && downstreamFeatureIds.Contains(entry.Key);
                if (!after.TryGetValue(entry.Key, out other) || !SameDefinition(entry.Value, other, false, downstream))
                {
                    failure = "Mirror linkage, plane or geometry changed during parameter edit: " + entry.Key;
                    return false;
                }
            }
            return true;
        }

        private const double UvEpsilon = 2.2204460492503131e-16;
        private const double UvFactor = 64.0*UvEpsilon;

        private static bool Vector(object value, int length, out double[] vector)
        {
            vector = value as double[];
            if (vector == null || vector.Length != length) return false;
            foreach (double x in vector) if (!ReadSupport.IsFinite(x)) return false;
            return true;
        }
        private static double Dot(double[] a, double[] b){ return a[0]*b[0]+a[1]*b[1]+a[2]*b[2]; }
        private static double Norm(double[] a){ return Math.Sqrt(Dot(a, a)); }
        private static double[] Cross(double[] a, double[] b){ return new double[]{a[1]*b[2]-a[2]*b[1], a[2]*b[0]-a[0]*b[2], a[0]*b[1]-a[1]*b[0]}; }
        private static bool UvNear(double a, double b)
        { return ReadSupport.IsFinite(a) && ReadSupport.IsFinite(b) && Math.Abs(a-b) <= UvFactor*Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b))); }
        private static double PointTolerance(double scale){ return Math.Min(1e-7, UvFactor*Math.Max(1.0, scale)); }
        private static bool HealthyBody(Map detail)
        {
            if (detail == null || !detail.ContainsKey("consistency_fault_count") || !Object.Equals(detail["consistency_fault_count"], 0)) return false;
            object types, tags;
            if (!detail.TryGetValue("consistency_fault_types", out types) || !detail.TryGetValue("consistency_fault_tags", out tags)) return false;
            IList typeList = types as IList, tagList = tags as IList;
            return typeList != null && tagList != null && typeList.Count == 0 && tagList.Count == 0;
        }

        // The caller separately proves the native Mirror association and complete
        // fixed-box geometry. Here each native planar grid is checked independently,
        // then only bounded UV and point changes are removed from exact comparison.
        private static bool UvFacePair(Map left, Map right, double bodyScale,
            out Map normalizedLeft, out Map normalizedRight, out Map evidence)
        {
            normalizedLeft = null;
            normalizedRight = null;
            evidence = new Map();
            if (left == null || right == null || !left.ContainsKey("tag") || !right.ContainsKey("tag") || !Object.Equals(left["tag"], right["tag"]) ||
                !left.ContainsKey("native_type") || !right.ContainsKey("native_type") || !Object.Equals(left["native_type"], 22) || !Object.Equals(right["native_type"], 22)) return false;
            object lv, rv;
            double[] leftUv, rightUv, leftOrigin, rightOrigin, leftDirection, rightDirection;
            if (!left.TryGetValue("uv_limits", out lv) || !right.TryGetValue("uv_limits", out rv) || !Vector(lv, 4, out leftUv) || !Vector(rv, 4, out rightUv) ||
                !left.TryGetValue("origin_mm", out lv) || !right.TryGetValue("origin_mm", out rv) || !Vector(lv, 3, out leftOrigin) || !Vector(rv, 3, out rightOrigin) ||
                !left.TryGetValue("direction", out lv) || !right.TryGetValue("direction", out rv) || !Vector(lv, 3, out leftDirection) || !Vector(rv, 3, out rightDirection)) return false;
            if (!(leftUv[0]<leftUv[1] && leftUv[2]<leftUv[3] && rightUv[0]<rightUv[1] && rightUv[2]<rightUv[3])) return false;
            for (int i = 0; i<4; i++) if (!UvNear(leftUv[i], rightUv[i])) return false;
            if (!left.TryGetValue("surface_samples", out lv) || !right.TryGetValue("surface_samples", out rv)) return false;
            List<object> ls = lv as List<object>, rs = rv as List<object>;
            if (ls == null || rs == null || ls.Count != 25 || rs.Count != 25) return false;
            object lsense, rsense;
            if (!left.TryGetValue("normal_sense", out lsense) || !right.TryGetValue("normal_sense", out rsense) ||
                !(lsense is int) || !(rsense is int) || Math.Abs((int)lsense) != 1 || Math.Abs((int)rsense) != 1) return false;
            List<object>[] source = new List<object>[] {ls, rs};
            double[][] limits = new double[][]{leftUv, rightUv}, origins = new double[][]{leftOrigin, rightOrigin}, directions = new double[][]{leftDirection, rightDirection};
            List<object>[] normalized = new List<object>[] {new List<object>(), new List<object>()};
            double maxPointDelta = 0, maxUvDelta = 0, maxPlane = 0, maxAffine = 0, maxNormalError = 0, maxTangentError = 0;
            for (int i = 0; i<4; i++)maxUvDelta = Math.Max(maxUvDelta, Math.Abs(leftUv[i]-rightUv[i]));
            for (int side = 0; side<2; side++)
            {
                Map first = source[side][0] as Map;
                double[] baseUv, basePoint;
                if (first == null || !first.TryGetValue("uv", out lv) || !Vector(lv, 2, out baseUv) || !first.TryGetValue("point_mm", out lv) || !Vector(lv, 3, out basePoint)) return false;
                double[] origin = origins[side], direction = directions[side];
                double dlen = Norm(direction);
                if (!ReadSupport.IsFinite(dlen) || dlen <= 0 || Math.Abs(dlen-1)>UvFactor) return false;
                int sense = (int)(side == 0?lsense:rsense);
                for (int i = 0; i<25; i++)
                {
                    Map sample = source[side][i] as Map;
                    double[] uv, point, normal, du, dv;
                    if (sample == null || !sample.TryGetValue("uv", out lv) || !Vector(lv, 2, out uv) ||
                        !sample.TryGetValue("point_mm", out lv) || !Vector(lv, 3, out point) ||
                        !sample.TryGetValue("normal", out lv) || !Vector(lv, 3, out normal) ||
                        !sample.TryGetValue("du", out lv) || !Vector(lv, 3, out du) ||
                        !sample.TryGetValue("dv", out lv) || !Vector(lv, 3, out dv)) return false;
                    double expectedU = limits[side][0]+(limits[side][1]-limits[side][0])*(i/5)/4.0;
                    double expectedV = limits[side][2]+(limits[side][3]-limits[side][2])*(i%5)/4.0;
                    if (uv[0] != expectedU || uv[1] != expectedV) return false;
                    double scale = bodyScale;
                    for (int j = 0; j<3; j++)scale = Math.Max(scale, Math.Max(Math.Abs(point[j]), Math.Abs(origin[j])));
                    double pointTolerance = PointTolerance(scale), nlen = Norm(normal), ulen = Norm(du), vlen = Norm(dv), crosslen = Norm(Cross(du, dv));
                    if (!ReadSupport.IsFinite(nlen) || !ReadSupport.IsFinite(ulen) || !ReadSupport.IsFinite(vlen) || !ReadSupport.IsFinite(crosslen) || ulen <= 1e-12 || vlen <= 1e-12 || crosslen <= 1e-12 || Math.Abs(nlen-1)>UvFactor) return false;
                    double normalError = Math.Abs(1.0-Dot(normal, direction)/(nlen*dlen));
                    double tangency = Math.Max(Math.Abs(Dot(normal, du))/(nlen*ulen), Math.Abs(Dot(normal, dv))/(nlen*vlen));
                    double crossError = Math.Abs(1.0-sense*Dot(normal, Cross(du, dv))/(nlen*crosslen));
                    if (!ReadSupport.IsFinite(normalError) || !ReadSupport.IsFinite(tangency) || !ReadSupport.IsFinite(crossError) || normalError>UvFactor || tangency>UvFactor || crossError>UvFactor) return false;
                    double[] delta = new double[3], affine = new double[3];for (int j = 0;j<3;j++) {delta[j] = point[j]-origin[j];affine[j] = point[j]-(basePoint[j]+du[j]*(uv[0]-baseUv[0])+dv[j]*(uv[1]-baseUv[1])); }
                    double plane = Math.Abs(Dot(delta, direction))/dlen, affineError = Norm(affine);
                    if (!ReadSupport.IsFinite(plane) || !ReadSupport.IsFinite(affineError) || plane>pointTolerance || affineError>pointTolerance) return false;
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
                        if (other == null || !other.TryGetValue("uv", out lv) || !Vector(lv, 2, out priorUv) || !other.TryGetValue("point_mm", out lv) || !Vector(lv, 3, out priorPoint)) return false;
                        for (int j = 0;j<2;j++){if (!UvNear(priorUv[j], uv[j])) return false;maxUvDelta = Math.Max(maxUvDelta, Math.Abs(priorUv[j]-uv[j])); }
                        double[] displacement = new double[3];for (int j = 0;j<3;j++){displacement[j] = point[j]-priorPoint[j];scale = Math.Max(scale, Math.Abs(priorPoint[j])); }
                        double pd = Norm(displacement);
                        if (!ReadSupport.IsFinite(pd) || pd>PointTolerance(scale)) return false;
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
            evidence = new Map{{"face_tag", left["tag"]}, {"max_uv_delta", maxUvDelta}, {"max_point_delta_mm", maxPointDelta},
                {"max_plane_residual_mm", maxPlane}, {"max_affine_residual_mm", maxAffine}, {"max_normal_error", maxNormalError}, {"max_tangent_error", maxTangentError}, {"body_scale_mm", bodyScale}};
            return true;
        }
        // F12 native snapshots contain multidimensional arrays and integral CLR
        // types outside the JSON transport's direct domain. Preserve every value
        // and array shape while materializing a JSON-compatible diagnostic record.
        private static object DiagnosticJson(object value)
        {
            if (value is double && !ReadSupport.IsFinite((double)value)) return ((double)value).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (value == null || value is string || value is bool || value is int || value is long || value is double || value is decimal) return value;
            if (value is float) return (double)(float)value;
            if (value is short || value is ushort || value is byte || value is sbyte || value is uint) return Convert.ToInt64(value);
            IDictionary map = value as IDictionary;
            if (map != null)
            {
                Map result = new Map(StringComparer.Ordinal);
                foreach (DictionaryEntry row in map)
                {if (!(row.Key is string)) throw new InvalidOperationException("unsupported diagnostic map key");result.Add((string)row.Key, DiagnosticJson(row.Value)); }
                return result;
            }
            Array array = value as Array;
            if (array != null)
            {
                List<object> dimensions = new List<object>(), lowerBounds = new List<object>(), values = new List<object>();
                for (int i = 0;i<array.Rank;i++){dimensions.Add(array.GetLength(i));lowerBounds.Add(array.GetLowerBound(i)); }
                foreach (object item in array)values.Add(DiagnosticJson(item));
                return new Map{{"array_rank", array.Rank}, {"dimensions", dimensions}, {"lower_bounds", lowerBounds}, {"values", values}};
            }
            IEnumerable sequence = value as IEnumerable;
            if (sequence != null){List<object> result = new List<object>();foreach (object item in sequence)result.Add(DiagnosticJson(item));return result; }
            throw new InvalidOperationException("unsupported diagnostic value: "+value.GetType().Name);
        }

        private static bool AreaEqual(object left, object right, out long ulps)
        {
            ulps = -1;
            if (!(left is double) || !(right is double)) return false;
            double a = (double)left, b = (double)right;
            if (!ReadSupport.IsFinite(a) || !ReadSupport.IsFinite(b) || a<0 || b<0) return false;
            long x = BitConverter.DoubleToInt64Bits(a), y = BitConverter.DoubleToInt64Bits(b);
            if (x<0 || y<0) return false;
            ulps = x >= y?x-y:y-x;
            return ulps <= 8;
        }

        // Recursive exact comparison, with bounded 8-ULP mass-property exceptions on
        // the output instance's native face areas and volume. Other numeric fields remain bitwise-exact.
        internal static bool MirrorGeometryCompare(object before, object after, string path, List<object> differences)
        {
            if (before == null || after == null)
            {if (before == after) return true; differences.Add(new Map{{"path", path}, {"reason","null differs"}});return false; }
            IDictionary a = before as IDictionary, b = after as IDictionary;
            if (a != null || b != null)
            {
                if (a == null || b == null || a.Count != b.Count){differences.Add(new Map{{"path", path}, {"reason","map differs"}});return false; }
                bool same = true;
                foreach (DictionaryEntry item in a)
                {
                    if (!(item.Key is string) || !b.Contains(item.Key)){differences.Add(new Map{{"path", path}, {"reason","map key differs"}});same = false;continue; }
                    string child = path+"/"+(string)item.Key;
                    if (!MirrorGeometryCompare(item.Value, b[item.Key], child, differences))same = false;
                }
                return same;
            }
            Array arrayBefore = before as Array, arrayAfter = after as Array;
            if ((arrayBefore != null && arrayBefore.Rank>1) || (arrayAfter != null && arrayAfter.Rank>1))
            {
                if (arrayBefore == null || arrayAfter == null || arrayBefore.Rank != arrayAfter.Rank || arrayBefore.Length != arrayAfter.Length)
                {differences.Add(new Map{{"path", path}, {"reason","array shape differs"}});return false; }
                for (int d = 0; d<arrayBefore.Rank; d++) if (arrayBefore.GetLength(d) != arrayAfter.GetLength(d))
                {differences.Add(new Map{{"path", path}, {"reason","array dimensions differ"}});return false; }
                IEnumerator ae = arrayBefore.GetEnumerator(), be = arrayAfter.GetEnumerator();
                bool same = true;
                int i = 0;
                while (ae.MoveNext() && be.MoveNext()){if (!MirrorGeometryCompare(ae.Current, be.Current, path+"/flat/"+i, differences))same = false;i++; }
                return same;
            }
            IList x = before as IList, y = after as IList;
            if (x != null || y != null)
            {
                if (x == null || y == null || x.Count != y.Count){differences.Add(new Map{{"path", path}, {"reason","list differs"}});return false; }
                bool same = true;
                for (int i = 0; i<x.Count; i++) if (!MirrorGeometryCompare(x[i], y[i], path+"/"+i, differences))same = false;
                return same;
            }
            string[] parts = path.Split('/');
            int faceIndex;
            bool isOutputMassProp =
                (parts.Length == 7 && parts[1] == "instances" && parts[2] == "0" && parts[3] == "native_geometry" &&
                    parts[4] == "faces" && Int32.TryParse(parts[5], out faceIndex) && faceIndex >= 0 && parts[6] == "area_mm2") ||
                (parts.Length == 5 && parts[1] == "instances" && parts[2] == "0" && parts[3] == "native_geometry" &&
                    parts[4] == "volume_mm3");
            if (isOutputMassProp)
            {
                long ulps;
                bool same = AreaEqual(before, after, out ulps);
                differences.Add(new Map{{"path", path}, {"before", DiagnosticJson(before)}, {"after", DiagnosticJson(after)}, {"ulp_distance", ulps}, {"accepted", same}});return same;
            }
            bool exact = before.GetType() == after.GetType() && Object.Equals(before, after);
            if (exact && before is double)exact = BitConverter.DoubleToInt64Bits((double)before) == BitConverter.DoubleToInt64Bits((double)after);
            if (!exact)
            {differences.Add(new Map{{"path", path}, {"reason","value differs"}, {"before", DiagnosticJson(before)},
                {"after", DiagnosticJson(after)}, {"before_type", before.GetType().FullName}, {"after_type", after.GetType().FullName}});return false; }
            return true;
        }

        internal static bool DetailedMirrorBodyCompare(Map before, Map after, out Map evidence)
        {
            List<object> areas = new List<object>(), uvEvidence = new List<object>();
            bool ok = before != null && after != null;
            Map left = before == null?null:new Map(before, StringComparer.Ordinal);
            Map right = after == null?null:new Map(after, StringComparer.Ordinal);
            object lfaces = null, rfaces = null;
            if (before != null)before.TryGetValue("faces", out lfaces);
            if (after != null)after.TryGetValue("faces", out rfaces);
            List<object> lf = lfaces as List<object>, rf = rfaces as List<object>;
            if (lf == null || rf == null || lf.Count != 6 || rf.Count != 6 || !HealthyBody(before) || !HealthyBody(after))ok = false;
            double bodyScale = 1;
            if (lf != null && rf != null)foreach (object value in lf)
            {
                Map face = value as Map;
                object boxValue;
                double[] box;
                if (face == null || !face.TryGetValue("box_mm", out boxValue) || !Vector(boxValue, 6, out box)){ok = false;continue; }
                foreach (double coordinate in box)bodyScale = Math.Max(bodyScale, Math.Abs(coordinate));
            }
            List<object> lc = new List<object>(), rc = new List<object>();
            if (lf != null && rf != null && lf.Count == rf.Count) for (int i = 0; i<lf.Count; i++)
            {
                Map l = lf[i] as Map, r = rf[i] as Map;
                if (l == null || r == null || !l.ContainsKey("tag") || !r.ContainsKey("tag") || !l.ContainsKey("area_mm2") || !r.ContainsKey("area_mm2")) {ok = false;continue; }
                long distance = -1;
                bool area = Object.Equals(l["tag"], r["tag"]) && AreaEqual(l["area_mm2"], r["area_mm2"], out distance);
                if (!Object.Equals(l["tag"], r["tag"]))distance = -1;
                areas.Add(new Map{{"face_tag_before", l["tag"]}, {"face_tag_after", r["tag"]}, {"before", DiagnosticJson(l["area_mm2"])}, {"after", DiagnosticJson(r["area_mm2"])}, {"ulp_distance", distance}, {"accepted", area}});
                if (!area)ok = false;
                Map lcopy, rcopy, faceUv;
                bool uv = UvFacePair(l, r, bodyScale, out lcopy, out rcopy, out faceUv);
                if (!uv){ok = false;lcopy = new Map(l, StringComparer.Ordinal);rcopy = new Map(r, StringComparer.Ordinal); }
                uvEvidence.Add(new Map{{"face_tag", l["tag"]}, {"validated", uv}, {"details", faceUv}});
                lcopy["area_mm2"] = 0.0;
                rcopy["area_mm2"] = 0.0;
                lc.Add(lcopy);
                rc.Add(rcopy);
            }
            if (left != null) left["faces"] = lc;
            if (right != null) right["faces"] = rc;
            bool remainder = ok && left != null && right != null && F12BodyGeometrySnapshot.Canonical(left) == F12BodyGeometrySnapshot.Canonical(right);
            List<object> differences = new List<object>();
            if (!remainder && left != null && right != null)
            {
                // Find a useful path for one-dimensional record fields; canonical
                // remains the authoritative exact comparison for all fields.
                MirrorGeometryCompare(left, right,  "/body", differences);
            }
            evidence = new Map{{"areas", areas}, {"uv_validation", uvEvidence}, {"non_area_record_exact_after_validated_uv", remainder}, {"differences", differences}};
            return ok && remainder;
        }

        internal static bool MirrorBodyPrintsCompare(Dictionary<string, string> before, Dictionary<string, string> after,
            Dictionary<string, Map> beforeDetails, Dictionary<string, Map> afterDetails,
            HashSet<string> allowed, out Map evidence)
        {
            Map strict;
            Ug11ExtrudeSupport.BodyFingerprintsEqual(before, after, out strict);
            List<object> details = new List<object>();
            bool ok = before != null && after != null && before.Count == after.Count;
            if (before != null)foreach (KeyValuePair<string, string> row in before)
            {
                string current;if (after == null || !after.TryGetValue(row.Key, out current)){ok = false;continue; }
                bool mirrorDiagnostic = allowed != null && allowed.Contains(row.Key);
                if (row.Value == current && !mirrorDiagnostic) continue;
                Map b = null, a = null, detail = null;
                if (beforeDetails != null)beforeDetails.TryGetValue(row.Key, out b);
                if (afterDetails != null)afterDetails.TryGetValue(row.Key, out a);
                bool permitted = mirrorDiagnostic && b != null && a != null && DetailedMirrorBodyCompare(b, a, out detail);
                if (detail == null)detail = new Map{{"reason","body is not an eligible verified mirror or details are missing"}};
                details.Add(new Map{{"body_tag", row.Key}, {"accepted_area_only", permitted}, {"comparison", detail},
                    {"raw_before", !mirrorDiagnostic || b == null || row.Value == current?null:DiagnosticJson(b)}, {"raw_after", !mirrorDiagnostic || a == null || row.Value == current?null:DiagnosticJson(a)}});
                if (!permitted)ok = false;
            }
            if (after != null)foreach (string tag in after.Keys) if (before == null || !before.ContainsKey(tag))ok = false;
            evidence = new Map{{"status", ok?"VERIFIED":"MISMATCH"}, {"strict_f12", strict}, {"differences", details}};return ok;
        }
    }
}
#endif
