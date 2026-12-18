using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using NXOpen;
using NXOpen.Annotations;
using NXOpen.UF;
using NXOpen.Utilities;

public static class T24Fixture
{
    public static void Main(string[] args)
    {
        string output = Path.GetFullPath(Environment.GetEnvironmentVariable("UG11_T24_PRT"));
        string evidence = Path.GetFullPath(Environment.GetEnvironmentVariable("UG11_T24_FIXTURE_EVIDENCE"));
        if (File.Exists(output) || File.Exists(evidence))
            throw new InvalidOperationException("Expected new model and evidence paths");
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        Directory.CreateDirectory(Path.GetDirectoryName(evidence));

        Session session = Session.GetSession();
        if (!session.IsBatch || session.Parts.Work != null)
            throw new InvalidOperationException("Expected an empty UG11 batch session");

        Part part = session.Parts.NewDisplay(output, Part.Units.Millimeters);
        UFSession uf = UFSession.GetUFSession();
        Unit mmUnit = part.UnitCollection.FindObject("MilliMeter");
        if (mmUnit == null || !String.Equals(mmUnit.Abbreviation, "mm", StringComparison.Ordinal))
            throw new InvalidOperationException("Millimeter unit unavailable");

        // 1. Clean BREP solid prism with an inclined planar face (same geometry as v5_p1_fixture.cs).
        Body prismBody = CreateInclinedPrism(part, uf);
        Face inclinedFace;
        Point3d inclinedOrigin;
        Vector3d inclinedNormal;
        FindInclinedFace(prismBody, uf, out inclinedFace, out inclinedOrigin, out inclinedNormal);
        Edge prismHorizEdge;
        Point3d prismEdgeMid;
        FindBottomHorizontalEdge(prismBody, out prismHorizEdge, out prismEdgeMid);

        // 2. SK_MAIN on XY plane at z = 0.
        Sketch skMain = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
            new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
        Dictionary<string, Curve> mainCurves = new Dictionary<string, Curve>(StringComparer.Ordinal);
        Dictionary<string, SketchDimensionalConstraint> mainDims =
            new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);

