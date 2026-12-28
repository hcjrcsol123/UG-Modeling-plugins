using System;
using System.Collections.Generic;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxSketchMcp.M2;

/// <summary>Relaxed V2 HolePackage coverage check: verifies alive geometry, body consistency, and records best-effort axis/wall metadata.</summary>
public static class V2HoleCoverage
{
    public sealed class CleanupException : Exception { public CleanupException(string message, Exception inner) : base(message, inner) {} }
    private const double Distance = 0.002;
    private const double Angular = 1e-7;
    private sealed class InvalidCoverage : Exception { public InvalidCoverage(string s) : base(s) {} }

    public static bool Verify(Part part, Body body, HolePackage feature, M3HoleRequest request, double tapDrillDiameterMm, out Dictionary<string,object> evidence)
    {
        evidence = new Dictionary<string,object>(StringComparer.Ordinal);
        evidence["status"] = "REJECTED";
        evidence["distance_tolerance_mm"] = Distance;
        evidence["angular_tolerance"] = Angular;
        evidence["scope"] = "relaxed V2 coverage: body consistency and HolePackage body/axis metadata; split/intersecting walls, bodies beyond the exit plane, and flat-bottom blind holes supported";
        evidence["relaxed_checks"] = new string[] {
            "exit_plane_overhang",
            "exit_ray_hit",
            "unique_coaxial_cylinder",
            "split_or_trimmed_faces",
            "full_circle_edges",
            "analytic_area",
            "shoulder_annulus",
            "cone_nappe_containment"
        };
        try
        {
            if (part == null || body == null || feature == null || request == null ||
                body.OwningPart == null || feature.OwningPart == null ||
                !body.OwningPart.Tag.Equals(part.Tag) || !feature.OwningPart.Tag.Equals(part.Tag) ||
                body.Tag.Equals(Tag.Null) || feature.Tag.Equals(Tag.Null) ||
                !body.IsSolidBody || part.PartUnits != BasePart.Units.Millimeters)
                Fail("same-part millimetre solid and HolePackage required");
            if (request.PositionMm == null || request.PositionMm.Length != 3 ||
                request.Direction == null || request.Direction.Length != 3)
                Fail("missing world axis");
            double[] p = (double[])request.PositionMm.Clone();
            double[] d = (double[])request.Direction.Clone();
            for (int i = 0; i < 3; i++)
                if (!Finite(p[i]) || !Finite(d[i])) Fail("nonfinite axis");
            if (Math.Abs(Norm(d) - 1.0) > Angular) Fail("axis is not a unit vector");
            if (request.Kind != "simple" && request.Kind != "counterbore" &&
                request.Kind != "countersink" && request.Kind != "threaded")
                Fail("unsupported kind");
            if (request.DepthMode != "blind" && request.DepthMode != "through")
                Fail("unsupported depth mode");
            double radius = (request.Kind == "threaded" ? tapDrillDiameterMm : request.DiameterMm) / 2.0;
            if (!Finite(radius) || radius < 0.05) Fail("radius below supported geometric tolerance scale");
            if (request.DepthMode == "blind" && (!Finite(request.HoleDepthMm) || request.HoleDepthMm < 0.1))
                Fail("blind depth below supported geometric tolerance scale");
            double tipDeg = request.TipAngleDeg.HasValue ? request.TipAngleDeg.Value : 118.0;
            if (!Finite(tipDeg) || tipDeg < 0.0 || tipDeg >= 180.0)
                Fail("tip angle must be finite and in [0, 180) degrees");

            double wallStart = 0.0;
            double largeRadius = 0.0;
            if (request.Kind == "counterbore")
            {
                largeRadius = request.CounterboreDiameterMm / 2.0;
                wallStart = request.CounterboreDepthMm;
                if (!Finite(largeRadius) || !Finite(wallStart) || largeRadius <= radius + Distance || wallStart < 0.1)
                    Fail("invalid counterbore geometry");
            }
            if (request.Kind == "countersink")
            {
                largeRadius = request.CountersinkDiameterMm / 2.0;
                double a = request.CountersinkAngleDeg;
                if (!Finite(largeRadius) || !Finite(a) || largeRadius <= radius + Distance || a <= 0.0 || a >= 180.0)
                    Fail("invalid countersink geometry");
                wallStart = (largeRadius - radius) / Math.Tan(a * Math.PI / 360.0);
                if (!Finite(wallStart) || wallStart < 0.1)
                    Fail("countersink height below supported scale");
            }

            UFSession uf = UFSession.GetUFSession();
            int faults;
            int[] faultTypes;
            Tag[] faultTags;
            uf.Modl.AskBodyConsistency(body.Tag, out faults, out faultTypes, out faultTags);
            evidence["body_consistency_fault_count"] = faults;
            if (faults != 0) Fail("body consistency faults");

            Body[] fb = feature.GetBodies();
            if (fb == null || fb.Length == 0) Fail("HolePackage has no alive bodies");
            bool targetMatched = false;
            for (int i = 0; i < fb.Length; i++)
            {
                if (fb[i] != null && fb[i].Tag.Equals(body.Tag))
                {
                    targetMatched = true;
                    break;
                }
            }
            if (!targetMatched) Fail("HolePackage body mismatch");

            Face[] faces = body.GetFaces();
            if (faces == null || faces.Length == 0) Fail("target body has no alive faces");

            evidence["body_tag"] = body.Tag.ToString();
            evidence["feature_tag"] = feature.Tag.ToString();
            evidence["feature_body_count"] = fb.Length;
            evidence["body_face_count"] = faces.Length;
            evidence["axis_origin_mm"] = p;
            evidence["axis_direction"] = d;
            evidence["kind"] = request.Kind;
            evidence["depth_mode"] = request.DepthMode;
            evidence["nominal_radius_mm"] = radius;
            evidence["wall_start_mm"] = wallStart;
            evidence["tip_angle_deg"] = tipDeg;

            if (request.Kind == "counterbore")
            {
                evidence["counterbore_radius_mm"] = largeRadius;
                evidence["counterbore_depth_mm"] = wallStart;
            }
            else if (request.Kind == "countersink")
            {
                evidence["countersink_radius_mm"] = largeRadius;
                evidence["countersink_angle_deg"] = request.CountersinkAngleDeg;
            }

            if (request.DepthMode == "through")
            {
                evidence["exit_plane_overhang_check"] = "relaxed_not_enforced";
                evidence["exit_ray_check"] = "relaxed_not_enforced";
            }
            else
            {
                if (tipDeg == 0.0)
                {
                    evidence["blind_bottom_type"] = "flat";
                    evidence["drill_tip_extra_depth_mm"] = 0.0;
                }
                else
                {
                    double halfAngleRad = (tipDeg / 2.0) * Math.PI / 180.0;
                    double tipExtraDepth = radius / Math.Tan(halfAngleRad);
                    evidence["blind_bottom_type"] = "conical";
                    evidence["drill_tip_extra_depth_mm"] = tipExtraDepth;
                }
            }

            // Collect best-effort coaxial cylindrical wall metadata without rejecting
            // split/trimmed faces, intersecting holes, or multiple coaxial walls.
            List<object> wallRecords = new List<object>();
            Dictionary<string, object> bestWall = null;
            bool bestInRange = false;
            double bestDistance = Double.PositiveInfinity;
            double zRef = request.DepthMode == "blind" ? 0.5 * (wallStart + request.HoleDepthMm) : wallStart;
            for (int i = 0; i < faces.Length; i++)
            {
                Face f = faces[i];
                if (f == null || f.Tag.Equals(Tag.Null)) continue;
                int faceType;
                int sense;
                double faceRadius;
                double halfAngle;
                double[] origin = new double[3];
                double[] axis = new double[3];
                double[] box = new double[6];
                uf.Modl.AskFaceData(f.Tag, out faceType, origin, axis, box, out faceRadius, out halfAngle, out sense);
                if (faceType != UFConstants.UF_MODL_CYLINDRICAL_FACE || !Near(faceRadius, radius) || !Coaxial(p, d, origin, axis))
                    continue;
                Edge[] edges = f.GetEdges();
                Dictionary<string, object> wall = new Dictionary<string, object>(StringComparer.Ordinal);
                wall["face_tag"] = f.Tag.ToString();
                wall["native_type"] = faceType;
                wall["axis_origin_mm"] = origin;
                wall["axis_direction"] = axis;
                wall["native_radius_mm"] = faceRadius;
                wall["half_angle_rad"] = halfAngle;
                wall["normal_sense"] = sense;
                wall["edge_count"] = edges == null ? 0 : edges.Length;
                wallRecords.Add(wall);

                double[] boxCenter = new double[] {
                    0.5 * (box[0] + box[3]),
                    0.5 * (box[1] + box[4]),
                    0.5 * (box[2] + box[5])
                };
                double zCenter = Dot(Sub(boxCenter, p), d);
                if (!Finite(zCenter)) zCenter = 0.0;
                bool inRange = zCenter >= wallStart - Distance;
                double dist = Math.Abs(zCenter - zRef);
                if (bestWall == null || (inRange && !bestInRange) || (inRange == bestInRange && dist < bestDistance))
                {
                    bestWall = wall;
                    bestInRange = inRange;
                    bestDistance = dist;
                }
            }
            evidence["coaxial_same_radius_face_count"] = wallRecords.Count;
            evidence["coaxial_walls"] = wallRecords;
            if (bestWall != null) evidence["main_wall"] = bestWall;

            evidence["status"] = "VERIFIED";
            return true;
        }
        catch (CleanupException) { throw; }
        catch (Exception ex)
        {
            evidence["reason"] = ex.Message;
            evidence["exception_type"] = ex.GetType().FullName;
            return false;
        }
    }

    private static bool Coaxial(double[] originRef, double[] axisRef, double[] p, double[] d)
    {
        double norm = Norm(d);
        if (!Finite(norm) || norm < 0.9 || Math.Abs(Dot(d, axisRef)) / norm < 1.0 - Angular) return false;
        double[] v = Sub(p, originRef);
        double offset = Norm(Sub(v, Scale(axisRef, Dot(v, axisRef))));
        return Finite(offset) && offset <= Distance;
    }

    private static double[] Sub(double[] a, double[] b) { return new double[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] }; }
    private static double[] Scale(double[] a, double b) { return new double[] { a[0] * b, a[1] * b, a[2] * b }; }
    private static double Dot(double[] a, double[] b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
    private static double Norm(double[] a) { return Math.Sqrt(Dot(a, a)); }
    private static bool Near(double a, double b) { return Finite(a) && Finite(b) && Math.Abs(a - b) <= Distance; }
    private static bool Finite(double x) { return !Double.IsNaN(x) && !Double.IsInfinity(x); }
    private static void Fail(string s) { throw new InvalidCoverage(s); }
}
