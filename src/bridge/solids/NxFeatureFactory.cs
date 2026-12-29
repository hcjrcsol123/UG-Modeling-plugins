using System;
using System.Collections.Generic;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;

// Small NXOpen construction helpers used by the M3 operation adapter.  These
// helpers intentionally use only the creation patterns exercised by the
// P02/P04 probes; transaction marks, updates, and error recovery belong to the
// adapter that calls them.
public enum M3SketchPlane
{
    XY,
    XZ,
    YZ
}

public enum M3ExtrudeExtent
{
    Finite,
    ThroughAll
}

public enum M3ExtrudeDirection
{
    Positive,
    Negative
}

public enum M3BooleanMode
{
    Create,
    Unite,
    Subtract
}

public sealed class M3LineResult
{
    public Line Geometry;
    public SketchDimensionalConstraint[] DrivingDimensions;
    public string[] DrivingDimensionRoles;
}

public sealed class M3RectangleResult
{
    public Line[] Geometry;
    public SketchDimensionalConstraint[] DrivingDimensions;
    public string[] DrivingDimensionRoles;
}

public sealed class M3CircleResult
{
    public Arc Geometry;
    public SketchDimensionalConstraint[] DrivingDimensions;
    public string[] DrivingDimensionRoles;
}

public static class M3NxFeatureFactory
{
    private const double AxisTolerance = 1e-9;
    private const double Pi = Math.PI;

    private sealed class SketchFrame
    {
        internal Point3d Origin;
        internal Vector3d XAxis;
        internal Vector3d YAxis;
        internal Vector3d Normal;
    }

    /// <summary>Creates and activates an origin-based sketch on a principal plane.</summary>
    public static Sketch CreateSketch(Part part, M3SketchPlane plane)
    {
        return CreateSketch(part, plane, new Point3d(0.0, 0.0, 0.0));
    }

    /// <summary>Creates and activates a sketch on a principal plane at a world-space origin.</summary>
    public static Sketch CreateSketch(Part part, M3SketchPlane plane, Point3d origin)
    {
        RequirePart(part);
        RequireFinite(origin.X, "origin X");
        RequireFinite(origin.Y, "origin Y");
        RequireFinite(origin.Z, "origin Z");
        Vector3d u, v, normal;
        GetAxes(plane, out u, out v, out normal);

        return CreateSketch(part, origin, normal, u);
    }

    /// <summary>Creates a native sketch on a world-space plane frame.</summary>
    public static Sketch CreateSketch(Part part, Point3d origin, Vector3d normal, Vector3d xAxis)
    {
        RequirePart(part);
        RequireFinite(origin.X, "origin X");
        RequireFinite(origin.Y, "origin Y");
        RequireFinite(origin.Z, "origin Z");
        NormalizeFrame(ref normal, ref xAxis);
        Plane sketchPlane = part.Planes.CreatePlane(origin, normal, SmartObject.UpdateOption.WithinModeling);
        return CreateSketchOnPlane(part, sketchPlane, origin, normal, xAxis);
    }

    /// <summary>Creates a sketch using an existing associative NX plane reference.</summary>
    public static Sketch CreateSketchOnPlane(Part part, Plane sketchPlane, Point3d origin,
        Vector3d normal, Vector3d xAxis)
    {
        RequirePart(part);
        if (sketchPlane == null) throw new ArgumentNullException("sketchPlane");
        RequireFinite(origin.X, "origin X");
        RequireFinite(origin.Y, "origin Y");
        RequireFinite(origin.Z, "origin Z");
        NormalizeFrame(ref normal, ref xAxis);
        Direction axisReference = part.Directions.CreateDirection(origin, xAxis, SmartObject.UpdateOption.WithinModeling);
        Point sketchOrigin = part.Points.CreatePoint(origin);

        SketchInPlaceBuilder builder = part.Sketches.CreateSketchInPlaceBuilder2(null);
        try
        {
            builder.PlaneReference = sketchPlane;
            builder.AxisReference = axisReference;
            builder.SketchOrigin = sketchOrigin;
            builder.PlaneOption = Sketch.PlaneOption.ExistingPlane;
            builder.OriginOption = OriginMethod.SpecifyPoint;
            Sketch sketch = (Sketch)builder.Commit();
            sketch.Activate(Sketch.ViewReorient.False);
            return sketch;
        }
        finally
        {
            builder.Destroy();
        }
    }

    /// <summary>Creates an associative native DatumPlane feature with a requested display frame.</summary>
    public static Feature CreateDatumPlane(Part part, Point3d origin, Vector3d normal, Vector3d xAxis)
    {
        RequirePart(part);
        RequireFinite(origin.X, "origin X");
        RequireFinite(origin.Y, "origin Y");
        RequireFinite(origin.Z, "origin Z");
        NormalizeFrame(ref normal, ref xAxis);
        Vector3d yAxis = Cross(normal, xAxis);
        Matrix3x3 orientation = new Matrix3x3();
        orientation.Xx = xAxis.X; orientation.Xy = xAxis.Y; orientation.Xz = xAxis.Z;
        orientation.Yx = yAxis.X; orientation.Yy = yAxis.Y; orientation.Yz = yAxis.Z;
        orientation.Zx = normal.X; orientation.Zy = normal.Y; orientation.Zz = normal.Z;
        DatumPlaneBuilder builder = part.Features.CreateDatumPlaneBuilder(null);
        try
        {
            Plane plane = builder.GetPlane();
            if (plane == null) throw new InvalidOperationException("DatumPlaneBuilder returned no defining Plane.");
            plane.SetMethod(PlaneTypes.MethodType.Fixed);
            plane.EditFixedPlane(origin, orientation);
            plane.Evaluate();
            return builder.CommitFeature();
        }
        finally
        {
            builder.Destroy();
        }
    }

    /// <summary>Creates a native associative offset DatumPlane from a planar Face (solid or sheet) or DatumPlane (including DatumCsys internal planes).</summary>
    public static Feature CreateOffsetDatumPlane(Part part, NXObject reference, double signedDistanceMm)
    {
        RequirePart(part);
        RequireFinite(signedDistanceMm, "signed offset distance");
        if (!(reference is Face) && !(reference is DatumPlane))
            throw new ArgumentException("offset DatumPlane reference must be a planar Face or DatumPlane", "reference");

        string stage = "CreateDatumPlaneBuilder";
        DatumPlaneBuilder builder = null;
        try
        {
            builder = part.Features.CreateDatumPlaneBuilder(null);
            stage = "GetPlane";
            Plane plane = builder.GetPlane();
            if (plane == null) throw new InvalidOperationException("DatumPlaneBuilder returned no defining Plane.");
            stage = "SetMethod(Distance)";
            plane.SetMethod(PlaneTypes.MethodType.Distance);
            stage = "SetGeometry";
            plane.SetGeometry(new NXObject[] { reference });
            stage = "SetExpression";
            string expression = signedDistanceMm.ToString("R", CultureInfo.InvariantCulture);
            plane.SetExpression(expression);
            stage = "Evaluate";
            plane.Evaluate();
            stage = "CommitFeature";
            return builder.CommitFeature();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("NX offset DatumPlane failed at " + stage + ": " +
                ex.GetType().Name + ": " + ex.Message, ex);
        }
        finally
        {
            if (builder != null) try { builder.Destroy(); } catch { }
        }
    }

