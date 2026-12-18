using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.Annotations;
using NXOpen.Features;
using NXOpen.UF;
using NXOpen.Utilities;

public static class T25Fixture
{
    public static void Main(string[] args)
    {
        string output = Path.GetFullPath(Environment.GetEnvironmentVariable("UG11_T25_PRT"));
        string evidence = Path.GetFullPath(Environment.GetEnvironmentVariable("UG11_T25_FIXTURE_EVIDENCE"));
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

        // 1. Clean unparameterized 6-face solid prism with an inclined planar face and crisp bottom horizontal edges.
        Body prismBody = CreateInclinedPrism(part, uf);
        Face inclinedFace;
        Point3d inclinedOrigin;
        Vector3d inclinedNormal;
        FindInclinedFace(prismBody, uf, out inclinedFace, out inclinedOrigin, out inclinedNormal);

        Edge prismEdgeFront, prismEdgeBack;
        Point3d prismEdgeFrontMid, prismEdgeBackMid;
        FindBottomHorizontalEdges(prismBody,
            out prismEdgeFront, out prismEdgeFrontMid,
            out prismEdgeBack, out prismEdgeBackMid);

        // 2. SK_SOURCE on XY plane at z = -15 (created BEFORE SK_MAIN so associative CPROJ has valid timestamp order).
        Sketch skSource = CreateWorldSketch(part, new Point3d(0.0, 0.0, -15.0),
            new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
        Dictionary<string, Curve> sourceCurves = new Dictionary<string, Curve>(StringComparer.Ordinal);
        Dictionary<string, SketchDimensionalConstraint> sourceDims =
            new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
        Line srcLine;
        SketchDimensionalConstraint srcLenDim;

        try
        {
            skSource.Activate(Sketch.ViewReorient.False);
            srcLine = AddLine(part, skSource, new Point3d(-40.0, 0.0, -15.0), new Point3d(-20.0, 0.0, -15.0));
            skSource.CreateHorizontalConstraint(WholeCurveGeometry(srcLine));
            srcLenDim = CreateLineSpanDim(skSource, srcLine,
                Sketch.ConstraintType.HorizontalDim, new Point3d(-30.0, 4.0, -15.0), null,
                Sketch.DimensionOption.CreateAsDriving, "20");
            skSource.Update();

            RequireCurveStatus(uf, skSource, srcLine, UFSket.ReferenceStatus.Active, "src_line");
            if (srcLenDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Driving ||
                srcLenDim.AssociatedExpression == null ||
                srcLenDim.AssociatedExpression.Units == null ||
                !String.Equals(srcLenDim.AssociatedExpression.Units.Abbreviation, "mm", StringComparison.Ordinal) ||
                Math.Abs(srcLenDim.AssociatedExpression.Value - 20.0) > 1e-6 ||
                Math.Abs(srcLenDim.AssociatedDimension.ComputedSize - 20.0) > 1e-6)
                throw new InvalidOperationException("src_len_dim must be Driving 20 mm with matching ComputedSize");
            RequireCleanSolverStatus(skSource, "sk_source (active)");

            sourceCurves["src_line"] = srcLine;
            sourceDims["src_len_dim"] = srcLenDim;
        }
        finally
        {
            Sketch active = session.ActiveSketch;
            if (active != null && active.Tag == skSource.Tag)
                skSource.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
        }

        // 3. SK_MAIN on XY plane at z = 0 (focused strictly on positive targets: 12 curves + 4 dims, anchored for fast UG11 solve).
        Sketch skMain = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
            new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
        Dictionary<string, Curve> mainCurves = new Dictionary<string, Curve>(StringComparer.Ordinal);
        Dictionary<string, SketchDimensionalConstraint> mainDims =
            new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
        Dictionary<string, Feature> curveCprojFeature = new Dictionary<string, Feature>(StringComparer.Ordinal);

        Feature cprojPairFeature;
        Feature cprojDrivenFeature;
        Line refHDimDivergedLine;
        SketchDimensionalConstraint refHDimDiverged;

        try
        {
            skMain.Activate(Sketch.ViewReorient.False);

            // Active curves: horizontal line (20), vertical line (12), partial arc (r=6), full circle (r=5).
            Line activeLineH = AddLine(part, skMain, new Point3d(0.0, 10.0, 0.0), new Point3d(20.0, 10.0, 0.0));
            skMain.CreateFixedConstraint(PointGeometry(activeLineH, Sketch.ConstraintPointType.StartVertex));
            skMain.CreateHorizontalConstraint(WholeCurveGeometry(activeLineH));

            Line activeLineV = AddLine(part, skMain, new Point3d(30.0, 10.0, 0.0), new Point3d(30.0, 22.0, 0.0));
            skMain.CreateFixedConstraint(PointGeometry(activeLineV, Sketch.ConstraintPointType.StartVertex));
            skMain.CreateVerticalConstraint(WholeCurveGeometry(activeLineV));

            Arc activePartialArc = AddArc(part, skMain, new Point3d(50.0, 15.0, 0.0), 6.0, 0.0, Math.PI / 2.0);
            skMain.CreateFixedConstraint(PointGeometry(activePartialArc, Sketch.ConstraintPointType.ArcCenter));

            Arc activeFullCircle = AddArc(part, skMain, new Point3d(70.0, 15.0, 0.0), 5.0, 0.0, 2.0 * Math.PI);
            skMain.CreateFixedConstraint(PointGeometry(activeFullCircle, Sketch.ConstraintPointType.ArcCenter));

            mainCurves["active_line_h"] = activeLineH;
            mainCurves["active_line_v"] = activeLineV;
            mainCurves["active_partial_arc"] = activePartialArc;
            mainCurves["active_full_circle"] = activeFullCircle;

            // Reference curves (converted to Reference below).
            Line refLine = AddLine(part, skMain, new Point3d(0.0, 35.0, 0.0), new Point3d(18.0, 35.0, 0.0));
            skMain.CreateFixedConstraint(PointGeometry(refLine, Sketch.ConstraintPointType.StartVertex));
            skMain.CreateHorizontalConstraint(WholeCurveGeometry(refLine));

            Arc refPartialArc = AddArc(part, skMain, new Point3d(50.0, 35.0, 0.0), 6.0, 0.0, 2.0 * Math.PI / 3.0);
            skMain.CreateFixedConstraint(PointGeometry(refPartialArc, Sketch.ConstraintPointType.ArcCenter));

            Arc refFullCircle = AddArc(part, skMain, new Point3d(70.0, 35.0, 0.0), 4.0, 0.0, 2.0 * Math.PI);
            skMain.CreateFixedConstraint(PointGeometry(refFullCircle, Sketch.ConstraintPointType.ArcCenter));

            mainCurves["ref_line"] = refLine;
            mainCurves["ref_partial_arc"] = refPartialArc;
            mainCurves["ref_full_circle"] = refFullCircle;

            // Single multi-edge associative CPROJ feature: project TWO distinct prism edges in ONE commit.
            Curve[] cprojPairCurves = ProjectSourcesAssociative(
                part, skMain,
                new NXObject[] { prismEdgeFront, prismEdgeBack },
                new Point3d[] { prismEdgeFrontMid, prismEdgeBackMid },
                out cprojPairFeature);
            if (cprojPairCurves.Length != 2)
                throw new InvalidOperationException("Expected exactly 2 curves from multi-edge CPROJ, got " + cprojPairCurves.Length);
            Line cprojPair1 = null;
            Line cprojPair2 = null;
            foreach (Curve c in cprojPairCurves)
            {
                Line ln = c as Line;
                if (ln == null)
                    throw new InvalidOperationException("Expected multi-edge CPROJ output to be Line, got " + c.GetType().Name);
                double midY = 0.5 * (ln.StartPoint.Y + ln.EndPoint.Y);
                if (Math.Abs(midY - (-7.0)) < 1e-3 && cprojPair1 == null) cprojPair1 = ln;
                else if (Math.Abs(midY - 7.0) < 1e-3 && cprojPair2 == null) cprojPair2 = ln;
            }
            if (cprojPair1 == null || cprojPair2 == null || cprojPair1.Tag == cprojPair2.Tag)
                throw new InvalidOperationException("Could not match cproj_pair_1 (y=-7) and cproj_pair_2 (y=+7)");
            VerifySharedCprojOwnership(uf, cprojPairFeature, new Curve[] { cprojPair1, cprojPair2 }, "cproj_pair");
            mainCurves["cproj_pair_1"] = cprojPair1;
            mainCurves["cproj_pair_2"] = cprojPair2;
            curveCprojFeature["cproj_pair_1"] = cprojPairFeature;
            curveCprojFeature["cproj_pair_2"] = cprojPairFeature;

            // Driven-source associative CPROJ feature: project sk_source's src_line into sk_main.
            Curve[] cprojDrivenCurves = ProjectSourcesAssociative(
                part, skMain,
                new NXObject[] { srcLine },
                new Point3d[] { new Point3d(-30.0, 0.0, -15.0) },
                out cprojDrivenFeature);
            if (cprojDrivenCurves.Length != 1 || !(cprojDrivenCurves[0] is Line))
                throw new InvalidOperationException("Expected exactly 1 Line from driven-source CPROJ");
            Line cprojDrivenLine = (Line)cprojDrivenCurves[0];
            if (Math.Abs(cprojDrivenLine.GetLength() - 20.0) > 1e-4)
                throw new InvalidOperationException("Expected cproj_driven_line initial length 20 mm, got " + cprojDrivenLine.GetLength());
            VerifySharedCprojOwnership(uf, cprojDrivenFeature, new Curve[] { cprojDrivenLine }, "cproj_driven_line");
            mainCurves["cproj_driven_line"] = cprojDrivenLine;
            curveCprojFeature["cproj_driven_line"] = cprojDrivenFeature;

            // Supported Driving dimensions: HorizontalDim (20), VerticalDim (12).
            SketchDimensionalConstraint drivingHDim = CreateLineSpanDim(skMain, activeLineH,
                Sketch.ConstraintType.HorizontalDim, new Point3d(10.0, 14.0, 0.0), null,
                Sketch.DimensionOption.CreateAsDriving, "20");
            SketchDimensionalConstraint drivingVDim = CreateLineSpanDim(skMain, activeLineV,
                Sketch.ConstraintType.VerticalDim, new Point3d(34.0, 16.0, 0.0), null,
                Sketch.DimensionOption.CreateAsDriving, "12");
            mainDims["driving_h_dim"] = drivingHDim;
            mainDims["driving_v_dim"] = drivingVDim;

            // Reference HorizontalDim with literal mm expression (expression_value == computed_size == 15).
            Line refHDimLine = AddLine(part, skMain, new Point3d(0.0, 50.0, 0.0), new Point3d(15.0, 50.0, 0.0));
            skMain.CreateFixedConstraint(PointGeometry(refHDimLine, Sketch.ConstraintPointType.StartVertex));
            skMain.CreateHorizontalConstraint(WholeCurveGeometry(refHDimLine));
            mainCurves["ref_h_dim_line"] = refHDimLine;
            SketchDimensionalConstraint refHDim = CreateLineSpanDim(skMain, refHDimLine,
                Sketch.ConstraintType.HorizontalDim, new Point3d(7.5, 54.0, 0.0), null,
                Sketch.DimensionOption.CreateAsDriving, "15");
            mainDims["ref_h_dim"] = refHDim;

            // Diverged Reference HorizontalDim: anchor ONLY StartVertex before resizing EndPoint from 15 mm to 22 mm.
            refHDimDivergedLine = AddLine(part, skMain, new Point3d(0.0, 62.0, 0.0), new Point3d(15.0, 62.0, 0.0));
            skMain.CreateFixedConstraint(PointGeometry(refHDimDivergedLine, Sketch.ConstraintPointType.StartVertex));
            mainCurves["ref_h_dim_diverged_line"] = refHDimDivergedLine;
            refHDimDiverged = CreateLineSpanDim(skMain, refHDimDivergedLine,
                Sketch.ConstraintType.HorizontalDim, new Point3d(7.5, 66.0, 0.0), null,
                Sketch.DimensionOption.CreateAsDriving, "15");
            mainDims["ref_h_dim_diverged"] = refHDimDiverged;

            // Convert reference curves and reference dimensions to Reference while active.
            ConvertObjectsToReference(part, new NXObject[]
            {
                refLine,
                refPartialArc,
                refFullCircle,
                refHDim.AssociatedDimension,
                refHDimDiverged.AssociatedDimension
            });
            skMain.Update();

            // Resize ref_h_dim_diverged_line EndPoint from 15 mm to 22 mm AFTER converting dim to Reference.
            refHDimDivergedLine.SetEndpoints(new Point3d(0.0, 62.0, 0.0), new Point3d(22.0, 62.0, 0.0));
            skMain.Update();

            // Verify expected reference/active states and divergence before deactivation.
            RequireCurveStatus(uf, skMain, activeLineH, UFSket.ReferenceStatus.Active, "active_line_h");
            RequireCurveStatus(uf, skMain, activeLineV, UFSket.ReferenceStatus.Active, "active_line_v");
            RequireCurveStatus(uf, skMain, activePartialArc, UFSket.ReferenceStatus.Active, "active_partial_arc");
            RequireCurveStatus(uf, skMain, activeFullCircle, UFSket.ReferenceStatus.Active, "active_full_circle");
            RequireCurveStatus(uf, skMain, cprojPair1, UFSket.ReferenceStatus.Active, "cproj_pair_1");
            RequireCurveStatus(uf, skMain, cprojPair2, UFSket.ReferenceStatus.Active, "cproj_pair_2");
            RequireCurveStatus(uf, skMain, cprojDrivenLine, UFSket.ReferenceStatus.Active, "cproj_driven_line");
            RequireCurveStatus(uf, skMain, refLine, UFSket.ReferenceStatus.Reference, "ref_line");
            RequireCurveStatus(uf, skMain, refPartialArc, UFSket.ReferenceStatus.Reference, "ref_partial_arc");
            RequireCurveStatus(uf, skMain, refFullCircle, UFSket.ReferenceStatus.Reference, "ref_full_circle");

            if (drivingHDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Driving ||
                drivingVDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Driving)
                throw new InvalidOperationException("Driving H/V dims did not retain Driving state");
            if (refHDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Reference ||
                refHDim.AssociatedExpression == null ||
                refHDim.AssociatedExpression.Units == null ||
                !String.Equals(refHDim.AssociatedExpression.Units.Abbreviation, "mm", StringComparison.Ordinal) ||
                Math.Abs(refHDim.AssociatedExpression.Value - 15.0) > 1e-6 ||
                Math.Abs(refHDim.AssociatedDimension.ComputedSize - 15.0) > 1e-6)
                throw new InvalidOperationException("ref_h_dim must be Reference with matching 15 mm expression and ComputedSize");
            AssertDivergedRefDim(refHDimDiverged, refHDimDivergedLine, "active sk_main");
            RequireCleanSolverStatus(skMain, "sk_main (active)");
        }
        finally
        {
            Sketch active = session.ActiveSketch;
            if (active != null && active.Tag == skMain.Tag)
                skMain.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
        }

        // 4. SK_NEGATIVES on XY plane at z = 15 (all negative rejection targets + convertible neg_active_line alongside Spline & Ellipse).
        Sketch skNegatives = CreateWorldSketch(part, new Point3d(0.0, 0.0, 15.0),
            new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
        Dictionary<string, Curve> negCurves = new Dictionary<string, Curve>(StringComparer.Ordinal);
        Dictionary<string, SketchDimensionalConstraint> negDims =
            new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
        Dictionary<string, NXObject> negNonCurves = new Dictionary<string, NXObject>(StringComparer.Ordinal);

        try
        {
            skNegatives.Activate(Sketch.ViewReorient.False);

            // Convertible Active line anchored at StartVertex (tests live Spline ULP immunity in same sketch).
            Line negActiveLine = AddLine(part, skNegatives, new Point3d(0.0, 10.0, 15.0), new Point3d(20.0, 10.0, 15.0));
            skNegatives.CreateFixedConstraint(PointGeometry(negActiveLine, Sketch.ConstraintPointType.StartVertex));
            skNegatives.CreateHorizontalConstraint(WholeCurveGeometry(negActiveLine));
            negCurves["neg_active_line"] = negActiveLine;

            // Negative rejection: Driving HorizontalDim whose expression is referenced by another part expression.
            Line refdDrivingHLine = AddLine(part, skNegatives, new Point3d(0.0, 90.0, 15.0), new Point3d(18.0, 90.0, 15.0));
            skNegatives.CreateFixedConstraint(PointGeometry(refdDrivingHLine, Sketch.ConstraintPointType.StartVertex));
            skNegatives.CreateHorizontalConstraint(WholeCurveGeometry(refdDrivingHLine));
            negCurves["refd_driving_h_line"] = refdDrivingHLine;
            SketchDimensionalConstraint refdDrivingHDim = CreateLineSpanDim(skNegatives, refdDrivingHLine,
                Sketch.ConstraintType.HorizontalDim, new Point3d(9.0, 94.0, 15.0), null,
                Sketch.DimensionOption.CreateAsDriving, "18");
            if (refdDrivingHDim.AssociatedExpression == null)
                throw new InvalidOperationException("refd_driving_h_dim missing AssociatedExpression");
            Expression consumerExpr = part.Expressions.CreateWithUnits(
                "t25_consumer=" + refdDrivingHDim.AssociatedExpression.Name + "+2", mmUnit);
            Expression[] consumers = refdDrivingHDim.AssociatedExpression.GetReferencingExpressions();
            if (consumers == null || consumers.Length == 0 || consumerExpr == null)
                throw new InvalidOperationException("refd_driving_h_dim expression is not referenced by t25_consumer");
            negDims["refd_driving_h_dim"] = refdDrivingHDim;

            // Negative rejection: Reference VerticalDim with formula RHS (t25_base=10, t25_formula=t25_base+5).
            Line refVFormulaLine = AddLine(part, skNegatives, new Point3d(30.0, 50.0, 15.0), new Point3d(30.0, 65.0, 15.0));
            skNegatives.CreateFixedConstraint(PointGeometry(refVFormulaLine, Sketch.ConstraintPointType.StartVertex));
            skNegatives.CreateVerticalConstraint(WholeCurveGeometry(refVFormulaLine));
            negCurves["ref_v_formula_line"] = refVFormulaLine;
            part.Expressions.CreateWithUnits("t25_base=10", mmUnit);
            Expression formulaExpr = part.Expressions.CreateWithUnits("t25_formula=t25_base+5", mmUnit);
            SketchDimensionalConstraint refVFormulaDim = CreateLineSpanDim(skNegatives, refVFormulaLine,
                Sketch.ConstraintType.VerticalDim, new Point3d(34.0, 57.5, 15.0), formulaExpr,
                Sketch.DimensionOption.CreateAsDriving, null);
            if (refVFormulaDim.AssociatedExpression == null || refVFormulaDim.AssociatedExpression.Tag != formulaExpr.Tag)
                throw new InvalidOperationException("Formula VerticalDim did not bind formulaExpr");
            negDims["ref_v_formula_dim"] = refVFormulaDim;

            // Negative rejection: CreateAsReference HorizontalDim with null AssociatedExpression.
            Line createAsRefLine = AddLine(part, skNegatives, new Point3d(50.0, 50.0, 15.0), new Point3d(68.0, 50.0, 15.0));
            skNegatives.CreateFixedConstraint(PointGeometry(createAsRefLine, Sketch.ConstraintPointType.StartVertex));
            skNegatives.CreateHorizontalConstraint(WholeCurveGeometry(createAsRefLine));
            negCurves["create_as_ref_line"] = createAsRefLine;
            SketchDimensionalConstraint createAsRefHDim = CreateLineSpanDim(skNegatives, createAsRefLine,
                Sketch.ConstraintType.HorizontalDim, new Point3d(59.0, 54.0, 15.0), null,
                Sketch.DimensionOption.CreateAsReference, null);
            if (createAsRefHDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Reference ||
                createAsRefHDim.AssociatedExpression != null)
                throw new InvalidOperationException("CreateAsReference HorizontalDim must be Reference with null AssociatedExpression");
            negDims["create_as_ref_h_dim"] = createAsRefHDim;

            // Negative rejection: Two Driving HorizontalDims sharing the same Expression (t25_shared=14).
            Expression sharedExpr = part.Expressions.CreateWithUnits("t25_shared=14", mmUnit);
            Line sharedLine1 = AddLine(part, skNegatives, new Point3d(0.0, 75.0, 15.0), new Point3d(14.0, 75.0, 15.0));
            Line sharedLine2 = AddLine(part, skNegatives, new Point3d(25.0, 75.0, 15.0), new Point3d(39.0, 75.0, 15.0));
            skNegatives.CreateFixedConstraint(PointGeometry(sharedLine1, Sketch.ConstraintPointType.StartVertex));
            skNegatives.CreateHorizontalConstraint(WholeCurveGeometry(sharedLine1));
            skNegatives.CreateFixedConstraint(PointGeometry(sharedLine2, Sketch.ConstraintPointType.StartVertex));
            skNegatives.CreateHorizontalConstraint(WholeCurveGeometry(sharedLine2));
            negCurves["shared_line_1"] = sharedLine1;
            negCurves["shared_line_2"] = sharedLine2;
            SketchDimensionalConstraint sharedHDim1 = CreateLineSpanDim(skNegatives, sharedLine1,
                Sketch.ConstraintType.HorizontalDim, new Point3d(7.0, 79.0, 15.0), sharedExpr,
                Sketch.DimensionOption.CreateAsDriving, null);
            SketchDimensionalConstraint sharedHDim2 = CreateLineSpanDim(skNegatives, sharedLine2,
                Sketch.ConstraintType.HorizontalDim, new Point3d(32.0, 79.0, 15.0), sharedExpr,
                Sketch.DimensionOption.CreateAsDriving, null);
            if (sharedHDim1.AssociatedExpression == null || sharedHDim2.AssociatedExpression == null ||
                sharedHDim1.AssociatedExpression.Tag != sharedHDim2.AssociatedExpression.Tag)
                throw new InvalidOperationException("Shared HorizontalDims must share one AssociatedExpression Tag");
            negDims["shared_h_dim_1"] = sharedHDim1;
            negDims["shared_h_dim_2"] = sharedHDim2;

            // Negative rejection: unsupported DiameterDim on dedicated neg_circle.
            Arc negCircle = AddArc(part, skNegatives, new Point3d(70.0, 15.0, 15.0), 5.0, 0.0, 2.0 * Math.PI);
            skNegatives.CreateFixedConstraint(PointGeometry(negCircle, Sketch.ConstraintPointType.ArcCenter));
            negCurves["neg_circle"] = negCircle;
            SketchDimensionalConstraint diameterDim = skNegatives.CreateDiameterDimension(
                new Sketch.DimensionGeometry { Geometry = negCircle, AssocType = Sketch.AssocType.None, AssocValue = 0 },
                new Point3d(78.0, 22.0, 15.0), null, Sketch.DimensionOption.CreateAsDriving);
            negDims["diameter_dim"] = diameterDim;

            // Negative rejections: unsupported curves Ellipse, Spline, and standalone Sketch Point.
            Ellipse fullEllipse = part.Curves.CreateEllipse(new Point3d(0.0, -30.0, 15.0),
                new Vector3d(1.0, 0.0, 0.0), new Vector3d(0.0, 1.0, 0.0), 8.0, 4.0, 0.0, 2.0 * Math.PI);
            skNegatives.AddGeometry(fullEllipse, Sketch.InferConstraintsOption.InferNoConstraints);
            Spline spline = CreateCubicSpline(skNegatives, uf, new Point3d[]
            {
                new Point3d(45.0, -30.0, 15.0),
                new Point3d(50.0, -25.0, 15.0),
                new Point3d(55.0, -33.0, 15.0),
                new Point3d(60.0, -28.0, 15.0)
            });
            negCurves["ellipse"] = fullEllipse;
            negCurves["spline"] = spline;

            Point skPoint = part.Points.CreatePoint(new Point3d(-20.0, 20.0, 15.0));
            skNegatives.AddGeometry(skPoint, Sketch.InferConstraintsOption.InferNoConstraints);
            negNonCurves["standalone_point"] = skPoint;

            // Convert ref_v_formula_dim to Reference while active.
            ConvertObjectsToReference(part, new NXObject[] { refVFormulaDim.AssociatedDimension });
            skNegatives.Update();

            RequireCurveStatus(uf, skNegatives, negActiveLine, UFSket.ReferenceStatus.Active, "neg_active_line");
            RequireCurveStatus(uf, skNegatives, negCircle, UFSket.ReferenceStatus.Active, "neg_circle");
            if (refVFormulaDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Reference ||
                refVFormulaDim.AssociatedExpression == null ||
                refVFormulaDim.AssociatedExpression.RightHandSide.IndexOf("t25_base", StringComparison.Ordinal) < 0)
                throw new InvalidOperationException("ref_v_formula_dim must be Reference with formula RHS");
            RequireCleanSolverStatus(skNegatives, "sk_negatives (active)");
        }
        finally
        {
            Sketch active = session.ActiveSketch;
            if (active != null && active.Tag == skNegatives.Tag)
                skNegatives.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
        }

        // 5. SK_INCLINED on the inclined planar face of the solid prism.
        Sketch skInclined = CreateFaceSketch(part, inclinedFace, inclinedOrigin, inclinedNormal, new Vector3d(0.0, 1.0, 0.0));
        Dictionary<string, Curve> inclinedCurves = new Dictionary<string, Curve>(StringComparer.Ordinal);
        Dictionary<string, SketchDimensionalConstraint> inclinedDims =
            new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);

        try
        {
            skInclined.Activate(Sketch.ViewReorient.False);
            Point3d o = skInclined.Origin;
            Matrix3x3 m = skInclined.Orientation.Element;
            Vector3d ux = new Vector3d(m.Xx, m.Xy, m.Xz);
            Vector3d uy = new Vector3d(m.Yx, m.Yy, m.Yz);

            Line incActive = AddLine(part, skInclined,
                LocalPoint(o, ux, uy, -4.0, -3.0), LocalPoint(o, ux, uy, 4.0, -3.0));
            Line incRef = AddLine(part, skInclined,
                LocalPoint(o, ux, uy, -4.0, 3.0), LocalPoint(o, ux, uy, 4.0, 3.0));
            SketchDimensionalConstraint incDrivingH = CreateLineSpanDim(skInclined, incActive,
                Sketch.ConstraintType.HorizontalDim, LocalPoint(o, ux, uy, 0.0, -1.0), null,
                Sketch.DimensionOption.CreateAsDriving, "8");
            ConvertObjectsToReference(part, new NXObject[] { incRef });
            skInclined.Update();

            RequireCurveStatus(uf, skInclined, incActive, UFSket.ReferenceStatus.Active, "inclined_active_line");
            RequireCurveStatus(uf, skInclined, incRef, UFSket.ReferenceStatus.Reference, "inclined_ref_line");
            RequireCleanSolverStatus(skInclined, "sk_inclined (active)");
            inclinedCurves["inclined_active_line"] = incActive;
            inclinedCurves["inclined_ref_line"] = incRef;
            inclinedDims["inclined_driving_h_dim"] = incDrivingH;
        }
        finally
        {
            Sketch active = session.ActiveSketch;
            if (active != null && active.Tag == skInclined.Tag)
                skInclined.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
        }

        // 6. SK_OTHER on XY plane at z = 30.
        Sketch skOther = CreateWorldSketch(part, new Point3d(0.0, 0.0, 30.0),
            new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
        Dictionary<string, Curve> otherCurves = new Dictionary<string, Curve>(StringComparer.Ordinal);
        Dictionary<string, SketchDimensionalConstraint> otherDims =
            new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);

        try
        {
            skOther.Activate(Sketch.ViewReorient.False);
            Line otherLine = AddLine(part, skOther, new Point3d(0.0, 0.0, 30.0), new Point3d(16.0, 0.0, 30.0));
            SketchDimensionalConstraint otherDrivingH = CreateLineSpanDim(skOther, otherLine,
                Sketch.ConstraintType.HorizontalDim, new Point3d(8.0, 4.0, 30.0), null,
                Sketch.DimensionOption.CreateAsDriving, "16");
            skOther.Update();

            RequireCurveStatus(uf, skOther, otherLine, UFSket.ReferenceStatus.Active, "other_active_line");
            RequireCleanSolverStatus(skOther, "sk_other (active)");
            otherCurves["other_active_line"] = otherLine;
            otherDims["other_driving_h_dim"] = otherDrivingH;
        }
        finally
        {
            Sketch active = session.ActiveSketch;
            if (active != null && active.Tag == skOther.Tag)
                skOther.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
        }

        // 7. SK_OVERCON on XY plane at z = 45 (dedicated clean rollback sketch):
        // Two horizontal equal-length lines (25 mm): overcon_line_1 carries Reference HorizontalDim (literal 25 mm)
        // and overcon_line_2 carries Driving HorizontalDim (25 mm). Clean UnderConstrained initially; promoting
        // overcon_ref_h_dim to Active (Driving) guarantees OverConstrained and atomic rollback.
        Sketch skOvercon = CreateWorldSketch(part, new Point3d(0.0, 0.0, 45.0),
            new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
        Dictionary<string, Curve> overconCurves = new Dictionary<string, Curve>(StringComparer.Ordinal);
        Dictionary<string, SketchDimensionalConstraint> overconDims =
            new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
        SketchDimensionalConstraint overconRefHDim;
        SketchDimensionalConstraint overconDrivingHDim;

        try
        {
            skOvercon.Activate(Sketch.ViewReorient.False);
            Line overconLine1 = AddLine(part, skOvercon, new Point3d(0.0, 0.0, 45.0), new Point3d(25.0, 0.0, 45.0));
            Line overconLine2 = AddLine(part, skOvercon, new Point3d(0.0, 15.0, 45.0), new Point3d(25.0, 15.0, 45.0));
            skOvercon.CreateHorizontalConstraint(WholeCurveGeometry(overconLine1));
            skOvercon.CreateHorizontalConstraint(WholeCurveGeometry(overconLine2));
            skOvercon.CreateEqualLengthConstraint(WholeCurveGeometry(overconLine1), WholeCurveGeometry(overconLine2));

            overconRefHDim = CreateLineSpanDim(skOvercon, overconLine1,
                Sketch.ConstraintType.HorizontalDim, new Point3d(12.5, 4.0, 45.0), null,
                Sketch.DimensionOption.CreateAsDriving, "25");
            ConvertObjectsToReference(part, new NXObject[] { overconRefHDim.AssociatedDimension });
            skOvercon.Update();

            overconDrivingHDim = CreateLineSpanDim(skOvercon, overconLine2,
                Sketch.ConstraintType.HorizontalDim, new Point3d(12.5, 19.0, 45.0), null,
                Sketch.DimensionOption.CreateAsDriving, "25");
            skOvercon.Update();

            RequireCurveStatus(uf, skOvercon, overconLine1, UFSket.ReferenceStatus.Active, "overcon_line_1");
            RequireCurveStatus(uf, skOvercon, overconLine2, UFSket.ReferenceStatus.Active, "overcon_line_2");
            AssertOverconDims(overconRefHDim, overconDrivingHDim, "active sk_overcon");
            RequireCleanSolverStatus(skOvercon, "sk_overcon (active)");

            overconCurves["overcon_line_1"] = overconLine1;
            overconCurves["overcon_line_2"] = overconLine2;
            overconDims["overcon_ref_h_dim"] = overconRefHDim;
            overconDims["overcon_driving_h_dim"] = overconDrivingHDim;
        }
        finally
        {
            Sketch active = session.ActiveSketch;
            if (active != null && active.Tag == skOvercon.Tag)
                skOvercon.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
        }

        // Model update and final pre-save invariant assertions.
        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "t25_fixture_update");
        int updateErrors = session.UpdateManager.DoUpdate(mark);
        session.DeleteUndoMark(mark, "");
        if (updateErrors != 0)
            throw new InvalidOperationException("DoUpdate reported " + updateErrors + " errors");
        if (session.ActiveSketch != null)
            throw new InvalidOperationException("Expected no active sketch before save");
        if (part.PartUnits != BasePart.Units.Millimeters)
            throw new InvalidOperationException("Expected millimeter part");

        AssertDivergedRefDim(refHDimDiverged, refHDimDivergedLine, "post-DoUpdate");
        AssertOverconDims(overconRefHDim, overconDrivingHDim, "post-DoUpdate");
        RequireCleanSolverStatus(skSource, "sk_source (post-DoUpdate)");
        RequireCleanSolverStatus(skMain, "sk_main (post-DoUpdate)");
        RequireCleanSolverStatus(skNegatives, "sk_negatives (post-DoUpdate)");
        RequireCleanSolverStatus(skInclined, "sk_inclined (post-DoUpdate)");
        RequireCleanSolverStatus(skOther, "sk_other (post-DoUpdate)");
        RequireCleanSolverStatus(skOvercon, "sk_overcon (post-DoUpdate)");

        // Enable sketch-level ContinuousAutoDimensioningSetting on inactive sk_inclined right before save
        // (without re-activating it, so zero auto-dimensions are injected) so Check 9 exercises live
        // sketch-level + session-level auto-dim suppression and restoration.
        skInclined.Preferences.ContinuousAutoDimensioningSetting = true;
        if (!skInclined.Preferences.ContinuousAutoDimensioningSetting)
            throw new InvalidOperationException("Expected sk_inclined ContinuousAutoDimensioningSetting == true before save");

        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            if (saved.NumberUnsavedParts != 0)
                throw new InvalidOperationException("Could not save T25 fixture part");
        if (uf.Part.IsModified(part.Tag))
            throw new InvalidOperationException("Expected clean IsModified == false after save");
        if (!skInclined.Preferences.ContinuousAutoDimensioningSetting)
            throw new InvalidOperationException("Expected sk_inclined ContinuousAutoDimensioningSetting == true after save");

        string manifest = BuildManifestJson(part, session, uf, prismBody,
            cprojPairFeature, cprojDrivenFeature, curveCprojFeature,
            skSource, sourceCurves, sourceDims,
            skMain, mainCurves, mainDims,
            skNegatives, negCurves, negDims, negNonCurves,
            skInclined, inclinedCurves, inclinedDims,
            skOther, otherCurves, otherDims,
            skOvercon, overconCurves, overconDims);
        File.WriteAllText(evidence, manifest, new UTF8Encoding(false));
    }

    private static void AssertDivergedRefDim(SketchDimensionalConstraint dim, Line line, string stage)
    {
        if (dim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Reference)
            throw new InvalidOperationException("ref_h_dim_diverged not Reference at " + stage);
        Expression expr = dim.AssociatedExpression;
        Dimension assoc = dim.AssociatedDimension;
        if (expr == null || assoc == null || expr.Units == null ||
            !String.Equals(expr.Units.Abbreviation, "mm", StringComparison.Ordinal))
            throw new InvalidOperationException("ref_h_dim_diverged missing mm AssociatedExpression/Dimension at " + stage);
        if (!String.Equals(expr.RightHandSide.Trim(), "15", StringComparison.Ordinal) ||
            Math.Abs(expr.Value - 15.0) > 1e-6)
            throw new InvalidOperationException("ref_h_dim_diverged expected expr rhs=15 val=15 at " + stage +
                ", got rhs=" + expr.RightHandSide + " val=" + expr.Value);
        if (Math.Abs(assoc.ComputedSize - 22.0) > 1e-6 || Math.Abs(line.GetLength() - 22.0) > 1e-6)
            throw new InvalidOperationException("ref_h_dim_diverged expected ComputedSize=22 and line=22 at " + stage +
                ", got ComputedSize=" + assoc.ComputedSize + " line=" + line.GetLength());
    }

    private static void AssertOverconDims(SketchDimensionalConstraint refDim,
        SketchDimensionalConstraint drivingDim, string stage)
    {
        if (refDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Reference)
            throw new InvalidOperationException("overcon_ref_h_dim must be Reference at " + stage);
        if (drivingDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Driving)
            throw new InvalidOperationException("overcon_driving_h_dim must be Driving at " + stage);
        Expression expr = refDim.AssociatedExpression;
        Dimension assoc = refDim.AssociatedDimension;
        double rhsParsed;
        if (expr == null || assoc == null || expr.Units == null ||
            !String.Equals(expr.Units.Abbreviation, "mm", StringComparison.Ordinal) ||
            !Double.TryParse(expr.RightHandSide.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out rhsParsed) ||
            Math.Abs(rhsParsed - 25.0) > 1e-6 || Math.Abs(expr.Value - 25.0) > 1e-6 ||
            Math.Abs(assoc.ComputedSize - 25.0) > 1e-6)
            throw new InvalidOperationException("overcon_ref_h_dim must retain literal 25 mm expression and ComputedSize at " + stage);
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

    private static Body CreateInclinedPrism(Part part, UFSession uf)
    {
        Point3d[] corners =
        {
            new Point3d(11.0, -7.0, 4.0),
            new Point3d(35.0, -7.0, 4.0),
            new Point3d(35.0, -7.0, 14.0),
            new Point3d(11.0, -7.0, 24.0)
        };
        Tag[] outline = new Tag[corners.Length];
        for (int i = 0; i < corners.Length; i++)
            outline[i] = part.Curves.CreateLine(corners[i], corners[(i + 1) % corners.Length]).Tag;
        Tag[] features;
        uf.Modl.CreateExtruded(outline, "0", new string[] { "0", "14" }, new double[3],
            new double[] { 0.0, 1.0, 0.0 }, FeatureSigns.Nullsign, out features);
        Body[] created = part.Bodies.ToArray();
        if (created.Length != 1 || features.Length != 1)
            throw new InvalidOperationException("Expected one extruded solid body");
        uf.Modl.DeleteBodyParms(new Tag[] { created[0].Tag });
        foreach (Tag curve in outline) uf.Obj.DeleteObject(curve);
        Body[] bodies = part.Bodies.ToArray();
        if (bodies.Length != 1 || !bodies[0].IsSolidBody || bodies[0].GetFaces().Length != 6)
            throw new InvalidOperationException("Expected one six-faced solid body");
        return bodies[0];
    }

    private static void FindInclinedFace(Body body, UFSession uf, out Face inclinedFace,
        out Point3d origin, out Vector3d normal)
    {
        inclinedFace = null;
        origin = new Point3d();
        normal = new Vector3d();
        foreach (Face face in body.GetFaces())
        {
            double[] limits = new double[4], point = new double[3], n = new double[3];
            uf.Modl.AskFaceUvMinmax(face.Tag, limits);
            double[] uv = { 0.5 * (limits[0] + limits[1]), 0.5 * (limits[2] + limits[3]) };
            uf.Modl.AskFaceProps(face.Tag, uv, point, new double[3], new double[3],
                new double[3], new double[3], n, new double[2]);
            double len = Math.Sqrt(n[0] * n[0] + n[1] * n[1] + n[2] * n[2]);
            if (len < 1e-12) continue;
            double nx = n[0] / len, ny = n[1] / len, nz = n[2] / len;
            if (Math.Abs(nx) > 0.1 && Math.Abs(nz) > 0.1)
            {
                inclinedFace = face;
                origin = new Point3d(point[0], point[1], point[2]);
                normal = new Vector3d(nx, ny, nz);
                return;
            }
        }
        throw new InvalidOperationException("Inclined planar face not found on solid prism");
    }

    private static void FindBottomHorizontalEdges(Body body,
        out Edge frontEdge, out Point3d frontMid,
        out Edge backEdge, out Point3d backMid)
    {
        frontEdge = null;
        backEdge = null;
        frontMid = new Point3d();
        backMid = new Point3d();
        foreach (Edge edge in body.GetEdges())
        {
            if (edge.SolidEdgeType != Edge.EdgeType.Linear) continue;
            Point3d a, b;
            edge.GetVertices(out a, out b);
            if (Math.Abs(a.Z - 4.0) < 1e-4 && Math.Abs(b.Z - 4.0) < 1e-4 &&
                Math.Abs(b.X - a.X) > 20.0)
            {
                Point3d mid = new Point3d(0.5 * (a.X + b.X), 0.5 * (a.Y + b.Y), 0.5 * (a.Z + b.Z));
                if (Math.Abs(a.Y - (-7.0)) < 1e-4 && Math.Abs(b.Y - (-7.0)) < 1e-4 && frontEdge == null)
                {
                    frontEdge = edge;
                    frontMid = mid;
                }
                else if (Math.Abs(a.Y - 7.0) < 1e-4 && Math.Abs(b.Y - 7.0) < 1e-4 && backEdge == null)
                {
                    backEdge = edge;
                    backMid = mid;
                }
            }
        }
        if (frontEdge == null || backEdge == null || frontEdge.Tag == backEdge.Tag)
            throw new InvalidOperationException("Expected two distinct bottom horizontal prism edges at y=-7 and y=+7");
    }

    private static Sketch CreateWorldSketch(Part part, Point3d origin, Vector3d normal, Vector3d xAxis)
    {
        Plane plane = part.Planes.CreatePlane(origin, normal, SmartObject.UpdateOption.WithinModeling);
        return CommitSketchOnPlane(part, plane, origin, xAxis);
    }

    private static Sketch CreateFaceSketch(Part part, Face face, Point3d origin, Vector3d normal, Vector3d desiredX)
    {
        double dot = desiredX.X * normal.X + desiredX.Y * normal.Y + desiredX.Z * normal.Z;
        Vector3d x = new Vector3d(desiredX.X - dot * normal.X, desiredX.Y - dot * normal.Y, desiredX.Z - dot * normal.Z);
        double xLen = Math.Sqrt(x.X * x.X + x.Y * x.Y + x.Z * x.Z);
        x = new Vector3d(x.X / xLen, x.Y / xLen, x.Z / xLen);
        Plane supportPlane = part.Planes.CreatePlane(PlaneTypes.MethodType.Coincident,
            PlaneTypes.AlternateType.One, origin, normal, null, false, false, new NXObject[] { face });
        return CommitSketchOnPlane(part, supportPlane, origin, x);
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

    private static Spline CreateCubicSpline(Sketch sketch, UFSession uf, Point3d[] worldPoints)
    {
        UFCurve.PtSlopeCrvatr[] pts = new UFCurve.PtSlopeCrvatr[worldPoints.Length];
        double[] parameters = new double[worldPoints.Length];
        double[] lengths = new double[worldPoints.Length];
        for (int i = 0; i < worldPoints.Length; i++)
        {
            if (i > 0)
            {
                double dx = worldPoints[i].X - worldPoints[i - 1].X;
                double dy = worldPoints[i].Y - worldPoints[i - 1].Y;
                double dz = worldPoints[i].Z - worldPoints[i - 1].Z;
                lengths[i] = lengths[i - 1] + Math.Sqrt(dx * dx + dy * dy + dz * dz);
            }
            pts[i] = new UFCurve.PtSlopeCrvatr
            {
                point = new double[] { worldPoints[i].X, worldPoints[i].Y, worldPoints[i].Z },
                slope_type = -1,
                slope = new double[3],
                crvatr_type = -1,
                crvatr = new double[3]
            };
        }
        double total = lengths[lengths.Length - 1];
        for (int i = 0; i < parameters.Length; i++) parameters[i] = lengths[i] / total;
        Tag splineTag;
        uf.Curve.CreateSplineThruPts(3, 0, pts.Length, pts, parameters, 1, out splineTag);
        Spline spline = NXObjectManager.Get(splineTag) as Spline;
        if (spline == null)
            throw new InvalidOperationException("UF spline creation did not return an NX Spline");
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

    private static Curve[] ProjectSourcesAssociative(Part part, Sketch sketch,
        NXObject[] sources, Point3d[] helpPoints, out Feature cprojFeature)
    {
        if (sources == null || helpPoints == null || sources.Length == 0 || sources.Length != helpPoints.Length)
            throw new ArgumentException("Invalid CPROJ source arrays");

        Dictionary<Tag, bool> beforeGeomTags = new Dictionary<Tag, bool>();
        foreach (NXObject obj in sketch.GetAllGeometry())
            if (obj != null) beforeGeomTags[obj.Tag] = true;

        Dictionary<Tag, bool> beforeFeatureTags = new Dictionary<Tag, bool>();
        foreach (Feature feat in part.Features.ToArray())
            if (feat != null) beforeFeatureTags[feat.Tag] = true;

        SketchProjectBuilder builder = part.Sketches.CreateProjectBuilder(null);
        try
        {
            builder.Associativity = true;
            builder.CurveType = SketchProjectBuilder.OutputCurve.Original;
            builder.ProjectAsDumbFixedCurves = false;
            builder.Tolerance = 0.001;
            Section section = builder.Section;
            section.SetAllowedEntityTypes(Section.AllowTypes.OnlyCurves);
            section.DistanceTolerance = 0.001;
            section.ChainingTolerance = 0.001;
            section.AngleTolerance = 0.5;
            for (int i = 0; i < sources.Length; i++)
            {
                Edge edge = sources[i] as Edge;
                if (edge != null)
                {
                    SelectionIntentRule rule = part.ScRuleFactory.CreateRuleEdgeDumb(new Edge[] { edge });
                    section.AddToSection(new SelectionIntentRule[] { rule }, edge, null, null,
                        helpPoints[i], Section.Mode.Create, false);
                }
                else
                {
                    Curve curve = sources[i] as Curve;
                    if (curve == null)
                        throw new InvalidOperationException("Unsupported CPROJ source object: " + sources[i].GetType().Name);
                    SelectionIntentRule rule = part.ScRuleFactory.CreateRuleCurveDumb(new Curve[] { curve });
                    section.AddToSection(new SelectionIntentRule[] { rule }, curve, null, null,
                        helpPoints[i], Section.Mode.Create, false);
                }
            }
            builder.CommitOperation();
        }
        finally
        {
            builder.Destroy();
        }

        sketch.Update();

        List<Feature> newCprojFeatures = new List<Feature>();
        foreach (Feature feat in part.Features.ToArray())
        {
            if (feat == null || beforeFeatureTags.ContainsKey(feat.Tag)) continue;
            if (String.Equals(feat.FeatureType, "CPROJ", StringComparison.OrdinalIgnoreCase) || (feat is ProjectCurve))
                newCprojFeatures.Add(feat);
        }
        if (newCprojFeatures.Count != 1)
            throw new InvalidOperationException("Expected exactly 1 new CPROJ feature, got " + newCprojFeatures.Count);
        cprojFeature = newCprojFeatures[0];

        List<Curve> added = new List<Curve>();
        foreach (NXObject obj in sketch.GetAllGeometry())
        {
            if (obj == null || beforeGeomTags.ContainsKey(obj.Tag)) continue;
            Curve curve = obj as Curve;
            if (curve != null) added.Add(curve);
        }
        if (added.Count != sources.Length)
            throw new InvalidOperationException("Expected " + sources.Length + " CPROJ curves, got " + added.Count);
        return added.ToArray();
    }

    private static void VerifySharedCprojOwnership(UFSession uf, Feature cprojFeature, Curve[] curves, string label)
    {
        Dictionary<Tag, bool> entityTags = new Dictionary<Tag, bool>();
        NXObject[] entities = cprojFeature.GetEntities();
        if (entities != null)
            foreach (NXObject ent in entities)
                if (ent != null) entityTags[ent.Tag] = true;

        bool allByAsk = true;
        bool allByEntities = true;
        foreach (Curve curve in curves)
        {
            Tag featTag;
            uf.Modl.AskObjectFeat(curve.Tag, out featTag);
            if (featTag != cprojFeature.Tag) allByAsk = false;
            if (!entityTags.ContainsKey(curve.Tag)) allByEntities = false;
        }
        if (!allByAsk && !allByEntities)
            throw new InvalidOperationException("Expected all curves in " + label + " to belong to CPROJ feature " + cprojFeature.Tag);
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

    private static Point3d LocalPoint(Point3d origin, Vector3d ux, Vector3d uy, double u, double v)
    {
        return new Point3d(
            origin.X + u * ux.X + v * uy.X,
            origin.Y + u * ux.Y + v * uy.Y,
            origin.Z + u * ux.Z + v * uy.Z);
    }

    private static string BuildManifestJson(Part part, Session session, UFSession uf, Body prismBody,
        Feature cprojPairFeature, Feature cprojDrivenFeature, Dictionary<string, Feature> curveCprojFeature,
        Sketch skSource, Dictionary<string, Curve> sourceCurves, Dictionary<string, SketchDimensionalConstraint> sourceDims,
        Sketch skMain, Dictionary<string, Curve> mainCurves, Dictionary<string, SketchDimensionalConstraint> mainDims,
        Sketch skNegatives, Dictionary<string, Curve> negCurves, Dictionary<string, SketchDimensionalConstraint> negDims,
        Dictionary<string, NXObject> negNonCurves,
        Sketch skInclined, Dictionary<string, Curve> inclinedCurves, Dictionary<string, SketchDimensionalConstraint> inclinedDims,
        Sketch skOther, Dictionary<string, Curve> otherCurves, Dictionary<string, SketchDimensionalConstraint> otherDims,
        Sketch skOvercon, Dictionary<string, Curve> overconCurves, Dictionary<string, SketchDimensionalConstraint> overconDims)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("{");
        sb.Append("  \"part\": ").Append(JsonString(part.FullPath)).AppendLine(",");
        sb.Append("  \"build\": ").Append(JsonString(session.GetEnvironmentVariableValue("NX_FULL_VERSION"))).AppendLine(",");
        sb.Append("  \"modified_after_save\": ").Append(uf.Part.IsModified(part.Tag) ? "true" : "false").AppendLine(",");
        sb.Append("  \"prism_body_journal_id\": ").Append(JsonString(prismBody.JournalIdentifier)).AppendLine(",");
        sb.AppendLine("  \"cproj_features\": {");
        sb.Append("    \"cproj_pair\": {")
          .Append("\"feature_journal_id\": ").Append(JsonString(cprojPairFeature.JournalIdentifier)).Append(", ")
          .Append("\"feature_tag\": ").Append(JsonString(cprojPairFeature.Tag.ToString())).Append(", ")
          .Append("\"curve_roles\": [\"cproj_pair_1\", \"cproj_pair_2\"], ")
          .Append("\"curve_journal_ids\": [")
          .Append(JsonString(mainCurves["cproj_pair_1"].JournalIdentifier)).Append(", ")
          .Append(JsonString(mainCurves["cproj_pair_2"].JournalIdentifier)).Append("], ")
          .Append("\"curve_tags\": [")
          .Append(JsonString(mainCurves["cproj_pair_1"].Tag.ToString())).Append(", ")
          .Append(JsonString(mainCurves["cproj_pair_2"].Tag.ToString())).Append("]")
          .AppendLine("},");
        sb.Append("    \"cproj_driven\": {")
          .Append("\"feature_journal_id\": ").Append(JsonString(cprojDrivenFeature.JournalIdentifier)).Append(", ")
          .Append("\"feature_tag\": ").Append(JsonString(cprojDrivenFeature.Tag.ToString())).Append(", ")
          .Append("\"source_sketch_key\": \"sk_source\", ")
          .Append("\"source_curve_role\": \"src_line\", ")
          .Append("\"curve_role\": \"cproj_driven_line\", ")
          .Append("\"curve_journal_id\": ").Append(JsonString(mainCurves["cproj_driven_line"].JournalIdentifier)).Append(", ")
          .Append("\"curve_tag\": ").Append(JsonString(mainCurves["cproj_driven_line"].Tag.ToString()))
          .AppendLine("}");
        sb.AppendLine("  },");
        sb.AppendLine("  \"sketches\": {");
        AppendSketchManifest(sb, "sk_source", skSource, uf, sourceCurves, sourceDims, null, null, true);
        AppendSketchManifest(sb, "sk_main", skMain, uf, mainCurves, mainDims, curveCprojFeature, null, true);
        AppendSketchManifest(sb, "sk_negatives", skNegatives, uf, negCurves, negDims, null, negNonCurves, true);
        AppendSketchManifest(sb, "sk_inclined", skInclined, uf, inclinedCurves, inclinedDims, null, null, true);
        AppendSketchManifest(sb, "sk_other", skOther, uf, otherCurves, otherDims, null, null, true);
        AppendSketchManifest(sb, "sk_overcon", skOvercon, uf, overconCurves, overconDims, null, null, false);
        sb.AppendLine("  }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void AppendSketchManifest(StringBuilder sb, string key, Sketch sketch, UFSession uf,
        Dictionary<string, Curve> curves, Dictionary<string, SketchDimensionalConstraint> dims,
        Dictionary<string, Feature> curveCprojFeature, Dictionary<string, NXObject> nonCurveObjects, bool trailingComma)
    {
        int dof;
        Sketch.Status solverStatus = sketch.GetStatus(out dof);
        bool sketchAutoDim = sketch.Preferences != null && sketch.Preferences.ContinuousAutoDimensioningSetting;
        sb.Append("    ").Append(JsonString(key)).AppendLine(": {");
        sb.Append("      \"sketch_journal_id\": ").Append(JsonString(sketch.JournalIdentifier)).AppendLine(",");
        sb.Append("      \"sketch_tag\": ").Append(JsonString(sketch.Tag.ToString())).AppendLine(",");
        sb.Append("      \"feature_journal_id\": ").Append(JsonString(sketch.Feature.JournalIdentifier)).AppendLine(",");
        sb.Append("      \"feature_tag\": ").Append(JsonString(sketch.Feature.Tag.ToString())).AppendLine(",");
        sb.Append("      \"initial_solver_status\": ").Append(JsonString(solverStatus.ToString())).AppendLine(",");
        sb.Append("      \"initial_degrees_of_freedom\": ").Append(dof.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
        sb.Append("      \"continuous_auto_dimensioning_setting\": ").Append(sketchAutoDim ? "true" : "false").AppendLine(",");
        sb.AppendLine("      \"curves\": {");
        int cIdx = 0;
        foreach (KeyValuePair<string, Curve> entry in curves)
        {
            UFSket.ReferenceStatus status;
            uf.Sket.AskReferenceStatus(sketch.Tag, entry.Value.Tag, out status);
            Feature cprojFeat = null;
            if (curveCprojFeature != null) curveCprojFeature.TryGetValue(entry.Key, out cprojFeat);
            sb.Append("        ").Append(JsonString(entry.Key)).Append(": {");
            sb.Append("\"journal_id\": ").Append(JsonString(entry.Value.JournalIdentifier)).Append(", ");
            sb.Append("\"tag\": ").Append(JsonString(entry.Value.Tag.ToString())).Append(", ");
            sb.Append("\"object_type\": ").Append(JsonString(entry.Value.GetType().Name)).Append(", ");
            sb.Append("\"reference_status\": ").Append(JsonString(status.ToString())).Append(", ");
            sb.Append("\"cproj_feature_tag\": ").Append(cprojFeat == null ? "null" : JsonString(cprojFeat.Tag.ToString())).Append(", ");
            sb.Append("\"cproj_feature_journal_id\": ").Append(cprojFeat == null ? "null" : JsonString(cprojFeat.JournalIdentifier));
            sb.Append("}").Append(++cIdx < curves.Count ? "," : "").AppendLine();
        }
        sb.AppendLine("      },");
        sb.AppendLine("      \"non_curve_objects\": {");
        if (nonCurveObjects != null)
        {
            int nIdx = 0;
            foreach (KeyValuePair<string, NXObject> entry in nonCurveObjects)
            {
                sb.Append("        ").Append(JsonString(entry.Key)).Append(": {");
                sb.Append("\"journal_id\": ").Append(JsonString(entry.Value.JournalIdentifier)).Append(", ");
                sb.Append("\"tag\": ").Append(JsonString(entry.Value.Tag.ToString())).Append(", ");
                sb.Append("\"object_type\": ").Append(JsonString(entry.Value.GetType().Name));
                sb.Append("}").Append(++nIdx < nonCurveObjects.Count ? "," : "").AppendLine();
            }
        }
        sb.AppendLine("      },");
        sb.AppendLine("      \"constraints\": {");
        int dIdx = 0;
        foreach (KeyValuePair<string, SketchDimensionalConstraint> entry in dims)
        {
            SketchDimensionalConstraint c = entry.Value;
            Dimension assocDim = c.AssociatedDimension;
            Expression expr = c.AssociatedExpression;
            sb.Append("        ").Append(JsonString(entry.Key)).Append(": {");
            sb.Append("\"journal_id\": ").Append(JsonString(c.JournalIdentifier)).Append(", ");
            sb.Append("\"tag\": ").Append(JsonString(c.Tag.ToString())).Append(", ");
            sb.Append("\"constraint_type\": ").Append(JsonString(c.ConstraintType.ToString())).Append(", ");
            sb.Append("\"dimension_state\": ").Append(JsonString(c.DimensionState.ToString())).Append(", ");
            sb.Append("\"associated_dimension_journal_id\": ").Append(assocDim == null ? "null" : JsonString(assocDim.JournalIdentifier)).Append(", ");
            sb.Append("\"associated_dimension_tag\": ").Append(assocDim == null ? "null" : JsonString(assocDim.Tag.ToString())).Append(", ");
            sb.Append("\"computed_size\": ").Append(assocDim == null ? "null" : JsonFiniteNumber(assocDim.ComputedSize, "ComputedSize")).Append(", ");
            sb.Append("\"expression_journal_id\": ").Append(expr == null ? "null" : JsonString(expr.JournalIdentifier)).Append(", ");
            sb.Append("\"expression_tag\": ").Append(expr == null ? "null" : JsonString(expr.Tag.ToString())).Append(", ");
            sb.Append("\"expression_name\": ").Append(expr == null ? "null" : JsonString(expr.Name)).Append(", ");
            sb.Append("\"expression_unit\": ").Append(expr == null || expr.Units == null ? "null" : JsonString(expr.Units.Abbreviation)).Append(", ");
            sb.Append("\"expression_rhs\": ").Append(expr == null ? "null" : JsonString(expr.RightHandSide)).Append(", ");
            sb.Append("\"expression_value\": ").Append(expr == null ? "null" : JsonFiniteNumber(expr.Value, "Expression.Value")).Append(", ");
            if (expr == null)
                sb.Append("\"expression_flags\": null");
            else
                sb.Append("\"expression_flags\": {")
                  .Append("\"is_measurement_expression\": ").Append(expr.IsMeasurementExpression ? "true" : "false").Append(", ")
                  .Append("\"is_geometric_expression\": ").Append(expr.IsGeometricExpression ? "true" : "false").Append(", ")
                  .Append("\"is_no_edit\": ").Append(expr.IsNoEdit ? "true" : "false").Append(", ")
                  .Append("\"is_no_update\": ").Append(expr.IsNoUpdate ? "true" : "false").Append(", ")
                  .Append("\"is_user_locked\": ").Append(expr.IsUserLocked ? "true" : "false").Append(", ")
                  .Append("\"is_interpart_expression\": ").Append(expr.IsInterpartExpression ? "true" : "false")
                  .Append("}");
            sb.Append("}").Append(++dIdx < dims.Count ? "," : "").AppendLine();
        }
        sb.AppendLine("      }");
        sb.Append("    }").Append(trailingComma ? "," : "").AppendLine();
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

    public static int GetUnloadOption(string arg) { return (int)Session.LibraryUnloadOption.Immediately; }
}
