using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using NXOpen;
using NXOpen.UF;
using NxSketchMcp.M2;

// Shared UG11 read path. Revisions track the observable inventory.
public sealed partial class M2OpenModelAdapter : IM2ModelAdapter, IM2Ug11DirectAdapter, IM4FaceQueryAdapter
{
    private sealed class State
    {
        internal Session Session;
        internal Part Part;
        internal string Path;
        internal string Tag;
        internal string Canonical;
        internal Dictionary<string, double?> VolumeBaseline;
        internal int Revision;
        internal string Units;
        internal bool FullyLoaded;
        internal bool PhysicalReadOnly;
        internal bool? PendingDirtyBefore;
    }

    public M2ModelBinding Takeover(string expectedPartPath, string scope, string sessionEpoch, string loadInstanceId, int bindingEpoch)
    {
        Part part = null;
        bool? before = null;
        string stage = "session";
        try { return TakeoverCore(expectedPartPath, scope, sessionEpoch, loadInstanceId, bindingEpoch, out part, out before, ref stage); }
        catch (NXException ex) { throw ReadFailure("MODEL_READ_FAILED", stage, before, part, "NX error " + ex.ErrorCode.ToString(CultureInfo.InvariantCulture)); }
        catch (M2ModelException ex) { throw ReadFailure(ex.Code, stage, before, part, ex.Message, ex.Diagnostics); }
        catch (Exception ex)
        {
            if (Ug11P2ReadSupport.IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN"))
                throw ReadFailure("M3_ANALYSIS_STATE_UNKNOWN", stage, before, part, ex.GetType().Name + ": " + ex.Message);
            throw ReadFailure("MODEL_READ_FAILED", stage, before, part, ex.GetType().Name);
        }
    }

    private M2ModelBinding TakeoverCore(string expectedPartPath, string scope, string sessionEpoch, string loadInstanceId, int bindingEpoch,
        out Part part, out bool? dirtyBefore, ref string stage)
    {
        part = null;
        dirtyBefore = null;
        if (scope != "saved_independent_copy" && scope != "current_work_part")
            throw new M2ModelException("INVALID_REQUEST", "unsupported artifact scope");
        Session session = Session.GetSession();
        if (session == null) throw new M2ModelException("MODEL_READ_FAILED", "NX session unavailable");
        if (!session.IsBatch)
        {
            UI ui = UI.GetUI();
            if (ui.AskLockStatus() != UI.Status.Unlock || !ui.CanOpenPart())
                throw new M2ModelException("NX_BUSY", "NX UI is busy");
        }
        if (session.IsInTaskEnvironment) throw new M2ModelException("NX_BUSY", "NX task environment is active");
        part = session.Parts.Work;
        if (part == null) throw new M2ModelException("NO_WORK_PART", "NX has no work part");
        stage = "initial_dirty_state";
        dirtyBefore = UFSession.GetUFSession().Part.IsModified(part.Tag);
        stage = "scope_assessment";
        string path = part.FullPath ?? String.Empty;
        if (!String.IsNullOrEmpty(expectedPartPath) && !SamePath(path, expectedPartPath))
            throw new M2ModelException("SESSION_MISMATCH", "active work part path differs from expected path");
        if (scope == "saved_independent_copy" && (String.IsNullOrWhiteSpace(expectedPartPath) ||
            !File.Exists(path) || !String.Equals(Path.GetExtension(path), ".prt", StringComparison.OrdinalIgnoreCase)))
            throw new M2ModelException("UNSUPPORTED_ARTIFACT_SCOPE", "saved independent copy requires an existing native PRT");
        if (scope == "saved_independent_copy" && dirtyBefore.Value)
            throw new M2ModelException("UNSUPPORTED_ARTIFACT_SCOPE", "saved independent copy must be clean");
        if (session.Parts.WorkComponent != null || (part.ComponentAssembly != null && part.ComponentAssembly.RootComponent != null))
            throw new M2ModelException("ASSEMBLY_UNSUPPORTED", "assembly work parts are not supported");
        bool managed;
        UFSession.GetUFSession().UF.IsUgmanagerActive(out managed);
        if (managed || path.StartsWith("@DB", StringComparison.OrdinalIgnoreCase))
            throw new M2ModelException("TEAMCENTER_UNSUPPORTED", "managed work parts are not supported");
        if (!part.IsFullyLoaded) throw new M2ModelException("PART_NOT_FULLY_LOADED", "work part must be fully loaded");
        if (part.PartUnits != BasePart.Units.Millimeters)
            throw new M2ModelException("UNSUPPORTED_UNITS", "UG11 inventory currently requires millimeters");

        State state = new State { Session = session, Part = part, Path = path, Tag = part.Tag.ToString() };
        Dictionary<string, object> assessment = new Dictionary<string, object> {
            { "status", "READ_ONLY_INSPECTION" }, { "artifact_scope", scope },
            { "external_references_assessed", false }, { "native_write_supported", false },
            { "revision_scope", "ug11_read_inventory_only" }
        };
        M2ModelBinding binding = new M2ModelBinding { SessionEpoch = sessionEpoch, LoadInstanceId = loadInstanceId,
            BindingEpoch = bindingEpoch, ArtifactScope = scope, ArtifactKind = "standalone_part", ArtifactAssessment = assessment,
            IsReadOnly = true, PartPath = path, PartTag = state.Tag, AdapterState = state };
#if UG11_EXPERIMENTAL || UG11_DIRECT
        // The direct adapter still requires caller-confirmed provenance for saved_independent_copy
        // and operation-specific scope checks before every write.
        IM2ParameterAvailability parameterAvailability = (object)this as IM2ParameterAvailability;
        bool writeAvailable = FeaturePlanAvailable || (parameterAvailability != null &&
            (parameterAvailability.ParameterEditAvailable || parameterAvailability.SaveCopyAvailable));
        if (writeAvailable && (scope == "saved_independent_copy" || scope == "current_work_part") && !part.IsReadOnly)
        {
            binding.IsReadOnly = false;
#if UG11_DIRECT
            assessment["status"] = "SUPPORTED_LIMITED";
#else
            assessment["status"] = "EXPERIMENTAL_LIMITED";
#endif
            assessment["native_write_supported"] = true;
            assessment["external_file_provenance"] = scope == "saved_independent_copy"
                ? "caller_confirmed_unassessed"
                : "active_work_part_unassessed";
        }
#endif
        try { binding.NxBuild = session.GetEnvironmentVariableValue("NX_FULL_VERSION"); } catch { binding.NxBuild = null; }
        binding.NxBuildSource = "Session.GetEnvironmentVariableValue(NX_FULL_VERSION)";
        stage = "inventory";
        Dictionary<string, object> inventory = Capture(binding, state);
        Dictionary<string, object> effects = (Dictionary<string, object>)inventory["read_effects"];
        effects["is_modified_before_read"] = dirtyBefore.Value;
        effects["dirty_changed_by_read"] = !dirtyBefore.Value && (bool)effects["is_modified_after_read"];
        binding.Identity = Identity(binding, state, effects);
        return binding;
    }

    public bool IsBindingCurrent(M2ModelBinding binding, out string reason)
    {
        reason = null;
        State state = binding == null ? null : binding.AdapterState as State;
        if (state == null || state.Part == null) { reason = "model binding has been released"; return false; }

        bool? recordedBefore = state.PendingDirtyBefore;
        bool? effectiveBefore = recordedBefore;
        Session current = null;
        try
        {
            current = Session.GetSession();
            if (!effectiveBefore.HasValue)
            {
                bool stillOpen;
                Exception openCheckEx;
                bool openChecked = TryCheckPartStillOpen(current ?? state.Session, state, out stillOpen, out openCheckEx);
                if (openChecked && !stillOpen)
                {
                    state.PendingDirtyBefore = null;
                    reason = FormatIdentityReason(null, null, false, "work part is no longer open in session");
                    return false;
                }
                if (!openChecked)
                {
                    return HandleBindingMismatchOrException(state, current, recordedBefore, effectiveBefore,
                        openCheckEx != null ? DescribeIdentityException(openCheckEx) : "NX session or part collection unavailable",
                        openCheckEx ?? new InvalidOperationException("NX session or part collection unavailable"),
                        out reason);
                }
                effectiveBefore = UFSession.GetUFSession().Part.IsModified(state.Part.Tag);
            }

            Part part = current == null ? null : current.Parts.Work;
            Part display = (current == null || current.IsBatch) ? part : current.Parts.Display;
            if (!Object.ReferenceEquals(current, state.Session) || part == null ||
                display == null || !display.Tag.Equals(part.Tag) ||
                current.Parts.WorkComponent != null ||
                part.Tag.ToString() != state.Tag || !SamePath(part.FullPath, state.Path))
            {
                return HandleBindingMismatchOrException(state, current, recordedBefore, effectiveBefore,
                    "work part or session identity changed", null, out reason);
            }

            if (!state.PendingDirtyBefore.HasValue)
                state.PendingDirtyBefore = effectiveBefore;
            return true;
        }
        catch (M2ModelException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return HandleBindingMismatchOrException(state, current, recordedBefore, effectiveBefore,
                DescribeIdentityException(ex), ex, out reason);
        }
    }

    private static bool TryCheckPartStillOpen(Session session, State state, out bool stillOpen, out Exception checkException)
    {
        stillOpen = false;
        checkException = null;
        if (session == null || state == null || state.Part == null)
            return false;
        try
        {
            Tag targetTag = state.Part.Tag;
            if (targetTag == Tag.Null)
                return true;
            PartCollection parts = session.Parts;
            if (parts == null)
                return false;
            BasePart[] openParts = parts.ToArray();
            if (openParts == null)
                return false;
            foreach (BasePart candidate in openParts)
            {
                if (candidate != null && candidate.Tag.Equals(targetTag))
                {
                    stillOpen = true;
                    return true;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            checkException = ex;
            return false;
        }
    }

    private static bool HandleBindingMismatchOrException(
        State state,
        Session currentSession,
        bool? recordedBefore,
        bool? effectiveBefore,
        string mismatchDetail,
        Exception mismatchException,
        out string reason)
    {
        reason = null;
        state.PendingDirtyBefore = null;
        bool? baselineBefore = recordedBefore.HasValue ? recordedBefore : effectiveBefore;

        bool stillOpen;
        Exception openCheckEx;
        bool openChecked = TryCheckPartStillOpen(currentSession ?? state.Session, state, out stillOpen, out openCheckEx);
        if (openChecked && !stillOpen)
        {
            reason = FormatIdentityReason(baselineBefore, null, false, mismatchDetail);
            return false;
        }

        bool dirtyAfterReadable = false;
        bool dirtyAfter = false;
        Exception dirtyReadEx = null;
        if (openChecked && stillOpen && state.Part != null)
        {
            try
            {
                dirtyAfter = UFSession.GetUFSession().Part.IsModified(state.Part.Tag);
                dirtyAfterReadable = true;
            }
            catch (Exception ex)
            {
                dirtyReadEx = ex;
            }
        }

        bool dirtyChanged = baselineBefore.HasValue && dirtyAfterReadable && dirtyAfter != baselineBefore.Value;
        bool unexpectedExceptionOnOpenPart = mismatchException != null || !openChecked;
        if (!dirtyAfterReadable || dirtyChanged || unexpectedExceptionOnOpenPart)
        {
            Exception reportedEx = dirtyReadEx ?? openCheckEx ?? mismatchException;
            Dictionary<string, object> diag = new Dictionary<string, object>(StringComparer.Ordinal);
            diag["dirty_before"] = baselineBefore.HasValue ? (object)baselineBefore.Value : null;
            diag["dirty_after_readable"] = dirtyAfterReadable;
            if (dirtyAfterReadable) diag["dirty_after"] = dirtyAfter;
            diag["part_still_open"] = openChecked ? (object)stillOpen : "unknown";
            diag["reason"] = mismatchDetail;
            diag["exception_type"] = reportedEx == null ? null : reportedEx.GetType().Name;
            throw new M2ModelException("M3_ANALYSIS_STATE_UNKNOWN",
                "Work part dirty state changed or could not be confirmed during binding check.", diag);
        }

        reason = FormatIdentityReason(baselineBefore, dirtyAfter, true, mismatchDetail);
        return false;
    }

    private static string DescribeIdentityException(Exception ex)
    {
        NXException nx = ex as NXException;
        if (nx != null)
            return "NX error " + nx.ErrorCode.ToString(CultureInfo.InvariantCulture);
        return ex == null ? "unknown error" : ex.GetType().Name;
    }

    private static string FormatIdentityReason(bool? before, bool? after, bool afterReadable, string detail)
    {
        return "identity: " + detail + "; dirty_before=" +
            (before.HasValue ? (before.Value ? "true" : "false") : "unknown") +
            "; dirty_after=" + (afterReadable && after.HasValue ? (after.Value ? "true" : "false") : "unknown");
    }

    public Dictionary<string, object> GetSession(M2ModelBinding binding)
    {
        State state = Require(binding);
        Dictionary<string, object> capture = Capture(binding, state);
        Dictionary<string, object> result = Identity(binding, state, (Dictionary<string, object>)capture["read_effects"]);
        result["revision_id"] = binding.RevisionId;
        result["revision_scope"] = "ug11_read_inventory_only";
        string writableStatus = "EXPERIMENTAL_LIMITED";
        string writableReason = "Only operation-specific experimental UG11 scope is supported";
#if UG11_DIRECT
        writableStatus = "SUPPORTED_LIMITED";
        writableReason = "Only the documented bounded UG11 operation scope is supported";
#endif
        result["support"] = new Dictionary<string, object> { { "status", binding.IsReadOnly ? "READ_ONLY_INSPECTION" : writableStatus },
            { "reason", binding.IsReadOnly ? "UG11 native writes are unavailable for this binding" : writableReason } };
        return result;
    }

    public Dictionary<string, object> InspectPart(M2ModelBinding binding)
    { return Capture(binding, Require(binding)); }

    public Dictionary<string, object> QueryFaces(M2ModelBinding binding, string revisionId, string selectorText, string bodyId)
    {
        if (String.IsNullOrWhiteSpace(selectorText))
            throw new M2ModelException("INVALID_REQUEST", "selector is required");
        State state = Require(binding);
        bool? before = null;
        try
        {
            Dictionary<string, object> capture = Capture(binding, state);
            Dictionary<string, object> effects = (Dictionary<string, object>)capture["read_effects"];
            before = (bool)effects["is_modified_before_read"];
            if (!String.Equals(revisionId, binding.RevisionId, StringComparison.Ordinal))
                throw new M2ModelException("STALE_REVISION", "revision_id changed while querying planar faces");
            Dictionary<string, object> result = QueryUg11PlanarFaces(state.Part, revisionId, selectorText, bodyId);
            bool after = UFSession.GetUFSession().Part.IsModified(state.Part.Tag);
            result["part_path"] = state.Path;
            result["part_tag"] = state.Tag;
            result["part_units"] = state.Units;
            result["read_consistency_fault"] = before.Value != after ||
                before.Value != (bool)effects["is_modified_after_read"];
            result["read_effects"] = new Dictionary<string, object> {
                { "is_modified_before_read", before.Value }, { "is_modified_after_read", after },
                { "dirty_changed_by_read", result["read_consistency_fault"] },
                { "scope", "through inventory capture and planar face query" }
            };
            return result;
        }
        catch (NXException ex) { throw ReadFailure("MODEL_READ_FAILED", "planar_face_query", before, state.Part, "NX error " + ex.ErrorCode.ToString(CultureInfo.InvariantCulture)); }
        catch (M2ModelException ex) { throw ReadFailure(ex.Code, "planar_face_query", before, state.Part, ex.Message, ex.Diagnostics); }
    }

    public Dictionary<string, object> InspectSketch(M2ModelBinding binding, string sketchId)
    {
        if (String.IsNullOrWhiteSpace(sketchId)) throw new M2ModelException("INVALID_REQUEST", "sketch_id is required");
        State state = Require(binding);
        Dictionary<string, object> capture = Capture(binding, state);
        foreach (object item in (List<object>)capture["sketches"])
        {
            Dictionary<string, object> sketch = (Dictionary<string, object>)item;
            if (String.Equals(sketch["journal_id"] as string, sketchId, StringComparison.Ordinal))
            {
                Dictionary<string, object> result = new Dictionary<string, object> {
                    { "sketch", sketch }, { "part_path", state.Path },
                    { "part_tag", state.Tag }, { "part_units", state.Units },
                    { "revision_id", binding.RevisionId }, { "revision_scope", "ug11_read_inventory_only" },
                    { "semantic_changed_since_previous_read", capture["inventory_changed_since_previous_read"] },
                    { "read_effects", capture["read_effects"] }
                };
                object supportAssociation;
                if (sketch.TryGetValue("support_association", out supportAssociation))
                    result["support_association"] = supportAssociation;
                object supportFrame;
                if (sketch.TryGetValue("support_frame", out supportFrame))
                    result["support_frame"] = supportFrame;
                object profileGeometry;
                if (sketch.TryGetValue("geometry", out profileGeometry))
                    result["profile_geometry"] = profileGeometry;
                return result;
            }
        }
        Dictionary<string, object> effects = (Dictionary<string, object>)capture["read_effects"];
        throw new M2ModelException("SKETCH_NOT_FOUND", "sketch_id does not identify a work part sketch; dirty_before=" +
            ((bool)effects["is_modified_before_read"] ? "true" : "false") + "; dirty_after=" +
            ((bool)effects["is_modified_after_read"] ? "true" : "false"));
    }

    public void Release(M2ModelBinding binding) { if (binding != null) binding.AdapterState = null; }

    private static State Require(M2ModelBinding binding)
    {
        State state = binding == null ? null : binding.AdapterState as State;
        if (state == null) throw new M2ModelException("STALE_BINDING", "model binding has been released");
        return state;
    }

    private static bool SamePath(string left, string right)
    {
        if (String.IsNullOrEmpty(left) || String.IsNullOrEmpty(right)) return String.Equals(left, right, StringComparison.Ordinal);
        return String.Equals(Path.GetFullPath(left).TrimEnd('\\', '/'), Path.GetFullPath(right).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool ConsumeOrCaptureDirtyBefore(State state)
    {
        if (state.PendingDirtyBefore.HasValue)
        {
            bool baseline = state.PendingDirtyBefore.Value;
            state.PendingDirtyBefore = null;
            return baseline;
        }
        return UFSession.GetUFSession().Part.IsModified(state.Part.Tag);
    }

    private static Dictionary<string, object> Capture(M2ModelBinding binding, State state)
    {
        bool? before = null;
        try
        {
            before = ConsumeOrCaptureDirtyBefore(state);
            return CaptureCore(binding, state, before.Value);
        }
        catch (NXException ex) { throw ReadFailure("MODEL_READ_FAILED", "inventory", before, state.Part, "NX error " + ex.ErrorCode.ToString(CultureInfo.InvariantCulture)); }
        catch (M2ModelException ex) { throw ReadFailure(ex.Code, "inventory", before, state.Part, ex.Message, ex.Diagnostics); }
        catch (Exception ex)
        {
            if (Ug11P2ReadSupport.IsUnknownClassError(ex, "M3_ANALYSIS_STATE_UNKNOWN"))
                throw ReadFailure("M3_ANALYSIS_STATE_UNKNOWN", "inventory", before, state.Part, ex.GetType().Name + ": " + ex.Message);
            throw ReadFailure("MODEL_READ_FAILED", "inventory", before, state.Part, ex.GetType().Name);
        }
    }

    private static Dictionary<string, object> CaptureCore(M2ModelBinding binding, State state, bool before)
    {
        Curve[] curves = state.Part.Curves.ToArray();
        if (curves == null) throw new M2ModelException("MODEL_READ_FAILED", "Part.Curves returned null");
        List<string> curveIds = new List<string>(curves.Length);
        foreach (Curve curve in curves)
        {
            if (curve == null || curve.Tag == Tag.Null || String.IsNullOrEmpty(curve.JournalIdentifier))
                throw new M2ModelException("MODEL_READ_FAILED", "part curve has no native identity");
            curveIds.Add(curve.JournalIdentifier);
        }
        curveIds.Sort(StringComparer.Ordinal);
        List<object> sketches = Ug11P2ReadSupport.BuildSketches(state.Part, "M3_ANALYSIS_STATE_UNKNOWN");
        Dictionary<string, object> view = new Dictionary<string, object> {
            { "schema", "ug11-read-inventory-v1" }, { "bodies", Ug11NativeInventory.Bodies(state.Part) },
            { "features", Ug11NativeInventory.Features(state.Part) }, { "sketches", sketches },
            { "curve_ids", Ug11P2ReadSupport.ObjectStrings(curveIds) },
            { "spatial_curves", Ug11P2ReadSupport.BuildSpatialCurves(state.Part, true) },
            { "expressions", Ug11P2ReadSupport.BuildExpressions(state.Part) }
        };
        state.Units = state.Part.PartUnits.ToString();
        state.FullyLoaded = state.Part.IsFullyLoaded;
        state.PhysicalReadOnly = state.Part.IsReadOnly;
        Dictionary<string, double?> volumes;
        string canonical = Ug11InventoryRevision.SemanticProjection(view, out volumes);
        bool after = UFSession.GetUFSession().Part.IsModified(state.Part.Tag);
        bool changed = !String.Equals(canonical, state.Canonical, StringComparison.Ordinal) ||
            !Ug11InventoryRevision.VolumesEqual(state.VolumeBaseline, volumes);
        if (state.Revision == 0 || changed)
        {
            state.Revision++;
            state.Canonical = canonical;
            state.VolumeBaseline = volumes;
        }
        binding.CanonicalSnapshot = canonical;
        binding.RevisionId = state.Revision.ToString(CultureInfo.InvariantCulture);
        view["revision_id"] = binding.RevisionId;
        view["revision_scope"] = "ug11_read_inventory_only";
        view["inventory_changed_since_previous_read"] = changed;
        view["read_effects"] = new Dictionary<string, object> { { "is_modified_before_read", before },
            { "is_modified_after_read", after }, { "dirty_changed_by_read", !before && after }, { "read_may_mark_modified", true },
            { "scope", "through inventory capture; excludes bridge post-read identity validation" } };
        return view;
    }

    private static M2ModelException ReadFailure(string code, string stage, bool? before, Part part, string detail)
    {
        return ReadFailure(code, stage, before, part, detail, null);
    }

    private static M2ModelException ReadFailure(string code, string stage, bool? before, Part part, string detail,
        Dictionary<string, object> diagnostics)
    {
        string after = "unknown";
        if (part != null)
        {
            try { after = UFSession.GetUFSession().Part.IsModified(part.Tag) ? "true" : "false"; }
            catch { }
        }
        return new M2ModelException(code, stage + ": " + detail + "; dirty_before=" +
            (before.HasValue ? (before.Value ? "true" : "false") : "unknown") + "; dirty_after=" + after, diagnostics);
    }

    private static Dictionary<string, object> Identity(M2ModelBinding binding, State state, Dictionary<string, object> effects)
    {
        return new Dictionary<string, object> { { "nx_build", binding.NxBuild ?? "UNKNOWN" }, { "nx_build_source", binding.NxBuildSource },
            { "nxopen_assembly_version", typeof(Session).Assembly.GetName().Version.ToString() },
            { "process_id", Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) },
            { "session_epoch", binding.SessionEpoch }, { "load_instance_id", binding.LoadInstanceId }, { "binding_epoch", binding.BindingEpoch },
            { "part_path", state.Path }, { "part_tag", state.Tag }, { "part_units", state.Units },
            { "part_load_state", state.FullyLoaded ? "FullyLoaded" : "NotFullyLoaded" },
            { "is_read_only", state.PhysicalReadOnly }, { "model_write_supported", !binding.IsReadOnly },
            { "artifact_scope", binding.ArtifactScope }, { "artifact_kind", binding.ArtifactKind },
            { "support_summary", binding.ArtifactAssessment }, { "is_modified_before_read", effects["is_modified_before_read"] },
            { "is_modified_after_read", effects["is_modified_after_read"] }, { "dirty_changed_by_read", effects["dirty_changed_by_read"] },
            { "read_may_mark_modified", true }, { "read_effects_scope", effects["scope"] } };
    }
}
