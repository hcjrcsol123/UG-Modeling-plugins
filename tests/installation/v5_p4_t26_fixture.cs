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
using NXOpen.Utilities;

public static class T26Fixture
{
    private sealed class SketchRecord
    {
        internal string Key;
        internal string Name;
        internal string Zone;
        internal string Role;
        internal Sketch Sketch;
        internal Dictionary<string, Curve> Curves;
        internal Dictionary<string, SketchDimensionalConstraint> Dims;
        internal double? ExpectedAreaMm2;
        internal double? ExpectedCurveLengthMm;
        internal int ExpectedActiveCurveCount;
        internal int ExpectedReferenceCurveCount;
    }

    private sealed class DatumPlaneRecord
    {
        internal string Key;
        internal Feature Feature;
        internal DatumPlane Datum;
        internal Point3d Origin;
        internal Vector3d Normal;
        internal Vector3d XAxis;
        internal Vector3d YAxis;
    }

    private sealed class BodyRecord
    {
        internal string Key;
        internal string Name;
        internal string Zone;
        internal string SketchKey;
        internal Feature Feature;
        internal Body Body;
        internal double ExpectedVolumeMm3;
        internal double[] ExpectedBboxMm;
    }

    public static void Main(string[] args)
    {
        string rawOutput = Environment.GetEnvironmentVariable("UG11_T26_PRT");
        string rawEvidence = Environment.GetEnvironmentVariable("UG11_T26_FIXTURE_EVIDENCE");
        if (String.IsNullOrWhiteSpace(rawOutput) || String.IsNullOrWhiteSpace(rawEvidence))
            throw new InvalidOperationException("UG11_T26_PRT and UG11_T26_FIXTURE_EVIDENCE must be set");

        string output = Path.GetFullPath(rawOutput);
        string evidence = Path.GetFullPath(rawEvidence);
        if (File.Exists(output) || File.Exists(evidence))
            throw new InvalidOperationException("Expected new model and evidence paths");
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        Directory.CreateDirectory(Path.GetDirectoryName(evidence));

        Session session = Session.GetSession();
        if (!session.IsBatch || session.Parts.Work != null)
            throw new InvalidOperationException("Expected an empty UG11 batch session");
        session.Preferences.Sketch.ContinuousAutoDimensioning = false;

        Part part = session.Parts.NewDisplay(output, Part.Units.Millimeters);
        UFSession uf = UFSession.GetUFSession();
        Unit mmUnit = part.UnitCollection.FindObject("MilliMeter");
        if (mmUnit == null || !String.Equals(mmUnit.Abbreviation, "mm", StringComparison.Ordinal))
            throw new InvalidOperationException("Millimeter unit unavailable");

        List<DatumPlaneRecord> datumPlanes = new List<DatumPlaneRecord>();
        List<SketchRecord> sketches = new List<SketchRecord>();
        List<BodyRecord> bodies = new List<BodyRecord>();

        // =========================================================================
        // Zone 1 (X in [0, 40], Y in [0, 60]): Bidirectional Negative + Offset Shifted Solids
        // =========================================================================
        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Line[] rect = AddConstrainedRectangle(part, sk, 0.0, 0.0, 40.0, 30.0);
                curves["rect_bottom"] = rect[0];
                curves["rect_right"] = rect[1];
                curves["rect_top"] = rect[2];
                curves["rect_left"] = rect[3];

                Line diagRef = AddLine(part, sk, new Point3d(0.0, 0.0, 0.0), new Point3d(40.0, 30.0, 0.0));
                ConvertObjectsToReference(part, new NXObject[] { diagRef });
                sk.Update();
                curves["diag_ref"] = diagRef;

                RequireCurveStatus(uf, sk, rect[0], UFSket.ReferenceStatus.Active, "sk_bidir_neg.rect_bottom");
                RequireCurveStatus(uf, sk, rect[1], UFSket.ReferenceStatus.Active, "sk_bidir_neg.rect_right");
                RequireCurveStatus(uf, sk, rect[2], UFSket.ReferenceStatus.Active, "sk_bidir_neg.rect_top");
                RequireCurveStatus(uf, sk, rect[3], UFSket.ReferenceStatus.Active, "sk_bidir_neg.rect_left");
                RequireCurveStatus(uf, sk, diagRef, UFSket.ReferenceStatus.Reference, "sk_bidir_neg.diag_ref");
                RequireCleanSolverStatus(sk, "sk_bidir_neg (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_BIDIR_NEG");
            sketches.Add(new SketchRecord
            {
                Key = "sk_bidir_neg",
                Name = "SK_BIDIR_NEG",
                Zone = "zone1",
                Role = "bidirectional_negative_with_reference_diagonal",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 1200.0,
                ExpectedCurveLengthMm = 140.0,
                ExpectedActiveCurveCount = 4,
                ExpectedReferenceCurveCount = 1
            });
        }

        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Line[] rect = AddConstrainedRectangle(part, sk, 0.0, 45.0, 20.0, 15.0);
                curves["rect_bottom"] = rect[0];
                curves["rect_right"] = rect[1];
                curves["rect_top"] = rect[2];
                curves["rect_left"] = rect[3];

                SketchDimensionalConstraint widthDim = CreateLineSpanDim(sk, rect[0],
                    Sketch.ConstraintType.HorizontalDim, new Point3d(10.0, 42.0, 0.0), null,
                    Sketch.DimensionOption.CreateAsDriving, "20");
                SketchDimensionalConstraint heightDim = CreateLineSpanDim(sk, rect[3],
                    Sketch.ConstraintType.VerticalDim, new Point3d(-3.0, 52.5, 0.0), null,
                    Sketch.DimensionOption.CreateAsDriving, "15");
                sk.Update();

