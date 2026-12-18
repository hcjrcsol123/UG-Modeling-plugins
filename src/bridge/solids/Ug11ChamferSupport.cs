using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

internal static class Ug11ChamferSupport
{
    private sealed class F17ExpectedEdge
    {
        internal double[] A;
        internal double[] B;
        internal string Face1;
        internal string Face2;
        internal string Tag;
    }

    private sealed class F17ExpectedFace
    {
        internal string Key;
        internal string Tag;
        internal double[] Point;
        internal double[] Normal;
        internal double Area;
        internal List<F17ExpectedEdge> Edges = new List<F17ExpectedEdge>();
    }

    internal static M3ChamferRequest NormalizeAndValidateRequest(M3ChamferRequest source)
    {
        if (source == null ||
            String.IsNullOrWhiteSpace(source.RevisionId) || source.RevisionId.Length > 128 ||
            String.IsNullOrWhiteSpace(source.TargetBodyId) || source.TargetBodyId.Length > 4096 ||
            source.EdgeIds == null || source.EdgeIds.Length != 1 ||
            !Ug11P2ReadSupport.IsFinite(source.DistanceMm) || source.DistanceMm <= 0.0 ||
            (source.Mode != "equal_distance" && source.Mode != "two_distances" && source.Mode != "distance_angle") ||
            (source.Mode == "two_distances" && (!Ug11P2ReadSupport.IsFinite(source.SecondDistanceMm) || source.SecondDistanceMm <= 0.0)) ||
            (source.Mode == "distance_angle" && (!Ug11P2ReadSupport.IsFinite(source.AngleDeg) || source.AngleDeg <= 0.0 || source.AngleDeg >= 90.0)))
            throw new M2ModelException("INVALID_REQUEST", "invalid chamfer request");

        if (source.ReferenceAxis != "x" && source.ReferenceAxis != "y" && source.ReferenceAxis != "z")
            throw new M2ModelException("INVALID_REQUEST", "reference_axis must be x, y or z");

        HashSet<string> unique = new HashSet<string>(StringComparer.Ordinal);
        string[] normalizedEdges = new string[source.EdgeIds.Length];
        for (int i = 0; i < source.EdgeIds.Length; i++)
        {
            string id = source.EdgeIds[i];
            if (String.IsNullOrWhiteSpace(id) || id.Length > 4096 || !unique.Add(id))
                throw new M2ModelException("INVALID_REQUEST", "edge IDs must be distinct nonempty strings");
            normalizedEdges[i] = id;
        }

        double second = ComputeSecondOffsetMm(source.Mode, source.DistanceMm, source.SecondDistanceMm, source.AngleDeg);
        if (!Ug11P2ReadSupport.IsFinite(second) || second <= 0.0)
            throw new M2ModelException("INVALID_REQUEST", "invalid chamfer second offset");

        return new M3ChamferRequest
        {
            RevisionId = source.RevisionId,
            TargetBodyId = source.TargetBodyId,
            EdgeIds = normalizedEdges,
            DistanceMm = Ug11P2ReadSupport.CleanZero(source.DistanceMm),
            Mode = source.Mode,
            ReferenceAxis = source.ReferenceAxis,
            SecondDistanceMm = source.Mode == "two_distances" ? Ug11P2ReadSupport.CleanZero(source.SecondDistanceMm) : 0.0,
            AngleDeg = source.Mode == "distance_angle" ? Ug11P2ReadSupport.CleanZero(source.AngleDeg) : 0.0
        };
    }

    internal static M3ChamferRequest CloneRequest(M3ChamferRequest source)
    {
        if (source == null) return null;
        return new M3ChamferRequest
        {
            RevisionId = source.RevisionId,
            TargetBodyId = source.TargetBodyId,
            EdgeIds = source.EdgeIds == null ? null : (string[])source.EdgeIds.Clone(),
            DistanceMm = source.DistanceMm,
            Mode = source.Mode,
            ReferenceAxis = source.ReferenceAxis,
            SecondDistanceMm = source.SecondDistanceMm,
            AngleDeg = source.AngleDeg
        };
    }

    internal static double ComputeSecondOffsetMm(string mode, double distanceMm, double secondDistanceMm, double angleDeg)
    {
        if (mode == "equal_distance") return distanceMm;
        if (mode == "two_distances") return secondDistanceMm;
        return distanceMm * Math.Tan(angleDeg * Math.PI / 180.0);
    }

