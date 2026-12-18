using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.Annotations;
using NXOpen.Features;
using NXOpen.UF;

public static class T33Fixture
{
    private sealed class BodyRecord
    {
        internal string Key;
        internal string Name;
        internal string Role;
        internal Feature Feature;
        internal Body Body;
        internal double ExpectedVolumeMm3;
        internal double[] ExpectedBboxMm;
    }

    private sealed class SketchRecord
    {
        internal string Key;
        internal string Name;
        internal string Role;
        internal Sketch Sketch;
        internal int CurveCount;
        internal Dictionary<string, SketchDimensionalConstraint> Dims;
    }

    public static void Main(string[] args)
    {
        string rawOutput = Environment.GetEnvironmentVariable("NX_T33_FIXTURE_PRT");
        string rawMeta = Environment.GetEnvironmentVariable("NX_T33_FIXTURE_META");
        if (String.IsNullOrWhiteSpace(rawOutput) || String.IsNullOrWhiteSpace(rawMeta))
            throw new InvalidOperationException("NX_T33_FIXTURE_PRT and NX_T33_FIXTURE_META must be set");

        string output = Path.GetFullPath(rawOutput);
        string meta = Path.GetFullPath(rawMeta);
        if (File.Exists(output) || File.Exists(meta))
            throw new InvalidOperationException("Expected new model and metadata paths");
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        Directory.CreateDirectory(Path.GetDirectoryName(meta));

        Session session = Session.GetSession();
        if (!session.IsBatch || session.Parts.Work != null)
            throw new InvalidOperationException("Expected an empty UG11 batch session");
        session.Preferences.Sketch.ContinuousAutoDimensioning = false;

        Part part = session.Parts.NewDisplay(output, Part.Units.Millimeters);
        UFSession uf = UFSession.GetUFSession();
        Unit mmUnit = part.UnitCollection.FindObject("MilliMeter");
        if (mmUnit == null || !String.Equals(mmUnit.Abbreviation, "mm", StringComparison.Ordinal))
            throw new InvalidOperationException("Millimeter unit unavailable");

        List<BodyRecord> bodies = new List<BodyRecord>();
        List<SketchRecord> sketches = new List<SketchRecord>();

        bodies.Add(AddNativeBlockBody(part,
            "bystander_box", "BYSTANDER_BOX", "invariant_bystander_solid",
            0.0, 0.0, 40.0, 30.0, 0.0, 20.0));

        sketches.Add(AddClosedXyRectSketch(part, session,
            "sk_bystander", "SK_BYSTANDER", "invariant_bystander_xy_sketch",
            100.0, 0.0, 30.0, 20.0));

        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "t33_fixture_update");
        int updateErrors = session.UpdateManager.DoUpdate(mark);
        session.DeleteUndoMark(mark, "");
        if (updateErrors != 0)
            throw new InvalidOperationException("DoUpdate reported " + updateErrors + " errors");
        if (session.ActiveSketch != null)
            throw new InvalidOperationException("Expected no active sketch before save");
        if (part.PartUnits != BasePart.Units.Millimeters)
            throw new InvalidOperationException("Expected millimeter part");

        Body[] allPartBodies = part.Bodies.ToArray();
        if (allPartBodies.Length != bodies.Count)
            throw new InvalidOperationException("Expected " + bodies.Count + " bodies, found " + allPartBodies.Length);

        for (int i = 0; i < bodies.Count; i++)
        {
            BodyRecord bRec = bodies[i];
            if (!bRec.Body.IsSolidBody)
                throw new InvalidOperationException("Expected solid body for " + bRec.Key);
            int faults;
            int[] fTypes;
            Tag[] fTags;
            uf.Modl.AskBodyConsistency(bRec.Body.Tag, out faults, out fTypes, out fTags);
            if (faults != 0)
                throw new InvalidOperationException("Body " + bRec.Key + " has consistency faults: " + faults);

            double vol = MeasureBodyVolume(part, bRec.Body);
            if (Math.Abs(vol - bRec.ExpectedVolumeMm3) > 1e-2)
                throw new InvalidOperationException("Body " + bRec.Key + " expected volume " +
                    bRec.ExpectedVolumeMm3 + ", got " + vol);

            double[] bbox = MeasureBodyBbox(uf, bRec.Body);
            for (int j = 0; j < 6; j++)
            {
                if (Math.Abs(bbox[j] - bRec.ExpectedBboxMm[j]) > 1e-4)
                    throw new InvalidOperationException("Body " + bRec.Key + " bbox[" + j + "] expected " +
                        bRec.ExpectedBboxMm[j] + ", got " + bbox[j]);
            }
        }

