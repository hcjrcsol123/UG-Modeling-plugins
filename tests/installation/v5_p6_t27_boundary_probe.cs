using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using NXOpen;
using NXOpen.Features;
using NXOpen.GeometricUtilities;
using NXOpen.UF;
using NxSketchMcp.M2;

public static class T27BoundaryProbe
{
    private static readonly CultureInfo CI = CultureInfo.InvariantCulture;

    public static void Main(string[] args)
    {
        string rawJsonPath = Environment.GetEnvironmentVariable("NX_T27_PROBE_JSON");
        string rawProbeDir = Environment.GetEnvironmentVariable("NX_T27_PROBE_DIR");
        if (String.IsNullOrWhiteSpace(rawJsonPath) || String.IsNullOrWhiteSpace(rawProbeDir))
            throw new InvalidOperationException("NX_T27_PROBE_JSON and NX_T27_PROBE_DIR must be set.");

        string jsonPath = Path.GetFullPath(rawJsonPath);
        string probeDir = Path.GetFullPath(rawProbeDir);
        Directory.CreateDirectory(Path.GetDirectoryName(jsonPath));
        Directory.CreateDirectory(probeDir);

        Session session = Session.GetSession();
        if (!session.IsBatch || session.Parts.Work != null || session.Parts.ToArray().Length != 0)
            throw new InvalidOperationException("Expected an empty UG11 batch NX session.");
        UFSession uf = UFSession.GetUFSession();
        M2OpenModelAdapter adapter = new M2OpenModelAdapter();

        Dictionary<string, object> report = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> scenarios = new Dictionary<string, object>(StringComparer.Ordinal);
        report["probe"] = "v5_p6_t27_boundary_probe";
        report["nx_build"] = ReadNxBuild(session);
        report["probe_dir"] = probeDir;
        report["scenarios"] = scenarios;
        report["status"] = "RUNNING";

        try
        {
            scenarios["active_sketch_nx_busy"] = RunScenario1ActiveSketchNxBusy(session, uf, adapter, probeDir);
            scenarios["forced_post_commit_rollback"] = RunScenario2ForcedPostCommitRollback(session, uf, adapter, probeDir);
            scenarios["p5_helical_coexistence_t42_gate_and_save_copy"] =
                RunScenario3CoexistenceT42GateAndSaveCopy(session, uf, adapter, probeDir);
            report["status"] = "PASS";
        }
        catch (Exception ex)
        {
            report["status"] = "FAIL";
            report["error_type"] = ex.GetType().FullName;
            report["error_message"] = ex.Message;
            throw;
        }
        finally
        {
            File.WriteAllText(jsonPath, ToJson(report), new UTF8Encoding(false));
        }
    }

    public static int GetUnloadOption(string arg)
    {
        return (int)Session.LibraryUnloadOption.Immediately;
    }

