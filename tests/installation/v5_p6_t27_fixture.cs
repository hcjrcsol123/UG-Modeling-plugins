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

public static class T27Fixture
{
    private const double Tol = 1.0e-6;
    private const double DirTol = 1.0e-9;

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
        internal DatumCsys Datum;
        internal double[] OriginMm;
        internal int CurveCount;
        internal Dictionary<string, SketchDimensionalConstraint> Dims;
    }

    private sealed class CurveRecord
    {
        internal string Key;
        internal string Name;
        internal string Role;
        internal string Kind;
        internal Curve Curve;
        internal double[] StartMm;
        internal double[] EndMm;
        internal double LengthMm;
    }

    public static void Main(string[] args)
    {
        string rawOutput = Environment.GetEnvironmentVariable("NX_T27_FIXTURE_PRT");
        string rawMeta = Environment.GetEnvironmentVariable("NX_T27_FIXTURE_META");
        if (String.IsNullOrWhiteSpace(rawOutput) || String.IsNullOrWhiteSpace(rawMeta))
            throw new InvalidOperationException("NX_T27_FIXTURE_PRT and NX_T27_FIXTURE_META must be set");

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
        List<CurveRecord> curves = new List<CurveRecord>();

        bodies.Add(AddNativeBlockBody(part,
            "bystander_box", "BYSTANDER_BOX", "invariant_bystander_solid",
            -100.0, -100.0, 40.0, 30.0, 0.0, 20.0));

        // 1. Straight solid sweep: 10 x 8 mm rect at origin (0,0,0), +Z line length 50
        sketches.Add(AddClosedXyRectSketch(part, session, uf,
            "sk_rect_straight", "SK_RECT_STRAIGHT", "solid_straight_transport_profile",
            0.0, 0.0, 10.0, 8.0));
        curves.Add(AddPathLine(part, uf,
            "p_straight", "P_STRAIGHT", "solid_straight_transport_path",
            new Point3d(0.0, 0.0, 0.0), new Point3d(0.0, 0.0, 50.0), 50.0));

        // 2. Multi-segment tangent-continuous path sweep: 4 x 4 mm rect at (60,0,0)
        //    P_M1: (60,0,0)->(60,0,30); P_M2: 90 deg arc center (110,0,30) R=50; P_M3: (110,0,80)->(140,0,80)
        sketches.Add(AddClosedXyRectSketch(part, session, uf,
            "sk_rect_multi", "SK_RECT_MULTI", "solid_multi_segment_profile",
            60.0, 0.0, 4.0, 4.0));
        curves.Add(AddPathLine(part, uf,
            "p_m1", "P_M1", "multi_segment_1_line",
            new Point3d(60.0, 0.0, 0.0), new Point3d(60.0, 0.0, 30.0), 30.0));
        curves.Add(AddPathArc(part, uf,
            "p_m2", "P_M2", "multi_segment_2_arc",
            new Point3d(110.0, 0.0, 30.0),
            new Vector3d(-1.0, 0.0, 0.0), new Vector3d(0.0, 0.0, 1.0),
            50.0, 0.0, 0.5 * Math.PI,
            new double[] { 60.0, 0.0, 30.0 }, new double[] { 110.0, 0.0, 80.0 },
            50.0 * 0.5 * Math.PI));
        curves.Add(AddPathLine(part, uf,
            "p_m3", "P_M3", "multi_segment_3_line",
            new Point3d(110.0, 0.0, 80.0), new Point3d(140.0, 0.0, 80.0), 30.0));

        // 3. Open sheet sweep: L-chain (160,0,0)->(172,0,0)->(172,8,0), length 20 mm, +Z line length 40 mm
        sketches.Add(AddOpenXyLChainSketch(part, session, uf,
            "sk_open_sheet", "SK_OPEN_SHEET", "sheet_open_profile",
            160.0, 0.0, 12.0, 8.0));
        curves.Add(AddPathLine(part, uf,
            "p_sheet", "P_SHEET", "sheet_open_path",
            new Point3d(160.0, 0.0, 0.0), new Point3d(160.0, 0.0, 40.0), 40.0));

        // 4. Positive linear twist (+45 deg): 10 x 6 mm rect at (220,0,0), +Z line length 40 mm
        sketches.Add(AddClosedXyRectSketch(part, session, uf,
            "sk_twist_pos", "SK_TWIST_POS", "solid_linear_twist_pos_profile",
            220.0, 0.0, 10.0, 6.0));
        curves.Add(AddPathLine(part, uf,
            "p_twist_pos", "P_TWIST_POS", "solid_linear_twist_pos_path",
            new Point3d(220.0, 0.0, 0.0), new Point3d(220.0, 0.0, 40.0), 40.0));

        // 5. Negative linear twist (-60 deg): 10 x 6 mm rect at (280,0,0), +Z line length 40 mm
        sketches.Add(AddClosedXyRectSketch(part, session, uf,
            "sk_twist_neg", "SK_TWIST_NEG", "solid_linear_twist_neg_profile",
            280.0, 0.0, 10.0, 6.0));
        curves.Add(AddPathLine(part, uf,
            "p_twist_neg", "P_TWIST_NEG", "solid_linear_twist_neg_path",
            new Point3d(280.0, 0.0, 0.0), new Point3d(280.0, 0.0, 40.0), 40.0));

        // 6. Negative-test geometries at (0, 80, 0): open L-chain + 90-degree kinked path
        sketches.Add(AddOpenXyLChainSketch(part, session, uf,
            "sk_neg_open", "SK_NEG_OPEN", "negative_open_profile",
            0.0, 80.0, 12.0, 8.0));
        curves.Add(AddPathLine(part, uf,
            "p_bad_1", "P_BAD_1", "negative_kink_path_1",
            new Point3d(0.0, 80.0, 0.0), new Point3d(0.0, 80.0, 25.0), 25.0));
        curves.Add(AddPathLine(part, uf,
            "p_bad_2", "P_BAD_2", "negative_kink_path_2",
            new Point3d(0.0, 80.0, 25.0), new Point3d(25.0, 80.0, 25.0), 25.0));

        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "t27_fixture_update");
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
            VerifyInternalDatumCsys(part, uf, sketches[i]);
        }

        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            if (saved.NumberUnsavedParts != 0)
                throw new InvalidOperationException("Could not save T27 fixture part");
        if (uf.Part.IsModified(part.Tag))
            throw new InvalidOperationException("Expected clean IsModified == false after save");

        File.WriteAllText(meta, BuildManifestJson(part, session, uf, bodies, sketches, curves), new UTF8Encoding(false));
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

    private static SketchRecord AddClosedXyRectSketch(Part part, Session session, UFSession uf,
        string sketchKey, string sketchName, string role,
        double x0, double y0, double width, double height)
    {
        Point3d origin = new Point3d(x0, y0, 0.0);
        Sketch sk = CreateWorldSketch(part, origin,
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
        DatumCsys datum = VerifyInternalDatumCsysRaw(part, uf, sk, new double[] { x0, y0, 0.0 });
        return new SketchRecord
        {
            Key = sketchKey,
            Name = sketchName,
            Role = role,
            Sketch = sk,
            Datum = datum,
            OriginMm = new double[] { x0, y0, 0.0 },
            CurveCount = 4,
            Dims = dims
        };
    }

    private static SketchRecord AddOpenXyLChainSketch(Part part, Session session, UFSession uf,
        string sketchKey, string sketchName, string role,
        double x0, double y0, double lenX, double lenY)
    {
        Point3d origin = new Point3d(x0, y0, 0.0);
        Sketch sk = CreateWorldSketch(part, origin,
            new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
        Dictionary<string, SketchDimensionalConstraint> dims =
            new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
        try
        {
            sk.Activate(Sketch.ViewReorient.False);
            Point3d p0 = new Point3d(x0, y0, 0.0);
            Point3d p1 = new Point3d(x0 + lenX, y0, 0.0);
            Point3d p2 = new Point3d(x0 + lenX, y0 + lenY, 0.0);
            Line seg1 = AddLine(part, sk, p0, p1);
            Line seg2 = AddLine(part, sk, p1, p2);

            sk.CreateCoincidentConstraint(PointGeometry(seg1, Sketch.ConstraintPointType.EndVertex),
                PointGeometry(seg2, Sketch.ConstraintPointType.StartVertex));
            sk.CreateHorizontalConstraint(WholeCurveGeometry(seg1));
            sk.CreateVerticalConstraint(WholeCurveGeometry(seg2));
            sk.CreateFixedConstraint(PointGeometry(seg1, Sketch.ConstraintPointType.StartVertex));

            SketchDimensionalConstraint lenXDim = CreateLineSpanDim(sk, seg1,
                Sketch.ConstraintType.HorizontalDim, new Point3d(x0 + 0.5 * lenX, y0 - 3.0, 0.0),
                lenX.ToString("R", CultureInfo.InvariantCulture));
            SketchDimensionalConstraint lenYDim = CreateLineSpanDim(sk, seg2,
                Sketch.ConstraintType.VerticalDim, new Point3d(x0 + lenX + 3.0, y0 + 0.5 * lenY, 0.0),
                lenY.ToString("R", CultureInfo.InvariantCulture));

            sk.Update();
            AssertDrivingMmDim(lenXDim, lenX, sketchKey + ".len_x_dim");
            AssertDrivingMmDim(lenYDim, lenY, sketchKey + ".len_y_dim");
            dims["len_x_dim"] = lenXDim;
            dims["len_y_dim"] = lenYDim;
        }
        finally
        {
            DeactivateIfActive(session, sk);
        }
        sk.SetName(sketchName);
        DatumCsys datum = VerifyInternalDatumCsysRaw(part, uf, sk, new double[] { x0, y0, 0.0 });
        return new SketchRecord
        {
            Key = sketchKey,
            Name = sketchName,
            Role = role,
            Sketch = sk,
            Datum = datum,
            OriginMm = new double[] { x0, y0, 0.0 },
            CurveCount = 2,
            Dims = dims
        };
    }

    private static CurveRecord AddPathLine(Part part, UFSession uf,
        string key, string name, string role,
        Point3d start, Point3d end, double expectedLength)
    {
        Line line = part.Curves.CreateLine(start, end);
        line.SetName(name);
        double len = line.GetLength();
        if (Math.Abs(len - expectedLength) > Tol)
            throw new InvalidOperationException("Path line " + key + " expected length " + expectedLength + ", got " + len);
        double[] sPt = { start.X, start.Y, start.Z };
        double[] ePt = { end.X, end.Y, end.Z };
        VerifyCurveEndpoints(uf, line, sPt, ePt, key);
        return new CurveRecord
        {
            Key = key,
            Name = name,
            Role = role,
            Kind = "LINE",
            Curve = line,
            StartMm = sPt,
            EndMm = ePt,
            LengthMm = len
        };
    }

    private static CurveRecord AddPathArc(Part part, UFSession uf,
        string key, string name, string role,
        Point3d center, Vector3d xAxis, Vector3d yAxis,
        double radius, double startAngleRad, double endAngleRad,
        double[] expectedStart, double[] expectedEnd, double expectedLength)
    {
        Arc arc = part.Curves.CreateArc(center, xAxis, yAxis, radius, startAngleRad, endAngleRad);
        arc.SetName(name);
        double len = arc.GetLength();
        if (Math.Abs(len - expectedLength) > Tol)
            throw new InvalidOperationException("Path arc " + key + " expected length " + expectedLength + ", got " + len);
        VerifyCurveEndpoints(uf, arc, expectedStart, expectedEnd, key);
        return new CurveRecord
        {
            Key = key,
            Name = name,
            Role = role,
            Kind = "ARC",
            Curve = arc,
            StartMm = expectedStart,
            EndMm = expectedEnd,
            LengthMm = len
        };
    }

    private static void VerifyCurveEndpoints(UFSession uf, Curve curve, double[] expectedStart, double[] expectedEnd, string label)
    {
        IntPtr ev = IntPtr.Zero;
        try
        {
            uf.Eval.Initialize2(curve.Tag, out ev);
            if (ev == IntPtr.Zero)
                throw new InvalidOperationException("Evaluator unavailable for " + label);
            double[] lim = new double[2];
            uf.Eval.AskLimits(ev, lim);
            double[] p0 = new double[3], d0 = new double[3], p1 = new double[3], d1 = new double[3];
            uf.Eval.Evaluate(ev, 1, lim[0], p0, d0);
            uf.Eval.Evaluate(ev, 1, lim[1], p1, d1);
            if (Dist(p0, expectedStart) > Tol || Dist(p1, expectedEnd) > Tol)
                throw new InvalidOperationException("Curve " + label + " endpoints do not match oracle");
        }
        finally
        {
            if (ev != IntPtr.Zero) uf.Eval.Free(ev);
        }
    }

    private static void VerifyInternalDatumCsys(Part part, UFSession uf, SketchRecord rec)
    {
        VerifyInternalDatumCsysRaw(part, uf, rec.Sketch, rec.OriginMm);
    }

    private static DatumCsys VerifyInternalDatumCsysRaw(Part part, UFSession uf, Sketch sk, double[] expectedOrigin)
    {
        Feature[] parents = sk.Feature.GetParents();
        if (parents == null || parents.Length != 1 || !(parents[0] is DatumCsys))
            throw new InvalidOperationException("Sketch " + sk.Name + " must have one DatumCsys parent");
        DatumCsys datum = (DatumCsys)parents[0];
        if (datum.GetParents().Length != 0 || datum.GetChildren().Length != 1 ||
            datum.GetChildren()[0].Tag != sk.Feature.Tag)
            throw new InvalidOperationException("Sketch " + sk.Name + " DatumCsys parent/child topology mismatch");
        if (datum.GetEntities().Length != 8)
            throw new InvalidOperationException("Sketch " + sk.Name + " DatumCsys expected 8 entities, got " + datum.GetEntities().Length);
        Tag csysTag, originTag;
        Tag[] axisTags, planeTags;
        uf.Modl.AskDatumCsysComponents(datum.Tag, out csysTag, out originTag, out axisTags, out planeTags);
        NXObject attach = (NXObject)sk.AttachPlane;
        if (attach == null || !attach.Tag.Equals(planeTags[0]))
            throw new InvalidOperationException("Sketch " + sk.Name + " must attach to internal DatumCsys XY plane");
        Point3d skOrig = sk.Origin;
        if (Dist(new double[] { skOrig.X, skOrig.Y, skOrig.Z }, expectedOrigin) > Tol)
            throw new InvalidOperationException("Sketch " + sk.Name + " origin mismatch");
        Tag xformTag = uf.Modl.AskXformTagOfDatumCsys(datum.Tag);
        int pCount;
        Tag[] xParents;
        uf.So.AskParents(xformTag, 8 | 32 | 512, out pCount, out xParents);
        if (pCount != 1 && pCount != 4)
            throw new InvalidOperationException("Sketch " + sk.Name + " DatumCsys Xform expected 1 (UG11) or 4 parents, got " + pCount);
        if (pCount == 1 && !(NXOpen.Utilities.NXObjectManager.Get(xParents[0]) is Point))
            throw new InvalidOperationException("Sketch " + sk.Name + " UG11 DatumCsys Xform single parent must be Point");
        return datum;
    }

    private static double Dist(double[] a, double[] b)
    {
        double dx = a[0] - b[0], dy = a[1] - b[1], dz = a[2] - b[2];
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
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
        List<BodyRecord> bodies, List<SketchRecord> sketches, List<CurveRecord> curves)
    {
        string build = session.GetEnvironmentVariableValue("NX_FULL_VERSION");
        if (String.IsNullOrWhiteSpace(build))
            build = FileVersionInfo.GetVersionInfo(typeof(Part).Assembly.Location).FileVersion;

        if (build != "11.0.0.33")
            throw new InvalidOperationException("Unexpected UG11 fixture build " + build);

        double multiCentroidPathLen = 30.0 + (0.5 * Math.PI * 48.0) + 30.0;
        double multiExpectedVol = 16.0 * multiCentroidPathLen;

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
            sb.Append("\"datum_feature_journal_id\": ").Append(JsonString(s.Datum.JournalIdentifier)).Append(", ");
            sb.Append("\"origin_mm\": ").Append(JsonNumberArray(s.OriginMm)).Append(", ");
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
        sb.AppendLine("  },");
        sb.AppendLine("  \"path_curves\": {");
        for (int i = 0; i < curves.Count; i++)
        {
            CurveRecord c = curves[i];
            sb.Append("    ").Append(JsonString(c.Key)).Append(": {");
            sb.Append("\"name\": ").Append(JsonString(c.Curve.Name)).Append(", ");
            sb.Append("\"role\": ").Append(JsonString(c.Role)).Append(", ");
            sb.Append("\"journal_id\": ").Append(JsonString(c.Curve.JournalIdentifier)).Append(", ");
            sb.Append("\"kind\": ").Append(JsonString(c.Kind)).Append(", ");
            sb.Append("\"start_mm\": ").Append(JsonNumberArray(c.StartMm)).Append(", ");
            sb.Append("\"end_mm\": ").Append(JsonNumberArray(c.EndMm)).Append(", ");
            sb.Append("\"length_mm\": ").Append(JsonFiniteNumber(c.LengthMm, c.Key + ".length"));
            sb.Append("}").Append(i + 1 < curves.Count ? "," : "").AppendLine();
        }
        sb.AppendLine("  },");
        sb.AppendLine("  \"oracles\": {");
        sb.Append("    \"straight_solid\": {\"profile_area_mm2\": 80.0, \"path_length_mm\": 50.0, \"expected_volume_mm3\": 4000.0, \"expected_bbox_mm\": [0.0, 0.0, 0.0, 10.0, 8.0, 50.0]}").AppendLine(",");
        sb.Append("    \"multi_solid\": {\"profile_area_mm2\": 16.0, \"bend_radius_mm\": 50.0, \"centroid_radius_mm\": 48.0, \"centroid_path_length_mm\": ")
            .Append(JsonFiniteNumber(multiCentroidPathLen, "multi.centroid_len"))
            .Append(", \"expected_volume_mm3\": ")
            .Append(JsonFiniteNumber(multiExpectedVol, "multi.expected_vol"))
            .Append(", \"expected_bbox_mm\": [60.0, 0.0, 0.0, 140.0, 4.0, 80.0]}").AppendLine(",");
        sb.Append("    \"open_sheet\": {\"profile_length_mm\": 20.0, \"path_length_mm\": 40.0, \"expected_area_mm2\": 800.0, \"expected_bbox_mm\": [160.0, 0.0, 0.0, 172.0, 8.0, 40.0]}").AppendLine(",");
        sb.Append("    \"twist_pos\": {\"profile_area_mm2\": 60.0, \"path_length_mm\": 40.0, \"twist_angle_deg\": 45.0, \"expected_volume_mm3\": 2400.0}").AppendLine(",");
        sb.Append("    \"twist_neg\": {\"profile_area_mm2\": 60.0, \"path_length_mm\": 40.0, \"twist_angle_deg\": -60.0, \"expected_volume_mm3\": 2400.0}").AppendLine();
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
