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

public static class T33BoundaryProbe
{
    private static readonly CultureInfo CI = CultureInfo.InvariantCulture;

    public static void Main(string[] args)
    {
        string rawJsonPath = Environment.GetEnvironmentVariable("NX_T33_PROBE_JSON");
        string rawProbeDir = Environment.GetEnvironmentVariable("NX_T33_PROBE_DIR");
        if (String.IsNullOrWhiteSpace(rawJsonPath) || String.IsNullOrWhiteSpace(rawProbeDir))
            throw new InvalidOperationException("NX_T33_PROBE_JSON and NX_T33_PROBE_DIR must be set.");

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
        report["probe"] = "v5_p6_t33_boundary_probe";
        report["nx_build"] = ReadNxBuild(session);
        report["probe_dir"] = probeDir;
        report["scenarios"] = scenarios;
        report["status"] = "RUNNING";

        try
        {
            scenarios["active_sketch_nx_busy"] = RunScenario1ActiveSketchNxBusy(session, uf, adapter, probeDir);
            scenarios["forced_post_commit_rollback"] = RunScenario2ForcedPostCommitRollback(session, uf, adapter, probeDir);
            RunScenarios3And4CoexistenceAndSaveCopy(session, uf, adapter, probeDir, scenarios);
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
        Sketch skRect;
        SketchDimensionalConstraint widthDim;
        Body cylZ;
        CreateBasePart(session, uf, partPath, out part, out skRect, out widthDim, out cylZ);

        M2ModelBinding binding = adapter.Takeover(partPath, "saved_independent_copy", "t33-m2-s1", "load-s1", 1);
        try
        {
            skRect.Activate(Sketch.ViewReorient.False);
            string prepareCode = null;
            try
            {
                adapter.PrepareSpatialCurve(binding, TiltedLineRequest(binding.RevisionId));
                throw new InvalidOperationException("Expected NX_BUSY when preparing spatial curve with active sketch.");
            }
            catch (M2ModelException ex)
            {
                prepareCode = ex.Code;
                Require(String.Equals(prepareCode, "NX_BUSY", StringComparison.Ordinal),
                    "Expected PrepareSpatialCurve Code == NX_BUSY, got " + prepareCode);
            }

            skRect.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly);
            M3PlanSnapshot plan = adapter.PrepareSpatialCurve(binding, TiltedLineRequest(binding.RevisionId));
            Require(plan != null, "Expected PrepareSpatialCurve to succeed after deactivating SK_RECT.");

            skRect.Activate(Sketch.ViewReorient.False);
            int curveCountBefore = part.Curves.ToArray().Length;
            bool modifiedBefore = uf.Part.IsModified(part.Tag);
            M3ExecutionResult exec = adapter.ExecutePlan(binding, plan);
            Require(exec != null && String.Equals(exec.State, "UNCHANGED", StringComparison.Ordinal),
                "Expected ExecutePlan State == UNCHANGED under active sketch, got " + (exec == null ? "null" : exec.State));
            Require(String.Equals(exec.ErrorCode, "NX_BUSY", StringComparison.Ordinal),
                "Expected ExecutePlan ErrorCode == NX_BUSY, got " + exec.ErrorCode);
            int curveCountAfter = part.Curves.ToArray().Length;
            Require(curveCountAfter == curveCountBefore,
                "Expected Part.Curves count unchanged (" + curveCountBefore + " vs " + curveCountAfter + ").");
            bool modifiedAfter = uf.Part.IsModified(part.Tag);
            Require(modifiedAfter == modifiedBefore,
                "Expected IsModified unchanged across NX_BUSY ExecutePlan rejection (" + modifiedBefore + " vs " + modifiedAfter + ").");

            skRect.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly);
            Require(session.ActiveSketch == null, "Expected no active sketch at end of Scenario 1.");

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "PASS" },
                { "prepare_error_code", prepareCode },
                { "execute_state", exec.State },
                { "execute_error_code", exec.ErrorCode },
                { "curve_count_before", curveCountBefore },
                { "curve_count_after", curveCountAfter },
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
        Sketch skRect;
        SketchDimensionalConstraint widthDim;
        Body cylZ;
        CreateBasePart(session, uf, partPath, out part, out skRect, out widthDim, out cylZ);

