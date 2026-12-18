using System;
using System.Globalization;
using NXOpen;
using NXOpen.Features;

// UG11 builder primitive, deliberately not wired into the read-only adapter.
// A future caller must validate the entire section domain, bind it to a fresh
// plan, establish an undo mark, and independently verify or freeze the outcome.
internal static class Ug11ExtrudeFactory
{
    internal static Feature Create(Part part, Section validatedSection, Point3d origin, double startMm, double endMm)
    {
        if (part == null || validatedSection == null) throw new ArgumentNullException("part or section");
        if (part.PartUnits != BasePart.Units.Millimeters) throw new ArgumentException("millimeter part required", "part");
        if (Double.IsNaN(startMm) || Double.IsInfinity(startMm) || Double.IsNaN(endMm) ||
            Double.IsInfinity(endMm) || endMm <= startMm)
            throw new ArgumentException("finite extrusion end must be greater than start");
        if (Double.IsNaN(origin.X) || Double.IsInfinity(origin.X) || Double.IsNaN(origin.Y) || Double.IsInfinity(origin.Y) ||
            Double.IsNaN(origin.Z) || Double.IsInfinity(origin.Z)) throw new ArgumentException("origin must be finite");
        Direction direction = part.Directions.CreateDirection(origin, new Vector3d(0, 0, 1),
            SmartObject.UpdateOption.WithinModeling);
        ExtrudeBuilder builder = part.Features.CreateExtrudeBuilder(null);
        try
        {
            builder.Section = validatedSection;
            builder.Direction = direction;
            builder.FeatureOptions.BodyType = NXOpen.GeometricUtilities.FeatureOptions.BodyStyle.Solid;
            builder.Draft.DraftOption = NXOpen.GeometricUtilities.SimpleDraft.SimpleDraftType.NoDraft;
            builder.Offset.Option = NXOpen.GeometricUtilities.Type.NoOffset;
            builder.Limits.StartExtend.TrimType = NXOpen.GeometricUtilities.Extend.ExtendType.Value;
            builder.Limits.EndExtend.TrimType = NXOpen.GeometricUtilities.Extend.ExtendType.Value;
            builder.Limits.StartExtend.Value.RightHandSide = startMm.ToString("R", CultureInfo.InvariantCulture);
            builder.Limits.EndExtend.Value.RightHandSide = endMm.ToString("R", CultureInfo.InvariantCulture);
            builder.BooleanOperation.Type = NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Create;
            return builder.CommitFeature();
        }
        finally { builder.Destroy(); }
    }
}
