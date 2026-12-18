using System;
using NxSketchMcp.M2;

// Narrow immutable input validation for the future UG11 native adapter. This is
// not connected to M2Entry until native plan, execution and verification exist.
internal static class Ug11PlanInputs
{
    internal sealed class Rectangle
    {
        internal readonly string Revision, GeometryId;
        internal readonly double OriginX, OriginY, OriginZ, X, Y, Width, Height;
        internal Rectangle(string revision, string geometryId, double[] origin, double[] corner, double width, double height)
        {
            Revision = revision; GeometryId = geometryId;
            OriginX = origin[0]; OriginY = origin[1]; OriginZ = origin[2];
            X = corner[0]; Y = corner[1]; Width = width; Height = height;
        }
    }

    internal sealed class Extrusion
    {
        internal readonly string Revision, SketchId;
        internal readonly double Start, End;
        internal Extrusion(string revision, string sketchId, double start, double end)
        { Revision = revision; SketchId = sketchId; Start = start; End = end; }
    }

    internal static Rectangle ValidateRectangle(M3SketchRequest request)
    {
        if (request == null || String.IsNullOrWhiteSpace(request.RevisionId)) Reject("revision_id is required");
        if (request.Plane != "XY" || request.OriginMm == null || request.OriginMm.Length != 3 ||
            request.Normal != null || request.XAxis != null || request.SupportFaceSelector != null ||
            request.SupportFaceId != null || request.SupportFaceTag != null || request.SupportDatumPlaneId != null ||
            request.SupportBodyId != null || request.FaceOriginOffsetMm != null)
            Reject("UG11 initially supports only an explicit XY sketch frame");
        if (!String.IsNullOrEmpty(request.ConstraintMode) && request.ConstraintMode != "legacy_driving")
            Reject("UG11 initially supports only legacy_driving dimensions");
        if (request.Geometries == null || request.Geometries.Count != 1 || request.Geometries[0] == null)
            Reject("UG11 initially supports exactly one rectangle");
        M3SketchGeometryRequest geometry = request.Geometries[0];
        if (geometry.Type != "rectangle" || String.IsNullOrWhiteSpace(geometry.Id) || geometry.CornerMm == null || geometry.CornerMm.Length != 2)
            Reject("one rectangle with an id and two-coordinate corner is required");
        foreach (double value in request.OriginMm) Finite(value);
        foreach (double value in geometry.CornerMm) Finite(value);
        Finite(geometry.WidthMm); Finite(geometry.HeightMm);
        if (geometry.WidthMm <= 0 || geometry.HeightMm <= 0) Reject("rectangle width and height must be positive");
        Finite(request.OriginMm[0] + geometry.CornerMm[0] + geometry.WidthMm);
        Finite(request.OriginMm[1] + geometry.CornerMm[1] + geometry.HeightMm);
        return new Rectangle(request.RevisionId, geometry.Id, request.OriginMm, geometry.CornerMm, geometry.WidthMm, geometry.HeightMm);
    }

    internal static Extrusion ValidateExtrusion(M3ExtrudeRequest request)
    {
        if (request == null || String.IsNullOrWhiteSpace(request.RevisionId) || String.IsNullOrWhiteSpace(request.SketchId))
            Reject("revision_id and sketch_id are required");
        if (request.Mode != "create" || request.Direction != "positive" || request.Extent != "finite" ||
            (!String.IsNullOrEmpty(request.ProfileOutput) && request.ProfileOutput != "solid") || request.TargetBodyId != null)
            Reject("UG11 initially supports only positive finite solid create extrusions");
        Finite(request.StartOffsetMm); Finite(request.EndOffsetMm);
        if (request.EndOffsetMm <= request.StartOffsetMm) Reject("extrusion end must exceed start");
        return new Extrusion(request.RevisionId, request.SketchId, request.StartOffsetMm, request.EndOffsetMm);
    }

    private static void Finite(double value)
    { if (Double.IsNaN(value) || Double.IsInfinity(value)) Reject("coordinates and dimensions must be finite"); }

    private static void Reject(string message) { throw new M2ModelException("UNSUPPORTED_UG11_SCOPE", message); }
}