    /// <summary>Creates an associative native angle DatumPlane with a right-hand signed angle about a native Line or linear Edge.</summary>
    public static Feature CreateAngleDatumPlane(Part part, NXObject reference, NXObject axisObject, double rightHandAngleDeg)
    {
        RequirePart(part);
        RequireFinite(rightHandAngleDeg, "angle DatumPlane angle");
        if (rightHandAngleDeg < -180.0 || rightHandAngleDeg > 180.0)
            throw new ArgumentOutOfRangeException("rightHandAngleDeg", "angle DatumPlane angle must be between -180 and 180 degrees");
        if (!(reference is Face) && !(reference is DatumPlane))
            throw new ArgumentException("angle DatumPlane reference must be a planar Face or DatumPlane", "reference");
        RequireLinearGeometry(axisObject, "axisObject");

        string stage = "CreateDatumPlaneBuilder";
        DatumPlaneBuilder builder = null;
        try
        {
            builder = part.Features.CreateDatumPlaneBuilder(null);
            stage = "GetPlane";
            Plane plane = builder.GetPlane();
            if (plane == null) throw new InvalidOperationException("DatumPlaneBuilder returned no defining Plane.");
            stage = "SetMethod(Angle)";
            plane.SetMethod(PlaneTypes.MethodType.Angle);
            stage = "SetGeometry";
            plane.SetGeometry(new NXObject[] { reference, axisObject });
            stage = "SetExpression";
            // NX's native positive angle rotates opposite the public right-hand convention.
            string expression = (-rightHandAngleDeg).ToString("R", CultureInfo.InvariantCulture);
            plane.SetExpression(expression);
            stage = "SetAlternate(One)";
            plane.SetAlternate(PlaneTypes.AlternateType.One);
            stage = "Evaluate";
            plane.Evaluate();
            stage = "CommitFeature";
            return builder.CommitFeature();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("NX angle DatumPlane failed at " + stage + ": " +
                ex.GetType().Name + ": " + ex.Message, ex);
        }
        finally
        {
            if (builder != null) try { builder.Destroy(); } catch { }
        }
    }

    /// <summary>Creates a native associative TwoLines DatumPlane from two distinct native Lines or linear Edges using NX's verified Three alternate.</summary>
    public static Feature CreateTwoLineDatumPlane(Part part, NXObject line1, NXObject line2)
    {
        RequirePart(part);
        RequireLinearGeometry(line1, "line1");
        RequireLinearGeometry(line2, "line2");
        if (line1.Tag.Equals(line2.Tag))
            throw new ArgumentException("two-line DatumPlane requires two distinct native NX Lines or linear Edges");

        string stage = "CreateDatumPlaneBuilder";
        DatumPlaneBuilder builder = null;
        try
        {
            builder = part.Features.CreateDatumPlaneBuilder(null);
            stage = "GetPlane";
            Plane plane = builder.GetPlane();
            if (plane == null) throw new InvalidOperationException("DatumPlaneBuilder returned no defining Plane.");
            stage = "SetMethod(TwoLines)";
            plane.SetMethod(PlaneTypes.MethodType.TwoLines);
            stage = "SetGeometry";
            plane.SetGeometry(new NXObject[] { line1, line2 });
            stage = "SetAlternate(Three)";
            plane.SetAlternate(PlaneTypes.AlternateType.Three);
            stage = "Evaluate";
            plane.Evaluate();
            stage = "CommitFeature";
            return builder.CommitFeature();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("NX two-line DatumPlane failed at " + stage + ": " +
                ex.GetType().Name + ": " + ex.Message, ex);
        }
        finally
        {
            if (builder != null) try { builder.Destroy(); } catch { }
        }
    }

    /// <summary>Creates a sketch whose smart support plane is associatively coincident with one planar face.</summary>
    public static Sketch CreateSketchOnFace(Part part, Face face, Point3d origin,
        Vector3d xAxis, Vector3d normal, out Plane supportPlane)
    {
        RequirePart(part);
        if (face == null) throw new ArgumentNullException("face");
        RequireFinite(origin.X, "origin X");
        RequireFinite(origin.Y, "origin Y");
        RequireFinite(origin.Z, "origin Z");
        double normalLength = Math.Sqrt(normal.X * normal.X + normal.Y * normal.Y + normal.Z * normal.Z);
        if (normalLength <= AxisTolerance) throw new ArgumentException("face normal must be nonzero");
        normal = new Vector3d(normal.X / normalLength, normal.Y / normalLength, normal.Z / normalLength);
        double projection = xAxis.X * normal.X + xAxis.Y * normal.Y + xAxis.Z * normal.Z;
        xAxis = new Vector3d(xAxis.X - projection * normal.X, xAxis.Y - projection * normal.Y, xAxis.Z - projection * normal.Z);
        double xLength = Math.Sqrt(xAxis.X * xAxis.X + xAxis.Y * xAxis.Y + xAxis.Z * xAxis.Z);
        if (xLength <= AxisTolerance) throw new ArgumentException("face reference axis must not be parallel to its normal");
        xAxis = new Vector3d(xAxis.X / xLength, xAxis.Y / xLength, xAxis.Z / xLength);

        NormalizeFrame(ref normal, ref xAxis);
        supportPlane = part.Planes.CreatePlane(PlaneTypes.MethodType.Coincident,
            PlaneTypes.AlternateType.One, origin, normal, null, false, false, new NXObject[] { face });
        return CreateSketchOnPlane(part, supportPlane, origin, normal, xAxis);
    }

    private static void NormalizeFrame(ref Vector3d normal, ref Vector3d xAxis)
    {
        double normalLength = Math.Sqrt(normal.X * normal.X + normal.Y * normal.Y + normal.Z * normal.Z);
        if (normalLength <= AxisTolerance || Double.IsNaN(normalLength) || Double.IsInfinity(normalLength))
            throw new ArgumentException("plane normal must be finite and nonzero");
        normal = new Vector3d(normal.X / normalLength, normal.Y / normalLength, normal.Z / normalLength);
        double projection = xAxis.X * normal.X + xAxis.Y * normal.Y + xAxis.Z * normal.Z;
        xAxis = new Vector3d(xAxis.X - projection * normal.X, xAxis.Y - projection * normal.Y,
            xAxis.Z - projection * normal.Z);
        double xLength = Math.Sqrt(xAxis.X * xAxis.X + xAxis.Y * xAxis.Y + xAxis.Z * xAxis.Z);
        if (xLength <= AxisTolerance || Double.IsNaN(xLength) || Double.IsInfinity(xLength))
            throw new ArgumentException("plane x direction must be finite and not parallel to its normal");
        xAxis = new Vector3d(xAxis.X / xLength, xAxis.Y / xLength, xAxis.Z / xLength);
    }

    private static Vector3d Cross(Vector3d left, Vector3d right)
    {
        return new Vector3d(left.Y * right.Z - left.Z * right.Y,
            left.Z * right.X - left.X * right.Z,
            left.X * right.Y - left.Y * right.X);
    }


