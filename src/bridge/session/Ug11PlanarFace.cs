using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.UF;
using NxSketchMcp.M2;

internal sealed class Ug11PlanarFace
{
    internal readonly double[] Point = new double[3];
    internal readonly double[] Normal = new double[3];
    internal readonly double[] Bounds = new double[6];
    internal double Offset;

    internal static Ug11PlanarFace Read(Face face)
    {
        if (face.SolidFaceType != Face.FaceType.Planar) return null;
        Ug11PlanarFace plane = new Ug11PlanarFace();
        int type, sense;
        double radius, radiusData;
        UFSession.GetUFSession().Modl.AskFaceData(face.Tag, out type, plane.Point, plane.Normal,
            plane.Bounds, out radius, out radiusData, out sense);
        if (type != UFConstants.UF_MODL_PLANAR_FACE)
            throw new M2ModelException("MODEL_READ_FAILED", "NX and UF disagree on the planar face type");
        RequireFinite(plane.Point);
        RequireFinite(plane.Bounds);
        Normalize(plane.Normal);
        // For a planar face UF returns the face normal. The sense describes
        // its relationship to the U/V surface derivatives.
        plane.Offset = Dot(plane.Point, plane.Normal);
        return plane;
    }

    internal static double Dot(double[] a, double[] b)
    { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }

    internal static void Normalize(double[] direction)
    {
        RequireFinite(direction);
        double length = Math.Sqrt(Dot(direction, direction));
        if (length <= 1e-12 || Double.IsInfinity(length))
            throw new M2ModelException("MODEL_READ_FAILED", "planar face direction is degenerate");
        for (int i = 0; i < 3; i++) direction[i] /= length;
    }

    private static void RequireFinite(double[] numbers)
    {
        foreach (double number in numbers)
            if (Double.IsNaN(number) || Double.IsInfinity(number))
                throw new M2ModelException("MODEL_READ_FAILED", "planar face geometry is not finite");
    }
}

public sealed partial class M2OpenModelAdapter
{
    private sealed class Ug11FaceCandidate
    {
        internal Body Body;
        internal Face Face;
        internal Ug11PlanarFace Plane;
        internal double Coordinate;
    }

    private static Dictionary<string, object> QueryUg11PlanarFaces(Part part, string revisionId, string selectorText, string bodyId)
    {
        bool all = String.Equals(selectorText.Trim(), "all_planar", StringComparison.OrdinalIgnoreCase);
        M4FaceSelector selector = null;
        if (!all && !TryParseM4FaceSelector(selectorText, out selector))
            return M4UnsupportedSelectorResult(selectorText, revisionId);

        List<Body> targets = new List<Body>();
        bool filterBody = !String.IsNullOrWhiteSpace(bodyId);
        foreach (Body body in part.Bodies.ToArray())
            if (filterBody ? String.Equals(body.JournalIdentifier, bodyId, StringComparison.Ordinal) : body.IsSolidBody)
                targets.Add(body);
        if (filterBody)
        {
            if (targets.Count == 0) throw new M2ModelException("M4_SUPPORT_BODY_NOT_FOUND", "body_id does not identify a Body in the current Work Part");
            if (targets.Count != 1) throw new M2ModelException("M4_SUPPORT_BODY_AMBIGUOUS", "body_id does not identify one Body");
            if (!targets[0].IsSolidBody) throw new M2ModelException("UNSUPPORTED_BODY", "body_id must identify a solid Body");
        }

        List<Ug11FaceCandidate> faces = new List<Ug11FaceCandidate>();
        double extreme = selector != null && selector.Sign < 0 ? Double.PositiveInfinity : Double.NegativeInfinity;
        foreach (Body body in targets)
        {
            foreach (Face face in body.GetFaces())
            {
                Ug11PlanarFace plane = Ug11PlanarFace.Read(face);
                if (plane == null || (!all && selector.Sign * plane.Normal[selector.Axis] < M4FaceNormalDotTolerance))
                    continue;
                double coordinate = all ? plane.Offset : plane.Point[selector.Axis];
                if (selector != null && selector.PositionRule == "at" &&
                    Math.Abs(coordinate - selector.CoordinateMm.Value) > 1e-5) continue;
                if (!all) extreme = selector.Sign > 0 ? Math.Max(extreme, coordinate) : Math.Min(extreme, coordinate);
                faces.Add(new Ug11FaceCandidate { Body = body, Face = face, Plane = plane, Coordinate = coordinate });
            }
        }
        if (!all && selector.PositionRule == "outermost")
            faces.RemoveAll(delegate(Ug11FaceCandidate face) { return Math.Abs(face.Coordinate - extreme) > 1e-6; });
        faces.Sort(delegate(Ug11FaceCandidate a, Ug11FaceCandidate b)
        {
            int order = String.CompareOrdinal(a.Body.JournalIdentifier, b.Body.JournalIdentifier);
            if (order == 0) order = a.Coordinate.CompareTo(b.Coordinate);
            if (order == 0) order = String.CompareOrdinal(a.Face.JournalIdentifier, b.Face.JournalIdentifier);
            return order != 0 ? order : String.CompareOrdinal(a.Face.Tag.ToString(), b.Face.Tag.ToString());
        });
        List<object> candidates = new List<object>();
        foreach (Ug11FaceCandidate face in faces)
        {
            Dictionary<string, object> record = Ug11FaceRecord(part, face);
            record["candidate_id"] = "candidate-" + (candidates.Count + 1).ToString("D3", CultureInfo.InvariantCulture);
            candidates.Add(record);
        }
        return new Dictionary<string, object>(StringComparer.Ordinal) {
            { "selection_status", faces.Count == 0 ? "none" : (all ? "all" : (faces.Count == 1 ? "unique" : "ambiguous")) },
            { "selector_normalized", all ? new Dictionary<string, object> { { "canonical", "all_planar" }, { "surface_type", "planar" } } : M4SelectorRecord(selector) },
            { "candidate_count", faces.Count }, { "candidates", candidates },
            { "clarification_required", !all && faces.Count != 1 }, { "revision_id", revisionId },
            { "supported_selector_examples", M4SupportedSelectorExamples() }
        };
    }