    private static Dictionary<string, object> RunScenario1ActiveSketchNxBusy(
        Session session, UFSession uf, M2OpenModelAdapter adapter, string probeDir)
    {
        string partPath = Path.Combine(probeDir, "s1_active_sketch.prt");
        Part part;
        Sketch skSweep;
        SketchDimensionalConstraint widthDim;
        Line pathLine;
        Body cylZ;
        CreateBasePart(session, uf, partPath, out part, out skSweep, out widthDim, out pathLine, out cylZ);

        M2ModelBinding binding = adapter.Takeover(partPath, "saved_independent_copy", "t27-m2-s1", "load-s1", 1);
        try
        {
            skSweep.Activate(Sketch.ViewReorient.False);
            string prepareCode = null;
            try
            {
                adapter.PrepareSweep(binding, SweepRequest(
                    binding.RevisionId, skSweep, pathLine, "solid", "transport", 0.0));
                throw new InvalidOperationException("Expected NX_BUSY when preparing sweep with active sketch.");
            }
            catch (M2ModelException ex)
            {
                prepareCode = ex.Code;
                Require(String.Equals(prepareCode, "NX_BUSY", StringComparison.Ordinal),
                    "Expected PrepareSweep Code == NX_BUSY, got " + prepareCode);
            }

            skSweep.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly);
            M3PlanSnapshot plan = adapter.PrepareSweep(binding, SweepRequest(
                binding.RevisionId, skSweep, pathLine, "solid", "transport", 0.0));
            Require(plan != null, "Expected PrepareSweep to succeed after deactivating SK_SWEEP.");

            skSweep.Activate(Sketch.ViewReorient.False);
            int bodyCountBefore = part.Bodies.ToArray().Length;
            int featureCountBefore = part.Features.GetFeatures().Length;
            bool modifiedBefore = uf.Part.IsModified(part.Tag);
            M3ExecutionResult exec = adapter.ExecutePlan(binding, plan);
            Require(exec != null && String.Equals(exec.State, "UNCHANGED", StringComparison.Ordinal),
                "Expected ExecutePlan State == UNCHANGED under active sketch, got " + (exec == null ? "null" : exec.State));
            Require(String.Equals(exec.ErrorCode, "NX_BUSY", StringComparison.Ordinal),
                "Expected ExecutePlan ErrorCode == NX_BUSY, got " + exec.ErrorCode);

            int bodyCountAfter = part.Bodies.ToArray().Length;
            int featureCountAfter = part.Features.GetFeatures().Length;
            bool modifiedAfter = uf.Part.IsModified(part.Tag);
            Require(bodyCountAfter == bodyCountBefore,
                "Expected Part.Bodies count unchanged (" + bodyCountBefore + " vs " + bodyCountAfter + ").");
            Require(featureCountAfter == featureCountBefore,
                "Expected Part.Features count unchanged (" + featureCountBefore + " vs " + featureCountAfter + ").");
            Require(modifiedAfter == modifiedBefore,
                "Expected IsModified unchanged across NX_BUSY ExecutePlan rejection (" + modifiedBefore + " vs " + modifiedAfter + ").");

            skSweep.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly);
            Require(session.ActiveSketch == null, "Expected no active sketch at end of Scenario 1.");

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "PASS" },
                { "prepare_error_code", prepareCode },
                { "execute_state", exec.State },
                { "execute_error_code", exec.ErrorCode },
                { "body_count_before", bodyCountBefore },
                { "body_count_after", bodyCountAfter },
                { "feature_count_before", featureCountBefore },
                { "feature_count_after", featureCountAfter },
                { "is_modified_before", modifiedBefore },
                { "is_modified_after", modifiedAfter }
            };
        }
        finally
        {
            CloseAndRelease(session, adapter, binding);
        }
    }

    private static Dictionary<string, object> RunScenario2ForcedPostCommitRollback(
        Session session, UFSession uf, M2OpenModelAdapter adapter, string probeDir)
    {
        string partPath = Path.Combine(probeDir, "s2_forced_rollback.prt");
        Part part;
        Sketch skSweep;
        SketchDimensionalConstraint widthDim;
        Line pathLine;
        Body cylZ;
        CreateBasePart(session, uf, partPath, out part, out skSweep, out widthDim, out pathLine, out cylZ);

        M2ModelBinding binding = adapter.Takeover(partPath, "saved_independent_copy", "t27-m2-s2", "load-s2", 1);
        try
        {
            Require(CountSkinFeatures(part) == 0, "Expected 0 SKIN features before Scenario 2.");

            string revBefore = binding.RevisionId;
            M3SweepRequest request = SweepRequest(
                binding.RevisionId, skSweep, pathLine, "solid", "transport", 0.0);
            M3PlanSnapshot stalePlan = adapter.PrepareSweep(binding, request);
            M3PlanSnapshot plan = adapter.PrepareSweep(binding, request);
            SetForcedPostCommitFailure(plan, true);
            M3ExecutionResult exec;
            try
            {
                exec = adapter.ExecutePlan(binding, plan);
            }
            finally
            {
                SetForcedPostCommitFailure(plan, false);
            }

            Require(exec != null && String.Equals(exec.State, "ROLLED_BACK", StringComparison.Ordinal),
                "Expected State == ROLLED_BACK, got " + (exec == null ? "null" : exec.State));
            Require(String.Equals(exec.ErrorCode, "M3_OPERATION_ROLLED_BACK", StringComparison.Ordinal),
                "Expected ErrorCode == M3_OPERATION_ROLLED_BACK, got " + exec.ErrorCode);

            int revNumBefore = Int32.Parse(revBefore, CI);
            int revNumAfter = Int32.Parse(binding.RevisionId, CI);
            Require(revNumAfter > revNumBefore,
                "Expected binding.RevisionId to advance (" + revBefore + " -> " + binding.RevisionId + ").");
            Require(String.Equals(exec.RevisionId, binding.RevisionId, StringComparison.Ordinal),
                "Expected outcome RevisionId to match binding.RevisionId.");

            M3ExecutionResult staleExec = adapter.ExecutePlan(binding, stalePlan);
            Require(staleExec != null && String.Equals(staleExec.State, "UNCHANGED", StringComparison.Ordinal),
                "Expected pre-captured stalePlan State == UNCHANGED after rollback.");
            Require(String.Equals(staleExec.ErrorCode, "STALE_PLAN", StringComparison.Ordinal),
                "Expected pre-captured stalePlan ErrorCode == STALE_PLAN after rollback, got " + staleExec.ErrorCode);

            int skinAfter = CountSkinFeatures(part);
            Require(skinAfter == 0, "Expected 0 SKIN features after rollback, got " + skinAfter);
            int bodiesAfter = part.Bodies.ToArray().Length;
            Require(bodiesAfter == 1, "Expected 1 body after rollback, got " + bodiesAfter);
            bool modifiedAfter = uf.Part.IsModified(part.Tag);
            Require(!modifiedAfter, "Expected IsModified == false after rollback.");

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "PASS" },
                { "revision_before", revBefore },
                { "revision_after", binding.RevisionId },
                { "state", exec.State },
                { "error_code", exec.ErrorCode },
                { "stale_plan_state", staleExec.State },
                { "stale_plan_error_code", staleExec.ErrorCode },
                { "skin_features_after", skinAfter },
                { "bodies_after", bodiesAfter },
                { "is_modified_after", modifiedAfter }
            };
        }
        finally
        {
            CloseAndRelease(session, adapter, binding);
        }
    }

    private static Dictionary<string, object> RunScenario3CoexistenceT42GateAndSaveCopy(
        Session session, UFSession uf, M2OpenModelAdapter adapter, string probeDir)
    {
        string partPath = Path.Combine(probeDir, "s3_coexistence.prt");
        string reopenPath = Path.Combine(probeDir, "s3_reopened.prt");
        if (File.Exists(reopenPath))
            File.Delete(reopenPath);

        Part part;
        Sketch skSweep;
        SketchDimensionalConstraint widthDim;
        Line pathLine;
        Body cylZ;
        CreateBasePart(session, uf, partPath, out part, out skSweep, out widthDim, out pathLine, out cylZ);

        M2ModelBinding binding = adapter.Takeover(partPath, "saved_independent_copy", "t27-m2-s3", "load-s3", 1);
        try
        {
            // Step 1: P5 thread on CYL_Z (D=20/18, P=2, L=14), creating M7_NATIVE_HELICAL_SWEEP SKIN feature.
            M3PlanSnapshot threadPlan = adapter.PrepareThread(binding, new M7ThreadRequest
            {
                RevisionId = binding.RevisionId,
                TargetBodyId = cylZ.JournalIdentifier,
                Axis = "Z",
                AxisOriginMm = new double[] { 120.0, 0.0, 0.0 },
                StartMm = 0.0,
                LengthMm = 14.0,
                Handedness = "right",
                Direction = "positive",
                MajorDiameterMm = 20.0,
                MinorDiameterMm = 18.0,
                PitchMm = 2.0
            });
            M3ExecutionResult threadExec = adapter.ExecutePlan(binding, threadPlan);
            Require(threadExec != null && String.Equals(threadExec.State, "APPLIED", StringComparison.Ordinal),
                "Expected P5 Thread ExecutePlan State == APPLIED, got " +
                (threadExec == null ? "null" : threadExec.State + " / " + threadExec.ErrorCode));
            M3VerificationResult threadVer = adapter.VerifyPlan(binding, threadPlan);
            Require(threadVer != null && threadVer.Verified,
                "Expected P5 Thread VerifyPlan Verified == true, got " + (threadVer == null ? "null" : threadVer.ErrorCode));

            int helicalSkinCount = CountHelicalSweepSkinFeatures(part);
            Require(helicalSkinCount == 1,
                "Expected 1 M7_NATIVE_HELICAL_SWEEP SKIN feature after P5 thread, got " + helicalSkinCount);

            // Step 2: T27 solid linear_twist (+30 deg) on SK_SWEEP + P_Z on the same part.
            M3PlanSnapshot sweepPlan = adapter.PrepareSweep(binding, SweepRequest(
                binding.RevisionId, skSweep, pathLine, "solid", "linear_twist", 30.0));
            M3ExecutionResult sweepExec = adapter.ExecutePlan(binding, sweepPlan);
            Require(sweepExec != null && String.Equals(sweepExec.State, "APPLIED", StringComparison.Ordinal),
                "Expected T27 Sweep ExecutePlan State == APPLIED, got " +
                (sweepExec == null ? "null" : sweepExec.State + " / " + sweepExec.ErrorCode));
            M3VerificationResult sweepVer = adapter.VerifyPlan(binding, sweepPlan);
            Require(sweepVer != null && sweepVer.Verified,
                "Expected T27 Sweep VerifyPlan Verified == true, got " + (sweepVer == null ? "null" : sweepVer.ErrorCode));

            Require(CountHelicalSweepSkinFeatures(part) == 1,
                "Expected P5 M7_NATIVE_HELICAL_SWEEP SKIN feature preserved after T27 sweep.");
            Require(CountNonHelicalSkinFeatures(part) == 1,
                "Expected 1 T27 Swept SKIN feature after T27 sweep.");

            // Step 3: T42 PrepareParameterEdit on SK_SWEEP width_dim (10 -> 14 mm) must fail closed.
            string t42GateCode = null;
            try
            {
                adapter.PrepareParameterEdit(binding, new M2ParameterEditRequest
                {
                    RevisionId = binding.RevisionId,
                    SketchId = skSweep.JournalIdentifier,
                    ConstraintId = widthDim.JournalIdentifier,
                    ValueText = "14",
                    Unit = "mm"
                });
                throw new InvalidOperationException(
                    "Expected T42 PrepareParameterEdit to fail closed with UNSUPPORTED_SWEEP_PRESERVATION.");
            }
            catch (M2ModelException ex)
            {
                t42GateCode = ex.Code;
                Require(String.Equals(t42GateCode, "UNSUPPORTED_SWEEP_PRESERVATION", StringComparison.Ordinal),
                    "Expected T42 PrepareParameterEdit Code == UNSUPPORTED_SWEEP_PRESERVATION, got " + t42GateCode);
            }

            // Step 4: SaveCopy(reopen=true) to a new .prt in NX_T27_PROBE_DIR.
            M2SaveCopyResult saveRes = adapter.SaveCopy(binding, reopenPath, true);
            Require(saveRes != null && String.Equals(saveRes.State, "SAVED", StringComparison.Ordinal) && saveRes.Reopened,
                "Expected SaveCopy(reopen=true) State == SAVED and Reopened == true, got " +
                (saveRes == null ? "null" : saveRes.State + " / " + saveRes.ErrorCode));

            Dictionary<string, object> reopenComparison = (Dictionary<string, object>)saveRes.Evidence["reopen_comparison"];
            bool sweptVerified = (bool)reopenComparison["swept_definitions"];
            bool threadVerified = (bool)reopenComparison["thread_definitions"];
            Require(sweptVerified, "Expected reopen_comparison['swept_definitions'] == true.");
            Require(threadVerified, "Expected reopen_comparison['thread_definitions'] == true.");

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "PASS" },
                { "thread_feature_id", threadVer.Result["feature_id"] },
                { "helical_sweep_skin_count", helicalSkinCount },
                { "sweep_feature_id", sweepVer.Result["feature_id"] },
                { "sweep_state", sweepExec.State },
                { "sweep_verified", sweepVer.Verified },
                { "t42_gate_error_code", t42GateCode },
                { "save_state", saveRes.State },
                { "save_reopened", saveRes.Reopened },
                { "reopen_path", reopenPath },
                { "swept_definitions_verified", sweptVerified },
                { "thread_definitions_verified", threadVerified }
            };
        }
        finally
        {
            CloseAndRelease(session, adapter, binding);
        }
    }

    private static M3SweepRequest SweepRequest(
        string revisionId, Sketch skSweep, Line pathLine,
        string profileOutput, string orientationMode, double twistAngleDeg)
    {
        return new M3SweepRequest
        {
            RevisionId = revisionId,
            SketchId = skSweep.JournalIdentifier,
            PathCurveIds = new string[] { pathLine.JournalIdentifier },
            ProfileOutput = profileOutput,
            OrientationMode = orientationMode,
            TwistAngleDeg = twistAngleDeg
        };
    }

    private static void SetForcedPostCommitFailure(M3PlanSnapshot plan, bool value)
    {
        FieldInfo field = plan.AdapterState.GetType().GetField(
            "ForcePostCommitVerificationFailureForTesting",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (field == null)
            throw new InvalidOperationException("ForcePostCommitVerificationFailureForTesting field not found on AdapterState.");
        field.SetValue(plan.AdapterState, value);
    }

    private static int CountSkinFeatures(Part part)
    {
        int count = 0;
        foreach (Feature feature in part.Features.GetFeatures())
        {
            if (feature != null && String.Equals(feature.FeatureType, "SKIN", StringComparison.OrdinalIgnoreCase))
                count++;
        }
        return count;
    }

    private static int CountHelicalSweepSkinFeatures(Part part)
    {
        int count = 0;
        foreach (Feature feature in part.Features.GetFeatures())
        {
            if (feature != null &&
                String.Equals(feature.FeatureType, "SKIN", StringComparison.OrdinalIgnoreCase) &&
                feature.HasUserAttribute("M7_NATIVE_HELICAL_SWEEP", NXObject.AttributeType.String, -1))
                count++;
        }
        return count;
    }

    private static int CountNonHelicalSkinFeatures(Part part)
    {
        int count = 0;
        foreach (Feature feature in part.Features.GetFeatures())
        {
            if (feature != null &&
                String.Equals(feature.FeatureType, "SKIN", StringComparison.OrdinalIgnoreCase) &&
                !feature.HasUserAttribute("M7_NATIVE_HELICAL_SWEEP", NXObject.AttributeType.String, -1))
                count++;
        }
        return count;
    }

    private static void CreateBasePart(
        Session session, UFSession uf, string partPath,
        out Part part, out Sketch skSweep, out SketchDimensionalConstraint widthDim,
        out Line pathLine, out Body cylZ)
    {
        Require(session.Parts.Work == null && session.Parts.ToArray().Length == 0,
            "Expected clean empty session before creating base part.");
        if (File.Exists(partPath))
            File.Delete(partPath);

        session.Preferences.Sketch.ContinuousAutoDimensioning = false;
        part = session.Parts.NewDisplay(partPath, Part.Units.Millimeters);

        skSweep = CreateClosedXyRectSketch(part, session, uf, "SK_SWEEP", 0.0, 0.0, 10.0, 8.0, out widthDim);
        pathLine = part.Curves.CreateLine(new Point3d(0.0, 0.0, 0.0), new Point3d(0.0, 0.0, 40.0));
        pathLine.SetName("P_Z");
        Require(Math.Abs(pathLine.GetLength() - 40.0) <= 1e-6, "Expected P_Z length == 40 mm.");
        cylZ = CreateCylinderBodyZ(part, session, "CYL_Z", new Point3d(120.0, 0.0, 0.0), 10.0, 0.0, 20.0);

        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "t27_probe_base_update");
        int errors = session.UpdateManager.DoUpdate(mark);
        session.DeleteUndoMark(mark, "");
        Require(errors == 0, "Base part DoUpdate reported " + errors + " errors.");
        Require(session.ActiveSketch == null, "Expected no active sketch before saving base part.");
        Require(part.Bodies.ToArray().Length == 1 && cylZ.IsSolidBody, "Expected 1 solid body CYL_Z.");

        int faults;
        int[] fTypes;
        Tag[] fTags;
        uf.Modl.AskBodyConsistency(cylZ.Tag, out faults, out fTypes, out fTags);
        Require(faults == 0, "CYL_Z consistency faults: " + faults);

        using (PartSaveStatus saved = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False))
            Require(saved.NumberUnsavedParts == 0, "Could not save base part.");
        Require(!uf.Part.IsModified(part.Tag), "Expected clean IsModified == false after saving base part.");
    }

    private static Sketch CreateClosedXyRectSketch(
        Part part, Session session, UFSession uf, string sketchName,
        double x0, double y0, double width, double height,
        out SketchDimensionalConstraint widthDim)
    {
        Sketch sk = CreateWorldSketch(part, new Point3d(x0, y0, 0.0),
            new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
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

            widthDim = CreateLineSpanDim(sk, bot,
                Sketch.ConstraintType.HorizontalDim, new Point3d(x0 + 0.5 * width, y0 - 3.0, 0.0),
                width.ToString("R", CI));
            SketchDimensionalConstraint heightDim = CreateLineSpanDim(sk, lft,
                Sketch.ConstraintType.VerticalDim, new Point3d(x0 - 3.0, y0 + 0.5 * height, 0.0),
                height.ToString("R", CI));

            sk.Update();
            int dof;
            Sketch.Status st = sk.GetStatus(out dof);
            Require(st == Sketch.Status.WellConstrained && dof == 0,
                "Expected SK_SWEEP WellConstrained (dof=0), got " + st + " (dof=" + dof + ").");
            Require(widthDim.DimensionState == SketchDimensionalConstraint.DimensionStateType.Driving &&
                heightDim.DimensionState == SketchDimensionalConstraint.DimensionStateType.Driving,
                "Expected Driving width and height dimensions.");
        }
        finally
        {
            DeactivateIfActive(session, sk);
        }
        sk.SetName(sketchName);
        VerifyInternalDatumCsys(uf, sk);
        return sk;
    }

    private static void VerifyInternalDatumCsys(UFSession uf, Sketch sk)
    {
        Feature[] parents = sk.Feature.GetParents();
        Require(parents != null && parents.Length == 1 && parents[0] is DatumCsys,
            "Sketch " + sk.Name + " must have one internal DatumCsys parent.");
        DatumCsys datum = (DatumCsys)parents[0];
        Tag csysTag, originTag;
        Tag[] axisTags, planeTags;
        uf.Modl.AskDatumCsysComponents(datum.Tag, out csysTag, out originTag, out axisTags, out planeTags);
        NXObject attach = sk.AttachPlane as NXObject;
        Require(attach != null && attach.Tag.Equals(planeTags[0]),
            "Sketch " + sk.Name + " must attach to its internal DatumCsys XY plane.");
    }

    private static Body CreateCylinderBodyZ(
        Part part, Session session, string bodyName,
        Point3d origin, double radius, double startDist, double endDist)
    {
        Sketch sk = CreateWorldSketch(part, origin, new Vector3d(0.0, 0.0, 1.0), new Vector3d(1.0, 0.0, 0.0));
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
            int dof;
            Sketch.Status status = sk.GetStatus(out dof);
            Require(status == Sketch.Status.UnderConstrained || status == Sketch.Status.WellConstrained,
                "Unexpected CYL_Z sketch status: " + status);
            helpPoint = new Point3d(
                origin.X + radius * ux.X,
                origin.Y + radius * ux.Y,
                origin.Z + radius * ux.Z);
        }
        finally
        {
            DeactivateIfActive(session, sk);
        }
        sk.SetName("SK_" + bodyName);

        Section section = part.Sections.CreateSection(0.0095, 0.01, 0.5);
        CurveFeatureRule rule = part.ScRuleFactory.CreateRuleCurveFeature(new Feature[] { sk.Feature });
        section.SetAllowedEntityTypes(Section.AllowTypes.OnlyCurves);
        section.SetAllowRefCrvs(false);
        section.AddToSection(new SelectionIntentRule[] { rule }, circle, null, null,
            helpPoint, Section.Mode.Create, false);

        Direction dir = part.Directions.CreateDirection(sk.Origin, new Vector3d(0.0, 0.0, 1.0),
            SmartObject.UpdateOption.WithinModeling);

        ExtrudeBuilder builder = part.Features.CreateExtrudeBuilder(null);
        Feature feat;
        try
        {
            builder.Section = section;
            builder.Direction = dir;
            builder.FeatureOptions.BodyType = FeatureOptions.BodyStyle.Solid;
            builder.Draft.DraftOption = SimpleDraft.SimpleDraftType.NoDraft;
            builder.Draft.DraftAngle.RightHandSide = "0";
            builder.Draft.FrontDraftAngle.RightHandSide = "0";
            builder.Draft.BackDraftAngle.RightHandSide = "0";
            builder.Offset.Option = NXOpen.GeometricUtilities.Type.NoOffset;
            builder.Offset.StartOffset.RightHandSide = "0";
            builder.Offset.EndOffset.RightHandSide = "0";
            builder.Limits.StartExtend.TrimType = Extend.ExtendType.Value;
            builder.Limits.EndExtend.TrimType = Extend.ExtendType.Value;
            builder.Limits.StartExtend.Value.RightHandSide = startDist.ToString("R", CI);
            builder.Limits.EndExtend.Value.RightHandSide = endDist.ToString("R", CI);
            builder.BooleanOperation.Type = BooleanOperation.BooleanType.Create;
            feat = builder.CommitFeature();
        }
        finally
        {
            builder.Destroy();
        }

        BodyFeature bodyFeature = feat as BodyFeature;
        Require(bodyFeature != null, "Expected BodyFeature for " + bodyName);
        Body[] bodies = bodyFeature.GetBodies();
        Require(bodies != null && bodies.Length == 1 && bodies[0] != null && bodies[0].IsSolidBody,
            "Expected one solid body for " + bodyName);
        bodies[0].SetName(bodyName);
        return bodies[0];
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

    private static SketchDimensionalConstraint CreateLineSpanDim(
        Sketch sketch, Line line, Sketch.ConstraintType type, Point3d helpPoint, string literalRhs)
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
        Require(dim != null && dim.AssociatedExpression != null, "Expected driving dimension with AssociatedExpression.");
        dim.AssociatedExpression.RightHandSide = literalRhs;
        return dim;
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

    private static void CloseAndRelease(Session session, M2OpenModelAdapter adapter, M2ModelBinding binding)
    {
        if (binding != null)
            adapter.Release(binding);
        if (session.ActiveSketch != null)
            session.ActiveSketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly);
        foreach (BasePart openPart in session.Parts.ToArray())
        {
            if (openPart != null)
                openPart.Close(BasePart.CloseWholeTree.True, BasePart.CloseModified.CloseModified, null);
        }
    }

    private static string ReadNxBuild(Session session)
    {
        string build = null;
        try { build = session.GetEnvironmentVariableValue("NX_FULL_VERSION"); }
        catch { build = null; }
        if (!String.IsNullOrWhiteSpace(build))
            return build;
        return System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(Part).Assembly.Location).FileVersion;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static string ToJson(object value)
    {
        StringBuilder sb = new StringBuilder();
        AppendJson(sb, value);
        return sb.ToString();
    }

    private static void AppendJson(StringBuilder sb, object value)
    {
        if (value == null)
        {
            sb.Append("null");
            return;
        }
        bool? flag = value as bool?;
        if (flag.HasValue)
        {
            sb.Append(flag.Value ? "true" : "false");
            return;
        }
        string text = value as string;
        if (text != null)
        {
            AppendJsonString(sb, text);
            return;
        }
        if (value is int || value is long || value is short || value is byte)
        {
            sb.Append(Convert.ToInt64(value, CI).ToString(CI));
            return;
        }
        if (value is double || value is float || value is decimal)
        {
            double num = Convert.ToDouble(value, CI);
            if (Double.IsNaN(num) || Double.IsInfinity(num))
                throw new InvalidOperationException("Non-finite numeric value in JSON output.");
            sb.Append((num == 0.0 ? 0.0 : num).ToString("R", CI));
            return;
        }
        System.Collections.IDictionary dict = value as System.Collections.IDictionary;
        if (dict != null)
        {
            sb.Append('{');
            bool first = true;
            foreach (System.Collections.DictionaryEntry entry in dict)
            {
                if (!first) sb.Append(", ");
                first = false;
                AppendJsonString(sb, Convert.ToString(entry.Key, CI));
                sb.Append(": ");
                AppendJson(sb, entry.Value);
            }
            sb.Append('}');
            return;
        }
        System.Collections.IEnumerable seq = value as System.Collections.IEnumerable;
        if (seq != null)
        {
            sb.Append('[');
            bool first = true;
            foreach (object item in seq)
            {
                if (!first) sb.Append(", ");
                first = false;
                AppendJson(sb, item);
            }
            sb.Append(']');
            return;
        }
        AppendJsonString(sb, Convert.ToString(value, CI));
    }

    private static void AppendJsonString(StringBuilder sb, string value)
    {
        sb.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\\') sb.Append("\\\\");
            else if (c == '"') sb.Append("\\\"");
            else if (c == '\r') sb.Append("\\r");
            else if (c == '\n') sb.Append("\\n");
            else if (c == '\t') sb.Append("\\t");
            else if (c < 0x20) sb.AppendFormat(CI, "\\u{0:x4}", (int)c);
            else sb.Append(c);
        }
        sb.Append('"');
    }
}