        M2ModelBinding binding = adapter.Takeover(partPath, "saved_independent_copy", "t33-m2-s2", "load-s2", 1);
        try
        {
            Require(CountNonSketchCurves(part) == 0, "Expected 0 non-sketch curves before Scenario 2.");

            Dictionary<string, object> lineEvidence = ExecuteForcedRollbackCase(
                uf, adapter, binding, part, "line", TiltedLineRequest(binding.RevisionId));
            Dictionary<string, object> arcEvidence = ExecuteForcedRollbackCase(
                uf, adapter, binding, part, "arc_center", ObliqueCenterArcRequest(binding.RevisionId));

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "PASS" },
                { "line", lineEvidence },
                { "arc_center", arcEvidence }
            };
        }
        finally
        {
            CloseAndRelease(session, adapter, binding);
        }
    }

    private static Dictionary<string, object> ExecuteForcedRollbackCase(
        UFSession uf, M2OpenModelAdapter adapter, M2ModelBinding binding, Part part,
        string label, M3SpatialCurveRequest request)
    {
        string revBefore = binding.RevisionId;
        M3PlanSnapshot stalePlan = adapter.PrepareSpatialCurve(binding, request);
        M3PlanSnapshot plan = adapter.PrepareSpatialCurve(binding, request);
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
            label + ": expected State == ROLLED_BACK, got " + (exec == null ? "null" : exec.State));
        Require(String.Equals(exec.ErrorCode, "M3_OPERATION_ROLLED_BACK", StringComparison.Ordinal),
            label + ": expected ErrorCode == M3_OPERATION_ROLLED_BACK, got " + exec.ErrorCode);
        int revNumBefore = Int32.Parse(revBefore, CI);
        int revNumAfter = Int32.Parse(binding.RevisionId, CI);
        Require(revNumAfter > revNumBefore,
            label + ": expected binding.RevisionId to advance (" + revBefore + " -> " + binding.RevisionId + ").");
        Require(String.Equals(exec.RevisionId, binding.RevisionId, StringComparison.Ordinal),
            label + ": expected outcome RevisionId to match binding.RevisionId.");

        M3ExecutionResult staleExec = adapter.ExecutePlan(binding, stalePlan);
        Require(staleExec != null && String.Equals(staleExec.State, "UNCHANGED", StringComparison.Ordinal),
            label + ": expected prior plan State == UNCHANGED after rollback.");
        Require(String.Equals(staleExec.ErrorCode, "STALE_PLAN", StringComparison.Ordinal),
            label + ": expected prior plan ErrorCode == STALE_PLAN after rollback, got " + staleExec.ErrorCode);

        int nonSketchAfter = CountNonSketchCurves(part);
        Require(nonSketchAfter == 0, label + ": expected 0 non-sketch curves after rollback, got " + nonSketchAfter);
        bool modifiedAfter = uf.Part.IsModified(part.Tag);
        Require(!modifiedAfter, label + ": expected IsModified == false after rollback.");

        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "revision_before", revBefore },
            { "revision_after", binding.RevisionId },
            { "state", exec.State },
            { "error_code", exec.ErrorCode },
            { "stale_plan_error_code", staleExec.ErrorCode },
            { "non_sketch_curves_after", nonSketchAfter },
            { "is_modified_after", modifiedAfter }
        };
    }

    private static void RunScenarios3And4CoexistenceAndSaveCopy(
        Session session, UFSession uf, M2OpenModelAdapter adapter, string probeDir,
        Dictionary<string, object> scenarios)
    {
        string partPath = Path.Combine(probeDir, "s34_coexistence.prt");
        string reopenPath = Path.Combine(probeDir, "s34_reopened.prt");
        Part part;
        Sketch skRect;
        SketchDimensionalConstraint widthDim;
        Body cylZ;
        CreateBasePart(session, uf, partPath, out part, out skRect, out widthDim, out cylZ);

        M2ModelBinding binding = adapter.Takeover(partPath, "saved_independent_copy", "t33-m2-s34", "load-s34", 1);
        try
        {
            // Scenario 3: create 2 real spatial curves (tilted line + oblique 3D arc) then run T42 width edit 30 -> 36 mm.
            M3VerificationResult lineVer = CreateAndVerifySpatialCurve(adapter, binding, TiltedLineRequest(binding.RevisionId), "s3_line");
            M3VerificationResult arcVer = CreateAndVerifySpatialCurve(adapter, binding, ObliqueCenterArcRequest(binding.RevisionId), "s3_arc");

            Dictionary<string, object> inspectBeforeT42 = adapter.InspectPart(binding);
            List<object> spatialBeforeT42 = (List<object>)inspectBeforeT42["spatial_curves"];
            Require(spatialBeforeT42.Count == 2, "Expected 2 spatial curves before T42, got " + spatialBeforeT42.Count);

            M2ParameterPlanSnapshot paramPlan = adapter.PrepareParameterEdit(binding, new M2ParameterEditRequest
            {
                RevisionId = binding.RevisionId,
                SketchId = skRect.JournalIdentifier,
                ConstraintId = widthDim.JournalIdentifier,
                ValueText = "36",
                Unit = "mm"
            });
            M2ParameterExecutionResult paramExec = adapter.ExecuteParameterEdit(binding, paramPlan, "36", "mm");
            Require(paramExec != null && String.Equals(paramExec.State, "APPLIED", StringComparison.Ordinal),
                "Expected T42 ExecuteParameterEdit State == APPLIED, got " + (paramExec == null ? "null" : paramExec.State));
            M2PartVerificationResult paramVer = adapter.VerifyParameterEdit(binding, paramPlan);
            Require(paramVer != null && paramVer.Verified, "Expected T42 VerifyParameterEdit Verified == true.");

            Dictionary<string, object> inspectAfterT42 = adapter.InspectPart(binding);
            List<object> spatialAfterT42 = (List<object>)inspectAfterT42["spatial_curves"];
            Require(spatialAfterT42.Count == 2, "Expected 2 spatial curves after T42, got " + spatialAfterT42.Count);
            AssertSpatialCurvesGeometricallyIdentical(spatialBeforeT42, spatialAfterT42, "s3_t42_bystander");

            scenarios["t42_bystander_spatial_curve"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "PASS" },
                { "line_curve_id", lineVer.Result["curve_id"] },
                { "arc_curve_id", arcVer.Result["curve_id"] },
                { "t42_state", paramExec.State },
                { "t42_verified", paramVer.Verified },
                { "spatial_curves_count_after_t42", spatialAfterT42.Count }
            };

            // Scenario 4: P5 Thread on CYL_Z -> InspectPart excludes M7 helper curves -> 3rd T33 Circle -> SaveCopy(reopen=true).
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
                "Expected P5 PrepareThread ExecutePlan State == APPLIED, got " + (threadExec == null ? "null" : threadExec.State));
            M3VerificationResult threadVer = adapter.VerifyPlan(binding, threadPlan);
            Require(threadVer != null && threadVer.Verified, "Expected P5 Thread VerifyPlan Verified == true.");

            int m7HelperCountAfterThread = CountM7ThreadCurves(part);
            int threadFeatureCountAfterThread = CountThreadFeatures(part);
            Require(m7HelperCountAfterThread > 0, "Expected P5 thread to generate M7-tagged helper curves.");
            Require(threadFeatureCountAfterThread == 1, "Expected 1 P5 external thread feature, got " + threadFeatureCountAfterThread);

            Dictionary<string, object> inspectAfterThread = adapter.InspectPart(binding);
            List<object> spatialAfterThread = (List<object>)inspectAfterThread["spatial_curves"];
            Require(spatialAfterThread.Count == 2,
                "Expected spatial_curves count == 2 after P5 thread (M7 helpers excluded), got " + spatialAfterThread.Count);

            M3VerificationResult circleVer = CreateAndVerifySpatialCurve(
                adapter, binding, SpatialCircleRequest(binding.RevisionId), "s4_circle");
            Require(CountM7ThreadCurves(part) == m7HelperCountAfterThread,
                "Expected P5 M7 helper curves preserved after creating 3rd T33 circle.");
            Require(CountThreadFeatures(part) == threadFeatureCountAfterThread,
                "Expected P5 thread feature preserved after creating 3rd T33 circle.");

            Dictionary<string, object> inspectAfterCircle = adapter.InspectPart(binding);
            List<object> spatialAfterCircle = (List<object>)inspectAfterCircle["spatial_curves"];
            Require(spatialAfterCircle.Count == 3,
                "Expected spatial_curves count == 3 after creating 3rd T33 circle, got " + spatialAfterCircle.Count);

            M2SaveCopyResult saveRes = adapter.SaveCopy(binding, reopenPath, true);
            Require(saveRes != null && String.Equals(saveRes.State, "SAVED", StringComparison.Ordinal) && saveRes.Reopened,
                "Expected SaveCopy(reopen=true) State == SAVED and Reopened == true, got " +
                (saveRes == null ? "null" : saveRes.State + " / " + saveRes.ErrorCode));
            Dictionary<string, object> reopenComparison = (Dictionary<string, object>)saveRes.Evidence["reopen_comparison"];
            bool spatialVerified = (bool)reopenComparison["spatial_curves_verified"];
            bool threadVerified = (bool)reopenComparison["thread_definitions"];
            Require(spatialVerified, "Expected SaveCopy spatial_curves_verified == true.");
            Require(threadVerified, "Expected SaveCopy thread_definitions == true.");

            Dictionary<string, object> inspectAfterReopen = adapter.InspectPart(binding);
            List<object> spatialAfterReopen = (List<object>)inspectAfterReopen["spatial_curves"];
            Require(spatialAfterReopen.Count == 3,
                "Expected post-reopen InspectPart spatial_curves count == 3, got " + spatialAfterReopen.Count);

            scenarios["p5_helical_coexistence_and_save_copy"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "PASS" },
                { "thread_feature_id", threadVer.Result["feature_id"] },
                { "m7_helper_curve_count", m7HelperCountAfterThread },
                { "spatial_curves_count_after_thread", spatialAfterThread.Count },
                { "circle_curve_id", circleVer.Result["curve_id"] },
                { "spatial_curves_count_before_save", spatialAfterCircle.Count },
                { "save_state", saveRes.State },
                { "save_reopened", saveRes.Reopened },
                { "spatial_curves_verified", spatialVerified },
                { "thread_definitions_verified", threadVerified },
                { "spatial_curves_count_after_reopen", spatialAfterReopen.Count }
            };
        }
        finally
        {
            CloseAndRelease(session, adapter, binding);
        }
    }

    private static M3VerificationResult CreateAndVerifySpatialCurve(
        M2OpenModelAdapter adapter, M2ModelBinding binding, M3SpatialCurveRequest request, string label)
    {
        M3PlanSnapshot plan = adapter.PrepareSpatialCurve(binding, request);
        M3ExecutionResult exec = adapter.ExecutePlan(binding, plan);
        Require(exec != null && String.Equals(exec.State, "APPLIED", StringComparison.Ordinal),
            label + ": expected ExecutePlan State == APPLIED, got " + (exec == null ? "null" : exec.State + " / " + exec.ErrorCode));
        M3VerificationResult ver = adapter.VerifyPlan(binding, plan);
        Require(ver != null && ver.Verified,
            label + ": expected VerifyPlan Verified == true, got " + (ver == null ? "null" : ver.ErrorCode));
        return ver;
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

    private static void AssertSpatialCurvesGeometricallyIdentical(
        List<object> beforeRows, List<object> afterRows, string label)
    {
        Require(beforeRows.Count == afterRows.Count, label + ": count mismatch.");
        Dictionary<string, Dictionary<string, object>> beforeByKind = IndexByKind(beforeRows, label + ".before");
        Dictionary<string, Dictionary<string, object>> afterByKind = IndexByKind(afterRows, label + ".after");
        foreach (KeyValuePair<string, Dictionary<string, object>> entry in beforeByKind)
        {
            Dictionary<string, object> a = entry.Value;
            Dictionary<string, object> b;
            Require(afterByKind.TryGetValue(entry.Key, out b), label + ": missing spatial curve kind " + entry.Key);
            Require(String.Equals(Convert.ToString(a["detail_status"], CI), "SUPPORTED", StringComparison.Ordinal) &&
                String.Equals(Convert.ToString(b["detail_status"], CI), "SUPPORTED", StringComparison.Ordinal),
                label + ": unexpected detail_status for " + entry.Key);
            Require(VecDist((List<object>)a["start"], (List<object>)b["start"]) <= 1e-6,
                label + ": start shifted > 1e-6 mm for " + entry.Key);
            Require(VecDist((List<object>)a["end"], (List<object>)b["end"]) <= 1e-6,
                label + ": end shifted > 1e-6 mm for " + entry.Key);
            if (String.Equals(entry.Key, "ARC", StringComparison.Ordinal))
            {
                Require(VecDist((List<object>)a["center"], (List<object>)b["center"]) <= 1e-6,
                    label + ": arc center shifted > 1e-6 mm.");
                Require(Math.Abs(Convert.ToDouble(a["radius_mm"], CI) - Convert.ToDouble(b["radius_mm"], CI)) <= 1e-6,
                    label + ": arc radius shifted > 1e-6 mm.");
                Require(VecDist((List<object>)a["normal"], (List<object>)b["normal"]) <= 1e-7,
                    label + ": arc normal shifted > 1e-7.");
                Require(Math.Abs(Convert.ToDouble(a["start_angle_rad"], CI) - Convert.ToDouble(b["start_angle_rad"], CI)) <= 1e-7,
                    label + ": arc start_angle_rad shifted > 1e-7.");
                Require(Math.Abs(Convert.ToDouble(a["end_angle_rad"], CI) - Convert.ToDouble(b["end_angle_rad"], CI)) <= 1e-7,
                    label + ": arc end_angle_rad shifted > 1e-7.");
            }
        }
    }

    private static Dictionary<string, Dictionary<string, object>> IndexByKind(List<object> rows, string label)
    {
        var map = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (object item in rows)
        {
            Dictionary<string, object> row = (Dictionary<string, object>)item;
            string kind = Convert.ToString(row["kind"], CI);
            Require(!map.ContainsKey(kind), label + ": duplicate spatial curve kind " + kind);
            map[kind] = row;
        }
        return map;
    }

    private static double VecDist(List<object> a, List<object> b)
    {
        Require(a != null && b != null && a.Count == 3 && b.Count == 3, "Expected 3D vector.");
        double dx = Convert.ToDouble(a[0], CI) - Convert.ToDouble(b[0], CI);
        double dy = Convert.ToDouble(a[1], CI) - Convert.ToDouble(b[1], CI);
        double dz = Convert.ToDouble(a[2], CI) - Convert.ToDouble(b[2], CI);
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static M3SpatialCurveRequest TiltedLineRequest(string revisionId)
    {
        return new M3SpatialCurveRequest
        {
            RevisionId = revisionId,
            CurveType = "line",
            StartMm = new double[] { 10.0, 15.0, 5.0 },
            EndMm = new double[] { 45.0, 35.0, 28.0 }
        };
    }

    private static M3SpatialCurveRequest ObliqueCenterArcRequest(string revisionId)
    {
        return new M3SpatialCurveRequest
        {
            RevisionId = revisionId,
            CurveType = "arc",
            DefinitionMode = "center",
            CenterMm = new double[] { 20.0, 10.0, 15.0 },
            Normal = new double[] { 1.0 / 3.0, 2.0 / 3.0, 2.0 / 3.0 },
            XAxis = new double[] { 2.0 / 3.0, -2.0 / 3.0, 1.0 / 3.0 },
            RadiusMm = 12.0,
            StartAngleDeg = 15.0,
            EndAngleDeg = 135.0
        };
    }

    private static M3SpatialCurveRequest SpatialCircleRequest(string revisionId)
    {
        return new M3SpatialCurveRequest
        {
            RevisionId = revisionId,
            CurveType = "circle",
            CenterMm = new double[] { -25.0, 40.0, 10.0 },
            Normal = new double[] { 2.0 / 3.0, 1.0 / 3.0, 2.0 / 3.0 },
            XAxis = new double[] { -2.0 / 3.0, 2.0 / 3.0, 1.0 / 3.0 },
            RadiusMm = 15.0
        };
    }

    private static int CountNonSketchCurves(Part part)
    {
        var sketchTags = new HashSet<Tag>();
        foreach (Sketch sketch in part.Sketches.ToArray())
            foreach (NXObject member in sketch.GetAllGeometry())
                if (member != null) sketchTags.Add(member.Tag);

        int count = 0;
        foreach (Curve curve in part.Curves.ToArray())
            if (!sketchTags.Contains(curve.Tag)) count++;
        return count;
    }

    private static int CountM7ThreadCurves(Part part)
    {
        int count = 0;
        foreach (Curve curve in part.Curves.ToArray())
            if (curve.HasUserAttribute("M7_NATIVE_THREAD_KEY", NXObject.AttributeType.String, -1))
                count++;
        return count;
    }

    private static int CountThreadFeatures(Part part)
    {
        int count = 0;
        foreach (Feature feature in part.Features.GetFeatures())
            if (feature.HasUserAttribute("M7_NATIVE_EXTERNAL_THREAD", NXObject.AttributeType.String, -1))
                count++;
        return count;
    }

    private static void CreateBasePart(
        Session session, UFSession uf, string partPath,
        out Part part, out Sketch skRect, out SketchDimensionalConstraint widthDim, out Body cylZ)
    {
        Require(session.Parts.Work == null && session.Parts.ToArray().Length == 0,
            "Expected clean empty session before creating base part.");
        if (File.Exists(partPath))
            File.Delete(partPath);

        session.Preferences.Sketch.ContinuousAutoDimensioning = false;
        part = session.Parts.NewDisplay(partPath, Part.Units.Millimeters);

        skRect = CreateClosedXyRectSketch(part, session, "SK_RECT", 0.0, 0.0, 30.0, 20.0, out widthDim);
        cylZ = CreateCylinderBodyZ(part, session, "CYL_Z", new Point3d(120.0, 0.0, 0.0), 10.0, 0.0, 20.0);

        Session.UndoMarkId mark = session.SetUndoMark(Session.MarkVisibility.Invisible, "t33_probe_base_update");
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
        Part part, Session session, string sketchName,
        double x0, double y0, double width, double height,
        out SketchDimensionalConstraint widthDim)
    {
        Sketch sk = CreateWorldSketch(part, new Point3d(0.0, 0.0, 0.0),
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
                "Expected SK_RECT WellConstrained (dof=0), got " + st + " (dof=" + dof + ").");
            Require(widthDim.DimensionState == SketchDimensionalConstraint.DimensionStateType.Driving &&
                heightDim.DimensionState == SketchDimensionalConstraint.DimensionStateType.Driving,
                "Expected Driving width and height dimensions.");
        }
        finally
        {
            DeactivateIfActive(session, sk);
        }
        sk.SetName(sketchName);
        return sk;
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