        try
        {
            skMain.Activate(Sketch.ViewReorient.False);

            // Active curves: horizontal line, vertical line, partial arc, full circle arc.
            Line activeLineH = AddLine(part, skMain, new Point3d(0.0, 10.0, 0.0), new Point3d(20.0, 10.0, 0.0));
            Line activeLineV = AddLine(part, skMain, new Point3d(30.0, 10.0, 0.0), new Point3d(30.0, 22.0, 0.0));
            Arc activePartialArc = AddArc(part, skMain, new Point3d(50.0, 15.0, 0.0), 6.0, 0.0, Math.PI / 2.0);
            Arc activeFullCircle = AddArc(part, skMain, new Point3d(70.0, 15.0, 0.0), 5.0, 0.0, 2.0 * Math.PI);
            mainCurves["active_line_h"] = activeLineH;
            mainCurves["active_line_v"] = activeLineV;
            mainCurves["active_partial_arc"] = activePartialArc;
            mainCurves["active_full_circle"] = activeFullCircle;

            // Reference curves (converted to Reference below).
            Line refLine = AddLine(part, skMain, new Point3d(0.0, 35.0, 0.0), new Point3d(18.0, 35.0, 0.0));
            Arc refPartialArc = AddArc(part, skMain, new Point3d(50.0, 35.0, 0.0), 6.0, 0.0, 2.0 * Math.PI / 3.0);
            Arc refFullCircle = AddArc(part, skMain, new Point3d(70.0, 35.0, 0.0), 4.0, 0.0, 2.0 * Math.PI);
            mainCurves["ref_line"] = refLine;
            mainCurves["ref_partial_arc"] = refPartialArc;
            mainCurves["ref_full_circle"] = refFullCircle;

            // Driving HorizontalDim (20) and Driving VerticalDim (12).
            SketchDimensionalConstraint drivingHDim = CreateLineSpanDim(skMain, activeLineH,
                Sketch.ConstraintType.HorizontalDim, new Point3d(10.0, 14.0, 0.0), null,
                Sketch.DimensionOption.CreateAsDriving, "20");
            SketchDimensionalConstraint drivingVDim = CreateLineSpanDim(skMain, activeLineV,
                Sketch.ConstraintType.VerticalDim, new Point3d(34.0, 16.0, 0.0), null,
                Sketch.DimensionOption.CreateAsDriving, "12");
            mainDims["driving_h_dim"] = drivingHDim;
            mainDims["driving_v_dim"] = drivingVDim;

            // Reference HorizontalDim (created Driving with literal 15, then converted to Reference).
            Line refHDimLine = AddLine(part, skMain, new Point3d(0.0, 50.0, 0.0), new Point3d(15.0, 50.0, 0.0));
            mainCurves["ref_h_dim_line"] = refHDimLine;
            SketchDimensionalConstraint refHDim = CreateLineSpanDim(skMain, refHDimLine,
                Sketch.ConstraintType.HorizontalDim, new Point3d(7.5, 54.0, 0.0), null,
                Sketch.DimensionOption.CreateAsDriving, "15");
            mainDims["ref_h_dim"] = refHDim;

            // Reference VerticalDim with formula RHS (t24_base=10, t24_formula=t24_base+5).
            Line refVFormulaLine = AddLine(part, skMain, new Point3d(30.0, 50.0, 0.0), new Point3d(30.0, 65.0, 0.0));
            mainCurves["ref_v_formula_line"] = refVFormulaLine;
            part.Expressions.CreateWithUnits("t24_base=10", mmUnit);
            Expression formulaExpr = part.Expressions.CreateWithUnits("t24_formula=t24_base+5", mmUnit);
            SketchDimensionalConstraint refVFormulaDim = CreateLineSpanDim(skMain, refVFormulaLine,
                Sketch.ConstraintType.VerticalDim, new Point3d(34.0, 57.5, 0.0), formulaExpr,
                Sketch.DimensionOption.CreateAsDriving, null);
            if (refVFormulaDim.AssociatedExpression == null || refVFormulaDim.AssociatedExpression.Tag != formulaExpr.Tag)
                throw new InvalidOperationException("Formula VerticalDim did not bind formulaExpr");
            mainDims["ref_v_formula_dim"] = refVFormulaDim;

            // Driving HorizontalDim with formula RHS (t24_driving_formula=t24_base+7) to verify Driving-formula rejection.
            Line drivingHFormulaLine = AddLine(part, skMain, new Point3d(85.0, 50.0, 0.0), new Point3d(102.0, 50.0, 0.0));
            mainCurves["driving_h_formula_line"] = drivingHFormulaLine;
            Expression drivingFormulaExpr = part.Expressions.CreateWithUnits("t24_driving_formula=t24_base+7", mmUnit);
            SketchDimensionalConstraint drivingHFormulaDim = CreateLineSpanDim(skMain, drivingHFormulaLine,
                Sketch.ConstraintType.HorizontalDim, new Point3d(93.5, 54.0, 0.0), drivingFormulaExpr,
                Sketch.DimensionOption.CreateAsDriving, null);
            if (drivingHFormulaDim.AssociatedExpression == null || drivingHFormulaDim.AssociatedExpression.Tag != drivingFormulaExpr.Tag)
                throw new InvalidOperationException("Driving formula HorizontalDim did not bind drivingFormulaExpr");
            mainDims["driving_h_formula_dim"] = drivingHFormulaDim;

            // Standalone non-curve Sketch Point to verify exclusion from contour_candidates_before.
            Point skPoint = part.Points.CreatePoint(new Point3d(-20.0, 20.0, 0.0));
            skMain.AddGeometry(skPoint, Sketch.InferConstraintsOption.InferNoConstraints);

            // CreateAsReference HorizontalDim with expression = null (AssociatedExpression == null).
            Line createAsRefLine = AddLine(part, skMain, new Point3d(50.0, 50.0, 0.0), new Point3d(68.0, 50.0, 0.0));
            mainCurves["create_as_ref_line"] = createAsRefLine;
            SketchDimensionalConstraint createAsRefHDim = CreateLineSpanDim(skMain, createAsRefLine,
                Sketch.ConstraintType.HorizontalDim, new Point3d(59.0, 54.0, 0.0), null,
                Sketch.DimensionOption.CreateAsReference, null);
            if (createAsRefHDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Reference ||
                createAsRefHDim.AssociatedExpression != null)
                throw new InvalidOperationException("CreateAsReference HorizontalDim must be Reference with null AssociatedExpression");
            mainDims["create_as_ref_h_dim"] = createAsRefHDim;

            // Two Driving HorizontalDims sharing the same Expression (t24_shared).
            Expression sharedExpr = part.Expressions.CreateWithUnits("t24_shared=14", mmUnit);
            Line sharedLine1 = AddLine(part, skMain, new Point3d(0.0, 75.0, 0.0), new Point3d(14.0, 75.0, 0.0));
            Line sharedLine2 = AddLine(part, skMain, new Point3d(25.0, 75.0, 0.0), new Point3d(39.0, 75.0, 0.0));
            mainCurves["shared_line_1"] = sharedLine1;
            mainCurves["shared_line_2"] = sharedLine2;
            SketchDimensionalConstraint sharedHDim1 = CreateLineSpanDim(skMain, sharedLine1,
                Sketch.ConstraintType.HorizontalDim, new Point3d(7.0, 79.0, 0.0), sharedExpr,
                Sketch.DimensionOption.CreateAsDriving, null);
            SketchDimensionalConstraint sharedHDim2 = CreateLineSpanDim(skMain, sharedLine2,
                Sketch.ConstraintType.HorizontalDim, new Point3d(32.0, 79.0, 0.0), sharedExpr,
                Sketch.DimensionOption.CreateAsDriving, null);
            if (sharedHDim1.AssociatedExpression == null || sharedHDim2.AssociatedExpression == null ||
                sharedHDim1.AssociatedExpression.Tag != sharedHDim2.AssociatedExpression.Tag)
                throw new InvalidOperationException("Shared HorizontalDims must share one AssociatedExpression Tag");
            mainDims["shared_h_dim_1"] = sharedHDim1;
            mainDims["shared_h_dim_2"] = sharedHDim2;

            // Unsupported dimensions: DiameterDim, RadiusDim, AngularDim.
            SketchDimensionalConstraint diameterDim = skMain.CreateDiameterDimension(
                new Sketch.DimensionGeometry { Geometry = activeFullCircle, AssocType = Sketch.AssocType.None, AssocValue = 0 },
                new Point3d(78.0, 22.0, 0.0), null, Sketch.DimensionOption.CreateAsDriving);
            SketchDimensionalConstraint radiusDim = skMain.CreateRadialDimension(
                new Sketch.DimensionGeometry { Geometry = activePartialArc, AssocType = Sketch.AssocType.None, AssocValue = 0 },
                new Point3d(58.0, 22.0, 0.0), null, Sketch.DimensionOption.CreateAsDriving);
            Line angLine1 = AddLine(part, skMain, new Point3d(95.0, 10.0, 0.0), new Point3d(115.0, 10.0, 0.0));
            Line angLine2 = AddLine(part, skMain, new Point3d(95.0, 10.0, 0.0), new Point3d(109.0, 24.0, 0.0));
            mainCurves["ang_line_1"] = angLine1;
            mainCurves["ang_line_2"] = angLine2;
            SketchDimensionalConstraint angularDim = skMain.CreateDimension(
                Sketch.ConstraintType.AngularDim,
                new Sketch.DimensionGeometry
                {
                    Geometry = angLine1,
                    AssocType = Sketch.AssocType.None,
                    AssocValue = 0,
                    HelpPoint = new Point3d(105.0, 10.0, 0.0)
                },
                new Sketch.DimensionGeometry
                {
                    Geometry = angLine2,
                    AssocType = Sketch.AssocType.None,
                    AssocValue = 0,
                    HelpPoint = new Point3d(102.0, 17.0, 0.0)
                },
                new Point3d(110.0, 15.0, 0.0), null, Sketch.DimensionOption.CreateAsDriving);
            mainDims["diameter_dim"] = diameterDim;
            mainDims["radius_dim"] = radiusDim;
            mainDims["angular_dim"] = angularDim;

            // Unsupported curves: Ellipse, EllipticalArc, Spline.
            Ellipse fullEllipse = part.Curves.CreateEllipse(new Point3d(0.0, -30.0, 0.0),
                new Vector3d(1.0, 0.0, 0.0), new Vector3d(0.0, 1.0, 0.0), 8.0, 4.0, 0.0, 2.0 * Math.PI);
            skMain.AddGeometry(fullEllipse, Sketch.InferConstraintsOption.InferNoConstraints);
            Ellipse partialEllipse = part.Curves.CreateEllipse(new Point3d(25.0, -30.0, 0.0),
                new Vector3d(1.0, 0.0, 0.0), new Vector3d(0.0, 1.0, 0.0), 8.0, 4.0, 0.0, Math.PI);
            skMain.AddGeometry(partialEllipse, Sketch.InferConstraintsOption.InferNoConstraints);
            Spline spline = CreateCubicSpline(skMain, uf, new Point3d[]
            {
                new Point3d(45.0, -30.0, 0.0),
                new Point3d(50.0, -25.0, 0.0),
                new Point3d(55.0, -33.0, 0.0),
                new Point3d(60.0, -28.0, 0.0)
            });
            mainCurves["ellipse"] = fullEllipse;
            mainCurves["elliptical_arc"] = partialEllipse;
            mainCurves["spline"] = spline;

            // Associative CPROJ projected line from solid prism horizontal edge.
            Curve cprojLine = ProjectEdgeAssociative(part, skMain, prismHorizEdge, prismEdgeMid);
            if (!(cprojLine is Line))
                throw new InvalidOperationException("Expected associative CPROJ projection to produce a Line");
            mainCurves["cproj_line"] = cprojLine;

            // Convert selected reference curves and reference dimensions to Reference while active.
            ConvertObjectsToReference(part, new NXObject[]
            {
                refLine,
                refPartialArc,
                refFullCircle,
                refHDim.AssociatedDimension,
                refVFormulaDim.AssociatedDimension
            });

            skMain.Update();

            // Verify expected reference/active states before deactivation.
            RequireCurveStatus(uf, skMain, activeLineH, UFSket.ReferenceStatus.Active, "active_line_h");
            RequireCurveStatus(uf, skMain, activeLineV, UFSket.ReferenceStatus.Active, "active_line_v");
            RequireCurveStatus(uf, skMain, activePartialArc, UFSket.ReferenceStatus.Active, "active_partial_arc");
            RequireCurveStatus(uf, skMain, activeFullCircle, UFSket.ReferenceStatus.Active, "active_full_circle");
            RequireCurveStatus(uf, skMain, cprojLine, UFSket.ReferenceStatus.Active, "cproj_line");
            RequireCurveStatus(uf, skMain, refLine, UFSket.ReferenceStatus.Reference, "ref_line");
            RequireCurveStatus(uf, skMain, refPartialArc, UFSket.ReferenceStatus.Reference, "ref_partial_arc");
            RequireCurveStatus(uf, skMain, refFullCircle, UFSket.ReferenceStatus.Reference, "ref_full_circle");

            if (drivingHDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Driving ||
                drivingVDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Driving)
                throw new InvalidOperationException("Driving H/V dims did not retain Driving state");
            if (refHDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Reference ||
                refHDim.AssociatedExpression == null ||
                refHDim.AssociatedExpression.Units == null ||
                !String.Equals(refHDim.AssociatedExpression.Units.Abbreviation, "mm", StringComparison.Ordinal))
                throw new InvalidOperationException("ref_h_dim must be Reference with a mm AssociatedExpression");
            if (refVFormulaDim.DimensionState != SketchDimensionalConstraint.DimensionStateType.Reference ||
                refVFormulaDim.AssociatedExpression == null ||
                refVFormulaDim.AssociatedExpression.RightHandSide.IndexOf("t24_base", StringComparison.Ordinal) < 0)
                throw new InvalidOperationException("ref_v_formula_dim must be Reference with formula RHS");
        }
        finally
        {
            Sketch active = session.ActiveSketch;
            if (active != null && active.Tag == skMain.Tag)
                skMain.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
        }

