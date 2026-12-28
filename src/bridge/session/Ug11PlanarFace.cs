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
        string allCanonical = null;
        string allSurfaceType = null;
        bool isAllSelector = M2OpenModelAdapter.TryParseM4AllFacesSelector(selectorText, out allCanonical, out allSurfaceType);
        bool allPlanar = isAllSelector && String.Equals(allCanonical, "all_planar", StringComparison.Ordinal);
        M4FaceSelector selector = null;
        if (!isAllSelector && !TryParseM4FaceSelector(selectorText, out selector))
            return M4UnsupportedSelectorResult(selectorText, revisionId);

        List<Body> targets = new List<Body>();
        bool filterBody = !String.IsNullOrWhiteSpace(bodyId);
        foreach (Body body in part.Bodies.ToArray())
        {
            if (body == null) continue;
            if (filterBody)
            {
                if (String.Equals(body.JournalIdentifier, bodyId, StringComparison.Ordinal))
                    targets.Add(body);
            }
            else if (body.IsSolidBody || body.IsSheetBody)
            {
                targets.Add(body);
            }
        }
        if (filterBody)
        {
            if (targets.Count == 0) throw new M2ModelException("M4_SUPPORT_BODY_NOT_FOUND", "body_id does not identify a Body in the current Work Part");
            if (targets.Count != 1) throw new M2ModelException("M4_SUPPORT_BODY_AMBIGUOUS", "body_id does not identify one Body");
        }

        if (isAllSelector && !allPlanar)
        {
            UFSession uf = UFSession.GetUFSession();
            bool isAllFaces = String.Equals(allCanonical, "all_faces", StringComparison.Ordinal);
            int wantedUfType = String.Equals(allCanonical, "all_cylindrical", StringComparison.Ordinal)
                ? UFConstants.UF_MODL_CYLINDRICAL_FACE
                : (String.Equals(allCanonical, "all_conical", StringComparison.Ordinal)
                    ? UFConstants.UF_MODL_CONICAL_FACE
                    : -1);
            List<Dictionary<string, object>> records = new List<Dictionary<string, object>>();
            foreach (Body body in targets)
            {
                Face[] bodyFaces = body.GetFaces();
                if (bodyFaces == null) continue;
                foreach (Face face in bodyFaces)
                {
                    if (face == null || face.Tag == Tag.Null) continue;
                    Dictionary<string, object> record = null;
                    if (isAllFaces)
                    {
                        if (face.SolidFaceType == Face.FaceType.Planar)
                        {
                            try
                            {
                                Ug11PlanarFace plane = Ug11PlanarFace.Read(face);
                                if (plane != null)
                                    record = Ug11FaceRecord(part, new Ug11FaceCandidate { Body = body, Face = face, Plane = plane, Coordinate = plane.Offset });
                            }
                            catch
                            {
                                record = null;
                            }
                        }
                        if (record == null)
                        {
                            try { record = M2OpenModelAdapter.BuildM4GeneralFaceRecord(body, face, uf); }
                            catch { record = null; }
                        }
                    }
                    else
                    {
                        int faceType = -1;
                        try
                        {
                            int sense;
                            double radius, radiusData;
                            double[] point = new double[3], dir = new double[3], box = new double[6];
                            uf.Modl.AskFaceData(face.Tag, out faceType, point, dir, box, out radius, out radiusData, out sense);
                        }
                        catch
                        {
                            continue;
                        }
                        if (faceType != wantedUfType) continue;
                        try { record = M2OpenModelAdapter.BuildM4GeneralFaceRecord(body, face, uf); }
                        catch { record = null; }
                    }
                    if (record != null)
                    {
                        if (!record.ContainsKey("body_type"))
                            record["body_type"] = body.IsSolidBody ? "solid" : "sheet";
                        records.Add(record);
                    }
                }
            }
            M2OpenModelAdapter.SortM4GeneralFaceRecords(records);
            List<object> generalCandidates = new List<object>(records.Count);
            for (int i = 0; i < records.Count; i++)
            {
                Dictionary<string, object> record = records[i];
                record["candidate_id"] = "candidate-" + (i + 1).ToString("D3", CultureInfo.InvariantCulture);
                generalCandidates.Add(record);
            }
            return new Dictionary<string, object>(StringComparer.Ordinal) {
                { "selection_status", generalCandidates.Count == 0 ? "none" : "all" },
                { "selector_normalized", new Dictionary<string, object> { { "canonical", allCanonical }, { "surface_type", allSurfaceType } } },
                { "candidate_count", generalCandidates.Count }, { "candidates", generalCandidates },
                { "clarification_required", false }, { "revision_id", revisionId },
                { "supported_selector_examples", M4SupportedSelectorExamples() }
            };
        }

        List<Ug11FaceCandidate> faces = new List<Ug11FaceCandidate>();
        double extreme = selector != null && selector.Sign < 0 ? Double.PositiveInfinity : Double.NegativeInfinity;
        foreach (Body body in targets)
        {
            Face[] bodyFaces = body.GetFaces();
            if (bodyFaces == null) continue;
            foreach (Face face in bodyFaces)
            {
                if (face == null || face.Tag == Tag.Null) continue;
                Ug11PlanarFace plane = Ug11PlanarFace.Read(face);
                if (plane == null || (!allPlanar && selector.Sign * plane.Normal[selector.Axis] < M4FaceNormalDotTolerance))
                    continue;
                double coordinate = allPlanar ? plane.Offset : plane.Point[selector.Axis];
                if (selector != null && selector.PositionRule == "at" &&
                    Math.Abs(coordinate - selector.CoordinateMm.Value) > 1e-5) continue;
                if (!allPlanar) extreme = selector.Sign > 0 ? Math.Max(extreme, coordinate) : Math.Min(extreme, coordinate);
                faces.Add(new Ug11FaceCandidate { Body = body, Face = face, Plane = plane, Coordinate = coordinate });
            }
        }
        if (!allPlanar && selector.PositionRule == "outermost")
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
            { "selection_status", faces.Count == 0 ? "none" : (allPlanar ? "all" : (faces.Count == 1 ? "unique" : "ambiguous")) },
            { "selector_normalized", allPlanar ? new Dictionary<string, object> { { "canonical", allCanonical }, { "surface_type", allSurfaceType } } : M4SelectorRecord(selector) },
            { "candidate_count", faces.Count }, { "candidates", candidates },
            { "clarification_required", !allPlanar && faces.Count != 1 }, { "revision_id", revisionId },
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

        string faceJournalId = face.Face.JournalIdentifier;
        string faceId = !String.IsNullOrEmpty(faceJournalId) ? faceJournalId : "face-tag-" + face.Face.Tag.ToString();
        string bodyType = face.Body.IsSolidBody ? "solid" : "sheet";
        Ug11PlanarBoundary boundary = new Ug11PlanarBoundary(face.Face, plane.Point, x, y, M4BoundaryChordToleranceMm);
        return new Dictionary<string, object> {
            { "surface_type", "planar" }, { "body_id", face.Body.JournalIdentifier }, { "body_tag", face.Body.Tag.ToString() },
            { "body_type", bodyType }, { "face_id", faceId },
            { "face_journal_id", faceJournalId }, { "face_tag", face.Face.Tag.ToString() },
            { "normal_world", normal }, { "origin_mm", origin }, { "plane_origin_mm", origin }, { "plane_offset_mm", plane.Offset },
            { "centroid_mm", boundary.Centroid }, { "area_mm2", area }, { "bbox_mm", plane.Bounds },
            { "loop_count", boundary.LoopCount }, { "boundary_types", boundary.Types },
            { "boundary_supported", boundary.Centroid != null }, { "boundary_reason", boundary.Reason },
            { "boundary_chord_tolerance_mm", M4BoundaryChordToleranceMm },
            { "frame", new Dictionary<string, object> { { "origin_mm", origin }, { "x_axis_world", x },
                { "y_axis_world", y }, { "normal_world", normal } } }
        };
    }
}