    internal static bool ChamferDefinitionMatches(
        M3ChamferRequest request,
        string expectedEdgeTag,
        bool expectedReverse,
        Dictionary<string, object> d)
    {
        if (request == null || String.IsNullOrEmpty(expectedEdgeTag) || d == null)
            return false;
        string[] tags = d.ContainsKey("edge_tags") ? d["edge_tags"] as string[] : null;
        string expectedOption = request.Mode == "equal_distance"
            ? "SymmetricOffsets"
            : request.Mode == "two_distances" ? "TwoOffsets" : "OffsetAndAngle";
        Dictionary<string, object> first = d.ContainsKey("first_offset") ? d["first_offset"] as Dictionary<string, object> : null;
        Dictionary<string, object> second = d.ContainsKey("second_offset") ? d["second_offset"] as Dictionary<string, object> : null;
        Dictionary<string, object> angle = d.ContainsKey("angle") ? d["angle"] as Dictionary<string, object> : null;
        if (first == null || second == null || angle == null)
            return false;

        double expectedSecond = ComputeSecondOffsetMm(request.Mode, request.DistanceMm, request.SecondDistanceMm, request.AngleDeg);
        if (!(first["value"] is double) || !(second["value"] is double) || !(angle["value"] is double))
            return false;

        return tags != null && tags.Length == 1 && String.Equals(tags[0], expectedEdgeTag, StringComparison.Ordinal) &&
            Object.Equals(d["option"], expectedOption) &&
            Object.Equals(d["method"], "EdgesAlongFaces") &&
            Object.Equals(d["reverse_offsets"], expectedReverse) &&
            Object.Equals(d["all_instances"], false) &&
            Object.Equals(first["units"], "MilliMeter") &&
            Object.Equals(second["units"], "MilliMeter") &&
            Object.Equals(angle["units"], "Degrees") &&
            Ug11BoxEdgeSupport.Near((double)first["value"], request.DistanceMm) &&
            Ug11BoxEdgeSupport.Near((double)second["value"], expectedSecond) &&
            (request.Mode != "distance_angle" || Math.Abs((double)angle["value"] - request.AngleDeg) < 1e-6);
    }

    internal static bool RawChamferDefinitionsEqual(Dictionary<string, object> a, Dictionary<string, object> b)
    {
        return a != null && b != null &&
            String.Equals(M2Json.CanonicalText(a), M2Json.CanonicalText(b), StringComparison.Ordinal);
    }

    internal static bool ChamferDefinitionsEqual(
        Dictionary<string, object> a,
        Dictionary<string, object> b,
        bool allowPickHintShift)
    {
        if (a == null || b == null) return false;
        if (!allowPickHintShift)
            return String.Equals(M2Json.CanonicalText(a), M2Json.CanonicalText(b), StringComparison.Ordinal);
        if (a.Count != b.Count) return false;
        foreach (KeyValuePair<string, object> entry in a)
        {
            object otherVal;
            if (!b.TryGetValue(entry.Key, out otherVal)) return false;
            Dictionary<string, object> defA = entry.Value as Dictionary<string, object>;
            Dictionary<string, object> defB = otherVal as Dictionary<string, object>;
            if (defA == null || defB == null || !SingleTagIndependentChamferEqual(defA, defB, true, false))
                return false;
        }
        return true;
    }

    internal static string ExtractEdgeTopologicalPrefix(string edgeId)
    {
        return Ug11BoxEdgeSupport.ExtractEdgeTopologicalPrefix(edgeId);
    }

    internal static bool BoxVolumeMatches(double boxVolume, double? priorVolumeMm3)
    {
        return Ug11BoxEdgeSupport.BoxVolumeMatches(boxVolume, priorVolumeMm3);
    }

    internal static bool PreExistingChamferDefinitionsPreservedForParameterEdit(
        Dictionary<string, object> before,
        Dictionary<string, object> after,
        HashSet<string> downstreamFeatureIds,
        out string failure)
    {
        failure = null;
        if (before == null || after == null)
        {
            failure = "chamfer definition inventory is unavailable";
            return false;
        }
        if (before.Count != after.Count)
        {
            failure = "chamfer feature count changed during parameter edit";
            return false;
        }
        foreach (KeyValuePair<string, object> entry in before)
        {
            object afterObj;
            if (!after.TryGetValue(entry.Key, out afterObj))
            {
                failure = "chamfer feature missing after parameter edit: " + entry.Key;
                return false;
            }
            bool isDownstream = downstreamFeatureIds != null && downstreamFeatureIds.Contains(entry.Key);
            if (!isDownstream)
            {
                if (!String.Equals(M2Json.CanonicalText(entry.Value), M2Json.CanonicalText(afterObj), StringComparison.Ordinal))
                {
                    failure = "non-downstream chamfer definition changed: " + entry.Key;
                    return false;
                }
            }
            else
            {
                Dictionary<string, object> defBefore = entry.Value as Dictionary<string, object>;
                Dictionary<string, object> defAfter = afterObj as Dictionary<string, object>;
                if (defBefore == null || defAfter == null ||
                    !SingleTagIndependentChamferEqual(defBefore, defAfter, false, true))
                {
                    failure = "downstream chamfer parameters or options changed during parameter edit: " + entry.Key;
                    return false;
                }
            }
        }
        return true;
    }