    /// <summary>
    /// Creates a line in sketch-local coordinates. Axis-aligned lines use one
    /// driving span dimension; diagonal lines use two driving projected spans.
    /// Pass null/empty <paramref name="expressionPrefix"/> to preserve native NX
    /// anonymous constant expressions (p#=&lt;num&gt;) without Expressions.Rename.
    /// </summary>
    public static M3LineResult CreateLine(Part part, Sketch sketch,
        double x1, double y1, double x2, double y2, string expressionPrefix)
    {
        RequireSketch(part, sketch);
        RequireFinite(x1, "x1"); RequireFinite(y1, "y1");
        RequireFinite(x2, "x2"); RequireFinite(y2, "y2");
        SketchFrame frame = GetSketchFrame(sketch);
        double dx = x2 - x1;
        double dy = y2 - y1;
        bool horizontal = Math.Abs(dy) <= AxisTolerance && Math.Abs(dx) > AxisTolerance;
        bool vertical = Math.Abs(dx) <= AxisTolerance && Math.Abs(dy) > AxisTolerance;
        if (Math.Abs(dx) <= AxisTolerance && Math.Abs(dy) <= AxisTolerance)
            throw new ArgumentException("A line must have nonzero length.");

        if ((horizontal && dx < 0.0) || (vertical && dy < 0.0))
        {
            double swapX = x1; x1 = x2; x2 = swapX;
            double swapY = y1; y1 = y2; y2 = swapY;
        }

        Line line = part.Curves.CreateLine(ToModelPoint(frame, x1, y1), ToModelPoint(frame, x2, y2));
        sketch.AddGeometry(line, Sketch.InferConstraintsOption.InferNoConstraints);
        if (horizontal)
            sketch.CreateHorizontalConstraint(Constraint(line, Sketch.ConstraintPointType.None));
        else if (vertical)
            sketch.CreateVerticalConstraint(Constraint(line, Sketch.ConstraintPointType.None));

        List<SketchDimensionalConstraint> dimensions = new List<SketchDimensionalConstraint>();
        List<string> roles = new List<string>();
        if (NearZero(x1) && NearZero(y1))
            sketch.CreateCoincidentConstraint(Constraint(line, Sketch.ConstraintPointType.StartVertex),
                new Sketch.ConstraintGeometry(GetSketchOriginPoint(part, sketch), Sketch.ConstraintPointType.None, 0));
        else
        {
            dimensions.Add(CreateCoordinateDimension(part, sketch, line, Sketch.AssocType.StartPoint,
                true, x1, ToModelPoint(frame, x1, y1 - 1.0), expressionPrefix, "x"));
            roles.Add("x");
            dimensions.Add(CreateCoordinateDimension(part, sketch, line, Sketch.AssocType.StartPoint,
                false, y1, ToModelPoint(frame, x1 - 1.0, y1), expressionPrefix, "y"));
            roles.Add("y");
        }
        if (horizontal || vertical)
        {
            Sketch.ConstraintType dimensionType = horizontal
                ? Sketch.ConstraintType.HorizontalDim
                : Sketch.ConstraintType.VerticalDim;
            SketchDimensionalConstraint length = CreateSpanDimension(part, sketch, line,
                dimensionType, horizontal ? Math.Abs(dx) : Math.Abs(dy),
                ToModelPoint(frame, (x1 + x2) / 2.0,
                    (y1 + y2) / 2.0 + (horizontal ? -1.0 : 0.0)),
                expressionPrefix, "length");
            dimensions.Add(length);
            roles.Add("length");
        }
        else
        {
            double middleX = (x1 + x2) / 2.0;
            double middleY = (y1 + y2) / 2.0;
            dimensions.Add(CreateProjectedSpanDimension(part, sketch, line, true, dx,
                ToModelPoint(frame, middleX, middleY - 1.0), expressionPrefix, "length_x"));
            roles.Add("length_x");
            dimensions.Add(CreateProjectedSpanDimension(part, sketch, line, false, dy,
                ToModelPoint(frame, middleX - 1.0, middleY), expressionPrefix, "length_y"));
            roles.Add("length_y");
        }

        RequireFullyConstrained(sketch);
        return new M3LineResult
        {
            Geometry = line,
            DrivingDimensions = dimensions.ToArray(),
            DrivingDimensionRoles = roles.ToArray()
        };
    }

    /// <summary>
    /// Creates a closed rectangle from its lower-left local coordinate and
    /// positive width/height, with horizontal/vertical, coincident, and two
    /// native driving size dimensions. Pass null/empty <paramref name="expressionPrefix"/>
    /// to preserve native NX anonymous constant expressions (p#=&lt;num&gt;).
    /// </summary>
    public static M3RectangleResult CreateRectangle(Part part, Sketch sketch,
        double x, double y, double width, double height, string expressionPrefix)
    {
        RequireSketch(part, sketch);
        RequireFinite(x, "x"); RequireFinite(y, "y");
        RequirePositiveFinite(width, "width");
        RequirePositiveFinite(height, "height");
        SketchFrame frame = GetSketchFrame(sketch);

        double right = x + width;
        double top = y + height;
        RequireFinite(right, "x+width"); RequireFinite(top, "y+height");
        Line bottom = part.Curves.CreateLine(ToModelPoint(frame, x, y), ToModelPoint(frame, right, y));
        Line rightSide = part.Curves.CreateLine(ToModelPoint(frame, right, y), ToModelPoint(frame, right, top));
        Line topSide = part.Curves.CreateLine(ToModelPoint(frame, right, top), ToModelPoint(frame, x, top));
        Line left = part.Curves.CreateLine(ToModelPoint(frame, x, top), ToModelPoint(frame, x, y));

        sketch.AddGeometry(bottom, Sketch.InferConstraintsOption.InferNoConstraints);
        sketch.AddGeometry(rightSide, Sketch.InferConstraintsOption.InferNoConstraints);
        sketch.AddGeometry(topSide, Sketch.InferConstraintsOption.InferNoConstraints);
        sketch.AddGeometry(left, Sketch.InferConstraintsOption.InferNoConstraints);

        sketch.CreateCoincidentConstraint(Constraint(bottom, Sketch.ConstraintPointType.EndVertex),
            Constraint(rightSide, Sketch.ConstraintPointType.StartVertex));
        sketch.CreateCoincidentConstraint(Constraint(rightSide, Sketch.ConstraintPointType.EndVertex),
            Constraint(topSide, Sketch.ConstraintPointType.StartVertex));
        sketch.CreateCoincidentConstraint(Constraint(topSide, Sketch.ConstraintPointType.EndVertex),
            Constraint(left, Sketch.ConstraintPointType.StartVertex));
        sketch.CreateCoincidentConstraint(Constraint(left, Sketch.ConstraintPointType.EndVertex),
            Constraint(bottom, Sketch.ConstraintPointType.StartVertex));
        sketch.CreateHorizontalConstraint(Constraint(bottom, Sketch.ConstraintPointType.None));
        sketch.CreateHorizontalConstraint(Constraint(topSide, Sketch.ConstraintPointType.None));
        sketch.CreateVerticalConstraint(Constraint(rightSide, Sketch.ConstraintPointType.None));
        sketch.CreateVerticalConstraint(Constraint(left, Sketch.ConstraintPointType.None));

        List<SketchDimensionalConstraint> dimensions = new List<SketchDimensionalConstraint>();
        List<string> roles = new List<string>();
        if (NearZero(x) && NearZero(y))
            sketch.CreateCoincidentConstraint(Constraint(bottom, Sketch.ConstraintPointType.StartVertex),
                new Sketch.ConstraintGeometry(GetSketchOriginPoint(part, sketch), Sketch.ConstraintPointType.None, 0));
        else
        {
            dimensions.Add(CreateCoordinateDimension(part, sketch, bottom, Sketch.AssocType.StartPoint,
                true, x, ToModelPoint(frame, x + Math.Max(width * 0.2, 1.0), y - 1.0), expressionPrefix, "x"));
            roles.Add("x");
            dimensions.Add(CreateCoordinateDimension(part, sketch, bottom, Sketch.AssocType.StartPoint,
                false, y, ToModelPoint(frame, x - 1.0, y + Math.Max(height * 0.2, 1.0)), expressionPrefix, "y"));
            roles.Add("y");
        }
        SketchDimensionalConstraint length = CreateSpanDimension(part, sketch, bottom,
            Sketch.ConstraintType.HorizontalDim, width,
            ToModelPoint(frame, x + width / 2.0, y - Math.Max(height * 0.2, 1.0)),
            expressionPrefix, "width");
        SketchDimensionalConstraint heightDimension = CreateSpanDimension(part, sketch, left,
            Sketch.ConstraintType.VerticalDim, height,
            ToModelPoint(frame, x - Math.Max(width * 0.2, 1.0), y + height / 2.0),
            expressionPrefix, "height");
        dimensions.Add(length);
        roles.Add("width");
        dimensions.Add(heightDimension);
        roles.Add("height");

        RequireFullyConstrained(sketch);
        return new M3RectangleResult
        {
            Geometry = new Line[] { bottom, rightSide, topSide, left },
            DrivingDimensions = dimensions.ToArray(),
            DrivingDimensionRoles = roles.ToArray()
        };
    }