    private static Dictionary<string, object> Ug11FaceRecord(Part part, Ug11FaceCandidate face)
    {
        Ug11PlanarFace plane = face.Plane;
        double[] normal = plane.Normal;
        double[] origin = { normal[0] * plane.Offset, normal[1] * plane.Offset, normal[2] * plane.Offset };
        int referenceAxis = Math.Abs(normal[0]) < 0.999 ? 0 : 1;
        double[] x = { -normal[referenceAxis] * normal[0], -normal[referenceAxis] * normal[1], -normal[referenceAxis] * normal[2] };
        x[referenceAxis] += 1.0;
        Ug11PlanarFace.Normalize(x);
        double[] y = { normal[1] * x[2] - normal[2] * x[1], normal[2] * x[0] - normal[0] * x[2], normal[0] * x[1] - normal[1] * x[0] };
        Ug11PlanarFace.Normalize(y);
        double area;
        using (MeasureFaces measure = part.MeasureManager.NewFaceProperties(part.UnitCollection.FindObject("SquareMilliMeter"),
            part.UnitCollection.FindObject("MilliMeter"), 0.999, new IParameterizedSurface[] { face.Face }))
            area = measure.Area;
        if (Double.IsNaN(area) || Double.IsInfinity(area) || area <= 0)
            throw new M2ModelException("MODEL_READ_FAILED", "planar face area is invalid");

        Ug11PlanarBoundary boundary = new Ug11PlanarBoundary(face.Face, plane.Point, x, y, M4BoundaryChordToleranceMm);
        return new Dictionary<string, object> {
            { "surface_type", "planar" }, { "body_id", face.Body.JournalIdentifier }, { "body_tag", face.Body.Tag.ToString() },
            { "face_journal_id", face.Face.JournalIdentifier }, { "face_tag", face.Face.Tag.ToString() },
            { "normal_world", normal }, { "plane_origin_mm", origin }, { "plane_offset_mm", plane.Offset },
            { "centroid_mm", boundary.Centroid }, { "area_mm2", area }, { "bbox_mm", plane.Bounds },
            { "loop_count", boundary.LoopCount }, { "boundary_types", boundary.Types },
            { "boundary_supported", boundary.Centroid != null }, { "boundary_reason", boundary.Reason },
            { "boundary_chord_tolerance_mm", M4BoundaryChordToleranceMm },
            { "frame", new Dictionary<string, object> { { "origin_mm", origin }, { "x_axis_world", x },
                { "y_axis_world", y }, { "normal_world", normal } } }
        };
    }
}
