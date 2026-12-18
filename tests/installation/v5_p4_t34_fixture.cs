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

public static class T34Fixture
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
        internal double[] ExpectedDimensionsMm;
        internal double[] ExpectedBboxMm;
    }

    private sealed class DatumRecord
    {
        internal string Key;
        internal string Zone;
        internal string Role;
        internal DatumPlaneFeature Feature;
        internal double[] OriginMm;
        internal double[] Normal;
    }

    public static void Main(string[] args)
    {
        string rawOutput = Environment.GetEnvironmentVariable("UG11_T34_PRT");
        string rawEvidence = Environment.GetEnvironmentVariable("UG11_T34_FIXTURE_EVIDENCE");
        if (String.IsNullOrWhiteSpace(rawOutput) || String.IsNullOrWhiteSpace(rawEvidence))
            throw new InvalidOperationException("UG11_T34_PRT and UG11_T34_FIXTURE_EVIDENCE must be set");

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
        List<DatumRecord> datums = new List<DatumRecord>();

        // Zone 1 (Y around 0): sketch-driven EXTRUDE box (40x30x20 mm) for numeric offset mirror + T42 edit (40 -> 55 mm).
        AddExtrudeBoxBody(part, session, sketches, bodies,
            "box_extrude_offset", "BOX_EXTRUDE_OFFSET", "zone1", "numeric_offset_mirror_and_t42_target",
            0.0, 0.0, 40.0, 30.0, 0.0, 20.0, true, "sk_extrude_offset", "SK_EXTRUDE_OFFSET");

        // Zone 2 (Y around 200): EXTRUDE box (40x30x20 mm) for numeric tilted 45-deg mirror.
        AddExtrudeBoxBody(part, session, sketches, bodies,
            "box_extrude_tilted", "BOX_EXTRUDE_TILTED", "zone2", "numeric_tilted_mirror_target",
            0.0, 200.0, 40.0, 30.0, 0.0, 20.0, false);

        // Zone 3 (Y around 400): EXTRUDE box (40x30x20 mm) + native DatumPlaneFeature at y=460 for datum mirror.
        AddExtrudeBoxBody(part, session, sketches, bodies,
            "box_extrude_datum", "BOX_EXTRUDE_DATUM", "zone3", "datum_plane_mirror_target",
            0.0, 400.0, 40.0, 30.0, 0.0, 20.0, false);
        DatumPlaneFeature datumFeat = CreateFixedDatumPlane(
            part,
            new Point3d(0.0, 460.0, 0.0),
            new Vector3d(0.0, 1.0, 0.0),
            new Vector3d(1.0, 0.0, 0.0),
            new Vector3d(0.0, 0.0, -1.0)) as DatumPlaneFeature;
        if (datumFeat == null || datumFeat.DatumPlane == null)
            throw new InvalidOperationException("Expected DatumPlaneFeature for datum_mirror");
        datums.Add(new DatumRecord
        {
            Key = "datum_mirror",
            Zone = "zone3",
            Role = "y_460_mirror_datum",
            Feature = datumFeat,
            OriginMm = new double[] { 0.0, 460.0, 0.0 },
            Normal = new double[] { 0.0, 1.0, 0.0 }
        });

        // Zone 4 (Y around 600): native Create-mode BLOCK box (40x30x20 mm) for BLOCK seed mirror.
        AddNativeBlockBody(part, bodies,
            "box_block_seed", "BOX_BLOCK_SEED", "zone4", "native_block_seed_target",
            0.0, 600.0, 40.0, 30.0, 0.0, 20.0);

        // Zone 5 (Y around 800): negative seeds (cylinder, base box + unite extrude child, clearance pair).
        AddCylinderBody(part, session, sketches, bodies,
            "cyl_body", "CYL_BODY", "zone5", "negative_non_box_cylinder",
            15.0, 815.0, 10.0, 0.0, 20.0);

        BodyRecord uniteBase = AddExtrudeBoxBody(part, session, sketches, bodies,
            "box_unite_host", "BOX_UNITE_HOST", "zone5", "negative_seed_with_child_feature",
            100.0, 800.0, 40.0, 30.0, 0.0, 20.0, false);
        Feature uniteBossFeature = AddUniteBossOnBox(part, session, sketches, uniteBase,
            "sk_unite_boss", "SK_UNITE_BOSS", "zone5", 110.0, 810.0, 20.0, 10.0, 20.0, 30.0);

        AddExtrudeBoxBody(part, session, sketches, bodies,
            "box_clearance_seed", "BOX_CLEARANCE_SEED", "zone5", "negative_clearance_seed",
            200.0, 800.0, 40.0, 30.0, 0.0, 20.0, false);
        AddExtrudeBoxBody(part, session, sketches, bodies,
            "box_clearance_blocker", "BOX_CLEARANCE_BLOCKER", "zone5", "negative_clearance_blocker",
            260.0, 800.0, 40.0, 30.0, 0.0, 20.0, false);

        // Zone 6 (Y around 1000 & 1200): M4 FACE_SELECTOR support body + bystander solid.
        BodyRecord m4SafeRec = AddExtrudeBoxBody(part, session, sketches, bodies,
            "box_m4_safe", "BOX_M4_SAFE", "zone6", "m4_support_and_preview_target",
            0.0, 1000.0, 40.0, 30.0, 0.0, 20.0, false);
        SketchRecord m4SafeSketchRec = AddM4TopFaceSketch(part, session, uf, sketches,
            "sk_m4_safe", "SK_M4_SAFE", "zone6", "m4_face_selector_centered_sketch",
            m4SafeRec, 20.0, new Point3d(20.0, 1015.0, 20.0));

        AddExtrudeBoxBody(part, session, sketches, bodies,
            "box_bystander", "BOX_BYSTANDER", "zone6", "invariant_bystander_solid",
            0.0, 1200.0, 30.0, 25.0, 0.0, 15.0, false);

        PersistM4SelectorAttributes(m4SafeSketchRec, m4SafeRec.Body);

        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "t34_fixture_update");
        int updateErrors = session.UpdateManager.DoUpdate(mark);
        session.DeleteUndoMark(mark, "");
        if (updateErrors != 0)
            throw new InvalidOperationException("DoUpdate reported " + updateErrors + " errors");
        if (session.ActiveSketch != null)
            throw new InvalidOperationException("Expected no active sketch before save");
        if (part.PartUnits != BasePart.Units.Millimeters)
            throw new InvalidOperationException("Expected millimeter part");

        VerifyM4BodyAttributeUnchanged(m4SafeSketchRec, m4SafeRec.Body);

        for (int i = 0; i < sketches.Count; i++)
            RequireCleanSolverStatus(sketches[i].Sketch, sketches[i].Key + " (post-DoUpdate)");

        Body[] allPartBodies = part.Bodies.ToArray();
        if (allPartBodies.Length != bodies.Count)
            throw new InvalidOperationException("Expected " + bodies.Count + " bodies, found " + allPartBodies.Length);

        for (int i = 0; i < bodies.Count; i++)
        {
            BodyRecord bRec = bodies[i];
            if (!bRec.Body.IsSolidBody)
                throw new InvalidOperationException("Expected solid body for " + bRec.Key);
            double vol = MeasureBodyVolume(part, bRec.Body);
            if (Math.Abs(vol - bRec.ExpectedVolumeMm3.Value) > 1e-2)
                throw new InvalidOperationException("Body " + bRec.Key + " expected volume " +
                    bRec.ExpectedVolumeMm3.Value + ", got " + vol);
            double[] bbox = MeasureBodyBbox(uf, bRec.Body);
            for (int j = 0; j < 6; j++)
            {
                if (Math.Abs(bbox[j] - bRec.ExpectedBboxMm[j]) > 1e-4)
                    throw new InvalidOperationException("Body " + bRec.Key + " bbox[" + j + "] expected " +
                        bRec.ExpectedBboxMm[j] + ", got " + bbox[j]);
            }
        }

        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            if (saved.NumberUnsavedParts != 0)
                throw new InvalidOperationException("Could not save T34 fixture part");
        if (uf.Part.IsModified(part.Tag))
            throw new InvalidOperationException("Expected clean IsModified == false after save");

        string manifest = BuildManifestJson(part, session, uf, sketches, bodies, datums, uniteBossFeature);
        File.WriteAllText(evidence, manifest, new UTF8Encoding(false));
    }

    private static BodyRecord AddExtrudeBoxBody(Part part, Session session,
        List<SketchRecord> sketches, List<BodyRecord> bodies,
        string bodyKey, string bodyName, string zone, string role,
        double x0, double y0, double width, double height, double zStart, double zEnd,
        bool addDrivingDims, string sketchKey = null, string sketchName = null)
    {
        string skKey = sketchKey ?? ("sk_" + bodyKey);
        string skName = sketchName ?? ("SK_" + bodyName);
        Line seed;
        SketchRecord skRec = CreateRectSketchRecord(part, session, skKey, skName,
            zone, role + "_sketch", x0, y0, width, height, addDrivingDims, out seed);
        sketches.Add(skRec);

        Feature feat;
        Body body;
        CreateNativeExtrude(part, skRec.Sketch, seed, seed.StartPoint, zStart, zEnd,
            NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Create, null, bodyName, out feat, out body);
        BodyRecord rec = new BodyRecord
        {
            Key = bodyKey,
            Name = bodyName,
            Zone = zone,
            Role = role,
            SketchKey = skKey,
            Feature = feat,
            Body = body,
            ExpectSolid = true,
            ExpectAxisAligned = true,
            ExpectedVolumeMm3 = width * height * (zEnd - zStart),
            ExpectedDimensionsMm = new double[] { width, height, zEnd - zStart },
            ExpectedBboxMm = new double[] { x0, y0, zStart, x0 + width, y0 + height, zEnd }
        };
        bodies.Add(rec);
        return rec;
    }

    private static void AddNativeBlockBody(Part part, List<BodyRecord> bodies,
        string bodyKey, string bodyName, string zone, string role,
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
        BodyFeature bf = feat as BodyFeature;
        if (bf == null)
            throw new InvalidOperationException("Expected BodyFeature for " + bodyName);
        Body[] created = bf.GetBodies();
        if (created == null || created.Length != 1 || created[0] == null || !created[0].IsSolidBody)
            throw new InvalidOperationException("Expected one solid body for " + bodyName);
        created[0].SetName(bodyName);
        bodies.Add(new BodyRecord
        {
            Key = bodyKey,
            Name = bodyName,
            Zone = zone,
            Role = role,
            SketchKey = null,
            Feature = feat,
            Body = created[0],
            ExpectSolid = true,
            ExpectAxisAligned = true,
            ExpectedVolumeMm3 = width * height * dz,
            ExpectedDimensionsMm = new double[] { width, height, dz },
            ExpectedBboxMm = new double[] { x0, y0, zStart, x0 + width, y0 + height, zEnd }
        });
    }

    private static void AddCylinderBody(Part part, Session session,
        List<SketchRecord> sketches, List<BodyRecord> bodies,
        string bodyKey, string bodyName, string zone, string role,
        double cx, double cy, double radius, double zStart, double zEnd)
    {
        Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
            new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
        Dictionary<string, Curve> curves = new Dictionary<string, Curve>(StringComparer.Ordinal);
        Arc circle = null;
        try
        {
            sk.Activate(Sketch.ViewReorient.False);
            circle = part.Curves.CreateArc(new Point3d(cx, cy, 0.0),
                new Vector3d(1.0, 0.0, 0.0), new Vector3d(0.0, 1.0, 0.0), radius, 0.0, 2.0 * Math.PI);
            sk.AddGeometry(circle, Sketch.InferConstraintsOption.InferNoConstraints);
            sk.CreateFixedConstraint(PointGeometry(circle, Sketch.ConstraintPointType.ArcCenter));
            sk.Update();
            curves["cyl_circle"] = circle;
            RequireCleanSolverStatus(sk, "sk_" + bodyKey);
        }
        finally { DeactivateIfActive(session, sk); }
        sk.SetName("SK_" + bodyName);
        sketches.Add(new SketchRecord
        {
            Key = "sk_" + bodyKey,
            Name = "SK_" + bodyName,
            Zone = zone,
            Role = role + "_sketch",
            Sketch = sk,
            Curves = curves,
            Dims = new Dictionary<string, SketchDimensionalConstraint>(StringComparer.Ordinal)
        });

        Feature feat;
        Body body;
        CreateNativeExtrude(part, sk, circle, new Point3d(cx + radius, cy, 0.0), zStart, zEnd,
            NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Create, null, bodyName, out feat, out body);
        bodies.Add(new BodyRecord
        {
            Key = bodyKey,
            Name = bodyName,
            Zone = zone,
            Role = role,
            SketchKey = "sk_" + bodyKey,
            Feature = feat,
            Body = body,
            ExpectSolid = true,
            ExpectAxisAligned = true,
            ExpectedVolumeMm3 = Math.PI * radius * radius * (zEnd - zStart),
            ExpectedDimensionsMm = new double[] { 2.0 * radius, 2.0 * radius, zEnd - zStart },
            ExpectedBboxMm = new double[] { cx - radius, cy - radius, zStart, cx + radius, cy + radius, zEnd }
        });
    }

    private static Feature AddUniteBossOnBox(Part part, Session session, List<SketchRecord> sketches,
        BodyRecord host, string sketchKey, string sketchName, string zone,
        double x0, double y0, double width, double height, double zStart, double zEnd)
    {
        Line seed;
        SketchRecord skRec = CreateRectSketchRecord(part, session, sketchKey, sketchName,
            zone, "negative_unite_boss_sketch", x0, y0, width, height, false, out seed);
        sketches.Add(skRec);

        Feature feat;
        Body body;
        CreateNativeExtrude(part, skRec.Sketch, seed, seed.StartPoint, zStart, zEnd,
            NXOpen.GeometricUtilities.BooleanOperation.BooleanType.Unite, host.Body, host.Name, out feat, out body);
        host.ExpectedVolumeMm3 = host.ExpectedVolumeMm3.Value + width * height * (zEnd - zStart);
        host.ExpectedDimensionsMm = new double[] { 40.0, 30.0, zEnd - host.ExpectedBboxMm[2] };
        host.ExpectedBboxMm[5] = zEnd;
        host.ExpectAxisAligned = false;
        return feat;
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

    private static void CreateNativeExtrude(Part part, Sketch sketch, NXObject seedCurve, Point3d helpPoint,
        double zStart, double zEnd, NXOpen.GeometricUtilities.BooleanOperation.BooleanType booleanType,
        Body targetBody, string bodyName, out Feature extrudeFeature, out Body body)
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
            builder.BooleanOperation.Type = booleanType;
            if (targetBody != null)
                builder.BooleanOperation.SetTargetBodies(new Body[] { targetBody });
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
        if (targetBody == null)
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
            int ufType, normDir;
            double radius, radiusData;
            double[] pt = new double[3], dir = new double[3], box = new double[6];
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
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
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
        List<SketchRecord> sketches, List<BodyRecord> bodies, List<DatumRecord> datums,
        Feature uniteBossFeature)
    {
        string build = session.GetEnvironmentVariableValue("NX_FULL_VERSION");
        if (String.IsNullOrWhiteSpace(build))
            build = FileVersionInfo.GetVersionInfo(typeof(Part).Assembly.Location).FileVersion;

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("{");
        sb.Append("  \"part\": ").Append(JsonString(part.FullPath)).AppendLine(",");
        sb.Append("  \"build\": ").Append(JsonString(build)).AppendLine(",");
        sb.Append("  \"modified_after_save\": ").Append(uf.Part.IsModified(part.Tag) ? "true" : "false").AppendLine(",");
        sb.Append("  \"unite_boss_feature_id\": ").Append(JsonString(uniteBossFeature.JournalIdentifier)).AppendLine(",");
        sb.AppendLine("  \"oracles\": {");
        sb.AppendLine("    \"box_volume_mm3\": 24000.0,");
        sb.AppendLine("    \"offset_reflected_bbox_mm\": [80.0, 0.0, 0.0, 120.0, 30.0, 20.0],");
        sb.AppendLine("    \"tilted_reflected_bbox_mm\": [70.0, 260.0, 0.0, 100.0, 300.0, 20.0],");
        sb.AppendLine("    \"datum_reflected_bbox_mm\": [0.0, 490.0, 0.0, 40.0, 520.0, 20.0],");
        sb.AppendLine("    \"block_reflected_bbox_mm\": [0.0, 600.0, 50.0, 40.0, 630.0, 70.0],");
        sb.AppendLine("    \"t42_width55_seed_bbox_mm\": [0.0, 0.0, 0.0, 55.0, 30.0, 20.0],");
        sb.AppendLine("    \"t42_width55_reflected_bbox_mm\": [65.0, 0.0, 0.0, 120.0, 30.0, 20.0],");
        sb.AppendLine("    \"t42_width55_volume_mm3\": 33000.0,");
        sb.AppendLine("    \"box_bystander_volume_mm3\": 11250.0,");
        sb.AppendLine("    \"box_bystander_bbox_mm\": [0.0, 1200.0, 0.0, 30.0, 1225.0, 15.0]");
        sb.AppendLine("  },");
        sb.AppendLine("  \"datums\": {");
        for (int i = 0; i < datums.Count; i++)
        {
            DatumRecord d = datums[i];
            sb.Append("    ").Append(JsonString(d.Key)).Append(": {");
            sb.Append("\"zone\": ").Append(JsonString(d.Zone)).Append(", ");
            sb.Append("\"role\": ").Append(JsonString(d.Role)).Append(", ");
            sb.Append("\"feature_journal_id\": ").Append(JsonString(d.Feature.JournalIdentifier)).Append(", ");
            sb.Append("\"feature_tag\": ").Append(JsonString(d.Feature.Tag.ToString())).Append(", ");
            sb.Append("\"origin_mm\": ").Append(JsonNumberArray(d.OriginMm)).Append(", ");
            sb.Append("\"normal\": ").Append(JsonNumberArray(d.Normal));
            sb.Append("}").Append(i + 1 < datums.Count ? "," : "").AppendLine();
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
            sb.Append("\"role\": ").Append(JsonString(b.Role)).Append(", ");
            sb.Append("\"sketch_key\": ").Append(JsonString(b.SketchKey)).Append(", ");
            sb.Append("\"feature_journal_id\": ").Append(JsonString(b.Feature.JournalIdentifier)).Append(", ");
            sb.Append("\"feature_type\": ").Append(JsonString(b.Feature.FeatureType)).Append(", ");
            sb.Append("\"feature_tag\": ").Append(JsonString(b.Feature.Tag.ToString())).Append(", ");
            sb.Append("\"body_journal_id\": ").Append(JsonString(b.Body.JournalIdentifier)).Append(", ");
            sb.Append("\"body_tag\": ").Append(JsonString(b.Body.Tag.ToString())).Append(", ");
            sb.Append("\"is_solid\": true, ");
            sb.Append("\"is_axis_aligned\": ").Append(b.ExpectAxisAligned ? "true" : "false").Append(", ");
            sb.Append("\"volume_mm3\": ").Append(JsonFiniteNumber(vol, b.Key + ".volume")).Append(", ");
            sb.Append("\"expected_volume_mm3\": ").Append(JsonFiniteNumber(b.ExpectedVolumeMm3.Value, b.Key + ".expected_volume")).Append(", ");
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
        sb.Append("      \"initial_solver_status\": ").Append(JsonString(solverStatus.ToString())).AppendLine(",");
        sb.Append("      \"initial_degrees_of_freedom\": ").Append(dof.ToString(CultureInfo.InvariantCulture)).AppendLine(",");
        if (!String.IsNullOrEmpty(rec.M4Selector))
        {
            sb.Append("      \"m4_selector\": ").Append(JsonString(rec.M4Selector)).AppendLine(",");
            sb.Append("      \"m4_support_body_key\": ").Append(JsonString(rec.M4SupportBodyKey)).AppendLine(",");
            sb.Append("      \"m4_support_body_journal_id\": ").Append(JsonString(rec.M4SupportBody.JournalIdentifier)).AppendLine(",");
        }
        sb.AppendLine("      \"constraints\": {");
        int dIdx = 0;
        foreach (KeyValuePair<string, SketchDimensionalConstraint> entry in rec.Dims)
        {
            SketchDimensionalConstraint c = entry.Value;
            Dimension assocDim = c.AssociatedDimension;
            Expression expr = c.AssociatedExpression;
            sb.Append("        ").Append(JsonString(entry.Key)).Append(": {");
            sb.Append("\"journal_id\": ").Append(JsonString(c.JournalIdentifier)).Append(", ");
            sb.Append("\"constraint_type\": ").Append(JsonString(c.ConstraintType.ToString())).Append(", ");
            sb.Append("\"dimension_state\": ").Append(JsonString(c.DimensionState.ToString())).Append(", ");
            sb.Append("\"computed_size\": ").Append(assocDim == null ? "null" : JsonFiniteNumber(assocDim.ComputedSize, rec.Key + "." + entry.Key)).Append(", ");
            sb.Append("\"expression_name\": ").Append(expr == null ? "null" : JsonString(expr.Name)).Append(", ");
            sb.Append("\"expression_rhs\": ").Append(expr == null ? "null" : JsonString(expr.RightHandSide)).Append(", ");
            sb.Append("\"expression_value\": ").Append(expr == null ? "null" : JsonFiniteNumber(expr.Value, rec.Key + "." + entry.Key));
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