    /// <summary>
    /// Creates a full circle (0 through 2π) with a native driving diameter dimension.
    /// Pass null/empty <paramref name="expressionPrefix"/> to preserve native NX
    /// anonymous constant expressions (p#=&lt;num&gt;).
    /// </summary>
    public static M3CircleResult CreateCircle(Part part, Sketch sketch,
        double centerX, double centerY, double diameter, string expressionPrefix)
    {
        RequireSketch(part, sketch);
        RequireFinite(centerX, "centerX"); RequireFinite(centerY, "centerY");
        RequirePositiveFinite(diameter, "diameter");
        SketchFrame frame = GetSketchFrame(sketch);

        Point3d center = ToModelPoint(frame, centerX, centerY);
        Arc circle = part.Curves.CreateArc(center, frame.XAxis, frame.YAxis, diameter / 2.0, 0.0, 2.0 * Pi);
        sketch.AddGeometry(circle, Sketch.InferConstraintsOption.InferNoConstraints);
        List<SketchDimensionalConstraint> dimensions = new List<SketchDimensionalConstraint>();
        List<string> roles = new List<string>();
        if (NearZero(centerX) && NearZero(centerY))
            sketch.CreateCoincidentConstraint(Constraint(circle, Sketch.ConstraintPointType.ArcCenter),
                new Sketch.ConstraintGeometry(GetSketchOriginPoint(part, sketch), Sketch.ConstraintPointType.None, 0));
        else
        {
            dimensions.Add(CreateCoordinateDimension(part, sketch, circle, Sketch.AssocType.ArcCenter,
                true, centerX, ToModelPoint(frame, centerX + Math.Max(diameter, 1.0), centerY - 1.0),
                expressionPrefix, "x"));
            roles.Add("x");
            dimensions.Add(CreateCoordinateDimension(part, sketch, circle, Sketch.AssocType.ArcCenter,
                false, centerY, ToModelPoint(frame, centerX - 1.0, centerY + Math.Max(diameter, 1.0)),
                expressionPrefix, "y"));
            roles.Add("y");
        }
        SketchDimensionalConstraint dimension = sketch.CreateDiameterDimension(
            new Sketch.DimensionGeometry { Geometry = circle, AssocType = Sketch.AssocType.None, AssocValue = 0 },
            ToModelPoint(frame, centerX + diameter, centerY + diameter), null);
        SetDimensionValue(part, dimension, diameter, expressionPrefix, "diameter");
        dimensions.Add(dimension);
        roles.Add("diameter");

        RequireFullyConstrained(sketch);
        return new M3CircleResult
        {
            Geometry = circle,
            DrivingDimensions = dimensions.ToArray(),
            DrivingDimensionRoles = roles.ToArray()
        };
    }

    /// <summary>Creates a native line without adding driving or inferred Sketch constraints.</summary>
    public static M3LineResult CreateLineGeometry(Part part, Sketch sketch,
        double x1, double y1, double x2, double y2)
    {
        RequireSketch(part, sketch);
        RequireFinite(x1, "x1"); RequireFinite(y1, "y1");
        RequireFinite(x2, "x2"); RequireFinite(y2, "y2");
        if (Math.Abs(x2 - x1) <= AxisTolerance && Math.Abs(y2 - y1) <= AxisTolerance)
            throw new ArgumentException("A line must have nonzero length.");
        SketchFrame frame = GetSketchFrame(sketch);
        Line line = part.Curves.CreateLine(ToModelPoint(frame, x1, y1), ToModelPoint(frame, x2, y2));
        sketch.AddGeometry(line, Sketch.InferConstraintsOption.InferNoConstraints);
        return new M3LineResult
        {
            Geometry = line,
            DrivingDimensions = new SketchDimensionalConstraint[0],
            DrivingDimensionRoles = new string[0]
        };
    }

    /// <summary>Creates four native rectangle lines without adding Sketch constraints.</summary>
    public static M3RectangleResult CreateRectangleGeometry(Part part, Sketch sketch,
        double x, double y, double width, double height)
    {
        RequireSketch(part, sketch);
        RequireFinite(x, "x"); RequireFinite(y, "y");
        RequirePositiveFinite(width, "width"); RequirePositiveFinite(height, "height");
        double right = x + width;
        double top = y + height;
        RequireFinite(right, "x+width"); RequireFinite(top, "y+height");
        SketchFrame frame = GetSketchFrame(sketch);
        Line[] lines = new Line[] {
            part.Curves.CreateLine(ToModelPoint(frame, x, y), ToModelPoint(frame, right, y)),
            part.Curves.CreateLine(ToModelPoint(frame, right, y), ToModelPoint(frame, right, top)),
            part.Curves.CreateLine(ToModelPoint(frame, right, top), ToModelPoint(frame, x, top)),
            part.Curves.CreateLine(ToModelPoint(frame, x, top), ToModelPoint(frame, x, y))
        };
        for (int i = 0; i < lines.Length; i++)
            sketch.AddGeometry(lines[i], Sketch.InferConstraintsOption.InferNoConstraints);
        return new M3RectangleResult
        {
            Geometry = lines,
            DrivingDimensions = new SketchDimensionalConstraint[0],
            DrivingDimensionRoles = new string[0]
        };
    }

