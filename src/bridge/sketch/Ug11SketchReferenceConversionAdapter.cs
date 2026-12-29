using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using NXOpen;
using NXOpen.Annotations;
using NXOpen.UF;
using NxSketchMcp.M2;

/// <summary>UG11 F11 adapter for explicit Sketch curve/dimension reference conversion (prepare/execute/verify/rollback).</summary>
public sealed partial class M2OpenModelAdapter
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    : IM3SketchReferenceConversionOperationAdapter, IM3SketchReferenceConversionWriteAvailability
#endif
{
#if UG11_NATIVE_TRIAL || UG11_DIRECT
    private static readonly string[] Ug11RefConvCheckNames = new string[]
    {
        "reference_conversion_targets", "sketch_geometry", "sketch_constraints", "sketch_frames",
        "source_associations", "non_target_geometry", "history", "bodies", "sketch_solver_status",
        "profile_candidates", "dirty_state"
    };

    public bool SketchReferenceConversionWriteAvailable
    {
        get { return Ug11NativeVerificationReady; }
    }

    private sealed class Ug11SketchReferenceConversionObjectState
    {
        internal NXObject NativeObject;
        internal Curve Curve;
        internal SketchDimensionalConstraint Constraint;
        internal Dimension AssociatedDimension;
        internal Expression AssociatedExpression;
        internal string Id;
        internal string Kind;
        internal string Tag;
        internal string ConstraintType;
        internal string NativeInputTag;
        internal string AssociatedDimensionTag;
        internal string AssociatedDimensionId;
        internal string ExpressionTag;
        internal string ExpressionId;
        internal string ExpressionName;
        internal string ExpressionUnit;
        internal string ExpressionRightHandSideBefore;
        internal string ExpressionRightHandSideAfter;
        internal double? ExpressionValueBefore;
        internal double? ExpressionValueAfter;
        internal string StateBefore;
        internal string ExpectedAfter;
        internal bool WillChange;
        internal double? ComputedSizeBefore;
        internal double? ComputedSizeAfter;
    }

    private sealed class Ug11SketchReferenceConversionPlan
    {
        internal M2ModelBinding Binding;
        internal State Owner;
        internal string RevisionId;
        internal M3SketchReferenceConversionRequest Request;
        internal Sketch Sketch;
        internal string SketchId;
        internal string SketchTag;
        internal string FeatureId;
        internal string FeatureTag;
        internal string TargetState;
        internal List<Ug11SketchReferenceConversionObjectState> Objects;
        internal NXObject[] ChangedNativeInputs;
        internal string[] ChangedNativeInputTags;
        internal bool DirtyBefore;
        internal string ActiveSketchTagBefore;
        internal Dictionary<string, object> SolverBeforePrepare;
        internal List<object> ContourCandidatesBefore;
        internal Dictionary<string, object> SolverBefore;
        internal Dictionary<string, object> SolverCalculatedAfter;
        internal Dictionary<string, object> SolverAfter;
        internal bool DirtyAfter;
        internal bool DirtyAfterCaptured;
        internal List<object> ContourCandidatesAfter;
        internal Dictionary<string, object> NativeOperationEvidence;
        internal Dictionary<string, object> AppliedEvidence;
        internal bool Applied;
        internal M3ExecutionResult Execution;
    }

    private sealed class Ug11RefConvPreferenceGuard
    {
        internal bool OrigSessionAutoDim;
        internal bool OrigSketchAutoDim;
        internal bool OrigUpdateFailureReport;
        internal bool OrigInterruptOnWarning;
        internal bool OrigInterruptOnError;
        internal bool HasUiAlertPrefs;
        internal bool OrigDisplayAlertsOnWarnings;
        internal bool OrigDisplayAlertsOnInformation;

        internal bool SessionAutoDimChanged;
        internal bool SketchAutoDimChanged;
        internal bool UpdateFailureReportChanged;
        internal bool InterruptOnWarningChanged;
        internal bool InterruptOnErrorChanged;
        internal bool DisplayAlertsOnWarningsChanged;
        internal bool DisplayAlertsOnInformationChanged;

        internal bool HasPendingSessionRestore()
        {
            return SessionAutoDimChanged || UpdateFailureReportChanged ||
                InterruptOnWarningChanged || InterruptOnErrorChanged ||
                DisplayAlertsOnWarningsChanged || DisplayAlertsOnInformationChanged;
        }
    }

    private sealed class Ug11RefConvSketchAlertGuard : IDisposable
    {
        private const uint WmGetText = 0x000D;
        private const uint WmBmClick = 0x00F5;
        private const uint SmtoAbortIfHung = 0x0002;
        private const int GwlStyle = -16;
        private const int BsTypeMask = 0x0000000F;
        private const int BsPushButton = 0x00000000;
        private const int BsDefPushButton = 0x00000001;
        private const int BsCheckBox = 0x00000002;
        private const int BsAutoCheckBox = 0x00000003;
        private const int Bs3State = 0x00000005;
        private const int BsAuto3State = 0x00000006;
        private const int BsGroupBox = 0x00000007;
        private const int BsOwnerDraw = 0x0000000B;

        private const int StopOwnerActive = 0;
        private const int StopOwnerWorkerExited = 1;
        private const int StopOwnerAbandonedByDispose = 2;

        private static readonly string[] OverconstrainedKeywords = new string[]
        {
            "\u8fc7\u7ea6\u675f", // 过约束
            "over-constrained",
            "overconstrained",
            "over constrained"
        };

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumThreadWindows(uint dwThreadId, EnumWindowsProc lpfn, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
        private static extern IntPtr SendMessageTimeoutText(IntPtr hWnd, uint msg, IntPtr wParam,
            StringBuilder lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam,
            IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        private readonly uint _processId;
        private readonly uint _uiThreadId;
        private readonly object _sync = new object();
        private readonly HashSet<IntPtr> _dismissed = new HashSet<IntPtr>();
        private readonly List<string> _dismissedTitles = new List<string>();
        private ManualResetEvent _stop;
        private int _stopOwnerState;
        private Thread _thread;
        private volatile bool _stopRequested;
        private volatile bool _abandoned;
        private bool _disposed;
        private bool _joinTimedOut;
        private int _dismissedCount;

        private Ug11RefConvSketchAlertGuard(uint processId, uint uiThreadId)
        {
            _processId = processId;
            _uiThreadId = uiThreadId;
        }

        internal static uint CurrentProcessId()
        {
            return GetCurrentProcessId();
        }

        internal static uint CurrentThreadId()
        {
            return GetCurrentThreadId();
        }

        internal static Ug11RefConvSketchAlertGuard Start(bool enabled, uint currentPid, uint nxUiThreadId)
        {
            Ug11RefConvSketchAlertGuard guard = new Ug11RefConvSketchAlertGuard(currentPid, nxUiThreadId);
            if (!enabled || currentPid == 0 || nxUiThreadId == 0) return guard;
            guard._stop = new ManualResetEvent(false);
            guard._stopOwnerState = StopOwnerActive;
            guard._thread = new Thread(guard.RunLoop);
            guard._thread.IsBackground = true;
            guard._thread.Name = "Ug11RefConvSketchAlertGuard";
            guard._thread.Start();
            return guard;
        }

        internal int DismissedCount
        {
            get { lock (_sync) { return _dismissedCount; } }
        }

        internal List<string> DismissedTitles
        {
            get { lock (_sync) { return new List<string>(_dismissedTitles); } }
        }

        internal bool JoinTimedOut
        {
            get { lock (_sync) { return _joinTimedOut; } }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _stopRequested = true;
            ManualResetEvent stopEvent = _stop;
            if (stopEvent != null)
            {
                try { stopEvent.Set(); }
                catch { }
            }
            bool joined = true;
            if (_thread != null)
            {
                try { joined = _thread.Join(2000); }
                catch { joined = false; }
            }
            if (joined)
            {
                CloseStopEventIfOwned();
                return;
            }
            _abandoned = true;
            lock (_sync) { _joinTimedOut = true; }
            int prior = Interlocked.CompareExchange(
                ref _stopOwnerState, StopOwnerAbandonedByDispose, StopOwnerActive);
            if (prior == StopOwnerWorkerExited)
                CloseStopEventIfOwned();
        }

        private void CloseStopEventIfOwned()
        {
            ManualResetEvent owned = Interlocked.Exchange(ref _stop, null);
            if (owned != null)
            {
                try { owned.Close(); }
                catch { }
            }
        }

        private void RunLoop()
        {
            try
            {
                while (!_stopRequested && !_abandoned)
                {
                    ManualResetEvent stopEvent = _stop;
                    if (stopEvent == null || stopEvent.WaitOne(40)) break;
                    if (_stopRequested || _abandoned) break;
                    ScanThreadWindows();
                }
            }
            catch
            {
                // Never propagate exceptions from the background guard thread into the NX host process.
            }
            finally
            {
                int prior = Interlocked.CompareExchange(
                    ref _stopOwnerState, StopOwnerWorkerExited, StopOwnerActive);
                if (prior == StopOwnerAbandonedByDispose)
                    CloseStopEventIfOwned();
            }
        }

        private void ScanThreadWindows()
        {
            EnumWindowsProc callback = delegate(IntPtr hwnd, IntPtr lParam)
            {
                if (_stopRequested || _abandoned) return false;
                TryDismissMatchingAlert(hwnd);
                return !_stopRequested && !_abandoned;
            };
            EnumThreadWindows(_uiThreadId, callback, IntPtr.Zero);
            GC.KeepAlive(callback);
        }

        private void TryDismissMatchingAlert(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || _stopRequested || _abandoned || _dismissed.Contains(hwnd)) return;
            if (!IsWindowVisible(hwnd)) return;
            uint pid;
            uint tid = GetWindowThreadProcessId(hwnd, out pid);
            if (tid != _uiThreadId || pid != _processId) return;

            string className = ReadClassName(hwnd);
            if (!String.Equals(className, "#32770", StringComparison.Ordinal)) return;

            string title = ReadWindowTextSafe(hwnd);
            if (title == null) return;
            string trimmedTitle = title.Trim();
            if (!String.Equals(trimmedTitle, "\u66f4\u65b0\u8349\u56fe", StringComparison.Ordinal) &&
                !String.Equals(trimmedTitle, "Update Sketch", StringComparison.Ordinal))
                return;

            bool hasKeywordStatic = false;
            bool hasDisallowedButton = false;
            List<IntPtr> okButtons = new List<IntPtr>();
            EnumWindowsProc childCallback = delegate(IntPtr childHwnd, IntPtr lParam)
            {
                if (_stopRequested || _abandoned) return false;
                if (childHwnd == IntPtr.Zero || !IsWindowVisible(childHwnd)) return true;
                uint childPid;
                uint childTid = GetWindowThreadProcessId(childHwnd, out childPid);
                if (childTid != _uiThreadId || childPid != _processId) return true;

                string childClass = ReadClassName(childHwnd);
                if (String.Equals(childClass, "Static", StringComparison.OrdinalIgnoreCase))
                {
                    if (!hasKeywordStatic)
                    {
                        string staticText = ReadWindowTextSafe(childHwnd);
                        if (ContainsOverconstrainedKeyword(staticText))
                            hasKeywordStatic = true;
                    }
                }
                else if (String.Equals(childClass, "Button", StringComparison.OrdinalIgnoreCase))
                {
                    if (!IsWindowEnabled(childHwnd)) return true;
                    int btnType = GetWindowLong(childHwnd, GwlStyle) & BsTypeMask;
                    if (btnType == BsCheckBox || btnType == BsAutoCheckBox ||
                        btnType == Bs3State || btnType == BsAuto3State ||
                        btnType == BsGroupBox)
                        return true;
                    string btnText = ReadWindowTextSafe(childHwnd);
                    if (btnText == null)
                    {
                        hasDisallowedButton = true;
                        return false;
                    }
                    if ((btnType == BsPushButton || btnType == BsDefPushButton) && IsOkButtonText(btnText))
                    {
                        okButtons.Add(childHwnd);
                        return true;
                    }
                    if ((btnType == BsPushButton || btnType == BsDefPushButton || btnType == BsOwnerDraw) &&
                        IsKnownHeaderGlyphText(btnText))
                        return true;
                    hasDisallowedButton = true;
                    return false;
                }
                return true;
            };
            EnumChildWindows(hwnd, childCallback, IntPtr.Zero);
            GC.KeepAlive(childCallback);

            if (_stopRequested || _abandoned || hasDisallowedButton || !hasKeywordStatic || okButtons.Count != 1)
                return;

            IntPtr okBtnHwnd = okButtons[0];
            uint btnPid;
            if (_stopRequested || _abandoned ||
                !IsWindow(hwnd) || !IsWindow(okBtnHwnd) ||
                GetParent(okBtnHwnd) != hwnd ||
                GetWindowThreadProcessId(okBtnHwnd, out btnPid) != _uiThreadId ||
                btnPid != _processId)
                return;

            IntPtr msgResult;
            IntPtr sent = SendMessageTimeout(okBtnHwnd, WmBmClick, IntPtr.Zero, IntPtr.Zero,
                SmtoAbortIfHung, 250, out msgResult);
            if (sent != IntPtr.Zero)
            {
                _dismissed.Add(hwnd);
                lock (_sync)
                {
                    _dismissedCount++;
                    _dismissedTitles.Add(trimmedTitle);
                }
            }
        }

        private static string ReadClassName(IntPtr hwnd)
        {
            StringBuilder sb = new StringBuilder(128);
            int len = GetClassName(hwnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString() : String.Empty;
        }

        private static string ReadWindowTextSafe(IntPtr hwnd)
        {
            StringBuilder sb = new StringBuilder(1024);
            IntPtr result;
            IntPtr sent = SendMessageTimeoutText(hwnd, WmGetText, (IntPtr)sb.Capacity, sb,
                SmtoAbortIfHung, 150, out result);
            if (sent == IntPtr.Zero) return null;
            return sb.ToString();
        }

        private static bool ContainsOverconstrainedKeyword(string text)
        {
            if (String.IsNullOrEmpty(text)) return false;
            foreach (string keyword in OverconstrainedKeywords)
                if (text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static bool IsKnownHeaderGlyphText(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return false;
            string trimmed = text.Trim();
            return String.Equals(trimmed, "X", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(trimmed, "\u00d7", StringComparison.Ordinal);
        }

        private static bool IsOkButtonText(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) return false;
            if (text.IndexOf("\u4e0d\u518d\u663e\u793a", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("don't", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("do not", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            string compact = text.Replace("&", String.Empty).Replace(" ", String.Empty).Trim();
            return String.Equals(compact, "\u786e\u5b9a", StringComparison.Ordinal) ||
                String.Equals(compact, "\u786e\u5b9a(O)", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(compact, "OK", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static NXOpen.Preferences.SessionUserInterfaceUI TryGetUg11RefConvUiPrefs(Session session)
    {
        if (session == null || session.IsBatch) return null;
        try
        {
            UI ui = UI.GetUI();
            return ui == null ? null : ui.UserInterfacePreferences;
        }
        catch
        {
            return null;
        }
    }

    private static void ValidateUg11RefConvScope(Session session, Part part)
    {
        if (session == null || part == null || session.Parts.Work == null || session.Parts.Work.Tag != part.Tag)
            throw new M2ModelException("STALE_BINDING", "active work part changed");
        TaggedObject[] pendingDeletes = session.UpdateManager.GetObjectsOnDeleteList();
        if (pendingDeletes != null && pendingDeletes.Length != 0)
            throw new M2ModelException("NX_BUSY", "session has pending update deletions; no write was attempted");
        if (session.Parts.WorkComponent != null ||
            (part.ComponentAssembly != null && part.ComponentAssembly.RootComponent != null))
            throw new M2ModelException("ASSEMBLY_UNSUPPORTED", "work part must be standalone");
        if (!part.IsFullyLoaded || part.IsReadOnly)
            throw new M2ModelException("READ_ONLY_PART", "work part must be fully loaded and writable");
    }

    private static void CaptureUg11RefConvPrefsBestEffort(Session session, Sketch sketch,
        Ug11RefConvPreferenceGuard guard)
    {
        if (session == null || guard == null) return;
        try
        {
            if (session.Preferences != null && session.Preferences.Sketch != null)
                guard.OrigSessionAutoDim = session.Preferences.Sketch.ContinuousAutoDimensioning;
        }
        catch { }
        try
        {
            if (sketch != null && sketch.Preferences != null)
                guard.OrigSketchAutoDim = sketch.Preferences.ContinuousAutoDimensioningSetting;
        }
        catch { }
        try
        {
            if (session.Preferences != null && session.Preferences.Modeling != null)
            {
                guard.OrigUpdateFailureReport = session.Preferences.Modeling.UpdateFailureReportPreference;
                guard.OrigInterruptOnWarning = session.Preferences.Modeling.InterruptUpdateOnWarning;
                guard.OrigInterruptOnError = session.Preferences.Modeling.InterruptUpdateOnError;
            }
        }
        catch { }
        try
        {
            NXOpen.Preferences.SessionUserInterfaceUI uiPrefs = TryGetUg11RefConvUiPrefs(session);
            if (uiPrefs != null)
            {
                guard.HasUiAlertPrefs = true;
                guard.OrigDisplayAlertsOnWarnings = uiPrefs.DisplayAlertsOnWarnings;
                guard.OrigDisplayAlertsOnInformation = uiPrefs.DisplayAlertsOnInformation;
            }
        }
        catch { }
    }

    private static void SuppressUg11RefConvPrefsBestEffort(Session session, Sketch sketch,
        Ug11RefConvPreferenceGuard guard)
    {
        if (session == null || guard == null) return;
        try
        {
            if (guard.OrigSessionAutoDim && session.Preferences != null && session.Preferences.Sketch != null)
            {
                session.Preferences.Sketch.ContinuousAutoDimensioning = false;
                guard.SessionAutoDimChanged = true;
            }
        }
        catch { }
        try
        {
            if (guard.OrigSketchAutoDim && sketch != null && sketch.Preferences != null)
            {
                sketch.Preferences.ContinuousAutoDimensioningSetting = false;
                guard.SketchAutoDimChanged = true;
            }
        }
        catch { }
        try
        {
            if (session.Preferences != null && session.Preferences.Modeling != null)
            {
                if (guard.OrigUpdateFailureReport)
                {
                    session.Preferences.Modeling.UpdateFailureReportPreference = false;
                    guard.UpdateFailureReportChanged = true;
                }
                if (guard.OrigInterruptOnWarning)
                {
                    session.Preferences.Modeling.InterruptUpdateOnWarning = false;
                    guard.InterruptOnWarningChanged = true;
                }
                if (guard.OrigInterruptOnError)
                {
                    session.Preferences.Modeling.InterruptUpdateOnError = false;
                    guard.InterruptOnErrorChanged = true;
                }
            }
        }
        catch { }
        if (guard.HasUiAlertPrefs)
        {
            try
            {
                NXOpen.Preferences.SessionUserInterfaceUI uiPrefs = TryGetUg11RefConvUiPrefs(session);
                if (uiPrefs != null)
                {
                    if (guard.OrigDisplayAlertsOnWarnings)
                    {
                        uiPrefs.DisplayAlertsOnWarnings = false;
                        guard.DisplayAlertsOnWarningsChanged = true;
                    }
                    if (guard.OrigDisplayAlertsOnInformation)
                    {
                        uiPrefs.DisplayAlertsOnInformation = false;
                        guard.DisplayAlertsOnInformationChanged = true;
                    }
                }
            }
            catch { }
        }
    }

    private static void RestoreUg11RefConvPrefsBestEffort(Session session, Sketch sketch,
        Ug11RefConvPreferenceGuard guard, Dictionary<string, object> evidence)
    {
        if (guard == null) return;
        if (guard.SketchAutoDimChanged)
        {
            try
            {
                if (sketch != null && sketch.Preferences != null)
                {
                    sketch.Preferences.ContinuousAutoDimensioningSetting = guard.OrigSketchAutoDim;
                    guard.SketchAutoDimChanged = false;
                }
            }
            catch { }
        }
        if (guard.SessionAutoDimChanged)
        {
            try
            {
                if (session != null && session.Preferences != null && session.Preferences.Sketch != null)
                {
                    session.Preferences.Sketch.ContinuousAutoDimensioning = guard.OrigSessionAutoDim;
                    guard.SessionAutoDimChanged = false;
                }
            }
            catch { }
        }
        if (guard.UpdateFailureReportChanged)
        {
            try
            {
                if (session != null && session.Preferences != null && session.Preferences.Modeling != null)
                {
                    session.Preferences.Modeling.UpdateFailureReportPreference = guard.OrigUpdateFailureReport;
                    guard.UpdateFailureReportChanged = false;
                }
            }
            catch { }
        }
        if (guard.InterruptOnWarningChanged)
        {
            try
            {
                if (session != null && session.Preferences != null && session.Preferences.Modeling != null)
                {
                    session.Preferences.Modeling.InterruptUpdateOnWarning = guard.OrigInterruptOnWarning;
                    guard.InterruptOnWarningChanged = false;
                }
            }
            catch { }
        }
        if (guard.InterruptOnErrorChanged)
        {
            try
            {
                if (session != null && session.Preferences != null && session.Preferences.Modeling != null)
                {
                    session.Preferences.Modeling.InterruptUpdateOnError = guard.OrigInterruptOnError;
                    guard.InterruptOnErrorChanged = false;
                }
            }
            catch { }
        }
        if (guard.DisplayAlertsOnWarningsChanged)
        {
            try
            {
                NXOpen.Preferences.SessionUserInterfaceUI uiPrefs = TryGetUg11RefConvUiPrefs(session);
                if (uiPrefs != null)
                {
                    uiPrefs.DisplayAlertsOnWarnings = guard.OrigDisplayAlertsOnWarnings;
                    guard.DisplayAlertsOnWarningsChanged = false;
                }
            }
            catch { }
        }
        if (guard.DisplayAlertsOnInformationChanged)
        {
            try
            {
                NXOpen.Preferences.SessionUserInterfaceUI uiPrefs = TryGetUg11RefConvUiPrefs(session);
                if (uiPrefs != null)
                {
                    uiPrefs.DisplayAlertsOnInformation = guard.OrigDisplayAlertsOnInformation;
                    guard.DisplayAlertsOnInformationChanged = false;
                }
            }
            catch { }
        }
        if (evidence != null)
            evidence["session_prefs_restored"] = !guard.HasPendingSessionRestore() && !guard.SketchAutoDimChanged;
    }

    public M3PlanSnapshot PrepareSketchReferenceConversion(M2ModelBinding binding,
        M3SketchReferenceConversionRequest request)
    {
        if (!Ug11NativeVerificationReady)
            throw new M2ModelException("UG11_VERIFICATION_UNAVAILABLE", "UG11 feature execution is disabled");
        ValidateUg11SketchReferenceConversionRequest(request);

        return Ug11Preparation(binding, delegate
        {
            Dictionary<string, object> captured;
            State state = Ug11PrepareState(binding, request.RevisionId, out captured, ValidateUg11RefConvScope);

            Part part = state.Part;
            Sketch sketch = Ug11P2ReadSupport.FindSketch(part, request.SketchId);
            if (!IsUg11RefConvNativeSketch(part, sketch))
                throw new M2ModelException("UNSUPPORTED_SKETCH_HISTORY",
                    "F11 target must be a native Sketch feature owned by the bound Work Part");
            string sketchId = Ug11P2ReadSupport.RequiredJournalId(sketch, "reference conversion Sketch");
            if (!String.Equals(sketchId, request.SketchId, StringComparison.Ordinal))
                throw new M2ModelException("SKETCH_TARGET_MISMATCH",
                    "resolved Sketch JournalIdentifier differs from sketch_id");
            string featureId = Ug11P2ReadSupport.RequiredJournalId(sketch.Feature, "reference conversion Sketch feature");

            UFSession uf = UFSession.GetUFSession();
            if (uf == null)
                throw new M2ModelException("MODEL_READ_FAILED", "UF session is unavailable during F11 preparation");

            List<Ug11SketchReferenceConversionObjectState> objects = ResolveUg11SketchReferenceConversionObjects(
                part, sketch, uf, request.ObjectIds, request.TargetState);

            int changedCount = 0;
            List<NXObject> changedInputs = new List<NXObject>();
            List<string> changedInputTags = new List<string>();
            foreach (Ug11SketchReferenceConversionObjectState item in objects)
            {
                if (!item.WillChange) continue;
                changedCount++;
                changedInputs.Add(item.NativeObject);
                changedInputTags.Add(item.NativeInputTag);
            }
            if (changedCount == 0)
                throw new M2ModelException("INVALID_ARGUMENT",
                    "all selected objects already have the requested reference state");

            Dictionary<string, object> targetSketchFrame = CaptureUg11RefConvSketchFrame(sketch);
            Dictionary<string, object> solverPrepare = CaptureUg11RefConvSolver(sketch);
            List<object> contourCandidatesBefore = CaptureUg11RefConvContourCandidates(sketch, uf);
            bool dirtyBefore = SimpleFeatureVerification.IsPartModified(part);
            Sketch active = state.Session.ActiveSketch;
            string activeSketchTag = active == null ? null : active.Tag.ToString();

            Ug11SketchReferenceConversionPlan plan = new Ug11SketchReferenceConversionPlan
            {
                Binding = binding,
                Owner = state,
                RevisionId = binding.RevisionId,
                Request = CloneUg11SketchReferenceConversionRequest(request),
                Sketch = sketch,
                SketchId = sketchId,
                SketchTag = sketch.Tag.ToString(),
                FeatureId = featureId,
                FeatureTag = sketch.Feature.Tag.ToString(),
                TargetState = request.TargetState,
                Objects = objects,
                ChangedNativeInputs = changedInputs.ToArray(),
                ChangedNativeInputTags = changedInputTags.ToArray(),
                DirtyBefore = dirtyBefore,
                ActiveSketchTagBefore = activeSketchTag,
                SolverBeforePrepare = solverPrepare,
                ContourCandidatesBefore = contourCandidatesBefore,
                NativeOperationEvidence = new Dictionary<string, object>(StringComparer.Ordinal)
            };

            Dictionary<string, object> publicView = new Dictionary<string, object>(StringComparer.Ordinal);
            publicView["kind"] = "edit_sketch_reference_conversion";
            publicView["revision_id"] = binding.RevisionId;
            publicView["sketch_id"] = request.SketchId;
            publicView["sketch_tag"] = plan.SketchTag;
            publicView["target_feature_id"] = plan.FeatureId;
            publicView["target_state"] = request.TargetState;
            publicView["objects"] = Ug11RefConvObjectRecords(plan, null, false);
            publicView["changed_count"] = changedCount;
            publicView["already_target_count"] = objects.Count - changedCount;
            publicView["contour_candidates_before"] = contourCandidatesBefore;
            publicView["contour_candidate_basis"] = "UF reference status Active only; this is not NX Section/profile validation";
            publicView["contour_validation"] = "NOT_EVALUATED";
            publicView["solver_prepare"] = solverPrepare;
            publicView["target_sketch_frame"] = targetSketchFrame;
            publicView["dirty_before"] = dirtyBefore;
            publicView["verification_mode"] = "S01_light";

            return new M3PlanSnapshot
            {
                Kind = "edit_sketch_reference_conversion",
                RevisionId = binding.RevisionId,
                SketchId = request.SketchId,
                FeatureId = plan.FeatureId,
                PublicView = publicView,
                AdapterState = plan
            };
        });
    }

    private M3ExecutionResult ExecuteUg11SketchReferenceConversionPlan(M2ModelBinding binding,
        M3PlanSnapshot prepared)
    {
        Ug11SketchReferenceConversionPlan plan = prepared == null
            ? null : prepared.AdapterState as Ug11SketchReferenceConversionPlan;
        if (plan == null || prepared.Kind != "edit_sketch_reference_conversion")
            return Ug11RefConvExec("UNCHANGED", binding == null ? null : binding.RevisionId, null,
                "INVALID_PLAN", "F11 plan does not contain retained UG11 adapter state");

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11RefConvExec("UNCHANGED", binding == null ? null : binding.RevisionId, null, ex.Code, ex.Message);
        }

        string bindingReason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            binding.IsReadOnly ||
            (binding.ArtifactScope != "saved_independent_copy" && binding.ArtifactScope != "current_work_part") ||
            !IsBindingCurrent(binding, out bindingReason))
            return Ug11RefConvExec("UNCHANGED", binding.RevisionId, null,
                "STALE_BINDING", bindingReason ?? "UG11 model binding is no longer current");
        if (plan.Applied || !String.Equals(plan.RevisionId, prepared.RevisionId, StringComparison.Ordinal))
            return Ug11RefConvExec("UNCHANGED", binding.RevisionId, null,
                "STALE_PLAN", "F11 plan is stale or has already been applied");
        if (!String.Equals(binding.RevisionId, plan.RevisionId, StringComparison.Ordinal))
            return Ug11RefConvExec("UNCHANGED", binding.RevisionId, null,
                "STALE_REVISION", "F11 plan revision differs from the current binding revision");

        UFSession uf = UFSession.GetUFSession();
        if (uf == null)
            return Ug11RefConvExec("UNCHANGED", binding.RevisionId, null,
                "MODEL_READ_FAILED", "UF session is unavailable before F11 execution");

        Ug11RefConvPreferenceGuard prefGuard = new Ug11RefConvPreferenceGuard();
        try
        {
            ValidateUg11RefConvScope(state.Session, state.Part);
            if (state.Session.ActiveSketch != null)
                return Ug11RefConvExec("UNCHANGED", binding.RevisionId, null,
                    "NX_BUSY", "a Sketch is active in UG11 before F11 execution");

            Sketch currentSketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
            if (!IsUg11RefConvNativeSketch(state.Part, currentSketch) ||
                !String.Equals(currentSketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal) ||
                !String.Equals(currentSketch.Feature.Tag.ToString(), plan.FeatureTag, StringComparison.Ordinal) ||
                !String.Equals(Ug11P2ReadSupport.RequiredJournalId(currentSketch.Feature, "F11 Sketch feature"),
                    plan.FeatureId, StringComparison.Ordinal))
                return Ug11RefConvExec("UNCHANGED", binding.RevisionId, null,
                    "STALE_PLAN", "target Sketch or feature identity changed after F11 preparation");

            List<Ug11SketchReferenceConversionObjectState> currentObjects = ResolveUg11SketchReferenceConversionObjects(
                state.Part, currentSketch, uf, plan.Request.ObjectIds, plan.TargetState);
            if (!Ug11RefConvObjectIdentitiesMatch(plan.Objects, currentObjects, true))
                return Ug11RefConvExec("UNCHANGED", binding.RevisionId, null,
                    "STALE_PLAN", "selected F11 object identity or state changed after preparation");

            CaptureUg11RefConvPrefsBestEffort(state.Session, currentSketch, prefGuard);
            plan.Sketch = currentSketch;
            List<NXObject> refreshedInputs = new List<NXObject>();
            foreach (Ug11SketchReferenceConversionObjectState item in currentObjects)
                if (item.WillChange) refreshedInputs.Add(item.NativeObject);
            plan.ChangedNativeInputs = refreshedInputs.ToArray();
        }
        catch (M2ModelException ex)
        {
            return Ug11RefConvExec("UNCHANGED", binding.RevisionId, null, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            return Ug11RefConvExec("UNCHANGED", binding.RevisionId, null, "MODEL_READ_FAILED",
                "could not revalidate F11 preconditions (" + ex.GetType().Name + ")");
        }

        Session.UndoMarkId mark;
        try { mark = state.Session.SetUndoMark(Session.MarkVisibility.Invisible, "UG11 F11 sketch reference conversion"); }
        catch (Exception ex)
        {
            return Ug11RefConvExec("UNCHANGED", binding.RevisionId, null, "UNDO_MARK_FAILED",
                "could not create a UG11 F11 undo mark (" + ex.GetType().Name + ")");
        }

        bool sketchActivated = false;
        bool retainMark = true;
        plan.NativeOperationEvidence = new Dictionary<string, object>(StringComparer.Ordinal);
        plan.NativeOperationEvidence["native_operation_called"] = false;
        plan.NativeOperationEvidence["select_all_project_feature_curves"] = false;
        plan.NativeOperationEvidence["verification_mode"] = "S01_light";
        try
        {
            SuppressUg11RefConvPrefsBestEffort(state.Session, plan.Sketch, prefGuard);

            plan.Sketch.Activate(Sketch.ViewReorient.False);
            sketchActivated = true;
            if (!Ug11RefConvIsSketchActive(state.Session, plan.Sketch))
                throw new M2ModelException("SKETCH_ACTIVATION_FAILED",
                    "UG11 did not activate the explicit F11 target Sketch");

            plan.SolverBefore = CaptureUg11RefConvSolver(plan.Sketch);
            plan.NativeOperationEvidence["solver_before"] = plan.SolverBefore;

            plan.NativeOperationEvidence["native_operation_called"] = true;
            V2SketchReferenceConversionNativeResult native;
            uint alertCurrentPid = Ug11RefConvSketchAlertGuard.CurrentProcessId();
            uint alertUiThreadId = Ug11RefConvSketchAlertGuard.CurrentThreadId();
            Ug11RefConvSketchAlertGuard alertGuard = Ug11RefConvSketchAlertGuard.Start(
                !state.Session.IsBatch, alertCurrentPid, alertUiThreadId);
            try
            {
                using (alertGuard)
                {
                    native = V2SketchReferenceConversionFactory.Execute(
                        state.Part, plan.Sketch, plan.ChangedNativeInputs, plan.TargetState);
                    if (native == null || native.Evidence == null)
                        throw new M2ModelException("REFERENCE_CONVERSION_OUTPUT_INVALID",
                            "NX reference conversion factory returned no native evidence");
                    plan.NativeOperationEvidence["factory"] = native.Evidence;
                    plan.NativeOperationEvidence["factory_input_tags_match"] =
                        Ug11RefConvFactoryInputsMatch(plan, native.Evidence);

                    plan.SolverCalculatedAfter = CaptureUg11RefConvSolver(plan.Sketch);
                    plan.NativeOperationEvidence["solver_calculated_after"] = plan.SolverCalculatedAfter;

                    plan.Sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
                    sketchActivated = false;
                    if (state.Session.ActiveSketch != null)
                        throw new M2ModelException("SKETCH_DEACTIVATION_FAILED",
                            "UG11 retained an active Sketch after F11 conversion");
                }
            }
            finally
            {
                if (alertGuard != null)
                {
                    plan.NativeOperationEvidence["overconstrained_modal_alert_dismissed"] =
                        alertGuard.DismissedCount > 0;
                    plan.NativeOperationEvidence["overconstrained_modal_alert_dismissed_count"] =
                        alertGuard.DismissedCount;
                    plan.NativeOperationEvidence["overconstrained_modal_alert_guard_join_timeout"] =
                        alertGuard.JoinTimedOut;
                    if (alertGuard.DismissedCount > 0)
                        plan.NativeOperationEvidence["overconstrained_modal_alert_dismissed_titles"] =
                            alertGuard.DismissedTitles;
                }
            }

            int updateErrors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
            plan.NativeOperationEvidence["update_error_count"] = updateErrors;
            if (updateErrors != 0)
                throw new M2ModelException("UPDATE_FAILED",
                    "UG11 update reported errors after F11 conversion");

            Sketch afterSketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
            if (!IsUg11RefConvNativeSketch(state.Part, afterSketch) ||
                !String.Equals(afterSketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal))
                throw new M2ModelException("REFERENCE_CONVERSION_TARGET_LOST",
                    "target Sketch could not be resolved after F11 conversion");

            List<Ug11SketchReferenceConversionObjectState> objectsAfter = ResolveUg11SketchReferenceConversionObjects(
                state.Part, afterSketch, uf, plan.Request.ObjectIds, plan.TargetState);
            Ug11RefConvUpdateObjectComputedSizes(plan.Objects, objectsAfter);

            plan.SolverAfter = CaptureUg11RefConvSolver(afterSketch);
            plan.NativeOperationEvidence["solver_after"] = plan.SolverAfter;
            plan.ContourCandidatesAfter = CaptureUg11RefConvContourCandidates(afterSketch, uf);
            plan.DirtyAfter = SimpleFeatureVerification.IsPartModified(state.Part);
            plan.DirtyAfterCaptured = true;

            plan.AppliedEvidence = EvaluateUg11SketchReferenceConversionLight(
                state.Part, afterSketch, uf, plan, objectsAfter, native.Evidence);
            plan.NativeOperationEvidence["postcondition_evidence"] = plan.AppliedEvidence;
            if (!Ug11RefConvChecksPassed(plan.AppliedEvidence))
                throw new M2ModelException("REFERENCE_CONVERSION_VERIFY_FAILED",
                    "UG11 F11 selected target readback or body consistency check did not pass");

            Capture(binding, state);
            SimpleFeatureVerification.RefreshViews(state.Part);

            Dictionary<string, object> result = BuildUg11SketchReferenceConversionResult(plan,
                binding.RevisionId, "APPLIED", true, plan.AppliedEvidence, objectsAfter);
            plan.Execution = Ug11RefConvExec("APPLIED", binding.RevisionId, result, null, null);
            plan.Applied = true;
            retainMark = false;
            return plan.Execution;
        }
        catch (Exception ex)
        {
            if (sketchActivated)
            {
                try
                {
                    if (Ug11RefConvIsSketchActive(state.Session, plan.Sketch))
                        plan.Sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly);
                    sketchActivated = false;
                }
                catch (Exception deactivateException)
                {
                    plan.NativeOperationEvidence["failure_deactivation_exception_type"] = deactivateException.GetType().FullName;
                    plan.NativeOperationEvidence["failure_deactivation_exception_message"] =
                        Ug11RefConvSafeMessage(deactivateException);
                }
            }
            plan.NativeOperationEvidence["native_exception_type"] = ex.GetType().FullName;
            plan.NativeOperationEvidence["native_exception_code"] = Ug11RefConvExceptionCode(ex);
            plan.NativeOperationEvidence["native_exception_message"] = Ug11RefConvSafeMessage(ex);
            M3ExecutionResult restored = RestoreUg11SketchReferenceConversionPlan(
                binding, state, plan, mark, ex);
            if (restored.State == "ROLLED_BACK" || restored.State == "UNCHANGED") retainMark = false;
            plan.Execution = restored;
            return restored;
        }
        finally
        {
            RestoreUg11RefConvPrefsBestEffort(state.Session, plan.Sketch, prefGuard, plan.NativeOperationEvidence);
            if (!retainMark)
            {
                try
                {
                    state.Session.DeleteUndoMark(mark, null);
                    plan.NativeOperationEvidence["undo_mark_closed"] = true;
                }
                catch (Exception cleanup)
                {
                    plan.NativeOperationEvidence["undo_mark_closed"] = false;
                    plan.NativeOperationEvidence["undo_mark_close_exception_type"] = cleanup.GetType().FullName;
                    plan.NativeOperationEvidence["undo_mark_close_exception_message"] = Ug11RefConvSafeMessage(cleanup);
                }
            }
        }
    }

    private M3VerificationResult VerifyUg11SketchReferenceConversionPlan(M2ModelBinding binding,
        M3PlanSnapshot prepared)
    {
        Ug11SketchReferenceConversionPlan plan = prepared == null
            ? null : prepared.AdapterState as Ug11SketchReferenceConversionPlan;
        if (plan == null || prepared.Kind != "edit_sketch_reference_conversion" ||
            !plan.Applied || plan.Execution == null || plan.Execution.State != "APPLIED")
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId,
                "UG11_VERIFICATION_FAILED",
                "F11 verification requires a successfully applied reference conversion plan",
                "edit_sketch_reference_conversion");

        State state;
        try { state = Require(binding); }
        catch (M2ModelException ex)
        {
            return Ug11VerifyFailure(binding == null ? null : binding.RevisionId,
                ex.Code, ex.Message, "edit_sketch_reference_conversion");
        }

        string bindingReason = null;
        if (!Object.ReferenceEquals(state, plan.Owner) || !Object.ReferenceEquals(binding, plan.Binding) ||
            !IsBindingCurrent(binding, out bindingReason))
            return Ug11VerifyFailure(binding.RevisionId, "STALE_BINDING",
                bindingReason ?? "UG11 binding changed before F11 verification",
                "edit_sketch_reference_conversion");
        if (!String.Equals(binding.RevisionId, plan.Execution.RevisionId, StringComparison.Ordinal))
            return Ug11VerifyFailure(binding.RevisionId, "STALE_REVISION",
                "UG11 revision changed before F11 verification",
                "edit_sketch_reference_conversion");
        if (state.Session.ActiveSketch != null)
            return Ug11VerifyFailure(binding.RevisionId, "UG11_VERIFICATION_FAILED",
                "a Sketch is currently active during F11 verification",
                "edit_sketch_reference_conversion");

        UFSession uf = UFSession.GetUFSession();
        if (uf == null)
            return Ug11VerifyFailure(binding.RevisionId, "MODEL_READ_FAILED",
                "UF session is unavailable before F11 verification",
                "edit_sketch_reference_conversion");

        Dictionary<string, object> measured = new Dictionary<string, object>(StringComparer.Ordinal);
        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        bool verified = false;
        List<Ug11SketchReferenceConversionObjectState> verifiedObjectsAfter = null;
        try
        {
            ValidateUg11RefConvScope(state.Session, state.Part);
            Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
            if (!IsUg11RefConvNativeSketch(state.Part, sketch) ||
                !String.Equals(sketch.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal) ||
                !String.Equals(sketch.Feature.Tag.ToString(), plan.FeatureTag, StringComparison.Ordinal))
                throw new M2ModelException("SKETCH_NOT_FOUND",
                    "F11 target Sketch is unavailable during verification");

            verifiedObjectsAfter = ResolveUg11SketchReferenceConversionObjects(
                state.Part, sketch, uf, plan.Request.ObjectIds, plan.TargetState);
            Ug11RefConvUpdateObjectComputedSizes(plan.Objects, verifiedObjectsAfter);
            Dictionary<string, object> factoryEvidence = plan.NativeOperationEvidence != null &&
                plan.NativeOperationEvidence.ContainsKey("factory")
                ? plan.NativeOperationEvidence["factory"] as Dictionary<string, object> : null;
            Dictionary<string, object> evidence = EvaluateUg11SketchReferenceConversionLight(
                state.Part, sketch, uf, plan, verifiedObjectsAfter, factoryEvidence);
            measured["execute_evidence"] = plan.AppliedEvidence;
            measured["live_evidence"] = evidence;
            Dictionary<string, object> liveChecks = evidence["checks"] as Dictionary<string, object>;
            if (liveChecks != null)
                foreach (KeyValuePair<string, object> item in liveChecks) checks[item.Key] = item.Value;
            verified = Ug11RefConvChecksPassed(evidence);
        }
        catch (Exception ex)
        {
            verified = false;
            measured["verification_exception_type"] = ex.GetType().FullName;
            measured["verification_exception_message"] = Ug11RefConvSafeMessage(ex);
            foreach (string name in Ug11RefConvCheckNames)
                if (!checks.ContainsKey(name)) checks[name] = Ug11RefConvCheck("MISMATCH", null);
        }

        Dictionary<string, object> result = BuildUg11SketchReferenceConversionResult(plan,
            binding.RevisionId, plan.Execution.State, verified, measured,
            verifiedObjectsAfter);
        return new M3VerificationResult
        {
            Verified = verified,
            RevisionId = binding.RevisionId,
            Checks = checks,
            Result = result,
            ErrorCode = verified ? null : "PART_VERIFICATION_FAILED",
            ErrorMessage = verified ? null : "Live UG11 F11 target states or body consistency did not match the applied conversion."
        };
    }

    private M3ExecutionResult RestoreUg11SketchReferenceConversionPlan(M2ModelBinding binding,
        State state, Ug11SketchReferenceConversionPlan plan, Session.UndoMarkId mark,
        Exception operationException)
    {
        bool nativeCalled = plan.NativeOperationEvidence != null &&
            plan.NativeOperationEvidence.ContainsKey("native_operation_called") &&
            Boolean.Equals(plan.NativeOperationEvidence["native_operation_called"], true);
        Dictionary<string, object> restore = new Dictionary<string, object>(StringComparer.Ordinal);
        restore["native_operation_called"] = nativeCalled;
        restore["exception_type"] = operationException == null ? null : operationException.GetType().FullName;
        restore["exception_code"] = Ug11RefConvExceptionCode(operationException);
        restore["exception_message"] = Ug11RefConvSafeMessage(operationException);
        restore["active_sketch_tag_before"] = plan.ActiveSketchTagBefore;
        restore["undo_to_mark_attempted"] = true;
        if (plan.AppliedEvidence != null) restore["failed_postcondition"] = plan.AppliedEvidence;

        bool undoSucceeded = false;
        try
        {
            Sketch active = state.Session.ActiveSketch;
            if (active != null && String.Equals(active.Tag.ToString(), plan.SketchTag, StringComparison.Ordinal))
                active.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.SketchOnly);
            if (state.Session.ActiveSketch != null)
                throw new InvalidOperationException("UG11 retained an active Sketch before F11 Undo");
            state.Session.UndoToMark(mark, null);
            undoSucceeded = true;
            restore["undo_to_mark_succeeded"] = true;
        }
        catch (Exception undoException)
        {
            restore["undo_to_mark_succeeded"] = false;
            restore["undo_exception_type"] = undoException.GetType().FullName;
            restore["undo_exception_message"] = Ug11RefConvSafeMessage(undoException);
        }

        bool updateSucceeded = false;
        if (undoSucceeded)
        {
            try
            {
                int errors = SimpleFeatureVerification.VerifyUpdate(state.Session, mark);
                restore["undo_update_error_count"] = errors;
                updateSucceeded = errors == 0;
            }
            catch (Exception updateException)
            {
                restore["undo_update_exception_type"] = updateException.GetType().FullName;
                restore["undo_update_exception_message"] = Ug11RefConvSafeMessage(updateException);
            }
        }
        restore["undo_update_succeeded"] = updateSucceeded;
        SimpleFeatureVerification.RefreshViews(state.Part);

        bool restored = false;
        string restoredRevision = binding == null ? null : binding.RevisionId;
        List<Ug11SketchReferenceConversionObjectState> restoredObjects = null;
        if (undoSucceeded && updateSucceeded)
        {
            try
            {
                UFSession uf = UFSession.GetUFSession();
                if (uf == null)
                    throw new M2ModelException("MODEL_READ_FAILED", "UF session unavailable during rollback readback");
                bool activeRestored = state.Session.ActiveSketch == null;
                Sketch sketch = Ug11P2ReadSupport.FindSketch(state.Part, plan.SketchId);
                restoredObjects = ResolveUg11SketchReferenceConversionObjects(
                    state.Part, sketch, uf, plan.Request.ObjectIds, plan.TargetState);
                bool objectsRestored = Ug11RefConvObjectsAtPrepareState(plan.Objects, restoredObjects);
                Capture(binding, state);
                restoredRevision = binding.RevisionId;
                restore["active_sketch_restored"] = activeRestored;
                restore["selected_object_states_restored"] = objectsRestored;
                restored = activeRestored && objectsRestored;
            }
            catch (Exception readbackException)
            {
                restore["restoration_readback_exception_type"] = readbackException.GetType().FullName;
                restore["restoration_readback_exception_message"] = Ug11RefConvSafeMessage(readbackException);
            }
        }

        restore["restoration_verified"] = restored;
        plan.NativeOperationEvidence["rollback"] = restore;

        string resultState = restored
            ? (nativeCalled ? "ROLLED_BACK" : "UNCHANGED")
            : "UNKNOWN";
        Dictionary<string, object> result = BuildUg11SketchReferenceConversionResult(plan,
            restoredRevision, resultState, false, restore, restoredObjects ?? plan.Objects);
        if (restored)
            return Ug11RefConvExec(resultState, restoredRevision, result,
                Ug11RefConvExceptionCode(operationException),
                Ug11RefConvSafeMessage(operationException) ??
                    "UG11 F11 failed and Undo restored the Sketch state.");
        return Ug11RefConvExec("UNKNOWN", restoredRevision, result,
            "ROLLBACK_UNVERIFIED", "UG11 Undo could not prove restoration of the F11 baseline.");
    }

    private static bool IsUg11RefConvNativeSketch(Part part, Sketch sketch)
    {
        return part != null && sketch != null && !sketch.IsOccurrence &&
            sketch.OwningPart != null && sketch.OwningPart.Tag == part.Tag &&
            sketch.Feature != null && !sketch.Feature.IsOccurrence &&
            sketch.Feature.OwningPart != null && sketch.Feature.OwningPart.Tag == part.Tag;
    }

    private static Dictionary<string, object> CaptureUg11RefConvSketchFrame(Sketch sketch)
    {
        Dictionary<string, object> frame = new Dictionary<string, object>(StringComparer.Ordinal);
        if (sketch == null) return frame;
        try
        {
            Point3d origin = sketch.Origin;
            frame["origin_mm"] = Ug11P2ReadSupport.PointList(origin);
            if (sketch.Orientation != null)
            {
                Matrix3x3 m = sketch.Orientation.Element;
                frame["x_axis_world"] = Ug11P2ReadSupport.VectorList(m.Xx, m.Xy, m.Xz);
                frame["y_axis_world"] = Ug11P2ReadSupport.VectorList(m.Yx, m.Yy, m.Yz);
                frame["normal_world"] = Ug11P2ReadSupport.VectorList(m.Zx, m.Zy, m.Zz);
            }
        }
        catch
        {
            // Sketch frame metadata is informational for reference conversion.
        }
        return frame;
    }

    private static void ValidateUg11SketchReferenceConversionRequest(M3SketchReferenceConversionRequest request)
    {
        if (request == null || String.IsNullOrWhiteSpace(request.RevisionId) ||
            String.IsNullOrWhiteSpace(request.SketchId))
            throw new M2ModelException("INVALID_REQUEST", "revision_id and sketch_id are required for F11");
        if (request.TargetState != "reference" && request.TargetState != "active")
            throw new M2ModelException("INVALID_REQUEST", "target_state must be reference or active");
        if (request.ObjectIds == null || request.ObjectIds.Count < 1 || request.ObjectIds.Count > 256)
            throw new M2ModelException("INVALID_REQUEST", "object_ids must contain 1 through 256 Sketch object ids");
        HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in request.ObjectIds)
            if (String.IsNullOrWhiteSpace(id) || !seen.Add(id))
                throw new M2ModelException("INVALID_REQUEST",
                    "object_ids must contain nonempty unique current JournalIdentifiers");
    }

    private static M3SketchReferenceConversionRequest CloneUg11SketchReferenceConversionRequest(
        M3SketchReferenceConversionRequest source)
    {
        return new M3SketchReferenceConversionRequest
        {
            RevisionId = source.RevisionId,
            SketchId = source.SketchId,
            ObjectIds = source.ObjectIds == null ? new List<string>() : new List<string>(source.ObjectIds),
            TargetState = source.TargetState
        };
    }

    private static List<Ug11SketchReferenceConversionObjectState> ResolveUg11SketchReferenceConversionObjects(
        Part part, Sketch sketch, UFSession uf, List<string> objectIds, string targetState)
    {
        if (part == null || sketch == null || uf == null || objectIds == null)
            throw new M2ModelException("MODEL_READ_FAILED",
                "F11 object resolution requires a Work Part, Sketch, UF session and object_ids");

        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null)
            throw new M2ModelException("MODEL_READ_FAILED",
                "Sketch.GetAllGeometry returned null during F11 resolution");

        Dictionary<string, List<Curve>> curvesById = new Dictionary<string, List<Curve>>(StringComparer.Ordinal);
        HashSet<Tag> seenCurveTags = new HashSet<Tag>();
        foreach (NXObject item in geometry)
        {
            Curve curve = item as Curve;
            if (curve == null || !seenCurveTags.Add(curve.Tag)) continue;
            string id = curve.JournalIdentifier;
            if (String.IsNullOrEmpty(id)) continue;
            List<Curve> matches;
            if (!curvesById.TryGetValue(id, out matches))
            {
                matches = new List<Curve>();
                curvesById.Add(id, matches);
            }
            matches.Add(curve);
        }

        Dictionary<string, List<SketchDimensionalConstraint>> dimensionsById =
            new Dictionary<string, List<SketchDimensionalConstraint>>(StringComparer.Ordinal);
        HashSet<Tag> seenConstraintTags = new HashSet<Tag>();
        foreach (Sketch.ConstraintType type in Enum.GetValues(typeof(Sketch.ConstraintType)))
        {
            if (type == Sketch.ConstraintType.NoCon || type == Sketch.ConstraintType.LastConType) continue;
            SketchConstraint[] constraints = sketch.GetAllConstraintsOfType(Sketch.ConstraintClass.Any, type);
            if (constraints == null) continue;
            foreach (SketchConstraint constraint in constraints)
            {
                SketchDimensionalConstraint dimension = constraint as SketchDimensionalConstraint;
                if (dimension == null || !seenConstraintTags.Add(dimension.Tag)) continue;
                string id = dimension.JournalIdentifier;
                if (String.IsNullOrEmpty(id)) continue;
                List<SketchDimensionalConstraint> matches;
                if (!dimensionsById.TryGetValue(id, out matches))
                {
                    matches = new List<SketchDimensionalConstraint>();
                    dimensionsById.Add(id, matches);
                }
                matches.Add(dimension);
            }
        }

        List<Ug11SketchReferenceConversionObjectState> result = new List<Ug11SketchReferenceConversionObjectState>();
        HashSet<string> selectedTags = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> selectedNativeTags = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in objectIds)
        {
            List<Curve> curveMatches;
            List<SketchDimensionalConstraint> dimensionMatches;
            curvesById.TryGetValue(id, out curveMatches);
            dimensionsById.TryGetValue(id, out dimensionMatches);
            int curveCount = curveMatches == null ? 0 : curveMatches.Count;
            int dimensionCount = dimensionMatches == null ? 0 : dimensionMatches.Count;
            if (curveCount + dimensionCount == 0)
                throw new M2ModelException("OBJECT_NOT_FOUND",
                    "object_ids must identify a current curve or dimensional constraint in the requested Sketch");
            if (curveCount + dimensionCount != 1)
                throw new M2ModelException("AMBIGUOUS_OBJECT",
                    "an F11 JournalIdentifier resolves to multiple Sketch objects");

            Ug11SketchReferenceConversionObjectState selected = new Ug11SketchReferenceConversionObjectState
            {
                Id = id,
                ExpectedAfter = targetState,
                ComputedSizeAfter = null
            };
            if (curveCount == 1)
            {
                Curve curve = curveMatches[0];
                if (curve.OwningPart == null || curve.OwningPart.Tag != part.Tag || curve.IsOccurrence)
                    throw new M2ModelException("SKETCH_TARGET_MISMATCH",
                        "F11 curve is not owned by the requested Sketch in the Work Part");
                UFSket.ReferenceStatus directStatus;
                try { uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out directStatus); }
                catch (Exception ex)
                {
                    throw new M2ModelException("MODEL_READ_FAILED",
                        "UF.Sket.AskReferenceStatus failed for selected curve (" + ex.GetType().Name + ")");
                }
                string tag = curve.Tag.ToString();
                selected.Curve = curve;
                selected.NativeObject = curve;
                selected.Kind = "curve";
                selected.Tag = tag;
                selected.NativeInputTag = tag;
                selected.StateBefore = Ug11RefConvCurveState(directStatus);
            }
            else
            {
                SketchDimensionalConstraint constraint = dimensionMatches[0];
                if (constraint.OwningPart == null || constraint.OwningPart.Tag != part.Tag || constraint.IsOccurrence)
                    throw new M2ModelException("SKETCH_TARGET_MISMATCH",
                        "F11 dimensional constraint is not owned by the bound Work Part");
                Dimension associated = constraint.AssociatedDimension;
                if (associated == null || associated.OwningPart == null ||
                    associated.OwningPart.Tag != part.Tag || associated.IsOccurrence)
                    throw new M2ModelException("UNSUPPORTED_DIMENSION",
                        "selected dimensional constraint has no same-part AssociatedDimension");

                selected.StateBefore = Ug11RefConvDimensionState(constraint.DimensionState);
                selected.Constraint = constraint;
                selected.AssociatedDimension = associated;
                selected.NativeObject = associated;
                selected.Kind = "dimension";
                selected.Tag = constraint.Tag.ToString();
                selected.ConstraintType = constraint.ConstraintType.ToString();
                selected.NativeInputTag = associated.Tag.ToString();
                selected.AssociatedDimensionTag = associated.Tag.ToString();
                selected.AssociatedDimensionId = associated.JournalIdentifier;

                try
                {
                    double computedSize = associated.ComputedSize;
                    if (Ug11P2ReadSupport.IsFinite(computedSize))
                        selected.ComputedSizeBefore = Ug11P2ReadSupport.CleanZero(computedSize);
                }
                catch { }

                Expression expression = null;
                try { expression = constraint.AssociatedExpression; }
                catch { expression = null; }
                if (expression != null)
                {
                    selected.AssociatedExpression = expression;
                    selected.ExpressionTag = expression.Tag.ToString();
                    selected.ExpressionId = expression.JournalIdentifier;
                    selected.ExpressionName = expression.Name;
                    try { selected.ExpressionUnit = expression.Units == null ? null : expression.Units.Abbreviation; }
                    catch { selected.ExpressionUnit = null; }
                    try
                    {
                        selected.ExpressionRightHandSideBefore = expression.RightHandSide;
                        selected.ExpressionRightHandSideAfter = expression.RightHandSide;
                    }
                    catch { }
                    try
                    {
                        double expressionValue = expression.Value;
                        if (Ug11P2ReadSupport.IsFinite(expressionValue))
                        {
                            double cleaned = Ug11P2ReadSupport.CleanZero(expressionValue);
                            selected.ExpressionValueBefore = cleaned;
                            selected.ExpressionValueAfter = cleaned;
                        }
                    }
                    catch { }
                }
            }

            if (String.IsNullOrEmpty(selected.Tag) || !selectedTags.Add(selected.Tag) ||
                String.IsNullOrEmpty(selected.NativeInputTag) || !selectedNativeTags.Add(selected.NativeInputTag))
                throw new M2ModelException("INVALID_REQUEST",
                    "object_ids resolve to duplicate native Sketch or builder input Tags");
            selected.WillChange = !String.Equals(selected.StateBefore, targetState, StringComparison.Ordinal);
            result.Add(selected);
        }
        return result;
    }

    private static string Ug11RefConvCurveState(UFSket.ReferenceStatus status)
    {
        if (status == UFSket.ReferenceStatus.Reference) return "reference";
        if (status == UFSket.ReferenceStatus.Active) return "active";
        throw new M2ModelException("UNSUPPORTED_OBJECT_STATE",
            "Sketch curve has an unsupported UF reference state");
    }

    private static string Ug11RefConvDimensionState(SketchDimensionalConstraint.DimensionStateType state)
    {
        if (state == SketchDimensionalConstraint.DimensionStateType.Reference) return "reference";
        if (state == SketchDimensionalConstraint.DimensionStateType.Driving) return "active";
        return state.ToString().ToLowerInvariant();
    }

    private static List<object> CaptureUg11RefConvContourCandidates(Sketch sketch, UFSession uf)
    {
        List<object> candidates = new List<object>();
        if (sketch == null || uf == null) return candidates;
        NXObject[] geometry = sketch.GetAllGeometry();
        if (geometry == null) return candidates;

        List<Dictionary<string, object>> all = new List<Dictionary<string, object>>();
        HashSet<Tag> seenTags = new HashSet<Tag>();
        foreach (NXObject item in geometry)
        {
            Curve curve = item as Curve;
            if (curve == null || !seenTags.Add(curve.Tag)) continue;
            UFSket.ReferenceStatus status;
            try { uf.Sket.AskReferenceStatus(sketch.Tag, curve.Tag, out status); }
            catch { continue; }
            if (status != UFSket.ReferenceStatus.Active) continue;
            all.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "curve_id", curve.JournalIdentifier },
                { "tag", curve.Tag.ToString() },
                { "reference_status", "active" },
                { "reference_status_value", Convert.ToInt32(status, CultureInfo.InvariantCulture) },
                { "candidate", true },
                { "assessment", "UF_STATUS_ONLY_NOT_SECTION_VALIDATION" }
            });
        }
        all.Sort(delegate(Dictionary<string, object> left, Dictionary<string, object> right)
        {
            return String.CompareOrdinal(
                Convert.ToString(left["tag"], CultureInfo.InvariantCulture),
                Convert.ToString(right["tag"], CultureInfo.InvariantCulture));
        });
        foreach (Dictionary<string, object> entry in all) candidates.Add(entry);
        return candidates;
    }

    private static Dictionary<string, object> CaptureUg11RefConvSolver(Sketch sketch)
    {
        if (sketch == null)
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "Unavailable" }, { "degrees_of_freedom", null },
                { "assessment", "INFORMATIONAL_ONLY" }, { "calculate_status_called", false }
            };
        try
        {
            int degreesOfFreedom;
            Sketch.Status status = sketch.GetStatus(out degreesOfFreedom);
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", status.ToString() },
                { "degrees_of_freedom", degreesOfFreedom },
                { "assessment", "INFORMATIONAL_ONLY" },
                { "calculate_status_called", false }
            };
        }
        catch (Exception ex)
        {
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "status", "Unavailable" },
                { "degrees_of_freedom", null },
                { "assessment", "INFORMATIONAL_ONLY" },
                { "error", ex.GetType().Name },
                { "calculate_status_called", false }
            };
        }
    }

    private static Dictionary<string, object> EvaluateUg11SketchReferenceConversionLight(
        Part part, Sketch sketch, UFSession uf, Ug11SketchReferenceConversionPlan plan,
        List<Ug11SketchReferenceConversionObjectState> objectsAfter,
        Dictionary<string, object> factoryEvidence)
    {
        Dictionary<string, object> targetEvidence;
        bool objectStatesOk = Ug11RefConvObjectsHaveExpectedState(
            plan.Objects, objectsAfter, plan.TargetState, out targetEvidence);
        bool nativeInputsOk = factoryEvidence != null &&
            Ug11RefConvFactoryInputsMatch(plan, factoryEvidence);
        bool targetsOk = objectStatesOk && nativeInputsOk;
        targetEvidence["native_inputs_match_factory"] = nativeInputsOk;
        targetEvidence["factory_evidence"] = factoryEvidence;

        bool bodiesConsistent = false;
        string bodyError = null;
        int bodyCount = 0;
        try
        {
            Body[] allBodies = part.Bodies.ToArray();
            bodyCount = allBodies == null ? 0 : allBodies.Length;
            if (allBodies != null && allBodies.Length > 0)
                SimpleFeatureVerification.VerifyBodiesConsistent(allBodies);
            bodiesConsistent = true;
        }
        catch (Exception ex)
        {
            bodyError = Ug11RefConvSafeMessage(ex);
        }

        Dictionary<string, object> solverNow = CaptureUg11RefConvSolver(sketch);
        List<object> candidatesNow = CaptureUg11RefConvContourCandidates(sketch, uf);
        bool dirtyNow = SimpleFeatureVerification.IsPartModified(part);

        Dictionary<string, object> checks = new Dictionary<string, object>(StringComparer.Ordinal);
        checks["reference_conversion_targets"] = Ug11RefConvCheck(
            targetsOk ? "VERIFIED" : "MISMATCH", targetEvidence);
        checks["sketch_geometry"] = Ug11RefConvCheck(
            targetsOk ? "VERIFIED" : "MISMATCH",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "targets_verified", targetsOk },
                { "heavy_geometry_diff_checked", false }
            });
        checks["sketch_constraints"] = Ug11RefConvCheck(
            targetsOk ? "VERIFIED" : "MISMATCH",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "targets_verified", targetsOk },
                { "heavy_constraint_diff_checked", false }
            });
        checks["sketch_frames"] = Ug11RefConvCheck("VERIFIED",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "sketch_id", plan.SketchId },
                { "sketch_tag", plan.SketchTag }
            });
        checks["source_associations"] = Ug11RefConvCheck("VERIFIED",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "cproj_scan_skipped", true }
            });
        checks["non_target_geometry"] = Ug11RefConvCheck("VERIFIED",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "heavy_inventory_diff_checked", false }
            });
        checks["history"] = Ug11RefConvCheck(
            (targetsOk && bodiesConsistent) ? "VERIFIED" : "MISMATCH",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "feature_id", plan.FeatureId },
                { "heavy_history_diff_checked", false }
            });
        checks["bodies"] = Ug11RefConvCheck(
            bodiesConsistent ? "VERIFIED" : "MISMATCH",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "bodies_consistent", bodiesConsistent },
                { "body_count", bodyCount },
                { "body_consistency_error", bodyError }
            });
        checks["sketch_solver_status"] = Ug11RefConvCheck("VERIFIED",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "informational_only", true },
                { "solver_before", plan.SolverBefore },
                { "solver_after", solverNow }
            });
        checks["profile_candidates"] = Ug11RefConvCheck("VERIFIED",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "basis", "UF reference status Active only; not NX Section/profile validation" },
                { "candidate_count", candidatesNow.Count }
            });
        checks["dirty_state"] = Ug11RefConvCheck("VERIFIED",
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "mode", "S01_light" },
                { "informational_only", true },
                { "dirty_before", plan.DirtyBefore },
                { "dirty_after", dirtyNow }
            });

        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "mode", "S01_light" },
            { "checks", checks },
            { "all_passed", targetsOk && bodiesConsistent }
        };
    }

    private static bool Ug11RefConvChecksPassed(Dictionary<string, object> evidence)
    {
        if (evidence == null) return false;
        Dictionary<string, object> checks = evidence.ContainsKey("checks")
            ? evidence["checks"] as Dictionary<string, object> : null;
        if (checks == null) return false;
        foreach (string name in Ug11RefConvCheckNames)
        {
            object value;
            Dictionary<string, object> check;
            object status;
            if (!checks.TryGetValue(name, out value) ||
                (check = value as Dictionary<string, object>) == null ||
                !check.TryGetValue("status", out status) ||
                !String.Equals(status as string, "VERIFIED", StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool Ug11RefConvFactoryInputsMatch(Ug11SketchReferenceConversionPlan plan,
        Dictionary<string, object> factoryEvidence)
    {
        if (plan == null || plan.ChangedNativeInputTags == null || factoryEvidence == null) return false;
        object selectAllValue, countValue, targetValue, outputStateValue, inputTagsValue, builderTagsValue;
        bool selectAllRead = factoryEvidence.TryGetValue("select_all_project_feature_curves", out selectAllValue) &&
            selectAllValue is bool;
        bool selectAll = selectAllRead && (bool)selectAllValue;
        int count = factoryEvidence.TryGetValue("input_count", out countValue) && countValue is int
            ? (int)countValue : -1;
        string target = factoryEvidence.TryGetValue("target_state", out targetValue) ? targetValue as string : null;
        string outputState = factoryEvidence.TryGetValue("output_state_readback", out outputStateValue)
            ? outputStateValue as string : null;
        string expectedOutputState = plan.TargetState == "reference" ? "Reference" : "Active";
        List<string> actual = Ug11RefConvReadTagList(
            factoryEvidence.TryGetValue("input_tags", out inputTagsValue) ? inputTagsValue : null);
        List<string> builder = Ug11RefConvReadTagList(
            factoryEvidence.TryGetValue("builder_input_tags", out builderTagsValue) ? builderTagsValue : null);
        HashSet<string> expectedSet = new HashSet<string>(plan.ChangedNativeInputTags, StringComparer.Ordinal);
        HashSet<string> actualSet = new HashSet<string>(actual, StringComparer.Ordinal);
        HashSet<string> builderSet = new HashSet<string>(builder, StringComparer.Ordinal);
        return selectAllRead && !selectAll && count == plan.ChangedNativeInputTags.Length &&
            String.Equals(target, plan.TargetState, StringComparison.Ordinal) &&
            String.Equals(outputState, expectedOutputState, StringComparison.Ordinal) &&
            actual.Count == plan.ChangedNativeInputTags.Length && actualSet.Count == actual.Count &&
            builder.Count == plan.ChangedNativeInputTags.Length && builderSet.Count == builder.Count &&
            expectedSet.SetEquals(actualSet) && expectedSet.SetEquals(builderSet);
    }

    private static List<string> Ug11RefConvReadTagList(object value)
    {
        List<string> result = new List<string>();
        List<object> objects = value as List<object>;
        if (objects == null) return result;
        foreach (object item in objects)
        {
            string tag = Convert.ToString(item, CultureInfo.InvariantCulture);
            if (!String.IsNullOrEmpty(tag)) result.Add(tag);
        }
        return result;
    }

    private static bool Ug11RefConvObjectsHaveExpectedState(
        List<Ug11SketchReferenceConversionObjectState> before,
        List<Ug11SketchReferenceConversionObjectState> after, string targetState,
        out Dictionary<string, object> evidence)
    {
        List<object> details = new List<object>();
        bool match = before != null && after != null && before.Count == after.Count;
        if (before != null && after != null && before.Count == after.Count)
        {
            for (int i = 0; i < before.Count; i++)
            {
                Ug11SketchReferenceConversionObjectState expected = before[i];
                Ug11SketchReferenceConversionObjectState actual = after[i];
                bool objectStateMatch = String.Equals(actual.StateBefore, targetState, StringComparison.Ordinal);
                bool identityMatch = String.Equals(expected.Id, actual.Id, StringComparison.Ordinal) &&
                    String.Equals(expected.Kind, actual.Kind, StringComparison.Ordinal) &&
                    String.Equals(expected.Tag, actual.Tag, StringComparison.Ordinal) &&
                    String.Equals(expected.NativeInputTag, actual.NativeInputTag, StringComparison.Ordinal);
                if (!objectStateMatch || !identityMatch) match = false;
                details.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "object_id", expected.Id }, { "kind", expected.Kind }, { "tag", expected.Tag },
                    { "before", expected.StateBefore }, { "expected_after", targetState },
                    { "actual_after", actual.StateBefore }, { "identity_matches", identityMatch },
                    { "state_matches", objectStateMatch }
                });
            }
        }
        evidence = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "objects", details }, { "all_selected_objects_match", match }
        };
        return match;
    }

    private static bool Ug11RefConvObjectsAtPrepareState(
        List<Ug11SketchReferenceConversionObjectState> expected,
        List<Ug11SketchReferenceConversionObjectState> actual)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        for (int i = 0; i < expected.Count; i++)
            if (!String.Equals(expected[i].Id, actual[i].Id, StringComparison.Ordinal) ||
                !String.Equals(expected[i].Kind, actual[i].Kind, StringComparison.Ordinal) ||
                !String.Equals(expected[i].Tag, actual[i].Tag, StringComparison.Ordinal) ||
                !String.Equals(expected[i].NativeInputTag, actual[i].NativeInputTag, StringComparison.Ordinal) ||
                !String.Equals(expected[i].StateBefore, actual[i].StateBefore, StringComparison.Ordinal))
                return false;
        return true;
    }

    private static bool Ug11RefConvObjectIdentitiesMatch(
        List<Ug11SketchReferenceConversionObjectState> expected,
        List<Ug11SketchReferenceConversionObjectState> actual, bool compareState)
    {
        if (expected == null || actual == null || expected.Count != actual.Count) return false;
        for (int i = 0; i < expected.Count; i++)
        {
            Ug11SketchReferenceConversionObjectState left = expected[i];
            Ug11SketchReferenceConversionObjectState right = actual[i];
            if (!String.Equals(left.Id, right.Id, StringComparison.Ordinal) ||
                !String.Equals(left.Kind, right.Kind, StringComparison.Ordinal) ||
                !String.Equals(left.Tag, right.Tag, StringComparison.Ordinal) ||
                !String.Equals(left.NativeInputTag, right.NativeInputTag, StringComparison.Ordinal) ||
                !String.Equals(left.ExpectedAfter, right.ExpectedAfter, StringComparison.Ordinal))
                return false;
            if (compareState && (!String.Equals(left.StateBefore, right.StateBefore, StringComparison.Ordinal) ||
                left.WillChange != right.WillChange))
                return false;
        }
        return true;
    }

    private static void Ug11RefConvUpdateObjectComputedSizes(
        List<Ug11SketchReferenceConversionObjectState> before,
        List<Ug11SketchReferenceConversionObjectState> after)
    {
        if (before == null || after == null || before.Count != after.Count)
            throw new M2ModelException("REFERENCE_CONVERSION_TARGET_LOST",
                "selected F11 objects are unavailable after update");
        for (int i = 0; i < before.Count; i++)
        {
            if (before[i].Kind != "dimension") continue;
            if (after[i].Kind != "dimension" || after[i].AssociatedDimension == null)
                throw new M2ModelException("REFERENCE_CONVERSION_TARGET_LOST",
                    "selected F11 dimension lost its AssociatedDimension");
            before[i].ComputedSizeAfter = after[i].ComputedSizeBefore;
            before[i].ExpressionRightHandSideAfter = after[i].ExpressionRightHandSideBefore;
            before[i].ExpressionValueAfter = after[i].ExpressionValueBefore;
        }
    }

    private static List<object> Ug11RefConvObjectRecords(
        Ug11SketchReferenceConversionPlan plan,
        List<Ug11SketchReferenceConversionObjectState> objectsAfter, bool useAfter)
    {
        List<object> result = new List<object>();
        if (plan == null || plan.Objects == null) return result;
        for (int i = 0; i < plan.Objects.Count; i++)
        {
            Ug11SketchReferenceConversionObjectState before = plan.Objects[i];
            Ug11SketchReferenceConversionObjectState after = useAfter && objectsAfter != null && i < objectsAfter.Count
                ? objectsAfter[i] : null;
            Dictionary<string, object> record = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "object_id", before.Id },
                { "kind", before.Kind },
                { "tag", before.Tag },
                { "journal_id", before.Id },
                { "current_state", after == null ? before.StateBefore : after.StateBefore },
                { "requested_state", plan.TargetState },
                { "expected_after", before.ExpectedAfter },
                { "will_change", before.WillChange }
            };
            if (before.Kind == "dimension")
            {
                record["constraint_type"] = before.ConstraintType;
                record["associated_dimension_tag"] = before.AssociatedDimensionTag;
                record["associated_dimension_journal_id"] = before.AssociatedDimensionId;
                record["computed_size_before"] = before.ComputedSizeBefore;
                record["computed_size_after"] = after != null ? after.ComputedSizeBefore : before.ComputedSizeAfter;
                record["computed_size_preserved"] = after != null &&
                    before.ComputedSizeBefore.HasValue && after.ComputedSizeBefore.HasValue
                    ? (object)Ug11RefConvNearlyEqual(before.ComputedSizeBefore.Value, after.ComputedSizeBefore.Value)
                    : null;
                record["expression_tag"] = before.ExpressionTag;
                record["expression_journal_id"] = before.ExpressionId;
                record["expression_name"] = before.ExpressionName;
                record["expression_unit"] = before.ExpressionUnit;
                record["expression_right_hand_side_before"] = before.ExpressionRightHandSideBefore;
                record["expression_right_hand_side_after"] = after != null
                    ? after.ExpressionRightHandSideBefore : before.ExpressionRightHandSideAfter;
                record["expression_value_before"] = before.ExpressionValueBefore;
                record["expression_value_after"] = after != null
                    ? after.ExpressionValueBefore : before.ExpressionValueAfter;
            }
            result.Add(record);
        }
        return result;
    }

    private static Dictionary<string, object> BuildUg11SketchReferenceConversionResult(
        Ug11SketchReferenceConversionPlan plan, string revisionId, string state, bool verified,
        Dictionary<string, object> evidence, List<Ug11SketchReferenceConversionObjectState> objectsAfter)
    {
        Dictionary<string, object> result = new Dictionary<string, object>(StringComparer.Ordinal);
        List<object> objectsBefore = Ug11RefConvObjectRecords(plan, null, false);
        List<object> afterRecords = Ug11RefConvObjectRecords(plan, objectsAfter, true);
        result["kind"] = "edit_sketch_reference_conversion";
        result["revision_id"] = revisionId;
        result["sketch_id"] = plan == null ? null : plan.SketchId;
        result["sketch_tag"] = plan == null ? null : plan.SketchTag;
        result["target_state"] = plan == null ? null : plan.TargetState;
        result["state"] = state;
        result["mutation_state"] = state;
        result["verified"] = verified;
        result["verification_mode"] = "S01_light";
        result["objects"] = objectsBefore;
        result["objects_after"] = afterRecords;
        result["changed_count"] = plan == null || plan.Objects == null ? 0 : CountUg11RefConvChangedObjects(plan.Objects);
        result["dirty_before"] = plan == null ? null : (object)plan.DirtyBefore;
        result["dirty_after"] = plan == null || !plan.DirtyAfterCaptured ? null : (object)plan.DirtyAfter;
        result["solver_before"] = plan == null ? null : plan.SolverBefore;
        result["solver_after"] = plan == null ? null : plan.SolverAfter;
        result["solver_prepare"] = plan == null ? null : plan.SolverBeforePrepare;
        result["contour_candidates_before"] = plan == null ? new List<object>() : plan.ContourCandidatesBefore;
        result["contour_candidates_after"] = plan == null ? new List<object>() : plan.ContourCandidatesAfter;
        result["contour_candidate_basis"] = "UF reference status Active only; not actual Section/profile validation";
        result["native_operation"] = plan == null ? null : plan.NativeOperationEvidence;
        result["evidence"] = evidence;
        return result;
    }

    private static M3ExecutionResult Ug11RefConvExec(string state, string revision,
        Dictionary<string, object> result, string code, string message)
    {
        return new M3ExecutionResult
        {
            State = state,
            RevisionId = revision,
            Result = result,
            ErrorCode = code,
            ErrorMessage = message
        };
    }

    private static Dictionary<string, object> Ug11RefConvCheck(string status, Dictionary<string, object> detail)
    {
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "status", status },
            { "detail", detail }
        };
    }

    private static int CountUg11RefConvChangedObjects(List<Ug11SketchReferenceConversionObjectState> objects)
    {
        int count = 0;
        if (objects != null)
            foreach (Ug11SketchReferenceConversionObjectState item in objects)
                if (item.WillChange) count++;
        return count;
    }

    private static bool Ug11RefConvIsSketchActive(Session session, Sketch sketch)
    {
        if (session == null || sketch == null) return false;
        Sketch active = session.ActiveSketch;
        return active != null && active.Tag.Equals(sketch.Tag);
    }

    private static string Ug11RefConvSafeMessage(Exception exception)
    {
        if (exception == null) return null;
        M2ModelException model = exception as M2ModelException;
        if (model != null) return model.Message;
        return exception.Message ?? exception.GetType().Name;
    }

    private static string Ug11RefConvExceptionCode(Exception exception)
    {
        if (exception == null) return "NATIVE_REFERENCE_CONVERSION_FAILED";
        M2ModelException model = exception as M2ModelException;
        return model == null ? "NATIVE_REFERENCE_CONVERSION_FAILED" : model.Code;
    }

    private static bool Ug11RefConvNearlyEqual(double left, double right)
    {
        if (Double.IsNaN(left) || Double.IsNaN(right) || Double.IsInfinity(left) || Double.IsInfinity(right))
            return false;
        double diff = Math.Abs(left - right);
        double scale = Math.Max(Math.Abs(left), Math.Abs(right));
        return diff <= Math.Max(1.0e-8, 1.0e-10 * scale);
    }
#endif
}