        Sketch[] allPartSketches = part.Sketches.ToArray();
        if (allPartSketches.Length != sketches.Count)
            throw new InvalidOperationException("Expected " + sketches.Count + " sketches, found " + allPartSketches.Length);
        for (int i = 0; i < sketches.Count; i++)
        {
            int dof;
            Sketch.Status st = sketches[i].Sketch.GetStatus(out dof);
            if (st != Sketch.Status.WellConstrained || dof != 0)
                throw new InvalidOperationException("Expected WellConstrained (dof=0) for " +
                    sketches[i].Key + ", got " + st + " (dof=" + dof + ")");
        }

        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            if (saved.NumberUnsavedParts != 0)
                throw new InvalidOperationException("Could not save T33 fixture part");
        if (uf.Part.IsModified(part.Tag))
            throw new InvalidOperationException("Expected clean IsModified == false after save");

        File.WriteAllText(meta, BuildManifestJson(part, session, uf, bodies, sketches), new UTF8Encoding(false));
    }

    private static BodyRecord AddNativeBlockBody(Part part,
        string bodyKey, string bodyName, string role,
        double x0, double y0, double width, double height, double zStart, double zEnd)
    {
        double dz = zEnd - zStart;
        BlockFeatureBuilder builder = part.Features.CreateBlockFeatureBuilder(null);
        Feature feat;
        try
        {
            builder.SetOriginAndLengths(
                new Point3d(x0, y0, zStart),
                width.ToString("R", CultureInfo.InvariantCulture),
                height.ToString("R", CultureInfo.InvariantCulture),
                dz.ToString("R", CultureInfo.InvariantCulture));
            builder.SetOrientation(new Vector3d(1.0, 0.0, 0.0), new Vector3d(0.0, 1.0, 0.0));
            builder.SetBooleanOperationAndTarget(Feature.BooleanType.Create, null);
            if (!builder.Validate())
                throw new InvalidOperationException("NX rejected native block " + bodyName);
            feat = builder.CommitFeature();
        }
        finally
        {
            builder.Destroy();
        }

        BodyFeature bodyFeature = feat as BodyFeature;
        if (bodyFeature == null)
            throw new InvalidOperationException("Expected BodyFeature for " + bodyName);
        Body[] createdBodies = bodyFeature.GetBodies();
        if (createdBodies == null || createdBodies.Length != 1 || createdBodies[0] == null || !createdBodies[0].IsSolidBody)
            throw new InvalidOperationException("Expected one solid body for " + bodyName);
        Body body = createdBodies[0];
        body.SetName(bodyName);

        return new BodyRecord
        {
            Key = bodyKey,
            Name = bodyName,
            Role = role,
            Feature = feat,
            Body = body,
            ExpectedVolumeMm3 = width * height * dz,
            ExpectedBboxMm = new double[] { x0, y0, zStart, x0 + width, y0 + height, zEnd }
        };
    }

    private static SketchRecord AddClosedXyRectSketch(Part part, Session session,
        string sketchKey, string sketchName, string role,
        double x0, double y0, double width, double height)
    {
        Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
            new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
        Dictionary<string, SketchDimensionalConstraint> dims =
            new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
        try
        {
            sk.Activate(Sketch.ViewReorient.False);
            Point3d p0 = new Point3d(x0, y0, 0.0);
            Point3d p1 = new Point3d(x0 + width, y0, 0.0);
            Point3d p2 = new Point3d(x0 + width, y0 + height, 0.0);
            Point3d p3 = new Point3d(x0, y0 + height, 0.0);
            Line bot = AddLine(part, sk, p0, p1);
            Line rgt = AddLine(part, sk, p1, p2);
            Line top = AddLine(part, sk, p2, p3);
            Line lft = AddLine(part, sk, p3, p0);

            sk.CreateCoincidentConstraint(PointGeometry(bot, Sketch.ConstraintPointType.EndVertex),
                PointGeometry(rgt, Sketch.ConstraintPointType.StartVertex));
            sk.CreateCoincidentConstraint(PointGeometry(rgt, Sketch.ConstraintPointType.EndVertex),
                PointGeometry(top, Sketch.ConstraintPointType.StartVertex));
            sk.CreateCoincidentConstraint(PointGeometry(top, Sketch.ConstraintPointType.EndVertex),
                PointGeometry(lft, Sketch.ConstraintPointType.StartVertex));
            sk.CreateCoincidentConstraint(PointGeometry(lft, Sketch.ConstraintPointType.EndVertex),
                PointGeometry(bot, Sketch.ConstraintPointType.StartVertex));
            sk.CreateHorizontalConstraint(WholeCurveGeometry(bot));
            sk.CreateHorizontalConstraint(WholeCurveGeometry(top));
            sk.CreateVerticalConstraint(WholeCurveGeometry(rgt));
            sk.CreateVerticalConstraint(WholeCurveGeometry(lft));
            sk.CreateFixedConstraint(PointGeometry(bot, Sketch.ConstraintPointType.StartVertex));

            SketchDimensionalConstraint widthDim = CreateLineSpanDim(sk, bot,
                Sketch.ConstraintType.HorizontalDim, new Point3d(x0 + 0.5 * width, y0 - 3.0, 0.0),
                width.ToString("R", CultureInfo.InvariantCulture));
            SketchDimensionalConstraint heightDim = CreateLineSpanDim(sk, lft,
                Sketch.ConstraintType.VerticalDim, new Point3d(x0 - 3.0, y0 + 0.5 * height, 0.0),
                height.ToString("R", CultureInfo.InvariantCulture));

            sk.Update();
            AssertDrivingMmDim(widthDim, width, sketchKey + ".width_dim");
            AssertDrivingMmDim(heightDim, height, sketchKey + ".height_dim");
            dims["width_dim"] = widthDim;
            dims["height_dim"] = heightDim;
        }
        finally
        {
            DeactivateIfActive(session, sk);
        }
        sk.SetName(sketchName);
        return new SketchRecord
        {
            Key = sketchKey,
            Name = sketchName,
            Role = role,
            Sketch = sk,
            CurveCount = 4,
            Dims = dims
        };
    }

    private static Sketch CreateWorldSketch(Part part, Point3d origin, Vector3d normal, Vector3d xAxis)
    {
        Plane plane = part.Planes.CreatePlane(origin, normal, SmartObject.UpdateOption.WithinModeling);
        Direction axisRef = part.Directions.CreateDirection(origin, xAxis, SmartObject.UpdateOption.WithinModeling);
        Point originPt = part.Points.CreatePoint(origin);
        SketchInPlaceBuilder builder = part.Sketches.CreateSketchInPlaceBuilder2(null);
        try
        {
            builder.PlaneReference = plane;
            builder.AxisReference = axisRef;
            builder.SketchOrigin = originPt;
            builder.PlaneOption = Sketch.PlaneOption.ExistingPlane;
            builder.OriginOption = OriginMethod.SpecifyPoint;
            Sketch sk = (Sketch)builder.Commit();
            sk.Preferences.ContinuousAutoDimensioningSetting = false;
            return sk;
        }
        finally
        {
            builder.Destroy();
        }
    }

    private static void DeactivateIfActive(Session session, Sketch sketch)
    {
        Sketch active = session.ActiveSketch;
        if (active != null && active.Tag == sketch.Tag)
            sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
    }

    private static Line AddLine(Part part, Sketch sketch, Point3d start, Point3d end)
    {
        Line line = part.Curves.CreateLine(start, end);
        sketch.AddGeometry(line, Sketch.InferConstraintsOption.InferNoConstraints);
        return line;
    }

    private static SketchDimensionalConstraint CreateLineSpanDim(Sketch sketch, Line line,
        Sketch.ConstraintType type, Point3d helpPoint, string literalRhs)
    {
        Sketch.DimensionGeometry first = new Sketch.DimensionGeometry
        {
            Geometry = line,
            AssocType = Sketch.AssocType.StartPoint,
            AssocValue = 0
        };
        Sketch.DimensionGeometry second = new Sketch.DimensionGeometry
        {
            Geometry = line,
            AssocType = Sketch.AssocType.EndPoint,
            AssocValue = 0
        };
        SketchDimensionalConstraint dim = sketch.CreateDimension(
            type, first, second, helpPoint, null, Sketch.DimensionOption.CreateAsDriving);
        if (dim == null || dim.AssociatedExpression == null)
            throw new InvalidOperationException("Expected driving dimension with AssociatedExpression");
        dim.AssociatedExpression.RightHandSide = literalRhs;
        return dim;
    }

    private static void AssertDrivingMmDim(SketchDimensionalConstraint dim, double expectedMm, string label)
    {
        if (dim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Driving ||
            dim.AssociatedExpression == null || dim.AssociatedDimension == null ||
            dim.AssociatedExpression.Units == null ||
            !String.Equals(dim.AssociatedExpression.Units.Abbreviation, "mm", StringComparison.Ordinal) ||
            Math.Abs(dim.AssociatedExpression.Value - expectedMm) > 1e-6 ||
            Math.Abs(dim.AssociatedDimension.ComputedSize - expectedMm) > 1e-6)
            throw new InvalidOperationException(label + " must be Driving " + expectedMm + " mm with matching ComputedSize");
    }

    private static Sketch.ConstraintGeometry WholeCurveGeometry(Curve curve)
    {
        return new Sketch.ConstraintGeometry
        {
            Geometry = curve,
            PointType = Sketch.ConstraintPointType.None,
            SplineDefiningPointIndex = 0
        };
    }

    private static Sketch.ConstraintGeometry PointGeometry(Curve curve, Sketch.ConstraintPointType pointType)
    {
        return new Sketch.ConstraintGeometry
        {
            Geometry = curve,
            PointType = pointType,
            SplineDefiningPointIndex = 0
        };
    }

    private static double MeasureBodyVolume(Part part, Body body)
    {
        Unit[] units = {
            part.UnitCollection.FindObject("SquareMilliMeter"),
            part.UnitCollection.FindObject("CubicMilliMeter"),
            part.UnitCollection.FindObject("Kilogram"),
            part.UnitCollection.FindObject("MilliMeter"),
            part.UnitCollection.FindObject("Newton")
        };
        MeasureBodies mass = null;
        try
        {
            mass = part.MeasureManager.NewMassProperties(units, 0.999999, new Body[] { body });
            if (mass == null || Double.IsNaN(mass.Volume) || Double.IsInfinity(mass.Volume))
                throw new InvalidOperationException("Body volume unavailable for " + body.JournalIdentifier);
            return mass.Volume;
        }
        finally
        {
            if (mass != null) mass.Dispose();
        }
    }

    private static double[] MeasureBodyBbox(UFSession uf, Body body)
    {
        double[] corner = new double[3];
        double[] distances = new double[3];
        double[,] directions = new double[3, 3];
        uf.Modl.AskBoundingBoxExact(body.Tag, Tag.Null, corner, directions, distances);
        double[] box = { corner[0], corner[1], corner[2], corner[0], corner[1], corner[2] };
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                double delta = directions[i, j] * distances[i];
                if (delta < 0.0) box[j] += delta;
                else box[j + 3] += delta;
            }
        }
        return box;
    }

    private static string BuildManifestJson(Part part, Session session, UFSession uf,
        List<BodyRecord> bodies, List<SketchRecord> sketches)
    {
        string build = session.GetEnvironmentVariableValue("NX_FULL_VERSION");
        if (String.IsNullOrWhiteSpace(build))
            build = FileVersionInfo.GetVersionInfo(typeof(Part).Assembly.Location).FileVersion;

        if (build != "11.0.0.33")
            throw new InvalidOperationException("Unexpected UG11 fixture build " + build);

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("{");
        sb.Append("  \"part_path\": ").Append(JsonString(part.FullPath)).AppendLine(",");
        sb.Append("  \"build\": ").Append(JsonString(build)).AppendLine(",");
        sb.Append("  \"modified_after_save\": ").Append(uf.Part.IsModified(part.Tag) ? "true" : "false").AppendLine(",");
        sb.AppendLine("  \"bodies\": {");
        for (int i = 0; i < bodies.Count; i++)
        {
            BodyRecord b = bodies[i];
            double vol = MeasureBodyVolume(part, b.Body);
            double[] bbox = MeasureBodyBbox(uf, b.Body);
            sb.Append("    ").Append(JsonString(b.Key)).Append(": {");
            sb.Append("\"name\": ").Append(JsonString(b.Body.Name)).Append(", ");
            sb.Append("\"role\": ").Append(JsonString(b.Role)).Append(", ");
            sb.Append("\"feature_journal_id\": ").Append(JsonString(b.Feature.JournalIdentifier)).Append(", ");
            sb.Append("\"feature_type\": ").Append(JsonString(b.Feature.FeatureType)).Append(", ");
            sb.Append("\"body_id\": ").Append(JsonString(b.Body.JournalIdentifier)).Append(", ");
            sb.Append("\"is_solid\": true, ");
            sb.Append("\"body_consistency_fault_count\": 0, ");
            sb.Append("\"volume_mm3\": ").Append(JsonFiniteNumber(vol, b.Key + ".volume")).Append(", ");
            sb.Append("\"expected_volume_mm3\": ").Append(JsonFiniteNumber(b.ExpectedVolumeMm3, b.Key + ".expected_volume")).Append(", ");
            sb.Append("\"bbox_mm\": ").Append(JsonNumberArray(bbox)).Append(", ");
            sb.Append("\"expected_bbox_mm\": ").Append(JsonNumberArray(b.ExpectedBboxMm));
            sb.Append("}").Append(i + 1 < bodies.Count ? "," : "").AppendLine();
        }
        sb.AppendLine("  },");
        sb.AppendLine("  \"sketches\": {");
        for (int i = 0; i < sketches.Count; i++)
        {
            SketchRecord s = sketches[i];
            int dof;
            Sketch.Status st = s.Sketch.GetStatus(out dof);
            sb.Append("    ").Append(JsonString(s.Key)).Append(": {");
            sb.Append("\"name\": ").Append(JsonString(s.Sketch.Name)).Append(", ");
            sb.Append("\"role\": ").Append(JsonString(s.Role)).Append(", ");
            sb.Append("\"sketch_journal_id\": ").Append(JsonString(s.Sketch.JournalIdentifier)).Append(", ");
            sb.Append("\"feature_journal_id\": ").Append(JsonString(s.Sketch.Feature.JournalIdentifier)).Append(", ");
            sb.Append("\"curve_count\": ").Append(s.CurveCount.ToString(CultureInfo.InvariantCulture)).Append(", ");
            sb.Append("\"solver_status\": ").Append(JsonString(st.ToString())).Append(", ");
            sb.Append("\"degrees_of_freedom\": ").Append(dof.ToString(CultureInfo.InvariantCulture)).Append(", ");
            sb.Append("\"dimensions\": {");
            int dIdx = 0;
            foreach (KeyValuePair<string, SketchDimensionalConstraint> entry in s.Dims)
            {
                SketchDimensionalConstraint c = entry.Value;
                sb.Append(JsonString(entry.Key)).Append(": {");
                sb.Append("\"journal_id\": ").Append(JsonString(c.JournalIdentifier)).Append(", ");
                sb.Append("\"value_mm\": ").Append(JsonFiniteNumber(c.AssociatedExpression.Value, s.Key + "." + entry.Key));
                sb.Append("}").Append(++dIdx < s.Dims.Count ? ", " : "");
            }
            sb.Append("}}").Append(i + 1 < sketches.Count ? "," : "").AppendLine();
        }
        sb.AppendLine("  }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string JsonNumberArray(double[] values)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append('[');
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(JsonFiniteNumber(values[i], "array[" + i + "]"));
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string JsonFiniteNumber(double value, string label)
    {
        if (Double.IsNaN(value) || Double.IsInfinity(value))
            throw new InvalidOperationException("Non-finite numeric value for " + label);
        return (value == 0.0 ? 0.0 : value).ToString("R", CultureInfo.InvariantCulture);
    }

    private static string JsonString(string value)
    {
        if (value == null) return "null";
        StringBuilder sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\\') sb.Append("\\\\");
            else if (c == '"') sb.Append("\\\"");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\t') sb.Append("\\t");
            else if (c < 0x20) sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)c);
            else sb.Append(c);
        }
        sb.Append('"');
        return sb.ToString();
    }

    public static int GetUnloadOption(string arg)
    {
        return (int)Session.LibraryUnloadOption.Immediately;
    }
}