    /// <summary>Creates a native full-circle Arc without adding Sketch constraints.</summary>
    public static M3CircleResult CreateCircleGeometry(Part part, Sketch sketch,
        double centerX, double centerY, double diameter)
    {
        RequireSketch(part, sketch);
        RequireFinite(centerX, "centerX"); RequireFinite(centerY, "centerY");
        RequirePositiveFinite(diameter, "diameter");
        SketchFrame frame = GetSketchFrame(sketch);
        Arc circle = part.Curves.CreateArc(ToModelPoint(frame, centerX, centerY), frame.XAxis, frame.YAxis,
            diameter / 2.0, 0.0, 2.0 * Pi);
        sketch.AddGeometry(circle, Sketch.InferConstraintsOption.InferNoConstraints);
        return new M3CircleResult
        {
            Geometry = circle,
            DrivingDimensions = new SketchDimensionalConstraint[0],
            DrivingDimensionRoles = new string[0]
        };
    }

    /// <summary>
    /// Extrudes the validated non-reference whole-sketch Section. Boolean
    /// operations always target the one explicitly selected solid body.
    /// </summary>
    /// <remarks>Compatibility overload for existing C# callers; help coordinates no longer select a region.</remarks>
    public static Feature CreateExtrude(Part part, Sketch sketch, double sectionHelpX, double sectionHelpY,
        M3ExtrudeExtent extent, double finiteDistance,
        M3ExtrudeDirection direction, M3BooleanMode booleanMode, Body targetBody)
    {
        RequireFinite(sectionHelpX, "sectionHelpX");
        RequireFinite(sectionHelpY, "sectionHelpY");
        if (extent == M3ExtrudeExtent.Finite) RequirePositiveFinite(finiteDistance, "finiteDistance");
        Dictionary<string, object> profile = V2SketchProfileAnalyzer.AnalyzeF12WholeSketchSection(part, sketch);
        string inputFingerprint = Convert.ToString(profile["input_geometry_domain_fingerprint"], CultureInfo.InvariantCulture);
        Dictionary<string, object> sectionEvidence;
        return CreateExtrude(part, sketch, inputFingerprint, "solid", extent, 0.0,
            extent == M3ExtrudeExtent.Finite ? finiteDistance : 0.0, direction,
            booleanMode, targetBody, out sectionEvidence);
    }

    public static Feature CreateExtrude(Part part, Sketch sketch, string expectedInputDomainFingerprint,
        string profileOutput, M3ExtrudeExtent extent, double startOffsetMm, double endOffsetMm,
        M3ExtrudeDirection direction, M3BooleanMode booleanMode, Body targetBody,
        out Dictionary<string, object> sectionEvidence)
    {
        return CreateExtrude(part, sketch, expectedInputDomainFingerprint, profileOutput, extent,
            startOffsetMm, endOffsetMm, direction, booleanMode, targetBody,
            null, null, null, null, out sectionEvidence);
    }

