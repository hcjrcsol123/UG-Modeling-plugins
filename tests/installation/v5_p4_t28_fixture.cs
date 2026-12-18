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

public static class T28Fixture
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
        internal double? ExpectedRevolve180AreaMm2;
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
        string rawOutput = Environment.GetEnvironmentVariable("UG11_T28_PRT");
        string rawEvidence = Environment.GetEnvironmentVariable("UG11_T28_FIXTURE_EVIDENCE");
        if (String.IsNullOrWhiteSpace(rawOutput) || String.IsNullOrWhiteSpace(rawEvidence))
            throw new InvalidOperationException("UG11_T28_PRT and UG11_T28_FIXTURE_EVIDENCE must be set");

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
        // Zone 0 (X in [-200, -180], Y in [-200, -180], Z in [0, 20]): Bystander
        // =========================================================================
        {
            Line seed;
            SketchRecord skRec = CreateRectSketchRecord(part, session, "sk_blk_bystander", "SK_BLK_BYSTANDER",
                "zone0", "base_extrude_blk_bystander", -200.0, -200.0, 20.0, 20.0, out seed);
            sketches.Add(skRec);
            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, skRec.Sketch, seed, 0.0, 20.0, "BLK_BYSTANDER", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_BYSTANDER",
                Name = "BLK_BYSTANDER",
                Zone = "zone0",
                SketchKey = "sk_blk_bystander",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 8000.0,
                ExpectedBboxMm = new double[] { -200.0, -200.0, 0.0, -180.0, -180.0, 20.0 }
            });
        }

        // =========================================================================
        // Zone 1 (X in [0, 140], Y in [0, 10]): Cross-Zero & Negative-Span + Ref Curve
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
                Line[] rect = AddConstrainedRectangle(part, sk, 20.0, 0.0, 10.0, 10.0);
                curves["rect_bottom"] = rect[0];
                curves["rect_right"] = rect[1];
                curves["rect_top"] = rect[2];
                curves["rect_left"] = rect[3];

                Line diagRef = AddLine(part, sk, new Point3d(20.0, 0.0, 0.0), new Point3d(30.0, 10.0, 0.0));
                ConvertObjectsToReference(part, new NXObject[] { diagRef });
                sk.Update();
                curves["diag_ref"] = diagRef;

                RequireCurveStatus(uf, sk, rect[0], UFSket.ReferenceStatus.Active, "sk_z1_basic.rect_bottom");
                RequireCurveStatus(uf, sk, rect[1], UFSket.ReferenceStatus.Active, "sk_z1_basic.rect_right");
                RequireCurveStatus(uf, sk, rect[2], UFSket.ReferenceStatus.Active, "sk_z1_basic.rect_top");
                RequireCurveStatus(uf, sk, rect[3], UFSket.ReferenceStatus.Active, "sk_z1_basic.rect_left");
                RequireCurveStatus(uf, sk, diagRef, UFSket.ReferenceStatus.Reference, "sk_z1_basic.diag_ref");
                RequireCleanSolverStatus(sk, "sk_z1_basic (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_Z1_BASIC");
            sketches.Add(new SketchRecord
            {
                Key = "sk_z1_basic",
                Name = "SK_Z1_BASIC",
                Zone = "zone1",
                Role = "cross_zero_positive_span_with_reference_diagonal",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 100.0,
                ExpectedCurveLengthMm = 40.0,
                ExpectedActiveCurveCount = 4,
                ExpectedReferenceCurveCount = 1
            });
        }

        {
            Line unusedSeed;
            sketches.Add(CreateRectSketchRecord(part, session, "sk_z1_neg", "SK_Z1_NEG",
                "zone1", "negative_span_shifted_rect", 120.0, 0.0, 10.0, 10.0, out unusedSeed));
        }

        // =========================================================================
        // Zone 2 (Axis X=200, Rect X in [220, 230], Y in [0, 12]): Driving-Dim Parametric Edit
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
                Line[] rect = AddConstrainedRectangle(part, sk, 220.0, 0.0, 10.0, 12.0);
                curves["rect_bottom"] = rect[0];
                curves["rect_right"] = rect[1];
                curves["rect_top"] = rect[2];
                curves["rect_left"] = rect[3];

                SketchDimensionalConstraint widthDim = CreateLineSpanDim(sk, rect[0],
                    Sketch.ConstraintType.HorizontalDim, new Point3d(225.0, -3.0, 0.0), null,
                    Sketch.DimensionOption.CreateAsDriving, "10");
                SketchDimensionalConstraint heightDim = CreateLineSpanDim(sk, rect[3],
                    Sketch.ConstraintType.VerticalDim, new Point3d(217.0, 6.0, 0.0), null,
                    Sketch.DimensionOption.CreateAsDriving, "12");
                sk.Update();

                AssertDrivingMmDim(widthDim, 10.0, "sk_z2_param.width_dim");
                AssertDrivingMmDim(heightDim, 12.0, "sk_z2_param.height_dim");
                int dof;
                Sketch.Status st = sk.GetStatus(out dof);
                if (st != Sketch.Status.WellConstrained || dof != 0)
                    throw new InvalidOperationException("sk_z2_param expected WellConstrained (dof=0), got " + st + " (dof=" + dof + ")");
                dims["width_dim"] = widthDim;
                dims["height_dim"] = heightDim;
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_Z2_PARAM");
            sketches.Add(new SketchRecord
            {
                Key = "sk_z2_param",
                Name = "SK_Z2_PARAM",
                Zone = "zone2",
                Role = "parametric_driving_width_revolve_regen",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 120.0,
                ExpectedCurveLengthMm = 44.0,
                ExpectedActiveCurveCount = 4,
                ExpectedReferenceCurveCount = 0
            });
        }

        // =========================================================================
        // Zone 3 (Axes X=360 & X=500, Y in [0, 20]): Inner Loop & Multi-Region Dual-Body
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
                Line[] outer = AddConstrainedRectangle(part, sk, 380.0, 0.0, 20.0, 20.0);
                Line[] inner = AddConstrainedRectangle(part, sk, 385.0, 5.0, 10.0, 10.0);
                sk.Update();
                curves["outer_bottom"] = outer[0];
                curves["outer_right"] = outer[1];
                curves["outer_top"] = outer[2];
                curves["outer_left"] = outer[3];
                curves["inner_bottom"] = inner[0];
                curves["inner_right"] = inner[1];
                curves["inner_top"] = inner[2];
                curves["inner_left"] = inner[3];
                RequireCleanSolverStatus(sk, "sk_z3_inner (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_Z3_INNER");
            sketches.Add(new SketchRecord
            {
                Key = "sk_z3_inner",
                Name = "SK_Z3_INNER",
                Zone = "zone3",
                Role = "inner_loop_hollow_ring_solid",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 300.0,
                ExpectedCurveLengthMm = 120.0,
                ExpectedActiveCurveCount = 8,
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
                Line[] rectA = AddConstrainedRectangle(part, sk, 520.0, 0.0, 8.0, 10.0);
                Line[] rectB = AddConstrainedRectangle(part, sk, 536.0, 0.0, 8.0, 10.0);
                sk.Update();
                curves["rect_a_bottom"] = rectA[0];
                curves["rect_a_right"] = rectA[1];
                curves["rect_a_top"] = rectA[2];
                curves["rect_a_left"] = rectA[3];
                curves["rect_b_bottom"] = rectB[0];
                curves["rect_b_right"] = rectB[1];
                curves["rect_b_top"] = rectB[2];
                curves["rect_b_left"] = rectB[3];
                RequireCleanSolverStatus(sk, "sk_z3_multi (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_Z3_MULTI");
            sketches.Add(new SketchRecord
            {
                Key = "sk_z3_multi",
                Name = "SK_Z3_MULTI",
                Zone = "zone3",
                Role = "multi_region_disjoint_dual_solid",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 160.0,
                ExpectedCurveLengthMm = 72.0,
                ExpectedActiveCurveCount = 8,
                ExpectedReferenceCurveCount = 0
            });
        }

        // =========================================================================
        // Zone 4 (Y around 200): 360 Circular Torus, 360 Elliptical Torus, Axis-Touching Cone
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
                Arc circle = AddArc(part, sk, new Point3d(30.0, 200.0, 0.0), 5.0, 0.0, 2.0 * Math.PI);
                sk.CreateFixedConstraint(PointGeometry(circle, Sketch.ConstraintPointType.ArcCenter));
                sk.Update();
                curves["torus_circle"] = circle;
                RequireCleanSolverStatus(sk, "sk_z4_torus_circ (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_Z4_TORUS_CIRC");
            sketches.Add(new SketchRecord
            {
                Key = "sk_z4_torus_circ",
                Name = "SK_Z4_TORUS_CIRC",
                Zone = "zone4",
                Role = "full_360_circular_torus_zero_edges",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 25.0 * Math.PI,
                ExpectedCurveLengthMm = 10.0 * Math.PI,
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
            double ellipseLen = 0.0;
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Ellipse ellipse = part.Curves.CreateEllipse(
                    new Point3d(170.0, 200.0, 0.0),
                    new Vector3d(1.0, 0.0, 0.0),
                    new Vector3d(0.0, 1.0, 0.0),
                    6.0, 4.0, 0.0, 2.0 * Math.PI);
                sk.AddGeometry(ellipse, Sketch.InferConstraintsOption.InferNoConstraints);
                sk.Update();
                ellipseLen = ellipse.GetLength();
                if (Double.IsNaN(ellipseLen) || Double.IsInfinity(ellipseLen) || ellipseLen <= 0.0)
                    throw new InvalidOperationException("sk_z4_torus_ellip returned invalid curve length");
                curves["torus_ellipse"] = ellipse;
                RequireCleanSolverStatus(sk, "sk_z4_torus_ellip (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_Z4_TORUS_ELLIP");
            sketches.Add(new SketchRecord
            {
                Key = "sk_z4_torus_ellip",
                Name = "SK_Z4_TORUS_ELLIP",
                Zone = "zone4",
                Role = "full_360_elliptical_torus_zero_edges",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 24.0 * Math.PI,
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
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Point3d p0 = new Point3d(240.0, 200.0, 0.0);
                Point3d p1 = new Point3d(250.0, 200.0, 0.0);
                Point3d p2 = new Point3d(240.0, 220.0, 0.0);
                Line baseLine = AddLine(part, sk, p0, p1);
                Line hypLine = AddLine(part, sk, p1, p2);
                Line axisLine = AddLine(part, sk, p2, p0);
                sk.CreateCoincidentConstraint(PointGeometry(baseLine, Sketch.ConstraintPointType.EndVertex),
                    PointGeometry(hypLine, Sketch.ConstraintPointType.StartVertex));
                sk.CreateCoincidentConstraint(PointGeometry(hypLine, Sketch.ConstraintPointType.EndVertex),
                    PointGeometry(axisLine, Sketch.ConstraintPointType.StartVertex));
                sk.CreateCoincidentConstraint(PointGeometry(axisLine, Sketch.ConstraintPointType.EndVertex),
                    PointGeometry(baseLine, Sketch.ConstraintPointType.StartVertex));
                sk.CreateHorizontalConstraint(WholeCurveGeometry(baseLine));
                sk.CreateVerticalConstraint(WholeCurveGeometry(axisLine));
                sk.CreateFixedConstraint(PointGeometry(baseLine, Sketch.ConstraintPointType.StartVertex));
                sk.Update();
                curves["cone_base"] = baseLine;
                curves["cone_hypotenuse"] = hypLine;
                curves["cone_axis_leg"] = axisLine;
                RequireCleanSolverStatus(sk, "sk_z4_cone (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_Z4_CONE");
            sketches.Add(new SketchRecord
            {
                Key = "sk_z4_cone",
                Name = "SK_Z4_CONE",
                Zone = "zone4",
                Role = "axis_touching_right_triangle_cone_360",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 100.0,
                ExpectedCurveLengthMm = 30.0 + 10.0 * Math.Sqrt(5.0),
                ExpectedActiveCurveCount = 3,
                ExpectedReferenceCurveCount = 0
            });
        }

        // =========================================================================
        // Zone 5 (Y around 400): Open Line+Arc Sheet, Mixed Dual Sheet, Open Cubic Spline Sheet
        // =========================================================================
        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            double expectedOpenLen = 10.0 + 2.5 * Math.PI;
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Line seg1 = AddLine(part, sk, new Point3d(15.0, 400.0, 0.0), new Point3d(15.0, 410.0, 0.0));
                Arc tangentArc = AddArc(part, sk, new Point3d(20.0, 410.0, 0.0), 5.0, 0.5 * Math.PI, Math.PI);
                sk.Update();

                Point3d arcStart, arcEnd;
                EvaluateCurveEndpoints(uf, tangentArc, out arcStart, out arcEnd);
                if (Dist3(arcStart, new Point3d(20.0, 415.0, 0.0)) > 1e-6 ||
                    Dist3(arcEnd, new Point3d(15.0, 410.0, 0.0)) > 1e-6)
                    throw new InvalidOperationException("sk_z5_sheet_open arc endpoints did not connect cleanly");
                double actualLen = seg1.GetLength() + tangentArc.GetLength();
                if (Math.Abs(actualLen - expectedOpenLen) > 1e-5)
                    throw new InvalidOperationException("sk_z5_sheet_open expected length " + expectedOpenLen + ", got " + actualLen);

                curves["open_line"] = seg1;
                curves["open_tangent_arc"] = tangentArc;
                RequireCleanSolverStatus(sk, "sk_z5_sheet_open (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_Z5_SHEET_OPEN");
            sketches.Add(new SketchRecord
            {
                Key = "sk_z5_sheet_open",
                Name = "SK_Z5_SHEET_OPEN",
                Zone = "zone5",
                Role = "sheet_open_line_and_tangent_arc",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = null,
                ExpectedCurveLengthMm = expectedOpenLen,
                ExpectedActiveCurveCount = 2,
                ExpectedReferenceCurveCount = 0
            });
        }

        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            double expectedMixedLen = 10.0 + 6.0 * Math.PI;
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Line openSeg = AddLine(part, sk, new Point3d(115.0, 400.0, 0.0), new Point3d(115.0, 410.0, 0.0));
                Arc closedCircle = AddArc(part, sk, new Point3d(130.0, 405.0, 0.0), 3.0, 0.0, 2.0 * Math.PI);
                sk.CreateFixedConstraint(PointGeometry(closedCircle, Sketch.ConstraintPointType.ArcCenter));
                sk.Update();
                double actualLen = openSeg.GetLength() + closedCircle.GetLength();
                if (Math.Abs(actualLen - expectedMixedLen) > 1e-5)
                    throw new InvalidOperationException("sk_z5_sheet_mixed expected length " + expectedMixedLen + ", got " + actualLen);
                curves["open_line"] = openSeg;
                curves["closed_circle"] = closedCircle;
                RequireCleanSolverStatus(sk, "sk_z5_sheet_mixed (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_Z5_SHEET_MIXED");
            sketches.Add(new SketchRecord
            {
                Key = "sk_z5_sheet_mixed",
                Name = "SK_Z5_SHEET_MIXED",
                Zone = "zone5",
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

        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            double splineLen = 0.0;
            double splineRevolve180Area = 0.0;
            Point3d[] splinePts = new Point3d[]
            {
                new Point3d(235.0, 400.0, 0.0),
                new Point3d(240.0, 405.0, 0.0),
                new Point3d(238.0, 412.0, 0.0),
                new Point3d(242.0, 418.0, 0.0)
            };
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Spline spline = AddOpenCubicSpline(uf, sk, splinePts);
                sk.Update();
                Point3d spStart, spEnd;
                EvaluateCurveEndpoints(uf, spline, out spStart, out spEnd);
                if (Dist3(spStart, splinePts[0]) > 1e-5 || Dist3(spEnd, splinePts[splinePts.Length - 1]) > 1e-5)
                    throw new InvalidOperationException("sk_z5_sheet_spline endpoints did not match interpolation endpoints");
                splineLen = spline.GetLength();
                if (Double.IsNaN(splineLen) || Double.IsInfinity(splineLen) || splineLen <= 20.0)
                    throw new InvalidOperationException("sk_z5_sheet_spline returned invalid length " + splineLen);
                splineRevolve180Area = ComputeRevolve180AreaMm2(uf, spline, 220.0);
                if (Double.IsNaN(splineRevolve180Area) || Double.IsInfinity(splineRevolve180Area) || splineRevolve180Area <= 500.0)
                    throw new InvalidOperationException("sk_z5_sheet_spline returned invalid revolve 180 area " + splineRevolve180Area);
                curves["open_spline"] = spline;
                RequireCleanSolverStatus(sk, "sk_z5_sheet_spline (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_Z5_SHEET_SPLINE");
            sketches.Add(new SketchRecord
            {
                Key = "sk_z5_sheet_spline",
                Name = "SK_Z5_SHEET_SPLINE",
                Zone = "zone5",
                Role = "sheet_open_cubic_spline",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = null,
                ExpectedCurveLengthMm = splineLen,
                ExpectedRevolve180AreaMm2 = splineRevolve180Area,
                ExpectedActiveCurveCount = 1,
                ExpectedReferenceCurveCount = 0
            });
        }

        // =========================================================================
        // Zone 6 (Y around 600): 30-deg Inclined Datum Plane + Coplanar Sketch
        // =========================================================================
        double rad30 = 30.0 * Math.PI / 180.0;
        Point3d datOrigin = new Point3d(0.0, 600.0, 10.0);
        Vector3d datX = new Vector3d(1.0, 0.0, 0.0);
        Vector3d datY = new Vector3d(0.0, Math.Cos(rad30), Math.Sin(rad30));
        Vector3d datNormal = new Vector3d(0.0, -Math.Sin(rad30), Math.Cos(rad30));

        Feature datInclinedFeature = CreateFixedDatumPlane(part, datOrigin, datNormal, datX, datY);
        datInclinedFeature.SetName("DP_Z6_INCLINED");
        DatumPlaneFeature datPlaneFeat = datInclinedFeature as DatumPlaneFeature;
        DatumPlane datInclined = datPlaneFeat == null ? null : datPlaneFeat.DatumPlane;
        if (datInclined == null)
            throw new InvalidOperationException("Failed to extract DatumPlane from DP_Z6_INCLINED");
        datumPlanes.Add(new DatumPlaneRecord
        {
            Key = "DP_Z6_INCLINED",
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
                    throw new InvalidOperationException("sk_z6_inclined orientation did not match DP_Z6_INCLINED frame");

                Point3d p0 = LocalPoint(o, ux, uy, 20.0, 0.0);
                Point3d p1 = LocalPoint(o, ux, uy, 30.0, 0.0);
                Point3d p2 = LocalPoint(o, ux, uy, 30.0, 10.0);
                Point3d p3 = LocalPoint(o, ux, uy, 20.0, 10.0);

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
                RequireCleanSolverStatus(sk, "sk_z6_inclined (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_Z6_INCLINED");
            sketches.Add(new SketchRecord
            {
                Key = "sk_z6_inclined",
                Name = "SK_Z6_INCLINED",
                Zone = "zone6",
                Role = "inclined_30deg_datum_sketch_coplanar_and_offplane_axis",
                Sketch = sk,
                Curves = curves,
                Dims = dims,
                ExpectedAreaMm2 = 100.0,
                ExpectedCurveLengthMm = 40.0,
                ExpectedActiveCurveCount = 4,
                ExpectedReferenceCurveCount = 0
            });
        }

        // =========================================================================
        // Zone 7 (Y around 800): Boolean Unite, Subtract, and 1->2 Split Subtract
        // =========================================================================
        {
            Line seed;
            SketchRecord skRec = CreateRectSketchRecord(part, session, "sk_blk_z7_unite", "SK_BLK_Z7_UNITE",
                "zone7", "base_extrude_blk_z7_unite", -20.0, 780.0, 60.0, 40.0, out seed);
            sketches.Add(skRec);
            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, skRec.Sketch, seed, -30.0, 0.0, "BLK_Z7_UNITE", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_Z7_UNITE",
                Name = "BLK_Z7_UNITE",
                Zone = "zone7",
                SketchKey = "sk_blk_z7_unite",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 72000.0,
                ExpectedBboxMm = new double[] { -20.0, 780.0, -30.0, 40.0, 820.0, 0.0 }
            });
        }

        {
            Line unusedSeed;
            sketches.Add(CreateRectSketchRecord(part, session, "sk_z7_unite", "SK_Z7_UNITE",
                "zone7", "boolean_finite_unite_revolve", 15.0, 795.0, 10.0, 10.0, out unusedSeed));
        }

        {
            Line seed;
            SketchRecord skRec = CreateRectSketchRecord(part, session, "sk_blk_z7_sub", "SK_BLK_Z7_SUB",
                "zone7", "base_extrude_blk_z7_sub", 180.0, 780.0, 60.0, 40.0, out seed);
            sketches.Add(skRec);
            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, skRec.Sketch, seed, -30.0, 0.0, "BLK_Z7_SUB", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_Z7_SUB",
                Name = "BLK_Z7_SUB",
                Zone = "zone7",
                SketchKey = "sk_blk_z7_sub",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 72000.0,
                ExpectedBboxMm = new double[] { 180.0, 780.0, -30.0, 240.0, 820.0, 0.0 }
            });
        }

        {
            Line unusedSeed;
            sketches.Add(CreateRectSketchRecord(part, session, "sk_z7_sub", "SK_Z7_SUB",
                "zone7", "boolean_finite_subtract_revolve", 215.0, 795.0, 10.0, 10.0, out unusedSeed));
        }

        {
            Line seed;
            SketchRecord skRec = CreateRectSketchRecord(part, session, "sk_blk_z7_split", "SK_BLK_Z7_SPLIT",
                "zone7", "base_extrude_blk_z7_split", 418.0, 760.0, 4.0, 80.0, out seed);
            sketches.Add(skRec);
            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, skRec.Sketch, seed, -10.0, -2.0, "BLK_Z7_SPLIT", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_Z7_SPLIT",
                Name = "BLK_Z7_SPLIT",
                Zone = "zone7",
                SketchKey = "sk_blk_z7_split",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 2560.0,
                ExpectedBboxMm = new double[] { 418.0, 760.0, -10.0, 422.0, 840.0, -2.0 }
            });
        }

        {
            Line unusedSeed;
            sketches.Add(CreateRectSketchRecord(part, session, "sk_z7_split", "SK_Z7_SPLIT",
                "zone7", "boolean_split_body_subtract_revolve", 410.0, 795.0, 25.0, 10.0, out unusedSeed));
        }

        // =========================================================================
        // Zone 8 (X in [0, 60], Y in [1000, 1060], Z in [0, 30]): BLK_Z8_M4
        // =========================================================================
        {
            Line seed;
            SketchRecord skRec = CreateRectSketchRecord(part, session, "sk_blk_z8_m4", "SK_BLK_Z8_M4",
                "zone8", "base_extrude_blk_z8_m4", 0.0, 1000.0, 60.0, 60.0, out seed);
            sketches.Add(skRec);
            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, skRec.Sketch, seed, 0.0, 30.0, "BLK_Z8_M4", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_Z8_M4",
                Name = "BLK_Z8_M4",
                Zone = "zone8",
                SketchKey = "sk_blk_z8_m4",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 108000.0,
                ExpectedBboxMm = new double[] { 0.0, 1000.0, 0.0, 60.0, 1060.0, 30.0 }
            });
        }

        // =========================================================================
        // Zone 9 (Y around 1200): Atomic Rollbacks, Post-Reopen, and Invalid Negatives
        // =========================================================================
        {
            Line unusedSeed;
            sketches.Add(CreateRectSketchRecord(part, session, "sk_z9_cross", "SK_Z9_CROSS",
                "zone9", "rollback_axis_crossing_rect", -10.0, 1200.0, 20.0, 10.0, out unusedSeed));
        }

        {
            Line seed;
            SketchRecord skRec = CreateRectSketchRecord(part, session, "sk_blk_z9_miss", "SK_BLK_Z9_MISS",
                "zone9", "base_extrude_blk_z9_miss", 140.0, 1180.0, 40.0, 40.0, out seed);
            sketches.Add(skRec);
            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, skRec.Sketch, seed, -20.0, 0.0, "BLK_Z9_MISS", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_Z9_MISS",
                Name = "BLK_Z9_MISS",
                Zone = "zone9",
                SketchKey = "sk_blk_z9_miss",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 32000.0,
                ExpectedBboxMm = new double[] { 140.0, 1180.0, -20.0, 180.0, 1220.0, 0.0 }
            });
        }

        {
            Line unusedSeed;
            sketches.Add(CreateRectSketchRecord(part, session, "sk_z9_miss", "SK_Z9_MISS",
                "zone9", "rollback_subtract_miss_rect", 175.0, 1240.0, 10.0, 10.0, out unusedSeed));
        }

        {
            Line seed;
            SketchRecord skRec = CreateRectSketchRecord(part, session, "sk_blk_z9_swallow", "SK_BLK_Z9_SWALLOW",
                "zone9", "base_extrude_blk_z9_swallow", 338.0, 1198.0, 6.0, 6.0, out seed);
            sketches.Add(skRec);
            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, skRec.Sketch, seed, -8.0, -2.0, "BLK_Z9_SWALLOW", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_Z9_SWALLOW",
                Name = "BLK_Z9_SWALLOW",
                Zone = "zone9",
                SketchKey = "sk_blk_z9_swallow",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 216.0,
                ExpectedBboxMm = new double[] { 338.0, 1198.0, -8.0, 344.0, 1204.0, -2.0 }
            });
        }

        {
            Line unusedSeed;
            sketches.Add(CreateRectSketchRecord(part, session, "sk_z9_swallow", "SK_Z9_SWALLOW",
                "zone9", "rollback_subtract_swallow_rect", 330.0, 1190.0, 30.0, 22.0, out unusedSeed));
        }

        {
            Line seed;
            SketchRecord skRec = CreateRectSketchRecord(part, session, "sk_blk_z9_bury", "SK_BLK_Z9_BURY",
                "zone9", "base_extrude_blk_z9_bury", 460.0, 1170.0, 80.0, 60.0, out seed);
            sketches.Add(skRec);
            Feature feat;
            Body body;
            CreateNativeExtrudeBlock(part, skRec.Sketch, seed, -40.0, 20.0, "BLK_Z9_BURY", out feat, out body);
            bodies.Add(new BodyRecord
            {
                Key = "BLK_Z9_BURY",
                Name = "BLK_Z9_BURY",
                Zone = "zone9",
                SketchKey = "sk_blk_z9_bury",
                Feature = feat,
                Body = body,
                ExpectedVolumeMm3 = 288000.0,
                ExpectedBboxMm = new double[] { 460.0, 1170.0, -40.0, 540.0, 1230.0, 20.0 }
            });
        }

        {
            Line unusedSeed;
            sketches.Add(CreateRectSketchRecord(part, session, "sk_z9_bury", "SK_Z9_BURY",
                "zone9", "rollback_buried_unite_no_effect", 495.0, 1195.0, 10.0, 10.0, out unusedSeed));
            sketches.Add(CreateRectSketchRecord(part, session, "sk_postreopen", "SK_POSTREOPEN",
                "zone9", "post_reopen_revolve_and_stale_plan", 660.0, 1200.0, 10.0, 10.0, out unusedSeed));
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
                Line bLeft = AddLine(part, sk, new Point3d(720.0, 1200.0, 0.0), new Point3d(727.0, 1200.0, 0.0));
                Line bRight = AddLine(part, sk, new Point3d(727.0, 1200.0, 0.0), new Point3d(734.0, 1200.0, 0.0));
                Line bStem = AddLine(part, sk, new Point3d(727.0, 1200.0, 0.0), new Point3d(727.0, 1207.0, 0.0));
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
                Zone = "zone9",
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
                Line[] rect = AddConstrainedRectangle(part, sk, 750.0, 1200.0, 10.0, 10.0);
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
                Zone = "zone9",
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

        // =========================================================================
        // Final Model Update, Invariant Verification, Save, and Manifest Output
        // =========================================================================
        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "t28_fixture_update");
        int updateErrors = session.UpdateManager.DoUpdate(mark);
        session.DeleteUndoMark(mark, "");
        if (updateErrors != 0)
            throw new InvalidOperationException("DoUpdate reported " + updateErrors + " errors");
        if (session.ActiveSketch != null)
            throw new InvalidOperationException("Expected no active sketch before save");
        if (part.PartUnits != BasePart.Units.Millimeters)
            throw new InvalidOperationException("Expected millimeter part");

        for (int i = 0; i < sketches.Count; i++)
            RequireCleanSolverStatus(sketches[i].Sketch, sketches[i].Key + " (post-DoUpdate)");

        Body[] allPartBodies = part.Bodies.ToArray();
        if (allPartBodies.Length != bodies.Count)
            throw new InvalidOperationException("Expected " + bodies.Count + " solid bodies, found " + allPartBodies.Length);

        for (int i = 0; i < bodies.Count; i++)
        {
            BodyRecord bRec = bodies[i];
            if (!bRec.Body.IsSolidBody)
                throw new InvalidOperationException("Expected solid body for " + bRec.Key);
            double vol = MeasureBodyVolume(part, bRec.Body);
            if (Math.Abs(vol - bRec.ExpectedVolumeMm3) > 1e-2)
                throw new InvalidOperationException("Body " + bRec.Key + " expected volume " + bRec.ExpectedVolumeMm3 + ", got " + vol);
            double[] bbox = MeasureBodyBbox(uf, bRec.Body);
            for (int j = 0; j < 6; j++)
                if (Math.Abs(bbox[j] - bRec.ExpectedBboxMm[j]) > 1e-4)
                    throw new InvalidOperationException("Body " + bRec.Key + " bbox[" + j + "] expected " + bRec.ExpectedBboxMm[j] + ", got " + bbox[j]);
        }

        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            if (saved.NumberUnsavedParts != 0)
                throw new InvalidOperationException("Could not save T28 fixture part");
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
            for (int i = 0; i < objects.Length; i++)
                builder.InputObjects.Add(objects[i]);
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

    private static double ComputeRevolve180AreaMm2(UFSession uf, Curve curve, double axisX)
    {
        IntPtr eval = IntPtr.Zero;
        try
        {
            uf.Eval.Initialize2(curve.Tag, out eval);
            double[] limits = new double[2];
            uf.Eval.AskLimits(eval, limits);
            double t0 = limits[0];
            double t1 = limits[1];
            if (Double.IsNaN(t0) || Double.IsInfinity(t0) || Double.IsNaN(t1) || Double.IsInfinity(t1) || t1 <= t0)
                throw new InvalidOperationException("Invalid curve parameter limits for revolve area integral");

            const int intervals = 2000;
            double dt = (t1 - t0) / intervals;
            double[] pt = new double[3];
            double[] deriv = new double[3];
            double sum = 0.0;
            for (int i = 0; i <= intervals; i++)
            {
                double t = i == intervals ? t1 : t0 + dt * i;
                uf.Eval.Evaluate(eval, 1, t, pt, deriv);
                double r = Math.Abs(pt[0] - axisX);
                double speed = Math.Sqrt(deriv[0] * deriv[0] + deriv[1] * deriv[1] + deriv[2] * deriv[2]);
                double weight = (i == 0 || i == intervals) ? 1.0 : ((i % 2 == 1) ? 4.0 : 2.0);
                sum += weight * r * speed;
            }
            return Math.PI * (sum * dt / 3.0);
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
        if (rec.ExpectedRevolve180AreaMm2.HasValue)
            sb.Append("      \"expected_revolve_180_area_mm2\": ").Append(JsonFiniteNumber(rec.ExpectedRevolve180AreaMm2.Value, rec.Key + ".revolve_180_area")).AppendLine(",");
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