                AssertDrivingMmDim(widthDim, 20.0, "sk_shifted_pos.width_dim");
                AssertDrivingMmDim(heightDim, 15.0, "sk_shifted_pos.height_dim");
                int dof;
                Sketch.Status st = sk.GetStatus(out dof);
                if (st != Sketch.Status.WellConstrained || dof != 0)
                    throw new InvalidOperationException("sk_shifted_pos expected WellConstrained (dof=0), got " + st + " (dof=" + dof + ")");
                dims["width_dim"] = widthDim;
                dims["height_dim"] = heightDim;
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_SHIFTED_POS");
            sketches.Add(new SketchRecord
            {
                Key = "sk_shifted_pos",
                Name = "SK_SHIFTED_POS",
                Zone = "zone1",
                Role = "offset_shifted_positive_parametric_rect",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 300.0,
                ExpectedCurveLengthMm = 70.0,
                ExpectedActiveCurveCount = 4,
                ExpectedReferenceCurveCount = 0
            });
        }

        // =========================================================================
        // Zone 2 (X in [70, 110], Y in [0, 30]): Inner Loop (Plate with Circular Hole)
        // =========================================================================
        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Line[] outer = AddConstrainedRectangle(part, sk, 70.0, 0.0, 40.0, 30.0);
                Arc hole = AddArc(part, sk, new Point3d(90.0, 15.0, 0.0), 6.0, 0.0, 2.0 * Math.PI);
                sk.CreateFixedConstraint(PointGeometry(hole, Sketch.ConstraintPointType.ArcCenter));
                sk.Update();
                curves["outer_bottom"] = outer[0];
                curves["outer_right"] = outer[1];
                curves["outer_top"] = outer[2];
                curves["outer_left"] = outer[3];
                curves["inner_circle"] = hole;
                RequireCleanSolverStatus(sk, "sk_inner_loop (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_INNER_LOOP");
            sketches.Add(new SketchRecord
            {
                Key = "sk_inner_loop",
                Name = "SK_INNER_LOOP",
                Zone = "zone2",
                Role = "inner_loop_plate_with_circular_hole",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 1200.0 - 36.0 * Math.PI,
                ExpectedCurveLengthMm = 140.0 + 12.0 * Math.PI,
                ExpectedActiveCurveCount = 5,
                ExpectedReferenceCurveCount = 0
            });
        }

        // =========================================================================
        // Zone 3 (X in [140, 200], Y in [0, 30]): Multi-Region Disjoint Loops
        // =========================================================================
        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Line[] rect = AddConstrainedRectangle(part, sk, 140.0, 0.0, 15.0, 10.0);
                Arc circle = AddArc(part, sk, new Point3d(180.0, 15.0, 0.0), 7.0, 0.0, 2.0 * Math.PI);
                sk.CreateFixedConstraint(PointGeometry(circle, Sketch.ConstraintPointType.ArcCenter));
                sk.Update();
                curves["rect_bottom"] = rect[0];
                curves["rect_right"] = rect[1];
                curves["rect_top"] = rect[2];
                curves["rect_left"] = rect[3];
                curves["disjoint_circle"] = circle;
                RequireCleanSolverStatus(sk, "sk_multi_region (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_MULTI_REGION");
            sketches.Add(new SketchRecord
            {
                Key = "sk_multi_region",
                Name = "SK_MULTI_REGION",
                Zone = "zone3",
                Role = "multi_region_disjoint_solid_loops",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 150.0 + 49.0 * Math.PI,
                ExpectedCurveLengthMm = 50.0 + 14.0 * Math.PI,
                ExpectedActiveCurveCount = 5,
                ExpectedReferenceCurveCount = 0
            });
        }

        // =========================================================================
        // Zone 4 (X in [230, 290], Y in [0, 40]): Sheet Profiles (Open Chain + Mixed Open & Closed)
        // =========================================================================
        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            double expectedOpenLen = 35.0 + 5.0 * Math.PI;
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Line seg1 = AddLine(part, sk, new Point3d(230.0, 0.0, 0.0), new Point3d(250.0, 0.0, 0.0));
                Arc filletArc = AddArc(part, sk, new Point3d(250.0, 10.0, 0.0), 10.0, 1.5 * Math.PI, 2.0 * Math.PI);
                Line seg2 = AddLine(part, sk, new Point3d(260.0, 10.0, 0.0), new Point3d(260.0, 25.0, 0.0));
                sk.Update();

                Point3d arcStart, arcEnd;
                EvaluateCurveEndpoints(uf, filletArc, out arcStart, out arcEnd);
                if (Dist3(arcStart, new Point3d(250.0, 0.0, 0.0)) > 1e-6 ||
                    Dist3(arcEnd, new Point3d(260.0, 10.0, 0.0)) > 1e-6)
                    throw new InvalidOperationException("sk_sheet_open arc endpoints did not connect cleanly");
                double actualLen = seg1.GetLength() + filletArc.GetLength() + seg2.GetLength();
                if (Math.Abs(actualLen - expectedOpenLen) > 1e-5)
                    throw new InvalidOperationException("sk_sheet_open expected length " + expectedOpenLen + ", got " + actualLen);

                curves["open_line_1"] = seg1;
                curves["open_arc"] = filletArc;
                curves["open_line_2"] = seg2;
                RequireCleanSolverStatus(sk, "sk_sheet_open (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_SHEET_OPEN");
            sketches.Add(new SketchRecord
            {
                Key = "sk_sheet_open",
                Name = "SK_SHEET_OPEN",
                Zone = "zone4",
                Role = "sheet_open_tangent_chain",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = null,
                ExpectedCurveLengthMm = expectedOpenLen,
                ExpectedActiveCurveCount = 3,
                ExpectedReferenceCurveCount = 0
            });
        }

        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            double expectedMixedLen = 10.0 + 10.0 * Math.PI;
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Line openSeg = AddLine(part, sk, new Point3d(275.0, 0.0, 0.0), new Point3d(285.0, 0.0, 0.0));
                Arc closedCircle = AddArc(part, sk, new Point3d(280.0, 22.0, 0.0), 5.0, 0.0, 2.0 * Math.PI);
                sk.Update();
                double actualLen = openSeg.GetLength() + closedCircle.GetLength();
                if (Math.Abs(actualLen - expectedMixedLen) > 1e-5)
                    throw new InvalidOperationException("sk_sheet_mixed expected length " + expectedMixedLen + ", got " + actualLen);
                curves["open_line"] = openSeg;
                curves["closed_circle"] = closedCircle;
                RequireCleanSolverStatus(sk, "sk_sheet_mixed (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_SHEET_MIXED");
            sketches.Add(new SketchRecord
            {
                Key = "sk_sheet_mixed",
                Name = "SK_SHEET_MIXED",
                Zone = "zone4",
                Role = "sheet_mixed_open_line_and_closed_circle",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = null,
                ExpectedCurveLengthMm = expectedMixedLen,
                ExpectedActiveCurveCount = 2,
                ExpectedReferenceCurveCount = 0
            });
        }

        // =========================================================================
        // Zone 5 (X in [0, 60], Y in [100, 140], Z in [0, 20]): BLK_MAIN & Boolean Sketches
        // =========================================================================
        {
            Line seed;
            SketchRecord skRec = CreateRectSketchRecord(part, session, "sk_blk_main", "SK_BLK_MAIN",
                "zone5", "base_extrude_blk_main", 0.0, 100.0, 60.0, 40.0, out seed);
            sketches.Add(skRec);
            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, skRec.Sketch, seed, 0.0, 20.0, "BLK_MAIN", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_MAIN",
                Name = "BLK_MAIN",
                Zone = "zone5",
                SketchKey = "sk_blk_main",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 48000.0,
                ExpectedBboxMm = new double[] { 0.0, 100.0, 0.0, 60.0, 140.0, 20.0 }
            });
        }

        {
            Line unusedSeed;
            sketches.Add(CreateRectSketchRecord(part, session, "sk_unite_boss", "SK_UNITE_BOSS",
                "zone5", "boolean_finite_unite_boss", 5.0, 105.0, 20.0, 20.0, out unusedSeed));
            sketches.Add(CreateRectSketchRecord(part, session, "sk_sub_pocket", "SK_SUB_POCKET",
                "zone5", "boolean_finite_subtract_pocket", 35.0, 105.0, 20.0, 20.0, out unusedSeed));
        }

        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Arc hole = AddArc(part, sk, new Point3d(15.0, 132.0, 0.0), 4.0, 0.0, 2.0 * Math.PI);
                sk.CreateFixedConstraint(PointGeometry(hole, Sketch.ConstraintPointType.ArcCenter));
                sk.Update();
                curves["through_hole_circle"] = hole;
                RequireCleanSolverStatus(sk, "sk_sub_through (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_SUB_THROUGH");
            sketches.Add(new SketchRecord
            {
                Key = "sk_sub_through",
                Name = "SK_SUB_THROUGH",
                Zone = "zone5",
                Role = "boolean_through_all_subtract_hole",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 16.0 * Math.PI,
                ExpectedCurveLengthMm = 8.0 * Math.PI,
                ExpectedActiveCurveCount = 1,
                ExpectedReferenceCurveCount = 0
            });
        }

        {
            Line unusedSeed;
            sketches.Add(CreateRectSketchRecord(part, session, "sk_unite_through", "SK_UNITE_THROUGH",
                "zone5", "boolean_through_all_unite_boss", 38.0, 130.0, 10.0, 8.0, out unusedSeed));
            sketches.Add(CreateRectSketchRecord(part, session, "sk_sub_miss", "SK_SUB_MISS",
                "zone5", "boolean_subtract_miss_rollback", 5.0, 145.0, 10.0, 10.0, out unusedSeed));
            sketches.Add(CreateRectSketchRecord(part, session, "sk_sub_swallow", "SK_SUB_SWALLOW",
                "zone5", "boolean_subtract_swallow_rollback", -10.0, 90.0, 80.0, 60.0, out unusedSeed));
        }

        // =========================================================================
        // Zone 6 (X in [100, 280], Y in [100, 140]): BLK_SPLIT, sk_split_cut, BLK_BYSTANDER, BLK_M4
        // =========================================================================
        {
            Line seed;
            SketchRecord skRec = CreateRectSketchRecord(part, session, "sk_blk_split", "SK_BLK_SPLIT",
                "zone6", "base_extrude_blk_split", 100.0, 100.0, 50.0, 30.0, out seed);
            sketches.Add(skRec);
            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, skRec.Sketch, seed, 0.0, 15.0, "BLK_SPLIT", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_SPLIT",
                Name = "BLK_SPLIT",
                Zone = "zone6",
                SketchKey = "sk_blk_split",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 22500.0,
                ExpectedBboxMm = new double[] { 100.0, 100.0, 0.0, 150.0, 130.0, 15.0 }
            });
        }

        {
            Line unusedSeed;
            sketches.Add(CreateRectSketchRecord(part, session, "sk_split_cut", "SK_SPLIT_CUT",
                "zone6", "boolean_split_body_subtract", 120.0, 95.0, 10.0, 40.0, out unusedSeed));
        }

        {
            Line seed;
            SketchRecord skRec = CreateRectSketchRecord(part, session, "sk_blk_bystander", "SK_BLK_BYSTANDER",
                "zone6", "base_extrude_blk_bystander", 200.0, 100.0, 20.0, 20.0, out seed);
            sketches.Add(skRec);
            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, skRec.Sketch, seed, 0.0, 10.0, "BLK_BYSTANDER", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_BYSTANDER",
                Name = "BLK_BYSTANDER",
                Zone = "zone6",
                SketchKey = "sk_blk_bystander",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 4000.0,
                ExpectedBboxMm = new double[] { 200.0, 100.0, 0.0, 220.0, 120.0, 10.0 }
            });
        }

        {
            Line seed;
            SketchRecord skRec = CreateRectSketchRecord(part, session, "sk_blk_m4", "SK_BLK_M4",
                "zone6", "base_extrude_blk_m4", 240.0, 100.0, 40.0, 40.0, out seed);
            sketches.Add(skRec);
            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, skRec.Sketch, seed, 0.0, 12.0, "BLK_M4", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_M4",
                Name = "BLK_M4",
                Zone = "zone6",
                SketchKey = "sk_blk_m4",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 19200.0,
                ExpectedBboxMm = new double[] { 240.0, 100.0, 0.0, 280.0, 140.0, 12.0 }
            });
        }

        // =========================================================================
        // Zone 7 (X in [0, 110], Y in [-90, -50]): Inclined Datum Sketch, Negatives & Post-Reopen Sketch
        // =========================================================================
        double rad30 = 30.0 * Math.PI / 180.0;
        Point3d datOrigin = new Point3d(20.0, -65.0, 10.0);
        Vector3d datX = new Vector3d(1.0, 0.0, 0.0);
        Vector3d datNormal = new Vector3d(0.0, -Math.Sin(rad30), Math.Cos(rad30));
        Vector3d datY = new Vector3d(0.0, Math.Cos(rad30), Math.Sin(rad30));

        Feature datInclinedFeature = CreateFixedDatumPlane(part, datOrigin, datNormal, datX, datY);
        datInclinedFeature.SetName("DAT_INCLINED");
        DatumPlaneFeature datPlaneFeat = datInclinedFeature as DatumPlaneFeature;
        DatumPlane datInclined = datPlaneFeat == null ? null : datPlaneFeat.DatumPlane;
        if (datInclined == null)
            throw new InvalidOperationException("Failed to extract DatumPlane from DAT_INCLINED");
        datumPlanes.Add(new DatumPlaneRecord
        {
            Key = "DAT_INCLINED",
            Feature = datInclinedFeature,
            Datum = datInclined,
            Origin = datOrigin,
            Normal = datNormal,
            XAxis = datX,
            YAxis = datY
        });

        {
            Plane supportPlane = part.Planes.CreatePlane(PlaneTypes.MethodType.Coincident,
                PlaneTypes.AlternateType.One, datOrigin, datNormal, null, false, false,
                new NXObject[] { datInclined });
            Sketch sk = CommitSketchOnPlane(part, supportPlane, datOrigin, datX);
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Point3d o = sk.Origin;
                Matrix3x3 m = sk.Orientation.Element;
                Vector3d ux = new Vector3d(m.Xx, m.Xy, m.Xz);
                Vector3d uy = new Vector3d(m.Yx, m.Yy, m.Yz);
                Vector3d un = new Vector3d(m.Zx, m.Zy, m.Zz);
                if (Dist3(o, datOrigin) > 1e-5 ||
                    Math.Abs(ux.X - datX.X) + Math.Abs(ux.Y - datX.Y) + Math.Abs(ux.Z - datX.Z) > 1e-5 ||
                    Math.Abs(un.X - datNormal.X) + Math.Abs(un.Y - datNormal.Y) + Math.Abs(un.Z - datNormal.Z) > 1e-5)
                    throw new InvalidOperationException("sk_inclined orientation did not match DAT_INCLINED frame");

                Point3d p0 = LocalPoint(o, ux, uy, -10.0, -7.0);
                Point3d p1 = LocalPoint(o, ux, uy, 10.0, -7.0);
                Point3d p2 = LocalPoint(o, ux, uy, 10.0, 7.0);
                Point3d p3 = LocalPoint(o, ux, uy, -10.0, 7.0);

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

                curves["rect_bottom"] = bot;
                curves["rect_right"] = rgt;
                curves["rect_top"] = top;
                curves["rect_left"] = lft;
                RequireCleanSolverStatus(sk, "sk_inclined (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_INCLINED");
            sketches.Add(new SketchRecord
            {
                Key = "sk_inclined",
                Name = "SK_INCLINED",
                Zone = "zone7",
                Role = "inclined_datum_negative_bidirectional",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 280.0,
                ExpectedCurveLengthMm = 68.0,
                ExpectedActiveCurveCount = 4,
                ExpectedReferenceCurveCount = 0
            });
        }

        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Line bLeft = AddLine(part, sk, new Point3d(48.0, -65.0, 0.0), new Point3d(55.0, -65.0, 0.0));
                Line bRight = AddLine(part, sk, new Point3d(55.0, -65.0, 0.0), new Point3d(62.0, -65.0, 0.0));
                Line bStem = AddLine(part, sk, new Point3d(55.0, -65.0, 0.0), new Point3d(55.0, -58.0, 0.0));
                sk.Update();
                curves["branch_left"] = bLeft;
                curves["branch_right"] = bRight;
                curves["branch_stem"] = bStem;
                RequireCleanSolverStatus(sk, "sk_invalid_branch (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_INVALID_BRANCH");
            sketches.Add(new SketchRecord
            {
                Key = "sk_invalid_branch",
                Name = "SK_INVALID_BRANCH",
                Zone = "zone7",
                Role = "negative_t_junction_branch",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = null,
                ExpectedCurveLengthMm = 21.0,
                ExpectedActiveCurveCount = 3,
                ExpectedReferenceCurveCount = 0
            });
        }

        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Line[] rect = AddConstrainedRectangle(part, sk, 65.0, -75.0, 10.0, 10.0);
                ConvertObjectsToReference(part, new NXObject[] { rect[0], rect[1], rect[2], rect[3] });
                sk.Update();
                for (int i = 0; i < rect.Length; i++)
                    RequireCurveStatus(uf, sk, rect[i], UFSket.ReferenceStatus.Reference, "sk_invalid_ref_only." + i);
                curves["ref_bottom"] = rect[0];
                curves["ref_right"] = rect[1];
                curves["ref_top"] = rect[2];
                curves["ref_left"] = rect[3];
                RequireCleanSolverStatus(sk, "sk_invalid_ref_only (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_INVALID_REF_ONLY");
            sketches.Add(new SketchRecord
            {
                Key = "sk_invalid_ref_only",
                Name = "SK_INVALID_REF_ONLY",
                Zone = "zone7",
                Role = "negative_reference_only_rect",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = null,
                ExpectedCurveLengthMm = 0.0,
                ExpectedActiveCurveCount = 0,
                ExpectedReferenceCurveCount = 4
            });
        }

        {
            Line unusedSeed;
            sketches.Add(CreateRectSketchRecord(part, session, "sk_postreopen", "SK_POSTREOPEN",
                "zone7", "post_reopen_extrude_rect", 85.0, -80.0, 20.0, 15.0, out unusedSeed));
        }

        // =========================================================================
        // Zone 8 (X in [140, 260], Y in [-90, -50]): Ellipse Solid & Open Spline Sheet
        // =========================================================================
        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            double ellipseLen = 0.0;
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Ellipse ellipse = part.Curves.CreateEllipse(
                    new Point3d(165.0, -70.0, 0.0),
                    new Vector3d(1.0, 0.0, 0.0),
                    new Vector3d(0.0, 1.0, 0.0),
                    14.0, 8.0, 0.0, 2.0 * Math.PI);
                sk.AddGeometry(ellipse, Sketch.InferConstraintsOption.InferNoConstraints);
                sk.Update();
                ellipseLen = ellipse.GetLength();
                if (Double.IsNaN(ellipseLen) || Double.IsInfinity(ellipseLen) || ellipseLen <= 0.0)
                    throw new InvalidOperationException("sk_ellipse_solid returned invalid curve length");
                curves["closed_ellipse"] = ellipse;
                RequireCleanSolverStatus(sk, "sk_ellipse_solid (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_ELLIPSE_SOLID");
            sketches.Add(new SketchRecord
            {
                Key = "sk_ellipse_solid",
                Name = "SK_ELLIPSE_SOLID",
                Zone = "zone8",
                Role = "closed_ellipse_solid_extrude",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 112.0 * Math.PI,
                ExpectedCurveLengthMm = ellipseLen,
                ExpectedActiveCurveCount = 1,
                ExpectedReferenceCurveCount = 0
            });
        }

        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            double splineLen = 0.0;
            Point3d[] splinePts = new Point3d[]
            {
                new Point3d(200.0, -80.0, 0.0),
                new Point3d(212.0, -68.0, 0.0),
                new Point3d(225.0, -74.0, 0.0),
                new Point3d(238.0, -60.0, 0.0)
            };
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Spline spline = AddOpenCubicSpline(uf, sk, splinePts);
                sk.Update();
                Point3d spStart, spEnd;
                EvaluateCurveEndpoints(uf, spline, out spStart, out spEnd);
                if (Dist3(spStart, splinePts[0]) > 1e-5 || Dist3(spEnd, splinePts[splinePts.Length - 1]) > 1e-5)
                    throw new InvalidOperationException("sk_spline_sheet endpoints did not match interpolation endpoints");
                splineLen = spline.GetLength();
                if (Double.IsNaN(splineLen) || Double.IsInfinity(splineLen) || splineLen <= 50.0)
                    throw new InvalidOperationException("sk_spline_sheet returned invalid length " + splineLen);
                curves["open_spline"] = spline;
                RequireCleanSolverStatus(sk, "sk_spline_sheet (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_SPLINE_SHEET");
            sketches.Add(new SketchRecord
            {
                Key = "sk_spline_sheet",
                Name = "SK_SPLINE_SHEET",
                Zone = "zone8",
                Role = "open_cubic_spline_sheet_extrude",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = null,
                ExpectedCurveLengthMm = splineLen,
                ExpectedActiveCurveCount = 1,
                ExpectedReferenceCurveCount = 0
            });
        }

        // =========================================================================
        // Zone 9 (X in [305, 380], Y in [100, 150]): Native ThroughAll Dynamic Regeneration
        // =========================================================================
        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            Line seed = null;
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Line[] rect = AddConstrainedRectangle(part, sk, 310.0, 105.0, 20.0, 20.0);
                seed = rect[0];
                curves["rect_bottom"] = rect[0];
                curves["rect_right"] = rect[1];
                curves["rect_top"] = rect[2];
                curves["rect_left"] = rect[3];

                SketchDimensionalConstraint widthDim = CreateLineSpanDim(sk, rect[0],
                    Sketch.ConstraintType.HorizontalDim, new Point3d(320.0, 102.0, 0.0), null,
                    Sketch.DimensionOption.CreateAsDriving, "20");
                SketchDimensionalConstraint heightDim = CreateLineSpanDim(sk, rect[3],
                    Sketch.ConstraintType.VerticalDim, new Point3d(307.0, 115.0, 0.0), null,
                    Sketch.DimensionOption.CreateAsDriving, "20");
                sk.Update();

                AssertDrivingMmDim(widthDim, 20.0, "sk_blk_thru_regen.width_dim");
                AssertDrivingMmDim(heightDim, 20.0, "sk_blk_thru_regen.height_dim");
                int dof;
                Sketch.Status st = sk.GetStatus(out dof);
                if (st != Sketch.Status.WellConstrained || dof != 0)
                    throw new InvalidOperationException("sk_blk_thru_regen expected WellConstrained (dof=0), got " + st + " (dof=" + dof + ")");
                dims["width_dim"] = widthDim;
                dims["height_dim"] = heightDim;
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_BLK_THRU_REGEN");
            sketches.Add(new SketchRecord
            {
                Key = "sk_blk_thru_regen",
                Name = "SK_BLK_THRU_REGEN",
                Zone = "zone9",
                Role = "base_extrude_blk_thru_regen_parametric_rect",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 400.0,
                ExpectedCurveLengthMm = 80.0,
                ExpectedActiveCurveCount = 4,
                ExpectedReferenceCurveCount = 0
            });

            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, sk, seed, 0.0, 20.0, "BLK_THRU_REGEN", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_THRU_REGEN",
                Name = "BLK_THRU_REGEN",
                Zone = "zone9",
                SketchKey = "sk_blk_thru_regen",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 8000.0,
                ExpectedBboxMm = new double[] { 310.0, 105.0, 0.0, 330.0, 125.0, 20.0 }
            });
        }

        Point3d datThruOrigin = new Point3d(305.0, 115.0, 10.0);
        Vector3d datThruNormal = new Vector3d(1.0, 0.0, 0.0);
        Vector3d datThruX = new Vector3d(0.0, 1.0, 0.0);
        Vector3d datThruY = new Vector3d(0.0, 0.0, 1.0);
        Feature datThruFeature = CreateFixedDatumPlane(part, datThruOrigin, datThruNormal, datThruX, datThruY);
        datThruFeature.SetName("DAT_THRU_X");
        DatumPlaneFeature datThruPlaneFeat = datThruFeature as DatumPlaneFeature;
        DatumPlane datThru = datThruPlaneFeat == null ? null : datThruPlaneFeat.DatumPlane;
        if (datThru == null)
            throw new InvalidOperationException("Failed to extract DatumPlane from DAT_THRU_X");
        datumPlanes.Add(new DatumPlaneRecord
        {
            Key = "DAT_THRU_X",
            Feature = datThruFeature,
            Datum = datThru,
            Origin = datThruOrigin,
            Normal = datThruNormal,
            XAxis = datThruX,
            YAxis = datThruY
        });

        {
            Plane supportPlane = part.Planes.CreatePlane(PlaneTypes.MethodType.Coincident,
                PlaneTypes.AlternateType.One, datThruOrigin, datThruNormal, null, false, false,
                new NXObject[] { datThru });
            Sketch sk = CommitSketchOnPlane(part, supportPlane, datThruOrigin, datThruX);
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Point3d o = sk.Origin;
                Matrix3x3 m = sk.Orientation.Element;
                Vector3d ux = new Vector3d(m.Xx, m.Xy, m.Xz);
                Vector3d uy = new Vector3d(m.Yx, m.Yy, m.Yz);
                Vector3d un = new Vector3d(m.Zx, m.Zy, m.Zz);
                if (Dist3(o, datThruOrigin) > 1e-5 ||
                    Math.Abs(ux.X - datThruX.X) + Math.Abs(ux.Y - datThruX.Y) + Math.Abs(ux.Z - datThruX.Z) > 1e-5 ||
                    Math.Abs(un.X - datThruNormal.X) + Math.Abs(un.Y - datThruNormal.Y) + Math.Abs(un.Z - datThruNormal.Z) > 1e-5)
                    throw new InvalidOperationException("sk_thru_regen_hole orientation did not match DAT_THRU_X frame");

                Arc hole = part.Curves.CreateArc(o, ux, uy, 4.0, 0.0, 2.0 * Math.PI);
                sk.AddGeometry(hole, Sketch.InferConstraintsOption.InferNoConstraints);
                sk.CreateFixedConstraint(PointGeometry(hole, Sketch.ConstraintPointType.ArcCenter));
                sk.Update();
                curves["thru_regen_circle"] = hole;
                RequireCleanSolverStatus(sk, "sk_thru_regen_hole (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_THRU_REGEN_HOLE");
            sketches.Add(new SketchRecord
            {
                Key = "sk_thru_regen_hole",
                Name = "SK_THRU_REGEN_HOLE",
                Zone = "zone9",
                Role = "through_all_regeneration_hole_on_yz_datum",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 16.0 * Math.PI,
                ExpectedCurveLengthMm = 8.0 * Math.PI,
                ExpectedActiveCurveCount = 1,
                ExpectedReferenceCurveCount = 0
            });
        }

        // =========================================================================
        // Final Model Update, Invariant Verification, Save, and Manifest Output
        // =========================================================================
        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "t26_fixture_update");
        int updateErrors = session.UpdateManager.DoUpdate(mark);
        session.DeleteUndoMark(mark, "");
        if (updateErrors != 0)
            throw new InvalidOperationException("DoUpdate reported " + updateErrors + " errors");
        if (session.ActiveSketch != null)
            throw new InvalidOperationException("Expected no active sketch before save");
        if (part.PartUnits != BasePart.Units.Millimeters)
            throw new InvalidOperationException("Expected millimeter part");

        foreach (SketchRecord skRec in sketches)
            RequireCleanSolverStatus(skRec.Sketch, skRec.Key + " (post-DoUpdate)");

        Body[] allPartBodies = part.Bodies.ToArray();
        if (allPartBodies.Length != bodies.Count)
            throw new InvalidOperationException("Expected " + bodies.Count + " solid bodies, found " + allPartBodies.Length);

        foreach (BodyRecord bRec in bodies)
        {
            if (!bRec.Body.IsSolidBody)
                throw new InvalidOperationException("Expected solid body for " + bRec.Key);
            double vol = MeasureBodyVolume(part, bRec.Body);
            if (Math.Abs(vol - bRec.ExpectedVolumeMm3) > 1e-2)
                throw new InvalidOperationException("Body " + bRec.Key + " expected volume " + bRec.ExpectedVolumeMm3 + ", got " + vol);
            double[] bbox = MeasureBodyBbox(uf, bRec.Body);
            for (int i = 0; i < 6; i++)
                if (Math.Abs(bbox[i] - bRec.ExpectedBboxMm[i]) > 1e-4)
                    throw new InvalidOperationException("Body " + bRec.Key + " bbox[" + i + "] expected " + bRec.ExpectedBboxMm[i] + ", got " + bbox[i]);
        }

        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            if (saved.NumberUnsavedParts != 0)
                throw new InvalidOperationException("Could not save T26 fixture part");
        if (uf.Part.IsModified(part.Tag))
            throw new InvalidOperationException("Expected clean IsModified == false after save");

        string manifest = BuildManifestJson(part, session, uf, datumPlanes, sketches, bodies);
        File.WriteAllText(evidence, manifest, new UTF8Encoding(false));
    }

    private static SketchRecord CreateRectSketchRecord(Part part, Session session, string key, string name,
        string zone, string role, double x0, double y0, double width, double height, out Line bottomSeed)
    {
        Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
            new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
        Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
        Dictionary<string, SketchDimensionalConstraint> dims =
            new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
        bottomSeed = null;
        try
        {
            sk.Activate(Sketch.ViewReorient.False);
            Line[] rect = AddConstrainedRectangle(part, sk, x0, y0, width, height);
            sk.Update();
            bottomSeed = rect[0];
            curves["rect_bottom"] = rect[0];
            curves["rect_right"] = rect[1];
            curves["rect_top"] = rect[2];
            curves["rect_left"] = rect[3];
            RequireCleanSolverStatus(sk, key + " (active)");
        }
        finally { DeactivateIfActive(session, sk); }
        sk.SetName(name);
        return new SketchRecord
        {
            Key = key,
            Name = name,
            Zone = zone,
            Role = role,
            Sketch = sk,
            Curves = curves,
            Dims = dims,
            ExpectedAreaMm2 = width * height,
            ExpectedCurveLengthMm = 2.0 * (width + height),
            ExpectedActiveCurveCount = 4,
            ExpectedReferenceCurveCount = 0
        };
    }

    private static Line[] AddConstrainedRectangle(Part part, Sketch sketch,
        double x0, double y0, double width, double height)
    {
        double x1 = x0 + width;
        double y1 = y0 + height;
        Line bot = AddLine(part, sketch, new Point3d(x0, y0, 0.0), new Point3d(x1, y0, 0.0));
        Line rgt = AddLine(part, sketch, new Point3d(x1, y0, 0.0), new Point3d(x1, y1, 0.0));
        Line top = AddLine(part, sketch, new Point3d(x1, y1, 0.0), new Point3d(x0, y1, 0.0));
        Line lft = AddLine(part, sketch, new Point3d(x0, y1, 0.0), new Point3d(x0, y0, 0.0));

        sketch.CreateCoincidentConstraint(PointGeometry(bot, Sketch.ConstraintPointType.EndVertex),
            PointGeometry(rgt, Sketch.ConstraintPointType.StartVertex));
        sketch.CreateCoincidentConstraint(PointGeometry(rgt, Sketch.ConstraintPointType.EndVertex),
            PointGeometry(top, Sketch.ConstraintPointType.StartVertex));
        sketch.CreateCoincidentConstraint(PointGeometry(top, Sketch.ConstraintPointType.EndVertex),
            PointGeometry(lft, Sketch.ConstraintPointType.StartVertex));
        sketch.CreateCoincidentConstraint(PointGeometry(lft, Sketch.ConstraintPointType.EndVertex),
            PointGeometry(bot, Sketch.ConstraintPointType.StartVertex));
        sketch.CreateHorizontalConstraint(WholeCurveGeometry(bot));
        sketch.CreateHorizontalConstraint(WholeCurveGeometry(top));
        sketch.CreateVerticalConstraint(WholeCurveGeometry(rgt));
        sketch.CreateVerticalConstraint(WholeCurveGeometry(lft));
        sketch.CreateFixedConstraint(PointGeometry(bot, Sketch.ConstraintPointType.StartVertex));
        return new Line[] { bot, rgt, top, lft };
    }

    private static void CreateNativeExtrudeBlock(Part part, Sketch sketch, Line seedLine,
        double zStart, double zEnd, string bodyName, out Feature extrudeFeature, out Body body)
    {
        Section section = part.Sections.CreateSection(0.0095, 0.01, 0.5);
        CurveFeatureRule rule = part.ScRuleFactory.CreateRuleCurveFeature(new Feature[] { sketch.Feature });
        section.SetAllowedEntityTypes(Section.AllowTypes.OnlyCurves);
        section.SetAllowRefCrvs(false);
        section.AddToSection(new SelectionIntentRule[] { rule }, seedLine, null, null,
            seedLine.StartPoint, Section.Mode.Create, false);

        Direction dir = part.Directions.CreateDirection(sketch.Origin, new Vector3d(0.0, 0.0, 1.0),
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
            builder.Limits.StartExtend.Value.RightHandSide = zStart.ToString("R", CultureInfo.InvariantCulture);
            builder.Limits.EndExtend.Value.RightHandSide = zEnd.ToString("R", CultureInfo.InvariantCulture);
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
            throw new InvalidOperationException("Expected exactly 1 solid body for " + bodyName);
        body = createdBodies[0];
        body.SetName(bodyName);
    }

    private static Feature CreateFixedDatumPlane(Part part, Point3d origin, Vector3d normal,
        Vector3d xAxis, Vector3d yAxis)
    {
        Matrix3x3 orientation = new Matrix3x3();
        orientation.Xx = xAxis.X; orientation.Xy = xAxis.Y; orientation.Xz = xAxis.Z;
        orientation.Yx = yAxis.X; orientation.Yy = yAxis.Y; orientation.Yz = yAxis.Z;
        orientation.Zx = normal.X; orientation.Zy = normal.Y; orientation.Zz = normal.Z;

        DatumPlaneBuilder builder = part.Features.CreateDatumPlaneBuilder(null);
        try
        {
            Plane plane = builder.GetPlane();
            if (plane == null)
                throw new InvalidOperationException("DatumPlaneBuilder returned null Plane");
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

    private static Sketch CreateWorldSketch(Part part, Point3d origin, Vector3d normal, Vector3d xAxis)
    {
        Plane plane = part.Planes.CreatePlane(origin, normal, SmartObject.UpdateOption.WithinModeling);
        return CommitSketchOnPlane(part, plane, origin, xAxis);
    }

    private static Sketch CommitSketchOnPlane(Part part, Plane plane, Point3d origin, Vector3d xAxis)
    {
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

    private static Arc AddArc(Part part, Sketch sketch, Point3d center, double radius, double startRad, double endRad)
    {
        Arc arc = part.Curves.CreateArc(center, new Vector3d(1.0, 0.0, 0.0), new Vector3d(0.0, 1.0, 0.0),
            radius, startRad, endRad);
        sketch.AddGeometry(arc, Sketch.InferConstraintsOption.InferNoConstraints);
        return arc;
    }

    private static Spline AddOpenCubicSpline(UFSession uf, Sketch sketch, Point3d[] worldPoints)
    {
        UFCurve.PtSlopeCrvatr[] points = new UFCurve.PtSlopeCrvatr[worldPoints.Length];
        double[] lengths = new double[worldPoints.Length];
        double[] parameters = new double[worldPoints.Length];
        for (int i = 0; i < worldPoints.Length; i++)
        {
            if (i > 0) lengths[i] = lengths[i - 1] + Dist3(worldPoints[i - 1], worldPoints[i]);
            points[i] = new UFCurve.PtSlopeCrvatr
            {
                point = new double[] { worldPoints[i].X, worldPoints[i].Y, worldPoints[i].Z },
                slope_type = -1,
                slope = new double[3],
                crvatr_type = -1,
                crvatr = new double[3]
            };
        }
        double totalChord = lengths[lengths.Length - 1];
        for (int i = 0; i < parameters.Length; i++) parameters[i] = lengths[i] / totalChord;
        Tag splineTag;
        uf.Curve.CreateSplineThruPts(3, 0, points.Length, points, parameters, 1, out splineTag);
        Spline spline = NXObjectManager.Get(splineTag) as Spline;
        if (spline == null)
            throw new InvalidOperationException("CreateSplineThruPts did not return an NX Spline");
        sketch.AddGeometry(spline, Sketch.InferConstraintsOption.InferNoConstraints);
        return spline;
    }

    private static SketchDimensionalConstraint CreateLineSpanDim(Sketch sketch, Line line,
        Sketch.ConstraintType type, Point3d helpPoint, Expression expr,
        Sketch.DimensionOption option, string literalRhs)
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
        SketchDimensionalConstraint dim = sketch.CreateDimension(type, first, second, helpPoint, expr, option);
        if (dim == null)
            throw new InvalidOperationException("CreateDimension returned null");
        if (literalRhs != null)
        {
            if (dim.AssociatedExpression == null)
                throw new InvalidOperationException("Expected AssociatedExpression for driving dimension");
            dim.AssociatedExpression.RightHandSide = literalRhs;
        }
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

    private static void ConvertObjectsToReference(Part part, NXObject[] objects)
    {
        ConvertToFromReferenceBuilder builder = part.Sketches.CreateConvertToFromReferenceBuilder();
        try
        {
            builder.OutputState = ConvertToFromReferenceBuilder.OutputType.Reference;
            builder.SelectAllProjectFeatureCurves = false;
            foreach (NXObject item in objects)
                builder.InputObjects.Add(item);
            if (!builder.Validate())
                throw new InvalidOperationException("ConvertToFromReferenceBuilder.Validate returned false");
            builder.Commit();
        }
        finally
        {
            builder.Destroy();
        }
    }

    private static void RequireCurveStatus(UFSession uf, Sketch sketch, Curve curve,
        UFSket.ReferenceStatus expected, string role)
    {
        UFSket.ReferenceStatus actual;
        uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out actual);
        if (actual != expected)
            throw new InvalidOperationException("Curve " + role + " expected " + expected + ", got " + actual);
    }

    private static void RequireCleanSolverStatus(Sketch sketch, string label)
    {
        int dof;
        Sketch.Status status = sketch.GetStatus(out dof);
        if (status != Sketch.Status.UnderConstrained && status != Sketch.Status.WellConstrained)
            throw new InvalidOperationException("Expected UnderConstrained or WellConstrained for " + label +
                ", got " + status + " (dof=" + dof + ")");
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

    private static Point3d LocalPoint(Point3d origin, Vector3d ux, Vector3d uy, double u, double v)
    {
        return new Point3d(
            origin.X + u * ux.X + v * uy.X,
            origin.Y + u * ux.Y + v * uy.Y,
            origin.Z + u * ux.Z + v * uy.Z);
    }

    private static double Dist3(Point3d a, Point3d b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        double dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static void EvaluateCurveEndpoints(UFSession uf, Curve curve, out Point3d start, out Point3d end)
    {
        IntPtr eval = IntPtr.Zero;
        try
        {
            uf.Eval.Initialize2(curve.Tag, out eval);
            double[] limits = new double[2];
            uf.Eval.AskLimits(eval, limits);
            double[] p0 = new double[3];
            double[] p1 = new double[3];
            uf.Eval.Evaluate(eval, 0, limits[0], p0, new double[0]);
            uf.Eval.Evaluate(eval, 0, limits[1], p1, new double[0]);
            start = new Point3d(p0[0], p0[1], p0[2]);
            end = new Point3d(p1[0], p1[1], p1[2]);
        }
        finally
        {
            if (eval != IntPtr.Zero) uf.Eval.Free(eval);
        }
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
        List<DatumPlaneRecord> datumPlanes, List<SketchRecord> sketches, List<BodyRecord> bodies)
    {
        string build = session.GetEnvironmentVariableValue("NX_FULL_VERSION");
        if (String.IsNullOrWhiteSpace(build))
            build = FileVersionInfo.GetVersionInfo(typeof(Part).Assembly.Location).FileVersion;
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("{");
        sb.Append("  \"part\": ").Append(JsonString(part.FullPath)).AppendLine(",");
        sb.Append("  \"build\": ").Append(JsonString(build)).AppendLine(",");
        sb.Append("  \"modified_after_save\": ").Append(uf.Part.IsModified(part.Tag) ? "true" : "false").AppendLine(",");
        sb.AppendLine("  \"datum_planes\": {");
        for (int i = 0; i < datumPlanes.Count; i++)
        {
            DatumPlaneRecord d = datumPlanes[i];
            sb.Append("    ").Append(JsonString(d.Key)).Append(": {");
            sb.Append("\"name\": ").Append(JsonString(d.Feature.Name)).Append(", ");
            sb.Append("\"feature_journal_id\": ").Append(JsonString(d.Feature.JournalIdentifier)).Append(", ");
            sb.Append("\"feature_tag\": ").Append(JsonString(d.Feature.Tag.ToString())).Append(", ");
            sb.Append("\"datum_journal_id\": ").Append(JsonString(d.Datum.JournalIdentifier)).Append(", ");
            sb.Append("\"origin_mm\": ").Append(JsonNumberArray(new double[] { d.Origin.X, d.Origin.Y, d.Origin.Z })).Append(", ");
            sb.Append("\"normal_world\": ").Append(JsonNumberArray(new double[] { d.Normal.X, d.Normal.Y, d.Normal.Z })).Append(", ");
            sb.Append("\"x_axis_world\": ").Append(JsonNumberArray(new double[] { d.XAxis.X, d.XAxis.Y, d.XAxis.Z })).Append(", ");
            sb.Append("\"y_axis_world\": ").Append(JsonNumberArray(new double[] { d.YAxis.X, d.YAxis.Y, d.YAxis.Z }));
            sb.Append("}").Append(i + 1 < datumPlanes.Count ? "," : "").AppendLine();
        }
        sb.AppendLine("  },");
        sb.AppendLine("  \"bodies\": {");
        for (int i = 0; i < bodies.Count; i++)
        {
            BodyRecord b = bodies[i];
            double vol = MeasureBodyVolume(part, b.Body);
            double[] bbox = MeasureBodyBbox(uf, b.Body);
            sb.Append("    ").Append(JsonString(b.Key)).Append(": {");
            sb.Append("\"name\": ").Append(JsonString(b.Body.Name)).Append(", ");
            sb.Append("\"zone\": ").Append(JsonString(b.Zone)).Append(", ");
            sb.Append("\"sketch_key\": ").Append(JsonString(b.SketchKey)).Append(", ");
            sb.Append("\"feature_journal_id\": ").Append(JsonString(b.Feature.JournalIdentifier)).Append(", ");
            sb.Append("\"feature_tag\": ").Append(JsonString(b.Feature.Tag.ToString())).Append(", ");
            sb.Append("\"body_journal_id\": ").Append(JsonString(b.Body.JournalIdentifier)).Append(", ");
            sb.Append("\"body_tag\": ").Append(JsonString(b.Body.Tag.ToString())).Append(", ");
            sb.Append("\"is_solid\": ").Append(b.Body.IsSolidBody ? "true" : "false").Append(", ");
            sb.Append("\"volume_mm3\": ").Append(JsonFiniteNumber(vol, b.Key + ".volume")).Append(", ");
            sb.Append("\"expected_volume_mm3\": ").Append(JsonFiniteNumber(b.ExpectedVolumeMm3, b.Key + ".expected_volume")).Append(", ");
            sb.Append("\"bbox_mm\": ").Append(JsonNumberArray(bbox));
            sb.Append("}").Append(i + 1 < bodies.Count ? "," : "").AppendLine();
        }
        sb.AppendLine("  },");
        sb.AppendLine("  \"sketches\": {");
        for (int i = 0; i < sketches.Count; i++)
            AppendSketchManifest(sb, sketches[i], uf, i + 1 < sketches.Count);
        sb.AppendLine("  }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void AppendSketchManifest(StringBuilder sb, SketchRecord rec, UFSession uf, bool trailingComma)
    {
        Sketch sketch = rec.Sketch;
        int dof;
        Sketch.Status solverStatus = sketch.GetStatus(out dof);
        sb.Append("    ").Append(JsonString(rec.Key)).AppendLine(": {");
        sb.Append("      \"name\": ").Append(JsonString(sketch.Name)).AppendLine(",");
        sb.Append("      \"zone\": ").Append(JsonString(rec.Zone)).AppendLine(",");
        sb.Append("      \"role\": ").Append(JsonString(rec.Role)).AppendLine(",");
        sb.Append("      \"sketch_journal_id\": ").Append(JsonString(sketch.JournalIdentifier)).AppendLine(",");
        sb.Append("      \"sketch_tag\": ").Append(JsonString(sketch.Tag.ToString())).AppendLine(",");
        sb.Append("      \"feature_journal_id\": ").Append(JsonString(sketch.Feature.JournalIdentifier)).AppendLine(",");
        sb.Append("      \"feature_tag\": ").Append(JsonString(sketch.Feature.Tag.ToString())).AppendLine(",");
        sb.Append("      \"initial_solver_status\": ").Append(JsonString(solverStatus.ToString())).AppendLine(",");
        sb.Append("      \"initial_degrees_of_freedom\": ").Append(dof.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
        sb.Append("      \"expected_active_curve_count\": ").Append(rec.ExpectedActiveCurveCount.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
        sb.Append("      \"expected_reference_curve_count\": ").Append(rec.ExpectedReferenceCurveCount.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
        sb.Append("      \"expected_area_mm2\": ").Append(rec.ExpectedAreaMm2.HasValue ? JsonFiniteNumber(rec.ExpectedAreaMm2.Value, rec.Key + ".area") : "null").AppendLine(",");
        sb.Append("      \"expected_curve_length_mm\": ").Append(rec.ExpectedCurveLengthMm.HasValue ? JsonFiniteNumber(rec.ExpectedCurveLengthMm.Value, rec.Key + ".length") : "null").AppendLine(",");
        sb.AppendLine("      \"curves\": {");
        int cIdx = 0;
        foreach (KeyValuePair<string, Curve> entry in rec.Curves)
        {
            UFSket.ReferenceStatus status;
            uf.Sket.AskReferenceStatus(sketch.Tag, entry.Value.Tag, out status);
            sb.Append("        ").Append(JsonString(entry.Key)).Append(": {");
            sb.Append("\"journal_id\": ").Append(JsonString(entry.Value.JournalIdentifier)).Append(", ");
            sb.Append("\"tag\": ").Append(JsonString(entry.Value.Tag.ToString())).Append(", ");
            sb.Append("\"object_type\": ").Append(JsonString(entry.Value.GetType().Name)).Append(", ");
            sb.Append("\"reference_status\": ").Append(JsonString(status.ToString())).Append(", ");
            sb.Append("\"length_mm\": ").Append(JsonFiniteNumber(entry.Value.GetLength(), rec.Key + "." + entry.Key));
            sb.Append("}").Append(++cIdx < rec.Curves.Count ? "," : "").AppendLine();
        }
        sb.AppendLine("      },");
        sb.AppendLine("      \"constraints\": {");
        int dIdx = 0;
        foreach (KeyValuePair<string, SketchDimensionalConstraint> entry in rec.Dims)
        {
            SketchDimensionalConstraint c = entry.Value;
            Dimension assocDim = c.AssociatedDimension;
            Expression expr = c.AssociatedExpression;
            sb.Append("        ").Append(JsonString(entry.Key)).Append(": {");
            sb.Append("\"journal_id\": ").Append(JsonString(c.JournalIdentifier)).Append(", ");
            sb.Append("\"tag\": ").Append(JsonString(c.Tag.ToString())).Append(", ");
            sb.Append("\"constraint_type\": ").Append(JsonString(c.ConstraintType.ToString())).Append(", ");
            sb.Append("\"dimension_state\": ").Append(JsonString(c.DimensionState.ToString())).Append(", ");
            sb.Append("\"computed_size\": ").Append(assocDim == null ? "null" : JsonFiniteNumber(assocDim.ComputedSize, rec.Key + "." + entry.Key + ".computed")).Append(", ");
            sb.Append("\"expression_name\": ").Append(expr == null ? "null" : JsonString(expr.Name)).Append(", ");
            sb.Append("\"expression_unit\": ").Append(expr == null || expr.Units == null ? "null" : JsonString(expr.Units.Abbreviation)).Append(", ");
            sb.Append("\"expression_rhs\": ").Append(expr == null ? "null" : JsonString(expr.RightHandSide)).Append(", ");
            sb.Append("\"expression_value\": ").Append(expr == null ? "null" : JsonFiniteNumber(expr.Value, rec.Key + "." + entry.Key + ".value"));
            sb.Append("}").Append(++dIdx < rec.Dims.Count ? "," : "").AppendLine();
        }
        sb.AppendLine("      }");
        sb.Append("    }").Append(trailingComma ? "," : "").AppendLine();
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
        foreach (char c in value)
        {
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
