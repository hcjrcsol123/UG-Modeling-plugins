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

public static class T32Fixture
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
        internal double? ExpectedVolumeMm3;
        internal double? ExpectedSurfaceAreaMm2;
        internal double[] ExpectedBboxMm;
    }

    public static void Main(string[] args)
    {
        string rawOutput = Environment.GetEnvironmentVariable("UG11_T32_PRT");
        string rawEvidence = Environment.GetEnvironmentVariable("UG11_T32_FIXTURE_EVIDENCE");
        if (String.IsNullOrWhiteSpace(rawOutput) || String.IsNullOrWhiteSpace(rawEvidence))
            throw new InvalidOperationException("UG11_T32_PRT and UG11_T32_FIXTURE_EVIDENCE must be set");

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
        // Zone 1 (Y around 0): Unite single-tool consume + retain
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "u_consume_target", "U_CONSUME_TARGET", "zone1", "unite_consume_target",
            0.0, 0.0, 20.0, 20.0, 0.0, 20.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "u_consume_tool", "U_CONSUME_TOOL", "zone1", "unite_consume_tool",
            10.0, 0.0, 20.0, 20.0, 0.0, 20.0, false);

        AddBoxBody(part, session, sketches, bodies,
            "u_retain_target", "U_RETAIN_TARGET", "zone1", "unite_retain_target",
            80.0, 0.0, 20.0, 20.0, 0.0, 20.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "u_retain_tool", "U_RETAIN_TOOL", "zone1", "unite_retain_tool",
            95.0, 0.0, 20.0, 20.0, 0.0, 20.0, false);

        // =========================================================================
        // Zone 2 (Y around 200): Multi-tool Unite (2 tools)
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "u_multi_target", "U_MULTI_TARGET", "zone2", "unite_multi_target",
            0.0, 200.0, 30.0, 10.0, 0.0, 10.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "u_multi_tool1", "U_MULTI_TOOL1", "zone2", "unite_multi_tool_left",
            -5.0, 200.0, 10.0, 10.0, 0.0, 10.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "u_multi_tool2", "U_MULTI_TOOL2", "zone2", "unite_multi_tool_right",
            25.0, 200.0, 10.0, 10.0, 0.0, 10.0, false);

        // =========================================================================
        // Zone 3 (Y around 400): Subtract consume, retain, 2-tool, and 1->2 Split
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "s_consume_target", "S_CONSUME_TARGET", "zone3", "subtract_consume_target",
            0.0, 400.0, 20.0, 20.0, 0.0, 20.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "s_consume_tool", "S_CONSUME_TOOL", "zone3", "subtract_consume_tool",
            10.0, 410.0, 15.0, 15.0, 10.0, 25.0, false);

        AddBoxBody(part, session, sketches, bodies,
            "s_retain_target", "S_RETAIN_TARGET", "zone3", "subtract_retain_target",
            80.0, 400.0, 20.0, 20.0, 0.0, 20.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "s_retain_tool", "S_RETAIN_TOOL", "zone3", "subtract_retain_tool",
            85.0, 405.0, 10.0, 10.0, 0.0, 20.0, false);

        AddBoxBody(part, session, sketches, bodies,
            "s_multi_target", "S_MULTI_TARGET", "zone3", "subtract_multi_target",
            160.0, 400.0, 40.0, 10.0, 0.0, 10.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "s_multi_tool1", "S_MULTI_TOOL1", "zone3", "subtract_multi_tool_1",
            165.0, 398.0, 5.0, 14.0, 5.0, 12.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "s_multi_tool2", "S_MULTI_TOOL2", "zone3", "subtract_multi_tool_2",
            185.0, 398.0, 5.0, 14.0, 5.0, 12.0, false);

        AddBoxBody(part, session, sketches, bodies,
            "s_split_target", "S_SPLIT_TARGET", "zone3", "subtract_split_target",
            260.0, 400.0, 30.0, 10.0, 0.0, 10.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "s_split_tool", "S_SPLIT_TOOL", "zone3", "subtract_split_tool",
            270.0, 395.0, 10.0, 20.0, -5.0, 15.0, false);

        // =========================================================================
        // Zone 4 (Y around 600): Intersect consume, retain, and 2-tool T cap (U1 cup U2)
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "i_consume_target", "I_CONSUME_TARGET", "zone4", "intersect_consume_target",
            0.0, 600.0, 20.0, 20.0, 0.0, 20.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "i_consume_tool", "I_CONSUME_TOOL", "zone4", "intersect_consume_tool",
            10.0, 610.0, 15.0, 15.0, -2.0, 22.0, false);

        AddBoxBody(part, session, sketches, bodies,
            "i_retain_target", "I_RETAIN_TARGET", "zone4", "intersect_retain_target",
            80.0, 600.0, 20.0, 20.0, 0.0, 20.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "i_retain_tool", "I_RETAIN_TOOL", "zone4", "intersect_retain_tool",
            92.0, 610.0, 13.0, 15.0, -2.0, 22.0, false);

        AddBoxBody(part, session, sketches, bodies,
            "i_multi_target", "I_MULTI_TARGET", "zone4", "intersect_multi_target",
            160.0, 600.0, 30.0, 10.0, 0.0, 10.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "i_multi_tool1", "I_MULTI_TOOL1", "zone4", "intersect_multi_tool_1",
            158.0, 598.0, 17.0, 8.0, -2.0, 12.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "i_multi_tool2", "I_MULTI_TOOL2", "zone4", "intersect_multi_tool_2",
            170.0, 598.0, 15.0, 8.0, -2.0, 12.0, false);

        // =========================================================================
        // Zone 5 (Y around 800): Rollback cases (all solid)
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "rb_buried_target", "RB_BURIED_TARGET", "zone5", "rollback_buried_unite_target",
            0.0, 800.0, 20.0, 20.0, 0.0, 20.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "rb_buried_tool", "RB_BURIED_TOOL", "zone5", "rollback_buried_unite_tool",
            7.0, 807.0, 6.0, 6.0, 7.0, 13.0, false);

        AddBoxBody(part, session, sketches, bodies,
            "rb_disjoint_target", "RB_DISJOINT_TARGET", "zone5", "rollback_disjoint_target",
            80.0, 800.0, 10.0, 10.0, 0.0, 10.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "rb_disjoint_tool", "RB_DISJOINT_TOOL", "zone5", "rollback_disjoint_tool",
            110.0, 800.0, 10.0, 10.0, 0.0, 10.0, false);

        AddBoxBody(part, session, sketches, bodies,
            "rb_cover_target", "RB_COVER_TARGET", "zone5", "rollback_cover_target",
            185.0, 805.0, 10.0, 10.0, 5.0, 15.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "rb_cover_tool", "RB_COVER_TOOL", "zone5", "rollback_cover_tool",
            180.0, 800.0, 20.0, 20.0, 0.0, 20.0, false);

        // =========================================================================
        // Zone 6 (Y around 1000): Negative sheet body & invariant bystander solid
        // =========================================================================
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
                openSeg = AddLine(part, sk, new Point3d(0.0, 1000.0, 0.0), new Point3d(20.0, 1000.0, 0.0));
                sk.CreateHorizontalConstraint(WholeCurveGeometry(openSeg));
                sk.CreateFixedConstraint(PointGeometry(openSeg, Sketch.ConstraintPointType.StartVertex));
                sk.Update();
                curves["sheet_line"] = openSeg;
                RequireCleanSolverStatus(sk, "sk_neg_sheet (active)");
            }
            finally { DeactivateIfActive(session, sk); }
            sk.SetName("SK_NEG_SHEET");
            sketches.Add(new SketchRecord
            {
                Key = "sk_neg_sheet",
                Name = "SK_NEG_SHEET",
                Zone = "zone6",
                Role = "negative_sheet_open_line",
                Sketch = sk,
                Curves = curves,
                Dims = dims
            });

            Feature sheetFeat;
            Body sheetBody;
            CreateNativeExtrudeSheet(part, sk, openSeg, 0.0, 15.0, "NEG_SHEET", out sheetFeat, out sheetBody);
            bodies.Add(new BodyRecord
            {
                Key = "neg_sheet",
                Name = "NEG_SHEET",
                Zone = "zone6",
                Role = "negative_unsupported_sheet_body",
                SketchKey = "sk_neg_sheet",
                Feature = sheetFeat,
                Body = sheetBody,
                ExpectSolid = false,
                ExpectedVolumeMm3 = null,
                ExpectedSurfaceAreaMm2 = 300.0,
                ExpectedBboxMm = new double[] { 0.0, 1000.0, 0.0, 20.0, 1000.0, 15.0 }
            });
        }

        AddBoxBody(part, session, sketches, bodies,
            "bystander_solid", "BYSTANDER_SOLID", "zone6", "invariant_bystander_solid",
            100.0, 1000.0, 12.0, 12.0, 0.0, 12.0, false);

        // =========================================================================
        // Zone 7 (Y around 1200): M4 support body + FACE_SELECTOR sketch + tools + dual-driver sub-zone
        // =========================================================================
        BodyRecord m4BaseRec = AddBoxBody(part, session, sketches, bodies,
            "m4_base_body", "M4_BASE_BODY", "zone7", "m4_support_base_body",
            0.0, 1200.0, 40.0, 40.0, 0.0, 20.0, true, "m4_base_sketch", "SK_M4_BASE");

        SketchRecord m4FaceSketchRec = AddM4TopFaceSketch(part, session, uf, sketches,
            "m4_face_sketch", "SK_M4_FACE", "zone7", "m4_face_selector_top_sketch",
            m4BaseRec, 20.0, new Point3d(20.0, 1220.0, 20.0));

        AddBoxBody(part, session, sketches, bodies,
            "m4_safe_tool", "M4_SAFE_TOOL", "zone7", "m4_safe_lower_corner_subtract_tool",
            -2.0, 1198.0, 12.0, 12.0, -2.0, 8.0, false);

        AddBoxBody(part, session, sketches, bodies,
            "m4_damage_tool", "M4_DAMAGE_TOOL", "zone7", "m4_top_face_damaging_subtract_tool",
            18.0, 1210.0, 27.0, 20.0, 12.0, 24.0, false);

        AddBoxBody(part, session, sketches, bodies,
            "m4_cut_tool", "M4_CUT_TOOL", "zone7", "m4_editable_subtract_tool",
            32.0, 1232.0, 10.0, 10.0, -2.0, 8.0, true, "m4_cut_sketch", "SK_M4_CUT");

        // Zone 7 dual-driver M4 sub-zone (X=200, Y=1200): one WellConstrained sketch drives BOTH target and tool
        Line m4DualSeed;
        SketchRecord m4DualSketchRec = CreateRectSketchRecord(part, session,
            "m4_dual_sketch", "SK_M4_DUAL", "zone7", "m4_dual_driver_shared_sketch",
            200.0, 1200.0, 30.0, 30.0, true, out m4DualSeed);
        sketches.Add(m4DualSketchRec);

        Feature m4DualTargetFeat;
        Body m4DualTargetBody;
        CreateNativeExtrudeBlock(part, m4DualSketchRec.Sketch, m4DualSeed,
            0.0, 20.0, "M4_DUAL_TARGET", out m4DualTargetFeat, out m4DualTargetBody);
        BodyRecord m4DualTargetRec = new BodyRecord
        {
            Key = "m4_dual_target",
            Name = "M4_DUAL_TARGET",
            Zone = "zone7",
            Role = "m4_dual_driver_support_target",
            SketchKey = "m4_dual_sketch",
            Feature = m4DualTargetFeat,
            Body = m4DualTargetBody,
            ExpectSolid = true,
            ExpectedVolumeMm3 = 30.0 * 30.0 * 20.0,
            ExpectedSurfaceAreaMm2 = null,
            ExpectedBboxMm = new double[] { 200.0, 1200.0, 0.0, 230.0, 1230.0, 20.0 }
        };
        bodies.Add(m4DualTargetRec);

        Feature m4DualToolFeat;
        Body m4DualToolBody;
        CreateNativeExtrudeBlock(part, m4DualSketchRec.Sketch, m4DualSeed,
            -10.0, 5.0, "M4_DUAL_TOOL", out m4DualToolFeat, out m4DualToolBody);
        BodyRecord m4DualToolRec = new BodyRecord
        {
            Key = "m4_dual_tool",
            Name = "M4_DUAL_TOOL",
            Zone = "zone7",
            Role = "m4_dual_driver_subtract_tool",
            SketchKey = "m4_dual_sketch",
            Feature = m4DualToolFeat,
            Body = m4DualToolBody,
            ExpectSolid = true,
            ExpectedVolumeMm3 = 30.0 * 30.0 * 15.0,
            ExpectedSurfaceAreaMm2 = null,
            ExpectedBboxMm = new double[] { 200.0, 1200.0, -10.0, 230.0, 1230.0, 5.0 }
        };
        bodies.Add(m4DualToolRec);

        SketchRecord m4DualFaceSketchRec = AddM4TopFaceSketch(part, session, uf, sketches,
            "m4_dual_face_sketch", "SK_M4_DUAL_FACE", "zone7", "m4_dual_face_selector_top_sketch",
            m4DualTargetRec, 20.0, new Point3d(215.0, 1215.0, 20.0));

        // =========================================================================
        // Zone 8 (Y around 1400): Post-reopen & upstream parametric regeneration
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "reopen_target", "REOPEN_TARGET", "zone8", "post_reopen_parametric_target",
            0.0, 1400.0, 20.0, 10.0, 0.0, 10.0, true, "reopen_sketch", "SK_REOPEN_TARGET");

        AddBoxBody(part, session, sketches, bodies,
            "reopen_tool", "REOPEN_TOOL", "zone8", "post_reopen_unite_tool",
            -5.0, 1400.0, 10.0, 10.0, 0.0, 10.0, false);

        AddBoxBody(part, session, sketches, bodies,
            "reopen_buried_tool", "REOPEN_BURIED_TOOL", "zone8", "post_reopen_clean_rollback_buried_tool",
            12.0, 1403.0, 4.0, 4.0, 3.0, 7.0, false);

        // =========================================================================
        // Zone 9 (Y around 1600): Chained Boolean (consume vs retain prior Boolean output)
        // =========================================================================
        AddBoxBody(part, session, sketches, bodies,
            "chain_a1", "CHAIN_A1", "zone9", "chained_consume_unite_target",
            0.0, 1600.0, 20.0, 20.0, 0.0, 10.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "chain_a2", "CHAIN_A2", "zone9", "chained_consume_unite_tool",
            10.0, 1600.0, 20.0, 20.0, 0.0, 10.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "chain_host_consume", "CHAIN_HOST_CONSUME", "zone9", "chained_consume_subtract_host",
            -10.0, 1595.0, 25.0, 30.0, -5.0, 15.0, false);

        AddBoxBody(part, session, sketches, bodies,
            "chain_b1", "CHAIN_B1", "zone9", "chained_retain_unite_target",
            100.0, 1600.0, 20.0, 20.0, 0.0, 10.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "chain_b2", "CHAIN_B2", "zone9", "chained_retain_unite_tool",
            110.0, 1600.0, 20.0, 20.0, 0.0, 10.0, false);
        AddBoxBody(part, session, sketches, bodies,
            "chain_host_retain", "CHAIN_HOST_RETAIN", "zone9", "chained_retain_subtract_host",
            90.0, 1595.0, 25.0, 30.0, -5.0, 15.0, false);

        // =========================================================================
        // Persist UG11 M4 FACE_SELECTOR attributes, update, verify, save, manifest
        // =========================================================================
        PersistM4SelectorAttributes(m4FaceSketchRec, m4BaseRec.Body);
        PersistM4SelectorAttributes(m4DualFaceSketchRec, m4DualTargetRec.Body);

        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "t32_fixture_update");
        int updateErrors = session.UpdateManager.DoUpdate(mark);
        session.DeleteUndoMark(mark, "");
        if (updateErrors != 0)
            throw new InvalidOperationException("DoUpdate reported " + updateErrors + " errors");
        if (session.ActiveSketch != null)
            throw new InvalidOperationException("Expected no active sketch before save");
        if (part.PartUnits != BasePart.Units.Millimeters)
            throw new InvalidOperationException("Expected millimeter part");

        VerifyM4BodyAttributeUnchanged(m4FaceSketchRec, m4BaseRec.Body);
        VerifyM4BodyAttributeUnchanged(m4DualFaceSketchRec, m4DualTargetRec.Body);
        RequireDirectParentFeature(m4DualTargetFeat, m4DualSketchRec.Sketch.Feature, "m4_dual_target");
        RequireDirectParentFeature(m4DualToolFeat, m4DualSketchRec.Sketch.Feature, "m4_dual_tool");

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
                throw new InvalidOperationException("Could not save T32 fixture part");
        if (uf.Part.IsModified(part.Tag))
            throw new InvalidOperationException("Expected clean IsModified == false after save");

        string manifest = BuildManifestJson(part, session, uf, sketches, bodies);
        File.WriteAllText(evidence, manifest, new UTF8Encoding(false));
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
            ExpectedVolumeMm3 = width * height * (zEnd - zStart),
            ExpectedSurfaceAreaMm2 = null,
            ExpectedBboxMm = new double[] { x0, y0, zStart, x0 + width, y0 + height, zEnd }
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

    private static void RequireDirectParentFeature(Feature child, Feature expectedParent, string label)
    {
        Feature[] parents = child.GetParents();
        bool found = false;
        if (parents != null)
        {
            for (int i = 0; i < parents.Length; i++)
            {
                if (parents[i] != null && parents[i].Tag.Equals(expectedParent.Tag))
                {
                    found = true;
                    break;
                }
            }
        }
        if (!found)
            throw new InvalidOperationException("Expected " + expectedParent.JournalIdentifier +
                " as direct parent of " + label + " (" + child.JournalIdentifier + ")");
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
        CreateNativeExtrude(part, sketch, seedLine, zStart, zEnd,
            NXOpen.GeometricUtilities.FeatureOptions.BodyStyle.Solid, bodyName,
            out extrudeFeature, out body);
        if (!body.IsSolidBody)
            throw new InvalidOperationException("Expected solid body for " + bodyName);
    }

    private static void CreateNativeExtrudeSheet(Part part, Sketch sketch, Line seedLine,
        double zStart, double zEnd, string bodyName, out Feature extrudeFeature, out Body body)
    {
        CreateNativeExtrude(part, sketch, seedLine, zStart, zEnd,
            NXOpen.GeometricUtilities.FeatureOptions.BodyStyle.Sheet, bodyName,
            out extrudeFeature, out body);
        if (body.IsSolidBody || !body.IsSheetBody)
            throw new InvalidOperationException("Expected sheet body for " + bodyName);
    }

    private static void CreateNativeExtrude(Part part, Sketch sketch, Line seedLine,
        double zStart, double zEnd, NXOpen.GeometricUtilities.FeatureOptions.BodyStyle style,
        string bodyName, out Feature extrudeFeature, out Body body)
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
        sb.AppendLine("    \"zone1\": {\"y_base_mm\": 0, \"description\": \"Unite single-tool consume (12000 mm3) and retain (14000 mm3, tool 8000 mm3)\"},");
        sb.AppendLine("    \"zone2\": {\"y_base_mm\": 200, \"description\": \"Multi-tool Unite with 2 tools (4000 mm3)\"},");
        sb.AppendLine("    \"zone3\": {\"y_base_mm\": 400, \"description\": \"Subtract consume (7000 mm3), retain (6000 mm3, tool 2000 mm3), 2-tool (3500 mm3), and 1->2 split (2x1000=2000 mm3)\"},");
        sb.AppendLine("    \"zone4\": {\"y_base_mm\": 600, \"description\": \"Intersect consume (2000 mm3), retain (1600 mm3, tool 4680 mm3), and 2-tool T cap (U1 cup U2) (1500 mm3 vs 300 mm3)\"},");
        sb.AppendLine("    \"zone5\": {\"y_base_mm\": 800, \"description\": \"Rollback cases: buried unite, disjoint subtract/intersect/unite, full-cover intersect and total-enclosing subtract\"},");
        sb.AppendLine("    \"zone6\": {\"y_base_mm\": 1000, \"description\": \"Negative sheet body (300 mm2) and invariant bystander solid (1728 mm3)\"},");
        sb.AppendLine("    \"zone7\": {\"y_base_mm\": 1200, \"description\": \"M4 support body (32000 mm3) with FACE_SELECTOR top sketch, safe tool (-800 -> 31200), damaging top-face tool (rollback), editable cut tool (-512 -> 30688, edit refused), target-only width 40->44 edit (33760 mm3), and dual-driver M4 sub-zone at X=200 (18000->13500, shared-sketch edit refused)\"},");
        sb.AppendLine("    \"zone8\": {\"y_base_mm\": 1400, \"description\": \"Post-reopen clean preview & buried rollback, unite (2500 mm3), upstream width 20->26 edit (3100 mm3), Round 2 reopen\"},");
        sb.AppendLine("    \"zone9\": {\"y_base_mm\": 1600, \"description\": \"Chained Booleans: sub-zone 9a unite (6000 mm3) consumed by subtract host (15000->12000 mm3); sub-zone 9b unite (6000 mm3) retained by subtract host (15000->12000 mm3, tool 6000 mm3)\"}");
        sb.AppendLine("  },");
        sb.AppendLine("  \"oracles\": {");
        sb.AppendLine("    \"u_consume_volume_mm3\": 12000.0,");
        sb.AppendLine("    \"u_consume_bbox_mm\": [0.0, 0.0, 0.0, 30.0, 20.0, 20.0],");
        sb.AppendLine("    \"u_retain_volume_mm3\": 14000.0,");
        sb.AppendLine("    \"u_retain_bbox_mm\": [80.0, 0.0, 0.0, 115.0, 20.0, 20.0],");
        sb.AppendLine("    \"u_retain_tool_volume_mm3\": 8000.0,");
        sb.AppendLine("    \"u_multi_volume_mm3\": 4000.0,");
        sb.AppendLine("    \"u_multi_bbox_mm\": [-5.0, 200.0, 0.0, 35.0, 210.0, 10.0],");
        sb.AppendLine("    \"s_consume_volume_mm3\": 7000.0,");
        sb.AppendLine("    \"s_consume_bbox_mm\": [0.0, 400.0, 0.0, 20.0, 420.0, 20.0],");
        sb.AppendLine("    \"s_retain_volume_mm3\": 6000.0,");
        sb.AppendLine("    \"s_retain_bbox_mm\": [80.0, 400.0, 0.0, 100.0, 420.0, 20.0],");
        sb.AppendLine("    \"s_retain_tool_volume_mm3\": 2000.0,");
        sb.AppendLine("    \"s_multi_volume_mm3\": 3500.0,");
        sb.AppendLine("    \"s_multi_bbox_mm\": [160.0, 400.0, 0.0, 200.0, 410.0, 10.0],");
        sb.AppendLine("    \"s_split_each_volume_mm3\": 1000.0,");
        sb.AppendLine("    \"s_split_total_volume_mm3\": 2000.0,");
        sb.AppendLine("    \"s_split_bboxes_mm\": [[260.0, 400.0, 0.0, 270.0, 410.0, 10.0], [280.0, 400.0, 0.0, 290.0, 410.0, 10.0]],");
        sb.AppendLine("    \"i_consume_volume_mm3\": 2000.0,");
        sb.AppendLine("    \"i_consume_bbox_mm\": [10.0, 610.0, 0.0, 20.0, 620.0, 20.0],");
        sb.AppendLine("    \"i_retain_volume_mm3\": 1600.0,");
        sb.AppendLine("    \"i_retain_bbox_mm\": [92.0, 610.0, 0.0, 100.0, 620.0, 20.0],");
        sb.AppendLine("    \"i_retain_tool_volume_mm3\": 4680.0,");
        sb.AppendLine("    \"i_multi_volume_mm3\": 1500.0,");
        sb.AppendLine("    \"i_multi_intersection_trap_mm3\": 300.0,");
        sb.AppendLine("    \"i_multi_bbox_mm\": [160.0, 600.0, 0.0, 185.0, 606.0, 10.0],");
        sb.AppendLine("    \"bystander_volume_mm3\": 1728.0,");
        sb.AppendLine("    \"bystander_bbox_mm\": [100.0, 1000.0, 0.0, 112.0, 1012.0, 12.0],");
        sb.AppendLine("    \"m4_after_safe_volume_mm3\": 31200.0,");
        sb.AppendLine("    \"m4_after_cut_volume_mm3\": 30688.0,");
        sb.AppendLine("    \"m4_after_target_width_44_volume_mm3\": 33760.0,");
        sb.AppendLine("    \"m4_after_target_width_44_bbox_mm\": [0.0, 1200.0, 0.0, 44.0, 1240.0, 20.0],");
        sb.AppendLine("    \"m4_dual_after_subtract_volume_mm3\": 13500.0,");
        sb.AppendLine("    \"m4_dual_after_subtract_bbox_mm\": [200.0, 1200.0, 5.0, 230.0, 1230.0, 20.0],");
        sb.AppendLine("    \"chain_a_unite_volume_mm3\": 6000.0,");
        sb.AppendLine("    \"chain_a_unite_bbox_mm\": [0.0, 1600.0, 0.0, 30.0, 1620.0, 10.0],");
        sb.AppendLine("    \"chain_a_host_after_subtract_volume_mm3\": 12000.0,");
        sb.AppendLine("    \"chain_a_host_after_subtract_bbox_mm\": [-10.0, 1595.0, -5.0, 15.0, 1625.0, 15.0],");
        sb.AppendLine("    \"chain_b_unite_volume_mm3\": 6000.0,");
        sb.AppendLine("    \"chain_b_unite_bbox_mm\": [100.0, 1600.0, 0.0, 130.0, 1620.0, 10.0],");
        sb.AppendLine("    \"chain_b_host_after_subtract_volume_mm3\": 12000.0,");
        sb.AppendLine("    \"chain_b_host_after_subtract_bbox_mm\": [90.0, 1595.0, -5.0, 115.0, 1625.0, 15.0],");
        sb.AppendLine("    \"reopen_after_unite_volume_mm3\": 2500.0,");
        sb.AppendLine("    \"reopen_after_unite_bbox_mm\": [-5.0, 1400.0, 0.0, 20.0, 1410.0, 10.0],");
        sb.AppendLine("    \"reopen_after_width_26_volume_mm3\": 3100.0,");
        sb.AppendLine("    \"reopen_after_width_26_bbox_mm\": [-5.0, 1400.0, 0.0, 26.0, 1410.0, 10.0]");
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
            sb.Append("\"volume_mm3\": ").Append(vol.HasValue ? JsonFiniteNumber(vol.Value, b.Key + ".volume") : "null").Append(", ");
            sb.Append("\"expected_volume_mm3\": ").Append(b.ExpectedVolumeMm3.HasValue ? JsonFiniteNumber(b.ExpectedVolumeMm3.Value, b.Key + ".expected_volume") : "null").Append(", ");
            sb.Append("\"surface_area_mm2\": ").Append(JsonFiniteNumber(area, b.Key + ".surface_area")).Append(", ");
            sb.Append("\"expected_surface_area_mm2\": ").Append(b.ExpectedSurfaceAreaMm2.HasValue ? JsonFiniteNumber(b.ExpectedSurfaceAreaMm2.Value, b.Key + ".expected_area") : "null").Append(", ");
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
