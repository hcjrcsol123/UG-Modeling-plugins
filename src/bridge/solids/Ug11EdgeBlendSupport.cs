using System;
using System.Collections.Generic;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;
using Box = Ug11BoxEdgeSupport;

internal static class Ug11EdgeBlendSupport
{
    internal static M3EdgeBlendRequest NormalizeAndValidateRequest(M3EdgeBlendRequest source)
    {
        if (source == null ||
            String.IsNullOrWhiteSpace(source.RevisionId) || source.RevisionId.Length > 128 ||
            String.IsNullOrWhiteSpace(source.TargetBodyId) || source.TargetBodyId.Length > 4096 ||
            source.EdgeIds == null || source.EdgeIds.Length < 1 || source.EdgeIds.Length > 32 ||
            !Ug11P2ReadSupport.IsFinite(source.RadiusMm) || source.RadiusMm <= 0.0)
            throw new M2ModelException("INVALID_REQUEST", "invalid edge blend request");

        HashSet<string> unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in source.EdgeIds)
            if (String.IsNullOrWhiteSpace(id) || id.Length > 4096 || !unique.Add(id))
                throw new M2ModelException("INVALID_REQUEST", "edge IDs must be distinct nonempty strings");

        return new M3EdgeBlendRequest
        {
            RevisionId = source.RevisionId,
            TargetBodyId = source.TargetBodyId,
            EdgeIds = (string[])source.EdgeIds.Clone(),
            RadiusMm = source.RadiusMm
        };
    }

    internal static bool F16DefinitionMatches(M3EdgeBlendRequest request, string[] expectedTags,
        Dictionary<string, object> definition)
    {
        if (request == null || request.EdgeIds == null || expectedTags == null || expectedTags.Length == 0 ||
            expectedTags.Length != request.EdgeIds.Length || definition == null)
            return false;

        // Read already proves one constant circular chainset and checks the dumb rule against the collector.
        // The committed input edges are suppressed. Compare their session Tags, independent of rule order.
        object tagsValue, radius, units, section;
        if (!definition.TryGetValue("edge_tags", out tagsValue) ||
            !definition.TryGetValue("radius_mm", out radius) || !(radius is double) ||
            !definition.TryGetValue("radius_units", out units) || !Object.Equals(units, "MilliMeter") ||
            !definition.TryGetValue("section", out section) || !Object.Equals(section, "Circular"))
            return false;
        string[] tags = tagsValue as string[];
        HashSet<string> expected = new HashSet<string>(expectedTags, StringComparer.Ordinal);
        return tags != null && tags.Length == expectedTags.Length && expected.Count == tags.Length &&
            expected.SetEquals(tags) && (double)radius > 0.0 && Box.Near((double)radius, request.RadiusMm);
    }

    internal static bool RawEdgeBlendDefinitionsEqual(Dictionary<string, object> a, Dictionary<string, object> b)
    {
        return a != null && b != null &&
            String.Equals(M2Json.CanonicalText(a), M2Json.CanonicalText(b), StringComparison.Ordinal);
    }

    internal static bool PreExistingEdgeBlendDefinitionsPreserved(
        Dictionary<string, object> before, Dictionary<string, object> after)
    {
        return EdgeBlendDefinitionsEqual(before, after, false);
    }

    internal static bool EdgeBlendDefinitionsEqual(Dictionary<string, object> a,
        Dictionary<string, object> b, bool allowPickHintShift)
    {
        if (!allowPickHintShift) return RawEdgeBlendDefinitionsEqual(a, b);
        if (a == null || b == null || a.Count != b.Count) return false;
        foreach (KeyValuePair<string, object> entry in a)
        {
            object other;
            if (!b.TryGetValue(entry.Key, out other) ||
                !SameDefinitionExceptPickHints(entry.Value, other, false))
                return false;
        }
        return true;
    }

    private static bool SameDefinitionExceptPickHints(object before, object after, bool downstream)
    {
        Dictionary<string, object> a = before as Dictionary<string, object>;
        Dictionary<string, object> b = after as Dictionary<string, object>;
        if (a == null || b == null) return false;
        // The factory sorts EdgeDumb IDs ordinally. Reopen permits only coordinate roundoff.
        // Regeneration can move picks further, provided their topology remains unambiguous.
        List<string> idsA = Ug11BooleanSupport.ReadStringArrayOrList(a, "edge_ids");
        List<string> idsB = Ug11BooleanSupport.ReadStringArrayOrList(b, "edge_ids");
        if (idsA.Count == 0 || idsA.Count != idsB.Count) return false;
        if (downstream && idsA.Count > 1 &&
            (!Ug11P2ReadSupport.HasDistinctJournalTopologies(idsA) ||
             !Ug11P2ReadSupport.HasDistinctJournalTopologies(idsB)))
            return false;
        for (int i = 0; i < idsA.Count; i++)
        {
            if (Box.ExtractEdgeTopologicalPrefix(idsA[i]) == null ||
                (downstream ? !Ug11P2ReadSupport.JournalIdentifiersSameTopology(idsA[i], idsB[i])
                            : !Ug11P2ReadSupport.JournalIdentifiersNear(idsA[i], idsB[i])))
                return false;
        }

        // Normalize only checked fields on a copy. Formula, options and rule data remain exact.
        Dictionary<string, object> normalized = new Dictionary<string, object>(b, StringComparer.Ordinal);
        normalized["edge_ids"] = a["edge_ids"];
        foreach (string key in new string[] { "radius_mm", "tolerance" })
        {
            object left, right;
            if (!a.TryGetValue(key, out left) || !b.TryGetValue(key, out right) ||
                !(left is double) || !(right is double) ||
                !Ug11P2ReadSupport.NearlyEqualTol((double)left, (double)right, 1e-12))
                return false;
            normalized[key] = left;
        }
        return RawEdgeBlendDefinitionsEqual(a, normalized);
    }

    internal static bool PreExistingEdgeBlendDefinitionsPreservedForParameterEdit(
        Dictionary<string, object> before, Dictionary<string, object> after,
        HashSet<string> downstreamFeatureIds, out string failure)
    {
        failure = null;
        if (before == null || after == null)
            failure = "edge blend definition inventory is unavailable";
        else if (before.Count != after.Count)
            failure = "edge blend feature count changed during parameter edit";
        if (failure != null) return false;

        foreach (KeyValuePair<string, object> entry in before)
        {
            object current;
            if (!after.TryGetValue(entry.Key, out current))
                failure = "edge blend feature missing after parameter edit: " + entry.Key;
            else if (downstreamFeatureIds != null && downstreamFeatureIds.Contains(entry.Key))
            {
                if (!SameDefinitionExceptPickHints(entry.Value, current, true))
                    failure = "downstream edge blend parameters or options changed during parameter edit: " + entry.Key;
            }
            else if (!RawEdgeBlendDefinitionsEqual(entry.Value as Dictionary<string, object>,
                current as Dictionary<string, object>))
                failure = "non-downstream edge blend definition changed: " + entry.Key;
            if (failure != null) return false;
        }
        return true;
    }

    private static object FiniteOrNull(double value)
    {
        return Ug11P2ReadSupport.IsFinite(value) ? (object)value : null;
    }

    private static bool SameBox(double[] a, double[] b)
    {
        if (a == null || b == null || a.Length != 6 || b.Length != 6) return false;
        for (int i = 0; i < 6; i++)
            if (!Box.Near(a[i], b[i])) return false;
        return true;
    }

    internal static bool EdgeBlendBodyEffectMatches(
        List<Ug11BodyMeasure> bodiesBefore, string targetBodyId, string targetBodyTag,
        List<Ug11BoxEdge> selectedEdges, double radius,
        List<Ug11BodyMeasure> affected, List<Ug11BodyMeasure> bodiesAfter,
        Dictionary<string, string> fingerprintsBefore, Dictionary<string, string> fingerprintsAfter,
        Dictionary<string, string> sessionSigsBefore, Dictionary<string, string> sessionSigsAfter,
        out Dictionary<string, object> evidence)
    {
        evidence = new Dictionary<string, object>(StringComparer.Ordinal);
        evidence.Add("status", "MISMATCH");
        if (bodiesBefore == null || bodiesAfter == null || String.IsNullOrEmpty(targetBodyId) ||
            String.IsNullOrEmpty(targetBodyTag) || selectedEdges == null || selectedEdges.Count == 0 ||
            affected == null || fingerprintsBefore == null || fingerprintsAfter == null ||
            sessionSigsBefore == null || sessionSigsAfter == null)
        {
            evidence.Add("reason", "edge blend body-effect inputs are unavailable");
            return false;
        }

        Dictionary<string, object> others;
        bool preserved = Ug11ExtrudeSupport.NonTargetBodiesMatch(
            fingerprintsBefore, fingerprintsAfter, sessionSigsBefore, sessionSigsAfter,
            targetBodyTag, affected, out others);
        Ug11BodyMeasure prior;
        try { prior = Ug11ExtrudeSupport.FindBodyMeasure(bodiesBefore, targetBodyId); }
        catch (M2ModelException) { prior = null; }
        Ug11BodyMeasure result = affected.Count == 1 ? affected[0] : null;
        // Both measurements come from AskBoundingBoxExact, in the same absolute coordinate system.
        bool boundsMatch = prior != null && result != null && SameBox(prior.BboxMm, result.BboxMm);
        double removed = 0.0;
        foreach (Ug11BoxEdge edge in selectedEdges)
        {
            if (edge == null || edge.Axis < 0 || edge.Axis > 2 ||
                edge.A == null || edge.A.Length != 3 || edge.B == null || edge.B.Length != 3)
            {
                removed = Double.NaN;
                break;
            }
            removed += (1.0 - Math.PI / 4.0) * radius * radius * Math.Abs(edge.A[edge.Axis] - edge.B[edge.Axis]);
        }
        double original = prior == null ? Double.NaN : prior.VolumeMm3.GetValueOrDefault(Double.NaN);
        double expected = original - removed;
        double actual = Ug11ExtrudeSupport.AggregateBodyVolume(affected).GetValueOrDefault(Double.NaN);
        double tolerance = Math.Max(1e-5, Math.Abs(expected) * 1e-7);
        bool ok = result != null && result.IsSolid && boundsMatch && preserved &&
            bodiesBefore.Count == bodiesAfter.Count && prior.IsSolid && prior.TagText == targetBodyTag &&
            radius > 0.0 && removed > 0.0 && Ug11P2ReadSupport.IsFinite(expected) && expected > 0.0 &&
            Ug11P2ReadSupport.IsFinite(actual) && actual > 0.0 && actual < original &&
            Math.Abs(actual - expected) <= tolerance;

        evidence["status"] = ok ? "VERIFIED" : "MISMATCH";
        evidence.Add("removed_volume_mm3", FiniteOrNull(removed));
        evidence.Add("expected_volume_mm3", FiniteOrNull(expected));
        evidence.Add("actual_volume_mm3", FiniteOrNull(actual));
        evidence.Add("volume_tolerance_mm3", FiniteOrNull(tolerance));
        evidence.Add("bounding_box_matches", boundsMatch);
        evidence.Add("nonparticipating_bodies", others["comparison"]);
        evidence.Add("nonparticipating_session_signatures", others["session_signature_comparison"]);
        return ok;
    }

    internal static bool PreExistingModelStatePreserved(
        string targetBodyId, string newFeatureId, Feature liveEdgeBlendFeature,
        Dictionary<string, object> definition, List<string> affectedBodyIds,
        List<object> expressionsBefore, List<object> expressionsAfter,
        List<object> featuresBefore, List<object> featuresAfter,
        List<object> sketchesBefore, List<object> sketchesAfter,
        string curvesSignatureBefore, string curvesSignatureAfter,
        Dictionary<string, object> existingBooleansBefore, Dictionary<string, object> existingBooleansAfter,
        Dictionary<string, object> existingChamfersBefore, Dictionary<string, object> existingChamfersAfter,
        Dictionary<string, object> existingEdgeBlendsBefore, Dictionary<string, object> existingEdgeBlendsAfter,
        out Dictionary<string, object> evidence)
    {
        return Box.PreExistingModelStatePreserved(
            "edge_blend", targetBodyId, newFeatureId, liveEdgeBlendFeature, definition, affectedBodyIds,
            expressionsBefore, expressionsAfter, featuresBefore, featuresAfter, sketchesBefore, sketchesAfter,
            curvesSignatureBefore, curvesSignatureAfter, existingBooleansBefore, existingBooleansAfter,
            existingChamfersBefore, existingChamfersAfter, existingEdgeBlendsBefore, existingEdgeBlendsAfter,
            out evidence);
    }

    private sealed class ExpectedFace
    {
        internal int Axis;
        internal double[] Point;
        internal double Area;
        internal Ug11BoxEdge Input; // Only cylinders have a source edge.
        internal readonly List<ExpectedEdge> Boundary = new List<ExpectedEdge>();
        internal string Tag;
        internal Dictionary<string, object> Observation;
        internal int PlanarAdjacencies;
    }

    private sealed class ExpectedEdge
    {
        internal double[] A, B, Corner;
        internal ExpectedFace First, Second;
        internal Edge Actual;
    }

    private static void AddEdge(List<ExpectedEdge> edges, double[] a, double[] b,
        ExpectedFace first, ExpectedFace second, double[] corner = null)
    {
        ExpectedEdge edge = new ExpectedEdge { A = a, B = b, First = first, Second = second, Corner = corner };
        edges.Add(edge);
        first.Boundary.Add(edge);
        second.Boundary.Add(edge);
    }

    private static bool SameEndpoints(double[] a, double[] b, double[] x, double[] y)
    {
        return (Box.SamePoint(a, x) && Box.SamePoint(b, y)) ||
            (Box.SamePoint(a, y) && Box.SamePoint(b, x));
    }

    private static double[] Offset(double[] point, int axis, double amount)
    {
        double[] result = (double[])point.Clone();
        result[axis] += amount;
        return result;
    }

    // Planes use the same indices as box (low XYZ, high XYZ). Append one cylinder per input.
    private static bool BuildBoundary(double[] box, List<Ug11BoxEdge> inputs, double radius,
        List<ExpectedFace> faces, List<ExpectedEdge> edges)
    {
        if (inputs == null || inputs.Count == 0 || inputs[0] == null || box == null || box.Length != 6 ||
            !Ug11P2ReadSupport.IsFinite(radius) || radius <= 0.0) return false;
        int ax = inputs[0].Axis;
        if (ax < 0 || ax > 2) return false;
        int j = (ax + 1) % 3, k = (ax + 2) % 3;
        double[] size = new double[3];
        for (int i = 0; i < 3; i++)
        {
            size[i] = box[i + 3] - box[i];
            if (!Ug11P2ReadSupport.IsFinite(size[i]) ||
                size[i] <= (i == ax ? 0.0 : 2.0 * radius) + Box.CoordinateToleranceMm)
                return false;
        }
        for (int i = 0; i < 6; i++)
        {
            int normal = i % 3;
            double[] p = new double[3];
            p[normal] = box[i];
            double area = size[(normal + 1) % 3] * size[(normal + 2) % 3];
            if (normal == ax) area -= inputs.Count * (1.0 - Math.PI / 4.0) * radius * radius;
            faces.Add(new ExpectedFace { Axis = normal, Point = p, Area = area });
        }

        ExpectedFace[,] blends = new ExpectedFace[2, 2];
        foreach (Ug11BoxEdge input in inputs)
        {
            if (input == null || input.Axis != ax || input.A == null || input.A.Length != 3) return false;
            int a = Box.Near(input.A[j], box[j]) ? 0 : 1;
            int b = Box.Near(input.A[k], box[k]) ? 0 : 1;
            double[] lo = Box.Corner(box, ax, j, k, a, b, 0);
            double[] hi = Box.Corner(box, ax, j, k, a, b, 1);
            if (blends[a, b] != null || !SameEndpoints(input.A, input.B, lo, hi)) return false;
            double[] center = Offset(lo, j, a == 0 ? radius : -radius);
            center[k] += b == 0 ? radius : -radius;
            ExpectedFace cylinder = new ExpectedFace
            {
                Axis = ax, Point = center, Input = input, Area = size[ax] * Math.PI * radius / 2.0
            };
            faces.Add(cylinder);
            blends[a, b] = cylinder;
            faces[j + 3 * a].Area -= size[ax] * radius;
            faces[k + 3 * b].Area -= size[ax] * radius;
        }

        // Each selected longitudinal line becomes two tangent lines and two quarter circles.
        for (int a = 0; a < 2; a++)
        for (int b = 0; b < 2; b++)
        {
            ExpectedFace sideJ = faces[j + 3 * a], sideK = faces[k + 3 * b];
            double[] lo = Box.Corner(box, ax, j, k, a, b, 0);
            double[] hi = Box.Corner(box, ax, j, k, a, b, 1);
            ExpectedFace cylinder = blends[a, b];
            if (cylinder == null)
            {
                AddEdge(edges, lo, hi, sideJ, sideK);
                continue;
            }
            double dj = a == 0 ? radius : -radius, dk = b == 0 ? radius : -radius;
            double[] loJ = Offset(lo, j, dj), hiJ = Offset(hi, j, dj);
            double[] loK = Offset(lo, k, dk), hiK = Offset(hi, k, dk);
            AddEdge(edges, loJ, hiJ, sideK, cylinder);
            AddEdge(edges, loK, hiK, sideJ, cylinder);
            AddEdge(edges, loJ, loK, faces[ax], cylinder, lo);
            AddEdge(edges, hiJ, hiK, faces[ax + 3], cylinder, hi);
        }

        // Trim both ends of each transverse segment independently.
        for (int side = 0; side < 2; side++)
        for (int fixedSide = 0; fixedSide < 2; fixedSide++)
        {
            ExpectedFace cap = faces[ax + 3 * side];
            double[] start = Box.Corner(box, ax, j, k, fixedSide, 0, side);
            double[] end = Box.Corner(box, ax, j, k, fixedSide, 1, side);
            if (blends[fixedSide, 0] != null) start[k] += radius;
            if (blends[fixedSide, 1] != null) end[k] -= radius;
            AddEdge(edges, start, end, cap, faces[j + 3 * fixedSide]);

            start = Box.Corner(box, ax, j, k, 0, fixedSide, side);
            end = Box.Corner(box, ax, j, k, 1, fixedSide, side);
            if (blends[0, fixedSide] != null) start[j] += radius;
            if (blends[1, fixedSide] != null) end[j] -= radius;
            AddEdge(edges, start, end, cap, faces[k + 3 * fixedSide]);
        }
        return true;
    }

    private static bool F16ArcMidpoint(UFSession uf, ExpectedEdge edge, double radius)
    {
        IntPtr evaluator = IntPtr.Zero;
        try
        {
            uf.Eval.Initialize2(edge.Actual.Tag, out evaluator);
            if (evaluator == IntPtr.Zero) return false;
            bool isArc;
            uf.Eval.IsArc(evaluator, out isArc);
            if (!isArc) return false;
            double[] limits = new double[2];
            uf.Eval.AskLimits(evaluator, limits);
            if (!(Math.Abs(limits[1] - limits[0] - Math.PI / 2.0) < Box.AxisAlignmentTolerance))
                return false;
            double[] point = new double[3];
            uf.Eval.Evaluate(evaluator, 1, (limits[0] + limits[1]) * 0.5, point, new double[3]);
            UFEval.Arc arc;
            uf.Eval.AskArc(evaluator, out arc);
            int axis = edge.Second.Axis;
            double[] center = (double[])edge.Second.Point.Clone();
            center[axis] = edge.Corner[axis];
            double[] midpoint = new double[3];
            for (int i = 0; i < 3; i++)
                midpoint[i] = center[i] + (edge.Corner[i] - center[i]) / Math.Sqrt(2.0);
            return Box.SamePoint(point, midpoint) && Box.SamePoint(arc.center, center) &&
                Box.Near(arc.radius, radius) && Math.Abs(arc.x_axis[axis]) < Box.AxisAlignmentTolerance &&
                Math.Abs(arc.y_axis[axis]) < Box.AxisAlignmentTolerance;
        }
        finally
        {
            if (evaluator != IntPtr.Zero)
            {
                try { uf.Eval.Free(evaluator); }
                catch (Exception ex) { throw new F12BodyGeometrySnapshot.CleanupException("F16 UF.Eval.Free", ex); }
            }
        }
    }

    private static void MatchEdges(UFSession uf, Edge[] actual, List<ExpectedEdge> expected,
        double radius, List<object> errors)
    {
        HashSet<Tag> seen = new HashSet<Tag>();
        foreach (Edge edge in actual)
        {
            Point3d start, end;
            edge.GetVertices(out start, out end);
            double[] a = Box.Point(start), b = Box.Point(end);
            Edge.EdgeType type = edge.SolidEdgeType;
            ExpectedEdge hit = null;
            int matches = 0;
            foreach (ExpectedEdge candidate in expected)
            {
                Edge.EdgeType wanted = candidate.Corner == null ? Edge.EdgeType.Linear : Edge.EdgeType.Circular;
                if (type != wanted || !SameEndpoints(a, b, candidate.A, candidate.B)) continue;
                hit = candidate;
                matches++;
            }
            if (matches != 1 || hit.Actual != null || !seen.Add(edge.Tag))
            {
                errors.Add("edge_geometry:" + edge.Tag);
                continue;
            }
            hit.Actual = edge;
            if (hit.Corner != null && !F16ArcMidpoint(uf, hit, radius))
                errors.Add("arc_quadrant:" + edge.Tag);
        }
        foreach (ExpectedEdge edge in expected)
            if (edge.Actual == null) errors.Add("missing_expected_edge");
    }

    private static double MeasureArea(Part part, Face face, Unit areaUnit, Unit lengthUnit)
    {
        MeasureFaces measurement = part.MeasureManager.NewFaceProperties(
            areaUnit, lengthUnit, Ug11ExtrudeSupport.F12MassPropertyAccuracy,
            new IParameterizedSurface[] { face });
        if (measurement == null) return Double.NaN;
        try { return measurement.Area; }
        finally
        {
            try { measurement.Dispose(); }
            catch (Exception ex) { throw new F12BodyGeometrySnapshot.CleanupException("F16 MeasureFaces.Dispose", ex); }
        }
    }

    private static bool FaceMatches(ExpectedFace expected, HashSet<Tag> boundary, int type,
        double[] point, double[] direction, double[] bounds, double actualRadius, double[] box, double radius)
    {
        if (expected.Boundary.Count != boundary.Count) return false;
        foreach (ExpectedEdge edge in expected.Boundary)
            if (edge.Actual == null || !boundary.Contains(edge.Actual.Tag)) return false;
        int axis = expected.Axis;
        if (!(Math.Abs(Math.Abs(direction[axis]) - 1.0) < Box.AxisAlignmentTolerance)) return false;
        if (expected.Input == null)
            return type == UFConstants.UF_MODL_PLANAR_FACE && Box.Near(point[axis], expected.Point[axis]);

        if (type != UFConstants.UF_MODL_CYLINDRICAL_FACE || !Box.Near(actualRadius, radius) ||
            !Box.Near(bounds[axis], box[axis]) || !Box.Near(bounds[axis + 3], box[axis + 3]))
            return false;
        for (int i = 0; i < 3; i++)
            if (i != axis && !Box.Near(point[i], expected.Point[i])) return false;
        return true;
    }

    private static void MatchFaces(UFSession uf, Part part, Face[] actual, List<ExpectedFace> expected,
        double[] box, double radius, List<object> errors, out int planes, out int cylinders)
    {
        planes = cylinders = 0;
        Unit areaUnit = part.UnitCollection.FindObject("SquareMilliMeter");
        Unit lengthUnit = part.UnitCollection.FindObject("MilliMeter");
        if (areaUnit == null || lengthUnit == null)
            throw new InvalidOperationException("NX millimeter units are unavailable for edge blend face measurement");
        HashSet<Tag> seen = new HashSet<Tag>();
        foreach (Face face in actual)
        {
            int type, sense;
            double r, radialData;
            double[] p = new double[3], d = new double[3], bounds = new double[6];
            uf.Modl.AskFaceData(face.Tag, out type, p, d, bounds, out r, out radialData, out sense);
            if (type == UFConstants.UF_MODL_PLANAR_FACE) planes++;
            else if (type == UFConstants.UF_MODL_CYLINDRICAL_FACE) cylinders++;
            else { errors.Add("unsupported_face:" + face.Tag); continue; }

            HashSet<Tag> boundary = new HashSet<Tag>();
            foreach (Edge edge in face.GetEdges())
                if (!boundary.Add(edge.Tag)) errors.Add("duplicate_face_edge:" + face.Tag);
            ExpectedFace hit = null;
            foreach (ExpectedFace candidate in expected)
            {
                if (!FaceMatches(candidate, boundary, type, p, d, bounds, r, box, radius)) continue;
                hit = candidate;
                break;
            }
            if (hit == null || hit.Tag != null || !seen.Add(face.Tag))
            {
                errors.Add("face_geometry_or_boundary:" + face.Tag);
                continue;
            }
            hit.Tag = face.Tag.ToString();
            double area = MeasureArea(part, face, areaUnit, lengthUnit);
            if (!Ug11P2ReadSupport.IsFinite(area) || !Ug11P2ReadSupport.IsFinite(hit.Area) ||
                area <= 0.0 || hit.Area <= 0.0 || Math.Abs(area - hit.Area) > Math.Max(1e-5, hit.Area * 1e-6))
                errors.Add("face_area:" + hit.Tag);

            if (hit.Input == null) continue;
            if (!Array.TrueForAll(p, Ug11P2ReadSupport.IsFinite) ||
                !Array.TrueForAll(d, Ug11P2ReadSupport.IsFinite) ||
                !Array.TrueForAll(bounds, Ug11P2ReadSupport.IsFinite))
            {
                errors.Add("nonfinite_cylinder:" + hit.Tag);
                continue;
            }
            // Boundary equality above proves both tangent lines and both evaluated arcs.
            hit.Observation = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "face_id", face.JournalIdentifier }, { "face_tag", hit.Tag },
                { "radius_mm", r }, { "axis_point_mm", p }, { "axis_direction", d }, { "bounds_mm", bounds },
                { "linear_edges", 2 }, { "circular_edges", 2 }
            };
        }
        foreach (ExpectedFace face in expected)
            if (face.Tag == null) errors.Add("missing_expected_face");
    }

    internal static bool F16Coverage(Body body, double[] box, List<Ug11BoxEdge> selectedEdges,
        double radius, out Dictionary<string, object> evidence)
    {
        List<ExpectedFace> expectedFaces = new List<ExpectedFace>();
        List<ExpectedEdge> expectedEdges = new List<ExpectedEdge>();
        if (body == null || !BuildBoundary(box, selectedEdges, radius, expectedFaces, expectedEdges))
        {
            evidence = new Dictionary<string, object> { { "status", "MISMATCH" }, { "errors", new[] { "invalid_plan" } } };
            return false;
        }

        Part part = body.OwningPart as Part;
        if (part == null) throw new InvalidOperationException("edge blend body has no owning part");
        UFSession uf = UFSession.GetUFSession();
        Face[] faces = body.GetFaces();
        Edge[] edges = body.GetEdges();
        if (faces == null || edges == null)
            throw new InvalidOperationException("edge blend body topology is unavailable");
        List<object> errors = new List<object>();
        if (!body.IsSolidBody) errors.Add("not_solid");
        if (!SameBox(Box.ExactAxisAlignedBoundingBox(body), box)) errors.Add("bounding_box");
        if (edges.Length != 12 + 3 * selectedEdges.Count) errors.Add("edge_count");
        MatchEdges(uf, edges, expectedEdges, radius, errors);
        int planes, cylinders;
        MatchFaces(uf, part, faces, expectedFaces, box, radius, errors, out planes, out cylinders);
        if (planes != 6 || cylinders != selectedEdges.Count || faces.Length != expectedFaces.Count)
            errors.Add("face_count");

        // Check the reverse relation too: each body edge must report exactly its two matched faces.
        foreach (ExpectedEdge edge in expectedEdges)
        {
            if (edge.Actual == null) continue;
            Face[] adjacent = edge.Actual.GetFaces();
            string first = edge.First.Tag, second = edge.Second.Tag;
            if (adjacent.Length != 2 || first == null || second == null ||
                !((adjacent[0].Tag.ToString() == first && adjacent[1].Tag.ToString() == second) ||
                  (adjacent[1].Tag.ToString() == first && adjacent[0].Tag.ToString() == second)))
                errors.Add("edge_adjacency:" + edge.Actual.Tag);
            else if (edge.Second.Input != null)
                edge.Second.PlanarAdjacencies++;
        }

        int planarSides = 0;
        List<object> observed = new List<object>();
        foreach (ExpectedFace face in expectedFaces)
        {
            if (face.Input == null)
            {
                if (face.Tag != null) planarSides++;
                continue;
            }
            bool matched = face.Observation != null && face.PlanarAdjacencies == 4;
            if (matched) face.Observation.Add("planar_adjacencies", face.PlanarAdjacencies);
            observed.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "input_edge_id", face.Input.Id }, { "input_edge_tag", face.Input.Tag },
                { "matched_faces", matched ? 1 : 0 }, { "face", matched ? face.Observation : null }
            });
        }
        string status = errors.Count == 0 ? "VERIFIED" : "MISMATCH";
        Dictionary<string, object> graph = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", status }, { "expected_edge_count", expectedEdges.Count }, { "actual_edge_count", edges.Length },
            { "planar_sides", planarSides }, { "errors", errors }
        };
        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", status }, { "cylindrical_face_count", cylinders }, { "planar_face_count", planes },
            { "edges", observed }, { "complete_boundary_graph", graph }
        };
        return errors.Count == 0;
    }
}