    public static Feature CreateExtrude(Part part, Sketch sketch, string expectedInputDomainFingerprint,
        string profileOutput, M3ExtrudeExtent extent, double startOffsetMm, double endOffsetMm,
        M3ExtrudeDirection direction, M3BooleanMode booleanMode, Body targetBody,
        double? draftAngleDeg, double? offsetStartMm, double? offsetEndMm, string[] curveIds,
        out Dictionary<string, object> sectionEvidence)
    {
        RequirePart(part);
        if (sketch == null) throw new ArgumentNullException("sketch");
        if (sketch.Feature == null) throw new ArgumentException("Sketch has no associated feature.", "sketch");
        RequireFinite(startOffsetMm, "startOffsetMm");
        if (extent == M3ExtrudeExtent.Finite)
        {
            RequireFinite(endOffsetMm, "endOffsetMm");
            double span = endOffsetMm - startOffsetMm;
            RequirePositiveFinite(span, "finite extrusion span");
        }
        else if (extent != M3ExtrudeExtent.ThroughAll)
            throw new ArgumentOutOfRangeException("extent");
        if (profileOutput != "solid" && profileOutput != "sheet")
            throw new ArgumentException("profileOutput must be solid or sheet.", "profileOutput");
        if (profileOutput == "sheet" &&
            (extent != M3ExtrudeExtent.Finite || booleanMode != M3BooleanMode.Create))
            throw new ArgumentException("Sheet output is supported only for finite create extrusions.", "profileOutput");
        if (direction != M3ExtrudeDirection.Positive && direction != M3ExtrudeDirection.Negative)
            throw new ArgumentOutOfRangeException("direction");
        if (booleanMode != M3BooleanMode.Create && booleanMode != M3BooleanMode.Unite && booleanMode != M3BooleanMode.Subtract)
            throw new ArgumentOutOfRangeException("booleanMode");
        if (booleanMode == M3BooleanMode.Create)
        {
            if (targetBody != null) throw new ArgumentException("Create mode does not accept a target body.", "targetBody");
        }
        else
        {
            if (profileOutput != "solid") throw new ArgumentException("Boolean extrusion requires solid output.", "profileOutput");
            RequireTargetBody(part, targetBody);
        }

        if (draftAngleDeg.HasValue)
        {
            RequireFinite(draftAngleDeg.Value, "draftAngleDeg");
            if (Math.Abs(draftAngleDeg.Value) >= 90.0)
                throw new ArgumentOutOfRangeException("draftAngleDeg", "Draft angle magnitude must be strictly less than 90 degrees.");
        }
        bool hasDraft = draftAngleDeg.HasValue && Math.Abs(draftAngleDeg.Value) > 1e-12;

        if (offsetStartMm.HasValue) RequireFinite(offsetStartMm.Value, "offsetStartMm");
        if (offsetEndMm.HasValue) RequireFinite(offsetEndMm.Value, "offsetEndMm");
        if (offsetStartMm.HasValue && offsetEndMm.HasValue &&
            Math.Abs(offsetEndMm.Value - offsetStartMm.Value) <= 1e-6)
            throw new ArgumentException("Offset start and end values must differ by more than 1e-6 mm.", "offsetEndMm");
        double thinStart = offsetStartMm.HasValue ? offsetStartMm.Value : 0.0;
        double thinEnd = offsetEndMm.HasValue ? offsetEndMm.Value : 0.0;
        bool hasOffset = (offsetStartMm.HasValue || offsetEndMm.HasValue) &&
            (Math.Abs(thinStart) > 1e-12 || Math.Abs(thinEnd) > 1e-12);

        bool partialCurves = curveIds != null && curveIds.Length > 0;
        SketchFrame frame = GetSketchFrame(sketch);

        Section section = part.Sections.CreateSection(0.0095, 0.01, 0.5);
        section.SetAllowedEntityTypes(Section.AllowTypes.OnlyCurves);
        section.SetAllowRefCrvs(false);
        if (partialCurves)
        {
            Curve[] selectedCurves = ResolveSelectedActiveCurves(sketch, curveIds);
            Curve seed = selectedCurves[0];
            Point3d helpPoint = GetCurveStartPoint(seed, frame.Origin);
            CurveDumbRule dumbRule = part.ScRuleFactory.CreateRuleCurveDumb(selectedCurves);
            section.AddToSection(new SelectionIntentRule[] { dumbRule }, seed, null, null,
                helpPoint, Section.Mode.Create, false);
        }
        else
        {
            Curve seed = GetFirstActiveCurve(sketch);
            CurveFeatureRule curveRule = part.ScRuleFactory.CreateRuleCurveFeature(new Feature[] { sketch.Feature });
            section.AddToSection(new SelectionIntentRule[] { curveRule }, seed, null, null,
                frame.Origin, Section.Mode.Create, true);
        }

        sectionEvidence = V2SketchProfileAnalyzer.AnalyzeF12SectionDomain(part, sketch, section,
            partialCurves ? curveIds : null);
        if (!String.IsNullOrEmpty(expectedInputDomainFingerprint) &&
            !SectionDomainMatches(sectionEvidence, expectedInputDomainFingerprint))
            throw new InvalidOperationException("NX Extrude Section does not exactly match the validated non-reference profile domain.");

        double sign = direction == M3ExtrudeDirection.Positive ? 1.0 : -1.0;
        Vector3d extrudeVector = new Vector3d(frame.Normal.X * sign, frame.Normal.Y * sign, frame.Normal.Z * sign);
        Direction extrudeDirection = part.Directions.CreateDirection(
            frame.Origin, extrudeVector, SmartObject.UpdateOption.WithinModeling);

        ExtrudeBuilder builder = part.Features.CreateExtrudeBuilder(null);
        try
        {
            builder.Section = section;
            builder.Direction = extrudeDirection;
            builder.FeatureOptions.BodyType = profileOutput == "sheet"
                ? NXOpen.GeometricUtilities.FeatureOptions.BodyStyle.Sheet
                : NXOpen.GeometricUtilities.FeatureOptions.BodyStyle.Solid;
            if (hasDraft)
            {
                string draftText = NumberText(draftAngleDeg.Value);
                builder.Draft.DraftOption = NXOpen.GeometricUtilities.SimpleDraft.SimpleDraftType.SimpleFromStart;
                builder.Draft.SetAngleOption(NXOpen.GeometricUtilities.MultiDraft.AngleOption.Single);
                builder.Draft.DraftAngle.RightHandSide = draftText;
                builder.Draft.FrontDraftAngle.RightHandSide = draftText;
                builder.Draft.BackDraftAngle.RightHandSide = "0";
            }
            else
            {
                builder.Draft.DraftOption = NXOpen.GeometricUtilities.SimpleDraft.SimpleDraftType.NoDraft;
                builder.Draft.DraftAngle.RightHandSide = "0";
                builder.Draft.FrontDraftAngle.RightHandSide = "0";
                builder.Draft.BackDraftAngle.RightHandSide = "0";
            }
            if (hasOffset)
            {
                double cleanStart = Math.Abs(thinStart) <= 1e-12 ? 0.0 : thinStart;
                double cleanEnd = Math.Abs(thinEnd) <= 1e-12 ? 0.0 : thinEnd;
                builder.Offset.Option = NXOpen.GeometricUtilities.Type.NonsymmetricOffset;
                builder.Offset.StartOffset.RightHandSide = NumberText(cleanStart);
                builder.Offset.EndOffset.RightHandSide = NumberText(cleanEnd);
            }
            else
            {
                builder.Offset.Option = NXOpen.GeometricUtilities.Type.NoOffset;
                builder.Offset.StartOffset.RightHandSide = "0";
                builder.Offset.EndOffset.RightHandSide = "0";
            }
            builder.Limits.StartExtend.TrimType = NXOpen.GeometricUtilities.Extend.ExtendType.Value;
            builder.Limits.StartExtend.Value.RightHandSide = NumberText(startOffsetMm);
            if (extent == M3ExtrudeExtent.ThroughAll)
                builder.Limits.EndExtend.TrimType = NXOpen.GeometricUtilities.Extend.ExtendType.ThroughAll;
            else
            {
                builder.Limits.EndExtend.TrimType = NXOpen.GeometricUtilities.Extend.ExtendType.Value;
                builder.Limits.EndExtend.Value.RightHandSide = NumberText(endOffsetMm);
            }

            if (booleanMode == M3BooleanMode.Create)
                builder.BooleanOperation.Type = NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Create;
            else
            {
                builder.BooleanOperation.Type = booleanMode == M3BooleanMode.Unite
                    ? NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Unite
                    : NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Subtract;
                builder.BooleanOperation.SetTargetBodies(new Body[] { targetBody });
            }

            return builder.CommitFeature();
        }
        finally
        {
            builder.Destroy();
        }
    }

