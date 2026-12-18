using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;

public static class T39Fixture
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

    public static void Main(string[] args)
    {
        string rawOutput = Environment.GetEnvironmentVariable("NX_T39_FIXTURE_PRT");
        string rawMeta = Environment.GetEnvironmentVariable("NX_T39_FIXTURE_META");
        if (String.IsNullOrWhiteSpace(rawOutput) || String.IsNullOrWhiteSpace(rawMeta))
            throw new InvalidOperationException("NX_T39_FIXTURE_PRT and NX_T39_FIXTURE_META must be set");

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

        // 1. CYL_PLAIN_Z: solid cylinder along +Z at (0,0,0), D=40 mm, Z=[0, 100].
        bodies.Add(AddSketchCylinderBody(part, session,
            "cyl_plain_z", "CYL_PLAIN_Z", "plain_z_external_thread_target",
            new Point3d(0.0, 0.0, 0.0), new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0),
            20.0, 0.0, 100.0,
            Math.PI * 20.0 * 20.0 * 100.0,
            new double[] { -20.0, -20.0, 0.0, 20.0, 20.0, 100.0 }));

        // 2. CYL_CHAMFER_Z: solid cylinder along +Z at (80,0,0), D=40 mm, Z=[0, 80] + 1.5 mm top chamfer.
        double chamferVol = Math.PI * 400.0 * 78.5 + (Math.PI * 1.5 / 3.0) * (400.0 + 370.0 + 342.25);
        BodyRecord chamferCyl = AddSketchCylinderBody(part, session,
            "cyl_chamfer_z", "CYL_CHAMFER_Z", "chamfer_lead_z_external_thread_target",
            new Point3d(80.0, 0.0, 0.0), new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0),
            20.0, 0.0, 80.0,
            chamferVol,
            new double[] { 60.0, -20.0, 0.0, 100.0, 20.0, 80.0 });
        AddTopCircularChamfer(part, uf, chamferCyl.Body, 80.0, 1.5);
        bodies.Add(chamferCyl);

        // 3. CYL_PLAIN_X: solid cylinder along +X at (0,80,0), D=24 mm, X=[0, 60].
        bodies.Add(AddSketchCylinderBody(part, session,
            "cyl_plain_x", "CYL_PLAIN_X", "plain_x_left_hand_thread_target",
            new Point3d(0.0, 80.0, 0.0), new Vector3d(1.0, 0.0, 0.0), new Vector3d(0.0, 1.0, 0.0),
            12.0, 0.0, 60.0,
            Math.PI * 12.0 * 12.0 * 60.0,
            new double[] { 0.0, 68.0, -12.0, 60.0, 92.0, 12.0 }));

        // 4. BYSTANDER_BOX: 20 x 20 x 20 solid box at (160,0,0) via sketch + Extrude.
        bodies.Add(AddExtrudeBoxBody(part, session,
            "bystander_box", "BYSTANDER_BOX", "invariant_bystander_solid",
            160.0, 0.0, 20.0, 20.0, 0.0, 20.0));

        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "t39_fixture_update");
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

        VerifyChamferLeadGeometry(uf, chamferCyl.Body);

        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            if (saved.NumberUnsavedParts != 0)
                throw new InvalidOperationException("Could not save T39 fixture part");
        if (uf.Part.IsModified(part.Tag))
            throw new InvalidOperationException("Expected clean IsModified == false after save");

        File.WriteAllText(meta, BuildManifestJson(part, session, uf, bodies), new UTF8Encoding(false));
    }

    private static BodyRecord AddSketchCylinderBody(Part part, Session session,
        string bodyKey, string bodyName, string role,
        Point3d origin, Vector3d axisDir, Vector3d xAxis,
        double radius, double startDist, double endDist,
        double expectedVolume, double[] expectedBbox)
    {
        Sketch sk = CreateWorldSketch(part, origin, axisDir, xAxis);
        Arc circle;
        Point3d helpPoint;
        try
        {
            sk.Activate(Sketch.ViewReorient.False);
            Matrix3x3 m = sk.Orientation.Element;
            Vector3d ux = new Vector3d(m.Xx, m.Xy, m.Xz);
            Vector3d uy = new Vector3d(m.Yx, m.Yy, m.Yz);
            circle = part.Curves.CreateArc(origin, ux, uy, radius, 0.0, 2.0 * Math.PI);
            sk.AddGeometry(circle, Sketch.InferConstraintsOption.InferNoConstraints);
            sk.CreateFixedConstraint(PointGeometry(circle, Sketch.ConstraintPointType.ArcCenter));
            sk.Update();
            RequireCleanSolverStatus(sk, bodyKey + "_sketch");
            helpPoint = new Point3d(
                origin.X + radius * ux.X,
                origin.Y + radius * ux.Y,
                origin.Z + radius * ux.Z);
        }
        finally { DeactivateIfActive(session, sk); }
        sk.SetName("SK_" + bodyName);

        Feature feat;
        Body body;
        CreateNativeExtrude(part, sk, circle, helpPoint, axisDir, startDist, endDist, bodyName, out feat, out body);
        return new BodyRecord
        {
            Key = bodyKey,
            Name = bodyName,
            Role = role,
            Feature = feat,
            Body = body,
            ExpectedVolumeMm3 = expectedVolume,
            ExpectedBboxMm = expectedBbox
        };
    }

    private static void AddTopCircularChamfer(Part part, UFSession uf, Body body, double zPlane, double offsetMm)
    {
        Edge topEdge = null;
        int matches = 0;
        foreach (Edge edge in body.GetEdges())
        {
            if (edge.SolidEdgeType != Edge.EdgeType.Circular) continue;
            double[] box = MeasureTagBbox(uf, edge.Tag);
            if (Math.Abs(box[2] - zPlane) < 1e-4 && Math.Abs(box[5] - zPlane) < 1e-4)
            {
                topEdge = edge;
                matches++;
            }
        }
        if (matches != 1 || topEdge == null)
            throw new InvalidOperationException("Expected 1 top circular edge at Z=" + zPlane + ", found " + matches);

        ChamferBuilder builder = part.Features.CreateChamferBuilder(null);
        try
        {
            ScCollector collector = part.ScCollectors.CreateCollector();
            EdgeDumbRule rule = part.ScRuleFactory.CreateRuleEdgeDumb(new Edge[] { topEdge });
            collector.ReplaceRules(new SelectionIntentRule[] { rule }, false);
            builder.SmartCollector = collector;
            builder.Method = ChamferBuilder.OffsetMethod.EdgesAlongFaces;
            builder.Option = ChamferBuilder.ChamferOption.SymmetricOffsets;
            builder.ReverseOffsets = false;
            builder.AllInstances = false;
            builder.FirstOffsetExp.RightHandSide = offsetMm.ToString("R", CultureInfo.InvariantCulture);
            if (!builder.Validate())
                throw new InvalidOperationException("NX rejected chamfer on CYL_CHAMFER_Z");
            Feature feat = builder.CommitFeature();
            if (!(feat is Chamfer))
                throw new InvalidOperationException("Expected CHAMFER feature on CYL_CHAMFER_Z");
        }
        finally
        {
            builder.Destroy();
        }
    }

    private static void VerifyChamferLeadGeometry(UFSession uf, Body body)
    {
        int cones = 0;
        int cylinders = 0;
        int planes = 0;
        foreach (Face face in body.GetFaces())
        {
            double[] box = MeasureTagBbox(uf, face.Tag);
            if (face.SolidFaceType == Face.FaceType.Conical)
            {
                if (Math.Abs(box[2] - 78.5) > 1e-4 || Math.Abs(box[5] - 80.0) > 1e-4)
                    throw new InvalidOperationException("Unexpected conical lead Z range");
                cones++;
            }
            else if (face.SolidFaceType == Face.FaceType.Cylindrical)
            {
                if (Math.Abs(box[2] - 0.0) > 1e-4 || Math.Abs(box[5] - 78.5) > 1e-4)
                    throw new InvalidOperationException("Unexpected cylinder Z range after chamfer");
                cylinders++;
            }
            else if (face.SolidFaceType == Face.FaceType.Planar)
            {
                planes++;
            }
        }
        if (cones != 1 || cylinders != 1 || planes != 2)
            throw new InvalidOperationException("Unexpected face counts on CYL_CHAMFER_Z");
    }

    private static BodyRecord AddExtrudeBoxBody(Part part, Session session,
        string bodyKey, string bodyName, string role,
        double x0, double y0, double width, double height, double zStart, double zEnd)
    {
        Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
            new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
        Line seed;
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
            sk.Update();
            RequireCleanSolverStatus(sk, bodyKey + "_sketch");
            seed = bot;
        }
        finally { DeactivateIfActive(session, sk); }
        sk.SetName("SK_" + bodyName);

        Feature feat;
        Body body;
        CreateNativeExtrude(part, sk, seed, seed.StartPoint, new Vector3d(0.0, 0.0, 1.0),
            zStart, zEnd, bodyName, out feat, out body);
        return new BodyRecord
        {
            Key = bodyKey,
            Name = bodyName,
            Role = role,
            Feature = feat,
            Body = body,
            ExpectedVolumeMm3 = width * height * (zEnd - zStart),
            ExpectedBboxMm = new double[] { x0, y0, zStart, x0 + width, y0 + height, zEnd }
        };
    }

    private static void CreateNativeExtrude(Part part, Sketch sketch, NXObject seedCurve, Point3d helpPoint,
        Vector3d extrudeAxis, double startDist, double endDist,
        string bodyName, out Feature extrudeFeature, out Body body)
    {
        Section section = part.Sections.CreateSection(0.0095, 0.01, 0.5);
        CurveFeatureRule rule = part.ScRuleFactory.CreateRuleCurveFeature(new Feature[] { sketch.Feature });
        section.SetAllowedEntityTypes(Section.AllowTypes.OnlyCurves);
        section.SetAllowRefCrvs(false);
        section.AddToSection(new SelectionIntentRule[] { rule }, seedCurve, null, null,
            helpPoint, Section.Mode.Create, false);

        Direction dir = part.Directions.CreateDirection(sketch.Origin, extrudeAxis,
            SmartObject.UpdateOption.WithinModeling);

        ExtrudeBuilder builder = part.Features.CreateExtrudeBuilder(null);
        try
        {
            builder.Section = section;
            builder.Direction = dir;
            builder.FeatureOptions.BodyType = NXOpen.GeometricUtilities.FeatureOptions.BodyStyle.Solid;
            builder.Draft.DraftOption = NXOpen.GeometricUtilities.SimpleDraft.SimpleDraftType.NoDraft;
            builder.Draft.DraftAngle.RightHandSide = "0";
            builder.Draft.FrontDraftAngle.RightHandSide = "0";
            builder.Draft.BackDraftAngle.RightHandSide = "0";
            builder.Offset.Option = NXOpen.GeometricUtilities.Type.NoOffset;
            builder.Offset.StartOffset.RightHandSide = "0";
            builder.Offset.EndOffset.RightHandSide = "0";
            builder.Limits.StartExtend.TrimType = NXOpen.GeometricUtilities.Extend.ExtendType.Value;
            builder.Limits.EndExtend.TrimType = NXOpen.GeometricUtilities.Extend.ExtendType.Value;
            builder.Limits.StartExtend.Value.RightHandSide = startDist.ToString("R", CultureInfo.InvariantCulture);
            builder.Limits.EndExtend.Value.RightHandSide = endDist.ToString("R", CultureInfo.InvariantCulture);
            builder.BooleanOperation.Type = NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Create;
            extrudeFeature = builder.CommitFeature();
        }
        finally
        {
            builder.Destroy();
        }

        BodyFeature bodyFeature = extrudeFeature as BodyFeature;
        if (bodyFeature == null)
            throw new InvalidOperationException("Expected BodyFeature for " + bodyName);
        Body[] createdBodies = bodyFeature.GetBodies();
        if (createdBodies == null || createdBodies.Length != 1 || createdBodies[0] == null || !createdBodies[0].IsSolidBody)
            throw new InvalidOperationException("Expected one solid body for " + bodyName);
        body = createdBodies[0];
        body.SetName(bodyName);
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

    private static void RequireCleanSolverStatus(Sketch sketch, string label)
    {
        int dof;
        Sketch.Status status = sketch.GetStatus(out dof);
        if (status != Sketch.Status.UnderConstrained && status != Sketch.Status.WellConstrained)
            throw new InvalidOperationException("Unexpected solver status for " + label + ": " + status + " (dof=" + dof + ")");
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
        return MeasureTagBbox(uf, body.Tag);
    }

    private static double[] MeasureTagBbox(UFSession uf, Tag tag)
    {
        double[] corner = new double[3];
        double[] distances = new double[3];
        double[,] directions = new double[3, 3];
        uf.Modl.AskBoundingBoxExact(tag, Tag.Null, corner, directions, distances);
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

    private static string BuildManifestJson(Part part, Session session, UFSession uf, List<BodyRecord> bodies)
    {
        string build = session.GetEnvironmentVariableValue("NX_FULL_VERSION");
        if (String.IsNullOrWhiteSpace(build))
            build = FileVersionInfo.GetVersionInfo(typeof(Part).Assembly.Location).FileVersion;

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("{");
        sb.Append("  \"part\": ").Append(JsonString(part.FullPath)).AppendLine(",");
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
            sb.Append("\"body_journal_id\": ").Append(JsonString(b.Body.JournalIdentifier)).Append(", ");
            sb.Append("\"body_tag\": ").Append(JsonString(b.Body.Tag.ToString())).Append(", ");
            sb.Append("\"is_solid\": true, ");
            sb.Append("\"body_consistency_fault_count\": 0, ");
            sb.Append("\"volume_mm3\": ").Append(JsonFiniteNumber(vol, b.Key + ".volume")).Append(", ");
            sb.Append("\"expected_volume_mm3\": ").Append(JsonFiniteNumber(b.ExpectedVolumeMm3, b.Key + ".expected_volume")).Append(", ");
            sb.Append("\"bbox_mm\": ").Append(JsonNumberArray(bbox)).Append(", ");
            sb.Append("\"expected_bbox_mm\": ").Append(JsonNumberArray(b.ExpectedBboxMm));
            sb.Append("}").Append(i + 1 < bodies.Count ? "," : "").AppendLine();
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