        // 3. SK_INCLINED on the inclined planar face of the solid prism.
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

        // 4. SK_OTHER on XY plane at z = 30.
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
            otherCurves["other_active_line"] = otherLine;
            otherDims["other_driving_h_dim"] = otherDrivingH;
        }
        finally
        {
            Sketch active = session.ActiveSketch;
            if (active != null && active.Tag == skOther.Tag)
                skOther.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
        }

        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "t24_fixture_update");
        int updateErrors = session.UpdateManager.DoUpdate(mark);
        session.DeleteUndoMark(mark, "");
        if (updateErrors != 0)
            throw new InvalidOperationException("DoUpdate reported " + updateErrors + " errors");
        if (session.ActiveSketch != null)
            throw new InvalidOperationException("Expected no active sketch before save");
        if (part.PartUnits != BasePart.Units.Millimeters)
            throw new InvalidOperationException("Expected millimeter part");

        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            if (saved.NumberUnsavedParts != 0)
                throw new InvalidOperationException("Could not save T24 fixture part");
        if (uf.Part.IsModified(part.Tag))
            throw new InvalidOperationException("Expected clean IsModified == false after save");

        string manifest = BuildManifestJson(part, session, uf, prismBody,
            skMain, mainCurves, mainDims,
            skInclined, inclinedCurves, inclinedDims,
            skOther, otherCurves, otherDims);
        File.WriteAllText(evidence, manifest, new UTF8Encoding(false));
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

    private static void FindBottomHorizontalEdge(Body body, out Edge targetEdge, out Point3d midpoint)
    {
        foreach (Edge edge in body.GetEdges())
        {
            if (edge.SolidEdgeType != Edge.EdgeType.Linear) continue;
            Point3d a, b;
            edge.GetVertices(out a, out b);
            if (Math.Abs(a.Z - 4.0) < 1e-4 && Math.Abs(b.Z - 4.0) < 1e-4 &&
                Math.Abs(a.Y - (-7.0)) < 1e-4 && Math.Abs(b.Y - (-7.0)) < 1e-4 &&
                Math.Abs(b.X - a.X) > 20.0)
            {
                targetEdge = edge;
                midpoint = new Point3d(0.5 * (a.X + b.X), 0.5 * (a.Y + b.Y), 0.5 * (a.Z + b.Z));
                return;
            }
        }
        throw new InvalidOperationException("Expected bottom front horizontal prism edge not found");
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
            return (Sketch)builder.Commit();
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

    private static Curve ProjectEdgeAssociative(Part part, Sketch sketch, Edge sourceEdge, Point3d helpPoint)
    {
        Dictionary<Tag, bool> beforeTags = new Dictionary<Tag, bool>();
        foreach (NXObject obj in sketch.GetAllGeometry())
            if (obj != null) beforeTags[obj.Tag] = true;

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
            SelectionIntentRule rule = part.ScRuleFactory.CreateRuleEdgeDumb(new Edge[] { sourceEdge });
            section.AddToSection(new SelectionIntentRule[] { rule }, sourceEdge, null, null,
                helpPoint, Section.Mode.Create, false);
            builder.CommitOperation();
        }
        finally
        {
            builder.Destroy();
        }

        List<Curve> added = new List<Curve>();
        foreach (NXObject obj in sketch.GetAllGeometry())
        {
            if (obj == null || beforeTags.ContainsKey(obj.Tag)) continue;
            Curve curve = obj as Curve;
            if (curve != null) added.Add(curve);
        }
        if (added.Count != 1)
            throw new InvalidOperationException("Expected exactly one CPROJ curve, got " + added.Count);
        return added[0];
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
        Sketch skMain, Dictionary<string, Curve> mainCurves, Dictionary<string, SketchDimensionalConstraint> mainDims,
        Sketch skInclined, Dictionary<string, Curve> inclinedCurves, Dictionary<string, SketchDimensionalConstraint> inclinedDims,
        Sketch skOther, Dictionary<string, Curve> otherCurves, Dictionary<string, SketchDimensionalConstraint> otherDims)
    {
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("{");
        sb.Append("  \"part\": ").Append(JsonString(part.FullPath)).AppendLine(",");
        sb.Append("  \"build\": ").Append(JsonString(session.GetEnvironmentVariableValue("NX_FULL_VERSION"))).AppendLine(",");
        sb.Append("  \"modified_after_save\": ").Append(uf.Part.IsModified(part.Tag) ? "true" : "false").AppendLine(",");
        sb.Append("  \"prism_body_journal_id\": ").Append(JsonString(prismBody.JournalIdentifier)).AppendLine(",");
        sb.AppendLine("  \"sketches\": {");
        AppendSketchManifest(sb, "sk_main", skMain, uf, mainCurves, mainDims, true);
        AppendSketchManifest(sb, "sk_inclined", skInclined, uf, inclinedCurves, inclinedDims, true);
        AppendSketchManifest(sb, "sk_other", skOther, uf, otherCurves, otherDims, false);
        sb.AppendLine("  }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void AppendSketchManifest(StringBuilder sb, string key, Sketch sketch, UFSession uf,
        Dictionary<string, Curve> curves, Dictionary<string, SketchDimensionalConstraint> dims, bool trailingComma)
    {
        sb.Append("    ").Append(JsonString(key)).AppendLine(": {");
        sb.Append("      \"sketch_journal_id\": ").Append(JsonString(sketch.JournalIdentifier)).AppendLine(",");
        sb.Append("      \"sketch_tag\": ").Append(JsonString(sketch.Tag.ToString())).AppendLine(",");
        sb.Append("      \"feature_journal_id\": ").Append(JsonString(sketch.Feature.JournalIdentifier)).AppendLine(",");
        sb.AppendLine("      \"curves\": {");
        int cIdx = 0;
        foreach (KeyValuePair<string, Curve> entry in curves)
        {
            UFSket.ReferenceStatus status;
            uf.Sket.AskReferenceStatus(sketch.Tag, entry.Value.Tag, out status);
            sb.Append("        ").Append(JsonString(entry.Key)).Append(": {");
            sb.Append("\"journal_id\": ").Append(JsonString(entry.Value.JournalIdentifier)).Append(", ");
            sb.Append("\"tag\": ").Append(JsonString(entry.Value.Tag.ToString())).Append(", ");
            sb.Append("\"object_type\": ").Append(JsonString(entry.Value.GetType().Name)).Append(", ");
            sb.Append("\"reference_status\": ").Append(JsonString(status.ToString()));
            sb.Append("}").Append(++cIdx < curves.Count ? "," : "").AppendLine();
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