    private static Curve[] ResolveSelectedActiveCurves(Sketch sketch, string[] curveIds)
    {
        if (curveIds == null || curveIds.Length == 0)
            throw new ArgumentException("curveIds must be non-empty when selecting partial sketch curves.", "curveIds");
        HashSet<string> requestedSet = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < curveIds.Length; i++)
        {
            string id = curveIds[i];
            if (String.IsNullOrWhiteSpace(id))
                throw new ArgumentException("curveIds contains an empty or whitespace curve ID.", "curveIds");
            if (!requestedSet.Add(id))
                throw new ArgumentException("curveIds contains a duplicate curve ID: " + id, "curveIds");
        }

        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null) throw new InvalidOperationException("Sketch.GetAllGeometry returned null.");
        UFSession uf = UFSession.GetUFSession();
        if (uf == null) throw new InvalidOperationException("UF session is unavailable for sketch reference-state readback.");

        Dictionary<string, Curve> activeById = new Dictionary<string, Curve>(StringComparer.Ordinal);
        HashSet<string> referenceIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < geometry.Length; i++)
        {
            Curve curve = geometry[i] as Curve;
            if (curve == null) continue;
            string jid = curve.JournalIdentifier;
            if (String.IsNullOrEmpty(jid) || !requestedSet.Contains(jid)) continue;
            UFSket.ReferenceStatus status;
            uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out status);
            if (status == UFSket.ReferenceStatus.Reference)
            {
                referenceIds.Add(jid);
                continue;
            }
            if (status != UFSket.ReferenceStatus.Active)
                throw new InvalidOperationException("Extrude source curve has an unclassified NX reference state: " + jid);
            if (!(curve is Line) && !(curve is Arc) && !(curve is Ellipse) && !(curve is Spline))
                throw new InvalidOperationException("Extrude source curve has an unsupported curve type: " + jid);
            if (activeById.ContainsKey(jid))
                throw new InvalidOperationException("Duplicate curve journal identifier found in sketch: " + jid);
            activeById.Add(jid, curve);
        }

        List<Curve> selected = new List<Curve>(curveIds.Length);
        for (int i = 0; i < curveIds.Length; i++)
        {
            string id = curveIds[i];
            if (referenceIds.Contains(id))
                throw new ArgumentException("Requested extrude curve is a reference curve: " + id, "curveIds");
            Curve resolved;
            if (!activeById.TryGetValue(id, out resolved))
                throw new ArgumentException("Requested extrude curve was not found in the source sketch: " + id, "curveIds");
            selected.Add(resolved);
        }
        return selected.ToArray();
    }

    private static Point3d GetCurveStartPoint(Curve curve, Point3d fallback)
    {
        if (curve == null) return fallback;
        IntPtr evaluator = IntPtr.Zero;
        try
        {
            UFSession uf = UFSession.GetUFSession();
            uf.Eval.Initialize(curve.Tag, out evaluator);
            if (evaluator == IntPtr.Zero) return fallback;
            double[] limits = new double[2];
            uf.Eval.AskLimits(evaluator, limits);
            double[] coords = new double[3];
            uf.Curve.EvaluateCurve(curve.Tag, limits[0], 0, coords);
            if (!Double.IsNaN(coords[0]) && !Double.IsInfinity(coords[0]) &&
                !Double.IsNaN(coords[1]) && !Double.IsInfinity(coords[1]) &&
                !Double.IsNaN(coords[2]) && !Double.IsInfinity(coords[2]))
                return new Point3d(coords[0], coords[1], coords[2]);
            return fallback;
        }
        catch
        {
            return fallback;
        }
        finally
        {
            if (evaluator != IntPtr.Zero)
            {
                try { UFSession.GetUFSession().Eval.Free(evaluator); }
                catch { }
            }
        }
    }

    private static Curve GetFirstActiveCurve(Sketch sketch)
    {
        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null) throw new InvalidOperationException("Sketch.GetAllGeometry returned null.");
        UFSession uf = UFSession.GetUFSession();
        if (uf == null) throw new InvalidOperationException("UF session is unavailable for sketch reference-state readback.");
        Curve first = null;
        foreach (NXObject item in geometry)
        {
            if (item == null) throw new InvalidOperationException("Sketch geometry contains null.");
            Curve curve = item as Curve;
            if (curve == null) throw new InvalidOperationException("Extrude source Sketch contains non-curve geometry.");
            UFSket.ReferenceStatus status;
            uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out status);
            if (status == UFSket.ReferenceStatus.Reference) continue;
            if (status != UFSket.ReferenceStatus.Active)
                throw new InvalidOperationException("Extrude source curve has an unclassified NX reference state.");
            if (!(curve is Line) && !(curve is Arc) && !(curve is Ellipse) && !(curve is Spline))
                throw new InvalidOperationException("Extrude source Sketch contains an unsupported curve type.");
            if (first == null) first = curve;
        }
        if (first == null) throw new InvalidOperationException("Extrude source Sketch contains no active non-reference curves.");
        return first;
    }

    private static bool SectionDomainMatches(Dictionary<string, object> sectionEvidence,
        string expectedInputDomainFingerprint)
    {
        if (sectionEvidence == null || String.IsNullOrEmpty(expectedInputDomainFingerprint)) return false;
        object statusValue, matchValue, inputFingerprintValue;
        Dictionary<string, object> matchRecord = null;
        if (sectionEvidence.TryGetValue("section_domain_match", out matchValue))
            matchRecord = matchValue as Dictionary<string, object>;
        object matchStatus = null;
        if (matchRecord != null) matchRecord.TryGetValue("status", out matchStatus);
        return sectionEvidence.TryGetValue("status", out statusValue) &&
            String.Equals(Convert.ToString(statusValue, CultureInfo.InvariantCulture), "VERIFIED", StringComparison.Ordinal) &&
            matchRecord != null && String.Equals(Convert.ToString(matchStatus, CultureInfo.InvariantCulture), "MATCHED", StringComparison.Ordinal) &&
            sectionEvidence.TryGetValue("input_geometry_domain_fingerprint", out inputFingerprintValue) &&
            String.Equals(Convert.ToString(inputFingerprintValue, CultureInfo.InvariantCulture),
                expectedInputDomainFingerprint, StringComparison.Ordinal);
    }

    private static SketchDimensionalConstraint CreateSpanDimension(Part part, Sketch sketch, Line line,
        Sketch.ConstraintType type, double value, Point3d helpPoint, string prefix, string suffix)
    {
        Sketch.AssocType first = Sketch.AssocType.StartPoint;
        Sketch.AssocType second = Sketch.AssocType.EndPoint;
        SketchDimensionalConstraint dimension = sketch.CreateDimension(type,
            Dimension(line, first), Dimension(line, second), helpPoint, null,
            Sketch.DimensionOption.CreateAsDriving);
        SetDimensionValue(part, dimension, value, prefix, suffix);
        return dimension;
    }

    private static SketchDimensionalConstraint CreateProjectedSpanDimension(Part part, Sketch sketch,
        Line line, bool horizontal, double delta, Point3d helpPoint, string prefix, string suffix)
    {
        Sketch.ConstraintType type = horizontal ? Sketch.ConstraintType.HorizontalDim : Sketch.ConstraintType.VerticalDim;
        Sketch.DimensionGeometry start = Dimension(line, Sketch.AssocType.StartPoint);
        Sketch.DimensionGeometry end = Dimension(line, Sketch.AssocType.EndPoint);
        SketchDimensionalConstraint dimension = delta < 0.0
            ? sketch.CreateDimension(type, end, start, helpPoint, null, Sketch.DimensionOption.CreateAsDriving)
            : sketch.CreateDimension(type, start, end, helpPoint, null, Sketch.DimensionOption.CreateAsDriving);
        SetDimensionValue(part, dimension, Math.Abs(delta), prefix, suffix);
        return dimension;
    }

    private static SketchDimensionalConstraint CreateCoordinateDimension(Part part, Sketch sketch,
        NXObject geometry, Sketch.AssocType geometryAssociation, bool horizontal, double coordinate,
        Point3d helpPoint, string prefix, string suffix)
    {
        Sketch.DimensionGeometry origin = new Sketch.DimensionGeometry
        {
            Geometry = GetSketchOriginPoint(part, sketch),
            AssocType = Sketch.AssocType.Midpoint,
            AssocValue = 0
        };
        Sketch.DimensionGeometry target = new Sketch.DimensionGeometry
        {
            Geometry = geometry,
            AssocType = geometryAssociation,
            AssocValue = 0
        };
        Sketch.ConstraintType type = horizontal ? Sketch.ConstraintType.HorizontalDim : Sketch.ConstraintType.VerticalDim;
        SketchDimensionalConstraint dimension = coordinate < 0.0
            ? sketch.CreateDimension(type, target, origin, helpPoint, null, Sketch.DimensionOption.CreateAsDriving)
            : sketch.CreateDimension(type, origin, target, helpPoint, null, Sketch.DimensionOption.CreateAsDriving);
        SetDimensionValue(part, dimension, Math.Abs(coordinate), prefix, suffix);
        return dimension;
    }

    // Sets a pure numeric literal on AssociatedExpression.RightHandSide.
    // Skips part.Expressions.Rename when prefix is null/empty so NX retains
    // native anonymous p#=<num> system expressions identical to manual modeling.
    private static void SetDimensionValue(Part part, SketchDimensionalConstraint dimension,
        double value, string prefix, string suffix)
    {
        if (dimension == null || dimension.AssociatedExpression == null)
            throw new InvalidOperationException("NX did not return an expression for a driving sketch dimension.");
        dimension.AssociatedExpression.RightHandSide = NumberText(value);
        if (!String.IsNullOrWhiteSpace(prefix))
            part.Expressions.Rename(dimension.AssociatedExpression, ExpressionName(prefix, suffix));
        if (dimension.DimensionState != SketchDimensionalConstraint.DimensionStateType.Driving)
            throw new InvalidOperationException("NX did not create the requested sketch dimension as Driving.");
    }

    private static string ExpressionName(string prefix, string suffix)
    {
        string clean = String.Empty;
        for (int i = 0; i < prefix.Length; i++)
        {
            char c = prefix[i];
            bool valid = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                (c >= '0' && c <= '9') || c == '_';
            clean += valid ? c : '_';
        }
        if (clean.Length == 0 || (clean[0] >= '0' && clean[0] <= '9')) clean = "m3_" + clean;
        return clean + "_" + suffix;
    }

    private static Sketch.ConstraintGeometry Constraint(NXObject geometry, Sketch.ConstraintPointType pointType)
    {
        return new Sketch.ConstraintGeometry(geometry, pointType, 0);
    }

    private static Sketch.DimensionGeometry Dimension(Line line, Sketch.AssocType assocType)
    {
        return new Sketch.DimensionGeometry { Geometry = line, AssocType = assocType, AssocValue = 0 };
    }

    private static void RequireSketch(Part part, Sketch sketch)
    {
        RequirePart(part);
        if (sketch == null) throw new ArgumentNullException("sketch");
    }

    private static void RequirePart(Part part)
    {
        if (part == null) throw new ArgumentNullException("part");
    }

    private static void RequireLinearGeometry(NXObject geometry, string paramName)
    {
        if (geometry == null) throw new ArgumentNullException(paramName);
        if (geometry is Line) return;
        Edge edge = geometry as Edge;
        if (edge != null && edge.SolidEdgeType == Edge.EdgeType.Linear) return;
        throw new ArgumentException(paramName + " must be a native Line or linear Edge", paramName);
    }

    private static void RequireTargetBody(Part part, Body targetBody)
    {
        if (targetBody == null) throw new ArgumentNullException("targetBody", "Unite and Subtract require an explicit target body.");
        Body[] bodies = part.Bodies.ToArray();
        foreach (Body body in bodies)
            if (body != null && body.Tag.Equals(targetBody.Tag)) return;
        throw new ArgumentException("The target body does not belong to the input Part.", "targetBody");
    }

    private static void RequirePositiveFinite(double value, string name)
    {
        if (Double.IsNaN(value) || Double.IsInfinity(value) || value <= 0.0)
            throw new ArgumentOutOfRangeException(name, "Value must be finite and greater than zero.");
    }

    private static void RequireFinite(double value, string name)
    {
        if (Double.IsNaN(value) || Double.IsInfinity(value))
            throw new ArgumentOutOfRangeException(name, "Value must be finite.");
    }

    private static bool NearZero(double value)
    {
        return Math.Abs(value) <= AxisTolerance;
    }

    private static Point GetSketchOriginPoint(Part part, Sketch sketch)
    {
#if UG11_DIRECT || UG11_EXPERIMENTAL
        NXObject attachObj = (object)sketch.AttachPlane as NXObject;
        DatumPlane attachDatum = attachObj as DatumPlane;
        if (attachDatum != null && attachDatum.Feature != null)
        {
            Tag csysTag;
            Tag originTag;
            Tag[] axisTags;
            Tag[] planeTags;
            UFSession.GetUFSession().Modl.AskDatumCsysComponents(attachDatum.Feature.Tag,
                out csysTag, out originTag, out axisTags, out planeTags);
            if (originTag != Tag.Null)
            {
                Point originPoint = NXOpen.Utilities.NXObjectManager.Get(originTag) as Point;
                if (originPoint != null) return originPoint;
            }
        }
        SketchInPlaceBuilder sb = part.Sketches.CreateSketchInPlaceBuilder2(sketch);
        try
        {
            Point fallbackOrigin = sb.SketchOrigin;
            if (fallbackOrigin != null) return fallbackOrigin;
        }
        finally
        {
            sb.Destroy();
        }
        throw new InvalidOperationException("NX11 Sketch origin Point is unavailable.");
#else
        return sketch.OriginPoint;
#endif
    }

    private static void RequireFullyConstrained(Sketch sketch)
    {
#if UG11_DIRECT || UG11_EXPERIMENTAL
        Sketch active = Session.GetSession().ActiveSketch;
        if (active != null && active.Tag == sketch.Tag)
            sketch.Update();
#else
        sketch.CalculateStatus();
#endif
        int degreesOfFreedom;
        Sketch.Status status = sketch.GetStatus(out degreesOfFreedom);
        if (status != Sketch.Status.WellConstrained || degreesOfFreedom != 0)
            throw new InvalidOperationException("M3 primitive did not leave the Sketch fully constrained (status=" +
                status.ToString() + ", dof=" + degreesOfFreedom.ToString(CultureInfo.InvariantCulture) + ").");
    }

    private static SketchFrame GetSketchFrame(Sketch sketch)
    {
        Point3d origin = sketch.Origin;
        Matrix3x3 axes = sketch.Orientation.Element;
        RequireFinite(origin.X, "sketch origin X");
        RequireFinite(origin.Y, "sketch origin Y");
        RequireFinite(origin.Z, "sketch origin Z");
        return new SketchFrame
        {
            Origin = origin,
            XAxis = new Vector3d(axes.Xx, axes.Xy, axes.Xz),
            YAxis = new Vector3d(axes.Yx, axes.Yy, axes.Yz),
            Normal = new Vector3d(axes.Zx, axes.Zy, axes.Zz)
        };
    }

    private static Point3d ToModelPoint(SketchFrame frame, double x, double y)
    {
        RequireFinite(x, "local X");
        RequireFinite(y, "local Y");
        return new Point3d(frame.Origin.X + frame.XAxis.X * x + frame.YAxis.X * y,
            frame.Origin.Y + frame.XAxis.Y * x + frame.YAxis.Y * y,
            frame.Origin.Z + frame.XAxis.Z * x + frame.YAxis.Z * y);
    }

    private static void GetAxes(M3SketchPlane plane, out Vector3d u, out Vector3d v, out Vector3d normal)
    {
        switch (plane)
        {
            case M3SketchPlane.XY:
                u = new Vector3d(1.0, 0.0, 0.0);
                v = new Vector3d(0.0, 1.0, 0.0);
                normal = new Vector3d(0.0, 0.0, 1.0);
                return;
            case M3SketchPlane.XZ:
                u = new Vector3d(1.0, 0.0, 0.0);
                v = new Vector3d(0.0, 0.0, 1.0);
                normal = new Vector3d(0.0, -1.0, 0.0);
                return;
            case M3SketchPlane.YZ:
                u = new Vector3d(0.0, 1.0, 0.0);
                v = new Vector3d(0.0, 0.0, 1.0);
                normal = new Vector3d(1.0, 0.0, 0.0);
                return;
            default:
                throw new ArgumentOutOfRangeException("plane");
        }
    }

    private static string NumberText(double value)
    {
        if (Double.IsNaN(value) || Double.IsInfinity(value))
            throw new ArgumentOutOfRangeException("value", "NX expression values must be finite.");
        return value.ToString("R", CultureInfo.InvariantCulture);
    }
}
