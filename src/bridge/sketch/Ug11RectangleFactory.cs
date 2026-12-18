using System;
using System.Globalization;
using NXOpen;

// Construction primitives for the UG11 adapter. They are not wired into the
// read-only bridge. The caller must own the part, revalidate the plan, set an
// undo mark, update, verify native results and handle uncertain outcomes.
internal static class Ug11RectangleFactory
{
    internal sealed class Result
    {
        internal Sketch Sketch;
        internal Line[] Lines;
        internal SketchDimensionalConstraint Width;
        internal SketchDimensionalConstraint Height;
    }

    // The initial implementation is deliberately limited to the world XY plane.
    internal static Result Create(Part part, Point3d origin, double x, double y, double width, double height)
    {
        if (part == null) throw new ArgumentNullException("part");
        if (part.PartUnits != BasePart.Units.Millimeters) throw new ArgumentException("millimeter part required", "part");
        RequireFinite(origin.X); RequireFinite(origin.Y); RequireFinite(origin.Z);
        RequireFinite(x); RequireFinite(y); RequireFinite(width); RequireFinite(height);
        if (width <= 0 || height <= 0) throw new ArgumentException("rectangle width and height must be positive");
        RequireFinite(origin.X + x + width); RequireFinite(origin.Y + y + height);
        if (Session.GetSession().ActiveSketch != null) throw new InvalidOperationException("another sketch is active");
        Point3d at = origin;
        Vector3d normal = new Vector3d(0, 0, 1), axis = new Vector3d(1, 0, 0);
        Plane plane = part.Planes.CreatePlane(at, normal, SmartObject.UpdateOption.WithinModeling);
        Direction axisReference = part.Directions.CreateDirection(at, axis, SmartObject.UpdateOption.WithinModeling);
        Point point = part.Points.CreatePoint(at);
        SketchInPlaceBuilder builder = part.Sketches.CreateSketchInPlaceBuilder2(null);
        Sketch sketch;
        try
        {
            builder.PlaneReference = plane;
            builder.AxisReference = axisReference;
            builder.SketchOrigin = point;
            builder.PlaneOption = Sketch.PlaneOption.ExistingPlane;
            builder.OriginOption = OriginMethod.SpecifyPoint;
            sketch = (Sketch)builder.Commit();
        }
        finally { builder.Destroy(); }
        try
        {
        sketch.Activate(Sketch.ViewReorient.False);
        Point3d a = new Point3d(at.X + x, at.Y + y, at.Z);
        Point3d b = new Point3d(at.X + x + width, at.Y + y, at.Z);
        Point3d c = new Point3d(at.X + x + width, at.Y + y + height, at.Z);
        Point3d d = new Point3d(at.X + x, at.Y + y + height, at.Z);
        Line[] lines = { part.Curves.CreateLine(a, b), part.Curves.CreateLine(b, c),
            part.Curves.CreateLine(c, d), part.Curves.CreateLine(d, a) };
        foreach (Line line in lines) sketch.AddGeometry(line, Sketch.InferConstraintsOption.InferNoConstraints);
        for (int i = 0; i < 4; i++)
            sketch.CreateCoincidentConstraint(C(lines[i], Sketch.ConstraintPointType.EndVertex),
                C(lines[(i + 1) % 4], Sketch.ConstraintPointType.StartVertex));
        sketch.CreateHorizontalConstraint(C(lines[0], Sketch.ConstraintPointType.None));
        sketch.CreateVerticalConstraint(C(lines[1], Sketch.ConstraintPointType.None));
        sketch.CreateHorizontalConstraint(C(lines[2], Sketch.ConstraintPointType.None));
        sketch.CreateVerticalConstraint(C(lines[3], Sketch.ConstraintPointType.None));
        sketch.CreateFixedConstraint(C(lines[0], Sketch.ConstraintPointType.StartVertex));
        SketchDimensionalConstraint widthDim = Dimension(sketch, lines[0], Sketch.ConstraintType.HorizontalDim,
            width, new Point3d((a.X + b.X) / 2, a.Y - height * 0.2, at.Z));
        SketchDimensionalConstraint heightDim = Dimension(sketch, lines[3], Sketch.ConstraintType.VerticalDim,
            height, new Point3d(a.X - width * 0.2, (a.Y + d.Y) / 2, at.Z));
        return new Result { Sketch = sketch, Lines = lines, Width = widthDim, Height = heightDim };
        }
        finally
        {
            Sketch active = Session.GetSession().ActiveSketch;
            if (active != null && active.Tag == sketch.Tag)
                sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly);
        }
    }

    private static void RequireFinite(double value)
    { if (Double.IsNaN(value) || Double.IsInfinity(value)) throw new ArgumentException("coordinates and sizes must be finite"); }

    private static Sketch.ConstraintGeometry C(NXObject item, Sketch.ConstraintPointType point)
    { return new Sketch.ConstraintGeometry(item, point, 0); }

    private static SketchDimensionalConstraint Dimension(Sketch sketch, Line line, Sketch.ConstraintType type,
        double value, Point3d help)
    {
        Sketch.DimensionGeometry first = new Sketch.DimensionGeometry { Geometry = line, AssocType = Sketch.AssocType.StartPoint, AssocValue = 0 };
        Sketch.DimensionGeometry second = new Sketch.DimensionGeometry { Geometry = line, AssocType = Sketch.AssocType.EndPoint, AssocValue = 0 };
        SketchDimensionalConstraint result = sketch.CreateDimension(type, first, second, help, null, Sketch.DimensionOption.CreateAsDriving);
        if (result == null || result.AssociatedExpression == null || result.DimensionState != SketchDimensionalConstraint.DimensionStateType.Driving)
            throw new InvalidOperationException("NX did not create a driving dimension and expression");
        result.AssociatedExpression.RightHandSide = value.ToString("R", CultureInfo.InvariantCulture);
        return result;
    }
}
