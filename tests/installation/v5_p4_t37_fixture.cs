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

public static class T37Fixture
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
        internal string M4Selector;
        internal string M4SupportBodyKey;
        internal Body M4SupportBody;
    }

    private sealed class BodyRecord
    {
        internal string Key;
        internal string Name;
        internal string Zone;
        internal string Role;
        internal string SketchKey;
        internal Feature Feature;
        internal Body Body;
        internal bool ExpectSolid;
        internal bool ExpectAxisAligned;
        internal double? ExpectedVolumeMm3;
        internal double? ExpectedSurfaceAreaMm2;
        internal double[] ExpectedDimensionsMm;
        internal double[] ExpectedBboxMm;
        internal Dictionary<string, string> NamedEdges;
        internal List<string> AllEdgeIds;
    }

    public static void Main(string[] args)
    {
        string rawOutput = Environment.GetEnvironmentVariable("UG11_T37_PRT");
        string rawEvidence = Environment.GetEnvironmentVariable("UG11_T37_FIXTURE_EVIDENCE");
        if (String.IsNullOrWhiteSpace(rawOutput) || String.IsNullOrWhiteSpace(rawEvidence))
            throw new InvalidOperationException("UG11_T37_PRT and UG11_T37_FIXTURE_EVIDENCE must be set");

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

        List<SketchRecord> sketches = new List<SketchRecord>();
        List<BodyRecord> bodies = new List<BodyRecord>();

        // =========================================================================
        // Zone 1 (Y around 0): box_single (40x30x20 mm, Sketch_Single with X=40, Y=30)
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "box_single", "BOX_SINGLE", "zone1", "single_x_blend_and_t42_upstream_target",
            0.0, 0.0, 40.0, 30.0, 0.0, 20.0, true, "sketch_single", "Sketch_Single");

        // =========================================================================
        // Zone 2: box_multi_2 for two diagonal z edges
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "box_multi_2", "BOX_MULTI_2", "zone2", "two_diagonal_z_edges",
            0.0, 200.0, 40.0, 30.0, 0.0, 20.0, false);

        // =========================================================================
        // Zone 3: box_multi_4 for four parallel y edges
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "box_multi_4", "BOX_MULTI_4", "zone3", "four_parallel_y_edges",
            0.0, 400.0, 40.0, 30.0, 0.0, 20.0, false);

        // =========================================================================
        // Zone 4 (Y around 600 & 800): box_rollback, box_m4_target, box_m4_safe
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "box_rollback", "BOX_ROLLBACK", "zone4", "sibling_stale_plan_target",
            0.0, 600.0, 40.0, 30.0, 0.0, 20.0, false);

        BodyRecord m4TargetRec = AddBoxBody(part, session, sketches, bodies,
            "box_m4_target", "BOX_M4_TARGET", "zone4", "m4_rollback_support_body",
            0.0, 800.0, 40.0, 30.0, 0.0, 20.0, false);
        // Place M4 sketch within 2 mm of the top-front edge (y=800, z=20):
        // origin=(20, 807, 20), 10x10 rect -> X in [15,25], Y in [802,812].
        // A 5 mm radius blend on y=800,z=20 shrinks top face to Y in [805,830], violating M4 domain!
        SketchRecord m4TargetSketchRec = AddM4TopFaceSketch(part, session, uf, sketches,
            "sk_m4_target", "SK_M4_TARGET", "zone4", "m4_face_selector_near_edge_sketch",
            m4TargetRec, 20.0, new Point3d(20.0, 807.0, 20.0));

        BodyRecord m4SafeRec = AddBoxBody(part, session, sketches, bodies,
            "box_m4_safe", "BOX_M4_SAFE", "zone4", "m4_preserved_support_body",
            100.0, 800.0, 40.0, 30.0, 0.0, 20.0, false);
        SketchRecord m4SafeSketchRec = AddM4TopFaceSketch(part, session, uf, sketches,
            "sk_m4_safe", "SK_M4_SAFE", "zone4", "m4_face_selector_centered_sketch",
            m4SafeRec, 20.0, new Point3d(120.0, 815.0, 20.0));

        // =========================================================================
        // Zone 5 (Y around 1000): Negative geometry bodies (cyl_body, rotated_box, sheet_body)
        // =========================================================================
        // 5a: cyl_body (radius 10 mm at (15, 1015, 0), extruded 0..20)
        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            Arc circle = null;
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                circle = AddArc(part, sk, new Point3d(15.0, 1015.0, 0.0), 10.0, 0.0, 2.0 * Math.PI);
                sk.CreateFixedConstraint(PointGeometry(circle, Sketch.ConstraintPointType.ArcCenter));
                sk.Update();
                curves["cyl_circle"] = circle;
                RequireCleanSolverStatus(sk, "sk_cyl_body (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_CYL_BODY");
            sketches.Add(new SketchRecord
            {
                Key = "sk_cyl_body",
                Name = "SK_CYL_BODY",
                Zone = "zone5",
                Role = "negative_cylinder_circle_sketch",
                Sketch = sk,
                Curves = curves,
                Dims = dims
            });

            Feature cylFeat;
            Body cylBody;
            CreateNativeExtrude(part, sk, circle, new Point3d(25.0, 1015.0, 0.0), 0.0, 20.0,
                NXOpen.GeometricUtilities.FeatureOptions.BodyStyle.Solid, "CYL_BODY",
                out cylFeat, out cylBody);
            if (!cylBody.IsSolidBody)
                throw new InvalidOperationException("Expected solid body for cyl_body");
            bodies.Add(new BodyRecord
            {
                Key = "cyl_body",
                Name = "CYL_BODY",
                Zone = "zone5",
                Role = "negative_unsupported_cylinder_solid",
                SketchKey = "sk_cyl_body",
                Feature = cylFeat,
                Body = cylBody,
                ExpectSolid = true,
                ExpectAxisAligned = true,
                ExpectedVolumeMm3 = Math.PI * 100.0 * 20.0,
                ExpectedSurfaceAreaMm2 = null,
                ExpectedDimensionsMm = new double[] { 20.0, 20.0, 20.0 },
                ExpectedBboxMm = new double[] { 5.0, 1005.0, 0.0, 25.0, 1025.0, 20.0 },
                NamedEdges = new Dictionary<string, string>(StringComparer.Ordinal),
                AllEdgeIds = new List<string>()
            });
        }

        // 5b: rotated_box (30x20x20 mm rotated 30 deg around Z at (100, 1000, 0))
        {
            double rad = 30.0 * Math.PI / 180.0;
            Vector3d rotX = new Vector3d(Math.Cos(rad), Math.Sin(rad), 0.0);
            Point3d rotOrigin = new Point3d(100.0, 1000.0, 0.0);
            Sketch sk = CreateWorldSketch(part, rotOrigin, new Vector3d(0.0, 0.0, 1.0), rotX);
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            Line rotSeed = null;
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                Matrix3x3 m = sk.Orientation.Element;
                Vector3d ux = new Vector3d(m.Xx, m.Xy, m.Xz);
                Vector3d uy = new Vector3d(m.Yx, m.Yy, m.Yz);
                Line[] rect = AddConstrainedRectangleInFrame(part, sk, sk.Origin, ux, uy, 0.0, 0.0, 30.0, 20.0);
                rotSeed = rect[0];
                curves["rect_bottom"] = rect[0];
                curves["rect_right"] = rect[1];
                curves["rect_top"] = rect[2];
                curves["rect_left"] = rect[3];
                sk.Update();
                RequireCleanSolverStatus(sk, "sk_rotated_box (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_ROTATED_BOX");
            sketches.Add(new SketchRecord
            {
                Key = "sk_rotated_box",
                Name = "SK_ROTATED_BOX",
                Zone = "zone5",
                Role = "negative_rotated_30deg_box_sketch",
                Sketch = sk,
                Curves = curves,
                Dims = dims
            });

            Feature rotFeat;
            Body rotBody;
            CreateNativeExtrudeBlock(part, sk, rotSeed, 0.0, 20.0, "ROTATED_BOX", out rotFeat, out rotBody);
            bodies.Add(new BodyRecord
            {
                Key = "rotated_box",
                Name = "ROTATED_BOX",
                Zone = "zone5",
                Role = "negative_unsupported_rotated_box",
                SketchKey = "sk_rotated_box",
                Feature = rotFeat,
                Body = rotBody,
                ExpectSolid = true,
                ExpectAxisAligned = false,
                ExpectedVolumeMm3 = 30.0 * 20.0 * 20.0,
                ExpectedSurfaceAreaMm2 = null,
                ExpectedDimensionsMm = new double[] { 30.0, 20.0, 20.0 },
                ExpectedBboxMm = new double[] {
                    rotOrigin.X - 20.0 * Math.Sin(rad), rotOrigin.Y, 0.0,
                    rotOrigin.X + 30.0 * Math.Cos(rad),
                    rotOrigin.Y + 30.0 * Math.Sin(rad) + 20.0 * Math.Cos(rad), 20.0
                },
                NamedEdges = new Dictionary<string, string>(StringComparer.Ordinal),
                AllEdgeIds = new List<string>()
            });
        }

        // 5c: sheet_body (open line 20 mm at (200, 1000, 0), extruded 0..15)
        {
            Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
                new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
            Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
            Dictionary<string, SketchDimensionalConstraint> dims =
                new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal);
            Line openSeg = null;
            try
            {
                sk.Activate(Sketch.ViewReorient.False);
                openSeg = AddLine(part, sk, new Point3d(200.0, 1000.0, 0.0), new Point3d(220.0, 1000.0, 0.0));
                sk.CreateHorizontalConstraint(WholeCurveGeometry(openSeg));
                sk.CreateFixedConstraint(PointGeometry(openSeg, Sketch.ConstraintPointType.StartVertex));
                sk.Update();
                curves["sheet_line"] = openSeg;
                RequireCleanSolverStatus(sk, "sk_sheet_body (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_SHEET_BODY");
            sketches.Add(new SketchRecord
            {
                Key = "sk_sheet_body",
                Name = "SK_SHEET_BODY",
                Zone = "zone5",
                Role = "negative_sheet_open_line",
                Sketch = sk,
                Curves = curves,
                Dims = dims
            });

            Feature sheetFeat;
            Body sheetBody;
            CreateNativeExtrudeSheet(part, sk, openSeg, 0.0, 15.0, "SHEET_BODY", out sheetFeat, out sheetBody);
            bodies.Add(new BodyRecord
            {
                Key = "sheet_body",
                Name = "SHEET_BODY",
                Zone = "zone5",
                Role = "negative_unsupported_sheet_body",
                SketchKey = "sk_sheet_body",
                Feature = sheetFeat,
                Body = sheetBody,
                ExpectSolid = false,
                ExpectAxisAligned = true,
                ExpectedVolumeMm3 = null,
                ExpectedSurfaceAreaMm2 = 300.0,
                ExpectedDimensionsMm = new double[] { 20.0, 0.0, 15.0 },
                ExpectedBboxMm = new double[] { 200.0, 1000.0, 0.0, 220.0, 1000.0, 15.0 },
                NamedEdges = new Dictionary<string, string>(StringComparer.Ordinal),
                AllEdgeIds = new List<string>()
            });
        }

        // =========================================================================
        // Zone 6 (Y around 1200): box_bystander (30x25x15 mm = 11250 mm3)
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "box_bystander", "BOX_BYSTANDER", "zone6", "invariant_bystander_solid",
            0.0, 1200.0, 30.0, 25.0, 0.0, 15.0, false);

        // =========================================================================
        // Zone 7: independent chamfer target alongside existing blends
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "box_cross_chamfer", "BOX_CROSS_CHAMFER", "zone7", "cross_feature_chamfer_target",
            0.0, 1400.0, 40.0, 30.0, 0.0, 20.0, false);

        // =========================================================================
        // Persist UG11 M4 FACE_SELECTOR attributes, update, verify, collect edges, save
        // =========================================================================
        PersistM4SelectorAttributes(m4TargetSketchRec, m4TargetRec.Body);
        PersistM4SelectorAttributes(m4SafeSketchRec, m4SafeRec.Body);

        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "t37_fixture_update");
        int updateErrors = session.UpdateManager.DoUpdate(mark);
        session.DeleteUndoMark(mark, "");
        if (updateErrors != 0)
            throw new InvalidOperationException("DoUpdate reported " + updateErrors + " errors");
        if (session.ActiveSketch != null)
            throw new InvalidOperationException("Expected no active sketch before save");
        if (part.PartUnits != BasePart.Units.Millimeters)
            throw new InvalidOperationException("Expected millimeter part");

        VerifyM4BodyAttributeUnchanged(m4TargetSketchRec, m4TargetRec.Body);
        VerifyM4BodyAttributeUnchanged(m4SafeSketchRec, m4SafeRec.Body);

        for (int i = 0; i < sketches.Count; i++)
            RequireCleanSolverStatus(sketches[i].Sketch, sketches[i].Key + " (post-DoUpdate)");

        Body[] allPartBodies = part.Bodies.ToArray();
        if (allPartBodies.Length != bodies.Count)
            throw new InvalidOperationException("Expected " + bodies.Count + " bodies, found " + allPartBodies.Length);

        for (int i = 0; i < bodies.Count; i++)
        {
            BodyRecord bRec = bodies[i];
            if (bRec.ExpectSolid)
            {
                if (!bRec.Body.IsSolidBody)
                    throw new InvalidOperationException("Expected solid body for " + bRec.Key);
                double vol = MeasureBodyVolume(part, bRec.Body);
                if (Math.Abs(vol - bRec.ExpectedVolumeMm3.Value) > 1e-2)
                    throw new InvalidOperationException("Body " + bRec.Key + " expected volume " +
                        bRec.ExpectedVolumeMm3.Value + ", got " + vol);
            }
            else
            {
                if (bRec.Body.IsSolidBody || !bRec.Body.IsSheetBody)
                    throw new InvalidOperationException("Expected sheet body for " + bRec.Key);
                double area = MeasureBodySurfaceArea(part, bRec.Body);
                if (Math.Abs(area - bRec.ExpectedSurfaceAreaMm2.Value) > 1e-2)
                    throw new InvalidOperationException("Sheet " + bRec.Key + " expected area " +
                        bRec.ExpectedSurfaceAreaMm2.Value + ", got " + area);
            }
            if (bRec.ExpectedBboxMm != null)
            {
                double[] bbox = MeasureBodyBbox(uf, bRec.Body);
                for (int j = 0; j < 6; j++)
                {
                    if (Math.Abs(bbox[j] - bRec.ExpectedBboxMm[j]) > 1e-4)
                        throw new InvalidOperationException("Body " + bRec.Key + " bbox[" + j + "] expected " +
                            bRec.ExpectedBboxMm[j] + ", got " + bbox[j]);
                }
            }
            PopulateEdgeMetadata(bRec);
        }

        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            if (saved.NumberUnsavedParts != 0)
                throw new InvalidOperationException("Could not save T37 fixture part");
        if (uf.Part.IsModified(part.Tag))
            throw new InvalidOperationException("Expected clean IsModified == false after save");

        string manifest = BuildManifestJson(part, session, uf, sketches, bodies);
        File.WriteAllText(evidence, manifest, new UTF8Encoding(false));
    }

    private static void PopulateEdgeMetadata(BodyRecord bRec)
    {
        Edge[] edges = bRec.Body.GetEdges();
        if (edges == null || edges.Length == 0)
            throw new InvalidOperationException("Body " + bRec.Key + " has no edges");
        List<string> allIds = new List<string>(edges.Length);
        for (int i = 0; i < edges.Length; i++)
        {
            Edge e = edges[i];
            if (e == null || String.IsNullOrEmpty(e.JournalIdentifier))
                throw new InvalidOperationException("Body " + bRec.Key + " has edge without journal identifier");
            allIds.Add(e.JournalIdentifier);
        }
        allIds.Sort(StringComparer.Ordinal);
        bRec.AllEdgeIds = allIds;

        Dictionary<string, string> named = new Dictionary<string, string>(StringComparer.Ordinal);
        named["any_edge"] = allIds[0];

        if (bRec.ExpectSolid && bRec.ExpectAxisAligned && bRec.ExpectedBboxMm != null && edges.Length == 12)
        {
            double x0 = bRec.ExpectedBboxMm[0], y0 = bRec.ExpectedBboxMm[1], z0 = bRec.ExpectedBboxMm[2];
            double x1 = bRec.ExpectedBboxMm[3], y1 = bRec.ExpectedBboxMm[4], z1 = bRec.ExpectedBboxMm[5];

            for (int i = 0; i < edges.Length; i++)
            {
                Edge e = edges[i];
                if (e.SolidEdgeType != Edge.EdgeType.Linear) continue;
                Point3d pa, pb;
                e.GetVertices(out pa, out pb);

                if (Spans(pa.X, pb.X, x0, x1))
                    SetUniqueNamedEdge(named, "x_" + Side(pa.Z, z0, z1, "bottom", "top") + "_" +
                        Side(pa.Y, y0, y1, "front", "back"), e.JournalIdentifier, bRec.Key);
                else if (Spans(pa.Y, pb.Y, y0, y1))
                    SetUniqueNamedEdge(named, "y_" + Side(pa.Z, z0, z1, "bottom", "top") + "_" +
                        Side(pa.X, x0, x1, "left", "right"), e.JournalIdentifier, bRec.Key);
                else if (Spans(pa.Z, pb.Z, z0, z1))
                    SetUniqueNamedEdge(named, "z_" + Side(pa.Y, y0, y1, "front", "back") + "_" +
                        Side(pa.X, x0, x1, "left", "right"), e.JournalIdentifier, bRec.Key);
            }
            if (named.Count != 13) // Twelve box edges plus any_edge.
                throw new InvalidOperationException("Failed to identify canonical box edges for " + bRec.Key);
        }
        bRec.NamedEdges = named;
    }

    private static bool Spans(double a, double b, double low, double high)
    {
        return (Near(a, low) && Near(b, high)) || (Near(a, high) && Near(b, low));
    }

    private static string Side(double value, double low, double high, string lowName, string highName)
    {
        if (Near(value, low)) return lowName;
        if (Near(value, high)) return highName;
        throw new InvalidOperationException("Unexpected box edge coordinate: " + value);
    }

    private static void SetUniqueNamedEdge(Dictionary<string, string> named, string key, string value, string bodyKey)
    {
        if (named.ContainsKey(key))
            throw new InvalidOperationException("Duplicate edge match for " + bodyKey + "." + key);
        named[key] = value;
    }

    private static bool Near(double a, double b)
    {
        return Math.Abs(a - b) <= 1e-5;
    }

    private static BodyRecord AddBoxBody(Part part, Session session,
        List<SketchRecord> sketches, List<BodyRecord> bodies,
        string bodyKey, string bodyName, string zone, string role,
        double x0, double y0, double width, double height, double zStart, double zEnd,
        bool addDrivingDims)
    {
        return AddBoxBody(part, session, sketches, bodies, bodyKey, bodyName, zone, role,
            x0, y0, width, height, zStart, zEnd, addDrivingDims,
            "sk_" + bodyKey, "SK_" + bodyName);
    }

    private static BodyRecord AddBoxBody(Part part, Session session,
        List<SketchRecord> sketches, List<BodyRecord> bodies,
        string bodyKey, string bodyName, string zone, string role,
        double x0, double y0, double width, double height, double zStart, double zEnd,
        bool addDrivingDims, string sketchKey, string sketchName)
    {
        Line seed;
        SketchRecord skRec = CreateRectSketchRecord(part, session, sketchKey, sketchName,
            zone, role + "_sketch", x0, y0, width, height, addDrivingDims, out seed);
        sketches.Add(skRec);

        Feature feat;
        Body body;
        CreateNativeExtrudeBlock(part, skRec.Sketch, seed, zStart, zEnd, bodyName, out feat, out body);
        BodyRecord rec = new BodyRecord
        {
            Key = bodyKey,
            Name = bodyName,
            Zone = zone,
            Role = role,
            SketchKey = sketchKey,
            Feature = feat,
            Body = body,
            ExpectSolid = true,
            ExpectAxisAligned = true,
            ExpectedVolumeMm3 = width * height * (zEnd - zStart),
            ExpectedSurfaceAreaMm2 = null,
            ExpectedDimensionsMm = new double[] { width, height, zEnd - zStart },
            ExpectedBboxMm = new double[] { x0, y0, zStart, x0 + width, y0 + height, zEnd },
            NamedEdges = new Dictionary<string, string>(StringComparer.Ordinal),
            AllEdgeIds = new List<string>()
        };
        bodies.Add(rec);
        return rec;
    }

    private static SketchRecord AddM4TopFaceSketch(Part part, Session session, UFSession uf,
        List<SketchRecord> sketches, string sketchKey, string sketchName, string zone, string role,
        BodyRecord supportBodyRec, double expectedZ, Point3d faceOrigin)
    {
        Face topFace = FindTopPlanarFace(uf, supportBodyRec.Body, expectedZ);
        Vector3d faceNormal = new Vector3d(0.0, 0.0, 1.0);
        Vector3d faceX = new Vector3d(1.0, 0.0, 0.0);
        Plane supportPlane = part.Planes.CreatePlane(
            PlaneTypes.MethodType.Coincident,
            PlaneTypes.AlternateType.One,
            faceOrigin,
            faceNormal,
            null,
            false,
            false,
            new NXObject[] { topFace });
        Sketch sk = CommitSketchOnPlane(part, supportPlane, faceOrigin, faceX);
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
            if (Dist3(o, faceOrigin) > 1e-5 ||
                Math.Abs(un.X) + Math.Abs(un.Y) + Math.Abs(un.Z - 1.0) > 1e-5)
                throw new InvalidOperationException(sketchKey + " frame did not match " + supportBodyRec.Key + " top face");

            Line[] rect = AddConstrainedRectangleInFrame(part, sk, o, ux, uy, -5.0, -5.0, 10.0, 10.0);
            curves["rect_bottom"] = rect[0];
            curves["rect_right"] = rect[1];
            curves["rect_top"] = rect[2];
            curves["rect_left"] = rect[3];

            SketchDimensionalConstraint widthDim = CreateLineSpanDim(sk, rect[0],
                Sketch.ConstraintType.HorizontalDim, LocalPoint(o, ux, uy, 0.0, -8.0), null,
                Sketch.DimensionOption.CreateAsDriving, "10");
            SketchDimensionalConstraint heightDim = CreateLineSpanDim(sk, rect[3],
                Sketch.ConstraintType.VerticalDim, LocalPoint(o, ux, uy, -8.0, 0.0), null,
                Sketch.DimensionOption.CreateAsDriving, "10");
            sk.Update();
            AssertDrivingMmDim(widthDim, 10.0, sketchKey + ".width_dim");
            AssertDrivingMmDim(heightDim, 10.0, sketchKey + ".height_dim");
            RequireWellConstrained(sk, sketchKey);
            dims["width_dim"] = widthDim;
            dims["height_dim"] = heightDim;
        }
        finally { DeactivateIfActive(session, sk); }
        sk.SetName(sketchName);
        SketchRecord rec = new SketchRecord
        {
            Key = sketchKey,
            Name = sketchName,
            Zone = zone,
            Role = role,
            Sketch = sk,
            Curves = curves,
            Dims = dims,
            M4Selector = "outermost positive Z side",
            M4SupportBodyKey = supportBodyRec.Key,
            M4SupportBody = supportBodyRec.Body
        };
        sketches.Add(rec);
        return rec;
    }

    private static void PersistM4SelectorAttributes(SketchRecord faceSketchRec, Body supportBody)
    {
        faceSketchRec.Sketch.Feature.SetUserAttribute(
            "NX_SKETCH_MCP_M4_SELECTOR", 0, faceSketchRec.M4Selector, Update.Option.Now);
        faceSketchRec.Sketch.Feature.SetUserAttribute(
            "NX_SKETCH_MCP_M4_BODY", 0, supportBody.JournalIdentifier, Update.Option.Now);
        faceSketchRec.Sketch.Feature.SetUserAttribute(
            "NX_SKETCH_MCP_M4_IN_DOMAIN", 0, "true", Update.Option.Now);
        faceSketchRec.Sketch.Feature.SetUserAttribute(
            "NX_SKETCH_MCP_M4_BOUNDARY_METHOD", 0,
            "linear-exact+circular-chord-0.001mm-clearance-0.002mm-v1", Update.Option.Now);
    }

    private static void VerifyM4BodyAttributeUnchanged(SketchRecord faceSketchRec, Body supportBody)
    {
        string persistedM4Body = faceSketchRec.Sketch.Feature.GetStringUserAttribute("NX_SKETCH_MCP_M4_BODY", 0);
        if (!String.Equals(persistedM4Body, supportBody.JournalIdentifier, StringComparison.Ordinal))
            throw new InvalidOperationException(faceSketchRec.Key + " M4 support body JID drifted after DoUpdate: " +
                persistedM4Body + " != " + supportBody.JournalIdentifier);
    }

    private static SketchRecord CreateRectSketchRecord(Part part, Session session, string key, string name,
        string zone, string role, double x0, double y0, double width, double height,
        bool addDrivingDims, out Line bottomSeed)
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
            bottomSeed = rect[0];
            curves["rect_bottom"] = rect[0];
            curves["rect_right"] = rect[1];
            curves["rect_top"] = rect[2];
            curves["rect_left"] = rect[3];
            if (addDrivingDims)
            {
                SketchDimensionalConstraint widthDim = CreateLineSpanDim(sk, rect[0],
                    Sketch.ConstraintType.HorizontalDim, new Point3d(x0 + 0.5 * width, y0 - 3.0, 0.0), null,
                    Sketch.DimensionOption.CreateAsDriving, width.ToString("R", CultureInfo.InvariantCulture));
                SketchDimensionalConstraint heightDim = CreateLineSpanDim(sk, rect[3],
                    Sketch.ConstraintType.VerticalDim, new Point3d(x0 - 3.0, y0 + 0.5 * height, 0.0), null,
                    Sketch.DimensionOption.CreateAsDriving, height.ToString("R", CultureInfo.InvariantCulture));
                sk.Update();
                AssertDrivingMmDim(widthDim, width, key + ".width_dim");
                AssertDrivingMmDim(heightDim, height, key + ".height_dim");
                RequireWellConstrained(sk, key);
                dims["width_dim"] = widthDim;
                dims["height_dim"] = heightDim;
            }
            else
            {
                sk.Update();
                RequireCleanSolverStatus(sk, key + " (active)");
            }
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
            Dims = dims
        };
    }

    private static Line[] AddConstrainedRectangle(Part part, Sketch sketch,
        double x0, double y0, double width, double height)
    {
        return AddConstrainedRectangleInFrame(part, sketch,
            new Point3d(0.0, 0.0, 0.0),
            new Vector3d(1.0, 0.0, 0.0),
            new Vector3d(0.0, 1.0, 0.0),
            x0, y0, width, height);
    }

    private static Line[] AddConstrainedRectangleInFrame(Part part, Sketch sketch,
        Point3d origin, Vector3d ux, Vector3d uy,
        double u0, double v0, double width, double height)
    {
        Point3d p0 = LocalPoint(origin, ux, uy, u0, v0);
        Point3d p1 = LocalPoint(origin, ux, uy, u0 + width, v0);
        Point3d p2 = LocalPoint(origin, ux, uy, u0 + width, v0 + height);
        Point3d p3 = LocalPoint(origin, ux, uy, u0, v0 + height);

        Line bot = AddLine(part, sketch, p0, p1);
        Line rgt = AddLine(part, sketch, p1, p2);
        Line top = AddLine(part, sketch, p2, p3);
        Line lft = AddLine(part, sketch, p3, p0);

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
        CreateNativeExtrude(part, sketch, seedLine, seedLine.StartPoint, zStart, zEnd,
            NXOpen.GeometricUtilities.FeatureOptions.BodyStyle.Solid, bodyName,
            out extrudeFeature, out body);
        if (!body.IsSolidBody)
            throw new InvalidOperationException("Expected solid body for " + bodyName);
    }

    private static void CreateNativeExtrudeSheet(Part part, Sketch sketch, Line seedLine,
        double zStart, double zEnd, string bodyName, out Feature extrudeFeature, out Body body)
    {
        CreateNativeExtrude(part, sketch, seedLine, seedLine.StartPoint, zStart, zEnd,
            NXOpen.GeometricUtilities.FeatureOptions.BodyStyle.Sheet, bodyName,
            out extrudeFeature, out body);
        if (body.IsSolidBody || !body.IsSheetBody)
            throw new InvalidOperationException("Expected sheet body for " + bodyName);
    }

    private static void CreateNativeExtrude(Part part, Sketch sketch, NXObject seedCurve, Point3d helpPoint,
        double zStart, double zEnd, NXOpen.GeometricUtilities.FeatureOptions.BodyStyle style,
        string bodyName, out Feature extrudeFeature, out Body body)
    {
        Section section = part.Sections.CreateSection(0.0095, 0.01, 0.5);
        CurveFeatureRule rule = part.ScRuleFactory.CreateRuleCurveFeature(new Feature[] { sketch.Feature });
        section.SetAllowedEntityTypes(Section.AllowTypes.OnlyCurves);
        section.SetAllowRefCrvs(false);
        section.AddToSection(new SelectionIntentRule[] { rule }, seedCurve, null, null,
            helpPoint, Section.Mode.Create, false);

        Direction dir = part.Directions.CreateDirection(sketch.Origin, new Vector3d(0.0, 0.0, 1.0),
            SmartObject.UpdateOption.WithinModeling);

        ExtrudeBuilder builder = part.Features.CreateExtrudeBuilder(null);
        try
        {
            builder.Section = section;
            builder.Direction = dir;
            builder.FeatureOptions.BodyType = style;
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
        if (createdBodies == null || createdBodies.Length != 1 || createdBodies[0] == null)
            throw new InvalidOperationException("Expected exactly 1 body for " + bodyName);
        body = createdBodies[0];
        body.SetName(bodyName);
    }

    private static Face FindTopPlanarFace(UFSession uf, Body body, double expectedZ)
    {
        Face[] faces = body.GetFaces();
        Face match = null;
        int matchCount = 0;
        for (int i = 0; i < faces.Length; i++)
        {
            Face f = faces[i];
            int ufType;
            double[] pt = new double[3];
            double[] dir = new double[3];
            double[] box = new double[6];
            double radius;
            double radiusData;
            int normDir;
            uf.Modl.AskFaceData(f.Tag, out ufType, pt, dir, box, out radius, out radiusData, out normDir);
            if (ufType == UFConstants.UF_MODL_PLANAR_FACE && dir[2] > 0.999 && Math.Abs(pt[2] - expectedZ) < 1e-4)
            {
                match = f;
                matchCount++;
            }
        }
        if (matchCount != 1 || match == null)
            throw new InvalidOperationException("Expected 1 top planar face at z=" + expectedZ + ", found " + matchCount);
        return match;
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

    private static void RequireWellConstrained(Sketch sketch, string label)
    {
        int dof;
        Sketch.Status st = sketch.GetStatus(out dof);
        if (st != Sketch.Status.WellConstrained || dof != 0)
            throw new InvalidOperationException(label + " expected WellConstrained (dof=0), got " + st + " (dof=" + dof + ")");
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

    private static double MeasureBodySurfaceArea(Part part, Body body)
    {
        Unit areaUnit = part.UnitCollection.FindObject("SquareMilliMeter");
        Unit lengthUnit = part.UnitCollection.FindObject("MilliMeter");
        Face[] faces = body.GetFaces();
        double total = 0.0;
        for (int i = 0; i < faces.Length; i++)
        {
            MeasureFaces measured = part.MeasureManager.NewFaceProperties(
                areaUnit, lengthUnit, 0.999999, new IParameterizedSurface[] { faces[i] });
            try
            {
                if (measured == null || Double.IsNaN(measured.Area) || Double.IsInfinity(measured.Area))
                    throw new InvalidOperationException("Face area unavailable for " + body.JournalIdentifier);
                total += measured.Area;
            }
            finally
            {
                if (measured != null) measured.Dispose();
            }
        }
        return total;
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
        List<SketchRecord> sketches, List<BodyRecord> bodies)
    {
        string build = session.GetEnvironmentVariableValue("NX_FULL_VERSION");
        if (String.IsNullOrWhiteSpace(build))
            build = FileVersionInfo.GetVersionInfo(typeof(Part).Assembly.Location).FileVersion;

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("{");
        sb.Append("  \"part\": ").Append(JsonString(part.FullPath)).AppendLine(",");
        sb.Append("  \"build\": ").Append(JsonString(build)).AppendLine(",");
        sb.Append("  \"modified_after_save\": ").Append(uf.Part.IsModified(part.Tag) ? "true" : "false").AppendLine(",");
        sb.AppendLine("  \"zones\": {");
        sb.AppendLine("    \"zone1\": {\"y_base_mm\": 0, \"description\": \"box_single (40x30x20 mm, 24000 mm3) driven by Sketch_Single (X=40, Y=30) for single X edge blend + T42 upstream 40->50 edit\"},");
        sb.AppendLine("    \"zone2\": {\"y_base_mm\": 200, \"description\": \"box_multi_2 for two diagonal z edges\"},");
        sb.AppendLine("    \"zone3\": {\"y_base_mm\": 400, \"description\": \"box_multi_4 for four parallel y edges\"},");
        sb.AppendLine("    \"zone4\": {\"y_base_mm\": 600, \"description\": \"box_rollback (sibling STALE_PLAN), box_m4_target (M4 sketch within 2 mm of top-front edge), and box_m4_safe (centered M4 sketch)\"},");
        sb.AppendLine("    \"zone5\": {\"y_base_mm\": 1000, \"description\": \"Negative geometries: cyl_body (solid cylinder), rotated_box (30 deg around Z), sheet_body (sheet extrude)\"},");
        sb.AppendLine("    \"zone6\": {\"y_base_mm\": 1200, \"description\": \"box_bystander (30x25x15 mm = 11250 mm3) invariant bystander solid\"},");
        sb.AppendLine("    \"zone7\": {\"y_base_mm\": 1400, \"description\": \"box_cross_chamfer for cross feature chamfer target\"}");
        sb.AppendLine("  },");
        sb.AppendLine("  \"oracles\": {");
        sb.AppendLine("    \"box_single_initial_volume_mm3\": 24000.0,");
        double removedArea = (1.0 - Math.PI / 4.0) * 3.0 * 3.0;
        sb.AppendLine("    \"blend_radius_mm\": 3.0,");
        sb.AppendLine("    \"m4_blend_radius_mm\": 5.0,");
        sb.Append("    \"box_single_blend_volume_mm3\": ").Append(JsonFiniteNumber(24000.0 - removedArea * 40.0, "box_single_blend")).AppendLine(",");
        sb.Append("    \"box_single_t42_width50_volume_mm3\": ").Append(JsonFiniteNumber(30000.0 - removedArea * 50.0, "box_single_t42_width50")).AppendLine(",");
        sb.AppendLine("    \"box_single_t42_width50_bbox_mm\": [0.0, 0.0, 0.0, 50.0, 30.0, 20.0],");
        sb.Append("    \"box_multi_2_blend_volume_mm3\": ").Append(JsonFiniteNumber(24000.0 - removedArea * 2.0 * 20.0, "box_multi_2_blend")).AppendLine(",");
        sb.Append("    \"box_multi_4_blend_volume_mm3\": ").Append(JsonFiniteNumber(24000.0 - removedArea * 4.0 * 30.0, "box_multi_4_blend")).AppendLine(",");
        sb.AppendLine("    \"box_bystander_volume_mm3\": 11250.0,");
        sb.AppendLine("    \"box_bystander_bbox_mm\": [0.0, 1200.0, 0.0, 30.0, 1225.0, 15.0]");
        sb.AppendLine("  },");
        sb.AppendLine("  \"bodies\": {");
        for (int i = 0; i < bodies.Count; i++)
        {
            BodyRecord b = bodies[i];
            double? vol = b.Body.IsSolidBody ? (double?)MeasureBodyVolume(part, b.Body) : null;
            double area = MeasureBodySurfaceArea(part, b.Body);
            double[] bbox = MeasureBodyBbox(uf, b.Body);
            sb.Append("    ").Append(JsonString(b.Key)).Append(": {");
            sb.Append("\"name\": ").Append(JsonString(b.Body.Name)).Append(", ");
            sb.Append("\"zone\": ").Append(JsonString(b.Zone)).Append(", ");
            sb.Append("\"role\": ").Append(JsonString(b.Role)).Append(", ");
            sb.Append("\"sketch_key\": ").Append(JsonString(b.SketchKey)).Append(", ");
            sb.Append("\"feature_journal_id\": ").Append(JsonString(b.Feature.JournalIdentifier)).Append(", ");
            sb.Append("\"feature_tag\": ").Append(JsonString(b.Feature.Tag.ToString())).Append(", ");
            sb.Append("\"body_journal_id\": ").Append(JsonString(b.Body.JournalIdentifier)).Append(", ");
            sb.Append("\"body_tag\": ").Append(JsonString(b.Body.Tag.ToString())).Append(", ");
            sb.Append("\"is_solid\": ").Append(b.Body.IsSolidBody ? "true" : "false").Append(", ");
            sb.Append("\"is_axis_aligned\": ").Append(b.ExpectAxisAligned ? "true" : "false").Append(", ");
            sb.Append("\"volume_mm3\": ").Append(vol.HasValue ? JsonFiniteNumber(vol.Value, b.Key + ".volume") : "null").Append(", ");
            sb.Append("\"expected_volume_mm3\": ").Append(b.ExpectedVolumeMm3.HasValue ? JsonFiniteNumber(b.ExpectedVolumeMm3.Value, b.Key + ".expected_volume") : "null").Append(", ");
            sb.Append("\"surface_area_mm2\": ").Append(JsonFiniteNumber(area, b.Key + ".surface_area")).Append(", ");
            sb.Append("\"expected_surface_area_mm2\": ").Append(b.ExpectedSurfaceAreaMm2.HasValue ? JsonFiniteNumber(b.ExpectedSurfaceAreaMm2.Value, b.Key + ".expected_area") : "null").Append(", ");
            sb.Append("\"expected_dimensions_mm\": ").Append(JsonNumberArray(b.ExpectedDimensionsMm)).Append(", ");
            sb.Append("\"expected_bbox_mm\": ").Append(JsonNumberArray(b.ExpectedBboxMm)).Append(", ");
            sb.Append("\"bbox_mm\": ").Append(JsonNumberArray(bbox)).Append(", ");
            sb.Append("\"wcs_box_enclosure_absolute_mm\": ").Append(JsonNumberArray(bbox)).Append(", ");
            sb.Append("\"edges\": ").Append(JsonStringDict(b.NamedEdges)).Append(", ");
            sb.Append("\"all_edge_ids\": ").Append(JsonStringList(b.AllEdgeIds));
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
        if (!String.IsNullOrEmpty(rec.M4Selector))
        {
            sb.Append("      \"m4_selector\": ").Append(JsonString(rec.M4Selector)).AppendLine(",");
            sb.Append("      \"m4_support_body_key\": ").Append(JsonString(rec.M4SupportBodyKey)).AppendLine(",");
            sb.Append("      \"m4_support_body_journal_id\": ").Append(JsonString(rec.M4SupportBody.JournalIdentifier)).AppendLine(",");
        }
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

    private static string JsonStringDict(Dictionary<string, string> dict)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append('{');
        int idx = 0;
        foreach (KeyValuePair<string, string> kv in dict)
        {
            if (idx > 0) sb.Append(", ");
            sb.Append(JsonString(kv.Key)).Append(": ").Append(JsonString(kv.Value));
            idx++;
        }
        sb.Append('}');
        return sb.ToString();
    }

    private static string JsonStringList(List<string> items)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append('[');
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(JsonString(items[i]));
        }
        sb.Append(']');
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
