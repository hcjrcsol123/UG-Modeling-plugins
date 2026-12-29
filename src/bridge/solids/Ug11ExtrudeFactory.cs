using System;
using System.Globalization;
using NXOpen;
using NXOpen.Features;
using NXOpen.GeometricUtilities;

// UG11 builder primitive, deliberately not wired into the read-only adapter.
// A future caller must validate the entire section domain, bind it to a fresh
// plan, establish an undo mark, and independently verify or freeze the outcome.
internal static class Ug11ExtrudeFactory
{
    internal static Feature Create(Part part, Section validatedSection, Point3d origin, double startMm, double endMm)
    {
        return Create(part, validatedSection, origin, startMm, endMm, null, null, null);
    }

    internal static Feature Create(
        Part part,
        Section validatedSection,
        Point3d origin,
        double startMm,
        double endMm,
        double? draftAngleDeg,
        double? offsetStartMm,
        double? offsetEndMm)
    {
        if (part == null || validatedSection == null) throw new ArgumentNullException("part or section");
        if (part.PartUnits != BasePart.Units.Millimeters) throw new ArgumentException("millimeter part required", "part");
        if (Double.IsNaN(startMm) || Double.IsInfinity(startMm) || Double.IsNaN(endMm) ||
            Double.IsInfinity(endMm) || endMm <= startMm)
            throw new ArgumentException("finite extrusion end must be greater than start");
        if (Double.IsNaN(origin.X) || Double.IsInfinity(origin.X) || Double.IsNaN(origin.Y) || Double.IsInfinity(origin.Y) ||
            Double.IsNaN(origin.Z) || Double.IsInfinity(origin.Z)) throw new ArgumentException("origin must be finite");
        if (draftAngleDeg.HasValue)
        {
            if (Double.IsNaN(draftAngleDeg.Value) || Double.IsInfinity(draftAngleDeg.Value) ||
                Math.Abs(draftAngleDeg.Value) >= 90.0)
                throw new ArgumentException("draftAngleDeg must be finite with |draftAngleDeg| < 90", "draftAngleDeg");
        }
        if (offsetStartMm.HasValue && (Double.IsNaN(offsetStartMm.Value) || Double.IsInfinity(offsetStartMm.Value)))
            throw new ArgumentException("offsetStartMm must be finite", "offsetStartMm");
        if (offsetEndMm.HasValue && (Double.IsNaN(offsetEndMm.Value) || Double.IsInfinity(offsetEndMm.Value)))
            throw new ArgumentException("offsetEndMm must be finite", "offsetEndMm");
        if (offsetStartMm.HasValue && offsetEndMm.HasValue &&
            Math.Abs(offsetEndMm.Value - offsetStartMm.Value) <= 1e-6)
            throw new ArgumentException("offsetEndMm and offsetStartMm must differ by more than 1e-6 mm");

        Direction direction = part.Directions.CreateDirection(origin, new Vector3d(0, 0, 1),
            SmartObject.UpdateOption.WithinModeling);
        ExtrudeBuilder builder = part.Features.CreateExtrudeBuilder(null);
        try
        {
            builder.Section = validatedSection;
            builder.Direction = direction;
            builder.FeatureOptions.BodyType = FeatureOptions.BodyStyle.Solid;
            if (draftAngleDeg.HasValue && Math.Abs(draftAngleDeg.Value) > 1e-12)
            {
                string draftText = NumberText(draftAngleDeg.Value);
                builder.Draft.DraftOption = SimpleDraft.SimpleDraftType.SimpleFromStart;
                builder.Draft.SetAngleOption(MultiDraft.AngleOption.Single);
                builder.Draft.DraftAngle.RightHandSide = draftText;
                builder.Draft.FrontDraftAngle.RightHandSide = draftText;
            }
            else
            {
                builder.Draft.DraftOption = SimpleDraft.SimpleDraftType.NoDraft;
                builder.Draft.DraftAngle.RightHandSide = "0";
                builder.Draft.FrontDraftAngle.RightHandSide = "0";
                builder.Draft.BackDraftAngle.RightHandSide = "0";
            }

            double offsetStart = offsetStartMm.HasValue ? offsetStartMm.Value : 0.0;
            double offsetEnd = offsetEndMm.HasValue ? offsetEndMm.Value : 0.0;
            if (Math.Abs(offsetStart) > 1e-12 || Math.Abs(offsetEnd) > 1e-12)
            {
                builder.Offset.Option = NXOpen.GeometricUtilities.Type.NonsymmetricOffset;
                builder.Offset.StartOffset.RightHandSide = NumberText(offsetStart);
                builder.Offset.EndOffset.RightHandSide = NumberText(offsetEnd);
            }
            else
            {
                builder.Offset.Option = NXOpen.GeometricUtilities.Type.NoOffset;
                builder.Offset.StartOffset.RightHandSide = "0";
                builder.Offset.EndOffset.RightHandSide = "0";
            }

            builder.Limits.StartExtend.TrimType = Extend.ExtendType.Value;
            builder.Limits.EndExtend.TrimType = Extend.ExtendType.Value;
            builder.Limits.StartExtend.Value.RightHandSide = NumberText(startMm);
            builder.Limits.EndExtend.Value.RightHandSide = NumberText(endMm);
            builder.BooleanOperation.Type = BooleanOperation.BooleanType.Create;
            return builder.CommitFeature();
        }
        finally { builder.Destroy(); }
    }

    private static string NumberText(double value)
    {
        double clean = value == 0.0 ? 0.0 : value;
        return clean.ToString("R", CultureInfo.InvariantCulture);
    }
}