    private static bool SingleTagIndependentChamferEqual(
        Dictionary<string, object> a,
        Dictionary<string, object> b,
        bool allowPickHintShift,
        bool allowDownstreamPickHintChange)
    {
        if (a == null || b == null) return false;
        string[] exactKeys = new string[]
        {
            "feature_id", "option", "method", "reverse_offsets", "all_instances",
            "save_feature", "rule_edges_match_collector"
        };
        foreach (string key in exactKeys)
        {
            object va, vb;
            bool ha = a.TryGetValue(key, out va);
            bool hb = b.TryGetValue(key, out vb);
            if (ha != hb || !Object.Equals(va, vb)) return false;
        }

        object tolA, tolB;
        if (!a.TryGetValue("tolerance", out tolA) || !b.TryGetValue("tolerance", out tolB) ||
            !(tolA is double) || !(tolB is double) ||
            !Ug11P2ReadSupport.NearlyEqualTol((double)tolA, (double)tolB, 1e-12))
            return false;

        List<string> rulesA = Ug11BooleanSupport.ReadStringArrayOrList(a, "rule_types");
        List<string> rulesB = Ug11BooleanSupport.ReadStringArrayOrList(b, "rule_types");
        if (!Ug11P2ReadSupport.StringListsEqual(rulesA, rulesB))
            return false;

        List<string> edgesA = Ug11BooleanSupport.ReadStringArrayOrList(a, "edge_ids");
        List<string> edgesB = Ug11BooleanSupport.ReadStringArrayOrList(b, "edge_ids");
        if (edgesA.Count == 0 || edgesA.Count != edgesB.Count)
            return false;
        if (allowDownstreamPickHintChange && edgesA.Count > 1 &&
            (!Ug11P2ReadSupport.HasDistinctJournalTopologies(edgesA) ||
             !Ug11P2ReadSupport.HasDistinctJournalTopologies(edgesB)))
            return false;
        for (int i = 0; i < edgesA.Count; i++)
        {
            if (String.IsNullOrWhiteSpace(edgesA[i]) || String.IsNullOrWhiteSpace(edgesB[i])) return false;
            if (allowPickHintShift)
            {
                string prefixA = ExtractEdgeTopologicalPrefix(edgesA[i]);
                string prefixB = ExtractEdgeTopologicalPrefix(edgesB[i]);
                if (String.IsNullOrEmpty(prefixA) || String.IsNullOrEmpty(prefixB) ||
                    !String.Equals(prefixA, prefixB, StringComparison.Ordinal) ||
                    !Ug11P2ReadSupport.JournalIdentifiersNear(edgesA[i], edgesB[i]))
                    return false;
            }
            else if (allowDownstreamPickHintChange)
            {
                if (ExtractEdgeTopologicalPrefix(edgesA[i]) == null ||
                    !Ug11P2ReadSupport.JournalIdentifiersSameTopology(edgesA[i], edgesB[i]))
                    return false;
            }
            else if (!String.Equals(edgesA[i], edgesB[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        foreach (string expKey in new string[] { "first_offset", "second_offset", "angle" })
        {
            Dictionary<string, object> ea = a.ContainsKey(expKey) ? a[expKey] as Dictionary<string, object> : null;
            Dictionary<string, object> eb = b.ContainsKey(expKey) ? b[expKey] as Dictionary<string, object> : null;
            if (ea == null || eb == null) return false;
            if (!Object.Equals(ea["units"], eb["units"])) return false;
            if (!(ea["value"] is double) || !(eb["value"] is double) ||
                !Ug11P2ReadSupport.NearlyEqual((double)ea["value"], (double)eb["value"]))
                return false;
            string rhsA = ea["rhs"] as string;
            string rhsB = eb["rhs"] as string;
            double da, db;
            if (Double.TryParse(rhsA, NumberStyles.Float, CultureInfo.InvariantCulture, out da) &&
                Double.TryParse(rhsB, NumberStyles.Float, CultureInfo.InvariantCulture, out db))
            {
                if (!Ug11P2ReadSupport.NearlyEqual(da, db)) return false;
            }
            else if (!String.Equals(rhsA, rhsB, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static string F17PlaneKey(int axis, int side) { return "plane:" + axis + ":" + side; }
    private static string F17ChamferKey(int jSide, int kSide) { return "chamfer:" + jSide + ":" + kSide; }

    private static void F17AddEdge(
        List<F17ExpectedEdge> edges,
        Dictionary<string, F17ExpectedFace> faces,
        double[] a,
        double[] b,
        string f1,
        string f2)
    {
        F17ExpectedEdge edge = new F17ExpectedEdge { A = a, B = b, Face1 = f1, Face2 = f2 };
        edges.Add(edge);
        faces[f1].Edges.Add(edge);
        faces[f2].Edges.Add(edge);
    }

    private static bool F17PlaneMatches(F17ExpectedFace expected, int type, double[] point, double[] direction)
    {
        if (type != UFConstants.UF_MODL_PLANAR_FACE) return false;
        double norm = 0.0, dot = 0.0, distance = 0.0;
        for (int i = 0; i < 3; i++)
        {
            if (!Ug11P2ReadSupport.IsFinite(point[i]) || !Ug11P2ReadSupport.IsFinite(direction[i]))
                return false;
            norm += direction[i] * direction[i];
            dot += direction[i] * expected.Normal[i];
            distance += (point[i] - expected.Point[i]) * expected.Normal[i];
        }
        return norm > 0.0 &&
            Math.Abs(Math.Abs(dot / Math.Sqrt(norm)) - 1.0) < 1e-8 &&
            Math.Abs(distance) <= 1e-6;
    }

    internal static bool F17Coverage(
        Body body,
        double[] box,
        List<Ug11BoxEdge> selectedEdges,
        double dj,
        double dk,
        out Dictionary<string, object> evidence)
    {
        List<object> errors = new List<object>();
        List<object> observed = new List<object>();
        bool ok = true;
        if (body == null || selectedEdges == null || selectedEdges.Count == 0 || selectedEdges[0] == null ||
            box == null || box.Length != 6 ||
            !Ug11P2ReadSupport.IsFinite(dj) || !Ug11P2ReadSupport.IsFinite(dk) || dj <= 0.0 || dk <= 0.0)
        {
            evidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "MISMATCH" },
                { "errors", new object[] { "invalid_plan" } }
            };
            return false;
        }
        int ax = selectedEdges[0].Axis;
        if (ax < 0 || ax > 2)
        {
            evidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "MISMATCH" },
                { "errors", new object[] { "invalid_axis" } }
            };
            return false;
        }
        int j = (ax + 1) % 3;
        int k = (ax + 2) % 3;
        for (int i = 0; i < 3; i++)
        {
            if (!Ug11P2ReadSupport.IsFinite(box[i]) || !Ug11P2ReadSupport.IsFinite(box[i + 3]) ||
                box[i + 3] - box[i] <= Ug11BoxEdgeSupport.CoordinateToleranceMm)
                ok = false;
        }
        if (!ok ||
            box[j + 3] - box[j] <= 2.0 * Math.Max(dj, dk) + Ug11BoxEdgeSupport.CoordinateToleranceMm ||
            box[k + 3] - box[k] <= 2.0 * Math.Max(dj, dk) + Ug11BoxEdgeSupport.CoordinateToleranceMm)
        {
            evidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "MISMATCH" },
                { "errors", new object[] { "invalid_box_or_offsets" } }
            };
            return false;
        }

        bool[,] selected = new bool[2, 2];
        List<object> inputEvidence = new List<object>();
        foreach (Ug11BoxEdge input in selectedEdges)
        {
            if (input == null || input.Axis != ax || input.A == null || input.B == null ||
                input.A.Length != 3 || input.B.Length != 3)
            {
                errors.Add("invalid_input_edge");
                ok = false;
                continue;
            }
            int a = Ug11BoxEdgeSupport.Near(input.A[j], box[j]) ? 0 : Ug11BoxEdgeSupport.Near(input.A[j], box[j + 3]) ? 1 : -1;
            int b = Ug11BoxEdgeSupport.Near(input.A[k], box[k]) ? 0 : Ug11BoxEdgeSupport.Near(input.A[k], box[k + 3]) ? 1 : -1;
            if (a < 0 || b < 0 ||
                !Ug11BoxEdgeSupport.Near(input.B[j], box[j + 3 * a]) ||
                !Ug11BoxEdgeSupport.Near(input.B[k], box[k + 3 * b]) ||
                !((Ug11BoxEdgeSupport.Near(input.A[ax], box[ax]) && Ug11BoxEdgeSupport.Near(input.B[ax], box[ax + 3])) ||
                  (Ug11BoxEdgeSupport.Near(input.B[ax], box[ax]) && Ug11BoxEdgeSupport.Near(input.A[ax], box[ax + 3]))) ||
                selected[a, b])
            {
                errors.Add("invalid_or_duplicate_input_edge:" + input.Id);
                ok = false;
                continue;
            }
            selected[a, b] = true;
            double[] cutJ = (double[])input.A.Clone();
            double[] cutK = (double[])input.A.Clone();
            cutJ[j] += a == 0 ? dj : -dj;
            cutK[k] += b == 0 ? dk : -dk;
            inputEvidence.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "input_edge_id", input.Id },
                { "input_edge_tag", input.Tag },
                { "j_cut_point_mm", cutJ },
                { "k_cut_point_mm", cutK }
            });
        }
        if (!ok)
        {
            evidence = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "MISMATCH" },
                { "errors", errors }
            };
            return false;
        }

        double length = box[ax + 3] - box[ax];
        double widthJ = box[j + 3] - box[j];
        double widthK = box[k + 3] - box[k];
        Dictionary<string, F17ExpectedFace> expectedFaces =
            new Dictionary<string, F17ExpectedFace>(StringComparer.Ordinal);
        for (int axis = 0; axis < 3; axis++)
        {
            for (int side = 0; side < 2; side++)
            {
                string key = F17PlaneKey(axis, side);
                double[] p = new double[3];
                double[] n = new double[3];
                p[axis] = box[axis + 3 * side];
                n[axis] = 1.0;
                double area;
                if (axis == ax)
                {
                    area = widthJ * widthK - selectedEdges.Count * dj * dk / 2.0;
                }
                else
                {
                    int count = 0;
                    for (int a = 0; a < 2; a++)
                    {
                        for (int b = 0; b < 2; b++)
                            if (selected[a, b] && (axis == j ? a == side : b == side)) count++;
                    }
                    area = length * (axis == j ? widthK - count * dk : widthJ - count * dj);
                }
                if (!Ug11P2ReadSupport.IsFinite(area) || area <= 0.0)
                {
                    ok = false;
                    errors.Add("invalid_expected_area:" + key);
                }
                expectedFaces.Add(key, new F17ExpectedFace { Key = key, Point = p, Normal = n, Area = area });
            }
        }

        for (int a = 0; a < 2; a++)
        {
            for (int b = 0; b < 2; b++)
            {
                if (!selected[a, b]) continue;
                string key = F17ChamferKey(a, b);
                double[] p = Ug11BoxEdgeSupport.Corner(box, ax, j, k, a, b, 0);
                double[] n = new double[3];
                p[j] += a == 0 ? dj : -dj;
                n[j] = (a == 0 ? 1.0 : -1.0) / dj;
                n[k] = (b == 0 ? 1.0 : -1.0) / dk;
                double magnitude = Math.Sqrt(n[j] * n[j] + n[k] * n[k]);
                n[j] /= magnitude;
                n[k] /= magnitude;
                double area = length * Math.Sqrt(dj * dj + dk * dk);
                if (!Ug11P2ReadSupport.IsFinite(area) || area <= 0.0 ||
                    !Ug11P2ReadSupport.IsFinite(n[j]) || !Ug11P2ReadSupport.IsFinite(n[k]))
                {
                    ok = false;
                    errors.Add("invalid_expected_geometry:" + key);
                }
                expectedFaces.Add(key, new F17ExpectedFace { Key = key, Point = p, Normal = n, Area = area });
            }
        }

        List<F17ExpectedEdge> expectedEdges = new List<F17ExpectedEdge>();
        for (int a = 0; a < 2; a++)
        {
            for (int b = 0; b < 2; b++)
            {
                double[] lo = Ug11BoxEdgeSupport.Corner(box, ax, j, k, a, b, 0);
                double[] hi = Ug11BoxEdgeSupport.Corner(box, ax, j, k, a, b, 1);
                if (!selected[a, b])
                {
                    F17AddEdge(expectedEdges, expectedFaces, lo, hi, F17PlaneKey(j, a), F17PlaneKey(k, b));
                }
                else
                {
                    double[] loJ = (double[])lo.Clone();
                    double[] hiJ = (double[])hi.Clone();
                    double[] loK = (double[])lo.Clone();
                    double[] hiK = (double[])hi.Clone();
                    loJ[j] += a == 0 ? dj : -dj;
                    hiJ[j] = loJ[j];
                    loK[k] += b == 0 ? dk : -dk;
                    hiK[k] = loK[k];
                    string chamferKey = F17ChamferKey(a, b);
                    F17AddEdge(expectedEdges, expectedFaces, loJ, hiJ, chamferKey, F17PlaneKey(k, b));
                    F17AddEdge(expectedEdges, expectedFaces, loK, hiK, chamferKey, F17PlaneKey(j, a));
                    F17AddEdge(expectedEdges, expectedFaces, loJ, loK, chamferKey, F17PlaneKey(ax, 0));
                    F17AddEdge(expectedEdges, expectedFaces, hiJ, hiK, chamferKey, F17PlaneKey(ax, 1));
                }
            }
        }
        for (int side = 0; side < 2; side++)
        {
            for (int fixedSide = 0; fixedSide < 2; fixedSide++)
            {
                double[] a = Ug11BoxEdgeSupport.Corner(box, ax, j, k, fixedSide, 0, side);
                double[] b = Ug11BoxEdgeSupport.Corner(box, ax, j, k, fixedSide, 1, side);
                if (selected[fixedSide, 0]) a[k] += dk;
                if (selected[fixedSide, 1]) b[k] -= dk;
                F17AddEdge(expectedEdges, expectedFaces, a, b, F17PlaneKey(ax, side), F17PlaneKey(j, fixedSide));

                a = Ug11BoxEdgeSupport.Corner(box, ax, j, k, 0, fixedSide, side);
                b = Ug11BoxEdgeSupport.Corner(box, ax, j, k, 1, fixedSide, side);
                if (selected[0, fixedSide]) a[j] += dj;
                if (selected[1, fixedSide]) b[j] -= dj;
                F17AddEdge(expectedEdges, expectedFaces, a, b, F17PlaneKey(ax, side), F17PlaneKey(k, fixedSide));
            }
        }

        Edge[] edges = body.GetEdges();
        Face[] faces = body.GetFaces();
        if (edges == null || faces == null)
            throw new InvalidOperationException("chamfer body topology is unavailable");
        if (edges.Length != expectedEdges.Count) { ok = false; errors.Add("edge_count"); }
        if (faces.Length != expectedFaces.Count) { ok = false; errors.Add("face_count"); }

        HashSet<string> bodyEdges = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> bodyFaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (Face face in faces)
        {
            if (face == null || !bodyFaces.Add(face.Tag.ToString()))
            {
                ok = false;
                errors.Add("duplicate_body_face");
            }
        }
        foreach (Edge edge in edges)
        {
            if (edge == null) { ok = false; errors.Add("null_body_edge"); continue; }
            string tag = edge.Tag.ToString();
            if (!bodyEdges.Add(tag)) { ok = false; errors.Add("duplicate_body_edge:" + tag); }
            Point3d pa, pb;
            edge.GetVertices(out pa, out pb);
            double[] a = Ug11BoxEdgeSupport.Point(pa);
            double[] b = Ug11BoxEdgeSupport.Point(pb);
            int matches = 0;
            F17ExpectedEdge hit = null;
            if (edge.SolidEdgeType == Edge.EdgeType.Linear)
            {
                foreach (F17ExpectedEdge e in expectedEdges)
                {
                    if ((Ug11BoxEdgeSupport.SamePoint(a, e.A) && Ug11BoxEdgeSupport.SamePoint(b, e.B)) ||
                        (Ug11BoxEdgeSupport.SamePoint(a, e.B) && Ug11BoxEdgeSupport.SamePoint(b, e.A)))
                    {
                        matches++;
                        hit = e;
                    }
                }
            }
            if (matches != 1 || hit == null || hit.Tag != null)
            {
                ok = false;
                errors.Add("edge_geometry:" + tag);
                continue;
            }
            hit.Tag = tag;
        }
        foreach (F17ExpectedEdge e in expectedEdges)
        {
            if (e.Tag == null) { ok = false; errors.Add("missing_expected_edge"); }
        }

        Part part = body.OwningPart as Part;
        if (part == null) throw new InvalidOperationException("chamfer body has no owning part");
        Unit areaUnit = part.UnitCollection.FindObject("SquareMilliMeter");
        Unit lengthUnit = part.UnitCollection.FindObject("MilliMeter");
        if (areaUnit == null || lengthUnit == null)
            throw new InvalidOperationException("NX millimeter units are unavailable for chamfer face measurement");

        UFSession uf = UFSession.GetUFSession();
        foreach (Face face in faces)
        {
            if (face == null) { ok = false; errors.Add("null_body_face"); continue; }
            string tag = face.Tag.ToString();
            Edge[] boundary = face.GetEdges();
            if (boundary == null) { ok = false; errors.Add("null_face_boundary:" + tag); continue; }
            HashSet<string> actual = new HashSet<string>(StringComparer.Ordinal);
            foreach (Edge edge in boundary)
            {
                if (edge == null) { ok = false; errors.Add("null_face_edge:" + tag); continue; }
                string edgeTag = edge.Tag.ToString();
                if (!bodyEdges.Contains(edgeTag) || !actual.Add(edgeTag))
                {
                    ok = false;
                    errors.Add("invalid_face_edge:" + tag);
                }
            }
            int type, normalSense;
            double radius, radialData;
            double[] point = new double[3];
            double[] direction = new double[3];
            double[] bounds = new double[6];
            uf.Modl.AskFaceData(face.Tag, out type, point, direction, bounds, out radius, out radialData, out normalSense);
            int matches = 0;
            F17ExpectedFace hit = null;
            foreach (F17ExpectedFace candidate in expectedFaces.Values)
            {
                HashSet<string> wanted = new HashSet<string>(StringComparer.Ordinal);
                bool complete = true;
                foreach (F17ExpectedEdge edge in candidate.Edges)
                {
                    if (edge.Tag == null || !wanted.Add(edge.Tag)) complete = false;
                }
                if (complete && wanted.SetEquals(actual) && F17PlaneMatches(candidate, type, point, direction))
                {
                    matches++;
                    hit = candidate;
                }
            }
            if (matches != 1 || hit == null || hit.Tag != null)
            {
                ok = false;
                errors.Add("face_geometry_or_boundary:" + tag);
                continue;
            }
            hit.Tag = tag;
            MeasureFaces measurement = part.MeasureManager.NewFaceProperties(
                areaUnit, lengthUnit, Ug11ExtrudeSupport.F12MassPropertyAccuracy,
                new IParameterizedSurface[] { face });
            double actualArea;
            try
            {
                if (measurement == null)
                    throw new InvalidOperationException("NX returned null MeasureFaces for chamfer face");
                actualArea = measurement.Area;
                if (!Ug11P2ReadSupport.IsFinite(actualArea) ||
                    !Ug11P2ReadSupport.IsFinite(hit.Area) ||
                    Math.Abs(actualArea - hit.Area) > Math.Max(1e-5, Math.Abs(hit.Area) * 1e-6))
                {
                    ok = false;
                    errors.Add("face_area:" + tag);
                }
            }
            finally
            {
                if (measurement != null)
                {
                    try { measurement.Dispose(); }
                    catch (Exception ex)
                    {
                        throw new F12BodyGeometrySnapshot.CleanupException("F17 MeasureFaces.Dispose", ex);
                    }
                }
            }
            observed.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "expected_face", hit.Key },
                { "face_id", face.JournalIdentifier },
                { "face_tag", tag },
                { "expected_area_mm2", Ug11P2ReadSupport.IsFinite(hit.Area) ? (object)hit.Area : null },
                { "actual_area_mm2", Ug11P2ReadSupport.IsFinite(actualArea) ? (object)actualArea : null },
                { "boundary_edge_count", boundary.Length }
            });
        }
        foreach (F17ExpectedFace face in expectedFaces.Values)
        {
            if (face.Tag == null) { ok = false; errors.Add("missing_expected_face:" + face.Key); }
        }
        foreach (Edge edge in edges)
        {
            if (edge == null) continue;
            string tag = edge.Tag.ToString();
            F17ExpectedEdge hit = null;
            foreach (F17ExpectedEdge e in expectedEdges)
            {
                if (e.Tag == tag) { hit = e; break; }
            }
            Face[] adjacent = edge.GetFaces();
            if (hit == null || adjacent == null || adjacent.Length != 2 ||
                adjacent[0] == null || adjacent[1] == null || adjacent[0].Tag.Equals(adjacent[1].Tag))
            {
                ok = false;
                errors.Add("edge_adjacency:" + tag);
                continue;
            }
            HashSet<string> actual = new HashSet<string>(StringComparer.Ordinal);
            foreach (Face face in adjacent)
            {
                string faceTag = face.Tag.ToString();
                actual.Add(faceTag);
                int back = 0;
                Edge[] faceEdges = face.GetEdges();
                if (faceEdges != null)
                {
                    foreach (Edge fe in faceEdges)
                        if (fe != null && fe.Tag.Equals(edge.Tag)) back++;
                }
                if (!bodyFaces.Contains(faceTag) || back != 1)
                {
                    ok = false;
                    errors.Add("edge_face_reciprocity:" + tag);
                }
            }
            string f1 = expectedFaces[hit.Face1].Tag;
            string f2 = expectedFaces[hit.Face2].Tag;
            if (f1 == null || f2 == null || f1 == f2 || !actual.SetEquals(new string[] { f1, f2 }))
            {
                ok = false;
                errors.Add("edge_expected_adjacency:" + tag);
            }
        }

        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", ok ? "VERIFIED" : "MISMATCH" },
            { "axis", ax },
            { "j_axis", j },
            { "k_axis", k },
            { "expected_edge_count", expectedEdges.Count },
            { "actual_edge_count", edges.Length },
            { "expected_face_count", expectedFaces.Count },
            { "actual_face_count", faces.Length },
            { "offset_j_mm", dj },
            { "offset_k_mm", dk },
            { "input_edges", inputEvidence },
            { "faces", observed },
            { "errors", errors }
        };
        return ok;
    }

    internal static bool ChamferBodyEffectMatches(
        List<Ug11BodyMeasure> bodiesBefore,
        string targetBodyId,
        string targetBodyTag,
        List<Ug11BoxEdge> selectedEdges,
        double offsetJ,
        double offsetK,
        List<Ug11BodyMeasure> affected,
        List<Ug11BodyMeasure> bodiesAfter,
        Dictionary<string, string> fingerprintsBefore,
        Dictionary<string, string> fingerprintsAfter,
        Dictionary<string, string> sessionSigsBefore,
        Dictionary<string, string> sessionSigsAfter,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        if (bodiesBefore == null || bodiesAfter == null || String.IsNullOrEmpty(targetBodyId) ||
            String.IsNullOrEmpty(targetBodyTag) || selectedEdges == null || selectedEdges.Count == 0 ||
            affected == null || fingerprintsBefore == null || fingerprintsAfter == null ||
            sessionSigsBefore == null || sessionSigsAfter == null)
        {
            evidence.Add("status", "MISMATCH");
            evidence.Add("reason", "chamfer body-effect inputs are unavailable");
            return false;
        }

        HashSet<string> excludedBefore = new HashSet<string>(StringComparer.Ordinal);
        excludedBefore.Add(targetBodyTag);
        HashSet<string> excludedAfter = new HashSet<string>(StringComparer.Ordinal);
        foreach (Ug11BodyMeasure x in affected)
        {
            if (x != null && !String.IsNullOrEmpty(x.TagText))
                excludedAfter.Add(x.TagText);
        }

        Dictionary<string, string> beforeOther = Ug11BooleanSupport.FilterMap(fingerprintsBefore, excludedBefore);
        Dictionary<string, string> afterOther = Ug11BooleanSupport.FilterMap(fingerprintsAfter, excludedAfter);
        Dictionary<string, string> beforeSigOther = Ug11BooleanSupport.FilterMap(sessionSigsBefore, excludedBefore);
        Dictionary<string, string> afterSigOther = Ug11BooleanSupport.FilterMap(sessionSigsAfter, excludedAfter);

        Dictionary<string, object> comparison;
        bool others = Ug11ExtrudeSupport.BodyFingerprintsEqual(beforeOther, afterOther, out comparison);
        Dictionary<string, object> sigComparison;
        bool sigOthers = Ug11ExtrudeSupport.BodyFingerprintsEqual(beforeSigOther, afterSigOther, out sigComparison);

        Ug11BodyMeasure prior = null;
        try { prior = Ug11ExtrudeSupport.FindBodyMeasure(bodiesBefore, targetBodyId); }
        catch { prior = null; }
        double? v = Ug11ExtrudeSupport.AggregateBodyVolume(affected);

        double removed = 0.0;
        foreach (Ug11BoxEdge e in selectedEdges)
        {
            if (e == null || e.A == null || e.B == null)
            {
                removed = Double.NaN;
                break;
            }
            removed += 0.5 * offsetJ * offsetK * Math.Abs(e.A[e.Axis] - e.B[e.Axis]);
        }
        double expected = prior != null && prior.VolumeMm3.HasValue && Ug11P2ReadSupport.IsFinite(prior.VolumeMm3.Value)
            ? prior.VolumeMm3.Value - removed
            : Double.NaN;

        bool ok = affected.Count == 1 && affected[0] != null && affected[0].IsSolid &&
            affected[0].BboxMm != null && affected[0].BboxMm.Length == 6 &&
            bodiesAfter.Count == bodiesBefore.Count && others && sigOthers &&
            v.HasValue && Ug11P2ReadSupport.IsFinite(v.Value) && v.Value > 0.0 &&
            Ug11P2ReadSupport.IsFinite(expected) &&
            Math.Abs(v.Value - expected) <= Math.Max(1e-5, Math.Abs(expected) * 1e-7);

        evidence.Add("status", ok ? "VERIFIED" : "MISMATCH");
        evidence.Add("expected_volume_mm3", Ug11P2ReadSupport.IsFinite(expected) ? (object)expected : null);
        evidence.Add("actual_volume_mm3", (v.HasValue && Ug11P2ReadSupport.IsFinite(v.Value)) ? (object)v.Value : null);
        evidence.Add("nonparticipating_bodies", comparison);
        evidence.Add("nonparticipating_session_signatures", sigComparison);
        return ok;
    }

    internal static bool PreExistingModelStatePreserved(
        string targetBodyId,
        string newFeatureId,
        Feature liveChamferFeature,
        Dictionary<string, object> definition,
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
        Dictionary<string, object> existingChamfersBefore,
        Dictionary<string, object> existingChamfersAfter,
        Dictionary<string, object> existingEdgeBlendsBefore,
        Dictionary<string, object> existingEdgeBlendsAfter,
        out Dictionary<string, object> evidence)
    {
        return Ug11BoxEdgeSupport.PreExistingModelStatePreserved(
            "chamfer", targetBodyId, newFeatureId, liveChamferFeature, definition, affectedBodyIds,
            expressionsBefore, expressionsAfter, featuresBefore, featuresAfter, sketchesBefore, sketchesAfter,
            curvesSignatureBefore, curvesSignatureAfter, existingBooleansBefore, existingBooleansAfter,
            existingChamfersBefore, existingChamfersAfter, existingEdgeBlendsBefore, existingEdgeBlendsAfter,
            out evidence);
    }
}
