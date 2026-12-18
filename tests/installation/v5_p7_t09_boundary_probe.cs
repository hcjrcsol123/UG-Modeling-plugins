using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using NXOpen;
using NXOpen.UF;
using Map = System.Collections.Generic.Dictionary<string, object>;

public static class T09BoundaryProbe
{
    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    public static void Main(string[] args)
    {
        string root = Environment.GetEnvironmentVariable("NX_T09_PROBE_ROOT");
        string bin = Path.Combine(root, "bin");
        string path = Path.Combine(root, "probe", "t09_reference.prt");
        string output = Path.Combine(root, "evidence", "boundary-probe.json");
        Session session = Session.GetSession();
        UFSession uf = UFSession.GetUFSession();
        Check(session.IsBatch && session.Parts.Work == null, "Expected empty batch session");

        // run_journal has no project references. Bind only the staged public API.
        Assembly bridge = Assembly.LoadFrom(Path.Combine(bin, "M2Bridge.dll"));
        Assembly entry = Assembly.LoadFrom(Path.Combine(bin, "M2Entry.dll"));
        Type api = entry.GetType("M2OpenModelAdapter", true);
        object adapter = Activator.CreateInstance(api);
        string build = session.GetEnvironmentVariableValue("NX_FULL_VERSION");
        if (String.IsNullOrWhiteSpace(build))
            build = FileVersionInfo.GetVersionInfo(typeof(Part).Assembly.Location).FileVersion;
        Map report = new Map {
            { "probe", "v5_p7_t09_boundary_probe" }, { "nx_build", build },
            { "part_path", path }, { "status", "FAIL" }, { "scope", "direct_adapter" }
        };
        try
        {
            Check(build == "11.0.0.33", "Unexpected NX build");
            PartLoadStatus load;
            Part part = session.Parts.OpenDisplay(path, out load);
            load.Dispose();
            Check(!uf.Part.IsModified(part.Tag), "Dirty input");
            object binding = api.GetMethod("Takeover").Invoke(adapter,
                new object[] { path, "saved_independent_copy", "t09-probe", "t09-batch", 1 });
            object revision = binding.GetType().GetField("RevisionId").GetValue(binding);
            Map snapshot = (Map)api.GetMethod("InspectReference").Invoke(adapter,
                new object[] { binding, revision, "ordinary", null });
            report["ordinary"] = snapshot;
            Check((bool)snapshot["ok"] && !(bool)snapshot["read_consistency_fault"] &&
                !uf.Part.IsModified(part.Tag), "Clean ordinary snapshot failed");

            Map body = (Map)((Map)snapshot["inventory"])["selected_body"];
            Map hole = ((List<object>)body["faces"]).Find(delegate(object item) {
                return (string)((Map)item)["surface_type"] == "Cylindrical";
            }) as Map;
            Type selectorType = bridge.GetType("NxSketchMcp.M2.V3ReferenceFaceSelector", true);
            object selector = Activator.CreateInstance(selectorType);
            selectorType.GetField("Label").SetValue(selector, "hole");
            selectorType.GetField("SurfaceType").SetValue(selector, "Cylindrical");
            selectorType.GetField("UfType").SetValue(selector, 16);
            selectorType.GetField("EdgeCount").SetValue(selector, 2);
            selectorType.GetField("BoundingBox").SetValue(selector, ((Map)hole["native_face_data"])["bounding_box"]);
            Array selectors = Array.CreateInstance(selectorType, 1);
            selectors.SetValue(selector, 0);
            Type requestType = bridge.GetType("NxSketchMcp.M2.V3ReferenceDetailRequest", true);
            object request = Activator.CreateInstance(requestType);
            requestType.GetField("Selectors").SetValue(request, selectors);
            requestType.GetField("MatchLinear").SetValue(request, 1e-6);
            requestType.GetField("CurveTolerance").SetValue(request, 0.001);
            requestType.GetField("SurfaceTolerance").SetValue(request, 0.001);
            MethodInfo inspect = api.GetMethod("InspectReferenceDetail");
            Map clean = (Map)inspect.Invoke(adapter, new object[] { binding, revision, "clean", null, request });
            report["clean_detail"] = clean;
            Check((bool)clean["ok"] && !(bool)clean["read_consistency_fault"] &&
                !uf.Part.IsModified(part.Tag), "Clean native detail failed");
            string native = Path.Combine(bin, "ReferenceGeometryNative.dll");
            foreach (ProcessModule module in Process.GetCurrentProcess().Modules)
                if (String.Equals(module.FileName, native, StringComparison.OrdinalIgnoreCase))
                    report["native_dll"] = module.FileName;
            Check(report.ContainsKey("native_dll"), "Staged native DLL was not loaded");

            // Only this disposable copy is dirtied. Stop at the adapter fault that
            // triggers UNKNOWN_FROZEN in BridgeServer. No subsequent NX writes.
            part.Curves.CreateLine(new Point3d(80, 0, 0), new Point3d(90, 0, 0));
            Check(uf.Part.IsModified(part.Tag), "Probe edit did not dirty part");
            Map dirty = (Map)inspect.Invoke(adapter, new object[] { binding, revision, "dirty", null, request });
            report["dirty_detail"] = dirty;
            Map change = (Map)dirty["first_change"];
            Check(!(bool)dirty["ok"] && (bool)dirty["read_consistency_fault"] &&
                (string)change["stage"] == "capture_before:pre" && (bool)change["dirty"],
                "Expected dirty detail stop at capture_before:pre");
            report["status"] = "PASS";
        }
        catch (Exception ex)
        {
            report["error_message"] = ex.GetBaseException().Message;
            throw;
        }
        finally
        {
            MethodInfo serialize = bridge.GetType("NxSketchMcp.M2.M2Json", true).GetMethod("CanonicalText");
            File.WriteAllText(output, (string)serialize.Invoke(null, new object[] { report }), new UTF8Encoding(false));
        }
    }

    public static int GetUnloadOption(string arg) { return (int)Session.LibraryUnloadOption.Immediately; }
}
